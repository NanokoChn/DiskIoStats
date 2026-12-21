using System.Windows.Media;
using DiskIoStats.Controls;
using DiskIoStats.Converters;
using DiskIoStats.History;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

/// <summary>
/// SMART Phase 2 Task 3 测试:盘级小时趋势/天×盘热力图(OS 侧)、物理盘↔逻辑盘映射、
/// SMART B/h 量纲闭合纯函数(时间重叠加权/负差分/前驱点)、双源装配、无数据状态优先级。
/// 依赖 HistoryStoreTests.AssemblyInit 已注册 SQLitePCL native provider。
/// </summary>
[TestClass]
public class SmartPhase2TrendTests
{
    private string _tempDir = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_Trend_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 忽略 */ }
    }

    // ============== QueryDiskTrendHours:多逻辑盘合并与规范化 ==============

    [TestMethod]
    public void QueryDiskTrendHours_MergesMultipleLogicalDisks()
    {
        using var store = new HistoryStore(_tempDir);
        var h = new DateTime(2026, 8, 8, 10, 0, 0);
        var stats = new List<DiskMinuteStat>();
        for (int m = 0; m < 10; m++)
        {
            stats.Add(new DiskMinuteStat { SessionId = 0, DiskId = "C:", MinuteStart = h.AddMinutes(m), ReadBytes = 100, WriteBytes = 50 });
            stats.Add(new DiskMinuteStat { SessionId = 0, DiskId = "D:", MinuteStart = h.AddMinutes(m), ReadBytes = 200, WriteBytes = 30 });
        }
        store.UpsertDiskMinuteStats(stats);

        // 多个逻辑盘(同一物理盘映射)应合并到同一小时桶
        var result = store.QueryDiskTrendHours(new[] { "C:", "D:" }, h.AddMinutes(-1), h.AddMinutes(11));
        Assert.AreEqual(1, result.Points.Count);
        Assert.AreEqual(h, result.Points[0].Hour, "小时桶应为整点");
        Assert.AreEqual(3000, result.Points[0].ReadBytes, "C:+D: 读应合并 (100+200)*10");
        Assert.AreEqual(800, result.Points[0].WriteBytes, "C:+D: 写应合并 (50+30)*10");
        Assert.IsTrue(result.Points[0].HasData);
        Assert.AreEqual(h, result.EarliestDataAt, "实际最早数据时刻");
        Assert.AreEqual(h.AddMinutes(9), result.LatestDataAt, "实际最晚数据时刻");
    }

    [TestMethod]
    public void QueryDiskTrendHours_NormalizesDriveLetterVariants()
    {
        using var store = new HistoryStore(_tempDir);
        var h = new DateTime(2026, 8, 8, 10, 0, 0);
        // 采集侧落库的 disk_id 为规范化形式 "C:"(perf counter 实例名);
        // 查询侧输入可能带 \ 尾缀或大小写差异,C:\ 与 C: 视为同一盘。
        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 0, DiskId = "C:", MinuteStart = h, ReadBytes = 100, WriteBytes = 10 },
            new DiskMinuteStat { SessionId = 0, DiskId = "C:", MinuteStart = h.AddMinutes(1), ReadBytes = 200, WriteBytes = 20 }
        });

        // 查询用 "C:\" 形式:规范化后应匹配落库的 "C:"
        var result = store.QueryDiskTrendHours(new[] { "C:\\" }, h.AddMinutes(-1), h.AddMinutes(2));
        Assert.AreEqual(1, result.Points.Count);
        Assert.AreEqual(300, result.Points[0].ReadBytes);
        Assert.AreEqual(30, result.Points[0].WriteBytes);

        // 输入混合大小写/带尾缀:去重后不抛异常,结果一致
        var mixed = store.QueryDiskTrendHours(new[] { "C:", "C:\\", "c:" }, h.AddMinutes(-1), h.AddMinutes(2));
        Assert.AreEqual(1, mixed.Points.Count);
        Assert.AreEqual(300, mixed.Points[0].ReadBytes);
    }

    [TestMethod]
    public void QueryDiskTrendHours_EmptyOrInvalidIds_ReturnsEmpty()
    {
        using var store = new HistoryStore(_tempDir);
        var h = new DateTime(2026, 8, 8, 10, 0, 0);
        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 0, DiskId = "C:", MinuteStart = h, ReadBytes = 1, WriteBytes = 1 }
        });

        var empty = store.QueryDiskTrendHours(Array.Empty<string>(), h.AddDays(-1), h.AddDays(1));
        Assert.AreEqual(0, empty.Points.Count);
        Assert.IsNull(empty.EarliestDataAt);
        Assert.IsNull(empty.LatestDataAt);

        var invalid = store.QueryDiskTrendHours(new[] { "   ", "" }, h.AddDays(-1), h.AddDays(1));
        Assert.AreEqual(0, invalid.Points.Count, "全部规范化失败应返回空,不抛异常");
    }

    [TestMethod]
    public void QueryDiskTrendHours_ReportsOnlyRealHours()
    {
        // 稀疏数据:只有两个真实小时有数据,查询不得补零
        using var store = new HistoryStore(_tempDir);
        var h1 = new DateTime(2026, 8, 8, 10, 0, 0);
        var h2 = new DateTime(2026, 8, 8, 14, 30, 0);
        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 0, DiskId = "C:", MinuteStart = h1, ReadBytes = 100, WriteBytes = 0 },
            new DiskMinuteStat { SessionId = 0, DiskId = "C:", MinuteStart = h2, ReadBytes = 300, WriteBytes = 0 }
        });

        var result = store.QueryDiskTrendHours(new[] { "C:" },
            new DateTime(2026, 8, 8), new DateTime(2026, 8, 8, 23, 59, 59));
        Assert.AreEqual(2, result.Points.Count, "只有真实数据小时,范围外空洞不补 0");
        Assert.AreEqual(h1, result.Points[0].Hour);
        Assert.AreEqual(new DateTime(2026, 8, 8, 14, 0, 0), result.Points[1].Hour);
        Assert.AreEqual(h1, result.EarliestDataAt);
        Assert.AreEqual(h2, result.LatestDataAt, "覆盖边界应为实际数据时刻");
    }

    // ============== QueryDiskDayHeatmap:天×盘热力图 ==============

    [TestMethod]
    public void QueryDiskDayHeatmap_GroupsByDayAndNormalizedDisk()
    {
        using var store = new HistoryStore(_tempDir);
        var d1 = new DateTime(2026, 8, 7, 9, 0, 0);
        var d2 = new DateTime(2026, 8, 8, 10, 0, 0);
        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 0, DiskId = "C:", MinuteStart = d1, ReadBytes = 100, WriteBytes = 50 },
            new DiskMinuteStat { SessionId = 0, DiskId = "C:\\", MinuteStart = d2, ReadBytes = 200, WriteBytes = 60 },
            new DiskMinuteStat { SessionId = 0, DiskId = "D:", MinuteStart = d2, ReadBytes = 30, WriteBytes = 10 }
        });

        var result = store.QueryDiskDayHeatmap(new DateTime(2026, 8, 1), new DateTime(2026, 8, 31));
        Assert.AreEqual(3, result.Cells.Count);
        Assert.IsTrue(result.Cells.Any(c => c.Day == d1.Date && c.DiskId == "C:" && c.TotalBytes == 150));
        Assert.IsTrue(result.Cells.Any(c => c.Day == d2.Date && c.DiskId == "C:" && c.TotalBytes == 260));
        Assert.IsTrue(result.Cells.Any(c => c.Day == d2.Date && c.DiskId == "D:" && c.TotalBytes == 40));
        Assert.IsTrue(result.Cells.All(c => c.HasData), "真实数据行必须 HasData=true");
        Assert.AreEqual(new DateTime(2026, 8, 7), result.EarliestDay);
        Assert.AreEqual(new DateTime(2026, 8, 8), result.LatestDay);
    }

    [TestMethod]
    public void QueryDiskDayHeatmap_MergesSameDayDifferentSpellings()
    {
        using var store = new HistoryStore(_tempDir);
        var d1 = new DateTime(2026, 8, 7, 9, 0, 0);
        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 0, DiskId = "C:", MinuteStart = d1, ReadBytes = 100, WriteBytes = 50 },
            new DiskMinuteStat { SessionId = 0, DiskId = "C:\\", MinuteStart = d1.AddMinutes(5), ReadBytes = 25, WriteBytes = 5 }
        });

        var result = store.QueryDiskDayHeatmap(new DateTime(2026, 8, 1), new DateTime(2026, 8, 31));
        Assert.AreEqual(1, result.Cells.Count, "同一天 C: 与 C:\\ 应合并为同一规范化盘单元格");
        Assert.AreEqual("C:", result.Cells[0].DiskId);
        Assert.AreEqual(180, result.Cells[0].TotalBytes);
    }

    [TestMethod]
    public void QueryDiskDayHeatmap_NoData_ReturnsEmptyWithNullCoverage()
    {
        using var store = new HistoryStore(_tempDir);
        var result = store.QueryDiskDayHeatmap(new DateTime(2026, 8, 1), new DateTime(2026, 8, 31));
        Assert.AreEqual(0, result.Cells.Count);
        Assert.IsNull(result.EarliestDay);
        Assert.IsNull(result.LatestDay);
    }

    // ============== 物理盘 ↔ 逻辑盘映射 ==============

    [TestMethod]
    public void GetLatestSmartSnapshot_ReturnsMostRecentWithParsedDrives()
    {
        using var store = new HistoryStore(_tempDir);
        var t1 = new DateTime(2026, 8, 8, 9, 0, 0);
        var t2 = new DateTime(2026, 8, 8, 10, 0, 0);
        var t3 = new DateTime(2026, 8, 8, 11, 0, 0);
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-T", CapturedAt = t1, TotalBytesWritten = 100, TotalBytesRead = 10, Transport = "NVMe", Model = "M", LogicalDrives = "[\"C:\"]" },
            new SmartSnapshotRecord { PhysicalSerial = "SN-T", CapturedAt = t2, TotalBytesWritten = 200, TotalBytesRead = 20, Transport = "NVMe", Model = "M", LogicalDrives = "[\"C:\\\\\",\"D:\"]" },
            new SmartSnapshotRecord { PhysicalSerial = "SN-T", CapturedAt = t3, TotalBytesWritten = 300, TotalBytesRead = 30, Transport = "NVMe", Model = "M", LogicalDrives = "[\"c:\",\"D:\\\\\"]" }
        });

        var latest = store.GetLatestSmartSnapshot("SN-T");
        Assert.IsNotNull(latest);
        Assert.AreEqual(t3, latest.CapturedAt, "应按 captured_at DESC 取最新");
        Assert.AreEqual(300, latest.TotalBytesWritten);
        Assert.AreEqual("NVMe", latest.Transport);

        // logical_drives 解析:去 \ 尾缀、转大写、去重
        var drives = HistoryStore.ParseLogicalDrives(latest.LogicalDrives);
        CollectionAssert.AreEqual(new[] { "C:", "D:" }, drives.ToList());
    }

    [TestMethod]
    public void GetLatestSmartSnapshot_MissingSerial_ReturnsNull()
    {
        using var store = new HistoryStore(_tempDir);
        var t = new DateTime(2026, 8, 8, 10, 0, 0);
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-A", CapturedAt = t, Transport = "NVMe", Model = "A" }
        });

        Assert.IsNotNull(store.GetLatestSmartSnapshot("SN-A"), "已存在的序列号应返回记录");
        Assert.IsNull(store.GetLatestSmartSnapshot("SN-MISSING"), "不存在的序列号");
        Assert.IsNull(store.GetLatestSmartSnapshot(""), "空序列号");
    }

    [TestMethod]
    public void ParseLogicalDrives_NormalizesAndDeduplicates()
    {
        // ["C:\","c:","D:"," "] → ["C:","D:"](去尾缀、转大写、去重、丢空项)
        var drives = HistoryStore.ParseLogicalDrives("[\"C:\\\\\",\"c:\",\"D:\",\" \"]");
        CollectionAssert.AreEqual(new[] { "C:", "D:" }, drives.ToList());
    }

    [TestMethod]
    public void ParseLogicalDrives_InvalidOrEmpty_ReturnsEmpty()
    {
        Assert.AreEqual(0, HistoryStore.ParseLogicalDrives("[]").Count, "空映射 = 无 OS 对照");
        Assert.AreEqual(0, HistoryStore.ParseLogicalDrives(null).Count);
        Assert.AreEqual(0, HistoryStore.ParseLogicalDrives("not-json").Count, "非法 JSON 视为无映射");
        Assert.AreEqual(0, HistoryStore.ParseLogicalDrives("[\"   \"]").Count, "全空白项丢弃");
    }

    [TestMethod]
    public void NormalizeDiskId_Variants()
    {
        Assert.AreEqual("C:", HistoryStore.NormalizeDiskId("C:\\"));
        Assert.AreEqual("C:", HistoryStore.NormalizeDiskId(" c: "));
        Assert.AreEqual("C:", HistoryStore.NormalizeDiskId("C:/"));
        Assert.AreEqual(string.Empty, HistoryStore.NormalizeDiskId(""));
        Assert.AreEqual(string.Empty, HistoryStore.NormalizeDiskId(null));
    }

    // ============== SMART B/h 纯函数:量纲闭合 ==============

    [TestMethod]
    public void ComputeSmartBytesPerHour_UsesPredecessorOutsideRange()
    {
        // 查询范围 [10:00, 13:00];快照含范围前的 predecessor(09:00)。
        // 唯一有效区间 [09:00, 10:30] 增量 5400GB/1.5h → 3600GB/h,
        // 10:00 小时只覆盖后 0.5h,仍按重叠比例分配,值不变率。
        var t0 = new DateTime(2026, 8, 8, 10, 0, 0);
        const double gb = 1_000_000_000.0;
        var snapshots = new List<SmartSnapshotRecord>
        {
            new() { CapturedAt = t0.AddHours(-1), TotalBytesWritten = 0, TotalBytesRead = 0, Transport = "NVMe" },
            new() { CapturedAt = t0.AddMinutes(30), TotalBytesWritten = (long)(5400 * gb), TotalBytesRead = 0, Transport = "NVMe" }
        };

        var hours = HistoryViewModel.ComputeSmartBytesPerHour(snapshots, t0, t0.AddHours(3));
        Assert.AreEqual(1, hours.Count, "仅前驱区间跨入范围的 10:00 小时被覆盖");
        Assert.IsTrue(hours.ContainsKey(t0), "前驱区间跨入范围首小时应产生点");
        Assert.AreEqual(1800.0, hours[t0].CoveredSeconds, "10:00 小时只覆盖 0.5h");
        Assert.AreEqual(3600 * gb,
            hours[t0].AllocatedWriteBytes / hours[t0].CoveredSeconds * 3600.0,
            1e6, "前驱区间按重叠比例分配:5400GB/1.5h");
    }

    [TestMethod]
    public void ComputeSmartBytesPerHour_ScalesMeasuredSataUnitToRealBytes()
    {
        // LITEON CV1 的 241/242 每计数真实 32 MiB,库里存的是"计数 × 512"的估计值。
        // 一小时 Δ242=32、Δ241=16 必须画成 1 GiB/h 与 512 MiB/h,
        // 否则 SMART 曲线比同窗口的 OS 曲线小 65536 倍,对照图直接失真。
        var t0 = new DateTime(2026, 9, 21, 10, 0, 0);
        const long gib = 1024L * 1024 * 1024;
        var snapshots = new List<SmartSnapshotRecord>
        {
            Liteon(t0, 0, 0),
            Liteon(t0.AddHours(1), 32, 16),
        };

        var hours = HistoryViewModel.ComputeSmartBytesPerHour(snapshots, t0, t0.AddHours(1));

        Assert.AreEqual(gib, hours[t0].AllocatedReadBytes, 1.0);
        Assert.AreEqual(gib / 2, hours[t0].AllocatedWriteBytes, 1.0);
    }

    [TestMethod]
    public void ComputeSmartBytesPerHour_UncalibratedSataLeavesSmartSideUnavailableButKeepsOsSide()
    {
        // 未实测标定过的型号不猜单位:SMART B/h 不生成,但同小时的 OS B/h 仍可见。
        var t0 = new DateTime(2026, 9, 21, 10, 0, 0);
        var snapshots = new List<SmartSnapshotRecord>
        {
            new() { CapturedAt = t0, TotalBytesRead = 0, TotalBytesWritten = 0, Transport = "SATA", Model = "Some Vendor SSD" },
            new() { CapturedAt = t0.AddHours(1), TotalBytesRead = 32 * 512, TotalBytesWritten = 32 * 512, Transport = "SATA", Model = "Some Vendor SSD" },
        };

        var hours = HistoryViewModel.ComputeSmartBytesPerHour(snapshots, t0, t0.AddHours(1));
        Assert.AreEqual(0, hours.Count, "未标定 SATA 不能生成名为真实字节的 SMART 速率");

        var points = HistoryViewModel.AssembleSmartTrendPoints(
            hours,
            new[]
            {
                new DiskTrendHour
                {
                    Hour = t0,
                    ReadBytes = 16_384,
                    WriteBytes = 16_384,
                    HasData = true,
                }
            },
            t0,
            t0);

        Assert.IsNull(points[0].SmartReadBytesPerHour);
        Assert.IsNull(points[0].SmartWriteBytesPerHour);
        Assert.AreEqual(16_384.0, points[0].OsReadBytesPerHour);
        Assert.AreEqual(16_384.0, points[0].OsWriteBytesPerHour);
    }

    private static SmartSnapshotRecord Liteon(DateTime at, long readUnits, long writeUnits) => new()
    {
        CapturedAt = at,
        TotalBytesRead = readUnits * 512,
        TotalBytesWritten = writeUnits * 512,
        Transport = "SATA",
        Model = "LITEON CV1-8B256-HP",
        PhysicalSerial = "SN-LITEON",
    };

    [TestMethod]
    public void ComputeSmartBytesPerHour_SkipsNegativeDiff()
    {
        // 写累计值回绕(1000 → 500)跳过写侧,读侧正常参与
        var t0 = new DateTime(2026, 8, 8, 10, 0, 0);
        var snapshots = new List<SmartSnapshotRecord>
        {
            new() { CapturedAt = t0, TotalBytesWritten = 1000 * 512_000L, TotalBytesRead = 1000 * 512_000L, Transport = "NVMe" },
            new() { CapturedAt = t0.AddHours(1), TotalBytesWritten = 500 * 512_000L, TotalBytesRead = 2000 * 512_000L, Transport = "NVMe" },
            new() { CapturedAt = t0.AddHours(2), TotalBytesWritten = 1500 * 512_000L, TotalBytesRead = 3000 * 512_000L, Transport = "NVMe" }
        };

        var hours = HistoryViewModel.ComputeSmartBytesPerHour(snapshots, t0, t0.AddHours(2));
        Assert.AreEqual(2, hours.Count);
        Assert.AreEqual(512_000_000.0, hours[t0].AllocatedReadBytes, "读侧增量有效");
        Assert.AreEqual(0.0, hours[t0].AllocatedWriteBytes, "写侧负差分应跳过,不产生伪造值");
        Assert.AreEqual(512_000_000.0, hours[t0.AddHours(1)].AllocatedReadBytes);
        Assert.AreEqual(512_000_000.0, hours[t0.AddHours(1)].AllocatedWriteBytes, "第二个区间读写均有效");
    }

    [TestMethod]
    public void ComputeSmartBytesPerHour_SkipsTimeBackwardsOrEqual()
    {
        var t0 = new DateTime(2026, 8, 8, 10, 0, 0);
        // 未排序(时间倒退)
        var backwards = new List<SmartSnapshotRecord>
        {
            new() { CapturedAt = t0.AddHours(2), TotalBytesWritten = 2000 },
            new() { CapturedAt = t0, TotalBytesWritten = 1000 }
        };
        Assert.AreEqual(0, HistoryViewModel.ComputeSmartBytesPerHour(backwards, t0, t0.AddHours(2)).Count);

        // 相同时间戳(零间隔)
        var same = new List<SmartSnapshotRecord>
        {
            new() { CapturedAt = t0, TotalBytesWritten = 0 },
            new() { CapturedAt = t0, TotalBytesWritten = 100 }
        };
        Assert.AreEqual(0, HistoryViewModel.ComputeSmartBytesPerHour(same, t0, t0.AddHours(1)).Count);
    }

    [TestMethod]
    public void ComputeSmartBytesPerHour_ThirtyMinAndTwoHourInterval_WeightedNotSummed()
    {
        // 12:00 小时被区间2(0.5h,7200GB/h)与区间3(0.5h,1800GB/h)共同覆盖:
        // 正确结果 = 重叠秒数加权平均 4500GB/h;禁止把各间隔 B/h 直接 SUM(=9000GB/h)。
        var t0 = new DateTime(2026, 8, 8, 10, 0, 0);
        const double gb = 1_000_000_000.0;
        var snapshots = new List<SmartSnapshotRecord>
        {
            new() { CapturedAt = t0.AddMinutes(-30), TotalBytesWritten = 0, Transport = "NVMe" },           // 09:30,前驱
            new() { CapturedAt = t0.AddHours(1), TotalBytesWritten = (long)(5400 * gb), Transport = "NVMe" },   // 区间1: 1.5h → 3600GB/h
            new() { CapturedAt = t0.AddHours(2.5), TotalBytesWritten = (long)(16200 * gb), Transport = "NVMe" }, // 区间2: 1.5h → 7200GB/h
            new() { CapturedAt = t0.AddHours(3.5), TotalBytesWritten = (long)(18000 * gb), Transport = "NVMe" }  // 区间3: 1h → 1800GB/h
        };

        var hours = HistoryViewModel.ComputeSmartBytesPerHour(snapshots, t0, t0.AddHours(4));
        double rate(HistoryViewModel.SmartBphAccumulator a)
            => a.AllocatedWriteBytes / a.CoveredSeconds * 3600.0;

        Assert.AreEqual(4, hours.Count, "10:00~13:00");
        Assert.AreEqual(3600 * gb, rate(hours[t0]), 1e6, "小时10:00 由区间1 整小时覆盖");
        Assert.AreEqual(7200 * gb, rate(hours[t0.AddHours(1)]), 1e6, "小时11:00 由区间2 整小时覆盖");
        Assert.AreEqual(3600.0, hours[t0.AddHours(2)].CoveredSeconds, "小时12:00 覆盖 0.5h+0.5h");
        Assert.AreEqual(4500 * gb, rate(hours[t0.AddHours(2)]), 1e6,
            "两个区间按重叠秒数加权平均(7200+1800)/2,不是各间隔 B/h 的 SUM(9000)");
        Assert.AreEqual(1800 * gb, rate(hours[t0.AddHours(3)]), 1e6, "小时13:00 由区间3 覆盖 0.5h,不变率");
    }

    // ============== 双源装配 / 健康点 ==============

    [TestMethod]
    public void AssembleSmartTrendPoints_MergesSourcesWithGaps()
    {
        var t0 = new DateTime(2026, 8, 8, 10, 0, 0);
        var smart = new Dictionary<DateTime, HistoryViewModel.SmartBphAccumulator>
        {
            [t0] = new() { AllocatedReadBytes = 1000, AllocatedWriteBytes = 500, CoveredSeconds = 3600 }
        };
        var os = new List<DiskTrendHour>
        {
            new() { Hour = t0.AddHours(1), ReadBytes = 2000, WriteBytes = 1000, HasData = true }
        };

        var points = HistoryViewModel.AssembleSmartTrendPoints(smart, os, t0, t0.AddHours(2));
        Assert.AreEqual(3, points.Count, "整点小时轴 [10:00, 12:00]");
        Assert.AreEqual(1000.0, points[0].SmartReadBytesPerHour, "10:00 仅 SMART 源");
        Assert.AreEqual(500.0, points[0].SmartWriteBytesPerHour);
        Assert.IsNull(points[0].OsReadBytesPerHour);
        Assert.IsTrue(points[0].HasData);
        Assert.AreEqual(2000.0, points[1].OsReadBytesPerHour, "11:00 仅 OS 源");
        Assert.IsNull(points[1].SmartReadBytesPerHour);
        Assert.IsTrue(points[1].HasData);
        Assert.IsFalse(points[2].HasData, "12:00 双源均无 → HasData=false,不补 0");
        Assert.IsNull(points[2].SmartReadBytesPerHour);
        Assert.IsNull(points[2].OsReadBytesPerHour);
    }

    [TestMethod]
    public void AssembleSmartTrendPoints_MissingSmartDirection_RemainsGap()
    {
        var t0 = new DateTime(2026, 8, 8, 10, 0, 0);
        var smart = new Dictionary<DateTime, HistoryViewModel.SmartBphAccumulator>
        {
            [t0] = new() { AllocatedReadBytes = 1000, CoveredSeconds = 3600 }
        };

        var points = HistoryViewModel.AssembleSmartTrendPoints(
            smart, Array.Empty<DiskTrendHour>(), t0, t0);

        Assert.AreEqual(1000.0, points[0].SmartReadBytesPerHour);
        Assert.IsNull(points[0].SmartWriteBytesPerHour,
            "SMART 缺少写累计值时，写曲线必须保持缺口而不是伪造 0");
    }

    [TestMethod]
    public async Task QuerySmartTrend_HealthOnlyData_BuildsHealthSeries()
    {
        using var store = new HistoryStore(_tempDir);
        var now = DateTime.Now;
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord
            {
                PhysicalSerial = "SN-HEALTH",
                CapturedAt = now.AddHours(-2),
                WearPercent = 12,
                PowerOnHours = 100,
                Transport = "NVMe",
                LogicalDrives = "[]"
            },
            new SmartSnapshotRecord
            {
                PhysicalSerial = "SN-HEALTH",
                CapturedAt = now.AddHours(-1),
                WearPercent = 11,
                PowerOnHours = 101,
                Transport = "NVMe",
                LogicalDrives = "[]"
            }
        });

        var vm = new HistoryViewModel(store, action => action());
        await vm.QuerySmartTrendAsync("SN-HEALTH", "30d");

        Assert.AreEqual(1, vm.SmartWearSeries.Count,
            "只有健康字段时也必须生成磨损曲线");
        Assert.AreEqual(1, vm.SmartPowerSeries.Count,
            "只有健康字段时也必须生成通电小时曲线");
        Assert.IsTrue(vm.HasSmartTrendData,
            "健康字段存在时 SMART 趋势区不能被判定为空");
    }

    [TestMethod]
    public void HistoryView_SmartHealthCharts_UseIndependentVisibilityFlags()
    {
        var themesDirectory = Path.GetDirectoryName(FindProjectFile("Light.xaml"))!;
        var projectDirectory = Directory.GetParent(themesDirectory)!.FullName;
        var xaml = File.ReadAllText(Path.Combine(projectDirectory, "Views", "HistoryView.xaml"));

        StringAssert.Contains(xaml, "HasSmartReadData");
        StringAssert.Contains(xaml, "HasSmartWriteData");
        StringAssert.Contains(xaml, "HasSmartWearData");
        StringAssert.Contains(xaml, "HasSmartPowerData");
    }

    [TestMethod]
    public void BuildSmartHealthPoints_FiltersRangeAndNulls()
    {
        var t0 = new DateTime(2026, 8, 8, 10, 0, 0);
        var snapshots = new List<SmartSnapshotRecord>
        {
            new() { CapturedAt = t0.AddDays(-1), WearPercent = 5, PowerOnHours = 100 }, // 范围外
            new() { CapturedAt = t0, WearPercent = 6, PowerOnHours = 101 },
            new() { CapturedAt = t0.AddHours(1), WearPercent = null, PowerOnHours = 102 },
            new() { CapturedAt = t0.AddHours(2), WearPercent = null, PowerOnHours = null } // 无指标,跳过
        };

        var points = HistoryViewModel.BuildSmartHealthPoints(snapshots, t0, t0.AddHours(2));
        Assert.AreEqual(2, points.Count);
        Assert.AreEqual(6.0, points[0].WearPercent);
        Assert.AreEqual(101.0, points[0].PowerOnHours);
        Assert.IsNull(points[1].WearPercent);
        Assert.AreEqual(102.0, points[1].PowerOnHours);
        Assert.IsTrue(points.All(p => p.HasData));
    }

    // ============== 无数据状态优先级(plan Step 6) ==============

    [TestMethod]
    public void ResolveSmartStatus_PriorityOrder()
    {
        // 无任何可选 serial
        Assert.AreEqual("还没有可用的硬盘数据",
            HistoryViewModel.ResolveSmartStatus(hasAnySerial: false, latest: null, usableSnapshotCount: 0, hasPointsInRange: false));

        // ① 不支持:Transport=Unknown 且 Error 明确表示不支持
        var unsupported = new SmartSnapshotRecord { Transport = "Unknown", Error = "SMART not supported by device" };
        Assert.AreEqual("这块硬盘不提供可用的健康数据",
            HistoryViewModel.ResolveSmartStatus(true, unsupported, 5, false));

        // ② 读取失败:最新记录 Error 非空且无可用累计值(优先级高于 ③ 单快照)
        var failed = new SmartSnapshotRecord { Transport = "NVMe", Error = "SMART read failed" };
        Assert.AreEqual("最近一次读取失败，稍后会自动重试",
            HistoryViewModel.ResolveSmartStatus(true, failed, 1, false));

        // ③ 仅一个有效快照,不可差分
        var single = new SmartSnapshotRecord { Transport = "NVMe", TotalBytesWritten = 100 };
        Assert.AreEqual("目前只有 1 次记录，还不能画出变化趋势",
            HistoryViewModel.ResolveSmartStatus(true, single, 1, false));

        // ④ 范围内无有效点
        var multi = new SmartSnapshotRecord { Transport = "NVMe", TotalBytesWritten = 200 };
        Assert.AreEqual("所选时间范围内没有历史记录",
            HistoryViewModel.ResolveSmartStatus(true, multi, 3, false));

        // 有数据 → 无状态文案
        Assert.IsNull(HistoryViewModel.ResolveSmartStatus(true, multi, 3, true));
    }

    [TestMethod]
    public void IsSmartUnsupported_Conservative()
    {
        Assert.IsTrue(HistoryViewModel.IsSmartUnsupported(new SmartSnapshotRecord { Transport = "Unknown", Error = "device unsupported" }));
        Assert.IsTrue(HistoryViewModel.IsSmartUnsupported(new SmartSnapshotRecord { Transport = "unknown", Error = "SMART not supported" }));
        Assert.IsTrue(HistoryViewModel.IsSmartUnsupported(new SmartSnapshotRecord { Transport = "Unknown", Error = "该设备不支持 SMART" }));
        // 无法由字段证明"不支持"时不得猜测
        Assert.IsFalse(HistoryViewModel.IsSmartUnsupported(new SmartSnapshotRecord { Transport = "Unknown", Error = "SMART probe failed" }));
        Assert.IsFalse(HistoryViewModel.IsSmartUnsupported(new SmartSnapshotRecord { Transport = "Unknown", Error = "" }));
        // 传输类型明确时不算 Unknown
        Assert.IsFalse(HistoryViewModel.IsSmartUnsupported(new SmartSnapshotRecord { Transport = "NVMe", Error = "unsupported" }));
        Assert.IsFalse(HistoryViewModel.IsSmartUnsupported(null));
    }

    // ============== 集成:真实 HistoryStore 查询 + VM 装配 ==============

    [TestMethod]
    public void QueryDiskTrendHours_ThenAssemble_EndToEnd()
    {
        using var store = new HistoryStore(_tempDir);
        var h = new DateTime(2026, 8, 8, 10, 0, 0);
        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 0, DiskId = "C:", MinuteStart = h, ReadBytes = 3600, WriteBytes = 1800 },
            new DiskMinuteStat { SessionId = 0, DiskId = "C:", MinuteStart = h.AddMinutes(30), ReadBytes = 1800, WriteBytes = 900 },
            new DiskMinuteStat { SessionId = 0, DiskId = "C:", MinuteStart = h.AddHours(1).AddMinutes(30), ReadBytes = 500, WriteBytes = 100 }
        });

        var result = store.QueryDiskTrendHours(new[] { "C:" }, h.AddHours(-1), h.AddHours(2));
        Assert.AreEqual(2, result.Points.Count, "10:00 桶(两行合并)与 11:00 桶");
        Assert.AreEqual(h, result.EarliestDataAt);
        Assert.AreEqual(h.AddHours(1).AddMinutes(30), result.LatestDataAt);

        // 无 SMART 数据时:OS 点独立装配,范围外空洞 HasData=false
        var smartHours = new Dictionary<DateTime, HistoryViewModel.SmartBphAccumulator>();
        var points = HistoryViewModel.AssembleSmartTrendPoints(smartHours, result.Points, h.AddHours(-1), h.AddHours(2));
        Assert.AreEqual(4, points.Count, "整点轴 09:00~12:00");
        Assert.IsFalse(points[0].HasData, "09:00 无 OS 数据(范围外空洞,不补 0)");
        Assert.IsTrue(points[1].HasData);
        Assert.AreEqual(5400.0, points[1].OsReadBytesPerHour, "10:00 桶小时 SUM = 3600+1800");
        Assert.AreEqual(2700.0, points[1].OsWriteBytesPerHour);
        Assert.IsTrue(points[2].HasData);
        Assert.AreEqual(500.0, points[2].OsReadBytesPerHour, "11:00 桶");
        Assert.IsFalse(points[3].HasData, "12:00 无数据");
    }

    // ============== Task 4:图表来源线型 + NaN 缺口断线 ==============

    [TestMethod]
    public void ResolveLineStyle_ExplicitOverrides_AutoFallsBackToDefaults()
    {
        Assert.AreEqual(LineStyle.Solid, MiniLineChart.ResolveLineStyle(LineStyle.Solid, defaultSolid: false), "显式 Solid 覆盖默认");
        Assert.AreEqual(LineStyle.Dashed, MiniLineChart.ResolveLineStyle(LineStyle.Dashed, defaultSolid: true), "显式 Dashed 覆盖默认");
        Assert.AreEqual(LineStyle.Solid, MiniLineChart.ResolveLineStyle(LineStyle.Auto, defaultSolid: true), "Auto+读侧默认实线");
        Assert.AreEqual(LineStyle.Dashed, MiniLineChart.ResolveLineStyle(LineStyle.Auto, defaultSolid: false), "Auto+多序列写侧默认虚线");
    }

    [TestMethod]
    public void MiniLineChart_FormatSpeed_UsesConfiguredUnitSuffix()
    {
        const double gibibyte = 1024d * 1024d * 1024d;

        Assert.AreEqual("1.50 GB/h", MiniLineChart.FormatSpeed(1.5 * gibibyte, "B/h"));
        Assert.AreEqual("1.50 GB/s", MiniLineChart.FormatSpeed(1.5 * gibibyte, "B/s"));
        Assert.AreEqual("12.50 %", MiniLineChart.FormatSpeed(12.5, "%"));
        Assert.AreEqual("24.00 h", MiniLineChart.FormatSpeed(24, "h"));
    }

    [TestMethod]
    public void ComputeSegmentStarts_BreaksAtNaN_AndOutOfRange()
    {
        // 值 [1,2,NaN,4,5] → 段 [0,1] 与 [3,4]
        var list = new List<double> { 1, 2, double.NaN, 4, 5 };
        var starts = MiniLineChart.ComputeSegmentStarts(list, new List<int> { 0, 1, 2, 3, 4 });
        CollectionAssert.AreEqual(new[] { 0, 3 }, starts.ToList(), "NaN 处断线,前后各成一段");

        // 越界索引(如稀疏 OS 序列超出自身长度)同样视为缺口
        var sparse = new List<double> { 1, 2 };
        var sparseStarts = MiniLineChart.ComputeSegmentStarts(sparse, new List<int> { 0, 1, 2, 3 });
        CollectionAssert.AreEqual(new[] { 0 }, sparseStarts.ToList(), "越界索引断线,首段只覆盖有效点");

        // 全 NaN → 无段(不画线)
        var allNan = new List<double> { double.NaN, double.NaN };
        Assert.AreEqual(0, MiniLineChart.ComputeSegmentStarts(allNan, new List<int> { 0, 1 }).Count);

        // 空输入 → 空
        Assert.AreEqual(0, MiniLineChart.ComputeSegmentStarts(new List<double>(), new List<int>()).Count);
    }

    [TestMethod]
    public void MiniLineChart_MultipleNaNGaps_DrawsEachValidRunWithoutThrowing()
    {
        RunOnStaThread(() =>
        {
            var chart = CreateLaidOutChart();
            chart.Series = new[]
            {
                new MiniSeries
                {
                    Label = "S",
                    LineStyle = LineStyle.Solid,
                    ReadValues = new[] { 1d, double.NaN, 2d, double.NaN, 3d }
                }
            };

            var layer = (System.Windows.Controls.Canvas)chart.FindName("SeriesLayer");
            Assert.AreEqual(3, layer.Children.Count,
                "多个 NaN 缺口应生成三个独立的单点段，不应越界或跨缺口连线");
        });
    }

    [TestMethod]
    public void MiniLineChart_TimeAxis_MapsPointsByRealTimestamp()
    {
        RunOnStaThread(() =>
        {
            var chart = CreateLaidOutChart();
            var times = new[]
            {
                new DateTime(2026, 11, 21, 12, 0, 0),
                new DateTime(2026, 11, 21, 12, 1, 0),
                new DateTime(2026, 11, 21, 13, 0, 0),
                new DateTime(2026, 11, 21, 13, 1, 0)
            };
            chart.Series = new[]
            {
                new MiniSeries
                {
                    Label = "S",
                    ReadValues = new[] { 1d, 1d, 1d, 1d },
                    Timestamps = times
                }
            };

            var layer = (System.Windows.Controls.Canvas)chart.FindName("SeriesLayer");
            var canvas = (System.Windows.Controls.Canvas)chart.FindName("ChartCanvas");
            var path = layer.Children.OfType<System.Windows.Shapes.Path>().Single();
            var geometry = PathGeometry.CreateFromGeometry(path.Data);
            var figure = geometry.Figures[0];

            var xs = new List<double> { figure.StartPoint.X };
            foreach (var segment in figure.Segments)
            {
                // StreamGeometry 可能被转换成 BezierSegment 或 PolyBezierSegment;
                // 两种都取每段三次贝塞尔的终点作为真实数据点。
                switch (segment)
                {
                    case BezierSegment bezier:
                        xs.Add(bezier.Point3.X);
                        break;
                    case PolyBezierSegment poly:
                        for (int i = 2; i < poly.Points.Count; i += 3)
                            xs.Add(poly.Points[i].X);
                        break;
                    case LineSegment line:
                        xs.Add(line.Point.X);
                        break;
                    case PolyLineSegment polyLine:
                        xs.AddRange(polyLine.Points.Select(point => point.X));
                        break;
                }
            }

            Assert.AreEqual(4, xs.Count);
            Assert.IsTrue(xs[0] < 2, $"12:00 应在最左,实际 {xs[0]}");
            Assert.IsTrue(xs[1] < canvas.ActualWidth * 0.05,
                $"12:01 应紧邻 12:00,不能按索引等距排到 1/3 处,实际 {xs[1]}");
            Assert.IsTrue(xs[2] > canvas.ActualWidth * 0.95,
                $"13:00 应紧邻右端,实际 {xs[2]}");
            Assert.IsTrue(xs[3] > canvas.ActualWidth - 2,
                $"13:01 应在最右,实际 {xs[3]}");
        });
    }

    [TestMethod]
    public void MiniLineChart_LongGap_SurvivesDownsampling()
    {
        RunOnStaThread(() =>
        {
            var chart = CreateLaidOutChart();
            chart.MaxPoints = 50;
            var start = new DateTime(2026, 11, 21, 12, 0, 0);
            var values = Enumerable.Range(0, 200)
                .Select(i => i >= 80 && i < 140 ? double.NaN : 1d)
                .ToArray();
            var times = Enumerable.Range(0, 200).Select(i => start.AddMinutes(i)).ToArray();
            chart.Series = new[]
            {
                new MiniSeries { Label = "S", ReadValues = values, Timestamps = times }
            };

            var layer = (System.Windows.Controls.Canvas)chart.FindName("SeriesLayer");
            Assert.AreEqual(2, layer.Children.Count,
                "LTTB 降采样后仍必须保留缺口断线,不能把两侧有效点直接连起来");
        });
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? failure = null;
        var thread = new System.Threading.Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    /// <summary>创建已布局的 MiniLineChart(宽高有效,Redraw 可执行)。</summary>
    [TestMethod]
    public void MiniLineChart_CompactTimeWindow_ShowsSharedZeroPeakAndEndTime()
    {
        RunOnStaThread(() =>
        {
            var chart = CreateLaidOutChart();
            chart.CompactTimeWindow = TimeSpan.FromMinutes(1);
            chart.ShowAxes = true;
            var end = new DateTime(2026, 11, 23, 10, 1, 15);
            chart.ReadValues = new[] { 50d, 300d, 100d };
            chart.Timestamps = new[] { end.AddSeconds(-60), end.AddSeconds(-30), end };
            chart.UpdateLayout();

            var plot = (System.Windows.Controls.Canvas)chart.FindName("ChartCanvas");
            var timeAxis = (System.Windows.Controls.Canvas)chart.FindName("XAxisPanel");
            var ticks = timeAxis.Children.OfType<System.Windows.Controls.TextBlock>().Select(t => t.Text).ToArray();
            CollectionAssert.AreEqual(new[] { "0", "10:01:15" }, ticks);
            Assert.AreEqual(320d, plot.ActualWidth, 1d, "紧凑图的纵轴不应占用绘图区宽度");

            var peak = (System.Windows.Controls.TextBlock)chart.FindName("CompactPeakLabel");
            Assert.AreEqual("300 B/s", peak.Text);
            var peakPosition = peak.TranslatePoint(new System.Windows.Point(), chart);
            var plotPosition = plot.TranslatePoint(new System.Windows.Point(), chart);
            Assert.AreEqual(plotPosition.X, peakPosition.X, 1d, "峰值应贴图左缘");
            Assert.IsTrue(peakPosition.Y < plotPosition.Y, "峰值应独占绘图区上方一行");
        });
    }

    [TestMethod]
    public void MiniLineChart_CompactTimeWindow_ClipsPreWindowSegmentAtTheFixedStart()
    {
        RunOnStaThread(() =>
        {
            var chart = CreateLaidOutChart();
            chart.CompactTimeWindow = TimeSpan.FromMinutes(1);
            chart.ShowAxes = true;
            chart.IsInteractive = true;
            var prior = new DateTime(2026, 11, 23, 10, 0, 0);
            chart.ReadValues = new[] { double.NaN, 100d, 300d };
            chart.Timestamps = new[] { prior.AddSeconds(15), prior, prior.AddSeconds(75) };
            chart.UpdateLayout();

            var plot = (System.Windows.Controls.Canvas)chart.FindName("ChartCanvas");
            var layer = (System.Windows.Controls.Canvas)chart.FindName("SeriesLayer");
            var line = (System.Windows.Shapes.Path)layer.Children[0];
            var entry = PathGeometry.CreateFromGeometry(line.Data).Figures[0].StartPoint;
            Assert.AreEqual(-80d, entry.X, 1d, "75 秒前的入口应位于 60 秒视口左缘外 1/4 个绘图区");
            Assert.IsTrue(plot.ClipToBounds);

            chart.RefreshHoverForPointer(0);
            var time = (System.Windows.Controls.TextBlock)chart.FindName("TooltipTimeText");
            StringAssert.Contains(time.Text, "10:00:00", "悬停应保留入口样本的真实时间");
        });
    }

    private static MiniLineChart CreateLaidOutChart()
    {
        var chart = new MiniLineChart { Width = 320, Height = 120 };
        chart.Measure(new System.Windows.Size(320, 120));
        chart.Arrange(new System.Windows.Rect(0, 0, 320, 120));
        return chart;
    }

    [TestMethod]
    public void MiniLineChart_ExplicitLineStyle_AppliesPerSeries()
    {
        RunOnStaThread(() =>
        {
            var chart = CreateLaidOutChart();
            // 每张图两个来源序列:SMART=Solid、OS=Dashed(不复用 read/write 固定语义)
            chart.Series = new[]
            {
                new MiniSeries { Label = "SMART(累计差分)", LineStyle = LineStyle.Solid, ReadValues = new[] { 1d, 2d, 3d } },
                new MiniSeries { Label = "OS(系统统计)", LineStyle = LineStyle.Dashed, ReadValues = new[] { 1d, 2d, 3d } }
            };
            var layer = (System.Windows.Controls.Canvas)chart.FindName("SeriesLayer");
            Assert.AreEqual(2, layer.Children.Count, "两个来源各一条读线(写线为空)");
            var solid = (System.Windows.Shapes.Path)layer.Children[0];
            var dashed = (System.Windows.Shapes.Path)layer.Children[1];
            // 注意:WPF Shape.StrokeDashArray 默认值是空 DoubleCollection(非 null)
            Assert.AreEqual(0, solid.StrokeDashArray!.Count, "SMART 序列应为实线(无虚线数组)");
            Assert.IsTrue(dashed.StrokeDashArray!.Count > 0, "OS 序列应为虚线");
            Assert.AreEqual(4, dashed.StrokeDashArray[0]);
            Assert.AreEqual(3, dashed.StrokeDashArray[1]);
        });
    }

    [TestMethod]
    public void MiniLineChart_NaNValues_BreakLineNotConnectZero()
    {
        RunOnStaThread(() =>
        {
            var chart = CreateLaidOutChart();
            // 中间缺口:若连到 0 会是一条 Path;断线应为两条独立 Path
            chart.Series = new[]
            {
                new MiniSeries { Label = "S", LineStyle = LineStyle.Solid, ReadValues = new[] { 1d, 2d, double.NaN, 4d, 5d } }
            };
            var layer = (System.Windows.Controls.Canvas)chart.FindName("SeriesLayer");
            Assert.AreEqual(2, layer.Children.Count, "NaN 缺口断为两段,缺口两侧不连线、不落到 0");
        });
    }

    [TestMethod]
    public void MiniLineChart_AllNaN_NoLineDrawn()
    {
        RunOnStaThread(() =>
        {
            var chart = CreateLaidOutChart();
            chart.Series = new[]
            {
                new MiniSeries { Label = "S", LineStyle = LineStyle.Dashed, ReadValues = new[] { double.NaN, double.NaN } }
            };
            var layer = (System.Windows.Controls.Canvas)chart.FindName("SeriesLayer");
            Assert.AreEqual(0, layer.Children.Count, "全缺口不画线,不生成 0 值假线");
        });
    }

    [TestMethod]
    public void MiniLineChart_ClassicMode_DefaultStylesUnchanged()
    {
        RunOnStaThread(() =>
        {
            var chart = CreateLaidOutChart();
            // 经典单序列绑定(无 Series):读/写均实线 + 两块填充,与原行为一致
            chart.ReadValues = new[] { 1d, 2d, 3d };
            chart.WriteValues = new[] { 2d, 3d, 4d };
            var layer = (System.Windows.Controls.Canvas)chart.FindName("SeriesLayer");
            Assert.AreEqual(4, layer.Children.Count, "经典模式:读线+写线+两块填充");
            var paths = layer.Children.OfType<System.Windows.Shapes.Path>().ToList();
            Assert.IsTrue(paths.All(p => p.StrokeDashArray!.Count == 0),
                "经典模式默认读/写均实线(LineStyle=Auto 不得改变既有行为)");
        });
    }

    [TestMethod]
    public void MiniLineChart_SingleSeriesFromSeries_NoFill_NoRegress()
    {
        RunOnStaThread(() =>
        {
            var chart = CreateLaidOutChart();
            // 健康指标独立图:单序列 Series 绑定(磨损%/通电小时),不得加填充(填充会跨缺口连线)
            chart.Series = new[]
            {
                new MiniSeries { Label = "磨损%", ColorKey = "SmartWearBrush", LineStyle = LineStyle.Solid, ReadValues = new[] { 5d, 6d, 7d } }
            };
            var layer = (System.Windows.Controls.Canvas)chart.FindName("SeriesLayer");
            Assert.AreEqual(1, layer.Children.Count, "单序列 Series 绑定只画一条线,不加填充");
        });
    }

    [TestMethod]
    public void MiniLineChart_Redraw_RefreshesOrClosesStationaryHoverTooltip()
    {
        RunOnStaThread(() =>
        {
            var chart = CreateLaidOutChart();
            chart.IsInteractive = true;
            var t0 = new DateTime(2026, 11, 23, 10, 0, 0);
            chart.Series = new[]
            {
                new MiniSeries
                {
                    Label = "S",
                    ReadValues = new[] { 10d, 20d, 30d },
                    Timestamps = new[] { t0, t0.AddSeconds(5), t0.AddSeconds(10) }
                }
            };

            chart.RefreshHoverForPointer(320);
            var tooltip = (System.Windows.Controls.Border)chart.FindName("HoverTooltip");
            var timeText = (System.Windows.Controls.TextBlock)chart.FindName("TooltipTimeText");
            var seriesPanel = (System.Windows.Controls.StackPanel)chart.FindName("TooltipSeries");
            Assert.AreEqual(1, tooltip.Opacity, "指针在图内时应显示悬停提示");
            StringAssert.Contains(timeText.Text, "10:00:10");
            StringAssert.Contains(ReadTooltipText(seriesPanel), "30 B/s");

            // 数据更新触发重绘;测试环境没有真实鼠标,过期提示必须关闭。
            chart.Series = new[]
            {
                new MiniSeries
                {
                    Label = "S",
                    ReadValues = new[] { 10d, 20d, 40d },
                    Timestamps = new[] { t0, t0.AddSeconds(5), t0.AddSeconds(15) }
                }
            };
            Assert.AreEqual(0, tooltip.Opacity, "重绘后指针不在图内时必须关闭过期提示");

            chart.RefreshHoverForPointer(320);
            Assert.AreEqual(1, tooltip.Opacity);
            StringAssert.Contains(timeText.Text, "10:00:15");
            StringAssert.Contains(ReadTooltipText(seriesPanel), "40 B/s");
        });
    }

    private static string ReadTooltipText(System.Windows.Controls.StackPanel panel) =>
        string.Join(" | ", panel.Children.OfType<System.Windows.Controls.TextBlock>()
            .Select(tb => string.Concat(tb.Inlines.OfType<System.Windows.Documents.Run>().Select(r => r.Text))));

    // ============== Task 4:SMART 佐证页 ViewModel(状态/查询/序列) ==============

    private HistoryViewModel CreateSmartVm(HistoryStore store)
        => new(store, action => action());

    [TestMethod]
    public void RefreshSmartSerials_NoData_SetsNoRecordsStatus()
    {
        using var store = new HistoryStore(_tempDir);
        var vm = CreateSmartVm(store);
        vm.RefreshSmartSerials();
        Assert.AreEqual(0, vm.SmartSerials.Count);
        Assert.IsNull(vm.SelectedSmartSerial);
        Assert.AreEqual("还没有可用的硬盘数据", vm.SmartStatusText);
        Assert.IsTrue(vm.HasSmartStatus);
        Assert.IsFalse(vm.HasSmartTrendData);
    }

    [TestMethod]
    public async Task RefreshSmartSerials_SelectsFirstSerial_AndQueries()
    {
        using var store = new HistoryStore(_tempDir);
        var now = DateTime.Now;
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-A", CapturedAt = now.AddHours(-1), TotalBytesRead = 0, TotalBytesWritten = 0, Transport = "NVMe", LogicalDrives = "[\"C:\"]" },
            new SmartSnapshotRecord { PhysicalSerial = "SN-B", CapturedAt = now.AddHours(-1), TotalBytesRead = 0, TotalBytesWritten = 0, Transport = "NVMe", LogicalDrives = "[\"C:\"]" }
        });
        var vm = CreateSmartVm(store);
        vm.RefreshSmartSerials();
        Assert.AreEqual(2, vm.SmartSerials.Count);
        Assert.AreEqual("SN-A", vm.SelectedSmartSerial, "无选择时自动选第一项");
        // 等待在途查询结束,避免清理期间访问已释放 store
        await vm.QuerySmartTrendAsync(vm.SelectedSmartSerial, "30d");
    }

    [TestMethod]
    public async Task RefreshSmartSerials_BuildsModelTypeAndHealthOptions()
    {
        using var store = new HistoryStore(_tempDir);
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord
            {
                PhysicalSerial = "SN-NVME",
                CapturedAt = DateTime.Now.AddMinutes(-1),
                Model = "Colorful CN600 5",
                Transport = "NVMe",
                WearPercent = 2,
                PowerOnHours = 4041,
                TotalBytesRead = 100,
                TotalBytesWritten = 200,
                LogicalDrives = "[\"C:\"]"
            },
            new SmartSnapshotRecord
            {
                PhysicalSerial = "SN-HDD",
                CapturedAt = DateTime.Now,
                Model = "Hitachi HTS545050A7E380",
                Transport = "SATA",
                PowerOnHours = 24,
                LogicalDrives = "[\"D:\"]"
            }
        });

        var vm = CreateSmartVm(store);
        vm.RefreshSmartSerials();
        // RefreshSmartSerials 会 fire-and-forget 启动一次趋势查询,查询完成时会回写 SmartDiskOptions;
        // 先等待一次显式查询(latest-wins 作废旧查询),避免读集合时被后台回写打断。
        await vm.QuerySmartTrendAsync(vm.SelectedSmartSerial, "30d");

        var nvme = vm.SmartDiskOptions.Single(option => option.Serial == "SN-NVME");
        Assert.AreEqual("Colorful CN600 5", nvme.DisplayName);
        Assert.AreEqual("NVMe", nvme.TransportDisplay);
        Assert.AreEqual("良好", nvme.HealthStatusText);
        Assert.AreEqual(MonitoringStatusLightState.Normal, nvme.HealthState);
        Assert.AreEqual("已用寿命 2%", nvme.HealthValueText);
        Assert.AreEqual("SN-NVME", nvme.Serial);
    }

    [TestMethod]
    public async Task RefreshSmartSerials_MagneticDiskMarksWearAsNotApplicable()
    {
        using var store = new HistoryStore(_tempDir);
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord
            {
                PhysicalSerial = "SN-HDD",
                CapturedAt = DateTime.Now,
                Model = "Hitachi HTS545050A7E380",
                Transport = "SATA",
                PowerOnHours = 24,
                LogicalDrives = "[\"D:\"]"
            }
        });

        var vm = CreateSmartVm(store);
        vm.RefreshSmartSerials();
        await vm.QuerySmartTrendAsync(vm.SelectedSmartSerial, "30d");

        var hdd = vm.SmartDiskOptions.Single();
        Assert.AreEqual("SATA", hdd.TransportDisplay);
        Assert.AreEqual("不适用", hdd.HealthStatusText);
        Assert.AreEqual(MonitoringStatusLightState.Unready, hdd.HealthState);
        Assert.IsFalse(hdd.IsWearSupported);
        StringAssert.Contains(hdd.HealthDescription, "不代表硬盘损坏");
    }

    [TestMethod]
    public async Task RefreshSmartSerials_PreservesValidSelection()
    {
        using var store = new HistoryStore(_tempDir);
        var now = DateTime.Now;
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-A", CapturedAt = now.AddHours(-1), TotalBytesRead = 0, TotalBytesWritten = 0, Transport = "NVMe", LogicalDrives = "[\"C:\"]" },
            new SmartSnapshotRecord { PhysicalSerial = "SN-B", CapturedAt = now.AddHours(-1), TotalBytesRead = 0, TotalBytesWritten = 0, Transport = "NVMe", LogicalDrives = "[\"C:\"]" }
        });
        var vm = CreateSmartVm(store);
        vm.SelectedSmartSerial = "SN-B";
        vm.RefreshSmartSerials();
        Assert.AreEqual("SN-B", vm.SelectedSmartSerial, "列表刷新后保留有效选择");
        await vm.QuerySmartTrendAsync(vm.SelectedSmartSerial, "30d");
    }

    [TestMethod]
    public async Task SelectingSmartDiskOption_UpdatesSerialSelection()
    {
        using var store = new HistoryStore(_tempDir);
        var now = DateTime.Now;
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-A", CapturedAt = now, Model = "Model A", Transport = "NVMe", LogicalDrives = "[\"C:\"]" },
            new SmartSnapshotRecord { PhysicalSerial = "SN-B", CapturedAt = now, Model = "Model B", Transport = "SATA", LogicalDrives = "[\"D:\"]" }
        });

        var vm = CreateSmartVm(store);
        vm.RefreshSmartSerials();
        await vm.QuerySmartTrendAsync(vm.SelectedSmartSerial, "30d");
        var diskB = vm.SmartDiskOptions.Single(option => option.Serial == "SN-B");

        vm.SelectedSmartDiskOption = diskB;

        Assert.AreEqual("SN-B", vm.SelectedSmartSerial,
            "ComboBox 绑定 SelectedItem 后，用户选择的对象仍应同步到 SMART 查询序列号");
        await vm.QuerySmartTrendAsync(vm.SelectedSmartSerial, "30d");
    }

    [TestMethod]
    public async Task QuerySmartTrendAsync_BuildsDualSourceSeries()
    {
        using var store = new HistoryStore(_tempDir);
        var now = DateTime.Now;
        var t0 = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0).AddHours(-2);
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-1", CapturedAt = t0, TotalBytesRead = 0, TotalBytesWritten = 0, Transport = "NVMe", Model = "M", LogicalDrives = "[\"C:\"]" },
            new SmartSnapshotRecord { PhysicalSerial = "SN-1", CapturedAt = t0.AddHours(1), TotalBytesRead = 3600L * 512_000, TotalBytesWritten = 7200L * 512_000, Transport = "NVMe", Model = "M", LogicalDrives = "[\"C:\"]" }
        });
        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 0, DiskId = "C:", MinuteStart = t0.AddHours(1), ReadBytes = 1800, WriteBytes = 900 },
            new DiskMinuteStat { SessionId = 0, DiskId = "C:", MinuteStart = t0.AddHours(1).AddMinutes(30), ReadBytes = 1800, WriteBytes = 900 }
        });

        var vm = CreateSmartVm(store);
        await vm.QuerySmartTrendAsync("SN-1", "30d");

        Assert.IsTrue(vm.HasSmartTrendData);
        Assert.AreEqual(2, vm.SmartReadSeries.Count, "读图两个来源序列");
        Assert.AreEqual(LineStyle.Solid, vm.SmartReadSeries[0].LineStyle, "SMART=实线");
        Assert.AreEqual(LineStyle.Solid, vm.SmartReadSeries[1].LineStyle, "Windows 对照=实线");
        Assert.AreEqual("SmartTrendSmartBrush", vm.SmartReadSeries[0].ColorKey);
        Assert.AreEqual("SmartTrendOsBrush", vm.SmartReadSeries[1].ColorKey);
        Assert.AreEqual(2, vm.SmartWriteSeries.Count, "写图两个来源序列");

        var smartRead = vm.SmartReadSeries[0].ReadValues!.ToList();
        Assert.IsTrue(smartRead.Any(v => Math.Abs(v - 3600.0 * 512_000) < 1e-9), "SMART 差分 3600 个 NVMe 量化单位/1h → 对应真实 B/h");
        Assert.IsTrue(smartRead.Any(double.IsNaN), "SMART 未覆盖小时为 NaN 缺口");
        var osRead = vm.SmartReadSeries[1].ReadValues!.ToList();
        Assert.IsTrue(osRead.Any(v => Math.Abs(v - 3600.0) < 1e-9), "OS 小时 SUM = 1800+1800");
        Assert.IsTrue(osRead.Any(double.IsNaN), "OS 范围外空洞为 NaN,不补 0");

        Assert.IsTrue(vm.SmartStatusText.Contains("个小时的数据"), $"状态含摘要,实际: {vm.SmartStatusText}");
        Assert.IsNotNull(vm.OsCoverageStart);
        Assert.IsTrue(vm.SmartOsCoverageText!.Contains("Windows 的读写记录从"), $"覆盖提示应面向普通用户,实际: {vm.SmartOsCoverageText}");
    }

    [TestMethod]
    public async Task QuerySmartTrendAsync_SingleSnapshot_ShowsNotDiffable()
    {
        using var store = new HistoryStore(_tempDir);
        var now = DateTime.Now;
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-1", CapturedAt = now.AddHours(-1), TotalBytesRead = 100, TotalBytesWritten = 200, Transport = "NVMe", LogicalDrives = "[\"C:\"]" }
        });
        var vm = CreateSmartVm(store);
        await vm.QuerySmartTrendAsync("SN-1", "30d");
        Assert.IsFalse(vm.HasSmartTrendData);
        Assert.AreEqual("目前只有 1 次记录，还不能画出变化趋势", vm.SmartStatusText);
    }

    [TestMethod]
    public async Task QuerySmartTrendAsync_NoSnapshots_ShowsNoHistory()
    {
        using var store = new HistoryStore(_tempDir);
        var vm = CreateSmartVm(store);
        await vm.QuerySmartTrendAsync("SN-1", "30d");
        Assert.IsFalse(vm.HasSmartTrendData);
        Assert.AreEqual("所选时间范围内没有历史记录", vm.SmartStatusText);
    }

    [TestMethod]
    public async Task QuerySmartTrendAsync_Unsupported_ShowsUnsupportedStatus()
    {
        using var store = new HistoryStore(_tempDir);
        var now = DateTime.Now;
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-1", CapturedAt = now.AddHours(-1), Transport = "Unknown", Error = "SMART not supported by device", LogicalDrives = "[]" }
        });
        var vm = CreateSmartVm(store);
        await vm.QuerySmartTrendAsync("SN-1", "30d");
        Assert.IsFalse(vm.HasSmartTrendData);
        Assert.AreEqual("这块硬盘不提供可用的健康数据", vm.SmartStatusText);
    }

    [TestMethod]
    public async Task QuerySmartTrendAsync_NoDriveMapping_ShowsOsUnavailable()
    {
        using var store = new HistoryStore(_tempDir);
        var now = DateTime.Now;
        // SMART 数据可用但最新快照无逻辑盘映射 → OS 对照不可用,不硬塞默认盘符
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-1", CapturedAt = now.AddHours(-2), TotalBytesRead = 0, TotalBytesWritten = 0, Transport = "NVMe", LogicalDrives = "[]" },
            new SmartSnapshotRecord { PhysicalSerial = "SN-1", CapturedAt = now.AddHours(-1), TotalBytesRead = 100L * 512_000, TotalBytesWritten = 200L * 512_000, Transport = "NVMe", LogicalDrives = "[]" }
        });
        var vm = CreateSmartVm(store);
        await vm.QuerySmartTrendAsync("SN-1", "30d");
        Assert.IsTrue(vm.HasSmartTrendData, "SMART 侧有数据仍显示曲线");
        Assert.IsNull(vm.OsCoverageStart);
        Assert.IsTrue(vm.SmartOsCoverageText!.Contains("没有记录这块物理盘对应的盘符"), $"实际: {vm.SmartOsCoverageText}");
    }

    [TestMethod]
    public async Task QuerySmartTrendAsync_RangeSwitch_365dCoversOld_30dNot()
    {
        using var store = new HistoryStore(_tempDir);
        var now = DateTime.Now;
        var old = now.AddDays(-100);
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-1", CapturedAt = old, TotalBytesRead = 0, TotalBytesWritten = 0, Transport = "NVMe", LogicalDrives = "[\"C:\"]" },
            new SmartSnapshotRecord { PhysicalSerial = "SN-1", CapturedAt = old.AddHours(1), TotalBytesRead = 100L * 512_000, TotalBytesWritten = 200L * 512_000, Transport = "NVMe", LogicalDrives = "[\"C:\"]" }
        });
        var vm = CreateSmartVm(store);
        await vm.QuerySmartTrendAsync("SN-1", "30d");
        Assert.IsFalse(vm.HasSmartTrendData, "30d 档位看不到 100 天前数据");
        Assert.AreEqual("所选时间范围内没有历史记录", vm.SmartStatusText);

        await vm.QuerySmartTrendAsync("SN-1", "365d");
        Assert.IsTrue(vm.HasSmartTrendData, "365d 档位覆盖 100 天前数据");
    }

    [TestMethod]
    public void FormatSmartRange_IncludesYearWhenRangeCrossesYearBoundary()
    {
        var method = typeof(HistoryViewModel).GetMethod(
            "FormatSmartRange",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.IsNotNull(method, "SMART 区间格式化应有可测试的纯函数入口");

        var crossYear = (string)method!.Invoke(null, new object[]
        {
            new DateTime(2025, 8, 9), new DateTime(2026, 8, 9)
        })!;
        Assert.AreEqual("区间 2025-08-09 ~ 2026-08-09", crossYear,
            "跨年范围必须显示年份,避免 365 天页面出现相同 MM-dd 的歧义");

        var sameYear = (string)method.Invoke(null, new object[]
        {
            new DateTime(2026, 8, 1), new DateTime(2026, 8, 9)
        })!;
        Assert.AreEqual("区间 08-01 ~ 08-09", sameYear,
            "同年范围保持紧凑日期显示");
    }

    // ============== Task 5:天×盘热力图装配(BuildSmartDiskHeatmap 纯函数) ==============

    [TestMethod]
    public void BuildSmartDiskHeatmap_WithinCoverage_FillsMissingCombosWithZero()
    {
        var result = new DiskDayHeatmapResult
        {
            Cells = new List<DiskDayHeatCell>
            {
                new() { Day = new DateTime(2026, 8, 7), DiskId = "C:", TotalBytes = 150, HasData = true },
                new() { Day = new DateTime(2026, 8, 8), DiskId = "C:", TotalBytes = 260, HasData = true },
                new() { Day = new DateTime(2026, 8, 8), DiskId = "D:", TotalBytes = 40, HasData = true }
            },
            EarliestDay = new DateTime(2026, 8, 7),
            LatestDay = new DateTime(2026, 8, 8)
        };

        var (rows, labels, status) = HistoryViewModel.BuildSmartDiskHeatmap(
            result, new[] { "C:", "D:" }, new DateTime(2026, 8, 6), new DateTime(2026, 8, 8));

        Assert.IsNull(status, "覆盖内有关联数据不显示空态");
        CollectionAssert.AreEqual(new[] { "C:", "D:" }, labels.ToList(), "列 = 规范化映射盘");
        Assert.AreEqual(3, rows.Count, "请求范围 8/6~8/8 共 3 天");

        // 覆盖内缺失组合(D: 在 8/7 无数据)→ 补 0,HasData=true(显示色阶低端)
        var day7 = rows.Single(r => r.DayText == "2026-08-07");
        Assert.IsTrue(day7.Cells.All(c => c.HasData));
        Assert.AreEqual(150, day7.Cells[0].TotalBytes);
        Assert.AreEqual(0, day7.Cells[1].TotalBytes, "覆盖内缺失组合补 0");
        Assert.AreEqual(0.0, day7.Cells[1].Ratio);

        // 覆盖外(8/6 早于实际最早数据日)→ HasData=false,不进比例计算
        var day6 = rows.Single(r => r.DayText == "2026-08-06");
        Assert.IsTrue(day6.Cells.All(c => !c.HasData));
        Assert.AreEqual(0, day6.Cells[0].TotalBytes);
        Assert.AreEqual(0.0, day6.Cells[0].Ratio);
        Assert.IsTrue(day6.Cells[0].DetailText.Contains("无此范围数据"), $"实际: {day6.Cells[0].DetailText}");
        Assert.AreEqual(day6.Cells[0].Tooltip, day6.Cells[0].DetailText, "tooltip 复用明细文案");

        // 比例归一:最大 260 → 1.0
        var day8 = rows.Single(r => r.DayText == "2026-08-08");
        Assert.AreEqual(1.0, day8.Cells[0].Ratio);
        Assert.AreEqual(40.0 / 260.0, day8.Cells[1].Ratio, 1e-9);
    }

    [TestMethod]
    public void BuildSmartDiskHeatmap_FullyOutsideCoverage_ReturnsEmptyState()
    {
        // 无任何数据行 → 空态而非全零网格
        var empty = new DiskDayHeatmapResult { Cells = Array.Empty<DiskDayHeatCell>(), EarliestDay = null, LatestDay = null };
        var (rows1, _, status1) = HistoryViewModel.BuildSmartDiskHeatmap(
            empty, new[] { "C:" }, new DateTime(2026, 8, 1), new DateTime(2026, 8, 31));
        Assert.AreEqual(0, rows1.Count);
        Assert.IsNotNull(status1, "完全无数据 → 空态文案");

        // 请求范围与覆盖完全不相交(覆盖在 7 月,请求 8 月)→ 空态
        var disjoint = new DiskDayHeatmapResult
        {
            Cells = new List<DiskDayHeatCell> { new() { Day = new DateTime(2026, 7, 15), DiskId = "C:", TotalBytes = 100, HasData = true } },
            EarliestDay = new DateTime(2026, 7, 15),
            LatestDay = new DateTime(2026, 7, 15)
        };
        var (rows2, _, status2) = HistoryViewModel.BuildSmartDiskHeatmap(
            disjoint, new[] { "C:" }, new DateTime(2026, 8, 1), new DateTime(2026, 8, 31));
        Assert.AreEqual(0, rows2.Count);
        Assert.IsNotNull(status2, "请求范围完全超出覆盖范围 → 空态,不画全零网格");
    }

    [TestMethod]
    public void BuildSmartDiskHeatmap_NormalizesMappedDrives_Dedupes()
    {
        // 无映射盘 → 空态
        var (rows0, labels0, status0) = HistoryViewModel.BuildSmartDiskHeatmap(
            new DiskDayHeatmapResult(), Array.Empty<string>(), new DateTime(2026, 8, 1), new DateTime(2026, 8, 31));
        Assert.AreEqual(0, rows0.Count);
        Assert.AreEqual(0, labels0.Count);
        Assert.IsNotNull(status0, "无映射盘 → 空态文案");

        // 输入 C:\ 与 c: 规范化去重为一列
        var result = new DiskDayHeatmapResult
        {
            Cells = new List<DiskDayHeatCell> { new() { Day = new DateTime(2026, 8, 7), DiskId = "C:", TotalBytes = 100, HasData = true } },
            EarliestDay = new DateTime(2026, 8, 7),
            LatestDay = new DateTime(2026, 8, 7)
        };
        var (rows, labels, status) = HistoryViewModel.BuildSmartDiskHeatmap(
            result, new[] { "C:\\", "c:", "D:\\" }, new DateTime(2026, 8, 7), new DateTime(2026, 8, 7));
        Assert.IsNull(status);
        CollectionAssert.AreEqual(new[] { "C:", "D:" }, labels.ToList(), "C:\\ 与 c: 视为同一盘,D: 独立列");
        Assert.AreEqual(2, rows[0].Cells.Count, "多逻辑盘 → 每盘一列");
        Assert.AreEqual(100, rows[0].Cells[0].TotalBytes);
        Assert.AreEqual(0, rows[0].Cells[1].TotalBytes, "映射盘在覆盖日无数据 → 0");
    }

    [TestMethod]
    public async Task QuerySmartTrendAsync_BuildsDiskDayHeatmap_WithClickDetail()
    {
        using var store = new HistoryStore(_tempDir);
        var now = DateTime.Now;
        var d1 = now.Date.AddDays(-1);                 // 昨天
        var d2 = now.Date;                             // 今天
        var sampleYesterday = d1.AddHours(12);         // 昨天中午,必定 <= now
        var sampleToday = d2.AddHours(now.Hour).AddMinutes(now.Minute); // 今天当前时刻(截到分钟),必定 <= now
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-1", CapturedAt = now.AddHours(-1), TotalBytesRead = 100, TotalBytesWritten = 200, Transport = "NVMe", LogicalDrives = "[\"C:\",\"D:\"]" }
        });
        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 0, DiskId = "C:", MinuteStart = sampleYesterday, ReadBytes = 100, WriteBytes = 50 },
            new DiskMinuteStat { SessionId = 0, DiskId = "D:", MinuteStart = sampleYesterday, ReadBytes = 30, WriteBytes = 10 },
            new DiskMinuteStat { SessionId = 0, DiskId = "C:", MinuteStart = sampleToday, ReadBytes = 200, WriteBytes = 60 }
        });

        var vm = CreateSmartVm(store);
        await vm.QuerySmartTrendAsync("SN-1", "30d");

        Assert.IsTrue(vm.HasSmartDiskHeatmap, "覆盖内有数据应显示热力图");
        Assert.IsTrue(string.IsNullOrEmpty(vm.SmartDiskHeatmapStatusText), $"无空态文案,实际: {vm.SmartDiskHeatmapStatusText}");
        CollectionAssert.AreEqual(new[] { "C:", "D:" }, vm.SmartDiskHeatmapDiskLabels.ToList());
        var rowCount = vm.SmartDiskHeatmapRows.Count;
        Assert.IsTrue(rowCount >= 30 && rowCount <= 31, $"30d 请求范围行数,实际 {rowCount}");
        Assert.IsTrue(vm.SmartDiskHeatmapRows[0].Cells.All(c => !c.HasData), "首日早于实际最早数据日 → HasData=false");

        var yRow = vm.SmartDiskHeatmapRows.Single(r => r.DayText == d1.ToString("yyyy-MM-dd"));
        Assert.AreEqual(150, yRow.Cells[0].TotalBytes, "昨天 C: 100+50");
        Assert.AreEqual(40, yRow.Cells[1].TotalBytes, "昨天 D: 30+10");
        Assert.IsTrue(yRow.Cells.All(c => c.HasData));

        var tRow = vm.SmartDiskHeatmapRows.Single(r => r.DayText == d2.ToString("yyyy-MM-dd"));
        Assert.AreEqual(260, tRow.Cells[0].TotalBytes, "今天 C: 200+60");
        Assert.AreEqual(1.0, tRow.Cells[0].Ratio, "最大单元格 → 色阶高端");
        Assert.IsTrue(tRow.Cells[1].HasData, "覆盖内盘无数据 → 0 而非 HasData=false");
        Assert.AreEqual(0, tRow.Cells[1].TotalBytes);

        // 点击明细数据装配
        vm.SelectSmartDiskHeatCell(yRow.Cells[1]);
        Assert.IsTrue(vm.HasSelectedSmartDiskHeatCell);
        Assert.IsNotNull(vm.SelectedSmartDiskHeatCell);
        Assert.IsTrue(vm.SelectedSmartDiskHeatCell!.DetailText.Contains("D:"), $"明细含盘,实际: {vm.SelectedSmartDiskHeatCell.DetailText}");
        Assert.IsTrue(vm.SelectedSmartDiskHeatCell.DetailText.Contains("40"), $"明细含量,实际: {vm.SelectedSmartDiskHeatCell.DetailText}");
        vm.ClearSelectedSmartDiskHeatCell();
        Assert.IsNull(vm.SelectedSmartDiskHeatCell);
        Assert.IsFalse(vm.HasSelectedSmartDiskHeatCell);
    }

    [TestMethod]
    public async Task QuerySmartTrendAsync_HeatmapEmpty_WhenNoOsStats()
    {
        using var store = new HistoryStore(_tempDir);
        var now = DateTime.Now;
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-1", CapturedAt = now.AddHours(-1), TotalBytesRead = 100, TotalBytesWritten = 200, Transport = "NVMe", LogicalDrives = "[\"C:\"]" }
        });
        var vm = CreateSmartVm(store);
        await vm.QuerySmartTrendAsync("SN-1", "30d");

        Assert.IsFalse(vm.HasSmartDiskHeatmap, "范围内无 OS 统计 → 空态而非全零网格");
        Assert.AreEqual(0, vm.SmartDiskHeatmapRows.Count);
        Assert.IsTrue(vm.SmartDiskHeatmapStatusText.Length > 0, $"空态文案,实际: {vm.SmartDiskHeatmapStatusText}");
    }

    [TestMethod]
    public async Task QuerySmartTrendAsync_HeatmapEmpty_WhenNoDriveMapping()
    {
        using var store = new HistoryStore(_tempDir);
        var now = DateTime.Now;
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-1", CapturedAt = now.AddHours(-1), TotalBytesRead = 100L * 512_000, TotalBytesWritten = 200L * 512_000, Transport = "NVMe", LogicalDrives = "[]" }
        });
        var vm = CreateSmartVm(store);
        await vm.QuerySmartTrendAsync("SN-1", "30d");

        Assert.IsFalse(vm.HasSmartDiskHeatmap, "无逻辑盘映射 → 空态");
        Assert.IsTrue(vm.SmartDiskHeatmapStatusText.Contains("没有记录这块硬盘对应的盘符"), $"实际: {vm.SmartDiskHeatmapStatusText}");
    }

    // ============== Task 5:SmartHeatmapColorConverter(HasData/空值保护) ==============

    [TestMethod]
    public void SmartHeatmapColorConverter_HasDataFalse_ReturnsSurfaceNotLerp()
    {
        var conv = new SmartHeatmapColorConverter();
        // 无 Application 时主题资源缺失走 fallback:SurfaceBrush → WhiteSmoke
        var result = (System.Windows.Media.SolidColorBrush)conv.Convert(new object[] { 0.5, false }, typeof(Brush), null!, null!)!;
        Assert.AreEqual(Brushes.WhiteSmoke.Color, result.Color, "HasData=false 返回空态色,不进 lerp");

        // 空值保护:HasData 缺失/null 同样不上色
        var nullHasData = (System.Windows.Media.SolidColorBrush)conv.Convert(new object[] { 0.5, null! }, typeof(Brush), null!, null!)!;
        Assert.AreEqual(Brushes.WhiteSmoke.Color, nullHasData.Color, "HasData 为 null → 空态色");
        var missing = (System.Windows.Media.SolidColorBrush)conv.Convert(Array.Empty<object>(), typeof(Brush), null!, null!)!;
        Assert.AreEqual(Brushes.WhiteSmoke.Color, missing.Color, "缺少绑定值 → 空态色,不抛异常");
    }

    [TestMethod]
    public void SmartHeatmapColorConverter_ZeroRatioHasDataTrue_ReturnsLowEnd()
    {
        var conv = new SmartHeatmapColorConverter();
        // fallback:SmartHeatmapLowBrush → White
        var zero = (System.Windows.Media.SolidColorBrush)conv.Convert(new object[] { 0.0, true }, typeof(Brush), null!, null!)!;
        Assert.AreEqual(Brushes.White.Color, zero.Color, "覆盖内零值 → 色阶低端(与空态色区分)");

        // Ratio 空值但 HasData=true:按 0 处理,不抛异常
        var nullRatio = (System.Windows.Media.SolidColorBrush)conv.Convert(new object[] { null!, true }, typeof(Brush), null!, null!)!;
        Assert.AreEqual(Brushes.White.Color, nullRatio.Color, "Ratio 为 null → 色阶低端");
    }

    [TestMethod]
    public void SmartHeatmapColorConverter_LerpRange()
    {
        var conv = new SmartHeatmapColorConverter();
        // fallback:低端 White(255,255,255) → 高端 Orange(255,165,0)
        var low = (System.Windows.Media.SolidColorBrush)conv.Convert(new object[] { 0.0, true }, typeof(Brush), null!, null!)!;
        var half = (System.Windows.Media.SolidColorBrush)conv.Convert(new object[] { 0.5, true }, typeof(Brush), null!, null!)!;
        var high = (System.Windows.Media.SolidColorBrush)conv.Convert(new object[] { 1.0, true }, typeof(Brush), null!, null!)!;
        Assert.AreEqual(Brushes.White.Color, low.Color);
        Assert.AreEqual(Brushes.Orange.Color, high.Color);
        Assert.AreEqual((byte)255, half.Color.R, "R = 255 + (255-255)*0.5");
        Assert.AreEqual((byte)210, half.Color.G, "G = 255 + (165-255)*0.5");
        Assert.AreEqual((byte)127, half.Color.B, "B = 255 + (0-255)*0.5");

        // 越界输入钳制(防御)
        var clamped = (System.Windows.Media.SolidColorBrush)conv.Convert(new object[] { 1.7, true }, typeof(Brush), null!, null!)!;
        Assert.AreEqual(Brushes.Orange.Color, clamped.Color);
    }

    // ============== Task 4:主题资源成对存在(Light/Dark 无缺失) ==============

    [TestMethod]
    public void SmartPhase2_BrushAndStyleResources_ExistInBothThemes()
    {
        var light = File.ReadAllText(FindProjectFile("Light.xaml"));
        var dark = File.ReadAllText(FindProjectFile("Dark.xaml"));
        var shared = File.ReadAllText(FindProjectFile("SharedStyles.xaml"));

        foreach (var key in new[] { "SmartTrendSmartBrush", "SmartTrendOsBrush", "SmartWearBrush", "SmartHeatmapLowBrush", "SmartHeatmapHighBrush" })
        {
            Assert.IsTrue(light.Contains($"x:Key=\"{key}\""), $"Light.xaml 缺少 SMART Brush: {key}");
            Assert.IsTrue(dark.Contains($"x:Key=\"{key}\""), $"Dark.xaml 缺少 SMART Brush: {key}");
        }
        // Task 5:天×盘热力图图例渐变端点 Color(Light/Dark 成对)
        foreach (var key in new[] { "SmartHeatmapLowColor", "SmartHeatmapHighColor" })
        {
            Assert.IsTrue(light.Contains($"x:Key=\"{key}\""), $"Light.xaml 缺少 SMART 图例 Color: {key}");
            Assert.IsTrue(dark.Contains($"x:Key=\"{key}\""), $"Dark.xaml 缺少 SMART 图例 Color: {key}");
        }
        foreach (var key in new[] { "SmartSectionTitleStyle", "SmartLegendTextStyle", "SmartDegradedTextStyle" })
        {
            Assert.IsTrue(shared.Contains($"x:Key=\"{key}\""), $"SharedStyles.xaml 缺少 SMART 样式: {key}");
        }
    }

    private static string FindProjectFile(string fileName)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir, "src", "DiskIoStats", "Themes", fileName);
            if (File.Exists(candidate)) return candidate;
            candidate = Path.Combine(dir, "src", "DiskIoStats", "Views", fileName);
            if (File.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir);
        }
        throw new FileNotFoundException($"Cannot find {fileName}");
    }
}
