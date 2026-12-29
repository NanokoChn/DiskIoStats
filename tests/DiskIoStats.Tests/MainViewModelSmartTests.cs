using System.Text.Json;
using DiskIoStats.Anomaly;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Attribution.Core;
using DiskIoStats.Config;
using DiskIoStats.Helpers;
using DiskIoStats.History;
using DiskIoStats.Ipc;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;
using IpcSmartSnapshotRecord = DiskIoStats.Attribution.Contracts.SmartSnapshotRecord;

namespace DiskIoStats.Tests;

/// <summary>
/// SMART 只读采集 MainViewModel 集成测试。
/// 验证 RefreshSmartAsync 的拉取+落库+降级路径,以及 SMART-only 模式下 ETW/SMART 状态分离。
/// 使用注入的 FakeIpcClient(SnapshotFailureStatusTests 共享)精确控制 IPC 返回值。
/// </summary>
[TestClass]
public sealed class MainViewModelSmartTests
{
    private string _tempDir = string.Empty;
    private string _tempErrorLogDir = string.Empty;

    /// <summary>进入本类前的日志重定向目录,清理时还原它而非 null(见 Cleanup 注释)。</summary>
    private string? _previousErrorLogDir;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_SmartVm_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        // 隔离错误日志:Task 3 的失败路径(快照落库失败/hydration 失败)会写 error.log,不允许污染真实 AppData。
        _tempErrorLogDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_SmartVm_Log_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempErrorLogDir);
        _previousErrorLogDir = ErrorLogger.LogDirectoryOverride;
        ErrorLogger.LogDirectoryOverride = _tempErrorLogDir;
    }

    [TestCleanup]
    public void Cleanup()
    {
        // 必须还原前值:置 null 会解除 AssemblyInitialize 的程序集级重定向,
        // 使本类之后的所有测试(如 Wp4 的采集失败用例)把预期失败写进用户真实 error-*.log。
        ErrorLogger.LogDirectoryOverride = _previousErrorLogDir;
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
        try { Directory.Delete(_tempErrorLogDir, recursive: true); } catch { }
    }

    /// <summary>
    /// 创建带 SMART 启用设置的 MainViewModel,注入 fake IPC client。
    /// </summary>
    private (MainViewModel vm, FakeIpcClient client) CreateViewModelWithSmart(bool smartEnabled = true, bool etwEnabled = false)
    {
        var vm = new MainViewModel(historyBaseDirectory: _tempDir);
        vm.ApplySettings(new AppSettings
        {
            CsvExportEnabled = false,
            Smart = new SmartSettings { Enabled = smartEnabled, PollIntervalSeconds = 3600 },
            ActualDiskAttribution = new ActualDiskAttributionSettings { Enabled = etwEnabled }
        });

        var client = new FakeIpcClient
        {
            IsConnectedValue = true,
            GetStatusResult = new TraceHostStatus
            {
                EtwState = EtwAttributionState.Running,
                HostInstanceId = Guid.NewGuid()
            }
        };
        vm.SetIpcClientForTesting(client, hostRunning: true);
        return (vm, client);
    }

    [TestMethod]
    public async Task RefreshSmartAsync_SnapshotsPersistedToDb()
    {
        var (vm, client) = CreateViewModelWithSmart();
        var hostId = Guid.NewGuid();
        var capturedAt = DateTime.UtcNow;
        client.GetSmartSnapshotsResult = new[]
        {
            new IpcSmartSnapshotRecord(
                HostInstanceId: hostId,
                SequenceNumber: 1,
                GeneratedAt: capturedAt,
                Disks: new[]
                {
                    new SmartDiskSnapshot(
                        PhysicalSerial: "SN-001", Model: "Samsung 980",
                        LogicalDrives: new[] { "C:" },
                        PowerOnHours: 1000, WearPercent: 5,
                        TotalBytesWritten: 1024 * 1024 * 100, TotalBytesRead: 1024 * 1024 * 200,
                        Transport: "NVMe")
                })
        };

        await vm.RefreshSmartAsync();

        // 验证数据落库
        var records = vm.HistoryStore.QuerySmartSnapshots("SN-001",
            capturedAt.ToLocalTime().AddMinutes(-1), capturedAt.ToLocalTime().AddMinutes(1));
        Assert.AreEqual(1, records.Count, "应有 1 条 SMART 快照落库");
        Assert.AreEqual("SN-001", records[0].PhysicalSerial);
        Assert.AreEqual(1000, records[0].PowerOnHours);
        Assert.AreEqual(5, records[0].WearPercent);
        Assert.AreEqual("NVMe", records[0].Transport);
        // LogicalDrives 应为 JSON 数组字符串
        Assert.IsTrue(records[0].LogicalDrives.Contains("C:"), "LogicalDrives 应包含盘符 C:");
    }

    /// <summary>
    /// M-24 完成契约:await RefreshSmartAsync() 返回时后台落库与游标推进必须已经完成,
    /// 保证后续轮次/测试立即查 DB 与游标状态一致。
    /// </summary>
    [TestMethod]
    public async Task RefreshSmartAsync_AwaitCompletesPersistenceAndCursorAdvance()
    {
        var (vm, client) = CreateViewModelWithSmart();
        var hostId = Guid.NewGuid();
        client.GetStatusResult = new TraceHostStatus { HostInstanceId = hostId };
        client.GetSmartSnapshotsResult = new[] { MakeSnapshot(hostId, 7, "SN-AWAIT", 10) };

        await vm.RefreshSmartAsync();

        var records = vm.HistoryStore.QuerySmartSnapshots("SN-AWAIT", DateTime.MinValue, DateTime.MaxValue);
        Assert.AreEqual(1, records.Count, "await 返回时应已完成快照落库");
        Assert.AreEqual(7L, (long)GetPrivateField(vm, "_smartLastSequenceNumber")!,
            "await 返回时应已完成游标推进");
    }

    [TestMethod]
    public async Task RefreshSmartAsync_ErrorSnapshot_PersistedWithError()
    {
        var (vm, client) = CreateViewModelWithSmart();
        var capturedAt = DateTime.UtcNow;
        client.GetSmartSnapshotsResult = new[]
        {
            new IpcSmartSnapshotRecord(
                HostInstanceId: Guid.NewGuid(),
                SequenceNumber: 1,
                GeneratedAt: capturedAt,
                Disks: new[]
                {
                    new SmartDiskSnapshot(
                        PhysicalSerial: "SN-ERR", Model: "WD Blue",
                        LogicalDrives: Array.Empty<string>(),
                        PowerOnHours: null, WearPercent: null,
                        TotalBytesWritten: null, TotalBytesRead: null,
                        Transport: "SATA", Error: "SMART read failed")
                })
        };

        await vm.RefreshSmartAsync();

        var records = vm.HistoryStore.QuerySmartSnapshots("SN-ERR",
            capturedAt.ToLocalTime().AddMinutes(-1), capturedAt.ToLocalTime().AddMinutes(1));
        Assert.AreEqual(1, records.Count, "Error 快照也应落库");
        Assert.AreEqual("SMART read failed", records[0].Error, "Error 字段应落库");
        Assert.IsNull(records[0].PowerOnHours, "失败属性应为 null");
        StringAssert.Contains(vm.SmartStatusText, "失败", "含 Error 的 SMART 快照不应显示为正常");
    }

    [TestMethod]
    public async Task RefreshSmartAsync_IpcFailure_SetsDegradedStatus()
    {
        var (vm, client) = CreateViewModelWithSmart();
        client.GetSmartSnapshotsResult = Array.Empty<IpcSmartSnapshotRecord>();
        client.GetSmartSnapshotsLastError = "管道中断(测试模拟)";

        await vm.RefreshSmartAsync();

        Assert.IsTrue(vm.SmartStatusText.Contains("失败") || vm.SmartStatusText.Contains("中断"),
            $"SMART 状态应反映失败:{vm.SmartStatusText}");
    }

    [TestMethod]
    public async Task RefreshSmartAsync_NoNewData_DoesNotChangeStatus()
    {
        var (vm, client) = CreateViewModelWithSmart();
        client.GetSmartSnapshotsResult = Array.Empty<IpcSmartSnapshotRecord>();
        client.GetSmartSnapshotsLastError = null;
        var initialStatus = vm.SmartStatusText;

        await vm.RefreshSmartAsync();

        // 无新数据时不更新状态文本(不报错也不报正常)
        Assert.AreEqual(initialStatus, vm.SmartStatusText, "无新数据时不应改变状态文本");
    }

    [TestMethod]
    public async Task RefreshSmartAsync_DisconnectedClient_NoOp()
    {
        var (vm, client) = CreateViewModelWithSmart();
        client.IsConnectedValue = false;

        await vm.RefreshSmartAsync();

        // 连接不可用时直接返回,不报错
        Assert.IsFalse(vm.SmartStatusText.Contains("失败"), "连接不可用不应报失败");
    }

    [TestMethod]
    public async Task RefreshSmartInitialSampleAsync_RetriesWhenHostSnapshotIsNotReady()
    {
        var vm = new MainViewModel(historyBaseDirectory: _tempDir);
        vm.ApplySettings(new AppSettings
        {
            CsvExportEnabled = false,
            Smart = new SmartSettings { Enabled = true, PollIntervalSeconds = 3600 }
        });

        var client = new GateTrackingIpcClient();
        var hostId = Guid.NewGuid();
        client.SmartSnapshotResponses.Enqueue(Array.Empty<IpcSmartSnapshotRecord>());
        client.SmartSnapshotResponses.Enqueue(new[]
        {
            new IpcSmartSnapshotRecord(hostId, 1, DateTime.UtcNow, new[]
            {
                new SmartDiskSnapshot("SN-INITIAL", "Test NVMe", new[] { "C:" },
                    100, 5, 1024, 2048, "NVMe")
            })
        });
        vm.SetIpcClientForTesting(client, hostRunning: true);

        await vm.RefreshSmartInitialSampleAsync();

        Assert.AreEqual(2, client.SmartSnapshotCallCount,
            "首个 IPC 请求无快照时应短重试,不能等到下一小时轮询");
        var records = vm.HistoryStore.QuerySmartSnapshots("SN-INITIAL",
            DateTime.MinValue, DateTime.MaxValue);
        Assert.AreEqual(1, records.Count, "短重试拿到快照后应立即落库");
    }

    [TestMethod]
    public async Task RefreshSmartAsync_SequenceNumberIncremental()
    {
        var (vm, client) = CreateViewModelWithSmart();
        var hostId = Guid.NewGuid();

        // 第一次:序列号 1
        client.GetSmartSnapshotsResult = new[]
        {
            new IpcSmartSnapshotRecord(hostId, 1, DateTime.UtcNow, new[]
            {
                new SmartDiskSnapshot("SN-A", "M", new[]{"C:"}, 100, 1, 0, 0, "NVMe")
            })
        };
        await vm.RefreshSmartAsync();

        // 第二次:序列号 2
        client.GetSmartSnapshotsResult = new[]
        {
            new IpcSmartSnapshotRecord(hostId, 2, DateTime.UtcNow.AddHours(1), new[]
            {
                new SmartDiskSnapshot("SN-A", "M", new[]{"C:"}, 101, 2, 100, 200, "NVMe")
            })
        };
        await vm.RefreshSmartAsync();

        var records = vm.HistoryStore.QuerySmartSnapshots("SN-A", DateTime.MinValue, DateTime.MaxValue);
        Assert.AreEqual(2, records.Count, "应有两轮快照落库");
    }

    [TestMethod]
    public async Task RefreshSmartAsync_HostInstanceIdChange_ResetsSequence()
    {
        var (vm, client) = CreateViewModelWithSmart();
        var hostId1 = Guid.NewGuid();
        var hostId2 = Guid.NewGuid();

        // 第一轮:host 1, 序列号 5
        client.GetSmartSnapshotsResult = new[]
        {
            new IpcSmartSnapshotRecord(hostId1, 5, DateTime.UtcNow, new[]
            {
                new SmartDiskSnapshot("SN-A", "M", new[]{"C:"}, 100, 1, 0, 0, "NVMe")
            })
        };
        await vm.RefreshSmartAsync();

        // 第二轮:host 2(TraceHost 重启),序列号从 1 重新开始
        client.GetSmartSnapshotsResult = new[]
        {
            new IpcSmartSnapshotRecord(hostId2, 1, DateTime.UtcNow.AddHours(1), new[]
            {
                new SmartDiskSnapshot("SN-A", "M", new[]{"C:"}, 101, 2, 100, 200, "NVMe")
            })
        };
        await vm.RefreshSmartAsync();

        // 两轮都应落库(HostInstanceId 变化不应丢失数据)
        var records = vm.HistoryStore.QuerySmartSnapshots("SN-A", DateTime.MinValue, DateTime.MaxValue);
        Assert.AreEqual(2, records.Count, "HostInstanceId 变化后两轮快照都应落库");
    }

    [TestMethod]
    public async Task RefreshSmartAsync_HostRestart_EmptyIncremental_ResetsCursorAndRefetches()
    {
        var (vm, client) = CreateViewModelWithSmart();
        var host1 = Guid.NewGuid();
        var host2 = Guid.NewGuid();

        var t0 = DateTime.UtcNow.AddHours(-2);
        client.GetStatusResult = new TraceHostStatus { HostInstanceId = host1 };
        client.GetSmartSnapshotsHandler = after => after < 5
            ? new[] { MakeSnapshot(host1, 5, "SN-A", 10, capturedAt: t0) }
            : Array.Empty<IpcSmartSnapshotRecord>();
        await vm.RefreshSmartAsync();
        Assert.AreEqual(5L, (long)GetPrivateField(vm, "_smartLastSequenceNumber")!);

        client.GetStatusResult = new TraceHostStatus { HostInstanceId = host2 };
        client.GetSmartSnapshotsHandler = after => after == 0
            ? new[] { MakeSnapshot(host2, 1, "SN-A", 11, capturedAt: t0.AddHours(1)) }
            : Array.Empty<IpcSmartSnapshotRecord>();
        await vm.RefreshSmartAsync();

        CollectionAssert.Contains(client.SmartSnapshotAfterSequenceCalls, 0L,
            "HostInstanceId 变化且增量空时应从 0 重拉 SMART 快照");
        Assert.AreEqual(1L, (long)GetPrivateField(vm, "_smartLastSequenceNumber")!);
        var records = vm.HistoryStore.QuerySmartSnapshots("SN-A", DateTime.MinValue, DateTime.MaxValue);
        Assert.AreEqual(2, records.Count, "重启后新宿主快照应落库,不能静默停更");
    }

    // ===== 以下为 SMART Phase 1 审查补充测试 =====

    /// <summary>
    /// 状态分离(连接成功语义):SMART 启用 + ETW 关闭时,SMART 刷新成功应显示
    /// SMART 语义文案,ETW 侧状态完全不显示、不被 SMART 路径触碰。
    ///
    /// 注:ApplyActualDiskAttributionSettingsAsync 的"SMART 已连接,等待首采样"文案
    /// (MainViewModel.cs L1648)位于连接成功分支,该分支必须先真实启动提权 TraceHost
    /// (Apply 内无条件 new TraceHostLauncher + Start + new IpcClient,单测无法注入替身),
    /// 故此处用公共 setter 预置其 UI 结果 ShowSmartStatus=true,再验证 SMART 刷新路径
    /// 不会清除该状态、也不触碰 ETW 侧(分离不变量)。ETW 侧断言全部走真实生产路径。
    /// </summary>
    [TestMethod]
    public async Task RefreshSmartAsync_SmartOnlyMode_Connected_SmartStatusShownEtwHidden()
    {
        var (vm, client) = CreateViewModelWithSmart(smartEnabled: true, etwEnabled: false);
        // SetIpcClientForTesting 会把 _etwAttributorLastEnabled 置 true(模拟 ETW 模式);
        // SMART-only 模式需还原为 false,并标记 SMART 已应用启用。
        SetPrivateField(vm, "_etwAttributorLastEnabled", false);
        SetPrivateField(vm, "_smartLastEnabled", true);
        // 模拟 Apply 连接成功分支的 UI 结果(真实分支需提权 TraceHost,见方法注释)
        vm.ShowSmartStatus = true;

        client.GetSmartSnapshotsResult = new[]
        {
            new IpcSmartSnapshotRecord(Guid.NewGuid(), 1, DateTime.UtcNow, new[]
            {
                new SmartDiskSnapshot("SN-SEP", "Samsung 980", new[] { "C:" }, 100, 5, 0, 0, "NVMe")
            })
        };

        await vm.RefreshSmartAsync();

        // ETW 侧:不运行、不显示、文案不被改写
        Assert.IsFalse(vm.IsActualDiskAttributionRunning, "ETW 关闭时 IsActualDiskAttributionRunning 应为 false");
        Assert.IsFalse(vm.ShowAttributionStatus, "ETW 关闭时不应显示高级精准定位状态面板");
        Assert.AreEqual("高级精准定位未启用", vm.ActualDiskAttributionStatusText,
            "ETW 文案不应被 SMART 路径改写");
        // SMART 侧:面板保持显示且文案为 SMART 语义
        Assert.IsTrue(vm.ShowSmartStatus, "SMART 状态面板应保持显示");
        StringAssert.Contains(vm.SmartStatusText, "SMART",
            $"状态文本应为 SMART 语义,实际:'{vm.SmartStatusText}'");
    }

    /// <summary>
    /// 连接失败文案分离:SMART 启用 + ETW 关闭时连接不可用,SMART-only 重连分支
    /// (RefreshSmartAsync 内真实生产路径)失败后 SmartStatusText 为 SMART 失败语义,
    /// ETW 侧不显示任何文案。
    /// </summary>
    [TestMethod]
    public async Task RefreshSmartAsync_SmartOnlyMode_ReconnectFailure_SmartOnlyFailureText()
    {
        var (vm, client) = CreateViewModelWithSmart(smartEnabled: true, etwEnabled: false);
        // 还原 SMART-only 模式:ETW 从未启用,SMART 已启用
        SetPrivateField(vm, "_etwAttributorLastEnabled", false);
        SetPrivateField(vm, "_smartLastEnabled", true);
        // 连接不可用 → 触发 SMART-only 重连分支;ConnectAsync 失败
        client.IsConnectedValue = false;
        client.ConnectResult = false;
        // 注入"正在运行"的伪 launcher:IsHostRunning 检查要求 HostProcess 非空且未退出,
        // 用测试宿主进程(测试期间必然存活)满足该前置条件。
        var launcher = (TraceHostLauncher)GetPrivateField(vm, "_launcher")!;
        typeof(TraceHostLauncher).GetProperty("HostProcess")!
            .SetValue(launcher, System.Diagnostics.Process.GetCurrentProcess());

        await vm.RefreshSmartAsync();

        // SMART 侧:失败文案,含 SMART 语义
        StringAssert.Contains(vm.SmartStatusText, "SMART",
            $"状态文本应为 SMART 语义,实际:'{vm.SmartStatusText}'");
        StringAssert.Contains(vm.SmartStatusText, "失败",
            $"状态文本应反映连接失败,实际:'{vm.SmartStatusText}'");
        // ETW 侧:不显示、不运行、文案不被改写
        Assert.IsFalse(vm.ShowAttributionStatus, "ETW 关闭时不应显示高级精准定位状态面板");
        Assert.IsFalse(vm.IsActualDiskAttributionRunning, "ETW 关闭时 IsActualDiskAttributionRunning 应为 false");
        Assert.AreEqual("高级精准定位未启用", vm.ActualDiskAttributionStatusText,
            "ETW 文案不应被 SMART 失败路径改写");
    }

    /// <summary>
    /// 旧 TraceHost 兼容降级:旧版 TraceHost 不支持 GetSmartSnapshots 请求,
    /// 返回 Error/InvalidRequestKind 响应 → IpcClient 设置 LastError
    /// ("TraceHost 错误: InvalidRequestKind - ...")并返回空列表。
    /// RefreshSmartAsync 应据此显示 SMART 失败文案,而不是静默当作"无新数据"。
    /// </summary>
    [TestMethod]
    public async Task RefreshSmartAsync_InvalidRequestKind_DegradesToSmartFailureText()
    {
        var (vm, client) = CreateViewModelWithSmart();
        client.GetSmartSnapshotsResult = Array.Empty<IpcSmartSnapshotRecord>();
        client.GetSmartSnapshotsLastError =
            "TraceHost 错误: InvalidRequestKind - 未知请求类型: GetSmartSnapshots";

        await vm.RefreshSmartAsync();

        StringAssert.Contains(vm.SmartStatusText, "SMART 数据获取失败",
            $"应显示 SMART 获取失败文案,实际:'{vm.SmartStatusText}'");
        StringAssert.Contains(vm.SmartStatusText, "InvalidRequestKind",
            $"失败文案应透出 InvalidRequestKind,实际:'{vm.SmartStatusText}'");
    }

    /// <summary>
    /// IPC 串行闸门:并发触发两次 RefreshSmartAsync(模拟 ETW/SMART 两个异步定时器
    /// 在 await 间隙交叉读写同一管道),GetSmartSnapshotsAsync 不应交叉执行
    /// (同时进入的最大并发数 == 1)。
    /// </summary>
    [TestMethod]
    public async Task RefreshSmartAsync_ConcurrentCalls_IpcGateSerializes()
    {
        var vm = new MainViewModel(historyBaseDirectory: _tempDir);
        vm.ApplySettings(new AppSettings { CsvExportEnabled = false });
        var gateClient = new GateTrackingIpcClient();
        vm.SetIpcClientForTesting(gateClient, hostRunning: true);

        await Task.WhenAll(vm.RefreshSmartAsync(), vm.RefreshSmartAsync());

        Assert.AreEqual(1, gateClient.MaxConcurrentEntries,
            "IPC 闸门应串行化并发 SMART 刷新(最大并发进入数应为 1,实际为 " +
            $"{gateClient.MaxConcurrentEntries})");
    }

    // ===== SMART Phase 3:磨损告警闭环(Task 3/4) =====

    /// <summary>构造单个 IPC SMART 快照(默认 SSD,可指定磨损%/错误/时间)。</summary>
    private static IpcSmartSnapshotRecord MakeSnapshot(
        Guid hostId, long seq, string serial, int? wear,
        string model = "Test SSD", DateTime? capturedAt = null, string? error = null)
    {
        return new IpcSmartSnapshotRecord(hostId, seq, capturedAt ?? DateTime.UtcNow, new[]
        {
            new SmartDiskSnapshot(serial, model, new[] { "C:" }, 100, wear, 0, 0, "NVMe", error)
        });
    }

    /// <summary>
    /// 越阈快照 → smart_alerts 有 Active Warning 行;anomaly_events 无新增(不污染);
    /// SmartAlertRequested 触发恰 1 次;通知派发后写 notified_at。
    /// </summary>
    [TestMethod]
    public async Task RefreshSmartAsync_WearAboveThreshold_CreatesActiveWarningAlert_WithoutPollutingAnomalyEvents()
    {
        var (vm, client) = CreateViewModelWithSmart();
        var notifications = new List<string>();
        vm.SmartAlertRequested += (_, msg) => notifications.Add(msg);
        client.GetSmartSnapshotsResult = new[] { MakeSnapshot(Guid.NewGuid(), 1, "SN-ALERT", 82) };

        await vm.RefreshSmartAsync();

        var alerts = vm.HistoryStore.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, null);
        Assert.AreEqual(1, alerts.Count, "越阈应产生 1 条告警");
        Assert.AreEqual("SN-ALERT", alerts[0].PhysicalSerial);
        Assert.AreEqual(82, alerts[0].WearPercent);
        Assert.AreEqual((int)AnomalySeverity.Warning, alerts[0].Severity, "82% 低于高危阈值 95,应为 Warning");
        Assert.AreEqual(SmartAlertStatus.Active, alerts[0].Status);
        Assert.IsNotNull(alerts[0].NotifiedAt, "通知派发成功后应写 notified_at");

        Assert.AreEqual(0, vm.HistoryStore.QueryAnomalyEvents(DateTime.MinValue, DateTime.MaxValue).Count,
            "SMART 告警不得污染 anomaly_events");
        Assert.AreEqual(1, notifications.Count, "新建告警应触发恰 1 次通知");
        StringAssert.Contains(notifications[0], "磨损% 已达 82%");
        StringAssert.Contains(notifications[0], "阈值 80%");
    }

    [TestMethod]
    public async Task RefreshSmartAsync_TrayBalloonOff_StillShowsStatusBarWhenEnabled()
    {
        var vm = new MainViewModel(historyBaseDirectory: _tempDir);
        vm.ApplySettings(new AppSettings
        {
            CsvExportEnabled = false,
            NotifyByTrayBalloon = false,
            NotifyInStatusBar = true,
            Smart = new SmartSettings { Enabled = true, PollIntervalSeconds = 3600 }
        });
        var client = new FakeIpcClient
        {
            IsConnectedValue = true,
            GetStatusResult = new TraceHostStatus { HostInstanceId = Guid.NewGuid() }
        };
        vm.SetIpcClientForTesting(client, hostRunning: true);
        SetPrivateField(vm, "_etwAttributorLastEnabled", false);
        SetPrivateField(vm, "_smartLastEnabled", true);

        var notifications = new List<string>();
        vm.SmartAlertRequested += (_, msg) => notifications.Add(msg);
        client.GetSmartSnapshotsResult = new[] { MakeSnapshot(Guid.NewGuid(), 1, "SN-BAR", 82) };

        await vm.RefreshSmartAsync();

        Assert.AreEqual(0, notifications.Count, "关闭托盘气泡时不应派发气泡");
        StringAssert.Contains(vm.AnomalyStatusBarText, "磨损",
            "状态栏渠道开启时 SMART 告警应出现在状态栏");
    }

    /// <summary>
    /// 升级链路:82 → 96 再触发 1 次通知(升级文案);持续越阈(97)不再触发;
    /// 同一告警行升级为 Critical。
    /// </summary>
    [TestMethod]
    public async Task RefreshSmartAsync_WearUpgrade_NotifiesOncePerTransition_SustainedNoRepeat()
    {
        var (vm, client) = CreateViewModelWithSmart();
        var hostId = Guid.NewGuid();
        var notifications = new List<string>();
        vm.SmartAlertRequested += (_, msg) => notifications.Add(msg);
        var t0 = DateTime.UtcNow;

        client.GetSmartSnapshotsResult = new[] { MakeSnapshot(hostId, 1, "SN-UP", 82, capturedAt: t0) };
        await vm.RefreshSmartAsync();
        Assert.AreEqual(1, notifications.Count, "新建应触发 1 次");

        client.GetSmartSnapshotsResult = new[] { MakeSnapshot(hostId, 2, "SN-UP", 96, capturedAt: t0.AddHours(1)) };
        await vm.RefreshSmartAsync();
        Assert.AreEqual(2, notifications.Count, "升级应再触发 1 次");
        StringAssert.Contains(notifications[1], "已升至 96%");
        StringAssert.Contains(notifications[1], "高危阈值 95%");

        client.GetSmartSnapshotsResult = new[] { MakeSnapshot(hostId, 3, "SN-UP", 97, capturedAt: t0.AddHours(2)) };
        await vm.RefreshSmartAsync();
        Assert.AreEqual(2, notifications.Count, "持续越阈不应重复通知");

        var alerts = vm.HistoryStore.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, "SN-UP");
        Assert.AreEqual(1, alerts.Count, "升级应保持同一告警行");
        Assert.AreEqual((int)AnomalySeverity.Critical, alerts[0].Severity, "升级后应为 Critical");
        Assert.AreEqual(SmartAlertStatus.Active, alerts[0].Status);
    }

    /// <summary>
    /// 重启去重:同一 HistoryStore/临时目录重建 MainViewModel(等效重新 hydration 路径),
    /// 同一 Active 不重复创建/通知。
    /// </summary>
    [TestMethod]
    public async Task RefreshSmartAsync_RestartWithSameStore_DoesNotDuplicateOrNotify()
    {
        var (vm1, client1) = CreateViewModelWithSmart();
        var notifications1 = new List<string>();
        vm1.SmartAlertRequested += (_, msg) => notifications1.Add(msg);
        var hostId = Guid.NewGuid();
        var capturedAt = DateTime.UtcNow;
        client1.GetSmartSnapshotsResult = new[] { MakeSnapshot(hostId, 1, "SN-RESTART", 82, capturedAt: capturedAt) };
        await vm1.RefreshSmartAsync();
        Assert.AreEqual(1, notifications1.Count, "首实例应创建告警并通知");

        // 重启:同一临时目录新建 MainViewModel(新检测器,无内存状态,需从 smart_alerts hydration)
        var (vm2, client2) = CreateViewModelWithSmart();
        var notifications2 = new List<string>();
        vm2.SmartAlertRequested += (_, msg) => notifications2.Add(msg);
        client2.GetSmartSnapshotsResult = new[] { MakeSnapshot(hostId, 1, "SN-RESTART", 82, capturedAt: capturedAt) };

        await vm2.RefreshSmartAsync();

        var alerts = vm2.HistoryStore.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, "SN-RESTART");
        Assert.AreEqual(1, alerts.Count, "重启后同一 Active 不应重复创建");
        Assert.AreEqual(0, notifications2.Count, "重启后 hydration 去重,不应再通知");
    }

    /// <summary>
    /// 快照落库失败:TryUpsertSmartSnapshots 返回 false 时游标不推进、无告警;
    /// 恢复后同一快照重试成功,游标推进并产生告警通知。
    /// </summary>
    [TestMethod]
    public async Task RefreshSmartAsync_SnapshotPersistFailure_KeepsCursorAndRetriesNextRound()
    {
        var (vm, client) = CreateViewModelWithSmart();
        var hostId = Guid.NewGuid();
        var seq1 = MakeSnapshot(hostId, 1, "SN-RETRY", 82);
        client.GetSmartSnapshotsResult = new[] { seq1 };

        // 第一轮:数据库不可用 → 快照落库失败 → 游标不推进、无告警
        SetPrivateField(vm.HistoryStore, "_dbFailed", true);
        await vm.RefreshSmartAsync();
        Assert.AreEqual(0L, (long)GetPrivateField(vm, "_smartLastSequenceNumber")!, "落库失败时序列号游标不得推进");
        Assert.IsNull(GetPrivateField(vm, "_smartLastHostInstanceId"), "落库失败时 HostInstanceId 不得推进");
        Assert.AreEqual(0, vm.HistoryStore.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, null).Count);
        StringAssert.Contains(vm.SmartStatusText, "落库失败",
            $"落库失败应显示可诊断文案,实际:'{vm.SmartStatusText}'");

        // 第二轮:恢复可用 → 同一快照重试成功 → 游标推进并产生告警通知
        SetPrivateField(vm.HistoryStore, "_dbFailed", false);
        var notifications = new List<string>();
        vm.SmartAlertRequested += (_, msg) => notifications.Add(msg);
        client.GetSmartSnapshotsResult = new[] { seq1 };
        await vm.RefreshSmartAsync();
        Assert.AreEqual(1L, (long)GetPrivateField(vm, "_smartLastSequenceNumber")!, "重试成功后游标应推进");
        Assert.AreEqual(1, notifications.Count, "重试成功后应产生告警通知");
        Assert.AreEqual(1, vm.HistoryStore.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, "SN-RETRY").Count);
    }

    /// <summary>
    /// HDD(WearPercent=null)与 Error 非空快照:不告警、不通知(仅落库展示)。
    /// </summary>
    [TestMethod]
    public async Task RefreshSmartAsync_WearNullOrError_NoAlert()
    {
        var (vm, client) = CreateViewModelWithSmart();
        var notifications = new List<string>();
        vm.SmartAlertRequested += (_, msg) => notifications.Add(msg);
        var hostId = Guid.NewGuid();
        client.GetSmartSnapshotsResult = new[]
        {
            MakeSnapshot(hostId, 1, "SN-HDD", null),                       // HDD:无磨损属性
            MakeSnapshot(hostId, 2, "SN-ERR", null, error: "read failed")  // 整体读取失败
        };

        await vm.RefreshSmartAsync();

        Assert.AreEqual(0, vm.HistoryStore.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, null).Count,
            "HDD/Error 快照不得产生告警");
        Assert.AreEqual(0, notifications.Count, "HDD/Error 快照不得通知");
    }

    /// <summary>
    /// 忽略命令:Active 变 Suppressed(状态 2 + SuppressedAt);之后喂同盘越阈快照不再产生新告警;
    /// 撤销规则后重新越阈 → 新 id 新告警并再通知 1 次。
    /// </summary>
    [TestMethod]
    public async Task IgnoreSmartDiskAlert_ClosesActive_SuppressesFuture_RecreateAfterRuleRemoval()
    {
        var (vm, client) = CreateViewModelWithSmart();
        var notifications = new List<string>();
        vm.SmartAlertRequested += (_, msg) => notifications.Add(msg);
        var hostId = Guid.NewGuid();
        var t0 = DateTime.UtcNow;

        // 首轮:创建 Active 告警
        client.GetSmartSnapshotsResult = new[] { MakeSnapshot(hostId, 1, "SN-IGN", 82, capturedAt: t0) };
        await vm.RefreshSmartAsync();
        Assert.AreEqual(1, notifications.Count);

        // 忽略此盘:Active → Suppressed(状态 2 + SuppressedAt),写入永久抑制规则
        Assert.IsTrue(vm.IgnoreSmartDiskAlert("SN-IGN"), "忽略命令应成功");
        var alerts = vm.HistoryStore.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, "SN-IGN");
        Assert.AreEqual(1, alerts.Count, "忽略只更新原行,不新增");
        Assert.AreEqual(SmartAlertStatus.Suppressed, alerts[0].Status, "Active 应变 Suppressed");
        Assert.IsNotNull(alerts[0].SuppressedAt, "应写 SuppressedAt");
        Assert.IsNull(alerts[0].RecoveredAt, "Suppressed 不得伪装成 Recovered");
        Assert.AreEqual(1, vm.GetSuppressionRulesSnapshot()
            .Count(r => r.TargetType == "Disk" && r.TargetValue == "SN-IGN"), "应写入 Disk 抑制规则");

        // 之后喂同盘越阈快照:抑制规则命中 → 不再产生新告警/通知
        client.GetSmartSnapshotsResult = new[] { MakeSnapshot(hostId, 2, "SN-IGN", 90, capturedAt: t0.AddHours(1)) };
        await vm.RefreshSmartAsync();
        Assert.AreEqual(1, notifications.Count, "忽略后不应再通知");
        Assert.AreEqual(1, vm.HistoryStore.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, "SN-IGN").Count,
            "忽略后不应新建告警");

        // 撤销规则后重新越阈 → 新 id 新告警(磨损不会 1h 恢复,新快照时间产生新 id)
        var rule = vm.GetSuppressionRulesSnapshot()
            .First(r => r.TargetType == "Disk" && r.TargetValue == "SN-IGN");
        Assert.IsTrue(vm.TryRemoveSuppressionRule(rule.Id), "撤销抑制规则应成功");
        client.GetSmartSnapshotsResult = new[] { MakeSnapshot(hostId, 3, "SN-IGN", 91, capturedAt: t0.AddHours(2)) };
        await vm.RefreshSmartAsync();
        var after = vm.HistoryStore.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, "SN-IGN");
        Assert.AreEqual(2, after.Count, "撤销后重新越阈应产生新告警行");
        Assert.AreNotEqual(after[0].Id, after[1].Id, "新告警应有新 id");
        Assert.AreEqual(SmartAlertStatus.Active, after[0].Status, "新告警应为 Active");
        Assert.AreEqual(2, notifications.Count, "撤销后重新越阈应再通知 1 次");
    }

    /// <summary>
    /// SMART 禁用路径:ClearVolatileState 后不伪造 Recovered(DB Active 仍 Active);
    /// 重新启用后 hydration 恢复去重(同一 Active 不重复创建/通知)。
    /// 注:生产禁用路径位于 UpdateRuntimeSettingsAsync 的 Enabled true→false 分支
    /// (ClearVolatileState + 重置 hydration 标记);此处直接模拟该分支的 VM 级语义。
    /// </summary>
    [TestMethod]
    public async Task SmartDisablePath_ClearVolatileState_KeepsDbActive_ReenableHydratesDedup()
    {
        var (vm, client) = CreateViewModelWithSmart();
        var notifications = new List<string>();
        vm.SmartAlertRequested += (_, msg) => notifications.Add(msg);
        var hostId = Guid.NewGuid();
        var t0 = DateTime.UtcNow;

        client.GetSmartSnapshotsResult = new[] { MakeSnapshot(hostId, 1, "SN-DIS", 82, capturedAt: t0) };
        await vm.RefreshSmartAsync();
        Assert.AreEqual(1, notifications.Count);

        // 模拟 SMART 禁用路径(与 UpdateRuntimeSettingsAsync true→false 分支一致):
        // 清检测器易失状态 + 重置 hydration 标记;不得触碰 DB。
        var detector = (SmartWearDetector)GetPrivateField(vm, "_smartWearDetector")!;
        detector.ClearVolatileState();
        SetPrivateField(vm, "_smartAlertHydrated", false);

        var alerts = vm.HistoryStore.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, "SN-DIS");
        Assert.AreEqual(SmartAlertStatus.Active, alerts[0].Status, "禁用不得把 Active 伪造为 Recovered");
        Assert.IsNull(alerts[0].RecoveredAt);

        // 重新启用后首刷:hydration 恢复 → 同一 Active 不重复创建/通知
        client.GetSmartSnapshotsResult = new[] { MakeSnapshot(hostId, 2, "SN-DIS", 83, capturedAt: t0.AddHours(1)) };
        await vm.RefreshSmartAsync();
        Assert.AreEqual(1, vm.HistoryStore.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, "SN-DIS").Count,
            "重新启用后不应重复创建告警");
        Assert.AreEqual(1, notifications.Count, "重新启用后 hydration 去重,不应重复通知");
    }

    /// <summary>
    /// hydrated 标记:TryQueryActiveSmartAlerts 失败(注入:破坏 smart_alerts 表)→
    /// 本轮跳过告警检测(无 SmartAlertRequested),状态文本显示可诊断降级文案,
    /// 快照仍正常落库(SMART 数据状态继续更新),游标保留(下一轮重试 hydration)。
    /// </summary>
    [TestMethod]
    public async Task RefreshSmartAsync_HydrationFailure_SkipsDetectionWithDegradedStatus()
    {
        var (vm, client) = CreateViewModelWithSmart();
        var notifications = new List<string>();
        vm.SmartAlertRequested += (_, msg) => notifications.Add(msg);
        var hostId = Guid.NewGuid();
        var capturedAt = DateTime.UtcNow;

        // 破坏 smart_alerts 表,使 TryQueryActiveSmartAlerts 抛异常(模拟数据库恢复失败,
        // 快照表仍正常 → 仅 hydration 失败可注入的路径)
        var conn = (Microsoft.Data.Sqlite.SqliteConnection)GetPrivateField(vm.HistoryStore, "_connection")!;
        // ApplySettings 会启动后台 GenerateDailySummary/PurgeOldData 事务;直接改表必须等它释放连接。
        lock (vm.HistoryStore.SyncGate)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE smart_alerts;";
            cmd.ExecuteNonQuery();
        }

        client.GetSmartSnapshotsResult = new[] { MakeSnapshot(hostId, 1, "SN-HYD", 82, capturedAt: capturedAt) };
        await vm.RefreshSmartAsync();

        // 快照仍正常落库,但本轮跳过告警检测
        var snapshots = vm.HistoryStore.QuerySmartSnapshots("SN-HYD", DateTime.MinValue, DateTime.MaxValue);
        Assert.AreEqual(1, snapshots.Count, "hydration 失败时快照仍应落库");
        StringAssert.Contains(vm.SmartStatusText, "告警暂不可用",
            $"应显示可诊断降级文案,实际:'{vm.SmartStatusText}'");
        Assert.AreEqual(0, notifications.Count, "hydration 失败本轮不得检测/通知");
        // 检测未完成 → 游标保留,下一轮 IPC 按原序号重拉同一批次重试 hydration
        Assert.AreEqual(0L, (long)GetPrivateField(vm, "_smartLastSequenceNumber")!, "hydration 失败时游标不得推进");
        Assert.IsNull(GetPrivateField(vm, "_smartLastHostInstanceId"), "hydration 失败时 HostInstanceId 不得推进");
    }

    /// <summary>
    /// 告警变化落库失败(快照成功,FailSmartAlertWrites 注入)→ 游标不推进、不通知;
    /// 故障清除后下一轮同一批次(同序号)重检落库:检测 id 确定性重算同 id,upsert 幂等覆盖,
    /// 不重复创建告警。
    /// </summary>
    [TestMethod]
    public async Task RefreshSmartAsync_AlertPersistFailure_KeepsCursorAndRetriesSameBatch()
    {
        var (vm, client) = CreateViewModelWithSmart();
        var hostId = Guid.NewGuid();
        var seq1 = MakeSnapshot(hostId, 1, "SN-ALERTFAIL", 82);
        var notifications = new List<string>();
        vm.SmartAlertRequested += (_, msg) => notifications.Add(msg);

        // 第一轮:快照落库成功,但告警变化落库失败 → 游标不推进、无通知
        vm.HistoryStore.FailSmartAlertWrites = true;
        client.GetSmartSnapshotsResult = new[] { seq1 };
        await vm.RefreshSmartAsync();
        Assert.AreEqual(0L, (long)GetPrivateField(vm, "_smartLastSequenceNumber")!,
            "告警落库失败时序列号游标不得推进");
        Assert.IsNull(GetPrivateField(vm, "_smartLastHostInstanceId"),
            "告警落库失败时 HostInstanceId 不得推进");
        Assert.AreEqual(0, notifications.Count, "告警落库失败不得通知");
        Assert.AreEqual(1, vm.HistoryStore.QuerySmartSnapshots("SN-ALERTFAIL", DateTime.MinValue, DateTime.MaxValue).Count,
            "快照本身应已落库(SMART 数据状态仍更新)");
        Assert.AreEqual(0, vm.HistoryStore.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, "SN-ALERTFAIL").Count,
            "告警落库失败不应残留告警行");
        StringAssert.Contains(vm.SmartStatusText, "告警落库失败",
            $"应显示可诊断降级文案,实际:'{vm.SmartStatusText}'");

        // 第二轮:故障清除 → 同一批次(序列号 1)重检落库 → 同 id 告警 + 通知
        vm.HistoryStore.FailSmartAlertWrites = false;
        client.GetSmartSnapshotsResult = new[] { seq1 };
        await vm.RefreshSmartAsync();
        Assert.AreEqual(1L, (long)GetPrivateField(vm, "_smartLastSequenceNumber")!, "重试成功后游标应推进");
        Assert.AreEqual(1, notifications.Count, "重试成功后应通知 1 次");
        var alerts = vm.HistoryStore.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, "SN-ALERTFAIL");
        Assert.AreEqual(1, alerts.Count, "重试应产生 1 条告警(同 id 幂等覆盖,不重复)");
        Assert.AreEqual(SmartAlertStatus.Active, alerts[0].Status);
    }

    /// <summary>
    /// hydration 完成前"忽略此盘":检测器无内存状态(未 hydration)时,IgnoreSmartDiskAlert
    /// 从 DB 兜底查询该序列号 Active 告警并闭合为 Suppressed(状态 2 + SuppressedAt);
    /// 此后喂越阈快照不产生新告警(规则命中,hydration 也不重建)。
    /// </summary>
    [TestMethod]
    public async Task IgnoreSmartDiskAlert_BeforeHydration_ClosesActiveFromDb()
    {
        // 实例 1:落库一条 Active 告警(经正常检测闭环,通知派发过 → NotifiedAt 非空)
        var (vm1, client1) = CreateViewModelWithSmart();
        var hostId = Guid.NewGuid();
        var t0 = DateTime.UtcNow;
        client1.GetSmartSnapshotsResult = new[] { MakeSnapshot(hostId, 1, "SN-PREHYD", 82, capturedAt: t0) };
        await vm1.RefreshSmartAsync();
        Assert.AreEqual(1, vm1.HistoryStore.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, "SN-PREHYD").Count,
            "实例 1 应创建 Active 告警");

        // 实例 2(同一临时目录):新 VM 未触发任何检测(检测器无内存状态,未 hydration)
        var (vm2, client2) = CreateViewModelWithSmart();
        Assert.IsTrue(vm2.IgnoreSmartDiskAlert("SN-PREHYD"), "未 hydration 时忽略命令也应成功");

        var alerts = vm2.HistoryStore.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, "SN-PREHYD");
        Assert.AreEqual(1, alerts.Count, "忽略只更新原行,不新增");
        Assert.AreEqual(SmartAlertStatus.Suppressed, alerts[0].Status, "DB Active 行应被兜底闭合为 Suppressed");
        Assert.IsNotNull(alerts[0].SuppressedAt, "应写 SuppressedAt");
        Assert.IsNull(alerts[0].RecoveredAt, "Suppressed 不得伪装成 Recovered");
        Assert.IsNotNull(alerts[0].NotifiedAt, "兜底闭合不得抹掉原通知时间");
        Assert.AreEqual(1, vm2.GetSuppressionRulesSnapshot()
            .Count(r => r.TargetType == "Disk" && r.TargetValue == "SN-PREHYD"), "应写入 Disk 抑制规则");

        // 此后喂越阈快照:规则命中 → 不产生新告警/通知(且首次检测的 hydration 不重建告警)
        var notifications = new List<string>();
        vm2.SmartAlertRequested += (_, msg) => notifications.Add(msg);
        client2.GetSmartSnapshotsResult = new[] { MakeSnapshot(hostId, 2, "SN-PREHYD", 90, capturedAt: t0.AddHours(1)) };
        await vm2.RefreshSmartAsync();
        Assert.AreEqual(1, vm2.HistoryStore.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, "SN-PREHYD").Count,
            "忽略后不应新建告警");
        Assert.AreEqual(0, notifications.Count, "忽略后不应通知");
    }

    [TestMethod]
    public async Task IgnoreSmartDiskAlert_AlertPersistFailure_RestoresExistingSuppressionRule()
    {
        var (vm, client) = CreateViewModelWithSmart();
        var hostId = Guid.NewGuid();
        var capturedAt = DateTime.UtcNow;
        client.GetSmartSnapshotsResult = new[] { MakeSnapshot(hostId, 1, "SN-ROLLBACK", 82, capturedAt: capturedAt) };
        await vm.RefreshSmartAsync();

        var existingRule = new SuppressionRule
        {
            Id = "existing-rule",
            TargetType = "Disk",
            TargetValue = "SN-ROLLBACK",
            Type = null,
            Direction = null,
            CreatedAt = capturedAt.AddDays(-1),
            ExpiresAt = null
        };
        Assert.IsTrue(vm.HistoryStore.UpsertSuppressionRule(existingRule));
        ((List<SuppressionRule>)GetPrivateField(vm, "_suppressionRules")!).Add(existingRule);

        vm.HistoryStore.FailSmartAlertWrites = true;

        Assert.IsFalse(vm.IgnoreSmartDiskAlert("SN-ROLLBACK"),
            "告警闭合落库失败时忽略操作应失败");

        var dbRules = vm.HistoryStore.QuerySuppressionRules();
        Assert.AreEqual(1, dbRules.Count(r => r.SemanticKey() == existingRule.SemanticKey()),
            "失败回滚不得删除原有同语义抑制规则");
        Assert.AreEqual(existingRule.Id,
            dbRules.Single(r => r.SemanticKey() == existingRule.SemanticKey()).Id,
            "失败回滚应恢复原规则 Id");
        Assert.AreEqual(1, vm.GetSuppressionRulesSnapshot()
            .Count(r => r.SemanticKey() == existingRule.SemanticKey()),
            "失败回滚不得从内存移除原有抑制规则");
    }

    // ===== P2R-H4:异常用户操作写盘不得因关窗取消而丢失 =====

    [TestMethod]
    public void AcknowledgeAnomaly_ImmediatelyDispose_PersistsUserAction()
    {
        var vm = new MainViewModel(historyBaseDirectory: _tempDir);
        vm.ApplySettings(new AppSettings
        {
            CsvExportEnabled = false,
            AnomalyRules = new AnomalyRuleSettings
            {
                Enabled = true,
                BurstWriteBytes = 100,
                BurstReadBytes = long.MaxValue,
                BurstWindowMinutes = 10,
                SustainedHighWriteBytesPerSec = long.MaxValue,
                SustainedHighReadBytesPerSec = long.MaxValue,
                LowSustainedWriteBytesPerSec = long.MaxValue
            }
        });

        vm.UpdateAnomalies(new[] { new DiskSample("C:", 0, 120, DateTime.Now) });
        var item = vm.AnomalyEvents.FirstOrDefault();
        Assert.IsNotNull(item, "前置条件:应产生一条异常事件");
        var eventId = item!.Id;
        Assert.AreEqual(AnomalyStatus.Active, item.Status);

        // 用户点击"确认"后立即关窗(Dispose):旧实现复用 _cts.Token 会取消排队写盘,
        // 导致确认状态丢失,重新打开历史仍显示 Active。
        vm.AcknowledgeAnomalyCommand.Execute(item);
        vm.Dispose();

        using var reopened = new HistoryStore(_tempDir);
        var persisted = reopened.QueryAnomalyEvents(DateTime.MinValue, DateTime.MaxValue)
            .SingleOrDefault(e => e.Id == eventId);
        Assert.IsNotNull(persisted, "确认后立即 Dispose 不得丢失事件写盘");
        Assert.AreEqual(AnomalyStatus.Acknowledged, persisted!.Status, "用户确认状态必须落库");
        Assert.AreEqual(AnomalyUserActions.Acknowledge, persisted.UserAction);
        Assert.IsNotNull(persisted.UserActionAt);
    }

    // ===== P2R-H3:SMART 禁用与在途后台刷新并发 =====

    [TestMethod]
    public async Task SmartDisable_ConcurrentWithInFlightRefresh_DoesNotThrowOrResurrectMemoryState()
    {
        var vm = new MainViewModel(historyBaseDirectory: _tempDir);
        vm.ApplySettings(new AppSettings
        {
            CsvExportEnabled = false,
            Smart = new SmartSettings { Enabled = true, PollIntervalSeconds = 3600 },
            ActualDiskAttribution = new ActualDiskAttributionSettings { Enabled = false }
        });
        var client = new BlockingSmartIpcClient();
        vm.SetIpcClientForTesting(client, hostRunning: true);
        client.Snapshots = new[] { MakeSnapshot(Guid.NewGuid(), 1, "SN-RACE", 82) };

        var refreshTask = vm.RefreshSmartAsync();
        await client.EnteredTask.WaitAsync(TimeSpan.FromSeconds(5));

        // 禁用 SMART(Enabled true→false):同步分支立即递增代次并清空检测器易失状态。
        var disabled = new AppSettings
        {
            CsvExportEnabled = false,
            Smart = new SmartSettings { Enabled = false, PollIntervalSeconds = 3600 },
            ActualDiskAttribution = new ActualDiskAttributionSettings { Enabled = false }
        };
        var disableTask = vm.UpdateRuntimeSettingsAsync(disabled);

        // 放行被阻塞的 IPC 响应,让禁用前发起的在途刷新继续执行后台落库/检测链路。
        client.ReleaseResponse();
        await Task.WhenAll(refreshTask, disableTask).WaitAsync(TimeSpan.FromSeconds(15));
        vm.Dispose();

        var detector = (SmartWearDetector)GetPrivateField(vm, "_smartWearDetector")!;
        var statesField = typeof(SmartWearDetector).GetField("_states",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.IsNotNull(statesField, "SmartWearDetector 应保留 _states 字段");
        var states = (System.Collections.IDictionary)statesField!.GetValue(detector)!;
        Assert.AreEqual(0, states.Count, "SMART 禁用后在途检测不得复活检测器内存状态");
        Assert.AreEqual(false, (bool)GetPrivateField(vm, "_smartAlertHydrated")!,
            "SMART 禁用后 hydration 标记不得被在途检测置回 true");
    }

    // ===== 辅助方法 =====

    private static void SetPrivateField(object target, string fieldName, object? value)
    {
        var field = target.GetType().GetField(fieldName,
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException($"字段 {fieldName} 不存在于 {target.GetType().Name}");
        field.SetValue(target, value);
    }

    private static object? GetPrivateField(object target, string fieldName)
    {
        var field = target.GetType().GetField(fieldName,
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException($"字段 {fieldName} 不存在于 {target.GetType().Name}");
        return field.GetValue(target);
    }

    /// <summary>
    /// IPC 闸门串行化测试专用替身:GetSmartSnapshotsAsync 内部记录"同时进入的最大并发数",
    /// 并 await 150ms 放大交叉窗口。其他成员与 FakeIpcClient 语义一致(空实现/成功)。
    /// </summary>
    private sealed class GateTrackingIpcClient : IIpcClient
    {
        private readonly object _trackGate = new();
        private int _currentEntries;
        private int _maxConcurrentEntries;

        public Queue<IReadOnlyList<IpcSmartSnapshotRecord>> SmartSnapshotResponses { get; } = new();
        public int SmartSnapshotCallCount { get; private set; }

        public int MaxConcurrentEntries
        {
            get { lock (_trackGate) return _maxConcurrentEntries; }
        }

        public bool IsConnected => true;
        public ProtocolInfo? ProtocolInfo { get; set; }
        public string? LastError { get; set; }

        public Task<bool> ConnectAsync(string pipeName, string nonce, int timeoutMs = IpcProtocol.ConnectTimeoutMs)
        {
            LastError = null;
            return Task.FromResult(true);
        }

        public Task<TraceHostStatus?> GetStatusAsync(CancellationToken ct = default) => Task.FromResult<TraceHostStatus?>(null);

        public Task<IReadOnlyList<SnapshotRecord>> GetSnapshotsAsync(long afterSequence, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SnapshotRecord>>(Array.Empty<SnapshotRecord>());

        public async Task<IReadOnlyList<IpcSmartSnapshotRecord>> GetSmartSnapshotsAsync(long afterSequence, CancellationToken ct = default)
        {
            IReadOnlyList<IpcSmartSnapshotRecord> result;
            lock (_trackGate)
            {
                _currentEntries++;
                if (_currentEntries > _maxConcurrentEntries)
                {
                    _maxConcurrentEntries = _currentEntries;
                }
                SmartSnapshotCallCount++;
                result = SmartSnapshotResponses.Count > 0
                    ? SmartSnapshotResponses.Dequeue()
                    : Array.Empty<IpcSmartSnapshotRecord>();
            }
            try
            {
                // 放大 await 间隙:若闸门失效,两次调用会在此窗口内交叉(并发数变为 2)
                await Task.Delay(150, ct);
                return result;
            }
            finally
            {
                lock (_trackGate)
                {
                    _currentEntries--;
                }
            }
        }

        public Task<ProtocolInfo?> GetProtocolInfoAsync(CancellationToken ct = default) => Task.FromResult<ProtocolInfo?>(null);

        public Task<bool> StopAsync(CancellationToken ct = default) => Task.FromResult(true);

        public void Disconnect() { }

        public void Dispose() { }
    }

    /// <summary>
    /// P2R-H3 并发测试专用替身:GetSmartSnapshotsAsync 进入后阻塞在可控门闩上,
    /// 让测试在"IPC 在途"窗口内触发 SMART 禁用,再放行验证在途检测不复活内存状态。
    /// </summary>
    private sealed class BlockingSmartIpcClient : IIpcClient
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task EnteredTask => _entered.Task;
        public void ReleaseResponse() => _release.TrySetResult();

        public IReadOnlyList<IpcSmartSnapshotRecord> Snapshots { get; set; }
            = Array.Empty<IpcSmartSnapshotRecord>();

        public bool IsConnected => true;
        public ProtocolInfo? ProtocolInfo { get; set; }
        public string? LastError { get; set; }

        public Task<bool> ConnectAsync(string pipeName, string nonce, int timeoutMs = IpcProtocol.ConnectTimeoutMs)
        {
            LastError = null;
            return Task.FromResult(true);
        }

        public Task<TraceHostStatus?> GetStatusAsync(CancellationToken ct = default)
            => Task.FromResult<TraceHostStatus?>(null);

        public Task<IReadOnlyList<SnapshotRecord>> GetSnapshotsAsync(long afterSequence, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SnapshotRecord>>(Array.Empty<SnapshotRecord>());

        public async Task<IReadOnlyList<IpcSmartSnapshotRecord>> GetSmartSnapshotsAsync(
            long afterSequence, CancellationToken ct = default)
        {
            _entered.TrySetResult();
            await _release.Task.WaitAsync(ct).ConfigureAwait(false);
            return Snapshots;
        }

        public Task<ProtocolInfo?> GetProtocolInfoAsync(CancellationToken ct = default)
            => Task.FromResult<ProtocolInfo?>(null);

        public Task<bool> StopAsync(CancellationToken ct = default) => Task.FromResult(true);

        public void Disconnect() { }

        public void Dispose() { }
    }
}
