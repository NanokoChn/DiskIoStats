using DiskIoStats.History;
using DiskIoStats.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DiskIoStats.Tests;

/// <summary>
/// 对账判定纯函数的分支覆盖(设计文档 docs/superpowers/specs/2026-09-21-io-reconciliation-design.md)。
/// 全部用固定时刻与固定字节,不碰真实时钟、库与磁盘。
/// 量化单位取 NVMe 实测值 512,000 B,样本下限 = 40 × 512,000 = 20,480,000 B。
/// </summary>
[TestClass]
public class HistoryReconcileTests
{
    private const int Quantum = 512_000;
    private const long MinBytes = Quantum * 40L;      // 20,480,000 B

    private static SmartSnapshotRecord Snap(DateTime at, long? read, long? write, string transport = "NVMe")
        => new()
        {
            PhysicalSerial = "SN-NVME",
            CapturedAt = at,
            TotalBytesRead = read,
            TotalBytesWritten = write,
            Transport = transport,
            Model = "Colorful CN600",
            LogicalDrives = "[\"C:\"]",
        };

    private static OsWindowSample Os(long read = 0, long write = 0, double covered = 3600,
                                    double aligned = 3600, int sessions = 1, bool available = true)
        => new()
        {
            Available = available,
            From = new DateTime(2026, 9, 21, 10, 0, 0),
            To = new DateTime(2026, 9, 21, 11, 0, 0),
            AlignedFrom = new DateTime(2026, 9, 21, 10, 0, 0),
            AlignedTo = new DateTime(2026, 9, 21, 11, 0, 0),
            AlignedSeconds = aligned,
            ReadBytes = read,
            WriteBytes = write,
            CoveredSeconds = covered,
            IntersectingSessionCount = sessions,
        };

    private static readonly DateTime T0 = new(2026, 9, 21, 10, 0, 0);
    private static readonly DateTime T1 = new(2026, 9, 21, 11, 0, 0);

    // ===== 不可判定的前提 =====

    [TestMethod]
    public void Evaluate_SingleSnapshot_IsNotCollected()
    {
        var o = HistoryViewModel.EvaluateReconciliationWindow(null, Snap(T1, 1, 1), Os());
        Assert.AreEqual(ReconcileState.NotCollected, o.State);
    }

    [TestMethod]
    public void Evaluate_NonIncreasingTimestamps_IsNotCollected()
    {
        // 时钟回退/同刻重复快照:窗口没有时长,任何比值都是假的。
        var o = HistoryViewModel.EvaluateReconciliationWindow(Snap(T1, 10, 10), Snap(T1, 20, 20), Os());
        Assert.AreEqual(ReconcileState.NotCollected, o.State);

        var back = HistoryViewModel.EvaluateReconciliationWindow(Snap(T1, 10, 10), Snap(T0, 20, 20), Os());
        Assert.AreEqual(ReconcileState.NotCollected, back.State);
    }

    [TestMethod]
    public void Evaluate_NoDriveMapping_IsOsCoverageInsufficient()
    {
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 0, 0), Snap(T1, Quantum * 100, Quantum * 100), Os(available: false));
        Assert.AreEqual(ReconcileState.OsCoverageInsufficient, o.State,
            "盘符映射不可得不能读成\"OS 侧 0 字节 → 少记\"");
    }

    [TestMethod]
    public void Evaluate_WindowAcrossSessions_IsOsCoverageInsufficient()
    {
        // 窗口中间停过应用:OS 半边必然少记,这不是测量偏差而是覆盖缺口。
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 0, 0), Snap(T1, Quantum * 100, Quantum * 100), Os(read: Quantum * 100, sessions: 2));
        Assert.AreEqual(ReconcileState.OsCoverageInsufficient, o.State);
    }

    [TestMethod]
    public void Evaluate_LowCoverageRatio_IsOsCoverageInsufficient()
    {
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 0, 0), Snap(T1, Quantum * 100, Quantum * 100),
            Os(read: Quantum * 100, covered: 3000));           // 3000/3600 = 0.83 < 0.98
        Assert.AreEqual(ReconcileState.OsCoverageInsufficient, o.State);
    }

    [TestMethod]
    public void Evaluate_MonitoringGap_IsCoverageInsufficient()
    {
        var sample = Os(covered: 3600);
        sample.HasMonitoringGap = true;

        var outcome = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 0, 0), Snap(T1, MinBytes, MinBytes), sample);

        Assert.AreEqual(ReconcileState.OsCoverageInsufficient, outcome.State);
    }

    [TestMethod]
    public void Evaluate_UncalibratedTransport_IsNeedsUnitCalibration()
    {
        // SATA 241/242 单位厂商自定义:比值本身没有意义,只登记。
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 0, 0, "SATA"), Snap(T1, 3, 0, "SATA"), Os(read: 1_536));
        Assert.AreEqual(ReconcileState.NeedsUnitCalibration, o.State);
        Assert.AreEqual(0, o.QuantizationBytes);
        Assert.IsNull(o.ReadRatio);
    }

    [TestMethod]
    public void Evaluate_MechanicalDiskWithoutCounters_IsNoDeviceCounter()
    {
        // 本机 Hitachi D: 形态:累计读写属性恒为 NULL。
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, null, null, "SATA"), Snap(T1, null, null, "SATA"), Os(write: 5_000_000));
        Assert.AreEqual(ReconcileState.NoDeviceCounter, o.State);
    }

    [TestMethod]
    public void Evaluate_BothCountersWentBackwards_IsNoDeviceCounter()
    {
        // SMART 页被驱动重置/回绕:两个方向同时负差分,本窗口同样没有设备侧依据。
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 9_000_000_000, 9_000_000_000), Snap(T1, 1, 1), Os(write: MinBytes));
        Assert.AreEqual(ReconcileState.NoDeviceCounter, o.State);
    }

    // ===== 样本与判定 =====

    [TestMethod]
    public void Evaluate_IdleWindow_IsSmallSample()
    {
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 500, 500), Snap(T1, 500 + Quantum, 500 + Quantum), Os(read: Quantum, write: Quantum));
        Assert.AreEqual(ReconcileState.SmallSample, o.State, "不足 40 个量化单位不下判定结论");
        Assert.AreEqual(1.0, o.ReadRatio!.Value, 6, "ratio 仍然记录,供后续统计");
    }

    [TestMethod]
    public void Evaluate_WindowWithoutWholeMinute_IsSmallSample()
    {
        // 对齐后窗口为 0 秒(如两次快照相隔 20 秒且不跨整分钟):两侧口径不可能可比。
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 0, 0), Snap(T0.AddSeconds(20), MinBytes * 10, MinBytes * 10),
            Os(read: MinBytes * 10, write: MinBytes * 10, aligned: 0));
        Assert.AreEqual(ReconcileState.SmallSample, o.State);
    }

    [TestMethod]
    public void Evaluate_WriteSideVerified_ReadSideUnavailable_IsWithinTolerance()
    {
        var dev = (long)Quantum * 400;                       // 204,800,000
        var osWrite = (long)Math.Round(dev * 1.02);          // 偏差 2% ≤ 5%
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 0, 0), Snap(T1, null, dev), Os(write: osWrite));
        Assert.AreEqual(ReconcileState.WithinTolerance, o.State,
            "读侧设备计数缺失不应压掉写侧充分样本的在容差内结论");
        Assert.AreEqual(1.02, o.WriteRatio!.Value, 4, "已判定方向的比值照常记录");
        Assert.IsNull(o.ReadRatio, "读侧设备计数缺失 → 该侧不判定");
        Assert.AreEqual(Quantum, o.QuantizationBytes);
    }

    [TestMethod]
    public void Evaluate_ReadSideUnavailable_WriteSideOverTolerance_RemainsOverReport()
    {
        var dev = (long)Quantum * 400;
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 0, 0), Snap(T1, null, dev), Os(write: (long)Math.Round(dev * 1.4)));

        Assert.AreEqual(ReconcileState.OsOverReports, o.State,
            "读侧设备计数缺失不应压掉写侧已确认的超容差结论");
        Assert.IsNull(o.ReadRatio);
        Assert.AreEqual(1.4, o.WriteRatio!.Value, 4);
    }

    [TestMethod]
    public void Evaluate_OsReportsMoreThanDevice_IsOverReport()
    {
        var dev = (long)Quantum * 400;
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 0, 0), Snap(T1, 0, dev), Os(write: dev + 90_000_000));   // ratio ≈ 1.44
        Assert.AreEqual(ReconcileState.OsOverReports, o.State);
        Assert.IsTrue(o.WriteRatio > 1.4 && o.WriteRatio < 1.5);
    }

    [TestMethod]
    public void Evaluate_OsReportsLessThanDevice_IsUnderReport()
    {
        var dev = (long)Quantum * 400;
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 0, 0), Snap(T1, 0, dev), Os(write: dev / 2));            // ratio 0.5
        Assert.AreEqual(ReconcileState.OsUnderReports, o.State);
        Assert.AreEqual(0.5, o.WriteRatio!.Value, 6);
    }

    [TestMethod]
    public void Evaluate_DeviceSilentButOsRecordedBytes_IsOverReport()
    {
        // 设备计数没动、OS 却记到超过样本下限 → 怀疑重复累加(正无穷比值)。
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 77, 77), Snap(T1, 77, 77), Os(write: MinBytes * 3));
        Assert.AreEqual(ReconcileState.OsOverReports, o.State);
        Assert.IsTrue(double.IsPositiveInfinity(o.WriteRatio!.Value));
    }

    [TestMethod]
    public void Evaluate_DeviceSilentButOsBelowSampleFloor_IsSmallSample()
    {
        // 32 MiB 量化下,设备计数未动、OS 仅几 MB 写:这是量化/采样噪声,
        // 不应判 OsOverReports 并展示"OS 统计有读写但设备计数未增加"的偏差药丸。
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 77, 77), Snap(T1, 77, 77), Os(write: MinBytes / 10));
        Assert.AreEqual(ReconcileState.SmallSample, o.State);
        Assert.IsTrue(double.IsPositiveInfinity(o.WriteRatio!.Value));
    }

    [TestMethod]
    public void Evaluate_OneDirectionOverTolerance_NotMaskedByTheOther()
    {
        // 读侧完全对齐、写侧超差 40%:状态必须反映最严重的方向,不能被平均值掩盖。
        var dev = (long)Quantum * 400;
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 0, 0), Snap(T1, dev, dev), Os(read: dev, write: (long)Math.Round(dev * 1.4)));
        Assert.AreEqual(ReconcileState.OsOverReports, o.State);
        Assert.AreEqual(1.0, o.ReadRatio!.Value, 6);
        Assert.AreEqual(1.4, o.WriteRatio!.Value, 4);
    }

    [TestMethod]
    public void Evaluate_ProratesDeviceDeltaToTheAlignedWindow()
    {
        // 窗口 10:00:30→11:00:30(3600 秒),可用分钟行只有 10:01→11:00(3570 秒):
        // 设备增量必须按 3570/3600 分摊,否则两端各差一分钟会造出假偏差。
        var rawDelta = (long)Quantum * 1_000;                 // 512,000,000
        var expected = (long)Math.Round(rawDelta * 3570.0 / 3600.0);
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0.AddSeconds(30), 0, 0),
            new SmartSnapshotRecord
            {
                PhysicalSerial = "SN-NVME", CapturedAt = T1.AddSeconds(30),
                TotalBytesRead = rawDelta, TotalBytesWritten = rawDelta,
                Transport = "NVMe", Model = "Colorful CN600", LogicalDrives = "[\"C:\"]",
            },
            Os(read: expected, write: expected, covered: 3600, aligned: 3570));

        Assert.AreEqual(expected, o.DeviceReadBytes);
        Assert.AreEqual(1.0, o.ReadRatio!.Value, 3, "分摊后两侧同窗口可比,不再出现 ~0.25% 的假偏差");
        Assert.AreEqual(ReconcileState.WithinTolerance, o.State,
            "读/写两方向都有足量样本(spec §3:任一侧不足会判 SmallSample,故本用例两方向都给足流量)");
    }

    [TestMethod]
    public void ResolveQuantization_KnowsNvmeOnlyUntilSataIsCalibrated()
    {
        Assert.AreEqual(512_000, HistoryViewModel.ResolveQuantizationBytes(Snap(T0, 0, 0, "NVMe")));
        Assert.AreEqual(0, HistoryViewModel.ResolveQuantizationBytes(Snap(T0, 0, 0, "SATA")));
        Assert.AreEqual(0, HistoryViewModel.ResolveQuantizationBytes(Snap(T0, 0, 0, "Unknown")));
        Assert.AreEqual(0, HistoryViewModel.ResolveQuantizationBytes(null));
    }

    // ===== 已实测标定的 SATA 型号:量纲换算后判定(本机 E: LITEON CV1) =====

    /// <summary>241/242 计数按采集侧编码存库(原始计数 × 512 B),该型号每计数真实 32 MiB。</summary>
    private static SmartSnapshotRecord Liteon(DateTime at, long readUnits, long writeUnits) => new()
    {
        PhysicalSerial = "SN-LITEON",
        CapturedAt = at,
        TotalBytesRead = readUnits * 512,
        TotalBytesWritten = writeUnits * 512,
        Transport = "SATA",
        Model = "LITEON CV1-8B256-HP",
        LogicalDrives = "[\"E:\"]",
    };

    private const long MeasuredSataQuantum = 33_554_432;   // 32 MiB / 计数
    private const long Gib = 1024L * 1024 * 1024;

    [TestMethod]
    public void ResolveQuantization_UsesMeasuredUnitForCalibratedSataModel()
    {
        Assert.AreEqual(MeasuredSataQuantum, HistoryViewModel.ResolveQuantizationBytes(Liteon(T0, 0, 0)));
        // 同型号之外的 SATA 仍然是"待标定",不能因为都是 SATA 就套用别人的单位。
        Assert.AreEqual(0, HistoryViewModel.ResolveQuantizationBytes(Snap(T0, 0, 0, "SATA")));
    }

    [TestMethod]
    public void UncalibratedSata_HasNoKnownRealBytes_ButKeepsEncodedValue()
    {
        var unit = DeviceCounterUnits.ForRead(Snap(T0, 0, 0, "SATA"));

        Assert.IsNull(unit.ToKnownRealBytes(4096));
        Assert.AreEqual(4096L, unit.ToEncodedBytes(4096));
    }

    [TestMethod]
    public void CalibratedUnit_ConvertsWithoutIntegerScaleTruncation()
    {
        var unit = new DeviceCounterUnit(512, 256);

        Assert.AreEqual(512L, unit.ToKnownRealBytes(1024));
        Assert.IsNull(unit.ToKnownRealBytes(1023), "编码值不是完整 stored unit 时不能截断后换算");
    }

    [TestMethod]
    public void BuildSmartCsv_UncalibratedSataSeparatesRealAndEncodedColumns()
    {
        var csv = HistoryViewModel.BuildSmartCsv(
            new[]
            {
                new SmartSnapshotRecord
                {
                    PhysicalSerial = "SN-SATA",
                    CapturedAt = T0,
                    Model = "Some Vendor SSD",
                    Transport = "SATA",
                    TotalBytesWritten = 8192,
                    TotalBytesRead = 4096,
                    LogicalDrives = "[]",
                }
            },
            Array.Empty<SmartAlertRecord>());

        StringAssert.Contains(csv,
            "累计写入真实字节,累计读取真实字节,累计写入采集编码字节,累计读取采集编码字节,累计计数量纲");
        StringAssert.Contains(csv,
            "2026-09-21 10:00:00,SN-SATA,Some Vendor SSD,SATA,,,,,8192,4096,采集编码（原始计数×512 B，未标定）,[],");
    }

    [TestMethod]
    public void Evaluate_CalibratedSata_JudgesAfterScalingDeviceBytes()
    {
        // 受控写入 1 GiB 的形状:Δ241=32 计数(存库 16,384 B),OS 侧同一窗口记到 1 GiB。
        // 换算后两侧相等 → 在容差内;不换算就会被读成"OS 多记 65535 倍"。
        // 读侧也给足 16 计数(512 MiB):spec §3 任一侧不足即整窗 SmallSample,空闲方向会拖住判定。
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Liteon(T0, 0, 0), Liteon(T1, 16, 32),
            Os(read: 16 * MeasuredSataQuantum, write: Gib), minQuantumMultiple: 8);

        Assert.AreEqual(ReconcileState.WithinTolerance, o.State);
        Assert.AreEqual(Gib, o.DeviceWriteBytes);
        Assert.AreEqual(1.0, o.WriteRatio!.Value, 6);
        Assert.AreEqual(MeasuredSataQuantum, o.QuantizationBytes);
    }

    [TestMethod]
    public void Evaluate_CalibratedSata_SampleBelowQuantizationFloor_StaysSmallSample()
    {
        // 32 MiB 的整数步长下,1 GiB 只等于 32 个计数:±1 计数就是 ±3%,
        // 默认的 40 计数下限(1.28 GiB)下这种窗口判不出结论 —— 宁可不说,也不给假偏差。
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Liteon(T0, 0, 0), Liteon(T1, 0, 32), Os(read: 0, write: Gib));

        Assert.AreEqual(ReconcileState.SmallSample, o.State);
        Assert.AreEqual(1.0, o.WriteRatio!.Value, 3, "样本不足只压掉判定,比值照旧登记(供离线复核)");
        Assert.AreEqual(Gib, o.DeviceWriteBytes);
    }

    // ===== spec §3 样本下限:任一侧不足即不判定(F1 修正回归) =====

    [TestMethod]
    public void Evaluate_DeviceSmall_OsLarge_IsSmallSample()
    {
        // 设备只挪了 10 MB(不足 40×512 kB)而 OS 记了 1 GiB:比值是量化噪声放大的假信号,
        // 旧判据(两侧都不足才算小样本)会误判 OsOverReports,spec §3 要求只记 ratio 不判定。
        var smallDeviceBytes = (long)Quantum * 20;
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 0, 0), Snap(T1, 0, smallDeviceBytes), Os(write: Gib));

        Assert.AreEqual(ReconcileState.SmallSample, o.State);
        Assert.IsTrue(o.WriteRatio!.Value > 100, "比值照常登记(≈107),供离线复核");
    }

    [TestMethod]
    public void Evaluate_OsSmall_DeviceLarge_IsSmallSample()
    {
        // 对称方向:OS 侧只有 1 MB、设备侧 2 GiB,OS 分母不足,同样不下"OS 漏记"结论。
        var largeDeviceBytes = (long)Quantum * 4_000;
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 0, 0), Snap(T1, 0, largeDeviceBytes), Os(write: 1_000_000));

        Assert.AreEqual(ReconcileState.SmallSample, o.State);
        Assert.IsTrue(o.WriteRatio!.Value < 0.001, "比值照常登记(≪1)");
    }

    [TestMethod]
    public void Evaluate_OneSideSmall_OtherWithinTolerance_IsSmallSample()
    {
        // 读侧两侧都只有 10 MB(不足)但比值恰好 1.0;写侧足量且在容差内:
        // 单方向的核验通过不冒充整窗核验通过 —— 旧合并(All 小样本才 SmallSample)会给出 WithinTolerance。
        var dev = (long)Quantum * 400;
        var smallDeviceBytes = (long)Quantum * 20;
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 0, 0), Snap(T1, smallDeviceBytes, dev),
            Os(read: smallDeviceBytes, write: (long)Math.Round(dev * 1.02)));

        Assert.AreEqual(ReconcileState.SmallSample, o.State);
        Assert.AreEqual(1.0, o.ReadRatio!.Value, 6, "两侧比值都照常登记");
        Assert.AreEqual(1.02, o.WriteRatio!.Value, 4);
    }

    [TestMethod]
    public void Evaluate_RealDeviationOnOneDirection_TrumpsOtherSideSmallSample()
    {
        // 读侧样本不足、写侧足量且超差 50%:已确认的偏差必须胜出,不能被另一方向的小样本压掉。
        var dev = (long)Quantum * 400;
        var o = HistoryViewModel.EvaluateReconciliationWindow(
            Snap(T0, 0, 0), Snap(T1, 10_000_000, dev), Os(read: 10_000_000, write: dev / 2));

        Assert.AreEqual(ReconcileState.OsUnderReports, o.State);
        Assert.AreEqual(0.5, o.WriteRatio!.Value, 6);
    }
}
