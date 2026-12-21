using System.IO;
using System.Threading.Tasks;
using DiskIoStats.Config;
using DiskIoStats.History;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DiskIoStats.Tests;

/// <summary>
/// 对账挂载(<see cref="MainViewModel.ReconcileSmartWindows"/>)的集成测试:
/// 喂进固定的 SMART 快照与分钟行,断言真正落库的判定状态、比值与窗口键。
/// 纯函数分支覆盖在 HistoryReconcileTests,这里只测"接线"是否正确。
/// 依赖 HistoryStoreTests.AssemblyInit 已注册 SQLitePCL provider 并重定向错误日志。
/// </summary>
[TestClass]
public class MainViewModelReconcileTests
{
    private const int Quantum = 512_000;
    private const string Serial = "SN-TEST";

    private string _dir = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), "DiskIoStats_ReconcileVm_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* 忽略 */ }
    }

    /// <summary>下一个整分钟起点:保证窗口完全落在本测试新建的未闭合会话内(覆盖度 100%)。</summary>
    private static DateTime NextMinute()
    {
        var n = DateTime.Now;
        return new DateTime(n.Year, n.Month, n.Day, n.Hour, n.Minute, 0).AddMinutes(1);
    }

    private static SmartSnapshotRecord Snap(DateTime at, long? read, long? write, string transport = "NVMe") => new()
    {
        PhysicalSerial = Serial,
        CapturedAt = at,
        TotalBytesRead = read,
        TotalBytesWritten = write,
        Transport = transport,
        Model = "Test Device",
        LogicalDrives = """["C:"]""",
    };

    private static DiskMinuteStat Minute(long session, DateTime minuteStart, long read, long write) => new()
    {
        SessionId = session,
        DiskId = "C:",
        MinuteStart = minuteStart,
        ReadBytes = read,
        WriteBytes = write,
        PeakReadBps = read,
        PeakWriteBps = write,
        AvgReadBps = read,
        AvgWriteBps = write,
        SampleCount = 60,
    };

    private static void SeedMinutes(HistoryStore store, long session, DateTime t, long totalBytes, int minutes = 60)
    {
        var per = totalBytes / minutes;
        var rows = Enumerable.Range(0, minutes)
            .Select(i => Minute(session, t.AddMinutes(i), per, per))
            .ToArray();
        store.UpsertDiskMinuteStats(rows);
    }

    [TestMethod]
    public void ReconcileSmartWindows_PersistsJudgementForWindowEndingInScope()
    {
        using var vm = new MainViewModel(historyBaseDirectory: _dir);
        vm.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = false });
        var t = NextMinute();
        var windowEnd = t.AddHours(1);
        var deviceBytes = (long)Quantum * 400;          // 204,800,000 B,远超样本下限

        vm.HistoryStore.UpsertSmartSnapshots(new[] { Snap(t, 0, 0), Snap(windowEnd, deviceBytes, deviceBytes) });
        SeedMinutes(vm.HistoryStore, vm.CurrentSessionIdForTesting, t, deviceBytes);

        Assert.AreEqual(1, vm.ReconcileSmartWindows(t, windowEnd));

        var rec = vm.HistoryStore.QueryReconciliations(Serial).Single();
        Assert.AreEqual(ReconcileState.WithinTolerance, rec.State);
        Assert.AreEqual(t, rec.WindowFrom);
        Assert.AreEqual(windowEnd, rec.WindowTo);
        Assert.AreEqual(deviceBytes, rec.DeviceWriteBytes, "窗口右端恰好是本次快照 → 设备侧增量即累计差");
        Assert.AreEqual(3600, rec.WindowSeconds, 6, "窗口 = 相邻快照间隔,不是自然小时");
        Assert.AreEqual(3600, rec.CoveredSeconds, 6, "未闭合会话按窗口右端截断 → 覆盖度满");
        Assert.AreEqual(1.0, rec.WriteRatio!.Value, 3);
        Assert.AreEqual("""["C:"]""", rec.DiskIds);
        Assert.AreEqual(Quantum, rec.QuantizationBytes);
    }

    [TestMethod]
    public void ReconcileSmartWindows_OverlappingMonitoringGap_PersistsCoverageInsufficientAndBlanksCard()
    {
        using var vm = new MainViewModel(historyBaseDirectory: _dir);
        vm.ApplySettings(SmartOnSettings());
        var t = NextMinute();
        var windowEnd = t.AddHours(1);
        var deviceBytes = (long)Quantum * 400;

        var gapId = vm.HistoryStore.BeginMonitoringGap(t.AddMinutes(10));
        Assert.IsTrue(vm.HistoryStore.CloseMonitoringGap(gapId, t.AddMinutes(20)));
        vm.HistoryStore.UpsertSmartSnapshots(new[] { Snap(t, 0, 0), Snap(windowEnd, deviceBytes, deviceBytes) });
        SeedMinutes(vm.HistoryStore, vm.CurrentSessionIdForTesting, t, deviceBytes);

        Assert.AreEqual(1, vm.ReconcileSmartWindows(t, windowEnd));

        var rec = vm.HistoryStore.QueryReconciliations(Serial).Single();
        Assert.AreEqual(ReconcileState.OsCoverageInsufficient, rec.State,
            "单会话覆盖满但窗口跨已记录暂停 gap,不得判成设备/OS 偏差");

        vm.AttachCollector(new FixedCollector(new[] { new DiskSample("C:", 100, 200, DateTime.Now) }));
        vm.Refresh();
        var card = vm.Disks.Single(d => d.DiskId == "C:");
        Assert.AreEqual(string.Empty, card.DeviceVerificationText,
            "覆盖不足结论不得在磁盘卡片上显示验证文字");
    }

    [TestMethod]
    public void ReconcileSmartWindows_IdleDiskWithNoMinutes_StillRecordsDeviceSideOnlyWindow()
    {
        // OS 侧一分钟行都没有:覆盖度按会话算(仍然满),两侧都是 0 → SmallSample,不判异常。
        using var vm = new MainViewModel(historyBaseDirectory: _dir);
        vm.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = false });
        var t = NextMinute();
        vm.HistoryStore.UpsertSmartSnapshots(new[] { Snap(t, 100, 100), Snap(t.AddHours(1), 100 + Quantum, 100 + Quantum) });

        Assert.AreEqual(1, vm.ReconcileSmartWindows(t, t.AddHours(1)));

        var rec = vm.HistoryStore.QueryReconciliations(Serial).Single();
        Assert.AreEqual(ReconcileState.SmallSample, rec.State);
        Assert.AreEqual(0, rec.OsWriteBytes);
        Assert.AreEqual(Quantum, rec.DeviceWriteBytes);
    }

    [TestMethod]
    public void ReconcileSmartWindows_SataDiskIsRegisteredAsNeedingCalibration()
    {
        // M1 只判 NVMe:SATA 计数在动也不能换算,但必须留一行状态记录,界面才能区分"待标定"与"没数据"。
        using var vm = new MainViewModel(historyBaseDirectory: _dir);
        vm.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = false });
        var t = NextMinute();
        vm.HistoryStore.UpsertSmartSnapshots(new[]
        {
            Snap(t, 0, 0, "SATA"), Snap(t.AddHours(1), 3, 0, "SATA"),
        });
        SeedMinutes(vm.HistoryStore, vm.CurrentSessionIdForTesting, t, 1_536);

        Assert.AreEqual(1, vm.ReconcileSmartWindows(t, t.AddHours(1)));

        var rec = vm.HistoryStore.QueryReconciliations(Serial).Single();
        Assert.AreEqual(ReconcileState.NeedsUnitCalibration, rec.State);
        Assert.IsNull(rec.WriteRatio, "单位未标定时不得给出比值结论");
        Assert.AreEqual(0, rec.QuantizationBytes);
    }

    [TestMethod]
    public void ReconcileSmartWindows_WindowBeforeAnySession_IsNotJudged()
    {
        // 窗口整体早于本进程任何会话:应用当时根本没在跑,OS 半边必然是少的,
        // 就算分钟行看起来"填满"了窗口也不能读成 OSUnderReports。
        using var vm = new MainViewModel(historyBaseDirectory: _dir);
        vm.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = false });
        var from = DateTime.Now.AddHours(-2);
        var to = from.AddHours(1);
        var deviceBytes = (long)Quantum * 400;
        vm.HistoryStore.UpsertSmartSnapshots(new[] { Snap(from, 0, 0), Snap(to, deviceBytes, deviceBytes) });
        SeedMinutes(vm.HistoryStore, vm.CurrentSessionIdForTesting, from.AddMinutes(1), deviceBytes);

        Assert.AreEqual(1, vm.ReconcileSmartWindows(from, to));

        var rec = vm.HistoryStore.QueryReconciliations(Serial).Single();
        Assert.AreEqual(ReconcileState.OsCoverageInsufficient, rec.State);
        Assert.AreEqual(0, rec.CoveredSeconds, "没有会话与该窗口相交");
        Assert.IsTrue(rec.OsWriteBytes > 0, "分钟行确实写进去了 —— 拦住判定的是覆盖度,不是空数据");
        Assert.IsNull(rec.WriteRatio);
    }

    [TestMethod]
    public void ReconcileSmartWindows_OnlyRecomputesWindowsWhoseRightEdgeIsInScope()
    {
        using var vm = new MainViewModel(historyBaseDirectory: _dir);
        vm.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = false });
        var t = NextMinute();
        vm.HistoryStore.UpsertSmartSnapshots(new[]
        {
            Snap(t, 0, 0), Snap(t.AddHours(1), Quantum, Quantum), Snap(t.AddHours(2), Quantum * 2, Quantum * 2),
        });

        Assert.AreEqual(1, vm.ReconcileSmartWindows(t.AddMinutes(90), t.AddHours(2)));
        Assert.AreEqual(2, vm.ReconcileSmartWindows(t, t.AddHours(2)), "补齐范围时两个窗口都要重算(幂等覆盖)");
        Assert.AreEqual(2, vm.HistoryStore.QueryReconciliations(Serial).Count);
        Assert.AreEqual(0, vm.ReconcileSmartWindows(t.AddHours(3), t.AddHours(4)), "范围外没有窗口可算");
    }
    // ===== 卡片上的校验状态标注 =====

    [TestMethod]
    public void DescribeVerification_MapsEachStateToPlainText()
    {
        Assert.AreEqual("已与设备读写计数核对",
            DiskViewModel.DescribeVerification(ReconcileState.WithinTolerance, 1.01, 1.0));
        Assert.AreEqual("比设备计数多记 27%",
            DiskViewModel.DescribeVerification(ReconcileState.OsOverReports, 1.271, 1.0));
        Assert.AreEqual("比设备计数少记 86%",
            DiskViewModel.DescribeVerification(ReconcileState.OsUnderReports, 0.143, 1.0));
        Assert.AreEqual("设备计数单位待标定",
            DiskViewModel.DescribeVerification(ReconcileState.NeedsUnitCalibration, null, null));
        Assert.AreEqual("设备无累计读写计数",
            DiskViewModel.DescribeVerification(ReconcileState.NoDeviceCounter, null, null));
        // 说不清就不说:未采集 / 覆盖不足 / 样本太小都不该占用界面。
        foreach (var silent in new[] { ReconcileState.NotCollected,
                       ReconcileState.OsCoverageInsufficient, ReconcileState.SmallSample })
            Assert.AreEqual(string.Empty, DiskViewModel.DescribeVerification(silent, 1.2, 0.3),
                $"{silent} 不该产生卡片文本");
    }

    [TestMethod]
    public void DescribeVerification_KeepsAtLeastOnePercentAndIgnoresNonFiniteRatio()
    {
        // Infinity 只说明"设备侧没动而 OS 有字节",显示事实而非伪造百分比。
        const string noDeviceIncrease = "OS 统计有读写，但设备累计计数未增加";
        Assert.AreEqual(noDeviceIncrease,
            DiskViewModel.DescribeVerification(ReconcileState.OsOverReports, double.PositiveInfinity, null));
        Assert.AreEqual(noDeviceIncrease,
            DiskViewModel.DescribeVerification(ReconcileState.OsOverReports, 1.0, double.PositiveInfinity));
        // 偏差不足 0.5% 也至少报 1%,避免"多记 0%"这种自相矛盾的文案。
        Assert.AreEqual("比设备计数多记 1%",
            DiskViewModel.DescribeVerification(ReconcileState.OsOverReports, 1.002, 1.0));
    }

    [TestMethod]
    public void DescribeVerification_ReportsOnlyTheDirectionsWithRatios()
    {
        Assert.AreEqual("已与设备读取计数核对",
            DiskViewModel.DescribeVerification(ReconcileState.WithinTolerance, 1.0, null));
        Assert.AreEqual("已与设备写入计数核对",
            DiskViewModel.DescribeVerification(ReconcileState.WithinTolerance, null, 1.0));
        Assert.AreEqual("已与设备读写计数核对",
            DiskViewModel.DescribeVerification(ReconcileState.WithinTolerance, 1.0, 1.0));
    }

    [TestMethod]
    public void DeviceVerificationText_DrivesVisibilityOfThePill()
    {
        var vm = new DiskViewModel("C:");
        Assert.IsFalse(vm.HasDeviceVerificationText, "默认(SMART 未启用)不占位");

        vm.DeviceVerificationText = "已与设备读写计数核对";
        Assert.IsTrue(vm.HasDeviceVerificationText);

        bool raised = false;
        vm.PropertyChanged += (_, e) => raised |= e.PropertyName == nameof(DiskViewModel.HasDeviceVerificationText);
        vm.DeviceVerificationText = "";
        Assert.IsFalse(vm.HasDeviceVerificationText);
        Assert.IsTrue(raised, "文本清空时必须连带通知可见性,否则药丸会留下空壳");
    }

    [TestMethod]
    public void LatestVerificationPerDisk_PicksNewestWindowAndSplitsDriveLetters()
    {
        var older = RecRow("SN-1", """["C:"]""", DateTime.Now.AddHours(-3), ReconcileState.WithinTolerance);
        var newer = RecRow("SN-1", """["C:","D:"]""", DateTime.Now.AddHours(-1), ReconcileState.OsUnderReports);
        var noMapping = RecRow("SN-2", "[]", DateTime.Now, ReconcileState.NoDeviceCounter);

        var latest = MainViewModel.LatestVerificationPerDisk(new[] { older, newer, noMapping });

        CollectionAssert.AreEqual(new[] { "C:", "D:" }, latest.Keys.OrderBy(x => x).ToArray());
        Assert.AreSame(newer, latest["C:"]);
        Assert.AreSame(newer, latest["D:"], "一个物理盘挂多个盘符时,结论要分发到每个盘");
        Assert.IsFalse(latest.Values.Contains(noMapping), "盘符映射为空的记录不得挂到任何盘上");
    }

    private static ReconciliationRecord RecRow(string serial, string diskIds, DateTime windowTo, ReconcileState state)
        => new()
        {
            PhysicalSerial = serial,
            WindowFrom = windowTo.AddHours(-1),
            WindowTo = windowTo,
            DiskIds = diskIds,
            Transport = "NVMe",
            State = state,
            WindowSeconds = 3600,
            CoveredSeconds = 3600,
            QuantizationBytes = Quantum,
            ComputedAt = windowTo,
        };

    [TestMethod]
    public void ReconcileSmartWindows_LabelsTheDiskCard_AndSurvivesNewCardCreation()
    {
        // 对账落库 → 卡片显示"已与设备读写计数核对";卡片晚于对账创建时,也要从缓存补上文本。
        using var vm = new MainViewModel(historyBaseDirectory: _dir);
        vm.ApplySettings(SmartOnSettings());
        var t = NextMinute();
        var deviceBytes = (long)Quantum * 400;
        vm.HistoryStore.UpsertSmartSnapshots(new[] { Snap(t, 0, 0), Snap(t.AddHours(1), deviceBytes, deviceBytes) });
        SeedMinutes(vm.HistoryStore, vm.CurrentSessionIdForTesting, t, deviceBytes);
        Assert.AreEqual(1, vm.ReconcileSmartWindows(t, t.AddHours(1)));

        vm.AttachCollector(new FixedCollector(new[] { new DiskSample("C:", 100, 200, DateTime.Now)
        {
            IntervalReadBytes = 1_000, IntervalWriteBytes = 2_000,
        } }));
        vm.Refresh();

        var card = vm.Disks.Single(d => d.DiskId == "C:");
        Assert.AreEqual("已与设备读写计数核对", card.DeviceVerificationText);
        Assert.IsTrue(card.HasDeviceVerificationText);
        Assert.IsTrue(card.DeviceVerificationInfo.Contains("结论窗口"), "ToolTip 必须带结论窗口时间,否则旧结论会被当成刚测的");
    }

    [TestMethod]
    public void LatestVerificationPerDisk_UnusableNewestWindow_KeepsLastDisplayableVerdict()
    {
        // 重启会让跨重启的那个窗口变成"覆盖不足";它比上一条有效结论更新,但不能把卡片清空。
        var usable = RecRow("SN-1", """["C:"]""", DateTime.Now.AddHours(-2), ReconcileState.WithinTolerance);
        var unusable = RecRow("SN-1", """["C:"]""", DateTime.Now.AddMinutes(-10), ReconcileState.OsCoverageInsufficient);

        var latest = MainViewModel.LatestVerificationPerDisk(new[] { usable, unusable });

        Assert.AreSame(usable, latest["C:"], "能判定的结论优先于更新但判不了的窗口");
    }

    [TestMethod]
    public void LatestVerificationPerDisk_UnusableArrivesBeforeUsable_StillPicksUsable()
    {
        // 顺序不能影响结果:数据库返回升序时,先遇到不可判定行也得被后来的有效结论顶掉。
        var unusable = RecRow("SN-1", """["C:"]""", DateTime.Now.AddHours(-2), ReconcileState.SmallSample);
        var usable = RecRow("SN-1", """["C:"]""", DateTime.Now.AddHours(-1), ReconcileState.OsOverReports);

        var latest = MainViewModel.LatestVerificationPerDisk(new[] { unusable, usable });

        Assert.AreSame(usable, latest["C:"]);
    }

    [TestMethod]
    public void LatestVerificationPerDisk_AllUnusableWindows_PickNewestAndLetCallerBlankTheCard()
    {
        // 全判不了时仍按时间取最新(调用方据空文本把卡片留白),不能随便留一条更早的。
        var oldGap = RecRow("SN-1", """["C:"]""", DateTime.Now.AddHours(-3), ReconcileState.NotCollected);
        var newGap = RecRow("SN-1", """["C:"]""", DateTime.Now.AddHours(-1), ReconcileState.OsCoverageInsufficient);

        var latest = MainViewModel.LatestVerificationPerDisk(new[] { oldGap, newGap });

        Assert.AreSame(newGap, latest["C:"]);
        Assert.AreEqual(string.Empty,
            DiskViewModel.DescribeVerification(newGap.State, null, null), "选出的记录仍要经过空文本过滤");
    }

    [TestMethod]
    public void IsVerificationDisplayable_MatchesTheStatesThatHaveText()
    {
        foreach (var state in Enum.GetValues<ReconcileState>())
        {
            Assert.AreEqual(!string.IsNullOrEmpty(DiskViewModel.DescribeVerification(state, 1.3, 0.7)),
                DiskViewModel.IsVerificationDisplayable(state),
                $"{state} 的可显示性必须与文案一致,否则选择规则会挑出显示不出来的记录");
        }
    }

    [TestMethod]
    public void DescribeVerificationInfo_CarriesWindowSpanOfTheVerdict()
    {
        var from = new DateTime(2026, 9, 21, 13, 13, 59);
        var to = from.AddMinutes(25);

        var info = DiskViewModel.DescribeVerificationInfo(ReconcileState.WithinTolerance, from, to);

        Assert.IsTrue(info.StartsWith(DiskViewModel.VerificationToolTipBase));
        Assert.IsTrue(info.Contains("09-21 13:13"), info);
        Assert.IsFalse(info.Contains("不可判定"), "能判定的结论不该带警示后缀");
        Assert.IsTrue(DiskViewModel.DescribeVerificationInfo(ReconcileState.SmallSample, from, to).Contains("不可判定"));
    }

    [TestMethod]
    public void ReconcileSmartWindows_ConvertsCalibratedSataCountersToRealBytes()
    {
        // 本机 E: 形状:SATA + 已实测型号,Δ241=64 计数(库里 32,768 B)= 真实 2 GiB。
        // 换算发生在接线之前就会一路带到库里:device_write_bytes 必须是真实字节,
        // 否则 OS 侧 2 GiB 会被读成"多记 6 万倍"。
        // 读/写两方向都给足 64 计数:spec §3 任一侧不足即整窗 SmallSample,单方向流量会拖住判定。
        using var vm = new MainViewModel(historyBaseDirectory: _dir);
        vm.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = false });
        var t = NextMinute();
        const long gib = 1024L * 1024 * 1024;
        vm.HistoryStore.UpsertSmartSnapshots(new[]
        {
            Liteon(t, 0, 0), Liteon(t.AddHours(1), 64, 64),
        });
        var perMinute = 2 * gib / 60;
        vm.HistoryStore.UpsertDiskMinuteStats(Enumerable.Range(0, 60)
            .Select(i => new DiskMinuteStat
            {
                SessionId = vm.CurrentSessionIdForTesting,
                DiskId = "C:",
                MinuteStart = t.AddMinutes(i),
                ReadBytes = perMinute,
                WriteBytes = perMinute,
                PeakReadBps = perMinute,
                PeakWriteBps = perMinute,
                AvgReadBps = perMinute,
                AvgWriteBps = perMinute,
                SampleCount = 60,
            }).ToArray());

        Assert.AreEqual(1, vm.ReconcileSmartWindows(t, t.AddHours(1)));

        var rec = vm.HistoryStore.QueryReconciliations(Serial).Single();
        Assert.AreEqual(ReconcileState.WithinTolerance, rec.State, "换算后两侧同量纲,读/写 2 GiB 都过了 40 计数下限");
        Assert.AreEqual(2.0 * gib, (double)rec.DeviceWriteBytes!.Value, 0.02 * gib,
            "库里存的是换算后的真实字节,不是采集侧的 512 B 估计值");
        Assert.AreEqual(33_554_432, rec.QuantizationBytes);
        Assert.AreEqual(1.0, rec.WriteRatio!.Value, 3);
    }

    private static SmartSnapshotRecord Liteon(DateTime at, long readUnits, long writeUnits) => new()
    {
        PhysicalSerial = Serial,
        CapturedAt = at,
        TotalBytesRead = readUnits * 512,
        TotalBytesWritten = writeUnits * 512,
        Transport = "SATA",
        Model = "LITEON CV1-8B256-HP",
        LogicalDrives = """["C:"]""",
    };

    /// <summary>对账结论要显示到卡片,前提是 SMART 采集处于启用状态(默认关闭)。</summary>
    private static AppSettings SmartOnSettings() => new()
    {
        CsvExportEnabled = false,
        ProcessCollectionEnabled = false,
        Smart = new SmartSettings { Enabled = true },
    };

    /// <summary>喂一个能判定的窗口(设备与 OS 同量),返回其窗口右端时刻。</summary>
    private static DateTime SeedJudgableWindow(MainViewModel vm)
    {
        var t = NextMinute();
        var deviceBytes = (long)Quantum * 400;
        vm.HistoryStore.UpsertSmartSnapshots(new[] { Snap(t, 0, 0), Snap(t.AddHours(1), deviceBytes, deviceBytes) });
        SeedMinutes(vm.HistoryStore, vm.CurrentSessionIdForTesting, t, deviceBytes);
        Assert.AreEqual(1, vm.ReconcileSmartWindows(t, t.AddHours(1)));
        return t;
    }

    [TestMethod]
    public void RefreshDeviceVerificationBadges_WhenSmartDisabled_BlanksPillsButKeepsRows()
    {
        using var vm = new MainViewModel(historyBaseDirectory: _dir);
        vm.ApplySettings(SmartOnSettings());
        SeedJudgableWindow(vm);
        vm.AttachCollector(new FixedCollector(new[] { new DiskSample("C:", 100, 200, DateTime.Now)
        {
            IntervalReadBytes = 1_000, IntervalWriteBytes = 2_000,
        } }));
        vm.Refresh();
        Assert.AreEqual("已与设备读写计数核对", vm.Disks.Single(d => d.DiskId == "C:").DeviceVerificationText);

        // 关掉 SMART 采集 → 界面要回到"没启用过这个功能"的样子,但库里结论不得被删。
        vm.ApplySettings(new AppSettings
        {
            CsvExportEnabled = false,
            ProcessCollectionEnabled = false,
            Smart = new SmartSettings { Enabled = false },
        });
        vm.RefreshDeviceVerificationBadges();

        var card = vm.Disks.Single(d => d.DiskId == "C:");
        Assert.AreEqual(string.Empty, card.DeviceVerificationText, "关闭 SMART 后药丸文本要清空");
        Assert.IsFalse(card.HasDeviceVerificationText, "清空后不能留空壳");
        Assert.AreEqual(DiskViewModel.VerificationToolTipBase, card.DeviceVerificationInfo);
        Assert.IsTrue(vm.HistoryStore.QueryReconciliations(Serial).Count > 0, "结论是派生数据,留在库里等重新启用");
    }

    [TestMethod]
    public async Task UpdateRuntimeSettingsAsync_SmartToggleOffThenOn_RestoresPillWithoutNewPoll()
    {
        // 运行期开关(设置页保存)要当场见效:关 → 清空;开 → 用库里既有结论立刻恢复,不等下一轮采集。
        using var vm = new MainViewModel(historyBaseDirectory: _dir);
        vm.ApplySettings(SmartOnSettings());
        SeedJudgableWindow(vm);
        vm.AttachCollector(new FixedCollector(new[] { new DiskSample("C:", 100, 200, DateTime.Now)
        {
            IntervalReadBytes = 1_000, IntervalWriteBytes = 2_000,
        } }));
        vm.Refresh();
        var card = vm.Disks.Single(d => d.DiskId == "C:");
        Assert.AreEqual("已与设备读写计数核对", card.DeviceVerificationText);

        var off = SmartOnSettings();
        off.Smart.Enabled = false;
        await vm.UpdateRuntimeSettingsAsync(off);
        Assert.AreEqual(string.Empty, card.DeviceVerificationText, "保存\"关闭 SMART\"时药丸当场消失");

        await vm.UpdateRuntimeSettingsAsync(SmartOnSettings());
        Assert.AreEqual("已与设备读写计数核对", card.DeviceVerificationText, "重新启用即复用上一条结论");
    }

    [TestMethod]
    public void ApplySettings_RecomputesSmartWindowsForTheLast24Hours()
    {
        var seedAt = DateTime.Now.AddHours(-12);
        var from = new DateTime(seedAt.Year, seedAt.Month, seedAt.Day, seedAt.Hour, seedAt.Minute, seedAt.Second);
        var to = from.AddHours(1);
        using (var seed = new HistoryStore(_dir))
        {
            seed.UpsertSmartSnapshots(new[] { Snap(from, 0, 0), Snap(to, Quantum, Quantum) });
        }

        using var vm = new MainViewModel(historyBaseDirectory: _dir);
        vm.ApplySettings(SmartOnSettings());

        var recomputed = SpinWait.SpinUntil(
            () => vm.HistoryStore.QueryReconciliations(Serial)
                .Any(row => row.WindowFrom == from && row.WindowTo == to),
            TimeSpan.FromSeconds(5));

        Assert.IsTrue(recomputed, "启动 SMART 回算应覆盖最近 24 小时内的快照窗口");
    }

    [TestMethod]
    public void Pause_RecordsGapBeforePauseRequested_AndStartClosesIt()
    {
        using var vm = new MainViewModel(historyBaseDirectory: _dir);
        vm.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = false });

        var beforePause = DateTime.Now.AddSeconds(-1);
        var observedByPauseRequested = false;
        vm.PauseRequested += (_, _) =>
            observedByPauseRequested = vm.HistoryStore.HasMonitoringGap(beforePause, DateTime.Now.AddSeconds(1));

        vm.Pause();

        Assert.IsTrue(observedByPauseRequested, "PauseRequested 触发前必须先持久化 monitoring gap");
        Assert.IsTrue(vm.HistoryStore.QueryOsWindowSample(
            new[] { "C:" }, beforePause, DateTime.Now.AddSeconds(1)).HasMonitoringGap);

        vm.Start();

        var afterResume = DateTime.Now.AddSeconds(1);
        Assert.IsFalse(vm.HistoryStore.HasMonitoringGap(afterResume, afterResume.AddSeconds(1)),
            "Start 应关闭同一个暂停 gap,后续窗口不应继续被标记");
    }

    private sealed class FixedCollector : DiskIoStats.Collector.IDiskIoCollector
    {
        private readonly IReadOnlyList<DiskSample> _samples;
        public FixedCollector(IReadOnlyList<DiskSample> samples) => _samples = samples;
        public IReadOnlyList<DiskSample> GetSamples() => _samples;
        public void Dispose() { }
    }
}
