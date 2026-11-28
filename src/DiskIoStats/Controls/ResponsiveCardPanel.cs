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
        if (InternalChildren.Count == 0)
        {
            return new Size(0, 0);
        }

        var availableWidth = double.IsInfinity(availableSize.Width) ? MinColumnWidth * 2 + ColumnGap : availableSize.Width;
        var columnCount = GetColumnCount(availableWidth);
        var itemWidth = GetItemWidth(availableWidth, columnCount);
        var rowHeights = MeasureRows(itemWidth, columnCount);
        var totalHeight = rowHeights.Sum() + Math.Max(0, rowHeights.Count - 1) * RowGap;

        return new Size(availableWidth, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (InternalChildren.Count == 0)
        {
            return finalSize;
        }

        var columnCount = GetColumnCount(finalSize.Width);
        var itemWidth = GetItemWidth(finalSize.Width, columnCount);
        var rowHeights = MeasureRows(itemWidth, columnCount);

        var y = 0d;
        for (var index = 0; index < InternalChildren.Count; index++)
        {
            var row = index / columnCount;
            var column = index % columnCount;
            var x = column * (itemWidth + ColumnGap);

            InternalChildren[index].Arrange(new Rect(x, y, itemWidth, rowHeights[row]));

            if (column == columnCount - 1)
            {
                y += rowHeights[row] + RowGap;
            }
        }

        return finalSize;
    }

    private int GetColumnCount(double availableWidth)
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

        return Math.Min(bestFit, Math.Max(1, InternalChildren.Count));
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
        for (var index = 0; index < InternalChildren.Count; index++)
        {
            var child = InternalChildren[index];
            child.Measure(new Size(itemWidth, double.PositiveInfinity));

            var row = index / columnCount;
            if (row == rowHeights.Count)
            {
                rowHeights.Add(0);
            }

            rowHeights[row] = Math.Max(rowHeights[row], child.DesiredSize.Height);
        }

        return rowHeights;
    }
}
