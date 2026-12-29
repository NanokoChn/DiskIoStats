using System.Collections.Generic;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Controls;

/// <summary>
/// 应用占比条(Phase 2 Task 6):横向堆叠单条,多分段并排。
/// DP <see cref="Segments"/> 接收 <see cref="AppContributionSegment"/> 列表;
/// - 分段 Rectangle 宽度 = Ratio(0-1) × 可用宽(内部换算,不经 Percent 0-100);
/// - 颜色按 ColorKey 解析 DynamicResource Brush(SetResourceReference,主题切换自动换色,
///   不传 Brush 进数据,守主题纪律);
/// - 分段 tooltip:Name + PercentText + 格式化字节;
/// - 空列表/全 0 段:控件整体隐藏(不显示全零占比条)。
/// 布局契约:Ratio 应在 [0,1] 且各段之和 ≤ 1,但控件按实际和防御性归一。
/// </summary>
public partial class AppContributionBar : UserControl
{
    /// <summary>分段间固定间隙(像素)。</summary>
    private const double SegmentGap = 1.0;

    /// <summary>分段条高度(像素)。</summary>
    private const double SegmentHeight = 18.0;

    private INotifyCollectionChanged? _subscribedSegments;
    private bool _themeSubscribed;
    /// <summary>上次应用分段宽度时的可用宽度;用于跳过宽度未变化的重算。</summary>
    private double _lastUsableWidth = double.NaN;

    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.Register(
        nameof(Segments),
        typeof(IReadOnlyList<AppContributionSegment>),
        typeof(AppContributionBar),
        new PropertyMetadata(null, OnSegmentsChanged));

    /// <summary>占比条分段数据;null/空/全 0 段时控件隐藏。</summary>
    public IReadOnlyList<AppContributionSegment>? Segments
    {
        get => (IReadOnlyList<AppContributionSegment>?)GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    private static void OnSegmentsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var bar = (AppContributionBar)d;
        bar.UnsubscribeSegments();
        if (bar.IsLoaded && e.NewValue is INotifyCollectionChanged collection)
        {
            bar._subscribedSegments = collection;
            collection.CollectionChanged += bar.OnSegmentsCollectionChanged;
        }
        bar.Rebuild();
    }

    public AppContributionBar()
    {
        InitializeComponent();
        // SizeChanged 由 BarHost 的 XAML 事件挂载(窗口缩放/首次布局);
        // Loaded 时补算一次,不再常驻 LayoutUpdated 全局回调。
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_themeSubscribed)
        {
            App.ThemeChanged += OnThemeChanged;
            _themeSubscribed = true;
        }
        // 卸载期间解绑的集合在重新进入视觉树时按需重绑。
        if (_subscribedSegments is null && Segments is INotifyCollectionChanged collection)
        {
            _subscribedSegments = collection;
            collection.CollectionChanged += OnSegmentsCollectionChanged;
        }
        UpdateSegmentWidths();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_themeSubscribed)
        {
            App.ThemeChanged -= OnThemeChanged;
            _themeSubscribed = false;
        }
        UnsubscribeSegments();
        _lastUsableWidth = double.NaN;
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        Rebuild();
        LegendItems.Items.Refresh();
    }

    private void OnSegmentsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => Rebuild();

    private void UnsubscribeSegments()
    {
        if (_subscribedSegments is null) return;
        _subscribedSegments.CollectionChanged -= OnSegmentsCollectionChanged;
        _subscribedSegments = null;
    }

    private void OnBarSizeChanged(object? sender, SizeChangedEventArgs e)
        => UpdateSegmentWidths();

    /// <summary>
    /// 重建分段:空/全 0 隐藏;否则生成 Rectangle(动态资源 Fill + tooltip)并按当前宽度换算。
    /// </summary>
    private void Rebuild()
    {
        // 分段容器重建后必须按当前宽度重算,即使可用宽与上次相同。
        _lastUsableWidth = double.NaN;
        var segments = Segments;
        if (segments is null || segments.Count == 0 || !HasPositiveRatio(segments))
        {
            SetCurrentValue(VisibilityProperty, Visibility.Collapsed);
            BarPanel.Children.Clear();
            return;
        }

        BarPanel.Children.Clear();
        for (var i = 0; i < segments.Count; i++)
        {
            var s = segments[i];
            var rect = new Rectangle
            {
                Height = SegmentHeight,
                RadiusX = 3,
                RadiusY = 3
            };
            // DynamicResource 语义:主题切换(Light/Dark)时自动换色;键缺失时透明(由 VM 保证键有效)
            rect.SetResourceReference(Shape.FillProperty, s.ColorKey);
            rect.ToolTip = L.Format(
                "Chart.Contribution.Tooltip",
                s.Name,
                s.PercentText,
                FormatHelper.FormatBytes(s.Bytes));
            BarPanel.Children.Add(rect);
        }
        SetCurrentValue(VisibilityProperty, Visibility.Visible);
        UpdateSegmentWidths();
    }

    private static bool HasPositiveRatio(IReadOnlyList<AppContributionSegment> segments)
    {
        foreach (var s in segments)
        {
            if (double.IsFinite(s.Ratio) && s.Ratio > 0) return true;
        }
        return false;
    }

    /// <summary>
    /// 按当前可用宽更新各分段宽度(宽度_i = Ratio_i/总Ratio × 可用宽,尾差补偿到最大段)。
    /// 仅当可用宽变化或数据重建时重算(由 Loaded/SizeChanged/数据变更触发)。
    /// </summary>
    private void UpdateSegmentWidths()
    {
        var segments = Segments;
        if (segments is null || segments.Count == 0) return;
        if (BarPanel.Children.Count != segments.Count) return; // 容器尚未重建(布局前)

        var usable = BarPanel.ActualWidth > 0
            ? BarPanel.ActualWidth // 边框/内边距之外的真实可用宽(由 BarHost 布局决定)
            : BarHost.ActualWidth - BarHost.BorderThickness.Left - BarHost.BorderThickness.Right
              - BarHost.Padding.Left - BarHost.Padding.Right;
        if (usable <= 0) return;
        if (usable.Equals(_lastUsableWidth)) return;
        _lastUsableWidth = usable;

        var ratios = new double[segments.Count];
        for (var i = 0; i < segments.Count; i++) ratios[i] = segments[i].Ratio;
        var widths = ComputeSegmentWidths(ratios, usable, SegmentGap);
        var left = 0d;
        for (var i = 0; i < widths.Length; i++)
        {
            if (BarPanel.Children[i] is Rectangle rect)
            {
                rect.Width = widths[i];
                Canvas.SetLeft(rect, left);
                Canvas.SetTop(rect, 0);
            }

            left += widths[i];
            if (i < widths.Length - 1) left += SegmentGap;
        }
    }

    /// <summary>
    /// 分段像素宽度纯函数(可测):宽度_i = ratio_i/总Ratio × (可用宽 - 段间隙×(段数-1)),
    /// 四舍五入后把尾差补偿到最大段,保证各段宽度之和恰好填满可用宽。
    /// Ratio 越界(负值/超大)防御性钳制:负值按 0,总和按实际和归一。
    /// </summary>
    internal static double[] ComputeSegmentWidths(IReadOnlyList<double> ratios, double usableWidth, double gap)
    {
        var result = new double[ratios.Count];
        if (ratios.Count == 0 || usableWidth <= 0) return result;

        double totalRatio = 0;
        foreach (var r in ratios) totalRatio += double.IsFinite(r) && r > 0 ? r : 0;
        if (totalRatio <= 0) return result;

        var avail = usableWidth - gap * (ratios.Count - 1);
        if (avail <= 0) return result;

        var maxIdx = 0;
        var maxVal = -1.0;
        for (var i = 0; i < ratios.Count; i++)
        {
            var ratio = double.IsFinite(ratios[i]) && ratios[i] > 0 ? ratios[i] : 0;
            result[i] = Math.Round(ratio / totalRatio * avail);
            if (result[i] > maxVal)
            {
                maxVal = result[i];
                maxIdx = i;
            }
        }

        double sum = 0;
        foreach (var w in result) sum += w;
        var drift = avail - sum; // 四舍五入尾差(极小,补偿到最大段)
        result[maxIdx] += drift;
        if (result[maxIdx] < 0) result[maxIdx] = 0;
        return result;
    }
}
