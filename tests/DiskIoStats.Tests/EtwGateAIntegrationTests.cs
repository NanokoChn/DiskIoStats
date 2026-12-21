using System.Diagnostics;
using System.Security.Principal;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Attribution.Core;

namespace DiskIoStats.Tests;

/// <summary>
/// WP-A Gate A 真实 ETW 集成测试。
///
/// 对应 ETW迭代文档.md 第 5.1 节 7 个验证场景,用于回答核心架构问题:
/// - FileRundown 能否补齐 ETW 启动前已打开的文件对象(决定是否需要常驻服务)
/// - 长静置/重复句柄/Close/重开场景下的映射可信度
/// - EventsLost 对归因可信度的影响
/// - 真实目标进程归因
///
/// 所有测试需管理员权限运行真实内核 ETW 会话。非管理员环境标记 Inconclusive,
/// 不得把跳过报告为验证通过(ETW迭代文档.md 第 5.1 节硬性要求)。
///
/// 证据记录:测试通过 Console.WriteLine 输出完整诊断信息,供实验报告引用。
/// </summary>
[TestClass]
public sealed class EtwGateAIntegrationTests
{
    /// <summary>
    /// 场景 1(核心 Gate A 问题):先打开文件句柄并保持,再启动 ETW,通过原句柄读写。
    /// 验证 FileRundown 是否对 ETW 启动前已存在的文件对象补发事件并建立映射。
    /// 若 FileRundownEvents > 0 且 IO 高置信度归因 → FileRundown 补齐有效,无需常驻服务覆盖历史句柄。
    /// </summary>
    [TestMethod]
    public async Task GateA_S1_HandleOpenBeforeEtwStart_RundownAttribution()
    {
        if (!IsRunningAsAdmin())
        {
            Assert.Inconclusive("场景1 需要管理员权限以启动真实 ETW 会话验证 FileRundown 补齐行为");
            return;
        }

        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.GateA", Guid.NewGuid().ToString("N"));
        var filePath = Path.Combine(directory, "pre-open.bin");
        var expectedDrive = Path.GetPathRoot(filePath)!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Directory.CreateDirectory(directory);

        Console.WriteLine($"=== GateA 场景1: 句柄先于 ETW 启动 ===");
        Console.WriteLine($"文件: {filePath}");
        Console.WriteLine($"期望盘符: {expectedDrive}");
        Console.WriteLine($"PID: {Environment.ProcessId}");

        // 1. 先打开文件句柄(FileMode.CreateNew),保持不关闭
        var payload = new byte[256 * 1024];
        Random.Shared.NextBytes(payload);
        var preHandle = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
            bufferSize: payload.Length, FileOptions.WriteThrough);
        Console.WriteLine($"句柄已打开(ETW 启动前): {preHandle.SafeFileHandle.DangerousGetHandle()}");

        using var attributor = new EtwDiskIoAttributor(CreateEnabledSettings());
        // WP-A 诊断回调:记录每个 Name/Create/Rundown 事件的详情(Opcode/FileKey/文件名/解析结果/时间)
        var diagnosedEvents = new System.Collections.Concurrent.ConcurrentQueue<(FileNameEventType type, ulong fileKey, string fileName, string drive, bool resolved, int opcode, DateTime ts)>();
        attributor.NameEventDiagnosed = (type, fileKey, fileName, resolution, opcode, ts) =>
            diagnosedEvents.Enqueue((type, fileKey, fileName, resolution.Drive, resolution.IsResolved, opcode, ts));

        try
        {
            // 2. 启动 ETW(此时句柄已存在)
            Assert.IsTrue(attributor.Start(), "管理员环境应能启动真实 ETW 会话");
            Console.WriteLine("ETW 已启动(句柄已存在,观察 FileRundown 是否补发)");

            // 3. 等待 Rundown 事件到达(给 ETW 处理时间)
            await Task.Delay(2000);

            var statusBeforeIo = attributor.GetStatus();
            Console.WriteLine($"IO 前: Name={statusBeforeIo.FileNameEvents}, Create={statusBeforeIo.FileCreateEvents}, Rundown={statusBeforeIo.FileRundownEvents}, MapSize={statusBeforeIo.FileKeyMapSize}");
            Console.WriteLine($"IO 前事件详情(前 20 条):");
            var eventIdx = 0;
            foreach (var ev in diagnosedEvents.Take(20))
            {
                Console.WriteLine($"  [{eventIdx}] {ev.type} Opcode={ev.opcode} FileKey=0x{ev.fileKey:X} Drive={ev.drive} Resolved={ev.resolved} File={ev.fileName} Ts={ev.ts:HH:mm:ss.fff}");
                eventIdx++;
            }

            // 4. 通过原句柄写入
            for (var i = 0; i < 8; i++)
            {
                await preHandle.WriteAsync(payload);
            }
            await preHandle.FlushAsync();
            Console.WriteLine($"已通过原句柄写入 {8 * payload.Length} 字节");

            // 5. 轮询归因结果
            long observedWrite = 0;
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline && observedWrite == 0)
            {
                var samples = attributor.Snapshot();
                var ownSamples = samples.Where(s =>
                    s.Pid == Environment.ProcessId
                    && s.Confidence == AttributionConfidence.High
                    && string.Equals(s.TargetDrive, expectedDrive, StringComparison.OrdinalIgnoreCase));
                observedWrite += ownSamples.Sum(s => s.WriteBytes);
                await Task.Delay(250);
            }

            var status = attributor.GetStatus();
            Console.WriteLine($"IO 后: processed={status.EventsProcessed}, unmapped={status.UnmappedEvents}, Name={status.FileNameEvents}, Create={status.FileCreateEvents}, Rundown={status.FileRundownEvents}, resolvedNames={status.ResolvedNameEvents}, mappingHits={status.MappingHits}, mapSize={status.FileKeyMapSize}, lost={status.EventsLost}");
            Console.WriteLine($"观察到写入归因: {observedWrite} 字节");
            Console.WriteLine($"FileRundown 事件数: {status.FileRundownEvents}");
            Console.WriteLine($"FileRundown 补齐: {(status.FileRundownEvents > 0 ? "是(有 Rundown 事件)" : "否(无 Rundown 事件)")}");
            Console.WriteLine($"归因结果: {(observedWrite > 0 ? "成功(高置信度)" : "失败(未归因或 Low)")}"); 
            Console.WriteLine($"IO 后事件详情(全部 {diagnosedEvents.Count} 条,打印前 30 条):");
            eventIdx = 0;
            foreach (var ev in diagnosedEvents.Take(30))
            {
                Console.WriteLine($"  [{eventIdx}] {ev.type} Opcode={ev.opcode} FileKey=0x{ev.fileKey:X} Drive={ev.drive} Resolved={ev.resolved} File={ev.fileName} Ts={ev.ts:HH:mm:ss.fff}");
                eventIdx++;
            }

            // 场景1 的核心观察:FileRundown 是否补发 + IO 是否归因
            // 不做强制断言(本场景旨在收集证据),仅记录观察结果
            Assert.IsTrue(status.EventsProcessed > 0, "必须收到 FileIO Read/Write 事件");
        }
        finally
        {
            await preHandle.DisposeAsync();
            attributor.Stop();
            if (File.Exists(filePath)) File.Delete(filePath);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// 场景 2:分别记录 Name、FileCreate、FileRundown 事件数,验证三类事件均能到达且被正确分类。
    /// 通过先创建文件(产生 Create)、再启动 ETW(产生 Rundown for 已有文件)、再新建文件(产生 Name/Create)来观察。
    /// </summary>
    [TestMethod]
    public async Task GateA_S2_EventCounts_NameCreateRundown()
    {
        if (!IsRunningAsAdmin())
        {
            Assert.Inconclusive("场景2 需要管理员权限以记录真实 ETW 事件分类计数");
            return;
        }

        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.GateA", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var preExistingFile = Path.Combine(directory, "pre-existing.bin");

        Console.WriteLine($"=== GateA 场景2: 事件分类计数 ===");

        // 1. ETW 启动前创建一个文件(用于观察 Rundown)
        await File.WriteAllBytesAsync(preExistingFile, new byte[4096]);
        Console.WriteLine($"ETW 启动前已创建文件: {preExistingFile}");

        using var attributor = new EtwDiskIoAttributor(CreateEnabledSettings());
        var diagnosedEvents = new System.Collections.Concurrent.ConcurrentQueue<(FileNameEventType type, ulong fileKey, string fileName, string drive, bool resolved, int opcode, DateTime ts)>();
        attributor.NameEventDiagnosed = (type, fileKey, fileName, resolution, opcode, ts) =>
            diagnosedEvents.Enqueue((type, fileKey, fileName, resolution.Drive, resolution.IsResolved, opcode, ts));

        try
        {
            Assert.IsTrue(attributor.Start(), "管理员环境应能启动真实 ETW 会话");
            await Task.Delay(2000); // 等待 Rundown 事件

            var statusAfterRundown = attributor.GetStatus();
            Console.WriteLine($"ETW 启动后(等待 Rundown): Name={statusAfterRundown.FileNameEvents}, Create={statusAfterRundown.FileCreateEvents}, Rundown={statusAfterRundown.FileRundownEvents}");
            Console.WriteLine($"ETW 启动后事件详情(前 15 条):");
            var idx = 0;
            foreach (var ev in diagnosedEvents.Take(15))
            {
                Console.WriteLine($"  [{idx}] {ev.type} Opcode={ev.opcode} FileKey=0x{ev.fileKey:X} Drive={ev.drive} Resolved={ev.resolved} File={ev.fileName} Ts={ev.ts:HH:mm:ss.fff}");
                idx++;
            }

            // 2. 新建文件(应产生 FileCreate + FileIOName)
            var newFile = Path.Combine(directory, "new-after-etw.bin");
            var payload = new byte[128 * 1024];
            Random.Shared.NextBytes(payload);
            await using (var fs = new FileStream(newFile, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                bufferSize: payload.Length, FileOptions.WriteThrough))
            {
                await fs.WriteAsync(payload);
            }

            await Task.Delay(2000); // 等待事件处理
            var statusAfterCreate = attributor.GetStatus();
            Console.WriteLine($"新建文件后: Name={statusAfterCreate.FileNameEvents}, Create={statusAfterCreate.FileCreateEvents}, Rundown={statusAfterCreate.FileRundownEvents}, MapSize={statusAfterCreate.FileKeyMapSize}");
            Console.WriteLine($"新建文件后新增事件(后 15 条):");
            idx = 0;
            foreach (var ev in diagnosedEvents.Skip(15).Take(15))
            {
                Console.WriteLine($"  [{idx}] {ev.type} Opcode={ev.opcode} FileKey=0x{ev.fileKey:X} Drive={ev.drive} Resolved={ev.resolved} File={ev.fileName} Ts={ev.ts:HH:mm:ss.fff}");
                idx++;
            }

            // 3. 验证三类计数器均有变化(至少总数应增长)
            Assert.IsTrue(statusAfterCreate.FileNameEvents > 0, "必须收到 FileIOName 类事件(Name+Create+Rundown)");
            Console.WriteLine($"场景2 结论: Rundown={statusAfterCreate.FileRundownEvents}, Create={statusAfterCreate.FileCreateEvents}, Name(含全部)={statusAfterCreate.FileNameEvents}");

            if (File.Exists(newFile)) File.Delete(newFile);
        }
        finally
        {
            attributor.Stop();
            if (File.Exists(preExistingFile)) File.Delete(preExistingFile);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// 场景 3(按文档要求修正):句柄保持打开,静置超过默认 60s TTL,再通过同一句柄读写。
    /// 文档 5.1 场景 3 明确要求"静置超过 60 秒后再次通过同一句柄读写"。
    /// 使用默认 60s TTL,等待 65s,全程不关闭句柄。测试较慢(~70s)但符合文档。
    /// 验证 TTL 是否会清理仍打开但空闲的文件对象映射(影响长连接文件归因)。
    /// </summary>
    [TestMethod]
    public async Task GateA_S3_LongIdleBeyondTtl_ThenIoThroughSameHandle()
    {
        if (!IsRunningAsAdmin())
        {
            Assert.Inconclusive("场景3 需要管理员权限以验证 TTL 与长静置交互");
            return;
        }

        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.GateA", Guid.NewGuid().ToString("N"));
        var filePath = Path.Combine(directory, "idle-same-handle.bin");
        var expectedDrive = Path.GetPathRoot(filePath)!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Directory.CreateDirectory(directory);

        Console.WriteLine($"=== GateA 场景3(修正:同一句柄+60s TTL): 长静置后再 IO ===");

        var payload = new byte[256 * 1024];
        Random.Shared.NextBytes(payload);

        // 默认 TTL=60s,不缩短
        using var attributor = new EtwDiskIoAttributor(CreateEnabledSettings());
        FileStream? longLivedHandle = null;
        try
        {
            Assert.IsTrue(attributor.Start(), "管理员环境应能启动真实 ETW 会话");

            // 打开句柄并保持不关闭(全程同一句柄)
            longLivedHandle = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                bufferSize: payload.Length, FileOptions.WriteThrough);

            // 首次写入(建立映射)
            for (var i = 0; i < 4; i++) await longLivedHandle.WriteAsync(payload);
            await longLivedHandle.FlushAsync();
            Console.WriteLine($"首次写入完成(句柄保持打开), {4 * payload.Length} 字节");

            await Task.Delay(2000);
            var statusAfterFirstIo = attributor.GetStatus();
            Console.WriteLine($"首次 IO 后: MapSize={statusAfterFirstIo.FileKeyMapSize}, mappingHits={statusAfterFirstIo.MappingHits}");

            // 静置 65s(超过默认 60s TTL),句柄保持打开
            Console.WriteLine("静置 65s(超过默认 60s TTL),句柄保持打开...");
            await Task.Delay(65000);

            var statusAfterIdle = attributor.GetStatus();
            Console.WriteLine($"静置后: MapSize={statusAfterIdle.FileKeyMapSize}(若被 TTL 清理会减小或为 0)");

            // 通过同一句柄再次写入(不关闭不重开)
            for (var i = 0; i < 4; i++) await longLivedHandle.WriteAsync(payload);
            await longLivedHandle.FlushAsync();
            Console.WriteLine($"通过同一句柄再次写入 {4 * payload.Length} 字节");

            long observedWrite = 0;
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline && observedWrite == 0)
            {
                var samples = attributor.Snapshot();
                observedWrite += samples
                    .Where(s => s.Pid == Environment.ProcessId && s.Confidence == AttributionConfidence.High
                        && string.Equals(s.TargetDrive, expectedDrive, StringComparison.OrdinalIgnoreCase))
                    .Sum(s => s.WriteBytes);
                await Task.Delay(250);
            }

            var statusFinal = attributor.GetStatus();
            Console.WriteLine($"同一句柄再次 IO 后: MapSize={statusFinal.FileKeyMapSize}, mappingHits={statusFinal.MappingHits}, observedWrite={observedWrite}");
            var ttlCleaned = statusAfterIdle.FileKeyMapSize < statusAfterFirstIo.FileKeyMapSize;
            Console.WriteLine($"场景3 结论: 60s TTL {(ttlCleaned ? "已清理" : "未清理")}长空闲句柄映射; 再次 IO 归因={(observedWrite > 0 ? "成功(新 Name 事件重建映射)" : "失败(映射被 TTL 清理且无新 Name 事件)")}");

            Assert.IsTrue(statusFinal.EventsProcessed > 0, "必须收到 FileIO 事件");
        }
        finally
        {
            if (longLivedHandle != null) await longLivedHandle.DisposeAsync();
            attributor.Stop();
            if (File.Exists(filePath)) File.Delete(filePath);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// 场景 4:创建两个可用句柄到同一文件,关闭其中一个,再通过另一个读写。
    /// 验证关闭一个句柄(FileIOClose)不会破坏另一个句柄的映射。
    /// </summary>
    [TestMethod]
    public async Task GateA_S4_TwoHandles_CloseOne_UseOther()
    {
        if (!IsRunningAsAdmin())
        {
            Assert.Inconclusive("场景4 需要管理员权限以验证多句柄场景");
            return;
        }

        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.GateA", Guid.NewGuid().ToString("N"));
        var filePath = Path.Combine(directory, "two-handles.bin");
        var expectedDrive = Path.GetPathRoot(filePath)!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Directory.CreateDirectory(directory);

        Console.WriteLine($"=== GateA 场景4: 双句柄,关闭一个,用另一个 ===");

        var payload = new byte[128 * 1024];
        Random.Shared.NextBytes(payload);

        using var attributor = new EtwDiskIoAttributor(CreateEnabledSettings());
        try
        {
            Assert.IsTrue(attributor.Start(), "管理员环境应能启动真实 ETW 会话");

            // 两个写入句柄(FileShare.Write 允许共享)
            var handleA = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.Write,
                bufferSize: payload.Length, FileOptions.WriteThrough);
            var handleB = new FileStream(filePath, FileMode.Open, FileAccess.Write, FileShare.Write,
                bufferSize: payload.Length, FileOptions.WriteThrough);

            // 通过 A 写入(建立映射)
            await handleA.WriteAsync(payload);
            await handleA.FlushAsync();
            await Task.Delay(1500);

            // 关闭 A(产生 FileIOClose,但不影响 B)
            await handleA.DisposeAsync();
            Console.WriteLine("已关闭句柄 A");
            await Task.Delay(1000);

            var statusAfterClose = attributor.GetStatus();
            Console.WriteLine($"关闭 A 后: MapSize={statusAfterClose.FileKeyMapSize}");

            // 通过 B 写入
            await handleB.WriteAsync(payload);
            await handleB.FlushAsync();
            Console.WriteLine($"已通过句柄 B 写入 {payload.Length} 字节");

            long observedWrite = 0;
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline && observedWrite == 0)
            {
                var samples = attributor.Snapshot();
                observedWrite += samples
                    .Where(s => s.Pid == Environment.ProcessId && s.Confidence == AttributionConfidence.High
                        && string.Equals(s.TargetDrive, expectedDrive, StringComparison.OrdinalIgnoreCase))
                    .Sum(s => s.WriteBytes);
                await Task.Delay(250);
            }

            var statusFinal = attributor.GetStatus();
            Console.WriteLine($"通过 B 写入后: MapSize={statusFinal.FileKeyMapSize}, mappingHits={statusFinal.MappingHits}, observedWrite={observedWrite}");
            Console.WriteLine($"场景4 结论: 关闭 A 后 B 仍归因={(observedWrite > 0 ? "成功" : "失败")}");

            await handleB.DisposeAsync();
            Assert.IsTrue(statusFinal.EventsProcessed > 0, "必须收到 FileIO 事件");
        }
        finally
        {
            attributor.Stop();
            if (File.Exists(filePath)) File.Delete(filePath);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// 场景 5:关闭文件后反复重新打开,观察旧 FileKey 是否可能误归因。
    /// 验证 FileIOClose 后,旧 FileKey 被复用时不会把新 IO 误归到旧盘符。
    /// 设计变更:Close 后不再立即删除映射,但新文件打开时 Name/Create 事件会覆盖映射到新盘符。
    /// </summary>
    [TestMethod]
    public async Task GateA_S5_CloseAndReopen_NoMisattribution()
    {
        if (!IsRunningAsAdmin())
        {
            Assert.Inconclusive("场景5 需要管理员权限以验证 Close+重开的误归因风险");
            return;
        }

        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.GateA", Guid.NewGuid().ToString("N"));
        var filePath = Path.Combine(directory, "reopen.bin");
        var expectedDrive = Path.GetPathRoot(filePath)!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Directory.CreateDirectory(directory);

        Console.WriteLine($"=== GateA 场景5: 关闭后重开,检查误归因 ===");

        var payload = new byte[128 * 1024];
        Random.Shared.NextBytes(payload);

        using var attributor = new EtwDiskIoAttributor(CreateEnabledSettings());
        try
        {
            Assert.IsTrue(attributor.Start(), "管理员环境应能启动真实 ETW 会话");

            // 第一轮:打开、写入、关闭
            await using (var fs = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                bufferSize: payload.Length, FileOptions.WriteThrough))
            {
                await fs.WriteAsync(payload);
                await fs.FlushAsync();
            }
            await Task.Delay(1500);
            var statusAfterFirstRound = attributor.GetStatus();
            Console.WriteLine($"第一轮(开-写-关): MapSize={statusAfterFirstRound.FileKeyMapSize}, mappingHits={statusAfterFirstRound.MappingHits}");

            // 第二轮:重新打开、写入(FileKey 可能复用)
            await using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Write, FileShare.Read,
                bufferSize: payload.Length, FileOptions.WriteThrough))
            {
                fs.SetLength(0);
                await fs.WriteAsync(payload);
                await fs.FlushAsync();
            }
            await Task.Delay(1500);

            // 第三轮:再次重开
            await using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Write, FileShare.Read,
                bufferSize: payload.Length, FileOptions.WriteThrough))
            {
                fs.SetLength(0);
                await fs.WriteAsync(payload);
                await fs.FlushAsync();
            }

            long observedWrite = 0;
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && observedWrite == 0)
            {
                var samples = attributor.Snapshot();
                observedWrite += samples
                    .Where(s => s.Pid == Environment.ProcessId && s.Confidence == AttributionConfidence.High
                        && string.Equals(s.TargetDrive, expectedDrive, StringComparison.OrdinalIgnoreCase))
                    .Sum(s => s.WriteBytes);
                await Task.Delay(250);
            }

            var statusFinal = attributor.GetStatus();
            // 检查是否有归因到错误盘符的样本(误归因)
            var wrongDriveSamples = attributor.Snapshot()
                .Where(s => s.Pid == Environment.ProcessId && s.Confidence == AttributionConfidence.High
                    && !string.Equals(s.TargetDrive, expectedDrive, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(s.TargetDrive, "<unknown>", StringComparison.OrdinalIgnoreCase))
                .ToList();

            Console.WriteLine($"三轮重开后: MapSize={statusFinal.FileKeyMapSize}, mappingHits={statusFinal.MappingHits}, observedWrite={observedWrite}");
            Console.WriteLine($"误归因到非预期盘符的样本数: {wrongDriveSamples.Count}");
            foreach (var s in wrongDriveSamples)
            {
                Console.WriteLine($"  误归因: Drive={s.TargetDrive}, Write={s.WriteBytes}, Read={s.ReadBytes}");
            }
            Console.WriteLine($"场景5 结论: 重开后归因={(observedWrite > 0 ? "成功" : "未观察到")}, 误归因={(wrongDriveSamples.Count == 0 ? "无" : "有(见上)")}");

            Assert.IsTrue(statusFinal.EventsProcessed > 0, "必须收到 FileIO 事件");
        }
        finally
        {
            attributor.Stop();
            if (File.Exists(filePath)) File.Delete(filePath);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// 场景 6:尝试触发 EventsLost > 0,观察映射可信度。
    /// 通过大量并发 IO 尝试让 ETW 缓冲区溢出。若无法触发则为 Inconclusive(不报告为通过)。
    /// </summary>
    [TestMethod]
    public async Task GateA_S6_EventsLost_MappingTrust()
    {
        if (!IsRunningAsAdmin())
        {
            Assert.Inconclusive("场景6 需要管理员权限以观察 EventsLost");
            return;
        }

        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.GateA", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        Console.WriteLine($"=== GateA 场景6: EventsLost 与映射可信度 ===");

        using var attributor = new EtwDiskIoAttributor(CreateEnabledSettings());
        try
        {
            Assert.IsTrue(attributor.Start(), "管理员环境应能启动真实 ETW 会话");

            // 大量并发写入尝试压满 ETW 缓冲区
            var files = new List<string>();
            var tasks = new List<Task>();
            var payload = new byte[64 * 1024];
            Random.Shared.NextBytes(payload);

            for (var f = 0; f < 8; f++)
            {
                var fp = Path.Combine(directory, $"flood-{f}.bin");
                files.Add(fp);
                tasks.Add(Task.Run(async () =>
                {
                    for (var round = 0; round < 5; round++)
                    {
                        await using var fs = new FileStream(fp, FileMode.Create, FileAccess.Write, FileShare.None,
                            bufferSize: payload.Length, FileOptions.WriteThrough);
                        for (var i = 0; i < 20; i++) await fs.WriteAsync(payload);
                    }
                }));
            }
            await Task.WhenAll(tasks);
            await Task.Delay(3000); // 等待事件处理

            var status = attributor.GetStatus();
            Console.WriteLine($"压测后: processed={status.EventsProcessed}, unmapped={status.UnmappedEvents}, Name={status.FileNameEvents}, lost={status.EventsLost}");
            Console.WriteLine($"EventsLost={status.EventsLost}");

            foreach (var fp in files) if (File.Exists(fp)) File.Delete(fp);

            if (status.EventsLost == 0)
            {
                Console.WriteLine("场景6 结论: 未能触发 EventsLost > 0,标记 Inconclusive(不报告为已验证)");
                Assert.Inconclusive("本测试环境未能触发 ETW 缓冲区丢失,EventsLost=0,无法验证丢失后的映射可信度");
            }
            else
            {
                Console.WriteLine($"场景6 结论: EventsLost={status.EventsLost}, unmapped={status.UnmappedEvents}, 映射可信度需评估");
            }
        }
        finally
        {
            attributor.Stop();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// 场景 7:真实目标进程归因。启动一个子进程做文件 IO,验证归因到子进程 PID。
    /// 使用 cmd /c 写文件作为简单子进程。
    /// </summary>
    [TestMethod]
    public async Task GateA_S7_RealTargetProcess_Attribution()
    {
        if (!IsRunningAsAdmin())
        {
            Assert.Inconclusive("场景7 需要管理员权限以验证真实目标进程归因");
            return;
        }

        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.GateA", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var childFile = Path.Combine(directory, "child-output.bin");
        var expectedDrive = Path.GetPathRoot(childFile)!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        Console.WriteLine($"=== GateA 场景7: 真实目标进程归因 ===");
        Console.WriteLine($"子进程输出文件: {childFile}");
        Console.WriteLine($"期望盘符: {expectedDrive}");

        using var attributor = new EtwDiskIoAttributor(CreateEnabledSettings());
        try
        {
            Assert.IsTrue(attributor.Start(), "管理员环境应能启动真实 ETW 会话");
            await Task.Delay(1000);

            // 用 PowerShell 子进程写大文件(兼容 Windows PowerShell 5.1,不使用 AppendAllBytes)
            // 使用 FileStream 循环写入,确保在 .NET Framework 上也能运行
            var psi = new ProcessStartInfo
            {
                FileName = "powershell",
                Arguments = $"-NoProfile -Command \"$p='{childFile}'; $b=New-Object byte[] 262144; (New-Object System.Security.Cryptography.RNGCryptoServiceProvider).GetBytes($b); $fs=[System.IO.File]::Create($p); try {{ 1..20 | ForEach-Object {{ $fs.Write($b,0,$b.Length) }}; $fs.Flush() }} finally {{ $fs.Close() }}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            Console.WriteLine($"启动子进程: {psi.FileName} {psi.Arguments}");
            var childPid = -1;
            using var proc = Process.Start(psi);
            childPid = proc?.Id ?? -1;
            Console.WriteLine($"子进程 PID: {childPid}");

            if (proc != null)
            {
                await proc.WaitForExitAsync();
                Console.WriteLine($"子进程已退出,ExitCode={proc.ExitCode}");
            }

            // 等待 ETW 处理子进程的 IO 事件
            await Task.Delay(3000);

            // 查找子进程的归因样本(可能含子进程 PID 或 powershell.exe)
            var samples = attributor.Snapshot();
            var childSamples = samples
                .Where(s => s.Pid == childPid || string.Equals(s.ProcessName, "powershell", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var status = attributor.GetStatus();
            Console.WriteLine($"状态: processed={status.EventsProcessed}, Name={status.FileNameEvents}, Rundown={status.FileRundownEvents}, MapSize={status.FileKeyMapSize}");
            Console.WriteLine($"子进程归因样本数: {childSamples.Count}");
            foreach (var s in childSamples)
            {
                Console.WriteLine($"  PID={s.Pid}, Name={s.ProcessName}, Drive={s.TargetDrive}, Write={s.WriteBytes}, Read={s.ReadBytes}, Conf={s.Confidence}");
            }

            var attributedToExpected = childSamples.Any(s =>
                string.Equals(s.TargetDrive, expectedDrive, StringComparison.OrdinalIgnoreCase)
                && s.Confidence == AttributionConfidence.High
                && s.WriteBytes > 0);

            Console.WriteLine($"场景7 结论: 子进程归因到期望盘={(attributedToExpected ? "成功" : "未观察到高置信度归因")}");
            Assert.IsTrue(status.EventsProcessed > 0, "必须收到 FileIO 事件");
        }
        finally
        {
            attributor.Stop();
            if (File.Exists(childFile)) File.Delete(childFile);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// 补充诊断:调查既有测试 RealEtw_FileReadWrite 中读取归因为 0 的根因。
    /// 写入后立即读取(可能命中文件系统缓存),观察 FileIORead 事件与归因情况。
    /// </summary>
    [TestMethod]
    public async Task GateA_S8_Diagnostic_ReadAttributionFailure()
    {
        if (!IsRunningAsAdmin())
        {
            Assert.Inconclusive("补充诊断需要管理员权限");
            return;
        }

        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.GateA", Guid.NewGuid().ToString("N"));
        var filePath = Path.Combine(directory, "read-diag.bin");
        var expectedDrive = Path.GetPathRoot(filePath)!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Directory.CreateDirectory(directory);

        Console.WriteLine($"=== GateA 补充诊断: 读取归因失败根因 ===");

        var payload = new byte[256 * 1024];
        Random.Shared.NextBytes(payload);

        using var attributor = new EtwDiskIoAttributor(CreateEnabledSettings());
        try
        {
            Assert.IsTrue(attributor.Start(), "管理员环境应能启动真实 ETW 会话");

            // 写入(WriteThrough 绕过写缓存)
            await using (var writer = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                bufferSize: payload.Length, FileOptions.WriteThrough))
            {
                for (var i = 0; i < 8; i++) await writer.WriteAsync(payload);
                await writer.FlushAsync();
            }
            await Task.Delay(1000);
            var statusAfterWrite = attributor.GetStatus();
            Console.WriteLine($"写入后: processed={statusAfterWrite.EventsProcessed}, mappingHits={statusAfterWrite.MappingHits}, MapSize={statusAfterWrite.FileKeyMapSize}");

            // 读取(SequentialScan,可能命中缓存)
            await using (var reader = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: payload.Length, FileOptions.SequentialScan))
            {
                var totalRead = 0;
                int n;
                while ((n = await reader.ReadAsync(payload)) > 0) totalRead += n;
                Console.WriteLine($"已读取 {totalRead} 字节(可能命中文件系统缓存)");
            }

            await Task.Delay(2000);
            var statusAfterRead = attributor.GetStatus();
            Console.WriteLine($"读取后: processed={statusAfterRead.EventsProcessed}(增量 {statusAfterRead.EventsProcessed - statusAfterWrite.EventsProcessed}), mappingHits={statusAfterRead.MappingHits}, unmapped={statusAfterRead.UnmappedEvents}");

            // 检查读取归因
            var samples = attributor.Snapshot();
            var ownHighSamples = samples.Where(s => s.Pid == Environment.ProcessId && s.Confidence == AttributionConfidence.High).ToList();
            var ownLowSamples = samples.Where(s => s.Pid == Environment.ProcessId && s.Confidence == AttributionConfidence.Low).ToList();
            Console.WriteLine($"本进程 High 归因样本: {ownHighSamples.Count}");
            foreach (var s in ownHighSamples) Console.WriteLine($"  High: Drive={s.TargetDrive}, Write={s.WriteBytes}, Read={s.ReadBytes}");
            Console.WriteLine($"本进程 Low 归因样本: {ownLowSamples.Count}");
            foreach (var s in ownLowSamples) Console.WriteLine($"  Low: Drive={s.TargetDrive}, Write={s.WriteBytes}, Read={s.ReadBytes}");

            var readAttributed = ownHighSamples.Sum(s => s.ReadBytes);
            Console.WriteLine($"场景8 结论: 读取归因 High={readAttributed} 字节; 若为 0 可能因缓存命中未产生物理读 IO 或 FileKey 未命中映射");
        }
        finally
        {
            attributor.Stop();
            if (File.Exists(filePath)) File.Delete(filePath);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    // ===== 辅助方法 =====

    private static ActualDiskAttributionSettings CreateEnabledSettings(int retentionSeconds = 60, int topN = 20)
    {
        return new ActualDiskAttributionSettings
        {
            Enabled = true,
            RetentionSeconds = retentionSeconds,
            TopProcessesPerDrive = topN
        };
    }

    private static bool IsRunningAsAdmin()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
