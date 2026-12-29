using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskIoStats.Anomaly;
using DiskIoStats.Config;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;
using DiskIoStats.Models;
using DiskIoStats.Stats;

namespace DiskIoStats.ViewModels;

/// <summary>
/// Process ranking ViewModel. It receives PID-level samples and presents a compact app-level table.
/// </summary>
public partial class ProcessListViewModel : ObservableObject
{
    /// <summary>列可见偏好发生变化；MainViewModel 据此重新计算依赖运行态的实际盘列。</summary>
    public event EventHandler? ColumnVisibilityPreferenceChanged;
    private readonly Dictionary<string, ProcessIoAccumulator> _accumulators = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<AnomalySuspect> _applicationAnomalyCandidates = Array.Empty<AnomalySuspect>();
    private DateTime _todayBaseDate = DateTime.Now.Date;

    /// <summary>已退出应用保留窗口(秒):应用退出后仍保留在列表中(灰显),超时再移除(F1)。</summary>
    private const int ExitedRetentionSeconds = 300;

    /// <summary>每个应用名最后一次出现在采样中的时间,用于已退出应用保留判定(F1)。</summary>
    private readonly Dictionary<string, DateTime> _lastSeenTime = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>P1-15:会话内曾出现过的应用名集合。"全部"模式下这些应用即使退出也保留(灰显)。</summary>
    private readonly HashSet<string> _seenAppNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>P0-6:用户是否手动点列头排序过。true 时 UpdateProcesses 跳过自动排序,保持用户顺序。</summary>
    private bool _userSorted;

    /// <summary>用户是否已手动排序(供 UI 显示"恢复默认排序"按钮)。</summary>
    public bool IsUserSorted => _userSorted;

    /// <summary>恢复实时(默认)排序,清除用户排序状态。</summary>
    [RelayCommand]
    private void ResetUserSort()
    {
        _userSorted = false;
        OnPropertyChanged(nameof(IsUserSorted));
    }

    /// <summary>测试/View seam:标记用户已手动排序。</summary>
    internal void MarkUserSorted() => _userSorted = true;

    public event EventHandler<ProcessItemViewModel>? ApplicationRuleRequested;

    /// <summary>查看该应用异常事件:MainViewModel 订阅以筛选并通知主窗口切页。</summary>
    public event EventHandler<ProcessItemViewModel>? ViewAnomalyEventsRequested;

    /// <summary>查看应用读写详情:View 订阅以选中对应行并聚焦详情面板。</summary>
    public event EventHandler<ProcessItemViewModel>? ViewDetailsRequested;

    /// <summary>本次忽略此应用:MainViewModel 订阅以加入会话级抑制集合。</summary>
    public event EventHandler<ProcessItemViewModel>? IgnoreApplicationRequested;

    [ObservableProperty]
    private ObservableCollection<ProcessItemViewModel> _processes = new();

    [ObservableProperty]
    private ObservableCollection<ProcessItemViewModel> _overviewProcesses = new();

    /// <summary>当前选中应用(TwoWay 绑定 ListView.SelectedItem)。选中的应用被"锁定"在列表中,
    /// 即使速度降为0、跌出 TopN 或退出,仍保留在 FilteredProcesses 中(灰显),直到用户选中其他应用。</summary>
    [ObservableProperty]
    private ProcessItemViewModel? _selectedProcess;

    /// <summary>应用采集是否启用(供空状态绑定:关闭时显示"应用排行未开启")。</summary>
    [ObservableProperty]
    private bool _isCollectionEnabled = true;

    [ObservableProperty]
    private string _statusText = L.Get("Process.Status.Waiting");

    [ObservableProperty]
    private string _hintText = L.Get("Process.Hint");

    [ObservableProperty]
    private bool _showAppDriveColumn = true;

    [ObservableProperty]
    private bool _showPidColumn = true;

    [ObservableProperty]
    private bool _showSinceStartReadColumn = true;

    [ObservableProperty]
    private bool _showSinceStartWriteColumn = true;

    [ObservableProperty]
    private bool _showLastHourReadColumn = true;

    [ObservableProperty]
    private bool _showLastHourWriteColumn = true;

    [ObservableProperty]
    private bool _showTodayReadColumn = true;

    [ObservableProperty]
    private bool _showTodayWriteColumn = true;

    [ObservableProperty]
    private bool _showReadSpeedColumn = true;

    [ObservableProperty]
    private bool _showWriteSpeedColumn = true;

    [ObservableProperty]
    private bool _showTotalSpeedColumn = true;

    [ObservableProperty]
    private bool _showSparklineColumn;

    [ObservableProperty]
    private string _rankingFocus = RankingFocusMode.Speed;

    /// <summary>排行口径可选项(稳定 Key = <see cref="RankingFocusMode"/> 口径值)。</summary>
    public ObservableCollection<LocalizedOption> RankingFocusOptions { get; } = new(new[]
    {
        new LocalizedOption(RankingFocusMode.Speed, RankingFocusMode.DisplayName(RankingFocusMode.Speed)),
        new LocalizedOption(RankingFocusMode.SinceStart, RankingFocusMode.DisplayName(RankingFocusMode.SinceStart)),
        new LocalizedOption(RankingFocusMode.LastHour, RankingFocusMode.DisplayName(RankingFocusMode.LastHour))
    });

    private IReadOnlyDictionary<string, string> _ruleHits =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 实际写入盘列是否显示。仅高级精准定位运行中(IsActualDiskAttributionRunning=true)时为 true。
    /// 默认 false,避免未启用高级模式时出现空列。由 MainViewModel.ApplyActualDiskAttributionSettings 推送。
    /// </summary>
    [ObservableProperty]
    private bool _showActualWriteDriveColumn;

    /// <summary>
    /// 实际读取盘列是否显示。与 ShowActualWriteDriveColumn 同步开关。
    /// </summary>
    [ObservableProperty]
    private bool _showActualReadDriveColumn;

    /// <summary>
    /// 列有序配置(供设置页字段显示 tab 绑定 + ProcessListView 重排)。
    /// 由 ApplySettings 从 AppSettings.ProcessColumnLayout 构建。顺序即显示顺序。
    /// </summary>
    public ObservableCollection<ColumnConfig> ColumnConfigs { get; } = new();

    /// <summary>列布局变更信号(顺序/显隐变化时触发,View 据此重排+刷新可见性)。</summary>
    [ObservableProperty]
    private int _columnLayoutVersion;

    /// <summary>上移指定列(设置页上移按钮)。固定列不可移动。</summary>
    [RelayCommand]
    private void MoveColumnUp(ColumnConfig? column)
    {
        if (column is null || column.IsFixed) return;
        var idx = ColumnConfigs.IndexOf(column);
        if (idx <= 0) return;
        // 跳过固定列寻找可交换的前一个可移动列
        for (int i = idx - 1; i >= 0; i--)
        {
            if (!ColumnConfigs[i].IsFixed)
            {
                ColumnConfigs.Move(idx, i);
                column.UserConfigured = true;
                ColumnConfigs[i].UserConfigured = true;
                SyncShowFlagsFromConfigs();
                ColumnLayoutVersion++;
                return;
            }
        }
    }

    /// <summary>下移指定列(设置页下移按钮)。固定列不可移动。</summary>
    [RelayCommand]
    private void MoveColumnDown(ColumnConfig? column)
    {
        if (column is null || column.IsFixed) return;
        var idx = ColumnConfigs.IndexOf(column);
        if (idx < 0 || idx >= ColumnConfigs.Count - 1) return;
        for (int i = idx + 1; i < ColumnConfigs.Count; i++)
        {
            if (!ColumnConfigs[i].IsFixed)
            {
                ColumnConfigs.Move(idx, i);
                column.UserConfigured = true;
                ColumnConfigs[i].UserConfigured = true;
                SyncShowFlagsFromConfigs();
                ColumnLayoutVersion++;
                return;
            }
        }
    }

    /// <summary>切换列显隐(设置页复选框)。固定列不可隐藏。变更标记 UserConfigured。</summary>
    [RelayCommand]
    private void ToggleColumnVisible(ColumnConfig? column)
    {
        if (column is null || column.IsFixed) return;
        column.Visible = !column.Visible;
        column.UserConfigured = true;
        SyncShowFlagsFromConfigs();
        ColumnVisibilityPreferenceChanged?.Invoke(this, EventArgs.Empty);
        ColumnLayoutVersion++;
    }

    /// <summary>把 ColumnConfigs 的显隐同步到内部 Show* bool 快照(供 ApplyColumnVisibility 过渡使用)。
    /// public 供 MainViewModel 在实际盘前置策略后调用。</summary>
    public void SyncShowFlagsFromConfigs()
    {
        bool GetVisible(string key) => ColumnConfigs.FirstOrDefault(c => c.Key == key)?.Visible ?? true;
        ShowAppDriveColumn = GetVisible(ProcessColumnKeys.AppDrive);
        ShowPidColumn = GetVisible(ProcessColumnKeys.Pid);
        ShowSinceStartReadColumn = GetVisible(ProcessColumnKeys.SinceStartRead);
        ShowSinceStartWriteColumn = GetVisible(ProcessColumnKeys.SinceStartWrite);
        ShowLastHourReadColumn = GetVisible(ProcessColumnKeys.LastHourRead);
        ShowLastHourWriteColumn = GetVisible(ProcessColumnKeys.LastHourWrite);
        ShowReadSpeedColumn = GetVisible(ProcessColumnKeys.ReadSpeed);
        ShowWriteSpeedColumn = GetVisible(ProcessColumnKeys.WriteSpeed);
        ShowTotalSpeedColumn = GetVisible(ProcessColumnKeys.TotalSpeed);
        ShowSparklineColumn = GetVisible(ProcessColumnKeys.Sparkline);
        // Today 旧兼容列不在布局中,保持原值。
    }

    /// <summary>把当前 ColumnConfigs 写回设置(供设置页 OK 保存调用)。</summary>
    public ProcessColumnLayout BuildLayoutFromConfigs()
    {
        var layout = new ProcessColumnLayout();
        foreach (var c in ColumnConfigs)
        {
            layout.Entries.Add(new ProcessColumnEntry(c.Key, c.Visible, c.UserConfigured));
        }
        return layout;
    }

    /// <summary>应用名筛选文本(为空时不按名称筛选)。</summary>
    [ObservableProperty]
    private string _filterSearchText = string.Empty;

    /// <summary>磁盘盘符筛选(null 或空表示全部)。值为 AppDriveText 前缀(如 "C:")。</summary>
    [ObservableProperty]
    private string? _filterDrive;

    /// <summary>总速度阈值(B/s),0 表示不筛选,仅显示总速度大于等于此值的应用。</summary>
    [ObservableProperty]
    private long _filterSpeedThreshold;

    /// <summary>
    /// 活跃筛选:<see cref="ProcessFilterKeys.Active"/>(默认,隐藏零速应用)或
    /// <see cref="ProcessFilterKeys.All"/>。
    /// 仅活跃时 TotalBytesPerSec&lt;=0 的应用不进入 FilteredProcesses,但仍在 Processes 中保留。
    /// </summary>
    [ObservableProperty]
    private string _filterActivity = ProcessFilterKeys.Active;

    /// <summary>活跃筛选可选列表。</summary>
    public ObservableCollection<LocalizedOption> ActivityFilterOptions { get; } = new(new[]
    {
        new LocalizedOption(ProcessFilterKeys.Active, L.Get("Process.Filter.ActivityOption.Active")),
        new LocalizedOption(ProcessFilterKeys.All, L.Get("Process.Filter.ActivityOption.All"))
    });

    /// <summary>本次运行已隐藏的应用名集合(P2-5)。会话级,重启后清空。</summary>
    private readonly HashSet<string> _hiddenApplications = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// F-14:本次运行已隐藏的应用数。此前隐藏后无任何计数与恢复入口,
    /// 用户误点隐藏只能重启程序找回,现驱动列表头部"已隐藏 N 个应用 · 恢复显示"。
    /// </summary>
    [ObservableProperty]
    private int _hiddenApplicationCount;

    /// <summary>"已隐藏 N 个应用"的数量后缀文案:英文按单复数取不同键,中文两个键同值。</summary>
    public string HiddenApplicationSuffixText =>
        L.Plural("Process.Hidden.Suffix", "Process.Hidden.SuffixPlural", HiddenApplicationCount);

    partial void OnHiddenApplicationCountChanged(int value) =>
        OnPropertyChanged(nameof(HiddenApplicationSuffixText));

    /// <summary>累计数据时间周期可选列表(P1-3)。</summary>
    public ObservableCollection<LocalizedOption> AccumulationPeriodOptions { get; } = new(new[]
    {
        new LocalizedOption(AccumulationPeriodKeys.SinceStart, L.Get("Process.Detail.Period.SinceStart")),
        new LocalizedOption(AccumulationPeriodKeys.LastHour, L.Get("Process.Detail.Period.LastHour")),
        new LocalizedOption(AccumulationPeriodKeys.Today, L.Get("Process.Detail.Period.Today"))
    });

    /// <summary>当前选中的累计数据时间周期(P1-3),取值见 <see cref="AccumulationPeriodKeys"/>。默认"本次"。</summary>
    [ObservableProperty]
    private string _selectedAccumulationPeriod = AccumulationPeriodKeys.SinceStart;

    /// <summary>筛选面板是否展开。</summary>
    [ObservableProperty]
    private bool _isFilterPanelOpen;

    /// <summary>可选盘符列表,从当前进程列表的 AppDriveText 汇总(diff 更新以保留选中)。</summary>
    public ObservableCollection<LocalizedOption> AvailableDrives { get; } = new();

    /// <summary>速度阈值单位可选列表(B/s, KB/s, MB/s, GB/s)。</summary>
    public ObservableCollection<string> SpeedUnitOptions { get; } = new(new[] { "B/s", "KB/s", "MB/s", "GB/s" });

    /// <summary>速度阈值数值(配合 FilterSpeedUnit 计算 B/s 阈值)。</summary>
    [ObservableProperty]
    private double _filterSpeedValue;

    /// <summary>速度阈值单位(默认 KB/s)。</summary>
    [ObservableProperty]
    private string _filterSpeedUnit = "KB/s";

    /// <summary>经筛选后的进程列表,ListView 实际绑定此集合。</summary>
    public ObservableCollection<ProcessItemViewModel> FilteredProcesses { get; } = new();

    public void ApplySettings(AppSettings settings)
    {
        var columns = settings.ProcessColumns ?? new ProcessColumnSettings();
        // 旧 Show* 快照(供 ApplyColumnVisibility 过渡 + LastHour/Today 兼容列)
        ShowAppDriveColumn = columns.ShowAppDrive;
        ShowPidColumn = columns.ShowPid;
        ShowSinceStartReadColumn = columns.ShowSinceStartRead;
        ShowSinceStartWriteColumn = columns.ShowSinceStartWrite;
        ShowLastHourReadColumn = columns.ShowLastHourRead;
        ShowLastHourWriteColumn = columns.ShowLastHourWrite;
        ShowTodayReadColumn = columns.ShowTodayRead;
        ShowTodayWriteColumn = columns.ShowTodayWrite;
        ShowReadSpeedColumn = columns.ShowReadSpeed;
        ShowWriteSpeedColumn = columns.ShowWriteSpeed;
        ShowTotalSpeedColumn = columns.ShowTotalSpeed;

        RankingFocus = RankingFocusMode.Normalize(settings.RankingFocus);

        // 从有序布局构建 ColumnConfigs。布局为空时用默认(兼容极旧配置)。
        var layout = settings.ProcessColumnLayout;
        if (layout is null || layout.Entries.Count == 0)
        {
            layout = ProcessColumnLayout.CreateDefault(columns);
        }
        ColumnConfigs.Clear();
        foreach (var entry in layout.Entries)
        {
            ColumnConfigs.Add(new ColumnConfig(entry.Key, GetColumnHeader(entry.Key), entry.Visible, entry.UserConfigured));
        }
        // 实际盘列显隐受高级模式运行状态控制(ShowActual*Drive),布局中 Visible 仅记录用户偏好
        SyncShowFlagsFromConfigs();
        ColumnVisibilityPreferenceChanged?.Invoke(this, EventArgs.Empty);
        ColumnLayoutVersion++;
    }

    /// <summary>列 Key -> 显示表头文本。</summary>
    private string GetColumnHeader(string key) => key switch
    {
        ProcessColumnKeys.App => L.Get("ProcessColumn.App"),
        ProcessColumnKeys.ActualWriteDrive => L.Get("ProcessColumn.ActualWriteDrive"),
        ProcessColumnKeys.ActualReadDrive => L.Get("ProcessColumn.ActualReadDrive"),
        ProcessColumnKeys.TotalSpeed => RankingFocusMode.TotalHeader(RankingFocus),
        ProcessColumnKeys.Sparkline => L.Get("ProcessColumn.Sparkline"),
        ProcessColumnKeys.WriteSpeed => RankingFocusMode.WriteHeader(RankingFocus),
        ProcessColumnKeys.ReadSpeed => RankingFocusMode.ReadHeader(RankingFocus),
        ProcessColumnKeys.LastHourWrite => L.Get("ProcessColumn.LastHourWrite"),
        ProcessColumnKeys.LastHourRead => L.Get("ProcessColumn.LastHourRead"),
        ProcessColumnKeys.SinceStartWrite => L.Get("ProcessColumn.SinceStartWrite"),
        ProcessColumnKeys.SinceStartRead => L.Get("ProcessColumn.SinceStartRead"),
        ProcessColumnKeys.Instance => L.Get("ProcessColumn.Instance"),
        ProcessColumnKeys.Pid => "PID",
        ProcessColumnKeys.AppDrive => L.Get("ProcessColumn.AppDrive"),
        ProcessColumnKeys.Operation => L.Get("ProcessColumn.Operation"),
        _ => key
    };

    /// <summary>
    /// 批量更新各进程行的"实际写入盘"和"实际读取盘"(高级精准定位)。
    /// 由 MainViewModel.RefreshActualDiskAttribution 在每次采样 tick 后调用。
    /// 按 ProcessName 匹配(非 PID),因为主列表按应用名聚合,而 ETW 样本的 PID 是子进程,
    /// 多进程应用(chrome/edge)的子进程 PID 不会命中主实例 PID。
    /// 传空字典会清空所有行(高级模式未启用/未运行时)。
    /// </summary>
    public void UpdateActualDrives(
        IReadOnlyDictionary<string, string> nameToWriteDrive,
        IReadOnlyDictionary<string, string> nameToReadDrive)
    {
        foreach (var item in Processes)
        {
            item.UpdateActualDrives(
                nameToWriteDrive.TryGetValue(item.ProcessName, out var writeDrive) ? writeDrive : null,
                nameToReadDrive.TryGetValue(item.ProcessName, out var readDrive) ? readDrive : null);
        }
    }

    [RelayCommand]
    private void ToggleFilterPanel()
    {
        IsFilterPanelOpen = !IsFilterPanelOpen;
    }

    /// <summary>清除搜索框内容(顶部搜索框清除按钮)。OnFilterSearchTextChanged 会自动触发重新过滤。</summary>
    [RelayCommand]
    private void ClearSearch()
    {
        FilterSearchText = string.Empty;
    }

    /// <summary>关闭右侧应用详情抽屉。</summary>
    [RelayCommand]
    private void CloseProcessDetail()
    {
        SelectedProcess = null;
    }

    /// <summary>切换累计数据时间周期(P1-3)。</summary>
    [RelayCommand]
    private void SetAccumulationPeriod(string period)
    {
        if (!string.IsNullOrEmpty(period))
        {
            SelectedAccumulationPeriod = period;
        }
    }

    /// <summary>本次运行隐藏指定应用(P2-5)。会话级抑制,重启后恢复。由 ProcessItemViewModel 事件触发。</summary>
    private void OnHideApplicationRequested(object? sender, EventArgs e)
    {
        if (sender is ProcessItemViewModel item)
        {
            _hiddenApplications.Add(item.ProcessName);
            HiddenApplicationCount = _hiddenApplications.Count;
            // 如果隐藏的是当前选中项,清除选中以释放锁定,否则锁定会使其继续可见
            if (ReferenceEquals(SelectedProcess, item))
            {
                SelectedProcess = null;
            }
            ApplyFilters();
        }
    }

    /// <summary>F-14:恢复本次运行隐藏的全部应用,立即重新出现在排行中。</summary>
    [RelayCommand]
    private void RestoreHiddenApplications()
    {
        if (_hiddenApplications.Count == 0)
        {
            return;
        }
        _hiddenApplications.Clear();
        HiddenApplicationCount = 0;
        ApplyFilters();
    }

    partial void OnFilterSearchTextChanged(string value) => ApplyFilters();
    partial void OnFilterDriveChanged(string? value) => ApplyFilters();
    partial void OnFilterActivityChanged(string value) => ApplyFilters();

    /// <summary>
    /// 选中项变化时同步 IsSelected 到数据层(虚拟化容器回收后可恢复选中样式)。
    /// 注意:不调用 ApplyFilters() — 选中项锁定在下一次常规 ApplyFilters(约5秒内)自动应用,
    /// 避免立即 ApplyFilters 修改集合导致"选中→筛选→集合修改→选中清除"反馈循环。
    /// </summary>
    partial void OnSelectedProcessChanged(ProcessItemViewModel? value)
    {
        foreach (var p in Processes)
        {
            if (!ReferenceEquals(p, value))
            {
                p.IsSelected = false;
            }
        }
        if (value is not null)
        {
            value.IsSelected = true;
        }
    }

    /// <summary>阈值数值或单位变化时,重新计算 B/s 阈值并刷新筛选。</summary>
    partial void OnFilterSpeedValueChanged(double value) => RecomputeSpeedThreshold();
    partial void OnFilterSpeedUnitChanged(string value) => RecomputeSpeedThreshold();

    /// <summary>根据 FilterSpeedValue × 单位倍数计算 FilterSpeedThreshold(B/s)。</summary>
    private void RecomputeSpeedThreshold()
    {
        var multiplier = FilterSpeedUnit switch
        {
            "KB/s" => 1024L,
            "MB/s" => 1024L * 1024,
            "GB/s" => 1024L * 1024 * 1024,
            _ => 1L
        };
        FilterSpeedThreshold = (long)(FilterSpeedValue * multiplier);
    }

    /// <summary>
    /// 根据当前筛选条件同步 FilteredProcesses。
    /// 只做 Add/Remove,不做 Move 对齐:FilteredProcesses 的物理顺序不再被强对齐到 Processes,
    /// 让 CollectionViewSource.SortDescriptions 完整接管显示顺序。
    /// 未排序时物理顺序仍跟随 Processes(Add 顺序即 Processes 顺序),与原行为一致。
    /// 保留对象引用不变,使 ListView 选中状态跟随应用(任务管理器行为)。
    /// </summary>
    private void ApplyFilters()
    {
        var search = FilterSearchText?.Trim() ?? string.Empty;
        var hasSearch = !string.IsNullOrEmpty(search);
        // P0-4:"全部"等价不按盘筛选。
        var hasDrive = !string.IsNullOrEmpty(FilterDrive) && FilterDrive != ProcessFilterKeys.All;
        var hasThreshold = FilterSpeedThreshold > 0;
        var activeOnly = FilterActivity == ProcessFilterKeys.Active;

        // 计算通过筛选的项集合(保留选中项锁定)
        var passing = new HashSet<ProcessItemViewModel>(ReferenceEqualityComparer.Instance);
        foreach (var item in Processes)
        {
            if (_hiddenApplications.Contains(item.ProcessName))
            {
                continue;
            }
            if (hasSearch && !item.ProcessName.Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (hasDrive && !MatchesDrive(item.AppDriveText, FilterDrive!))
            {
                continue;
            }
            if (hasThreshold && item.TotalBytesPerSec < FilterSpeedThreshold)
            {
                continue;
            }
            if (activeOnly && item.TotalBytesPerSec <= 0)
            {
                continue;
            }
            passing.Add(item);
        }
        var processesSet = new HashSet<ProcessItemViewModel>(Processes, ReferenceEqualityComparer.Instance);
        // 选中项锁定:即使不匹配筛选条件,也保留在列表中(灰显),以便持续查看其历史数据
        if (SelectedProcess is not null
            && !passing.Contains(SelectedProcess)
            && processesSet.Contains(SelectedProcess))
        {
            passing.Add(SelectedProcess);
        }

        // 1. 移除不再通过筛选的项
        for (int i = FilteredProcesses.Count - 1; i >= 0; i--)
        {
            if (!passing.Contains(FilteredProcesses[i]))
            {
                FilteredProcesses.RemoveAt(i);
            }
        }

        // 2. 追加新通过筛选的项(按 Processes 顺序 Add,不 Move)。
        //    CollectionViewSource.SortDescriptions 决定最终显示顺序;
        //    未排序时物理顺序 = Processes 顺序(与原行为一致)。
        var existingSet = new HashSet<ProcessItemViewModel>(FilteredProcesses, ReferenceEqualityComparer.Instance);
        foreach (var item in Processes)
        {
            if (passing.Contains(item) && !existingSet.Contains(item))
            {
                FilteredProcesses.Add(item);
                existingSet.Add(item);
            }
        }
        // 选中项若不在 Processes 顺序中(如已退出但锁定),追加到末尾
        if (SelectedProcess is not null
            && passing.Contains(SelectedProcess)
            && !existingSet.Contains(SelectedProcess))
        {
            FilteredProcesses.Add(SelectedProcess);
        }
    }

    /// <summary>
    /// AppDriveText 形如 "C:"、"D: +1"、"N/A",按前缀匹配盘符筛选值。
    /// </summary>
    private static bool MatchesDrive(string appDriveText, string filterDrive)
    {
        if (string.IsNullOrEmpty(appDriveText))
        {
            return false;
        }
        return appDriveText.StartsWith(filterDrive, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 从当前 Processes 汇总可选盘符列表(diff 更新,避免清空导致 ComboBox 选中丢失)。
    /// </summary>
    private void UpdateAvailableDrives()
    {
        var drives = Processes
            .Select(p => p.AppDriveText)
            .Where(d => !string.IsNullOrWhiteSpace(d) && d != "N/A")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // P0-4:保留"全部"在首位,用于切回全局筛选;Key 为稳定 ASCII 哨兵,Label 为展示文案。
        if (AvailableDrives.Count == 0 || AvailableDrives[0].Key != ProcessFilterKeys.All)
        {
            AvailableDrives.Insert(0, new LocalizedOption(ProcessFilterKeys.All, L.Get("Common.All")));
        }

        // 移除不再存在的盘符(跳过索引 0 的"全部")
        for (int i = AvailableDrives.Count - 1; i >= 1; i--)
        {
            if (!drives.Contains(AvailableDrives[i].Key, StringComparer.OrdinalIgnoreCase))
            {
                AvailableDrives.RemoveAt(i);
            }
        }

        foreach (var drive in drives)
        {
            if (!AvailableDrives.Any(o => string.Equals(o.Key, drive, StringComparison.OrdinalIgnoreCase)))
            {
                AvailableDrives.Add(new LocalizedOption(drive, drive));
            }
        }
    }


    public void SetError(string message)
    {
        StatusText = L.Format("Process.Status.CollectFailed", message);
    }

    public void SetDisabled()
    {
        IsCollectionEnabled = false;
        SelectedProcess = null;
        // 清理所有进程项的事件订阅
        foreach (var item in Processes)
        {
            UnsubscribeItem(item);
        }
        Processes.Clear();
        OverviewProcesses.Clear();
        _lastSeenTime.Clear();
        _accumulators.Clear();
        _seenAppNames.Clear();
        _applicationAnomalyCandidates = Array.Empty<AnomalySuspect>();
        AvailableDrives.Clear();
        StatusText = L.Get("Process.Status.Disabled");
        ApplyFilters();
    }

    public void ResetSinceStart()
    {
        foreach (var accumulator in _accumulators.Values)
        {
            accumulator.ResetSinceStart();
        }
        // M-Low:已有行(含已退出仍保留的行)的 SinceStart 展示/字节同步清零,
        // 避免重置后到下一轮采样前仍显示旧累计(退出行不再采样会永久残留)。
        // P2R-M9:同步按当前排行口径刷新 Focus* 覆盖层(与 ApplyOverlays 使用同一份原始 hint),
        // 保证 RankingFocus=SinceStart 时 FocusRead/Write/Total 与展示文本一并清零。
        foreach (var item in Processes)
        {
            item.ResetSinceStart();
            _ruleHits.TryGetValue(item.ProcessName, out var hint);
            item.ApplyRankingOverlay(RankingFocus, hint);
        }
        StatusText = L.Get("Process.Status.ResetSinceStart");
    }

    /// <summary>
    /// 获取所有应用的累计字节 + 当前速度快照(供每分钟落盘 SQLite 用)。
    /// 覆盖 _accumulators 中所有曾见过的应用(含已退出),速度从最近一轮 _applicationAnomalyCandidates 匹配。
    /// </summary>
    public IReadOnlyList<(string AppName, long SinceStartRead, long SinceStartWrite, long ReadBps, long WriteBps)>
        GetAccumulatorSnapshot()
    {
        var speedByName = _applicationAnomalyCandidates
            .GroupBy(s => s.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => (Read: g.Max(s => s.ReadBytesPerSec), Write: g.Max(s => s.WriteBytesPerSec)),
                StringComparer.OrdinalIgnoreCase);

        var result = new List<(string, long, long, long, long)>(_accumulators.Count);
        var deadKeys = new List<string>();
        var snapshotTime = DateTime.Now;
        foreach (var (name, acc) in _accumulators)
        {
            long readBps = 0, writeBps = 0;
            if (speedByName.TryGetValue(name, out var s))
            {
                readBps = s.Read;
                writeBps = s.Write;
            }
            // 清理"当前无速度且累计字节为 0"的死条目:
            // 这些应用已退出且从未产生过 IO,保留它们只会让 _accumulators 无限增长,
            // 落盘也只是写入全 0 行污染 app_minute_stats。移除不丢失任何有效信息。
            if (readBps == 0 && writeBps == 0
                && acc.SinceStartReadBytes == 0 && acc.SinceStartWriteBytes == 0)
            {
                deadKeys.Add(name);
                continue;
            }
            // L-02/H-14:有 IO 历史但已退出超过保留窗口的应用也淘汰,
            // 避免 _accumulators 因退出应用长期累积而无限增长。
            // 其历史数据已通过分钟落盘写入 app_minute_stats,移除不丢失有效信息。
            // H-14 修复:UpdateProcesses 会提前清理超过保留窗口的 _lastSeenTime,
            // 原 TryGetValue 恒失败导致淘汰永久失效;现把"已不在 _lastSeenTime"
            // 与"已过期"同样判定为退出超窗口。
            // 活跃采样但速率恰为 0 的应用每 5s 由 UpdateProcesses 刷新 _lastSeenTime,
            // 不会命中此分支;UpdateProcesses 清理 _lastSeenTime 时也会保留仍在 _accumulators 的键。
            if (readBps == 0 && writeBps == 0
                && (!_lastSeenTime.TryGetValue(name, out var lastSeen)
                    || (snapshotTime - lastSeen).TotalSeconds > ExitedRetentionSeconds))
            {
                // R-M11:淘汰前若仍有未落盘的累计 IO,先返回最后一次快照供 RecordMinuteSnapshot 消费,
                // 同时照常从 _accumulators/_lastSeenTime 移除;下一轮不再出现,内存完全释放。
                if (acc.SinceStartReadBytes > 0 || acc.SinceStartWriteBytes > 0)
                {
                    result.Add((name, acc.SinceStartReadBytes, acc.SinceStartWriteBytes, readBps, writeBps));
                }
                deadKeys.Add(name);
                continue;
            }
            result.Add((name, acc.SinceStartReadBytes, acc.SinceStartWriteBytes, readBps, writeBps));
        }
        foreach (var key in deadKeys)
        {
            _accumulators.Remove(key);
            // H-14:淘汰时同步清理最后可见时间,避免已退出应用的 _lastSeenTime 残留。
            _lastSeenTime.Remove(key);
        }
        return result;
    }

    public IReadOnlyList<AnomalySuspect> GetSuspectedApplications(AnomalyDirection direction)
    {
        return _applicationAnomalyCandidates
            .OrderByDescending(item => direction == AnomalyDirection.Write ? item.WriteBytesPerSec : item.ReadBytesPerSec)
            .Where(item => (direction == AnomalyDirection.Write ? item.WriteBytesPerSec : item.ReadBytesPerSec) > 0)
            .Take(5)
            .ToList();
    }

    public IReadOnlyList<AnomalySuspect> GetApplicationAnomalyCandidates(DateTime now, TimeSpan maxAge)
    {
        return _applicationAnomalyCandidates
            .Where(suspect => suspect.Timestamp != default && now - suspect.Timestamp <= maxAge)
            .ToList();
    }

    private static AnomalySuspect CreateAnomalySuspect(
        string processName,
        string pidText,
        string? executablePath,
        string readSpeedText,
        string writeSpeedText,
        long readBytesPerSec,
        long writeBytesPerSec,
        long lastHourReadBytes,
        long lastHourWriteBytes,
        long sinceStartReadBytes,
        long sinceStartWriteBytes,
        DateTime timestamp)
    {
        return new AnomalySuspect(
            processName,
            pidText,
            executablePath,
            readSpeedText,
            writeSpeedText,
            readBytesPerSec,
            writeBytesPerSec,
            lastHourReadBytes,
            lastHourWriteBytes,
            sinceStartReadBytes,
            sinceStartWriteBytes,
            timestamp)
        {
            Source = AnomalySuspectSource.ProcessIo
        };
    }


    private static string GetDriveText(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            return string.IsNullOrWhiteSpace(root)
                ? "N/A"
                : root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return "N/A";
        }
    }

    private static string BuildExecutablePathText(string? primaryExecutablePath, int executablePathCount)
    {
        if (string.IsNullOrWhiteSpace(primaryExecutablePath))
        {
            return "N/A";
        }

        return executablePathCount <= 1
            ? primaryExecutablePath
            : L.Plural(
                "Process.Path.MorePaths",
                "Process.Path.MorePathsPlural",
                executablePathCount - 1,
                primaryExecutablePath,
                executablePathCount - 1);
    }

    private static string BuildAppDriveText(IReadOnlyList<string> appDrives, string? primaryAppDrive)
    {
        if (appDrives.Count == 0)
        {
            return "N/A";
        }

        var firstDrive = !string.IsNullOrWhiteSpace(primaryAppDrive)
            && primaryAppDrive != "N/A"
            && appDrives.Contains(primaryAppDrive, StringComparer.OrdinalIgnoreCase)
            ? primaryAppDrive
            : appDrives[0];

        return appDrives.Count switch
        {
            1 => firstDrive,
            _ => $"{firstDrive} +{appDrives.Count - 1}"
        };
    }

    private static string BuildLocationCompletenessText(int instanceCount, int knownPathInstanceCount)
    {
        if (knownPathInstanceCount <= 0)
        {
            return L.Get("Process.Path.Unknown");
        }

        if (instanceCount <= knownPathInstanceCount)
        {
            return L.Get("Process.Path.Complete");
        }

        return L.Format("Process.Path.Partial", knownPathInstanceCount, instanceCount);
    }

    private static string BuildLocationSummaryText(string appDriveText, int executablePathCount)
    {
        if (executablePathCount <= 0 || appDriveText == "N/A")
        {
            return L.Get("Process.Path.NoDrive");
        }

        return L.Plural(
            "Process.Path.Summary",
            "Process.Path.SummaryPlural",
            executablePathCount,
            appDriveText,
            executablePathCount);
    }

    private void OnConfigureApplicationRuleRequested(object? sender, EventArgs e)
    {
        if (sender is ProcessItemViewModel item)
        {
            ApplicationRuleRequested?.Invoke(this, item);
        }
    }

    private void OnViewAnomalyEventsRequested(object? sender, EventArgs e)
    {
        if (sender is ProcessItemViewModel item)
        {
            ViewAnomalyEventsRequested?.Invoke(this, item);
        }
    }

    private void OnViewDetailsRequested(object? sender, EventArgs e)
    {
        if (sender is ProcessItemViewModel item)
        {
            ViewDetailsRequested?.Invoke(this, item);
        }
    }

    private void OnIgnoreThisSessionRequested(object? sender, EventArgs e)
    {
        if (sender is ProcessItemViewModel item)
        {
            IgnoreApplicationRequested?.Invoke(this, item);
        }
    }
}

/// <summary>
/// 应用排行单列配置(设置页字段显示 tab 绑定用)。
/// Visible/UserConfigured 可观察,UI 双向绑定;Key/Header/IsFixed/IsAdvancedOnly 只读。
/// </summary>
public sealed class ColumnConfig : ObservableObject
{
    public string Key { get; }
    public string Header { get; }
    public bool IsFixed { get; }
    public bool IsAdvancedOnly { get; }

    /// <summary>是否可移动/隐藏(非固定列)。供设置页按钮 IsEnabled 绑定。</summary>
    public bool IsMovable => !IsFixed;

    private bool _visible;
    public bool Visible
    {
        get => _visible;
        set => SetProperty(ref _visible, value);
    }

    private bool _userConfigured;
    public bool UserConfigured
    {
        get => _userConfigured;
        set => SetProperty(ref _userConfigured, value);
    }

    public ColumnConfig(string key, string header, bool visible, bool userConfigured)
    {
        Key = key;
        Header = header;
        IsFixed = ProcessColumnKeys.FixedColumns.Contains(key);
        IsAdvancedOnly = ProcessColumnKeys.AdvancedOnlyColumns.Contains(key);
        _visible = visible;
        _userConfigured = userConfigured;
    }
}
