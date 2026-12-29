using System.Windows;
using System.Windows.Controls;

namespace DiskIoStats.Controls;

public sealed class ResponsiveCardPanel : Panel
{
    public static readonly DependencyProperty ColumnGapProperty =
        DependencyProperty.Register(
            nameof(ColumnGap),
            typeof(double),
            typeof(ResponsiveCardPanel),
            new FrameworkPropertyMetadata(12d, FrameworkPropertyMetadataOptions.AffectsMeasure,
                null, CoerceNonNegativeDouble));

    public static readonly DependencyProperty RowGapProperty =
        DependencyProperty.Register(
            nameof(RowGap),
            typeof(double),
            typeof(ResponsiveCardPanel),
            new FrameworkPropertyMetadata(8d, FrameworkPropertyMetadataOptions.AffectsMeasure,
                null, CoerceNonNegativeDouble));

    public static readonly DependencyProperty MinColumnWidthProperty =
        DependencyProperty.Register(
            nameof(MinColumnWidth),
            typeof(double),
            typeof(ResponsiveCardPanel),
            new FrameworkPropertyMetadata(360d, FrameworkPropertyMetadataOptions.AffectsMeasure,
                null, CoercePositiveDouble));

    public static readonly DependencyProperty MaxColumnsProperty =
        DependencyProperty.Register(
            nameof(MaxColumns),
            typeof(int),
            typeof(ResponsiveCardPanel),
            new FrameworkPropertyMetadata(2, FrameworkPropertyMetadataOptions.AffectsMeasure,
                null, CoercePositiveInt));

    // 最近一次 MeasureOverride 的布局缓存:ArrangeOverride 复用行高,避免重复调用 child.Measure。
    private double _cachedItemWidth = double.NaN;
    private int _cachedColumnCount;
    private int _cachedVisibleCount = -1;
    private List<double>? _cachedRowHeights;

    // WP7: 参数校验回调——确保布局参数不产生负值/零宽度/无限制列数
    internal static object CoerceNonNegativeDouble(DependencyObject d, object baseValue)
        => baseValue is double v && double.IsFinite(v) && v >= 0 ? v : 0d;

    internal static object CoercePositiveDouble(DependencyObject d, object baseValue)
        => baseValue is double v && double.IsFinite(v) && v > 0 ? v : 1d;

    internal static object CoercePositiveInt(DependencyObject d, object baseValue)
        => baseValue is int i && i >= 1 ? i : 1;

    public double ColumnGap
    {
        get => (double)GetValue(ColumnGapProperty);
        set => SetValue(ColumnGapProperty, value);
    }

    public double RowGap
    {
        get => (double)GetValue(RowGapProperty);
        set => SetValue(RowGapProperty, value);
    }

    public double MinColumnWidth
    {
        get => (double)GetValue(MinColumnWidthProperty);
        set => SetValue(MinColumnWidthProperty, value);
    }

    public int MaxColumns
    {
        get => (int)GetValue(MaxColumnsProperty);
        set => SetValue(MaxColumnsProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var visibleCount = CountVisibleChildren();
        if (visibleCount == 0)
        {
            _cachedRowHeights = null;
            _cachedColumnCount = 0;
            _cachedVisibleCount = 0;
            _cachedItemWidth = double.NaN;
            return new Size(0, 0);
        }

        var availableWidth = double.IsInfinity(availableSize.Width) ? MinColumnWidth * 2 + ColumnGap : availableSize.Width;
        var columnCount = GetColumnCount(availableWidth, visibleCount);
        var itemWidth = GetItemWidth(availableWidth, columnCount);
        var rowHeights = MeasureRows(itemWidth, columnCount);
        _cachedItemWidth = itemWidth;
        _cachedColumnCount = columnCount;
        _cachedVisibleCount = visibleCount;
        _cachedRowHeights = rowHeights;
        var totalHeight = rowHeights.Sum() + Math.Max(0, rowHeights.Count - 1) * RowGap;

        return new Size(availableWidth, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var visibleCount = CountVisibleChildren();
        if (visibleCount == 0)
        {
            return finalSize;
        }

        var columnCount = GetColumnCount(finalSize.Width, visibleCount);
        var itemWidth = GetItemWidth(finalSize.Width, columnCount);
        var expectedRowCount = (visibleCount + columnCount - 1) / columnCount;
        // P2R-M10:缓存命中必须同时校验可见数/行数/列数/列宽,
        // 任一失配都不得复用陈旧行高(子项 Collapsed 切换或宽度变化时行高会随之改变)。
        var widthChanged = Math.Abs(_cachedItemWidth - itemWidth) >= 0.01;
        var cacheHit = _cachedRowHeights is not null
            && _cachedVisibleCount == visibleCount
            && _cachedRowHeights.Count == expectedRowCount
            && _cachedColumnCount == columnCount
            && !widthChanged;
        List<double> rowHeights;
        if (cacheHit)
        {
            rowHeights = _cachedRowHeights!;
        }
        else if (widthChanged)
        {
            // 宽度变化时旧 DesiredSize 基于旧宽度,必须按新宽度重新测量行高,不能沿用陈旧结果。
            rowHeights = MeasureRows(itemWidth, columnCount);
            _cachedItemWidth = itemWidth;
            _cachedColumnCount = columnCount;
            _cachedVisibleCount = visibleCount;
            _cachedRowHeights = rowHeights;
        }
        else
        {
            // 列宽未变:用各子项当前 DesiredSize 推导行高,不重复 Measure。
            rowHeights = BuildRowHeightsFromDesiredSize(columnCount);
        }

        var y = 0d;
        var visibleIndex = 0;
        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            var row = visibleIndex / columnCount;
            var column = visibleIndex % columnCount;
            var x = column * (itemWidth + ColumnGap);
            var rowHeight = row < rowHeights.Count ? rowHeights[row] : child.DesiredSize.Height;

            child.Arrange(new Rect(x, y, itemWidth, rowHeight));

            if (column == columnCount - 1)
            {
                y += rowHeight + RowGap;
            }

            visibleIndex++;
        }

        return finalSize;
    }

    private int CountVisibleChildren()
    {
        var count = 0;
        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility != Visibility.Collapsed)
            {
                count++;
            }
        }

        return count;
    }

    private int GetColumnCount(double availableWidth, int visibleCount)
    {
        var maxColumns = Math.Max(1, MaxColumns);
        var bestFit = 1;
        for (var columns = 2; columns <= maxColumns; columns++)
        {
            var width = (availableWidth - ColumnGap * (columns - 1)) / columns;
            if (width >= MinColumnWidth)
            {
                bestFit = columns;
            }
        }

        return Math.Min(bestFit, Math.Max(1, visibleCount));
    }

    private double GetItemWidth(double availableWidth, int columnCount)
    {
        return columnCount == 1
            ? availableWidth
            : (availableWidth - ColumnGap * (columnCount - 1)) / columnCount;
    }

    private List<double> MeasureRows(double itemWidth, int columnCount)
    {
        var rowHeights = new List<double>();
        var visibleIndex = 0;
        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            child.Measure(new Size(itemWidth, double.PositiveInfinity));

            var row = visibleIndex / columnCount;
            if (row == rowHeights.Count)
            {
                rowHeights.Add(0);
            }

            rowHeights[row] = Math.Max(rowHeights[row], child.DesiredSize.Height);
            visibleIndex++;
        }

        return rowHeights;
    }

    /// <summary>按已测量子项的 DesiredSize 汇总行高(不触发重新 Measure),供 Arrange 兜底使用。</summary>
    private List<double> BuildRowHeightsFromDesiredSize(int columnCount)
    {
        var rowHeights = new List<double>();
        var visibleIndex = 0;
        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            var row = visibleIndex / columnCount;
            if (row == rowHeights.Count)
            {
                rowHeights.Add(0);
            }

            rowHeights[row] = Math.Max(rowHeights[row], child.DesiredSize.Height);
            visibleIndex++;
        }

        return rowHeights;
    }
}
