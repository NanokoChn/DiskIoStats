using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using DiskIoStats.Anomaly;
using DiskIoStats.Collector;
using DiskIoStats.Config;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;
using DiskIoStats.Support;
using DiskIoStats.ViewModels;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace DiskIoStats.Views;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _timer;
    // 进程采集独立 timer:周期与磁盘采集解耦,后台线程读取,UI 仅取 Top N
    private readonly DispatcherTimer _processTimer;
    // 分钟落盘 timer:每分钟把进程累计字节快照写入 SQLite app_minute_stats
    private readonly DispatcherTimer _minuteTimer;
    // 异常事件持续时间刷新 timer:每秒刷新 Active 事件的持续时间文本和状态栏
    private readonly DispatcherTimer _anomalyDurationTimer;

    // WP3:ETW attribution 独立 timer,与进程采样解耦。
    // 周期独立于磁盘/进程采样;慢/超时不阻塞下一轮进程排行。
    private readonly DispatcherTimer _attributionTimer;

    // SMART 只读采集 timer:独立于 ETW attribution,周期 = Smart.PollIntervalSeconds(默认 1h)。
    // 不受 ProcessCollectionEnabled 影响(SMART 是物理盘健康数据,与进程采样无关)。
    private readonly DispatcherTimer _smartTimer;
    private readonly MainViewModel _viewModel;
    // 历史页 ViewModel 引用:进程采样后更新应用名->exe路径映射,供搜索列表显示图标
    private readonly HistoryViewModel _historyVm;

    // 后台采样重入保护:await 期间 DispatcherTimer 可能再次触发,
    // 用该标志避免并发调用同一采集器(性能计数器非线程安全,并发读取 RawValue 会出错)
    private bool _diskRefreshing;

    // WP3:窗口关闭统一协调器——同时提供两个独立 TryStart/End 单飞门
    // (process / attribution)，替代旧 bool 守卫，并管理关闭生命周期与延迟清理。
    private readonly RefreshCoordinator _refreshCoordinator = new();

    // 真正退出标志:默认关闭按钮隐藏到托盘,仅托盘"退出"或 ForceExit 时设 true 绕过拦截
    private bool _forceExit;
    // XAML 或早期构造步骤失败时,OnClosed 仍可能由 Shutdown 触发,此时资源字段尚未初始化。
    private bool _initializationCompleted;
    private bool _actualDiskAttributionInitialized;
    /// <summary>WP4:首次关闭到托盘提示协调器(延迟初始化,因为需要 TrayHost 就绪)。</summary>
    private CloseToTrayHintCoordinator? _closeToTrayHintCoordinator;
    /// <summary>WP4:主题事务协调器(延迟初始化,注入 App/VM 委托)。</summary>
    private ThemeSettingsCoordinator? _themeCoordinator;
    private CancellationTokenSource? _updateCts;
    private UpdateCoordinator? _updateCoordinator;
    private GitHubUpdateCoordinator? _gitHubUpdateCoordinator;
    public MainWindow()
    {
        InitializeComponent();
        // WP5:窗口 handle 创建后立即按当前 resolved 主题切换标题栏(沉浸式暗色)。
        App.WireTitleBarThemeOnSourceInitialized(this);

        _viewModel = new MainViewModel();
        DataContext = _viewModel;

        // 先订阅 ViewModel 事件,再 ApplySettings,避免初始化触发 timer 重启
        _viewModel.StartRequested += OnStartRequested;
        _viewModel.PauseRequested += OnPauseRequested;
        _viewModel.SampleIntervalChanged += OnSampleIntervalChanged;
        _viewModel.SettingsRequested += OnSettingsRequested;
        _viewModel.SettingsTabRequested += OnSettingsTabRequested;
        _viewModel.ProcessCollectionSettingsChanged += OnProcessCollectionSettingsChanged;
        _viewModel.SmartSettingsChanged += OnSmartSettingsChanged;
        _viewModel.ApplicationRuleRequested += OnApplicationRuleRequested;
        _viewModel.ViewAnomalyEventsRequested += OnViewAnomalyEventsRequested;

        // 加载配置并应用到 ViewModel(构造聚合器、设初始采样周期)
        var settings = SettingsStore.Load();
        _viewModel.ApplySettings(settings);
        _ = SupportStateStore.Load();
        Loaded += OnMainWindowLoaded;
        var settingsLoadWarning = SettingsStore.LastLoadWarning;

        // 启动时尝试创建磁盘采集器,失败则降级显示提示(后续阶段会扩展错误处理与日志)
        try
        {
            var collector = new PerformanceCounterDiskIoCollector();
            _viewModel.AttachCollector(collector);
            // 采集器就绪后清空错误文本(若先前因重试失败设置过)
            _viewModel.DiskCollectorErrorText = null;
        }
        catch (InvalidOperationException ex)
        {
            // A2/B14:采集器不可用是持续性故障,写入 DiskCollectorErrorText 持续可见,
            // 通过 StatusWarningText 聚合显示在状态栏,不被后续 Refresh 的 StatusText 覆盖。
            // 同时记录到 error.log 供诊断。
            ErrorLogger.Log(ex, "MainWindow.PerformanceCounterDiskIoCollector");
            _viewModel.DiskCollectorErrorText = L.Format("Status.CollectorUnavailable", ex.Message);
        }

        // 物理磁盘设备层采集独立挂载:失败只影响物理盘主统计,卷/应用/SMART 继续工作。
        try
        {
            _viewModel.AttachPhysicalDiskCollector(new PhysicalDiskIoCollector());
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "MainWindow.PhysicalDiskIoCollector");
            _viewModel.PhysicalDiskStatusText = L.Format("PhysicalDisk.CollectorUnavailable", ex.Message);
        }

        // 启动时尝试创建进程采集器,失败仅影响进程排行榜 Tab,不阻断磁盘监控主流程
        try
        {
            var processCollector = new NativeProcessIoCollector();
            _viewModel.AttachProcessCollector(processCollector);
        }
        catch (InvalidOperationException ex)
        {
            _viewModel.SetProcessCollectorError(ex.Message);
        }

        // 磁盘采集 timer:Tick 内 await Task.Run 后台读取计数器,完成后切回 UI 线程做聚合(阶段六)
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(_viewModel.SelectedSampleInterval)
        };
        _timer.Tick += OnTimerTick;
        _timer.Start();

        // 进程采集 timer:独立周期(默认 5s),Tick 内调用 RefreshProcessesAsync(后台线程读取)
        _processTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(_viewModel.ProcessSampleIntervalSeconds)
        };
        _processTimer.Tick += OnProcessTimerTick;

        // 分钟落盘 timer:与采样周期解耦。Tick 在 UI 线程,
        // 调用 RecordMinuteSnapshot 计算增量并批量 upsert(内部已吞异常)。
        // P1-2(第四轮复审):按盘分钟落盘独立于进程采集,只跟随全局监控(磁盘 _timer)的暂停/继续。
        // 不再由 ConfigureProcessTimer 管理,避免关闭进程采集时停止按盘记录导致分钟趋势/峰值/均值失真。
        // 落盘桶以自然分钟为界,故定时器对齐到分钟起点而不是固定 60 秒:固定 60 秒会让相位
        // 逐分钟累积漂移。DispatcherTimer 并不保证只晚触发(实测相位会每分钟提前约 0.4 s),
        // 所以行标签也不能只靠对齐——由窗口中点推导,见 MainViewModel.ResolveRowMinuteStart。
        _minuteTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeUntilNextMinuteBoundary()
        };
        _minuteTimer.Tick += (_, _) =>
        {
            _viewModel.RecordMinuteSnapshot();
            _minuteTimer.Interval = TimeUntilNextMinuteBoundary();
        };
        _minuteTimer.Start();

        // 异常事件持续时间刷新 timer:每秒刷新 Active 事件的持续时间文本和异常页状态栏。
        // 周期独立于磁盘/进程采集,保证持续时间秒级实时更新。监控暂停时也不停止(状态栏需更新运行时长)。
        _anomalyDurationTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        // 每秒刷新活跃异常持续时间 + 回顾倒计时(回顾模式时递减,归零自动退出)
        // + 应用详情弹窗 30s 滚动窗口过期清理(P2复审:停止采样后也保证过期)
        _anomalyDurationTimer.Tick += (_, _) =>
        {
            _viewModel.RefreshActiveAnomalyDurations();
            _viewModel.TickReviewCountdown();
            _viewModel.PurgeAppDetailFileWindow();
        };
        _anomalyDurationTimer.Start();

        // WP3:ETW attribution 独立 timer,周期与进程采样一致,但独立调度。
        // 慢/超时不阻塞进程排行;窗口关闭时统一取消。
        _attributionTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(_viewModel.ProcessSampleIntervalSeconds)
        };
        _attributionTimer.Tick += OnAttributionTimerTick;

        // SMART 只读采集 timer:周期 = Smart.PollIntervalSeconds,独立于 ETW。
        // 启停跟随全局监控(OnStartRequested/OnPauseRequested),但不受 ProcessCollectionEnabled 影响。
        _smartTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(_viewModel.SmartPollIntervalSeconds)
        };
        _smartTimer.Tick += OnSmartTimerTick;

        // 配置进程采集 timer:仅在 ProcessCollectionEnabled 时启动。
        // P1-2:分钟落盘 timer 不在此管理(独立于进程采集,跟随全局监控暂停/继续)。
        ConfigureProcessTimer(startImmediately: true);

        // 立即触发一次磁盘采集以启动预热,使第二次 Tick 即可显示真实数据
        _viewModel.Refresh();
        // A2:配置加载警告写入 PersistentWarningText(独立于 StatusText,不被 Refresh 覆盖)。
        // 旧实现把 warning 写到 StatusText,第一次 timer Tick(1秒后)即被采样状态覆盖,用户看不到。
        if (settingsLoadWarning is not null)
        {
            _viewModel.PersistentWarningText = settingsLoadWarning;
        }
        // 进程采集由 ConfigureProcessTimer 负责启动并立即刷新一次。
        MainPages.SelectedIndex = 0;
        UpdateNavigationSelection();

        // 历史页 ViewModel:复用主 ViewModel 的 HistoryStore(SQLite 连接),避免多连接争用。
        // 注入忽略此盘回调:规则写入 + Active 告警 Suppress 落库由 MainViewModel 完成,成功回调后历史页刷新列表。
        _historyVm = new HistoryViewModel(_viewModel.HistoryStore, _viewModel.IgnoreSmartDiskAlert);
        _historyVm.IsSmartCollectionEnabled = _viewModel.IsSmartEnabled;
        var historySettings = _viewModel.CreateSettingsSnapshot();
        _historyVm.SetTrendRetentionDays(historySettings.MinuteRetentionDays);
        _historyVm.IsAdvancedAttributionEnabled = historySettings.ActualDiskAttribution.Enabled;
        var smartSettings = historySettings.Smart;
        _historyVm.SetSmartWearThresholds(
            smartSettings.WearThresholdPercent,
            smartSettings.WearCriticalPercent);
        HistoryPage.DataContext = _historyVm;
        HistoryPage.ViewLiveAnomaly += (_, _) => NavigateToLiveAnomaly();

        // 启动后最小化到托盘(配置驱动):在 ContentRendered 时隐藏,避免窗口闪烁
        ContentRendered += OnMainWindowContentRendered;

        // WP6: 启动时根据主屏工作区自适应窗口大小:默认 1120x760,但不超过工作区 85%,
        // 也不低于 MinWidth/MinHeight(980x640),避免在小屏或高 DPI 屏上撑满桌面。
        // WP6-P1 修复:原实现 Width=Math.Max(fitWidth, MinWidth) 在工作区小于 MinWidth 时
        // 会使最终窗口超过 SystemParameters.WorkArea(违反硬性要求)。
        // 修正:先保证不低于 MinWidth/MinHeight(可用性下限),再 clamp 到工作区(不超过屏幕)。
        // 工作区小于最小尺寸时,窗口会被夹到工作区大小(略小于 MinWidth,但保证不超过屏幕)。
        // WP6-P1(返工): 仅设 Width 不足以约束--XAML 的 MinWidth=980 是 DependencyProperty,
        // WPF 会把 Width 重新 coerce 回 MinWidth,使窗口仍超过工作区。
        // 必须同时下调 MinWidth/MinHeight 到不超过工作区,才能让 Width 真正生效。
        // 保留原始设计下限(IdealMinWidth/IdealMinHeight)作为"不超过工作区时"的目标,
        // 仅在工作区过小时放宽 MinWidth/MinHeight 约束。
        var workArea = SystemParameters.WorkArea;
        var fitWidth = Math.Min(1120, workArea.Width * 0.85);
        var fitHeight = Math.Min(760, workArea.Height * 0.85);
        var idealMinWidth = MinWidth;   // XAML: 980
        var idealMinHeight = MinHeight; // XAML: 640
        // 工作区小于理想最小尺寸时,放宽 MinWidth/MinHeight 到工作区大小(保证不超过屏幕)
        MinWidth = Math.Min(idealMinWidth, workArea.Width);
        MinHeight = Math.Min(idealMinHeight, workArea.Height);
        Width = Math.Min(Math.Max(fitWidth, MinWidth), workArea.Width);
        Height = Math.Min(Math.Max(fitHeight, MinHeight), workArea.Height);
        UpdateResponsiveLayout(Width);
        SizeChanged += OnMainWindowSizeChanged;
        _initializationCompleted = true;
    }

    /// <summary>暴露 ViewModel 供托盘(App/TrayHost)切换暂停·继续与显示窗口。</summary>
    public MainViewModel ViewModel => _viewModel;

    /// <summary>
    /// 从托盘恢复:显示主窗口并取消最小化、激活焦点。
    /// </summary>
    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Focus();
    }

    /// <summary>
    /// 真正退出:设 _forceExit 绕过 OnClosing 拦截,Close 触发正常关闭与资源释放。
    /// 托盘"退出"菜单与单实例激活以外的退出路径调用。
    /// </summary>
    public void ForceExit()
    {
        _updateCts?.Cancel();
        _forceExit = true;
        Close();
    }

    // 关闭按钮根据设置:最小化到托盘或真正关闭;仅 _forceExit 时始终放行
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_forceExit && _viewModel?.CloseToTrayEnabled == true)
        {
            // WP4:首次关闭到托盘——先 Hide,再用托盘气泡做非阻塞一次性提示。
            // 不再使用 MessageBox(模态框),不阻塞 UI。
            e.Cancel = true;
            Hide();

            if (!_viewModel.CloseToTrayHintShown)
            {
                ShowFirstCloseToTrayHint();
            }

            return;
        }
        base.OnClosing(e);
    }

    /// <summary>
    /// WP4:首次关闭到托盘的非阻塞提示。优先用托盘气泡,托盘不可用时退回窗口内非模态提示。
    /// 不得使用 MessageBox/ShowDialog 等模态框。
    /// 使用 DispatcherTimer 清理瞬时文本,避免 Task.Delay 裸 fire-and-forget。
    /// </summary>
    private void ShowFirstCloseToTrayHint()
    {
        // Lazy-init coordinator (TrayHost 在 App.OnStartup 中创建,此时一定可用)
        if (_closeToTrayHintCoordinator is null)
        {
            var trayHost = (Application.Current as App)?.GetTrayHost();
            _closeToTrayHintCoordinator = new CloseToTrayHintCoordinator(
                isTrayAvailable: () => trayHost is not null,
                tryShowBalloon: () => trayHost?.ShowCloseToTrayHint() ?? false,
                tryShowAndActivateWindow: () =>
                {
                    try
                    {
                        Show();
                        if (WindowState == WindowState.Minimized)
                            WindowState = WindowState.Normal;
                        Activate();
                        return true;
                    }
                    catch (Exception ex)
                    {
                        ErrorLogger.Log(ex, "CloseToTrayHint.ShowAndActivate");
                        return false;
                    }
                },
                tryShowTransientNotice: text =>
                {
                    try
                    {
                        _viewModel.ShowTransientNotice(text, TimeSpan.FromSeconds(8));
                        return true;
                    }
                    catch (Exception ex)
                    {
                        ErrorLogger.Log(ex, "CloseToTrayHint.ShowTransientNotice");
                        return false;
                    }
                },
                isHintShown: () => _viewModel.CloseToTrayHintShown,
                tryMarkHintShown: () => _viewModel.TryMarkCloseToTrayHintShown(),
                logError: (ex, ctx) => ErrorLogger.Log(ex, ctx));
        }

        _closeToTrayHintCoordinator.TryShowHint();
    }

    // async void 为标准 async 事件处理器模式;后台线程仅读取性能计数器原始值,
    // await 切回 UI 线程后做聚合/阈值/CSV,保证这些非线程安全组件单线程访问。
    private async void OnTimerTick(object? sender, EventArgs e)
    {
        // 重入保护:上一周期后台采样未完成时跳过本次,避免并发读同一采集器
        if (_diskRefreshing)
        {
            return;
        }
        _diskRefreshing = true;
        try
        {
            await _viewModel.RefreshAsync();
        }
        catch (OperationCanceledException)
        {
            // 关闭窗口或暂停监控时取消当前磁盘刷新。
        }
        catch (Exception ex)
        {
            // H-16:async void 事件处理器异常不得逃逸到 Dispatcher 引发进程崩溃。
            ErrorLogger.Log(ex, "MainWindow.OnTimerTick");
        }
        finally
        {
            _diskRefreshing = false;
        }
    }

    // async void 为标准 async 事件处理器模式;RefreshProcessesAsync 内部已捕获异常,不会冒泡导致崩溃。
    // WP3:仅负责进程采样与路径映射;ETW attribution 由独立的 OnAttributionTimerTick 处理,
    // 慢/超时不阻塞下一轮进程排行。
    // WP3 复审:用 RefreshCoordinator.TryStartProcessRefresh() 单飞门替代旧 bool 守卫。
    private async void OnProcessTimerTick(object? sender, EventArgs e)
    {
        if (!_refreshCoordinator.TryStartProcessRefresh()) return;
        try
        {
            var task = _viewModel.RefreshProcessesAsync(_refreshCoordinator.Token);
            _refreshCoordinator.TrackProcessRefresh(task);
            await task;
            // 更新历史页应用搜索的路径映射,使搜索列表能显示运行中应用的图标
            UpdateHistoryAppPathMap();
        }
        catch (OperationCanceledException)
        {
            // 关闭窗口或暂停监控时取消当前进程采样。
        }
        catch (Exception ex)
        {
            // H-16:async void 事件处理器异常不得逃逸到 Dispatcher 引发进程崩溃。
            ErrorLogger.Log(ex, "MainWindow.OnProcessTimerTick");
        }
        finally
        {
            _refreshCoordinator.EndProcessRefresh();
        }
    }

    // WP3:ETW attribution 独立调度——使用独立的 TryStartAttributionRefresh 单飞门。
    // 慢/超时不阻塞下一轮进程排行;窗口关闭期间由 OnClosed 统一取消。
    // WP3 复审:用 RefreshCoordinator.TryStartAttributionRefresh() 替代旧 bool 守卫。
    private async void OnAttributionTimerTick(object? sender, EventArgs e)
    {
        if (!_refreshCoordinator.TryStartAttributionRefresh()) return;
        try
        {
            var task = _viewModel.RefreshActualDiskAttributionAsync(_refreshCoordinator.Token);
            _refreshCoordinator.TrackAttributionRefresh(task);
            await task;
        }
        catch (OperationCanceledException)
        {
            // 关闭窗口或暂停监控时取消当前归因刷新。
        }
        catch (Exception ex)
        {
            // H-16:async void 事件处理器异常不得逃逸到 Dispatcher 引发进程崩溃。
            ErrorLogger.Log(ex, "MainWindow.OnAttributionTimerTick");
        }
        finally
        {
            _refreshCoordinator.EndAttributionRefresh();
        }
    }

    // SMART 只读采集独立调度:重入保护与关闭取消由 RefreshCoordinator 统一管理
    // (TryStartSmartRefresh 单飞门 + Token 取消 + Shutdown 有界等待)。
    // 不受 ProcessCollectionEnabled 影响(SMART 是物理盘健康数据,与进程采样无关)。
    private void OnSmartTimerTick(object? sender, EventArgs e)
    {
        _ = RunSmartRefreshAsync(initialSample: false);
    }

    private async Task RunSmartRefreshAsync(bool initialSample)
    {
        if (!_refreshCoordinator.TryStartSmartRefresh()) return;
        try
        {
            var task = initialSample
                ? _viewModel.RefreshSmartInitialSampleAsync(_refreshCoordinator.Token)
                : _viewModel.RefreshSmartAsync(_refreshCoordinator.Token);
            _refreshCoordinator.TrackSmartRefresh(task);
            await task;
        }
        catch (OperationCanceledException)
        {
            // 关闭窗口或暂停监控时取消当前 SMART 请求。
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "MainWindow.RunSmartRefreshAsync");
        }
        finally
        {
            _refreshCoordinator.EndSmartRefresh();
        }
    }

    private void TriggerImmediateSmartRefresh()
    {
        if (!_timer.IsEnabled || !_viewModel.IsSmartEnabled) return;
        _ = RunSmartRefreshAsync(initialSample: true);
    }

    /// <summary>
    /// SMART 设置变更(Enabled/PollIntervalSeconds)后重配 _smartTimer。
    /// 停止旧 timer、使用规范化后的新间隔重新赋值;全局监控未暂停且 SMART 仍启用时启动,关闭时停止。
    /// 只改间隔也必须更新 timer,不能只依赖 TraceHost 的 ShouldRestartTraceHost。
    /// </summary>
    private void OnSmartSettingsChanged(object? sender, EventArgs e)
    {
        var smartSettings = _viewModel.CreateSettingsSnapshot().Smart;
        _historyVm.IsSmartCollectionEnabled = _viewModel.IsSmartEnabled;
        _historyVm.SetSmartWearThresholds(
            smartSettings.WearThresholdPercent,
            smartSettings.WearCriticalPercent);
        _smartTimer.Stop();
        _smartTimer.Interval = TimeSpan.FromSeconds(_viewModel.SmartPollIntervalSeconds);
        // 仅在全局监控运行中(_timer 启用 = 未暂停)且 SMART 启用时启动
        if (_timer.IsEnabled && _viewModel.IsSmartEnabled)
        {
            _smartTimer.Start();
            TriggerImmediateSmartRefresh();
        }
    }

    /// <summary>从进程列表提取 应用名 -> exe 路径 映射,更新到历史页 ViewModel。</summary>
    private void UpdateHistoryAppPathMap()
    {
        var pathMap = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _viewModel.ProcessList.Processes)
        {
            pathMap[item.ProcessName] = item.ExecutablePath;
        }
        _historyVm.UpdateAppPathMap(pathMap);
    }

    /// <summary>
    /// 距下一个自然分钟起点的时长。分钟落盘桶的标签统一由窗口中点推导,
    /// 不把 tick 时刻当作该分钟的起点。
    ///
    /// 曾经在这里做"距边界不足 2 秒就顺延一分钟"的保护,实测有害:DispatcherTimer 的触发相位
    /// 每分钟提前约 0.4 秒,一旦落进最后 2 秒窗口就跳过一次边界,使相邻两次 tick 的标签相同,
    /// 两分钟数据被 upsert 并进一行、中间那一分钟不再有行(2026-09-20 每 4~6 分钟复现)。
    /// 现在只设一个最小间隔避免 0 长度定时器空转:紧贴边界时最多早/晚几百毫秒,
    /// 早触发补出来的那个亚秒级窗口由 MainViewModel 的短窗口延后规则并回下一窗口。
    /// </summary>
    internal static TimeSpan TimeUntilNextMinuteBoundary() => TimeUntilNextMinuteBoundary(DateTime.Now);

    /// <summary>可注入 now 的重载,便于对固定时刻断言(边界前不足 2 秒曾是最容易出错的一档)。</summary>
    internal static TimeSpan TimeUntilNextMinuteBoundary(DateTime now)
    {
        var next = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0).AddMinutes(1);
        var span = next - now;
        return span < MinMinuteBoundaryInterval ? MinMinuteBoundaryInterval : span;
    }

    /// <summary>分钟落盘定时器的最小间隔,避免 Interval=0 时 DispatcherTimer 连续触发。</summary>
    private static readonly TimeSpan MinMinuteBoundaryInterval = TimeSpan.FromMilliseconds(250);

    private void OnStartRequested(object? sender, EventArgs e)
    {
        // 开始 / 继续:启动磁盘采集与分钟落盘(独立于进程采集),进程 timer 按配置决定
        _timer.Start();
        // 暂停期间定时器停着,旧的 Interval 指向已过去的边界,重启前重新对齐自然分钟起点
        _minuteTimer.Interval = TimeUntilNextMinuteBoundary();
        _minuteTimer.Start();
        // SMART timer 随全局监控启停,不受 ProcessCollectionEnabled 影响(物理盘健康数据独立于进程采集)
        if (_viewModel.IsSmartEnabled)
        {
            _smartTimer.Start();
            TriggerImmediateSmartRefresh();
        }
        if (_viewModel.ProcessCollectionEnabled)
        {
            _processTimer.Start();
            // WP3:attribution 独立调度。timer 无条件启动——SMART-only 模式的空 tick 由
            // RefreshActualDiskAttributionAsync 入口保护(_etwAttributorLastEnabled 检查)短路,不产生 IPC 请求。
            // 不能用 IsEtwAttributionEnabled 门控启动:该值仅在 ApplyActualDiskAttributionSettingsAsync
            // 异步完成(UAC 提权 + TraceHost 进程启动)后才置 true,启动瞬间为 false 会导致 timer 永不启动、
            // 归因明细 0 命中且无任何补启动机制。
            _attributionTimer.Start();
        }
        _viewModel.Refresh();
        if (_viewModel.ProcessCollectionEnabled && _refreshCoordinator.TryStartProcessRefresh())
        {
            var task = _viewModel.RefreshProcessesAsync(_refreshCoordinator.Token);
            _refreshCoordinator.TrackProcessRefresh(task);
            _ = task.ContinueWith(_ => _refreshCoordinator.EndProcessRefresh(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private void OnPauseRequested(object? sender, EventArgs e)
    {
        // BH-S01:暂停前先落盘未满分钟桶(磁盘/应用/app_disk),避免暂停丢数。
        try { _viewModel.FlushPendingMinuteStatsOnPause(); }
        catch (Exception ex) { ErrorLogger.Log(ex, "MainWindow.OnPauseRequested.Flush"); }

        // 暂停:停止所有定时器,采集与累计自然冻结
        _timer.Stop();
        _processTimer.Stop();
        _attributionTimer.Stop(); // WP3:attribution 随暂停停止
        _smartTimer.Stop(); // SMART 随暂停停止
        _minuteTimer.Stop();
        // Phase 2:标记恢复首刷丢弃 TraceHost 暂停期间积压窗口(已落盘的当前桶不再 Clear 丢弃)
        _viewModel.MarkAttributionBacklogDropOnResume();
    }

    private void OnSampleIntervalChanged(object? sender, EventArgs e)
    {
        // 切换磁盘采样周期:仅重启磁盘 timer;进程 timer 周期独立配置,不受影响
        _timer.Stop();
        _timer.Interval = TimeSpan.FromSeconds(_viewModel.SelectedSampleInterval);
        _timer.Start();
        _viewModel.Refresh();
    }

    private void OnSettingsRequested(object? sender, EventArgs e)
    {
        OpenSettingsTab(0);
    }

    private void OnSettingsTabRequested(object? sender, int selectedTabIndex)
    {
        OpenSettingsTab(selectedTabIndex);
    }

    /// <summary>
    /// "上次运行回顾"按钮点击:切到概览页(index 0)以展示回看覆盖层。
    /// 数据加载由 EnterHistoryReviewCommand 负责,Tab 切换由 View 负责(MVVM 分离)。
    /// 需求8:再次点击(已在回顾模式)由 EnterHistoryReviewCommand 处理退出。
    /// </summary>
    private void OnEnterHistoryReviewClick(object sender, System.Windows.RoutedEventArgs e)
    {
        // 若已在回顾模式,EnterHistoryReviewCommand 会退出;此处仅切页
        if (!_viewModel.IsHistoryReviewMode)
        {
            MainPages.SelectedIndex = 0;
        }
    }

    /// <summary>鼠标进入回顾覆盖层:暂停自动返回倒计时(需求8)。</summary>
    private void OnReviewOverlayMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _viewModel.IsReviewCountdownPaused = true;
    }

    /// <summary>鼠标离开回顾覆盖层:恢复倒计时并重新从 10 秒计时(需求8:手动交互后可重新计时)。</summary>
    private void OnReviewOverlayMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _viewModel.IsReviewCountdownPaused = false;
        _viewModel.ResetReviewCountdown();
    }

    private async void OpenSettingsTab(int selectedTabIndex)
    {
        try
        {
            await OpenSettingsTabCoreAsync(selectedTabIndex);
        }
        catch (OperationCanceledException)
        {
            // 关闭窗口/退出程序时取消设置提交或更新检查。
        }
        catch (Exception ex)
        {
            // H-16:async void 入口异常不得逃逸到 Dispatcher 引发进程崩溃。
            ErrorLogger.Log(ex, "MainWindow.OpenSettingsTab");
        }
    }

    private async Task OpenSettingsTabCoreAsync(int selectedTabIndex)
    {
        // i18n(Task 3):进入设置前记下旧语言设置,保存成功后用于判定是否需要提示重启。
        var previousLanguage = _viewModel.CreateSettingsSnapshot().Language;
        var window = new SettingsWindow(
            _viewModel.CreateSettingsSnapshot(),
            _viewModel.Disks.Select(d => d.DiskId),
            selectedTabIndex,
            suppressionRules: _viewModel.GetSuppressionRulesSnapshot(),
            onRemoveSuppressionRule: id => _viewModel.TryRemoveSuppressionRule(id),
            updateCoordinator: EnsureUpdateCoordinator(),
            updateCancellation: _updateCts?.Token ?? CancellationToken.None,
            gitHubUpdateCoordinator: EnsureGitHubUpdateCoordinator())
        {
            Owner = this
        };

        if (window.ShowDialog() == true)
        {
            // WP4:主题事务——通过 ThemeSettingsCoordinator 协调即时应用与持久化。
            var newTheme = window.Settings.Theme;

            // Lazy-init theme coordinator with production delegates
            if (_themeCoordinator is null)
            {
                _themeCoordinator = new ThemeSettingsCoordinator(
                    tryApplyTheme: theme => App.TryApplyTheme(theme),
                    getCurrentRuntimeTheme: () => _viewModel.CreateSettingsSnapshot().Theme,
                    setRuntimeTheme: theme => _viewModel.RollbackRuntimeTheme(theme),
                    showSettingsNotice: msg => _viewModel.SettingsNoticeText = msg,
                    logError: (ex, ctx) => ErrorLogger.Log(ex, ctx));
            }

            // 捕获 AutoStart 注册结果(在 saveCallback 内由 UpdateRuntimeSettingsAsync 决定)
            // 注意:不要在此处设 VM Theme——协调器内部先读 oldTheme,再决定 save callback 参数。
            var autoStartOk = true;
            var settingsSaved = false;
            var themeResult = await _themeCoordinator.TryCommitThemeAsync(
                newTheme,
                saveSettingsWithThemeAsync: async (theme) =>
                {
                    // Clone 快照以避免污染原对象,按协调器决定的 theme 参数写入
                    var clone = window.Settings.Clone();
                    clone.Theme = theme;
                    var r = await _viewModel.UpdateRuntimeSettingsAsync(clone);
                    // 保留天数变更后同步历史页提示文案,不必等重启。
                    _historyVm.SetTrendRetentionDays(clone.MinuteRetentionDays);
                    // ETW 开关状态变化后同步历史页空态文案的区分依据。
                    _historyVm.IsAdvancedAttributionEnabled = clone.ActualDiskAttribution.Enabled;
                    autoStartOk = r.AutoStartRegistered;
                    settingsSaved = r.SettingsSaved;
                    return r.SettingsSaved;
                });

            // 主题失败已通过 SettingsNoticeText 安全提示,不弹 MessageBox。
            // 非主题自动启动失败保留原行为(A3),但与主题失败同次发生时不重复弹模态框。
            if (!autoStartOk
                && themeResult != ThemeCommitResult.ThemeApplyFailed
                && themeResult != ThemeCommitResult.SaveFailed)
            {
                MessageBox.Show(
                    this,
                    L.Get("MainWindow.AutoStartFailedMessage"),
                    L.Get("MainWindow.AutoStartFailedTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            // i18n(Task 3):仅当"新设置解析出的实际语言"与当前运行语言不同才提示重启;
            // 用户取消(未进入此分支)或保存失败(settingsSaved=false)都不提示。
            if (settingsSaved
                && L.ShouldPromptRestartForLanguageChange(previousLanguage, window.Settings.Language, L.CurrentLanguage))
            {
                var answer = MessageBox.Show(
                    this,
                    L.Get("Language.RestartPromptMessage"),
                    L.Get("Language.RestartPromptTitle"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (answer == MessageBoxResult.Yes)
                {
                    App.RequestRestart();
                }
            }
        }
    }

    private void OnNavigateClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: not null } element)
        {
            return;
        }

        if (int.TryParse(element.Tag.ToString(), out var index)
            && index >= 0
            && index < MainPages.Items.Count)
        {
            MainPages.SelectedIndex = index;
            UpdateNavigationSelection();
            // 切到历史页时异步刷新筛选列表;页面与新数据加载态先渲染
            if (index == 4)
            {
                _ = HistoryPage.OnPageActivatedAsync();
            }
        }
    }

    private void OnOpenSettingsNavClick(object sender, RoutedEventArgs e)
    {
        var selectedTabIndex = 0;
        if (sender is FrameworkElement { Tag: not null } element
            && int.TryParse(element.Tag.ToString(), out var parsed))
        {
            selectedTabIndex = parsed;
        }

        OpenSettingsTab(selectedTabIndex);
    }

    /// <summary>磁盘卡片"查看事件":跳转到异常事件页并按磁盘筛选。</summary>
    private void OnViewDiskEventsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;

        if (fe.DataContext is PhysicalDiskViewModel physical)
        {
            var volumes = physical.Device.VolumeIds;
            if (volumes.Count == 0) return;
            if (volumes.Count == 1)
            {
                NavigateToDiskEvents(volumes[0]);
                return;
            }

            // 多卷同盘:物理事件本身没有单卷归属,让用户先选卷再进入既有筛选。
            var menu = new ContextMenu { PlacementTarget = fe, Placement = PlacementMode.Bottom };
            foreach (var volume in volumes)
            {
                var item = new MenuItem { Header = L.Format("Disk.ViewVolumeEvents", volume) };
                item.Click += (_, _) => NavigateToDiskEvents(volume);
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
            return;
        }

        var diskId = fe.DataContext is DiskViewModel dvm ? dvm.DiskId : null;
        NavigateToDiskEvents(diskId);
    }

    private void NavigateToDiskEvents(string? diskId)
    {
        if (DataContext is MainViewModel mvm)
        {
            // P0-2 修复:先设筛选再切 tab,避免 AnomalyEvents 异步填充时筛选已设但集合为空的竞态。
            if (!string.IsNullOrEmpty(diskId))
            {
                mvm.SetAnomalyDiskFilter(diskId);
            }
        }

        // 跳转到异常事件页(索引 3)
        MainPages.SelectedIndex = 3;
        UpdateNavigationSelection();
    }

    /// <summary>历史页异常详情"查看实时异常页":跳转到实时异常事件页(索引 3)。</summary>
    internal void NavigateToLiveAnomaly()
    {
        MainPages.SelectedIndex = 3;
        UpdateNavigationSelection();
    }

    private void OnViewAnomalyEventsRequested(object? sender, ProcessItemViewModel process)
    {
        NavigateToLiveAnomaly();
    }

    /// <summary>托盘 SMART 告警气泡点击:打开历史页并切到 SMART 佐证 Tab。</summary>
    internal void NavigateToSmartHistory()
    {
        MainPages.SelectedIndex = 4;
        UpdateNavigationSelection();
        try
        {
            HistoryPage.SelectSmartTab();
            // H-22:托盘入口首次打开历史页时 OnPageSelectionChanged 可能已错过,
            // 主动触发页面激活,使 SMART 佐证 Tab 首次即可加载数据。
            _ = HistoryPage.OnPageActivatedAsync();
        }
        catch (Exception ex) { ErrorLogger.Log(ex, "MainWindow.NavigateToSmartHistory"); }
    }

    private void OnDiskMenuOpenRulesClick(object sender, RoutedEventArgs e)
    {
        OpenSettingsTab(2);
    }

    private static DiskViewModel? GetDiskFromContextMenu(object sender)
    {
        if (sender is not FrameworkElement element)
        {
            return null;
        }

        if (element.DataContext is DiskViewModel direct)
        {
            return direct;
        }

        if (ItemsControl.ItemsControlFromItemContainer(element) is ContextMenu menu
            && menu.PlacementTarget is FrameworkElement target
            && target.DataContext is DiskViewModel disk)
        {
            return disk;
        }

        return null;
    }

    /// <summary>清除异常事件页的磁盘筛选。</summary>
    private void OnClearAnomalyFilterClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel mvm)
        {
            mvm.ClearAnomalyDiskFilter();
        }
    }

    /// <summary>当前异常「确认」。</summary>
    private void OnAcknowledgeAnomalyClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel mvm)
        {
            mvm.AcknowledgeAnomaly(mvm.ResolveOverviewAnomalyTarget());
        }
    }

    /// <summary>当前异常"暂停一小时"。</summary>
    private void OnPauseAnomalyOneHourClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel mvm)
        {
            mvm.SnoozeAnomaly(mvm.ResolveOverviewAnomalyTarget());
        }
    }

    /// <summary>当前异常"本次忽略"。</summary>
    private void OnIgnoreAnomalyOnceClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel mvm)
        {
            mvm.IgnoreAnomalyOnce(mvm.ResolveOverviewAnomalyTarget());
        }
    }

    private void OnMinimizeToTrayClick(object sender, RoutedEventArgs e)
    {
        Hide();
    }

    // WP7-R2(T8):概览/磁盘页视图切换与异常页签已改为 RadioButton TwoWay IsChecked 绑定
    // (StringEqualsToBoolConverter.ConvertBack 写回选中值),原 OnOverviewDiskViewClick/OnAnomalyTabClick 已移除。


    /// <summary>
    /// "处理"/"查看详情"按钮点击:
    /// Active 事件 → 弹出 ContextMenu(确认/忽略/暂停/信任);
    /// 非 Active 事件 → 打开右侧详情抽屉。
    /// </summary>
    private void OnActionMenuButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
        {
            return;
        }

        // 非 Active 事件:打开详情抽屉而非操作菜单
        if (button.DataContext is AnomalyEventItemViewModel ev
            && ev.Status != AnomalyStatus.Active
            && DataContext is MainViewModel mvm)
        {
            mvm.SelectedAnomalyEvent = ev;
            return;
        }

        // Active 事件:弹出操作菜单
        if (button.ContextMenu is { } menu)
        {
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            menu.IsOpen = true;
        }
    }

    /// <summary>
    /// "导出事件"按钮:弹出 SaveFileDialog,将当前筛选结果导出为 CSV(UTF-8 BOM)。
    /// 写入失败时弹出错误提示,不阻断应用。
    /// </summary>
    private void OnExportAnomalyEventsClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel mvm)
        {
            return;
        }

        var dialog = new SaveFileDialog
        {
            Filter = L.Get("Anomaly.Export.DialogFilter"),
            DefaultExt = ".csv",
            FileName = L.Format("Anomaly.Export.FileName", DateTime.Now.ToString("yyyyMMdd_HHmmss"))
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var csv = mvm.GetAnomalyEventsCsv();
            File.WriteAllText(dialog.FileName, csv, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                L.Format("Anomaly.Export.Failed", ex.Message),
                L.Get("Anomaly.Export.Title"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    /// <summary>关闭右侧详情抽屉(点击抽屉右上角关闭按钮)。</summary>
    private void OnCloseAnomalyDetailDrawerClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel mvm)
        {
            mvm.SelectedAnomalyEvent = null;
        }
    }

    // WP6-P2: 侧栏折叠/展开状态。折叠时侧栏宽度 56px(仅图标),展开时 220px(图标+文字)。
    // 折叠时隐藏所有导航按钮的文字标签、标题、副标题,仅保留图标,节省窄屏空间。
    // 展开宽度 220 吸收英文导航文字膨胀,须与 MainWindow.xaml 的 SidebarColumn 保持一致。
    private const double SidebarCollapsedWidth = 56.0;
    private const double SidebarExpandedWidth = 220.0;
    private bool _sidebarCollapsed;
    private bool? _lastAutoCollapseState;

    /// <summary>切换侧栏折叠/展开状态。</summary>
    private void OnSidebarToggleClick(object sender, RoutedEventArgs e)
    {
        _sidebarCollapsed = !_sidebarCollapsed;
        ApplySidebarState();
    }

    private void OnMainWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
        {
            UpdateResponsiveLayout(e.NewSize.Width);
        }
    }

    private void UpdateResponsiveLayout(double windowWidth)
    {
        var shouldCollapse = ShouldAutoCollapseSidebar(windowWidth);
        if (_lastAutoCollapseState is null || _lastAutoCollapseState.Value != shouldCollapse)
        {
            _lastAutoCollapseState = shouldCollapse;
            _sidebarCollapsed = shouldCollapse;
            ApplySidebarState();
            return;
        }

        AnomalyDetailDrawer.Width = ComputeAnomalyDrawerWidth(windowWidth);
    }

    private static bool ShouldAutoCollapseSidebar(double windowWidth)
        => double.IsFinite(windowWidth) && windowWidth < 1200;

    private static double ComputeAnomalyDrawerWidth(double windowWidth)
    {
        if (!double.IsFinite(windowWidth)) return 380;
        var sidebarWidth = ShouldAutoCollapseSidebar(windowWidth) ? SidebarCollapsedWidth : SidebarExpandedWidth;
        return Math.Clamp((windowWidth - sidebarWidth) * 0.32, 280.0, 380.0);
    }

    /// <summary>根据 _sidebarCollapsed 应用侧栏视觉状态(折叠/展开)。</summary>
    private void ApplySidebarState()
    {
        var targetWidth = _sidebarCollapsed ? SidebarCollapsedWidth : SidebarExpandedWidth;
        SidebarColumn.Width = new GridLength(targetWidth);

        // 折叠时隐藏文字标签和标题,展开时显示
        var labelVisibility = _sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        OverviewNavLabel.Visibility = labelVisibility;
        DiskNavLabel.Visibility = labelVisibility;
        AppNavLabel.Visibility = labelVisibility;
        EventNavLabel.Visibility = labelVisibility;
        HistoryNavLabel.Visibility = labelVisibility;
        SettingsNavLabel.Visibility = labelVisibility;
        SidebarTitle.Visibility = labelVisibility;
        SidebarSubtitle.Visibility = labelVisibility;

        SidebarLogoPanel.Visibility = labelVisibility;
        SidebarHeaderDivider.Visibility = labelVisibility;
        SidebarHeaderPanel.Margin = _sidebarCollapsed
            ? new Thickness(12, 16, 12, 12)
            : new Thickness(16, 22, 16, 20);
        Grid.SetColumn(SidebarToggle, _sidebarCollapsed ? 0 : 1);
        Grid.SetColumnSpan(SidebarToggle, _sidebarCollapsed ? 2 : 1);
        SidebarToggle.Margin = _sidebarCollapsed
            ? new Thickness(0)
            : new Thickness(8, 0, 0, 0);
        SidebarToggle.HorizontalAlignment = _sidebarCollapsed
            ? HorizontalAlignment.Center
            : HorizontalAlignment.Right;
        SidebarToggleIcon.LayoutTransform = new RotateTransform(_sidebarCollapsed ? 0 : 180);
        SidebarToggle.ToolTip = _sidebarCollapsed
            ? L.Get("Shell.Sidebar.Expand")
            : L.Get("Shell.Sidebar.Collapse");
        AutomationProperties.SetName(
            SidebarToggle,
            _sidebarCollapsed ? L.Get("Shell.Sidebar.Expand") : L.Get("Shell.Sidebar.Collapse"));

        var navButtons = new[]
        {
            OverviewNavButton, DiskNavButton, AppNavButton,
            EventNavButton, HistoryNavButton, SettingsNavButton
        };
        foreach (var button in navButtons)
        {
            button.HorizontalContentAlignment = _sidebarCollapsed
                ? HorizontalAlignment.Center
                : HorizontalAlignment.Left;
            button.Padding = _sidebarCollapsed
                ? new Thickness(8, 10, 8, 10)
                : new Thickness(12, 10, 12, 10);
            button.Margin = _sidebarCollapsed
                ? new Thickness(4, 0, 4, 6)
                : new Thickness(10, 0, 10, 6);
        }

        var width = ActualWidth > 0 ? ActualWidth : Width;
        AnomalyDetailDrawer.Width = ComputeAnomalyDrawerWidth(width);
    }

    private void UpdateNavigationSelection()
    {
        var buttons = new[] { OverviewNavButton, DiskNavButton, AppNavButton, EventNavButton, HistoryNavButton };
        for (var i = 0; i < buttons.Length; i++)
        {
            // 用 Tag 标记选中状态,样式由 NavButtonStyle 的 DataTrigger 响应 Tag 驱动,
            // 避免直接赋值 Foreground/Background 覆盖 hover 等 Style.Triggers。
            // Tag 原本存页面索引(用于 OnNavigateClick),改为同时承载选中标记:
            // 选中时 Tag = "Selected",未选中时 Tag = 原始索引字符串。
            var selected = i == MainPages.SelectedIndex;
            buttons[i].Tag = selected ? "Selected" : i.ToString();
        }
    }

    private async void OnApplicationRuleRequested(object? sender, ProcessItemViewModel process)
    {
        try
        {
            var settings = _viewModel.CreateSettingsSnapshot();
            var existingRule = settings.AnomalyRules.ApplicationRules.FirstOrDefault(rule =>
                IsSameApplicationRule(rule, process));
            var window = new ApplicationRuleWindow(process, existingRule)
            {
                Owner = this
            };

            if (window.ShowDialog() == true && window.Rule is not null)
            {
                await _viewModel.AddOrUpdateApplicationRuleAsync(window.Rule);
            }
        }
        catch (OperationCanceledException)
        {
            // 关闭窗口/退出程序时取消规则保存。
        }
        catch (Exception ex)
        {
            // H-16:async void 事件处理器异常不得逃逸到 Dispatcher 引发进程崩溃。
            ErrorLogger.Log(ex, "MainWindow.OnApplicationRuleRequested");
        }
    }

    private async void OnMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_actualDiskAttributionInitialized) return;
            _actualDiskAttributionInitialized = true;
            await _viewModel.InitializeActualDiskAttributionAsync();
            // P1-3: 首启后若全局监控已运行(OnStartRequested 已调 _timer.Start)且 SMART 启用,启动 SMART timer。
            // OnMainWindowLoaded 在 Loaded 事件触发,此时 _timer 可能已由构造函数中的 _timer.Start() 启动。
            if (_timer.IsEnabled && _viewModel.IsSmartEnabled)
            {
                _smartTimer.Start();
                TriggerImmediateSmartRefresh();
            }
        }
        catch (OperationCanceledException)
        {
            // 关闭窗口/退出程序时取消初始化。
        }
        catch (Exception ex)
        {
            // H-16:async void 事件处理器异常不得逃逸到 Dispatcher 引发进程崩溃。
            ErrorLogger.Log(ex, "MainWindow.OnMainWindowLoaded");
        }
    }

    private void OnMainWindowContentRendered(object? sender, EventArgs e)
    {
        if (_viewModel.MinimizeToTrayOnStartup)
        {
            Hide();
        }

        StartStartupUpdateCheck();
        StartStartupGitHubUpdateCheck();
    }

    private GitHubUpdateCoordinator EnsureGitHubUpdateCoordinator()
    {
        _updateCts ??= new CancellationTokenSource();
        _gitHubUpdateCoordinator ??= new GitHubUpdateCoordinator(
            () => new GitHubUpdateClient(),
            text => DispatchUpdateUi(() => _viewModel.ShowTransientNotice(text, TimeSpan.FromSeconds(8))),
            (text, release) => DispatchUpdateUi(() =>
            {
                (Application.Current as App)?.GetTrayHost()?.ShowUpdateAvailable(text, release.HtmlUrl);
            }));
        return _gitHubUpdateCoordinator;
    }

    private UpdateCoordinator EnsureUpdateCoordinator()
    {
        _updateCts ??= new CancellationTokenSource();
        _updateCoordinator ??= new UpdateCoordinator(
            SupportClient.TryCreateProduction,
            text => DispatchUpdateUi(() => _viewModel.ShowTransientNotice(text, TimeSpan.FromSeconds(8))),
            (text, url) => DispatchUpdateUi(() =>
            {
                (Application.Current as App)?.GetTrayHost()?.ShowUpdateAvailable(text, url);
            }));
        return _updateCoordinator;
    }

    private void DispatchUpdateUi(Action action)
    {
        if (_updateCts?.IsCancellationRequested == true)
        {
            return;
        }

        try
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_updateCts?.IsCancellationRequested == true)
                {
                    return;
                }

                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    ErrorLogger.Log(ex, "MainWindow.DispatchUpdateUi");
                }
            });
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "MainWindow.DispatchUpdateUi.BeginInvoke");
        }
    }

    private void StartStartupUpdateCheck()
    {
        if (!AppVersionInfo.HasNetworkOrigin)
        {
            return;
        }

        var enabled = _viewModel.CreateSettingsSnapshot().CheckForUpdatesOnStartup;
        var coordinator = EnsureUpdateCoordinator();
        var ct = _updateCts!.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await coordinator.CheckAsync(
                    automatic: true,
                    startupCheckEnabled: enabled,
                    localBuild: AppVersionInfo.Build,
                    cancellationToken: ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 退出时取消,不写 UI、不补 Save
            }
            catch (Exception ex)
            {
                ErrorLogger.Log(ex, "MainWindow.StartStartupUpdateCheck");
            }
        }, ct);
    }

    private void StartStartupGitHubUpdateCheck()
    {
        if (!_viewModel.CreateSettingsSnapshot().CheckGitHubUpdatesOnStartup)
        {
            return;
        }

        var coordinator = EnsureGitHubUpdateCoordinator();
        var ct = _updateCts!.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await coordinator.CheckAsync(
                    automatic: true,
                    startupCheckEnabled: true,
                    cancellationToken: ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 退出时取消,不写 UI、不补 Save
            }
            catch (Exception ex)
            {
                ErrorLogger.Log(ex, "MainWindow.StartStartupGitHubUpdateCheck");
            }
        }, ct);
    }

    private static bool IsSameApplicationRule(ApplicationAnomalyRuleSettings rule, ProcessItemViewModel process)
    {
        // Low:与 P2 的 GetApplicationStateKey/MatchesApplicationRule 统一 Trim 口径。
        var rulePath = rule.ExecutablePath?.Trim();
        var processPath = process.ExecutablePath?.Trim();
        if (!string.IsNullOrWhiteSpace(rulePath) || !string.IsNullOrWhiteSpace(processPath))
        {
            return string.Equals(rulePath, processPath, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(rule.ProcessName?.Trim(), process.ProcessName?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private void OnProcessCollectionSettingsChanged(object? sender, EventArgs e)
    {
        ConfigureProcessTimer(startImmediately: true);
    }

    private void ConfigureProcessTimer(bool startImmediately)
    {
        // P1-2:只管理进程采集 timer。分钟落盘 timer 独立于进程采集,
        // 由全局监控的暂停/继续(OnStartRequested/OnPauseRequested)控制。
        _processTimer.Stop();
        _processTimer.Interval = TimeSpan.FromSeconds(_viewModel.ProcessSampleIntervalSeconds);

        // WP3:attribution timer 周期与进程 timer 同步更新,但独立调度。
        _attributionTimer.Stop();
        _attributionTimer.Interval = TimeSpan.FromSeconds(_viewModel.ProcessSampleIntervalSeconds);

        if (!_viewModel.ProcessCollectionEnabled)
        {
            return;
        }

        if (startImmediately)
        {
            _processTimer.Start(); // 进程采集独立于 ETW,始终启动
            // WP3:attribution 独立调度(无条件启动;SMART-only 空 tick 由 VM 入口保护短路,见 OnStartRequested 注释)
            _attributionTimer.Start();
            if (_refreshCoordinator.TryStartProcessRefresh())
            {
                var task = _viewModel.RefreshProcessesAsync(_refreshCoordinator.Token);
                _refreshCoordinator.TrackProcessRefresh(task);
                _ = task.ContinueWith(_ => _refreshCoordinator.EndProcessRefresh(),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    /// <summary>
    /// WP3 复审:窗口关闭时停止定时器,通过 RefreshCoordinator 取消在途任务并等待有界时间。
    /// 若超时仍有在途任务,协调器注册延迟 cleanup continuation 等待任务完成后
    /// 安全释放资源(观察异常、不裸 fire-and-forget)。
    ///
    /// WPF 线程安全:延迟 cleanup 内检查 Dispatcher 可用性,避免 Dispatcher 已关闭时崩溃。
    /// </summary>
    protected override void OnClosed(EventArgs e)
    {
        if (!_initializationCompleted)
        {
            base.OnClosed(e);
            return;
        }

        _updateCts?.Cancel();
        _updateCoordinator?.Dispose();
        _updateCoordinator = null;
        _gitHubUpdateCoordinator?.Dispose();
        _gitHubUpdateCoordinator = null;

        // 1. 停止所有定时器,防止新 Tick 触发
        _timer.Stop();
        _processTimer.Stop();
        _attributionTimer.Stop();
        _smartTimer.Stop();
        _minuteTimer.Stop();
        _anomalyDurationTimer.Stop();

        // 2. 构建资源清理回调。正常路径由 Shutdown 在 UI 线程同步调用;
        //    延迟路径 (TimedOut) 由 continuation 在 ThreadPool 调用,
        //    需检查 Dispatcher 可用性以确保 VM 释放安全(若 Dispatcher 已关闭则直接释放)。
        Action cleanupResources = () =>
        {
            if (Dispatcher.HasShutdownStarted)
            {
                // Dispatcher 已关闭:不需要再调度到 UI 线程,直接释放
                DisposeResources();
            }
            else
            {
                try
                {
                    // Invoke 从非 UI 线程阻塞等候操作在 UI 线程执行;本身已在 UI 线程时同步执行。
                    Dispatcher.Invoke(() => DisposeResources(), DispatcherPriority.Background);
                }
                catch
                {
                    // Dispatcher invoke 失败(已关闭/异常):回退到直接释放
                    DisposeResources();
                }
            }
        };

        // 3. 协调器:取消 + 有界等待在途任务(3s)。Shutdown 根据结果立即或延迟调用 cleanupResources。
        // H-5:在 UI 线程使用 DispatcherFrame 非阻塞等待,让被取消但延续需回投
        // DispatcherSynchronizationContext 的 async 任务毫秒级完成,避免 Task.WaitAll 卡死整个超时窗口。
        Func<Task[], TimeSpan, bool> waitAll;
        if (SynchronizationContext.Current is DispatcherSynchronizationContext
            && !Dispatcher.HasShutdownStarted)
        {
            waitAll = WaitTasksOnUiThread;
        }
        else
        {
            // 非 UI 上下文(或 Dispatcher 已关闭)回退阻塞等待。
            waitAll = static (tasks, timeout) =>
                Task.WaitAll(tasks, (int)timeout.TotalMilliseconds);
        }
        _refreshCoordinator.Shutdown(TimeSpan.FromSeconds(3), cleanupResources, waitAll);

        // 4. 释放协调器自身(幂等;TimedOut 路径不阻塞,仅观察已完成的延迟清理异常)
        _refreshCoordinator.Dispose();
        base.OnClosed(e);
    }

    /// <summary>
    /// H-5:在 UI 线程用有界 <see cref="DispatcherFrame"/> 等待在途任务完成。
    /// 所有任务完成时通过 continuation 投递到 Dispatcher 立即结束等待帧;
    /// 超时由 DispatcherTimer 截止。仅应在 UI 线程且 Dispatcher 未关闭时调用。
    /// </summary>
    private bool WaitTasksOnUiThread(Task[] tasks, TimeSpan timeout)
    {
        // Low:任务已全部完成时直接返回,避免无谓进入 PushFrame 与创建定时器。
        if (tasks.All(t => t.IsCompleted))
        {
            return true;
        }

        var dispatcher = Dispatcher;
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Send, dispatcher)
        {
            Interval = timeout
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        try
        {
            _ = Task.WhenAll(tasks).ContinueWith(
                _ =>
                {
                    try
                    {
                        dispatcher.BeginInvoke(
                            DispatcherPriority.Send,
                            new Action(() => frame.Continue = false));
                    }
                    catch
                    {
                        // Dispatcher 已关闭/不可用时直接结束等待帧。
                        frame.Continue = false;
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            timer.Stop();
        }
        return tasks.All(t => t.IsCompleted);
    }

    /// <summary>释放 ViewModel 与 HistoryViewModel 资源(由 cleanupResources 同步/延迟调用)。</summary>
    private void DisposeResources()
    {
        _historyVm.Dispose();
        _viewModel.Dispose();
    }
}
