using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DiskIoStats.Anomaly;
using DiskIoStats.Config;
using DiskIoStats.Helpers;
using DiskIoStats.Stats;
using DiskIoStats.Support;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Views;

public partial class SettingsWindow : Window
{
    private const double BytesPerMegabyte = 1024d * 1024d;
    private const double BytesPerGigabyte = 1024d * 1024d * 1024d;
    private static readonly int[] MinuteRetentionChoices = { 14, 30, 90, 180, 365 };
    private static readonly int[] TimeSlotLookbackChoices = { 7, 14, 30 };

    private const string RetentionDaysText = "最近 30 天";
    private const string RetentionCountText = "最近 1000 条";

    private readonly AppSettings _settings;
    private List<ApplicationRuleListItem> _applicationRuleItems = new();

    /// <summary>P2-11c:抑制规则撤销回调(从 SettingsWindow 即时删除规则,不走 OK 提交)。返回 true=删除成功。</summary>
    private readonly Func<string, bool>? _onRemoveSuppressionRule;
    private readonly UpdateCoordinator? _updateCoordinator;
    private readonly CancellationToken _updateCancellation;
    private List<SuppressionRuleListItem> _suppressionRuleItems = new();
    private bool _checkingUpdates;

    /// <summary>字段显示 tab 绑定的有序列配置(从 _settings.ProcessColumnLayout 构建,OK 时写回)。</summary>
    public ObservableCollection<ColumnConfig> ColumnConfigs { get; } = new();

    internal SettingsWindow(AppSettings settings, IEnumerable<string>? diskIds = null, int selectedTabIndex = 0,
        IReadOnlyList<SuppressionRule>? suppressionRules = null, Func<string, bool>? onRemoveSuppressionRule = null,
        UpdateCoordinator? updateCoordinator = null, CancellationToken updateCancellation = default)
    {
        InitializeComponent();
        // WP5:窗口 handle 创建后按当前 resolved 主题切换标题栏(沉浸式暗色)。
        App.WireTitleBarThemeOnSourceInitialized(this);
        _settings = settings.Clone();
        _onRemoveSuppressionRule = onRemoveSuppressionRule;
        _updateCoordinator = updateCoordinator;
        _updateCancellation = updateCancellation;
        _settings.AnomalyRules ??= new AnomalyRuleSettings();
        _settings.AnomalyRules.DiskRules ??= new List<DiskAnomalyRuleSettings>();
        _settings.AnomalyRules.ApplicationRules ??= new List<ApplicationAnomalyRuleSettings>();

        AnomalyRetentionComboBox.ItemsSource = new[] { RetentionDaysText, RetentionCountText };
        ProcessCollectionCheckBox.IsChecked = _settings.ProcessCollectionEnabled;
        ActualDiskAttributionCheckBox.IsChecked = _settings.ActualDiskAttribution.Enabled;
        SmartEnabledCheckBox.IsChecked = _settings.Smart.Enabled;
        SmartWearThresholdTextBox.Text = _settings.Smart.WearThresholdPercent.ToString(CultureInfo.CurrentCulture);
        SmartWearCriticalTextBox.Text = _settings.Smart.WearCriticalPercent.ToString(CultureInfo.CurrentCulture);
        CsvEnabledCheckBox.IsChecked = _settings.CsvExportEnabled;
        CsvFlushIntervalTextBox.Text = Math.Max(1, _settings.CsvFlushInterval).ToString(CultureInfo.CurrentCulture);
        // C7:显示当前 CSV 目录配置(空字符串表示用默认目录)
        CsvDirectoryTextBox.Text = _settings.CsvDirectory ?? string.Empty;
        AnomalyEnabledCheckBox.IsChecked = _settings.AnomalyRules.Enabled;
        AnomalyRetentionComboBox.SelectedItem = string.Equals(_settings.AnomalyRules.RetentionMode, "Count", StringComparison.OrdinalIgnoreCase)
            ? RetentionCountText
            : RetentionDaysText;
        StartWithWindowsCheckBox.IsChecked = _settings.StartWithWindows;
        MinimizeToTrayOnStartupCheckBox.IsChecked = _settings.MinimizeToTrayOnStartup;
        CloseToTrayEnabledCheckBox.IsChecked = _settings.CloseToTrayEnabled;

        // WP4:主题 ComboBox(System/Light/Dark)
        ThemeComboBox.ItemsSource = new[] { "System", "Light", "Dark" };
        ThemeComboBox.SelectedItem = SettingsStore.NormalizeTheme(_settings.Theme);

        NotifyInStatusBarCheckBox.IsChecked = _settings.NotifyInStatusBar;
        NotifyByTrayBalloonCheckBox.IsChecked = _settings.NotifyByTrayBalloon;
        NotifyByWindowsToastCheckBox.IsChecked = _settings.NotifyByWindowsToast;
        NotificationCooldownTextBox.Text = Math.Max(0, _settings.NotificationCooldownSeconds).ToString(CultureInfo.CurrentCulture);
        InitializeAboutCard();

        ReloadCautionThresholdControlsFromSettings();
        LoadRoadmapControlsFromSettings();
        BurstWriteGbTextBox.Text = FormatNumber(_settings.AnomalyRules.BurstWriteBytes / BytesPerGigabyte);
        BurstReadGbTextBox.Text = FormatNumber(_settings.AnomalyRules.BurstReadBytes / BytesPerGigabyte);
        BurstWindowMinutesTextBox.Text = _settings.AnomalyRules.BurstWindowMinutes.ToString(CultureInfo.CurrentCulture);
        SustainedHighWriteMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.SustainedHighWriteBytesPerSec / BytesPerMegabyte);
        SustainedHighReadMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.SustainedHighReadBytesPerSec / BytesPerMegabyte);
        LowSustainedWriteMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.LowSustainedWriteBytesPerSec / BytesPerMegabyte);
        LowSustainedReadMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.LowSustainedReadBytesPerSec / BytesPerMegabyte);
        SustainedHighMinutesTextBox.Text = _settings.AnomalyRules.SustainedHighMinutes.ToString(CultureInfo.CurrentCulture);
        LowSustainedMinutesTextBox.Text = _settings.AnomalyRules.LowSustainedMinutes.ToString(CultureInfo.CurrentCulture);
        LowSustainedWriteMinGbTextBox.Text = FormatNumber(_settings.AnomalyRules.LowSustainedWriteMinimumBytes / BytesPerGigabyte);
        LowSustainedReadMinGbTextBox.Text = FormatNumber(_settings.AnomalyRules.LowSustainedReadMinimumBytes / BytesPerGigabyte);
        DefaultApplicationRulesEnabledCheckBox.IsChecked = _settings.AnomalyRules.DefaultApplicationRulesEnabled;
        DefaultApplicationWriteMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.DefaultApplicationWriteBytesPerSecLimit / BytesPerMegabyte);
        DefaultApplicationReadMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.DefaultApplicationReadBytesPerSecLimit / BytesPerMegabyte);
        DefaultApplicationSustainedMinutesTextBox.Text = _settings.AnomalyRules.DefaultApplicationSustainedMinutes.ToString(CultureInfo.CurrentCulture);
        DefaultApplicationLastHourWriteGbTextBox.Text = FormatNumber(_settings.AnomalyRules.DefaultApplicationLastHourWriteBytesLimit / BytesPerGigabyte);
        DefaultApplicationLastHourReadGbTextBox.Text = FormatNumber(_settings.AnomalyRules.DefaultApplicationLastHourReadBytesLimit / BytesPerGigabyte);

        var disks = (diskIds ?? Enumerable.Empty<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        DiskRuleDiskComboBox.ItemsSource = disks;
        DiskRuleDiskComboBox.IsEnabled = disks.Count > 0;
        DiskRuleEnabledCheckBox.IsEnabled = disks.Count > 0;
        DiskRuleWriteMbpsTextBox.IsEnabled = disks.Count > 0;
        DiskRuleReadMbpsTextBox.IsEnabled = disks.Count > 0;
        DiskRuleMinutesTextBox.IsEnabled = disks.Count > 0;
        if (disks.Count > 0)
        {
            DiskRuleDiskComboBox.SelectedIndex = 0;
        }
        else
        {
            DiskRuleStatusTextBlock.Text = "启动监控并发现磁盘后可设置专属规则";
        }

        RefreshApplicationRulesList();
        RefreshSuppressionRulesList(suppressionRules);

        // 字段显示 tab:从有序布局构建可编辑集合(替代旧 11 个 CheckBox)
        BuildColumnConfigs();

        SelectInitialTab(selectedTabIndex);
    }

    /// <summary>从 _settings.ProcessColumnLayout 构建 ColumnConfigs(空则用默认)。</summary>
    private void BuildColumnConfigs()
    {
        var layout = _settings.ProcessColumnLayout;
        if (layout is null || layout.Entries.Count == 0)
        {
            layout = ProcessColumnLayout.CreateDefault(_settings.ProcessColumns);
        }
        ColumnConfigs.Clear();
        foreach (var entry in layout.Entries)
        {
            ColumnConfigs.Add(new ColumnConfig(entry.Key, GetColumnHeader(entry.Key), entry.Visible, entry.UserConfigured));
        }
        ColumnLayoutListBox.ItemsSource = ColumnConfigs;
    }

    /// <summary>把当前 ColumnConfigs 写回 _settings.ProcessColumnLayout(OK 时调用)。</summary>
    private void SaveColumnLayout()
    {
        var layout = new ProcessColumnLayout();
        foreach (var c in ColumnConfigs)
        {
            layout.Entries.Add(new ProcessColumnEntry(c.Key, c.Visible, c.UserConfigured));
        }
        _settings.ProcessColumnLayout = layout;
        // 同步旧 ProcessColumns(兼容回退 + 实际盘列不受旧字段管)
        _settings.ProcessColumns.ShowAppDrive = ColumnConfigs.FirstOrDefault(c => c.Key == ProcessColumnKeys.AppDrive)?.Visible ?? true;
        _settings.ProcessColumns.ShowPid = ColumnConfigs.FirstOrDefault(c => c.Key == ProcessColumnKeys.Pid)?.Visible ?? true;
        _settings.ProcessColumns.ShowSinceStartRead = ColumnConfigs.FirstOrDefault(c => c.Key == ProcessColumnKeys.SinceStartRead)?.Visible ?? true;
        _settings.ProcessColumns.ShowSinceStartWrite = ColumnConfigs.FirstOrDefault(c => c.Key == ProcessColumnKeys.SinceStartWrite)?.Visible ?? true;
        _settings.ProcessColumns.ShowLastHourRead = ColumnConfigs.FirstOrDefault(c => c.Key == ProcessColumnKeys.LastHourRead)?.Visible ?? true;
        _settings.ProcessColumns.ShowLastHourWrite = ColumnConfigs.FirstOrDefault(c => c.Key == ProcessColumnKeys.LastHourWrite)?.Visible ?? true;
        _settings.ProcessColumns.ShowReadSpeed = ColumnConfigs.FirstOrDefault(c => c.Key == ProcessColumnKeys.ReadSpeed)?.Visible ?? true;
        _settings.ProcessColumns.ShowWriteSpeed = ColumnConfigs.FirstOrDefault(c => c.Key == ProcessColumnKeys.WriteSpeed)?.Visible ?? true;
        _settings.ProcessColumns.ShowTotalSpeed = ColumnConfigs.FirstOrDefault(c => c.Key == ProcessColumnKeys.TotalSpeed)?.Visible ?? true;
    }

    private static string GetColumnHeader(string key) => key switch
    {
        ProcessColumnKeys.App => "应用",
        ProcessColumnKeys.ActualWriteDrive => "文件请求写卷（ETW）",
        ProcessColumnKeys.ActualReadDrive => "文件请求读卷（ETW）",
        ProcessColumnKeys.TotalSpeed => "总速度",
        ProcessColumnKeys.Sparkline => "走势",
        ProcessColumnKeys.WriteSpeed => "写入",
        ProcessColumnKeys.ReadSpeed => "读取",
        ProcessColumnKeys.LastHourWrite => "近1h写入",
        ProcessColumnKeys.LastHourRead => "近1h读取",
        ProcessColumnKeys.SinceStartWrite => "本次写",
        ProcessColumnKeys.SinceStartRead => "本次读",
        ProcessColumnKeys.Instance => "实例",
        ProcessColumnKeys.Pid => "PID",
        ProcessColumnKeys.AppDrive => "程序盘",
        ProcessColumnKeys.Operation => "操作",
        _ => key
    };

    /// <summary>上移列(ListBox 上移按钮)。固定列不可移。</summary>
    private void OnMoveColumnUp(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.DataContext is ColumnConfig col && !col.IsFixed)
        {
            int idx = ColumnConfigs.IndexOf(col);
            for (int i = idx - 1; i >= 0; i--)
            {
                if (!ColumnConfigs[i].IsFixed)
                {
                    ColumnConfigs.Move(idx, i);
                    col.UserConfigured = true;
                    ColumnConfigs[i].UserConfigured = true;
                    return;
                }
            }
        }
    }

    /// <summary>下移列(ListBox 下移按钮)。固定列不可移。</summary>
    private void OnMoveColumnDown(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.DataContext is ColumnConfig col && !col.IsFixed)
        {
            int idx = ColumnConfigs.IndexOf(col);
            for (int i = idx + 1; i < ColumnConfigs.Count; i++)
            {
                if (!ColumnConfigs[i].IsFixed)
                {
                    ColumnConfigs.Move(idx, i);
                    col.UserConfigured = true;
                    ColumnConfigs[i].UserConfigured = true;
                    return;
                }
            }
        }
    }

    public AppSettings Settings => _settings;

    private void SelectInitialTab(int selectedTabIndex)
    {
        if (selectedTabIndex >= 0 && selectedTabIndex < SettingsTabs.Items.Count)
        {
            SettingsTabs.SelectedIndex = selectedTabIndex;
        }
    }

    /// <summary>
    /// R-22:浏览选择 CSV 目录。把所选路径填入 TextBox(不自动 Trim/校验,保存时统一处理)。
    /// 用户取消或 COM 不可用时保持原值不变。
    /// </summary>
    private void OnBrowseCsvDirectoryClick(object sender, RoutedEventArgs e)
    {
        var current = (CsvDirectoryTextBox.Text ?? string.Empty).Trim();
        var picked = DiskIoStats.Helpers.FolderPicker.PickFolder(
            initialDirectory: Directory.Exists(current) ? current : null,
            title: "选择 CSV 文件存放目录",
            ownerHandle: new System.Windows.Interop.WindowInteropHelper(this).Handle);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            CsvDirectoryTextBox.Text = picked;
        }
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        // P2:一次性收集全部非法输入,单个汇总弹窗提示(原实现逐字段短路,
        // 每次"确定"只弹一个错误,最坏情况用户要修正 17 次才能保存)。
        var errors = new List<string>();
        var csvFlushInterval = ReadPositiveInt(CsvFlushIntervalTextBox.Text, "CSV flush 间隔", errors);
        var cautionWriteMbps = ReadPositiveDouble(CautionWriteMbpsTextBox.Text, "短时偏高写入阈值", errors);
        var cautionReadMbps = ReadPositiveDouble(CautionReadMbpsTextBox.Text, "短时偏高读取阈值", errors);
        var cautionConsecutive = ReadPositiveInt(CautionConsecutiveCountTextBox.Text, "短时偏高连续次数", errors);
        var burstWriteGb = ReadPositiveDouble(BurstWriteGbTextBox.Text, "短时大量写入阈值", errors);
        var burstReadGb = ReadPositiveDouble(BurstReadGbTextBox.Text, "短时大量读取阈值", errors);
        var burstWindowMinutes = ReadPositiveInt(BurstWindowMinutesTextBox.Text, "短时统计窗口", errors);
        var sustainedHighWriteMbps = ReadPositiveDouble(SustainedHighWriteMbpsTextBox.Text, "持续高写入阈值", errors);
        var sustainedHighReadMbps = ReadPositiveDouble(SustainedHighReadMbpsTextBox.Text, "持续高读取阈值", errors);
        var lowSustainedWriteMbps = ReadPositiveDouble(LowSustainedWriteMbpsTextBox.Text, "低速长时间写入阈值", errors);
        var lowSustainedReadMbps = ReadPositiveDouble(LowSustainedReadMbpsTextBox.Text, "低速长时间读取阈值", errors);
        var sustainedHighMinutes = ReadPositiveInt(SustainedHighMinutesTextBox.Text, "持续高读写时间", errors);
        var lowSustainedMinutes = ReadPositiveInt(LowSustainedMinutesTextBox.Text, "低速长时间持续时间", errors);
        var lowSustainedWriteMinGb = ReadPositiveDouble(LowSustainedWriteMinGbTextBox.Text, "低速长时间写入最小累计", errors);
        var lowSustainedReadMinGb = ReadPositiveDouble(LowSustainedReadMinGbTextBox.Text, "低速长时间读取最小累计", errors);
        var defaultApplicationWriteMbps = ReadPositiveDouble(DefaultApplicationWriteMbpsTextBox.Text, "默认应用写入速度上限", errors);
        var defaultApplicationReadMbps = ReadPositiveDouble(DefaultApplicationReadMbpsTextBox.Text, "默认应用读取速度上限", errors);
        var defaultApplicationSustainedMinutes = ReadPositiveInt(DefaultApplicationSustainedMinutesTextBox.Text, "默认应用持续时间", errors);
        var defaultApplicationLastHourWriteGb = ReadPositiveDouble(DefaultApplicationLastHourWriteGbTextBox.Text, "默认应用近1小时写入上限", errors);
        var defaultApplicationLastHourReadGb = ReadPositiveDouble(DefaultApplicationLastHourReadGbTextBox.Text, "默认应用近1小时读取上限", errors);

        // SMART 磨损阈值校验:0-100 且 critical > threshold。
        // 非法输入必须显式提示并恢复原值,不能让 NormalizeSmart 静默改写用户已点击确定的非法输入。
        var smartWearError = ValidateSmartWearThresholds(
            SmartWearThresholdTextBox.Text,
            SmartWearCriticalTextBox.Text,
            out var smartWearThreshold,
            out var smartWearCritical);
        if (smartWearError is not null)
        {
            errors.Add(smartWearError);
        }

        // F-13:非法输入此前被静默丢弃(保留旧值),用户以为已保存。与其他阈值一致:
        // 显式提示并中止保存(0 合法,表示无冷却)。
        if (!int.TryParse(NotificationCooldownTextBox.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var cooldown) || cooldown < 0)
        {
            errors.Add("通知冷却时间必须是大于等于 0 的整数(秒)。");
        }

        if (errors.Count > 0)
        {
            MessageBox.Show(this,
                "以下输入需要修正后才能保存:\n\n• " + string.Join("\n• ", errors),
                "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            if (smartWearError is not null)
            {
                ReloadSmartThresholdControlsFromSettings();
            }
            return;
        }

        _settings.ProcessCollectionEnabled = ProcessCollectionCheckBox.IsChecked == true;
        _settings.ActualDiskAttribution.Enabled = ActualDiskAttributionCheckBox.IsChecked == true;
        _settings.Smart.Enabled = SmartEnabledCheckBox.IsChecked == true;
        _settings.Smart.WearThresholdPercent = smartWearThreshold;
        _settings.Smart.WearCriticalPercent = smartWearCritical;
        _settings.CsvExportEnabled = CsvEnabledCheckBox.IsChecked == true;
        // errors 为空时所有解析结果必然非 null(每个 null 都伴随一条 error)
        _settings.CsvFlushInterval = csvFlushInterval!.Value;
        // C7:回写 CSV 目录(Trim,空串表示用默认目录)。不校验路径存在性,运行时 CsvExporter 会自动创建。
        _settings.CsvDirectory = (CsvDirectoryTextBox.Text ?? string.Empty).Trim();
        _settings.WriteThresholdBytesPerSec = ToBytes(cautionWriteMbps!.Value, BytesPerMegabyte);
        _settings.ReadThresholdBytesPerSec = ToBytes(cautionReadMbps!.Value, BytesPerMegabyte);
        _settings.ThresholdConsecutiveCount = cautionConsecutive!.Value;
        _settings.AnomalyRules.Enabled = AnomalyEnabledCheckBox.IsChecked == true;
        _settings.AnomalyRules.BurstWriteBytes = ToBytes(burstWriteGb!.Value, BytesPerGigabyte);
        _settings.AnomalyRules.BurstReadBytes = ToBytes(burstReadGb!.Value, BytesPerGigabyte);
        _settings.AnomalyRules.BurstWindowMinutes = burstWindowMinutes!.Value;
        _settings.AnomalyRules.SustainedHighWriteBytesPerSec = ToBytes(sustainedHighWriteMbps!.Value, BytesPerMegabyte);
        _settings.AnomalyRules.SustainedHighReadBytesPerSec = ToBytes(sustainedHighReadMbps!.Value, BytesPerMegabyte);
        _settings.AnomalyRules.LowSustainedWriteBytesPerSec = ToBytes(lowSustainedWriteMbps!.Value, BytesPerMegabyte);
        _settings.AnomalyRules.LowSustainedReadBytesPerSec = ToBytes(lowSustainedReadMbps!.Value, BytesPerMegabyte);
        _settings.AnomalyRules.SustainedHighMinutes = sustainedHighMinutes!.Value;
        _settings.AnomalyRules.LowSustainedMinutes = lowSustainedMinutes!.Value;
        _settings.AnomalyRules.LowSustainedWriteMinimumBytes = ToBytes(lowSustainedWriteMinGb!.Value, BytesPerGigabyte);
        _settings.AnomalyRules.LowSustainedReadMinimumBytes = ToBytes(lowSustainedReadMinGb!.Value, BytesPerGigabyte);
        _settings.AnomalyRules.DefaultApplicationRulesEnabled = DefaultApplicationRulesEnabledCheckBox.IsChecked == true;
        _settings.AnomalyRules.DefaultApplicationWriteBytesPerSecLimit = ToBytes(defaultApplicationWriteMbps!.Value, BytesPerMegabyte);
        _settings.AnomalyRules.DefaultApplicationReadBytesPerSecLimit = ToBytes(defaultApplicationReadMbps!.Value, BytesPerMegabyte);
        _settings.AnomalyRules.DefaultApplicationSustainedMinutes = defaultApplicationSustainedMinutes!.Value;
        _settings.AnomalyRules.DefaultApplicationLastHourWriteBytesLimit = ToBytes(defaultApplicationLastHourWriteGb!.Value, BytesPerGigabyte);
        _settings.AnomalyRules.DefaultApplicationLastHourReadBytesLimit = ToBytes(defaultApplicationLastHourReadGb!.Value, BytesPerGigabyte);

        if (AnomalyRetentionComboBox.SelectedItem as string == RetentionCountText)
        {
            _settings.AnomalyRules.RetentionMode = "Count";
            _settings.AnomalyRules.RetentionCount = 1000;
        }
        else
        {
            _settings.AnomalyRules.RetentionMode = "Days";
            _settings.AnomalyRules.RetentionDays = 30;
        }

        _settings.MinuteRetentionDays = TimeSlotBaseline.ClampMinuteRetentionDays(
            MinuteRetentionComboBox.SelectedItem is int retention ? retention : 90);
        _settings.AnomalyRules.TimeSlotBaselineEnabled = TimeSlotBaselineCheckBox.IsChecked == true;
        _settings.AnomalyRules.CautionThresholdEnabled = SustainedCautionCheckBox.IsChecked == true;
        _settings.AnomalyRules.TimeSlotLookbackDays = TimeSlotBaseline.ClampLookbackDays(
            TimeSlotLookbackComboBox.SelectedItem is int lookback ? lookback : TimeSlotBaseline.DefaultLookbackDays,
            _settings.MinuteRetentionDays);

        _settings.StartWithWindows = StartWithWindowsCheckBox.IsChecked == true;
        _settings.MinimizeToTrayOnStartup = MinimizeToTrayOnStartupCheckBox.IsChecked == true;
        _settings.CloseToTrayEnabled = CloseToTrayEnabledCheckBox.IsChecked == true;

        // WP4:保存主题选择(经 SettingsStore 白名单规范化)
        _settings.Theme = ThemeComboBox.SelectedItem as string ?? "System";

        // WP4:NotifyInStatusBar 已实现,正常读写配置。
        _settings.NotifyInStatusBar = NotifyInStatusBarCheckBox.IsChecked == true;
        _settings.NotifyByTrayBalloon = NotifyByTrayBalloonCheckBox.IsChecked == true;
        _settings.NotifyByWindowsToast = NotifyByWindowsToastCheckBox.IsChecked == true;
        // F-13:冷却秒数已在上方与其他阈值一并校验,此处 cooldown 必然合法。
        _settings.NotificationCooldownSeconds = cooldown;
        if (AppVersionInfo.HasNetworkOrigin)
        {
            _settings.CheckForUpdatesOnStartup = CheckForUpdatesOnStartupCheckBox.IsChecked != false;
        }
        // 字段显示:从有序集合写回 ProcessColumnLayout + 同步旧 ProcessColumns
        SaveColumnLayout();

        DialogResult = true;
    }

    /// <summary>
    /// N-30:恢复默认。二次确认后把 _settings 克隆重置为默认值并刷新所有控件。
    /// 仅修改内存中的 _settings 克隆:用户点"确定"才走 OnOkClick->DialogResult=true->主窗口 SettingsStore.Save 落盘;
    /// 点"取消"则不保存,磁盘配置不变。安全且可撤销。
    /// </summary>
    private void OnRestoreDefaultsClick(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show(
            this,
            "将所有设置恢复为默认值。\n此操作在点击\"确定\"保存后才会写入磁盘,点击\"取消\"可放弃。",
            "恢复默认",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);
        if (result != MessageBoxResult.OK)
        {
            return;
        }

        // P1 复审:从全新的 AppSettings() 完整复制所有默认值到 _settings,
        // 而非手动逐字段复位(手动方式曾遗漏采样周期/读写阈值/连续次数/CSV 大小与归档数/
        // 进程采样周期/CloseToTrayHintShown/归因子配置等,导致"部分默认"混合配置)。
        // 保留 _settings 引用(构造函数与外部持有),仅替换其内容。
        ApplyDefaultsTo(_settings);

        ReloadAllControlsFromSettings();
    }

    /// <summary>
    /// 把一个 AppSettings 的所有字段完整覆盖为默认值(P1 复审:确保恢复默认不遗漏字段)。
    /// 默认值来自 new AppSettings()(属性初始化器)+ CreateDefault 列布局。
    /// 保留入参对象引用,仅替换内容,供 SettingsWindow 复用既有 _settings 引用。
    /// internal 供测试验证完整性(无需实例化 UI 窗口)。
    /// </summary>
    internal static void ApplyDefaultsTo(AppSettings settings)
    {
        var defaults = new AppSettings
        {
            ProcessColumnLayout = ProcessColumnLayout.CreateDefault(legacy: null)
        };
        settings.SampleIntervalSeconds = defaults.SampleIntervalSeconds;
        settings.ReadThresholdBytesPerSec = defaults.ReadThresholdBytesPerSec;
        settings.WriteThresholdBytesPerSec = defaults.WriteThresholdBytesPerSec;
        settings.ThresholdConsecutiveCount = defaults.ThresholdConsecutiveCount;
        settings.CsvExportEnabled = defaults.CsvExportEnabled;
        settings.CsvDirectory = defaults.CsvDirectory;
        settings.CsvFlushInterval = defaults.CsvFlushInterval;
        settings.CsvMaxFileSizeBytes = defaults.CsvMaxFileSizeBytes;
        settings.CsvMaxArchiveCount = defaults.CsvMaxArchiveCount;
        settings.ProcessSampleIntervalSeconds = defaults.ProcessSampleIntervalSeconds;
        settings.ProcessCollectionEnabled = defaults.ProcessCollectionEnabled;
        settings.ProcessColumns = defaults.ProcessColumns;
        settings.ProcessColumnLayout = defaults.ProcessColumnLayout;
        settings.AnomalyRules = defaults.AnomalyRules;
        settings.ActualDiskAttribution = defaults.ActualDiskAttribution;
        settings.Smart = defaults.Smart;
        settings.StartWithWindows = defaults.StartWithWindows;
        settings.MinimizeToTrayOnStartup = defaults.MinimizeToTrayOnStartup;
        settings.CloseToTrayEnabled = defaults.CloseToTrayEnabled;
        settings.CloseToTrayHintShown = defaults.CloseToTrayHintShown;
        // P2:OnboardingCompleted 是"首启引导已完成"的状态标记而非用户偏好,
        // 恢复默认不重置——否则老用户重置设置后会再次被弹首启引导窗口。
        settings.NotifyInStatusBar = defaults.NotifyInStatusBar;
        settings.NotifyByTrayBalloon = defaults.NotifyByTrayBalloon;
        settings.NotifyByWindowsToast = defaults.NotifyByWindowsToast;
        settings.NotificationCooldownSeconds = defaults.NotificationCooldownSeconds;
        settings.Theme = defaults.Theme;
        settings.CheckForUpdatesOnStartup = defaults.CheckForUpdatesOnStartup;
        settings.RankingFocus = defaults.RankingFocus;
        settings.MinuteRetentionDays = defaults.MinuteRetentionDays;
    }

    /// <summary>
    /// WP9.7:把 _settings.AnomalyRules 的阈值字段重新读回到所有阈值 TextBox/CheckBox。
    /// 供"快速预设 -> 应用"后刷新控件显示。复用构造函数的加载逻辑,避免两处漂移。
    /// </summary>
    private void ReloadAnomalyControlsFromSettings()
    {
        AnomalyEnabledCheckBox.IsChecked = _settings.AnomalyRules.Enabled;
        ReloadCautionThresholdControlsFromSettings();
        LoadRoadmapControlsFromSettings();
        BurstWriteGbTextBox.Text = FormatNumber(_settings.AnomalyRules.BurstWriteBytes / BytesPerGigabyte);
        BurstReadGbTextBox.Text = FormatNumber(_settings.AnomalyRules.BurstReadBytes / BytesPerGigabyte);
        BurstWindowMinutesTextBox.Text = _settings.AnomalyRules.BurstWindowMinutes.ToString(CultureInfo.CurrentCulture);
        SustainedHighWriteMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.SustainedHighWriteBytesPerSec / BytesPerMegabyte);
        SustainedHighReadMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.SustainedHighReadBytesPerSec / BytesPerMegabyte);
        LowSustainedWriteMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.LowSustainedWriteBytesPerSec / BytesPerMegabyte);
        LowSustainedReadMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.LowSustainedReadBytesPerSec / BytesPerMegabyte);
        SustainedHighMinutesTextBox.Text = _settings.AnomalyRules.SustainedHighMinutes.ToString(CultureInfo.CurrentCulture);
        LowSustainedMinutesTextBox.Text = _settings.AnomalyRules.LowSustainedMinutes.ToString(CultureInfo.CurrentCulture);
        LowSustainedWriteMinGbTextBox.Text = FormatNumber(_settings.AnomalyRules.LowSustainedWriteMinimumBytes / BytesPerGigabyte);
        LowSustainedReadMinGbTextBox.Text = FormatNumber(_settings.AnomalyRules.LowSustainedReadMinimumBytes / BytesPerGigabyte);
        DefaultApplicationRulesEnabledCheckBox.IsChecked = _settings.AnomalyRules.DefaultApplicationRulesEnabled;
        DefaultApplicationWriteMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.DefaultApplicationWriteBytesPerSecLimit / BytesPerMegabyte);
        DefaultApplicationReadMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.DefaultApplicationReadBytesPerSecLimit / BytesPerMegabyte);
        DefaultApplicationSustainedMinutesTextBox.Text = _settings.AnomalyRules.DefaultApplicationSustainedMinutes.ToString(CultureInfo.CurrentCulture);
        DefaultApplicationLastHourWriteGbTextBox.Text = FormatNumber(_settings.AnomalyRules.DefaultApplicationLastHourWriteBytesLimit / BytesPerGigabyte);
        DefaultApplicationLastHourReadGbTextBox.Text = FormatNumber(_settings.AnomalyRules.DefaultApplicationLastHourReadBytesLimit / BytesPerGigabyte);
    }

    /// <summary>
    /// WP9.7:应用快速预设。读取所选档位,用 ThresholdPresets.Apply 覆盖 _settings.AnomalyRules
    /// 的全局阈值与默认应用规则(保留用户 DiskRules/ApplicationRules/Retention),再刷新控件显示。
    /// 不立即落盘--符合"仅保存时落盘"原则,用户点"确定"才走 OnOkClick -> Save。
    /// </summary>
    private void OnApplyPresetClick(object sender, RoutedEventArgs e)
    {
        var preset = ThresholdPresetComboBox.SelectedIndex switch
        {
            0 => DiskIoStats.Config.ThresholdPreset.Relaxed,
            2 => DiskIoStats.Config.ThresholdPreset.Strict,
            _ => DiskIoStats.Config.ThresholdPreset.Recommended
        };
        _settings.AnomalyRules = DiskIoStats.Config.ThresholdPresets.Apply(preset, _settings.AnomalyRules);
        DiskIoStats.Config.ThresholdPresets.ApplyCaution(preset, _settings);
        ReloadAnomalyControlsFromSettings();
    }

    /// <summary>
    /// 把 _settings 当前值重新读回到所有 UI 控件(供恢复默认后刷新)。
    /// 复用构造函数的字段加载逻辑,避免两处漂移。
    /// </summary>
    private void ReloadAllControlsFromSettings()
    {
        ProcessCollectionCheckBox.IsChecked = _settings.ProcessCollectionEnabled;
        ActualDiskAttributionCheckBox.IsChecked = _settings.ActualDiskAttribution.Enabled;
        SmartEnabledCheckBox.IsChecked = _settings.Smart.Enabled;
        SmartWearThresholdTextBox.Text = _settings.Smart.WearThresholdPercent.ToString(CultureInfo.CurrentCulture);
        SmartWearCriticalTextBox.Text = _settings.Smart.WearCriticalPercent.ToString(CultureInfo.CurrentCulture);
        CsvEnabledCheckBox.IsChecked = _settings.CsvExportEnabled;
        CsvFlushIntervalTextBox.Text = Math.Max(1, _settings.CsvFlushInterval).ToString(CultureInfo.CurrentCulture);
        CsvDirectoryTextBox.Text = _settings.CsvDirectory ?? string.Empty;
        AnomalyEnabledCheckBox.IsChecked = _settings.AnomalyRules.Enabled;
        AnomalyRetentionComboBox.SelectedItem = string.Equals(_settings.AnomalyRules.RetentionMode, "Count", StringComparison.OrdinalIgnoreCase)
            ? RetentionCountText
            : RetentionDaysText;
        StartWithWindowsCheckBox.IsChecked = _settings.StartWithWindows;
        MinimizeToTrayOnStartupCheckBox.IsChecked = _settings.MinimizeToTrayOnStartup;
        CloseToTrayEnabledCheckBox.IsChecked = _settings.CloseToTrayEnabled;
        ThemeComboBox.SelectedItem = SettingsStore.NormalizeTheme(_settings.Theme);
        NotifyInStatusBarCheckBox.IsChecked = _settings.NotifyInStatusBar;
        NotifyByTrayBalloonCheckBox.IsChecked = _settings.NotifyByTrayBalloon;
        NotifyByWindowsToastCheckBox.IsChecked = _settings.NotifyByWindowsToast;
        NotificationCooldownTextBox.Text = Math.Max(0, _settings.NotificationCooldownSeconds).ToString(CultureInfo.CurrentCulture);
        CheckForUpdatesOnStartupCheckBox.IsChecked = _settings.CheckForUpdatesOnStartup;

        ReloadCautionThresholdControlsFromSettings();
        LoadRoadmapControlsFromSettings();
        BurstWriteGbTextBox.Text = FormatNumber(_settings.AnomalyRules.BurstWriteBytes / BytesPerGigabyte);
        BurstReadGbTextBox.Text = FormatNumber(_settings.AnomalyRules.BurstReadBytes / BytesPerGigabyte);
        BurstWindowMinutesTextBox.Text = _settings.AnomalyRules.BurstWindowMinutes.ToString(CultureInfo.CurrentCulture);
        SustainedHighWriteMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.SustainedHighWriteBytesPerSec / BytesPerMegabyte);
        SustainedHighReadMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.SustainedHighReadBytesPerSec / BytesPerMegabyte);
        LowSustainedWriteMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.LowSustainedWriteBytesPerSec / BytesPerMegabyte);
        LowSustainedReadMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.LowSustainedReadBytesPerSec / BytesPerMegabyte);
        SustainedHighMinutesTextBox.Text = _settings.AnomalyRules.SustainedHighMinutes.ToString(CultureInfo.CurrentCulture);
        LowSustainedMinutesTextBox.Text = _settings.AnomalyRules.LowSustainedMinutes.ToString(CultureInfo.CurrentCulture);
        LowSustainedWriteMinGbTextBox.Text = FormatNumber(_settings.AnomalyRules.LowSustainedWriteMinimumBytes / BytesPerGigabyte);
        LowSustainedReadMinGbTextBox.Text = FormatNumber(_settings.AnomalyRules.LowSustainedReadMinimumBytes / BytesPerGigabyte);
        DefaultApplicationRulesEnabledCheckBox.IsChecked = _settings.AnomalyRules.DefaultApplicationRulesEnabled;
        DefaultApplicationWriteMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.DefaultApplicationWriteBytesPerSecLimit / BytesPerMegabyte);
        DefaultApplicationReadMbpsTextBox.Text = FormatNumber(_settings.AnomalyRules.DefaultApplicationReadBytesPerSecLimit / BytesPerMegabyte);
        DefaultApplicationSustainedMinutesTextBox.Text = _settings.AnomalyRules.DefaultApplicationSustainedMinutes.ToString(CultureInfo.CurrentCulture);
        DefaultApplicationLastHourWriteGbTextBox.Text = FormatNumber(_settings.AnomalyRules.DefaultApplicationLastHourWriteBytesLimit / BytesPerGigabyte);
        DefaultApplicationLastHourReadGbTextBox.Text = FormatNumber(_settings.AnomalyRules.DefaultApplicationLastHourReadBytesLimit / BytesPerGigabyte);

        RefreshApplicationRulesList();
        LoadSelectedDiskRule();
        BuildColumnConfigs();
        DiskRuleStatusTextBlock.Text = "已恢复默认，点击确定保存生效";
        ApplicationRuleStatusTextBlock.Text = "已恢复默认，点击确定保存生效";
    }

    private void OnDiskRuleDiskChanged(object sender, SelectionChangedEventArgs e)
    {
        LoadSelectedDiskRule();
    }

    private void OnSaveDiskRuleClick(object sender, RoutedEventArgs e)
    {
        var diskId = DiskRuleDiskComboBox.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(diskId))
        {
            return;
        }

        if (!TryReadPositiveDouble(DiskRuleWriteMbpsTextBox.Text, "磁盘写入速度上限", out var writeMbps)
            || !TryReadPositiveDouble(DiskRuleReadMbpsTextBox.Text, "磁盘读取速度上限", out var readMbps)
            || !TryReadPositiveInt(DiskRuleMinutesTextBox.Text, "磁盘持续时间", out var minutes))
        {
            return;
        }

        _settings.AnomalyRules.DiskRules.RemoveAll(rule =>
            string.Equals(rule.DiskId, diskId, StringComparison.OrdinalIgnoreCase));
        _settings.AnomalyRules.DiskRules.Add(new DiskAnomalyRuleSettings
        {
            Enabled = DiskRuleEnabledCheckBox.IsChecked == true,
            DiskId = diskId,
            SustainedHighWriteBytesPerSec = ToBytes(writeMbps, BytesPerMegabyte),
            SustainedHighReadBytesPerSec = ToBytes(readMbps, BytesPerMegabyte),
            SustainedHighMinutes = minutes
        });

        DiskRuleStatusTextBlock.Text = "已保存，点击确定后生效";
    }

    private void OnDeleteDiskRuleClick(object sender, RoutedEventArgs e)
    {
        var diskId = DiskRuleDiskComboBox.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(diskId))
        {
            return;
        }

        _settings.AnomalyRules.DiskRules.RemoveAll(rule =>
            string.Equals(rule.DiskId, diskId, StringComparison.OrdinalIgnoreCase));
        LoadSelectedDiskRule();
        DiskRuleStatusTextBlock.Text = "已删除，点击确定后生效";
    }

    private void LoadSelectedDiskRule()
    {
        var diskId = DiskRuleDiskComboBox.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(diskId))
        {
            return;
        }

        var rule = _settings.AnomalyRules.DiskRules.FirstOrDefault(existing =>
            string.Equals(existing.DiskId, diskId, StringComparison.OrdinalIgnoreCase));

        DiskRuleEnabledCheckBox.IsChecked = rule?.Enabled ?? true;
        DiskRuleWriteMbpsTextBox.Text = FormatNumber((rule?.SustainedHighWriteBytesPerSec ?? _settings.AnomalyRules.SustainedHighWriteBytesPerSec) / BytesPerMegabyte);
        DiskRuleReadMbpsTextBox.Text = FormatNumber((rule?.SustainedHighReadBytesPerSec ?? _settings.AnomalyRules.SustainedHighReadBytesPerSec) / BytesPerMegabyte);
        DiskRuleMinutesTextBox.Text = (rule?.SustainedHighMinutes ?? _settings.AnomalyRules.SustainedHighMinutes).ToString(CultureInfo.CurrentCulture);
        DiskRuleStatusTextBlock.Text = rule is null ? "未设置专属规则" : "已设置专属规则";
    }

    private void OnApplicationRuleSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateApplicationRuleButtons();
    }

    private void OnEditApplicationRuleClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedApplicationRule();
        if (selected is null)
        {
            return;
        }

        var window = new ApplicationRuleWindow(selected.Rule.Clone())
        {
            Owner = this
        };
        if (window.ShowDialog() != true || window.Rule is null)
        {
            return;
        }

        _settings.AnomalyRules.ApplicationRules[selected.Index] = window.Rule.Clone();
        RefreshApplicationRulesList(selected.Index);
        ApplicationRuleStatusTextBlock.Text = "已编辑，点击确定后生效";
    }

    private void OnToggleApplicationRuleClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedApplicationRule();
        if (selected is null)
        {
            return;
        }

        selected.Rule.Enabled = !selected.Rule.Enabled;
        RefreshApplicationRulesList(selected.Index);
        ApplicationRuleStatusTextBlock.Text = selected.Rule.Enabled
            ? "已启用，点击确定后生效"
            : "已停用，点击确定后生效";
    }

    private void OnDeleteApplicationRuleClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedApplicationRule();
        if (selected is null)
        {
            return;
        }

        var result = MessageBox.Show(
            this,
            $"删除应用规则“{selected.Rule.ProcessName}”？",
            "应用专属规则",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning);
        if (result != MessageBoxResult.OK)
        {
            return;
        }

        _settings.AnomalyRules.ApplicationRules.RemoveAt(selected.Index);
        RefreshApplicationRulesList(Math.Min(selected.Index, _settings.AnomalyRules.ApplicationRules.Count - 1));
        ApplicationRuleStatusTextBlock.Text = "已删除，点击确定后生效";
    }

    private ApplicationRuleListItem? GetSelectedApplicationRule()
    {
        return ApplicationRulesListView.SelectedItem as ApplicationRuleListItem;
    }

    private void RefreshApplicationRulesList(int selectedIndex = -1)
    {
        var rules = _settings.AnomalyRules.ApplicationRules;
        _applicationRuleItems = rules
            .Select((rule, index) => new ApplicationRuleListItem(index, rule))
            .ToList();

        ApplicationRulesListView.ItemsSource = null;
        ApplicationRulesListView.ItemsSource = _applicationRuleItems;

        if (selectedIndex >= 0 && selectedIndex < _applicationRuleItems.Count)
        {
            ApplicationRulesListView.SelectedIndex = selectedIndex;
        }

        ApplicationRuleStatusTextBlock.Text = _applicationRuleItems.Count == 0
            ? "暂无应用规则"
            : $"{_applicationRuleItems.Count} 条应用规则";
        UpdateApplicationRuleButtons();
    }

    private void UpdateApplicationRuleButtons()
    {
        var hasSelection = ApplicationRulesListView.SelectedItem is ApplicationRuleListItem;
        ToggleApplicationRuleButton.IsEnabled = hasSelection;
        EditApplicationRuleButton.IsEnabled = hasSelection;
        DeleteApplicationRuleButton.IsEnabled = hasSelection;
    }

    /// <summary>P2:聚合校验版本——解析失败时把错误加入列表并返回 null,不弹窗(供 OnOkClick 一次汇总提示)。</summary>
    private static int? ReadPositiveInt(string text, string label, List<string> errors)
    {
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var value) && value > 0)
        {
            return value;
        }
        errors.Add($"{label}必须是大于 0 的整数。");
        return null;
    }

    /// <summary>P2:聚合校验版本——解析失败时把错误加入列表并返回 null,不弹窗(供 OnOkClick 一次汇总提示)。</summary>
    private static double? ReadPositiveDouble(string text, string label, List<string> errors)
    {
        if ((double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value)
                || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            && value > 0)
        {
            return value;
        }
        errors.Add($"{label}必须是大于 0 的数字。");
        return null;
    }

    private bool TryReadPositiveInt(string text, string label, out int value)
    {
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out value) && value > 0)
        {
            return true;
        }

        MessageBox.Show(this, $"{label}必须是大于 0 的整数。", "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private bool TryReadPositiveDouble(string text, string label, out double value)
    {
        if ((double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
                || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            && value > 0)
        {
            return true;
        }

        MessageBox.Show(this, $"{label}必须是大于 0 的数字。", "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    /// <summary>
    /// 校验磨损%阈值输入(按当前区域性解析整数,范围 0-100,且高危阈值必须大于告警阈值)。
    /// 返回 null 表示合法并通过 out 返回解析值;否则返回用户可读的错误信息(由调用方提示)。
    /// 静态纯方法,与 UI 解耦,便于单元测试(校验失败时不得静默交给 NormalizeSmart 改写)。
    /// </summary>
    internal static string? ValidateSmartWearThresholds(string thresholdText, string criticalText, out int threshold, out int critical)
    {
        threshold = 0;
        critical = 0;
        if (!int.TryParse(thresholdText, NumberStyles.Integer, CultureInfo.CurrentCulture, out threshold)
            || threshold is < 0 or > 100)
        {
            return "磨损%告警阈值必须是 0-100 的整数。";
        }
        if (!int.TryParse(criticalText, NumberStyles.Integer, CultureInfo.CurrentCulture, out critical)
            || critical is < 0 or > 100)
        {
            return "磨损%高危阈值必须是 0-100 的整数。";
        }
        if (critical <= threshold)
        {
            return "磨损%高危阈值必须大于告警阈值。";
        }
        return null;
    }

    /// <summary>校验失败后把两个阈值输入恢复为配置原值(不覆盖用户其他未保存修改)。</summary>
    private void ReloadSmartThresholdControlsFromSettings()
    {
        SmartWearThresholdTextBox.Text = _settings.Smart.WearThresholdPercent.ToString(CultureInfo.CurrentCulture);
        SmartWearCriticalTextBox.Text = _settings.Smart.WearCriticalPercent.ToString(CultureInfo.CurrentCulture);
    }

    private static long ToBytes(double value, double unit)
    {
        var bytes = value * unit;
        return bytes >= long.MaxValue ? long.MaxValue : (long)Math.Round(bytes);
    }

    private static string FormatNumber(double value)
    {
        return value.ToString("0.##", CultureInfo.CurrentCulture);
    }

    private void InitializeAboutCard()
    {
        AboutVersionText.Text = $"版本 {AppVersionInfo.InformationalVersion}";
        AboutBuildText.Text = $"内部编号 {AppVersionInfo.Build}";
        CheckForUpdatesOnStartupCheckBox.IsChecked = _settings.CheckForUpdatesOnStartup;
        var hasOrigin = AppVersionInfo.HasNetworkOrigin;
        AboutNetworkPanel.Visibility = hasOrigin ? Visibility.Visible : Visibility.Collapsed;
        AboutLocalActionsPanel.Visibility = hasOrigin ? Visibility.Collapsed : Visibility.Visible;
        AboutNoOriginText.Visibility = hasOrigin ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnOpenDataDirectoryClick(object sender, RoutedEventArgs e)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DiskIoStats");
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "SettingsWindow.OnOpenDataDirectoryClick");
        }

        if (!SupportUrlOpener.TryOpenFolder(dir))
        {
            AboutStatusText.Text = "无法打开数据目录";
        }
    }

    private async void OnCheckForUpdatesClick(object sender, RoutedEventArgs e)
    {
        if (_checkingUpdates)
        {
            AboutStatusText.Text = "正在检查中";
            return;
        }

        if (_updateCoordinator is null)
        {
            AboutStatusText.Text = "此构建未配置发布服务器。";
            return;
        }

        _checkingUpdates = true;
        CheckForUpdatesButton.IsEnabled = false;
        AboutStatusText.Text = "检查中";
        try
        {
            var outcome = await _updateCoordinator.CheckAsync(
                automatic: false,
                startupCheckEnabled: _settings.CheckForUpdatesOnStartup,
                localBuild: AppVersionInfo.Build,
                cancellationToken: _updateCancellation).ConfigureAwait(true);
            AboutStatusText.Text = FeedbackComposer.FormatManualCheckStatus(outcome, AppVersionInfo.Build);
        }
        catch (OperationCanceledException)
        {
            // 窗口随主程序退出
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "SettingsWindow.OnCheckForUpdatesClick");
            AboutStatusText.Text = "暂时无法检查更新";
        }
        finally
        {
            _checkingUpdates = false;
            CheckForUpdatesButton.IsEnabled = true;
        }
    }

    private void OnFeedbackClick(object sender, RoutedEventArgs e)
    {
        var window = new FeedbackWindow(_settings.Clone(), cancellation: _updateCancellation)
        {
            Owner = this
        };
        if (window.ShowDialog() == true)
        {
            AboutStatusText.Text = "已发送，感谢反馈";
        }
    }

    private void OnVisitWebsiteClick(object sender, RoutedEventArgs e)
    {
        if (!SupportEndpoints.IsHttpsOrigin(SupportEndpoints.Origin)
            || !SupportUrlOpener.TryOpen(SupportEndpoints.Origin))
        {
            AboutStatusText.Text = "无法打开网站";
        }
    }

    private void LoadRoadmapControlsFromSettings()
    {
        MinuteRetentionComboBox.ItemsSource = MinuteRetentionChoices;
        var retention = TimeSlotBaseline.ClampMinuteRetentionDays(_settings.MinuteRetentionDays);
        MinuteRetentionComboBox.SelectedItem = MinuteRetentionChoices.Contains(retention) ? retention : 90;

        TimeSlotLookbackComboBox.ItemsSource = TimeSlotLookbackChoices;
        var lookback = TimeSlotBaseline.ClampLookbackDays(
            _settings.AnomalyRules.TimeSlotLookbackDays,
            _settings.MinuteRetentionDays);
        TimeSlotLookbackComboBox.SelectedItem = TimeSlotLookbackChoices.Contains(lookback) ? lookback : 14;

        TimeSlotBaselineCheckBox.IsChecked = _settings.AnomalyRules.TimeSlotBaselineEnabled;
        SustainedCautionCheckBox.IsChecked = _settings.AnomalyRules.CautionThresholdEnabled;
    }

    private void ReloadCautionThresholdControlsFromSettings()
    {
        CautionWriteMbpsTextBox.Text = FormatNumber(_settings.WriteThresholdBytesPerSec / BytesPerMegabyte);
        CautionReadMbpsTextBox.Text = FormatNumber(_settings.ReadThresholdBytesPerSec / BytesPerMegabyte);
        CautionConsecutiveCountTextBox.Text = Math.Max(1, _settings.ThresholdConsecutiveCount)
            .ToString(CultureInfo.CurrentCulture);
    }

    private sealed class ApplicationRuleListItem
    {
        public ApplicationRuleListItem(int index, ApplicationAnomalyRuleSettings rule)
        {
            Index = index;
            Rule = rule;
        }

        public int Index { get; }

        public ApplicationAnomalyRuleSettings Rule { get; }

        public string EnabledText => Rule.Enabled ? "启用" : "停用";

        public string ProcessName => string.IsNullOrWhiteSpace(Rule.ProcessName) ? "N/A" : Rule.ProcessName;

        public string WriteLimitText => FormatNumber(Rule.WriteBytesPerSecLimit / BytesPerMegabyte);

        public string ReadLimitText => FormatNumber(Rule.ReadBytesPerSecLimit / BytesPerMegabyte);

        public string SustainedMinutesText => Math.Max(1, Rule.SustainedMinutes).ToString(CultureInfo.CurrentCulture);

        public string LastHourWriteText => FormatNumber(Rule.LastHourWriteBytesLimit / BytesPerGigabyte);

        public string LastHourReadText => FormatNumber(Rule.LastHourReadBytesLimit / BytesPerGigabyte);

        public string ExecutablePathText => string.IsNullOrWhiteSpace(Rule.ExecutablePath) ? "N/A" : Rule.ExecutablePath;
    }

    // ===== P2-11c:抑制规则管理 =====

    /// <summary>
    /// 刷新抑制规则列表。撤销后从 _onRemoveSuppressionRule 回调重新获取快照。
    /// </summary>
    private void RefreshSuppressionRulesList(IReadOnlyList<SuppressionRule>? rules)
    {
        _suppressionRuleItems = (rules ?? Enumerable.Empty<SuppressionRule>())
            .Select(r => new SuppressionRuleListItem(r))
            .ToList();
        SuppressionRulesListView.ItemsSource = null;
        SuppressionRulesListView.ItemsSource = _suppressionRuleItems;
    }

    /// <summary>撤销抑制规则:即时删除(内存+DB),不走 OK 提交。DB 删除失败时保留列表项并提示。</summary>
    private void OnRemoveSuppressionRuleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string ruleId }) return;
        if (string.IsNullOrEmpty(ruleId)) return;

        var success = _onRemoveSuppressionRule?.Invoke(ruleId) ?? true;
        if (success)
        {
            // 从本地列表移除并刷新 UI
            _suppressionRuleItems.RemoveAll(item => item.Id == ruleId);
            SuppressionRulesListView.ItemsSource = null;
            SuppressionRulesListView.ItemsSource = _suppressionRuleItems;
        }
        else
        {
            // DB 删除失败:保留列表项,提示用户
            MessageBox.Show(this, "撤销失败,数据库删除异常,请查看错误日志后重试。", "撤销失败",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>抑制规则列表显示 DTO。</summary>
    private sealed class SuppressionRuleListItem
    {
        private readonly SuppressionRule _rule;

        public SuppressionRuleListItem(SuppressionRule rule) { _rule = rule; }

        public string Id => _rule.Id;

        public string TargetTypeText => _rule.TargetType switch
        {
            "Disk" => "磁盘",
            "Application" => "应用",
            _ => _rule.TargetType
        };

        public string TargetValueText => string.IsNullOrWhiteSpace(_rule.TargetValue) ? "N/A" : _rule.TargetValue;

        public string DirectionText => _rule.Direction switch
        {
            AnomalyDirection.Write => "写入",
            AnomalyDirection.Read => "读取",
            _ => "全部"
        };

        public string ExpiresAtText => _rule.ExpiresAt is null
            ? "永久"
            : _rule.ExpiresAt.Value.ToString("MM-dd HH:mm");
    }
}
