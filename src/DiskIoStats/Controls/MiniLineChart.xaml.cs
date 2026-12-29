using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Documents;
using System.Windows.Threading;
using DiskIoStats.Localization;

namespace DiskIoStats.Controls;

/// <summary>
/// 自绘简易折线图。零第三方依赖,基于 Canvas + Path(贝塞尔平滑曲线)。
/// 支持双折线:写入(橙)与读取(青),共享同一归一化基准使读写可比较。
/// 固定显示最近 MaxPoints 个点。
///
/// 可选增强:
/// - ShowAxes:绘制 Y 轴刻度标签 + 水平网格虚线 + X 轴时间标签。
/// - IsInteractive:开启鼠标悬停命中测试,显示十字线(竖+横)与 tooltip(时间+各序列读/写速度)。
///   依赖序列 Timestamps 提供每点时间;未提供时仅显示速度值。
/// - UseNonLinearScale:真·对数(log)刻度变换(默认 false = 线性自适应)。
///   当存在极端峰值时,线性归一化会让常规波动被压平;对数变换压缩高值、放大低值,
///   使常规流量变化可见,同时峰值仍位于图表顶部。
///
/// 多序列:Series 非空时启用多应用叠加(每应用一主色,实线=读、虚线=写)。
/// 为空时回退到经典单序列(ReadValues/WriteValues,读=青、写=橙)。
/// </summary>
public partial class MiniLineChart : UserControl
{
    /// <summary>
    /// [Obsolete] 旧单序列速度 DP。已迁移到 ReadValues/WriteValues 双序列。
    /// 保留仅为公共 API 兼容。
    /// </summary>
    [Obsolete("Use ReadValues/WriteValues instead. This property is kept for public API compatibility only.")]
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IEnumerable<double>), typeof(MiniLineChart),
        new PropertyMetadata(null, OnValuesChanged));

    public static readonly DependencyProperty ReadValuesProperty = DependencyProperty.Register(
        nameof(ReadValues), typeof(IEnumerable<double>), typeof(MiniLineChart),
        new PropertyMetadata(null, OnReadValuesChanged));

    public static readonly DependencyProperty WriteValuesProperty = DependencyProperty.Register(
        nameof(WriteValues), typeof(IEnumerable<double>), typeof(MiniLineChart),
        new PropertyMetadata(null, OnWriteValuesChanged));

    public static readonly DependencyProperty MaxPointsProperty = DependencyProperty.Register(
        nameof(MaxPoints), typeof(int), typeof(MiniLineChart),
        new PropertyMetadata(60, OnMaxPointsChanged));

    /// <summary>当前归一化最大值(只读输出),供 Y 轴标签绑定。</summary>
    public static readonly DependencyProperty MaxValueProperty = DependencyProperty.Register(
        nameof(MaxValue), typeof(double), typeof(MiniLineChart),
        new PropertyMetadata(0.0));

    /// <summary>多序列集合(每元素一个应用)。非空时启用多应用叠加;为空回退经典单序列。</summary>
    public static readonly DependencyProperty SeriesProperty = DependencyProperty.Register(
        nameof(Series), typeof(IEnumerable<MiniSeries>), typeof(MiniLineChart),
        new PropertyMetadata(null, OnSeriesChanged));

    /// <summary>每点对应的时间戳序列(经典单序列模式用;与 ReadValues/WriteValues 等长)。</summary>
    public static readonly DependencyProperty TimestampsProperty = DependencyProperty.Register(
        nameof(Timestamps), typeof(IEnumerable<DateTime>), typeof(MiniLineChart),
        new PropertyMetadata(null, OnTimestampsChanged));

    /// <summary>是否绘制 Y 轴刻度标签与网格虚线(历史页启用,概览页关闭)。</summary>
    public static readonly DependencyProperty ShowAxesProperty = DependencyProperty.Register(
        nameof(ShowAxes), typeof(bool), typeof(MiniLineChart),
        new PropertyMetadata(false, OnAxisLayoutChanged));

    /// <summary>正值为以最新样本结束的固定窗口，配合紧凑刻度展示。</summary>
    public static readonly DependencyProperty CompactTimeWindowProperty = DependencyProperty.Register(
        nameof(CompactTimeWindow), typeof(TimeSpan), typeof(MiniLineChart),
        new PropertyMetadata(TimeSpan.Zero, OnAxisLayoutChanged));

    /// <summary>Y 轴与悬停提示的数值单位。默认速度图使用 B/s；SMART 趋势使用 B/h。</summary>
    public static readonly DependencyProperty ValueUnitProperty = DependencyProperty.Register(
        nameof(ValueUnit), typeof(string), typeof(MiniLineChart),
        new PropertyMetadata("B/s", OnValueUnitChanged));

    /// <summary>是否启用鼠标悬停 tooltip(历史页启用,概览页关闭)。</summary>
    public static readonly DependencyProperty IsInteractiveProperty = DependencyProperty.Register(
        nameof(IsInteractive), typeof(bool), typeof(MiniLineChart),
        new PropertyMetadata(false, OnInteractiveChanged));

    /// <summary>是否启用对数(log)刻度变换。默认 false=线性自适应。</summary>
    public static readonly DependencyProperty UseNonLinearScaleProperty = DependencyProperty.Register(
        nameof(UseNonLinearScale), typeof(bool), typeof(MiniLineChart),
        new PropertyMetadata(false, OnUseNonLinearScaleChanged));

    private INotifyCollectionChanged? _subscribedTotal;
    private INotifyCollectionChanged? _subscribedRead;
    private INotifyCollectionChanged? _subscribedWrite;
    private INotifyCollectionChanged? _subscribedTimestamps;
    private INotifyCollectionChanged? _subscribedSeries;
    private bool _redrawPending;
    private bool _themeSubscribed;

    // 渲染序列缓存(经典模式 1 个,多序列模式 N 个)
    private List<SeriesRender> _renderSeries = new();
    private List<DateTime> _lastTimes = new();
    // Y 轴最大值，用于归一化与刻度。
    private double _axisMax = 1;
    // X 轴时间范围:序列带完整时间戳时按真实时间定位,否则回退到索引等距
    private bool _useTimeAxis;
    private DateTime _timeAxisStart;
    private DateTime _timeAxisEnd;
    // 当前 tooltip 已渲染的降采样索引,-1 表示未渲染(需重建)。
    // MouseMove 在同一索引上高频触发时直接复用,避免每帧重建 InlineUIContainer/Ellipse 导致内存堆积。
    // 数据重绘(Redraw)与鼠标离开(HideHover)时失效化,确保后续移动拿到最新内容。
    private int _lastHoverIdx = -1;

    private sealed class SeriesRender
    {
        public List<Point> ReadPts = new();
        public List<Point> WritePts = new();
        public List<double> ReadVals = new();
        public List<double> WriteVals = new();
        public Brush? Color;
        public string? Label;
        public bool Multi; // 多序列模式(单色,写虚线)
        public LineStyle Style = LineStyle.Auto; // 显式来源线型(SMART 页:Solid=SMART / Dashed=OS)
        public bool FromSeries; // 来自 Series 绑定(单序列时仍用序列自身 ColorKey,且不加填充)
        // 每个序列在降采样 indices 上对应的时间戳(与渲染点一一对应),供多序列 tooltip 显示各自时间。
        public List<DateTime> Times = new();
    }

    public MiniLineChart()
    {
        InitializeComponent();
        ChartCanvas.SizeChanged += (_, _) => Redraw();
        ChartCanvas.MouseMove += OnChartMouseMove;
        ChartCanvas.MouseLeave += OnChartMouseLeave;
        // L-03:Loaded/Unloaded 统一管理集合事件订阅,
        // 避免控件离开视觉树后仍被外部集合事件强引用导致无法回收或无意义重绘。
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>
    /// 控件进入视觉树时按当前 DP 值订阅集合(L-03)。
    /// 若 DP 值在 Unloaded 期间未变,HandleCollectionChanged 不会重复触发,
    /// 但显式调用确保从 Detached 状态恢复时订阅一致。
    /// </summary>
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_themeSubscribed)
        {
            App.ThemeChanged += OnThemeChanged;
            _themeSubscribed = true;
        }

        // 仅当当前未订阅时才订阅(避免重复订阅)
        // Read the legacy dependency property through GetValue so the compatibility
        // property can remain obsolete without making every Release build noisy.
#pragma warning disable CS0618 // intentional internal use of the public compatibility DP
        if (_subscribedTotal is null
            && GetValue(ValuesProperty) is INotifyCollectionChanged nccValues)
        {
            _subscribedTotal = nccValues;
            nccValues.CollectionChanged += OnCollectionChanged;
        }
#pragma warning restore CS0618
        if (_subscribedRead is null && ReadValues is INotifyCollectionChanged nccRead)
        {
            _subscribedRead = nccRead;
            nccRead.CollectionChanged += OnCollectionChanged;
        }
        if (_subscribedWrite is null && WriteValues is INotifyCollectionChanged nccWrite)
        {
            _subscribedWrite = nccWrite;
            nccWrite.CollectionChanged += OnCollectionChanged;
        }
        if (_subscribedTimestamps is null && Timestamps is INotifyCollectionChanged nccTs)
        {
            _subscribedTimestamps = nccTs;
            nccTs.CollectionChanged += OnCollectionChanged;
        }
        if (_subscribedSeries is null && Series is INotifyCollectionChanged nccSeries)
        {
            _subscribedSeries = nccSeries;
            nccSeries.CollectionChanged += OnCollectionChanged;
        }
        Redraw();
    }

    /// <summary>
    /// 控件离开视觉树时解绑所有集合事件订阅(L-03),
    /// 使旧控件可被 GC 回收,且不再接收集合变更触发无意义重绘。
    /// </summary>
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_themeSubscribed)
        {
            App.ThemeChanged -= OnThemeChanged;
            _themeSubscribed = false;
        }
        UnsubscribeAll();
    }

    /// <summary>解绑全部 4 个集合订阅(L-03)。</summary>
    private void UnsubscribeAll()
    {
        Unsubscribe(ref _subscribedTotal);
        Unsubscribe(ref _subscribedRead);
        Unsubscribe(ref _subscribedWrite);
        Unsubscribe(ref _subscribedTimestamps);
        Unsubscribe(ref _subscribedSeries);
    }

    private void Unsubscribe(ref INotifyCollectionChanged? subscribed)
    {
        if (subscribed is not null)
        {
            subscribed.CollectionChanged -= OnCollectionChanged;
            subscribed = null;
        }
    }

    private static void OnValuesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MiniLineChart chart) chart.HandleCollectionChanged(e.OldValue, e.NewValue, ref chart._subscribedTotal);
    }

    private static void OnReadValuesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MiniLineChart chart) chart.HandleCollectionChanged(e.OldValue, e.NewValue, ref chart._subscribedRead);
    }

    private static void OnWriteValuesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MiniLineChart chart) chart.HandleCollectionChanged(e.OldValue, e.NewValue, ref chart._subscribedWrite);
    }

    private static void OnTimestampsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MiniLineChart chart) chart.HandleCollectionChanged(e.OldValue, e.NewValue, ref chart._subscribedTimestamps);
    }

    private static void OnSeriesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MiniLineChart chart)
        {
            chart.HandleCollectionChanged(e.OldValue, e.NewValue, ref chart._subscribedSeries);
        }
    }

    private static void OnMaxPointsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MiniLineChart chart) chart.Redraw();
    }

    private bool UsesCompactTimeWindow => CompactTimeWindow > TimeSpan.Zero;

    private static void OnAxisLayoutChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MiniLineChart chart && chart.YAxisPanel is not null)
        {
            var compact = chart.UsesCompactTimeWindow;
            chart.YAxisPanel.Visibility = chart.ShowAxes && !compact ? Visibility.Visible : Visibility.Collapsed;
            chart.CompactPeakLabel.Visibility = chart.ShowAxes && compact ? Visibility.Visible : Visibility.Collapsed;
            chart.XAxisPanel.Margin = new Thickness(compact ? 0 : 76, 2, 0, 0);
            chart.Redraw();
        }
    }

    private static void OnValueUnitChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MiniLineChart chart) chart.Redraw();
    }

    private static void OnInteractiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MiniLineChart chart)
        {
            chart.ChartCanvas.IsHitTestVisible = chart.IsInteractive;
            if (!chart.IsInteractive) chart.HideHover();
        }
    }

    private static void OnUseNonLinearScaleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MiniLineChart chart) chart.Redraw();
    }

    private void HandleCollectionChanged(object? oldVal, object? newVal, ref INotifyCollectionChanged? subscribed)
    {
        if (subscribed is not null)
        {
            subscribed.CollectionChanged -= OnCollectionChanged;
            subscribed = null;
        }

        // WP7: 仅在 Loaded 状态订阅集合变更,避免未加载控件接收无意义事件触发重绘
        if (newVal is INotifyCollectionChanged ncc && IsLoaded)
        {
            subscribed = ncc;
            ncc.CollectionChanged += OnCollectionChanged;
        }

        Redraw();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleRedraw();

    private void OnThemeChanged(object? sender, EventArgs e) => ScheduleRedraw();

    private void ScheduleRedraw()
    {
        if (_redrawPending) return;
        _redrawPending = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _redrawPending = false;
            Redraw();
        }), DispatcherPriority.Background);
    }

    private void Redraw()
    {
        if (ChartCanvas is null) return;

        double w = ChartCanvas.ActualWidth;
        double h = ChartCanvas.ActualHeight;
        if (w <= 0 || h <= 0) return;

        SeriesLayer.Children.Clear();
        _renderSeries.Clear();
        // 渲染数据已重建,tooltip 若仍显示将指向过期内容,失效化强制下次移动重建。
        _lastHoverIdx = -1;

        var seriesList = ResolveSeries();
        bool multi = seriesList.Count > 1;

        // 计算全局最大值(所有序列 read/write 的最大值;过滤 NaN/±Infinity 等非有限值)
        double maxVal = 0;
        foreach (var s in seriesList)
        {
            foreach (var v in s.Read) if (double.IsFinite(v) && v > maxVal) maxVal = v;
            foreach (var v in s.Write) if (double.IsFinite(v) && v > maxVal) maxVal = v;
        }
        var axisMax = maxVal > 0 ? maxVal : 1;
        MaxValue = axisMax;
        _axisMax = UsesCompactTimeWindow ? axisMax : axisMax * 1.15;

        // 所有序列都提供完整时间戳时才启用时间轴:
        // 缺口按真实时间留白,不再把 12:01→13:00 的 59 分钟缺测压成一个索引间隔。
        var allTimes = seriesList
            .SelectMany(s => s.Timestamps)
            .Where(t => t != default)
            .ToList();
        _useTimeAxis = allTimes.Count > 0
            && (UsesCompactTimeWindow || allTimes.Max() > allTimes.Min())
            && seriesList.All(s => s.Timestamps.Count == 0
                || s.Timestamps.Count >= Math.Max(s.Read.Count, s.Write.Count));
        if (_useTimeAxis)
        {
            _timeAxisEnd = allTimes.Max();
            _timeAxisStart = UsesCompactTimeWindow
                ? _timeAxisEnd.AddTicks(-Math.Min(CompactTimeWindow.Ticks, _timeAxisEnd.Ticks))
                : allTimes.Min();
        }
        else
        {
            _timeAxisStart = default;
            _timeAxisEnd = default;
        }

        // 共享降采样索引:以各序列 max(read,write) 的并集代表序列做 LTTB,保证多序列对齐
        // NaN 缺口在 LTTB 中按 0 参与选点(仅影响选点,不影响实际绘制值与断线)。
        var combined = new List<double>(seriesList.Sum(s => s.Read.Count + s.Write.Count) + 1);
        int count = seriesList.Count == 0 ? 0
            : seriesList.Max(s => Math.Max(s.Read.Count, s.Write.Count));
        for (int i = 0; i < count; i++)
        {
            double m = 0;
            foreach (var s in seriesList)
            {
                double r = i < s.Read.Count ? s.Read[i] : 0;
                double wv = i < s.Write.Count ? s.Write[i] : 0;
                // 非有限值(NaN/±Infinity)按 0 参与选点,避免污染 LTTB 面积计算。
                if (!double.IsFinite(r)) r = 0;
                if (!double.IsFinite(wv)) wv = 0;
                m = Math.Max(m, Math.Max(r, wv));
            }
            combined.Add(m);
        }
        var indices = LTTBDownsample(combined, MaxPoints);
        // LTTB 可能把整段 NaN 缺口压缩掉,导致两侧有效点相邻后跨缺口连线。
        // 每个缺口的起点强制保留一个 NaN 点,确保断线在降采样后仍然存在。
        indices = PreserveGapBreakpoints(indices, seriesList);

        // 时间戳:优先取首个带时间戳的序列(对齐)
        var ts = seriesList.FirstOrDefault(s => s.Timestamps.Count > 0)?.Timestamps;
        _lastTimes = AlignTimestamps(indices, ts);

        // 逐序列绘制
        foreach (var s in seriesList)
        {
            var render = new SeriesRender
            {
                Color = s.Color,
                Label = s.Label,
                Multi = multi,
                Style = s.Style,
                FromSeries = s.FromSeries,
                Times = AlignTimestamps(indices, s.Timestamps)
            };
            DrawSeries(s.Read, s.Write, indices, w, h, render);
            _renderSeries.Add(render);
        }

        DrawAxes(w, h, maxVal);
        DrawXAxis(w);

        // 数据重绘后鼠标可能静止不动:按当前位置重新命中,或关闭已过期的提示。
        RefreshHoverAfterRedraw();
    }

    private void RefreshHoverAfterRedraw()
    {
        double? pointerX = null;
        if (IsInteractive && ChartCanvas.IsMouseOver)
        {
            var pos = Mouse.GetPosition(ChartCanvas);
            if (pos.X >= 0 && pos.X <= ChartCanvas.ActualWidth
                && pos.Y >= 0 && pos.Y <= ChartCanvas.ActualHeight)
            {
                pointerX = pos.X;
            }
        }
        RefreshHoverForPointer(pointerX);
    }

    /// <summary>按给定指针 X 刷新悬停提示;null 表示指针不在图内,直接关闭。</summary>
    internal void RefreshHoverForPointer(double? pointerX)
    {
        if (!IsInteractive || pointerX is not { } x)
        {
            HideHover();
            return;
        }
        var idx = FindNearestRenderedIndex(x);
        if (idx < 0)
        {
            HideHover();
            return;
        }
        ShowHover(idx, ChartCanvas.ActualWidth);
    }

    /// <summary>解析要绘制的序列列表:多序列优先,否则经典单序列。</summary>
    private List<ResolvedSeries> ResolveSeries()
    {
        var result = new List<ResolvedSeries>();
        var series = ToList(Series);
        if (series.Count > 0)
        {
            foreach (var s in series)
            {
                result.Add(new ResolvedSeries
                {
                    Read = ToList(s.ReadValues),
                    Write = ToList(s.WriteValues),
                    Timestamps = ToList(s.Timestamps),
                    Color = ThemeBrush(s.ColorKey, Brushes.Gray),
                    Label = s.Label,
                    Style = s.LineStyle,
                    FromSeries = true
                });
            }
        }
        else
        {
            var read = ToList(ReadValues);
            var write = ToList(WriteValues);
            if (read.Count > 0 || write.Count > 0)
            {
                result.Add(new ResolvedSeries
                {
                    Read = read,
                    Write = write,
                    Timestamps = ToList(Timestamps),
                    Color = null,
                    Label = null,
                    Style = LineStyle.Auto,
                    FromSeries = false
                });
            }
        }
        return result;
    }

    private sealed class ResolvedSeries
    {
        public List<double> Read = new();
        public List<double> Write = new();
        public List<DateTime> Timestamps = new();
        public Brush? Color;
        public string? Label;
        public LineStyle Style = LineStyle.Auto;
        public bool FromSeries;
    }

    private static List<MiniSeries> ToList(IEnumerable<MiniSeries>? values)
        => values is null ? new List<MiniSeries>() : values.ToList();

    /// <summary>
    /// LTTB(Largest Triangle Three Buckets)降采样:压缩点数同时保留视觉特征与峰值。
    /// 返回保留点的原始索引列表(长度 ≤ maxPoints)。数据量不足时返回全部索引。
    /// </summary>
    private static List<int> LTTBDownsample(List<double> values, int maxPoints)
    {
        int total = values.Count;
        if (total <= maxPoints || maxPoints < 3)
        {
            var all = new List<int>(total);
            for (int i = 0; i < total; i++) all.Add(i);
            return all;
        }

        var indices = new List<int>(maxPoints);
        indices.Add(0);

        double bucketSize = (double)(total - 2) / (maxPoints - 2);
        int prevSelected = 0;

        for (int i = 0; i < maxPoints - 2; i++)
        {
            int bucketStart = (int)Math.Floor(i * bucketSize) + 1;
            int bucketEnd = (int)Math.Floor((i + 1) * bucketSize) + 1;
            bucketEnd = Math.Min(bucketEnd, total - 1);
            if (bucketEnd <= bucketStart) bucketEnd = bucketStart + 1;

            int nextStart = (int)Math.Floor((i + 1) * bucketSize) + 1;
            int nextEnd = (int)Math.Floor((i + 2) * bucketSize) + 1;
            nextEnd = Math.Min(nextEnd, total - 1);
            if (nextStart > nextEnd) nextStart = nextEnd;

            double avgX = 0, avgY = 0;
            int nextCount = nextEnd - nextStart + 1;
            if (nextCount <= 0) nextCount = 1;
            for (int j = nextStart; j <= nextEnd; j++)
            {
                avgX += j;
                avgY += values[j];
            }
            avgX /= nextCount;
            avgY /= nextCount;

            double maxArea = -1;
            int maxIdx = bucketStart;
            for (int j = bucketStart; j < bucketEnd; j++)
            {
                double area = Math.Abs(
                    prevSelected * (values[j] - avgY) +
                    j * (avgY - values[prevSelected]) +
                    avgX * (values[prevSelected] - values[j])
                ) * 0.5;
                if (area > maxArea)
                {
                    maxArea = area;
                    maxIdx = j;
                }
            }

            indices.Add(maxIdx);
            prevSelected = maxIdx;
        }

        indices.Add(total - 1);
        return indices;
    }

    /// <summary>
    /// 保留每个 NaN 缺口起点的索引,避免 LTTB 把整段缺测压缩掉后两条有效线段跨缺口相连。
    /// 只补缺口起点一个点即可触发断线;时间轴负责把缺口按真实时长留白。
    /// </summary>
    private static List<int> PreserveGapBreakpoints(List<int> indices, List<ResolvedSeries> seriesList)
    {
        if (indices.Count == 0) return indices;

        var kept = new SortedSet<int>(indices);
        foreach (var s in seriesList)
        {
            int len = Math.Max(s.Read.Count, s.Write.Count);
            bool inGap = false;
            for (int i = 0; i < len; i++)
            {
                bool readGap = i < s.Read.Count ? !double.IsFinite(s.Read[i]) : s.Read.Count > 0;
                bool writeGap = i < s.Write.Count ? !double.IsFinite(s.Write[i]) : s.Write.Count > 0;
                bool gap = readGap || writeGap;
                if (gap && !inGap)
                {
                    kept.Add(i);
                    inGap = true;
                }
                else if (!gap)
                {
                    inGap = false;
                }
            }
        }
        return kept.ToList();
    }

    private static List<DateTime> AlignTimestamps(List<int> indices, List<DateTime>? ts)
    {
        var result = new List<DateTime>(indices.Count);
        foreach (int idx in indices)
        {
            if (ts is not null && idx >= 0 && idx < ts.Count)
                result.Add(ts[idx]);
            else
                result.Add(default);
        }
        return result;
    }

    private void DrawAxes(double w, double h, double peak)
    {
        if (!ShowAxes)
        {
            GridLines.Data = null;
            return;
        }

        var compact = UsesCompactTimeWindow;
        var tickCount = compact ? 2 : 5;
        YAxisPanel.Children.Clear();
        if (compact)
        {
            CompactPeakLabel.Text = peak > 0 ? FormatSpeed(peak, ValueUnit) : string.Empty;
        }
        else
        {
            for (int i = 0; i < tickCount; i++)
            {
                double normalized = (double)(tickCount - 1 - i) / (tickCount - 1); // 1(顶) ~ 0(底)
                double value = InverseTransform(normalized);
                double y = h - normalized * (h - 1);

                var tb = CreateAxisLabel(i == tickCount - 1 ? "0" : FormatSpeed(value, ValueUnit));
                YAxisPanel.Children.Add(tb);
                const double panelWidth = 72;
                tb.Measure(new Size(panelWidth, 20));
                Canvas.SetLeft(tb, Math.Max(0, panelWidth - tb.DesiredSize.Width));
                double top = y - tb.DesiredSize.Height / 2;
                top = Math.Max(0, Math.Min(top, h - tb.DesiredSize.Height));
                Canvas.SetTop(tb, top);
            }
        }

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            for (int i = 0; i < tickCount; i++)
            {
                double normalized = (double)(tickCount - 1 - i) / (tickCount - 1);
                double y = h - normalized * (h - 1);
                ctx.BeginFigure(new Point(0, y), false, false);
                ctx.LineTo(new Point(w, y), true, false);
            }
        }
        geo.Freeze();
        GridLines.Data = geo;
        GridLines.Opacity = 0.5;
    }

    /// <summary>X 轴时间标签:由 _lastTimes 推导,稀疏(最多 6 个)显示避免拥挤。</summary>
    private void DrawXAxis(double w)
    {
        XAxisPanel.Children.Clear();
        int n = _lastTimes.Count;
        if (!ShowAxes || n == 0) return;

        if (UsesCompactTimeWindow && _useTimeAxis)
        {
            var zero = CreateAxisLabel("0");
            var end = CreateAxisLabel(ToDisplayTime(_timeAxisEnd).ToString("HH:mm:ss", CultureInfo.CurrentCulture));
            end.Measure(new Size(w, 16));
            Canvas.SetLeft(zero, 0);
            Canvas.SetTop(zero, 1);
            Canvas.SetLeft(end, Math.Max(0, w - end.DesiredSize.Width));
            Canvas.SetTop(end, 1);
            XAxisPanel.Children.Add(zero);
            XAxisPanel.Children.Add(end);
            return;
        }

        var validTimes = _lastTimes.Where(t => t != default).ToList();
        if (validTimes.Count == 0) return;

        var span = validTimes[^1] - validTimes[0];
        string Fmt(DateTime t)
        {
            // 历史物理序列以 UTC 贯穿对齐;仅在显示标签时转本地,回拨小时也不会丢点。
            var display = ToDisplayTime(t);
            // 分钟级窗口(如进程详情最近 60 秒)必须显示秒,否则首尾标签会完全相同。
            if (span.TotalSeconds < 120)
            {
                return display.ToString("HH:mm:ss", CultureInfo.CurrentCulture);
            }
            return span.TotalDays >= 1
                ? display.ToString("MM-dd", CultureInfo.CurrentCulture)
                : display.ToString("HH:mm", CultureInfo.CurrentCulture);
        }

        int labelCount = Math.Min(6, n);
        var candidates = new List<(DateTime Time, double X)>(labelCount);
        for (int k = 0; k < labelCount; k++)
        {
            int idx = labelCount == 1 ? 0 : (int)Math.Round(k * (n - 1) / (double)(labelCount - 1));
            if (idx < 0 || idx >= n) continue;
            var t = _lastTimes[idx];
            if (t == default) continue;

            // 时间轴启用时按真实时间定位,否则沿用索引等距公式。
            double x = TryMapTimeToX(_lastTimes, idx, w, out var timeX)
                ? timeX
                : Math.Round((n == 1 ? 0 : idx * w / (n - 1)));
            candidates.Add((t, x));
        }

        double lastRight = double.NegativeInfinity;
        for (int k = 0; k < candidates.Count; k++)
        {
            var (t, x) = candidates[k];
            var tb = CreateAxisLabel(Fmt(t));
            tb.Measure(new Size(80, 16));
            double left = x - tb.DesiredSize.Width / 2;
            left = Math.Max(0, Math.Min(left, w - tb.DesiredSize.Width));

            // 缺口导致两个时间点挤在边缘时,跳过会重叠的中段标签;首尾标签始终保留。
            bool isFirst = k == 0;
            bool isLast = k == candidates.Count - 1;
            bool overlapsPrevious = left < lastRight + 4;
            bool overlapsNext = !isLast && left + tb.DesiredSize.Width + 4 > candidates[k + 1].X - 20;
            if (!isFirst && !isLast && (overlapsPrevious || overlapsNext)) continue;

            Canvas.SetLeft(tb, left);
            Canvas.SetTop(tb, 1);
            XAxisPanel.Children.Add(tb);
            lastRight = left + tb.DesiredSize.Width;
        }
    }

    private TextBlock CreateAxisLabel(string text) => new()
    {
        FontSize = 9,
        Foreground = ThemeBrush("HintForegroundBrush", Brushes.Gray),
        Text = text
    };

    private static DateTime ToDisplayTime(DateTime t) =>
        t.Kind == DateTimeKind.Utc ? t.ToLocalTime() : t;

    private static List<double> ToList(IEnumerable<double>? values)
    {
        if (values is null) return new List<double>();
        if (values is IList<double> list) return new List<double>(list);
        return values.ToList();
    }

    private static List<DateTime> ToList(IEnumerable<DateTime>? values)
    {
        if (values is null) return new List<DateTime>();
        return values.ToList();
    }

    /// <summary>
    /// 绘制单序列的读/写折线(贝塞尔平滑)+ 可选填充,并缓存像素坐标与原始值供悬停。
    /// 经典模式:读=青实线+填充,写=橙实线+填充。
    /// 多序列模式:读=主色实线,写=主色虚线,无填充(避免叠加混乱)。
    /// 显式 LineStyle(Solid/Dashed)时,该序列读/写线都按此线型(SMART 佐证页按来源区分)。
    /// 序列值含 NaN 或索引越界时断线(缺口两侧不连线、不落到 0)。
    /// </summary>
    private void DrawSeries(List<double> readList, List<double> writeList, List<int> indices,
        double w, double h, SeriesRender render)
    {
        bool multi = render.Multi;

        // 经典模式配色:读=青,写=橙;Series 绑定(含单序列)时用序列自身 ColorKey
        var readBrush = render.Color ?? ThemeBrush("ReadMetricBrush", Brushes.Teal);
        var writeBrush = render.Color ?? ThemeBrush("WriteMetricBrush", Brushes.Orange);

        // 线型:显式设置(Solid/Dashed)覆盖整个序列;Auto 保持既有语义(多序列读实线/写虚线,经典均实线)
        var readStyle = ResolveLineStyle(render.Style, defaultSolid: true);
        var writeStyle = ResolveLineStyle(render.Style, defaultSolid: !multi);

        // 读取线
        DrawLine(readList, indices, render.Times, w, h, readBrush, readStyle, render.ReadPts, render.ReadVals);
        // 写入线
        DrawLine(writeList, indices, render.Times, w, h, writeBrush, writeStyle, render.WritePts, render.WriteVals);

        // 经典模式添加填充区域(Series 绑定不填充,缺口处填充会跨空洞连线)
        if (!multi && !render.FromSeries)
        {
            if (render.WritePts.Count > 0)
                AddFill(render.WritePts, render.WriteVals, h, WithOpacity(writeBrush, 0.1));
            if (render.ReadPts.Count > 0)
                AddFill(render.ReadPts, render.ReadVals, h, WithOpacity(readBrush, 0.1));
        }
    }

    /// <summary>
    /// 解析来源线型:显式 Solid/Dashed 原样返回;Auto 回退到默认语义。
    /// </summary>
    internal static LineStyle ResolveLineStyle(LineStyle style, bool defaultSolid)
        => style != LineStyle.Auto ? style : (defaultSolid ? LineStyle.Solid : LineStyle.Dashed);

    /// <summary>
    /// 计算折线分段起始点下标(Task 4 缺口断线):
    /// 连续有效点(值非 NaN 且在数据范围内)构成一段,缺口处断线。
    /// 返回段首点在下标序列 indices 中的序号;全部无效时返回空。
    /// </summary>
    internal static List<int> ComputeSegmentStarts(IReadOnlyList<double> list, IReadOnlyList<int> indices)
    {
        var starts = new List<int>();
        bool open = false;
        for (int i = 0; i < indices.Count; i++)
        {
            int idx = indices[i];
            bool valid = idx >= 0 && idx < list.Count && double.IsFinite(list[idx]);
            if (valid && !open)
            {
                starts.Add(i);
                open = true;
            }
            else if (!valid)
            {
                open = false;
            }
        }
        return starts;
    }

    /// <summary>
    /// 计算有效点压缩列表中的分段起点。DrawLine 会从 pts 中移除缺口点,
    /// 因此不能直接使用原始 indices 序号作为 pts 下标。
    /// </summary>
    private static List<int> ComputeCompactSegmentStarts(IReadOnlyList<double> list, IReadOnlyList<int> indices)
    {
        var starts = new List<int>();
        bool open = false;
        int pointIndex = 0;
        for (int i = 0; i < indices.Count; i++)
        {
            int idx = indices[i];
            bool valid = idx >= 0 && idx < list.Count && double.IsFinite(list[idx]);
            if (valid)
            {
                if (!open) starts.Add(pointIndex);
                open = true;
                pointIndex++;
            }
            else
            {
                open = false;
            }
        }
        return starts;
    }

    /// <summary>
    /// 绘制单条折线:按分段(缺口)分别生成 Path,段内贝塞尔平滑;
    /// 单点段画圆点;虚线由 Style 决定。ptsCache/valsCache 与渲染点一一对应,
    /// 缺口处以 (NaN, NaN)/NaN 占位,悬停时显示 "—" 且不落入 (0,0) 原点。
    /// </summary>
    private void DrawLine(List<double> list, List<int> indices, List<DateTime> times, double w, double h, Brush brush,
        LineStyle style, List<Point> ptsCache, List<double> valsCache)
    {
        ptsCache.Clear();
        valsCache.Clear();
        int n = indices.Count;
        if (n == 0) return;

        // 越界索引视为缺口(NaN),不再连到 0 —— 稀疏序列(如 OS 对照)范围外必须断线
        var pts = new List<Point>(n);
        var segStarts = ComputeCompactSegmentStarts(list, indices);
        for (int i = 0; i < n; i++)
        {
            int idx = indices[i];
            double val = idx >= 0 && idx < list.Count ? list[idx] : double.NaN;
            if (!double.IsFinite(val))
            {
                // H-20:缺口必须存 (NaN, NaN) 而非 (0, 0) —— 0.0 会让悬停判定误以为该点有效,
                // 导致十字线与圆点漂移到画布左上角。
                ptsCache.Add(new Point(double.NaN, double.NaN));
                valsCache.Add(double.NaN);
                continue;
            }
            // 有时间戳时按真实时间定位;缺时间戳时保持原有索引等距布局。
            double x = TryMapTimeToX(times, i, w, out var timeX)
                ? timeX
                : Math.Round(n == 1 ? 0 : i * w / (n - 1));
            double y = TransformY(val, h);
            pts.Add(new Point(x, y));
            ptsCache.Add(new Point(x, y));
            valsCache.Add(val);
        }

        bool dashed = style == LineStyle.Dashed;
        for (int si = 0; si < segStarts.Count; si++)
        {
            int start = segStarts[si];
            int end = si + 1 < segStarts.Count ? segStarts[si + 1] - 1 : pts.Count - 1;
            if (end < start) continue;
            int segLen = end - start + 1;

            var lineGeo = new StreamGeometry();
            using (var ctx = lineGeo.Open())
            {
                if (segLen == 1)
                {
                    // WP7-D2: 单数据点画圆点,避免无线段不可见。
                    // 原半径 r=3 使直径达 6px,超出 3-4px 要求;改为 r=1.5(直径 3px)。
                    var p = pts[start];
                    const double r = 1.5;
                    ctx.BeginFigure(new Point(p.X - r, p.Y), true, true);
                    ctx.ArcTo(new Point(p.X + r, p.Y), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
                    ctx.ArcTo(new Point(p.X - r, p.Y), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
                }
                else
                {
                    ctx.BeginFigure(pts[start], false, false);
                    for (int i = start; i < end; i++)
                    {
                        var p0 = i == start ? pts[start] : pts[i - 1];
                        var p1 = pts[i];
                        var p2 = pts[i + 1];
                        var p3 = i + 2 <= end ? pts[i + 2] : pts[i + 1];
                        var cp1 = p1 + (p2 - p0) * (1.0 / 6.0);
                        var cp2 = p2 - (p3 - p1) * (1.0 / 6.0);
                        ctx.BezierTo(cp1, cp2, p2, true, false);
                    }
                }
            }
            lineGeo.Freeze();
            var line = new Path
            {
                Data = lineGeo,
                Stroke = brush,
                StrokeThickness = 1.5,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            };
            if (dashed)
            {
                line.StrokeDashArray = new DoubleCollection { 4, 3 };
            }
            SeriesLayer.Children.Add(line);
        }
    }

    private void AddFill(List<Point> pts, List<double> vals, double h, Brush fill)
    {
        if (pts.Count == 0) return;

        // 缺口两侧分别闭合填充,不能把 NaN 占位点 (NaN, NaN) 连进来。
        int segmentStart = -1;
        for (int i = 0; i <= pts.Count; i++)
        {
            bool valid = i < pts.Count && i < vals.Count && double.IsFinite(vals[i]);
            if (valid)
            {
                if (segmentStart < 0) segmentStart = i;
            }
            else if (segmentStart >= 0)
            {
                AddFillSegment(pts, segmentStart, i - 1, h, fill);
                segmentStart = -1;
            }
        }
    }

    private void AddFillSegment(List<Point> pts, int start, int end, double h, Brush fill)
    {
        if (end < start) return;
        var fillGeo = new StreamGeometry();
        using (var ctx = fillGeo.Open())
        {
            ctx.BeginFigure(new Point(pts[start].X, h), true, true);
            ctx.LineTo(pts[start], true, false);
            for (int i = start; i < end; i++)
            {
                var p0 = i == start ? pts[start] : pts[i - 1];
                var p1 = pts[i];
                var p2 = pts[i + 1];
                var p3 = i + 2 <= end ? pts[i + 2] : pts[i + 1];
                var cp1 = p1 + (p2 - p0) * (1.0 / 6.0);
                var cp2 = p2 - (p3 - p1) * (1.0 / 6.0);
                ctx.BezierTo(cp1, cp2, p2, true, false);
            }
            ctx.LineTo(new Point(pts[end].X, h), true, false);
        }
        fillGeo.Freeze();
        SeriesLayer.Children.Add(new Path { Data = fillGeo, Fill = fill, StrokeThickness = 0, IsHitTestVisible = false });
    }

    /// <summary>把时间戳映射到画布 X;未启用时间轴/缺时间戳时返回 false,由调用方回退索引布局。</summary>
    private bool TryMapTimeToX(List<DateTime> times, int position, double w, out double x)
    {
        x = 0;
        if (!_useTimeAxis || position < 0 || position >= times.Count) return false;
        var time = times[position];
        if (time == default) return false;

        var spanSeconds = (_timeAxisEnd - _timeAxisStart).TotalSeconds;
        if (spanSeconds <= 0) return false;

        var fraction = (time - _timeAxisStart).TotalSeconds / spanSeconds;
        // 窗外样本保留原坐标，绘图区裁切连线，悬停仍可读取原始样本时间。
        x = Math.Round((UsesCompactTimeWindow ? fraction : Math.Clamp(fraction, 0.0, 1.0)) * w);
        return true;
    }

    // ============== 坐标轴变换 ==============

    /// <summary>值 → 归一化 → 像素 Y。对数模式下用 log 变换。</summary>
    private double TransformY(double val, double h)
    {
        double normalized = UseNonLinearScale
            ? SafeLog(val) / SafeLog(_axisMax)
            : val / _axisMax;
        if (normalized < 0) normalized = 0;
        if (normalized > 1.05) normalized = 1.05;
        return h - normalized * (h - 1);
    }

    /// <summary>归一化 → 值(反变换,用于刻度标签真实值)。</summary>
    private double InverseTransform(double normalized)
    {
        return UseNonLinearScale
            ? Math.Exp(normalized * SafeLog(_axisMax)) - 1
            : normalized * _axisMax;
    }

    private static double SafeLog(double v) => Math.Log(Math.Max(v, 0) + 1);

    private static Brush ThemeBrush(string? key, Brush fallback)
    {
        try
        {
            if (Application.Current?.TryFindResource(key) is Brush b) return b;
        }
        catch { /* 资源缺失时回退 */ }
        return fallback;
    }

    private static Brush WithOpacity(Brush brush, double opacity)
    {
        if (brush is SolidColorBrush sb)
        {
            return new SolidColorBrush(sb.Color) { Opacity = opacity };
        }
        return brush;
    }

    private static Color? BrushColor(Brush brush)
        => brush is SolidColorBrush sb ? sb.Color : null;

    // ============== 悬停 tooltip ==============

    private void OnChartMouseMove(object sender, MouseEventArgs e)
    {
        if (!IsInteractive) return;
        var pos = e.GetPosition(ChartCanvas);
        double w = ChartCanvas.ActualWidth;
        if (w <= 0) return;

        // 时间轴下每个点的 X 不再等距,按"离鼠标最近的实际渲染点"命中,
        // 不能再用 pos.X / w * (count - 1) 反推索引。
        int idx = FindNearestRenderedIndex(pos.X);
        if (idx < 0) { HideHover(); return; }

        ShowHover(idx, w);
    }

    /// <summary>返回离鼠标 X 最近的渲染点索引;跳过缺口占位点。</summary>
    private int FindNearestRenderedIndex(double mouseX)
    {
        int bestIdx = -1;
        double bestDistance = double.MaxValue;
        foreach (var r in _renderSeries)
        {
            int count = Math.Max(r.ReadPts.Count, r.WritePts.Count);
            for (int i = 0; i < count; i++)
            {
                bool readValid = IsValidPoint(r.ReadPts, i);
                bool writeValid = IsValidPoint(r.WritePts, i);
                if (readValid)
                {
                    double distance = Math.Abs(r.ReadPts[i].X - mouseX);
                    if (distance < bestDistance) { bestDistance = distance; bestIdx = i; }
                }
                if (writeValid)
                {
                    double distance = Math.Abs(r.WritePts[i].X - mouseX);
                    if (distance < bestDistance) { bestDistance = distance; bestIdx = i; }
                }
            }
        }
        return bestIdx;
    }

    /// <summary>
    /// 渲染点是否为有效点。H-20:缺口占位为 (NaN, NaN),X/Y 任一为 NaN 即视为缺口,
    /// 不得把占位点当作 (0, 0) 有效坐标参与悬停定位。
    /// </summary>
    internal static bool IsValidPoint(IReadOnlyList<Point>? pts, int idx)
        => pts is not null && idx >= 0 && idx < pts.Count
           && !double.IsNaN(pts[idx].X) && !double.IsNaN(pts[idx].Y)
           && double.IsFinite(pts[idx].X) && double.IsFinite(pts[idx].Y);

    /// <summary>
    /// 为降采样索引 idx 取单个序列的悬停锚点:优先读点,读点为缺口时回退写点;
    /// 该序列在此 idx 全为缺口返回 null(不返回 (0,0))。
    /// </summary>
    internal static Point? FindSeriesAnchor(IReadOnlyList<Point>? readPts, IReadOnlyList<Point>? writePts, int idx)
    {
        if (IsValidPoint(readPts, idx)) return readPts![idx];
        if (IsValidPoint(writePts, idx)) return writePts![idx];
        return null;
    }

    private void OnChartMouseLeave(object sender, MouseEventArgs e) => HideHover();

    private void ShowHover(int idx, double w)
    {
        // 同一降采样索引上 tooltip 内容不变,跳过重建。
        // MouseMove 每秒触发数十次,此处短路避免 InlineUIContainer/Ellipse/TextBlock 高频分配堆积内存。
        // _lastHoverIdx 在 Redraw(数据变化)与 HideHover(鼠标离开)时被置为 -1,确保不会显示过期内容。
        if (idx == _lastHoverIdx) return;

        double h = ChartCanvas.ActualHeight;

        // 竖线:优先首个序列读/写点定位(各序列 x 对齐);首序列该点为缺口(NaN)时
        // 继续遍历后续序列找第一个有效点,全部缺口才回退中线,避免漂移到 (0,0)。
        double lineX = w / 2;
        foreach (var r in _renderSeries)
        {
            var anchor = FindSeriesAnchor(r.ReadPts, r.WritePts, idx);
            if (anchor.HasValue)
            {
                lineX = anchor.Value.X;
                break;
            }
        }
        lineX = Math.Clamp(lineX, 0, w);
        HoverLine.X1 = lineX;
        HoverLine.X2 = lineX;
        HoverLine.Y1 = 0;
        HoverLine.Y2 = h;
        HoverLine.Opacity = 0.8;

        // 横线(十字线):取首个序列读/写点 y 均值(缺口占位 (NaN, NaN) 不参与)
        double? hy = null;
        if (_renderSeries.Count > 0)
        {
            var r0 = _renderSeries[0];
            double? ry = IsValidPoint(r0.ReadPts, idx) ? r0.ReadPts[idx].Y : null;
            double? wy = IsValidPoint(r0.WritePts, idx) ? r0.WritePts[idx].Y : null;
            if (ry.HasValue && wy.HasValue) hy = (ry.Value + wy.Value) / 2;
            else if (ry.HasValue) hy = ry.Value;
            else if (wy.HasValue) hy = wy.Value;
        }
        if (hy.HasValue)
        {
            HoverHLine.Y1 = hy.Value;
            HoverHLine.Y2 = hy.Value;
            HoverHLine.X1 = 0;
            HoverHLine.X2 = w;
            HoverHLine.Opacity = 0.5;
        }
        else HoverHLine.Opacity = 0;

        // 首个序列的读/写点高亮(缺口占位点隐藏圆点)
        if (_renderSeries.Count > 0)
        {
            var r0 = _renderSeries[0];
            if (IsValidPoint(r0.ReadPts, idx))
            {
                Canvas.SetLeft(HoverReadDot, r0.ReadPts[idx].X - 3.5);
                Canvas.SetTop(HoverReadDot, r0.ReadPts[idx].Y - 3.5);
                HoverReadDot.Opacity = 1;
            }
            else HoverReadDot.Opacity = 0;

            if (IsValidPoint(r0.WritePts, idx))
            {
                Canvas.SetLeft(HoverWriteDot, r0.WritePts[idx].X - 3.5);
                Canvas.SetTop(HoverWriteDot, r0.WritePts[idx].Y - 3.5);
                HoverWriteDot.Opacity = 1;
            }
            else HoverWriteDot.Opacity = 0;
        }

        // 时间:短跨度(如最近 60 秒)显示秒,避免悬停时间与横轴精度不一致。
        DateTime? firstTime = null;
        DateTime? lastTime = null;
        foreach (var t in _lastTimes)
        {
            if (t == default) continue;
            firstTime ??= t;
            lastTime = t;
        }
        var timeSpan = firstTime.HasValue && lastTime.HasValue ? lastTime.Value - firstTime.Value : TimeSpan.Zero;
        var hoverTimeFormat = timeSpan.TotalSeconds < 120 ? "MM-dd HH:mm:ss" : "MM-dd HH:mm";
        TooltipTimeText.Text = idx < _lastTimes.Count && _lastTimes[idx] != default
            ? ToDisplayTime(_lastTimes[idx]).ToString(hoverTimeFormat, CultureInfo.CurrentCulture) : "";

        // 各序列读/写速度
        TooltipSeries.Children.Clear();
        foreach (var r in _renderSeries)
        {
            var dot = new TextBlock
            {
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            dot.SetResourceReference(TextBlock.ForegroundProperty, "ToolTipForegroundBrush");
            var readText = idx < r.ReadVals.Count ? FormatSpeed(r.ReadVals[idx]) : "—";
            var writeText = idx < r.WriteVals.Count ? FormatSpeed(r.WriteVals[idx]) : "—";
            var color = BrushColor(r.Color ?? Brushes.Gray);
            var brush = color.HasValue ? new SolidColorBrush(color.Value) : new SolidColorBrush(Colors.Gray);
            var label = string.IsNullOrEmpty(r.Label) ? "" : $"{r.Label}  ";
            // 多序列模式:每个序列显示各自在降采样点上的时间戳(而非共用 series[0]),
            // 避免对比应用采样覆盖不一致时 tooltip 时间错位(对应第 5 项核查)。
            var t = idx < r.Times.Count ? r.Times[idx] : default;
            var timeTail = _renderSeries.Count > 1 && t != default
                ? $"  @ {ToDisplayTime(t).ToString(hoverTimeFormat, CultureInfo.CurrentCulture)}" : "";
            dot.Inlines.Add(new InlineUIContainer(new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = brush,
                Margin = new Thickness(0, 0, 5, 0)
            })
            {
                BaselineAlignment = BaselineAlignment.Center
            });
            dot.Inlines.Add(new Run($"{label}{L.Format("Chart.Tooltip.ReadWrite", readText, writeText)}{timeTail}"));
            dot.TextWrapping = TextWrapping.Wrap;
            TooltipSeries.Children.Add(dot);
        }

        // tooltip 定位:按实际测量宽度限位,窄图表内自动换行,避免写入值被右侧裁掉。
        HoverTooltip.MaxWidth = Math.Max(120, w - 8);
        HoverTooltip.Measure(new Size(HoverTooltip.MaxWidth, double.PositiveInfinity));
        var ttW = HoverTooltip.DesiredSize.Width;
        double ttX = lineX + 10;
        if (ttX + ttW > w - 4) ttX = lineX - ttW - 10;
        if (ttX < 4) ttX = 4;
        Canvas.SetLeft(HoverTooltip, ttX);
        Canvas.SetTop(HoverTooltip, 6);
        HoverTooltip.Opacity = 1;
        _lastHoverIdx = idx;
    }

    private void HideHover()
    {
        HoverLine.Opacity = 0;
        HoverHLine.Opacity = 0;
        HoverReadDot.Opacity = 0;
        HoverWriteDot.Opacity = 0;
        HoverTooltip.Opacity = 0;
        // 失效化:鼠标离开后再回到同一索引时强制重建,避免显示已隐藏的过期 tooltip。
        _lastHoverIdx = -1;
    }

    /// <summary>图表数值格式化：速度支持 B/s、B/h，健康指标支持自定义单位；NaN 缺口显示 "—"。</summary>
    private string FormatSpeed(double value)
        => FormatSpeed(value, ValueUnit);

    internal static string FormatSpeed(double value, string? unit = "B/s")
    {
        if (!double.IsFinite(value)) return "—";
        if (value < 0) value = 0;
        var normalizedUnit = string.IsNullOrWhiteSpace(unit) ? "B/s" : unit.Trim();
        if (!string.Equals(normalizedUnit, "B/s", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(normalizedUnit, "B/h", StringComparison.OrdinalIgnoreCase))
        {
            return $"{value:0.00} {normalizedUnit}";
        }

        var suffix = string.Equals(normalizedUnit, "B/h", StringComparison.OrdinalIgnoreCase) ? "B/h" : "B/s";
        const long Kb = 1024L;
        const long Mb = Kb * 1024L;
        const long Gb = Mb * 1024L;
        var suffixTail = suffix[1..];
        if (value >= Gb) return $"{value / Gb:0.00} GB{suffixTail}";
        if (value >= Mb) return $"{value / Mb:0.00} MB{suffixTail}";
        if (value >= Kb) return $"{value / Kb:0.00} KB{suffixTail}";
        return $"{(long)value} {suffix}";
    }

    // ============== 公共属性 ==============

    /// <summary>
    /// [Obsolete] 旧单序列速度属性。已迁移到 ReadValues/WriteValues 双序列。
    /// 保留仅为公共 API 兼容。
    /// </summary>
    [Obsolete("Use ReadValues/WriteValues instead. This property is kept for public API compatibility only.")]
    public IEnumerable<double>? Values
    {
        get => (IEnumerable<double>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public IEnumerable<double>? ReadValues
    {
        get => (IEnumerable<double>?)GetValue(ReadValuesProperty);
        set => SetValue(ReadValuesProperty, value);
    }

    public IEnumerable<double>? WriteValues
    {
        get => (IEnumerable<double>?)GetValue(WriteValuesProperty);
        set => SetValue(WriteValuesProperty, value);
    }

    public int MaxPoints
    {
        get => (int)GetValue(MaxPointsProperty);
        set => SetValue(MaxPointsProperty, value);
    }

    public double MaxValue
    {
        get => (double)GetValue(MaxValueProperty);
        private set => SetValue(MaxValueProperty, value);
    }

    public IEnumerable<MiniSeries>? Series
    {
        get => (IEnumerable<MiniSeries>?)GetValue(SeriesProperty);
        set => SetValue(SeriesProperty, value);
    }

    public IEnumerable<DateTime>? Timestamps
    {
        get => (IEnumerable<DateTime>?)GetValue(TimestampsProperty);
        set => SetValue(TimestampsProperty, value);
    }

    public bool ShowAxes
    {
        get => (bool)GetValue(ShowAxesProperty);
        set => SetValue(ShowAxesProperty, value);
    }

    public TimeSpan CompactTimeWindow
    {
        get => (TimeSpan)GetValue(CompactTimeWindowProperty);
        set => SetValue(CompactTimeWindowProperty, value);
    }

    public string ValueUnit
    {
        get => (string)GetValue(ValueUnitProperty);
        set => SetValue(ValueUnitProperty, value);
    }

    public bool IsInteractive
    {
        get => (bool)GetValue(IsInteractiveProperty);
        set => SetValue(IsInteractiveProperty, value);
    }

    /// <summary>是否启用对数(log)刻度变换。默认 false=线性自适应。</summary>
    public bool UseNonLinearScale
    {
        get => (bool)GetValue(UseNonLinearScaleProperty);
        set => SetValue(UseNonLinearScaleProperty, value);
    }
}
