using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Attribution.Core;
using DiskIoStats.Config;
using DiskIoStats.History;
using DiskIoStats.Stats;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

/// <summary>
/// Phase 2 Task 2:ETW 窗口→分钟桶累加器测试。
/// 纯类测试覆盖窗口 sum/Windows 计数/跨分钟归属/closed-current flush;
/// VM 集成测试覆盖落盘接线/backlog 丢弃/写失败/Dispose flush。
/// </summary>
[TestClass]
public sealed class AppDiskAccumulatorTests
{
    private const long SessionId = 42;

    // ============== 纯类测试(AppDiskMinuteAccumulator) ==============

    private static ProcessDiskIoSample Sample(
        string processName, string drive, long read, long write,
        int pid = 1, AttributionConfidence confidence = AttributionConfidence.High)
    {
        return new ProcessDiskIoSample(
            Pid: pid,
            ProcessName: processName,
            ExecutablePath: null,
            TargetDrive: drive,
            ReadBytes: read,
            WriteBytes: write,
            Timestamp: DateTime.UtcNow,
            Confidence: confidence,
            TopFiles: Array.Empty<FileIoStat>());
    }

    private static SnapshotRecord Snapshot(long seq, DateTime windowEndedAt, params ProcessDiskIoSample[] samples)
    {
        return new SnapshotRecord(
            HostInstanceId: Guid.NewGuid(),
            SequenceNumber: seq,
            WindowStartedAt: windowEndedAt.AddSeconds(-5),
            WindowEndedAt: windowEndedAt,
            GeneratedAt: windowEndedAt,
            Samples: samples,
            Status: new EtwAttributionStatus { State = EtwAttributionState.Running });
    }

    [TestMethod]
    public void AddSnapshots_TwoWindows_SameKeyAccumulatesBytesAndCountsWindows()
    {
        var acc = new AppDiskMinuteAccumulator();
        var minute = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local);

        acc.AddSnapshots(SessionId, new[]
        {
            Snapshot(1, minute.AddSeconds(30), Sample("chrome", "C:", 100, 200)),            // 12:00:30 → 分钟 12:00
            Snapshot(2, minute.AddMinutes(1).AddSeconds(-30), Sample("chrome", "C:", 50, 60)) // 12:00:30 → 分钟 12:00
        });

        var stats = acc.DrainAll();
        Assert.AreEqual(1, stats.Count, "同 app×disk×分钟应合并为一个桶");
        Assert.AreEqual("chrome", stats[0].AppName);
        Assert.AreEqual("C:", stats[0].DiskId);
        Assert.AreEqual(150, stats[0].ReadBytes, "两窗口字节累加");
        Assert.AreEqual(260, stats[0].WriteBytes);
        Assert.AreEqual(2, stats[0].SampleCount, "不同窗口各计 1 个 Windows");
        Assert.AreEqual(SessionId, stats[0].SessionId);
    }

    [TestMethod]
    public void AddSnapshots_SameWindowMultiplePids_SameKeyWindowsCountsOnce()
    {
        var acc = new AppDiskMinuteAccumulator();
        var minute = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local);

        // 同一窗口内两个不同 PID 的同名进程写同一盘:字节累加,Windows 只 +1
        acc.AddSnapshots(SessionId, new[]
        {
            Snapshot(1, minute.AddMinutes(1).AddSeconds(-1),
                Sample("chrome", "C:", 100, 200, pid: 101),
                Sample("chrome", "C:", 50, 60, pid: 102))
        });

        var stats = acc.DrainAll();
        Assert.AreEqual(1, stats.Count);
        Assert.AreEqual(150, stats[0].ReadBytes);
        Assert.AreEqual(1, stats[0].SampleCount, "同窗口同键 Windows 只计 1");
    }

    [TestMethod]
    public void AddSnapshots_CrossMinute_ByWindowEndedAt()
    {
        var acc = new AppDiskMinuteAccumulator();
        var minute = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local);

        // 两个窗口结束于不同分钟 → 两个桶(按 WindowEndedAt 归属,而非调用时刻)
        acc.AddSnapshots(SessionId, new[]
        {
            Snapshot(1, minute.AddMinutes(1).AddSeconds(-1), Sample("a", "C:", 10, 0)),
            Snapshot(2, minute.AddMinutes(2).AddSeconds(-1), Sample("a", "C:", 20, 0))
        });

        var stats = acc.DrainAll();
        Assert.AreEqual(2, stats.Count, "跨分钟应分桶");
        Assert.IsTrue(stats.All(s => s.SampleCount == 1));
        Assert.AreEqual(2, stats.Select(s => s.MinuteStart).Distinct().Count());
    }

    [TestMethod]
    public void DrainClosed_KeepsCurrentMinuteInMemory()
    {
        var acc = new AppDiskMinuteAccumulator();
        var minute = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local);

        acc.AddSnapshots(SessionId, new[]
        {
            Snapshot(1, minute.AddMinutes(1).AddSeconds(-1), Sample("a", "C:", 10, 0)), // 已关闭
            Snapshot(2, minute.AddMinutes(2).AddSeconds(-1), Sample("b", "D:", 20, 0))  // 已关闭
        });
        // 当前分钟 = 12:03(不落盘)
        var closed = acc.DrainClosed(minute.AddMinutes(3));
        Assert.AreEqual(2, closed.Count);
        Assert.IsFalse(acc.HasPending, "closed 全部取走后无残留");

        // 当前分钟桶留在内存(结束于 12:03:59 → 分钟 12:03 = currentMinuteStart)
        acc.AddSnapshots(SessionId, new[]
        {
            Snapshot(3, minute.AddMinutes(4).AddSeconds(-1), Sample("c", "C:", 30, 0))
        });
        var closed2 = acc.DrainClosed(minute.AddMinutes(3));
        Assert.AreEqual(0, closed2.Count, "当前分钟不落盘");
        Assert.IsTrue(acc.HasPending, "当前分钟留在内存");
        var all = acc.DrainAll();
        Assert.AreEqual(1, all.Count);
        Assert.AreEqual(minute.AddMinutes(3), all[0].MinuteStart);
    }

    [TestMethod]
    public void AddSnapshots_ZeroBytesGroup_NotProduced()
    {
        var acc = new AppDiskMinuteAccumulator();
        var minute = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local);

        acc.AddSnapshots(SessionId, new[]
        {
            Snapshot(1, minute.AddMinutes(1).AddSeconds(-1),
                Sample("a", "C:", 0, 0),
                Sample("", "", 0, 0)) // 空名空盘 + 零字节:不产出
        });

        Assert.IsFalse(acc.HasPending, "无读写字节不生成可视化行");
    }

    [TestMethod]
    public void AddSnapshots_EmptyNames_UseUnknown()
    {
        var acc = new AppDiskMinuteAccumulator();
        var minute = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local);

        acc.AddSnapshots(SessionId, new[]
        {
            Snapshot(1, minute.AddMinutes(1).AddSeconds(-1), Sample("", "", 100, 0))
        });

        var stats = acc.DrainAll();
        Assert.AreEqual(1, stats.Count);
        Assert.AreEqual("<unknown>", stats[0].AppName);
        Assert.AreEqual("<unknown>", stats[0].DiskId);
    }

    [TestMethod]
    public void NormalizeMinute_UtcConvertedToLocal()
    {
        var utc = new DateTime(2026, 1, 1, 4, 0, 30, DateTimeKind.Utc);
        var normalized = AppDiskMinuteAccumulator.NormalizeMinute(utc);
        Assert.AreEqual(0, normalized.Second, "截断到分钟");
        Assert.AreEqual(DateTimeKind.Local, normalized.Kind);
        Assert.AreEqual(utc.ToLocalTime().Minute, normalized.Minute);
    }

    [TestMethod]
    public void Clear_DiscardsAllBuckets()
    {
        var acc = new AppDiskMinuteAccumulator();
        var minute = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local);
        acc.AddSnapshots(SessionId, new[] { Snapshot(1, minute.AddMinutes(1).AddSeconds(-1), Sample("a", "C:", 10, 0)) });

        acc.Clear();
        Assert.IsFalse(acc.HasPending);
        Assert.AreEqual(0, acc.DrainAll().Count);
    }

    // ============== VM 集成测试(落盘接线/backlog/失败/Dispose) ==============

    private string _tempDir = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_AppDisk_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private (MainViewModel vm, FakeIpcClient client) CreateVmWithEtw()
    {
        var vm = new MainViewModel(historyBaseDirectory: _tempDir);
        vm.ApplySettings(new AppSettings
        {
            CsvExportEnabled = false,
            ActualDiskAttribution = new ActualDiskAttributionSettings { Enabled = true }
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

    private static SnapshotRecord[] TwoWindowSnapshots(DateTime baseMinute)
    {
        // 两窗口结束于同一过去分钟(baseMinute 整分钟起点):5s 窗口真实场景下同分钟多窗口
        return new[]
        {
            Snapshot(1, baseMinute.AddSeconds(30), Sample("chrome", "C:", 100, 200)),
            Snapshot(2, baseMinute.AddMinutes(1).AddSeconds(-30), Sample("chrome", "C:", 50, 60))
        };
    }

    [TestMethod]
    public async Task RefreshThenMinuteTick_PersistsClosedBuckets()
    {
        var (vm, client) = CreateVmWithEtw();
        var baseMinute = DateTime.Now.AddMinutes(-10);
        client.GetSnapshotsResult = TwoWindowSnapshots(baseMinute);

        List<AppDiskMinuteStat>? captured = null;
        vm.AppDiskPersistOverride = stats => captured = stats.ToList();

        await vm.RefreshActualDiskAttributionAsync();
        Assert.IsTrue(vm.AppDiskAccumulatorHasPendingForTesting, "刷新后桶应有数据");

        vm.MinuteTickForTesting();
        Assert.IsNotNull(captured, "分钟 tick 应落盘已关闭分钟");
        Assert.AreEqual(1, captured!.Count, "两窗口同分钟合并为一个桶");
        Assert.AreEqual(2, captured[0].SampleCount);
        Assert.AreEqual(vm.CurrentSessionIdForTesting, captured[0].SessionId, "SessionId 透传,不默认 0");
        Assert.IsFalse(vm.AppDiskAccumulatorHasPendingForTesting, "落盘后桶清空");
    }

    [TestMethod]
    public async Task DropBacklogOnPause_FirstRefreshAfterResume_DiscardsOldWindows()
    {
        var (vm, client) = CreateVmWithEtw();
        var baseMinute = DateTime.Now.AddMinutes(-10);
        client.GetSnapshotsResult = TwoWindowSnapshots(baseMinute);
        List<AppDiskMinuteStat>? captured = null;
        vm.AppDiskPersistOverride = stats => captured = stats.ToList();

        // 暂停:清桶 + 置 backlog 丢弃标志
        vm.DropAttributionBacklogOnPause();
        Assert.IsFalse(vm.AppDiskAccumulatorHasPendingForTesting);

        // 恢复首刷:只推进游标,不入桶
        await vm.RefreshActualDiskAttributionAsync();
        Assert.IsFalse(vm.AppDiskAccumulatorHasPendingForTesting, "恢复首刷不得入桶");

        vm.MinuteTickForTesting();
        Assert.IsNull(captured, "首刷积压窗口不得落盘");

        // 二刷:恢复正常累加
        await vm.RefreshActualDiskAttributionAsync();
        Assert.IsTrue(vm.AppDiskAccumulatorHasPendingForTesting, "二刷恢复正常累加");
    }

    [TestMethod]
    public async Task ApplySettings_DisablingProcessCollection_DropsAppDiskBacklog()
    {
        var (vm, client) = CreateVmWithEtw();
        var currentMinute = new DateTime(DateTime.Now.Year, DateTime.Now.Month, DateTime.Now.Day,
            DateTime.Now.Hour, DateTime.Now.Minute, 0, DateTimeKind.Local);
        client.GetSnapshotsResult = new[]
        {
            Snapshot(1, currentMinute.AddSeconds(20), Sample("chrome", "C:", 100, 200))
        };

        await vm.RefreshActualDiskAttributionAsync();
        Assert.IsTrue(vm.AppDiskAccumulatorHasPendingForTesting);

        vm.ApplySettings(new AppSettings
        {
            CsvExportEnabled = false,
            ProcessCollectionEnabled = false,
            ActualDiskAttribution = new ActualDiskAttributionSettings { Enabled = true }
        });

        Assert.IsFalse(vm.AppDiskAccumulatorHasPendingForTesting,
            "关闭 ProcessCollection 时必须清理未闭合 app_disk 桶");
    }

    [TestMethod]
    public async Task PersistWriterFailure_BucketCleared_NoCrash()
    {
        var (vm, client) = CreateVmWithEtw();
        var baseMinute = DateTime.Now.AddMinutes(-10);
        client.GetSnapshotsResult = TwoWindowSnapshots(baseMinute);
        vm.AppDiskPersistOverride = _ => throw new InvalidOperationException("db down");

        await vm.RefreshActualDiskAttributionAsync();
        vm.MinuteTickForTesting(); // 内部 catch 记日志,不抛

        Assert.IsFalse(vm.AppDiskAccumulatorHasPendingForTesting, "DrainClosed 已取走桶,失败不重试");
    }

    [TestMethod]
    public async Task Dispose_FlushesCurrentBucketSync()
    {
        var (vm, client) = CreateVmWithEtw();
        var baseMinute = DateTime.Now.AddMinutes(-10);
        client.GetSnapshotsResult = TwoWindowSnapshots(baseMinute);
        List<AppDiskMinuteStat>? captured = null;
        vm.AppDiskPersistOverride = stats => captured = stats.ToList();

        await vm.RefreshActualDiskAttributionAsync();
        Assert.IsTrue(vm.AppDiskAccumulatorHasPendingForTesting);

        vm.Dispose(); // 内部 FlushAppDiskMinuteBucketSync(DrainAll 含当前分钟)

        Assert.IsNotNull(captured, "Dispose 应交接当前桶");
        Assert.IsTrue(captured!.Count >= 1);
    }

    [TestMethod]
    public async Task Reset_ClearsCurrentAppDiskBucket()
    {
        var (vm, client) = CreateVmWithEtw();
        var currentMinute = new DateTime(DateTime.Now.Year, DateTime.Now.Month, DateTime.Now.Day,
            DateTime.Now.Hour, DateTime.Now.Minute, 0, DateTimeKind.Local);
        client.GetSnapshotsResult = new[]
        {
            Snapshot(1, currentMinute.AddSeconds(20), Sample("chrome", "C:", 100, 200))
        };

        await vm.RefreshActualDiskAttributionAsync();
        Assert.IsTrue(vm.AppDiskAccumulatorHasPendingForTesting);

        vm.Reset();

        Assert.IsFalse(vm.AppDiskAccumulatorHasPendingForTesting,
            "Reset 不得把重置前的当前分钟 app_disk 数据带入重置后的区间");
    }

    [TestMethod]
    public async Task Refresh_HostInstanceChange_DropsPreviousHostBucket()
    {
        var (vm, client) = CreateVmWithEtw();
        var baseMinute = DateTime.Now.AddMinutes(-10);
        var host1 = Guid.NewGuid();
        var host2 = Guid.NewGuid();
        client.GetSnapshotsResult = new[]
        {
            Snapshot(1, baseMinute.AddSeconds(20), Sample("old-host", "C:", 100, 0)) with { HostInstanceId = host1 }
        };

        await vm.RefreshActualDiskAttributionAsync();
        Assert.IsTrue(vm.AppDiskAccumulatorHasPendingForTesting);

        client.GetSnapshotsResult = new[]
        {
            Snapshot(1, baseMinute.AddSeconds(40), Sample("new-host", "C:", 7, 0)) with { HostInstanceId = host2 }
        };
        List<AppDiskMinuteStat>? captured = null;
        vm.AppDiskPersistOverride = stats => captured = stats.ToList();

        await vm.RefreshActualDiskAttributionAsync();
        vm.MinuteTickForTesting();

        Assert.IsNotNull(captured);
        Assert.AreEqual(1, captured!.Count);
        Assert.AreEqual("new-host", captured[0].AppName);
        Assert.AreEqual(7, captured[0].ReadBytes);
    }

    [TestMethod]
    public async Task ResetTraceHostState_ClearsBucket()
    {
        var (vm, client) = CreateVmWithEtw();
        var baseMinute = DateTime.Now.AddMinutes(-10);
        client.GetSnapshotsResult = TwoWindowSnapshots(baseMinute);

        // 先刷新入桶,再关闭 ETW(经 ApplyActualDiskAttributionSettingsAsync → StopTraceHostAsync → ResetTraceHostState)
        await vm.RefreshActualDiskAttributionAsync();
        Assert.IsTrue(vm.AppDiskAccumulatorHasPendingForTesting);

        // ApplySettings 只存设置;InitializeActualDiskAttributionAsync 触发完整 Apply 流程
        vm.ApplySettings(new AppSettings
        {
            CsvExportEnabled = false,
            ActualDiskAttribution = new ActualDiskAttributionSettings { Enabled = false }
        });
        await vm.InitializeActualDiskAttributionAsync();

        Assert.IsFalse(vm.AppDiskAccumulatorHasPendingForTesting, "ETW 关闭/重启路径应清理未闭合桶");
    }
}
