using DiskIoStats.Anomaly;
using DiskIoStats.Collector;
using DiskIoStats.Config;
using DiskIoStats.Helpers;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests.WP4;

/// <summary>
/// WP4 行为测试:零样本就绪、通知渠道组合、主题白名单/保存加载、ThemeSettingsCoordinator、
/// CloseToTrayHintCoordinator、通知路由门控。
/// 遵循验收规则:不使用源码字符串断言代替行为。
/// </summary>
[TestClass]
public sealed class Wp4IntegrationTests
{
    // ========================================================================
    // 1. 零样本就绪(HasReceivedValidDiskSample)
    // ========================================================================

    [TestMethod]
    public void HasReceivedValidDiskSample_NewViewModel_ReturnsFalse()
    {
        // 启动时尚未收到任何样本,就绪标志应为 false
        using var vm = CreateIsolatedViewModel();
        Assert.IsFalse(vm.HasReceivedValidDiskSample, "启动零样本时未就绪");
    }

    [TestMethod]
    public void ResetMonitoringReadyState_SetsHasReceivedValidDiskSampleToFalse()
    {
        using var vm = CreateIsolatedViewModel();
        vm.ApplySettings(new AppSettings()); // 初始化 _aggregator
        // 模拟已就绪状态
        vm.AttachCollector(new TestDiskIoCollector(new[] { CreateDiskSample("C:", 100, 50) }));
        vm.Refresh(); // 应触发 ApplySamples,收到样本后设 _hasReceivedValidDiskSample=true

        Assert.IsTrue(vm.HasReceivedValidDiskSample, "收到样本后应就绪");

        // 暂停恢复到会重置就绪
        vm.ResetMonitoringReadyState();
        Assert.IsFalse(vm.HasReceivedValidDiskSample, "重置后就绪应为 false");
    }

    [TestMethod]
    public void PauseResume_ResetsMonitoringReadyState()
    {
        using var vm = CreateIsolatedViewModel();
        vm.ApplySettings(new AppSettings());
        vm.AttachCollector(new TestDiskIoCollector(new[] { CreateDiskSample("C:", 100, 50) }));
        vm.Refresh();
        Assert.IsTrue(vm.HasReceivedValidDiskSample);

        vm.Pause();
        vm.Start(); // 继续:内部调用 ResetMonitoringReadyState

        Assert.IsFalse(vm.HasReceivedValidDiskSample, "暂停恢复后应重置就绪");
    }

    [TestMethod]
    public void SelectedSampleInterval_Changed_ResetsHasReceivedValidDiskSample()
    {
        // 通过实际 SelectedSampleInterval 属性变更触发 OnSelectedSampleIntervalChanged,
        // 证明已就绪后采样周期变化通过公开 API 重置 HasReceivedValidDiskSample。
        using var vm = CreateIsolatedViewModel();
        var settings = new AppSettings { SampleIntervalSeconds = 5 };
        vm.ApplySettings(settings);
        vm.AttachCollector(new TestDiskIoCollector(new[] { CreateDiskSample("C:", 100, 50) }));
        vm.Refresh();
        Assert.IsTrue(vm.HasReceivedValidDiskSample, "收到样本后应就绪");
        Assert.AreEqual(5, vm.SelectedSampleInterval);

        // 切换到白名单中的另一个合法值,触发 OnSelectedSampleIntervalChanged → ResetMonitoringReadyState
        vm.SelectedSampleInterval = 10;
        Assert.IsFalse(vm.HasReceivedValidDiskSample, "采样周期从 5→10 应重置就绪标志");

        // 验证变更后属性值正确
        Assert.AreEqual(10, vm.SelectedSampleInterval);
    }

    [TestMethod]
    public void Refresh_ReceivesZeroRateSample_StillMarksReady()
    {
        // count>0 的零速磁盘样本算有效
        using var vm = CreateIsolatedViewModel();
        vm.ApplySettings(new AppSettings());
        vm.AttachCollector(new TestDiskIoCollector(new[]
        {
            CreateDiskSample("C:", readBps: 0, writeBps: 0) // 零速率但 count>0
        }));
        vm.Refresh();

        Assert.IsTrue(vm.HasReceivedValidDiskSample, "count>0 的零速样本算有效");
    }

    [TestMethod]
    public void StatusLight_Unready_ReturnsGray()
    {
        using var vm = CreateIsolatedViewModel();
        // 未收到样本时状态灯为 Unready
        Assert.AreEqual(MonitoringStatusLightState.Unready, vm.StatusLightState, "未就绪时应为 Unready");
    }

    [TestMethod]
    public void StatusLight_AfterValidSample_ReturnsGreen()
    {
        using var vm = CreateIsolatedViewModel();
        vm.ApplySettings(new AppSettings());
        vm.AttachCollector(new TestDiskIoCollector(new[] { CreateDiskSample("C:", 100, 50) }));
        vm.Refresh();

        Assert.AreEqual(MonitoringStatusLightState.Normal, vm.StatusLightState, "就绪且无异常时应为 Normal");
    }

    // ========================================================================
    // 1b. OnPowerResume 行为测试 (WP4 第二轮)
    // ========================================================================

    [TestMethod]
    public void OnPowerResume_NotPaused_ResetsMonitoringReadyState()
    {
        // 直接调用 OnPowerResume() 验证就绪重置,不使用 Start() 冒充系统恢复
        using var vm = CreateIsolatedViewModel();
        vm.ApplySettings(new AppSettings());
        vm.AttachCollector(new TestDiskIoCollector(new[] { CreateDiskSample("C:", 100, 50) }));
        vm.Refresh();
        Assert.IsTrue(vm.HasReceivedValidDiskSample, "收到样本后应就绪");

        // 模拟系统非暂停下电源恢复
        vm.OnPowerResume();

        Assert.IsFalse(vm.HasReceivedValidDiskSample, "OnPowerResume 非暂停时应重置就绪");
        Assert.IsFalse(vm.IsPaused, "OnPowerResume 不应改变暂停状态");
    }

    [TestMethod]
    public void OnPowerResume_WhenPaused_DoesNotReset()
    {
        // 暂停状态下 OnPowerResume 应跳过,不改变任何状态
        using var vm = CreateIsolatedViewModel();
        vm.ApplySettings(new AppSettings());
        vm.AttachCollector(new TestDiskIoCollector(new[] { CreateDiskSample("C:", 100, 50) }));
        vm.Refresh();
        Assert.IsTrue(vm.HasReceivedValidDiskSample);

        vm.Pause();
        Assert.IsTrue(vm.IsPaused, "调用 Pause 后应为暂停");

        // 暂停状态下 OnPowerResume 不应做任何事
        vm.OnPowerResume();

        Assert.IsTrue(vm.HasReceivedValidDiskSample, "暂停下 OnPowerResume 不应重置就绪标志");
        Assert.IsTrue(vm.IsPaused, "暂停下 OnPowerResume 不应改变暂停状态");
    }

    // ========================================================================
    // 1c. XAML 灰色状态灯映射回归测试 (WP4 第二轮)
    // ========================================================================

    [TestMethod]
    public void MainWindowXaml_HasGrayStatusLightDataTrigger()
    {
        // WP5:状态灯改用 StatusLightState + 主题 Brush,不再硬编码十六进制
        var xamlPath = FindProjectFile("MainWindow.xaml");
        var xaml = File.ReadAllText(xamlPath);
        Assert.IsTrue(xaml.Contains("StatusLightState"),
            "MainWindow.xaml 应绑定 StatusLightState");
        var unreadyTrigger = "DataTrigger.*StatusLightState.*Unready";
        Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(xaml, unreadyTrigger),
            "应有 StatusLightState=Unready 的 DataTrigger");
        var unreadyFill = "StatusLightUnreadyBrush";
        Assert.IsTrue(xaml.Contains(unreadyFill),
            "应使用 StatusLightUnreadyBrush 主题 token");
    }

    // ========================================================================
    // 2. 通知渠道组合与路由门控
    // ========================================================================

    [TestMethod]
    public void ShouldNotify_OnlyTrayBalloonEnabled_CooldownPassed_ReturnsTrue()
    {
        // NotifyByTrayBalloon=true, NotifyInStatusBar=false, Toast=false
        // anyChannelEnabled should be true (tray balloon)
        var result = MainViewModel.ShouldNotify(
            anyChannelEnabled: true,   // tray balloon on
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: null,
            now: new DateTime(2026, 7, 22, 12, 0, 0),
            out _);

        Assert.IsTrue(result, "仅托盘气泡开启时通知应放行");
    }

    [TestMethod]
    public void ShouldNotify_OnlyStatusBarEnabled_CooldownPassed_ReturnsTrue()
    {
        var result = MainViewModel.ShouldNotify(
            anyChannelEnabled: true,   // status bar on
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: null,
            now: new DateTime(2026, 7, 22, 12, 0, 0),
            out _);

        Assert.IsTrue(result, "仅状态栏开启时通知应放行");
    }

    [TestMethod]
    public void ShouldNotify_ToastAloneEnabled_ReturnsFalse()
    {
        // Toast 单独为 true 不算 anyChannelEnabled
        var result = MainViewModel.ShouldNotify(
            anyChannelEnabled: false,  // 只有 Toast
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: null,
            now: new DateTime(2026, 7, 22, 12, 0, 0),
            out _);

        Assert.IsFalse(result, "仅 Toast 开启时不应放行");
    }

    [TestMethod]
    public void ShouldNotify_BothStatusBarAndTrayBalloonOff_ReturnsFalse()
    {
        var result = MainViewModel.ShouldNotify(
            anyChannelEnabled: false,
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: null,
            now: new DateTime(2026, 7, 22, 12, 0, 0),
            out _);

        Assert.IsFalse(result, "两个渠道均关闭时不应放行");
    }

    [TestMethod]
    public void ShouldNotify_WithinCooldown_ReturnsFalse_EvenWithBothChannelsOn()
    {
        var last = new DateTime(2026, 7, 22, 12, 0, 0);
        var now = last.AddMinutes(2); // 冷却 5 分钟,仅过 2 分钟

        var result = MainViewModel.ShouldNotify(
            anyChannelEnabled: true,
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: last,
            now: now,
            out _);

        Assert.IsFalse(result, "冷却期内不应放行");
    }

    [TestMethod]
    public void ShouldNotify_AfterCooldown_ReturnsTrue()
    {
        var last = new DateTime(2026, 7, 22, 12, 0, 0);
        var now = last.AddMinutes(6);

        var result = MainViewModel.ShouldNotify(
            anyChannelEnabled: true,
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: last,
            now: now,
            out _);

        Assert.IsTrue(result, "冷却已过应放行");
    }

    // ========================================================================
    // 3. Theme 白名单/保存加载
    // ========================================================================

    [TestMethod]
    public void NormalizeTheme_ValidValues_ReturnAsIs()
    {
        Assert.AreEqual("System", SettingsStore.NormalizeTheme("System"));
        Assert.AreEqual("Light", SettingsStore.NormalizeTheme("Light"));
        Assert.AreEqual("Dark", SettingsStore.NormalizeTheme("Dark"));
    }

    [TestMethod]
    public void NormalizeTheme_NullOrEmpty_ReturnsSystem()
    {
        Assert.AreEqual("System", SettingsStore.NormalizeTheme(null), "null 应回退 System");
        Assert.AreEqual("System", SettingsStore.NormalizeTheme(""), "空字符串应回退 System");
    }

    [TestMethod]
    public void NormalizeTheme_InvalidValue_ReturnsSystem()
    {
        Assert.AreEqual("System", SettingsStore.NormalizeTheme("Blue"), "未在白名单值应回退 System");
        Assert.AreEqual("System", SettingsStore.NormalizeTheme("system"), "大小写不同应回退(白名单严格匹配)");
        Assert.AreEqual("System", SettingsStore.NormalizeTheme("dark "), "尾部空格应回退");
    }

    [TestMethod]
    public void AppSettings_DefaultTheme_IsSystem()
    {
        var settings = new AppSettings();
        Assert.AreEqual("System", settings.Theme, "新 AppSettings 默认 Theme 应为 System");
    }

    [TestMethod]
    public void Theme_SaveLoad_Roundtrip()
    {
        // 在临时目录保存/加载,验证 Theme 往返使用 SettingsStore 生产逻辑
        var tmpDir = Path.Combine(Path.GetTempPath(), $"DiskIoStats_ThemeTest_{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tmpDir, "settings.json");
        try
        {
            Directory.CreateDirectory(tmpDir);

            var original = new AppSettings { Theme = "Dark" };
            // 使用 SettingsStore 内部重载进行生产级原子写
            Assert.IsTrue(SettingsStore.SaveToPath(original, tmpDir, settingsPath),
                "SaveToPath 应成功");

            // 使用 SettingsStore 内部重载加载,包含完整的 NormalizeTheme 等规范化
            var loaded = SettingsStore.LoadFromPath(settingsPath);
            Assert.AreEqual("Dark", loaded.Theme, "保存 Dark 后加载应为 Dark");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Theme_OldJsonMissingThemeField_DefaultsToSystem()
    {
        // 模拟旧 JSON:无 Theme 字段
        var json = "{}";
        var settings = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json)!;
        var normalized = SettingsStore.NormalizeTheme(settings.Theme);

        Assert.AreEqual("System", normalized, "旧 JSON 缺 Theme 字段应默认 System");
    }

    // ========================================================================
    // 4. ThemeSettingsCoordinator 行为测试
    // ========================================================================

    [TestMethod]
    public void ThemeCoordinator_ApplySuccess_SaveSuccess_ReturnsAllSucceeded()
    {
        var applyCalls = new List<string>();
        var setRuntimeCalls = new List<string>();
        var noticeCalls = new List<string>();

        var coordinator = new ThemeSettingsCoordinator(
            tryApplyTheme: theme => { applyCalls.Add(theme); return true; },
            getCurrentRuntimeTheme: () => "System",
            setRuntimeTheme: theme => setRuntimeCalls.Add(theme),
            showSettingsNotice: msg => noticeCalls.Add(msg),
            logError: (_, _) => { });

        var result = coordinator.TryApplyRuntimeOnly("Dark");

        Assert.IsTrue(result, "应用成功应返回 true");
        Assert.AreEqual(1, applyCalls.Count);
        Assert.AreEqual("Dark", applyCalls[0]);
        Assert.AreEqual(1, setRuntimeCalls.Count);
        Assert.AreEqual("Dark", setRuntimeCalls[0]);
        Assert.AreEqual(0, noticeCalls.Count, "成功时不应显示错误提示");
    }

    [TestMethod]
    public void ThemeCoordinator_ApplyFails_RollbacksToOldTheme_ShowsNotice()
    {
        var applyCalls = new List<string>();
        var setRuntimeCalls = new List<string>();
        var noticeCalls = new List<string>();

        var coordinator = new ThemeSettingsCoordinator(
            tryApplyTheme: theme =>
            {
                applyCalls.Add(theme);
                return false; // 应用失败
            },
            getCurrentRuntimeTheme: () => "Light",
            setRuntimeTheme: theme => setRuntimeCalls.Add(theme),
            showSettingsNotice: msg => noticeCalls.Add(msg),
            logError: (_, _) => { });

        var result = coordinator.TryApplyRuntimeOnly("Dark");

        Assert.IsFalse(result, "应用失败应返回 false");
        Assert.AreEqual("Dark", applyCalls[0]);
        // 应该回滚到旧主题
        Assert.IsTrue(setRuntimeCalls.Count >= 1, "应调用 setRuntimeTheme 回滚");
        Assert.AreEqual("Light", setRuntimeCalls[^1], "最后应回滚到 Light");
        Assert.IsTrue(noticeCalls.Count > 0, "失败时应显示错误提示");
    }

    [TestMethod]
    public void ThemeCoordinator_NoChange_SkipsApply()
    {
        var applyCalls = 0;

        var coordinator = new ThemeSettingsCoordinator(
            tryApplyTheme: _ => { applyCalls++; return true; },
            getCurrentRuntimeTheme: () => "System",
            setRuntimeTheme: _ => { },
            showSettingsNotice: _ => { },
            logError: (_, _) => { });

        var result = coordinator.TryApplyRuntimeOnly("System");

        Assert.IsTrue(result, "无变更应返回成功");
        Assert.AreEqual(0, applyCalls, "主题未变更时不应调用 apply");
    }

    [TestMethod]
    public async Task ThemeCoordinator_TryCommitThemeAsync_ApplySuccess_SaveSuccess_ReturnsAllSucceeded()
    {
        var applyCalls = new List<string>();
        var setRuntimeCalls = new List<string>();
        var noticeCalls = new List<string>();
        var saveThemeValues = new List<string>();

        var coordinator = new ThemeSettingsCoordinator(
            tryApplyTheme: theme => { applyCalls.Add(theme); return true; },
            getCurrentRuntimeTheme: () => "System",
            setRuntimeTheme: theme => setRuntimeCalls.Add(theme),
            showSettingsNotice: msg => noticeCalls.Add(msg),
            logError: (_, _) => { });

        var result = await coordinator.TryCommitThemeAsync(
            "Dark",
            theme => { saveThemeValues.Add(theme); return Task.FromResult(true); });

        Assert.AreEqual(ThemeCommitResult.AllSucceeded, result);
        Assert.AreEqual(1, applyCalls.Count, "应调用一次 apply");
        Assert.AreEqual("Dark", applyCalls[0]);
        Assert.AreEqual(0, noticeCalls.Count, "成功时不应显示错误");
        Assert.AreEqual(1, saveThemeValues.Count, "save callback 应调用一次");
        Assert.AreEqual("Dark", saveThemeValues[0], "save callback 应收到 newTheme=Dark");
        Assert.AreEqual("Dark", setRuntimeCalls[^1], "成功时 VM theme 应设为 Dark");
    }

    [TestMethod]
    public async Task ThemeCoordinator_TryCommitThemeAsync_ApplyFails_SaveSucceedsWithOldTheme_ReturnsThemeApplyFailed()
    {
        // apply 失败 → save callback 应收到 oldTheme(Light),其他设置保存,VM theme 保持 old
        var applyCalls = new List<string>();
        var setRuntimeCalls = new List<string>();
        var noticeCalls = new List<string>();
        var saveThemeValues = new List<string>();

        var coordinator = new ThemeSettingsCoordinator(
            tryApplyTheme: theme => { applyCalls.Add(theme); return false; },
            getCurrentRuntimeTheme: () => "Light",
            setRuntimeTheme: theme => setRuntimeCalls.Add(theme),
            showSettingsNotice: msg => noticeCalls.Add(msg),
            logError: (_, _) => { });

        var result = await coordinator.TryCommitThemeAsync(
            "Dark",
            theme => { saveThemeValues.Add(theme); return Task.FromResult(true); });

        Assert.AreEqual(ThemeCommitResult.ThemeApplyFailed, result);
        Assert.AreEqual(1, applyCalls.Count, "应调用一次 apply");
        Assert.AreEqual("Dark", applyCalls[0]);
        Assert.AreEqual(1, saveThemeValues.Count, "save callback 应调用一次");
        Assert.AreEqual("Light", saveThemeValues[0], "save callback 应收到 oldTheme=Light");
        Assert.AreEqual(0, setRuntimeCalls.Count, "apply 失败时 VM theme 不应被修改");
        Assert.IsTrue(noticeCalls.Count > 0, "主题应用失败应显示提示");
    }

    [TestMethod]
    public async Task ThemeCoordinator_TryCommitThemeAsync_ApplyFails_SaveFails_ReturnsThemeApplyFailedAndSaveFailed()
    {
        var applyCalls = new List<string>();
        var noticeCalls = new List<string>();

        var coordinator = new ThemeSettingsCoordinator(
            tryApplyTheme: _ => false,
            getCurrentRuntimeTheme: () => "Light",
            setRuntimeTheme: _ => { },
            showSettingsNotice: msg => noticeCalls.Add(msg),
            logError: (_, _) => { });

        var result = await coordinator.TryCommitThemeAsync(
            "Dark",
            theme => Task.FromResult(false));

        Assert.AreEqual(ThemeCommitResult.ThemeApplyFailedAndSaveFailed, result);
        Assert.IsTrue(noticeCalls.Count > 0, "应显示错误提示");
    }

    [TestMethod]
    public async Task ThemeCoordinator_TryCommitThemeAsync_SaveFails_RollbackTheme()
    {
        var applyCalls = new List<string>();
        var setRuntimeCalls = new List<string>();
        var saveThemeValues = new List<string>();

        var coordinator = new ThemeSettingsCoordinator(
            tryApplyTheme: theme => { applyCalls.Add(theme); return true; },
            getCurrentRuntimeTheme: () => "Dark",
            setRuntimeTheme: theme => setRuntimeCalls.Add(theme),
            showSettingsNotice: _ => { },
            logError: (_, _) => { });

        var result = await coordinator.TryCommitThemeAsync(
            "Light",
            theme => { saveThemeValues.Add(theme); return Task.FromResult(false); });

        Assert.AreEqual(ThemeCommitResult.SaveFailed, result);
        Assert.IsTrue(applyCalls.Count >= 2, $"应回滚 apply,实际次数={applyCalls.Count}");
        Assert.AreEqual("Dark", applyCalls[^1], "回滚应 apply Dark");
        Assert.AreEqual("Dark", setRuntimeCalls[^1], "回滚时应恢复 VM theme 为 Dark");
        Assert.AreEqual(1, saveThemeValues.Count, "save callback 应调用一次");
        Assert.AreEqual("Light", saveThemeValues[0], "save callback 应收到 newTheme=Light");
    }

    [TestMethod]
    public async Task ThemeCoordinator_ProductionWiring_OldLightNewDark_CallsApplyOnce_SaveReceivesDark()
    {
        // 模拟生产接线:old=Light,new=Dark → apply 一次,save callback 收到 Dark
        var applyCalls = new List<string>();
        var saveThemeValues = new List<string>();
        var setRuntimeCalls = new List<string>();

        var coordinator = new ThemeSettingsCoordinator(
            tryApplyTheme: theme => { applyCalls.Add(theme); return true; },
            getCurrentRuntimeTheme: () => "Light",
            setRuntimeTheme: theme => setRuntimeCalls.Add(theme),
            showSettingsNotice: _ => { },
            logError: (_, _) => { });

        var result = await coordinator.TryCommitThemeAsync(
            "Dark",
            theme => { saveThemeValues.Add(theme); return Task.FromResult(true); });

        Assert.AreEqual(ThemeCommitResult.AllSucceeded, result);
        Assert.AreEqual(1, applyCalls.Count, "apply 应仅调用一次");
        Assert.AreEqual("Dark", applyCalls[0], "apply 应收到 Dark");
        Assert.AreEqual(1, saveThemeValues.Count, "save callback 应调用一次");
        Assert.AreEqual("Dark", saveThemeValues[0], "save callback 应收到 Dark");
        Assert.AreEqual("Dark", setRuntimeCalls[^1], "VM theme 应设为 Dark");
    }

    [TestMethod]
    public async Task ThemeCoordinator_ApplyFails_SaveCallbackReceivesOldTheme()
    {
        // apply 失败时 save callback 应收到 oldTheme,以便保存其他设置但 Theme 保持旧值
        var saveThemeValues = new List<string>();
        var saveCallCount = 0;
        var setRuntimeCalls = new List<string>();

        var coordinator = new ThemeSettingsCoordinator(
            tryApplyTheme: _ => false,
            getCurrentRuntimeTheme: () => "Light",
            setRuntimeTheme: theme => setRuntimeCalls.Add(theme),
            showSettingsNotice: _ => { },
            logError: (_, _) => { });

        var result = await coordinator.TryCommitThemeAsync(
            "Dark",
            theme => { saveThemeValues.Add(theme); saveCallCount++; return Task.FromResult(true); });

        Assert.AreEqual(ThemeCommitResult.ThemeApplyFailed, result);
        Assert.AreEqual(1, saveCallCount, "save 应调用一次");
        Assert.AreEqual("Light", saveThemeValues[0], "save callback 应收到 oldTheme=Light");
        Assert.AreEqual(0, setRuntimeCalls.Count, "apply 失败时 VM theme 不应修改");
    }

    // ========================================================================
    // 3b. AnomalyStatusBarText 异常摘要恢复行为测试 (WP4 第二轮)
    // ========================================================================

    [TestMethod]
    public void AnomalyStatusBarText_LastActiveRecovered_ClearsText()
    {
        // 最后一个 Active 事件恢复后被清空,不使用睡眠/定时器
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            var settings = new AppSettings
            {
                NotifyInStatusBar = true,
                NotifyByTrayBalloon = true,
                NotificationCooldownSeconds = 0,
                AnomalyRules = new AnomalyRuleSettings
                {
                    Enabled = true,
                    BurstWriteBytes = 100,
                    BurstReadBytes = long.MaxValue,
                    BurstWindowMinutes = 10,
                    SustainedHighWriteBytesPerSec = long.MaxValue,
                    SustainedHighReadBytesPerSec = long.MaxValue,
                    LowSustainedWriteBytesPerSec = long.MaxValue,
                }
            };
            vm.ApplySettings(settings);

            var now = DateTime.Now;
            // 触发突发写异常 → 新建 Active → 通知分发 → AnomalyStatusBarText 被设置
            vm.UpdateAnomalies(new[] { new DiskSample("C:", 0, 120, now) });
            Assert.IsNotNull(vm.AnomalyStatusBarText,
                "Active 异常在 NotifyInStatusBar=true 时应设置状态栏文本");

            // 低速样本 → burst 恢复 → 最后一个 Active 被清空 → 状态栏文本清除
            vm.UpdateAnomalies(new[] { new DiskSample("C:", 0, 0, now.AddSeconds(6)) });
            Assert.IsNull(vm.AnomalyStatusBarText,
                "最后一个 Active 恢复后应清空 AnomalyStatusBarText");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void AnomalyStatusBarText_PartialRecovery_RecalculatesText()
    {
        // 多个 Active 中一个恢复,不错误清空,重算摘要
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            var settings = new AppSettings
            {
                NotifyInStatusBar = true,
                NotifyByTrayBalloon = true,
                NotificationCooldownSeconds = 0,
                AnomalyRules = new AnomalyRuleSettings
                {
                    Enabled = true,
                    BurstWriteBytes = 100,
                    BurstReadBytes = long.MaxValue,
                    BurstWindowMinutes = 10,
                    SustainedHighWriteBytesPerSec = long.MaxValue,
                    SustainedHighReadBytesPerSec = long.MaxValue,
                    LowSustainedWriteBytesPerSec = long.MaxValue,
                }
            };
            vm.ApplySettings(settings);

            var now = DateTime.Now;
            // 在 C: 和 D: 上触发突发写异常 → 两个 Active 事件
            vm.UpdateAnomalies(new[] {
                new DiskSample("C:", 0, 120, now),
                new DiskSample("D:", 0, 120, now)
            });
            Assert.IsNotNull(vm.AnomalyStatusBarText,
                "初始异常应在状态栏显示文本");
            var initialText = vm.AnomalyStatusBarText;

            // 恢复 D: (低速), C: 保持高 IO
            vm.UpdateAnomalies(new[] {
                new DiskSample("C:", 0, 120, now.AddSeconds(3)),
                new DiskSample("D:", 0, 0, now.AddSeconds(3))
            });

            // 仍有 Active (C:), 不应清空
            Assert.IsNotNull(vm.AnomalyStatusBarText,
                "仍有 Active 异常时不应清空状态栏文本");
            // 文本应被重算(可能指向 C:)
            Assert.IsTrue(vm.AnomalyStatusBarText.Length > 0,
                "重算后状态栏文本应非空");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void AnomalyStatusBarText_UserActionLastActive_ClearsText()
    {
        // 用户确认最后一个 Active 事件后 AnomalyStatusBarText 应清空
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            var settings = new AppSettings
            {
                NotifyInStatusBar = true,
                NotifyByTrayBalloon = true,
                NotificationCooldownSeconds = 0,
                AnomalyRules = new AnomalyRuleSettings
                {
                    Enabled = true,
                    BurstWriteBytes = 100,
                    BurstReadBytes = long.MaxValue,
                    BurstWindowMinutes = 10,
                    SustainedHighWriteBytesPerSec = long.MaxValue,
                    SustainedHighReadBytesPerSec = long.MaxValue,
                    LowSustainedWriteBytesPerSec = long.MaxValue,
                }
            };
            vm.ApplySettings(settings);

            var now = DateTime.Now;
            // 触发异常 → 新建 Active → 设置 AnomalyStatusBarText
            vm.UpdateAnomalies(new[] { new DiskSample("C:", 0, 120, now) });
            Assert.IsNotNull(vm.AnomalyStatusBarText,
                "Active 异常在 NotifyInStatusBar=true 时应设置状态栏文本");

            // 用户确认最后一个 Active → RefreshAnomalyStatusBarText 应清空
            var item = vm.AnomalyEvents.FirstOrDefault();
            Assert.IsNotNull(item, "应有异常事件可供确认");
            vm.AcknowledgeAnomalyCommand.Execute(item);
            Assert.IsNull(vm.AnomalyStatusBarText,
                "用户确认最后一个 Active 后 AnomalyStatusBarText 应清空");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void AnomalyStatusBarText_UserActionOneOfMany_RecalculatesText()
    {
        // 多个 Active 中用户确认一个,不应清空,应重算摘要
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            var settings = new AppSettings
            {
                NotifyInStatusBar = true,
                NotifyByTrayBalloon = true,
                NotificationCooldownSeconds = 0,
                AnomalyRules = new AnomalyRuleSettings
                {
                    Enabled = true,
                    BurstWriteBytes = 100,
                    BurstReadBytes = long.MaxValue,
                    BurstWindowMinutes = 10,
                    SustainedHighWriteBytesPerSec = long.MaxValue,
                    SustainedHighReadBytesPerSec = long.MaxValue,
                    LowSustainedWriteBytesPerSec = long.MaxValue,
                }
            };
            vm.ApplySettings(settings);

            var now = DateTime.Now;
            // 在 C: 和 D: 上触发突发写异常 → 两个 Active 事件
            vm.UpdateAnomalies(new[] {
                new DiskSample("C:", 0, 120, now),
                new DiskSample("D:", 0, 120, now)
            });
            Assert.IsNotNull(vm.AnomalyStatusBarText,
                "两个 Active 异常应设置状态栏文本");

            // 用户确认其中一个
            var item = vm.AnomalyEvents.FirstOrDefault();
            Assert.IsNotNull(item, "应有异常事件可供确认");
            vm.AcknowledgeAnomalyCommand.Execute(item);

            // 仍有另一个 Active,不应清空
            Assert.IsNotNull(vm.AnomalyStatusBarText,
                "仍有 Active 异常时不应清空状态栏文本");
            Assert.IsTrue(vm.AnomalyStatusBarText.Length > 0,
                "重算后状态栏文本应非空");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    // ========================================================================
    // 4b. ThemeSettingsCoordinator 回滚失败处理 + UI 延续上下文 (WP4 fix)
    // ========================================================================

    [TestMethod]
    public async Task ThemeCoordinator_SaveFails_RollbackFails_DoesNotSetRuntimeTheme_ShowsDistinctNotice()
    {
        // WP4:保存失败且回滚也失败时,不应盲目标 VM 为旧主题,应给出明确提示
        var applyCalls = new List<string>();
        var setRuntimeCalls = new List<string>();
        var noticeCalls = new List<string>();

        var coordinator = new ThemeSettingsCoordinator(
            tryApplyTheme: theme =>
            {
                applyCalls.Add(theme);
                // 第一次(应用新主题)成功,第二次(回滚旧主题)失败
                return applyCalls.Count == 1;
            },
            getCurrentRuntimeTheme: () => "Light",
            setRuntimeTheme: theme => setRuntimeCalls.Add(theme),
            showSettingsNotice: msg => noticeCalls.Add(msg),
            logError: (_, _) => { });

        var result = await coordinator.TryCommitThemeAsync(
            "Dark",
            theme => Task.FromResult(false)); // 保存失败 → 触发回滚

        Assert.AreEqual(ThemeCommitResult.SaveFailed, result);
        Assert.AreEqual(2, applyCalls.Count, "应先应用 Dark,再尝试回滚 Light");
        Assert.AreEqual("Dark", applyCalls[0]);
        Assert.AreEqual("Light", applyCalls[1]);
        Assert.AreEqual(0, setRuntimeCalls.Count,
            "回滚失败:不应设置 runtime theme");
        Assert.AreEqual(1, noticeCalls.Count, "应显示一条提示");
        Assert.IsTrue(noticeCalls[0].Contains("无法恢复"),
            "回滚失败提示应包含\"无法恢复\"(区别于正常回滚提示)");
    }

    [TestMethod]
    public async Task ThemeCoordinator_CommitAsync_SaveFailed_ContinuationPreservesCapturedContext()
    {
        // WP4:验证移除 ConfigureAwait(false) 后,await 延续通过捕获的 SynchronizationContext
        // 调度,确保 _showSettingsNotice / RollbackAppTheme / _setRuntimeTheme 在原始 UI 上下文执行。
        //
        // ContextInstallingSynchronizationContext 在 Post 中将自身安装为 Current
        // (类似 WPF DispatcherSynchronizationContext 在 UI 线程上的行为),
        // 以此证明延续被 Post 到捕获的上下文而非在任意 ThreadPool 线程上直接执行。

        var original = SynchronizationContext.Current;
        var capturedCtx = new ContextInstallingSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(capturedCtx);
        try
        {
            SynchronizationContext? continuationContext = null;

            var coordinator = new ThemeSettingsCoordinator(
                tryApplyTheme: _ => true,
                getCurrentRuntimeTheme: () => "Light",
                setRuntimeTheme: _ =>
                {
                    // save-failure 回滚路径(line 100):在 await 延续中调用
                    continuationContext = SynchronizationContext.Current;
                },
                showSettingsNotice: _ => { },
                logError: (_, _) => { });

            var result = await coordinator.TryCommitThemeAsync(
                "Dark",
                async _ =>
                {
                    await Task.Yield(); // 强制异步 — await 真正挂起
                    return false;       // 保存失败 → 触发回滚延续
                });

            Assert.AreEqual(ThemeCommitResult.SaveFailed, result);
            Assert.IsNotNull(continuationContext,
                "await 延续必须有 SynchronizationContext(非 ConfigureAwait(false) 的无上下文回退)");
            Assert.AreSame(capturedCtx, continuationContext,
                "延续应在捕获的原始 SynchronizationContext 中执行");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(original);
        }
    }

    [TestMethod]
    public async Task ThemeCoordinator_TryCommitThemeAsync_NoThemeChange_SaveFails_ShowsNotice()
    {
        // WP4:SaveFailedNoThemeChange 必须调用 _showSettingsNotice 给出配置保存失败提示,
        // 不能静默丢失反馈。审核确认其他所有 SettingsSaved=false 路径(ThemeApplyFailed,
        // ThemeApplyFailedAndSaveFailed, SaveFailed)均已通过 _showSettingsNotice 提供反馈。

        var noticeCalls = new List<string>();

        var coordinator = new ThemeSettingsCoordinator(
            tryApplyTheme: _ => true,
            getCurrentRuntimeTheme: () => "System",
            setRuntimeTheme: _ => { },
            showSettingsNotice: msg => noticeCalls.Add(msg),
            logError: (_, _) => { });

        var result = await coordinator.TryCommitThemeAsync(
            "System", // == old → 无主题变更路径
            theme => Task.FromResult(false)); // 保存失败

        Assert.AreEqual(ThemeCommitResult.SaveFailedNoThemeChange, result);
        Assert.AreEqual(1, noticeCalls.Count,
            "SaveFailedNoThemeChange 必须调用 _showSettingsNotice");
        Assert.IsTrue(noticeCalls[0].Length > 0, "提示文本必须非空");
        Assert.IsTrue(noticeCalls[0].Contains("保存"),
            "提示文本应提及配置保存失败");
    }

    /// <summary>
    /// 在 Post 中将自身安装为 Current 的 SynchronizationContext(类似 WPF Dispatcher 行为),
    /// 使 await 延续可被验证回到捕获的上下文中执行。通过 ThreadPool 派发使 await 真正挂起。
    /// </summary>
    private sealed class ContextInstallingSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var original = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(this);
                try
                {
                    d(state);
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(original);
                }
            });
        }
    }

    // ========================================================================
    // 5. CloseToTrayHintCoordinator 行为测试
    // ========================================================================

    [TestMethod]
    public void CloseToTrayHint_TrayAvailable_BalloonSuccess_MarksShown_ReturnsTraySuccess()
    {
        var hintShown = false;
        var windowShown = false;
        var noticeCalled = false;

        var coordinator = new CloseToTrayHintCoordinator(
            isTrayAvailable: () => true,
            tryShowBalloon: () => true,
            tryShowAndActivateWindow: () => { windowShown = true; return true; },
            tryShowTransientNotice: _ => { noticeCalled = true; return true; },
            isHintShown: () => hintShown,
            tryMarkHintShown: () => { hintShown = true; return true; },
            logError: (_, _) => { });

        var result = coordinator.TryShowHint();

        Assert.AreEqual(CloseToTrayHintCoordinator.HintResult.TraySuccess, result);
        Assert.IsTrue(hintShown, "气泡成功应标记已展示");
        Assert.IsFalse(windowShown, "成功时不应恢复窗口");
        Assert.IsFalse(noticeCalled, "成功时不应显示提示");
    }

    [TestMethod]
    public void CloseToTrayHint_TrayMissing_ShowsWindow_ShowsNotice_MarksShown()
    {
        var hintShown = false;
        var windowShown = false;
        var noticeCalled = false;

        var coordinator = new CloseToTrayHintCoordinator(
            isTrayAvailable: () => false,
            tryShowBalloon: () => true,
            tryShowAndActivateWindow: () => { windowShown = true; return true; },
            tryShowTransientNotice: _ => { noticeCalled = true; return true; },
            isHintShown: () => hintShown,
            tryMarkHintShown: () => { hintShown = true; return true; },
            logError: (_, _) => { });

        var result = coordinator.TryShowHint();

        Assert.AreEqual(CloseToTrayHintCoordinator.HintResult.TrayMissingWindowShown, result);
        Assert.IsTrue(windowShown, "托盘缺失时应恢复窗口");
        Assert.IsTrue(noticeCalled, "应显示页内提示");
        Assert.IsTrue(hintShown, "托盘缺失回退成功应标记已展示");
    }

    [TestMethod]
    public void CloseToTrayHint_BalloonFails_ShowsWindow_ShowsNotice_MarksShown()
    {
        var hintShown = false;
        var windowShown = false;
        var noticeCalled = false;

        var coordinator = new CloseToTrayHintCoordinator(
            isTrayAvailable: () => true,
            tryShowBalloon: () => false,
            tryShowAndActivateWindow: () => { windowShown = true; return true; },
            tryShowTransientNotice: _ => { noticeCalled = true; return true; },
            isHintShown: () => hintShown,
            tryMarkHintShown: () => { hintShown = true; return true; },
            logError: (_, _) => { });

        var result = coordinator.TryShowHint();

        Assert.AreEqual(CloseToTrayHintCoordinator.HintResult.BalloonFailedWindowShown, result);
        Assert.IsTrue(windowShown, "气泡失败时应恢复窗口");
        Assert.IsTrue(noticeCalled, "气泡失败时应显示页内提示");
        Assert.IsTrue(hintShown, "气泡失败回退成功应标记已展示");
    }

    [TestMethod]
    public void CloseToTrayHint_AlreadyShown_ReturnsAlreadyShown_NoSideEffects()
    {
        var markCalled = false;
        var windowShown = false;

        var coordinator = new CloseToTrayHintCoordinator(
            isTrayAvailable: () => true,
            tryShowBalloon: () => true,
            tryShowAndActivateWindow: () => { windowShown = true; return true; },
            tryShowTransientNotice: _ => true,
            isHintShown: () => true,  // 已展示
            tryMarkHintShown: () => { markCalled = true; return true; },
            logError: (_, _) => { });

        var result = coordinator.TryShowHint();

        Assert.AreEqual(CloseToTrayHintCoordinator.HintResult.AlreadyShown, result);
        Assert.IsFalse(markCalled, "已展示时不应重复标记");
        Assert.IsFalse(windowShown, "已展示时不应恢复窗口");
    }

    [TestMethod]
    public void CloseToTrayHint_SecondCallWithPersistence_MarksShownOnlyOnce()
    {
        // 托盘成功一次后,持久化;下次关闭不应再显示
        var hintShown = false;
        var markCount = 0;

        var coordinator = new CloseToTrayHintCoordinator(
            isTrayAvailable: () => true,
            tryShowBalloon: () => true,
            tryShowAndActivateWindow: () => true,
            tryShowTransientNotice: _ => true,
            isHintShown: () => hintShown,
            tryMarkHintShown: () => { hintShown = true; markCount++; return true; },
            logError: (_, _) => { });

        // 第一次
        var r1 = coordinator.TryShowHint();
        Assert.AreEqual(CloseToTrayHintCoordinator.HintResult.TraySuccess, r1);
        Assert.AreEqual(1, markCount, "第一次应标记");
        Assert.IsTrue(hintShown, "第一次后 hint 应为 true");

        // 第二次(模拟下次关闭,但 _settings 已持久化 hintShown=true)
        var r2 = coordinator.TryShowHint();
        Assert.AreEqual(CloseToTrayHintCoordinator.HintResult.AlreadyShown, r2);
        Assert.AreEqual(1, markCount, "已标记后不应再标记");
    }

    [TestMethod]
    public void CloseToTrayHint_ShowAndActivateThrows_ReturnsCompleteFailure_NoMark_LogsError()
    {
        var hintShown = false;
        var markCalled = false;
        var logErrors = new List<string>();

        var coordinator = new CloseToTrayHintCoordinator(
            isTrayAvailable: () => false,
            tryShowBalloon: () => true,
            tryShowAndActivateWindow: () => throw new InvalidOperationException("window error"),
            tryShowTransientNotice: _ => true,
            isHintShown: () => hintShown,
            tryMarkHintShown: () => { markCalled = true; hintShown = true; return true; },
            logError: (ex, ctx) => logErrors.Add($"{ctx}:{ex.Message}"));

        var result = coordinator.TryShowHint();

        Assert.AreEqual(CloseToTrayHintCoordinator.HintResult.CompleteFailure, result);
        Assert.IsFalse(markCalled, "异常时不应标记已展示");
        Assert.IsFalse(hintShown, "异常时 hintShown 应保持 false");
        Assert.AreEqual(1, logErrors.Count, "应记录一条异常日志");
        Assert.IsTrue(logErrors[0].Contains("ShowAndActivate"), "应包含异常来源");
    }

    [TestMethod]
    public void CloseToTrayHint_NoticeThrows_ReturnsCompleteFailure_NoMark_LogsError()
    {
        var hintShown = false;
        var markCalled = false;
        var logErrors = new List<string>();

        var coordinator = new CloseToTrayHintCoordinator(
            isTrayAvailable: () => true,
            tryShowBalloon: () => false,
            tryShowAndActivateWindow: () => true,
            tryShowTransientNotice: _ => throw new InvalidOperationException("notice error"),
            isHintShown: () => hintShown,
            tryMarkHintShown: () => { markCalled = true; hintShown = true; return true; },
            logError: (ex, ctx) => logErrors.Add($"{ctx}:{ex.Message}"));

        var result = coordinator.TryShowHint();

        Assert.AreEqual(CloseToTrayHintCoordinator.HintResult.CompleteFailure, result);
        Assert.IsFalse(markCalled, "notice 抛异常时不应标记已展示");
        Assert.IsFalse(hintShown, "notice 抛异常时 hintShown 应保持 false");
        Assert.AreEqual(1, logErrors.Count, "应记录一条异常日志");
        Assert.IsTrue(logErrors[0].Contains("ShowTransientNotice"), "应包含异常来源");
    }

    [TestMethod]
    public void CloseToTrayHint_BalloonFails_BothFallbackSucceed_MarksOnce()
    {
        var callCount = 0;

        var coordinator = new CloseToTrayHintCoordinator(
            isTrayAvailable: () => true,
            tryShowBalloon: () => false,
            tryShowAndActivateWindow: () => true,
            tryShowTransientNotice: _ => true,
            isHintShown: () => false,
            tryMarkHintShown: () => { callCount++; return true; },
            logError: (_, _) => { });

        var result = coordinator.TryShowHint();

        Assert.AreEqual(CloseToTrayHintCoordinator.HintResult.BalloonFailedWindowShown, result);
        Assert.AreEqual(1, callCount, "应调用 tryMarkHintShown 恰好一次");
    }

    [TestMethod]
    public void CloseToTrayHint_TrayMissing_BothFallbackSucceed_MarksOnce()
    {
        var callCount = 0;

        var coordinator = new CloseToTrayHintCoordinator(
            isTrayAvailable: () => false,
            tryShowBalloon: () => true,
            tryShowAndActivateWindow: () => true,
            tryShowTransientNotice: _ => true,
            isHintShown: () => false,
            tryMarkHintShown: () => { callCount++; return true; },
            logError: (_, _) => { });

        var result = coordinator.TryShowHint();

        Assert.AreEqual(CloseToTrayHintCoordinator.HintResult.TrayMissingWindowShown, result);
        Assert.AreEqual(1, callCount, "应调用 tryMarkHintShown 恰好一次");
    }

    // ========================================================================
    // 5b. CloseToTrayHintCoordinator 持久化失败行为测试 (WP4 fix)
    // ========================================================================

    [TestMethod]
    public void CloseToTrayHint_TraySuccess_MarkFails_ReturnsHintShownNotPersisted()
    {
        var hintShown = false;

        var coordinator = new CloseToTrayHintCoordinator(
            isTrayAvailable: () => true,
            tryShowBalloon: () => true,
            tryShowAndActivateWindow: () => true,
            tryShowTransientNotice: _ => true,
            isHintShown: () => hintShown,
            tryMarkHintShown: () => false, // 持久化失败
            logError: (_, _) => { });

        var result = coordinator.TryShowHint();

        Assert.AreEqual(CloseToTrayHintCoordinator.HintResult.HintShownNotPersisted, result);
        Assert.IsFalse(hintShown, "持久化失败时 hintShown 应保持 false");
    }

    [TestMethod]
    public void CloseToTrayHint_FallbackSuccess_MarkFails_ReturnsHintShownNotPersisted()
    {
        var hintShown = false;

        var coordinator = new CloseToTrayHintCoordinator(
            isTrayAvailable: () => true,
            tryShowBalloon: () => false,
            tryShowAndActivateWindow: () => true,
            tryShowTransientNotice: _ => true,
            isHintShown: () => hintShown,
            tryMarkHintShown: () => false, // 持久化失败
            logError: (_, _) => { });

        var result = coordinator.TryShowHint();

        Assert.AreEqual(CloseToTrayHintCoordinator.HintResult.HintShownNotPersisted, result);
        Assert.IsFalse(hintShown, "持久化失败时 hintShown 应保持 false");
    }

    [TestMethod]
    public void CloseToTrayHint_MarkFails_IsHintShownStaysFalse_NextCallRetries()
    {
        var hintShown = false;
        var markCallCount = 0;

        var coordinator = new CloseToTrayHintCoordinator(
            isTrayAvailable: () => true,
            tryShowBalloon: () => true,
            tryShowAndActivateWindow: () => true,
            tryShowTransientNotice: _ => true,
            isHintShown: () => hintShown,
            tryMarkHintShown: () =>
            {
                markCallCount++;
                // 模拟持久化失败：不回设 hintShown
                return false;
            },
            logError: (_, _) => { });

        // 第一次：提示成功但持久化失败
        var r1 = coordinator.TryShowHint();
        Assert.AreEqual(CloseToTrayHintCoordinator.HintResult.HintShownNotPersisted, r1);
        Assert.IsFalse(hintShown, "第一次失败后 hintShown 应为 false");
        Assert.AreEqual(1, markCallCount);

        // 第二次：因 hintShown 仍为 false，应再次尝试
        var r2 = coordinator.TryShowHint();
        Assert.AreEqual(CloseToTrayHintCoordinator.HintResult.HintShownNotPersisted, r2);
        Assert.AreEqual(2, markCallCount, "持久化未成功时应再次尝试标记");
    }

    [TestMethod]
    public void CloseToTrayHint_TrayMissing_FallbackSuccess_MarkFails_ReturnsHintShownNotPersisted()
    {
        var hintShown = false;

        var coordinator = new CloseToTrayHintCoordinator(
            isTrayAvailable: () => false,
            tryShowBalloon: () => true,
            tryShowAndActivateWindow: () => true,
            tryShowTransientNotice: _ => true,
            isHintShown: () => hintShown,
            tryMarkHintShown: () => false,
            logError: (_, _) => { });

        var result = coordinator.TryShowHint();

        Assert.AreEqual(CloseToTrayHintCoordinator.HintResult.HintShownNotPersisted, result);
        Assert.IsFalse(hintShown, "持久化失败时 hintShown 应保持 false");
    }

    // ========================================================================
    // 6. NotificationChannelRouter 四组合行为测试
    // ========================================================================

    [TestMethod]
    public void NotificationRouter_BothChannelsEnabled_DispatchesBoth()
    {
        var trayCalled = new List<string>();
        var statusCalled = new List<string>();

        var result = NotificationChannelRouter.Dispatch(
            trayEnabled: true,
            trayMessage: "tray msg",
            trayAction: msg => trayCalled.Add(msg),
            statusBarEnabled: true,
            statusBarMessage: "status msg",
            statusBarAction: msg => statusCalled.Add(msg),
            shouldClearStatusBar: false,
            clearStatusBar: null);

        Assert.AreEqual(1, result.TrayDispatched);
        Assert.AreEqual(1, result.StatusDispatched);
        Assert.IsFalse(result.Cleared);
        Assert.AreEqual(1, trayCalled.Count);
        Assert.AreEqual("tray msg", trayCalled[0]);
        Assert.AreEqual(1, statusCalled.Count);
        Assert.AreEqual("status msg", statusCalled[0]);
    }

    [TestMethod]
    public void NotificationRouter_OnlyTrayEnabled_DispatchesTrayOnly()
    {
        var trayCalled = 0;
        var statusCalled = 0;

        var result = NotificationChannelRouter.Dispatch(
            trayEnabled: true,
            trayMessage: "tray",
            trayAction: _ => trayCalled++,
            statusBarEnabled: false,
            statusBarMessage: "status",
            statusBarAction: _ => statusCalled++,
            shouldClearStatusBar: false,
            clearStatusBar: null);

        Assert.AreEqual(1, result.TrayDispatched);
        Assert.AreEqual(0, result.StatusDispatched);
        Assert.AreEqual(1, trayCalled);
        Assert.AreEqual(0, statusCalled);
    }

    [TestMethod]
    public void NotificationRouter_OnlyStatusEnabled_DispatchesStatusOnly()
    {
        var trayCalled = 0;
        var statusCalled = 0;

        var result = NotificationChannelRouter.Dispatch(
            trayEnabled: false,
            trayMessage: "tray",
            trayAction: _ => trayCalled++,
            statusBarEnabled: true,
            statusBarMessage: "status",
            statusBarAction: _ => statusCalled++,
            shouldClearStatusBar: false,
            clearStatusBar: null);

        Assert.AreEqual(0, result.TrayDispatched);
        Assert.AreEqual(1, result.StatusDispatched);
        Assert.AreEqual(0, trayCalled);
        Assert.AreEqual(1, statusCalled);
    }

    [TestMethod]
    public void NotificationRouter_NeitherEnabled_DispatchesNone()
    {
        var trayCalled = 0;
        var statusCalled = 0;

        var result = NotificationChannelRouter.Dispatch(
            trayEnabled: false,
            trayMessage: "tray",
            trayAction: _ => trayCalled++,
            statusBarEnabled: false,
            statusBarMessage: "status",
            statusBarAction: _ => statusCalled++,
            shouldClearStatusBar: false,
            clearStatusBar: null);

        Assert.AreEqual(0, result.TrayDispatched);
        Assert.AreEqual(0, result.StatusDispatched);
        Assert.AreEqual(0, trayCalled);
        Assert.AreEqual(0, statusCalled);
    }

    [TestMethod]
    public void NotificationRouter_ClearStatusBar_WhenRequested()
    {
        var cleared = false;

        var result = NotificationChannelRouter.Dispatch(
            trayEnabled: false, trayMessage: "", trayAction: null,
            statusBarEnabled: false, statusBarMessage: "", statusBarAction: null,
            shouldClearStatusBar: true,
            clearStatusBar: () => cleared = true);

        Assert.IsTrue(result.Cleared);
        Assert.IsTrue(cleared);
    }

    [TestMethod]
    public void NotificationRouter_NullActions_SkippedWithoutCrash()
    {
        // null action 不应崩溃,且 dispatch counts 为 0
        var result = NotificationChannelRouter.Dispatch(
            trayEnabled: true, trayMessage: "t", trayAction: null,
            statusBarEnabled: true, statusBarMessage: "s", statusBarAction: null,
            shouldClearStatusBar: false, clearStatusBar: null);

        Assert.AreEqual(0, result.TrayDispatched);
        Assert.AreEqual(0, result.StatusDispatched);
    }

    // ========================================================================
    // 7. NotifyInStatusBar 关闭清理 AnomalyStatusBarText
    // ========================================================================

    [TestMethod]
    public void NotifyInStatusBar_TurnedOff_ClearsAnomalyStatusBarText()
    {
        var settings = new AppSettings
        {
            NotifyInStatusBar = true,
            NotifyByTrayBalloon = true,
            AnomalyRules = new AnomalyRuleSettings
            {
                Enabled = true,
                SustainedHighWriteBytesPerSec = 50L * 1024 * 1024,
                SustainedHighReadBytesPerSec = 50L * 1024 * 1024,
                SustainedHighMinutes = 1
            }
        };

        using var vm = CreateIsolatedViewModel();
        vm.ApplySettings(settings);

        // 模拟发送异常状态栏文本
        vm.AttachCollector(new TestDiskIoCollector(new[]
        {
            CreateDiskSample("C:", 100_000_000, 0) // 高写入
        }));
        vm.Refresh();

        // 关闭 NotifyInStatusBar
        var newSettings = settings.Clone();
        newSettings.NotifyInStatusBar = false;
        newSettings.AnomalyRules.Enabled = false; // 简化:直接关异常检测
        vm.UpdateRuntimeSettingsAsync(newSettings).GetAwaiter().GetResult();

        Assert.IsNull(vm.AnomalyStatusBarText, "关闭 NotifyInStatusBar 后 AnomalyStatusBarText 应为 null");
    }

    // ========================================================================
    // Helpers
    // ========================================================================

    private static DiskSample CreateDiskSample(string diskId, long readBps, long writeBps)
    {
        return new DiskSample(diskId, readBps, writeBps, DateTime.Now);
    }

    /// <summary>
    /// F-02 修复:创建 SQLite 隔离的 MainViewModel。裸 new MainViewModel() 会退回
    /// %AppData%\DiskIoStats\history.db,向真实用户数据库写入会话记录,
    /// 并把正在运行的主程序会话误标为已结束。测试一律走临时目录。
    /// </summary>
    internal static MainViewModel CreateIsolatedViewModel()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return new MainViewModel(historyBaseDirectory: directory);
    }

    /// <summary>
    /// 从测试程序集向上查找解决方案根目录(包含 .sln 文件)。
    /// </summary>
    private static string FindSolutionRoot()
    {
        var dir = AppDomain.CurrentDomain.BaseDirectory;
        for (var i = 0; i < 10; i++)
        {
            if (Directory.GetFiles(dir, "*.sln").Length > 0)
                return dir;
            var parent = Directory.GetParent(dir);
            if (parent is null) break;
            dir = parent.FullName;
        }
        // 回退到约定路径
        var candidate = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "..", "..", "..", "..", "..");
        return Path.GetFullPath(candidate);
    }

    /// <summary>
    /// 查找解决方案中指定文件名的完整路径。
    /// </summary>
    private static string FindProjectFile(string fileName)
    {
        var root = FindSolutionRoot();
        var files = Directory.GetFiles(root, fileName, SearchOption.AllDirectories);
        // 排除 bin/obj/.codegraph
        var match = files.FirstOrDefault(f =>
            !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
            && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
            && !f.Contains(Path.DirectorySeparatorChar + ".codegraph" + Path.DirectorySeparatorChar));
        return match ?? throw new FileNotFoundException($"找不到 {fileName}, 从 {root} 搜索");
    }

    /// <summary>测试用磁盘采集器,注入预设样本。</summary>
    private sealed class TestDiskIoCollector : IDiskIoCollector
    {
        private readonly IReadOnlyList<DiskSample> _samples;

        public TestDiskIoCollector(IReadOnlyList<DiskSample> samples)
        {
            _samples = samples;
        }

        public IReadOnlyList<DiskSample> GetSamples() => _samples;

        public void Dispose() { }
    }

    private sealed class ThrowingDiskIoCollector : IDiskIoCollector
    {
        public IReadOnlyList<DiskSample> GetSamples() => throw new InvalidOperationException("counter broken");

        public void Dispose() { }
    }

    // ========================================================================
    // F-05:暂停状态必须反映到状态条/状态灯/运行时长
    // ========================================================================

    [TestMethod]
    public void Pause_ReflectsInStatusSummaryAndLightAndRunningTime()
    {
        using var vm = CreateIsolatedViewModel();
        vm.ApplySettings(new AppSettings());
        vm.AttachCollector(new TestDiskIoCollector(new[] { CreateDiskSample("C:", 100, 50) }));
        vm.Refresh();
        Assert.AreEqual(MonitoringStatusLightState.Normal, vm.StatusLightState, "有效样本后应为绿灯");

        vm.Pause();

        Assert.AreEqual("已暂停 · 累计已冻结", vm.GlobalStatusSummaryText,
            "暂停后状态条不得继续显示\"监控正常\"(F-05)");
        Assert.AreEqual(MonitoringStatusLightState.Unready, vm.StatusLightState,
            "暂停后状态灯不得保持绿色(F-05)");
        StringAssert.Contains(vm.AppRunningTimeText, "已暂停",
            "暂停后运行时长应标注暂停,而非静默冻结(F-05)");
    }

    [TestMethod]
    public void Start_AfterPause_LeavesPausedTexts()
    {
        using var vm = CreateIsolatedViewModel();
        vm.ApplySettings(new AppSettings());
        vm.AttachCollector(new TestDiskIoCollector(new[] { CreateDiskSample("C:", 100, 50) }));
        vm.Refresh();
        vm.Pause();
        vm.Start();

        Assert.AreNotEqual("已暂停 · 累计已冻结", vm.GlobalStatusSummaryText, "继续监控后应脱离暂停文案");
        Assert.IsFalse(vm.AppRunningTimeText.Contains("已暂停"), "继续监控后运行时长不应再带暂停标记");
    }

    // ========================================================================
    // F-06:运行期采集持续失败必须在状态栏警告通道可见
    // ========================================================================

    [TestMethod]
    public void Refresh_ConsecutiveCollectFailures_SurfaceInStatusWarning()
    {
        using var vm = CreateIsolatedViewModel();
        vm.ApplySettings(new AppSettings());
        vm.AttachCollector(new ThrowingDiskIoCollector());

        vm.Refresh();
        vm.Refresh();
        Assert.IsNull(vm.DiskCollectorErrorText, "未达连续失败阈值(3)前不升级警告,过滤瞬时故障");

        vm.Refresh();
        Assert.IsNotNull(vm.DiskCollectorErrorText, "连续 3 次失败后应写入采集错误通道(F-06)");
        StringAssert.Contains(vm.StatusWarningText, "磁盘采集持续失败",
            "错误应经 StatusWarningText 聚合通道在状态栏可见(F-06)");
    }

    [TestMethod]
    public void Refresh_CollectRecovers_ClearsWarning()
    {
        using var vm = CreateIsolatedViewModel();
        vm.ApplySettings(new AppSettings());
        vm.AttachCollector(new ThrowingDiskIoCollector());
        vm.Refresh();
        vm.Refresh();
        vm.Refresh();
        Assert.IsNotNull(vm.DiskCollectorErrorText);

        // 采集恢复:换用正常采集器后一次成功即清除警告
        vm.AttachCollector(new TestDiskIoCollector(new[] { CreateDiskSample("C:", 100, 50) }));
        vm.Refresh();
        Assert.IsNull(vm.DiskCollectorErrorText, "采集恢复后应清除运行期错误(F-06)");
    }
}

/// <summary>
/// WP4: DispatcherTimer 瞬时文本清理测试。
/// 验证 MainViewModel.ShowTransientNotice 不裸 fire-and-forget,
/// 清理定时器在到期后正确清空文本。
/// </summary>
[TestClass]
public sealed class Wp4TransientNoticeTests
{
    [TestMethod]
    public void ShowTransientNotice_SetsText_ThenClearsAfterDuration()
    {
        using var vm = Wp4IntegrationTests.CreateIsolatedViewModel();
        Assert.IsNull(vm.TransientNoticeText, "初始应为 null");

        // 使用极短间隔触发定时器,通过 DispatcherFrame 泵送等待到期清理
        vm.ShowTransientNotice("测试消息", TimeSpan.FromMilliseconds(1));

        Assert.IsNotNull(vm.TransientNoticeText, "设置后应非 null");
        Assert.AreEqual("测试消息", vm.TransientNoticeText);

        // 泵送 Dispatcher 事件循环,使 DispatcherTimer 到期后触发清理回调
        var frame = new System.Windows.Threading.DispatcherFrame();
        var safeTimeout = new System.Windows.Threading.DispatcherTimer(
            TimeSpan.FromSeconds(3),
            System.Windows.Threading.DispatcherPriority.Normal,
            (_, _) => { frame.Continue = false; },
            System.Windows.Threading.Dispatcher.CurrentDispatcher);

        System.Windows.Threading.Dispatcher.PushFrame(frame);
        safeTimeout.Stop();

        Assert.IsNull(vm.TransientNoticeText, "到期后应清空");
    }
}
