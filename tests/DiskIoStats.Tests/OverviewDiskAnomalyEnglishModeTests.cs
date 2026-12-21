using System.Text.RegularExpressions;
using DiskIoStats.Anomaly;
using DiskIoStats.Collector;
using DiskIoStats.History;
using DiskIoStats.Localization;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

/// <summary>
/// i18n(Task 5A)英文模式回归:概览 / 磁盘 / 异常事件页面及其 ViewModel 在 en-US 下
/// 使用统一术语表文案、零 CJK 泄漏,同时 ASCII 逻辑键与持久化字面值保持不变。
/// 注意:多个展示属性在字段初始化器里按"构造时的语言"取值,
/// 因此必须先 SetLanguageForTesting 再构造对象,并在 finally 中 ResetForTesting,避免污染其他测试。
/// </summary>
internal static class EnglishTextAssert
{
    private static readonly Regex CjkRegex = new("[\u4e00-\u9fff]", RegexOptions.Compiled);

    internal static void NoCjk(string? text, string because)
    {
        Assert.IsNotNull(text, because);
        Assert.IsFalse(CjkRegex.IsMatch(text!), $"{because}:{text}");
    }

    internal static void Option(
        IEnumerable<LocalizedOption> options, string expectedKey, string expectedLabel)
    {
        var option = options.SingleOrDefault(o => o.Key == expectedKey);
        Assert.IsNotNull(option, $"应包含 Key={expectedKey}");
        Assert.AreEqual(expectedLabel, option!.Label, $"Key={expectedKey} 的英文 Label");
        NoCjk(option.Label, $"Key={expectedKey} 的英文 Label");
    }
}

/// <summary>磁盘卡片(逻辑卷)在 en-US 下的状态与设备计数校验文案。</summary>
[TestClass]
public sealed class DiskStatusEnglishModeTests
{
    [TestMethod]
    public void DiskViewModel_English_StatusTextsFollowGlossary()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            var disk = new DiskViewModel("C:");
            Assert.AreEqual("Normal", disk.StatusText);
            Assert.AreEqual("System disk", disk.DiskDisplayName);
            Assert.AreEqual("Local disk", disk.DiskTypeText);
            Assert.AreEqual("C: System disk", disk.DiskTitleText);
            Assert.AreEqual("Not triggered", disk.StatusThresholdText);
            Assert.AreEqual("Peak write (60s)", disk.StatusPeakLabelText);
            Assert.AreEqual("Since Start", disk.StatsRangeTitle);

            disk.SelectedStatsRangeIndex = 1;
            Assert.AreEqual("Last 1h", disk.StatsRangeTitle);
            disk.SelectedStatsRangeIndex = 2;
            Assert.AreEqual("Today", disk.StatsRangeTitle);

            var data = new DiskViewModel("D:");
            Assert.AreEqual("Data disk", data.DiskDisplayName);

            disk.ApplyAlertStatus(L.Get("Common.Write"), 900, 500);
            Assert.AreEqual("Read/Write High", disk.StatusText);
            Assert.AreEqual("Write 500 B/s", disk.StatusThresholdText);
            Assert.AreEqual("Current duration", disk.StatusDurationText);
            Assert.AreEqual("Peak Write", disk.StatusPeakLabelText);
            Assert.IsTrue(disk.IsStatusAlert, "状态语义仍由 StatusKind 决定,不反查文案");

            disk.ResetStatusInfo();
            Assert.AreEqual("Normal", disk.StatusText);
            Assert.IsTrue(disk.IsStatusNormal);

            foreach (var text in new[]
                     {
                         disk.StatusText, disk.StatusThresholdText, disk.StatusDurationText,
                         disk.StatusPeakLabelText, disk.DiskDisplayName, disk.DiskTypeText,
                         disk.StatsRangeTitle, data.DiskDisplayName
                     })
            {
                EnglishTextAssert.NoCjk(text, "磁盘卡片文案");
            }
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void DiskViewModel_English_VerificationTextsFollowGlossary()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            var baseText = DiskViewModel.VerificationToolTipBase;
            EnglishTextAssert.NoCjk(baseText, "对账口径说明");
            StringAssert.Contains(baseText, "Logical Volume I/O");
            StringAssert.Contains(baseText, "Read-only SMART Corroboration");

            Assert.AreEqual("Verified against device read/write counters",
                DiskViewModel.DescribeVerification(ReconcileState.WithinTolerance, 1.0, 1.0));
            Assert.AreEqual("Verified against device read counters",
                DiskViewModel.DescribeVerification(ReconcileState.WithinTolerance, 1.0, null));
            Assert.AreEqual("Verified against device write counters",
                DiskViewModel.DescribeVerification(ReconcileState.WithinTolerance, null, 1.0));
            Assert.AreEqual("Over-reports by 50% vs device counters",
                DiskViewModel.DescribeVerification(ReconcileState.OsOverReports, 1.5, null));
            Assert.AreEqual("Under-reports by 50% vs device counters",
                DiskViewModel.DescribeVerification(ReconcileState.OsUnderReports, 0.5, null));
            Assert.AreEqual("OS reports read/write, but device cumulative counters did not increase",
                DiskViewModel.DescribeVerification(ReconcileState.OsOverReports, double.PositiveInfinity, null));
            Assert.AreEqual("Unit Calibration Pending",
                DiskViewModel.DescribeVerification(ReconcileState.NeedsUnitCalibration, null, null));
            Assert.AreEqual("No Cumulative Counters",
                DiskViewModel.DescribeVerification(ReconcileState.NoDeviceCounter, null, null));
            Assert.AreEqual(string.Empty,
                DiskViewModel.DescribeVerification(ReconcileState.NotCollected, null, null),
                "说不清的窗口不占位");

            var from = new DateTime(2026, 12, 20, 10, 0, 0);
            var to = new DateTime(2026, 12, 20, 11, 30, 0);
            var info = DiskViewModel.DescribeVerificationInfo(ReconcileState.WithinTolerance, from, to);
            StringAssert.Contains(info, "Conclusion window: 12-20 10:00 → 12-20 11:30");
            EnglishTextAssert.NoCjk(info, "对账 ToolTip");

            var undecidable = DiskViewModel.DescribeVerificationInfo(ReconcileState.NotCollected, from, to);
            StringAssert.EndsWith(undecidable, "(not decidable for this window)");
            EnglishTextAssert.NoCjk(undecidable, "不可判定窗口 ToolTip");
        }
        finally
        {
            L.ResetForTesting();
        }
    }
}

/// <summary>物理盘卡片在 en-US 下的状态、速度行与卷事件按钮文案。</summary>
[TestClass]
public sealed class PhysicalDiskEnglishModeTests
{
    private static PhysicalDiskViewModel Create(uint number, params string[] volumes)
        => new(new PhysicalDiskDevice($"key-{number}", $"disk-{number}", number, volumes));

    [TestMethod]
    public void PhysicalDiskViewModel_English_InitialAndUpdatedTextsFollowGlossary()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            var disk = Create(3);
            Assert.AreEqual("Awaiting sample", disk.StatusText);
            Assert.AreEqual("Missing", disk.ReadSpeedText);
            Assert.AreEqual("Missing", disk.WriteSpeedText);
            Assert.AreEqual("Missing", disk.TotalSpeedText);
            Assert.AreEqual("Unknown model", disk.ModelText);
            Assert.AreEqual("No drive letter", disk.VolumeText);
            Assert.AreEqual("Physical Disk 3", disk.DriveTitleText);
            Assert.AreEqual("No volume mapping", disk.VolumeEventButtonText);
            Assert.AreEqual("Not triggered", disk.StatusThresholdText);
            Assert.AreEqual("Peak Write", disk.StatusPeakLabelText);

            disk.UpdateSpeed(100, 200);
            Assert.AreEqual("Normal", disk.StatusText);
            Assert.AreEqual("100 B/s", disk.ReadSpeedText);
            Assert.AreEqual("200 B/s", disk.WriteSpeedText);
            Assert.AreEqual("Read 100 B/s", disk.ReadSpeedLineText);
            Assert.AreEqual("Write 200 B/s", disk.WriteSpeedLineText);
            Assert.AreEqual("Today 0 B", disk.TodayTotalLineText);

            disk.SinceStartWriteText = "1.00 MB";
            disk.LastHourReadText = "2.00 MB";
            Assert.AreEqual("Write 1.00 MB", disk.SinceStartWriteLineText);
            Assert.AreEqual("Read 2.00 MB", disk.LastHourReadLineText);
            Assert.AreEqual("Read 0 B", disk.SinceStartReadLineText);

            disk.MarkMissing("counter unavailable");
            Assert.AreEqual("Missing", disk.ReadSpeedText);
            Assert.AreEqual("counter unavailable", disk.StatusText, "缺测原因由采集层给出,原样透传");

            foreach (var text in new[]
                     {
                         disk.StatusText, disk.ReadSpeedText, disk.WriteSpeedText, disk.ModelText,
                         disk.VolumeText, disk.DriveTitleText, disk.VolumeEventButtonText,
                         disk.StatusThresholdText, disk.StatusPeakLabelText, disk.ReadSpeedLineText,
                         disk.WriteSpeedLineText, disk.TodayTotalLineText, disk.SinceStartWriteLineText,
                         disk.LastHourReadLineText, disk.SinceStartReadLineText
                     })
            {
                EnglishTextAssert.NoCjk(text, "物理盘卡片文案");
            }
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void PhysicalDiskViewModel_English_VolumeEventButtonFollowsVolumeCount()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            Assert.AreEqual("View volume events", Create(0, "C:").VolumeEventButtonText);
            Assert.AreEqual("Select volume events", Create(1, "C:", "D:").VolumeEventButtonText);
        }
        finally
        {
            L.ResetForTesting();
        }
    }
}

/// <summary>异常事件条目、疑似应用来源标签与处理记录在 en-US 下的文案。</summary>
[TestClass]
public sealed class AnomalyEnglishModeTests
{
    private static AnomalySuspect Suspect(AnomalySuspectSource source)
        => new("chrome", "42", @"C:\chrome.exe", "40.00 MB/s", "2.00 MB/s",
            40L * 1024 * 1024, 2L * 1024 * 1024)
        {
            Source = source
        };

    [TestMethod]
    public void AnomalyEventItem_English_SummaryAndSourceLabelsFollowGlossary()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            var startedAt = new DateTime(2026, 12, 21, 10, 0, 0);
            var disk = new AnomalyEventItemViewModel(new AnomalyEvent
            {
                DiskId = "C:",
                Type = AnomalyType.Burst,
                Direction = AnomalyDirection.Write,
                Severity = AnomalySeverity.Warning,
                Status = AnomalyStatus.Active,
                StartedAt = startedAt,
                PeakBytesPerSec = 1024,
                RuleSummary = "test-rule"
            });

            Assert.AreEqual("Write", disk.DirectionText);
            Assert.AreEqual("Warning", disk.SeverityText);
            Assert.AreEqual("Active", disk.StatusText);
            Assert.AreEqual("Logical Volume", disk.PeakSourceText);
            Assert.AreEqual("C:", disk.EventObjectText);
            Assert.AreEqual("None", disk.PrimarySuspectText);
            Assert.AreEqual("No related apps", disk.SuspectedProcessesToolTipText);
            Assert.AreEqual("In progress", disk.EndedAtText);
            Assert.AreEqual("No actions yet", disk.UserActionText);
            StringAssert.Contains(disk.DetailText, "Logical Volume peak");

            var app = new AnomalyEventItemViewModel(new AnomalyEvent
            {
                DiskId = AnomalyConstants.ApplicationDiskId,
                Type = AnomalyType.ApplicationLimit,
                Direction = AnomalyDirection.Read,
                Severity = AnomalySeverity.Critical,
                StartedAt = startedAt,
                PeakBytesPerSec = 2048,
                RuleSummary = "test-rule",
                SuspectedProcesses = new List<AnomalySuspect> { Suspect(AnomalySuspectSource.ProcessIo) }
            });

            Assert.AreEqual("Read", app.DirectionText);
            Assert.AreEqual("Critical", app.SeverityText);
            Assert.AreEqual("Process I/O", app.PeakSourceText);
            Assert.AreEqual("chrome", app.EventObjectText);
            var suspect = app.SuspectedProcesses.Single();
            StringAssert.StartsWith(suspect.ReadWriteText, "Process I/O · ");

            foreach (var text in new[]
                     {
                         disk.DirectionText, disk.SeverityText, disk.StatusText, disk.PeakSourceText,
                         disk.PrimarySuspectText, disk.SuspectedProcessesToolTipText, disk.EndedAtText,
                         disk.UserActionText, disk.DetailText, app.PeakSourceText, app.DetailText,
                         suspect.ReadWriteText
                     })
            {
                EnglishTextAssert.NoCjk(text, "异常事件条目文案");
            }
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void AnomalySuspect_English_SourceLabelsFollowGlossary()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            var process = Suspect(AnomalySuspectSource.ProcessIo);
            Assert.AreEqual("Process I/O", process.SourceLabel);
            Assert.AreEqual("Read 40.00 MB/s", process.ReadLineText);
            Assert.AreEqual("Write 2.00 MB/s", process.WriteLineText);

            var fileRequest = Suspect(AnomalySuspectSource.FileRequest);
            Assert.AreEqual("File Requests (ETW)", fileRequest.SourceLabel);
            StringAssert.StartsWith(fileRequest.ReadDisplayText, "File requests ");
            Assert.IsFalse(fileRequest.ReadDisplayText.Contains("/s"),
                "ETW 文件请求是窗口字节,不得显示为速率");

            var unknown = new AnomalySuspect(
                "legacy", "7", null, "40.00 MB/s", "2.00 MB/s", 40L * 1024 * 1024, 2L * 1024 * 1024);
            Assert.AreEqual("Source not recorded in history", unknown.SourceLabel);
            Assert.AreEqual("Source not recorded in history", unknown.ReadDisplayText);

            foreach (var text in new[]
                     {
                         process.SourceLabel, process.ReadLineText, process.WriteLineText,
                         fileRequest.SourceLabel, fileRequest.ReadDisplayText, fileRequest.WriteDisplayText,
                         unknown.SourceLabel, unknown.ReadDisplayText
                     })
            {
                EnglishTextAssert.NoCjk(text, "疑似应用来源文案");
            }
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void AnomalyUserActions_English_MapPersistedValuesWithoutChangingThem()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            Assert.AreEqual("Acknowledge", AnomalyUserActions.ToDisplayText(AnomalyUserActions.Acknowledge));
            Assert.AreEqual("Ignore Once", AnomalyUserActions.ToDisplayText(AnomalyUserActions.IgnoreOnce));
            Assert.AreEqual("Snooze 1h", AnomalyUserActions.ToDisplayText(AnomalyUserActions.SnoozeOneHour));
            Assert.AreEqual("Trust", AnomalyUserActions.ToDisplayText(AnomalyUserActions.TrustApplication));
            Assert.AreEqual("legacy-action", AnomalyUserActions.ToDisplayText("legacy-action"),
                "未知动作值原样返回,旧数据仍可读");

            Assert.AreEqual("确认", AnomalyUserActions.Acknowledge, "持久化字面值不得本地化");
            Assert.AreEqual("本次忽略", AnomalyUserActions.IgnoreOnce);
            Assert.AreEqual("暂停 1 小时", AnomalyUserActions.SnoozeOneHour);
            Assert.AreEqual("永久信任疑似应用", AnomalyUserActions.TrustApplication);
            Assert.AreEqual("应用", AnomalyConstants.ApplicationDiskId, "SQLite 存量 DiskId 不得改写");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void AnomalyEventItem_English_DurationAndUserActionLines()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            var startedAt = new DateTime(2026, 12, 21, 10, 0, 0);
            var hours = new AnomalyEventItemViewModel(new AnomalyEvent
            {
                DiskId = "C:",
                Type = AnomalyType.Burst,
                Direction = AnomalyDirection.Write,
                StartedAt = startedAt,
                EndedAt = startedAt.AddHours(1).AddMinutes(5),
                RuleSummary = "test-rule",
                UserAction = AnomalyUserActions.Acknowledge,
                UserActionAt = startedAt.AddMinutes(1)
            });

            Assert.AreEqual("1h 5m", hours.DurationText);
            Assert.AreEqual("12-21 10:01:00  Acknowledge", hours.UserActionText);
            Assert.AreEqual("12-21 11:05:00", hours.EndedAtText);

            var minutes = new AnomalyEventItemViewModel(new AnomalyEvent
            {
                DiskId = "C:",
                Type = AnomalyType.Burst,
                Direction = AnomalyDirection.Write,
                StartedAt = startedAt,
                EndedAt = startedAt.AddMinutes(5).AddSeconds(3),
                RuleSummary = "test-rule"
            });
            Assert.AreEqual("5m 3s", minutes.DurationText);

            var seconds = new AnomalyEventItemViewModel(new AnomalyEvent
            {
                DiskId = "C:",
                Type = AnomalyType.Burst,
                Direction = AnomalyDirection.Write,
                StartedAt = startedAt,
                EndedAt = startedAt.AddSeconds(42),
                RuleSummary = "test-rule"
            });
            Assert.AreEqual("42s", seconds.DurationText);

            foreach (var text in new[] { hours.DurationText, hours.UserActionText, minutes.DurationText, seconds.DurationText })
            {
                EnglishTextAssert.NoCjk(text, "持续时间与处理记录");
            }
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void AnomalyDetector_English_BuildsEnglishRuleSummaries()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            var now = new DateTime(2026, 7, 4, 12, 0, 0);

            var burstSettings = new AnomalyRuleSettings
            {
                BurstWriteBytes = 100,
                BurstReadBytes = long.MaxValue,
                BurstWindowMinutes = 10,
                SustainedHighWriteBytesPerSec = long.MaxValue,
                SustainedHighReadBytesPerSec = long.MaxValue,
                LowSustainedWriteBytesPerSec = long.MaxValue,
                LowSustainedReadBytesPerSec = long.MaxValue
            };
            var burstDetector = new AnomalyDetector(burstSettings);
            var burstEvents = new List<AnomalyEvent>();
            var burstSuppressions = new List<SuppressionRule>();

            burstDetector.Update(new[] { new DiskSample("C:", 0, 60, now) }, Array.Empty<AnomalySuspect>(), burstEvents, burstSuppressions, 1);
            burstDetector.Update(new[] { new DiskSample("C:", 0, 60, now.AddSeconds(1)) }, Array.Empty<AnomalySuspect>(), burstEvents, burstSuppressions, 1);

            Assert.AreEqual(1, burstEvents.Count);
            Assert.AreEqual("Short burst of write activity", burstEvents[0].RuleSummary);

            var customSettings = QuietDiskRules();
            customSettings.ApplicationRules.Add(new ApplicationAnomalyRuleSettings
            {
                ProcessName = "backup",
                ExecutablePath = @"C:\Tools\backup.exe",
                WriteBytesPerSecLimit = long.MaxValue,
                ReadBytesPerSecLimit = long.MaxValue,
                LastHourWriteBytesLimit = 100,
                LastHourReadBytesLimit = long.MaxValue
            });
            var customDetector = new AnomalyDetector(customSettings);
            var customEvents = new List<AnomalyEvent>();
            customDetector.Update(
                new[] { new DiskSample("C:", 0, 0, now) },
                new[]
                {
                    new AnomalySuspect("backup", "42", @"C:\Tools\backup.exe", "0 B/s", "1 MB/s",
                        0, 1024 * 1024, LastHourWriteBytes: 200, Timestamp: now)
                },
                customEvents,
                new List<SuppressionRule>(),
                60);

            Assert.AreEqual(1, customEvents.Count);
            Assert.AreEqual("backup write activity exceeds the custom limit", customEvents[0].RuleSummary);

            var defaultSettings = QuietDiskRules();
            var defaultDetector = new AnomalyDetector(defaultSettings);
            var defaultEvents = new List<AnomalyEvent>();
            defaultDetector.Update(
                new[] { new DiskSample("C:", 0, 0, now) },
                new[]
                {
                    new AnomalySuspect("backup", "42", @"C:\Tools\backup.exe", "0 B/s", "1 MB/s",
                        0, 1024 * 1024,
                        LastHourWriteBytes: defaultSettings.DefaultApplicationLastHourWriteBytesLimit + 1,
                        Timestamp: now)
                },
                defaultEvents,
                new List<SuppressionRule>(),
                60);

            Assert.AreEqual(1, defaultEvents.Count);
            Assert.AreEqual("App write activity exceeds the default limit", defaultEvents[0].RuleSummary);

            foreach (var text in new[] { burstEvents[0].RuleSummary, customEvents[0].RuleSummary, defaultEvents[0].RuleSummary })
            {
                EnglishTextAssert.NoCjk(text, "规则摘要");
            }
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    private static AnomalyRuleSettings QuietDiskRules() => new()
    {
        BurstWriteBytes = long.MaxValue,
        BurstReadBytes = long.MaxValue,
        SustainedHighWriteBytesPerSec = long.MaxValue,
        SustainedHighReadBytesPerSec = long.MaxValue,
        LowSustainedWriteBytesPerSec = long.MaxValue,
        LowSustainedReadBytesPerSec = long.MaxValue
    };
}

/// <summary>概览/异常页在 en-US 下的筛选项 Label、视图/排序选项与状态条文本。</summary>
[TestClass]
public sealed class MainViewModelEnglishModeTests
{
    private static MainViewModel CreateViewModel()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return new MainViewModel(historyBaseDirectory: directory);
    }

    [TestMethod]
    public void FilterOptions_English_LabelsFollowGlossaryAndKeysStayAscii()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);
            using var vm = CreateViewModel();

            EnglishTextAssert.Option(vm.AnomalyDirectionFilterOptions, AnomalyDirectionFilterKeys.All, "All");
            EnglishTextAssert.Option(vm.AnomalyDirectionFilterOptions, AnomalyDirectionFilterKeys.Write, "Write");
            EnglishTextAssert.Option(vm.AnomalyDirectionFilterOptions, AnomalyDirectionFilterKeys.Read, "Read");
            EnglishTextAssert.Option(vm.AnomalyStatusFilterOptions, AnomalyStatusFilterKeys.Active, "Active");
            EnglishTextAssert.Option(vm.AnomalyStatusFilterOptions, AnomalyStatusFilterKeys.Recovered, "Recovered");
            EnglishTextAssert.Option(vm.AnomalyStatusFilterOptions, AnomalyStatusFilterKeys.Acknowledged, "Acknowledged");
            EnglishTextAssert.Option(vm.AnomalyStatusFilterOptions, AnomalyStatusFilterKeys.Ignored, "Ignored");
            EnglishTextAssert.Option(vm.AnomalyTypeFilterOptions, AnomalySeverityFilterKeys.Critical, "Critical");
            EnglishTextAssert.Option(vm.AnomalyTypeFilterOptions, AnomalySeverityFilterKeys.Warning, "Warning");
            EnglishTextAssert.Option(vm.AnomalyTypeFilterOptions, AnomalySeverityFilterKeys.Info, "Info");
            EnglishTextAssert.Option(vm.AnomalyObjectFilterOptions, AnomalyObjectFilterKeys.Disk, "Disk events");
            EnglishTextAssert.Option(vm.AnomalyObjectFilterOptions, AnomalyObjectFilterKeys.Application, "App events");
            EnglishTextAssert.Option(vm.AnomalyTimeFilterOptions, AnomalyTimeFilterKeys.Today, "Today");
            EnglishTextAssert.Option(vm.AnomalyTimeFilterOptions, AnomalyTimeFilterKeys.Last24Hours, "Last 24 hours");
            EnglishTextAssert.Option(vm.AnomalyTimeFilterOptions, AnomalyTimeFilterKeys.Last7Days, "Last 7 days");
            EnglishTextAssert.Option(vm.AnomalyDiskFilterOptions, AnomalyDiskFilterKeys.All, "All");

            foreach (var option in vm.AnomalyDirectionFilterOptions
                         .Concat(vm.AnomalyStatusFilterOptions)
                         .Concat(vm.AnomalyTypeFilterOptions)
                         .Concat(vm.AnomalyObjectFilterOptions)
                         .Concat(vm.AnomalyTimeFilterOptions)
                         .Concat(vm.AnomalyDiskFilterOptions))
            {
                Assert.IsTrue(option.Key.All(char.IsAscii), $"筛选 Key 必须是 ASCII: {option.Key}");
                EnglishTextAssert.NoCjk(option.Label, $"筛选 Label({option.Key})");
            }
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void StatusBarTexts_English_FollowGlossaryAndUsePlurals()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);
            using var vm = CreateViewModel();

            Assert.AreEqual("Detecting disk activity…", vm.GlobalStatusSummaryText);
            EnglishTextAssert.NoCjk(vm.GlobalStatusSummaryText, "顶部状态摘要");

            StringAssert.StartsWith(vm.AnomalyPageStatusBarText, "Monitoring normal · 0 disks · running ");
            EnglishTextAssert.NoCjk(vm.AnomalyPageStatusBarText, "异常页状态栏");

            vm.Disks.Add(new DiskViewModel("C:"));
            StringAssert.StartsWith(vm.AnomalyPageStatusBarText, "Monitoring normal · 1 disk · running ");

            vm.Disks.Add(new DiskViewModel("D:"));
            StringAssert.StartsWith(vm.AnomalyPageStatusBarText, "Monitoring normal · 2 disks · running ");

            Assert.AreEqual("No anomalies, system is stable", vm.OverviewAnomalyEmptyBodyText);
            EnglishTextAssert.NoCjk(vm.OverviewAnomalyEmptyBodyText, "概览异常空状态");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void OverviewViewAndSortModes_English_LabelsFollowGlossaryAndKeysStayAscii()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            EnglishTextAssert.Option(OverviewDiskViewModes.Options, OverviewDiskViewModes.Cards, "Card view");
            EnglishTextAssert.Option(OverviewDiskViewModes.Options, OverviewDiskViewModes.Compact, "Compact view");
            EnglishTextAssert.Option(OverviewDiskSortModes.Options, OverviewDiskSortModes.Default, "Default order");
            EnglishTextAssert.Option(OverviewDiskSortModes.Options, OverviewDiskSortModes.WriteFirst, "Write first");
            EnglishTextAssert.Option(OverviewDiskSortModes.Options, OverviewDiskSortModes.WriteSpeed, "Write speed");
            EnglishTextAssert.Option(OverviewDiskSortModes.Options, OverviewDiskSortModes.ReadFirst, "Read first");
            EnglishTextAssert.Option(OverviewDiskSortModes.Options, OverviewDiskSortModes.ReadSpeed, "Read speed");
            EnglishTextAssert.Option(OverviewDiskSortModes.Options, OverviewDiskSortModes.TotalSpeed, "Total speed");

            foreach (var option in OverviewDiskViewModes.Options.Concat(OverviewDiskSortModes.Options))
            {
                Assert.IsTrue(option.Key.All(char.IsAscii), $"视图/排序 Key 必须是 ASCII: {option.Key}");
                EnglishTextAssert.NoCjk(option.Label, $"视图/排序 Label({option.Key})");
            }
        }
        finally
        {
            L.ResetForTesting();
        }
    }
}
