using System.IO;
using System.Text;
using System.Text.Json;
using DiskIoStats.Anomaly;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Export;
using DiskIoStats.Helpers;
using DiskIoStats.History;
using DiskIoStats.Models;
using DiskIoStats.Stats;
using DiskIoStats.Support;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class RoadmapFeatureTests
{
    [TestMethod]
    public void TrayTopWriterText_Paused_ShowsPausedMessage()
    {
        Assert.AreEqual("监控已暂停", TrayTopWriterText.Format(true, "chrome", 12_000_000));
    }

    [TestMethod]
    public void TrayTopWriterText_Idle_ShowsNoActiveWrite()
    {
        StringAssert.Contains(TrayTopWriterText.Format(false, null, 0), "暂无活跃写入");
    }

    [TestMethod]
    public void TrayTopWriterText_ActiveWriter_IncludesNameAndSpeed()
    {
        var text = TrayTopWriterText.Format(false, "chrome", 12 * 1024 * 1024);
        StringAssert.Contains(text, "chrome");
        StringAssert.Contains(text, "当前写入最高");
    }

    /// <summary>超长进程名时只截断中间的进程名,前缀与尾部速率必须完整保留。</summary>
    [TestMethod]
    public void TrayTopWriterText_LongProcessName_KeepsPrefixAndTailSpeed()
    {
        var longName = new string('a', 400);
        var speed = FormatHelper.FormatBytesPerSecond(123456789);
        var text = TrayTopWriterText.Format(false, longName, 123456789);

        Assert.IsTrue(text.Length <= TrayTopWriterText.MaxLength, $"长度 {text.Length} 不应超过 {TrayTopWriterText.MaxLength}");
        StringAssert.StartsWith(text, "当前写入最高（进程 I/O）：");
        StringAssert.EndsWith(text, $"（{speed}）");
        StringAssert.Contains(text, "…");
        Assert.IsFalse(text.Contains(longName), "超长进程名必须被中间截断");
    }

    /// <summary>MaxLength 放宽到 120,低于 NOTIFYICONDATAW.szTip 的 127 字符硬限制。</summary>
    [TestMethod]
    public void TrayTopWriterText_MaxLength_StaysBelowShellTooltipHardLimit()
    {
        Assert.AreEqual(120, TrayTopWriterText.MaxLength);
        Assert.IsTrue(TrayTopWriterText.MaxLength < 127);
    }

    /// <summary>刚好放得下时不截断,完整保留进程名。</summary>
    [TestMethod]
    public void TrayTopWriterText_ExactFit_DoesNotTruncate()
    {
        const string prefix = "当前写入最高（进程 I/O）：";
        var tail = $"（{FormatHelper.FormatBytesPerSecond(1)}）";
        var name = new string('b', TrayTopWriterText.MaxLength - prefix.Length - tail.Length);
        var text = TrayTopWriterText.Format(false, name, 1);

        Assert.AreEqual(TrayTopWriterText.MaxLength, text.Length);
        StringAssert.Contains(text, name);
        Assert.IsFalse(text.Contains("…"));
    }

    [TestMethod]
    public void RankingFocusMode_Unknown_FallsBackToSpeed()
    {
        Assert.AreEqual(RankingFocusMode.Speed, RankingFocusMode.Normalize(null));
        Assert.AreEqual(RankingFocusMode.Speed, RankingFocusMode.Normalize("Daily"));
        Assert.AreEqual(RankingFocusMode.SinceStart, RankingFocusMode.Normalize("sincestart"));
    }

    [TestMethod]
    public void RankingFocusMode_Headers_FollowMode()
    {
        Assert.AreEqual("总速度", RankingFocusMode.TotalHeader(RankingFocusMode.Speed));
        Assert.AreEqual("写入", RankingFocusMode.WriteHeader(RankingFocusMode.Speed));
        Assert.AreEqual("读取", RankingFocusMode.ReadHeader(RankingFocusMode.Speed));
        Assert.AreEqual("本次合计", RankingFocusMode.TotalHeader(RankingFocusMode.SinceStart));
        Assert.AreEqual("本次写", RankingFocusMode.WriteHeader(RankingFocusMode.SinceStart));
        Assert.AreEqual("本次读", RankingFocusMode.ReadHeader(RankingFocusMode.SinceStart));
        Assert.AreEqual("近1h合计", RankingFocusMode.TotalHeader(RankingFocusMode.LastHour));
        Assert.AreEqual("近1h写入", RankingFocusMode.WriteHeader(RankingFocusMode.LastHour));
        Assert.AreEqual("近1h读取", RankingFocusMode.ReadHeader(RankingFocusMode.LastHour));
    }

    [TestMethod]
    public void Sparkline_DisabledByDefault_DoesNotBuildPoints()
    {
        var vm = new ProcessItemViewModel("a", 1, "0 B/s", "0 B/s", "0 B/s");
        vm.Update(100, 100, "100 B/s", "100 B/s", "200 B/s",
            "0 B", "0 B", "0 B", "0 B", "0 B", "0 B",
            0, 0, 0, 0, 0, 0);
        Assert.AreEqual(0, vm.SparklinePoints.Count);
    }

    [TestMethod]
    public void Sparkline_UsesTotalScaleSoCombinedReadWriteDoesNotClip()
    {
        var vm = new ProcessItemViewModel("a", 1, "0 B/s", "0 B/s", "0 B/s");
        vm.SetSparklineEnabled(true);
        vm.Update(100, 100, "100 B/s", "100 B/s", "200 B/s",
            "0 B", "0 B", "0 B", "0 B", "0 B", "0 B",
            0, 0, 0, 0, 0, 0);
        Assert.IsTrue(vm.SparklinePoints.Count >= 2);
        foreach (var point in vm.SparklinePoints)
        {
            Assert.IsTrue(point.Y >= 0 && point.Y <= 18, $"sparkline Y={point.Y} out of 0..18");
        }
    }

    [TestMethod]
    public void Pause_RewritesTrayStatusTextToPaused()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            vm.Pause();
            Assert.AreEqual("监控已暂停", vm.TrayStatusText);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void PercentileUtil_P95_Interpolates()
    {
        var samples = Enumerable.Range(1, 100).Select(i => (long)i).ToList();
        Assert.AreEqual(95, PercentileUtil.P95(samples));
    }

    [TestMethod]
    public void TimeSlotBaseline_NotReady_ReturnsFixedThreshold()
    {
        var baseline = new TimeSlotBaseline();
        baseline.Replace(new[]
        {
            new TimeSlotSample("C:", new DateTime(2026, 8, 22, 3, 0, 0), AnomalyDirection.Write, 50)
        });
        Assert.IsFalse(baseline.IsReady);
        Assert.AreEqual(20, baseline.ResolveSustainedHighThreshold(20, "C:", AnomalyDirection.Write, new DateTime(2026, 8, 29, 3, 0, 0)));
    }

    [TestMethod]
    public void TimeSlotBaseline_Ready_UsesMaxOfFixedAndP95()
    {
        var baseline = new TimeSlotBaseline();
        var samples = new List<TimeSlotSample>();
        for (var day = 1; day <= 8; day++)
        {
            samples.Add(new TimeSlotSample("C:", new DateTime(2026, 8, day, 14, 0, 0), AnomalyDirection.Write, 100));
        }

        baseline.Replace(samples);
        Assert.IsTrue(baseline.IsReady);
        var at = new DateTime(2026, 8, 1, 14, 0, 0); // Saturday
        Assert.AreEqual(100, baseline.ResolveSustainedHighThreshold(20, "C:", AnomalyDirection.Write, at));
    }

    [TestMethod]
    public void TimeSlotBaseline_MergesSameSlotSamplesForP95()
    {
        var baseline = new TimeSlotBaseline();
        var samples = new List<TimeSlotSample>();
        for (var day = 1; day <= 8; day++)
        {
            samples.Add(new TimeSlotSample("C:", new DateTime(2026, 8, day, 14, 5, 0), AnomalyDirection.Write, 10));
            samples.Add(new TimeSlotSample("C:", new DateTime(2026, 8, day, 14, 6, 0), AnomalyDirection.Write, 1000));
        }

        baseline.Replace(samples);
        var at = new DateTime(2026, 8, 1, 14, 0, 0);
        Assert.IsTrue(baseline.TryGetP95("C:", AnomalyDirection.Write, at, out var p95));
        Assert.IsTrue(p95 >= 10);
        Assert.IsTrue(p95 <= 1000);
    }

    [TestMethod]
    public void AnomalyRateWindow_ComputesShareAndRebuildsIndependently()
    {
        var window = new AnomalyRateWindow(TimeSpan.FromHours(1));
        var t0 = new DateTime(2026, 8, 29, 12, 0, 0);
        window.Add(t0, true);
        window.Add(t0.AddMinutes(10), false);
        window.Add(t0.AddMinutes(20), true);
        Assert.AreEqual(2.0 / 3.0, window.Rate(t0.AddMinutes(30)), 0.001);
        window.Add(t0.AddHours(2), false);
        Assert.AreEqual(0, window.Rate(t0.AddHours(2)), 0.001);
    }

    [TestMethod]
    public void UpdateBalloonText_IncludesCurrentLatestAndFirstNoteLine()
    {
        var remote = new LatestManifest
        {
            Version = "1.2.0",
            Build = 12,
            Notes = "修复托盘提示\n第二行忽略",
            DownloadUrl = "https://github.com/example/repo/releases/latest"
        };
        var text = UpdateBalloonText.Format("1.1.0", remote);
        StringAssert.Contains(text, "当前 v1.1.0");
        StringAssert.Contains(text, "最新 v1.2.0");
        StringAssert.Contains(text, "修复托盘提示");
        Assert.IsFalse(text.Contains("第二行"));
    }

    [TestMethod]
    public void JsonHistoryExporter_WritesRangeAndEmptyCollections()
    {
        using var stream = new MemoryStream();
        JsonHistoryExporter.Write(
            stream,
            new DateTime(2026, 8, 1),
            new DateTime(2026, 8, 2),
            Array.Empty<DailySummary>(),
            Array.Empty<AnomalyEvent>());
        var json = Encoding.UTF8.GetString(stream.ToArray());
        StringAssert.Contains(json, "2026-08-01");
        StringAssert.Contains(json, "DailySummaries");
    }

    [TestMethod]
    public void ProtocolInfo_MissingCapabilities_DefaultsToZero_AndVersionStaysOne()
    {
        Assert.AreEqual(1, IpcProtocol.Version);
        var info = JsonSerializer.Deserialize<ProtocolInfo>("{\"ProtocolVersion\":1}");
        Assert.IsNotNull(info);
        Assert.AreEqual(0, info!.Capabilities);
    }

    [TestMethod]
    public void TimeSlotBaseline_ClampMinuteRetention_KeepsDefaultNinety()
    {
        Assert.AreEqual(90, TimeSlotBaseline.ClampMinuteRetentionDays(0));
        Assert.AreEqual(14, TimeSlotBaseline.ClampMinuteRetentionDays(7));
        Assert.AreEqual(365, TimeSlotBaseline.ClampMinuteRetentionDays(400));
    }

    [TestMethod]
    public void AnomalyDetector_CurrentSampleHigh_UsesSustainedHighSpeedNotActiveEvent()
    {
        var settings = new AnomalyRuleSettings
        {
            BurstWriteBytes = long.MaxValue,
            BurstReadBytes = long.MaxValue,
            SustainedHighWriteBytesPerSec = 100,
            SustainedHighReadBytesPerSec = long.MaxValue,
            SustainedHighMinutes = 5,
            LowSustainedWriteBytesPerSec = long.MaxValue,
            LowSustainedReadBytesPerSec = long.MaxValue
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var now = new DateTime(2026, 8, 29, 12, 0, 0);
        detector.Update(
            new[] { new DiskSample("C:", 0, 200, now) },
            Array.Empty<AnomalySuspect>(),
            events,
            new List<SuppressionRule>(),
            fallbackSampleIntervalSeconds: 1);
        Assert.IsTrue(detector.CurrentSampleHigh);
        Assert.AreEqual(0, events.Count, "单次超速不应立刻生成事件");
        detector.Update(
            new[] { new DiskSample("C:", 0, 10, now.AddSeconds(1)) },
            Array.Empty<AnomalySuspect>(),
            events,
            new List<SuppressionRule>(),
            fallbackSampleIntervalSeconds: 1);
        Assert.IsFalse(detector.CurrentSampleHigh);
    }
}
