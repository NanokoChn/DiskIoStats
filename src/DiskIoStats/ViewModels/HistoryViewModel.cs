using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskIoStats.Anomaly;
using DiskIoStats.Helpers;
using DiskIoStats.Controls;
using DiskIoStats.Export;
using DiskIoStats.History;
using DiskIoStats.Localization;
using DiskIoStats.Models;
using Microsoft.Win32;

namespace DiskIoStats.ViewModels;

/// <summary>
/// 应用趋势统计口径。
/// ProcessIo = 进程全部逻辑 I/O(GetProcessIoCounters,含缓存/管道/网络);
/// DiskAttribution = ETW FileIO 请求字节按目标盘归因(含页缓存,Top-N 截断)。
/// </summary>
public enum TrendIoCaliber
{
    ProcessIo,
    DiskAttribution
}

/// <summary>
/// 历史页 ViewModel。聚合三类查询:应用读写趋势曲线、异常事件回溯、日报/周报。
/// 数据源为 SQLite history.db(由 MainViewModel.HistoryStore 提供)。
/// 查询在后台线程执行(SQLite I/O),完成后切回 UI 线程更新绑定集合。
/// </summary>
public partial class HistoryViewModel : ObservableObject, IDisposable
{
    private readonly HistoryStore _store;
    private List<HistoryTrendPoint> _allTrendPoints = new();
    private List<HistoryTrendPoint> _allCompareTrendPoints = new();
    private List<AppDiskTrendPoint> _allAppDiskTrendPoints = new();
    private List<AppDiskTrendPoint> _allEtwComparePoints = new();
    private List<DiskIoMinutePoint> _allDiskTrendPoints = new();
    private List<DiskBreakdownRow> _diskBreakdown = new();
    /// <summary>旧版逻辑卷分钟记录,仅作独立参考,不参与物理主统计。</summary>
    private List<DiskIoMinutePoint> _legacyDiskTrendPoints = new();
    private List<DiskBreakdownRow> _legacyDiskBreakdown = new();
    private List<AppContribution> _processContributions = new();
    private List<AppContribution> _etwContributions = new();
    private AppDiskUnknownTotals _etwUnknownTotals = new();
    private bool _etwHasAnyDataInRange;
    /// <summary>ETW 专属数据是否已按当前区间加载(进程口径查询时跳过,切换口径再补)。</summary>
    private bool _etwDataLoaded;
    private DateTime _etwLoadedFrom;
    private DateTime _etwLoadedTo;
    private DateTime _lastTrendFrom;
    private DateTime _lastTrendTo;
    private string? _lastPrimaryApp;
    private string? _lastCompareApp;
    private int _trendRetentionDays = 90;
    /// <summary>最近一次趋势查询是否失败(与"尚未查询"区分,避免失败后误显示 ETW 开启引导)。</summary>
    private bool _trendQueryFailed;

    /// <summary>
    /// 三类查询各自独立的版本号(P1-3 修复):趋势/异常/日报。
    /// 拆分前三类共用 _queryVersion,任意查询会使另两类结果静默失效。
    /// 现在同类查询 latest-wins,不同类查询互不取消。
    /// </summary>
    private int _trendQueryVersion;
    private int _anomalyQueryVersion;
    private int _reportQueryVersion;
    private int _activationVersion;
    private int _smartSerialsRefreshVersion;
    private bool _hasInitializedTrendRange;

    /// <summary>
    /// R-M9:SMART Tab 数据加载单飞保护。SelectSmartTab + OnPageActivatedAsync 或
    /// OnLoaded + OnPageActivatedAsync 可能双触发,复用同一在途任务只发起一次 SQLite 查询。
    /// </summary>
    private readonly object _ensureSmartDataGate = new();
    private Task? _ensureSmartDataTask;

    private readonly Action<Action> _dispatch;

    /// <summary>首次切页的轻量加载状态;已知应用/磁盘列表在后台读取,UI 先渲染页面。</summary>
    [ObservableProperty]
    private bool _isPageLoading;

    /// <summary>正在重新应用占比盘选项时抑制下拉联动查询,避免重复后台聚合。</summary>
    private bool _isApplyingShareDiskOptions;

    /// <summary>
    /// 忽略此盘回调(MainWindow 注入 MainViewModel.IgnoreSmartDiskAlert,由它完成
    /// 抑制规则写入 + Active 告警 Suppress 落库)。null = 不启用忽略操作(测试/无宿主)。
    /// </summary>
    private readonly Func<string, bool>? _ignoreDiskAlert;

    /// <summary>
    /// 应用选择自动查询 debounce 定时器(WP1):用户选择应用后延迟触发趋势查询,
    /// 避免快速切换时发起多次查询。可在测试中通过 <see cref="AutoQueryEnabled"/> 关闭。
    /// </summary>
    private System.Threading.Timer? _appSelectionDebounceTimer;
    private const int AppSelectionDebounceMs = 300;
    /// <summary>
    /// 是否在选择应用时自动触发趋势查询。默认 true(产品行为);
    /// 测试中设为 false 以避免 timer 干扰同步断言。
    /// </summary>
    internal bool AutoQueryEnabled = true;

    public HistoryViewModel(HistoryStore store, Func<string, bool>? ignoreDiskAlert = null)
        : this(store, action => App.Current?.Dispatcher.Invoke(action), ignoreDiskAlert)
    {
    }

    internal HistoryViewModel(HistoryStore store, Action<Action> dispatch, Func<string, bool>? ignoreDiskAlert = null)
    {
        _store = store;
        _dispatch = dispatch;
        _ignoreDiskAlert = ignoreDiskAlert;
        // 默认查询最近 24 小时
        _trendFrom = DateTime.Now.AddHours(-24);
        _trendTo = DateTime.Now;
        _anomalyFrom = DateTime.Now.AddDays(-7);
        _anomalyTo = DateTime.Now;
        _reportFrom = DateTime.Now.AddDays(-7);
        _reportTo = DateTime.Now.AddDays(-1);

        // 热力图小时表头 0~23(固定,构造时生成一次)
        _heatmapHourLabels = new ObservableCollection<string>(
            Enumerable.Range(0, 24).Select(h => h.ToString()));
    }

    // ============== 应用趋势 ==============

    [ObservableProperty]
    private ObservableCollection<string> _knownApps = new();

    /// <summary>
    /// 应用名 -> exe 路径映射(由 MainViewModel 从运行中进程更新),
    /// 供搜索列表显示应用图标。已退出的历史应用无路径,不显示图标。
    /// </summary>
    private readonly Dictionary<string, string?> _appPathMap = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 应用搜索过滤文本:用户在搜索框输入时实时过滤 KnownApps,
    /// FilteredKnownApps 仅包含匹配的项(含"全部应用")。
    /// </summary>
    [ObservableProperty]
    private string? _appSearchText;

    /// <summary>过滤后的应用列表(供搜索 Popup 绑定),含应用名与图标。</summary>
    public ObservableCollection<AppSearchItem> FilteredKnownApps { get; } = new();

    /// <summary>应用搜索 Popup 是否展开(输入框获焦或输入时展开,选择后关闭)。</summary>
    [ObservableProperty]
    private bool _isAppSearchPopupOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPrimaryTrendApp))]
    [NotifyPropertyChangedFor(nameof(ShowTrendContributions))]
    [NotifyPropertyChangedFor(nameof(SelectedAppDisplay))]
    private string? _selectedApp;

    /// <summary>当前主应用的展示名(哨兵键映射为本地化文案,供 UI 直接绑定)。</summary>
    public string SelectedAppDisplay => HistoryFilterKeys.DisplayAppName(SelectedApp);

    public bool HasPrimaryTrendApp => !HistoryFilterKeys.IsAllApps(SelectedApp);

    /// <summary>对比应用(可选,为空时仅显示主应用)。</summary>
    [ObservableProperty]
    private string? _selectedCompareApp;

    /// <summary>候选对比应用列表(排除"全部应用"和当前主应用,大小写去重)。</summary>
    [ObservableProperty]
    private ObservableCollection<string> _compareApps = new();

    /// <summary>趋势图多系列绑定(非空时 MiniLineChart 使用 Series 模式)。</summary>
    [ObservableProperty]
    private ObservableCollection<MiniSeries> _trendSeries = new();

    /// <summary>是否允许选择对比应用(主应用非"全部应用"且候选列表非空)。</summary>
    [ObservableProperty]
    private bool _canCompareApps;

    /// <summary>是否已选择对比应用(控制动态图例与清空按钮可见性)。</summary>
    [ObservableProperty]
    private bool _hasCompareApp;

    /// <summary>汇总卡片当前代表的主应用标签。</summary>
    [ObservableProperty]
    private string _primaryTrendLabel = HistoryFilterKeys.AllAppsLabel;

    public string PrimaryTrendSummaryLabel => L.Format("History.Trend.AppSummaryLabel", PrimaryTrendLabel);
    public string PrimaryTrendSuffixLabel => L.Format("History.Trend.PrimaryLabelSuffix", PrimaryTrendLabel);

    partial void OnPrimaryTrendLabelChanged(string value)
    {
        OnPropertyChanged(nameof(PrimaryTrendSummaryLabel));
        OnPropertyChanged(nameof(PrimaryTrendSuffixLabel));
    }

    partial void OnSelectedAppChanged(string? value)
    {
        if (HistoryFilterKeys.IsAllAppsKey(value))
        {
            SelectedCompareApp = null;
        }
        RefreshCompareApps();
        if (SelectedCompareApp is not null
            && string.Equals(SelectedCompareApp, value, StringComparison.OrdinalIgnoreCase))
        {
            SelectedCompareApp = null;
        }
        CanCompareApps = CompareApps.Count > 0
            && !HistoryFilterKeys.IsAllAppsKey(value);
        HasCompareApp = SelectedCompareApp is not null;
        PrimaryTrendLabel = HistoryFilterKeys.DisplayAppName(value);
        InvalidateTrendForSelectionChange();
        ScheduleAutoQueryTrend();
    }

    partial void OnSelectedCompareAppChanged(string? value)
    {
        HasCompareApp = value is not null;
        InvalidateTrendForSelectionChange();
    }

    private void InvalidateTrendForSelectionChange()
    {
        ++_trendQueryVersion;
        IsQueryingTrend = false;
        ClearTrendResults(L.Get("History.Trend.SelectionChanged"));
    }

    private void ClearTrendResults(string message, bool queryAttempted = false, bool failed = false)
    {
        TrendReadSeries.Clear();
        TrendWriteSeries.Clear();
        TrendTimestamps.Clear();
        TrendSeries.Clear();
        IsSeriesMode = false;
        _allTrendPoints.Clear();
        _allCompareTrendPoints.Clear();
        _allAppDiskTrendPoints.Clear();
        _allEtwComparePoints.Clear();
        _allDiskTrendPoints.Clear();
        _diskBreakdown.Clear();
        _legacyDiskTrendPoints.Clear();
        _legacyDiskBreakdown.Clear();
        DiskBreakdownRows.Clear();
        _processContributions.Clear();
        _etwContributions.Clear();
        TrendContributions.Clear();
        HasContributions = false;
        TrendContributionCoverageText = string.Empty;
        _etwUnknownTotals = new();
        _etwHasAnyDataInRange = false;
        HasEtwTrendData = false;
        CanExportActiveTrend = false;
        HasTrendData = false;
        HasQueriedTrend = queryAttempted;
        _trendQueryFailed = failed;

        HasDiskTrendData = false;
        DiskTotalReadText = "—";
        DiskTotalWriteText = "—";
        DiskPeakReadText = "—";
        DiskPeakWriteText = "—";
        DiskTrendStatusText = message;
        LegacyDiskStatusText = string.Empty;
        HasLegacyDiskData = false;
        OnPropertyChanged(nameof(CanExportPhysicalTrend));

        TrendPeakReadText = "—";
        TrendPeakWriteText = "—";
        TrendTotalReadText = "—";
        TrendTotalWriteText = "—";
        TrendCaliberStatusText = string.Empty;
        TrendUnknownTargetText = string.Empty;
        TrendStatusText = message;
        ++_shareQueryVersion;
        _shareHasNoEtwSamples = false;
        ShareSegments.Clear();
        HasShareData = false;
        ShareStatusText = string.Empty;
        ++_appDiskHeatmapQueryVersion;
        _heatmapHasNoEtwSamples = false;
        AppDiskHeatmapRows.Clear();
        AppDiskHeatmapDiskLabels.Clear();
        SelectedAppDiskHeatCell = null;
        HasAppDiskHeatmap = false;
        AppDiskHeatmapStatusText = string.Empty;
        OnPropertyChanged(nameof(ShowEtwEnableCtaForTrend));
    }

    /// <summary>
    /// 应用选择变更后延迟自动查询趋势(WP1 debounce)。
    /// 300ms 内多次切换只触发最后一次,避免快速选择时发起多次查询。
    /// 时间范围非法时不触发。测试可通过 <see cref="AutoQueryEnabled"/> 关闭。
    /// </summary>
    private void ScheduleAutoQueryTrend()
    {
        if (!AutoQueryEnabled) return;
        if (_disposed) return;
        _appSelectionDebounceTimer?.Dispose();
        var version = _trendQueryVersion;
        _appSelectionDebounceTimer = new System.Threading.Timer(
            _ =>
            {
                try
                {
                    if (_disposed) return;
                    _dispatch(() =>
                    {
                        try
                        {
                            if (_disposed || version != _trendQueryVersion || TrendFrom >= TrendTo) return;
                            QueryTrend();
                        }
                        catch (InvalidOperationException) { /* dispatcher gone */ }
                        catch (TaskCanceledException) { /* dispatcher shutting down */ }
                    });
                }
                catch (ObjectDisposedException) { /* timer callback after Dispose */ }
                catch (InvalidOperationException) { /* dispatcher shutdown */ }
            },
            null, AppSelectionDebounceMs, System.Threading.Timeout.Infinite);
    }

    partial void OnAppSearchTextChanged(string? value)
    {
        RefreshFilteredKnownApps();
    }

    /// <summary>刷新对比应用候选列表(排除"全部应用"哨兵和当前主应用,大小写去重)。</summary>
    private void RefreshCompareApps()
    {
        CompareApps.Clear();
        if (HistoryFilterKeys.IsAllAppsKey(SelectedApp)) return;
        foreach (var app in KnownApps)
        {
            if (HistoryFilterKeys.IsAllAppsKey(app)) continue;
            if (string.Equals(app, SelectedApp, StringComparison.OrdinalIgnoreCase)) continue;
            if (!CompareApps.Any(a => string.Equals(a, app, StringComparison.OrdinalIgnoreCase)))
                CompareApps.Add(app);
        }
    }

    /// <summary>根据搜索文本刷新 FilteredKnownApps(大小写不敏感包含匹配,匹配展示名)。</summary>
    private void RefreshFilteredKnownApps()
    {
        var search = (AppSearchText ?? string.Empty).Trim();
        FilteredKnownApps.Clear();
        foreach (var app in KnownApps)
        {
            var display = HistoryFilterKeys.DisplayAppName(app);
            if (string.IsNullOrEmpty(search)
                || display.Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                var icon = GetAppIcon(app);
                FilteredKnownApps.Add(new AppSearchItem(app, display, icon));
            }
        }
    }

    /// <summary>获取应用图标:优先从运行中进程路径提取,找不到返回 null。</summary>
    private ImageSource? GetAppIcon(string appName)
    {
        if (_appPathMap.TryGetValue(appName, out var path) && !string.IsNullOrWhiteSpace(path))
        {
            return Services.AppIconCache.GetIcon(path);
        }
        return null;
    }

    /// <summary>
    /// 由 MainViewModel 调用:更新应用名 -> exe 路径映射(从运行中进程获取),
    /// 使搜索列表能显示运行中应用的图标。
    /// </summary>
    public void UpdateAppPathMap(IReadOnlyDictionary<string, string?> pathMap)
    {
        _appPathMap.Clear();
        foreach (var (name, path) in pathMap)
        {
            _appPathMap[name] = path;
        }
    }

    /// <summary>热力图小时表头(0~23)。</summary>
    [ObservableProperty]
    private ObservableCollection<string> _heatmapHourLabels = new();

    /// <summary>热力图行集合(每行 = 一个日期 + 24 个单元格 + 归一化值)。</summary>
    [ObservableProperty]
    private ObservableCollection<HeatmapRow> _heatmapRows = new();

    /// <summary>是否存在热力图数据(控制卡片可见性)。</summary>
    [ObservableProperty]
    private bool _hasHeatmap;

    /// <summary>当前选中的热力图单元格(供明细面板绑定)。null 时不显示明细。</summary>
    [ObservableProperty]
    private HeatCell? _selectedHeatCell;

    /// <summary>是否已选中热力图单元格(控制明细面板可见性)。</summary>
    [ObservableProperty]
    private bool _hasSelectedHeatCell;

    partial void OnSelectedHeatCellChanged(HeatCell? value)
        => HasSelectedHeatCell = value is not null;

    /// <summary>选中热力图单元格:更新 SelectedHeatCell 并显示明细。</summary>
    [RelayCommand]
    public void SelectHeatCell(HeatCell? cell)
    {
        SelectedHeatCell = cell;
    }

    /// <summary>清除热力图单元格选择:隐藏明细面板。</summary>
    [RelayCommand]
    public void ClearSelectedHeatCell()
    {
        SelectedHeatCell = null;
    }

    /// <summary>日报/周报视图切换:"Daily"(日报) 或 "Weekly"(周报)。</summary>
    [ObservableProperty]
    private string _reportViewMode = "Daily";

    /// <summary>区间读写量 Top 5 应用条形图数据(日报页)。</summary>
    [ObservableProperty]
    private ObservableCollection<TopAppBarRow> _topAppBars = new();

    /// <summary>是否存在区间 Top 应用数据(控制条形图卡片可见性)。</summary>
    [ObservableProperty]
    private bool _hasTopAppBars;

    /// <summary>切换应用查询范围。搜索、贡献排行和返回全部应用共用此入口。</summary>
    [RelayCommand]
    public void SelectApp(string? appName)
    {
        if (string.IsNullOrEmpty(appName)) return;
        SelectedApp = appName;
        QueryTrend();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExportPhysicalTrend))]
    private DateTime _trendFrom;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExportPhysicalTrend))]
    private DateTime _trendTo;

    [ObservableProperty]
    private bool _hasPendingTrendRange;

    partial void OnTrendFromChanged(DateTime value) => InvalidateTrendRange();

    partial void OnTrendToChanged(DateTime value) => InvalidateTrendRange();

    private void InvalidateTrendRange()
    {
        if (HasPendingTrendRange) return;
        HasPendingTrendRange = true;
        ++_trendQueryVersion;
        IsQueryingTrend = false;
        ClearTrendResults(L.Get("History.Trend.RangeChanged"));
    }

    /// <summary>趋势曲线写入速度序列(绑定 MiniLineChart.WriteValues)。</summary>
    [ObservableProperty]
    private ObservableCollection<double> _trendWriteSeries = new();

    /// <summary>趋势曲线读取速度序列(绑定 MiniLineChart.ReadValues)。</summary>
    [ObservableProperty]
    private ObservableCollection<double> _trendReadSeries = new();

    /// <summary>趋势曲线每点时间戳(绑定 MiniLineChart.Timestamps,供悬停 tooltip 显示时间)。</summary>
    [ObservableProperty]
    private ObservableCollection<DateTime> _trendTimestamps = new();

    [ObservableProperty]
    private string _trendStatusText = L.Get("History.Trend.InitialStatus");

    [ObservableProperty]
    private bool _hasTrendData;

    /// <summary>WP7-R2(T10/H1):趋势查询是否已发起。未发起时空态显示"引导查询"而非"暂无数据"。</summary>
    [ObservableProperty]
    private bool _hasQueriedTrend;

    /// <summary>应用趋势查询是否进行中(供 UI 按钮显示加载态)。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEtwEnableCtaForTrend))]
    [NotifyPropertyChangedFor(nameof(CanExportPhysicalTrend))]
    private bool _isQueryingTrend;

    /// <summary>
    /// 应用层统计口径。默认进程 I/O(始终可用);按盘归因需 ETW 数据,由用户手动切换。
    /// </summary>
    [ObservableProperty]
    private TrendIoCaliber _trendCaliber = TrendIoCaliber.ProcessIo;

    /// <summary>是否在趋势图上叠加应用线(物理盘线始终作为主体保留;默认不叠加,由用户主动打开)。</summary>
    [ObservableProperty]
    private bool _showAppOverlay;

    /// <summary>趋势图是否使用多序列 Series 模式(磁盘+应用);false 时沿用经典单/双应用绑定。</summary>
    [ObservableProperty]
    private bool _isSeriesMode;

    /// <summary>进程口径按钮绑定(忽略取消选中,只处理选中)。</summary>
    public bool IsProcessCaliber
    {
        get => TrendCaliber == TrendIoCaliber.ProcessIo;
        set
        {
            if (value && TrendCaliber != TrendIoCaliber.ProcessIo)
                TrendCaliber = TrendIoCaliber.ProcessIo;
        }
    }

    /// <summary>按盘归因口径按钮绑定(忽略取消选中,只处理选中)。</summary>
    public bool IsDiskAttributionCaliber
    {
        get => TrendCaliber == TrendIoCaliber.DiskAttribution;
        set
        {
            if (value && TrendCaliber != TrendIoCaliber.DiskAttribution)
                TrendCaliber = TrendIoCaliber.DiskAttribution;
        }
    }

    partial void OnTrendCaliberChanged(TrendIoCaliber value)
    {
        OnPropertyChanged(nameof(IsProcessCaliber));
        OnPropertyChanged(nameof(IsDiskAttributionCaliber));
        OnPropertyChanged(nameof(ShowEtwEnableCtaForTrend));
        bool isEtw = value == TrendIoCaliber.DiskAttribution;
        TrendPeakReadLabel = isEtw
            ? L.Get("History.Trend.PeakRead.Etw")
            : L.Get("History.Trend.PeakRead.Process");
        TrendPeakWriteLabel = isEtw
            ? L.Get("History.Trend.PeakWrite.Etw")
            : L.Get("History.Trend.PeakWrite.Process");
        TrendTotalReadLabel = isEtw
            ? L.Get("History.Trend.TotalRead.Etw")
            : L.Get("History.Trend.TotalRead.Process");
        TrendTotalWriteLabel = isEtw
            ? L.Get("History.Trend.TotalWrite.Etw")
            : L.Get("History.Trend.TotalWrite.Process");
        if (HasPendingTrendRange)
        {
            QueryTrend();
            return;
        }
        // ETW 专属数据默认不预查:切到按盘归因且当前区间尚未加载时补查。
        if (isEtw && HasQueriedTrend && !_trendQueryFailed && !IsQueryingTrend
            && !(_etwDataLoaded && _etwLoadedFrom == _lastTrendFrom && _etwLoadedTo == _lastTrendTo))
        {
            _ = LoadEtwCaliberAsync();
            return;
        }
        RebuildActiveTrendPresentation();
    }

    partial void OnShowAppOverlayChanged(bool value) => RebuildTrendChart();

    partial void OnHasQueriedTrendChanged(bool value) =>
        OnPropertyChanged(nameof(ShowEtwEnableCtaForTrend));

    /// <summary>按盘明细行(盘符/读/写/峰值)。</summary>
    [ObservableProperty]
    private ObservableCollection<DiskBreakdownRowVm> _diskBreakdownRows = new();

    [ObservableProperty]
    private string _diskTotalReadText = "—";

    [ObservableProperty]
    private string _diskTotalWriteText = "—";

    [ObservableProperty]
    private string _diskPeakReadText = "—";

    [ObservableProperty]
    private string _diskPeakWriteText = "—";

    /// <summary>逻辑盘区数据状态(无数据/数据源说明)。</summary>
    [ObservableProperty]
    private string _diskTrendStatusText = L.Get("History.Trend.DiskInitialStatus");

    /// <summary>物理盘主区是否有分钟数据。</summary>
    [ObservableProperty]
    private bool _hasDiskTrendData;

    /// <summary>旧卷参考是否有数据(独立于物理主区)。</summary>
    [ObservableProperty]
    private bool _hasLegacyDiskData;

    /// <summary>旧卷参考说明(卷/盘符逻辑计数,不补进物理主统计)。</summary>
    [ObservableProperty]
    private string _legacyDiskStatusText = string.Empty;

    /// <summary>应用层当前口径的数据源说明(进程/按盘归因,含覆盖限制)。</summary>
    [ObservableProperty]
    private string _trendCaliberStatusText = string.Empty;

    /// <summary>按盘归因口径的未识别目标盘说明;进程口径为空。</summary>
    [ObservableProperty]
    private string _trendUnknownTargetText = string.Empty;

    /// <summary>当前范围是否有任意 ETW 按盘归因数据(含 unknown 目标盘,供切换提示/CTA)。</summary>
    [ObservableProperty]
    private bool _hasEtwTrendData;

    /// <summary>当前口径是否有可导出的应用趋势点(导出按钮可见性)。</summary>
    [ObservableProperty]
    private bool _canExportActiveTrend;

    /// <summary>
    /// 高级精准定位(ETW)当前是否启用。由宿主在启动与设置保存后同步,
    /// 用于区分"功能未开启"与"已开启但区间无样本/只有未识别目标盘"。
    /// </summary>
    [ObservableProperty]
    private bool _isAdvancedAttributionEnabled;

    partial void OnIsAdvancedAttributionEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEtwEnableCtaForTrend));
        if (_shareHasNoEtwSamples)
            ShareStatusText = EtwNoSamplesStatusText;
        if (_heatmapHasNoEtwSamples)
            AppDiskHeatmapStatusText = EtwNoSamplesStatusText;
    }

    private static string EtwEnablePrompt => L.Get("History.Trend.EtwEnablePrompt");

    private string EtwNoSamplesStatusText => IsAdvancedAttributionEnabled
        ? L.Get("History.Trend.EtwNoSamples")
        : EtwEnablePrompt;

    /// <summary>单应用模式下磁盘区的范围提示。</summary>
    [ObservableProperty]
    private string _trendDiskScopeText = L.Get("History.Trend.DiskScope.System");

    /// <summary>应用区峰值标签(进程=采样峰值,ETW=最高分钟均速)。</summary>
    [ObservableProperty]
    private string _trendPeakReadLabel = L.Get("History.Trend.PeakRead.Process");

    [ObservableProperty]
    private string _trendPeakWriteLabel = L.Get("History.Trend.PeakWrite.Process");

    [ObservableProperty]
    private string _trendTotalReadLabel = L.Get("History.Trend.TotalRead.Process");

    [ObservableProperty]
    private string _trendTotalWriteLabel = L.Get("History.Trend.TotalWrite.Process");

    /// <summary>按盘归因口径无数据且已查询时显示"开启高级精准定位"入口。</summary>
    public bool ShowEtwEnableCtaForTrend =>
        HasQueriedTrend
        && !IsQueryingTrend
        && !_trendQueryFailed
        && TrendCaliber == TrendIoCaliber.DiskAttribution
        && !HasEtwTrendData
        && !IsAdvancedAttributionEnabled;

    /// <summary>趋势区间峰值读取速度(汇总)。</summary>
    [ObservableProperty]
    private string _trendPeakReadText = "—";

    /// <summary>趋势区间峰值写入速度(汇总)。</summary>
    [ObservableProperty]
    private string _trendPeakWriteText = "—";

    /// <summary>趋势区间累计读取字节(汇总)。</summary>
    [ObservableProperty]
    private string _trendTotalReadText = "—";

    /// <summary>趋势区间累计写入字节(汇总)。</summary>
    [ObservableProperty]
    private string _trendTotalWriteText = "—";

    // ===== 贡献排行 =====
    [ObservableProperty]
    private ObservableCollection<AppContributionRow> _trendContributions = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTrendContributions))]
    private bool _hasContributions;

    public bool ShowTrendContributions => HasContributions || HasPrimaryTrendApp;

    /// <summary>由宿主注入分钟明细保留天数,用于趋势页保留期提示。</summary>
    public void SetTrendRetentionDays(int days) => _trendRetentionDays = Math.Clamp(days, 1, 3650);

    [RelayCommand]
    public void RefreshKnownApps()
    {
        var (apps, disks) = QueryKnownAppFilters();
        ApplyKnownAppFilters(apps, disks);
    }

    /// <summary>
    /// 页面激活入口:先在 UI 线程显示加载态,应用名/磁盘筛选列表在后台读取;
    /// UI 线程只应用当前激活版本的结果,旧切页结果不覆盖新页面。
    /// </summary>
    public async Task ActivatePageAsync()
    {
        if (_disposed) return;
        var version = ++_activationVersion;
        IsPageLoading = true;
        try
        {
            var (apps, disks) = await Task.Run(QueryKnownAppFilters).ConfigureAwait(false);
            if (_disposed || version != _activationVersion) return;
            _dispatch(() =>
            {
                if (_disposed || version != _activationVersion) return;
                // 首次进入历史页时以当前时间生成默认区间:构造函数里的 Now 只代表启动时刻,
                // 托盘运行越久,首次查询截止越旧。之后保留用户主动选择的范围。
                if (!_hasInitializedTrendRange)
                {
                    _hasInitializedTrendRange = true;
                    var now = DateTime.Now;
                    TrendFrom = now.AddHours(-24);
                    TrendTo = now;
                }
                var hadSelection = !string.IsNullOrEmpty(SelectedApp);
                ApplyKnownAppFilters(apps, disks);
                // 如果此前已有选择但还没发起趋势查询,补一次;首次选择由自动查询逻辑处理。
                if (hadSelection && !HasQueriedTrend && !IsQueryingTrend)
                {
                    QueryTrend();
                }
            });
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "HistoryViewModel.ActivatePageAsync");
        }
        finally
        {
            if (!_disposed && version == _activationVersion)
            {
                try
                {
                    _dispatch(() =>
                    {
                        if (!_disposed && version == _activationVersion)
                        {
                            IsPageLoading = false;
                        }
                    });
                }
                catch (InvalidOperationException) { /* dispatcher gone */ }
                catch (TaskCanceledException) { /* dispatcher shutting down */ }
            }
        }
    }

    private (List<string> Apps, List<string> Disks) QueryKnownAppFilters()
        => (_store.ListKnownApps(), _store.ListKnownDisks());

    private void ApplyKnownAppFilters(IReadOnlyList<string> apps, IReadOnlyList<string> disks)
    {
        KnownApps.Clear();
        // "全部应用"哨兵作为第一项,查询侧把它折算成聚合查询
        KnownApps.Add(HistoryFilterKeys.AllApps);
        foreach (var a in apps) KnownApps.Add(a);
        if (KnownApps.Count > 0 && string.IsNullOrEmpty(SelectedApp))
        {
            SelectedApp = HistoryFilterKeys.AllApps;
        }
        // 同步刷新过滤列表(搜索框为空时等于全量)
        RefreshFilteredKnownApps();

        // 同步刷新对比应用候选列表,并清除已不存在的对比应用
        RefreshCompareApps();
        if (SelectedCompareApp is not null
            && !CompareApps.Any(app => string.Equals(
                app, SelectedCompareApp, StringComparison.OrdinalIgnoreCase)))
        {
            SelectedCompareApp = null;
        }

        // 同步刷新磁盘下拉(异常回溯筛选用)
        KnownDisks.Clear();
        KnownDisks.Add(new LocalizedOption(HistoryFilterKeys.AllDisks, HistoryFilterKeys.AllDisksLabel));
        foreach (var d in disks) KnownDisks.Add(new LocalizedOption(d, d));
        if (KnownDisks.Count > 0 && string.IsNullOrEmpty(SelectedDisk))
        {
            SelectedDisk = HistoryFilterKeys.AllDisks;
        }
    }

    /// <summary>快捷设置趋势查询时间范围(按钮触发)。</summary>
    [RelayCommand]
    public void SetTrendRange(string range)
    {
        var now = DateTime.Now;
        switch (range)
        {
            case "1h":
                TrendFrom = now.AddHours(-1);
                TrendTo = now;
                break;
            case "24h":
                TrendFrom = now.AddHours(-24);
                TrendTo = now;
                break;
            case "7d":
                TrendFrom = now.AddDays(-7);
                TrendTo = now;
                break;
            case "today":
                TrendFrom = now.Date;
                TrendTo = now;
                break;
            case "yesterday":
                TrendFrom = now.Date.AddDays(-1);
                TrendTo = now.Date.AddTicks(-1);
                break;
        }
        QueryTrend();
    }

    [RelayCommand]
    public void QueryTrend()
    {
        _appSelectionDebounceTimer?.Dispose();
        _appSelectionDebounceTimer = null;
        HasPendingTrendRange = false;
        // latest-wins: 不拒绝新查询; _trendQueryVersion 保证旧回调被丢弃
        var primaryApp = HistoryFilterKeys.IsAllAppsKey(SelectedApp) ? null : SelectedApp;
        var compareApp = SelectedCompareApp;
        var from = TrendFrom;
        var to = TrendTo;
        if (from >= to)
        {
            _trendQueryVersion++;
            IsQueryingTrend = false;
            ClearTrendResults(
                from > to ? L.Get("History.Error.StartAfterEnd") : L.Get("History.Error.SameStartEnd"),
                failed: true);
            return;
        }
        var etwCaliber = TrendCaliber == TrendIoCaliber.DiskAttribution;
        var trendTask = QueryTrendAsync(primaryApp, compareApp, from, to, includeEnd: false);
        _ = QueryDeferredAggregatesAsync(trendTask, _trendQueryVersion, etwCaliber);
    }

    /// <summary>
    /// 首屏趋势查询完成后才发起占比条与热力图聚合:两者是滚动后才可见的次级数据,
    /// 提前发起会与首屏查询争用 HistoryStore 的唯一连接,拖慢物理盘摘要。
    /// 默认进程口径不查询 ETW 专属聚合;若查询期间切到按盘归因,再按需补查。
    /// </summary>
    internal async Task QueryDeferredAggregatesAsync(Task trendTask, int version, bool etwLoaded)
    {
        try
        {
            await trendTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "HistoryViewModel.QueryDeferredAggregatesAsync");
            return;
        }
        if (version != _trendQueryVersion || _trendQueryFailed) return;
        if (TrendCaliber != TrendIoCaliber.DiskAttribution) return;
        if (!etwLoaded)
        {
            await LoadEtwCaliberAsync();
            return;
        }
        QueryAppShares();
        QueryAppDiskHeatmap();
    }

    /// <summary>
    /// 按需加载按盘归因(ETW)专属数据:进程口径查询时不预查,切换口径时再补。
    /// 与趋势查询共享 latest-wins 版本号,范围变化后旧任务在关键节点前退出。
    /// </summary>
    internal async Task LoadEtwCaliberAsync()
    {
        if (_disposed || HasPendingTrendRange) return;
        // 按"最近一次已查询"的应用与区间加载,避免表单已编辑但未查询时口径数据与图表错位。
        var hasLastQuery = HasQueriedTrend;
        var primaryApp = hasLastQuery
            ? _lastPrimaryApp
            : HistoryFilterKeys.IsAllAppsKey(SelectedApp) ? null : SelectedApp;
        var compareApp = hasLastQuery ? _lastCompareApp : SelectedCompareApp;
        var from = hasLastQuery ? _lastTrendFrom : TrendFrom;
        var to = hasLastQuery ? _lastTrendTo : TrendTo;
        if (from > to) return;
        var queryEnd = from < to ? GetTrendQueryEnd(to, includeEnd: false) : to;
        var myVersion = ++_trendQueryVersion;
        // 新一轮按盘归因加载开始后,上一轮占比/热力图任务即使已发出也不再应用。
        ++_shareQueryVersion;
        ++_appDiskHeatmapQueryVersion;
        _etwShareCache = null;
        IsQueryingTrend = true;
        if (!HasEtwTrendData) TrendStatusText = L.Get("History.Trend.QueryingEtw");
        try
        {
            var result = await Task.Run(() =>
            {
                var hasAny = _store.QueryAppDiskHasAnyData(from, queryEnd);
                if (!hasAny)
                {
                    return new EtwCaliberSnapshot(
                        false,
                        new List<AppDiskTrendPoint>(),
                        new List<AppDiskTrendPoint>(),
                        new AppDiskUnknownTotals(),
                        new List<AppDiskShare>(),
                        Array.Empty<string>());
                }

                var points = _store.QueryAppDiskTrend(from, queryEnd, primaryApp);
                var comparePoints = compareApp is not null
                    ? _store.QueryAppDiskTrend(from, queryEnd, compareApp)
                    : new List<AppDiskTrendPoint>();
                var unknown = _store.QueryAppDiskUnknownTotals(from, queryEnd, primaryApp);
                var shares = _store.QueryAppDiskShares(from, queryEnd, diskId: null, excludeUnknownDisk: true);
                IReadOnlyList<string> disks;
                try
                {
                    disks = _store.ListAppDiskTargetVolumes(from, queryEnd);
                }
                catch
                {
                    disks = Array.Empty<string>();
                }
                return new EtwCaliberSnapshot(true, points, comparePoints, unknown, shares, disks);
            }).ConfigureAwait(false);

            var contributions = result.Shares.Select(s => new AppContribution
            {
                AppName = s.AppName,
                TotalRead = s.ReadBytes,
                TotalWrite = s.WriteBytes
            }).ToList();

            try
            {
                _dispatch(() =>
                {
                    if (myVersion != _trendQueryVersion) return;
                    _allAppDiskTrendPoints = result.Points.ToList();
                    _allEtwComparePoints = result.ComparePoints.ToList();
                    _etwUnknownTotals = result.Unknown;
                    _etwHasAnyDataInRange = result.HasAny;
                    _etwContributions = contributions;
                    _etwDataLoaded = true;
                    _etwLoadedFrom = from;
                    _etwLoadedTo = to;
                    _etwShareCache = new EtwShareCache(from, queryEnd, result.Shares, result.HasAny);
                    ApplyShareDisks(result.Disks);
                    RebuildActiveTrendPresentation();
                });
            }
            catch (InvalidOperationException) { return; }
            catch (TaskCanceledException) { return; }

            // 占比条/热力图在趋势点落 UI 后再发,避免与上面的按盘聚合争用共享连接。
            if (myVersion == _trendQueryVersion && TrendCaliber == TrendIoCaliber.DiskAttribution)
            {
                QueryAppShares();
                QueryAppDiskHeatmap();
            }
        }
        catch (Exception ex)
        {
            if (myVersion == _trendQueryVersion)
            {
                ErrorLogger.Log(ex, "HistoryViewModel.LoadEtwCaliberAsync");
                SafeDispatch(() =>
                {
                    if (myVersion == _trendQueryVersion)
                    {
                        TrendStatusText = L.Get("History.Trend.EtwLoadFailed");
                    }
                });
            }
        }
        finally
        {
            if (myVersion == _trendQueryVersion)
            {
                SafeDispatch(() =>
                {
                    if (myVersion == _trendQueryVersion) IsQueryingTrend = false;
                });
            }
        }
    }

    private sealed record EtwCaliberSnapshot(
        bool HasAny,
        List<AppDiskTrendPoint> Points,
        List<AppDiskTrendPoint> ComparePoints,
        AppDiskUnknownTotals Unknown,
        List<AppDiskShare> Shares,
        IReadOnlyList<string> Disks);

    // HistoryStore 的分钟查询包含上界；页面的结束时间是区间的停止位置。
    private static DateTime GetTrendQueryEnd(DateTime to, bool includeEnd) =>
        includeEnd ? to : to.AddTicks(-1);

    internal async Task QueryTrendAsync(string? primaryApp, string? compareApp, DateTime from, DateTime to, bool includeEnd = true)
    {
        HasPendingTrendRange = false;
        IsQueryingTrend = true;
        HasQueriedTrend = true; // WP7-R2(T10):趋势查询已发起
        if (!HasDiskTrendData) DiskTrendStatusText = L.Get("History.Trend.QueryingDisk");
        if (!HasTrendData) TrendStatusText = L.Get("History.Trend.QueryingApp");
        var myVersion = ++_trendQueryVersion;
        // 新范围查询开始后,上一轮占比/热力图任务即使已发出也不再应用。
        ++_shareQueryVersion;
        ++_appDiskHeatmapQueryVersion;
        _etwShareCache = null;
        var queryEnd = GetTrendQueryEnd(to, includeEnd);
        var includeEtwInPrimary = TrendCaliber == TrendIoCaliber.DiskAttribution;
        try
        {
            await Task.Run(() =>
            {
                // 首屏只取可见的物理盘摘要与应用趋势,先把结果交给 UI;
                // 贡献排行、ETW、旧卷参考和占比盘列表随后在同一后台任务中补齐。
                // primaryApp=null 表示"全部应用"聚合查询,HistoryTrendQuery.AppName=null 即全应用汇总
                var processPoints = _store.QueryTrend(new HistoryTrendQuery { AppName = primaryApp, From = from, To = queryEnd }, throwOnError: true);
                var compareProcessPoints = compareApp is not null
                    ? _store.QueryTrend(new HistoryTrendQuery { AppName = compareApp, From = from, To = queryEnd }, throwOnError: true)
                    : new List<HistoryTrendPoint>();

                // 主设备口径:Windows 物理盘分钟账本。范围按本地起止转 UTC 半开区间。
                var physicalFromUtc = from.ToUniversalTime();
                // 物理表以整分钟为键:包含上界时把结束分钟整体纳入,半开区间结束在下一分钟。
                var physicalToUtc = includeEnd ? to.AddMinutes(1).ToUniversalTime() : to.ToUniversalTime();
                var physical = _store.QueryPhysicalDiskHistory(new PhysicalDiskHistoryFilter(
                    FromUtc: physicalFromUtc, ToUtcExclusive: physicalToUtc));
                var diskPoints = physical.Trend
                    .Select(p => new DiskIoMinutePoint
                    {
                        // 保留 UTC:图表对齐按 UTC 去重,显示层再转本地,避免夏令时回拨互相覆盖。
                        Timestamp = p.Timestamp,
                        ReadBytes = p.ReadBytes,
                        WriteBytes = p.WriteBytes,
                        PeakReadBps = p.PeakReadBps,
                        PeakWriteBps = p.PeakWriteBps
                    })
                    .ToList();
                var diskBreakdown = physical.Disks
                    .Select(d => new DiskBreakdownRow
                    {
                        DiskId = d.Label,
                        ReadBytes = d.ReadBytes,
                        WriteBytes = d.WriteBytes,
                        PeakReadBps = d.PeakReadBps,
                        PeakWriteBps = d.PeakWriteBps
                    })
                    .ToList();

                List<AppDiskTrendPoint>? etwPointsPrimary = null;
                List<AppDiskTrendPoint>? etwComparePointsPrimary = null;
                AppDiskUnknownTotals? etwUnknownPrimary = null;
                if (includeEtwInPrimary)
                {
                    etwPointsPrimary = _store.QueryAppDiskTrend(from, queryEnd, primaryApp);
                    etwComparePointsPrimary = compareApp is not null
                        ? _store.QueryAppDiskTrend(from, queryEnd, compareApp)
                        : new List<AppDiskTrendPoint>();
                    etwUnknownPrimary = _store.QueryAppDiskUnknownTotals(from, queryEnd, primaryApp);
                }

                // dispatch-shutdown exceptions caught silently — window gone, not a DB failure
                try
                {
                    _dispatch(() =>
                    {
                        if (myVersion != _trendQueryVersion) return;

                        _allTrendPoints = processPoints.ToList();
                        _allCompareTrendPoints = compareProcessPoints.ToList();
                        _allDiskTrendPoints = diskPoints;
                        _diskBreakdown = diskBreakdown;
                        // 旧卷参考属于次级数据;新范围首屏不沿用上一范围的值。
                        _legacyDiskTrendPoints = new List<DiskIoMinutePoint>();
                        _legacyDiskBreakdown = new List<DiskBreakdownRow>();
                        if (etwPointsPrimary is not null) _allAppDiskTrendPoints = etwPointsPrimary.ToList();
                        if (etwComparePointsPrimary is not null) _allEtwComparePoints = etwComparePointsPrimary.ToList();
                        if (etwUnknownPrimary is not null) _etwUnknownTotals = etwUnknownPrimary;
                        if (!includeEtwInPrimary)
                        {
                            // 进程口径不预查 ETW;清掉上一区间的按盘归因,避免切换口径时短暂显示旧数据。
                            _allAppDiskTrendPoints = new List<AppDiskTrendPoint>();
                            _allEtwComparePoints = new List<AppDiskTrendPoint>();
                            _etwUnknownTotals = new AppDiskUnknownTotals();
                            _etwContributions = new List<AppContribution>();
                            _etwHasAnyDataInRange = false;
                        }
                        _etwDataLoaded = includeEtwInPrimary;
                        _etwLoadedFrom = from;
                        _etwLoadedTo = to;
                        _lastTrendFrom = from;
                        _lastTrendTo = to;
                        _lastPrimaryApp = primaryApp;
                        _lastCompareApp = compareApp;
                        _trendQueryFailed = false;
                        OnPropertyChanged(nameof(CanExportPhysicalTrend));

                        RebuildDiskPresentation();
                        RebuildActiveTrendPresentation(rebuildContributions: false);
                    });
                }
                catch (InvalidOperationException) { return; /* window/Dispatcher shutdown */ }
                catch (TaskCanceledException) { return; /* cancellation */ }

                // 次级数据失败不覆盖已显示的首屏结果。
                try
                {
                    if (myVersion != _trendQueryVersion) return;
                    var processContributions = _store.QueryAppContributions(from, queryEnd, throwOnError: true);

                    // 旧卷记录独立查询,只作参考显示。
                    var legacyDiskPoints = _store.QueryDiskMinuteTrend(from, queryEnd);
                    var legacyDiskBreakdown = _store.QueryDiskBreakdown(from, queryEnd);

                    var etwHasAny = false;
                    var etwPoints = new List<AppDiskTrendPoint>();
                    var etwComparePoints = new List<AppDiskTrendPoint>();
                    var etwShares = new List<AppDiskShare>();
                    var etwUnknown = new AppDiskUnknownTotals();
                    IReadOnlyList<string> shareDisks = Array.Empty<string>();
                    if (includeEtwInPrimary && myVersion == _trendQueryVersion)
                    {
                        // 只有按盘归因口径才查 ETW 专属聚合;进程口径下这些区域不可见。
                        etwHasAny = _store.QueryAppDiskHasAnyData(from, queryEnd);
                        etwPoints = etwPointsPrimary ?? new List<AppDiskTrendPoint>();
                        etwComparePoints = etwComparePointsPrimary ?? new List<AppDiskTrendPoint>();
                        etwUnknown = etwUnknownPrimary ?? new AppDiskUnknownTotals();
                        etwShares = etwHasAny
                            ? _store.QueryAppDiskShares(from, queryEnd, diskId: null, excludeUnknownDisk: true)
                            : new List<AppDiskShare>();
                        try
                        {
                            shareDisks = from < queryEnd
                                ? _store.ListAppDiskTargetVolumes(from, queryEnd)
                                : _store.ListKnownDisks();
                        }
                        catch
                        {
                            shareDisks = Array.Empty<string>();
                        }
                    }
                    var etwContributions = etwShares.Select(s => new AppContribution
                    {
                        AppName = s.AppName,
                        TotalRead = s.ReadBytes,
                        TotalWrite = s.WriteBytes
                    }).ToList();

                    if (myVersion != _trendQueryVersion) return;
                    try
                    {
                        _dispatch(() =>
                        {
                            if (myVersion != _trendQueryVersion) return;

                            _processContributions = processContributions;
                            _legacyDiskTrendPoints = legacyDiskPoints;
                            _legacyDiskBreakdown = legacyDiskBreakdown;
                            if (includeEtwInPrimary)
                            {
                                _allAppDiskTrendPoints = etwPoints.ToList();
                                _allEtwComparePoints = etwComparePoints.ToList();
                                _etwContributions = etwContributions;
                                _etwUnknownTotals = etwUnknown;
                                _etwHasAnyDataInRange = etwHasAny;
                                _etwDataLoaded = true;
                                _etwShareCache = new EtwShareCache(from, queryEnd, etwShares, etwHasAny);
                                ApplyShareDisks(shareDisks);
                            }

                            RebuildDiskPresentation();
                            RebuildActiveTrendPresentation();
                        });
                    }
                    catch (InvalidOperationException) { /* window/Dispatcher shutdown */ }
                    catch (TaskCanceledException) { /* cancellation */ }
                }
                catch (Exception ex)
                {
                    ErrorLogger.Log(ex, "HistoryViewModel.QueryTrendAsync.Secondary");
                }
            });
        }
        catch (Exception ex)
        {
            if (myVersion == _trendQueryVersion)
            {
                ErrorLogger.Log(ex, "HistoryViewModel.QueryTrendAsync");
                SafeDispatch(() =>
                {
                    if (myVersion == _trendQueryVersion) // re-check inside dispatch
                    {
                        ClearTrendResults(L.Get("History.Error.QueryFailed"), queryAttempted: true, failed: true);
                    }
                });
            }
        }
        finally
        {
            if (myVersion == _trendQueryVersion)
                SafeDispatch(() => { if (myVersion == _trendQueryVersion) IsQueryingTrend = false; });
        }
    }

    /// <summary>
    /// 统一趋势点视图。进程点带峰值列,ETW 点没有峰值列(峰值走分钟均值)。
    /// </summary>
    private readonly record struct TrendPointView(
        DateTime Timestamp, long ReadBytes, long WriteBytes, long PeakReadBps, long PeakWriteBps)
    {
        /// <summary>
        /// 对齐键统一用 UTC:物理点保留 UTC 原始时刻,旧应用点按本地墙钟换算,
        /// 夏令时回拨时两个同名本地分钟不会在字典里互相覆盖。
        /// </summary>
        public DateTime UtcKey => Timestamp.Kind switch
        {
            DateTimeKind.Utc => Timestamp,
            DateTimeKind.Local => Timestamp.ToUniversalTime(),
            _ => DateTime.SpecifyKind(Timestamp, DateTimeKind.Local).ToUniversalTime()
        };
    }

    private static List<TrendPointView> ToTrendViews(List<HistoryTrendPoint> points)
        => points.Select(p => new TrendPointView(p.Timestamp, p.ReadBytes, p.WriteBytes, p.PeakReadBps, p.PeakWriteBps)).ToList();

    private static List<TrendPointView> ToTrendViews(List<AppDiskTrendPoint> points)
        => points.Select(p => new TrendPointView(p.Timestamp, p.ReadBytes, p.WriteBytes, 0, 0)).ToList();

    private static List<TrendPointView> ToTrendViews(List<DiskIoMinutePoint> points)
        => points.Select(p => new TrendPointView(p.Timestamp, p.ReadBytes, p.WriteBytes, p.PeakReadBps, p.PeakWriteBps)).ToList();

    /// <summary>带来源信息的趋势序列,用于按时间并集对齐后构造 MiniSeries。</summary>
    private readonly record struct TimedSeries(string Label, string ColorKey, List<TrendPointView> Points);

    /// <summary>
    /// 对齐各来源时间戳。所有来源一起缺测时，只在缺口起点插入一个 NaN，保留断线且无需补全每个分钟。
    /// </summary>
    private static List<MiniSeries> AlignMiniSeries(IReadOnlyList<TimedSeries> series)
    {
        var recordedTimestamps = series
            .SelectMany(s => s.Points.Select(p => p.UtcKey))
            .Distinct()
            .OrderBy(t => t);
        var timestamps = InsertMinuteGapMarkers(recordedTimestamps).ToList();

        var result = new List<MiniSeries>(series.Count);
        foreach (var s in series)
        {
            var byTime = new Dictionary<DateTime, TrendPointView>();
            foreach (var p in s.Points) byTime[p.UtcKey] = p;

            var read = new List<double>(timestamps.Count);
            var write = new List<double>(timestamps.Count);
            foreach (var t in timestamps)
            {
                if (byTime.TryGetValue(t, out var p))
                {
                    read.Add(p.ReadBytes / 60.0);
                    write.Add(p.WriteBytes / 60.0);
                }
                else
                {
                    read.Add(double.NaN);
                    write.Add(double.NaN);
                }
            }

            result.Add(new MiniSeries
            {
                Label = s.Label,
                ColorKey = s.ColorKey,
                ReadValues = read,
                WriteValues = write,
                // UTC 键贯穿对齐与绘图;MiniLineChart 只在显示标签时转本地,回拨小时不会丢点。
                Timestamps = timestamps
            });
        }
        return result;
    }

    internal static IEnumerable<DateTime> InsertMinuteGapMarkers(IEnumerable<DateTime> timestamps)
    {
        DateTime? previous = null;
        foreach (var timestamp in timestamps)
        {
            if (previous is { } last && timestamp - last > TimeSpan.FromMinutes(1))
                yield return last.AddMinutes(1);

            yield return timestamp;
            previous = timestamp;
        }
    }

    /// <summary>重建物理盘设备读写区(与首页磁盘卡同源,不随应用口径切换)。</summary>
    private void RebuildDiskPresentation()
    {
        DiskBreakdownRows.Clear();

        HasDiskTrendData = _allDiskTrendPoints.Count > 0;
        if (!HasDiskTrendData)
        {
            DiskTotalReadText = "—";
            DiskTotalWriteText = "—";
            DiskPeakReadText = "—";
            DiskPeakWriteText = "—";
            DiskTrendStatusText = BuildNoDiskDataMessage();
        }
        else
        {
            DiskTotalReadText = FormatHelper.FormatBytes(_allDiskTrendPoints.Sum(p => p.ReadBytes));
            DiskTotalWriteText = FormatHelper.FormatBytes(_allDiskTrendPoints.Sum(p => p.WriteBytes));
            DiskPeakReadText = FormatHelper.FormatBytesPerSecond(_allDiskTrendPoints.Max(p => p.PeakReadBps));
            DiskPeakWriteText = FormatHelper.FormatBytesPerSecond(_allDiskTrendPoints.Max(p => p.PeakWriteBps));
            DiskTrendStatusText = L.Format("History.Trend.DiskStatus.Summary", _allDiskTrendPoints.Count);
            if (_lastTrendFrom < DateTime.Today.AddDays(-_trendRetentionDays))
            {
                DiskTrendStatusText += L.Format("History.Trend.DiskStatus.RetentionSuffix", _trendRetentionDays);
            }
            foreach (var row in _diskBreakdown)
            {
                DiskBreakdownRows.Add(new DiskBreakdownRowVm(row));
            }
        }

        // 旧卷记录独立展示:只在有数据时给一句可核对的总量,禁止补进物理主图。
        HasLegacyDiskData = _legacyDiskTrendPoints.Count > 0;
        if (HasLegacyDiskData)
        {
            var legacyRead = _legacyDiskTrendPoints.Sum(p => p.ReadBytes);
            var legacyWrite = _legacyDiskTrendPoints.Sum(p => p.WriteBytes);
            var parts = _legacyDiskBreakdown
                .OrderByDescending(r => r.ReadBytes + r.WriteBytes)
                .Select(r => L.Format(
                    "History.Trend.LegacyPart",
                    r.DiskId,
                    FormatHelper.FormatBytes(r.ReadBytes),
                    FormatHelper.FormatBytes(r.WriteBytes)));
            LegacyDiskStatusText = L.Format(
                "History.Trend.LegacyStatus",
                FormatHelper.FormatBytes(legacyRead),
                FormatHelper.FormatBytes(legacyWrite),
                string.Join(" · ", parts));
        }
        else
        {
            LegacyDiskStatusText = string.Empty;
        }

        TrendDiskScopeText = string.IsNullOrEmpty(_lastPrimaryApp)
            ? L.Get("History.Trend.DiskScope.System")
            : L.Get("History.Trend.DiskScope.AllDisks");
    }

    private string BuildNoDiskDataMessage()
    {
        var message = L.Get("History.Trend.DiskNoData");
        if (_lastTrendFrom < DateTime.Today.AddDays(-_trendRetentionDays))
        {
            message += L.Format("History.Trend.DiskNoData.RetentionSuffix", _trendRetentionDays);
        }
        return message;
    }

    /// <summary>
    /// 按当前口径重建应用汇总、排行、状态文案与图表。
    /// 进程口径保持原有单/双应用行为;只有存在物理盘数据时才启用"磁盘+应用"Series 模式。
    /// </summary>
    private void RebuildActiveTrendPresentation(bool rebuildContributions = true)
    {
        // 查询失败时保留错误提示,不得因切换口径把它覆盖成“暂无数据”。
        if (!HasQueriedTrend || _trendQueryFailed) return;

        var isEtw = TrendCaliber == TrendIoCaliber.DiskAttribution;
        var active = isEtw ? ToTrendViews(_allAppDiskTrendPoints) : ToTrendViews(_allTrendPoints);
        var compare = isEtw ? ToTrendViews(_allEtwComparePoints) : ToTrendViews(_allCompareTrendPoints);

        bool hasP = active.Count > 0;
        bool hasC = compare.Count > 0;
        bool dualMode = _lastCompareApp is not null;
        var primaryLabel = HistoryFilterKeys.DisplayAppName(_lastPrimaryApp);

        TrendTotalReadText = hasP ? FormatHelper.FormatBytes(active.Sum(p => p.ReadBytes)) : "—";
        TrendTotalWriteText = hasP ? FormatHelper.FormatBytes(active.Sum(p => p.WriteBytes)) : "—";
        if (isEtw)
        {
            // ETW 无峰值列:用"最高分钟均速"代替,避免和进程瞬时峰值混比。
            TrendPeakReadText = hasP ? FormatHelper.FormatBytesPerSecond(active.Max(p => p.ReadBytes / 60.0)) : "—";
            TrendPeakWriteText = hasP ? FormatHelper.FormatBytesPerSecond(active.Max(p => p.WriteBytes / 60.0)) : "—";
        }
        else
        {
            TrendPeakReadText = hasP ? FormatHelper.FormatBytesPerSecond(active.Max(p => p.PeakReadBps)) : "—";
            TrendPeakWriteText = hasP ? FormatHelper.FormatBytesPerSecond(active.Max(p => p.PeakWriteBps)) : "—";
        }

        if (dualMode)
        {
            var sb = new StringBuilder();
            if (!hasP) sb.Append(L.Get("History.Trend.Status.PrimaryNoData"));
            else sb.Append(primaryLabel);
            if (!hasC)
            {
                if (hasP) sb.Append(L.Get("History.Trend.Status.CompareNoDataParen"));
                else sb.Append(L.Get("History.Trend.Status.CompareNoData"));
            }
            else
            {
                if (hasP) sb.Append(" vs ");
                else sb.Append(" — ");
                sb.Append(_lastCompareApp);
            }
            var rangeSuffix = L.Format(
                "History.Trend.Status.RangeSuffix",
                _lastTrendFrom,
                _lastTrendTo);
            var dataPointsCount = Math.Max(active.Count, compare.Count);
            TrendStatusText = (hasP || hasC)
                ? sb.ToString() + (hasP && hasC
                    ? L.Plural(
                        "History.Trend.Status.DataPointsSuffix.Singular",
                        "History.Trend.Status.DataPointsSuffix.Plural",
                        dataPointsCount,
                        dataPointsCount)
                    : "") + rangeSuffix
                : sb.ToString();
        }
        else if (hasP)
        {
            TrendStatusText = L.Plural(
                "History.Trend.Status.DataPointsSummary.Singular",
                "History.Trend.Status.DataPointsSummary.Plural",
                active.Count,
                active.Count,
                _lastTrendFrom,
                _lastTrendTo);
        }
        else
        {
            TrendStatusText = isEtw
                ? (string.IsNullOrEmpty(_lastPrimaryApp)
                    ? L.Get("History.Trend.EtwNoData.Range")
                    : L.Get("History.Trend.EtwNoData.App"))
                : L.Get("History.Trend.NoData");
        }

        // 没有物理盘分钟数据时主图只能画应用曲线;明确标注,避免被误读为全盘趋势。
        if ((hasP || hasC) && _allDiskTrendPoints.Count == 0)
        {
            TrendStatusText += L.Get("History.Trend.Status.AppOnlySuffix");
        }

        if (rebuildContributions)
        {
            RebuildTrendContributions();
        }

        // 独立查询"范围内是否有任意 ETW 行(含 unknown)",避免单应用无归因时误提示"去开启 ETW"。
        HasEtwTrendData = _etwHasAnyDataInRange;
        CanExportActiveTrend = isEtw ? _allAppDiskTrendPoints.Count > 0 : _allTrendPoints.Count > 0;
        OnPropertyChanged(nameof(ShowEtwEnableCtaForTrend));
        if (isEtw)
        {
            TrendCaliberStatusText = L.Get("History.Trend.CaliberEtw");
            var unknownTotal = _etwUnknownTotals.ReadBytes + _etwUnknownTotals.WriteBytes;
            TrendUnknownTargetText = unknownTotal > 0
                ? L.Format(
                    "History.Trend.UnknownTarget",
                    FormatHelper.FormatBytes(_etwUnknownTotals.ReadBytes),
                    FormatHelper.FormatBytes(_etwUnknownTotals.WriteBytes))
                : L.Get("History.Trend.UnknownTarget.None");
        }
        else
        {
            TrendCaliberStatusText = L.Get("History.Trend.CaliberProcess");
            TrendUnknownTargetText = string.Empty;
        }

        RebuildTrendChart();
    }

    /// <summary>
    /// 重建主图序列。物理盘线始终作为主体;应用线由 ShowAppOverlay 控制(默认关闭)。
    /// 没有物理盘数据时保留原有经典绑定/双应用 Series 行为,避免改变既有页面语义。
    /// </summary>
    private void RebuildTrendChart()
    {
        TrendReadSeries.Clear();
        TrendWriteSeries.Clear();
        TrendTimestamps.Clear();
        TrendSeries.Clear();
        IsSeriesMode = false;
        if (!HasQueriedTrend || _trendQueryFailed)
        {
            HasTrendData = false;
            return;
        }

        var isEtw = TrendCaliber == TrendIoCaliber.DiskAttribution;
        var active = isEtw ? ToTrendViews(_allAppDiskTrendPoints) : ToTrendViews(_allTrendPoints);
        var compare = isEtw ? ToTrendViews(_allEtwComparePoints) : ToTrendViews(_allCompareTrendPoints);
        bool hasDisk = _allDiskTrendPoints.Count > 0;

        if (!hasDisk)
        {
            // 双应用模式:先按时间并集对齐,避免不同点数的应用序列按索引错位。
            if (_lastCompareApp is not null)
            {
                var compareSources = new List<TimedSeries>();
                if (active.Count > 0)
                {
                    compareSources.Add(new TimedSeries(HistoryFilterKeys.DisplayAppName(_lastPrimaryApp), "AccentBrush", active));
                }
                if (compare.Count > 0)
                {
                    compareSources.Add(new TimedSeries(_lastCompareApp, "Compare2Brush", compare));
                }
                foreach (var s in AlignMiniSeries(compareSources)) TrendSeries.Add(s);
                IsSeriesMode = TrendSeries.Count > 0;
                HasTrendData = TrendSeries.Count > 0;
                return;
            }

            var series = AlignMiniSeries([new TimedSeries(HistoryFilterKeys.DisplayAppName(_lastPrimaryApp), "AccentBrush", active)])[0];
            foreach (var value in series.ReadValues!) TrendReadSeries.Add(value);
            foreach (var value in series.WriteValues!) TrendWriteSeries.Add(value);
            foreach (var timestamp in series.Timestamps!) TrendTimestamps.Add(timestamp);
            HasTrendData = active.Count > 0;
            return;
        }

        var sources = new List<TimedSeries>
        {
            new(L.Get("History.Trend.Series.PhysicalDisk"), "AccentBrush", ToTrendViews(_allDiskTrendPoints))
        };
        if (ShowAppOverlay && active.Count > 0)
        {
            sources.Add(new TimedSeries(BuildAppSeriesLabel(isEtw, _lastPrimaryApp), "Compare2Brush", active));
        }
        if (ShowAppOverlay && compare.Count > 0)
        {
            sources.Add(new TimedSeries(BuildAppSeriesLabel(isEtw, _lastCompareApp), "SharePalette3Brush", compare));
        }

        foreach (var s in AlignMiniSeries(sources)) TrendSeries.Add(s);
        IsSeriesMode = TrendSeries.Count > 0;
        HasTrendData = TrendSeries.Count > 0;
    }

    private static string BuildAppSeriesLabel(bool isEtw, string? appName)
        => HistoryFilterKeys.DisplayAppName(appName)
            + (isEtw ? L.Get("History.Trend.Series.EtwSuffix") : L.Get("History.Trend.Series.ProcessSuffix"));

    /// <summary>导出当前查询的应用趋势(当前区间分钟数据)为 CSV。导出内容跟随当前口径。</summary>
    [RelayCommand]
    public void ExportTrendCsv()
    {
        var isEtw = TrendCaliber == TrendIoCaliber.DiskAttribution;
        if (!CanExportActiveTrend
            || (isEtw ? _allAppDiskTrendPoints.Count == 0 : _allTrendPoints.Count == 0))
        {
            TrendStatusText = L.Get("History.Export.NoTrendData");
            return;
        }

        var dlg = new SaveFileDialog
        {
            Filter = L.Get("History.Export.CsvDialogFilter"),
            FileName = BuildTrendExportFileName()
        };
        if (dlg.ShowDialog() != true) return;

        // P2-11f:后台构建并写入,捕获 I/O 故障,UI 展示成功或失败提示。
        var path = dlg.FileName;
        // 在 UI 线程创建数据快照,CSV 构建和文件写入都在后台线程执行
        var processPoints = _allTrendPoints.ToList();
        var etwPoints = _allAppDiskTrendPoints.ToList();
        _ = Task.Run(() =>
        {
            // 口径已写入文件名;首行必须是表头,避免 DictReader 等标准解析器把注释当成列名。
            var content = isEtw
                ? BuildEtwTrendCsv(etwPoints)
                : BuildTrendCsv(processPoints);
            var (success, error) = HistoryCsvWriter.Write(path, content);
            SafeDispatch(() => TrendStatusText = success
                ? L.Format("History.Export.ExportedTo", Path.GetFileName(path))
                : error ?? L.Get("History.Export.Failed"));
        });
    }

    /// <summary>
    /// 导出文件名使用最近一次成功查询的快照范围与应用,而不是可能已被用户改动的表单值。
    /// 仅在有可导出的查询结果时调用。
    /// </summary>
    internal string BuildTrendExportFileName()
    {
        var isEtw = TrendCaliber == TrendIoCaliber.DiskAttribution;
        var app = HistoryFilterKeys.DisplayAppName(_lastPrimaryApp);
        var caliberTag = isEtw
            ? L.Get("History.Export.CaliberTag.Etw")
            : L.Get("History.Export.CaliberTag.Process");
        return L.Format(
            "History.Export.TrendFileName",
            app,
            caliberTag,
            _lastTrendFrom.ToString("yyyyMMdd_HHmm", CultureInfo.InvariantCulture),
            _lastTrendTo.ToString("yyyyMMdd_HHmm", CultureInfo.InvariantCulture));
    }

    internal string BuildTrendCsv()
    {
        return BuildTrendCsv(_allTrendPoints);
    }

    internal static string BuildEtwTrendCsv(IReadOnlyList<AppDiskTrendPoint> points)
    {
        var sb = new StringBuilder();
        sb.AppendLine(L.Get("History.Csv.TrendApp.Header"));
        foreach (var p in points)
        {
            sb.AppendLine(string.Join(",",
                p.Timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                p.ReadBytes.ToString(CultureInfo.InvariantCulture),
                p.WriteBytes.ToString(CultureInfo.InvariantCulture)));
        }
        return sb.ToString();
    }

    private static string BuildTrendCsv(IReadOnlyList<HistoryTrendPoint> points)
    {
        var sb = new StringBuilder();
        sb.AppendLine(L.Get("History.Csv.PhysicalTrend.Header"));
        foreach (var p in points)
        {
            sb.AppendLine(string.Join(",",
                p.Timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                p.ReadBytes.ToString(CultureInfo.InvariantCulture),
                p.WriteBytes.ToString(CultureInfo.InvariantCulture),
                p.PeakReadBps.ToString(CultureInfo.InvariantCulture),
                p.PeakWriteBps.ToString(CultureInfo.InvariantCulture)));
        }
        return sb.ToString();
    }

    internal static string BuildSmartCsv(
        IReadOnlyList<SmartSnapshotRecord> snapshots,
        IReadOnlyList<SmartAlertRecord> alerts)
    {
        var sb = new StringBuilder();
        sb.AppendLine(L.Get("History.Csv.Smart.SnapshotSection"));
        if (snapshots?.Any(snapshot => !string.IsNullOrWhiteSpace(snapshot.Error)) == true)
        {
            sb.AppendLine(L.Get("History.Csv.Smart.ErrorNote"));
        }
        sb.AppendLine(L.Get("History.Csv.Smart.SnapshotHeader"));
        if (snapshots is null || snapshots.Count == 0)
        {
            // 空区块:注释行直接拼接(不经 EscapeCsv),避免"仅含表头"文件被误认为数据丢失
            sb.AppendLine(L.Get("History.Csv.Smart.NoSnapshots"));
        }
        else
        {
            foreach (var snapshot in snapshots.OrderBy(p => p.CapturedAt))
            {
                sb.AppendLine(string.Join(",",
                    FormatSmartDate(snapshot.CapturedAt),
                    HistoryCsvWriter.EscapeCsv(snapshot.PhysicalSerial),
                    HistoryCsvWriter.EscapeCsv(snapshot.Model),
                    HistoryCsvWriter.EscapeCsv(snapshot.Transport),
                    snapshot.WearPercent?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                    snapshot.PowerOnHours?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                    // 真实列只填已知量纲;采集编码列始终保留库里的原值,便于复核。
                    DeviceCounterUnits.ForWrite(snapshot).ToKnownRealBytes(snapshot.TotalBytesWritten)?
                        .ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                    DeviceCounterUnits.ForRead(snapshot).ToKnownRealBytes(snapshot.TotalBytesRead)?
                        .ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                    DeviceCounterUnits.ForWrite(snapshot).ToEncodedBytes(snapshot.TotalBytesWritten)?
                        .ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                    DeviceCounterUnits.ForRead(snapshot).ToEncodedBytes(snapshot.TotalBytesRead)?
                        .ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                    HistoryCsvWriter.EscapeCsv(DeviceCounterUnits.ForWrite(snapshot).IsCalibrated
                        ? L.Get("History.Csv.Smart.UnitCalibrated")
                        : L.Get("History.Csv.Smart.UnitEncoded")),
                    HistoryCsvWriter.EscapeCsv(snapshot.LogicalDrives),
                    HistoryCsvWriter.EscapeCsv(snapshot.Error ?? string.Empty)));
            }
        }

        sb.AppendLine();
        sb.AppendLine(L.Get("History.Csv.Smart.AlertSection"));
        sb.AppendLine(L.Get("History.Csv.Smart.AlertHeader"));
        if (alerts is null || alerts.Count == 0)
        {
            // 空区块:注释行直接拼接(不经 EscapeCsv),与快照区空态一致
            sb.AppendLine(L.Get("History.Csv.Smart.NoAlerts"));
        }
        else
        {
            foreach (var alert in alerts.OrderBy(a => a.DetectedAt).ThenBy(a => a.Id, StringComparer.Ordinal))
            {
                sb.AppendLine(string.Join(",",
                    HistoryCsvWriter.EscapeCsv(alert.Id),
                    FormatSmartDate(alert.DetectedAt),
                    HistoryCsvWriter.EscapeCsv(alert.PhysicalSerial),
                    HistoryCsvWriter.EscapeCsv(alert.Model),
                    alert.WearPercent.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    FormatSmartSeverity(alert.Severity),
                    FormatSmartAlertStatus(alert.Status),
                    FormatSmartDate(alert.RecoveredAt),
                    FormatSmartDate(alert.SuppressedAt),
                    FormatSmartDate(alert.NotifiedAt)));
            }
        }

        return sb.ToString();
    }

    private static string FormatSmartDate(DateTime value)
        => value.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    private static string FormatSmartDate(DateTime? value)
        => value.HasValue ? FormatSmartDate(value.Value) : string.Empty;

    private static string FormatSmartSeverity(int severity)
        => severity == (int)AnomalySeverity.Critical
            ? L.Get("History.Smart.Severity.Critical")
            : L.Get("History.Smart.Severity.Alert");

    private static string FormatSmartAlertStatus(SmartAlertStatus status)
        => status switch
        {
            SmartAlertStatus.Recovered => L.Get("History.Smart.AlertStatus.Recovered"),
            SmartAlertStatus.Suppressed => L.Get("History.Smart.AlertStatus.Suppressed"),
            _ => L.Get("History.Smart.AlertStatus.Active")
        };

    // ============== 异常回溯 ==============

    [ObservableProperty]
    private DateTime _anomalyFrom;

    [ObservableProperty]
    private DateTime _anomalyTo;

    /// <summary>上一次成功查询实际使用的起止时间快照,导出文件名以此为准,避免改了未查询的日期导致文件名与内容不一致。</summary>
    private DateTime? _lastAnomalyFrom;
    private DateTime? _lastAnomalyTo;

    /// <summary>磁盘筛选下拉选中项(<see cref="HistoryFilterKeys.AllDisks"/> 表示不筛选)。</summary>
    [ObservableProperty]
    private string? _selectedDisk;

    /// <summary>磁盘筛选下拉源(含"全部磁盘"占位项,Key=稳定键/盘符,Label=展示文案)。</summary>
    [ObservableProperty]
    private ObservableCollection<LocalizedOption> _knownDisks = new();

    [ObservableProperty]
    private ObservableCollection<AnomalyEventItemViewModel> _anomalyHistory = new();

    /// <summary>当前选中的异常事件(供历史页详情弹窗绑定)。null 时不显示详情。</summary>
    [ObservableProperty]
    private AnomalyEventItemViewModel? _selectedAnomalyEvent;

    // 异常回溯分页:全量列表独立保存,AnomalyHistory 仅含当前页
    private List<AnomalyEventItemViewModel> _allAnomalyHistory = new();

    [ObservableProperty]
    private int _anomalyPageNumber = 1;

    [ObservableProperty]
    private int _anomalyPageSize = 20;

    [ObservableProperty]
    private int _anomalyTotalPages = 1;

    [ObservableProperty]
    private int _anomalyTotalCount;

    public bool CanPrevAnomalyPage => AnomalyPageNumber > 1;
    public bool CanNextAnomalyPage => AnomalyPageNumber < AnomalyTotalPages;

    [ObservableProperty]
    private string _anomalyStatusText = L.Get("History.Anomaly.InitialStatus");

    [ObservableProperty]
    private bool _hasAnomalyData;

    /// <summary>WP7-R2(T10/H1):异常查询是否已发起(同上语义)。</summary>
    [ObservableProperty]
    private bool _hasQueriedAnomaly;

    /// <summary>异常回溯查询是否进行中(供 UI 按钮显示加载态)。</summary>
    [ObservableProperty]
    private bool _isQueryingAnomaly;

    /// <summary>异常事件总数(汇总)。</summary>
    [ObservableProperty]
    private string _anomalyTotalText = "—";

    /// <summary>持续中异常数(汇总)。</summary>
    [ObservableProperty]
    private string _anomalyActiveText = "—";

    /// <summary>已恢复异常数(汇总)。</summary>
    [ObservableProperty]
    private string _anomalyRecoveredText = "—";

    /// <summary>最高峰值速度(汇总)。</summary>
    [ObservableProperty]
    private string _anomalyPeakText = "—";

    /// <summary>异常指标卡环比:较前 N 天(N=区间天数)异常次数变化。</summary>
    [ObservableProperty]
    private string _anomalyCountDeltaText = "—";

    /// <summary>异常指标卡环比:较前 N 天最高峰值变化。</summary>
    [ObservableProperty]
    private string _anomalyPeakDeltaText = "—";

    /// <summary>快捷设置异常回溯时间范围(按钮触发)。</summary>
    [RelayCommand]
    public void SetAnomalyRange(string range)
    {
        var now = DateTime.Now;
        switch (range)
        {
            case "24h":
                AnomalyFrom = now.AddHours(-24);
                AnomalyTo = now;
                break;
            case "7d":
                AnomalyFrom = now.AddDays(-7);
                AnomalyTo = now;
                break;
            case "30d":
                AnomalyFrom = now.AddDays(-30);
                AnomalyTo = now;
                break;
        }
        QueryAnomalyHistory();
    }

    [RelayCommand]
    public void QueryAnomalyHistory()
    {
        // latest-wins: 不拒绝新查询; _anomalyQueryVersion 保证旧回调被丢弃
        var from = AnomalyFrom;
        var to = AnomalyTo;
        // 起止时间校验:from 晚于 to 时中止查询,写入状态文本(未来时间允许,见 #13)
        if (from > to)
        {
            _anomalyQueryVersion++;
            IsQueryingAnomaly = false;
            AnomalyStatusText = L.Get("History.Error.StartAfterEnd");
            HasAnomalyData = false;
            return;
        }
        IsQueryingAnomaly = true;
        HasQueriedAnomaly = true; // WP7-R2(T10):异常查询已发起
        var disk = HistoryFilterKeys.IsAllDisks(SelectedDisk) ? null : SelectedDisk;
        // P1-3:异常查询使用独立版本号,与趋势/日报互不取消。
        var myVersion = ++_anomalyQueryVersion;
        _ = QueryAnomalyHistoryAsync(from, to, disk, myVersion);
    }

    /// <summary>
    /// H-21:计算异常历史环比的前序窗口(与当前区间等长,紧邻 from 之前)。
    /// QueryAnomalyEvents 按秒精度时间戳做闭区间过滤,上界取 from 前 1 秒避免与当前窗口重叠;
    /// 当前区间不足 1 秒时无有效前序窗口,返回 null。
    /// </summary>
    internal static (DateTime PrevFrom, DateTime PrevTo)? ComputePrevAnomalyWindow(DateTime from, DateTime to)
    {
        // Low:from 贴近 DateTime.MinValue 时 AddSeconds(-1)/(from - span) 会下溢抛异常,先做边界防护。
        if (from <= DateTime.MinValue.AddSeconds(1)) return null;
        var span = to - from;
        if (span < TimeSpan.FromSeconds(1)) return null;
        var prevTo = from.AddSeconds(-1);
        // 若 from 之前不足 span 时长,前序下界夹逼到 DateTime.MinValue,避免减法溢出。
        var prevFrom = from - DateTime.MinValue >= span ? from - span : DateTime.MinValue;
        if (prevFrom > prevTo) prevFrom = prevTo;
        return (prevFrom, prevTo);
    }

    internal async Task QueryAnomalyHistoryAsync(DateTime from, DateTime to, string? disk, int myVersion)
    {
        try
        {
            await Task.Run(() =>
            {
            var events = _store.QueryAnomalyEvents(from, to, disk, throwOnError: true);

            // H-21:环比前序窗口取与当前区间等长的时长(而非按整天数向后退):
            // 原实现 from.AddDays(-nDays)~from.AddDays(-1) 在 24 小时区间(span=1 天)起止相等恒为空窗,
            // 7/30 天区间则固定漏掉紧邻 from 前的 24 小时。
            // QueryAnomalyEvents 按秒精度时间戳做 >= from AND <= to,故前序窗口上界取 from 前 1 秒,
            // 既不与当前窗口重叠,又完整覆盖紧邻 from 前的 span 时长。
            var prevWindow = ComputePrevAnomalyWindow(from, to);
            var prevEvents = prevWindow is { } window
                ? _store.QueryAnomalyEvents(window.PrevFrom, window.PrevTo, disk, throwOnError: true)
                : new List<AnomalyEvent>();
            try { _dispatch(() =>
            {
                // 版本号校验,旧查询结果不覆盖新条件下的 UI
                if (myVersion != _anomalyQueryVersion) return;

                // 查询结果变化后关闭详情弹窗,避免继续展示已不在当前列表中的事件。
                SelectedAnomalyEvent = null;
                _allAnomalyHistory = events.Select(ev => new AnomalyEventItemViewModel(ev)).ToList();
                _lastAnomalyFrom = from;
                _lastAnomalyTo = to;
                HasAnomalyData = events.Count > 0;
                AnomalyStatusText = events.Count == 0
                    ? L.Get("History.Anomaly.Empty")
                    : L.Plural(
                        "History.Anomaly.Total.Singular",
                        "History.Anomaly.Total.Plural",
                        events.Count,
                        events.Count);

                // 汇总指标
                AnomalyTotalText = events.Count == 0
                    ? "—"
                    : L.Plural(
                        "History.Anomaly.CountBadge.Singular",
                        "History.Anomaly.CountBadge.Plural",
                        events.Count,
                        events.Count);
                var active = events.Count(e => e.Status == AnomalyStatus.Active);
                var recovered = events.Count(e => e.Status == AnomalyStatus.Recovered);
                AnomalyActiveText = events.Count == 0
                    ? "—"
                    : L.Plural(
                        "History.Anomaly.CountBadge.Singular",
                        "History.Anomaly.CountBadge.Plural",
                        active,
                        active);
                AnomalyRecoveredText = events.Count == 0
                    ? "—"
                    : L.Plural(
                        "History.Anomaly.CountBadge.Singular",
                        "History.Anomaly.CountBadge.Plural",
                        recovered,
                        recovered);
                AnomalyPeakText = events.Count == 0 ? "—"
                    : FormatHelper.FormatBytesPerSecond(events.Max(e => e.PeakBytesPerSec));

                // 指标卡环比(较前 N 天)
                long curPeak = events.Count > 0 ? events.Max(e => e.PeakBytesPerSec) : 0;
                long prevCount = prevEvents.Count;
                long prevPeak = prevEvents.Count > 0 ? prevEvents.Max(e => e.PeakBytesPerSec) : 0;
                AnomalyCountDeltaText = prevCount > 0 ? DeltaPercent(events.Count, prevCount) : "—";
                AnomalyPeakDeltaText = (prevPeak > 0 && curPeak > 0) ? DeltaPercent(curPeak, prevPeak) : "—";

                AnomalyPageNumber = 1;
                RefreshAnomalyPage();
                }); } catch (InvalidOperationException) { } catch (TaskCanceledException) { }
            });
        }
        catch (Exception ex)
        {
            if (myVersion == _anomalyQueryVersion)
            {
                ErrorLogger.Log(ex, "HistoryViewModel.QueryAnomalyHistoryAsync");
                SafeDispatch(() =>
                {
                    if (myVersion == _anomalyQueryVersion) // re-check inside dispatch
                    {
                        HasAnomalyData = false;
                        AnomalyStatusText = L.Get("History.Error.QueryFailed");
                    }
                });
            }
        }
        finally
        {
            if (myVersion == _anomalyQueryVersion)
                SafeDispatch(() => { if (myVersion == _anomalyQueryVersion) IsQueryingAnomaly = false; });
        }
    }

    /// <summary>刷新异常回溯当前页数据。</summary>
    private void RefreshAnomalyPage()
    {
        // 翻页或每页条数变化后要求用户重新点击当前页事件查看详情。
        SelectedAnomalyEvent = null;
        AnomalyTotalCount = _allAnomalyHistory.Count;
        AnomalyTotalPages = AnomalyTotalCount == 0 ? 1
            : (AnomalyTotalCount + AnomalyPageSize - 1) / AnomalyPageSize;
        if (AnomalyPageNumber > AnomalyTotalPages) AnomalyPageNumber = AnomalyTotalPages;
        if (AnomalyPageNumber < 1) AnomalyPageNumber = 1;

        AnomalyHistory.Clear();
        var skip = (AnomalyPageNumber - 1) * AnomalyPageSize;
        foreach (var item in _allAnomalyHistory.Skip(skip).Take(AnomalyPageSize))
        {
            AnomalyHistory.Add(item);
        }
        OnPropertyChanged(nameof(CanPrevAnomalyPage));
        OnPropertyChanged(nameof(CanNextAnomalyPage));
    }

    [RelayCommand]
    public void NextAnomalyPage()
    {
        if (AnomalyPageNumber < AnomalyTotalPages)
        {
            AnomalyPageNumber++;
            RefreshAnomalyPage();
        }
    }

    [RelayCommand]
    public void PrevAnomalyPage()
    {
        if (AnomalyPageNumber > 1)
        {
            AnomalyPageNumber--;
            RefreshAnomalyPage();
        }
    }

    [RelayCommand]
    public void SetAnomalyPageSize(int size)
    {
        AnomalyPageSize = size;
        AnomalyPageNumber = 1;
        RefreshAnomalyPage();
    }

    /// <summary>导出当前查询的全量异常事件为 CSV(非当前页,是全部查询结果)。</summary>
    [RelayCommand]
    public void ExportAnomalyCsv()
    {
        if (_allAnomalyHistory.Count == 0) return;

        var dlg = new SaveFileDialog
        {
            Filter = L.Get("History.Export.CsvDialogFilter"),
            FileName = BuildAnomalyExportFileName()
        };
        if (dlg.ShowDialog() != true) return;

        // P2-11f:后台构建并写入,捕获 I/O 故障,UI 展示成功或失败提示。
        // 捕获当前快照避免后台遍历时集合被新查询替换。
        var snapshot = _allAnomalyHistory.ToList();
        var path = dlg.FileName;
        _ = Task.Run(() =>
        {
            var sb = new StringBuilder();
            sb.AppendLine(L.Get("History.Csv.Anomaly.Header"));
            foreach (var ev in snapshot)
            {
                sb.AppendLine(string.Join(",",
                    ev.StartedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    HistoryCsvWriter.EscapeCsv(ev.EventObjectText),
                    HistoryCsvWriter.EscapeCsv(ev.TypeText),
                    ev.DirectionText,
                    ev.SeverityText,
                    ev.PeakText,
                    ev.TotalDataText,
                    ev.StatusText,
                    HistoryCsvWriter.EscapeCsv(ev.SuspectedProcessText),
                    ev.DurationText));
            }
            var (success, error) = HistoryCsvWriter.Write(path, sb.ToString());
            SafeDispatch(() => AnomalyStatusText = success
                ? L.Format("History.Export.ExportedTo", Path.GetFileName(path))
                : error ?? L.Get("History.Export.Failed"));
        });
    }

    /// <summary>复制选中异常事件的格式化信息到剪贴板(详情面板"复制事件信息"按钮)。</summary>
    [RelayCommand]
    public void CopyEventInfo(AnomalyEventItemViewModel? ev)
    {
        if (ev is null) return;
        var text = new StringBuilder();
        text.AppendLine(L.Get("History.Clipboard.Title"));
        text.AppendLine("────────────────────────");
        text.AppendLine(L.Format("History.Clipboard.Object", ev.EventObjectText));
        text.AppendLine(L.Format("History.Clipboard.Type", ev.TypeText));
        text.AppendLine(L.Format("History.Clipboard.Direction", ev.DirectionText));
        text.AppendLine(L.Format("History.Clipboard.Severity", ev.SeverityText));
        text.AppendLine(L.Format("History.Clipboard.StartedAt", ev.StartedAtText));
        text.AppendLine(L.Format("History.Clipboard.EndedAt", ev.EndedAtText));
        text.AppendLine(L.Format("History.Clipboard.Duration", ev.DurationText));
        text.AppendLine(L.Format("History.Clipboard.Peak", ev.PeakText));
        text.AppendLine(L.Format("History.Clipboard.TotalRead", ev.ReadText));
        text.AppendLine(L.Format("History.Clipboard.TotalWrite", ev.WriteText));
        text.AppendLine(L.Format("History.Clipboard.TotalData", ev.TotalDataText));
        text.AppendLine(L.Format("History.Clipboard.PrimarySuspect", ev.PrimarySuspectText));
        text.AppendLine(L.Format("History.Clipboard.Apps", ev.SuspectedProcessText));
        text.AppendLine(L.Format("History.Clipboard.Status", ev.StatusText));
        text.AppendLine(L.Format("History.Clipboard.Actions", ev.UserActionText));
        try
        {
            Clipboard.SetText(text.ToString());
        }
        catch
        {
            // 剪贴板不可用(如未聚焦桌面会话)时静默忽略
        }
    }

    // ============== 日报/周报 ==============

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExportPhysicalReport))]
    private DateTime _reportFrom;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExportPhysicalReport))]
    private DateTime _reportTo;

    [ObservableProperty]
    private ObservableCollection<DailySummaryRow> _dailySummaries = new();

    // 日报分页:全量列表独立保存,DailySummaries 仅含当前页
    private List<DailySummaryRow> _allDailySummaries = new();

    [ObservableProperty]
    private int _reportPageNumber = 1;

    [ObservableProperty]
    private int _reportPageSize = 20;

    [ObservableProperty]
    private int _reportTotalPages = 1;

    [ObservableProperty]
    private int _reportTotalCount;

    public bool CanPrevReportPage => ReportPageNumber > 1;
    public bool CanNextReportPage => ReportPageNumber < ReportTotalPages;

    [ObservableProperty]
    private string _reportStatusText = L.Get("History.Report.InitialStatus");

    [ObservableProperty]
    private bool _hasReportData;

    /// <summary>该范围是否有应用日报行(仅控制“应用 I/O 参考”区与导出,不代表物理主区)。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAppReferenceEmptyNote))]
    private bool _hasAppReferenceRows;

    /// <summary>WP7-R2(T10/H1):日报/汇总查询是否已发起(同上语义)。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAppReferenceEmptyNote))]
    private bool _hasQueriedReport;

    /// <summary>已查询且确实没有应用日报行时,在应用参考区显示空态说明。</summary>
    public bool ShowAppReferenceEmptyNote => HasQueriedReport && !HasAppReferenceRows;

    /// <summary>日报查询是否进行中(供 UI 按钮显示加载态)。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExportPhysicalReport))]
    private bool _isQueryingReport;

    /// <summary>日报区间累计读取(汇总)。</summary>
    [ObservableProperty]
    private string _reportTotalReadText = "—";

    /// <summary>日报区间累计写入(汇总)。</summary>
    [ObservableProperty]
    private string _reportTotalWriteText = "—";

    /// <summary>日报区间异常总次数(汇总)。</summary>
    [ObservableProperty]
    private string _reportAnomalyTotalText = "—";

    /// <summary>日报覆盖天数(汇总)。</summary>
    [ObservableProperty]
    private string _reportCoveredDaysText = "—";

    /// <summary>日报指标卡环比:较紧邻等长上一范围总读变化;覆盖不可比时显示"覆盖不足"。</summary>
    [ObservableProperty]
    private string _reportReadDeltaText = "—";

    /// <summary>日报指标卡环比:较紧邻等长上一范围总写变化;与周报共用可比性判定。</summary>
    [ObservableProperty]
    private string _reportWriteDeltaText = "—";

    /// <summary>日报指标卡环比:较前 7 天异常次数变化。</summary>
    [ObservableProperty]
    private string _reportAnomalyDeltaText = "—";

    /// <summary>日报分组模式:"ByDate"(按日期) 或 "ByApp"(按应用)。</summary>
    [ObservableProperty]
    private string _reportGroupMode = "ByDate";

    /// <summary>每日柱状图数据(按日期聚合的总读写量)。</summary>
    [ObservableProperty]
    private ObservableCollection<DailyBarRow> _dailyBars = new();

    /// <summary>周报数据(按周聚合)。</summary>
    [ObservableProperty]
    private ObservableCollection<WeeklySummaryRow> _weeklySummaries = new();

    [ObservableProperty]
    private bool _hasWeeklyData;

    /// <summary>快捷设置日报查询范围(按钮触发)。</summary>
    [RelayCommand]
    public void SetReportRange(string range)
    {
        var today = DateTime.Now.Date;
        switch (range)
        {
            case "7d":
                ReportFrom = today.AddDays(-6);
                ReportTo = today;
                break;
            case "14d":
                ReportFrom = today.AddDays(-13);
                ReportTo = today;
                break;
            case "30d":
                ReportFrom = today.AddDays(-29);
                ReportTo = today;
                break;
        }
        QueryReport();
    }

    [RelayCommand]
    public void QueryReport()
    {
        // latest-wins: 不拒绝新查询; _reportQueryVersion 保证旧回调被丢弃
        var from = ReportFrom.Date;
        var to = ReportTo.Date;
        // 起止时间校验:from 晚于 to 时中止查询,写入状态文本(未来时间允许,见 #13)
        if (from > to)
        {
            Interlocked.Increment(ref _reportQueryVersion);
            IsQueryingReport = false;
            _lastPhysicalReport = null;
            OnPropertyChanged(nameof(CanExportPhysicalReport));
            ReportStatusText = L.Get("History.Error.StartAfterEnd");
            HasReportData = false;
            return;
        }
        IsQueryingReport = true;
        HasQueriedReport = true; // WP7-R2(T10):日报查询已发起
        // P1-3:日报查询使用独立版本号,与趋势/异常互不取消。
        var myVersion = Interlocked.Increment(ref _reportQueryVersion);
        _ = QueryReportAsync(from, to, myVersion);
    }

    /// <summary>测试专用:推进日报查询版本号并返回值,使直接 await QueryReportAsync 的单测与 QueryReport 语义对齐。</summary>
    internal int AdvanceReportQueryVersionForTesting() => Interlocked.Increment(ref _reportQueryVersion);

    internal async Task QueryReportAsync(DateTime from, DateTime to, int myVersion)
    {
        try
        {
            await Task.Run(() =>
            {
            // H-23:进入后台前先校验版本/销毁状态,已被新查询取代或页面销毁时直接放弃。
            if (_disposed || myVersion != Volatile.Read(ref _reportQueryVersion)) return;
            // 应用参考查询失败只降级应用部分,不得清空物理盘主区。
            List<DailySummary>? summaries = null;
            string? appReferenceError = null;
            try
            {
                // 逐日检查补算缺失日报,而非仅在整区间为空时补算。
                summaries = _store.QueryDailySummaries(from, to, throwOnError: true);
                var existingDays = summaries.Select(s => s.Day.Date).ToHashSet();
                // B2:区间含"今天"时,今天即使已有行也必须强制重算——运行中首次查询生成的
                // "今天"行是查询时刻的快照,此后当天新增的读写量/异常数不会自动反映到日报,
                // 直到下次启动。趋势图/热力图走 app_minute_stats 实时查询,与日报口径不一致,
                // 用户会看到"趋势在涨、日报不涨"。逐日重算(仅当天)成本极低。
                var today = DateTime.Today;
                var missingDays = new List<DateTime>();
                for (var day = from; day <= to; day = day.AddDays(1))
                {
                    if (!existingDays.Contains(day.Date) || day.Date == today)
                    {
                        missingDays.Add(day.Date);
                    }
                }
                // H-23:区间天数极大时在补算循环前先校验取消,避免旧查询继续逐日空写。
                if (_disposed || myVersion != Volatile.Read(ref _reportQueryVersion)) return;
                foreach (var day in missingDays)
                {
                    // H-23:长区间逐日补算前校验取消,避免选到 365 天甚至更远无数据日期时
                    // 白跑几百次空写事务;被新查询取代或页面销毁时立即中止。
                    if (_disposed || myVersion != Volatile.Read(ref _reportQueryVersion)) return;
                    _store.GenerateDailySummary(day);
                }
                if (_disposed || myVersion != Volatile.Read(ref _reportQueryVersion)) return;
                if (missingDays.Count > 0)
                {
                    summaries = _store.QueryDailySummaries(from, to, throwOnError: true);
                }
            }
            catch (Exception ex)
            {
                appReferenceError = ex.Message;
                ErrorLogger.Log(ex, "HistoryViewModel.QueryReportAsync.AppReference");
                summaries = null;
            }

            // 报表主区:全局总量、日柱、周报与小时热力图统一走物理盘分钟记录。
            // 应用日报行只作“应用 I/O 参考”,不参与物理主区求和。
            var anomalyByWeek = summaries?
                .GroupBy(s => WeekStart(s.Day))
                .ToDictionary(g => g.Key, g => g.Sum(s => s.AnomalyCount));
            var physicalReport = BuildPhysicalReportView(from, to, anomalyByWeek);
            var totalAnomaly = summaries?.Sum(s => s.AnomalyCount) ?? 0;
            List<DailySummary>? prevSummaries = null;
            if (summaries is not null && physicalReport.PrevFrom < physicalReport.PrevToExclusive)
            {
                try
                {
                    prevSummaries = _store.QueryDailySummaries(
                        physicalReport.PrevFrom,
                        physicalReport.PrevToExclusive.AddDays(-1),
                        throwOnError: true);
                }
                catch (Exception ex)
                {
                    ErrorLogger.Log(ex, "HistoryViewModel.QueryReportAsync.PrevAppReference");
                }
            }
            var prevAnomaly = prevSummaries?.Sum(s => s.AnomalyCount) ?? 0;

            // Top 5 贡献排行的 to 扩展到结束日 23:59:59,与热力图一致。
            List<AppContribution>? contribs = null;
            if (summaries is not null)
            {
                try
                {
                    contribs = _store.QueryAppContributions(
                        from, to.Date.AddDays(1).AddSeconds(-1), throwOnError: true);
                }
                catch (Exception ex)
                {
                    ErrorLogger.Log(ex, "HistoryViewModel.QueryReportAsync.AppContribution");
                }
            }
            var top = contribs?.Take(5).ToList() ?? new List<AppContribution>();
            long maxTop = top.Count > 0 ? top.Max(c => c.TotalRead + c.TotalWrite) : 1;
            if (maxTop <= 0) maxTop = 1;

            // 物理盘主区汇总(后台线程)
            var totalRead = physicalReport.TotalRead;
            var totalWrite = physicalReport.TotalWrite;
            var days = physicalReport.CoveredDays;
            var dailyBarsData = BuildPhysicalDailyBars(physicalReport.Daily);

            // 物理盘日柱与小时热力图(均来自 physical_disk_minute_stats)
            var heatmapRowsData = physicalReport.HeatmapRows;

            // 物理盘周报(设备集合与覆盖可比时才给环比)
            var weeklyData = physicalReport.Weekly;

            // 预构建 Top5 条形图数据
            var topAppBarsData = top.Select(c => new TopAppBarRow(c, maxTop)).ToList();

            try { _dispatch(() =>
            {
                // 版本号/销毁校验,旧查询结果不覆盖新条件下的 UI
                if (_disposed || myVersion != Volatile.Read(ref _reportQueryVersion)) return;

                _allDailySummaries = summaries?.Select(s => new DailySummaryRow(s)).ToList()
                    ?? new List<DailySummaryRow>();
                _lastPhysicalReport = physicalReport;
                _lastReportFrom = from;
                _lastReportTo = to;
                OnPropertyChanged(nameof(CanExportPhysicalReport));
                HasReportData = (summaries?.Count > 0) || physicalReport.HasData;
                HasAppReferenceRows = summaries is { Count: > 0 };
                var physicalStatus = BuildPhysicalReportStatus(physicalReport, summaries?.Count ?? 0);
                ReportStatusText = appReferenceError is null
                    ? physicalStatus
                    : physicalStatus + L.Get("History.Report.AppRefUnavailableSuffix");

                ReportTotalReadText = physicalReport.HasData ? FormatHelper.FormatBytes(totalRead) : "-";
                ReportTotalWriteText = physicalReport.HasData ? FormatHelper.FormatBytes(totalWrite) : "-";
                ReportAnomalyTotalText = summaries is null || summaries.Count == 0
                    ? "-"
                    : L.Plural(
                        "History.Report.AnomalyCount.Singular",
                        "History.Report.AnomalyCount.Plural",
                        totalAnomaly,
                        totalAnomaly);
                ReportCoveredDaysText = physicalReport.HasData
                    ? L.Plural(
                        "History.Report.Days.Singular",
                        "History.Report.Days.Plural",
                        days,
                        days)
                    : "-";

                ReportReadDeltaText = FormatPhysicalComparison(
                    physicalReport.ComparisonState, totalRead, physicalReport.PrevRead);
                ReportWriteDeltaText = FormatPhysicalComparison(
                    physicalReport.ComparisonState, totalWrite, physicalReport.PrevWrite);
                ReportAnomalyDeltaText = prevSummaries is not null && prevAnomaly > 0
                    ? DeltaPercent(totalAnomaly, prevAnomaly)
                    : "-";

                // 每日柱状图
                DailyBars.Clear();
                foreach (var bar in dailyBarsData) DailyBars.Add(bar);

                // 周报
                WeeklySummaries.Clear();
                foreach (var w in weeklyData) WeeklySummaries.Add(w);
                HasWeeklyData = WeeklySummaries.Count > 0;

                // Top 5 应用条形图
                TopAppBars.Clear();
                foreach (var b in topAppBarsData) TopAppBars.Add(b);
                HasTopAppBars = TopAppBars.Count > 0;

                // 热力图
                HeatmapRows.Clear();
                foreach (var r in heatmapRowsData) HeatmapRows.Add(r);
                HasHeatmap = HeatmapRows.Count > 0;
                // 新查询时清空旧选择
                SelectedHeatCell = null;

                ReportPageNumber = 1;
                RefreshReportPage();
                }); } catch (InvalidOperationException) { } catch (TaskCanceledException) { }
            });
        }
        catch (Exception ex)
        {
            if (!_disposed && myVersion == Volatile.Read(ref _reportQueryVersion))
            {
                ErrorLogger.Log(ex, "HistoryViewModel.QueryReportAsync");
                SafeDispatch(() =>
                {
                    if (_disposed || myVersion != Volatile.Read(ref _reportQueryVersion)) return;
                    _lastPhysicalReport = null;
                    OnPropertyChanged(nameof(CanExportPhysicalReport));
                    HasReportData = false;
                    ReportStatusText = L.Get("History.Error.QueryFailed");
                });
            }
        }
        finally
        {
            if (!_disposed && myVersion == Volatile.Read(ref _reportQueryVersion))
            {
                SafeDispatch(() =>
                {
                    if (_disposed || myVersion != Volatile.Read(ref _reportQueryVersion)) return;
                    IsQueryingReport = false;
                });
            }
        }
    }

    /// <summary>刷新日报当前页数据(根据分组模式排序)。</summary>
    private void RefreshReportPage()
    {
        // 根据分组模式排序全量列表
        // M-14:按原始 long 数值排序,不用格式化字符串(字符串字典序与数值大小不一致)。
        IEnumerable<DailySummaryRow> sorted = ReportGroupMode == "ByApp"
            ? _allDailySummaries.OrderBy(r => r.AppName, StringComparer.OrdinalIgnoreCase)
                                 .ThenByDescending(r => r.DayText)
            : _allDailySummaries.OrderByDescending(r => r.DayText)
                                 .ThenByDescending(r => r.TotalRead);

        var paged = sorted.ToList();
        ReportTotalCount = paged.Count;
        ReportTotalPages = ReportTotalCount == 0 ? 1
            : (ReportTotalCount + ReportPageSize - 1) / ReportPageSize;
        if (ReportPageNumber > ReportTotalPages) ReportPageNumber = ReportTotalPages;
        if (ReportPageNumber < 1) ReportPageNumber = 1;

        DailySummaries.Clear();
        var skip = (ReportPageNumber - 1) * ReportPageSize;
        foreach (var item in paged.Skip(skip).Take(ReportPageSize))
        {
            DailySummaries.Add(item);
        }
        OnPropertyChanged(nameof(CanPrevReportPage));
        OnPropertyChanged(nameof(CanNextReportPage));
    }

    /// <summary>切换日报分组模式(按日期/按应用)。</summary>
    [RelayCommand]
    public void SwitchReportGroup(string mode)
    {
        ReportGroupMode = mode;
        ReportPageNumber = 1;
        RefreshReportPage();
    }

    /// <summary>切换日报/周报视图("Daily"/"Weekly")。</summary>
    [RelayCommand]
    public void SwitchReportView(string mode)
    {
        ReportViewMode = mode;
    }

    [RelayCommand]
    public void NextReportPage()
    {
        if (ReportPageNumber < ReportTotalPages)
        {
            ReportPageNumber++;
            RefreshReportPage();
        }
    }

    [RelayCommand]
    public void PrevReportPage()
    {
        if (ReportPageNumber > 1)
        {
            ReportPageNumber--;
            RefreshReportPage();
        }
    }

    [RelayCommand]
    public void SetReportPageSize(int size)
    {
        ReportPageSize = size;
        ReportPageNumber = 1;
        RefreshReportPage();
    }

    internal string BuildAnomalyExportFileName()
    {
        // 优先使用上次成功查询的范围快照;尚未查询成功时回退当前表单属性。
        var from = _lastAnomalyFrom ?? AnomalyFrom;
        var to = _lastAnomalyTo ?? AnomalyTo;
        return L.Format(
            "History.Export.AnomalyFileName",
            from.ToString("yyyyMMdd_HHmm", CultureInfo.InvariantCulture),
            to.ToString("yyyyMMdd_HHmm", CultureInfo.InvariantCulture));
    }

    /// <summary>导出当前查询的全量日报为 CSV(非当前页,是全部查询结果)。</summary>
    [RelayCommand]
    public void ExportReportCsv()
    {
        if (_allDailySummaries.Count == 0) return;

        var dlg = new SaveFileDialog
        {
            Filter = L.Get("History.Export.CsvDialogFilter"),
            FileName = BuildReportExportFileName()
        };
        if (dlg.ShowDialog() != true) return;

        // P2-11f:后台构建并写入,捕获 I/O 故障,UI 展示成功或失败提示。
        // 捕获当前快照避免后台遍历时集合被新查询替换。
        var snapshot = _allDailySummaries.ToList();
        var path = dlg.FileName;
        _ = Task.Run(() =>
        {
            var (success, error) = HistoryCsvWriter.Write(path, BuildReportCsv(snapshot));
            SafeDispatch(() => ReportStatusText = success
                ? L.Format("History.Export.ExportedTo", Path.GetFileName(path))
                : error ?? L.Get("History.Export.Failed"));
        });
    }

    internal string BuildReportExportFileName()
    {
        // 优先使用上次成功查询的范围快照;尚未查询成功时回退当前表单属性。
        var from = _lastReportFrom != default ? _lastReportFrom : ReportFrom;
        var to = _lastReportTo != default ? _lastReportTo : ReportTo;
        return L.Format(
            "History.Export.ReportFileName",
            from.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            to.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
    }

    internal static string BuildReportCsv(IReadOnlyList<DailySummaryRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine(L.Get("History.Csv.DailyApp.Header"));
        foreach (var row in rows)
        {
            sb.AppendLine(string.Join(",",
                row.DayText,
                HistoryCsvWriter.EscapeCsv(row.AppName),
                row.TotalReadText,
                row.TotalWriteText,
                row.AnomalyCountText,
                row.PeakHourText,
                row.PeakReadSpeedText,
                row.PeakWriteSpeedText));
        }
        return sb.ToString();
    }

    /// <summary>计算环比百分比:返回带符号的字符串(如 +12.3% / -5.0%),prev≤0 时返回 "—"。</summary>
    private static string DeltaPercent(long cur, long prev)
    {
        if (prev <= 0) return "—";
        double ratio = (cur - prev) * 100.0 / prev;
        return $"{(ratio >= 0 ? "+" : "")}{ratio.ToString("F1", CultureInfo.InvariantCulture)}%";
    }

    /// <summary>
    /// Safely dispatches an action to the UI thread using the injected <see cref="_dispatch"/> boundary.
    /// Never directly executes on an undetermined thread — all writes go through the dispatch
    /// interface so tests can control scheduling via the constructor overload.
    /// Dispatcher shutdown / ObjectDisposed / thread-affinity failures are silently dropped.
    /// Returns true if the action was dispatched without exception.
    /// </summary>
    private bool SafeDispatch(Action action)
    {
        if (_disposed) return false;
        try
        {
            _dispatch(action);
            return true;
        }
        catch (TaskCanceledException) { return false; }
        catch (OperationCanceledException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private bool _disposed;

    // ============== SMART 佐证数据层(Task 3:量纲闭合 + 状态解析,纯函数) ==============

    /// <summary>
    /// 单小时 SMART B/h 计算单元:相邻快照区间的字节按与本地小时的重叠秒数比例分配后的累计值。
    /// 小时 B/h = AllocatedBytes / CoveredSeconds * 3600(在 <see cref="AssembleSmartTrendPoints"/> 换算)。
    /// </summary>
    internal sealed class SmartBphAccumulator
    {
        public double AllocatedReadBytes;

        public double AllocatedWriteBytes;

        public double ReadCoveredSeconds;

        public double WriteCoveredSeconds;

        // 保留聚合覆盖秒数供既有测试/内部调用方使用;新计算按方向使用上面的字段。
        public double CoveredSeconds;
    }

    /// <summary>
    /// SMART B/h 计算纯函数(plan Task 3 Step 4):
    /// 输入按 captured_at 升序的原始累计快照(可含查询范围前的 predecessor)。
    /// 对每个相邻有效点对:
    /// - 计算 deltaBytes 与 deltaSeconds;负值/回绕/时间倒退跳过(不产生 0 点);
    /// - 区间 [prev.Timestamp, current.Timestamp] 的字节按与每个本地小时的重叠秒数比例分配,
    ///   小时显示值 = allocatedBytes / coveredSeconds * 3600(在装配阶段换算);
    /// - 禁止把各间隔的 B/h 再简单 SUM(避免 30min/2h/6h 采样造成倍率膨胀)。
    /// 返回 整点小时起点 → 聚合单元 的映射;无有效区间时返回空映射。
    /// </summary>
    internal static Dictionary<DateTime, SmartBphAccumulator> ComputeSmartBytesPerHour(
        IReadOnlyList<SmartSnapshotRecord> snapshots, DateTime from, DateTime to)
    {
        var hours = new Dictionary<DateTime, SmartBphAccumulator>();
        if (snapshots is null || snapshots.Count < 2 || from > to) return hours;

        SmartSnapshotRecord? prev = null;
        foreach (var cur in snapshots)
        {
            if (prev is not null && cur.CapturedAt > prev.CapturedAt)
            {
                var intervalStart = prev.CapturedAt;
                var intervalEnd = cur.CapturedAt;
                if (intervalEnd > from && intervalStart < to)
                {
                    var deltaSeconds = (intervalEnd - intervalStart).TotalSeconds;
                    if (deltaSeconds > 0)
                    {
                        // 读/写两侧独立处理:先保留编码差分,再按已知量纲换成真实字节。
                        // 未标定型号仍可识别"有编码计数",但不能生成名为真实字节的 SMART 曲线。
                        double? deltaRead = null, deltaWrite = null;
                        if (prev.TotalBytesRead.HasValue && cur.TotalBytesRead.HasValue)
                        {
                            var d = cur.TotalBytesRead.Value - prev.TotalBytesRead.Value;
                            if (d >= 0)
                                deltaRead = DeviceCounterUnits.ForRead(cur).ToKnownRealBytes(
                                    DeviceCounterUnits.ForRead(cur).ToEncodedBytes(d));
                        }
                        if (prev.TotalBytesWritten.HasValue && cur.TotalBytesWritten.HasValue)
                        {
                            var d = cur.TotalBytesWritten.Value - prev.TotalBytesWritten.Value;
                            if (d >= 0)
                                deltaWrite = DeviceCounterUnits.ForWrite(cur).ToKnownRealBytes(
                                    DeviceCounterUnits.ForWrite(cur).ToEncodedBytes(d));
                        }
                        if (deltaRead.HasValue || deltaWrite.HasValue)
                        {
                            AllocateSmartInterval(hours, intervalStart, intervalEnd,
                                deltaRead, deltaWrite, deltaSeconds, from, to);
                        }
                    }
                }
                // 其余情况(时间倒退/零间隔/负差分/回绕)跳过,不产生 0 点
            }
            prev = cur;
            if (cur.CapturedAt > to) break; // 快照升序,后续点对区间必然超出范围
        }
        return hours;
    }

    /// <summary>
    /// 将单个相邻快照区间的字节按与各本地小时的重叠秒数比例分配到小时桶。
    /// 区间先钳制到 [from, to],保证与 OS 侧小时桶的覆盖语义一致。
    /// </summary>
    private static void AllocateSmartInterval(
        Dictionary<DateTime, SmartBphAccumulator> hours,
        DateTime intervalStart, DateTime intervalEnd,
        double? deltaRead, double? deltaWrite, double deltaSeconds,
        DateTime from, DateTime to)
    {
        var start = intervalStart < from ? from : intervalStart;
        var end = intervalEnd > to ? to : intervalEnd;
        if (end <= start) return;

        var hour = new DateTime(start.Year, start.Month, start.Day, start.Hour, 0, 0);
        while (hour < end)
        {
            var hourEnd = hour.AddHours(1);
            var overlapStart = start > hour ? start : hour;
            var overlapEnd = end < hourEnd ? end : hourEnd;
            var overlapSeconds = (overlapEnd - overlapStart).TotalSeconds;
            if (overlapSeconds > 0)
            {
                if (!hours.TryGetValue(hour, out var acc))
                {
                    acc = new SmartBphAccumulator();
                    hours[hour] = acc;
                }
                var ratio = overlapSeconds / deltaSeconds;
                if (deltaRead.HasValue)
                {
                    acc.AllocatedReadBytes += deltaRead.Value * ratio;
                    acc.ReadCoveredSeconds += overlapSeconds;
                }
                if (deltaWrite.HasValue)
                {
                    acc.AllocatedWriteBytes += deltaWrite.Value * ratio;
                    acc.WriteCoveredSeconds += overlapSeconds;
                }
                acc.CoveredSeconds += overlapSeconds;
            }
            hour = hourEnd;
        }
    }

    /// <summary>
    /// 设备侧量化单位(真实字节):取读写两方向中较小的那个,任一方未标定即返回 0。
    /// NVMe DataUnits 固定 512,000 B;已实测标定的 SATA 型号按 <see cref="DeviceCounterUnits"/> 换算;
    /// 未标定型号返回 0 → 对账判 <see cref="ReconcileState.NeedsUnitCalibration"/>,
    /// 不在猜出来的单位上下偏差结论。
    /// </summary>
    internal static long ResolveQuantizationBytes(SmartSnapshotRecord? snapshot)
    {
        var read = DeviceCounterUnits.ForRead(snapshot).QuantizationBytes;
        var write = DeviceCounterUnits.ForWrite(snapshot).QuantizationBytes;
        if (read is null || write is null) return 0;
        return Math.Min(read.Value, write.Value);
    }

    /// <summary>
    /// 对账判定纯函数(设计文档 docs/superpowers/specs/2026-09-21-io-reconciliation-design.md):
    /// 输入 = 相邻两条 SMART 快照 + OS 侧同一窗口的聚合样本,输出 = 状态与两侧字节/比值。
    /// 不读时钟、不查库、不触 UI,固定时刻即可完整单测。
    ///
    /// 三条不可省的正确性前提(顺序即判定优先级):
    /// 1) OS 半边只在应用运行时存在,而设备计数连续增长 → 窗口跨会话或覆盖秒数不足时判
    ///    <see cref="ReconcileState.OsCoverageInsufficient"/>,不得当成"OS 少记";
    /// 2) 分钟行按整分钟对齐,设备增量按 <c>alignedSeconds / windowSeconds</c> 同比例分摊到对齐窗口
    ///    (与 <see cref="ComputeSmartBytesPerHour"/> 对小时桶按比例分配的既有做法一致);
    /// 3) 设备计数是整数单位,小样本下比值天然抖动 → 可用方向的 OS 或设备任一侧增量不足
    ///    <c>minQuantumMultiple × 量化单位</c> 就判 SmallSample 只记 ratio(spec §3"任一侧"),
    ///    某方向没有设备计数时只让该方向无结论,不压掉另一方向;
    ///    唯一例外:设备计数整窗未动而 OS 记了字节(ratio=+∞)且 OS 侧达到 minBytes,判 OsOverReports;
    ///    OS 侧不足 minBytes 仍判 SmallSample,避免 32 MiB 量化下的小写入被误报为"OS 多记"。
    /// </summary>
    internal static ReconcileOutcome EvaluateReconciliationWindow(
        SmartSnapshotRecord? prev,
        SmartSnapshotRecord? cur,
        OsWindowSample os,
        double coverageFloor = 0.98,
        double relativeTolerance = 0.05,
        int minQuantumMultiple = 40)
    {
        var windowSeconds = prev is not null && cur is not null
            ? (cur.CapturedAt - prev.CapturedAt).TotalSeconds
            : 0.0;
        var quantization = ResolveQuantizationBytes(cur);
        var aligned = os?.AlignedSeconds ?? 0.0;

        ReconcileOutcome Make(ReconcileState state, long? dRead, long? dWrite, double? rRatio, double? wRatio)
            => new(state, dRead, dWrite, os?.ReadBytes ?? 0, os?.WriteBytes ?? 0,
                   rRatio, wRatio, windowSeconds, os?.CoveredSeconds ?? 0, aligned, quantization);

        if (prev is null || cur is null || windowSeconds <= 0) return Make(ReconcileState.NotCollected, null, null, null, null);
        if (os is null || !os.Available || os.HasMonitoringGap || os.IntersectingSessionCount != 1)
        {
            // 盘符映射不可得 / 窗口跨会话(含零个相交会话)都归到这里:OS 半边不成立。
            return Make(ReconcileState.OsCoverageInsufficient, null, null, null, null);
        }
        if (windowSeconds > 0 && os.CoveredSeconds / windowSeconds < coverageFloor)
            return Make(ReconcileState.OsCoverageInsufficient, null, null, null, null);

        // 设备侧差分先按采集编码判断计数是否存在;只有单位已知才换成真实字节参与量化与比值。
        // 库里的 SATA 值仍是"原始计数 × 512"估计值,未标定时不能把它冒充真实字节。
        var readUnit = DeviceCounterUnits.ForRead(cur);
        var writeUnit = DeviceCounterUnits.ForWrite(cur);
        var encodedRead = readUnit.ToEncodedBytes(Delta(prev.TotalBytesRead, cur.TotalBytesRead));
        var encodedWrite = writeUnit.ToEncodedBytes(Delta(prev.TotalBytesWritten, cur.TotalBytesWritten));
        if (encodedRead is null && encodedWrite is null)
        {
            // 本窗口拿不到任何设备侧依据:属性根本没有(机械盘无 241/242)、整盘读取失败,
            // 或读写两侧同时回绕/负差分。两者对上层是同一件事 —— 无法校验。
            return Make(ReconcileState.NoDeviceCounter, null, null, null, null);
        }

        // 单位未标定(SATA 241/242 由厂商自定义):比值算出来也没有意义,交状态机自己标注。
        // 排在"设备侧有没有计数"之后 —— 机械盘根本没有 241/242,那不是"待标定"而是"无计数可比"。
        // 设备字节一律不写:未换算的差分不是"真实字节",写进库会让该列语义分裂。
        if (quantization <= 0) return Make(ReconcileState.NeedsUnitCalibration, null, null, null, null);

        var dRead = readUnit.ToKnownRealBytes(encodedRead);
        var dWrite = writeUnit.ToKnownRealBytes(encodedWrite);
        if (dRead is null && dWrite is null)
        {
            // 已知单位但编码不是完整计数步长,无法安全换算任何真实字节。
            return Make(ReconcileState.NoDeviceCounter, null, null, null, null);
        }


        // 窗口里连一整个分钟行都放不下 → 两侧口径不可能可比,只登记不判定。
        if (aligned <= 0) return Make(ReconcileState.SmallSample, null, null, null, null);

        // 分摊到与 OS 相同的对齐窗口。
        var share = aligned / windowSeconds;
        var devRead = dRead is null ? (long?)null : (long)Math.Round(dRead.Value * share);
        var devWrite = dWrite is null ? (long?)null : (long)Math.Round(dWrite.Value * share);

        double? readRatio = Ratio(devRead, os.ReadBytes);
        double? writeRatio = Ratio(devWrite, os.WriteBytes);

        // 防非正/溢出回绕为负:minQuantumMultiple <= 0 或乘积溢出时饱和到 long.MaxValue,
        // 保持"样本不足"的保守判定,不让异常输入跳过 SmallSample 保护。
        var minBytes = quantization <= 0 || minQuantumMultiple <= 0 || quantization > long.MaxValue / minQuantumMultiple
            ? long.MaxValue
            : quantization * minQuantumMultiple;
        var sides = new (ReconcileState Judge, double Severity)[]
        {
            Side(devRead, os.ReadBytes, readRatio, minBytes, relativeTolerance),
            Side(devWrite, os.WriteBytes, writeRatio, minBytes, relativeTolerance),
        };

        // 优先级:超容差(取偏差更大的方向) > 任一方向样本不足 > 全部方向都在容差内。
        // 一个方向的超差不能被另一个方向的"在容差内"掩盖;SmallSample 才表示该方向的量化
        // 噪声不足以判定。NoDeviceCounter 仅表示该方向没有设备依据,不应压掉另一方向的结论。
        var verdict =
            sides.Any(x => x.Judge == ReconcileState.OsOverReports || x.Judge == ReconcileState.OsUnderReports)
                ? sides.Where(x => x.Judge == ReconcileState.OsOverReports || x.Judge == ReconcileState.OsUnderReports)
                       .OrderByDescending(x => x.Severity).First().Judge
                : sides.Any(x => x.Judge == ReconcileState.SmallSample)
                    ? ReconcileState.SmallSample
                    : ReconcileState.WithinTolerance;
        return Make(verdict, devRead, devWrite, readRatio, writeRatio);
    }

    private static long? Delta(long? previous, long? current)
    {
        if (previous is null || current is null) return null;
        var d = current.Value - previous.Value;
        return d >= 0 ? d : null;
    }

    /// <summary>OS/设备比值。设备侧为 0 而 OS 侧有字节 → 正无穷(OS 无中生有);设备侧不可用 → null。</summary>
    private static double? Ratio(long? deviceBytes, long osBytes)
    {
        if (deviceBytes is null) return null;
        if (deviceBytes.Value > 0) return osBytes / (double)deviceBytes.Value;
        return osBytes > 0 ? double.PositiveInfinity : null;
    }

    private static (ReconcileState Judge, double Severity) Side(
        long? deviceBytes, long osBytes, double? ratio, long minBytes, double tolerance)
    {
        if (deviceBytes is null) return (ReconcileState.NoDeviceCounter, 0);
        if (ratio is null) return (ReconcileState.SmallSample, 0);
        // 设备计数整窗未动而 OS 记到字节:OS 侧达到最小样本才判"口径错配"强信号;
        // 小样本(如 32 MiB 量化下的几 MB 写入)可能只是量化/采样噪声,只记 ratio 不判偏差。
        if (double.IsPositiveInfinity(ratio.Value))
        {
            return osBytes >= minBytes
                ? (ReconcileState.OsOverReports, double.MaxValue)
                : (ReconcileState.SmallSample, 0);
        }
        // spec §3:OS 或设备任一侧增量不足 minBytes 都只记 ratio 不判定 —— 设备侧小样本的比值是
        // 量化噪声,OS 侧小样本的比值没有分母依据;单侧不足不下偏差结论。
        if (deviceBytes.Value < minBytes || osBytes < minBytes) return (ReconcileState.SmallSample, 0);
        var deviation = Math.Abs(ratio.Value - 1.0);
        if (deviation <= tolerance) return (ReconcileState.WithinTolerance, deviation);
        return ratio.Value > 1.0
            ? (ReconcileState.OsOverReports, deviation)
            : (ReconcileState.OsUnderReports, deviation);
    }

    /// <summary>
    /// 装配 SMART/OS 双源趋势点(plan Task 3 Step 5):
    /// 小时轴 = [from, to] 的整点;SMART 值 = 分配字节/覆盖秒数×3600;
    /// OS 值 = disk_minute_stats 小时 SUM(真实覆盖小时,范围外 null);
    /// HasData = 任一侧有真实值;空洞不补 0,由图表按 null/HasData=false 断线。
    /// </summary>
    internal static List<SmartTrendPoint> AssembleSmartTrendPoints(
        IReadOnlyDictionary<DateTime, SmartBphAccumulator> smartHours,
        IReadOnlyList<DiskTrendHour> osHours,
        DateTime from, DateTime to)
    {
        var points = new List<SmartTrendPoint>();
        var smartMap = smartHours ?? new Dictionary<DateTime, SmartBphAccumulator>();
        var osByHour = new Dictionary<DateTime, DiskTrendHour>();
        if (osHours is not null)
        {
            foreach (var h in osHours)
            {
                if (h.HasData && !osByHour.ContainsKey(h.Hour)) osByHour[h.Hour] = h;
            }
        }

        var hour = new DateTime(from.Year, from.Month, from.Day, from.Hour, 0, 0);
        var hourEnd = new DateTime(to.Year, to.Month, to.Day, to.Hour, 0, 0);
        if (hour > hourEnd) return points;

        for (; hour <= hourEnd; hour = hour.AddHours(1))
        {
            smartMap.TryGetValue(hour, out var smart);
            osByHour.TryGetValue(hour, out var os);
            double? smartRead = null, smartWrite = null, osRead = null, osWrite = null;
            if (smart is not null)
            {
                var readCovered = smart.ReadCoveredSeconds > 0
                    ? smart.ReadCoveredSeconds
                    : smart.AllocatedReadBytes != 0 ? smart.CoveredSeconds : 0;
                var writeCovered = smart.WriteCoveredSeconds > 0
                    ? smart.WriteCoveredSeconds
                    : smart.AllocatedWriteBytes != 0 ? smart.CoveredSeconds : 0;
                if (readCovered > 0)
                    smartRead = smart.AllocatedReadBytes / readCovered * 3600.0;
                if (writeCovered > 0)
                    smartWrite = smart.AllocatedWriteBytes / writeCovered * 3600.0;
            }
            if (os is not null)
            {
                osRead = os.ReadBytes;
                osWrite = os.WriteBytes;
            }
            points.Add(new SmartTrendPoint
            {
                Timestamp = hour,
                SmartReadBytesPerHour = smartRead,
                SmartWriteBytesPerHour = smartWrite,
                OsReadBytesPerHour = osRead,
                OsWriteBytesPerHour = osWrite,
                HasData = smart is not null || os is not null
            });
        }
        return points;
    }

    /// <summary>
    /// 健康指标点(已用寿命/通电小时):过滤 [from, to] 内至少一个指标非空的记录。
    /// 绝对累计值,不做差分。
    /// </summary>
    internal static List<SmartHealthPoint> BuildSmartHealthPoints(
        IReadOnlyList<SmartSnapshotRecord> snapshots, DateTime from, DateTime to)
    {
        var points = new List<SmartHealthPoint>();
        if (snapshots is null) return points;
        foreach (var s in snapshots)
        {
            if (s.CapturedAt < from || s.CapturedAt > to) continue;
            if (s.WearPercent is null && s.PowerOnHours is null) continue;
            points.Add(new SmartHealthPoint
            {
                Timestamp = s.CapturedAt,
                WearPercent = s.WearPercent,
                PowerOnHours = s.PowerOnHours,
                HasData = true
            });
        }
        return points;
    }

    /// <summary>
    /// SMART 无数据状态解析(plan Task 3 Step 6,优先级从上到下,只使用可由现有字段推导的状态):
    /// ① Transport=Unknown 且 Error 明确表示"不支持" → "该盘不支持 SMART";
    /// ② 最新记录 Error 非空且无可用累计值 → "SMART 读取失败";
    /// ③ 有效快照数(含累计值)为 1 → "仅一个快照,不可差分";
    /// ④ 范围内无有效点 → "该范围无历史";
    /// 无任何可选序列号 → "还没有可用的硬盘数据";
    /// 有数据时返回 null(无需状态文案)。
    /// </summary>
    internal static string? ResolveSmartStatus(
        bool hasAnySerial,
        SmartSnapshotRecord? latest,
        int usableSnapshotCount,
        bool hasPointsInRange)
    {
        if (!hasAnySerial) return L.Get("History.Smart.Status.NoDiskData");
        if (IsSmartUnsupported(latest)) return L.Get("History.Smart.Status.Unsupported");
        if (latest is not null && !string.IsNullOrWhiteSpace(latest.Error) && !HasSmartCumulativeValues(latest))
            return L.Get("History.Smart.Status.ReadFailed");
        if (usableSnapshotCount == 1) return L.Get("History.Smart.Status.SingleSnapshot");
        if (!hasPointsInRange) return L.Get("History.Smart.Status.NoRangeData");
        return null;
    }

    /// <summary>
    /// 是否可由现有字段证明"不支持 SMART":Transport=Unknown 且 Error 含明确不支持标记。
    /// 无法由字段证明"不支持"时不得猜测(其余失败一律落入其他状态)。
    /// </summary>
    internal static bool IsSmartUnsupported(SmartSnapshotRecord? record)
    {
        if (record is null) return false;
        if (!string.Equals(record.Transport, "Unknown", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(record.Error)) return false;
        return record.Error.Contains("not supported", StringComparison.OrdinalIgnoreCase)
            || record.Error.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
            || record.Error.Contains("不支持", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>记录是否含可用累计读写值(可参与差分)。</summary>
    internal static bool HasSmartCumulativeValues(SmartSnapshotRecord? record)
        => record is not null && (record.TotalBytesRead.HasValue || record.TotalBytesWritten.HasValue);

    // ============== SMART 佐证页状态与查询(Task 4:趋势折线 UI) ==============

    /// <summary>SMART 查询版本号(latest-wins):盘选择/范围变化触发取消旧查询、重建序列和状态。</summary>
    private int _smartQueryVersion;

    /// <summary>可选物理盘序列号列表(SMART 佐证页盘选择下拉)。</summary>
    [ObservableProperty]
    private ObservableCollection<string> _smartSerials = new();

    /// <summary>SMART 佐证页的用户可见物理盘摘要。Serial 仍作为稳定选择键。</summary>
    [ObservableProperty]
    private ObservableCollection<SmartDiskOption> _smartDiskOptions = new();

    /// <summary>当前选中的物理盘摘要(型号、接口、寿命状态和读取状态)。</summary>
    [ObservableProperty]
    private SmartDiskOption? _selectedSmartDiskOption;

    // SMART 选项刷新会重建 ItemsSource。刷新期间忽略控件暂时发出的 null，
    // 以免 ComboBox 的同步时序清掉当前摘要和趋势选择。
    private bool _isRefreshingSmartDiskOptions;
    private bool _isSynchronizingSmartDiskSelection;
    private bool _isApplyingSmartQueryResult;

    private int _smartWearWarningPercent = 80;
    private int _smartWearCriticalPercent = 95;

    /// <summary>当前选中的物理盘序列号;选择变化自动重新查询。</summary>
    [ObservableProperty]
    private string? _selectedSmartSerial;

    /// <summary>趋势范围档位:"30d" 或 "365d"。</summary>
    [ObservableProperty]
    private string _smartTrendRange = "30d";

    /// <summary>是否正在查询 SMART 趋势(查询中禁用交互)。</summary>
    [ObservableProperty]
    private bool _isQueryingSmart;

    /// <summary>是否存在可绘制的 SMART/OS 趋势数据(控制图表区可见性)。</summary>
    [ObservableProperty]
    private bool _hasSmartTrendData;

    /// <summary>是否存在可导出的 SMART 快照范围(当前已选物理盘有记录即可导出空值/错误字段)。</summary>
    [ObservableProperty]
    private bool _hasSmartExportData;

    /// <summary>SMART 物理盘选择器是否有可展示的盘。</summary>
    [ObservableProperty]
    private bool _hasSmartDiskOptions;

    /// <summary>SMART 物理盘选择器无数据时的明确提示，避免摘要区域出现空白。</summary>
    [ObservableProperty]
    private string _smartDiskSelectionStatusText = L.Get("History.Smart.DiskSelection.Reading");

    partial void OnHasSmartDiskOptionsChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSmartEnableCta));
        OnPropertyChanged(nameof(ShowSmartTab));
    }
    partial void OnSmartDiskSelectionStatusTextChanged(string value) => OnPropertyChanged(nameof(ShowSmartEnableCta));

    /// <summary>读 B/h 图是否存在 SMART 或 OS 数据。</summary>
    [ObservableProperty]
    private bool _hasSmartReadData;

    /// <summary>写 B/h 图是否存在 SMART 或 OS 数据。</summary>
    [ObservableProperty]
    private bool _hasSmartWriteData;

    /// <summary>已用寿命图是否存在有效数据。</summary>
    [ObservableProperty]
    private bool _hasSmartWearData;

    /// <summary>当前范围/历史是否至少有一条可用寿命百分比记录。</summary>
    [ObservableProperty]
    private bool _isSmartWearSupported;

    /// <summary>寿命百分比不可用时给普通用户的解释。</summary>
    [ObservableProperty]
    private string _smartWearUnavailableText = L.Get("History.Smart.WearUnavailableDefault");

    /// <summary>通电小时图是否存在有效数据。</summary>
    [ObservableProperty]
    private bool _hasSmartPowerData;

    /// <summary>状态文案:四类无数据状态 / 查询失败 / 有数据时的区间摘要。</summary>
    [ObservableProperty]
    private string _smartStatusText = string.Empty;

    /// <summary>状态文案区是否可见(非空即显示)。</summary>
    [ObservableProperty]
    private bool _hasSmartStatus;

    partial void OnSmartStatusTextChanged(string value)
    {
        HasSmartStatus = !string.IsNullOrEmpty(value);
        OnPropertyChanged(nameof(ShowSmartEnableCta));
    }

    /// <summary>
    /// SMART 没有任何可用硬盘数据(状态区显示"还没有可用的硬盘数据")。
    /// 取代对 <see cref="SmartStatusText"/> 文案的反查,驱动"前往设置"CTA。
    /// </summary>
    [ObservableProperty]
    private bool _hasNoSmartDiskData;

    /// <summary>
    /// SMART 物理盘选择器显示"请先启用 SMART 采集"提示。
    /// 取代对 <see cref="SmartDiskSelectionStatusText"/> 文案的反查,驱动"前往设置"CTA。
    /// </summary>
    [ObservableProperty]
    private bool _isSmartSelectionHintVisible;

    partial void OnHasNoSmartDiskDataChanged(bool value) => OnPropertyChanged(nameof(ShowSmartEnableCta));
    partial void OnIsSmartSelectionHintVisibleChanged(bool value) => OnPropertyChanged(nameof(ShowSmartEnableCta));

    /// <summary>SMART 未启用/无快照时显示「前往设置」CTA。</summary>
    public bool ShowSmartEnableCta =>
        !HasSmartDiskOptions
        || HasNoSmartDiskData
        || IsSmartSelectionHintVisible;

    /// <summary>设置中是否启用 SMART 采集。未启用且无历史数据时隐藏 SMART Tab。</summary>
    [ObservableProperty]
    private bool _isSmartCollectionEnabled;

    /// <summary>启用 SMART、已有物理盘选项或已有磨损告警时显示 Tab,否则隐藏以免空页打扰。</summary>
    public bool ShowSmartTab => IsSmartCollectionEnabled || HasSmartDiskOptions || HasSmartAlerts;

    partial void OnIsSmartCollectionEnabledChanged(bool value) => OnPropertyChanged(nameof(ShowSmartTab));

    /// <summary>OS 对照实际数据起始时刻(由 QueryDiskTrendHours 返回);null = 无 OS 对照。</summary>
    [ObservableProperty]
    private DateTime? _osCoverageStart;

    /// <summary>OS 对照可用性分段提示(按实际 OsCoverageStart 推导,范围外缺口不补 0)。</summary>
    [ObservableProperty]
    private string? _smartOsCoverageText;

    /// <summary>读 B/h 双源序列:SMART(实线) + OS(虚线)。</summary>
    [ObservableProperty]
    private ObservableCollection<MiniSeries> _smartReadSeries = new();

    /// <summary>写 B/h 双源序列:SMART(实线) + OS(虚线)。</summary>
    [ObservableProperty]
    private ObservableCollection<MiniSeries> _smartWriteSeries = new();

    /// <summary>已用寿命独立图序列(绝对值,不做差分)。</summary>
    [ObservableProperty]
    private ObservableCollection<MiniSeries> _smartWearSeries = new();

    /// <summary>通电小时独立图序列(绝对累计值,不做差分)。</summary>
    [ObservableProperty]
    private ObservableCollection<MiniSeries> _smartPowerSeries = new();

    // ============== SMART 佐证页:天×盘热力图状态(Task 5) ==============

    /// <summary>天×盘热力图列标签(规范化映射盘列表,列数 = 盘数)。</summary>
    [ObservableProperty]
    private ObservableCollection<string> _smartDiskHeatmapDiskLabels = new();

    /// <summary>天×盘热力图行集合(每行 = 一个请求范围内的日期 + 每个映射盘一个单元格)。</summary>
    [ObservableProperty]
    private ObservableCollection<DiskHeatmapRow> _smartDiskHeatmapRows = new();

    /// <summary>天×盘热力图是否有可绘制数据(控制网格/图例可见性;完全超出覆盖范围时显示空态而非全零网格)。</summary>
    [ObservableProperty]
    private bool _hasSmartDiskHeatmap;

    /// <summary>天×盘热力图空态/说明文案(无映射盘、无 OS 统计等)。</summary>
    [ObservableProperty]
    private string _smartDiskHeatmapStatusText = string.Empty;

    /// <summary>天×盘热力图空态文案是否可见。</summary>
    [ObservableProperty]
    private bool _hasSmartDiskHeatmapStatus;

    partial void OnSmartDiskHeatmapStatusTextChanged(string value)
        => HasSmartDiskHeatmapStatus = !string.IsNullOrEmpty(value);

    /// <summary>当前选中的天×盘热力图单元格(供明细面板绑定)。null 时不显示明细。</summary>
    [ObservableProperty]
    private DiskHeatCell? _selectedSmartDiskHeatCell;

    /// <summary>是否已选中天×盘热力图单元格(控制明细面板可见性)。</summary>
    [ObservableProperty]
    private bool _hasSelectedSmartDiskHeatCell;

    partial void OnSelectedSmartDiskHeatCellChanged(DiskHeatCell? value)
        => HasSelectedSmartDiskHeatCell = value is not null;

    /// <summary>选中天×盘热力图单元格:更新 SelectedSmartDiskHeatCell 并显示明细。</summary>
    [RelayCommand]
    public void SelectSmartDiskHeatCell(DiskHeatCell? cell)
    {
        SelectedSmartDiskHeatCell = cell;
    }

    /// <summary>清除天×盘热力图单元格选择:隐藏明细面板。</summary>
    [RelayCommand]
    public void ClearSelectedSmartDiskHeatCell()
    {
        SelectedSmartDiskHeatCell = null;
    }

    /// <summary>
    /// 刷新 SMART 序列号列表(历史页激活时调用,底层 ListSmartSerials)。
    /// 列表变化后保留有效选择,否则选择第一项并查询;空列表清空状态。
    /// 不依赖一次性构造缓存:每次页面激活都重新读取。
    /// </summary>
    internal void SetSmartWearThresholds(int warningPercent, int criticalPercent)
    {
        if (warningPercent < 0 || criticalPercent > 100 || warningPercent >= criticalPercent)
        {
            warningPercent = 80;
            criticalPercent = 95;
        }

        if (_smartWearWarningPercent == warningPercent
            && _smartWearCriticalPercent == criticalPercent)
        {
            return;
        }

        _smartWearWarningPercent = warningPercent;
        _smartWearCriticalPercent = criticalPercent;
        if (SmartDiskOptions.Count > 0)
        {
            RefreshSmartSerials();
        }
    }

    public void RefreshSmartSerials()
    {
        var previousSerial = SelectedSmartSerial;
        var (serials, latestSnapshots) = QuerySmartDiskSources();
        ApplySmartSerials(serials, latestSnapshots, previousSerial);
    }

    /// <summary>SMART Tab 首次打开时在后台读取序列号与最近快照,UI 线程只应用结果。</summary>
    public async Task RefreshSmartSerialsAsync()
    {
        if (_disposed) return;
        var version = ++_smartSerialsRefreshVersion;
        var previousSerial = SelectedSmartSerial;
        try
        {
            var (serials, latestSnapshots) = await Task.Run(QuerySmartDiskSources).ConfigureAwait(false);
            if (_disposed || version != _smartSerialsRefreshVersion) return;
            _dispatch(() =>
            {
                if (_disposed || version != _smartSerialsRefreshVersion) return;
                ApplySmartSerials(serials, latestSnapshots, previousSerial);
            });
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "HistoryViewModel.RefreshSmartSerialsAsync");
        }
    }

    /// <summary>SMART Tab 激活入口:已有序列号时只刷新告警列表,否则先加载序列号。</summary>
    public Task EnsureSmartDataAsync()
    {
        TaskCompletionSource starter;
        lock (_ensureSmartDataGate)
        {
            if (_ensureSmartDataTask is { IsCompleted: false } inFlight)
            {
                return inFlight;
            }

            starter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ensureSmartDataTask = starter.Task;
        }

        _ = RunEnsureSmartDataAsync(starter);
        return starter.Task;
    }

    private async Task RunEnsureSmartDataAsync(TaskCompletionSource completion)
    {
        try
        {
            await Task.Yield();
            if (SmartDiskOptions.Count == 0)
            {
                await RefreshSmartSerialsAsync();
            }
            QuerySmartAlerts();
            completion.TrySetResult();
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
        finally
        {
            lock (_ensureSmartDataGate)
            {
                if (ReferenceEquals(_ensureSmartDataTask, completion.Task))
                {
                    _ensureSmartDataTask = null;
                }
            }
        }
    }

    private (List<string> Serials, List<SmartSnapshotRecord?> LatestSnapshots) QuerySmartDiskSources()
    {
        List<string> serials;
        try
        {
            serials = _store.ListSmartSerials();
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "HistoryViewModel.RefreshSmartSerials");
            serials = new List<string>();
        }

        var latestSnapshots = new List<SmartSnapshotRecord?>(serials.Count);
        foreach (var serial in serials)
        {
            latestSnapshots.Add(_store.GetLatestSmartSnapshot(serial));
        }
        return (serials, latestSnapshots);
    }

    private void ApplySmartSerials(
        IReadOnlyList<string> serials,
        IReadOnlyList<SmartSnapshotRecord?> latestSnapshots,
        string? previousSerial)
    {
        var options = new List<SmartDiskOption>(serials.Count);
        for (var i = 0; i < serials.Count; i++)
        {
            var latest = i < latestSnapshots.Count ? latestSnapshots[i] : null;
            options.Add(SmartDiskOption.FromSnapshot(
                latest,
                _smartWearWarningPercent,
                _smartWearCriticalPercent));
        }

        var selectedOption = options.FirstOrDefault(option =>
            !string.IsNullOrWhiteSpace(previousSerial)
            && string.Equals(option.Serial, previousSerial, StringComparison.OrdinalIgnoreCase))
            ?? options.FirstOrDefault();

        _isRefreshingSmartDiskOptions = true;
        try
        {
            SmartSerials.Clear();
            foreach (var s in serials) SmartSerials.Add(s);
            SmartDiskOptions.Clear();
            foreach (var option in options) SmartDiskOptions.Add(option);

            HasSmartDiskOptions = selectedOption is not null;
            HasSmartExportData = selectedOption is not null;
            // 数据源变化后清空导出反馈,避免残留上一盘的"已导出到 …"文案
            SmartExportStatusText = string.Empty;
            SelectedSmartSerial = selectedOption?.Serial;
            SelectedSmartDiskOption = selectedOption;
        }
        finally
        {
            _isRefreshingSmartDiskOptions = false;
        }

        if (selectedOption is null)
        {
            HasSmartExportData = false;
            IsSmartSelectionHintVisible = true;
            SmartDiskSelectionStatusText = L.Get("History.Smart.DiskSelection.Empty");
            ResetSmartState(L.Get("History.Smart.Status.NoDiskData"), hasNoDiskData: true);
            return;
        }

        IsSmartSelectionHintVisible = false;
        SmartDiskSelectionStatusText = string.Empty;
        // 保留有效选择或选中第一项;统一在集合和摘要稳定后查询一次。
        QuerySmartTrend();
    }

    partial void OnSelectedSmartDiskOptionChanged(SmartDiskOption? value)
    {
        if (_isRefreshingSmartDiskOptions
            || _isSynchronizingSmartDiskSelection
            || _isApplyingSmartQueryResult)
        {
            return;
        }

        var serial = value?.Serial;
        if (string.Equals(SelectedSmartSerial, serial, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _isSynchronizingSmartDiskSelection = true;
        try
        {
            SelectedSmartSerial = serial;
        }
        finally
        {
            _isSynchronizingSmartDiskSelection = false;
        }
    }

    partial void OnSelectedSmartSerialChanged(string? value)
    {
        // 切换物理盘后清空导出反馈,避免残留上一盘的"已导出到 …"文案
        SmartExportStatusText = string.Empty;
        if (_isRefreshingSmartDiskOptions)
        {
            return;
        }
        SelectedSmartDiskOption = string.IsNullOrEmpty(value)
            ? null
            : SmartDiskOptions.FirstOrDefault(o =>
                string.Equals(o.Serial, value, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(value))
        {
            HasSmartExportData = false;
            ResetSmartState(L.Get("History.Smart.Status.NoDiskData"), hasNoDiskData: true);
            return;
        }
        HasSmartExportData = true;
        QuerySmartTrend();
    }

    /// <summary>清空 SMART 页图表与状态;statusText 非空时写入状态区。</summary>
    /// <param name="statusText">状态区文案。</param>
    /// <param name="hasNoDiskData">是否标记"没有任何可用硬盘数据"空态(驱动"前往设置"CTA)。</param>
    private void ResetSmartState(string? statusText, bool hasNoDiskData = false)
    {
        ++_smartQueryVersion; // 取消在途查询
        IsQueryingSmart = false;
        SmartReadSeries.Clear();
        SmartWriteSeries.Clear();
        SmartWearSeries.Clear();
        SmartPowerSeries.Clear();
        SmartDiskHeatmapRows.Clear();
        SmartDiskHeatmapDiskLabels.Clear();
        HasSmartDiskHeatmap = false;
        SmartDiskHeatmapStatusText = string.Empty;
        SelectedSmartDiskHeatCell = null;
        HasSmartTrendData = false;
        HasNoSmartDiskData = hasNoDiskData;
        SmartStatusText = statusText ?? string.Empty;
        SmartOsCoverageText = null;
        OsCoverageStart = null;
        HasSmartReadData = false;
        HasSmartWriteData = false;
        HasSmartWearData = false;
        HasSmartPowerData = false;
        IsSmartWearSupported = false;
        SmartWearUnavailableText = L.Get("History.Smart.WearUnavailableDefault");
    }

    /// <summary>切换 SMART 趋势范围档位(30d/365d)并重新查询;寿命提醒列表同区间联动刷新。</summary>
    [RelayCommand]
    public void SetSmartTrendRange(string range)
    {
        if (range != "365d") range = "30d";
        if (SmartTrendRange == range) return;
        SmartTrendRange = range;
        SmartAlertRangeText = range == "365d"
            ? L.Get("History.Range.Last365Days")
            : L.Get("History.Range.Last30Days");
        // 范围变化后清空导出反馈,避免残留上一范围的"已导出到 …"文案
        SmartExportStatusText = string.Empty;
        QuerySmartTrend();
        QuerySmartAlerts();
    }

    /// <summary>按当前盘选择与范围发起 SMART 趋势查询(latest-wins)。</summary>
    [RelayCommand]
    public void QuerySmartTrend()
    {
        _ = QuerySmartTrendAsync(SelectedSmartSerial, SmartTrendRange);
    }

    /// <summary>
    /// SMART 佐证页独立查询:SMART 累计差分 B/h + OS 系统统计 B/h 双源装配、
    /// 已用寿命/通电小时健康点、四类无数据状态解析与 Windows 覆盖提示。
    /// 范围外缺口保持 null/NaN,由图表断线,不补 0。
    /// </summary>
    internal static string FormatSmartRange(DateTime from, DateTime to)
    {
        var format = from.Year != to.Year ? "yyyy-MM-dd" : "MM-dd";
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        return L.Format(
            "History.Smart.Range",
            from.ToString(format, culture),
            to.ToString(format, culture));
    }

    internal static string FormatSmartCoverage(DateTime timestamp, DateTime from, DateTime to)
    {
        var format = from.Year != to.Year || timestamp.Year != from.Year
            ? "yyyy-MM-dd HH:mm"
            : "MM-dd HH:mm";
        return timestamp.ToString(format, System.Globalization.CultureInfo.InvariantCulture);
    }

    internal async Task QuerySmartTrendAsync(string? serial, string range)
    {
        if (string.IsNullOrEmpty(serial))
        {
            ResetSmartState(L.Get("History.Smart.Status.NoDiskData"), hasNoDiskData: true);
            return;
        }
        var myVersion = ++_smartQueryVersion;
        IsQueryingSmart = true;
        // 立即清空旧图表与热力图:范围/盘变化后旧序列不得残留
        SmartReadSeries.Clear();
        SmartWriteSeries.Clear();
        SmartWearSeries.Clear();
        SmartPowerSeries.Clear();
        SmartDiskHeatmapRows.Clear();
        SmartDiskHeatmapDiskLabels.Clear();
        HasSmartDiskHeatmap = false;
        SmartDiskHeatmapStatusText = string.Empty;
        SelectedSmartDiskHeatCell = null;
        HasSmartTrendData = false;
        HasSmartReadData = false;
        HasSmartWriteData = false;
        HasSmartWearData = false;
        HasSmartPowerData = false;
        HasNoSmartDiskData = false;
        SmartStatusText = string.Empty;
        SmartOsCoverageText = null;
        OsCoverageStart = null;

        var from = range == "365d" ? DateTime.Now.AddDays(-365) : DateTime.Now.AddDays(-30);
        var to = DateTime.Now;
        try
        {
            var smartResult = await Task.Run(() =>
            {
                // 查询范围前 2 小时用于取 predecessor(首个差分区间可能跨入范围)
                var snapshots = _store.QuerySmartSnapshots(serial, from.AddHours(-2), to, throwOnError: true);
                var latest = _store.GetLatestSmartSnapshot(serial);
                var drives = latest is null
                    ? Array.Empty<string>()
                    : HistoryStore.ParseLogicalDrives(latest.LogicalDrives);

                var smartHours = ComputeSmartBytesPerHour(snapshots, from, to);
                List<DiskTrendHour> osHours = new();
                DateTime? osEarliest = null;
                if (drives.Count > 0)
                {
                    var osResult = _store.QueryDiskTrendHours(drives, from, to);
                    osHours = osResult.Points.ToList();
                    osEarliest = osResult.EarliestDataAt;
                }
                var points = AssembleSmartTrendPoints(smartHours, osHours, from, to);
                var health = BuildSmartHealthPoints(snapshots, from, to);
                var wearSupported = snapshots.Any(s => s.WearPercent is >= 0 and <= 255);

                // 天×盘热力图(Task 5):按"请求范围日期 × 映射盘"装配;
                // 覆盖范围内缺失组合补 0,覆盖范围外 HasData=false,完全超出 → 空态。
                var dayHeatmap = _store.QueryDiskDayHeatmap(from, to);
                var heatmap = BuildSmartDiskHeatmap(dayHeatmap, drives, from, to);

                // 状态:有效快照数(含累计值)决定"仅一个快照"判定;范围内无任何快照则走"该范围无历史"
                int usable = snapshots.Count(s => s.TotalBytesRead.HasValue || s.TotalBytesWritten.HasValue);
                int usableCount = usable > 0 ? usable : (snapshots.Count > 0 ? 1 : 0);
                var status = ResolveSmartStatus(true, latest, usableCount,
                    points.Any(p => p.HasData) || health.Count > 0);
                return (points, health, status, osEarliest, drives.Count, heatmap.Rows,
                    heatmap.DiskLabels, heatmap.StatusText, latest, wearSupported);
            });
            var (points, health, status, osEarliest, driveCount, heatRows, diskLabels,
                heatmapStatus, latest, wearSupported) = smartResult;
            // dispatch-shutdown exceptions caught silently — window gone, not a DB failure
            try { _dispatch(() =>
            {
                if (myVersion != _smartQueryVersion) return;
                OsCoverageStart = osEarliest;
                var selectedOption = SmartDiskOption.FromSnapshot(
                    latest,
                    _smartWearWarningPercent,
                    _smartWearCriticalPercent,
                    wearSupported);
                var optionIndex = -1;
                for (var index = 0; index < SmartDiskOptions.Count; index++)
                {
                    if (string.Equals(
                        SmartDiskOptions[index].Serial,
                        selectedOption.Serial,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        optionIndex = index;
                        break;
                    }
                }
                _isApplyingSmartQueryResult = true;
                try
                {
                    if (optionIndex >= 0 && optionIndex < SmartDiskOptions.Count)
                    {
                        SmartDiskOptions[optionIndex] = selectedOption;
                    }
                    // 先把新对象放回 ItemsSource，再更新 SelectedItem；否则 ComboBox 会短暂找不到
                    // 选中对象并把摘要反写为空。
                    SelectedSmartDiskOption = selectedOption;
                }
                finally
                {
                    _isApplyingSmartQueryResult = false;
                }
                IsSmartWearSupported = wearSupported;
                SmartWearUnavailableText = selectedOption.HealthDescription;

                bool hasSmartRead = points.Any(p => p.SmartReadBytesPerHour.HasValue);
                bool hasSmartWrite = points.Any(p => p.SmartWriteBytesPerHour.HasValue);
                bool hasOsRead = points.Any(p => p.OsReadBytesPerHour.HasValue);
                bool hasOsWrite = points.Any(p => p.OsWriteBytesPerHour.HasValue);
                bool hasReadData = hasSmartRead || hasOsRead;
                bool hasWriteData = hasSmartWrite || hasOsWrite;
                bool hasHealthData = health.Any(p => p.WearPercent.HasValue || p.PowerOnHours.HasValue);
                bool hasData = hasReadData || hasWriteData || hasHealthData;

                if (hasData)
                {
                    var ts = points.Select(p => p.Timestamp).ToList();
                    var smartRead = points.Select(p => p.SmartReadBytesPerHour ?? double.NaN).ToList();
                    var osRead = points.Select(p => p.OsReadBytesPerHour ?? double.NaN).ToList();
                    var smartWrite = points.Select(p => p.SmartWriteBytesPerHour ?? double.NaN).ToList();
                    var osWrite = points.Select(p => p.OsWriteBytesPerHour ?? double.NaN).ToList();

                    SmartReadSeries.Add(new MiniSeries
                    {
                        Label = L.Get("History.Smart.Series.DiskReported"),
                        ColorKey = "SmartTrendSmartBrush",
                        LineStyle = LineStyle.Solid,
                        ReadValues = smartRead,
                        Timestamps = ts
                    });
                    SmartReadSeries.Add(new MiniSeries
                    {
                        Label = L.Get("History.Smart.Series.WindowsRecord"),
                        ColorKey = "SmartTrendOsBrush",
                        LineStyle = LineStyle.Solid,
                        ReadValues = osRead,
                        Timestamps = ts
                    });
                    SmartWriteSeries.Add(new MiniSeries
                    {
                        Label = L.Get("History.Smart.Series.DiskReported"),
                        ColorKey = "SmartTrendSmartBrush",
                        LineStyle = LineStyle.Solid,
                        ReadValues = smartWrite,
                        Timestamps = ts
                    });
                    SmartWriteSeries.Add(new MiniSeries
                    {
                        Label = L.Get("History.Smart.Series.WindowsRecord"),
                        ColorKey = "SmartTrendOsBrush",
                        LineStyle = LineStyle.Solid,
                        ReadValues = osWrite,
                        Timestamps = ts
                    });

                    // 健康指标独立图:绝对累计值,某指标缺失则该快照不产生该图点
                    var wearTs = new List<DateTime>();
                    var wearVals = new List<double>();
                    var powerTs = new List<DateTime>();
                    var powerVals = new List<double>();
                    foreach (var hp in health)
                    {
                        if (hp.WearPercent.HasValue) { wearTs.Add(hp.Timestamp); wearVals.Add(hp.WearPercent.Value); }
                        if (hp.PowerOnHours.HasValue) { powerTs.Add(hp.Timestamp); powerVals.Add(hp.PowerOnHours.Value); }
                    }
                    if (wearVals.Count > 0)
                        SmartWearSeries.Add(new MiniSeries { Label = L.Get("History.Smart.Series.Wear"), ColorKey = "SmartWearBrush", LineStyle = LineStyle.Solid, ReadValues = wearVals, Timestamps = wearTs });
                    if (powerVals.Count > 0)
                        SmartPowerSeries.Add(new MiniSeries { Label = L.Get("History.Smart.Series.PowerOnHours"), ColorKey = "SmartWearBrush", LineStyle = LineStyle.Solid, ReadValues = powerVals, Timestamps = powerTs });

                    HasSmartReadData = hasReadData;
                    HasSmartWriteData = hasWriteData;
                    HasSmartWearData = wearVals.Count > 0;
                    HasSmartPowerData = powerVals.Count > 0;
                    HasSmartTrendData = true;
                    HasNoSmartDiskData = false;
                    var rangeSuffix = FormatSmartRange(from, to);
                    var pointCount = points.Count(p => p.HasData);
                    SmartStatusText = status is null
                        ? L.Plural(
                            "History.Smart.Status.FoundHours.Singular",
                            "History.Smart.Status.FoundHours.Plural",
                            pointCount,
                            pointCount,
                            rangeSuffix)
                        : L.Format("History.Smart.Status.WindowsOnly", status, rangeSuffix);
                }
                else
                {
                    HasSmartTrendData = false;
                    HasSmartReadData = false;
                    HasSmartWriteData = false;
                    HasSmartWearData = false;
                    HasSmartPowerData = false;
                    HasNoSmartDiskData = false;
                    SmartStatusText = status ?? L.Get("History.Smart.Status.NoRangeData");
                }

                // Windows 对照可用性提示:范围外缺口留空,不把没有记录误当成 0
                if (driveCount == 0)
                    SmartOsCoverageText = L.Get("History.Smart.OsCoverage.NoDrive");
                else if (osEarliest is null)
                    SmartOsCoverageText = L.Get("History.Smart.OsCoverage.NoData");
                else
                    SmartOsCoverageText = L.Format(
                        "History.Smart.OsCoverage.AvailableSince",
                        FormatSmartCoverage(osEarliest.Value, from, to));

                // 天×盘热力图装配结果(覆盖内补 0 / 覆盖外 HasData=false / 完全超出空态)
                SmartDiskHeatmapRows.Clear();
                foreach (var r in heatRows) SmartDiskHeatmapRows.Add(r);
                SmartDiskHeatmapDiskLabels.Clear();
                foreach (var l in diskLabels) SmartDiskHeatmapDiskLabels.Add(l);
                HasSmartDiskHeatmap = SmartDiskHeatmapRows.Count > 0;
                SmartDiskHeatmapStatusText = heatmapStatus ?? string.Empty;
                SelectedSmartDiskHeatCell = null;
            });
            } catch (InvalidOperationException) { /* window/Dispatcher shutdown */ } catch (TaskCanceledException) { /* cancellation */ }
        }
        catch (Exception ex)
        {
            if (myVersion == _smartQueryVersion)
            {
                ErrorLogger.Log(ex, "HistoryViewModel.QuerySmartTrendAsync");
                SafeDispatch(() =>
                {
                    if (myVersion == _smartQueryVersion)
                    {
                        HasSmartTrendData = false;
                        HasNoSmartDiskData = false;
                        SmartStatusText = L.Get("History.Smart.Status.LoadError");
                    }
                });
            }
        }
        finally
        {
            if (myVersion == _smartQueryVersion)
                SafeDispatch(() => { if (myVersion == _smartQueryVersion) IsQueryingSmart = false; });
        }
    }

    /// <summary>
    /// 天×盘热力图装配(Phase 2 Task 5,纯函数可测):
    /// 网格 = 请求范围 [from.Date, to.Date] 每一天 × 最新 SMART 快照映射的规范化盘。
    /// - 覆盖范围内(实际 EarliestDay~LatestDay)缺失组合补 0(HasData=true,显示为色阶低端);
    /// - 覆盖范围外的日期 HasData=false(显示"无此范围数据"),不使用 0 颜色伪装历史空洞;
    /// - 无映射盘、无任何数据行或请求范围完全超出覆盖范围 → 返回空行 + StatusText(空态而非全零网格)。
    /// 列顺序与映射盘列表一致(规范化、去重)。
    /// </summary>
    internal static (List<DiskHeatmapRow> Rows, List<string> DiskLabels, string? StatusText) BuildSmartDiskHeatmap(
        DiskDayHeatmapResult heatmap, IReadOnlyList<string> mappedDrives, DateTime from, DateTime to)
    {
        var diskLabels = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in mappedDrives)
        {
            var n = HistoryStore.NormalizeDiskId(d);
            if (string.IsNullOrEmpty(n) || !seen.Add(n)) continue;
            diskLabels.Add(n);
        }

        if (diskLabels.Count == 0)
            return (new List<DiskHeatmapRow>(), diskLabels, L.Get("History.Smart.Heatmap.NoDrive"));

        if (heatmap.Cells.Count == 0 || heatmap.EarliestDay is null || heatmap.LatestDay is null)
            return (new List<DiskHeatmapRow>(), diskLabels, L.Get("History.Smart.Heatmap.NoData"));

        var earliest = heatmap.EarliestDay.Value.Date;
        var latest = heatmap.LatestDay.Value.Date;
        if (latest < from.Date || earliest > to.Date)
            return (new List<DiskHeatmapRow>(), diskLabels, L.Get("History.Smart.Heatmap.NoData"));

        var lookup = new Dictionary<(DateTime Day, string Disk), long>();
        foreach (var c in heatmap.Cells)
            lookup[(c.Day.Date, c.DiskId)] = c.TotalBytes;

        long maxCell = heatmap.Cells.Max(c => c.TotalBytes);
        if (maxCell <= 0) maxCell = 1;

        var rows = new List<DiskHeatmapRow>();
        for (var day = from.Date; day <= to.Date; day = day.AddDays(1))
        {
            var cells = new List<DiskHeatCell>(diskLabels.Count);
            bool inCoverage = day >= earliest && day <= latest;
            foreach (var disk in diskLabels)
            {
                if (!inCoverage)
                {
                    cells.Add(new DiskHeatCell(day.ToString("yyyy-MM-dd"), disk, 0, 0, hasData: false));
                    continue;
                }
                long total = lookup.GetValueOrDefault((day, disk));
                cells.Add(new DiskHeatCell(day.ToString("yyyy-MM-dd"), disk, total, (double)total / maxCell, hasData: true));
            }
            rows.Add(new DiskHeatmapRow(day.ToString("yyyy-MM-dd"), cells));
        }
        return (rows, diskLabels, null);
    }

    // ============== 寿命提醒卡片(Task 6:历史页展示 + 忽略此盘) ==============

    /// <summary>寿命提醒查询版本号(latest-wins):范围变化/页面激活/忽略成功都会触发查询,旧查询不覆盖新结果。</summary>
    private int _smartAlertQueryVersion;

    /// <summary>寿命提醒列表(按检测时间倒序;区间 = 当前 SMART 佐证 range 档位,按生命周期重叠过滤)。</summary>
    [ObservableProperty]
    private ObservableCollection<SmartAlertItemViewModel> _smartAlerts = new();

    /// <summary>告警卡片标题范围标注("近 30 天"/"近 365 天")。</summary>
    [ObservableProperty]
    private string _smartAlertRangeText = L.Get("History.Range.Last30Days");

    /// <summary>是否存在寿命提醒(控制列表可见性;空/失败时显示状态文案)。</summary>
    [ObservableProperty]
    private bool _hasSmartAlerts;

    partial void OnHasSmartAlertsChanged(bool value) => OnPropertyChanged(nameof(ShowSmartTab));

    /// <summary>提醒状态文案:空态「当前范围没有寿命提醒」/失败「寿命提醒加载失败」;有数据时为空。</summary>
    [ObservableProperty]
    private string _smartAlertStatusText = L.Get("History.Smart.Alerts.EmptyStatus");

    /// <summary>寿命提醒查询是否进行中。</summary>
    [ObservableProperty]
    private bool _isQueryingSmartAlerts;

    /// <summary>SMART 快照/告警 CSV 导出结果或错误提示。</summary>
    [ObservableProperty]
    private string _smartExportStatusText = string.Empty;

    /// <summary>SMART CSV 导出是否进行中(并发防护:导出中禁用导出按钮并拒绝重复命令)。</summary>
    [ObservableProperty]
    private bool _isSmartExporting;

    /// <summary>SMART 导出按钮可用性:查询中或导出中均不可用。</summary>
    public bool CanSmartExport => !IsSmartExporting && !IsQueryingSmartAlerts;

    partial void OnIsSmartExportingChanged(bool value) => OnPropertyChanged(nameof(CanSmartExport));

    partial void OnIsQueryingSmartAlertsChanged(bool value) => OnPropertyChanged(nameof(CanSmartExport));

    /// <summary>
    /// 发起寿命提醒查询:区间 = 当前 SMART 佐证 range 档位(30d/365d),
    /// 底层按告警生命周期与区间重叠过滤(与趋势图只看 detected_at 不同)。
    /// latest-wins:旧查询结果不覆盖新条件下的 UI。
    /// </summary>
    [RelayCommand]
    public void QuerySmartAlerts()
    {
        var range = SmartTrendRange == "365d" ? "365d" : "30d";
        var from = range == "365d" ? DateTime.Now.AddDays(-365) : DateTime.Now.AddDays(-30);
        var to = DateTime.Now;
        IsQueryingSmartAlerts = true;
        var myVersion = ++_smartAlertQueryVersion;
        _ = QuerySmartAlertsAsync(from, to, myVersion);
    }

    /// <summary>
    /// 导出当前物理盘、当前 SMART 范围内的快照与告警。命令层只做并发防护与文件路径选择,
    /// 查询/构建/写入/状态反馈全部在 <see cref="ExportSmartCsvCore"/> 中后台执行。
    /// 导出失败只更新反馈文案，不覆盖趋势或告警列表。
    /// </summary>
    [RelayCommand]
    public void ExportSmartCsv()
    {
        // 并发防护:导出中拒绝重复命令(按钮也已禁用)
        if (IsSmartExporting) return;

        var serial = SelectedSmartSerial;
        if (string.IsNullOrWhiteSpace(serial))
        {
            SmartExportStatusText = L.Get("History.Smart.Export.SelectDisk");
            return;
        }

        var range = SmartTrendRange == "365d" ? "365d" : "30d";
        var to = DateTime.Now;
        var from = range == "365d" ? to.AddDays(-365) : to.AddDays(-30);
        var dialog = new SaveFileDialog
        {
            Filter = L.Get("History.Export.CsvDialogFilter"),
            FileName = BuildSmartExportFileName()
        };
        if (dialog.ShowDialog() != true) return;

        IsSmartExporting = true;
        SmartExportStatusText = L.Get("History.Smart.Export.InProgress");
        _ = ExportSmartCsvCore(dialog.FileName, serial, from, to);
    }

    internal string BuildSmartExportFileName()
    {
        var serial = SelectedSmartSerial ?? string.Empty;
        var range = SmartTrendRange == "365d" ? "365d" : "30d";
        return L.Format(
            "History.Export.SmartFileName",
            SanitizeSmartFileName(serial),
            range,
            DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// SMART 导出核心流程(可测):后台查询快照与告警 → BuildSmartCsv → 写入文件 → 状态反馈。
    /// 成功显示"已导出到 …",失败/异常显示错误文案;finally 复位 <see cref="IsSmartExporting"/>。
    /// </summary>
    internal async Task ExportSmartCsvCore(string filePath, string serial, DateTime from, DateTime to)
    {
        try
        {
            var content = await Task.Run(() =>
            {
                var snapshots = _store.QuerySmartSnapshots(serial, from, to, throwOnError: true);
                var alerts = _store.QuerySmartAlerts(from, to, serial, throwOnError: true);
                return BuildSmartCsv(snapshots, alerts);
            });
            var (success, error) = await Task.Run(() => HistoryCsvWriter.Write(filePath, content));
            SafeDispatch(() => SmartExportStatusText = success
                ? L.Format("History.Export.ExportedTo", Path.GetFileName(filePath))
                : error ?? L.Get("History.Smart.Export.Failed"));
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "HistoryViewModel.ExportSmartCsvCore");
            SafeDispatch(() => SmartExportStatusText = L.Get("History.Smart.Export.Failed"));
        }
        finally
        {
            SafeDispatch(() => IsSmartExporting = false);
        }
    }

    private static string SanitizeSmartFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        return new string(chars);
    }

    /// <summary>
    /// 寿命提醒查询实现:QuerySmartAlerts(from, to, serial: null, throwOnError: true) 后台执行,
    /// 完成后切回 UI 线程更新列表。查询失败与空结果区分:失败显示错误文案,空结果显示空态文案。
    /// </summary>
    internal async Task QuerySmartAlertsAsync(DateTime from, DateTime to, int myVersion)
    {
        try
        {
            var alerts = await Task.Run(() => _store.QuerySmartAlerts(from, to, serial: null, throwOnError: true));
            // dispatch-shutdown exceptions caught silently — window gone, not a DB failure
            try { _dispatch(() =>
            {
                if (myVersion != _smartAlertQueryVersion) return;
                SmartAlerts.Clear();
                foreach (var a in alerts) SmartAlerts.Add(new SmartAlertItemViewModel(a));
                HasSmartAlerts = SmartAlerts.Count > 0;
                SmartAlertStatusText = HasSmartAlerts ? string.Empty : L.Get("History.Smart.Alerts.EmptyStatus");
            }); } catch (InvalidOperationException) { /* window/Dispatcher shutdown */ } catch (TaskCanceledException) { /* cancellation */ }
        }
        catch (Exception ex)
        {
            if (myVersion == _smartAlertQueryVersion)
            {
                ErrorLogger.Log(ex, "HistoryViewModel.QuerySmartAlertsAsync");
                SafeDispatch(() =>
                {
                    if (myVersion == _smartAlertQueryVersion)
                    {
                        SmartAlerts.Clear();
                        HasSmartAlerts = false;
                        SmartAlertStatusText = L.Get("History.Smart.Alerts.LoadFailed");
                    }
                });
            }
        }
        finally
        {
            if (myVersion == _smartAlertQueryVersion)
                SafeDispatch(() => { if (myVersion == _smartAlertQueryVersion) IsQueryingSmartAlerts = false; });
        }
    }

    /// <summary>
    /// 忽略此盘:仅调用构造时注入的 <see cref="_ignoreDiskAlert"/> 回调(MainViewModel.IgnoreSmartDiskAlert,
    /// 由它完成抑制规则写入 + 该盘 Active 告警 Suppress 落库,失败回滚)。
    /// 回调为 null 或返回 false 时不做事;返回 true 触发告警列表刷新(数据已由 MainViewModel 落库,此处只重查)。
    /// </summary>
    [RelayCommand]
    public void IgnoreDiskAlert(string serial)
    {
        if (_ignoreDiskAlert is null || string.IsNullOrWhiteSpace(serial)) return;
        if (!_ignoreDiskAlert(serial)) return;
        QuerySmartAlerts();
    }

    // ============== 应用趋势:读写占比条(Task 6,数据源 app_disk_minute_stats) ==============

    /// <summary>占比条查询版本号(latest-wins):盘筛选变化取消旧查询。</summary>
    private int _shareQueryVersion;
    private bool _shareHasNoEtwSamples;

    /// <summary>趋势/ETW 加载阶段已算出的"全部磁盘"占比,供占比条复用,避免同区间重复聚合。</summary>
    private EtwShareCache? _etwShareCache;

    private readonly record struct EtwShareCache(
        DateTime From, DateTime QueryEnd, List<AppDiskShare> Rows, bool HasAnyEtw);

    /// <summary>盘筛选下拉源(含"全部磁盘"占位项;数据源 app_disk 天然带 disk_id,支持按盘聚合)。</summary>
    [ObservableProperty]
    private ObservableCollection<LocalizedOption> _shareDiskOptions = new();

    /// <summary>当前盘筛选(<see cref="HistoryFilterKeys.AllDisks"/> = 不筛选);选择变化自动重新查询。</summary>
    [ObservableProperty]
    private string? _selectedShareDisk;

    /// <summary>占比条分段数据(Top 10 + "其余已归属"合并段;未归属/未覆盖不虚构为段)。</summary>
    [ObservableProperty]
    private ObservableCollection<AppContributionSegment> _shareSegments = new();

    /// <summary>是否存在占比数据(控制占比条可见性;无数据时显示空态文案,不显示全零占比条)。</summary>
    [ObservableProperty]
    private bool _hasShareData;

    /// <summary>占比区块说明文案(无数据空态 / 有数据时的归因残缺提示)。</summary>
    [ObservableProperty]
    private string _shareStatusText = string.Empty;

    /// <summary>说明文案是否可见。</summary>
    [ObservableProperty]
    private bool _hasShareStatus;

    partial void OnShareStatusTextChanged(string value)
    {
        HasShareStatus = !string.IsNullOrEmpty(value);
        OnPropertyChanged(nameof(ShowEtwEnableCtaForShare));
    }

    public bool ShowEtwEnableCtaForShare => _shareHasNoEtwSamples && !IsAdvancedAttributionEnabled;

    partial void OnSelectedShareDiskChanged(string? value)
    {
        if (_isApplyingShareDiskOptions) return;
        QueryAppShares();
    }

    private string? ShareDiskId => HistoryFilterKeys.IsAllDisks(SelectedShareDisk) ? null : SelectedShareDisk;

    /// <summary>
    /// 刷新占比条盘筛选列表:有最近成功查询时只列该半开区间 app_disk 出现的已识别目标卷
    /// (排除 &lt;unknown&gt;);尚无查询时退回异常事件盘列表。异常回溯下拉仍用自己的查询。
    /// </summary>
    public void RefreshShareDisks()
    {
        List<string> disks;
        try
        {
            disks = HasQueriedTrend && !_trendQueryFailed && _lastTrendFrom < _lastTrendTo
                ? _store.ListAppDiskTargetVolumes(_lastTrendFrom, _lastTrendTo)
                : _store.ListKnownDisks();
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "HistoryViewModel.RefreshShareDisks");
            disks = new List<string>();
        }

        ApplyShareDisks(disks);
    }

    /// <summary>应用后台算好的占比盘列表;抑制下拉联动,避免切页时再发一次聚合查询。</summary>
    private void ApplyShareDisks(IReadOnlyList<string> disks)
    {
        var previousDisk = ShareDiskId;
        _isApplyingShareDiskOptions = true;
        try
        {
            ShareDiskOptions.Clear();
            ShareDiskOptions.Add(new LocalizedOption(HistoryFilterKeys.AllDisks, HistoryFilterKeys.AllDisksLabel));
            foreach (var d in disks) ShareDiskOptions.Add(new LocalizedOption(d, d));

            if (SelectedShareDisk is not null
                && ShareDiskOptions.Any(o => string.Equals(o.Key, SelectedShareDisk, StringComparison.Ordinal)))
            {
                return;
            }
            SelectedShareDisk = ShareDiskOptions.Count > 0 ? ShareDiskOptions[0].Key : null;
        }
        finally
        {
            _isApplyingShareDiskOptions = false;
        }

        // 原筛选盘已不在范围内时,旧占比结果不能继续使用;补一次新筛选查询。
        if (!string.Equals(previousDisk, ShareDiskId, StringComparison.OrdinalIgnoreCase))
        {
            QueryAppShares();
        }
    }

    /// <summary>
    /// 发起占比条查询:复用当前趋势时间范围(与贡献排行同一口径),按盘筛选聚合。
    /// latest-wins,旧查询结果不覆盖新条件下的 UI。
    /// </summary>
    [RelayCommand]
    public void QueryAppShares()
    {
        var from = HasQueriedTrend ? _lastTrendFrom : TrendFrom;
        var to = HasQueriedTrend ? _lastTrendTo : TrendTo;
        if (HasPendingTrendRange || from >= to) return;
        _ = QueryAppSharesAsync(from, to, ShareDiskId, includeEnd: false);
    }

    /// <summary>
    /// 占比条查询实现:QueryAppDiskShares(from, to, diskId?) → BuildShareSegments 装配,
    /// 完成后切回 UI 线程更新分段与状态。
    /// </summary>
    internal async Task QueryAppSharesAsync(DateTime from, DateTime to, string? diskId, bool includeEnd = true)
    {
        var myVersion = ++_shareQueryVersion;
        var queryEnd = GetTrendQueryEnd(to, includeEnd);
        try
        {
            var (segments, hasAnyEtw) = await BuildSharesAsync(from, queryEnd, diskId);
            // dispatch-shutdown exceptions caught silently — window gone, not a DB failure
            try { _dispatch(() =>
            {
                if (myVersion != _shareQueryVersion) return;
                ShareSegments.Clear();
                foreach (var s in segments) ShareSegments.Add(s);
                HasShareData = ShareSegments.Count > 0;
                _shareHasNoEtwSamples = !HasShareData && !hasAnyEtw && diskId is null;
                if (HasShareData)
                {
                    ShareStatusText = L.Format(
                        "History.Share.Status.Info",
                        from.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture),
                        to.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture));
                }
                else if (hasAnyEtw)
                {
                    ShareStatusText = L.Get("History.Share.Status.UnknownOnly");
                }
                else if (diskId is not null)
                {
                    ShareStatusText = L.Get("History.Share.Status.DiskNoData");
                }
                else
                {
                    ShareStatusText = EtwNoSamplesStatusText;
                }
            }); } catch (InvalidOperationException) { /* window/Dispatcher shutdown */ } catch (TaskCanceledException) { /* cancellation */ }
        }
        catch (Exception ex)
        {
            if (myVersion == _shareQueryVersion)
            {
                ErrorLogger.Log(ex, "HistoryViewModel.QueryAppSharesAsync");
                SafeDispatch(() =>
                {
                    if (myVersion == _shareQueryVersion)
                    {
                        _shareHasNoEtwSamples = false;
                        HasShareData = false;
                        ShareStatusText = L.Get("History.Share.Status.LoadError");
                    }
                });
            }
        }
    }

    /// <summary>
    /// 占比聚合实现。趋势/ETW 加载阶段刚算过同一区间的"全部磁盘"占比时直接复用缓存行,
    /// 避免同一范围在共享连接上重复聚合;按盘筛选或范围不符时仍走独立查询。
    /// </summary>
    private async Task<(List<AppContributionSegment> Segments, bool HasAnyEtw)> BuildSharesAsync(
        DateTime from, DateTime queryEnd, string? diskId)
    {
        if (diskId is null && _etwShareCache is { } cache
            && cache.From == from && cache.QueryEnd == queryEnd)
        {
            return (BuildShareSegments(cache.Rows), cache.HasAnyEtw);
        }

        return await Task.Run(() =>
        {
            // 按盘归因口径统一排除 <unknown> 目标盘;未识别目标盘由趋势区单列。
            var rows = _store.QueryAppDiskShares(from, queryEnd, diskId, excludeUnknownDisk: diskId is null);
            // 仅"全部磁盘"空态需要区分 ETW 未产生数据与只有 unknown 目标盘。
            var noUsableRows = rows.Count == 0 || rows.All(r => r.TotalBytes <= 0);
            var hasAny = noUsableRows && diskId is null && _store.QueryAppDiskHasAnyData(from, queryEnd);
            return (BuildShareSegments(rows), hasAny);
        });
    }

    /// <summary>
    /// 占比条分段装配纯函数(plan Task 6 Step 3,可测):
    /// - 输入为 QueryAppDiskShares 返回行(已按总量降序),按真实返回行选 Top 10;
    /// - 其余已归属应用合并为 "其余已归属" 段(只合并真实返回行,不虚构字节);
    /// - Ratio = 段字节 / 全量已归属字节(归一 0-1),PercentText 为展示字符串;
    /// - 未归属/未覆盖数据不产生段(由调用方用空态/提示文案标注);
    /// - 空输入或全 0 返回空列表(调用方显示空态,不显示全零占比条)。
    /// 颜色键:Top 10 按名次取 SharePalette1..10Brush,"其余已归属"取 ShareRestBrush。
    /// </summary>
    internal static List<AppContributionSegment> BuildShareSegments(IReadOnlyList<AppDiskShare> rows)
    {
        var segments = new List<AppContributionSegment>();
        if (rows is null || rows.Count == 0) return segments;

        var ordered = rows
            .OrderByDescending(r => r.TotalBytes)
            .ThenBy(r => r.AppName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        long grandTotal = ordered.Sum(r => Math.Max(0, r.TotalBytes));
        if (grandTotal <= 0) return segments;

        var top = ordered.Take(10).ToList();
        long restBytes = ordered.Skip(10).Sum(r => Math.Max(0, r.TotalBytes));

        for (var i = 0; i < top.Count; i++)
        {
            var row = top[i];
            var ratio = (double)Math.Max(0, row.TotalBytes) / grandTotal;
            segments.Add(new AppContributionSegment(
                row.AppName, row.TotalBytes, ratio,
                SharePaletteKey(i), FormatSharePercent(ratio)));
        }
        if (restBytes > 0)
        {
            var ratio = (double)restBytes / grandTotal;
            segments.Add(new AppContributionSegment(L.Get("History.Share.OtherAttributed"), restBytes, ratio, "ShareRestBrush", FormatSharePercent(ratio)));
        }
        return segments;
    }

    /// <summary>Top-N 分段调色板键:第 index 名(0 基)取 SharePalette{index+1}Brush。</summary>
    internal static string SharePaletteKey(int index)
        => $"SharePalette{Math.Min(Math.Max(index, 0), 9) + 1}Brush";

    /// <summary>占比展示字符串:比例(0-1)转百分数,如 0.234 → "23.4%"。</summary>
    internal static string FormatSharePercent(double ratio)
        => (ratio * 100.0).ToString("F1", CultureInfo.InvariantCulture) + "%";

    // ============== 应用趋势:应用×盘热力图(Task 7,数据源 app_disk_minute_stats) ==============

    /// <summary>应用×盘热力图查询版本号(latest-wins):范围变化取消旧查询。</summary>
    private int _appDiskHeatmapQueryVersion;

    /// <summary>应用×盘热力图列标签(实际返回行涉及的规范化盘列表,列数 = 盘数;不来自全局盘列表,范围外盘不补 0 列)。</summary>
    [ObservableProperty]
    private ObservableCollection<string> _appDiskHeatmapDiskLabels = new();

    /// <summary>应用×盘热力图行集合(每行 = Top-N 应用 + 每个实际盘一个单元格)。</summary>
    [ObservableProperty]
    private ObservableCollection<AppDiskHeatmapRow> _appDiskHeatmapRows = new();

    /// <summary>应用×盘热力图是否有可绘制数据(无 app_disk 行时显示空态,不显示全零网格)。</summary>
    [ObservableProperty]
    private bool _hasAppDiskHeatmap;

    /// <summary>应用×盘热力图说明文案(无数据空态 / 有数据时 Top-N 归因残缺提示)。</summary>
    [ObservableProperty]
    private string _appDiskHeatmapStatusText = string.Empty;

    /// <summary>说明文案是否可见。</summary>
    [ObservableProperty]
    private bool _hasAppDiskHeatmapStatus;
    private bool _heatmapHasNoEtwSamples;

    partial void OnAppDiskHeatmapStatusTextChanged(string value)
    {
        HasAppDiskHeatmapStatus = !string.IsNullOrEmpty(value);
        OnPropertyChanged(nameof(ShowEtwEnableCtaForHeatmap));
    }

    public bool ShowEtwEnableCtaForHeatmap => _heatmapHasNoEtwSamples && !IsAdvancedAttributionEnabled;

    /// <summary>当前选中的应用×盘热力图单元格(供明细面板绑定)。null 时不显示明细。</summary>
    [ObservableProperty]
    private AppDiskHeatCell? _selectedAppDiskHeatCell;

    /// <summary>是否已选中应用×盘热力图单元格(控制明细面板可见性)。</summary>
    [ObservableProperty]
    private bool _hasSelectedAppDiskHeatCell;

    partial void OnSelectedAppDiskHeatCellChanged(AppDiskHeatCell? value)
        => HasSelectedAppDiskHeatCell = value is not null;

    /// <summary>选中应用×盘热力图单元格:更新 SelectedAppDiskHeatCell 并显示明细。</summary>
    [RelayCommand]
    public void SelectAppDiskHeatCell(AppDiskHeatCell? cell)
    {
        SelectedAppDiskHeatCell = cell;
    }

    /// <summary>清除应用×盘热力图单元格选择:隐藏明细面板。</summary>
    [RelayCommand]
    public void ClearSelectedAppDiskHeatCell()
    {
        SelectedAppDiskHeatCell = null;
    }

    /// <summary>
    /// 发起应用×盘热力图查询:复用当前趋势时间范围(与占比条同一口径)。
    /// latest-wins,旧查询结果不覆盖新条件下的 UI。
    /// </summary>
    [RelayCommand]
    public void QueryAppDiskHeatmap()
    {
        var from = HasQueriedTrend ? _lastTrendFrom : TrendFrom;
        var to = HasQueriedTrend ? _lastTrendTo : TrendTo;
        if (HasPendingTrendRange || from >= to) return;
        _ = QueryAppDiskHeatmapAsync(from, to, topN: 10, includeEnd: false);
    }

    /// <summary>
    /// 应用×盘热力图查询实现:QueryAppDiskHeatmap(SQL 按应用总量选 Top-N 应用、
    /// 每应用返回全部实际盘行)→ BuildAppDiskHeatmap 装配矩阵,完成后切回 UI 线程更新。
    /// </summary>
    internal async Task QueryAppDiskHeatmapAsync(DateTime from, DateTime to, int topN, bool includeEnd = true)
    {
        var myVersion = ++_appDiskHeatmapQueryVersion;
        var queryEnd = GetTrendQueryEnd(to, includeEnd);
        try
        {
            var (heatmap, hasAnyEtw) = await Task.Run(() =>
            {
                var rows = _store.QueryAppDiskHeatmap(from, queryEnd, topN);
                var result = BuildAppDiskHeatmap(rows);
                var noUsableRows = rows.Count == 0 || rows.All(r => r.TotalBytes <= 0);
                var hasAny = noUsableRows && _store.QueryAppDiskHasAnyData(from, queryEnd);
                return (result, hasAny);
            });
            // dispatch-shutdown exceptions caught silently — window gone, not a DB failure
            try { _dispatch(() =>
            {
                if (myVersion != _appDiskHeatmapQueryVersion) return;
                AppDiskHeatmapRows.Clear();
                foreach (var r in heatmap.Rows) AppDiskHeatmapRows.Add(r);
                AppDiskHeatmapDiskLabels.Clear();
                foreach (var l in heatmap.DiskLabels) AppDiskHeatmapDiskLabels.Add(l);
                HasAppDiskHeatmap = AppDiskHeatmapRows.Count > 0;
                _heatmapHasNoEtwSamples = !HasAppDiskHeatmap && !hasAnyEtw;
                if (HasAppDiskHeatmap)
                {
                    AppDiskHeatmapStatusText = L.Format(
                        "History.Heatmap.AppDisk.Status.Info",
                        from.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture),
                        to.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture),
                        topN);
                }
                else if (hasAnyEtw)
                {
                    AppDiskHeatmapStatusText = L.Get("History.Heatmap.AppDisk.Status.UnknownOnly");
                }
                else
                {
                    AppDiskHeatmapStatusText = EtwNoSamplesStatusText;
                }
                SelectedAppDiskHeatCell = null;
            }); } catch (InvalidOperationException) { /* window/Dispatcher shutdown */ } catch (TaskCanceledException) { /* cancellation */ }
        }
        catch (Exception ex)
        {
            if (myVersion == _appDiskHeatmapQueryVersion)
            {
                ErrorLogger.Log(ex, "HistoryViewModel.QueryAppDiskHeatmapAsync");
                SafeDispatch(() =>
                {
                    if (myVersion == _appDiskHeatmapQueryVersion)
                    {
                        _heatmapHasNoEtwSamples = false;
                        HasAppDiskHeatmap = false;
                        AppDiskHeatmapStatusText = L.Get("History.Heatmap.AppDisk.Status.LoadError");
                    }
                });
            }
        }
    }

    /// <summary>
    /// 应用×盘热力图装配纯函数(plan Task 7 Step 1,可测):
    /// - 输入为 QueryAppDiskHeatmap 返回行(SQL 已按应用总量选 Top-N 应用,每应用返回全部实际盘行);
    /// - 行 = Top-N 应用(按应用总量降序,同量按应用名升序,确定性),列 = 实际返回行涉及的规范化盘列表;
    /// - 单元格 = 该应用在该盘读写总量;矩阵内缺失组合(应用在覆盖范围但某盘无行)补 0,
    ///   HasData=true(显示色阶低端)——补零只限"返回应用 × 实际盘列表"覆盖范围;
    /// - 范围外/未归属(非 Top-N 应用、无任何返回行的盘)不进入矩阵,不补成 0;
    /// - 空输入或全 0 返回空行 + StatusText(调用方显示空态,不显示全零网格)。
    /// </summary>
    internal static (List<AppDiskHeatmapRow> Rows, List<string> DiskLabels, string? StatusText) BuildAppDiskHeatmap(
        IReadOnlyList<AppDiskShare> rows)
    {
        if (rows is null || rows.Count == 0)
            return (new List<AppDiskHeatmapRow>(), new List<string>(), EtwEnablePrompt);

        // 列 = 实际返回行中的规范化盘(去重,保持首次出现顺序)
        var diskLabels = new List<string>();
        var seenDisk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            var n = HistoryStore.NormalizeDiskId(r.DiskId);
            if (string.IsNullOrEmpty(n) || !seenDisk.Add(n)) continue;
            diskLabels.Add(n);
        }
        if (diskLabels.Count == 0)
            return (new List<AppDiskHeatmapRow>(), new List<string>(), EtwEnablePrompt);

        // 聚合:应用名大小写不敏感(展示名取首见形式),盘按规范化键合并
        var appDisplay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var appTotal = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var cellTotal = new Dictionary<(string App, string Disk), long>();
        foreach (var r in rows)
        {
            var disk = HistoryStore.NormalizeDiskId(r.DiskId);
            if (string.IsNullOrEmpty(disk) || !seenDisk.Contains(disk)) continue;
            var bytes = Math.Max(0, r.TotalBytes);
            if (!appDisplay.ContainsKey(r.AppName)) appDisplay[r.AppName] = r.AppName;
            appTotal[r.AppName] = appTotal.GetValueOrDefault(r.AppName) + bytes;
            var key = (r.AppName.ToUpperInvariant(), disk.ToUpperInvariant());
            cellTotal[key] = cellTotal.GetValueOrDefault(key) + bytes;
        }

        long maxCell = cellTotal.Values.DefaultIfEmpty(0).Max();
        if (maxCell <= 0)
            return (new List<AppDiskHeatmapRow>(), diskLabels, EtwEnablePrompt);

        var orderedApps = appTotal
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => kv.Key)
            .ToList();

        var result = new List<AppDiskHeatmapRow>(orderedApps.Count);
        foreach (var app in orderedApps)
        {
            var cells = new List<AppDiskHeatCell>(diskLabels.Count);
            var appKey = app.ToUpperInvariant();
            foreach (var disk in diskLabels)
            {
                long total = cellTotal.GetValueOrDefault((appKey, disk.ToUpperInvariant()));
                cells.Add(new AppDiskHeatCell(appDisplay[app], disk, total, (double)total / maxCell, hasData: true));
            }
            result.Add(new AppDiskHeatmapRow(appDisplay[app], cells));
        }
        return (result, diskLabels, null);
    }

    /// <summary>
    /// 释放资源:停止应用选择 debounce 定时器,避免窗口关闭后回调触发已释放的 UI。
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _appSelectionDebounceTimer?.Dispose();
        _appSelectionDebounceTimer = null;
        _replayDebounceTimer?.Dispose();
        _replayDebounceTimer = null;
    }
}

/// <summary>
/// 日报行视图模型(供 XAML 绑定,字段均为格式化字符串)。
/// M-14:保留原始 long 数值用于排序,避免格式化字符串字典序与数值大小不一致。
/// </summary>
