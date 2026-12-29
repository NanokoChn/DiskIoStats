using System.IO;
using System.Text.Json;
using DiskIoStats.Attribution.Core;
using DiskIoStats.Anomaly;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;
using DiskIoStats.Stats;

namespace DiskIoStats.Config;

/// <summary>
/// settings.json 读写。路径:%AppData%\DiskIoStats\settings.json。
/// 读失败/文件缺失返回默认 AppSettings;写失败吞异常不阻断主流程。
/// </summary>
public static class SettingsStore
{
    private static readonly string DefaultSettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "DiskIoStats");

    private static string? _directoryOverride;
    private static string _settingsDir = DefaultSettingsDir;
    private static string _settingsFilePath = Path.Combine(DefaultSettingsDir, "settings.json");

    /// <summary>
    /// 测试隔离 seam:重定向 settings.json 所在目录,避免测试运行把默认配置写进真实
    /// %AppData%\DiskIoStats\settings.json(实测:一轮 dotnet test 会把用户的列布局、
    /// 自定义异常阈值和多个开关覆盖成默认值,并让应用退回引导页)。
    /// 置 null 恢复默认目录。仅测试初始化/清理时调用,运行期不应变更。
    /// </summary>
    internal static string? DirectoryOverride
    {
        get => _directoryOverride;
        set
        {
            _directoryOverride = value;
            _settingsDir = value ?? DefaultSettingsDir;
            _settingsFilePath = Path.Combine(_settingsDir, "settings.json");
        }
    }

    /// <summary>当前生效的配置目录(诊断/测试断言用)。</summary>
    internal static string CurrentSettingsDir => _settingsDir;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>M-6:串行化并发 Save,避免共享 .tmp 文件被交叉覆盖/删除。</summary>
    private static readonly object _saveGate = new();

    /// <summary>
    /// 最近一次 Load 失败时的提示信息(配置损坏/无权限),供启动状态条提示;成功则为 null。
    /// </summary>
    public static string? LastLoadWarning { get; private set; }

    public static AppSettings Load()
    {
        return LoadFromPath(_settingsFilePath);
    }

    /// <summary>WP4:从指定路径加载,供测试临时目录使用。复用 Load 完整规范化逻辑。</summary>
    internal static AppSettings LoadFromPath(string settingsFilePath)
    {
        LastLoadWarning = null;
        try
        {
            if (!File.Exists(settingsFilePath))
            {
                var newSettings = new AppSettings();
                newSettings.ProcessColumnLayout = ProcessColumnLayout.CreateDefault(legacy: null);
                return newSettings;
            }
            var json = File.ReadAllText(settingsFilePath);
            // 字段缺失时 JsonSerializer 用默认值填充,故旧配置向前兼容
            var settings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            // 已有 settings.json 但没有 OnboardingCompleted 字段:视为升级前的老用户,
            // 标记引导已完成,避免再次弹出引导并用预设覆盖自定义阈值。
            if (!JsonObjectHasProperty(json, "OnboardingCompleted"))
            {
                settings.OnboardingCompleted = true;
            }
            // M-10:集中规范化,避免损坏/手工修改的配置值导致启动崩溃。
            // SampleIntervalSeconds 非法时 clamp 到白名单默认值 5。
            settings.SampleIntervalSeconds = NormalizeSampleInterval(settings.SampleIntervalSeconds);
            // M-6:进程采样周期与 MainViewModel.NormalizeProcessSampleInterval 同口径(5/10/30/60)。
            settings.ProcessSampleIntervalSeconds = NormalizeProcessSampleInterval(settings.ProcessSampleIntervalSeconds);
            // WP4:Theme 白名单规范化:仅接受 System/Light/Dark,非法/未知值安全回退 System。
            settings.Theme = NormalizeTheme(settings.Theme);
            // i18n(Task 1):Language 白名单规范化:仅接受 System/zh-CN/en-US,非法/未知值安全回退 System。
            settings.Language = NormalizeLanguage(settings.Language);
            // Bug #4 迁移:旧版本 RetentionSeconds 默认值为 60,ADR §8.2 已改为 300(以 Close 驱动为主,
            // TTL 仅兜底)。旧 settings.json 中 60 是历史默认值而非用户主动选择,统一提升到 300。
            // 其他值(含 0=禁用 TTL、用户自定义值)保持不变。
            if (settings.ActualDiskAttribution?.RetentionSeconds == 60)
            {
                settings.ActualDiskAttribution.RetentionSeconds = 300;
            }
            NormalizeAttribution(settings);
            // 列布局迁移与归一化(P1复审):
            // - 旧 settings.json 无 ProcessColumnLayout(null/空)从旧 ProcessColumns(11 布尔)推导默认有序布局;
            // - 已有布局经 Normalize 修复损坏数据:去重、忽略未知 Key、补缺项、强制固定列可见。
            NormalizeProcessColumnLayout(settings);
            // SMART 配置规范化:轮询间隔白名单、阈值范围、Critical > Threshold
            NormalizeSmart(settings);
            // F-09:异常规则规范化,防手改配置的非正阈值导致 Burst 永久触发且永不恢复
            NormalizeAnomalyRules(settings);
            settings.RankingFocus = RankingFocusMode.Normalize(settings.RankingFocus);
            settings.MinuteRetentionDays = TimeSlotBaseline.ClampMinuteRetentionDays(settings.MinuteRetentionDays);
            if (settings.AnomalyRules.TimeSlotLookbackDays <= 0)
            {
                settings.AnomalyRules.TimeSlotLookbackDays = TimeSlotBaseline.DefaultLookbackDays;
            }

            settings.AnomalyRules.TimeSlotLookbackDays = TimeSlotBaseline.ClampLookbackDays(
                settings.AnomalyRules.TimeSlotLookbackDays,
                settings.MinuteRetentionDays);
            return settings;
        }
        catch (Exception ex)
        {
            // 损坏/无权限等情况降级为默认配置,不阻断启动,但记录日志并暴露提示供状态条展示
            // M-6:降级默认配置必须与无文件首次默认一致,补齐 ProcessColumnLayout(否则排行页无布局)。
            ErrorLogger.Log(ex, "SettingsStore.Load");
            LastLoadWarning = L.Get("Settings.LoadFailedWarning");
            return new AppSettings
            {
                ProcessColumnLayout = ProcessColumnLayout.CreateDefault(legacy: null)
            };
        }
    }

    /// <summary>JSON 对象是否显式包含该属性(缺失与默认 false 必须区分)。</summary>
    private static bool JsonObjectHasProperty(string json, string propertyName)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty(propertyName, out _);
    }

    /// <summary>
    /// 规范化高级精准定位参数:TopN &lt; 1 回退 20;RetentionSeconds &lt; 0 回退 300。
    /// RetentionSeconds = 0 表示关闭 TTL,属于合法值,不改。
    /// </summary>
    internal static void NormalizeAttribution(AppSettings settings)
    {
        settings.ActualDiskAttribution ??= new ActualDiskAttributionSettings();
        if (settings.ActualDiskAttribution.TopProcessesPerDrive < 1)
        {
            settings.ActualDiskAttribution.TopProcessesPerDrive = 20;
        }
        if (settings.ActualDiskAttribution.RetentionSeconds < 0)
        {
            settings.ActualDiskAttribution.RetentionSeconds = 300;
        }
    }

    /// <summary>迁移并归一化反序列化后的应用排行列布局。</summary>
    internal static void NormalizeProcessColumnLayout(AppSettings settings)
    {
        if (settings.ProcessColumnLayout?.Entries is not { Count: > 0 })
        {
            settings.ProcessColumnLayout = ProcessColumnLayout.CreateDefault(settings.ProcessColumns);
        }
        else
        {
            settings.ProcessColumnLayout = ProcessColumnLayout.Normalize(
                settings.ProcessColumnLayout,
                settings.ProcessColumns);
        }
    }

    /// <summary>
    /// 规范化 SMART 配置:轮询间隔白名单 {1800,3600,7200,21600},
    /// 阈值 0-100,Critical > Threshold。非法值回退默认。
    /// </summary>
    internal static void NormalizeSmart(AppSettings settings)
    {
        settings.Smart ??= new SmartSettings();

        // 轮询间隔白名单
        if (settings.Smart.PollIntervalSeconds is not (1800 or 3600 or 7200 or 21600))
        {
            settings.Smart.PollIntervalSeconds = 3600;
        }

        // 磨损阈值范围 0-100
        if (settings.Smart.WearThresholdPercent is < 0 or > 100)
        {
            settings.Smart.WearThresholdPercent = 80;
        }

        // 高危阈值范围 0-100
        if (settings.Smart.WearCriticalPercent is < 0 or > 100)
        {
            settings.Smart.WearCriticalPercent = 95;
        }

        // Critical 必须 > Threshold,否则回退默认
        if (settings.Smart.WearCriticalPercent <= settings.Smart.WearThresholdPercent)
        {
            settings.Smart.WearThresholdPercent = 80;
            settings.Smart.WearCriticalPercent = 95;
        }
    }

    /// <summary>
    /// F-09:规范化异常检测规则,防手改/损坏的 settings.json 破坏检测语义。
    /// 磁盘级阈值/窗口为非正数时,Burst 判定(WindowBytes >= 阈值)永久成立,
    /// 而恢复分支要求阈值 > 0 才执行,异常将永不恢复——统一回退默认值。
    /// RetentionMode 白名单 Days/Count;天数/条数非正回退默认。
    /// 应用级限额的 0/负值由检测器 "&gt; 0" 守卫安全跳过(视为该维度未启用),不在此强改。
    /// </summary>
    internal static void NormalizeAnomalyRules(AppSettings settings)
    {
        settings.AnomalyRules ??= new AnomalyRuleSettings();
        var rules = settings.AnomalyRules;
        var defaults = new AnomalyRuleSettings();

        if (rules.BurstWriteBytes <= 0) rules.BurstWriteBytes = defaults.BurstWriteBytes;
        if (rules.BurstReadBytes <= 0) rules.BurstReadBytes = defaults.BurstReadBytes;
        if (rules.BurstWindowMinutes <= 0) rules.BurstWindowMinutes = defaults.BurstWindowMinutes;
        if (rules.SustainedHighWriteBytesPerSec <= 0) rules.SustainedHighWriteBytesPerSec = defaults.SustainedHighWriteBytesPerSec;
        if (rules.SustainedHighReadBytesPerSec <= 0) rules.SustainedHighReadBytesPerSec = defaults.SustainedHighReadBytesPerSec;
        if (rules.SustainedHighMinutes <= 0) rules.SustainedHighMinutes = defaults.SustainedHighMinutes;
        if (rules.LowSustainedWriteBytesPerSec <= 0) rules.LowSustainedWriteBytesPerSec = defaults.LowSustainedWriteBytesPerSec;
        if (rules.LowSustainedReadBytesPerSec <= 0) rules.LowSustainedReadBytesPerSec = defaults.LowSustainedReadBytesPerSec;
        if (rules.LowSustainedMinutes <= 0) rules.LowSustainedMinutes = defaults.LowSustainedMinutes;
        if (rules.LowSustainedWriteMinimumBytes <= 0) rules.LowSustainedWriteMinimumBytes = defaults.LowSustainedWriteMinimumBytes;
        if (rules.LowSustainedReadMinimumBytes <= 0) rules.LowSustainedReadMinimumBytes = defaults.LowSustainedReadMinimumBytes;
        if (rules.DefaultApplicationSustainedMinutes <= 0) rules.DefaultApplicationSustainedMinutes = defaults.DefaultApplicationSustainedMinutes;

        if (!string.Equals(rules.RetentionMode, "Days", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(rules.RetentionMode, "Count", StringComparison.OrdinalIgnoreCase))
        {
            rules.RetentionMode = defaults.RetentionMode;
        }
        if (rules.RetentionDays <= 0) rules.RetentionDays = defaults.RetentionDays;
        if (rules.RetentionCount <= 0) rules.RetentionCount = defaults.RetentionCount;

        rules.DiskRules ??= new List<DiskAnomalyRuleSettings>();
        // H-17:剔除损坏配置中的 null 元素,避免后续规范化/运行期访问抛 NullReferenceException。
        rules.DiskRules.RemoveAll(rule => rule is null);
        var diskDefaults = new DiskAnomalyRuleSettings();
        foreach (var disk in rules.DiskRules)
        {
            if (disk.SustainedHighWriteBytesPerSec <= 0) disk.SustainedHighWriteBytesPerSec = diskDefaults.SustainedHighWriteBytesPerSec;
            if (disk.SustainedHighReadBytesPerSec <= 0) disk.SustainedHighReadBytesPerSec = diskDefaults.SustainedHighReadBytesPerSec;
            if (disk.SustainedHighMinutes <= 0) disk.SustainedHighMinutes = diskDefaults.SustainedHighMinutes;
        }

        rules.ApplicationRules ??= new List<ApplicationAnomalyRuleSettings>();
        rules.ApplicationRules.RemoveAll(rule => rule is null);
        var appDefaults = new ApplicationAnomalyRuleSettings();
        foreach (var app in rules.ApplicationRules)
        {
            // R-M6:先去首尾空白再参与去重,避免带空白规则绕过规范化键比较而保留失效重复项。
            app.ProcessName = app.ProcessName?.Trim() ?? string.Empty;
            app.ExecutablePath = app.ExecutablePath?.Trim();
            if (app.SustainedMinutes <= 0) app.SustainedMinutes = appDefaults.SustainedMinutes;
        }

        // H-17:对规范化键相同的重复启用应用规则保留最后一条,移除同键较早的启用项,
        // 与 AnomalyDetector 的状态键口径一致,避免 UpdateSettings/运行期按重复键产生歧义。
        // 停用规则不参与去重(保留用户配置),倒序遍历便于原地移除较早项。
        var seenActiveApplicationKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = rules.ApplicationRules.Count - 1; i >= 0; i--)
        {
            var app = rules.ApplicationRules[i];
            if (!app.Enabled || string.IsNullOrWhiteSpace(app.ProcessName)) continue;
            if (!seenActiveApplicationKeys.Add(AnomalyDetector.GetApplicationStateKey(app)))
            {
                rules.ApplicationRules.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// 规范化采样周期(M-10):仅接受白名单 {1,5,10,30},
    /// 非法值(负数/0/极大值/不在白名单)回落到默认 5 秒。
    /// 与 MainWindow 的 TimeSpan.FromSeconds 配合,避免负数抛 ArgumentOutOfRangeException。
    /// </summary>
    public static int NormalizeSampleInterval(int value)
    {
        return value is 1 or 5 or 10 or 30 ? value : 5;
    }

    /// <summary>
    /// M-6:规范化进程采集周期,与 MainViewModel.NormalizeProcessSampleInterval 同口径:
    /// 合法档位 {5,10,30,60};非法值按档位向上归并(&lt;5→5,&lt;10→10,&lt;30→30,其余→60)。
    /// </summary>
    public static int NormalizeProcessSampleInterval(int value)
    {
        return value switch
        {
            5 or 10 or 30 or 60 => value,
            < 5 => 5,
            < 10 => 10,
            < 30 => 30,
            _ => 60
        };
    }

    /// <summary>
    /// WP4:规范化主题值。仅接受白名单 "System"/"Light"/"Dark",
    /// 旧 settings.json 缺字段为 null/空,或损坏/未知值,均安全回退 "System"。
    /// </summary>
    public static string NormalizeTheme(string? theme)
    {
        if (string.IsNullOrEmpty(theme)) return "System";
        return theme switch
        {
            "System" or "Light" or "Dark" => theme,
            _ => "System"
        };
    }

    /// <summary>
    /// i18n(Task 1):规范化界面语言值。仅接受白名单 System / zh-CN / en-US(忽略大小写,
    /// 并统一规范为标准大小写);旧 settings.json 缺字段(null/空)或损坏/未知值均安全回退 System。
    /// 与 NormalizeTheme 的区别:语言名大小写不敏感,手改配置里的 "EN-us" 也应被接受。
    /// </summary>
    public static string NormalizeLanguage(string? language)
    {
        if (string.IsNullOrEmpty(language)) return L.System;
        if (string.Equals(language, L.System, StringComparison.OrdinalIgnoreCase)) return L.System;
        if (string.Equals(language, L.ZhCn, StringComparison.OrdinalIgnoreCase)) return L.ZhCn;
        if (string.Equals(language, L.EnUs, StringComparison.OrdinalIgnoreCase)) return L.EnUs;
        return L.System;
    }

    /// <summary>
    /// 保存配置到 settings.json。原子写(临时文件+Move)避免半写损坏。
    /// 返回值:A3 修复--失败时返回 false 并记录到 error.log,供调用方提示用户。
    /// 旧实现完全吞异常,用户以为设置已保存但实际未生效。
    /// </summary>
    /// <returns>true 保存成功;false 写入失败(权限/磁盘满等),详见 error.log。</returns>
    public static bool Save(AppSettings settings)
    {
        return SaveToPath(settings, _settingsDir, _settingsFilePath);
    }

    /// <summary>WP4:保存到指定路径+目录,供测试临时目录使用。复用 Save 原子写逻辑。</summary>
    internal static bool SaveToPath(AppSettings settings, string settingsDir, string settingsFilePath)
    {
        lock (_saveGate)
        {
            // M-6:每次保存使用唯一 GUID 临时文件名,避免并发 Save 共享同一 .tmp 相互覆盖;
            // 锁保证同进程 Save 串行,finally 尽力清理失败残留的临时文件。
            string? tmp = null;
            try
            {
                Directory.CreateDirectory(settingsDir);
                var json = JsonSerializer.Serialize(settings, JsonOptions);
                // 原子性优先:先写临时文件再原子替换,避免半写损坏。
                // File.Move 在 NTFS 同卷下使用 MoveFileEx(MOVEFILE_REPLACE_EXISTING),是原子操作。
                tmp = $"{settingsFilePath}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, settingsFilePath, overwrite: true);
                tmp = null; // 已移动到目标路径,无需清理
                return true;
            }
            catch (Exception ex)
            {
                // A3:不再静默吞,记录到 error.log 供诊断;返回 false 让调用方弹框提示用户
                ErrorLogger.Log(ex, "SettingsStore.Save");
                return false;
            }
            finally
            {
                if (tmp is not null)
                {
                    try
                    {
                        if (File.Exists(tmp)) File.Delete(tmp);
                    }
                    catch
                    {
                        // 清理临时文件为 best-effort,不覆盖保存结果
                    }
                }
            }
        }
    }
}
