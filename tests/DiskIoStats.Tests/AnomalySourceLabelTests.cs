using System.Text.Json;
using DiskIoStats.Anomaly;
using DiskIoStats.Helpers;
using DiskIoStats.History;
using DiskIoStats.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DiskIoStats.Tests;

/// <summary>
/// 来源错配回归:ETW 文件请求是窗口字节(无 /s),进程量为速率;旧记录不得冒认当前来源。
/// </summary>
[TestClass]
public sealed class AnomalySourceLabelTests
{
    [TestMethod]
    public void FileRequestSuspect_UsesWindowBytesWithoutPerSecond()
    {
        var suspect = new AnomalySuspect(
            "chrome", "42", @"C:\chrome.exe", "旧文本", "旧文本",
            40L * 1024 * 1024, 2L * 1024 * 1024)
        {
            Source = AnomalySuspectSource.FileRequest
        };
        var ev = new AnomalyEvent
        {
            DiskId = "C:",
            Type = AnomalyType.Burst,
            Direction = AnomalyDirection.Write,
            RuleSummary = "写入突发",
            SuspectedProcesses = new List<AnomalySuspect> { suspect }
        };

        var item = new AnomalyEventItemViewModel(ev);
        var display = item.SuspectedProcesses.Single();

        StringAssert.Contains(display.ReadWriteText, "文件请求 40.00 MB");
        Assert.IsFalse(display.ReadWriteText.Contains("/s"), "ETW 请求字节不得显示为速率");
        StringAssert.Contains(display.ReadWriteText, "文件读写请求（ETW）");
        StringAssert.Contains(item.SuspectedProcessesToolTipText, "文件请求 40.00 MB");
    }

    [TestMethod]
    public void ProcessSuspect_KeepsRateAndLabelsProcessIo()
    {
        var suspect = new AnomalySuspect(
            "chrome", "42", @"C:\chrome.exe", "40.00 MB/s", "2.00 MB/s",
            40L * 1024 * 1024, 2L * 1024 * 1024)
        {
            Source = AnomalySuspectSource.ProcessIo
        };
        var item = new AnomalyEventItemViewModel(new AnomalyEvent
        {
            DiskId = "应用",
            Type = AnomalyType.ApplicationLimit,
            Direction = AnomalyDirection.Write,
            RuleSummary = "应用写入超过自定义上限",
            SuspectedProcesses = new List<AnomalySuspect> { suspect }
        });

        StringAssert.Contains(item.SuspectedProcesses.Single().ReadWriteText, "进程 I/O");
        StringAssert.Contains(item.SuspectedProcesses.Single().ReadWriteText, "40.00 MB/s");
    }

    [TestMethod]
    public void UnknownSourceSuspect_ShowsHistoryUnrecorded_NotCurrentEtwClaim()
    {
        var suspect = new AnomalySuspect(
            "legacy", "7", null, "40.00 MB/s", "2.00 MB/s",
            40L * 1024 * 1024, 2L * 1024 * 1024);
        var item = new AnomalyEventItemViewModel(new AnomalyEvent
        {
            DiskId = "C:",
            Type = AnomalyType.SustainedHigh,
            RuleSummary = "持续偏高",
            SuspectedProcesses = new List<AnomalySuspect> { suspect }
        });

        Assert.AreEqual("历史来源未记录", item.SuspectedProcesses.Single().ReadWriteText);
        Assert.IsFalse(item.SuspectedProcesses.Single().ReadWriteText.Contains("ETW"));
    }

    [TestMethod]
    public void PeakSourceText_DiskEventIsLogicalVolume_AppEventIsProcessIo()
    {
        var disk = new AnomalyEventItemViewModel(new AnomalyEvent
        {
            DiskId = "D:",
            Type = AnomalyType.Burst,
            RuleSummary = "读取突发",
            PeakBytesPerSec = 1024
        });
        var app = new AnomalyEventItemViewModel(new AnomalyEvent
        {
            DiskId = "应用",
            Type = AnomalyType.ApplicationLimit,
            RuleSummary = "应用读取超过自定义上限",
            PeakBytesPerSec = 2048
        });

        Assert.AreEqual("逻辑卷", disk.PeakSourceText);
        StringAssert.Contains(disk.DetailText, "逻辑卷 峰值");
        Assert.AreEqual("进程 I/O", app.PeakSourceText);
        StringAssert.Contains(app.DetailText, "进程 I/O 峰值");
    }

    [TestMethod]
    public void AnomalySuspect_JsonRoundTrip_DoesNotChangeSerializedContract()
    {
        var suspect = new AnomalySuspect(
            "chrome", "42", @"C:\chrome.exe", "1.00 MB/s", "2.00 MB/s", 1024, 2048)
        {
            Source = AnomalySuspectSource.FileRequest
        };

        var json = JsonSerializer.Serialize(suspect);
        var restored = JsonSerializer.Deserialize<AnomalySuspect>(json)!;

        Assert.IsFalse(json.Contains("Source"), "来源不写入历史 JSON,旧程序读取字段不变");
        Assert.IsFalse(json.Contains("DisplayText"));
        Assert.AreEqual(AnomalySuspectSource.Unknown, restored.Source);
        Assert.AreEqual("历史来源未记录", restored.ReadDisplayText);
    }

    [TestMethod]
    public void ListAppDiskTargetVolumes_UsesHalfOpenRange_AndExcludesUnknown()
    {
        var dir = Directory.CreateTempSubdirectory("DiskIoStats-source-label-");
        try
        {
            using var store = new HistoryStore(dir.FullName);
            var from = new DateTime(2026, 11, 21, 12, 0, 0);
            store.UpsertAppDiskMinuteStats(new[]
            {
                new AppDiskMinuteStat { SessionId = 1, AppName = "chrome", DiskId = "C:", MinuteStart = from },
                new AppDiskMinuteStat { SessionId = 1, AppName = "chrome", DiskId = "D:", MinuteStart = from },
                new AppDiskMinuteStat { SessionId = 1, AppName = "chrome", DiskId = "<unknown>", MinuteStart = from },
                new AppDiskMinuteStat { SessionId = 1, AppName = "chrome", DiskId = "E:", MinuteStart = from.AddMinutes(1) }
            });

            var disks = store.ListAppDiskTargetVolumes(from, from.AddMinutes(1));

            CollectionAssert.AreEqual(new[] { "C:", "D:" }, disks.ToArray(),
                "结束分钟按半开区间排除,且不提供 <unknown> 卷");
        }
        finally
        {
            try { Directory.Delete(dir.FullName, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void TrayTopWriterText_LabelsProcessIo()
    {
        var text = TrayTopWriterText.Format(false, "chrome", 12 * 1024 * 1024);
        StringAssert.Contains(text, "进程 I/O");
        StringAssert.Contains(text, "chrome");
    }
}
