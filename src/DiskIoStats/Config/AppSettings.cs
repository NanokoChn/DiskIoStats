using System.IO;
using DiskIoStats.Anomaly;
using DiskIoStats.Attribution.Core;
using DiskIoStats.Stats;

namespace DiskIoStats.Config;

/// <summary>
/// 应用配置模型。阶段四接入 CSV 与阈值字段;Theme 留待阶段六。
/// 字段重命名说明:早期占位的 CsvEnabled/CsvPath 已重命名为 CsvExportEnabled/CsvDirectory,
/// 旧 settings.json 中的同名字段在反序列化时被自动忽略(System.Text.Json 默认跳过未映射属性),
/// 新字段取属性初始化器给出的默认值,不会引发读取异常。
/// </summary>
public sealed class AppSettings
{
    /// <summary>
    /// 采样周期(秒),合法值 1/5/10/30。默认 1。
    /// </summary>
    public int SampleIntervalSeconds { get; set; } = 1;

    // ===== 阈值(阶段四启用)=====

    /// <summary>读速阈值(B/s),默认 50MB/s。连续超过阈值才提示。</summary>
    public long ReadThresholdBytesPerSec { get; set; } = 50L * 1024 * 1024;

    /// <summary>写速阈值(B/s),默认 50MB/s。连续超过阈值才提示。</summary>
    public long WriteThresholdBytesPerSec { get; set; } = 50L * 1024 * 1024;

    /// <summary>
    /// 连续超阈值采样次数,达到后才提示(避免瞬时尖峰误报)。默认 3。
    /// </summary>
    public int ThresholdConsecutiveCount { get; set; } = 3;

    // ===== CSV 导出(阶段四启用)=====

    /// <summary>
    /// 是否启用 CSV 导出。默认 false(避免工具自身写盘),需要记录 IO 日志时可在设置页开启。
    /// </summary>
    public bool CsvExportEnabled { get; set; } = false;

    /// <summary>
    /// CSV 写入目录。空字符串表示使用默认 %AppData%\DiskIoStats\logs。
    /// </summary>
    public string CsvDirectory { get; set; } = string.Empty;

    /// <summary>
    /// 缓冲写入触发阈值(每 N 次采样 flush 一次)。默认 5。最小 1。
    /// </summary>
    public int CsvFlushInterval { get; set; } = 5;

    /// <summary>
    /// 单 CSV 文件大小上限(字节),达到后滚动归档。默认 10MB。
    /// </summary>
    public long CsvMaxFileSizeBytes { get; set; } = 10L * 1024 * 1024;

    /// <summary>
    /// 保留的归档文件数量上限,超出删除最早的。默认 5。
    /// </summary>
    public int CsvMaxArchiveCount { get; set; } = 5;

    // ===== 进程采集(阶段五启用)=====

    /// <summary>
    /// 进程 I/O 采集周期(秒),与磁盘采集解耦避免实例枚举开销影响 UI。
    /// 默认 5。建议不小于 3 秒(Process 类别实例数较多,枚举 + 多计数器读取有开销)。
    /// </summary>
    public int ProcessSampleIntervalSeconds { get; set; } = 5;

    /// <summary>
    /// 是否启用进程 I/O 排行榜采集。关闭后磁盘监控主流程不受影响。
    /// </summary>
    public bool ProcessCollectionEnabled { get; set; } = true;

    /// <summary>
    /// Process ranking table column visibility. Missing fields in old settings.json keep these defaults.
    /// 旧格式(11 布尔对象),保留作为迁移数据源;新格式见 <see cref="ProcessColumnLayout"/>。
    /// </summary>
    public ProcessColumnSettings ProcessColumns { get; set; } = new();

    /// <summary>
    /// 应用排行列有序布局(新格式:列 Key + 显隐 + 顺序 + 是否用户显式配置)。
    /// 旧 settings.json 无此字段时为空,SettingsStore.Load 会从 <see cref="ProcessColumns"/> 迁移出默认顺序。
    /// 用户显式配置(调序/显隐)后写回此字段,后续不再被默认迁移覆盖。
    /// </summary>
    public ProcessColumnLayout? ProcessColumnLayout { get; set; }

    /// <summary>排行主列口径：Speed / SinceStart / LastHour。缺省 Speed。</summary>
    public string RankingFocus { get; set; } = RankingFocusMode.Speed;

    /// <summary>分钟明细保留天数。默认 90，合法 14–365。不改变 SMART 365 / 异常 30 天策略。</summary>
    public int MinuteRetentionDays { get; set; } = 90;

    public AnomalyRuleSettings AnomalyRules { get; set; } = new();

    /// <summary>
    /// 高级精准定位(ETW 按盘符归属进程 IO)。默认 null/关闭,旧 settings.json 无此字段时取默认值,
    /// 不创建 ETW 会话,原排行榜行为与测试不受影响。文档边界:"不替换程序盘,新增实际目标盘"。
    /// </summary>
    public ActualDiskAttributionSettings ActualDiskAttribution { get; set; } = new();

    /// <summary>
    /// 只读 SMART 佐证(通电时长/SSD 磨损%/累计读写量)。默认 null/关闭,旧 settings.json 无此字段时取默认值,
    /// 不拉起 TraceHost,不影响现有监控。启用需 UAC 提权(与 ETW 共享 TraceHost,可独立开启)。
    /// </summary>
    public SmartSettings Smart { get; set; } = new();

    public bool StartWithWindows { get; set; }

    // ===== 托盘行为(阶段七启用)=====

    /// <summary>启动后最小化到托盘。默认 false,保持启动即显示主窗口。</summary>
    public bool MinimizeToTrayOnStartup { get; set; }

    /// <summary>关闭窗口时最小化到托盘而非退出。默认 true,保持现有行为。</summary>
    public bool CloseToTrayEnabled { get; set; } = true;

    /// <summary>
    /// "关闭即最小化到托盘"的首次操作提示是否已展示。默认 false,首次关闭拦截时弹一次性说明,
    /// 展示后持久化为 true,避免每次关闭都打扰用户。
    /// </summary>
    public bool CloseToTrayHintShown { get; set; }

    /// <summary>
    /// WP9.7:首次启动引导是否已完成。默认 false,首次启动弹出一次性引导对话框
    /// (产品定位 + 程序盘/实际目标盘术语 + 阈值档位选择),完成后持久化为 true,
    /// 避免每次启动重复打扰。旧 settings.json 无此字段时取默认 false,使现有用户也获得一次引导。
    /// </summary>
    public bool OnboardingCompleted { get; set; }

    /// <summary>
    /// 启动后是否允许静默检查更新。默认 true。Origin 未配置时不会发出网络请求。
    /// 检查时间与安装标识不写在本文件,见 support-state.json。
    /// </summary>
    public bool CheckForUpdatesOnStartup { get; set; } = true;

    /// <summary>
    /// 启动时是否允许直连 GitHub Releases 检查更新。默认 false,确保零未授权出站请求。
    /// 检查账本与通知去重不写在本文件,见 support-state.json。
    /// </summary>
    public bool CheckGitHubUpdatesOnStartup { get; set; } = false;

    // ===== 通知(阶段七启用)=====

    /// <summary>异常时在主界面状态条提示。默认 true。</summary>
    public bool NotifyInStatusBar { get; set; } = true;

    /// <summary>异常时弹出托盘气泡通知。默认 true。</summary>
    public bool NotifyByTrayBalloon { get; set; } = true;

    /// <summary>异常时弹出 Windows toast 通知。默认 false(管理员权限下有限制)。</summary>
    public bool NotifyByWindowsToast { get; set; }

    /// <summary>同一异常事件的通知冷却时间(秒),避免频繁打扰。默认 300(5 分钟)。</summary>
    public int NotificationCooldownSeconds { get; set; } = 300;

    // ===== 主题(阶段六启用)=====

    /// <summary>
    /// 主题:Light / Dark / System(默认 System,跟随系统浅色/暗色)。
    /// 旧 settings.json 若无此字段,反序列化时取此默认值,向后兼容。
    /// </summary>
    public string Theme { get; set; } = "System";

    /// <summary>
    /// 界面语言:System / zh-CN / en-US(默认 System,跟随系统 UI 语言)。
    /// 旧 settings.json 无此字段时取默认值,向后兼容;非法值由 SettingsStore.NormalizeLanguage 归一。
    /// </summary>
    public string Language { get; set; } = "System";

    /// <summary>
    /// 解析实际使用的 CSV 目录:配置为空时回落到 %AppData%\DiskIoStats\logs。
    /// </summary>
    public string ResolveCsvDirectory()
    {
        return string.IsNullOrWhiteSpace(CsvDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "DiskIoStats", "logs")
            : CsvDirectory;
    }

    public AppSettings Clone()
    {
        return new AppSettings
        {
            SampleIntervalSeconds = SampleIntervalSeconds,
            ReadThresholdBytesPerSec = ReadThresholdBytesPerSec,
            WriteThresholdBytesPerSec = WriteThresholdBytesPerSec,
            ThresholdConsecutiveCount = ThresholdConsecutiveCount,
            CsvExportEnabled = CsvExportEnabled,
            CsvDirectory = CsvDirectory,
            CsvFlushInterval = CsvFlushInterval,
            CsvMaxFileSizeBytes = CsvMaxFileSizeBytes,
            CsvMaxArchiveCount = CsvMaxArchiveCount,
            ProcessSampleIntervalSeconds = ProcessSampleIntervalSeconds,
            ProcessCollectionEnabled = ProcessCollectionEnabled,
            ProcessColumns = (ProcessColumns ?? new ProcessColumnSettings()).Clone(),
            ProcessColumnLayout = ProcessColumnLayout?.Clone(),
            RankingFocus = RankingFocus,
            MinuteRetentionDays = MinuteRetentionDays,
            AnomalyRules = (AnomalyRules ?? new AnomalyRuleSettings()).Clone(),
            ActualDiskAttribution = (ActualDiskAttribution ?? new ActualDiskAttributionSettings()).Clone(),
            Smart = (Smart ?? new SmartSettings()).Clone(),
            StartWithWindows = StartWithWindows,
            MinimizeToTrayOnStartup = MinimizeToTrayOnStartup,
            CloseToTrayEnabled = CloseToTrayEnabled,
            CloseToTrayHintShown = CloseToTrayHintShown,
            OnboardingCompleted = OnboardingCompleted,
            CheckForUpdatesOnStartup = CheckForUpdatesOnStartup,
            CheckGitHubUpdatesOnStartup = CheckGitHubUpdatesOnStartup,
            NotifyInStatusBar = NotifyInStatusBar,
            NotifyByTrayBalloon = NotifyByTrayBalloon,
            NotifyByWindowsToast = NotifyByWindowsToast,
            NotificationCooldownSeconds = NotificationCooldownSeconds,
            Theme = Theme,
            Language = Language
        };
    }
}

public sealed class ProcessColumnSettings
{
    public bool ShowAppDrive { get; set; } = true;

    public bool ShowPid { get; set; } = false;  // WP6: 新用户默认隐藏,减少列数

    public bool ShowSinceStartRead { get; set; } = true;

    public bool ShowSinceStartWrite { get; set; } = true;

    public bool ShowLastHourRead { get; set; } = true;

    public bool ShowLastHourWrite { get; set; } = true;

    public bool ShowTodayRead { get; set; } = false;  // WP6: 新用户默认隐藏

    public bool ShowTodayWrite { get; set; } = false;  // WP6: 新用户默认隐藏

    public bool ShowReadSpeed { get; set; } = true;

    public bool ShowWriteSpeed { get; set; } = true;

    public bool ShowTotalSpeed { get; set; } = true;

    public ProcessColumnSettings Clone()
    {
        return new ProcessColumnSettings
        {
            ShowAppDrive = ShowAppDrive,
            ShowPid = ShowPid,
            ShowSinceStartRead = ShowSinceStartRead,
            ShowSinceStartWrite = ShowSinceStartWrite,
            ShowLastHourRead = ShowLastHourRead,
            ShowLastHourWrite = ShowLastHourWrite,
            ShowTodayRead = ShowTodayRead,
            ShowTodayWrite = ShowTodayWrite,
            ShowReadSpeed = ShowReadSpeed,
            ShowWriteSpeed = ShowWriteSpeed,
            ShowTotalSpeed = ShowTotalSpeed
        };
    }
}

/// <summary>应用排行列 Key 常量。含可配置列与不可配置列(App/Instance/Operation),统一驱动顺序。</summary>
public static class ProcessColumnKeys
{
    public const string App = "App";
    public const string ActualWriteDrive = "ActualWriteDrive";
    public const string ActualReadDrive = "ActualReadDrive";
    public const string TotalSpeed = "TotalSpeed";
    public const string Sparkline = "Sparkline";
    public const string WriteSpeed = "WriteSpeed";
    public const string ReadSpeed = "ReadSpeed";
    public const string LastHourWrite = "LastHourWrite";
    public const string LastHourRead = "LastHourRead";
    public const string SinceStartWrite = "SinceStartWrite";
    public const string SinceStartRead = "SinceStartRead";

    /// <summary>当天读取(兼容列,不出现在默认布局中,仅用于列头 Tag/排序键)。</summary>
    public const string TodayRead = "TodayRead";

    /// <summary>当天写入(兼容列,不出现在默认布局中,仅用于列头 Tag/排序键)。</summary>
    public const string TodayWrite = "TodayWrite";
    public const string Instance = "Instance";
    public const string Pid = "Pid";
    public const string AppDrive = "AppDrive";
    public const string Operation = "Operation";

    /// <summary>所有列 Key(默认顺序:应用->实际盘->速度->近1h->本次累计->实例->PID->程序盘->操作)。</summary>
    public static readonly string[] DefaultOrder =
    {
        App, ActualWriteDrive, ActualReadDrive, TotalSpeed, Sparkline, WriteSpeed, ReadSpeed,
        LastHourWrite, LastHourRead, SinceStartWrite, SinceStartRead, Instance, Pid, AppDrive, Operation
    };

    /// <summary>不可由用户调整顺序/显隐的列(始终显示在固定相对位置,UI 中灰显)。</summary>
    public static readonly HashSet<string> FixedColumns = new() { App, Operation };

    /// <summary>仅高级精准定位模式有数据的列。</summary>
    public static readonly HashSet<string> AdvancedOnlyColumns = new() { ActualWriteDrive, ActualReadDrive };
}

/// <summary>单列配置:Key + 显隐 + 是否用户显式配置过(用于实际盘自动前置兼容策略)。</summary>
public sealed record ProcessColumnEntry(string Key, bool Visible, bool UserConfigured)
{
    /// <summary>无参构造供 JSON 反序列化。</summary>
    public ProcessColumnEntry() : this(string.Empty, true, false) { }
}

/// <summary>
/// 应用排行列有序布局(新格式)。Entries 顺序即显示顺序。
/// 旧 settings.json 无此字段时为 null,SettingsStore.Load 从 ProcessColumnSettings 迁移默认布局。
/// </summary>
public sealed class ProcessColumnLayout
{
    public List<ProcessColumnEntry> Entries { get; set; } = new();

    public ProcessColumnLayout Clone()
    {
        return new ProcessColumnLayout
        {
            Entries = (Entries ?? new List<ProcessColumnEntry>())
                .Where(e => e is not null)
                .Select(e => e with { })
                .ToList()
        };
    }

    /// <summary>构建默认布局:全部列按 DefaultOrder 排列,可配置列默认显隐=true(实际盘列初始隐藏,启用高级模式时自动前置),
    /// 不可配置列始终 Visible=true。所有列 UserConfigured=false(未由用户显式配置)。</summary>
    public static ProcessColumnLayout CreateDefault(ProcessColumnSettings? legacy)
    {
        var isNewSettings = legacy is null;
        legacy ??= new ProcessColumnSettings();
        var layout = new ProcessColumnLayout();
        foreach (var key in ProcessColumnKeys.DefaultOrder)
        {
            bool visible = isNewSettings
                ? key is ProcessColumnKeys.App
                    or ProcessColumnKeys.ActualWriteDrive
                    or ProcessColumnKeys.TotalSpeed
                    or ProcessColumnKeys.WriteSpeed
                    or ProcessColumnKeys.ReadSpeed
                    or ProcessColumnKeys.LastHourWrite
                    or ProcessColumnKeys.LastHourRead
                    or ProcessColumnKeys.AppDrive
                    or ProcessColumnKeys.Operation
                : key switch
            {
                ProcessColumnKeys.App => true,
                ProcessColumnKeys.Instance => true,
                ProcessColumnKeys.Operation => true,
                ProcessColumnKeys.ActualWriteDrive => false,
                ProcessColumnKeys.ActualReadDrive => false,
                ProcessColumnKeys.AppDrive => legacy.ShowAppDrive,
                ProcessColumnKeys.Pid => legacy.ShowPid,
                ProcessColumnKeys.LastHourRead => legacy.ShowLastHourRead,
                ProcessColumnKeys.LastHourWrite => legacy.ShowLastHourWrite,
                ProcessColumnKeys.SinceStartRead => legacy.ShowSinceStartRead,
                ProcessColumnKeys.SinceStartWrite => legacy.ShowSinceStartWrite,
                ProcessColumnKeys.ReadSpeed => legacy.ShowReadSpeed,
                ProcessColumnKeys.WriteSpeed => legacy.ShowWriteSpeed,
                ProcessColumnKeys.TotalSpeed => legacy.ShowTotalSpeed,
                ProcessColumnKeys.Sparkline => false,
                _ => true
            };
            layout.Entries.Add(new ProcessColumnEntry(key, visible, UserConfigured: false));
        }
        return layout;
    }

    /// <summary>
    /// 归一化已有布局(P1复审):修复损坏/手工修改的配置。
    /// - 按 Key 去重(保留首次出现,忽略后续重复);
    /// - 忽略未知 Key(不在 DefaultOrder 中的);
    /// - 补齐 DefaultOrder 缺失项(追加到末尾,UserConfigured=false);
    /// - 强制固定列(App/Instance/Operation)始终可见,忽略用户隐藏设置;
    /// - 保留有效用户顺序与显隐配置。
    /// </summary>
    public static ProcessColumnLayout Normalize(
        ProcessColumnLayout layout,
        ProcessColumnSettings? legacy = null)
    {
        var validKeys = new HashSet<string>(ProcessColumnKeys.DefaultOrder);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ProcessColumnEntry>();

        // 保留有效且未重复的条目,强制固定列可见
        foreach (var entry in layout.Entries ?? new List<ProcessColumnEntry>())
        {
            if (entry is null) continue;
            if (string.IsNullOrEmpty(entry.Key)) continue;
            if (!validKeys.Contains(entry.Key)) continue;  // 忽略未知 Key
            if (!seen.Add(entry.Key)) continue;  // 去重

            bool visible = ProcessColumnKeys.FixedColumns.Contains(entry.Key) ? true : entry.Visible;
            result.Add(new ProcessColumnEntry(entry.Key, visible, entry.UserConfigured));
        }

        // 补齐缺失项(未来新增列或被删除的合法列)
        foreach (var key in ProcessColumnKeys.DefaultOrder)
        {
            if (!seen.Contains(key))
            {
                bool visible = key switch
                {
                    ProcessColumnKeys.App or ProcessColumnKeys.Operation => true,
                    ProcessColumnKeys.ActualWriteDrive or ProcessColumnKeys.ActualReadDrive => false,
                    ProcessColumnKeys.LastHourRead => legacy?.ShowLastHourRead ?? true,
                    ProcessColumnKeys.LastHourWrite => legacy?.ShowLastHourWrite ?? true,
                    ProcessColumnKeys.Sparkline => false,
                    _ => true
                };
                result.Add(new ProcessColumnEntry(key, visible, UserConfigured: false));
            }
        }

        return new ProcessColumnLayout { Entries = result };
    }
}
