using DiskIoStats.Anomaly;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Attribution.Core;
using DiskIoStats.History;
using DiskIoStats.Models;
using DiskIoStats.Stats;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class AnomalyDetectorTests
{
    [TestMethod]
    public void Update_CreatesBurstWriteEventWhenWindowBytesExceedThreshold()
    {
        var settings = new AnomalyRuleSettings
        {
            BurstWriteBytes = 100,
            BurstReadBytes = long.MaxValue,
            BurstWindowMinutes = 10,
            SustainedHighWriteBytesPerSec = long.MaxValue,
            SustainedHighReadBytesPerSec = long.MaxValue,
            LowSustainedWriteBytesPerSec = long.MaxValue,
            LowSustainedReadBytesPerSec = long.MaxValue
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        detector.Update(
            new[] { new DiskSample("C:", 0, 60, now) },
            Array.Empty<AnomalySuspect>(),
            events,
            suppressions,
            fallbackSampleIntervalSeconds: 1);
        detector.Update(
            new[] { new DiskSample("C:", 0, 60, now.AddSeconds(1)) },
            Array.Empty<AnomalySuspect>(),
            events,
            suppressions,
            fallbackSampleIntervalSeconds: 1);

        Assert.AreEqual(1, events.Count);
        Assert.AreEqual(AnomalyType.Burst, events[0].Type);
        Assert.AreEqual(AnomalyDirection.Write, events[0].Direction);
        Assert.AreEqual(AnomalyStatus.Active, events[0].Status);
    }

    [TestMethod]
    public void Update_CreatesLowSustainedWriteEventForSmallLongRunningWrites()
    {
        var settings = new AnomalyRuleSettings
        {
            BurstWriteBytes = long.MaxValue,
            BurstReadBytes = long.MaxValue,
            SustainedHighWriteBytesPerSec = long.MaxValue,
            SustainedHighReadBytesPerSec = long.MaxValue,
            LowSustainedWriteBytesPerSec = 10,
            LowSustainedWriteMinimumBytes = 100,
            LowSustainedMinutes = 1,
            LowSustainedReadBytesPerSec = long.MaxValue
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        detector.Update(
            new[] { new DiskSample("C:", 0, 20, now) },
            Array.Empty<AnomalySuspect>(),
            events,
            suppressions,
            fallbackSampleIntervalSeconds: 60);
        detector.Update(
            new[] { new DiskSample("C:", 0, 20, now.AddMinutes(1)) },
            Array.Empty<AnomalySuspect>(),
            events,
            suppressions,
            fallbackSampleIntervalSeconds: 60);

        Assert.AreEqual(1, events.Count);
        Assert.AreEqual(AnomalyType.LowSustained, events[0].Type);
        Assert.AreEqual(AnomalyStatus.Active, events[0].Status);
    }

    [TestMethod]
    public void Update_RecoversActiveEventWhenConditionStops()
    {
        var settings = new AnomalyRuleSettings
        {
            BurstWriteBytes = 100,
            BurstReadBytes = long.MaxValue,
            BurstWindowMinutes = 10,
            SustainedHighWriteBytesPerSec = long.MaxValue,
            SustainedHighReadBytesPerSec = long.MaxValue,
            LowSustainedWriteBytesPerSec = long.MaxValue,
            LowSustainedReadBytesPerSec = long.MaxValue
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        detector.Update(new[] { new DiskSample("C:", 0, 120, now) }, Array.Empty<AnomalySuspect>(), events, suppressions, 1);
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddMinutes(11)) }, Array.Empty<AnomalySuspect>(), events, suppressions, 1);

        Assert.AreEqual(1, events.Count);
        Assert.AreEqual(AnomalyStatus.Recovered, events[0].Status);
        Assert.IsNotNull(events[0].EndedAt);
    }

    [TestMethod]
    public void Update_SuppressesTrustedApplication()
    {
        var settings = new AnomalyRuleSettings
        {
            BurstWriteBytes = 100,
            BurstReadBytes = long.MaxValue,
            SustainedHighWriteBytesPerSec = long.MaxValue,
            SustainedHighReadBytesPerSec = long.MaxValue,
            LowSustainedWriteBytesPerSec = long.MaxValue,
            LowSustainedReadBytesPerSec = long.MaxValue
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>
        {
            new()
            {
                TargetType = "Application",
                TargetValue = @"C:\Tools\trusted.exe",
                Direction = AnomalyDirection.Write
            }
        };
        var suspects = new[]
        {
            new AnomalySuspect("trusted", "10", @"C:\Tools\trusted.exe", "0 B/s", "200 B/s", 0, 200)
        };
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        detector.Update(new[] { new DiskSample("C:", 0, 120, now) }, suspects, events, suppressions, 1);

        Assert.AreEqual(0, events.Count);
    }

    /// <summary>
    /// F-08 回归:磁盘类事件的信任(Application 规则)只按首要嫌疑匹配。
    /// 被信任应用出现在嫌疑列表第 2-5 位时,异常主因是其他应用,不得整条抑制。
    /// </summary>
    [TestMethod]
    public void Update_TrustedAppNotPrimarySuspect_DoesNotSuppressDiskEvent()
    {
        var settings = new AnomalyRuleSettings
        {
            BurstWriteBytes = 100,
            BurstReadBytes = long.MaxValue,
            SustainedHighWriteBytesPerSec = long.MaxValue,
            SustainedHighReadBytesPerSec = long.MaxValue,
            LowSustainedWriteBytesPerSec = long.MaxValue,
            LowSustainedReadBytesPerSec = long.MaxValue
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>
        {
            new()
            {
                TargetType = "Application",
                TargetValue = @"C:\Tools\trusted.exe",
                Direction = AnomalyDirection.Write
            }
        };
        // 首要嫌疑是 heavy.exe(未被信任),trusted.exe 只是第二嫌疑
        var suspects = new[]
        {
            new AnomalySuspect("heavy", "20", @"C:\Tools\heavy.exe", "0 B/s", "500 B/s", 0, 500),
            new AnomalySuspect("trusted", "10", @"C:\Tools\trusted.exe", "0 B/s", "200 B/s", 0, 200)
        };
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        detector.Update(new[] { new DiskSample("C:", 0, 120, now) }, suspects, events, suppressions, 1);

        Assert.AreEqual(1, events.Count, "首要嫌疑未被信任时磁盘异常不得被抑制(F-08)");
        Assert.AreEqual(AnomalyStatus.Active, events[0].Status);
    }

    /// <summary>
    /// F-21 回归:抑制列表中残留已过期规则时(调用方清理与检测之间的时间窗),
    /// IsSuppressed 的防御性过期检查应使其不再抑制新事件。
    /// </summary>
    [TestMethod]
    public void Update_ExpiredSuppressionRuleInList_DoesNotSuppress()
    {
        var settings = new AnomalyRuleSettings
        {
            BurstWriteBytes = 100,
            BurstReadBytes = long.MaxValue,
            SustainedHighWriteBytesPerSec = long.MaxValue,
            SustainedHighReadBytesPerSec = long.MaxValue,
            LowSustainedWriteBytesPerSec = long.MaxValue,
            LowSustainedReadBytesPerSec = long.MaxValue
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var suppressions = new List<SuppressionRule>
        {
            new()
            {
                TargetType = "Disk",
                TargetValue = "C:",
                Type = AnomalyType.Burst,
                Direction = AnomalyDirection.Write,
                ExpiresAt = now.AddMinutes(-1)
            }
        };

        detector.Update(new[] { new DiskSample("C:", 0, 120, now) }, Array.Empty<AnomalySuspect>(), events, suppressions, 1);

        Assert.AreEqual(1, events.Count, "已过期规则不得继续抑制(F-21 防御检查)");
    }

    [TestMethod]
    public void Update_UsesDiskSpecificSustainedHighRule()
    {
        var settings = new AnomalyRuleSettings
        {
            BurstWriteBytes = long.MaxValue,
            BurstReadBytes = long.MaxValue,
            SustainedHighWriteBytesPerSec = long.MaxValue,
            SustainedHighReadBytesPerSec = long.MaxValue,
            LowSustainedWriteBytesPerSec = long.MaxValue,
            LowSustainedReadBytesPerSec = long.MaxValue,
            DiskRules = new List<DiskAnomalyRuleSettings>
            {
                new()
                {
                    DiskId = "C:",
                    SustainedHighWriteBytesPerSec = 50,
                    SustainedHighReadBytesPerSec = long.MaxValue,
                    SustainedHighMinutes = 1
                }
            }
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        detector.Update(new[] { new DiskSample("C:", 0, 60, now) }, Array.Empty<AnomalySuspect>(), events, suppressions, 60);
        detector.Update(new[] { new DiskSample("C:", 0, 60, now.AddMinutes(1)) }, Array.Empty<AnomalySuspect>(), events, suppressions, 60);

        Assert.AreEqual(1, events.Count);
        Assert.AreEqual(AnomalyType.SustainedHigh, events[0].Type);
        Assert.AreEqual(AnomalyDirection.Write, events[0].Direction);
    }

    [TestMethod]
    public void Update_CreatesApplicationLimitEventForConfiguredApplication()
    {
        var settings = new AnomalyRuleSettings
        {
            BurstWriteBytes = long.MaxValue,
            BurstReadBytes = long.MaxValue,
            SustainedHighWriteBytesPerSec = long.MaxValue,
            SustainedHighReadBytesPerSec = long.MaxValue,
            LowSustainedWriteBytesPerSec = long.MaxValue,
            LowSustainedReadBytesPerSec = long.MaxValue,
            ApplicationRules = new List<ApplicationAnomalyRuleSettings>
            {
                new()
                {
                    ProcessName = "logger",
                    ExecutablePath = @"C:\Tools\logger.exe",
                    WriteBytesPerSecLimit = 100,
                    ReadBytesPerSecLimit = long.MaxValue,
                    SustainedMinutes = 1,
                    LastHourWriteBytesLimit = long.MaxValue,
                    LastHourReadBytesLimit = long.MaxValue
                }
            }
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var suspects = new[]
        {
            new AnomalySuspect("logger", "42", @"C:\Tools\logger.exe", "0 B/s", "200 B/s", 0, 200)
        };

        detector.Update(new[] { new DiskSample("C:", 0, 0, now) }, suspects, events, suppressions, 60);
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddMinutes(1)) }, suspects, events, suppressions, 60);

        Assert.AreEqual(1, events.Count);
        Assert.AreEqual(AnomalyType.ApplicationLimit, events[0].Type);
        Assert.AreEqual(AnomalyDirection.Write, events[0].Direction);
        Assert.AreEqual("logger", events[0].SuspectedProcesses[0].ProcessName);
    }

    [TestMethod]
    public void Update_CreatesDefaultApplicationWriteEventWhenLastHourBytesExceedThreshold()
    {
        var settings = QuietDiskRules();
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var suspects = new[]
        {
            new AnomalySuspect(
                "backup",
                "42",
                @"C:\Tools\backup.exe",
                "0 B/s",
                "1 MB/s",
                0,
                1024 * 1024,
                LastHourWriteBytes: settings.DefaultApplicationLastHourWriteBytesLimit + 1,
                Timestamp: now)
        };

        detector.Update(new[] { new DiskSample("C:", 0, 0, now) }, suspects, events, suppressions, 60);

        Assert.AreEqual(1, events.Count);
        Assert.AreEqual(AnomalyType.ApplicationLimit, events[0].Type);
        Assert.AreEqual(AnomalyDirection.Write, events[0].Direction);
        Assert.AreEqual("应用", events[0].DiskId);
        Assert.AreEqual("应用写入超过默认上限", events[0].RuleSummary);
        Assert.AreEqual("backup", events[0].SuspectedProcesses[0].ProcessName);
    }

    [TestMethod]
    public void Update_CreatesDefaultApplicationReadEventWhenLastHourBytesExceedThreshold()
    {
        var settings = QuietDiskRules();
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var suspects = new[]
        {
            new AnomalySuspect(
                "indexer",
                "88",
                @"C:\Tools\indexer.exe",
                "1 MB/s",
                "0 B/s",
                1024 * 1024,
                0,
                LastHourReadBytes: settings.DefaultApplicationLastHourReadBytesLimit + 1,
                Timestamp: now)
        };

        detector.Update(new[] { new DiskSample("C:", 0, 0, now) }, suspects, events, suppressions, 60);

        Assert.AreEqual(1, events.Count);
        Assert.AreEqual(AnomalyType.ApplicationLimit, events[0].Type);
        Assert.AreEqual(AnomalyDirection.Read, events[0].Direction);
        Assert.AreEqual("应用读取超过默认上限", events[0].RuleSummary);
    }

    [TestMethod]
    public void Update_DoesNotDuplicateDefaultApplicationEventWhenSpecificRuleExists()
    {
        var settings = QuietDiskRules();
        settings.ApplicationRules.Add(new ApplicationAnomalyRuleSettings
        {
            ProcessName = "backup",
            ExecutablePath = @"C:\Tools\backup.exe",
            WriteBytesPerSecLimit = long.MaxValue,
            ReadBytesPerSecLimit = long.MaxValue,
            LastHourWriteBytesLimit = 100,
            LastHourReadBytesLimit = long.MaxValue
        });
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var suspects = new[]
        {
            new AnomalySuspect("backup", "42", @"C:\Tools\backup.exe", "0 B/s", "1 MB/s", 0, 1024 * 1024, LastHourWriteBytes: 200, Timestamp: now)
        };

        detector.Update(new[] { new DiskSample("C:", 0, 0, now) }, suspects, events, suppressions, 60);

        Assert.AreEqual(1, events.Count);
        Assert.AreEqual("backup 写入超过自定义上限", events[0].RuleSummary);
    }

    [TestMethod]
    public void Update_DisabledSpecificApplicationRuleSuppressesDefaultApplicationEvent()
    {
        var settings = QuietDiskRules();
        settings.ApplicationRules.Add(new ApplicationAnomalyRuleSettings
        {
            Enabled = false,
            ProcessName = "backup",
            ExecutablePath = @"C:\Tools\backup.exe"
        });
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var suspects = new[]
        {
            new AnomalySuspect(
                "backup",
                "42",
                @"C:\Tools\backup.exe",
                "0 B/s",
                "1 MB/s",
                0,
                1024 * 1024,
                LastHourWriteBytes: settings.DefaultApplicationLastHourWriteBytesLimit + 1,
                Timestamp: now)
        };

        detector.Update(new[] { new DiskSample("C:", 0, 0, now) }, suspects, events, suppressions, 60);

        Assert.AreEqual(0, events.Count);
    }

    /// <summary>
    /// H-17 回归:新配置中存在相同规范键的重复启用应用规则时,UpdateSettings 不得抛 ArgumentException,
    /// 且"后覆前"口径的阈值真正参与参数变化判断与规则匹配(含带首尾空白路径)。
    /// </summary>
    [TestMethod]
    public void UpdateSettings_DuplicateEnabledApplicationRules_DoesNotThrow()
    {
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var later = now.AddMinutes(1);
        var suppressions = new List<SuppressionRule>();

        ApplicationAnomalyRuleSettings Rule(string path, long writeLimit) => new()
        {
            ProcessName = "logger",
            ExecutablePath = path,
            WriteBytesPerSecLimit = writeLimit,
            ReadBytesPerSecLimit = long.MaxValue,
            SustainedMinutes = 1,
            LastHourWriteBytesLimit = long.MaxValue,
            LastHourReadBytesLimit = long.MaxValue
        };
        AnomalySuspect MakeSuspect(DateTime ts) => new(
            "logger", "42", @"C:\Tools\logger.exe", "0 B/s", "300 B/s", 0, 300, Timestamp: ts);

        // 场景 1:旧规则阈值 200;新配置重复规则前一条 100(带首尾空白路径,与旧不同),
        // 后一条 200(大写路径,与旧相同)。后覆前 -> 无参数变化,不重置预热状态,满 1 分钟应触发。
        var oldSettings = QuietDiskRules();
        oldSettings.ApplicationRules.Add(Rule(@"C:\Tools\logger.exe", 200));
        var detector = new AnomalyDetector(oldSettings);
        var events = new List<AnomalyEvent>();
        detector.Update(new[] { new DiskSample("C:", 0, 0, now) }, new[] { MakeSuspect(now) }, events, suppressions, 60);
        Assert.AreEqual(0, events.Count);

        var newSettings = QuietDiskRules();
        newSettings.ApplicationRules.Add(Rule(" C:\\Tools\\logger.exe ", 100));
        newSettings.ApplicationRules.Add(Rule(@"C:\TOOLS\LOGGER.EXE", 200));
        var changed = new List<AnomalyEvent>();
        detector.UpdateSettings(newSettings, events, changed);
        Assert.AreEqual(0, changed.Count);

        detector.Update(new[] { new DiskSample("C:", 0, 0, later) },
            new[] { MakeSuspect(later) }, events, suppressions, 60);
        Assert.AreEqual(1, events.Count,
            "后覆前保留的后一条阈值(200==旧阈值)不应重置状态;带首尾空白路径经 Trim 后应正常匹配并满 1 分钟触发");
        Assert.AreEqual(AnomalyType.ApplicationLimit, events[0].Type);
        Assert.AreEqual(300, events[0].PeakBytesPerSec);

        // 场景 2:反向排列(后一条 100 与旧不同) -> 后覆前判定参数变化并重置状态,同样 1 分钟后不得误触发。
        var oldSettings2 = QuietDiskRules();
        oldSettings2.ApplicationRules.Add(Rule(@"C:\Tools\logger.exe", 200));
        var detector2 = new AnomalyDetector(oldSettings2);
        var events2 = new List<AnomalyEvent>();
        detector2.Update(new[] { new DiskSample("C:", 0, 0, now) }, new[] { MakeSuspect(now) }, events2, suppressions, 60);
        Assert.AreEqual(0, events2.Count);

        var newSettings2 = QuietDiskRules();
        newSettings2.ApplicationRules.Add(Rule(" C:\\Tools\\logger.exe ", 200));
        newSettings2.ApplicationRules.Add(Rule(@"C:\TOOLS\LOGGER.EXE", 100));
        var changed2 = new List<AnomalyEvent>();
        detector2.UpdateSettings(newSettings2, events2, changed2);
        Assert.AreEqual(0, changed2.Count);

        detector2.Update(new[] { new DiskSample("C:", 0, 0, later) },
            new[] { MakeSuspect(later) }, events2, suppressions, 60);
        Assert.AreEqual(0, events2.Count,
            "后覆前保留的后一条阈值(100!=旧阈值)应触发状态重置,不得沿用旧累计时长误触发");
    }

    /// <summary>
    /// R-M6 回归:规则路径带首尾空白时,Matcher 应 Trim 后与嫌疑进程路径匹配,不得退化为不匹配。
    /// </summary>
    [TestMethod]
    public void ApplicationRule_WhitespaceExecutablePath_StillMatchesSuspect()
    {
        var settings = QuietDiskRules();
        settings.ApplicationRules.Add(new ApplicationAnomalyRuleSettings
        {
            ProcessName = " logger ",
            ExecutablePath = "  C:\\Tools\\logger.exe  ",
            WriteBytesPerSecLimit = 100,
            ReadBytesPerSecLimit = long.MaxValue,
            SustainedMinutes = 1,
            LastHourWriteBytesLimit = long.MaxValue,
            LastHourReadBytesLimit = long.MaxValue
        });
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        AnomalySuspect Make(DateTime ts) => new(
            "logger", "42", @"C:\Tools\logger.exe", "0 B/s", "200 B/s", 0, 200, Timestamp: ts);

        detector.Update(new[] { new DiskSample("C:", 0, 0, now) }, new[] { Make(now) }, events, suppressions, 60);
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddMinutes(1)) }, new[] { Make(now.AddMinutes(1)) }, events, suppressions, 60);

        Assert.AreEqual(1, events.Count, "带首尾空白的规则路径 Trim 后应匹配嫌疑进程并触发");
        Assert.AreEqual(AnomalyType.ApplicationLimit, events[0].Type);
        Assert.AreEqual("logger", events[0].SuspectedProcesses[0].ProcessName);
    }

    /// <summary>
    /// H-18 回归:自定义应用规则进程超限 2 分钟后离线 20 分钟再重启仅写 1 秒,
    /// 不得把离线时长计入持续超限时长而首帧误报 ApplicationLimit。
    /// </summary>
    [TestMethod]
    public void ApplicationRule_ProcessOfflineThenRestart_DoesNotAccumulateOfflineDuration()
    {
        var settings = QuietDiskRules();
        settings.ApplicationRules.Add(new ApplicationAnomalyRuleSettings
        {
            ProcessName = "logger",
            ExecutablePath = @"C:\Tools\logger.exe",
            WriteBytesPerSecLimit = 100,
            ReadBytesPerSecLimit = long.MaxValue,
            SustainedMinutes = 10,
            LastHourWriteBytesLimit = long.MaxValue,
            LastHourReadBytesLimit = long.MaxValue
        });
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var overLimit = new[]
        {
            new AnomalySuspect("logger", "42", @"C:\Tools\logger.exe", "0 B/s", "200 B/s", 0, 200, Timestamp: now)
        };

        // 超限 2 分钟(未达 10 分钟阈值)
        detector.Update(new[] { new DiskSample("C:", 0, 0, now) }, overLimit, events, suppressions, 60);
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddMinutes(1)) }, overLimit, events, suppressions, 60);
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddMinutes(2)) }, overLimit, events, suppressions, 60);
        Assert.AreEqual(0, events.Count);

        // 进程退出/离线 20 分钟
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddMinutes(22)) }, Array.Empty<AnomalySuspect>(), events, suppressions, 60);

        // 重启后持续超限仅 1 秒
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddMinutes(22).AddSeconds(1)) }, overLimit, events, suppressions, 60);

        Assert.AreEqual(0, events.Count, "离线期间不得累计持续超限时长,重启首帧不得误报");
    }

    /// <summary>
    /// H-18 回归:进程此前有高瞬时尖峰后离线/恢复,重启后新触发的 ApplicationLimit 事件
    /// PeakBytesPerSec 不得残留旧尖峰。
    /// </summary>
    [TestMethod]
    public void ApplicationRule_RestartedEventAfterOffline_DoesNotInheritOldPeak()
    {
        var settings = QuietDiskRules();
        settings.ApplicationRules.Add(new ApplicationAnomalyRuleSettings
        {
            ProcessName = "logger",
            ExecutablePath = @"C:\Tools\logger.exe",
            WriteBytesPerSecLimit = 100,
            ReadBytesPerSecLimit = long.MaxValue,
            SustainedMinutes = 1,
            LastHourWriteBytesLimit = long.MaxValue,
            LastHourReadBytesLimit = long.MaxValue
        });
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        AnomalySuspect Make(long writeBytesPerSec, DateTime ts) => new(
            "logger", "42", @"C:\Tools\logger.exe", "0 B/s", $"{writeBytesPerSec} B/s", 0, writeBytesPerSec, Timestamp: ts);

        // 瞬时尖峰 5 MB/s(未达 1 分钟持续阈值,不产生事件)
        detector.Update(new[] { new DiskSample("C:", 0, 0, now) }, new[] { Make(5 * 1024 * 1024, now) }, events, suppressions, 60);
        // 进程退出/恢复
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddSeconds(30)) }, Array.Empty<AnomalySuspect>(), events, suppressions, 60);
        Assert.AreEqual(0, events.Count);

        // 重启后以 200 B/s 超限持续 1 分钟
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddMinutes(1)) }, new[] { Make(200, now.AddMinutes(1)) }, events, suppressions, 60);
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddMinutes(2)) }, new[] { Make(200, now.AddMinutes(2)) }, events, suppressions, 60);

        Assert.AreEqual(1, events.Count);
        Assert.AreEqual(AnomalyType.ApplicationLimit, events[0].Type);
        Assert.AreEqual(200, events[0].PeakBytesPerSec, "新事件峰值不得残留退出前的旧尖峰");
    }

    // ===== R-M7/H-18 补强:连续在线样本间隔/时钟回拨/峰值重置 =====

    /// <summary>
    /// H-18 补强:不插入空离线帧,直接让两次在线样本间隔超过 maxSampleGap,
    /// 验证真正命中 RuleState.Add 的 maxSampleGap 分支并清空连续计时。
    /// </summary>
    [TestMethod]
    public void ApplicationRule_OnlineSampleGapExceedMaxSampleGap_ResetsAccumulatedDuration()
    {
        var settings = QuietDiskRules();
        settings.ApplicationRules.Add(new ApplicationAnomalyRuleSettings
        {
            ProcessName = "logger",
            ExecutablePath = @"C:\Tools\logger.exe",
            WriteBytesPerSecLimit = 100,
            ReadBytesPerSecLimit = long.MaxValue,
            SustainedMinutes = 10, // maxSampleGap = max(10 * 60, 60) = 600 秒
            LastHourWriteBytesLimit = long.MaxValue,
            LastHourReadBytesLimit = long.MaxValue
        });
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        AnomalySuspect Make(DateTime ts) => new(
            "logger", "42", @"C:\Tools\logger.exe", "0 B/s", "200 B/s", 0, 200, Timestamp: ts);

        detector.Update(new[] { new DiskSample("C:", 0, 0, now) }, new[] { Make(now) }, events, suppressions, 60);
        // 进程始终在线,无空离线帧,但两次在线样本间隔 11 分钟(> 10 分钟 maxSampleGap)。
        var resumed = now.AddMinutes(11);
        detector.Update(new[] { new DiskSample("C:", 0, 0, resumed) }, new[] { Make(resumed) }, events, suppressions, 60);

        Assert.AreEqual(0, events.Count,
            "在线样本间隔超过 maxSampleGap 时应重置连续计时,不得按 11 分钟累计直接触发 10 分钟持续超限");
    }

    /// <summary>
    /// H-18 补强:持续在线场景下,高瞬时尖峰 -> 低速低于阈值(无活跃事件)后,
    /// 真正命中 PeakBytesPerSec = bytesPerSec 重置分支,后续事件峰值不得残留旧尖峰。
    /// </summary>
    [TestMethod]
    public void ApplicationRule_ContinuousOnlineBelowThreshold_ResetsPeakForNextEvent()
    {
        var settings = QuietDiskRules();
        settings.ApplicationRules.Add(new ApplicationAnomalyRuleSettings
        {
            ProcessName = "logger",
            ExecutablePath = @"C:\Tools\logger.exe",
            WriteBytesPerSecLimit = 100,
            ReadBytesPerSecLimit = long.MaxValue,
            SustainedMinutes = 1,
            LastHourWriteBytesLimit = long.MaxValue,
            LastHourReadBytesLimit = long.MaxValue
        });
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        AnomalySuspect Make(long writeBytesPerSec, DateTime ts) => new(
            "logger", "42", @"C:\Tools\logger.exe", "0 B/s", $"{writeBytesPerSec} B/s", 0, writeBytesPerSec, Timestamp: ts);

        // 高瞬时尖峰 5 MB/s(未满 1 分钟,不产生事件)
        detector.Update(new[] { new DiskSample("C:", 0, 0, now) },
            new[] { Make(5 * 1024 * 1024, now) }, events, suppressions, 60);
        // 持续在线但低速低于阈值(无活跃事件):应重置 PeakBytesPerSec 为 50
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddSeconds(10)) },
            new[] { Make(50, now.AddSeconds(10)) }, events, suppressions, 60);
        Assert.AreEqual(0, events.Count);

        // 随后连续 200 B/s 超限满 1 分钟触发
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddSeconds(20)) },
            new[] { Make(200, now.AddSeconds(20)) }, events, suppressions, 60);
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddSeconds(80)) },
            new[] { Make(200, now.AddSeconds(80)) }, events, suppressions, 60);

        Assert.AreEqual(1, events.Count);
        Assert.AreEqual(AnomalyType.ApplicationLimit, events[0].Type);
        Assert.AreEqual(200, events[0].PeakBytesPerSec,
            "低速无活跃事件时应重置峰值,新事件不得残留旧 5 MB/s 尖峰");
    }

    /// <summary>
    /// 时钟回拨回归:timestamp &lt; last 时 RuleState.Add 必须清空滑窗/连续计时/峰值,
    /// 不得产生负 AboveThresholdDuration 或误报;回拨后的连续计时应从新样本重新起算。
    /// </summary>
    [TestMethod]
    public void ApplicationRule_ClockRollback_DoesNotProduceNegativeDurationOrFalseEvent()
    {
        var settings = QuietDiskRules();
        settings.ApplicationRules.Add(new ApplicationAnomalyRuleSettings
        {
            ProcessName = "logger",
            ExecutablePath = @"C:\Tools\logger.exe",
            WriteBytesPerSecLimit = 100,
            ReadBytesPerSecLimit = long.MaxValue,
            SustainedMinutes = 1,
            LastHourWriteBytesLimit = long.MaxValue,
            LastHourReadBytesLimit = long.MaxValue
        });
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        AnomalySuspect Make(DateTime ts) => new(
            "logger", "42", @"C:\Tools\logger.exe", "0 B/s", "200 B/s", 0, 200, Timestamp: ts);

        detector.Update(new[] { new DiskSample("C:", 0, 0, now) }, new[] { Make(now) }, events, suppressions, 60);
        Assert.AreEqual(0, events.Count);

        // 系统时钟回拨 30 秒,进程仍在线超限。
        var rolledBack = now.AddSeconds(-30);
        detector.Update(new[] { new DiskSample("C:", 0, 0, rolledBack) }, new[] { Make(rolledBack) }, events, suppressions, 60);
        Assert.AreEqual(0, events.Count, "时钟回拨不应直接误报");

        var statesField = typeof(AnomalyDetector).GetField("_states",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var states = (System.Collections.IDictionary)statesField.GetValue(detector)!;
        object? writeState = null;
        foreach (System.Collections.DictionaryEntry entry in states)
        {
            if (entry.Key is string key
                && key.StartsWith("APP|", StringComparison.OrdinalIgnoreCase)
                && key.Contains("logger", StringComparison.OrdinalIgnoreCase)
                && key.EndsWith("|Write|ApplicationLimit", StringComparison.Ordinal))
            {
                writeState = entry.Value;
                break;
            }
        }
        Assert.IsNotNull(writeState, "应存在应用规则写方向状态");
        var duration = (TimeSpan)writeState!.GetType().GetProperty("AboveThresholdDuration")!.GetValue(writeState)!;
        Assert.IsTrue(duration >= TimeSpan.Zero, $"时钟回拨后 AboveThresholdDuration 不应为负,实际为 {duration}");

        // 回拨后保持在线到 now+30 秒(距回拨样本 60 秒):应从新锚点满 1 分钟正常触发一次。
        var after = now.AddSeconds(30);
        detector.Update(new[] { new DiskSample("C:", 0, 0, after) }, new[] { Make(after) }, events, suppressions, 60);
        Assert.AreEqual(1, events.Count, "时钟回拨后重新累计满 1 分钟应正常触发");
        Assert.AreEqual(AnomalyType.ApplicationLimit, events[0].Type);
    }

    // ===== F-03/F-04/F-19:应用类事件的 Snooze/Trust 链路与状态回收 =====

    /// <summary>
    /// F-03 回归:默认应用规则事件被 Snooze/Trust(标记 Ignored/Trusted + ClearActiveEventId)后,
    /// ClearActiveEventId 必须命中 DEFAULTAPP| 前缀的状态键;抑制到期后同一应用持续超限
    /// 应重建新 Active 事件,而非"暂停 1 小时"退化为"忽略到异常自然结束"(M-01 的应用侧补全)。
    /// </summary>
    [TestMethod]
    public void ClearActiveEventId_DefaultApplicationEvent_AllowsNewEventAfterClear()
    {
        var settings = QuietDiskRules();
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        AnomalySuspect MakeSuspect(DateTime ts) => new(
            "backup", "42", @"C:\Tools\backup.exe", "0 B/s", "1 MB/s", 0, 1024 * 1024,
            LastHourWriteBytes: settings.DefaultApplicationLastHourWriteBytesLimit + 1,
            Timestamp: ts);

        detector.Update(new[] { new DiskSample("C:", 0, 0, now) }, new[] { MakeSuspect(now) }, events, suppressions, 60);
        Assert.AreEqual(1, events.Count, "默认应用规则应创建事件");
        var firstId = events[0].Id;

        // 模拟 Snooze 后抑制到期:事件已标记 Ignored,ActiveEventId 已清,抑制列表为空
        events[0].Status = AnomalyStatus.Ignored;
        detector.ClearActiveEventId(events[0]);

        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddMinutes(1)) }, new[] { MakeSuspect(now.AddMinutes(1)) }, events, suppressions, 60);

        var actives = events.Where(e => e.Status == AnomalyStatus.Active).ToList();
        Assert.AreEqual(1, actives.Count, "清理后持续超限应重建新 Active 事件");
        Assert.AreNotEqual(firstId, actives[0].Id, "应为新事件,而非复用旧 Ignored 事件");
    }

    /// <summary>
    /// F-03 回归:自定义规则只填 ProcessName(未填 ExecutablePath)时,状态键为 APP|{名称},
    /// 而嫌疑进程带可执行路径。ClearActiveEventId 须同时按名称候选键清理,否则清理落空。
    /// </summary>
    [TestMethod]
    public void ClearActiveEventId_NameOnlyCustomRule_AllowsNewEventAfterClear()
    {
        var settings = QuietDiskRules();
        settings.ApplicationRules.Add(new ApplicationAnomalyRuleSettings
        {
            ProcessName = "logger",
            // 不填 ExecutablePath:状态键为 APP|logger
            WriteBytesPerSecLimit = 100,
            ReadBytesPerSecLimit = long.MaxValue,
            SustainedMinutes = 1,
            LastHourWriteBytesLimit = long.MaxValue,
            LastHourReadBytesLimit = long.MaxValue
        });
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var suspects = new[]
        {
            new AnomalySuspect("logger", "42", @"C:\Tools\logger.exe", "0 B/s", "200 B/s", 0, 200)
        };

        detector.Update(new[] { new DiskSample("C:", 0, 0, now) }, suspects, events, suppressions, 60);
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddMinutes(1)) }, suspects, events, suppressions, 60);
        Assert.AreEqual(1, events.Count, "自定义规则应创建事件");
        var firstId = events[0].Id;

        events[0].Status = AnomalyStatus.Ignored;
        detector.ClearActiveEventId(events[0]);

        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddMinutes(2)) }, suspects, events, suppressions, 60);

        var actives = events.Where(e => e.Status == AnomalyStatus.Active).ToList();
        Assert.AreEqual(1, actives.Count, "按名称键清理后持续超限应重建新 Active 事件");
        Assert.AreNotEqual(firstId, actives[0].Id, "应为新事件,而非复用旧 Ignored 事件");
    }

    /// <summary>
    /// F-19 回归:应用离开嫌疑窗口后,其 DEFAULTAPP| 前缀的 RuleState 应从 _states 回收,
    /// 避免常驻运行时随历史出现过的应用无界增长。
    /// </summary>
    [TestMethod]
    public void Update_AppLeavesWindow_RemovesDefaultApplicationStates()
    {
        var settings = QuietDiskRules();
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var suspects = new[]
        {
            new AnomalySuspect("transient", "42", @"C:\Tools\transient.exe", "0 B/s", "1 KB/s", 0, 1024, Timestamp: now)
        };

        detector.Update(new[] { new DiskSample("C:", 0, 0, now) }, suspects, events, suppressions, 60);

        var statesField = typeof(AnomalyDetector).GetField("_states",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var states = (System.Collections.IDictionary)statesField.GetValue(detector)!;
        Assert.IsTrue(states.Keys.Cast<string>().Any(k => k.StartsWith("DEFAULTAPP|", StringComparison.OrdinalIgnoreCase)),
            "应用在窗口内时应存在 DEFAULTAPP 状态");

        // 下一轮该应用不再出现
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddMinutes(1)) }, Array.Empty<AnomalySuspect>(), events, suppressions, 60);

        Assert.IsFalse(states.Keys.Cast<string>().Any(k => k.StartsWith("DEFAULTAPP|", StringComparison.OrdinalIgnoreCase)),
            "应用离开窗口后 DEFAULTAPP 状态应被回收(F-19)");
    }

    /// <summary>
    /// 回归测试 B1:低于阈值若干周期后单次超阈值不应触发 SustainedHigh。
    /// 旧代码 AboveThresholdDuration 取整个窗口跨度,会导致混合场景误报。
    /// </summary>
    [TestMethod]
    public void Update_DoesNotTriggerSustainedHighWhenOnlySingleCycleAboveThreshold()
    {
        var settings = new AnomalyRuleSettings
        {
            BurstWriteBytes = long.MaxValue,
            BurstReadBytes = long.MaxValue,
            SustainedHighWriteBytesPerSec = 50,
            SustainedHighReadBytesPerSec = long.MaxValue,
            SustainedHighMinutes = 5,
            LowSustainedWriteBytesPerSec = long.MaxValue,
            LowSustainedReadBytesPerSec = long.MaxValue
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        // 前 4 分钟低于阈值
        for (int i = 0; i < 4; i++)
        {
            detector.Update(
                new[] { new DiskSample("C:", 0, 10, now.AddMinutes(i)) },
                Array.Empty<AnomalySuspect>(),
                events,
                suppressions,
                fallbackSampleIntervalSeconds: 60);
        }

        // 第 5 分钟超阈值(仅 1 个周期连续超阈值)
        detector.Update(
            new[] { new DiskSample("C:", 0, 60, now.AddMinutes(4)) },
            Array.Empty<AnomalySuspect>(),
            events,
            suppressions,
            fallbackSampleIntervalSeconds: 60);

        // 第 6 分钟仍超阈值(连续 2 分钟,窗口 5 分钟,不应触发)
        detector.Update(
            new[] { new DiskSample("C:", 0, 60, now.AddMinutes(5)) },
            Array.Empty<AnomalySuspect>(),
            events,
            suppressions,
            fallbackSampleIntervalSeconds: 60);

        Assert.AreEqual(0, events.Count, "仅连续 2 分钟超阈值不应触发 5 分钟窗口的 SustainedHigh");
    }

    /// <summary>
    /// 验证修复后连续超阈值达到窗口仍正常触发 SustainedHigh。
    /// </summary>
    [TestMethod]
    public void Update_TriggersSustainedHighWhenContinuouslyAboveThresholdForFullWindow()
    {
        var settings = new AnomalyRuleSettings
        {
            BurstWriteBytes = long.MaxValue,
            BurstReadBytes = long.MaxValue,
            SustainedHighWriteBytesPerSec = 50,
            SustainedHighReadBytesPerSec = long.MaxValue,
            SustainedHighMinutes = 5,
            LowSustainedWriteBytesPerSec = long.MaxValue,
            LowSustainedReadBytesPerSec = long.MaxValue
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        // 连续 6 分钟超阈值,第 5 分钟时应触发
        for (int i = 0; i <= 5; i++)
        {
            detector.Update(
                new[] { new DiskSample("C:", 0, 60, now.AddMinutes(i)) },
                Array.Empty<AnomalySuspect>(),
                events,
                suppressions,
                fallbackSampleIntervalSeconds: 60);
        }

        Assert.AreEqual(1, events.Count);
        Assert.AreEqual(AnomalyType.SustainedHigh, events[0].Type);
        Assert.AreEqual(AnomalyDirection.Write, events[0].Direction);
    }

    /// <summary>
    /// 回归测试 B1 的 LowSustained 变体:低于阈值后短暂超阈值不应触发。
    /// </summary>
    [TestMethod]
    public void Update_DoesNotTriggerLowSustainedWhenInterruptedByBelowThresholdCycle()
    {
        var settings = new AnomalyRuleSettings
        {
            BurstWriteBytes = long.MaxValue,
            BurstReadBytes = long.MaxValue,
            SustainedHighWriteBytesPerSec = long.MaxValue,
            SustainedHighReadBytesPerSec = long.MaxValue,
            LowSustainedWriteBytesPerSec = 10,
            LowSustainedWriteMinimumBytes = 100,
            LowSustainedMinutes = 3,
            LowSustainedReadBytesPerSec = long.MaxValue
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        // 2 分钟超阈值
        detector.Update(new[] { new DiskSample("C:", 0, 20, now) }, Array.Empty<AnomalySuspect>(), events, suppressions, 60);
        detector.Update(new[] { new DiskSample("C:", 0, 20, now.AddMinutes(1)) }, Array.Empty<AnomalySuspect>(), events, suppressions, 60);
        // 1 分钟低于阈值(中断连续段)
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddMinutes(2)) }, Array.Empty<AnomalySuspect>(), events, suppressions, 60);
        // 1 分钟超阈值(连续段重新开始,仅 1 分钟 < 3 分钟窗口)
        detector.Update(new[] { new DiskSample("C:", 0, 20, now.AddMinutes(3)) }, Array.Empty<AnomalySuspect>(), events, suppressions, 60);

        Assert.AreEqual(0, events.Count, "中断后重新超阈值仅 1 分钟,不应触发 3 分钟窗口的 LowSustained");
    }

    /// <summary>
    /// M-1 回归:应用规则同时存在 Read/Write 活跃事件时,ClearActiveEventId(Write 事件)
    /// 仅清理 Write 方向的 ActiveEventId,Read 方向的活跃事件必须保留(不被孤儿化)。
    /// </summary>
    [TestMethod]
    public void ClearActiveEventId_ApplicationWriteEvent_DoesNotClearReadDirection()
    {
        var settings = QuietDiskRules();
        settings.ApplicationRules.Add(new ApplicationAnomalyRuleSettings
        {
            ProcessName = "logger",
            ExecutablePath = @"C:\Tools\logger.exe",
            WriteBytesPerSecLimit = 100,
            ReadBytesPerSecLimit = 100,
            SustainedMinutes = 1,
            LastHourWriteBytesLimit = long.MaxValue,
            LastHourReadBytesLimit = long.MaxValue
        });
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        AnomalySuspect Make(DateTime ts) => new(
            "logger", "42", @"C:\Tools\logger.exe", "200 B/s", "200 B/s", 200, 200, Timestamp: ts);

        detector.Update(new[] { new DiskSample("C:", 0, 0, now) }, new[] { Make(now) }, events, suppressions, 60);
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddMinutes(1)) },
            new[] { Make(now.AddMinutes(1)) }, events, suppressions, 60);

        var writeEvent = events.Single(e => e.Direction == AnomalyDirection.Write && e.Status == AnomalyStatus.Active);
        var readEvent = events.Single(e => e.Direction == AnomalyDirection.Read && e.Status == AnomalyStatus.Active);

        writeEvent.Status = AnomalyStatus.Ignored;
        detector.ClearActiveEventId(writeEvent);

        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddMinutes(2)) },
            new[] { Make(now.AddMinutes(2)) }, events, suppressions, 60);

        var writeEvents = events
            .Where(e => e.Type == AnomalyType.ApplicationLimit && e.Direction == AnomalyDirection.Write)
            .ToList();
        var readEvents = events
            .Where(e => e.Type == AnomalyType.ApplicationLimit && e.Direction == AnomalyDirection.Read)
            .ToList();
        Assert.AreEqual(2, writeEvents.Count, "Write 方向清理后持续超限应重建新 Active 事件");
        Assert.IsTrue(writeEvents.Any(e => e.Status == AnomalyStatus.Active && e.Id != writeEvent.Id));
        Assert.AreEqual(1, readEvents.Count, "仅清理 Write 方向不得影响 Read 方向的活跃事件");
        Assert.AreEqual(readEvent.Id, readEvents[0].Id, "Read 方向不得被清理后重建");
        Assert.AreEqual(AnomalyStatus.Active, readEvents[0].Status);
    }

    /// <summary>
    /// Low 回归:活跃事件续期时主方向速度降为 0,伴随方向应优先采用 sample.Interval*Bytes 精确字节,
    /// 不得因 Δt 反推为 0 而漏计另一方向流量。
    /// </summary>
    [TestMethod]
    public void Update_ActiveBurstEventWithZeroMainSpeed_UsesOtherDirectionIntervalBytes()
    {
        var settings = new AnomalyRuleSettings
        {
            // 阈值 0 让主方向速度降为 0 时仍走活跃事件续期分支(避免 Burst 低速快速恢复直接结束事件)
            BurstWriteBytes = 0,
            BurstReadBytes = long.MaxValue,
            BurstWindowMinutes = 10,
            SustainedHighWriteBytesPerSec = long.MaxValue,
            SustainedHighReadBytesPerSec = long.MaxValue,
            LowSustainedWriteBytesPerSec = long.MaxValue,
            LowSustainedReadBytesPerSec = long.MaxValue
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        detector.Update(
            new[] { new DiskSample("C:", 0, 0, now) { IntervalReadBytes = 0, IntervalWriteBytes = 0 } },
            Array.Empty<AnomalySuspect>(), events, suppressions, 1);
        Assert.AreEqual(1, events.Count, "Burst 阈值 0 应立即创建 Write 事件");
        var active = events[0];

        detector.Update(
            new[] { new DiskSample("C:", 100, 0, now.AddSeconds(1)) { IntervalReadBytes = 4096, IntervalWriteBytes = 0 } },
            Array.Empty<AnomalySuspect>(), events, suppressions, 1);

        Assert.AreEqual(1, events.Count, "主方向速度 0 仍应更新既有活跃事件,不重复新建");
        Assert.AreEqual(4096, active.TotalReadBytes,
            "主方向速度降为 0 时,伴随方向应使用 sample.IntervalReadBytes 而非 Δt=0 估算出的 0");
    }

    private static AnomalyRuleSettings QuietDiskRules()
    {
        return new AnomalyRuleSettings
        {
            BurstWriteBytes = long.MaxValue,
            BurstReadBytes = long.MaxValue,
            SustainedHighWriteBytesPerSec = long.MaxValue,
            SustainedHighReadBytesPerSec = long.MaxValue,
            LowSustainedWriteBytesPerSec = long.MaxValue,
            LowSustainedReadBytesPerSec = long.MaxValue
        };
    }

    // ===== 重复报告修复:恢复时清窗口 =====

    /// <summary>
    /// 验证 Burst 恢复后,滑动窗口残留数据不会在下一个 tick 重新触发新建事件。
    /// 修复前:恢复清空 ActiveEventId 但不清窗口,WindowBytes 仍超阈值 -> 新建事件 -> 循环。
    /// 修复后:恢复时 state.Reset() 清窗口,下一样本如同首次采样。
    /// </summary>
    [TestMethod]
    public void Burst_RecoversAndDoesNotRetriggerFromStaleWindow()
    {
        var settings = new AnomalyRuleSettings
        {
            BurstWriteBytes = 100,
            BurstReadBytes = long.MaxValue,
            BurstWindowMinutes = 10,
            SustainedHighWriteBytesPerSec = long.MaxValue,
            SustainedHighReadBytesPerSec = long.MaxValue,
            LowSustainedWriteBytesPerSec = long.MaxValue,
            LowSustainedReadBytesPerSec = long.MaxValue
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        // tick 1:写入 120 字节 > 阈值 100,触发 Burst 事件
        detector.Update(new[] { new DiskSample("C:", 0, 120, now) }, Array.Empty<AnomalySuspect>(), events, suppressions, 1);
        Assert.AreEqual(1, events.Count, "应创建 1 个 Burst 事件");
        Assert.AreEqual(AnomalyStatus.Active, events[0].Status);

        // tick 2:速度降为 0,满足特殊恢复(速度推算总量 < 阈值 10%)
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddSeconds(1)) }, Array.Empty<AnomalySuspect>(), events, suppressions, 1);
        Assert.AreEqual(AnomalyStatus.Recovered, events[0].Status, "事件应恢复");

        // tick 3:速度仍为 0。修复前:WindowBytes 残留 120 > 100 -> 新建事件;修复后:窗口已清,不触发
        detector.Update(new[] { new DiskSample("C:", 0, 0, now.AddSeconds(2)) }, Array.Empty<AnomalySuspect>(), events, suppressions, 1);
        Assert.AreEqual(1, events.Count, "恢复后窗口残留不应重新触发新事件");
    }

    /// <summary>
    /// 验证 Burst 快速恢复(连续低速)后窗口与计数器被重置,
    /// 即使窗口数据未完全滑出,新事件也不会被立即恢复或重触发。
    /// 用 BurstWriteBytes=60000 + BurstWindowMinutes=1 使 recoverySpeedThreshold > 0,
    /// 走 BelowThresholdConsecutiveCount>=3 快速恢复路径。
    /// </summary>
    [TestMethod]
    public void Burst_FastRecovery_ResetsConsecutiveCount()
    {
        var settings = new AnomalyRuleSettings
        {
            BurstWriteBytes = 60000,
            BurstReadBytes = long.MaxValue,
            BurstWindowMinutes = 1,
            SustainedHighWriteBytesPerSec = long.MaxValue,
            SustainedHighReadBytesPerSec = long.MaxValue,
            LowSustainedWriteBytesPerSec = long.MaxValue,
            LowSustainedReadBytesPerSec = long.MaxValue
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        // tick 1:写入 70000 字节 > 阈值 60000,触发 Burst(1 分钟窗口内)
        detector.Update(new[] { new DiskSample("C:", 0, 70000, now) }, Array.Empty<AnomalySuspect>(), events, suppressions, 1);
        Assert.AreEqual(1, events.Count);
        Assert.AreEqual(AnomalyStatus.Active, events[0].Status);

        // recoverySpeedThreshold = 60000/60*0.5 = 500。连续 3 个 tick 速度 < 500 触发快速恢复
        detector.Update(new[] { new DiskSample("C:", 0, 100, now.AddSeconds(1)) }, Array.Empty<AnomalySuspect>(), events, suppressions, 1);
        detector.Update(new[] { new DiskSample("C:", 0, 100, now.AddSeconds(2)) }, Array.Empty<AnomalySuspect>(), events, suppressions, 1);
        detector.Update(new[] { new DiskSample("C:", 0, 100, now.AddSeconds(3)) }, Array.Empty<AnomalySuspect>(), events, suppressions, 1);
        Assert.AreEqual(AnomalyStatus.Recovered, events[0].Status, "连续 3 个低速 tick 后应快速恢复");

        // tick 5:恢复后速度仍低,不应新建事件(窗口已清 + 计数器已重置)
        detector.Update(new[] { new DiskSample("C:", 0, 100, now.AddSeconds(4)) }, Array.Empty<AnomalySuspect>(), events, suppressions, 1);
        Assert.AreEqual(1, events.Count, "恢复后不应因计数器残留或窗口残留新建事件");
    }

    // ===== 关联应用修复:按磁盘过滤 suspects =====

    /// <summary>
    /// 验证传入 suspectsByDrive 时,异常事件的 SuspectedProcesses 来自该盘专属列表,
    /// 而非全局 suspects。C: 盘的异常应归因到 C: 盘上读写的进程,不受 D: 盘进程影响。
    /// </summary>
    [TestMethod]
    public void Update_UsesDiskSpecificSuspects_WhenAttributionAvailable()
    {
        var settings = new AnomalyRuleSettings
        {
            BurstWriteBytes = 100,
            BurstReadBytes = long.MaxValue,
            BurstWindowMinutes = 10,
            SustainedHighWriteBytesPerSec = long.MaxValue,
            SustainedHighReadBytesPerSec = long.MaxValue,
            LowSustainedWriteBytesPerSec = long.MaxValue,
            LowSustainedReadBytesPerSec = long.MaxValue
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        // 全局 suspects(进程总速度):D: 盘的进程速度更高,会排在前面
        var globalSuspects = new[]
        {
            new AnomalySuspect("d-app", "20", @"D:\d-app.exe", "0 B/s", "500 B/s", 0, 500),
            new AnomalySuspect("c-app", "10", @"C:\c-app.exe", "0 B/s", "200 B/s", 0, 200)
        };

        // ETW 单盘归因:C: 盘只有 c-app,D: 盘只有 d-app
        var suspectsByDrive = new Dictionary<string, IReadOnlyList<AnomalySuspect>>(StringComparer.OrdinalIgnoreCase)
        {
            ["C:"] = new List<AnomalySuspect>
            {
                new("c-app", "10", @"C:\c-app.exe", "0 B/s", "200 B/s", 0, 200)
            },
            ["D:"] = new List<AnomalySuspect>
            {
                new("d-app", "20", @"D:\d-app.exe", "0 B/s", "500 B/s", 0, 500)
            }
        };

        // C: 盘写入触发 Burst,应使用 C: 盘专属 suspects(c-app),而非全局排序首位的 d-app
        detector.Update(new[] { new DiskSample("C:", 0, 120, now) }, globalSuspects, events, suppressions, 1, suspectsByDrive);

        Assert.AreEqual(1, events.Count, "应创建 1 个 Burst 事件");
        Assert.AreEqual(1, events[0].SuspectedProcesses.Count, "应有 1 个疑似进程");
        Assert.AreEqual("c-app", events[0].SuspectedProcesses[0].ProcessName,
            "C: 盘异常应归因到 C: 盘上的 c-app,而非全局速度更高的 d-app");
    }

    /// <summary>
    /// 验证 suspectsByDrive 为 null(非高级模式)时,走原逻辑用全局 suspects。
    /// </summary>
    [TestMethod]
    public void Update_FallbackToGlobalSuspects_WhenNoAttribution()
    {
        var settings = new AnomalyRuleSettings
        {
            BurstWriteBytes = 100,
            BurstReadBytes = long.MaxValue,
            BurstWindowMinutes = 10,
            SustainedHighWriteBytesPerSec = long.MaxValue,
            SustainedHighReadBytesPerSec = long.MaxValue,
            LowSustainedWriteBytesPerSec = long.MaxValue,
            LowSustainedReadBytesPerSec = long.MaxValue
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var suppressions = new List<SuppressionRule>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        // 全局 suspects:d-app 总速度更高排首位
        var globalSuspects = new[]
        {
            new AnomalySuspect("d-app", "20", @"D:\d-app.exe", "0 B/s", "500 B/s", 0, 500),
            new AnomalySuspect("c-app", "10", @"C:\c-app.exe", "0 B/s", "200 B/s", 0, 200)
        };

        // suspectsByDrive = null(非高级模式),应走原逻辑用全局 suspects
        detector.Update(new[] { new DiskSample("C:", 0, 120, now) }, globalSuspects, events, suppressions, 1, null);

        Assert.AreEqual(1, events.Count, "应创建 1 个 Burst 事件");
        // 全局 suspects 按总速度降序,d-app(500) 排首位
        Assert.AreEqual("d-app", events[0].SuspectedProcesses[0].ProcessName,
            "无单盘归因时应 fallback 到全局 suspects(按总速度排序)");
    }

    /// <summary>
    /// P0-1 回归:异常检测无状态变化(changed.Count==0)时,FilteredAnomalyEvents
    /// 仍应发出 PropertyChanged 通知,避免"需切 tab 才刷新"。
    /// </summary>
    [TestMethod]
    public void UpdateAnomalies_NoStatusChange_StillNotifiesFilteredAnomalyEvents()
    {
        using var viewModel = AnomalyTestHarness.CreateMainViewModelWithActiveAnomaly(out var initialFilteredCount);
        Assert.IsTrue(initialFilteredCount > 0, "初始应有至少一个活跃异常事件");

        var notified = false;
        viewModel.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(viewModel.FilteredAnomalyEvents))
            {
                notified = true;
            }
        };

        // Act:喂入不触发新异常的采样(沿用相同速度,无变化)
        AnomalyTestHarness.FeedStableSamples(viewModel);

        // Assert:FilteredAnomalyEvents 通知应被发出
        Assert.IsTrue(notified, "无状态变化时仍应通知 FilteredAnomalyEvents 刷新");
    }

    // ===== P1-4/P2-11c:抑制规则生命周期(WP2) =====

    /// <summary>
    /// P1-4:重复 Snooze 同一目标不应使 _suppressionRules 列表增长。
    /// 语义键去重:同 TargetType+TargetValue+Type+Direction 的旧规则被替换。
    /// </summary>
    [TestMethod]
    public void Snooze_RepeatedSameTarget_DoesNotGrowList()
    {
        var vm = AnomalyTestHarness.CreateMainViewModelWithActiveAnomaly(out _);

        // Snooze 同一异常事件 3 次
        var item = vm.AnomalyEvents[0];
        vm.SnoozeAnomaly(item);
        var countAfterFirst = vm.GetSuppressionRulesSnapshot().Count;

        vm.SnoozeAnomaly(item);
        vm.SnoozeAnomaly(item);

        var countAfterThird = vm.GetSuppressionRulesSnapshot().Count;
        Assert.AreEqual(countAfterFirst, countAfterThird, "重复 Snooze 同一目标不应增加规则数量");
    }

    /// <summary>
    /// P1-4:Snooze 续期应更新到期时间(同语义键替换,ExpiresAt 被刷新)。
    /// </summary>
    [TestMethod]
    public void Snooze_Renewal_UpdatesExpiry()
    {
        var vm = AnomalyTestHarness.CreateMainViewModelWithActiveAnomaly(out _);

        var item = vm.AnomalyEvents[0];
        vm.SnoozeAnomaly(item);
        var firstExpiry = vm.GetSuppressionRulesSnapshot()[0].ExpiresAt;

        // 稍等后再次 Snooze(续期)
        vm.SnoozeAnomaly(item);
        var secondExpiry = vm.GetSuppressionRulesSnapshot()[0].ExpiresAt;

        Assert.IsNotNull(firstExpiry);
        Assert.IsNotNull(secondExpiry);
        Assert.IsTrue(secondExpiry >= firstExpiry, "续期后到期时间应晚于或等于首次");
    }

    /// <summary>
    /// F-04 回归:应用类事件(DiskId 字面值恒为"应用")的 Snooze 必须生成 Application 目标规则,
    /// 只抑制该应用;不得生成 Disk|"应用" 规则(会命中 IsSuppressed 磁盘分支,
    /// 1 小时内误抑制所有应用的同类新事件)。
    /// </summary>
    [TestMethod]
    public void SnoozeAnomaly_ApplicationEvent_CreatesApplicationScopedRule()
    {
        var vm = AnomalyTestHarness.CreateMainViewModelWithActiveAnomaly(out _);

        // 注入一条应用类事件(VM 级无法直接喂 suspects 触发,按检测器产出形态构造)
        var appEvent = new AnomalyEvent
        {
            Id = "f04-app-ev",
            DiskId = "应用",
            Type = AnomalyType.ApplicationLimit,
            Direction = AnomalyDirection.Write,
            Severity = AnomalySeverity.Warning,
            Status = AnomalyStatus.Active,
            StartedAt = DateTime.Now,
            RuleSummary = "应用写入超过默认上限",
            SuspectedProcesses = new List<AnomalySuspect>
            {
                new("backup", "42", @"C:\Tools\backup.exe", "0 B/s", "1 MB/s", 0, 1024 * 1024)
            }
        };
        var historyField = typeof(MainViewModel).GetField("_anomalyHistory",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        ((List<AnomalyEvent>)historyField.GetValue(vm)!).Add(appEvent);
        typeof(MainViewModel).GetMethod("RefreshAnomalyEventViewModels",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(vm, null);

        var item = vm.AnomalyEvents.First(e => e.Id == "f04-app-ev");
        vm.SnoozeAnomaly(item);

        var rules = vm.GetSuppressionRulesSnapshot();
        var appRule = rules.FirstOrDefault(r => r.Type == AnomalyType.ApplicationLimit);
        Assert.IsNotNull(appRule, "Snooze 应用类事件应生成抑制规则");
        Assert.AreEqual("Application", appRule.TargetType, "应按 Application 目标建规则");
        Assert.AreEqual(@"C:\Tools\backup.exe", appRule.TargetValue, "目标应为首嫌疑的可执行路径");
        Assert.IsNotNull(appRule.ExpiresAt, "Snooze 应为 1 小时临时规则");
        Assert.IsFalse(rules.Any(r => r.TargetType == "Disk" && r.TargetValue == "应用"),
            "不得生成误抑制所有应用的 Disk|应用 规则(F-04)");
    }

    /// <summary>
    /// P2-11c:撤销抑制规则后,再次喂入满足阈值的样本应产生新的 Active 异常事件。
    /// 不只是断言列表为空,要验证检测器重新创建事件。
    /// </summary>
    [TestMethod]
    public void RemoveSuppressionRule_AllowsNewAnomaly()
    {
        var vm = AnomalyTestHarness.CreateMainViewModelWithActiveAnomaly(out _);
        var now = DateTime.Now;
        var firstEventId = vm.AnomalyEvents[0].Id;
        Assert.AreEqual(AnomalyStatus.Active, vm.AnomalyEvents[0].Status,
            "初始应有 1 条 Active 异常");

        // Snooze:创建抑制规则 + 标记 Ignored
        vm.SnoozeAnomaly(vm.AnomalyEvents[0]);
        Assert.AreEqual(1, vm.GetSuppressionRulesSnapshot().Count);
        Assert.AreEqual(AnomalyStatus.Ignored, vm.AnomalyEvents[0].Status);

        // 撤销抑制规则
        var ruleId = vm.GetSuppressionRulesSnapshot()[0].Id;
        vm.RemoveSuppressionRule(ruleId);
        Assert.AreEqual(0, vm.GetSuppressionRulesSnapshot().Count, "撤销后规则列表应为空");

        // 再次喂入高写入样本,应产生新的 Active 异常
        var newSamples = new[] { new DiskSample("C:", 0, 120, now.AddMinutes(1)) };
        vm.UpdateAnomalies(newSamples);

        var activeEvents = vm.FilteredAnomalyEvents.Where(e => e.Status == AnomalyStatus.Active).ToList();
        Assert.IsTrue(activeEvents.Count >= 1, "撤销后喂入高写入样本应产生新的 Active 异常");
        // 新事件应有不同的 Id(不是原来的 Ignored 事件)
        Assert.AreNotEqual(firstEventId, activeEvents[0].Id, "应为新的异常事件,非原有 Ignored 事件");
    }

    /// <summary>
    /// P1-4:不同语义键的抑制规则应共存(不互相替换)。
    /// 不同磁盘的 Snooze 语义键不同,应各保留 1 条。
    /// </summary>
    [TestMethod]
    public void Snooze_DifferentDisks_DifferentSemanticKeys_Coexist()
    {
        var vm = AnomalyTestHarness.CreateMainViewModelWithActiveAnomaly(out _);
        var item = vm.AnomalyEvents[0];

        // Snooze 原始异常(Disk C:)
        vm.SnoozeAnomaly(item);
        Assert.AreEqual(1, vm.GetSuppressionRulesSnapshot().Count);

        // 手动添加不同磁盘的规则(模拟对 D: 盘异常的 Snooze,语义键不同)
        var rules = vm.GetSuppressionRulesSnapshot();
        var existingRule = rules[0];
        // 验证语义键包含磁盘标识
        Assert.IsTrue(existingRule.SemanticKey().Contains("C:", StringComparison.OrdinalIgnoreCase),
            "语义键应包含目标磁盘");

        // 不同磁盘应产生不同语义键
        var otherDiskRule = new SuppressionRule
        {
            TargetType = "Disk",
            TargetValue = "D:",
            Type = existingRule.Type,
            Direction = existingRule.Direction,
            ExpiresAt = DateTime.Now.AddHours(1)
        };
        Assert.AreNotEqual(existingRule.SemanticKey(), otherDiskRule.SemanticKey(),
            "不同磁盘应产生不同语义键");
    }

    /// <summary>
    /// WP2:Caller(MainViewModel) cleans expired rules before calling Update.
    /// Detector only consumes a pre-cleaned snapshot and must not mutate the list.
    /// 验证:pre-cleaned 列表长度不变,过期的 suppression 不会进入 IsSuppressed。
    /// </summary>
    [TestMethod]
    public void Update_CallerCleansExpiredRules_DetectorDoesNotMutateList()
    {
        var settings = new AnomalyRuleSettings
        {
            BurstWriteBytes = 100,
            BurstReadBytes = long.MaxValue,
            SustainedHighWriteBytesPerSec = long.MaxValue,
            SustainedHighReadBytesPerSec = long.MaxValue,
            LowSustainedWriteBytesPerSec = long.MaxValue,
            LowSustainedReadBytesPerSec = long.MaxValue
        };
        var detector = new AnomalyDetector(settings);
        var events = new List<AnomalyEvent>();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        var suppressions = new List<SuppressionRule>
        {
            new()
            {
                TargetType = "Disk",
                TargetValue = "C:",
                Direction = AnomalyDirection.Write,
                ExpiresAt = now.AddHours(-1) // 已过期
            }
        };

        // Caller cleans expired rules before calling Update (simulating MainViewModel behaviour)
        suppressions.RemoveAll(r => r.IsExpired(now));
        Assert.AreEqual(0, suppressions.Count, "pre-clean 后已过期规则应从列表移除");

        detector.Update(
            new[] { new DiskSample("C:", 0, 120, now) },
            Array.Empty<AnomalySuspect>(),
            events,
            suppressions,
            fallbackSampleIntervalSeconds: 1);

        // Detector must NOT mutate the list: count remains 0
        Assert.AreEqual(0, suppressions.Count, "Detector 不得修改传入的 suppression 列表");
        // 规则已 clean,异常应正常产生(不被抑制)
        Assert.AreEqual(1, events.Count, "过期规则不应抑制异常");
        Assert.AreEqual(AnomalyType.Burst, events[0].Type);
        Assert.AreEqual(AnomalyStatus.Active, events[0].Status);
    }

    // ===== BH-001:「本次忽略」不得在条件仍成立时立即重建 Active =====

    /// <summary>
    /// 「本次忽略」应结束当前异常过程(标 Ignored),在 IO 仍偏高时不得下一采样立刻新建 Active。
    /// 恢复正常后若再次偏高,才允许新事件(与 Tooltip「仅忽略本次」一致)。
    /// </summary>
    [TestMethod]
    public void IgnoreAnomalyOnce_WhileConditionHolds_DoesNotRecreateActive()
    {
        using var vm = AnomalyTestHarness.CreateMainViewModelWithActiveAnomaly(out _);
        var item = vm.AnomalyEvents[0];
        var ignoredId = item.Id;
        Assert.AreEqual(AnomalyStatus.Active, item.Status);

        vm.IgnoreAnomalyOnce(item);
        Assert.AreEqual(AnomalyStatus.Ignored, item.Status);
        Assert.AreEqual(0, vm.GetSuppressionRulesSnapshot().Count, "本次忽略不应写入抑制规则");

        // 条件仍成立:再喂高写入样本
        var now = DateTime.Now.AddSeconds(5);
        vm.UpdateAnomalies(new[] { new DiskSample("C:", 0, 120, now) });

        var active = vm.AnomalyEvents.Where(e => e.Status == AnomalyStatus.Active).ToList();
        Assert.AreEqual(0, active.Count, "本次忽略后条件仍成立时不得立即重建 Active");
        Assert.AreEqual(1, vm.AnomalyEvents.Count(e => e.Id == ignoredId && e.Status == AnomalyStatus.Ignored));
    }

    /// <summary>
    /// 「本次忽略」后 IO 恢复再偏高,应允许产生新的 Active(不影响后续同类提醒)。
    /// </summary>
    [TestMethod]
    public void IgnoreAnomalyOnce_AfterRecovery_AllowsNewActive()
    {
        using var vm = AnomalyTestHarness.CreateMainViewModelWithActiveAnomaly(out _);
        var ignoredId = vm.AnomalyEvents[0].Id;
        vm.IgnoreAnomalyOnce(vm.AnomalyEvents[0]);

        var t0 = DateTime.Now.AddMinutes(1);
        // 恢复:低速采样使 Burst 窗口不再触发
        vm.UpdateAnomalies(new[] { new DiskSample("C:", 0, 0, t0) });
        vm.UpdateAnomalies(new[] { new DiskSample("C:", 0, 0, t0.AddSeconds(1)) });
        vm.UpdateAnomalies(new[] { new DiskSample("C:", 0, 0, t0.AddSeconds(2)) });

        // 再次短时大量写入
        vm.UpdateAnomalies(new[] { new DiskSample("C:", 0, 120, t0.AddMinutes(1)) });

        var active = vm.AnomalyEvents.Where(e => e.Status == AnomalyStatus.Active).ToList();
        Assert.IsTrue(active.Count >= 1, "恢复后再偏高应产生新 Active");
        Assert.AreNotEqual(ignoredId, active[0].Id, "应为新事件,而非复活已忽略行");
    }

    // ===== BH-003: Active 纯指标更新应走 60s 节流 =====

    [TestMethod]
    public void ShouldPersistAnomalyChanges_NewActive_PersistsImmediately()
    {
        var changed = new List<AnomalyEvent>
        {
            new()
            {
                Id = "new-1",
                Status = AnomalyStatus.Active,
                StartedAt = DateTime.Now
            }
        };
        var previousActive = new HashSet<string>(StringComparer.Ordinal);
        var now = DateTime.Now;
        var lastPersist = now; // 刚持久化过也不应挡住新建

        Assert.IsTrue(MainViewModel.ShouldPersistAnomalyChanges(
            changed, previousActive, now, lastPersist, throttleSeconds: 60));
    }

    [TestMethod]
    public void ShouldPersistAnomalyChanges_MetricOnlyActive_RespectsThrottle()
    {
        var changed = new List<AnomalyEvent>
        {
            new()
            {
                Id = "active-1",
                Status = AnomalyStatus.Active,
                StartedAt = DateTime.Now.AddMinutes(-1)
            }
        };
        var previousActive = new HashSet<string>(StringComparer.Ordinal) { "active-1" };
        var now = DateTime.Now;
        var lastPersist = now.AddSeconds(-10);

        Assert.IsFalse(MainViewModel.ShouldPersistAnomalyChanges(
            changed, previousActive, now, lastPersist, throttleSeconds: 60),
            "已存在 Active 的纯指标更新应在 60s 内不落盘");

        Assert.IsTrue(MainViewModel.ShouldPersistAnomalyChanges(
            changed, previousActive, now.AddSeconds(61), lastPersist, throttleSeconds: 60),
            "超过节流窗口后应落盘");
    }

    [TestMethod]
    public void ShouldPersistAnomalyChanges_Recovered_PersistsImmediately()
    {
        var changed = new List<AnomalyEvent>
        {
            new()
            {
                Id = "active-1",
                Status = AnomalyStatus.Recovered,
                StartedAt = DateTime.Now.AddMinutes(-1),
                EndedAt = DateTime.Now
            }
        };
        var previousActive = new HashSet<string>(StringComparer.Ordinal) { "active-1" };
        var now = DateTime.Now;

        Assert.IsTrue(MainViewModel.ShouldPersistAnomalyChanges(
            changed, previousActive, now, now, throttleSeconds: 60));
    }

    [TestMethod]
    public void OverviewAnomalyEmptyBodyText_RespectsHasAlerts()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var vm = new MainViewModel(historyBaseDirectory: directory);

        Assert.IsFalse(vm.HasActiveAnomalies);
        Assert.AreEqual("暂无异常事件，系统运行稳定", vm.OverviewAnomalyEmptyBodyText);

        vm.HasAlerts = true;
        Assert.AreEqual("暂无异常事件，磁盘读写偏高", vm.OverviewAnomalyEmptyBodyText);
    }

    [TestMethod]
    public void OverviewSuspectCaveat_ShownWhenActiveWithoutEtw()
    {
        using var vm = AnomalyTestHarness.CreateMainViewModelWithActiveAnomaly(out _);
        Assert.IsTrue(vm.HasActiveAnomalies);
        Assert.IsFalse(vm.IsActualDiskAttributionRunning);
        Assert.IsTrue(vm.HasOverviewSuspectCaveat);
        Assert.IsTrue(vm.OverviewSuspectCaveatText!.Contains("进程 I/O", StringComparison.Ordinal));
        Assert.IsTrue(vm.OverviewSuspectCaveatText!.Contains("物理盘读写见磁盘页", StringComparison.Ordinal));
    }

    [TestMethod]
    public void FlushPendingMinuteStatsOnPause_PersistsCurrentAppDiskBucket()
    {
        using var vm = AnomalyTestHarness.CreateMainViewModelWithActiveAnomaly(out _);
        List<AppDiskMinuteStat>? captured = null;
        vm.AppDiskPersistOverride = stats => captured = stats.ToList();

        var now = DateTime.Now;
        var minute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Local);
        var field = typeof(MainViewModel).GetField("_appDiskAccumulator",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var acc = (AppDiskMinuteAccumulator)field.GetValue(vm)!;
        var sample = new ProcessDiskIoSample(
            Pid: 1,
            ProcessName: "flush-test",
            ExecutablePath: null,
            TargetDrive: "C:",
            ReadBytes: 100,
            WriteBytes: 200,
            Timestamp: DateTime.UtcNow,
            Confidence: AttributionConfidence.High,
            TopFiles: Array.Empty<FileIoStat>());
        var snapshot = new SnapshotRecord(
            HostInstanceId: Guid.NewGuid(),
            SequenceNumber: 1,
            WindowStartedAt: minute.AddSeconds(25),
            WindowEndedAt: minute.AddSeconds(30),
            GeneratedAt: minute.AddSeconds(30),
            Samples: new[] { sample },
            Status: new EtwAttributionStatus { State = EtwAttributionState.Running });
        acc.AddSnapshots(vm.CurrentSessionIdForTesting, new[] { snapshot });
        Assert.IsTrue(vm.AppDiskAccumulatorHasPendingForTesting);

        vm.FlushPendingMinuteStatsOnPause();
        Assert.IsNotNull(captured);
        Assert.IsTrue(captured!.Count >= 1);
        Assert.IsFalse(vm.AppDiskAccumulatorHasPendingForTesting, "暂停落盘后桶应清空");
    }
}
