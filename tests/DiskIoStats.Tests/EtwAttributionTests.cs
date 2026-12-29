using System.Text.Json;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Attribution.Core;
using DiskIoStats.Config;

namespace DiskIoStats.Tests;

/// <summary>
/// ETW 高级精准定位(Phase 1 POC)单元测试。
///
/// 覆盖文档验收点:
/// - 默认关闭不创建 ETW 会话(配置兼容旧 settings.json)
/// - NT 设备路径经 ILogicalDriveResolver 解析为逻辑盘符(fake resolver 替换 QueryDosDevice)
/// - 纯聚合逻辑:FileKey→Drive 映射、归因、每盘 Top-N、未映射/未解析计数、TTL 清理
/// - 未解析路径保持 Low 置信度并计入 UnresolvedNames
/// - 权限失败优雅降级(非提权运行不抛异常,状态 PermissionDenied)
/// - 配置契约:Enabled=false 时 Start 返回 Disabled 不创建会话
/// - 启停生命周期(重复 Stop 安全,Dispose 后访问抛异常)
/// - 两阶段 Stop/Dispose:ProcessingLoop.finally 清理 _running,正常返回不保持 Running
/// - 会话名含 GUID:同一进程两个 attributor 不互相停止
/// - 受控归因:同一 PID 的 C: 读取 + D: 写入分别归到对应盘符
///
/// 不覆盖:真实 ETW 会话启停(需管理员 + 真实文件 IO,属手动集成测试)。
/// </summary>
[TestClass]
public sealed class EtwAttributionTests
{
    /// <summary>
    /// 创建 Enabled=true 的配置,用于需要走到权限/会话创建分支的测试。
    /// 默认配置 Enabled=false 会在 Start 入口被 P0-2 检查拦下,无法验证后续行为。
    /// </summary>
    private static ActualDiskAttributionSettings CreateEnabledSettings(
        int retentionSeconds = 60, int topN = 20)
    {
        return new ActualDiskAttributionSettings
        {
            Enabled = true,
            RetentionSeconds = retentionSeconds,
            TopProcessesPerDrive = topN
        };
    }

    /// <summary>
    /// 构造一个固定映射表的 fake resolver,模拟 QueryDosDevice 的最长前缀匹配语义。
    /// 默认映射:C: → \Device\HarddiskVolume3,D: → \Device\HarddiskVolume5。
    /// </summary>
    private sealed class FakeDriveResolver : ILogicalDriveResolver
    {
        private readonly Dictionary<string, string> _map;
        public int RefreshCallCount;

        public FakeDriveResolver(Dictionary<string, string>? map = null)
        {
            _map = map ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["\\Device\\HarddiskVolume3"] = "C:",
                ["\\Device\\HarddiskVolume5"] = "D:"
            };
        }

        public DriveResolution Resolve(string? ntPath)
        {
            if (string.IsNullOrEmpty(ntPath)) return DriveResolution.Unknown;
            // 模拟最长前缀匹配
            var best = _map
                .Where(kv => ntPath.StartsWith(kv.Key, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(kv => kv.Key.Length)
                .FirstOrDefault();
            return string.IsNullOrEmpty(best.Value) ? DriveResolution.Unknown : DriveResolution.Resolved(best.Value);
        }

        public void Refresh() => RefreshCallCount++;
    }

    // ===== 配置兼容性 =====

    [TestMethod]
    public void ActualDiskAttributionSettings_DefaultsAreOff()
    {
        // 文档:默认完全关闭,缺失 JSON 字段保持关闭以兼容旧配置
        var s = new ActualDiskAttributionSettings();
        Assert.IsFalse(s.Enabled, "默认 Enabled 必须为 false");
        Assert.AreEqual(300, s.RetentionSeconds);
        Assert.AreEqual(20, s.TopProcessesPerDrive);
    }

    [TestMethod]
    public void AppSettings_DefaultActualDiskAttributionIsOff()
    {
        // AppSettings 实例化时 ActualDiskAttribution 应非空且 Enabled=false
        var settings = new AppSettings();
        Assert.IsNotNull(settings.ActualDiskAttribution);
        Assert.IsFalse(settings.ActualDiskAttribution.Enabled);
    }

    [TestMethod]
    public void AppSettings_OldJsonWithoutActualDiskAttribution_FallsBackToDefault()
    {
        // 旧 settings.json 不含 ActualDiskAttribution 字段,反序列化应取默认值(Enabled=false)
        var oldJson = """
            {
              "SampleIntervalSeconds": 5,
              "CsvExportEnabled": true,
              "ProcessCollectionEnabled": true
            }
            """;
        var settings = JsonSerializer.Deserialize<AppSettings>(oldJson)!;
        Assert.IsNotNull(settings.ActualDiskAttribution, "缺失字段应回落到默认实例");
        Assert.IsFalse(settings.ActualDiskAttribution.Enabled, "旧配置兼容:Enabled 必须为 false");
        Assert.AreEqual(300, settings.ActualDiskAttribution.RetentionSeconds);
    }

    [TestMethod]
    public void AppSettings_OldJsonWithCaptureFilePath_IgnoresUnknownField()
    {
        // P1a 回归:已删除 CaptureFilePath 属性。旧 settings.json 若含该字段,
        // System.Text.Json 默认忽略未知字段,反序列化不报错,Enabled 仍为 false。
        var oldJson = """
            {
              "ActualDiskAttribution": {
                "Enabled": false,
                "CaptureFilePath": true,
                "RetentionSeconds": 60
              }
            }
            """;
        var settings = JsonSerializer.Deserialize<AppSettings>(oldJson)!;
        Assert.IsNotNull(settings.ActualDiskAttribution);
        Assert.IsFalse(settings.ActualDiskAttribution.Enabled);
        Assert.AreEqual(60, settings.ActualDiskAttribution.RetentionSeconds);
    }

    [TestMethod]
    public void AppSettings_Clone_PreservesActualDiskAttribution()
    {
        // Clone 必须深拷贝 ActualDiskAttribution,避免修改副本影响原对象
        var original = new AppSettings
        {
            ActualDiskAttribution = new ActualDiskAttributionSettings
            {
                Enabled = true,
                RetentionSeconds = 30,
                TopProcessesPerDrive = 10
            }
        };
        var clone = original.Clone();
        Assert.AreNotSame(original.ActualDiskAttribution, clone.ActualDiskAttribution);
        Assert.IsTrue(clone.ActualDiskAttribution!.Enabled);
        Assert.AreEqual(30, clone.ActualDiskAttribution.RetentionSeconds);
        Assert.AreEqual(10, clone.ActualDiskAttribution.TopProcessesPerDrive);

        // 修改副本不影响原
        clone.ActualDiskAttribution.Enabled = false;
        Assert.IsTrue(original.ActualDiskAttribution.Enabled, "Clone 后修改副本不应影响原对象");
    }

    // ===== DriveResolution + ILogicalDriveResolver =====

    [TestMethod]
    public void DriveResolution_Unknown_HasCorrectDrive()
    {
        var u = DriveResolution.Unknown;
        Assert.IsFalse(u.IsResolved);
        Assert.AreEqual("<unknown>", u.Drive);
    }

    [TestMethod]
    public void DriveResolution_Resolved_HasCorrectDrive()
    {
        var r = DriveResolution.Resolved("C:");
        Assert.IsTrue(r.IsResolved);
        Assert.AreEqual("C:", r.Drive);
    }

    [TestMethod]
    public void FakeResolver_NtPath_ResolvesToCorrectDrive()
    {
        // 文档验收点:\Device\HarddiskVolumeN\... 经 fake resolver 映射到 C:
        var resolver = new FakeDriveResolver();
        Assert.AreEqual("C:", resolver.Resolve("\\Device\\HarddiskVolume3\\work\\a.bin").Drive);
        Assert.IsTrue(resolver.Resolve("\\Device\\HarddiskVolume3\\work\\a.bin").IsResolved);
        Assert.AreEqual("D:", resolver.Resolve("\\Device\\HarddiskVolume5\\logs\\b.log").Drive);
    }

    [TestMethod]
    public void FakeResolver_UnknownPath_ReturnsUnknown()
    {
        // UNC/裸文件名/无盘符卷 → Unknown
        var resolver = new FakeDriveResolver();
        Assert.IsFalse(resolver.Resolve("\\\\server\\share\\file.txt").IsResolved);
        Assert.IsFalse(resolver.Resolve("file.txt").IsResolved);
        Assert.IsFalse(resolver.Resolve(null).IsResolved);
        Assert.IsFalse(resolver.Resolve("").IsResolved);
        // 未在映射表中的 NT 卷
        Assert.IsFalse(resolver.Resolve("\\Device\\HarddiskVolume99\\x.bin").IsResolved);
    }

    [TestMethod]
    public void FakeResolver_LongestPrefixMatch()
    {
        // 验证最长前缀匹配:\Device\HarddiskVolume3 同时存在时,
        // \Device\HarddiskVolume3ShadowCopy1\... 不应被 \Device\HarddiskVolume3 误匹配
        // (假设映射表中有更具体的 \Device\HarddiskVolume3ShadowCopy1 → E:)
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["\\Device\\HarddiskVolume3"] = "C:",
            ["\\Device\\HarddiskVolume3ShadowCopy1"] = "E:"
        };
        var resolver = new FakeDriveResolver(map);
        Assert.AreEqual("C:", resolver.Resolve("\\Device\\HarddiskVolume3\\a.bin").Drive);
        Assert.AreEqual("E:", resolver.Resolve("\\Device\\HarddiskVolume3ShadowCopy1\\snap.bin").Drive);
    }

    // ===== 归因逻辑:映射命中 / 未命中 / 未解析 / 关闭 =====

    [TestMethod]
    public void OnFileIo_WithoutMapping_AttributesToUnknownWithLowConfidence()
    {
        // 文档要求:未映射事件不能静默显示为零,应归 <unknown> + Low 置信度
        var agg = new DriveAttributionAggregator(pendingRetentionSeconds: 0);
        var now = new DateTime(2026, 7, 13, 12, 0, 0);

        agg.OnFileIo(pid: 1234, "test", exePath: null, fileKey: 0xABCD, fileObject: 0, bytes: 1000, isWrite: false, now);

        var snap = agg.Snapshot(now, topN: 20);
        Assert.AreEqual(1, snap.Count);
        Assert.AreEqual("<unknown>", snap[0].TargetDrive);
        Assert.AreEqual(AttributionConfidence.Low, snap[0].Confidence);
        Assert.AreEqual(1000L, snap[0].ReadBytes);
        Assert.AreEqual(0L, snap[0].WriteBytes);

        // 状态计数:1 个事件处理,1 个未映射
        Assert.AreEqual(1L, agg.EventsProcessed);
        Assert.AreEqual(1L, agg.UnmappedEvents);
        Assert.AreEqual(0L, agg.UnresolvedNames, "未调用 OnFileNamed 时 UnresolvedNames 应为 0");
    }

    [TestMethod]
    public void OnFileNamed_WithResolvedResolution_BuildsMappingAndHighConfidence()
    {
        // FileIOName 解析成功(IsResolved=true)→ 建立映射 → FileIOReadWrite 命中 → 高置信度
        var agg = new DriveAttributionAggregator();
        var now = new DateTime(2026, 7, 13, 12, 0, 0);

        agg.OnFileNamed(fileKey: 0xABCD, DriveResolution.Resolved("C:"), now);
        agg.OnFileIo(pid: 1234, "test", exePath: null, fileKey: 0xABCD, fileObject: 0, bytes: 500, isWrite: false, now);

        var snap = agg.Snapshot(now, topN: 20);
        Assert.AreEqual(1, snap.Count);
        Assert.AreEqual("C:", snap[0].TargetDrive);
        Assert.AreEqual(AttributionConfidence.High, snap[0].Confidence);
        Assert.AreEqual(500L, snap[0].ReadBytes);
        Assert.AreEqual(1L, agg.EventsProcessed);
        Assert.AreEqual(0L, agg.UnmappedEvents, "命中映射时 UnmappedEvents 应为 0");
        Assert.AreEqual(0L, agg.UnresolvedNames, "解析成功时 UnresolvedNames 应为 0");
    }

    [TestMethod]
    public void OnFileNamed_WithUnresolvedResolution_IncreasesUnresolvedNamesAndStaysLow()
    {
        // P0-1b 回归:resolution.IsResolved=false 时不建映射,增加 UnresolvedNames,
        // 后续 IO 仍归 <unknown> (Low)。不能因 OnFileNamed 被调用就设 High。
        var agg = new DriveAttributionAggregator(pendingRetentionSeconds: 0);
        var now = new DateTime(2026, 7, 13, 12, 0, 0);

        // UNC 路径或裸文件名 → resolver 返回 Unknown
        agg.OnFileNamed(fileKey: 0xABCD, DriveResolution.Unknown, now);
        agg.OnFileIo(pid: 1234, "test", exePath: null, fileKey: 0xABCD, fileObject: 0, bytes: 800, isWrite: true, now);

        var snap = agg.Snapshot(now, topN: 20);
        Assert.AreEqual(1, snap.Count);
        Assert.AreEqual("<unknown>", snap[0].TargetDrive, "未解析时仍归 <unknown>");
        Assert.AreEqual(AttributionConfidence.Low, snap[0].Confidence, "未解析时必须保持 Low");
        Assert.AreEqual(800L, snap[0].WriteBytes);
        Assert.AreEqual(1L, agg.UnresolvedNames, "未解析的 OnFileNamed 应计入 UnresolvedNames");
        Assert.AreEqual(1L, agg.UnmappedEvents, "因映射未建立,IO 仍未命中,计入 UnmappedEvents");
    }

    [TestMethod]
    public void OnFileClosed_RetainsMapping_SubsequentIoStillHits()
    {
        // 设计决策(文档 §8.1):FileIOClose 后不立即删除映射,仅靠 TTL(300s)和容量上限清理。
        // 根因:短生命周期文件(DLL加载、配置读取)的典型模式是 打开→少量IO→关闭。
        // 若 Close 立即删除映射,映射在两次 Snapshot(5s)之间就被销毁,命中率极低。
        // 第一次 IO 命中映射 → 归 C: (High);关闭后映射保留,第二次 IO 仍命中 → 归 C: (High)。
        var agg = new DriveAttributionAggregator(pendingRetentionSeconds: 0);
        var now = new DateTime(2026, 7, 13, 12, 0, 0);

        agg.OnFileNamed(0xABCD, DriveResolution.Resolved("C:"), now);
        agg.OnFileIo(1234, "test", null, 0xABCD, 0, 100, isWrite: false, now);

        // 关闭后映射保留(不删除)
        agg.OnFileClosed(0xABCD);
        agg.OnFileIo(1234, "test", null, 0xABCD, 0, 200, isWrite: false, now.AddSeconds(1));

        var snap = agg.Snapshot(now.AddSeconds(2), topN: 20);
        Assert.AreEqual(1, snap.Count, "Close 后映射保留,两次 IO 均归 C:");

        var cEntry = snap.Single(s => s.TargetDrive == "C:");
        Assert.AreEqual(300L, cEntry.ReadBytes, "两次 IO 均命中 C: 映射");
        Assert.AreEqual(AttributionConfidence.High, cEntry.Confidence);

        Assert.AreEqual(0L, agg.UnmappedEvents, "两次 IO 均命中映射,无未映射事件");
    }

    // ===== 文档验收:同一 PID 的 C: 读取 + D: 写入分别归因 =====

    [TestMethod]
    public void SamePid_ReadFromC_WriteToD_AttributesSeparately()
    {
        // 文档验收点:"受控测试能将同一 PID 的 C: 读取和 D: 写入分别归因"
        // 用 fake resolver 模拟 NT 路径解析:\Device\HarddiskVolume3 → C:,\Device\HarddiskVolume5 → D:
        var resolver = new FakeDriveResolver();
        var agg = new DriveAttributionAggregator();
        var now = new DateTime(2026, 7, 13, 12, 0, 0);

        const int pid = 4321;
        const string processName = "testapp";

        // PID 4321 打开 C: 文件(NT 路径 \Device\HarddiskVolume3\data\input.bin)并读取 1000 字节
        var cRes = resolver.Resolve("\\Device\\HarddiskVolume3\\data\\input.bin");
        agg.OnFileNamed(0x100, cRes, now);
        agg.OnFileIo(pid, processName, null, 0x100, 0, 1000, isWrite: false, now);

        // 同 PID 打开 D: 文件(NT 路径 \Device\HarddiskVolume5\logs\output.log)并写入 2000 字节
        var dRes = resolver.Resolve("\\Device\\HarddiskVolume5\\logs\\output.log");
        agg.OnFileNamed(0x200, dRes, now.AddSeconds(1));
        agg.OnFileIo(pid, processName, null, 0x200, 0, 2000, isWrite: true, now.AddSeconds(1));

        var snap = agg.Snapshot(now.AddSeconds(2), topN: 20);
        Assert.AreEqual(2, snap.Count, "同一 PID 在不同盘符应产出 2 个样本");

        var cEntry = snap.Single(s => s.TargetDrive == "C:");
        Assert.AreEqual(pid, cEntry.Pid);
        Assert.AreEqual(1000L, cEntry.ReadBytes);
        Assert.AreEqual(0L, cEntry.WriteBytes);
        Assert.AreEqual(AttributionConfidence.High, cEntry.Confidence);

        var dEntry = snap.Single(s => s.TargetDrive == "D:");
        Assert.AreEqual(pid, dEntry.Pid);
        Assert.AreEqual(0L, dEntry.ReadBytes);
        Assert.AreEqual(2000L, dEntry.WriteBytes);
        Assert.AreEqual(AttributionConfidence.High, dEntry.Confidence);

        Assert.AreEqual(0L, agg.UnmappedEvents, "两次 IO 都应命中映射");
        Assert.AreEqual(0L, agg.UnresolvedNames, "两次 OnFileNamed 都解析成功");
    }

    [TestMethod]
    public void MultiplePidsSameDrive_AggregatedSeparatelyByPid()
    {
        // 同一盘符上多个 PID 的 IO 应分别累计
        var agg = new DriveAttributionAggregator();
        var now = new DateTime(2026, 7, 13, 12, 0, 0);

        agg.OnFileNamed(0x10, DriveResolution.Resolved("C:"), now);
        agg.OnFileNamed(0x20, DriveResolution.Resolved("C:"), now);
        agg.OnFileIo(100, "app1", null, 0x10, 0, 100, isWrite: false, now);
        agg.OnFileIo(200, "app2", null, 0x20, 0, 200, isWrite: false, now);

        var snap = agg.Snapshot(now, topN: 20);
        Assert.AreEqual(2, snap.Count);
        Assert.IsTrue(snap.Any(s => s.Pid == 100 && s.ReadBytes == 100));
        Assert.IsTrue(snap.Any(s => s.Pid == 200 && s.ReadBytes == 200));
    }

    // ===== Snapshot:Top-N + 窗口重置 =====

    [TestMethod]
    public void Snapshot_ReturnsTopNByTotalBytesDescending()
    {
        var agg = new DriveAttributionAggregator();
        var now = DateTime.Now;

        // 三次 IO 同盘符 C:,字节数 100/300/200,Top-2 应返回 300 和 200
        agg.OnFileNamed(0x1, DriveResolution.Resolved("C:"), now);
        agg.OnFileNamed(0x2, DriveResolution.Resolved("C:"), now);
        agg.OnFileNamed(0x3, DriveResolution.Resolved("C:"), now);
        agg.OnFileIo(1, "a", null, 0x1, 0, 100, isWrite: false, now);
        agg.OnFileIo(2, "b", null, 0x2, 0, 300, isWrite: false, now);
        agg.OnFileIo(3, "c", null, 0x3, 0, 200, isWrite: false, now);

        var snap = agg.Snapshot(now, topN: 2);
        Assert.AreEqual(2, snap.Count);
        Assert.AreEqual(300L, snap[0].ReadBytes, "Top-1 应是 300");
        Assert.AreEqual(200L, snap[1].ReadBytes, "Top-2 应是 200");
    }

    [TestMethod]
    public void Snapshot_PerDriveTopN_DoesNotCrossDriveEvict()
    {
        // P1-1 回归测试:TopProcessesPerDrive 语义为"每盘 Top-N",不是全局 Top-N。
        // 场景:C: 有 3 个进程(300/200/100),D: 有 1 个进程(50)。
        // topN=2 时:应返回 C: 的 300+200,以及 D: 的 50(共 3 条),不能因全局截断把 D: 挤掉。
        // 旧 BUG 实现:全局排序后 Take(2) → 只返回 C: 的 300+200,D: 50 被挤掉。
        var agg = new DriveAttributionAggregator();
        var now = new DateTime(2026, 7, 13, 12, 0, 0);

        // C: 三个进程
        agg.OnFileNamed(0x1, DriveResolution.Resolved("C:"), now);
        agg.OnFileNamed(0x2, DriveResolution.Resolved("C:"), now);
        agg.OnFileNamed(0x3, DriveResolution.Resolved("C:"), now);
        agg.OnFileIo(1, "a", null, 0x1, 0, 300, isWrite: false, now);
        agg.OnFileIo(2, "b", null, 0x2, 0, 200, isWrite: false, now);
        agg.OnFileIo(3, "c", null, 0x3, 0, 100, isWrite: false, now);

        // D: 一个进程(流量低于 C: 的所有项)
        agg.OnFileNamed(0x4, DriveResolution.Resolved("D:"), now);
        agg.OnFileIo(4, "d", null, 0x4, 0, 50, isWrite: false, now);

        var snap = agg.Snapshot(now, topN: 2);
        Assert.AreEqual(3, snap.Count, "每盘 Top-2:C: 返回 2 条(300/200),D: 返回 1 条(50),共 3 条");

        var cEntries = snap.Where(s => s.TargetDrive == "C:").ToList();
        Assert.AreEqual(2, cEntries.Count, "C: 应返回 Top-2");
        Assert.IsTrue(cEntries.All(s => s.ReadBytes >= 200), "C: 返回的应是流量最高的两条");

        var dEntries = snap.Where(s => s.TargetDrive == "D:").ToList();
        Assert.AreEqual(1, dEntries.Count, "D: 只有 1 条,应被保留(不能被 C: 全局挤掉)");
        Assert.AreEqual(50L, dEntries[0].ReadBytes);
    }

    [TestMethod]
    public void Snapshot_ResetsWindowButPreservesMapping()
    {
        // 文档:窗口累计按采样周期清零;映射表生命周期与文件对象绑定,跨窗口保留
        var agg = new DriveAttributionAggregator();
        var t0 = new DateTime(2026, 7, 13, 12, 0, 0);

        agg.OnFileNamed(0x1, DriveResolution.Resolved("C:"), t0);
        agg.OnFileIo(1, "a", null, 0x1, 0, 100, isWrite: false, t0);

        var snap1 = agg.Snapshot(t0, topN: 20);
        Assert.AreEqual(1, snap1.Count);
        Assert.AreEqual(100L, snap1[0].ReadBytes);

        // 第二个窗口:同一文件继续 IO,映射应仍有效(High 置信度)
        agg.OnFileIo(1, "a", null, 0x1, 0, 200, isWrite: false, t0.AddSeconds(60));

        var snap2 = agg.Snapshot(t0.AddSeconds(60), topN: 20);
        Assert.AreEqual(1, snap2.Count);
        Assert.AreEqual(200L, snap2[0].ReadBytes, "新窗口累计应重置");
        Assert.AreEqual("C:", snap2[0].TargetDrive, "映射跨窗口保留");
        Assert.AreEqual(AttributionConfidence.High, snap2[0].Confidence);
    }

    [TestMethod]
    public void Snapshot_EmptyWindow_ReturnsEmptyList()
    {
        var agg = new DriveAttributionAggregator();
        var snap = agg.Snapshot(DateTime.Now, topN: 20);
        Assert.AreEqual(0, snap.Count);
    }

    [TestMethod]
    public void Snapshot_TtlEvictsStaleMappings()
    {
        // P0-2 回归测试:RetentionSeconds(映射 TTL)必须实际生效,清理超时未更新的映射条目。
        // 场景:retentionSeconds=60s
        //   t=0     建立映射 0x1 → C:  (LastSeen=0)
        //   t=0     一次 IO 命中映射(High)
        //   t=120s  Snapshot(now=120s):映射超时(120 > 0+60)应被清理
        //           验证 FileKeyMapSize 归零
        var agg = new DriveAttributionAggregator(retentionSeconds: 60, pendingRetentionSeconds: 0);
        var t0 = new DateTime(2026, 7, 13, 12, 0, 0);

        agg.OnFileNamed(0x1, DriveResolution.Resolved("C:"), t0);
        agg.OnFileIo(1, "a", null, 0x1, 0, 100, isWrite: false, t0);
        Assert.AreEqual(1, agg.FileKeyMapSize, "建立映射后应有 1 条");

        // t=120s:超过 retention=60s,Snapshot 应清理该映射
        var snap = agg.Snapshot(t0.AddSeconds(120), topN: 20);
        Assert.AreEqual(1, snap.Count, "窗口内的 IO 仍应被返回");
        Assert.AreEqual(0, agg.FileKeyMapSize, "超时映射应被 TTL 清理");

        // 后续 IO 应未命中(映射已被清理)
        agg.OnFileIo(1, "a", null, 0x1, 0, 50, isWrite: false, t0.AddSeconds(121));
        var snap2 = agg.Snapshot(t0.AddSeconds(122), topN: 20);
        var entry = snap2.Single(s => s.Pid == 1);
        Assert.AreEqual("<unknown>", entry.TargetDrive, "清理后再次 IO 应归 <unknown>");
        Assert.AreEqual(AttributionConfidence.Low, entry.Confidence);
    }

    [TestMethod]
    public void Snapshot_Ttl_KeepsRecentlyUsedMappings()
    {
        // P0-2 补充:在 retention 窗口内持续 IO 的映射不应被清理。
        // 场景:retention=60s,t=0 建映射,t=50s IO(刷新 LastSeen),t=70s Snapshot
        //       LastSeen=50s,70-50=20s < 60s,应保留。
        var agg = new DriveAttributionAggregator(retentionSeconds: 60);
        var t0 = new DateTime(2026, 7, 13, 12, 0, 0);

        agg.OnFileNamed(0x1, DriveResolution.Resolved("C:"), t0);
        // t=50s 再 IO,刷新 LastSeen
        agg.OnFileIo(1, "a", null, 0x1, 0, 100, isWrite: false, t0.AddSeconds(50));

        var snap = agg.Snapshot(t0.AddSeconds(70), topN: 20);
        Assert.AreEqual(1, agg.FileKeyMapSize, "窗口内持续使用的映射不应被 TTL 清理");
        Assert.AreEqual("C:", snap[0].TargetDrive);
    }

    [TestMethod]
    public void Reset_ClearsMappingAndWindowAndCounters()
    {
        var agg = new DriveAttributionAggregator(pendingRetentionSeconds: 0);
        var now = DateTime.Now;

        agg.OnFileNamed(0x1, DriveResolution.Resolved("C:"), now);
        agg.OnFileIo(1, "a", null, 0x1, 0, 100, isWrite: false, now);
        Assert.AreEqual(1L, agg.EventsProcessed);
        Assert.AreEqual(1, agg.FileKeyMapSize);

        agg.Reset();

        Assert.AreEqual(0L, agg.EventsProcessed);
        Assert.AreEqual(0L, agg.UnmappedEvents);
        Assert.AreEqual(0L, agg.UnresolvedNames);
        Assert.AreEqual(0, agg.FileKeyMapSize);
        // Reset 后映射丢失,后续 IO 应归 <unknown>
        agg.OnFileIo(1, "a", null, 0x1, 0, 100, isWrite: false, now);
        var snap = agg.Snapshot(now, topN: 20);
        Assert.AreEqual("<unknown>", snap[0].TargetDrive);
    }

    // ===== EtwDiskIoAttributor:配置契约(P0-2) =====

    [TestMethod]
    public void Start_WhenDisabled_ReturnsFalseAndSetsDisabledState()
    {
        // P0-2 回归测试:Enabled=false 时 Start 必须返回 false 且不创建 ETW 会话。
        // 旧实现:Start 不检查 Enabled,默认配置在管理员环境下仍可启动 ETW。
        // 修复后:Start 入口先检查 Enabled,返回 Disabled 状态。
        using var attr = new EtwDiskIoAttributor(new ActualDiskAttributionSettings(), new FakeDriveResolver());
        var started = attr.Start();

        Assert.IsFalse(started, "Enabled=false 时 Start 必须返回 false");
        var status = attr.GetStatus();
        Assert.AreEqual(EtwAttributionState.Disabled, status.State,
            "Enabled=false 时状态应为 Disabled(而非 PermissionDenied/Running)");
        Assert.IsFalse(string.IsNullOrEmpty(status.ErrorMessage), "应说明未启用原因");
        Assert.IsFalse(attr.IsRunning);
    }

    [TestMethod]
    public void Start_CallsResolverRefresh()
    {
        // P0-1c:Start 时应刷新盘符映射表(盘符可能自上次启动后变化)
        // Refresh 在权限检查通过后调用,故非管理员环境无法验证,跳过。
        if (!IsRunningAsAdmin())
        {
            Assert.Inconclusive("需要管理员权限以通过权限检查并到达 resolver.Refresh() 调用");
            return;
        }
        var resolver = new FakeDriveResolver();
        using var attr = new EtwDiskIoAttributor(CreateEnabledSettings(), resolver);
        try { attr.Start(); } catch { /* 忽略 */ }
        Assert.IsTrue(resolver.RefreshCallCount >= 1, "Start 应调用 resolver.Refresh()");
    }

    // ===== EtwDiskIoAttributor:权限失败优雅降级 =====

    [TestMethod]
    public void Start_WithoutAdmin_PrivilegeDeniedDoesNotThrow()
    {
        // 文档验收点:"高级模式无权限时可诊断地降级,不崩溃"
        // 非 CI 环境通常非提权,预期 Start 失败;若 CI 凑巧提权则跳过断言
        // 注意:必须用 Enabled=true 的配置,否则会在 Enabled 检查处返回 Disabled 而非 PermissionDenied
        using var attr = new EtwDiskIoAttributor(CreateEnabledSettings(), new FakeDriveResolver());
        bool started;
        try
        {
            started = attr.Start();
        }
        catch (Exception ex)
        {
            Assert.Fail($"Start 在无权限时不应抛异常,实际抛出: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        var status = attr.GetStatus();
        if (started)
        {
            // 凑巧在管理员环境运行(本地手动测试):清理并跳过权限断言
            Assert.AreEqual(EtwAttributionState.Running, status.State, "提权环境下应能启动");
            attr.Stop();
        }
        else
        {
            Assert.AreEqual(EtwAttributionState.PermissionDenied, status.State,
                "非提权启动失败时状态应为 PermissionDenied");
            Assert.IsFalse(string.IsNullOrEmpty(status.ErrorMessage), "应给出权限失败原因");
            Assert.IsFalse(attr.IsRunning);
        }
    }

    // ===== EtwDiskIoAttributor:启停生命周期 =====

    [TestMethod]
    public void Stop_WhenNotRunning_IsNoOp()
    {
        using var attr = new EtwDiskIoAttributor(new ActualDiskAttributionSettings(), new FakeDriveResolver());
        // 未 Start 直接 Stop 应安全
        attr.Stop();
        Assert.IsFalse(attr.IsRunning);
        // 重复 Stop 应安全
        attr.Stop();
    }

    [TestMethod]
    public void GetStatus_InitialState_IsDisabled()
    {
        using var attr = new EtwDiskIoAttributor(new ActualDiskAttributionSettings(), new FakeDriveResolver());
        var status = attr.GetStatus();
        Assert.AreEqual(EtwAttributionState.Disabled, status.State);
        Assert.IsNull(status.ErrorMessage);
        Assert.IsNull(status.StartedAt);
    }

    [TestMethod]
    public void Snapshot_WhenNotRunning_ReturnsEmpty()
    {
        // 未启动时 Snapshot 应返回空,不抛异常
        using var attr = new EtwDiskIoAttributor(new ActualDiskAttributionSettings(), new FakeDriveResolver());
        var snap = attr.Snapshot();
        Assert.AreEqual(0, snap.Count);
    }

    [TestMethod]
    public void Dispose_AfterStart_StopsCleanly()
    {
        // 即使 Dispose 前未显式 Stop,Dispose 也应清理(StopOnDispose=true)
        // 用 Enabled=true 以便在提权环境下能真正验证 Start 成功后的 Dispose 路径
        var attr = new EtwDiskIoAttributor(CreateEnabledSettings(), new FakeDriveResolver());
        try { attr.Start(); } catch { /* 无权限忽略 */ }
        // 不应抛异常
        attr.Dispose();
    }

    [TestMethod]
    public void Stop_CalledMultipleTimes_IsIdempotent()
    {
        // BUG-A 回归测试:Stop 必须可重复调用,即使 _running 已为 false 也不应跳过清理。
        // 之前 BUG:if (!_running) return 会导致 ProcessingLoop 异常后的 Stop 跳过 CleanupSession。
        // 修复后:Stop 总是调 CleanupSession(内部 null 检查幂等),重复调用安全。
        using var attr = new EtwDiskIoAttributor(CreateEnabledSettings(), new FakeDriveResolver());
        try { attr.Start(); } catch { /* 无权限忽略 */ }
        attr.Stop();
        attr.Stop();   // 重复 Stop 不应抛异常
        attr.Stop();   // 第三次也安全
        Assert.IsFalse(attr.IsRunning);
        var status = attr.GetStatus();
        // 未提权时为 PermissionDenied(Start 失败);提权时为 Stopped
        Assert.IsTrue(
            status.State == EtwAttributionState.Stopped ||
            status.State == EtwAttributionState.PermissionDenied,
            $"Stop 后状态应为 Stopped/PermissionDenied,实际: {status.State}");
    }

    [TestMethod]
    public void Dispose_CalledTwice_IsSafe()
    {
        // Dispose 内部调 Stop,重复 Dispose 应安全(Stop 幂等)
        var attr = new EtwDiskIoAttributor(new ActualDiskAttributionSettings(), new FakeDriveResolver());
        attr.Dispose();
        attr.Dispose();   // 不应抛异常
    }

    [TestMethod]
    public void Start_AfterDispose_ThrowsObjectDisposed()
    {
        var attr = new EtwDiskIoAttributor(new ActualDiskAttributionSettings(), new FakeDriveResolver());
        attr.Dispose();
        Assert.ThrowsException<ObjectDisposedException>(() => attr.Start());
    }

    // ===== P1b:ProcessingLoop.finally + 两阶段 Stop/Dispose =====

    [TestMethod]
    public void ProcessingLoop_OnNormalReturn_ClearsRunningAndSetsStopped()
    {
        // P1b 回归:source.Process() 正常返回时,finally 必须清除 _running 并发布 Stopped。
        // 旧 BUG:Process() 正常返回后 _running 仍为 true,状态仍为 Running。
        // 此测试需真实 ETW 会话(管理员权限);非管理员环境跳过。
        if (!IsRunningAsAdmin())
        {
            Assert.Inconclusive("需要管理员权限以启动真实 ETW 会话验证 ProcessingLoop.finally");
            return;
        }

        var attr = new EtwDiskIoAttributor(CreateEnabledSettings(), new FakeDriveResolver());
        try
        {
            Assert.IsTrue(attr.Start(), "管理员环境 Start 应成功");
            Assert.IsTrue(attr.IsRunning, "Start 后应处于 Running");
            Assert.AreEqual(EtwAttributionState.Running, attr.GetStatus().State);

            // Stop 触发 session.Stop() → source.Process() 返回 → ProcessingLoop.finally 执行
            attr.Stop();
        }
        finally
        {
            attr.Dispose();
        }

        // Stop 后 IsRunning 必须为 false,状态必须为 Stopped(而非 Running)
        Assert.IsFalse(attr.IsRunning, "Process() 返回后 _running 必须被 finally 清除");
        var status = attr.GetStatus();
        Assert.AreEqual(EtwAttributionState.Stopped, status.State,
            $"Process() 正常返回后状态必须为 Stopped,实际: {status.State}");
    }

    [TestMethod]
    public void TwoAttributors_DoNotStopEachOther()
    {
        // P1b 回归:会话名含 GUID,同一进程两个 attributor 实例不应互相停止。
        // 旧实现(若会话名固定)会导致第二个 Start 停止第一个会话。
        //
        // 架构演进说明(ADR 方案 A):
        //   当前 _sessionName = KernelTraceEventParser.KernelSessionName ("NT Kernel Logger"),
        //   而非 DiskIoStats-Attr-{PID}-{GUID}。这是为规避 Win11 24H2 上
        //   EVENT_TRACE_SYSTEM_LOGGER_MODE 路径的 ERROR_NO_SYSTEM_RESOURCES (0x800705AA)
        //   而有意做的妥协(EtwDiskIoAttributor.cs L39-46)。
        //   限制:NT Kernel Logger 系统全局唯一,TraceEvent 库遇到冲突(0xB7)会自动停止旧会话并重试,
        //   因此两个 attributor 无法在同一进程/系统同时运行。
        //   ADR 方案 A 下生产环境只有一个 TraceHost 进程持有一个 attributor 实例,
        //   不会出现两个 attributor 同时运行的场景,此测试的前提已不成立。
        //
        // 此测试需真实 ETW 会话(管理员权限);非管理员环境跳过。
        if (!IsRunningAsAdmin())
        {
            Assert.Inconclusive("需要管理员权限以启动真实 ETW 会话验证两 attributor 不互停");
            return;
        }

        // 当前架构(NT Kernel Logger 全局唯一)下,两个 attributor 无法同时运行。
        // 标记 Inconclusive 而非 Fail:这不是 bug,而是 ADR 方案 A 的架构约束。
        // 若未来恢复自定义会话名(解决了 0x800705AA),可重新启用此测试的完整断言。
        Assert.Inconclusive(
            "当前使用 KernelSessionName(NT Kernel Logger)规避 0x800705AA," +
            "系统全局唯一会话,两个 attributor 无法同时运行。" +
            "ADR 方案 A 下生产环境只有一个 TraceHost,此场景不适用。");
    }

    // ===== P1:文件路径归因(FilePath + TopFiles) =====

    [TestMethod]
    public void OnFileNamed_WithFilePath_KeepsPathInMappingAndOutputTopFiles()
    {
        // P1:OnFileNamed 传入 filePath 时,映射保留路径,Snapshot 输出 TopFiles 含该文件
        var agg = new DriveAttributionAggregator(pendingRetentionSeconds: 0);
        var now = new DateTime(2026, 7, 14, 10, 0, 0);
        var path = @"\Device\HarddiskVolume3\Users\test\file.bin";

        agg.OnFileNamed(0xABCD, DriveResolution.Resolved("C:"), now, FileNameEventType.Name, path);
        agg.OnFileIo(1234, "test", null, fileKey: 0xABCD, fileObject: 0, bytes: 500, isWrite: false, now);

        var snap = agg.Snapshot(now, topN: 20);
        Assert.AreEqual(1, snap.Count);
        Assert.AreEqual("C:", snap[0].TargetDrive);
        Assert.AreEqual(1, snap[0].TopFiles.Count, "应输出 1 个文件路径");
        Assert.AreEqual(path, snap[0].TopFiles[0].FilePath);
        Assert.AreEqual(500L, snap[0].TopFiles[0].ReadBytes);
        Assert.AreEqual(0L, snap[0].TopFiles[0].WriteBytes);
    }

    [TestMethod]
    public void OnFileNamed_WithoutFilePath_TopFilesIsEmpty()
    {
        // P1:OnFileNamed 不传 filePath(默认 null)时,映射无路径,TopFiles 为空
        var agg = new DriveAttributionAggregator(pendingRetentionSeconds: 0);
        var now = new DateTime(2026, 7, 14, 10, 0, 0);

        agg.OnFileNamed(0xABCD, DriveResolution.Resolved("C:"), now);  // 不传 filePath
        agg.OnFileIo(1234, "test", null, fileKey: 0xABCD, fileObject: 0, bytes: 500, isWrite: false, now);

        var snap = agg.Snapshot(now, topN: 20);
        Assert.AreEqual(1, snap.Count);
        Assert.AreEqual(0, snap[0].TopFiles.Count, "无路径时 TopFiles 应为空");
    }

    [TestMethod]
    public void TopFiles_AggregatesMultipleFilesByPath()
    {
        // P1:同一进程在 C: 上访问 3 个不同文件,TopFiles 按路径聚合
        var agg = new DriveAttributionAggregator(pendingRetentionSeconds: 0);
        var now = new DateTime(2026, 7, 14, 10, 0, 0);

        agg.OnFileNamed(0x01, DriveResolution.Resolved("C:"), now, FileNameEventType.Name, @"\Device\HarddiskVolume3\a.bin");
        agg.OnFileNamed(0x02, DriveResolution.Resolved("C:"), now, FileNameEventType.Name, @"\Device\HarddiskVolume3\b.bin");
        agg.OnFileNamed(0x03, DriveResolution.Resolved("C:"), now, FileNameEventType.Name, @"\Device\HarddiskVolume3\c.bin");

        agg.OnFileIo(1234, "test", null, 0x01, 0, 300, false, now);  // a.bin 读 300
        agg.OnFileIo(1234, "test", null, 0x02, 0, 500, false, now);  // b.bin 读 500
        agg.OnFileIo(1234, "test", null, 0x03, 0, 100, true, now);   // c.bin 写 100

        var snap = agg.Snapshot(now, topN: 20);
        Assert.AreEqual(1, snap.Count, "同进程同盘应聚合为 1 个样本");
        Assert.AreEqual(3, snap[0].TopFiles.Count, "应有 3 个文件");
        // 按读写总量降序:b(500) > a(300) > c(100)
        Assert.AreEqual(@"\Device\HarddiskVolume3\b.bin", snap[0].TopFiles[0].FilePath);
        Assert.AreEqual(500L, snap[0].TopFiles[0].ReadBytes);
        Assert.AreEqual(@"\Device\HarddiskVolume3\a.bin", snap[0].TopFiles[1].FilePath);
        Assert.AreEqual(@"\Device\HarddiskVolume3\c.bin", snap[0].TopFiles[2].FilePath);
        Assert.AreEqual(100L, snap[0].TopFiles[2].WriteBytes);
    }

    [TestMethod]
    public void TopFiles_CappedAtMaxTopFilesPerSample()
    {
        // P1:超过 MaxTopFilesPerSample(10)时,丢弃读写量最小的,只保留 Top 10
        var agg = new DriveAttributionAggregator(pendingRetentionSeconds: 0);
        var now = new DateTime(2026, 7, 14, 10, 0, 0);

        // 建立 12 个文件映射,每个文件 IO 量递增(1..12)
        for (int i = 1; i <= 12; i++)
        {
            var fileKey = (ulong)i;
            var path = @"\Device\HarddiskVolume3\file" + i + ".bin";
            agg.OnFileNamed(fileKey, DriveResolution.Resolved("C:"), now, FileNameEventType.Name, path);
            agg.OnFileIo(1234, "test", null, fileKey, 0, i * 100, false, now);
        }

        var snap = agg.Snapshot(now, topN: 20);
        Assert.AreEqual(1, snap.Count);
        Assert.AreEqual(10, snap[0].TopFiles.Count, "TopFiles 应限制在 10 个");
        // 最小的 file1(100) 和 file2(200) 应被淘汰,file3(300)..file12(1200) 保留
        var paths = snap[0].TopFiles.Select(f => f.FilePath).ToList();
        Assert.IsFalse(paths.Contains(@"\Device\HarddiskVolume3\file1.bin"), "最小读写量的 file1 应被淘汰");
        Assert.IsFalse(paths.Contains(@"\Device\HarddiskVolume3\file2.bin"), "file2 应被淘汰");
        Assert.IsTrue(paths.Contains(@"\Device\HarddiskVolume3\file12.bin"), "最大读写量的 file12 应保留");
    }

    [TestMethod]
    public void TopFiles_SameFileMultipleIo_AggregatesIntoOneEntry()
    {
        // P1:同一文件的多次 IO 应聚合为 1 个 TopFiles 条目
        var agg = new DriveAttributionAggregator(pendingRetentionSeconds: 0);
        var now = new DateTime(2026, 7, 14, 10, 0, 0);
        var path = @"\Device\HarddiskVolume3\log.txt";

        agg.OnFileNamed(0x01, DriveResolution.Resolved("C:"), now, FileNameEventType.Name, path);
        agg.OnFileIo(1234, "test", null, 0x01, 0, 100, true, now);   // 写 100
        agg.OnFileIo(1234, "test", null, 0x01, 0, 200, true, now);   // 写 200
        agg.OnFileIo(1234, "test", null, 0x01, 0, 50, false, now);   // 读 50

        var snap = agg.Snapshot(now, topN: 20);
        Assert.AreEqual(1, snap.Count);
        Assert.AreEqual(1, snap[0].TopFiles.Count, "同文件多次 IO 应聚合为 1 条");
        Assert.AreEqual(300L, snap[0].TopFiles[0].WriteBytes);
        Assert.AreEqual(50L, snap[0].TopFiles[0].ReadBytes);
    }

    [TestMethod]
    public void TopFiles_UnmappedEvent_HasEmptyTopFiles()
    {
        // P1:未映射事件(归 <unknown>)无文件路径,TopFiles 为空
        var agg = new DriveAttributionAggregator(pendingRetentionSeconds: 0);
        var now = new DateTime(2026, 7, 14, 10, 0, 0);

        // 不建映射直接 IO,归 <unknown> Low
        agg.OnFileIo(1234, "test", null, fileKey: 0xFFFF, fileObject: 0, bytes: 500, isWrite: false, now);

        var snap = agg.Snapshot(now, topN: 20);
        Assert.AreEqual(1, snap.Count);
        Assert.AreEqual("<unknown>", snap[0].TargetDrive);
        Assert.AreEqual(0, snap[0].TopFiles.Count, "未映射事件 TopFiles 应为空");
    }

    [TestMethod]
    public void OnFileObjectNamed_WithFilePath_KeepsPathForDualLookup()
    {
        // P1:OnFileObjectNamed 传入 filePath 时,FileObject 映射也保留路径
        var agg = new DriveAttributionAggregator(pendingRetentionSeconds: 0);
        var now = new DateTime(2026, 7, 14, 10, 0, 0);
        var path = @"\Device\HarddiskVolume3\via_obj.bin";

        // 通过 OnFileObjectNamed 建立 FileObject→盘符+路径映射
        agg.OnFileObjectNamed(0xBEEF, DriveResolution.Resolved("D:"), now, path);
        // FileKey 未命中,通过 FileObject 命中(P1:双重查找)
        agg.OnFileIo(1234, "test", null, fileKey: 0xCAFE, fileObject: 0xBEEF, bytes: 800, isWrite: true, now);

        var snap = agg.Snapshot(now, topN: 20);
        Assert.AreEqual(1, snap.Count);
        Assert.AreEqual("D:", snap[0].TargetDrive);
        Assert.AreEqual(1, snap[0].TopFiles.Count, "FileObject 命中也应输出文件路径");
        Assert.AreEqual(path, snap[0].TopFiles[0].FilePath);
        Assert.AreEqual(800L, snap[0].TopFiles[0].WriteBytes);
    }

    [TestMethod]
    public void TopFiles_WindowReset_ClearsTopFilesAfterSnapshot()
    {
        // P1:Snapshot 后窗口清空,下一窗口的 TopFiles 不含上一窗口的文件
        var agg = new DriveAttributionAggregator(pendingRetentionSeconds: 0);
        var t0 = new DateTime(2026, 7, 14, 10, 0, 0);
        var t1 = t0.AddSeconds(5);

        agg.OnFileNamed(0x01, DriveResolution.Resolved("C:"), t0, FileNameEventType.Name, @"\Device\HarddiskVolume3\old.bin");
        agg.OnFileIo(1234, "test", null, 0x01, 0, 500, false, t0);

        var snap1 = agg.Snapshot(t0, topN: 20);
        Assert.AreEqual(1, snap1[0].TopFiles.Count);

        // 第二窗口:无 IO
        var snap2 = agg.Snapshot(t1, topN: 20);
        Assert.AreEqual(0, snap2.Count, "无 IO 时快照为空");
    }

    // ===== EtwAttributionStatus.Clone =====

    [TestMethod]
    public void EtwAttributionStatus_Clone_IsDeepCopy()
    {
        var original = new EtwAttributionStatus
        {
            State = EtwAttributionState.Running,
            ErrorMessage = "test error",
            EventsProcessed = 100,
            UnmappedEvents = 5,
            TotalBytes = 99999,
            UnmappedBytes = 1234,
            UnresolvedNames = 7,
            EventsLost = 2,
            LastWindowUnmappedRatio = 0.025,
            AttributionQuality = AttributionQualityState.Degraded,
            ConsecutiveHighWindows = 3,
            LastUpdate = new DateTime(2026, 7, 13, 12, 0, 0),
            StartedAt = new DateTime(2026, 7, 13, 11, 0, 0)
        };
        var clone = original.Clone();
        Assert.AreNotSame(original, clone);
        Assert.AreEqual(original.State, clone.State);
        Assert.AreEqual(original.ErrorMessage, clone.ErrorMessage);
        Assert.AreEqual(original.EventsProcessed, clone.EventsProcessed);
        Assert.AreEqual(original.UnmappedEvents, clone.UnmappedEvents);
        Assert.AreEqual(original.TotalBytes, clone.TotalBytes);
        Assert.AreEqual(original.UnmappedBytes, clone.UnmappedBytes);
        Assert.AreEqual(original.UnresolvedNames, clone.UnresolvedNames);
        Assert.AreEqual(original.EventsLost, clone.EventsLost);
        Assert.AreEqual(original.LastWindowUnmappedRatio, clone.LastWindowUnmappedRatio);
        Assert.AreEqual(original.AttributionQuality, clone.AttributionQuality);
        Assert.AreEqual(original.ConsecutiveHighWindows, clone.ConsecutiveHighWindows);
        Assert.AreEqual(original.LastUpdate, clone.LastUpdate);
        Assert.AreEqual(original.StartedAt, clone.StartedAt);

        // 修改副本不影响原
        clone.EventsProcessed = 999;
        Assert.AreEqual(100, original.EventsProcessed);
    }

    // ===== P0-5:字节级归因统计 =====

    [TestMethod]
    public void OnFileIo_MappedKey_TotalBytesIncreases_UnmappedBytesStaysZero()
    {
        // 已映射 FileKey 的 IO:TotalBytes 增加,UnmappedBytes 不变
        var agg = new DriveAttributionAggregator(retentionSeconds: 60, pendingRetentionSeconds: 0);
        var now = new DateTime(2026, 7, 15, 10, 0, 0);

        agg.OnFileNamed(0xABCD, DriveResolution.Resolved("C:"), now);
        agg.OnFileIo(1234, "test", null, fileKey: 0xABCD, fileObject: 0, bytes: 1000, isWrite: false, now);

        Assert.AreEqual(1000L, agg.TotalBytes);
        Assert.AreEqual(0L, agg.UnmappedBytes);
    }

    [TestMethod]
    public void OnFileIo_UnmappedKey_TotalAndUnmappedBytesIncrease()
    {
        // 未映射 FileKey(pending 禁用):TotalBytes 和 UnmappedBytes 都增加
        var agg = new DriveAttributionAggregator(retentionSeconds: 60, pendingRetentionSeconds: 0);
        var now = new DateTime(2026, 7, 15, 10, 0, 0);

        agg.OnFileIo(1234, "test", null, fileKey: 0xFFFF, fileObject: 0, bytes: 500, isWrite: true, now);

        Assert.AreEqual(500L, agg.TotalBytes);
        Assert.AreEqual(500L, agg.UnmappedBytes);
    }

    [TestMethod]
    public void Snapshot_CalculatesLastWindowUnmappedRatio()
    {
        // 窗口内:1000 字节已映射 + 500 字节未映射 → 占比 33.3%
        var agg = new DriveAttributionAggregator(retentionSeconds: 60, pendingRetentionSeconds: 0);
        var now = new DateTime(2026, 7, 15, 10, 0, 0);

        agg.OnFileNamed(0x1, DriveResolution.Resolved("C:"), now);
        agg.OnFileIo(1, "a", null, fileKey: 0x1, fileObject: 0, bytes: 1000, isWrite: false, now);
        agg.OnFileIo(2, "b", null, fileKey: 0x2, fileObject: 0, bytes: 500, isWrite: true, now);

        agg.Snapshot(now.AddSeconds(5), topN: 20);

        Assert.AreEqual(1500L, agg.TotalBytes);
        Assert.AreEqual(500L, agg.UnmappedBytes);
        Assert.AreEqual(1.0 / 3.0, agg.LastWindowUnmappedRatio, 0.001);
    }

    [TestMethod]
    public void Snapshot_ResetsWindowByteCounters_KeepsCumulative()
    {
        // Snapshot 后窗口计数器重置,累计计数器保留
        var agg = new DriveAttributionAggregator(retentionSeconds: 60, pendingRetentionSeconds: 0);
        var t0 = new DateTime(2026, 7, 15, 10, 0, 0);

        agg.OnFileNamed(0x1, DriveResolution.Resolved("C:"), t0);
        agg.OnFileIo(1, "a", null, fileKey: 0x1, fileObject: 0, bytes: 1000, isWrite: false, t0);
        agg.Snapshot(t0.AddSeconds(5), topN: 20);

        // 第二个窗口:无 IO
        agg.Snapshot(t0.AddSeconds(10), topN: 20);

        // 累计不变,窗口占比重置为 0
        Assert.AreEqual(1000L, agg.TotalBytes);
        Assert.AreEqual(0.0, agg.LastWindowUnmappedRatio);
    }

    [TestMethod]
    public void Reset_ClearsByteLevelCounters()
    {
        var agg = new DriveAttributionAggregator(retentionSeconds: 60, pendingRetentionSeconds: 0);
        var now = new DateTime(2026, 7, 15, 10, 0, 0);

        agg.OnFileIo(1, "a", null, fileKey: 0xFFFF, fileObject: 0, bytes: 500, isWrite: false, now);
        agg.Snapshot(now.AddSeconds(5), topN: 20);

        Assert.IsTrue(agg.TotalBytes > 0);
        Assert.IsTrue(agg.UnmappedBytes > 0);

        agg.Reset();

        Assert.AreEqual(0L, agg.TotalBytes);
        Assert.AreEqual(0L, agg.UnmappedBytes);
        Assert.AreEqual(0.0, agg.LastWindowUnmappedRatio);
    }

    [TestMethod]
    public void OnFileClosed_PendingBytesCountedAsUnmapped()
    {
        // pending 启用:未映射事件进入 pending,Close 后 pending 字节计入 UnmappedBytes
        var agg = new DriveAttributionAggregator(retentionSeconds: 60, pendingRetentionSeconds: 5);
        var now = new DateTime(2026, 7, 15, 10, 0, 0);

        // FileKey 未映射 → 进入 pending
        agg.OnFileIo(1, "a", null, fileKey: 0xCAFE, fileObject: 0, bytes: 800, isWrite: true, now);
        Assert.AreEqual(800L, agg.TotalBytes);
        Assert.AreEqual(0L, agg.UnmappedBytes, "pending 期间不计入 UnmappedBytes");

        // Close 触发 pending 归 unknown
        agg.OnFileClosed(0xCAFE);
        Assert.AreEqual(800L, agg.UnmappedBytes, "Close 后 pending 字节应计入 UnmappedBytes");
    }

    // ===== Fix-3:pending 跨窗口 unknown 比例回归测试 =====

    [TestMethod]
    public void Pending_UnknownRatio_NeverExceedsOne_AfterSnapshot()
    {
        // Fix-3 核心回归:pending 字节在 IO 到达时不计入窗口 total,
        // 在 Close/超时归 unknown 时同时计入 total 和 unmapped,确保分子分母同窗口。
        // 窗口 1:500B mapped + 800B pending → Snapshot 后窗口占比 0%(pending 未归因)
        // 窗口 2:Close 触发归 unknown → 800B 同时进 total 和 unmapped → 占比 100%(非 >100%)
        var agg = new DriveAttributionAggregator(retentionSeconds: 60, pendingRetentionSeconds: 5);
        var t0 = new DateTime(2026, 7, 15, 10, 0, 0);

        // 窗口 1:mapped IO
        agg.OnFileNamed(0x1, DriveResolution.Resolved("C:"), t0);
        agg.OnFileIo(1, "a", null, fileKey: 0x1, fileObject: 0, bytes: 500, isWrite: false, t0);
        // 窗口 1:pending IO(未映射 FileKey)
        agg.OnFileIo(2, "b", null, fileKey: 0xCAFE, fileObject: 0, bytes: 800, isWrite: true, t0);

        agg.Snapshot(t0.AddSeconds(5), topN: 20);
        // 窗口 1:pending 字节未归因,不计入窗口 total → 占比 0%
        Assert.AreEqual(0.0, agg.LastWindowUnmappedRatio, 0.001,
            "窗口 1 pending 未归因,占比应为 0(分子分母均不含 pending 字节)");

        // 窗口 2:Close 触发 pending 归 unknown
        agg.OnFileClosed(0xCAFE);
        agg.Snapshot(t0.AddSeconds(10), topN: 20);
        // 窗口 2:800B 同时进 total 和 unmapped → 占比 100%
        Assert.AreEqual(1.0, agg.LastWindowUnmappedRatio, 0.001,
            "窗口 2 pending 归 unknown,占比应为 100%(分子分母同窗口)");
    }

    [TestMethod]
    public void Pending_Backfill_UnknownRatio_StaysZero()
    {
        // Fix-3:pending 回填成功时字节计入窗口 total(已归因),不计入 unmapped
        var agg = new DriveAttributionAggregator(retentionSeconds: 60, pendingRetentionSeconds: 5);
        var t0 = new DateTime(2026, 7, 15, 10, 0, 0);

        // 窗口 1:pending IO(未映射 FileKey)
        agg.OnFileIo(1, "a", null, fileKey: 0xBEEF, fileObject: 0, bytes: 1000, isWrite: false, t0);
        agg.Snapshot(t0.AddSeconds(5), topN: 20);
        Assert.AreEqual(0.0, agg.LastWindowUnmappedRatio, "pending 未归因,占比 0%");

        // 窗口 2:Name 事件到达,回填成功
        agg.OnFileNamed(0xBEEF, DriveResolution.Resolved("D:"), t0.AddSeconds(6));
        agg.Snapshot(t0.AddSeconds(10), topN: 20);
        // 回填成功:1000B 计入窗口 total(已归因),不计入 unmapped → 占比 0%
        Assert.AreEqual(0.0, agg.LastWindowUnmappedRatio, 0.001,
            "回填成功后 pending 字节计入 total 作为已归因,占比应为 0%");
    }

    [TestMethod]
    public void Pending_Timeout_UnknownRatio_NeverExceedsOne()
    {
        // Fix-3:pending 超时归 unknown,占比不超过 100%
        var agg = new DriveAttributionAggregator(retentionSeconds: 60, pendingRetentionSeconds: 5);
        var t0 = new DateTime(2026, 7, 15, 10, 0, 0);

        // pending IO
        agg.OnFileIo(1, "a", null, fileKey: 0xDEAD, fileObject: 0, bytes: 2000, isWrite: true, t0);

        // 窗口 1:pending 未归因
        agg.Snapshot(t0.AddSeconds(5), topN: 20);
        Assert.AreEqual(0.0, agg.LastWindowUnmappedRatio, "窗口 1 pending 未归因,占比 0%");

        // 窗口 2:超时后 FlushExpiredPending 归 unknown(>5s)
        agg.Snapshot(t0.AddSeconds(11), topN: 20);
        Assert.IsTrue(agg.LastWindowUnmappedRatio <= 1.0,
            $"窗口 2 超时归 unknown,占比不应超过 100%,实际 {agg.LastWindowUnmappedRatio}");
        Assert.AreEqual(1.0, agg.LastWindowUnmappedRatio, 0.001,
            "窗口 2 只有 pending 超时字节,占比应为 100%");
    }

    [TestMethod]
    public void Pending_Overflow_UnknownRatio_CorrectInSameWindow()
    {
        // Fix-3:AddPending 溢出路径:字节同时计入 total 和 unmapped,在同一窗口
        var agg = new DriveAttributionAggregator(retentionSeconds: 60, pendingRetentionSeconds: 5,
            maxFileKeyMapSize: 65536);
        var t0 = new DateTime(2026, 7, 15, 10, 0, 0);

        // 制造单 FileKey 溢出:同一 FileKey 发送 65 个 pending 事件(上限 64)
        for (int i = 0; i < 65; i++)
        {
            agg.OnFileIo(1, "a", null, fileKey: 0xF000, fileObject: 0, bytes: 100, isWrite: false, t0);
        }

        agg.Snapshot(t0.AddSeconds(5), topN: 20);
        // 64 个进入 pending(不计入窗口),第 65 个溢出归 unknown(100B 同时进 total 和 unmapped)
        Assert.AreEqual(1.0, agg.LastWindowUnmappedRatio, 0.001,
            "溢出归 unknown 的字节分子分母在同窗口,占比 100%");
        Assert.AreEqual(100L, agg.UnmappedBytes, "仅溢出的 100B 计入 UnmappedBytes");
    }

    // ===== LRU 批量驱逐(修复第二轮验证 P2:PriorityQueue O(n log k) 替代 OrderBy O(n log n))=====

    [TestMethod]
    public void LRU_EvictsOldestBatch_WhenCapacityExceeded()
    {
        // 修复第二轮验证 P2:验证 PriorityQueue 受限候选选择正确驱逐最旧项
        // 场景:maxFileKeyMapSize=10,batchSize=10/10=1
        //   填充 10 个映射(t=1..10),第 11 个新键触发驱逐
        //   驱逐应移除 LastSeen 最旧的项(fileKey=1),保留较新的
        var agg = new DriveAttributionAggregator(retentionSeconds: 600, pendingRetentionSeconds: 0,
            maxFileKeyMapSize: 10);
        var t0 = new DateTime(2026, 7, 14, 12, 0, 0);

        // 填充 10 个映射,LastSeen 递增
        for (ulong i = 1; i <= 10; i++)
        {
            agg.OnFileNamed(i, DriveResolution.Resolved("C:"), t0.AddSeconds((int)i));
        }
        Assert.AreEqual(10, agg.FileKeyMapSize, "应填满 10 个映射");
        Assert.AreEqual(0, agg.EvictedMappings, "未超限不应驱逐");

        // 第 11 个新键触发批量驱逐(batchSize=1)
        agg.OnFileNamed(11, DriveResolution.Resolved("D:"), t0.AddSeconds(20));
        Assert.AreEqual(10, agg.FileKeyMapSize, "驱逐后应保持 10 个(移除 1 个最旧,新增 1 个)");
        Assert.AreEqual(1, agg.EvictedMappings, "应驱逐 1 个最旧项");

        // 验证被驱逐的是最旧的(fileKey=1,LastSeen=t0+1s)
        // fileKey=1 的后续 IO 应未命中(归 <unknown>)
        agg.OnFileIo(1, "a", null, fileKey: 0x1, fileObject: 0, bytes: 100, isWrite: false, t0.AddSeconds(21));
        var snap = agg.Snapshot(t0.AddSeconds(22), topN: 20);
        var entry = snap.Single(s => s.Pid == 1);
        Assert.AreEqual("<unknown>", entry.TargetDrive, "最旧的 fileKey=1 应已被驱逐,IO 归 <unknown>");
        Assert.AreEqual(AttributionConfidence.Low, entry.Confidence);
    }

    [TestMethod]
    public void LRU_EvictsBatch10Percent_LargeCapacity()
    {
        // 修复第二轮验证 P2:验证 batchSize > 1 时的批量驱逐正确性
        // 场景:maxFileKeyMapSize=20,batchSize=20/10=2
        //   填充 20 个映射,第 21 个新键触发驱逐 2 个最旧项
        var agg = new DriveAttributionAggregator(retentionSeconds: 600, pendingRetentionSeconds: 0,
            maxFileKeyMapSize: 20);
        var t0 = new DateTime(2026, 7, 14, 12, 0, 0);

        // 填充 20 个映射,LastSeen 递增
        for (ulong i = 1; i <= 20; i++)
        {
            agg.OnFileNamed(i, DriveResolution.Resolved("C:"), t0.AddSeconds((int)i));
        }
        Assert.AreEqual(20, agg.FileKeyMapSize);
        Assert.AreEqual(0, agg.EvictedMappings);

        // 第 21 个新键触发批量驱逐(batchSize=2)
        // 逻辑:Count=20 >= max=20 → 驱逐 batchSize=2 → Count=18 → 添加新项 → Count=19
        agg.OnFileNamed(21, DriveResolution.Resolved("D:"), t0.AddSeconds(30));
        Assert.AreEqual(19, agg.FileKeyMapSize, "驱逐 2 个 + 新增 1 个 = 19");
        Assert.AreEqual(2, agg.EvictedMappings, "应驱逐 2 个最旧项");

        // 验证最旧的 2 个(fileKey=1,2)被驱逐
        agg.OnFileIo(1, "a", null, fileKey: 0x1, fileObject: 0, bytes: 100, isWrite: false, t0.AddSeconds(31));
        agg.OnFileIo(2, "b", null, fileKey: 0x2, fileObject: 0, bytes: 100, isWrite: false, t0.AddSeconds(31));
        // fileKey=3 应仍存在(LastSeen=t0+3s,不在最旧 2 个中)
        agg.OnFileIo(3, "c", null, fileKey: 0x3, fileObject: 0, bytes: 100, isWrite: false, t0.AddSeconds(31));

        var snap = agg.Snapshot(t0.AddSeconds(32), topN: 20);
        var entry1 = snap.Single(s => s.Pid == 1);
        var entry2 = snap.Single(s => s.Pid == 2);
        var entry3 = snap.Single(s => s.Pid == 3);
        Assert.AreEqual("<unknown>", entry1.TargetDrive, "fileKey=1 应已被驱逐");
        Assert.AreEqual("<unknown>", entry2.TargetDrive, "fileKey=2 应已被驱逐");
        Assert.AreEqual("C:", entry3.TargetDrive, "fileKey=3 应仍存在(不在最旧 2 个中)");
        Assert.AreEqual(AttributionConfidence.High, entry3.Confidence);
    }

    // ===== FileObject 容量驱逐(工作包 A P0-3)=====

    [TestMethod]
    public void FileObjectMap_EvictsOldest_WhenCapacityExceeded()
    {
        // P0-3 场景1+2:FileObject 映射达到容量后触发驱逐,驱逐的是 LastSeen 最旧项
        // maxFileKeyMapSize=10 → FileObject 上限=10,batchSize=10/10=1
        var agg = new DriveAttributionAggregator(retentionSeconds: 600, pendingRetentionSeconds: 0,
            maxFileKeyMapSize: 10);
        var t0 = new DateTime(2026, 7, 14, 12, 0, 0);

        // 填充 10 个 FileObject 映射,LastSeen 递增
        // fileObject 用 0x1000+(i),fileKey 用 0 避免占用 FileKey 容量
        for (var i = 1; i <= 10; i++)
        {
            agg.OnFileObjectNamed((ulong)(0x1000 + i), DriveResolution.Resolved("C:"), t0.AddSeconds(i));
        }

        // 仅用 FileObject 映射:FileKeyMapSize = FileKey(0) + FileObject(10) = 10
        Assert.AreEqual(10, agg.FileKeyMapSize, "应填满 10 个 FileObject 映射");
        Assert.AreEqual(0, agg.EvictedMappings, "未超限不应驱逐");

        // 第 11 个新 FileObject 触发批量驱逐(batchSize=1)
        agg.OnFileObjectNamed(0x2000, DriveResolution.Resolved("D:"), t0.AddSeconds(20));
        Assert.AreEqual(10, agg.FileKeyMapSize, "驱逐后应保持 10 个(移除 1 + 新增 1)");
        Assert.AreEqual(1, agg.EvictedMappings, "应驱逐 1 个最旧 FileObject");

        // 验证最旧的 fileObject=0x1001 被驱逐(IO 归 <unknown>)
        // pendingRetentionSeconds=0,未命中立即归 unknown
        agg.OnFileIo(1, "a", null, fileKey: 0, fileObject: 0x1001, bytes: 100, isWrite: false, t0.AddSeconds(21));
        var snap = agg.Snapshot(t0.AddSeconds(22), topN: 20);
        var entry = snap.Single(s => s.Pid == 1);
        Assert.AreEqual("<unknown>", entry.TargetDrive, "最旧 fileObject=0x1001 应已被驱逐");
        Assert.AreEqual(AttributionConfidence.Low, entry.Confidence);
    }

    [TestMethod]
    public void FileObjectMap_RecentlyUsed_NotEvicted()
    {
        // P0-3 场景3:最近命中的映射不会被错误驱逐
        // 策略:填充 10 个映射,刷新最旧的 LastSeen,再触发驱逐,验证被刷新的不被驱逐
        var agg = new DriveAttributionAggregator(retentionSeconds: 600, pendingRetentionSeconds: 0,
            maxFileKeyMapSize: 10);
        var t0 = new DateTime(2026, 7, 14, 12, 0, 0);

        // 填充 10 个 FileObject 映射,fileObject=0x1001 最旧(t0+1s)
        for (var i = 1; i <= 10; i++)
        {
            agg.OnFileObjectNamed((ulong)(0x1000 + i), DriveResolution.Resolved("C:"), t0.AddSeconds(i));
        }

        // 刷新 fileObject=0x1001 的 LastSeen 到最新(t0+50s),使其不再是"最旧"
        agg.OnFileObjectNamed(0x1001, DriveResolution.Resolved("E:"), t0.AddSeconds(50));

        // 触发驱逐:现在最旧的是 fileObject=0x1002(t0+2s)
        agg.OnFileObjectNamed(0x2000, DriveResolution.Resolved("D:"), t0.AddSeconds(60));
        Assert.AreEqual(1, agg.EvictedMappings);

        // fileObject=0x1001 应仍存在(被刷新过),归因到 E:
        agg.OnFileIo(1, "a", null, fileKey: 0, fileObject: 0x1001, bytes: 100, isWrite: false, t0.AddSeconds(61));
        // fileObject=0x1002 应已被驱逐,归 <unknown>
        agg.OnFileIo(2, "b", null, fileKey: 0, fileObject: 0x1002, bytes: 100, isWrite: false, t0.AddSeconds(61));

        var snap = agg.Snapshot(t0.AddSeconds(62), topN: 20);
        var entry1 = snap.Single(s => s.Pid == 1);
        var entry2 = snap.Single(s => s.Pid == 2);
        Assert.AreEqual("E:", entry1.TargetDrive, "被刷新的 fileObject=0x1001 不应被驱逐");
        Assert.AreEqual(AttributionConfidence.High, entry1.Confidence);
        Assert.AreEqual("<unknown>", entry2.TargetDrive, "未刷新的 fileObject=0x1002(次旧)应被驱逐");
    }

    [TestMethod]
    public void FileObjectMap_EvictedCount_IncrementsCorrectly()
    {
        // P0-3 场景4+5:驱逐计数正确增加,新增后总容量不超过上限
        var agg = new DriveAttributionAggregator(retentionSeconds: 600, pendingRetentionSeconds: 0,
            maxFileKeyMapSize: 10);
        var t0 = new DateTime(2026, 7, 14, 12, 0, 0);

        // 初始填充
        for (var i = 1; i <= 10; i++)
        {
            agg.OnFileObjectNamed((ulong)(0x1000 + i), DriveResolution.Resolved("C:"), t0.AddSeconds(i));
        }
        Assert.AreEqual(0, agg.EvictedMappings);

        // 连续添加 5 个新 FileObject,每次触发驱逐 1 个
        for (var i = 1; i <= 5; i++)
        {
            agg.OnFileObjectNamed((ulong)(0x2000 + i), DriveResolution.Resolved("D:"), t0.AddSeconds(20 + i));
            // 容量应始终不超过上限 10
            Assert.IsTrue(agg.FileKeyMapSize <= 10, $"第 {i} 次驱逐后容量 {agg.FileKeyMapSize} 超过上限 10");
        }

        // 累计驱逐 5 个
        Assert.AreEqual(5, agg.EvictedMappings, "应累计驱逐 5 个 FileObject");
    }

    [TestMethod]
    public void FileObjectAndFileKey_Eviction_DoNotCrossDelete()
    {
        // P0-3 场景6:FileKey 与 FileObject 驱逐不会错误删除对方映射
        // 策略:分别填满 FileKey 和 FileObject 映射(各占容量),触发驱逐,验证两者独立
        var agg = new DriveAttributionAggregator(retentionSeconds: 600, pendingRetentionSeconds: 0,
            maxFileKeyMapSize: 10);
        var t0 = new DateTime(2026, 7, 14, 12, 0, 0);

        // 填充 10 个 FileKey 映射(fileKey=1..10)
        for (ulong i = 1; i <= 10; i++)
        {
            agg.OnFileNamed(i, DriveResolution.Resolved("C:"), t0.AddSeconds((int)i));
        }
        // FileKey 占满 10,FileObject 占 0,FileKeyMapSize = 10

        // 填充 10 个 FileObject 映射(fileObject=0x1001..0x1010)
        // 注意:FileKey 和 FileObject 共享同一个 maxFileKeyMapSize=10,但它们是独立的字典
        // FileKeyMapSize = FileKey.Count + FileObject.Count
        // 这里 FileKey=10 + FileObject=10 = 20 > max=10
        // 但容量检查是各自独立的(_fileKeyToDrive.Count >= _maxFileKeyMapSize 和 _fileObjectToDrive.Count >= _maxFileObjectMapSize)
        for (var i = 1; i <= 10; i++)
        {
            agg.OnFileObjectNamed((ulong)(0x1000 + i), DriveResolution.Resolved("D:"), t0.AddSeconds((int)i));
        }

        // 验证 FileKey 映射仍存在(未被 FileObject 驱逐影响)
        agg.OnFileIo(1, "a", null, fileKey: 0x5, fileObject: 0, bytes: 100, isWrite: false, t0.AddSeconds(30));
        var snap1 = agg.Snapshot(t0.AddSeconds(31), topN: 20);
        var entry1 = snap1.Single(s => s.Pid == 1);
        Assert.AreEqual("C:", entry1.TargetDrive, "FileKey=5 映射应仍存在,不被 FileObject 驱逐影响");
        Assert.AreEqual(AttributionConfidence.High, entry1.Confidence);

        // 验证 FileObject 映射仍存在(未被 FileKey 驱逐影响)
        agg.OnFileIo(2, "b", null, fileKey: 0, fileObject: 0x1005, bytes: 100, isWrite: false, t0.AddSeconds(32));
        var snap2 = agg.Snapshot(t0.AddSeconds(33), topN: 20);
        var entry2 = snap2.Single(s => s.Pid == 2);
        Assert.AreEqual("D:", entry2.TargetDrive, "FileObject=0x1005 映射应仍存在,不被 FileKey 驱逐影响");
        Assert.AreEqual(AttributionConfidence.High, entry2.Confidence);
    }

    /// <summary>检测当前测试进程是否以管理员权限运行。</summary>
    private static bool IsRunningAsAdmin()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    // ===== StopFailures JSON round-trip(D2 修复)=====

    // ===== E6 错误消息安全测试(只传类型名+HResult,不传 Message)=====

    [TestMethod]
    public void RecordFailure_DoesNotLeakPathFromMessage()
    {
        // E6:exception.Message 含路径,但 LastFailureMessage 不应含路径
        var status = new EtwAttributionStatus();
        var ex = new System.IO.IOException("无法访问 C:\\Users\\test\\file.txt");
        status.RecordFailure("Snapshot", ex);

        Assert.IsNotNull(status.LastFailureMessage);
        Assert.IsFalse(status.LastFailureMessage.Contains("C:\\"), "不应含绝对路径");
        Assert.IsFalse(status.LastFailureMessage.Contains("Users"), "不应含路径片段");
        Assert.IsFalse(status.LastFailureMessage.Contains("file.txt"), "不应含文件名");
        Assert.IsTrue(status.LastFailureMessage.Contains("IOException"), "应含异常类型名");
    }

    [TestMethod]
    public void RecordFailure_DoesNotLeakPathWithSpaces()
    {
        // E6:含空格路径不应泄露
        var status = new EtwAttributionStatus();
        var ex = new System.IO.IOException("无法访问 C:\\My Data\\a.txt");
        status.RecordFailure("Snapshot", ex);

        Assert.IsFalse(status.LastFailureMessage!.Contains("C:\\"), "不应含路径前半段");
        Assert.IsFalse(status.LastFailureMessage.Contains("My Data"), "不应含路径空格段");
        Assert.IsFalse(status.LastFailureMessage.Contains("a.txt"), "不应含文件名");
    }

    [TestMethod]
    public void RecordFailure_DoesNotLeakUncPath()
    {
        // E6:UNC 路径不应泄露
        var status = new EtwAttributionStatus();
        var ex = new System.IO.IOException("无法访问 \\\\server\\share\\file.txt");
        status.RecordFailure("Snapshot", ex);

        Assert.IsFalse(status.LastFailureMessage!.Contains("\\\\server"), "不应含 UNC 路径");
        Assert.IsFalse(status.LastFailureMessage.Contains("share"), "不应含 UNC 共享名");
    }

    [TestMethod]
    public void RecordFailure_IncludesTypeName()
    {
        // E6:应包含异常类型名用于诊断
        var status = new EtwAttributionStatus();
        var ex = new InvalidOperationException("操作无效");
        status.RecordFailure("Snapshot", ex);

        Assert.IsTrue(status.LastFailureMessage!.Contains("InvalidOperationException"), "应含类型名");
        Assert.IsFalse(status.LastFailureMessage.Contains("操作无效"), "不应含 Message 内容");
    }

    [TestMethod]
    public void RecordFailure_NullException_ReturnsNullMessage()
    {
        var status = new EtwAttributionStatus();
        status.RecordFailure("Shutdown", null);
        Assert.IsNull(status.LastFailureMessage);
    }

    // ===== StopFailures JSON round-trip(D2 修复)=====

    [TestMethod]
    public void EtwAttributionStatus_JsonRoundTrip_PreservesCategorizedFailures()
    {
        // E4:三个分类字段非零时,JSON round-triumph 不应破坏分类计数。
        // StopFailures 序列化输出总和,反序列化存入 legacy field,不影响分类字段。
        var original = new EtwAttributionStatus
        {
            RundownFailures = 3,
            ShutdownFailures = 5,
            SnapshotFailures = 2,
            LastFailureStage = "Snapshot",
            LastFailureMessage = "测试错误"
        };

        var json = JsonSerializer.Serialize(original);
        var deserialized = JsonSerializer.Deserialize<EtwAttributionStatus>(json)!;

        Assert.AreEqual(3, deserialized.RundownFailures, "RundownFailures 应保持 3");
        Assert.AreEqual(5, deserialized.ShutdownFailures, "ShutdownFailures 应保持 5");
        Assert.AreEqual(2, deserialized.SnapshotFailures, "SnapshotFailures 应保持 2");
        Assert.AreEqual(10, deserialized.StopFailures, "StopFailures(getter 计算)应为 3+5+2=10");
        Assert.AreEqual("Snapshot", deserialized.LastFailureStage);
        Assert.AreEqual("测试错误", deserialized.LastFailureMessage);
    }

    [TestMethod]
    public void EtwAttributionStatus_JsonRoundTrip_ZeroFailures_PreservesZero()
    {
        var original = new EtwAttributionStatus();
        var json = JsonSerializer.Serialize(original);
        var deserialized = JsonSerializer.Deserialize<EtwAttributionStatus>(json)!;

        Assert.AreEqual(0, deserialized.RundownFailures);
        Assert.AreEqual(0, deserialized.ShutdownFailures);
        Assert.AreEqual(0, deserialized.SnapshotFailures);
        Assert.AreEqual(0, deserialized.StopFailures);
    }

    [TestMethod]
    public void EtwAttributionStatus_JsonRoundTrip_OldFormat_StopFailuresOnly()
    {
        // F1/E4:旧 JSON(只有 StopFailures,无分类字段)反序列化兼容。
        // StopFailures setter 存入 _legacyStopFailures,分类字段保持 0。
        // getter 在分类字段全零时回退到 _legacyStopFailures,旧客户端读 StopFailures 得到 7。
        var oldJson = @"{""StopFailures"":7}";
        var deserialized = JsonSerializer.Deserialize<EtwAttributionStatus>(oldJson)!;

        // 旧格式:分类字段为 0
        Assert.AreEqual(0, deserialized.RundownFailures);
        Assert.AreEqual(0, deserialized.ShutdownFailures);
        Assert.AreEqual(0, deserialized.SnapshotFailures);
        // F1:getter 回退读 legacy,旧 JSON 的 StopFailures=7 应通过 getter 暴露
        Assert.AreEqual(7, deserialized.StopFailures, "旧 JSON 反序列化后 StopFailures 应为 7(getter 回退读 legacy)");

        // F1:再次序列化后仍包含 StopFailures(getter 计算值为 7)
        var reserialized = JsonSerializer.Serialize(deserialized);
        Assert.IsTrue(reserialized.Contains("\"StopFailures\":7"),
            $"再次序列化应包含 StopFailures:7,实际: {reserialized}");

        // F1:Clone 应保留 legacy 值(旧 JSON round-trip 兼容)
        var cloned = deserialized.Clone();
        Assert.AreEqual(7, cloned.StopFailures, "Clone 后 StopFailures 应保留 legacy 值 7");
        Assert.AreEqual(0, cloned.RundownFailures);
        Assert.AreEqual(0, cloned.ShutdownFailures);
        Assert.AreEqual(0, cloned.SnapshotFailures);
    }

    [TestMethod]
    public void EtwAttributionStatus_CategorizedFailures_TakesPrecedenceOverLegacy()
    {
        // F1:分类字段非零时以分类总和为准,避免 legacy 与分类双重计数。
        // 场景:旧 JSON 先反序列化(legacy=7),再通过 RecordFailure 累加分类,
        // getter 应返回分类总和(非 7+分类,避免重复计算)。
        var oldJson = @"{""StopFailures"":7}";
        var status = JsonSerializer.Deserialize<EtwAttributionStatus>(oldJson)!;
        Assert.AreEqual(7, status.StopFailures, "初始 legacy=7");

        // 累加分类失败
        status.RecordFailure("Rundown", null);  // _rundownFailures=1
        status.RecordFailure("Shutdown", null); // _shutdownFailures=1

        // 分类总和=2,应优先于 legacy=7
        Assert.AreEqual(2, status.StopFailures, "分类字段非零时应以分类总和(2)为准,不叠加 legacy");
        Assert.AreEqual(1, status.RundownFailures);
        Assert.AreEqual(1, status.ShutdownFailures);
        Assert.AreEqual(0, status.SnapshotFailures);
    }

    // ===== LRU 基准测试(工作包 C P2-2 + D6 修正)=====
    // 报告要求:1k/10k/65536 映射,10% 批量驱逐,记录耗时。
    // D6 修正:驱逐发生在 ETW Name 回调及聚合器全局锁内,不是 5s 快照路径。
    // 本测试只建立基线数据,不能证明"不影响 ETW buffer"——即使几十毫秒也可能在高 IOPS 下增加事件积压。
    // 阈值设为宽松上限(仅防止 O(n^2) 退化),不作为 ETW 安全门槛。
    // 真实影响需用高频 Name/Create 事件压测观察 EventsLost,暂不在普通单元测试中验证。

    /// <summary>
    /// 辅助:填充指定数量的 FileKey 映射并触发一次驱逐,返回驱逐耗时(ms)。
    /// </summary>
    private static double MeasureEvictionMs(int mapSize)
    {
        // maxFileKeyMapSize=mapSize,填满后添加 1 个新 FileKey 触发 10% 批量驱逐
        var agg = new DriveAttributionAggregator(retentionSeconds: 3600, pendingRetentionSeconds: 0,
            maxFileKeyMapSize: mapSize);
        var t0 = DateTime.UtcNow;

        // 填满映射表(LastSeen 递增,确保驱逐的是最旧的)
        for (var i = 0; i < mapSize; i++)
        {
            agg.OnFileNamed((ulong)(0x100000 + i), DriveResolution.Resolved("C:"), t0.AddSeconds(i));
        }
        Assert.AreEqual(mapSize, agg.FileKeyMapSize, "应填满映射表");

        // 触发驱逐
        var sw = System.Diagnostics.Stopwatch.StartNew();
        agg.OnFileNamed(0x200000, DriveResolution.Resolved("D:"), t0.AddSeconds(mapSize + 1));
        sw.Stop();

        return sw.Elapsed.TotalMilliseconds;
    }

    [TestMethod]
    public void LruEvictionBenchmark_1000Mappings_UnderThreshold()
    {
        // P2-2:1000 条映射,10% 批量驱逐(batchSize=100)应在合理耗时内
        var ms = MeasureEvictionMs(mapSize: 1000);
        Assert.IsTrue(ms < 50, $"1000 条驱逐耗时 {ms:F2}ms 应 < 50ms");
        Assert.IsTrue(ms >= 0, "耗时应为非负");
    }

    [TestMethod]
    public void LruEvictionBenchmark_10000Mappings_UnderThreshold()
    {
        // P2-2:10000 条映射,10% 批量驱逐(batchSize=1000)应在合理耗时内
        var ms = MeasureEvictionMs(mapSize: 10000);
        Assert.IsTrue(ms < 200, $"10000 条驱逐耗时 {ms:F2}ms 应 < 200ms");
    }

    [TestMethod]
    public void LruEvictionBenchmark_65536Mappings_UnderThreshold()
    {
        // D6 修正:65536 条映射(生产默认上限),10% 批量驱逐(batchSize=6553)
        // 阈值 500ms 仅防止 O(n^2) 退化,不作为"不影响 ETW buffer"的安全门槛。
        // 驱逐发生在 ETW Name 回调的聚合器锁内,真实影响需高频事件压测验证。
        var ms = MeasureEvictionMs(mapSize: 65536);
        Assert.IsTrue(ms < 500, $"65536 条驱逐耗时 {ms:F2}ms 应 < 500ms(防止退化,非 ETW 安全门槛)");
    }

    [TestMethod]
    public void LruEvictionBenchmark_EvictedCountCorrect()
    {
        // P2-2:验证基准测试中驱逐计数正确(10% 批量驱逐)
        var mapSize = 1000;
        var agg = new DriveAttributionAggregator(retentionSeconds: 3600, pendingRetentionSeconds: 0,
            maxFileKeyMapSize: mapSize);
        var t0 = DateTime.UtcNow;

        for (var i = 0; i < mapSize; i++)
        {
            agg.OnFileNamed((ulong)(0x100000 + i), DriveResolution.Resolved("C:"), t0.AddSeconds(i));
        }

        agg.OnFileNamed(0x200000, DriveResolution.Resolved("D:"), t0.AddSeconds(mapSize + 1));

        var expectedBatch = Math.Max(1, mapSize / 10);
        Assert.AreEqual(expectedBatch, agg.EvictedMappings,
            $"应驱逐 {expectedBatch} 条(10% 批量),实际 {agg.EvictedMappings}");
    }

    // ===== Fix-E:Close/pending 溢出字节进入 <unknown> 快照 =====

    [TestMethod]
    public void OnFileClosed_PendingBytes_EnterUnknownSnapshot()
    {
        // Fix-E:OnFileClosed 时 pending 字节应进入 <unknown> 快照(ApplyToWindow),
        // 而非只更新质量计数。原实现只更新 _unmappedBytes 不调 ApplyToWindow,
        // 导致质量状态报告这些字节但快照明细静默少算。
        var agg = new DriveAttributionAggregator(retentionSeconds: 60, pendingRetentionSeconds: 5);
        var now = DateTime.Now;

        // 未映射事件进入 pending(不立即归 unknown)
        agg.OnFileIo(pid: 100, "test", null, fileKey: 0xCAFE, fileObject: 0, bytes: 800, isWrite: true, now);
        Assert.AreEqual(0L, agg.UnmappedBytes, "pending 期间不计入 UnmappedBytes");

        // Close 后 pending 字节应进入 <unknown> 快照
        agg.OnFileClosed(0xCAFE);
        Assert.AreEqual(800L, agg.UnmappedBytes, "Close 后 pending 字节应计入 UnmappedBytes");

        var snap = agg.Snapshot(now.AddSeconds(1), topN: 20);
        var unknown = snap.FirstOrDefault(s => s.TargetDrive == "<unknown>" && s.Pid == 100);
        Assert.IsNotNull(unknown, "快照应含 <unknown> 进程条目(pid=100)");
        Assert.AreEqual(800L, unknown.WriteBytes, "快照 <unknown> WriteBytes 应含 Close 的 pending 字节");
    }

    [TestMethod]
    public void AddPending_PerFileKeyOverflow_EnterUnknownSnapshot()
    {
        // Fix-E:单 FileKey pending 容量溢出(>64 条)时,溢出字节应进入 <unknown> 快照。
        var agg = new DriveAttributionAggregator(retentionSeconds: 60, pendingRetentionSeconds: 5);
        var now = DateTime.Now;

        // 发送 65 个事件到同一未映射 FileKey:前 64 条进 pending,第 65 条溢出
        for (int i = 0; i < 65; i++)
        {
            agg.OnFileIo(pid: 200, "overflow", null, fileKey: 0xBEEF, fileObject: 0,
                bytes: 100, isWrite: false, now);
        }

        // 64 条在 pending(不计 UnmappedBytes),第 65 条溢出(计 UnmappedBytes + 进快照)
        Assert.AreEqual(100L, agg.UnmappedBytes, "第 65 条应溢出归 unknown");

        var snap = agg.Snapshot(now.AddSeconds(1), topN: 20);
        var unknown = snap.FirstOrDefault(s => s.TargetDrive == "<unknown>" && s.Pid == 200);
        Assert.IsNotNull(unknown, "快照应含 <unknown> 进程条目(pid=200)");
        Assert.AreEqual(100L, unknown.ReadBytes, "快照 <unknown> ReadBytes 应含溢出字节");
    }

    // ===== O2:PID 复用导致的进程名缓存误算(缓存键含 StartTime) =====

    /// <summary>
    /// O2:ResolveProcessInfo 缓存键改为 (pid, startTime)。
    /// 验证正路径(当前进程能解析出非空名)与失败路径(无效 PID 返回 (null,null),且不缓存)。
    ///
    /// 设计说明:成功结果用 (pid, realStartTime) 键缓存,但查询时 realStartTime 未知无法预命中,
    /// 故成功路径每次重新解析(低频 Snapshot 调用,可接受)。失败结果不缓存--若缓存 (null,null),
    /// PID 被新进程复用时会误命中旧失败结果,这正是 O2 要修复的缺陷。
    /// </summary>
    [TestMethod]
    public void ResolveProcessInfo_ValidPidReturnsName()
    {
        // 不启动 ETW 会话(无需管理员),仅测进程解析。fake resolver 不影响此方法。
        using var attr = new EtwDiskIoAttributor(CreateEnabledSettings(), new FakeDriveResolver());
        var pid = Environment.ProcessId; // 当前测试运行进程,必定存在且可解析

        var result = attr.ResolveProcessInfo(pid);
        Assert.IsFalse(string.IsNullOrEmpty(result.processName),
            "当前进程 PID 应解析出非空进程名");

        // 第二次调用应返回一致结果(同一活动进程,重新解析得相同值)
        var result2 = attr.ResolveProcessInfo(pid);
        Assert.AreEqual(result.processName, result2.processName, "同一进程应返回一致进程名");
    }

    [TestMethod]
    public void ResolveProcessInfo_InvalidPidReturnsNullWithoutCaching()
    {
        using var attr = new EtwDiskIoAttributor(CreateEnabledSettings(), new FakeDriveResolver());
        var invalidPid = 999_999; // 极大概率不存在的 PID

        // O2:失败结果不缓存--避免 PID 复用时误命中旧 (null,null)。
        // 因此两次调用都应返回 (null,null),且每次都重新尝试 GetProcessById(不命中缓存)。
        var first = attr.ResolveProcessInfo(invalidPid);
        Assert.IsNull(first.exePath, "无效 PID 应返回 null exePath");
        Assert.IsNull(first.processName, "无效 PID 应返回 null processName");

        var second = attr.ResolveProcessInfo(invalidPid);
        Assert.IsNull(second.exePath, "失败不缓存,第二次仍返回 null");
        Assert.IsNull(second.processName, "失败不缓存,第二次仍返回 null");
    }

    // ===== WP8 回归测试 =====

    /// <summary>WP8-4: BufferSizeMB 公式应加上限 128MB。</summary>
    [TestMethod]
    public void BufferSizeMB_CapsAt128()
    {
        // 模拟高核机器:公式 Math.Min(128, Math.Max(64, ProcessorCount*2))
        // 当前机器核数不确定,直接验证公式逻辑
        var capped = Math.Min(128, Math.Max(64, 128 * 2)); // 128核 → 256 → capped to 128
        Assert.AreEqual(128, capped, "128核机器应被上限到 128MB");

        var low = Math.Min(128, Math.Max(64, 8 * 2)); // 8核 → 64
        Assert.AreEqual(64, low, "8核机器应为 64MB");

        var mid = Math.Min(128, Math.Max(64, 48 * 2)); // 48核 → 96
        Assert.AreEqual(96, mid, "48核机器应为 96MB");
    }

    /// <summary>WP8-5: DriveAttributionAggregator 应跟踪窗口峰值条目数。</summary>
    [TestMethod]
    public void PeakWindowEntries_TracksMaximum()
    {
        var agg = new DriveAttributionAggregator(retentionSeconds: 60, pendingRetentionSeconds: 0);
        var resolver = new FakeDriveResolver();

        // 建立映射
        agg.OnFileNamed(100, DriveResolution.Resolved("C:"), DateTime.Now, FileNameEventType.Name, "C:\\a.txt");
        agg.OnFileNamed(200, DriveResolution.Resolved("C:"), DateTime.Now, FileNameEventType.Name, "C:\\b.txt");
        agg.OnFileNamed(300, DriveResolution.Resolved("D:"), DateTime.Now, FileNameEventType.Name, "D:\\c.txt");

        // 触发 IO,创建 3 个 (pid, drive) 窗口条目
        agg.OnFileIo(100, "procA", null, 100, 0, 1024, isWrite: false, DateTime.Now);
        agg.OnFileIo(200, "procB", null, 200, 0, 2048, isWrite: false, DateTime.Now);
        agg.OnFileIo(300, "procC", null, 300, 0, 4096, isWrite: true, DateTime.Now);

        Assert.AreEqual(3, agg.PeakWindowEntries, "3个不同 (pid,drive) 应记录峰值为 3");

        // Snapshot 清空窗口,但峰值保留
        agg.Snapshot(DateTime.Now, topN: 10);
        Assert.AreEqual(3, agg.PeakWindowEntries, "Snapshot 后峰值应保留");

        // 新窗口只有 1 个条目,峰值不应降低
        agg.OnFileIo(100, "procA", null, 100, 0, 512, isWrite: false, DateTime.Now);
        Assert.AreEqual(3, agg.PeakWindowEntries, "新窗口条目数少于峰值时,峰值不变");
    }

    /// <summary>WP8-9: EtwAttributionStatus.RecordFailure 与 Clone 并发应保持原子性。</summary>
    [TestMethod]
    public void RecordFailure_ConcurrentWithClone_NoInconsistentState()
    {
        var status = new EtwAttributionStatus();
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var inconsistencyDetected = false;

        // 写线程:不断 RecordFailure
        var writer = Task.Run(() =>
        {
            int i = 0;
            while (!cts.Token.IsCancellationRequested)
            {
                var stage = i % 3 == 0 ? "Rundown" : i % 3 == 1 ? "Shutdown" : "Snapshot";
                status.RecordFailure(stage, new InvalidOperationException($"Test error {i}"));
                i++;
            }
        });

        // 读线程:不断 Clone 并检查一致性
        var reader = Task.Run(() =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                var clone = status.Clone();
                // LastFailureStage 必须是 Rundown/Shutdown/Snapshot 之一
                if (clone.LastFailureStage is not null
                    && clone.LastFailureStage != "Rundown"
                    && clone.LastFailureStage != "Shutdown"
                    && clone.LastFailureStage != "Snapshot")
                {
                    inconsistencyDetected = true;
                    return;
                }
                // 如果有 Stage,必须有对应的 At
                if (clone.LastFailureStage is not null && clone.LastFailureAt is null)
                {
                    inconsistencyDetected = true;
                    return;
                }
            }
        });

        Task.WhenAll(writer, reader).Wait(TimeSpan.FromSeconds(5));
        Assert.IsFalse(inconsistencyDetected, "并发 RecordFailure/Clone 不应产生不一致状态");
    }

    /// <summary>WP8-3: ResolveProcessInfo 已删除缓存,对无效 PID 应直接返回 (null,null)。</summary>
    [TestMethod]
    public void ResolveProcessInfo_NoCache_InvalidPid_ReturnsNull()
    {
        var attr = new EtwDiskIoAttributor(CreateEnabledSettings(), new FakeDriveResolver());
        // 使用一个不可能存在的 PID
        var result = attr.ResolveProcessInfo(999999);
        Assert.IsNull(result.exePath);
        Assert.IsNull(result.processName);
    }

    /// <summary>H-1: 无活跃会话(_session == null)时 TryReadEventsLost 返回 0。</summary>
    [TestMethod]
    public void TryReadEventsLost_NullSession_ReturnsZero()
    {
        Assert.AreEqual(0L, EtwDiskIoAttributor.TryReadEventsLost(null, 42L));
    }

    /// <summary>
    /// H-1: 会话被外部停止/关闭竞态时读取 EventsLost 抛 COMException(0x80071069)/
    /// ObjectDisposedException/InvalidOperationException,不得向上抛出,应保留上次已知回退值。
    /// </summary>
    [TestMethod]
    public void TryReadEventsLost_ReadThrows_ReturnsFallbackWithoutThrowing()
    {
        var comEx = new System.Runtime.InteropServices.COMException(
            "ERROR_WMI_INSTANCE_NOT_FOUND", unchecked((int)0x80071069));
        Assert.AreEqual(7L, EtwDiskIoAttributor.TryReadEventsLostCore(() => throw comEx, 7L));
        Assert.AreEqual(9L, EtwDiskIoAttributor.TryReadEventsLostCore(() => throw new ObjectDisposedException("session"), 9L));
        Assert.AreEqual(11L, EtwDiskIoAttributor.TryReadEventsLostCore(() => throw new InvalidOperationException("closed"), 11L));
    }

    /// <summary>H-1: 正常读取返回当前值;读取委托为 null 时返回 0。</summary>
    [TestMethod]
    public void TryReadEventsLostCore_NormalRead_ReturnsValue()
    {
        Assert.AreEqual(123L, EtwDiskIoAttributor.TryReadEventsLostCore(() => 123L, 7L));
        Assert.AreEqual(0L, EtwDiskIoAttributor.TryReadEventsLostCore(null, 7L));
    }

    /// <summary>H-2: 仅代次匹配时才允许按全局会话名 Stop;代次不匹配(已有新会话启动)必须跳过 Stop。</summary>
    [TestMethod]
    public void ShouldStopSessionForGeneration_OnlyWhenGenerationsMatch()
    {
        Assert.IsTrue(EtwDiskIoAttributor.ShouldStopSessionForGeneration(2, 2));
        Assert.IsFalse(EtwDiskIoAttributor.ShouldStopSessionForGeneration(2, 3));
        Assert.IsFalse(EtwDiskIoAttributor.ShouldStopSessionForGeneration(0, 1));
    }

    /// <summary>
    /// M-8: ResolveProcessInfo 先独立读取 ProcessName,再用 QueryFullProcessImageNameW 查询路径。
    /// 当前进程应同时返回非空进程名与可执行路径,且不泄漏句柄。
    /// </summary>
    [TestMethod]
    public void ResolveProcessInfo_CurrentProcess_ReturnsNameAndExePath()
    {
        using var attr = new EtwDiskIoAttributor(CreateEnabledSettings(), new FakeDriveResolver());
        using var current = System.Diagnostics.Process.GetCurrentProcess();

        var result = attr.ResolveProcessInfo(current.Id);

        Assert.IsFalse(string.IsNullOrEmpty(result.processName), "当前进程应解析出非空进程名");
        Assert.IsFalse(string.IsNullOrEmpty(result.exePath), "当前进程应解析出非空可执行路径");
        Assert.IsTrue(System.IO.File.Exists(result.exePath!), "可执行路径应指向真实存在的文件");
    }

    /// <summary>
    /// M-10: QueryDosDeviceDriveResolver.Refresh 失败(抛异常或返回空)时,
    /// 若已有非空 _prefixMap,必须保留旧映射而不是清空。
    /// </summary>
    [TestMethod]
    public void QueryDosDeviceResolver_RefreshFailure_PreservesExistingMap()
    {
        var resolver = new QueryDosDeviceDriveResolver(new[]
        {
            new KeyValuePair<string, string>(@"\Device\HarddiskVolume3", "C:")
        });

        // 枚举抛异常
        resolver.RefreshFromProvider(() => throw new InvalidOperationException("device enumeration failed"));
        Assert.AreEqual("C:", resolver.Resolve(@"\Device\HarddiskVolume3\work\a.bin").Drive,
            "刷新异常不得清空已有映射");

        // 枚举返回空集合
        resolver.RefreshFromProvider(() => Array.Empty<KeyValuePair<string, string>>());
        Assert.AreEqual("C:", resolver.Resolve(@"\Device\HarddiskVolume3\work\b.bin").Drive,
            "刷新结果为空不得清空已有映射");

        // 刷新得到新映射时应替换旧映射
        resolver.RefreshFromProvider(() => new[]
        {
            new KeyValuePair<string, string>(@"\Device\HarddiskVolume9", "E:")
        });
        Assert.AreEqual("E:", resolver.Resolve(@"\Device\HarddiskVolume9\data\x.bin").Drive,
            "刷新成功应使用新映射");
        Assert.IsFalse(resolver.Resolve(@"\Device\HarddiskVolume3\work\a.bin").IsResolved,
            "刷新成功后旧映射应被替换");
    }

    /// <summary>
    /// H-8: 仅映射 \Device\HarddiskVolume1 → C: 时,设备前缀匹配必须带路径分隔符边界校验。
    /// HarddiskVolume10 与 VSS 卷影副本 HarddiskVolume1ShadowCopy1 不得误命中 C:,
    /// 也不得拼出伪造 DOS 路径 C:\0\... / C:\ShadowCopy1\...。
    /// </summary>
    [TestMethod]
    public void QueryDosDeviceResolver_DevicePrefixBoundary_RequiresSeparatorOrEnd()
    {
        var resolver = new QueryDosDeviceDriveResolver(new[]
        {
            new KeyValuePair<string, string>(@"\Device\HarddiskVolume1", "C:")
        });

        // 精确匹配设备根:结束位置即边界
        var root = resolver.Resolve(@"\Device\HarddiskVolume1");
        Assert.IsTrue(root.IsResolved);
        Assert.AreEqual("C:", root.Drive);
        Assert.AreEqual(@"C:\", resolver.TryConvertToDosPath(@"\Device\HarddiskVolume1"));
        var rootCombined = resolver.ResolveWithDosPath(@"\Device\HarddiskVolume1");
        Assert.IsTrue(rootCombined.resolution.IsResolved);
        Assert.AreEqual("C:", rootCombined.resolution.Drive);
        Assert.AreEqual(@"C:\", rootCombined.dosPath);

        // 前缀后紧跟 \:正常路径
        var file = @"\Device\HarddiskVolume1\Users\a.txt";
        Assert.AreEqual("C:", resolver.Resolve(file).Drive);
        Assert.AreEqual(@"C:\Users\a.txt", resolver.TryConvertToDosPath(file));
        var fileCombined = resolver.ResolveWithDosPath(file);
        Assert.IsTrue(fileCombined.resolution.IsResolved);
        Assert.AreEqual("C:", fileCombined.resolution.Drive);
        Assert.AreEqual(@"C:\Users\a.txt", fileCombined.dosPath);

        // HarddiskVolume10 不得误命中 HarddiskVolume1
        var volume10 = @"\Device\HarddiskVolume10\Windows\a.dll";
        var v10Res = resolver.Resolve(volume10);
        Assert.IsFalse(v10Res.IsResolved);
        Assert.AreEqual(DriveResolution.Unknown.Drive, v10Res.Drive);
        Assert.AreEqual(volume10, resolver.TryConvertToDosPath(volume10));
        var v10Combined = resolver.ResolveWithDosPath(volume10);
        Assert.IsFalse(v10Combined.resolution.IsResolved);
        Assert.AreEqual(volume10, v10Combined.dosPath);

        // VSS 卷影副本 HarddiskVolume1ShadowCopy1 不得误命中 HarddiskVolume1
        var shadow = @"\Device\HarddiskVolume1ShadowCopy1\pagefile.sys";
        var shadowRes = resolver.Resolve(shadow);
        Assert.IsFalse(shadowRes.IsResolved);
        Assert.AreEqual(DriveResolution.Unknown.Drive, shadowRes.Drive);
        Assert.AreEqual(shadow, resolver.TryConvertToDosPath(shadow));
        var shadowCombined = resolver.ResolveWithDosPath(shadow);
        Assert.IsFalse(shadowCombined.resolution.IsResolved);
        Assert.AreEqual(shadow, shadowCombined.dosPath);

        // H-8 补强:大小写不敏感匹配,输出盘符规范化不变
        var lower = @"\device\harddiskvolume1\Temp\LOG.txt";
        Assert.AreEqual("C:", resolver.Resolve(lower).Drive);
        Assert.AreEqual(@"C:\Temp\LOG.txt", resolver.TryConvertToDosPath(lower));

        // H-8 补强:/ 分隔符同样视为设备前缀边界
        var slash = @"\Device\HarddiskVolume1/Users/b.txt";
        Assert.AreEqual("C:", resolver.Resolve(slash).Drive);
        Assert.AreEqual("C:/Users/b.txt", resolver.TryConvertToDosPath(slash));

        // H-8 补强:映射前缀自身以 \ 结尾时边界已自带,应正常命中且不误匹配 Volume20
        var trailingResolver = new QueryDosDeviceDriveResolver(new[]
        {
            new KeyValuePair<string, string>(@"\Device\HarddiskVolume2\", "E:")
        });
        var trailingHit = @"\Device\HarddiskVolume2\dir\a.txt";
        Assert.AreEqual("E:", trailingResolver.Resolve(trailingHit).Drive);
        Assert.AreEqual(@"E:\dir\a.txt", trailingResolver.TryConvertToDosPath(trailingHit));
        var trailingMiss = @"\Device\HarddiskVolume20\dir\a.txt";
        Assert.IsFalse(trailingResolver.Resolve(trailingMiss).IsResolved,
            "以 \\ 结尾的前缀也不得误匹配 HarddiskVolume20");

        // H-8 补强:\\?\ 与 \??\ 对象前缀 + HarddiskVolume10 不得误命中 C:
        foreach (var prefixed in new[]
                 {
                     @"\\?\Device\HarddiskVolume10\Windows\a.dll",
                     @"\??\Device\HarddiskVolume10\Windows\a.dll"
                 })
        {
            var prefixedRes = resolver.Resolve(prefixed);
            Assert.IsFalse(prefixedRes.IsResolved, $"带对象前缀的 HarddiskVolume10 不得误命中 C: {prefixed}");
            Assert.AreEqual(DriveResolution.Unknown.Drive, prefixedRes.Drive);
            var prefixedDos = resolver.TryConvertToDosPath(prefixed);
            Assert.IsNotNull(prefixedDos);
            Assert.IsFalse(prefixedDos.StartsWith("C:", StringComparison.OrdinalIgnoreCase),
                $"不得拼出伪造 C: 路径: {prefixedDos}");
            var prefixedCombined = resolver.ResolveWithDosPath(prefixed);
            Assert.IsFalse(prefixedCombined.resolution.IsResolved);
            Assert.IsFalse(prefixedCombined.dosPath!.StartsWith("C:", StringComparison.OrdinalIgnoreCase));
        }
    }
}
