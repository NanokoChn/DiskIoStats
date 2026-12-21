using System.Globalization;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Collector;
using DiskIoStats.Config;
using DiskIoStats.Converters;
using DiskIoStats.Localization;
using DiskIoStats.Models;
using DiskIoStats.Stats;
using DiskIoStats.Support;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

/// <summary>
/// i18n(Task 5B)英文模式回归:排行口径、应用排行 ViewModel、归因置信度转换器、
/// 物理盘采集降级状态与版本清单解析错误在 en-US 下使用统一术语表文案、零 CJK 泄漏。
/// 注意:多个展示属性在字段初始化器里按"构造时的语言"取值,
/// 因此必须先 SetLanguageForTesting 再构造对象,并在 finally 中 ResetForTesting,避免污染其他测试。
/// </summary>
[TestClass]
public sealed class RankingFocusModeEnglishTests
{
    [TestMethod]
    public void RankingFocusMode_English_UsesShortHeadersWithoutCjk()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            Assert.AreEqual("Speed", RankingFocusMode.DisplayName(RankingFocusMode.Speed));
            Assert.AreEqual("Since Start", RankingFocusMode.DisplayName(RankingFocusMode.SinceStart));
            Assert.AreEqual("Last 1h", RankingFocusMode.DisplayName(RankingFocusMode.LastHour));

            Assert.AreEqual("Total Speed", RankingFocusMode.TotalHeader(RankingFocusMode.Speed));
            Assert.AreEqual("Start Total", RankingFocusMode.TotalHeader(RankingFocusMode.SinceStart));
            Assert.AreEqual("1h Total", RankingFocusMode.TotalHeader(RankingFocusMode.LastHour));

            Assert.AreEqual("Write", RankingFocusMode.WriteHeader(RankingFocusMode.Speed));
            Assert.AreEqual("Start Write", RankingFocusMode.WriteHeader(RankingFocusMode.SinceStart));
            Assert.AreEqual("1h Write", RankingFocusMode.WriteHeader(RankingFocusMode.LastHour));

            Assert.AreEqual("Read", RankingFocusMode.ReadHeader(RankingFocusMode.Speed));
            Assert.AreEqual("Start Read", RankingFocusMode.ReadHeader(RankingFocusMode.SinceStart));
            Assert.AreEqual("1h Read", RankingFocusMode.ReadHeader(RankingFocusMode.LastHour));

            foreach (var mode in RankingFocusMode.Options)
            {
                foreach (var text in new[]
                         {
                             RankingFocusMode.DisplayName(mode),
                             RankingFocusMode.TotalHeader(mode),
                             RankingFocusMode.WriteHeader(mode),
                             RankingFocusMode.ReadHeader(mode)
                         })
                {
                    EnglishTextAssert.NoCjk(text, "排行口径英文文案");
                    Assert.IsTrue(text.Length <= 12, $"窄列头必须足够短以免被裁切:{text}");
                }
            }
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void RankingFocusMode_Chinese_KeepsOriginalHeaders()
    {
        try
        {
            L.SetLanguageForTesting(L.ZhCn);

            Assert.AreEqual("速率", RankingFocusMode.DisplayName(RankingFocusMode.Speed));
            Assert.AreEqual("本次", RankingFocusMode.DisplayName(RankingFocusMode.SinceStart));
            Assert.AreEqual("近 1h", RankingFocusMode.DisplayName(RankingFocusMode.LastHour));

            Assert.AreEqual("总速度", RankingFocusMode.TotalHeader(RankingFocusMode.Speed));
            Assert.AreEqual("本次合计", RankingFocusMode.TotalHeader(RankingFocusMode.SinceStart));
            Assert.AreEqual("近1h合计", RankingFocusMode.TotalHeader(RankingFocusMode.LastHour));

            Assert.AreEqual("写入", RankingFocusMode.WriteHeader(RankingFocusMode.Speed));
            Assert.AreEqual("本次写", RankingFocusMode.WriteHeader(RankingFocusMode.SinceStart));
            Assert.AreEqual("近1h写入", RankingFocusMode.WriteHeader(RankingFocusMode.LastHour));

            Assert.AreEqual("读取", RankingFocusMode.ReadHeader(RankingFocusMode.Speed));
            Assert.AreEqual("本次读", RankingFocusMode.ReadHeader(RankingFocusMode.SinceStart));
            Assert.AreEqual("近1h读取", RankingFocusMode.ReadHeader(RankingFocusMode.LastHour));
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void RankingFocusMode_Keys_StayAsciiAndUnchanged()
    {
        CollectionAssert.AreEqual(
            new[] { "Speed", "SinceStart", "LastHour" },
            RankingFocusMode.Options,
            "口径常量是逻辑键,不得随语言变化");
        Assert.AreEqual(RankingFocusMode.Speed, RankingFocusMode.Normalize("speed"), "大小写不敏感归一");
        Assert.AreEqual(RankingFocusMode.LastHour, RankingFocusMode.Normalize("LastHour"));
        Assert.AreEqual(RankingFocusMode.Speed, RankingFocusMode.Normalize(null), "非法值回退速率口径");
    }
}

/// <summary>应用排行 ViewModel 与条目在 en-US 下的筛选项、状态条、路径与副行文案。</summary>
[TestClass]
public sealed class ProcessListViewModelEnglishTests
{
    [TestMethod]
    public void FilterAndPeriodOptions_English_LabelsFollowGlossaryAndKeysStayAscii()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);
            var viewModel = new ProcessListViewModel();

            EnglishTextAssert.Option(viewModel.ActivityFilterOptions, ProcessFilterKeys.Active, "Active Only");
            EnglishTextAssert.Option(viewModel.ActivityFilterOptions, ProcessFilterKeys.All, "All Apps");
            EnglishTextAssert.Option(viewModel.RankingFocusOptions, RankingFocusMode.Speed, "Speed");
            EnglishTextAssert.Option(viewModel.RankingFocusOptions, RankingFocusMode.SinceStart, "Since Start");
            EnglishTextAssert.Option(viewModel.RankingFocusOptions, RankingFocusMode.LastHour, "Last 1h");
            EnglishTextAssert.Option(viewModel.AccumulationPeriodOptions, AccumulationPeriodKeys.SinceStart, "Since Start");
            EnglishTextAssert.Option(viewModel.AccumulationPeriodOptions, AccumulationPeriodKeys.LastHour, "1h");
            EnglishTextAssert.Option(viewModel.AccumulationPeriodOptions, AccumulationPeriodKeys.Today, "Today");

            foreach (var option in viewModel.ActivityFilterOptions
                         .Concat(viewModel.RankingFocusOptions)
                         .Concat(viewModel.AccumulationPeriodOptions))
            {
                Assert.IsTrue(option.Key.All(char.IsAscii), $"筛选 Key 必须是 ASCII: {option.Key}");
                EnglishTextAssert.NoCjk(option.Label, $"筛选 Label({option.Key})");
            }

            Assert.AreEqual("Waiting for samples...", viewModel.StatusText);
            EnglishTextAssert.NoCjk(viewModel.HintText, "排行页说明条");
            StringAssert.Contains(viewModel.HintText, "Process I/O");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void StatusTexts_English_FollowGlossaryAndUsePlurals()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);
            var viewModel = new ProcessListViewModel();
            var now = new DateTime(2026, 7, 4, 12, 0, 0);

            viewModel.SetError("counter unavailable");
            Assert.AreEqual("Collection failed: counter unavailable", viewModel.StatusText);

            viewModel.ResetSinceStart();
            Assert.AreEqual("App Ranking since-start statistics have been reset", viewModel.StatusText);

            viewModel.UpdateProcesses(new[]
            {
                new ProcessIoSample("chrome", 10, @"C:\Program Files\Chrome\chrome.exe", 1000, 2000, 100, 200, now)
            });
            StringAssert.Contains(viewModel.StatusText, "· 1 app (sampled processes 1)");
            EnglishTextAssert.NoCjk(viewModel.StatusText, "单应用状态条");

            viewModel.UpdateProcesses(new[]
            {
                new ProcessIoSample("chrome", 10, @"C:\Program Files\Chrome\chrome.exe", 1000, 2000, 100, 200, now),
                new ProcessIoSample("notepad", 20, @"C:\Windows\System32\notepad.exe", 500, 500, 50, 50, now)
            });
            StringAssert.Contains(viewModel.StatusText, "· 2 apps (sampled processes 2)");
            EnglishTextAssert.NoCjk(viewModel.StatusText, "多应用状态条");

            viewModel.SetDisabled();
            Assert.AreEqual("App Ranking is off", viewModel.StatusText);
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void HiddenApplicationSuffix_English_FollowsCount()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);
            var viewModel = new ProcessListViewModel();

            viewModel.HiddenApplicationCount = 1;
            Assert.AreEqual(" app", viewModel.HiddenApplicationSuffixText);

            viewModel.HiddenApplicationCount = 3;
            Assert.AreEqual(" apps", viewModel.HiddenApplicationSuffixText);
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void ProcessItems_English_IdentityActivityAndPathTextsFollowGlossary()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);
            var viewModel = new ProcessListViewModel();
            var now = new DateTime(2026, 7, 4, 12, 0, 0);

            var samples = new[]
            {
                new ProcessIoSample("chrome", 10, @"C:\Program Files\Chrome\chrome.exe", 1000, 2000, 100, 200, now),
                new ProcessIoSample("chrome", 11, @"C:\Program Files\Chrome\chrome.exe", 3000, 4000, 300, 400, now),
                new ProcessIoSample("worker", 20, @"C:\Tools\worker.exe", 100, 100, 10, 10, now),
                new ProcessIoSample("worker", 21, @"D:\Tools\worker.exe", 100, 3000, 10, 300, now),
                new ProcessIoSample("worker", 22, null, 100, 200, 10, 20, now)
            };

            // 新条目首轮只走构造路径,IsActive 由下一轮 Update 才刷新,因此跑两轮再断言活跃文案。
            viewModel.UpdateProcesses(samples);
            viewModel.UpdateProcesses(samples);

            var chrome = viewModel.Processes.Single(p => p.ProcessName == "chrome");
            Assert.AreEqual("Multiple", chrome.PidText);
            Assert.AreEqual("2", chrome.InstanceCountText);
            Assert.AreEqual("Path complete", chrome.LocationCompletenessText);
            Assert.AreEqual(@"C:\Program Files\Chrome\chrome.exe", chrome.ExecutablePathText);
            Assert.AreEqual("Executable drive: C:; 1 path identified", chrome.LocationSummaryText);
            Assert.AreEqual("Active · 2 instances", chrome.ActivityStatusText);
            Assert.AreEqual("Active Apps", chrome.ActivityGroupName);

            var worker = viewModel.Processes.Single(p => p.ProcessName == "worker");
            Assert.AreEqual("Multiple", worker.PidText);
            Assert.AreEqual("3", worker.InstanceCountText);
            Assert.AreEqual(@"D:\Tools\worker.exe (+1 more path)", worker.ExecutablePathText);
            Assert.AreEqual("Some paths unknown (2/3)", worker.LocationCompletenessText);
            Assert.AreEqual("Executable drive: D: +1; 2 paths identified", worker.LocationSummaryText);
            Assert.AreEqual("Active · 3 instances", worker.ActivityStatusText);

            foreach (var text in new[]
                     {
                         chrome.PidText, chrome.InstanceCountText, chrome.LocationCompletenessText,
                         chrome.ExecutablePathText, chrome.LocationSummaryText, chrome.ActivityStatusText,
                         chrome.ActivityGroupName, worker.PidText, worker.InstanceCountText,
                         worker.ExecutablePathText, worker.LocationCompletenessText,
                         worker.LocationSummaryText, worker.ActivityStatusText, worker.ActivityGroupName
                     })
            {
                EnglishTextAssert.NoCjk(text, "应用条目英文文案");
            }
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void ProcessItem_English_RuleHitHintUsesGlossaryActions()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            var item = new ProcessItemViewModel("chrome", 10, "1 B/s", "2 B/s", "3 B/s");
            Assert.IsFalse(item.HasRuleHit);

            item.ApplyRankingOverlay(RankingFocusMode.Speed, "write 50 MB/s");

            Assert.IsTrue(item.HasRuleHit);
            StringAssert.StartsWith(item.RuleHitHint, "High: write 50 MB/s.");
            StringAssert.Contains(item.RuleHitHint, "acknowledge");
            StringAssert.Contains(item.RuleHitHint, "ignore once");
            StringAssert.Contains(item.RuleHitHint, "snooze 1h");
            EnglishTextAssert.NoCjk(item.RuleHitHint, "规则命中提示");
        }
        finally
        {
            L.ResetForTesting();
        }
    }
}

/// <summary>归因置信度转换器在两种语言下的文案。</summary>
[TestClass]
public sealed class AttributionConfidenceTextConverterEnglishTests
{
    [TestMethod]
    public void Convert_English_ReturnsEnglishLabelsAndKeepsUnknownValues()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);
            var converter = new AttributionConfidenceTextConverter();

            Assert.AreEqual("High confidence",
                converter.Convert(AttributionConfidence.High, typeof(string), null!, CultureInfo.InvariantCulture));
            Assert.AreEqual("Low confidence",
                converter.Convert(AttributionConfidence.Low, typeof(string), null!, CultureInfo.InvariantCulture));
            Assert.AreEqual("legacy",
                converter.Convert("legacy", typeof(string), null!, CultureInfo.InvariantCulture),
                "未知值原样返回,不得本地化成调试风格文本");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void Convert_Chinese_KeepsOriginalLabels()
    {
        try
        {
            L.SetLanguageForTesting(L.ZhCn);
            var converter = new AttributionConfidenceTextConverter();

            Assert.AreEqual("高置信",
                converter.Convert(AttributionConfidence.High, typeof(string), null!, CultureInfo.InvariantCulture));
            Assert.AreEqual("低置信",
                converter.Convert(AttributionConfidence.Low, typeof(string), null!, CultureInfo.InvariantCulture));
        }
        finally
        {
            L.ResetForTesting();
        }
    }
}

/// <summary>物理盘采集器面向用户的降级状态文案在 en-US 下不得泄漏中文。</summary>
[TestClass]
public sealed class PhysicalDiskIoCollectorEnglishTests
{
    private static readonly DateTime T0 = new(2026, 11, 23, 10, 0, 0);

    [TestMethod]
    public void Collect_CounterReadException_EnglishStatusTextHasNoCjk()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            var counters = new FakeCounterSource
            {
                Frames = new[] { new PhysicalDiskCounterFrame("0", 1000, 2000) }
            };
            var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "SSD"));
            var clock = new FakeClock(T0);
            using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);
            collector.Collect();

            counters.Throw = true;
            clock.Advance(TimeSpan.FromSeconds(2));

            var failed = collector.Collect();

            StringAssert.Contains(failed.StatusText, "Failed to read physical disk counters");
            EnglishTextAssert.NoCjk(failed.StatusText, "计数读取失败降级说明");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void Collect_AbsentInstance_EnglishStatusTextExplainsIdentityPause()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            var counters = new FakeCounterSource
            {
                Frames = new[] { new PhysicalDiskCounterFrame("0", 1000, 2000) }
            };
            var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "SSD"));
            var clock = new FakeClock(T0);
            using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);
            collector.Collect();

            counters.Frames = Array.Empty<PhysicalDiskCounterFrame>();
            clock.Advance(TimeSpan.FromSeconds(2));

            var absent = collector.Collect();

            Assert.IsNotNull(absent.StatusText);
            Assert.IsTrue(absent.StatusText!.Contains("identity", StringComparison.OrdinalIgnoreCase),
                $"实例缺席应说明身份待确认,实际:{absent.StatusText}");
            EnglishTextAssert.NoCjk(absent.StatusText, "实例缺席降级说明");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void Collect_DuplicateInstanceNumbers_EnglishStatusTextHasNoCjk()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            var counters = new FakeCounterSource
            {
                Frames = new[]
                {
                    new PhysicalDiskCounterFrame("0", 1000, 2000),
                    new PhysicalDiskCounterFrame("0 C:", 1000, 2000)
                }
            };
            var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "SSD"));
            var clock = new FakeClock(T0);
            using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);

            var batch = collector.Collect();

            StringAssert.Contains(batch.StatusText, "share a disk number");
            EnglishTextAssert.NoCjk(batch.StatusText, "同号多实例降级说明");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void Collect_AfterDispose_EnglishStatusTextHasNoCjk()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            var counters = new FakeCounterSource();
            var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "SSD"));
            var clock = new FakeClock(T0);
            var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);
            collector.Dispose();

            var batch = collector.Collect();

            StringAssert.Contains(batch.StatusText, "Collector disposed");
            EnglishTextAssert.NoCjk(batch.StatusText, "采集器释放后状态");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    private static PhysicalDiskDescriptor Device(
        uint number, string? uniqueIdFormat, string? uniqueId, string label, params string[] volumes) =>
        new(number, uniqueIdFormat, uniqueId, label, volumes);

    private static PhysicalDiskTopologySnapshot Known(params PhysicalDiskDescriptor[] devices) =>
        new(devices, IsKnown: true, StatusText: null);

    private sealed class FakeCounterSource : IPhysicalDiskCounterSource
    {
        public IReadOnlyList<PhysicalDiskCounterFrame> Frames { get; set; } =
            Array.Empty<PhysicalDiskCounterFrame>();
        public bool Throw { get; set; }

        public IReadOnlyList<PhysicalDiskCounterFrame> Read()
        {
            if (Throw) throw new InvalidOperationException("counter unavailable");
            return Frames;
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeTopologyProvider : IPhysicalDiskTopologyProvider
    {
        private PhysicalDiskTopologySnapshot _snapshot = Known();
        private long _revision;

        public FakeTopologyProvider(params PhysicalDiskDescriptor[] devices)
        {
            Snapshot = Known(devices);
        }

        /// <summary>每次赋值视为一次刷新完成,版本递增。</summary>
        public PhysicalDiskTopologySnapshot Snapshot
        {
            get => _snapshot;
            set => _snapshot = value with { Revision = ++_revision };
        }

        public int RefreshRequests { get; private set; }

        public PhysicalDiskTopologySnapshot GetSnapshot() => Snapshot;

        public void RequestRefresh() => RefreshRequests++;

        public void Dispose()
        {
        }
    }

    private sealed class FakeClock
    {
        private DateTime _now;
        private double _monotonic;

        public FakeClock(DateTime start)
        {
            _now = start;
        }

        public DateTime Now() => _now;

        public double MonotonicSeconds() => _monotonic;

        public void Advance(TimeSpan delta)
        {
            _now = _now.Add(delta);
            _monotonic += delta.TotalSeconds;
        }
    }
}

/// <summary>版本清单解析错误在两种语言下的文案与键集合一致性。</summary>
[TestClass]
public sealed class SupportManifestParserEnglishTests
{
    private static readonly (string Json, string Key)[] ErrorCases =
    {
        ("   ", "Support.Manifest.Invalid"),
        ("{", "Support.Manifest.NotJson"),
        ("{\"schemaVersion\":2,\"version\":\"1.0.0\"}", "Support.Manifest.UnknownSchema"),
        ("{\"schemaVersion\":1,\"version\":\"1.0.0\"}", "Support.Manifest.InvalidBuild"),
        ("{\"schemaVersion\":1,\"version\":\"  \",\"build\":9}", "Support.Manifest.MissingVersion"),
        ("{\"schemaVersion\":1,\"version\":\"1.0.0\",\"build\":9,\"downloadUrl\":\"http://example.com/x\"}",
            "Support.Manifest.InvalidDownloadUrl"),
        ("{\"schemaVersion\":1,\"version\":\"1.0.0\",\"build\":9," +
         "\"downloadUrl\":\"https://github.com/o/r/releases/latest\",\"requiresFullFolder\":false}",
            "Support.Manifest.FullFolderOnly")
    };

    [TestMethod]
    public void TryParse_English_ErrorsComeFromLanguagePackWithoutCjk()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);
            var en = L.LoadDictionaryForTesting(L.EnUs);

            foreach (var (json, key) in ErrorCases)
            {
                Assert.IsFalse(LatestManifestParser.TryParse(json, true, out var manifest, out var error),
                    $"应解析失败:{key}");
                Assert.IsNull(manifest);
                Assert.AreEqual(en[key], error, $"错误文案应来自语言包键 {key}");
                EnglishTextAssert.NoCjk(error, $"清单解析错误({key})");
            }
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void TryParse_Chinese_KeepsOriginalErrorTexts()
    {
        try
        {
            L.SetLanguageForTesting(L.ZhCn);
            var zh = L.LoadDictionaryForTesting(L.ZhCn);

            Assert.AreEqual("无效的版本清单", zh["Support.Manifest.Invalid"]);
            Assert.AreEqual("版本清单不是合法 JSON", zh["Support.Manifest.NotJson"]);
            Assert.AreEqual("无法识别的清单版本", zh["Support.Manifest.UnknownSchema"]);
            Assert.AreEqual("build 必须为正整数", zh["Support.Manifest.InvalidBuild"]);
            Assert.AreEqual("version 不能为空", zh["Support.Manifest.MissingVersion"]);
            Assert.AreEqual("downloadUrl 不是合法的 GitHub Release 页", zh["Support.Manifest.InvalidDownloadUrl"]);
            Assert.AreEqual("当前版本只支持整目录安装包", zh["Support.Manifest.FullFolderOnly"]);

            foreach (var (json, key) in ErrorCases)
            {
                Assert.IsFalse(LatestManifestParser.TryParse(json, true, out _, out var error));
                Assert.AreEqual(zh[key], error, $"中文错误文案应保持不变:{key}");
            }
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void TryParse_ValidManifest_StillSucceedsInBothLanguages()
    {
        const string json =
            "{\"schemaVersion\":1,\"version\":\"1.2.3\",\"build\":42," +
            "\"downloadUrl\":\"https://github.com/o/r/releases/latest\"}";

        foreach (var lang in new[] { L.ZhCn, L.EnUs })
        {
            try
            {
                L.SetLanguageForTesting(lang);

                Assert.IsTrue(LatestManifestParser.TryParse(json, true, out var manifest, out var error),
                    $"合法清单在 {lang} 下应解析成功");
                Assert.AreEqual(string.Empty, error);
                Assert.IsNotNull(manifest);
                Assert.AreEqual("1.2.3", manifest!.Version);
                Assert.AreEqual(42, manifest.Build);
            }
            finally
            {
                L.ResetForTesting();
            }
        }
    }
}
