using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using DiskIoStats.Anomaly;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;
using DiskIoStats.Services;
using DiskIoStats.Stats;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace DiskIoStats.ViewModels;

/// <summary>
/// 进程排行榜单行展示数据。ProcessName 为 N/A 时仍正常显示,不报错(spec 权限不足降级)。
/// </summary>
public partial class ProcessItemViewModel : ObservableObject
{
    private const int MaxHistoryPoints = 180;
    public static readonly TimeSpan SpeedHistoryWindow = TimeSpan.FromSeconds(60);

    /// <summary>最近 60 秒速度采样;按真实采样时间裁窗,并为缺样/暂停插入断点。</summary>
    private readonly List<SpeedSample> _speedHistory = new();

    private readonly record struct SpeedSample(DateTime Timestamp, long Read, long Write, bool BreakBefore = false);

    private int _sampleIntervalSeconds = 5;
    private bool _speedBreakPending;

    /// <summary>
    /// 一轮采样允许的抖动余量:慢采样档(30/60 秒)以采样周期为基准,
    /// 否则正常的 30 秒间隔会被固定 10 秒阈值误判成缺样。
    /// </summary>
    private TimeSpan CurrentGapThreshold
        => TimeSpan.FromSeconds(Math.Max(10, _sampleIntervalSeconds * 1.5 + 3));

    /// <summary>同步应用采样周期(5/10/30/60 秒),用于区分真实缺样与正常慢采样。</summary>
    internal void SetSampleIntervalSeconds(int seconds)
    {
        if (seconds <= 0 || seconds == _sampleIntervalSeconds) return;
        _sampleIntervalSeconds = seconds;
        if (_speedHistory.Count > 0) UpdateSpeedPoints();
    }

    /// <summary>标记暂停/恢复等明确中断:下一样本前插入断点,短暂停也不画成连续曲线。</summary>
    internal void MarkSpeedBreak() => _speedBreakPending = true;
    public event EventHandler? ConfigureApplicationRuleRequested;

    /// <summary>查看应用读写详情:选中该行以聚焦右侧详情面板。</summary>
    public event EventHandler? ViewDetailsRequested;

    /// <summary>本次忽略此应用:会话内抑制该应用的异常疑似参与。</summary>
    public event EventHandler? IgnoreThisSessionRequested;

    /// <summary>本次运行隐藏此应用:从排行列表移除,会话级(P2-5)。</summary>
    public event EventHandler? HideApplicationRequested;

    /// <summary>查看该应用在实时异常事件页中的记录。</summary>
    public event EventHandler? ViewAnomalyEventsRequested;

    public string ProcessName { get; }

    public int Pid { get; private set; }

    /// <summary>
    /// PID 文本:0 表示未匹配到进程(已退出或权限不足),UI 显示 "N/A"。
    /// </summary>
    public string PidText { get; private set; }

    public string? ExecutablePath { get; private set; }

    public string ExecutablePathText { get; private set; }

    /// <summary>省略中间路径的短显示(如 "C:\...\Trae CN.exe"),路径过长时使用,ToolTip 显示完整路径。</summary>
    public string ShortExecutablePathText { get; private set; }

    public string AppDriveText { get; private set; }

    public int InstanceCount { get; private set; }

    public string InstanceCountText { get; private set; }

    public int ExecutablePathCount { get; private set; }

    public string LocationCompletenessText { get; private set; }

    public string LocationSummaryText { get; private set; }

    public DateTime SampleTimestamp { get; private set; }

    /// <summary>
    /// 进程启动时间(部分系统进程无法获取,为 null)。来自主实例的 Process.StartTime。
    /// </summary>
    public DateTime? StartTime { get; private set; }

    /// <summary>
    /// 运行时长文本(如 "2h 15m")。基于 StartTime 与构造时刻计算。
    /// 排行榜刷新时随主实例元数据原位更新，无需替换 VM。
    /// StartTime 为 null 时显示 "N/A"。
    /// </summary>
    public string RunningDurationText { get; private set; }

    /// <summary>进程 exe 图标(16x16)。提取失败返回 null,UI 降级不显示。</summary>
    public ImageSource? Icon => AppIconCache.GetIcon(ExecutablePath);

    public long ReadBytesPerSec { get; private set; }

    public long WriteBytesPerSec { get; private set; }

    public long TotalBytesPerSec => ReadBytesPerSec + WriteBytesPerSec;

    public long FocusReadBytes { get; private set; }
    public long FocusWriteBytes { get; private set; }
    public long FocusTotalBytes { get; private set; }

    private string _focusReadText = "0 B/s";
    public string FocusReadText { get => _focusReadText; private set => SetProperty(ref _focusReadText, value); }
    private string _focusWriteText = "0 B/s";
    public string FocusWriteText { get => _focusWriteText; private set => SetProperty(ref _focusWriteText, value); }
    private string _focusTotalText = "0 B/s";
    public string FocusTotalText { get => _focusTotalText; private set => SetProperty(ref _focusTotalText, value); }

    private bool _hasRuleHit;
    public bool HasRuleHit { get => _hasRuleHit; private set => SetProperty(ref _hasRuleHit, value); }
    private string _ruleHitHint = string.Empty;
    public string RuleHitHint { get => _ruleHitHint; private set => SetProperty(ref _ruleHitHint, value); }

    public PointCollection SparklinePoints { get; private set; } = new();
    private bool _sparklineEnabled;

    public long SinceStartReadBytes { get; private set; }

    public long SinceStartWriteBytes { get; private set; }

    public long LastHourReadBytes { get; private set; }

    public long LastHourWriteBytes { get; private set; }

    public long TodayReadBytes { get; private set; }

    public long TodayWriteBytes { get; private set; }

    public bool CanOpenLocation => !string.IsNullOrWhiteSpace(ExecutablePath)
        && (File.Exists(ExecutablePath) || Directory.Exists(ExecutablePath));

    [ObservableProperty]
    private string _readSpeedText = "0 B/s";

    [ObservableProperty]
    private string _writeSpeedText = "0 B/s";

    [ObservableProperty]
    private string _totalSpeedText = "0 B/s";

    [ObservableProperty]
    private string _sinceStartReadText = "0 B";

    [ObservableProperty]
    private string _sinceStartWriteText = "0 B";

    [ObservableProperty]
    private string _lastHourReadText = "0 B";

    [ObservableProperty]
    private string _lastHourWriteText = "0 B";

    [ObservableProperty]
    private string _todayReadText = "0 B";

    [ObservableProperty]
    private string _todayWriteText = "0 B";

    /// <summary>
    /// 是否被选中(双向绑定 ListViewItem.IsSelected)。将选中状态保存在数据层,
    /// 避免虚拟化容器回收或集合 Move 时选中样式丢失(参考 s-iguchi09 WPF 虚拟化选中方案)。
    /// </summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>应用是否已退出(保留期内灰显)。仍在采样中时为 false。</summary>
    [ObservableProperty]
    private bool _isExited;

    /// <summary>
    /// 实际写入盘(高级精准定位):本采样窗口内该进程写入量最大的目标盘符(如 "D:")。
    /// 未启用高级模式/无数据/低置信度时为 "—"。与 AppDriveText(程序盘)并列对比,
    /// 直观回答"这个程序实际在写哪个盘"。由 ProcessListViewModel.UpdateActualDrives 推送。
    /// </summary>
    [ObservableProperty]
    private string _actualWriteDriveText = "—";

    /// <summary>
    /// 实际读取盘(高级精准定位):本采样窗口内该进程读取量最大的目标盘符(如 "C:")。
    /// 未启用高级模式/无数据/低置信度时为 "—"。与 ActualWriteDriveText 并列,
    /// 直观回答"这个程序实际在读哪个盘"。由 ProcessListViewModel.UpdateActualDrives 推送。
    /// </summary>
    [ObservableProperty]
    private string _actualReadDriveText = "—";

    /// <summary>
    /// 应用是否活跃(当前总速度 > 0)。用于应用名列副行的状态圆点与文字。
    /// 每次 Update 采样刷新时设置。
    /// </summary>
    [ObservableProperty]
    private bool _isActive;

    /// <summary>
    /// 应用名副行文案:活跃/空闲 + 实例数。IsActive 变化时通过 partial 钩子触发通知。
    /// InstanceCount <= 0 时只显示状态文字。
    /// </summary>
    public string ActivityStatusText
    {
        get
        {
            var status = IsActive ? L.Get("Process.Activity.Active") : L.Get("Process.Activity.Idle");
            return InstanceCount > 0
                ? L.Plural(
                    "Process.Activity.WithInstances",
                    "Process.Activity.WithInstancesPlural",
                    InstanceCount,
                    status,
                    InstanceCount)
                : status;
        }
    }

    partial void OnIsActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(ActivityStatusText));
        OnPropertyChanged(nameof(ActivityGroupName));
    }

    /// <summary>分组名称:"活跃应用"或"空闲应用",用于 CollectionViewSource 分组(P2-2)。</summary>
    public string ActivityGroupName => IsActive ? L.Get("Process.Activity.GroupActive") : L.Get("Process.Activity.GroupIdle");

    /// <summary>详情图原始读速度序列(B/s);NaN 表示暂停/缺样断点。</summary>
    public IReadOnlyList<double> ReadSpeedSeries { get; private set; } = Array.Empty<double>();

    /// <summary>详情图原始写速度序列(B/s);NaN 表示暂停/缺样断点。</summary>
    public IReadOnlyList<double> WriteSpeedSeries { get; private set; } = Array.Empty<double>();

    /// <summary>详情图时间戳序列,与读写序列等长。</summary>
    public IReadOnlyList<DateTime> SpeedTimestamps { get; private set; } = Array.Empty<DateTime>();

    /// <summary>进程实例明细列表(各 PID 的速度与运行时长),P1-4。空表示单实例或路径未知。</summary>
    public ObservableCollection<ProcessInstanceInfo> Instances { get; } = new();

    public ProcessItemViewModel(string processName, int pid,
        string readSpeedText, string writeSpeedText, string totalSpeedText)
        : this(
            processName,
            pid,
            pid > 0 ? pid.ToString() : "N/A",
            readSpeedText,
            writeSpeedText,
            totalSpeedText,
            "0 B",
            "0 B",
            "0 B",
            "0 B",
            "0 B",
            "0 B",
            null,
            "N/A",
            "N/A",
            0,
            "N/A",
            0,
            L.Get("Process.Path.Unknown"),
            L.Get("Process.Path.Unknown"),
            default,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            null)
    {
    }

    public ProcessItemViewModel(string processName, int pid, string pidText,
        string readSpeedText, string writeSpeedText, string totalSpeedText,
        string sinceStartReadText, string sinceStartWriteText,
        string lastHourReadText, string lastHourWriteText,
        string todayReadText, string todayWriteText,
        string? executablePath, string executablePathText, string appDriveText,
        int instanceCount, string instanceCountText,
        int executablePathCount, string locationCompletenessText, string locationSummaryText,
        DateTime sampleTimestamp,
        long readBytesPerSec, long writeBytesPerSec,
        long sinceStartReadBytes, long sinceStartWriteBytes,
        long lastHourReadBytes, long lastHourWriteBytes,
        long todayReadBytes, long todayWriteBytes,
        DateTime? startTime = null)
    {
        // 空进程名兜底为 N/A(权限不足或已退出)
        ProcessName = string.IsNullOrEmpty(processName) ? "N/A" : processName;
        Pid = pid;
        PidText = string.IsNullOrWhiteSpace(pidText) ? "N/A" : pidText;
        ExecutablePath = executablePath;
        ExecutablePathText = string.IsNullOrWhiteSpace(executablePathText) ? "N/A" : executablePathText;
        ShortExecutablePathText = BuildShortPath(executablePath);
        AppDriveText = string.IsNullOrWhiteSpace(appDriveText) ? "N/A" : appDriveText;
        InstanceCount = Math.Max(0, instanceCount);
        InstanceCountText = string.IsNullOrWhiteSpace(instanceCountText) ? "N/A" : instanceCountText;
        ExecutablePathCount = Math.Max(0, executablePathCount);
        LocationCompletenessText = string.IsNullOrWhiteSpace(locationCompletenessText) ? L.Get("Process.Path.Unknown") : locationCompletenessText;
        LocationSummaryText = string.IsNullOrWhiteSpace(locationSummaryText) ? L.Get("Process.Path.Unknown") : locationSummaryText;
        SampleTimestamp = sampleTimestamp;
        StartTime = startTime;
        RunningDurationText = FormatRunningDuration(startTime);
        ReadBytesPerSec = readBytesPerSec;
        WriteBytesPerSec = writeBytesPerSec;
        SinceStartReadBytes = sinceStartReadBytes;
        SinceStartWriteBytes = sinceStartWriteBytes;
        LastHourReadBytes = lastHourReadBytes;
        LastHourWriteBytes = lastHourWriteBytes;
        TodayReadBytes = todayReadBytes;
        TodayWriteBytes = todayWriteBytes;
        _readSpeedText = readSpeedText;
        _writeSpeedText = writeSpeedText;
        _totalSpeedText = totalSpeedText;
        _sinceStartReadText = sinceStartReadText;
        _sinceStartWriteText = sinceStartWriteText;
        _lastHourReadText = lastHourReadText;
        _lastHourWriteText = lastHourWriteText;
        _todayReadText = todayReadText;
        _todayWriteText = todayWriteText;
        // 首个速度采样点(后续由 Update 追加),为趋势图提供初始数据
        AddSpeedPoint(readBytesPerSec, writeBytesPerSec, sampleTimestamp);
    }

    [RelayCommand]
    private void OpenLocation()
    {
        if (string.IsNullOrWhiteSpace(ExecutablePath))
        {
            return;
        }

        var path = ExecutablePath;
        var target = File.Exists(path) ? path : Directory.Exists(path) ? path : null;
        if (target is null)
        {
            return;
        }

        var arguments = File.Exists(target)
            ? $"/select,\"{target}\""
            : $"\"{target}\"";

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = arguments,
                UseShellExecute = true
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
            or InvalidOperationException
            or NotSupportedException)
        {
            // M-Low:资源管理器启动失败不得以异常弹框打断主界面。
            ErrorLogger.Log(ex, "ProcessItemViewModel.OpenLocation");
        }
    }

    [RelayCommand]
    private void ConfigureApplicationRule()
    {
        ConfigureApplicationRuleRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>查看应用读写详情:通知 View 选中当前行,聚焦右侧详情面板。</summary>
    [RelayCommand]
    private void ViewDetails()
    {
        ViewDetailsRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>本次忽略此应用:通知 ViewModel 链将会话内排除该应用。</summary>
    [RelayCommand]
    private void IgnoreThisSession()
    {
        IgnoreThisSessionRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>本次运行隐藏此应用:通知 ViewModel 从排行列表移除(P2-5)。</summary>
    [RelayCommand]
    private void HideApplication()
    {
        HideApplicationRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ViewAnomalyEvents()
    {
        ViewAnomalyEventsRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void CopyExecutablePath()
    {
        if (!string.IsNullOrWhiteSpace(ExecutablePath))
        {
            try
            {
                Clipboard.SetText(ExecutablePath);
            }
            catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
            {
                // M-Low:剪贴板被占用(COMException,派生自 ExternalException)或线程状态异常不得弹框中断界面。
                ErrorLogger.Log(ex, "ProcessItemViewModel.CopyExecutablePath");
            }
        }
    }

    public AnomalySuspect ToAnomalySuspect()
    {
        return new AnomalySuspect(
            ProcessName,
            PidText,
            ExecutablePath,
            ReadSpeedText,
            WriteSpeedText,
            ReadBytesPerSec,
            WriteBytesPerSec,
            LastHourReadBytes,
            LastHourWriteBytes,
            SinceStartReadBytes,
            SinceStartWriteBytes,
            SampleTimestamp)
        {
            Source = AnomalySuspectSource.ProcessIo
        };
    }

    /// <summary>
    /// M-Low:清零本行"本次启动后"累计与展示文本,供 ProcessListViewModel.ResetSinceStart
    /// 同步已有行(含已退出但仍保留在列表中的行),避免重置后仍显示旧累计。
    /// </summary>
    internal void ResetSinceStart()
    {
        SinceStartReadBytes = 0;
        SinceStartWriteBytes = 0;
        SinceStartReadText = "0 B";
        SinceStartWriteText = "0 B";
        OnPropertyChanged(nameof(SinceStartReadBytes));
        OnPropertyChanged(nameof(SinceStartWriteBytes));
    }

    /// <summary>
    /// 用新一轮采样的数据更新本 VM 的可变属性,避免 Clear+Add 重建导致选中状态丢失(B6 修复)。
    /// 速度数值(ReadBytesPerSec/WriteBytesPerSec)必须同步更新,否则排序与筛选基于过时数据。
    /// 累计字节(SinceStart*/LastHour*/Today*)也同步更新并通知:原为构造时冻结的只读值,
    /// 导致按这些列排序时值陈旧、顺序接近随机(P0-6 排序混乱根因)。
    /// M-07:会变化的元数据(InstanceCount/SampleTimestamp 等)也同步更新,
    /// 避免进程重启/实例数变化后界面显示旧值。
    /// </summary>
    public void Update(long readBytesPerSec, long writeBytesPerSec,
        string readSpeedText, string writeSpeedText, string totalSpeedText,
        string sinceStartReadText, string sinceStartWriteText,
        string lastHourReadText, string lastHourWriteText,
        string todayReadText, string todayWriteText,
        long sinceStartReadBytes, long sinceStartWriteBytes,
        long lastHourReadBytes, long lastHourWriteBytes,
        long todayReadBytes, long todayWriteBytes,
        int? instanceCount = null, string? instanceCountText = null,
        DateTime? sampleTimestamp = null)
    {
        ReadBytesPerSec = readBytesPerSec;
        WriteBytesPerSec = writeBytesPerSec;
        OnPropertyChanged(nameof(ReadBytesPerSec));
        OnPropertyChanged(nameof(WriteBytesPerSec));
        OnPropertyChanged(nameof(TotalBytesPerSec));
        ReadSpeedText = readSpeedText;
        WriteSpeedText = writeSpeedText;
        TotalSpeedText = totalSpeedText;
        SinceStartReadText = sinceStartReadText;
        SinceStartWriteText = sinceStartWriteText;
        LastHourReadText = lastHourReadText;
        LastHourWriteText = lastHourWriteText;
        TodayReadText = todayReadText;
        TodayWriteText = todayWriteText;
        // 累计字节同步更新并通知,使 CollectionViewSource 按这些列排序时使用最新值
        SinceStartReadBytes = sinceStartReadBytes;
        SinceStartWriteBytes = sinceStartWriteBytes;
        LastHourReadBytes = lastHourReadBytes;
        LastHourWriteBytes = lastHourWriteBytes;
        TodayReadBytes = todayReadBytes;
        TodayWriteBytes = todayWriteBytes;
        OnPropertyChanged(nameof(SinceStartReadBytes));
        OnPropertyChanged(nameof(SinceStartWriteBytes));
        OnPropertyChanged(nameof(LastHourReadBytes));
        OnPropertyChanged(nameof(LastHourWriteBytes));
        OnPropertyChanged(nameof(TodayReadBytes));
        OnPropertyChanged(nameof(TodayWriteBytes));
        // M-07:同步更新会变化的元数据
        if (instanceCount.HasValue)
        {
            InstanceCount = instanceCount.Value;
            OnPropertyChanged(nameof(InstanceCount));
            // BUG4 修复:ActivityStatusText 依赖 InstanceCount,需显式通知刷新
            OnPropertyChanged(nameof(ActivityStatusText));
        }
        if (instanceCountText is not null)
        {
            InstanceCountText = instanceCountText;
            OnPropertyChanged(nameof(InstanceCountText));
        }
        if (sampleTimestamp.HasValue)
        {
            SampleTimestamp = sampleTimestamp.Value;
            OnPropertyChanged(nameof(SampleTimestamp));
        }
        // 活跃状态基于总速度 > 0,触发 ActivityStatusText 刷新(应用名副行圆点+文字)
        IsActive = (readBytesPerSec + writeBytesPerSec) > 0;
        // 追加趋势图采样点(在 IsActive 更新后,确保 ActivityGroupName 同步)
        AddSpeedPoint(readBytesPerSec, writeBytesPerSec, SampleTimestamp);
    }

    /// <summary>
    /// 原位刷新进程身份与位置元数据。保留 VM 引用可维持列表选中状态，
    /// 同时避免同名进程重启或主实例切换后操作仍指向旧 PID/路径。
    /// </summary>
    public void UpdateMetadata(
        int pid,
        string pidText,
        string? executablePath,
        string executablePathText,
        string appDriveText,
        int instanceCount,
        string instanceCountText,
        int executablePathCount,
        string locationCompletenessText,
        string locationSummaryText,
        DateTime sampleTimestamp,
        DateTime? startTime)
    {
        Pid = pid;
        PidText = string.IsNullOrWhiteSpace(pidText) ? "N/A" : pidText;
        ExecutablePath = executablePath;
        ExecutablePathText = string.IsNullOrWhiteSpace(executablePathText) ? "N/A" : executablePathText;
        ShortExecutablePathText = BuildShortPath(executablePath);
        AppDriveText = string.IsNullOrWhiteSpace(appDriveText) ? "N/A" : appDriveText;
        InstanceCount = Math.Max(0, instanceCount);
        InstanceCountText = string.IsNullOrWhiteSpace(instanceCountText) ? "N/A" : instanceCountText;
        ExecutablePathCount = Math.Max(0, executablePathCount);
        LocationCompletenessText = string.IsNullOrWhiteSpace(locationCompletenessText) ? L.Get("Process.Path.Unknown") : locationCompletenessText;
        LocationSummaryText = string.IsNullOrWhiteSpace(locationSummaryText) ? L.Get("Process.Path.Unknown") : locationSummaryText;
        SampleTimestamp = sampleTimestamp;
        StartTime = startTime;
        RunningDurationText = FormatRunningDuration(startTime);

        OnPropertyChanged(nameof(Pid));
        OnPropertyChanged(nameof(PidText));
        OnPropertyChanged(nameof(ExecutablePath));
        OnPropertyChanged(nameof(ExecutablePathText));
        OnPropertyChanged(nameof(ShortExecutablePathText));
        OnPropertyChanged(nameof(AppDriveText));
        OnPropertyChanged(nameof(InstanceCount));
        OnPropertyChanged(nameof(InstanceCountText));
        // BUG4 修复:ActivityStatusText 依赖 InstanceCount,持续活跃应用 IsActive 不变时
        // OnIsActiveChanged 不触发,需显式通知 ActivityStatusText 刷新副行实例数文案。
        OnPropertyChanged(nameof(ActivityStatusText));
        OnPropertyChanged(nameof(ExecutablePathCount));
        OnPropertyChanged(nameof(LocationCompletenessText));
        OnPropertyChanged(nameof(LocationSummaryText));
        OnPropertyChanged(nameof(SampleTimestamp));
        OnPropertyChanged(nameof(StartTime));
        OnPropertyChanged(nameof(RunningDurationText));
        OnPropertyChanged(nameof(Icon));
        OnPropertyChanged(nameof(CanOpenLocation));
    }

    /// <summary>
    /// 同时更新实际写入盘和实际读取盘(高级精准定位)。传入 null/空/空白时重置为 "—"。
    /// 由 ProcessListViewModel.UpdateActualDrives 在每次采样 tick 后推送。
    /// </summary>
    public void UpdateActualDrives(string? writeDrive, string? readDrive)
    {
        ActualWriteDriveText = string.IsNullOrWhiteSpace(writeDrive) ? "—" : writeDrive;
        ActualReadDriveText = string.IsNullOrWhiteSpace(readDrive) ? "—" : readDrive;
    }

    /// <summary>更新实例列表(P1-4)。diff 更新:保留集合引用,仅同步内容。</summary>
    public void UpdateInstances(IReadOnlyList<ProcessInstanceInfo> instances)
    {
        Instances.Clear();
        foreach (var info in instances)
        {
            Instances.Add(info);
        }
    }

    /// <summary>追加一次速度采样到历史队列,并刷新折线点集(P1-1 趋势图)。</summary>
    private void AddSpeedPoint(long read, long write, DateTime timestamp)
    {
        if (timestamp == default)
        {
            timestamp = SampleTimestamp != default ? SampleTimestamp : DateTime.Now;
        }
        if (_speedHistory.Count > 0 && timestamp < _speedHistory[^1].Timestamp)
        {
            timestamp = _speedHistory[^1].Timestamp;
        }

        _speedHistory.Add(new SpeedSample(timestamp, read, write, _speedBreakPending));
        _speedBreakPending = false;
        var cutoff = timestamp - SpeedHistoryWindow;
        // 至少保留窗口边界前最近一个样本:慢采样档靠它把线段裁进可见窗口,
        // 避免 60 秒档略微超出窗口后退化成孤立单点。
        while (_speedHistory.Count > 1 && _speedHistory[1].Timestamp < cutoff)
        {
            _speedHistory.RemoveAt(0);
        }
        while (_speedHistory.Count > MaxHistoryPoints)
        {
            _speedHistory.RemoveAt(0);
        }
        UpdateSpeedPoints();
    }

    /// <summary>根据 _speedHistory 归一化计算折线点集,映射到 Canvas 坐标(左下原点)。</summary>
    private void UpdateSpeedPoints()
    {
        if (_speedHistory.Count == 0)
        {
            SetSpeedSeries(Array.Empty<DateTime>(), Array.Empty<double>(), Array.Empty<double>());
            RebuildSparkline(1);
            return;
        }

        if (_sparklineEnabled)
        {
            var maxTotal = _speedHistory.Max(s => s.Read + s.Write);
            RebuildSparkline(maxTotal <= 0 ? 1 : maxTotal);
        }

        BuildSpeedSeries();
    }

    /// <summary>
    /// 构造详情图序列:严格按最新采样时间向前 60 秒裁窗,
    /// 暂停或跨采样缺口插入 NaN,由 MiniLineChart 断开折线而不是伪装成连续数据。
    /// </summary>
    private void BuildSpeedSeries()
    {
        if (_speedHistory.Count == 0)
        {
            SetSpeedSeries(Array.Empty<DateTime>(), Array.Empty<double>(), Array.Empty<double>());
            return;
        }

        var end = _speedHistory[^1].Timestamp;
        var start = end - SpeedHistoryWindow;

        // 窗口内不足两个样本时(如 60 秒采样档),保留边界前最近一个连续样本作为入口:
        // 入口保持真实时间,绘图区裁切线段,悬停仍可查看原始样本;
        // 真实中断或显式暂停仍按缺口处理,不把两侧连起来。
        var firstVisible = _speedHistory.FindIndex(s => s.Timestamp >= start);
        var entryIndex = -1;
        if (firstVisible > 0 && _speedHistory.Count - firstVisible < 2)
        {
            var prior = _speedHistory[firstVisible - 1];
            var first = _speedHistory[firstVisible];
            if (!first.BreakBefore && first.Timestamp - prior.Timestamp <= CurrentGapThreshold)
            {
                entryIndex = firstVisible - 1;
            }
        }

        var timestamps = new List<DateTime> { start };
        var readSeries = new List<double> { double.NaN };
        var writeSeries = new List<double> { double.NaN };
        DateTime? previous = null;

        for (var i = 0; i < _speedHistory.Count; i++)
        {
            var sample = _speedHistory[i];
            if (sample.Timestamp < start && i != entryIndex) continue;
            if (previous is { } last
                && (sample.BreakBefore || sample.Timestamp - last > CurrentGapThreshold))
            {
                timestamps.Add(last + TimeSpan.FromTicks((sample.Timestamp - last).Ticks / 2));
                readSeries.Add(double.NaN);
                writeSeries.Add(double.NaN);
            }

            timestamps.Add(sample.Timestamp);
            readSeries.Add(sample.Read);
            writeSeries.Add(sample.Write);
            previous = sample.Timestamp;
        }

        SetSpeedSeries(timestamps, readSeries, writeSeries);
    }

    private void SetSpeedSeries(
        IReadOnlyList<DateTime> timestamps,
        IReadOnlyList<double> readSeries,
        IReadOnlyList<double> writeSeries)
    {
        SpeedTimestamps = timestamps;
        ReadSpeedSeries = readSeries;
        WriteSpeedSeries = writeSeries;
        OnPropertyChanged(nameof(SpeedTimestamps));
        OnPropertyChanged(nameof(ReadSpeedSeries));
        OnPropertyChanged(nameof(WriteSpeedSeries));
    }

    public void SetSparklineEnabled(bool enabled)
    {
        if (_sparklineEnabled == enabled)
        {
            return;
        }

        _sparklineEnabled = enabled;
        if (!enabled)
        {
            SparklinePoints = new PointCollection();
            OnPropertyChanged(nameof(SparklinePoints));
            return;
        }

        var maxTotal = _speedHistory.Count == 0
            ? 1
            : Math.Max(1, _speedHistory.Max(s => s.Read + s.Write));
        RebuildSparkline(maxTotal);
    }

    private void RebuildSparkline(double maxTotal)
    {
        if (!_sparklineEnabled)
        {
            return;
        }

        const double w = 52;
        const double h = 18;
        if (_speedHistory.Count == 0)
        {
            SparklinePoints = new PointCollection();
            OnPropertyChanged(nameof(SparklinePoints));
            return;
        }

        var points = new PointCollection(_speedHistory.Count);
        var count = _speedHistory.Count;
        for (int i = 0; i < count; i++)
        {
            var x = count == 1 ? 0 : (double)i / (count - 1) * w;
            var total = _speedHistory[i].Read + _speedHistory[i].Write;
            var y = h - total / maxTotal * h;
            points.Add(new Point(x, Math.Clamp(y, 0, h)));
        }

        SparklinePoints = points;
        OnPropertyChanged(nameof(SparklinePoints));
    }

    public void ApplyRankingOverlay(string mode, string? ruleHint)
    {
        var focus = RankingFocusMode.Normalize(mode);
        switch (focus)
        {
            case RankingFocusMode.SinceStart:
                FocusReadBytes = SinceStartReadBytes;
                FocusWriteBytes = SinceStartWriteBytes;
                FocusReadText = SinceStartReadText;
                FocusWriteText = SinceStartWriteText;
                FocusTotalText = FormatHelper.FormatBytes(SinceStartReadBytes + SinceStartWriteBytes);
                break;
            case RankingFocusMode.LastHour:
                FocusReadBytes = LastHourReadBytes;
                FocusWriteBytes = LastHourWriteBytes;
                FocusReadText = LastHourReadText;
                FocusWriteText = LastHourWriteText;
                FocusTotalText = FormatHelper.FormatBytes(LastHourReadBytes + LastHourWriteBytes);
                break;
            default:
                FocusReadBytes = ReadBytesPerSec;
                FocusWriteBytes = WriteBytesPerSec;
                FocusReadText = ReadSpeedText;
                FocusWriteText = WriteSpeedText;
                FocusTotalText = TotalSpeedText;
                break;
        }

        FocusTotalBytes = FocusReadBytes + FocusWriteBytes;
        OnPropertyChanged(nameof(FocusReadBytes));
        OnPropertyChanged(nameof(FocusWriteBytes));
        OnPropertyChanged(nameof(FocusTotalBytes));
        HasRuleHit = !string.IsNullOrWhiteSpace(ruleHint);
        RuleHitHint = HasRuleHit
            ? L.Format("Process.RuleHitHint", ruleHint)
            : string.Empty;
    }

    /// <summary>构建省略中间路径的短显示(P1-6)。路径较短时原样返回。</summary>
    private static string BuildShortPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "N/A";
        }
        if (path.Length <= 42)
        {
            return path;
        }
        try
        {
            var root = Path.GetPathRoot(path) ?? string.Empty;
            var fileName = Path.GetFileName(path);
            if (string.IsNullOrEmpty(fileName))
            {
                return path;
            }
            return $"{root}...\\{fileName}";
        }
        catch
        {
            return path;
        }
    }

    /// <summary>
    /// 格式化运行时长。StartTime 为 null 返回 "N/A";否则按 "Xd Yh Zm" / "Xh Ym" / "Xm Ys" 分档显示。
    /// internal 以便 ProcessListViewModel 构建实例列表时复用。
    /// </summary>
    internal static string FormatRunningDuration(DateTime? startTime)
    {
        if (startTime is null)
        {
            return "N/A";
        }

        var duration = DateTime.Now - startTime.Value;
        if (duration.TotalSeconds < 0)
        {
            return "N/A";
        }

        if (duration.TotalDays >= 1)
        {
            return $"{(int)duration.TotalDays}d {duration.Hours}h {duration.Minutes}m";
        }

        if (duration.TotalHours >= 1)
        {
            return $"{(int)duration.TotalHours}h {duration.Minutes}m";
        }

        if (duration.TotalMinutes >= 1)
        {
            return $"{(int)duration.TotalMinutes}m {duration.Seconds}s";
        }

        return $"{Math.Max(0, (int)duration.TotalSeconds)}s";
    }
}

/// <summary>进程实例明细(P1-4)。每个 PID 的读写速度与运行时长。</summary>
public record ProcessInstanceInfo(
    int Pid,
    string WriteSpeedText,
    string ReadSpeedText,
    string RunningDurationText);

