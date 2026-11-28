using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using DiskIoStats.Config;
using DiskIoStats.Controls;
using DiskIoStats.Stats;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Views;

/// <summary>
/// WPF live sorting helper. Enables automatic re-sort when items raise PropertyChanged
/// for the sorted property, eliminating the need for manual view.Refresh() calls.
/// </summary>
internal static class LiveSortHelper
{
    /// <summary>
    /// Configure live sorting on an ICollectionView for a single property.
    /// If the view doesn't support live sorting (ICollectionViewLiveShaping), falls back to standard sort (no error).
    /// </summary>
    internal static void ConfigureLiveSort(ICollectionView view, string propertyName, ListSortDirection direction)
    {
        view.SortDescriptions.Clear();
        view.SortDescriptions.Add(new SortDescription(propertyName, direction));

        if (view is ICollectionViewLiveShaping liveView && liveView.CanChangeLiveSorting)
        {
            liveView.LiveSortingProperties.Clear();
            liveView.LiveSortingProperties.Add(propertyName);
            liveView.IsLiveSorting = true;
        }
    }
}

/// <summary>
/// Process ranking view. Column visibility is applied in code-behind because GridViewColumn is not in the visual tree.
/// </summary>
public partial class ProcessListView : UserControl
{
    private readonly Dictionary<GridViewColumn, double> _columnWidths = new();
    /// <summary>各列原始 Header(字符串),用于排序时恢复并追加箭头指示器。</summary>
    private readonly Dictionary<GridViewColumn, string> _originalHeaders = new();
    private ProcessListViewModel? _viewModel;
    private GridViewColumn? _sortColumn;
    private ListSortDirection _sortDirection = ListSortDirection.Descending;
    private AppDetailWindow? _appDetailWindow;

    public ProcessListView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        DataContextChanged += OnDataContextChanged;
        ProcessList.AddHandler(GridViewColumnHeader.ClickEvent, new RoutedEventHandler(OnColumnHeaderClick));
    }

    /// <summary>
    /// "…"按钮左键弹出 ContextMenu:WPF Button.ContextMenu 默认仅右键触发,
    /// 需在 Click 中手动打开,否则用户无法通过左键操作应用排行行内菜单。
    /// </summary>
    private void OnActionMenuButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.ContextMenu is { } menu)
        {
            menu.PlacementTarget = button;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    private void OnDataInfoClick(object sender, RoutedEventArgs e)
    {
        if (DataInfoPopup is not null)
        {
            DataInfoPopup.IsOpen = !DataInfoPopup.IsOpen;
        }
    }

    /// <summary>
    /// 普通滚轮保留垂直滚动语义，按住 Shift 时才将滚轮转换为水平滚动。
    /// </summary>
    private void OnAttributionDetailMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer sv
            && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
            && sv.ScrollableWidth > 0)
        {
            sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta);
            e.Handled = true;
        }
    }

    private void OnProcessListMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            return;
        }

        var scrollViewer = sender as ScrollViewer
                           ?? FindAncestorScrollViewer(e.OriginalSource as DependencyObject);
        if (scrollViewer is not null && scrollViewer.ScrollableWidth > 0)
        {
            scrollViewer.ScrollToHorizontalOffset(scrollViewer.HorizontalOffset - e.Delta);
            e.Handled = true;
        }
    }

    private static ScrollViewer? FindAncestorScrollViewer(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is ScrollViewer scrollViewer)
            {
                return scrollViewer;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }


    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        SeedDefaultColumnWidths();
        CaptureColumnWidths();
        CaptureOriginalHeaders();
        ApplyFocusColumnHeaders();
        AttachViewModel(DataContext as ProcessListViewModel);

        // 默认按总速度降序(与 UpdateProcesses 中的插入排序一致),显示箭头指示器
        _sortColumn = TotalSpeedColumn;
        _sortDirection = ListSortDirection.Descending;
        UpdateColumnHeaderArrows();

        // 设置默认 SortDescription,使 CollectionViewSource 在数据到达前就有正确的排序规则。
        // 否则首帧数据按物理顺序显示,与箭头指示不一致(排序混乱根因之一)。
        var view = CollectionViewSource.GetDefaultView(ProcessList.ItemsSource);
        LiveSortHelper.ConfigureLiveSort(view, nameof(ProcessItemViewModel.FocusTotalBytes), ListSortDirection.Descending);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        AttachViewModel(e.NewValue as ProcessListViewModel);
    }

    private void AttachViewModel(ProcessListViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel))
        {
            ApplyColumnOrder();
            ApplyColumnVisibility();
            ApplyFocusColumnHeaders();
            return;
        }

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.ViewDetailsRequested -= OnViewDetailsRequested;
        }

        _viewModel = viewModel;

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.ViewDetailsRequested += OnViewDetailsRequested;
        }

        ApplyColumnOrder();
        ApplyColumnVisibility();
        ApplyFocusColumnHeaders();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProcessListViewModel.ShowAppDriveColumn)
            or nameof(ProcessListViewModel.ShowPidColumn)
            or nameof(ProcessListViewModel.ShowSinceStartReadColumn)
            or nameof(ProcessListViewModel.ShowSinceStartWriteColumn)
            or nameof(ProcessListViewModel.ShowLastHourReadColumn)
            or nameof(ProcessListViewModel.ShowLastHourWriteColumn)
            or nameof(ProcessListViewModel.ShowTodayReadColumn)
            or nameof(ProcessListViewModel.ShowTodayWriteColumn)
            or nameof(ProcessListViewModel.ShowReadSpeedColumn)
            or nameof(ProcessListViewModel.ShowWriteSpeedColumn)
            or nameof(ProcessListViewModel.ShowTotalSpeedColumn)
            or nameof(ProcessListViewModel.ShowActualWriteDriveColumn)
            or nameof(ProcessListViewModel.ShowActualReadDriveColumn)
            or nameof(ProcessListViewModel.RankingFocus))
        {
            if (e.PropertyName == nameof(ProcessListViewModel.RankingFocus)
                && _viewModel is not null)
            {
                ApplyFocusColumnHeaders();
                if (!_viewModel.IsUserSorted)
                {
                    var view = CollectionViewSource.GetDefaultView(ProcessList.ItemsSource);
                    LiveSortHelper.ConfigureLiveSort(view, nameof(ProcessItemViewModel.FocusTotalBytes), ListSortDirection.Descending);
                }
            }

            ApplyColumnVisibility();
        }
        // 列顺序变更(用户调序/实际盘前置)时重排 GridView 列
        if (e.PropertyName == nameof(ProcessListViewModel.ColumnLayoutVersion))
        {
            ApplyColumnOrder();
            ApplyColumnVisibility();
        }
    }

    /// <summary>列 Key -> GridViewColumn 引用映射。</summary>
    private GridViewColumn? ColumnByKey(string key) => key switch
    {
        ProcessColumnKeys.App => ProcessNameColumn,
        ProcessColumnKeys.ActualWriteDrive => ActualWriteDriveColumn,
        ProcessColumnKeys.ActualReadDrive => ActualReadDriveColumn,
        ProcessColumnKeys.TotalSpeed => TotalSpeedColumn,
        ProcessColumnKeys.Sparkline => SparklineColumn,
        ProcessColumnKeys.WriteSpeed => WriteSpeedColumn,
        ProcessColumnKeys.ReadSpeed => ReadSpeedColumn,
        ProcessColumnKeys.LastHourWrite => LastHourWriteColumn,
        ProcessColumnKeys.LastHourRead => LastHourReadColumn,
        ProcessColumnKeys.SinceStartWrite => SinceStartWriteColumn,
        ProcessColumnKeys.SinceStartRead => SinceStartReadColumn,
        ProcessColumnKeys.Instance => InstanceCountColumn,
        ProcessColumnKeys.Pid => PidColumn,
        ProcessColumnKeys.AppDrive => AppDriveColumn,
        _ => null
    };

    /// <summary>按 ColumnConfigs 顺序重排 GridView 列。布局中未出现的 Today 兼容列保持末尾隐藏。</summary>
    private void ApplyColumnOrder()
    {
        if (_viewModel is null) return;
        var gridView = ProcessList.View as GridView;
        if (gridView is null) return;

        CaptureColumnWidths();
        var columns = gridView.Columns;
        // 按 ColumnConfigs 顺序逐个 Move 到目标位置。
        // 操作列(无 x:Name,始终最右)不参与重排。
        int targetIndex = 0;
        foreach (var cfg in _viewModel.ColumnConfigs)
        {
            var col = ColumnByKey(cfg.Key);
            if (col is null) continue;  // Operation 列无映射,跳过(保持在末尾)
            int currentIndex = columns.IndexOf(col);
            if (currentIndex >= 0 && currentIndex != targetIndex)
            {
                columns.Move(currentIndex, targetIndex);
            }
            targetIndex++;
        }
    }

    /// <summary>口径切换时同步总速度/写入/读取列头，并刷新排序箭头用的原始标题。</summary>
    private void ApplyFocusColumnHeaders()
    {
        var mode = _viewModel?.RankingFocus ?? RankingFocusMode.Speed;
        SetFocusColumnHeader(TotalSpeedColumn, RankingFocusMode.TotalHeader(mode));
        SetFocusColumnHeader(WriteSpeedColumn, RankingFocusMode.WriteHeader(mode));
        SetFocusColumnHeader(ReadSpeedColumn, RankingFocusMode.ReadHeader(mode));
        CaptureOriginalHeaders();
        UpdateColumnHeaderArrows();
    }

    private static void SetFocusColumnHeader(GridViewColumn? column, string text)
    {
        if (column is null)
        {
            return;
        }

        if (column.Header is GridViewColumnHeader gch)
        {
            gch.Tag = text;
            gch.Content = text;
        }
        else
        {
            column.Header = text;
        }
    }

    private void ApplyColumnVisibility()
    {
        if (_viewModel is null)
        {
            return;
        }

        CaptureColumnWidths();

        var focus = RankingFocusMode.Normalize(_viewModel.RankingFocus);
        var hideSinceStartExtras = focus == RankingFocusMode.SinceStart;
        var hideLastHourExtras = focus == RankingFocusMode.LastHour;

        SetColumnVisible(AppDriveColumn, _viewModel.ShowAppDriveColumn);
        SetColumnVisible(PidColumn, _viewModel.ShowPidColumn);
        SetColumnVisible(SinceStartReadColumn, _viewModel.ShowSinceStartReadColumn && !hideSinceStartExtras);
        SetColumnVisible(SinceStartWriteColumn, _viewModel.ShowSinceStartWriteColumn && !hideSinceStartExtras);
        SetColumnVisible(LastHourReadColumn, _viewModel.ShowLastHourReadColumn && !hideLastHourExtras);
        SetColumnVisible(LastHourWriteColumn, _viewModel.ShowLastHourWriteColumn && !hideLastHourExtras);
        SetColumnVisible(TodayReadColumn, _viewModel.ShowTodayReadColumn);
        SetColumnVisible(TodayWriteColumn, _viewModel.ShowTodayWriteColumn);
        SetColumnVisible(ReadSpeedColumn, _viewModel.ShowReadSpeedColumn);
        SetColumnVisible(WriteSpeedColumn, _viewModel.ShowWriteSpeedColumn);
        SetColumnVisible(TotalSpeedColumn, _viewModel.ShowTotalSpeedColumn);
        SetColumnVisible(SparklineColumn, _viewModel.ShowSparklineColumn);
        SetColumnVisible(ActualWriteDriveColumn, _viewModel.ShowActualWriteDriveColumn);
        SetColumnVisible(ActualReadDriveColumn, _viewModel.ShowActualReadDriveColumn);
    }

    private void CaptureColumnWidths()
    {
        foreach (var column in new[]
        {
            ProcessNameColumn,
            AppDriveColumn,
            ActualWriteDriveColumn,
            ActualReadDriveColumn,
            PidColumn,
            InstanceCountColumn,
            SinceStartReadColumn,
            SinceStartWriteColumn,
            LastHourReadColumn,
            LastHourWriteColumn,
            TodayReadColumn,
            TodayWriteColumn,
            ReadSpeedColumn,
            WriteSpeedColumn,
            TotalSpeedColumn,
            SparklineColumn
        })
        {
            if (!_columnWidths.ContainsKey(column) && column.Width > 0)
            {
                _columnWidths[column] = column.Width;
            }
        }
    }

    private void SeedDefaultColumnWidths()
    {
        // WP6-R2:默认列宽合计按 1120 默认窗口宽度校准(不含可选列时无横向滚动),
        // 与 ProcessListView.xaml 中 GridViewColumn 的初始 Width 保持一致。
        _columnWidths.TryAdd(ProcessNameColumn, 172);
        _columnWidths.TryAdd(AppDriveColumn, 60);
        _columnWidths.TryAdd(ActualWriteDriveColumn, 60);
        _columnWidths.TryAdd(ActualReadDriveColumn, 60);
        _columnWidths.TryAdd(PidColumn, 80);
        _columnWidths.TryAdd(InstanceCountColumn, 52);
        _columnWidths.TryAdd(SinceStartReadColumn, 84);
        _columnWidths.TryAdd(SinceStartWriteColumn, 84);
        _columnWidths.TryAdd(LastHourReadColumn, 84);
        _columnWidths.TryAdd(LastHourWriteColumn, 84);
        _columnWidths.TryAdd(TodayReadColumn, 80);
        _columnWidths.TryAdd(TodayWriteColumn, 80);
        _columnWidths.TryAdd(ReadSpeedColumn, 96);
        _columnWidths.TryAdd(WriteSpeedColumn, 96);
        _columnWidths.TryAdd(TotalSpeedColumn, 108);
        _columnWidths.TryAdd(SparklineColumn, 64);
    }

    private void SetColumnVisible(GridViewColumn column, bool visible)
    {
        column.Width = visible
            ? _columnWidths.TryGetValue(column, out var width) ? width : double.NaN
            : 0;
    }

    /// <summary>
    /// "查看应用读写详情":打开应用详情弹窗(进程实例 + 实际读写文件)。
    /// </summary>
    private void OnViewDetailsRequested(object? sender, ProcessItemViewModel item)
    {
        OpenAppDetailWindow(item);
    }

    /// <summary>双击应用行打开详情弹窗(需求4:避免功能只藏在右键菜单)。</summary>
    private void OnProcessListMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // 仅响应 ListViewItem 双击(点击表头/空白不触发)
        if (e.OriginalSource is not DependencyObject d) return;
        if (FindAncestor<ListViewItem>(d) is null) return;
        if (ProcessList.SelectedItem is ProcessItemViewModel item)
        {
            OpenAppDetailWindow(item);
        }
    }

    /// <summary>打开应用详情弹窗。</summary>
    private void OpenAppDetailWindow(ProcessItemViewModel item)
    {
        if (item is null) return;
        if (Window.GetWindow(this)?.DataContext is not ViewModels.MainViewModel mainVm) return;

        // 详情窗只允许一个实例。先关闭旧窗，确保其 Closed 回调完成后再创建新 VM/Window。
        if (_appDetailWindow is not null)
        {
            _appDetailWindow.Close();
            _appDetailWindow = null;
        }

        var vm = mainVm.OpenAppDetail(item);
        if (vm is null) return;

        var window = new AppDetailWindow(vm)
        {
            Owner = Window.GetWindow(this)
        };
        // 传入关闭的 VM 校验,避免旧窗口回调清空新窗口
        _appDetailWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_appDetailWindow, window))
            {
                _appDetailWindow = null;
            }
            mainVm.CloseAppDetail(vm);
        };
        window.Show();
    }

    /// <summary>向上查找指定类型的祖先元素。</summary>
    private static T? FindAncestor<T>(DependencyObject current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T target) return target;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    /// <summary>
    /// "恢复默认排序"按钮点击:Command 重置 VM 的 _userSorted 标志,
    /// 此处同步清 View 端 SortDescriptions 并重设默认(总速度降序),
    /// 否则用户手动排序后点恢复,View 的 SortDescriptions 仍是用户上次的选择(P0-6 排序混乱根因之一)。
    /// </summary>
    private void OnResetUserSortClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null) return;
        _viewModel.ResetUserSortCommand.Execute(null);
        var view = CollectionViewSource.GetDefaultView(ProcessList.ItemsSource);
        LiveSortHelper.ConfigureLiveSort(view, nameof(ProcessItemViewModel.FocusTotalBytes), ListSortDirection.Descending);
        _sortColumn = TotalSpeedColumn;
        _sortDirection = ListSortDirection.Descending;
        UpdateColumnHeaderArrows();
    }

    private void OnColumnHeaderClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column: { } column })
        {
            return;
        }

        var propertyName = GetSortProperty(column);
        if (propertyName is null)
        {
            return;
        }

        _sortDirection = ReferenceEquals(_sortColumn, column) && _sortDirection == ListSortDirection.Descending
            ? ListSortDirection.Ascending
            : ListSortDirection.Descending;
        _sortColumn = column;
        UpdateColumnHeaderArrows();

        var view = CollectionViewSource.GetDefaultView(ProcessList.ItemsSource);
        LiveSortHelper.ConfigureLiveSort(view, propertyName, _sortDirection);

        if (_viewModel is not null)
        {
            _viewModel.MarkUserSorted();
        }
    }

    private string? GetSortProperty(GridViewColumn column)
    {
        if (ReferenceEquals(column, ProcessNameColumn)) return nameof(ProcessItemViewModel.ProcessName);
        if (ReferenceEquals(column, AppDriveColumn)) return nameof(ProcessItemViewModel.AppDriveText);
        if (ReferenceEquals(column, PidColumn)) return nameof(ProcessItemViewModel.Pid);
        if (ReferenceEquals(column, InstanceCountColumn)) return nameof(ProcessItemViewModel.InstanceCount);
        if (ReferenceEquals(column, SinceStartReadColumn)) return nameof(ProcessItemViewModel.SinceStartReadBytes);
        if (ReferenceEquals(column, SinceStartWriteColumn)) return nameof(ProcessItemViewModel.SinceStartWriteBytes);
        if (ReferenceEquals(column, LastHourReadColumn)) return nameof(ProcessItemViewModel.LastHourReadBytes);
        if (ReferenceEquals(column, LastHourWriteColumn)) return nameof(ProcessItemViewModel.LastHourWriteBytes);
        if (ReferenceEquals(column, TodayReadColumn)) return nameof(ProcessItemViewModel.TodayReadBytes);
        if (ReferenceEquals(column, TodayWriteColumn)) return nameof(ProcessItemViewModel.TodayWriteBytes);
        if (ReferenceEquals(column, ReadSpeedColumn)) return nameof(ProcessItemViewModel.FocusReadBytes);
        if (ReferenceEquals(column, WriteSpeedColumn)) return nameof(ProcessItemViewModel.FocusWriteBytes);
        if (ReferenceEquals(column, TotalSpeedColumn)) return nameof(ProcessItemViewModel.FocusTotalBytes);
        return null;
    }

    /// <summary>从列取原始 header 名:优先 GridViewColumnHeader.Tag,其次 string Header。</summary>
    internal static string? GetOriginalHeader(GridViewColumn column)
    {
        if (column.Header is GridViewColumnHeader gch)
        {
            return gch.Tag as string ?? gch.Content as string;
        }
        return column.Header as string;
    }

    internal void RecaptureHeadersForTest() => CaptureOriginalHeaders();

    internal string? GetOriginalHeaderForTest(GridViewColumn column) => _originalHeaders.TryGetValue(column, out var h) ? h : null;

    /// <summary>捕获所有列的原始 Header 文本,用于排序后恢复(去除箭头)。</summary>
    private void CaptureOriginalHeaders()
    {
        _originalHeaders.Clear();
        if (ProcessList.View is GridView gridView)
        {
            foreach (var column in gridView.Columns)
            {
                var header = GetOriginalHeader(column);
                if (!string.IsNullOrEmpty(header))
                {
                    _originalHeaders[column] = header;
                }
            }
        }
    }

    /// <summary>
    /// 更新所有列头:恢复原始 Header,然后为当前排序列添加统一矢量方向图标。
    /// 在 OnLoaded 初始化默认排序时和 OnColumnHeaderClick 切换排序列时调用。
    /// </summary>
    private void UpdateColumnHeaderArrows()
    {
        if (ProcessList.View is not GridView gridView)
        {
            return;
        }

        foreach (var column in gridView.Columns)
        {
            if (_originalHeaders.TryGetValue(column, out var originalHeader))
            {
                if (column.Header is GridViewColumnHeader gch)
                {
                    gch.Content = originalHeader;
                }
                else
                {
                    column.Header = originalHeader;
                }
            }
        }

        if (_sortColumn is not null && _originalHeaders.TryGetValue(_sortColumn, out var headerText))
        {
            if (_sortColumn.Header is GridViewColumnHeader gch2)
            {
                gch2.Content = CreateSortHeader(headerText, _sortDirection);
            }
            else
            {
                _sortColumn.Header = CreateSortHeader(headerText, _sortDirection);
            }
        }
    }

    private static object CreateSortHeader(string headerText, ListSortDirection direction)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(new TextBlock
        {
            Text = headerText,
            VerticalAlignment = VerticalAlignment.Center
        });
        panel.Children.Add(new VectorIcon
        {
            Data = (Geometry)Application.Current.FindResource(
                direction == ListSortDirection.Descending
                    ? "IconChevronDownGeometry"
                    : "IconChevronUpGeometry"),
            Width = 10,
            Height = 10,
            Margin = new Thickness(4, 0, 0, 0)
        });
        return panel;
    }
}
