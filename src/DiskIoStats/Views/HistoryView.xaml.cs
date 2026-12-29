using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Views;

/// <summary>
/// 历史页视图。DataContext 由 MainWindow 在创建时注入 HistoryViewModel。
/// 切换到本页时由 MainWindow 触发 RefreshKnownApps 刷新应用下拉。
/// </summary>
public partial class HistoryView : UserControl
{
    /// <summary>
    /// 持有父级 Window 引用以便在 Unloaded 时取消订阅。
    /// Popup 的 StaysOpen=True 时为独立 Win32 顶层窗口,主窗口移动/缩放时不会自动跟随,
    /// 需监听 LocationChanged/SizeChanged 主动关闭,避免下拉窗滞留原屏幕位置。
    /// </summary>
    private Window? _hostWindow;

    public HistoryView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 页面被切到时先渲染加载态,应用名/磁盘列表在后台读取;
    /// 回放与 SMART 等子页只在对应 Tab 可见时按需加载。
    /// </summary>
    public async Task OnPageActivatedAsync()
    {
        if (DataContext is not HistoryViewModel vm) return;
        await vm.ActivatePageAsync();
        LoadSelectedTabData();
    }

    private void OnHistoryTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // H-19:Selector.SelectionChangedEvent 会从 Replay / SMART 子页内部的 ListView、
        // DatePicker、ComboBox 冒泡到 HistoryTabs;只响应 HistoryTabs 自身触发的选中变化,
        // 避免每次点击子页列表项都重查 SQLite 并清空选区。
        if (!ReferenceEquals(e.OriginalSource, HistoryTabs)) return;
        if (!IsLoaded) return;
        LoadSelectedTabData();
    }

    /// <summary>只加载当前可见子页需要的数据,避免默认进入趋势时顺带查询回放/SMART。</summary>
    private void LoadSelectedTabData()
    {
        if (!IsLoaded || DataContext is not HistoryViewModel vm) return;
        if (HistoryTabs.SelectedItem is not TabItem { Tag: string tag }) return;

        if (string.Equals(tag, HistoryTabKeys.Replay, StringComparison.Ordinal))
        {
            vm.QueryReplay();
        }
        else if (string.Equals(tag, HistoryTabKeys.Smart, StringComparison.Ordinal))
        {
            _ = vm.EnsureSmartDataAsync();
        }
    }

    private bool _defaultTrendTabSelected;

    /// <summary>切到 SMART 佐证 Tab(托盘磨损告警气泡点击入口)。</summary>
    public void SelectSmartTab()
    {
        if (SelectTabByTag(HistoryTabKeys.Smart))
        {
            // H-22:冷启动首次从托盘跳转 SMART 时尚未进入过历史页,
            // 需同时标记默认落地页已处理,避免随后 OnLoaded 的
            // SelectDefaultTrendTabOnce 把页签覆写回「应用趋势」。
            _defaultTrendTabSelected = true;
        }
    }

    /// <summary>首次进入历史页落在「应用趋势」，回放是附加能力而不是默认落地页。</summary>
    private void SelectDefaultTrendTabOnce()
    {
        if (_defaultTrendTabSelected)
        {
            return;
        }

        if (SelectTabByTag(HistoryTabKeys.Trend))
        {
            _defaultTrendTabSelected = true;
        }
    }

    /// <summary>按 TabItem.Tag 的稳定 ASCII 键选中子页,不依赖 Header 展示文案。</summary>
    private bool SelectTabByTag(string tag)
    {
        if (HistoryTabs is null)
        {
            return false;
        }

        foreach (var item in HistoryTabs.Items)
        {
            if (item is TabItem tab && tab.Tag is string tabTag
                && string.Equals(tabTag, tag, StringComparison.Ordinal))
            {
                HistoryTabs.SelectedItem = tab;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Loaded 时订阅父窗口的 LocationChanged/SizeChanged:
    /// Popup(StaysOpen=True)是独立顶层窗口,主窗口移动或缩放时它不会跟随,
    /// 此时主动关闭避免下拉窗停留在旧屏幕位置形成"残留"。
    /// 幂等:WPF 中 Loaded 可能在元素重入视觉树时重复触发而无中间 Unloaded,
    /// 先清理可能的旧订阅避免重复挂载导致回调多次与订阅泄漏。
    /// </summary>
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        App.ThemeChanged -= OnThemeChanged;
        App.ThemeChanged += OnThemeChanged;

        if (_hostWindow is not null)
        {
            _hostWindow.LocationChanged -= OnHostWindowMovedOrResized;
            _hostWindow.SizeChanged -= OnHostWindowMovedOrResized;
        }
        _hostWindow = Window.GetWindow(this);
        if (_hostWindow is not null)
        {
            _hostWindow.LocationChanged += OnHostWindowMovedOrResized;
            _hostWindow.SizeChanged += OnHostWindowMovedOrResized;
        }

        SelectDefaultTrendTabOnce();
        LoadSelectedTabData();
    }

    /// <summary>页面卸载时关闭所有 Popup 并取消订阅,避免内存泄漏与回调到已释放控件。</summary>
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        App.ThemeChanged -= OnThemeChanged;
        AppSearchPopup.IsOpen = false;
        DataInfoPopup.IsOpen = false;
        if (_hostWindow is not null)
        {
            _hostWindow.LocationChanged -= OnHostWindowMovedOrResized;
            _hostWindow.SizeChanged -= OnHostWindowMovedOrResized;
            _hostWindow = null;
        }
    }

    /// <summary>主窗口移动或缩放时关闭所有 StaysOpen=True 的 Popup,防止滞留原位。</summary>
    private void OnHostWindowMovedOrResized(object? sender, EventArgs e)
    {
        AppSearchPopup.IsOpen = false;
        DataInfoPopup.IsOpen = false;
    }

    /// <summary>主题资源字典替换后强制刷新热力图、趋势图例与环比前景,使转换器读取新主题。</summary>
    private void OnThemeChanged(object? sender, EventArgs e)
    {
        AppDiskHeatmapItems.Items.Refresh();
        SmartDiskHeatmapItems.Items.Refresh();
        DailyHeatmapItems.Items.Refresh();
        TrendLegendItems.Items.Refresh();
        // 环比前景由 DeltaToForegroundConverter 按主题资源计算,主题切换后强制重算目标绑定。
        foreach (var deltaText in new[]
                 {
                     AnomalyCountDeltaTextBlock, AnomalyPeakDeltaTextBlock,
                     ReportReadDeltaTextBlock, ReportWriteDeltaTextBlock, ReportAnomalyDeltaTextBlock
                 })
        {
            deltaText.GetBindingExpression(TextBlock.ForegroundProperty)?.UpdateTarget();
        }
    }

    /// <summary>「数据说明」按钮:切换说明浮层。</summary>
    private void OnDataInfoClick(object sender, RoutedEventArgs e)
    {
        DataInfoPopup.IsOpen = !DataInfoPopup.IsOpen;
    }

    /// <summary>请求跳转到实时异常页(详情面板"查看实时异常页"按钮)。</summary>
    public event EventHandler? ViewLiveAnomaly;

    /// <summary>详情面板"查看实时异常页":冒泡事件给 MainWindow 处理导航。</summary>
    private void OnViewLiveAnomalyClick(object sender, RoutedEventArgs e)
    {
        ViewLiveAnomaly?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>关闭异常事件详情弹窗,同时清除列表选中行。</summary>
    private void OnCloseAnomalyDetailClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is HistoryViewModel vm)
        {
            vm.SelectedAnomalyEvent = null;
        }
    }

    /// <summary>GridView 不支持星号列宽,将剩余宽度分配给事件对象与关联应用列。</summary>
    private void OnAnomalyHistoryListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not ListView list || list.ActualWidth <= 0) return;

        const double fixedColumnsWidth = 500; // 时间、类型、指标、状态、持续
        var flexibleWidth = Math.Max(200,
            list.ActualWidth - SystemParameters.VerticalScrollBarWidth - fixedColumnsWidth - 4);
        AnomalyObjectColumn.Width = Math.Max(80, flexibleWidth * 0.4);
        AnomalySuspectColumn.Width = Math.Max(120, flexibleWidth - AnomalyObjectColumn.Width);
    }

    /// <summary>应用贡献排行点击:选中该应用并刷新为单应用趋势(F4)。</summary>
    private void OnContributionListMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListView lv) return;
        var dep = (DependencyObject)e.OriginalSource;
        while (dep is not null && dep is not ListViewItem)
        {
            dep = GetSafeParent(dep);
        }
        if (dep is ListViewItem item
            && item.DataContext is AppContributionRow row
            && DataContext is HistoryViewModel vm)
        {
            vm.SelectApp(row.AppName);
            e.Handled = true;
        }
    }

    /// <summary>
    /// 向上取父元素:Visual/Visual3D 走视觉树,Run/Hyperlink 等 ContentElement 走逻辑树,
    /// 避免对非 Visual 元素调用 VisualTreeHelper.GetParent 抛 InvalidOperationException。
    /// </summary>
    private static DependencyObject? GetSafeParent(DependencyObject current)
        => current is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(current)
            : LogicalTreeHelper.GetParent(current);

    /// <summary>异常回溯每页条数变更:0->20, 1->50, 2->100</summary>
    private void OnAnomalyPageSizeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is HistoryViewModel vm && sender is ComboBox cb && cb.SelectedIndex >= 0)
        {
            vm.SetAnomalyPageSize(cb.SelectedIndex switch
            {
                1 => 50,
                2 => 100,
                _ => 20
            });
        }
    }

    /// <summary>日报每页条数变更:0->20, 1->50, 2->100</summary>
    private void OnReportPageSizeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is HistoryViewModel vm && sender is ComboBox cb && cb.SelectedIndex >= 0)
        {
            vm.SetReportPageSize(cb.SelectedIndex switch
            {
                1 => 50,
                2 => 100,
                _ => 20
            });
        }
    }

    /// <summary>搜索框鼠标点击:仅明确鼠标点击输入框时打开 Popup 并隐藏占位符。</summary>
    private void OnAppSearchBoxPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is HistoryViewModel vm)
        {
            vm.IsAppSearchPopupOpen = true;
        }
        AppPlaceholder.Visibility = Visibility.Collapsed;
    }

    /// <summary>搜索框失焦:延迟关闭 Popup(让 ListBox 点击先触发 SelectionChanged)。</summary>
    private void OnAppSearchBoxLostFocus(object sender, RoutedEventArgs e)
    {
        AppPlaceholder.Visibility = Visibility.Visible;
        // 延迟关闭:如果焦点转移到 Popup 内的 ListBox,SelectionChanged 会先触发并关闭 Popup;
        // 如果是点击外部,延迟后关闭。
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            if (DataContext is HistoryViewModel vm)
            {
                vm.IsAppSearchPopupOpen = false;
                vm.AppSearchText = null;
            }
        });
    }

    /// <summary>下拉箭头按钮:切换 Popup 展开。</summary>
    private void OnAppDropdownButtonClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is HistoryViewModel vm)
        {
            vm.IsAppSearchPopupOpen = !vm.IsAppSearchPopupOpen;
        }
        if (AppSearchPopup.IsOpen)
        {
            AppSearchBox.Focus();
        }
    }

    /// <summary>搜索框键盘:Escape 关闭 Popup,Enter 选择第一个匹配项。</summary>
    private void OnAppSearchBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not HistoryViewModel vm) return;
        if (e.Key == Key.Escape)
        {
            vm.IsAppSearchPopupOpen = false;
            vm.AppSearchText = null;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            // Enter 选择第一个匹配项
            if (AppSearchList.Items.Count > 0 && AppSearchList.Items[0] is AppSearchItem first)
            {
                vm.SelectApp(first.Key);
                vm.AppSearchText = null;
                vm.IsAppSearchPopupOpen = false;
            }
            e.Handled = true;
        }
    }

    /// <summary>从搜索列表选择应用:设置 SelectedApp、查询趋势并关闭 Popup。</summary>
    private void OnAppSearchListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListBox lb || lb.SelectedItem is not AppSearchItem item) return;
        if (DataContext is HistoryViewModel vm)
        {
            vm.SelectApp(item.Key);
            vm.AppSearchText = null;
            vm.IsAppSearchPopupOpen = false;
        }
        // 清除选中项,使同一项可再次选择(否则第二次点击不触发 SelectionChanged)
        lb.SelectedIndex = -1;
    }

    private void OnReplayAnchorDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListView list || list.SelectedItem is not ReplayAnchorRow row)
        {
            return;
        }

        if (DataContext is HistoryViewModel vm)
        {
            vm.SeekReplay(row);
        }
    }

    /// <summary>清空对比应用选择。</summary>
    private void OnClearCompareAppClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is HistoryViewModel vm)
        {
            vm.SelectedCompareApp = null;
        }
    }
}
