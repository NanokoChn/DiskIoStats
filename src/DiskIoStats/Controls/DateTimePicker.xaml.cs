using System;
using System.Windows;
using System.Windows.Controls;

namespace DiskIoStats.Controls;

/// <summary>
/// 轻量日期+时分选择器。DatePicker 选日期 + 两个 ComboBox 选时/分(5 分钟粒度)。
/// 对外暴露 SelectedDateTime(DependencyProperty),可与 VM 的 DateTime 属性双向绑定。
/// 内部用 _syncing 标志防止外部->内部->外部 的回环更新。
/// 分钟粒度 5 分钟(0/5/10/.../55);非 5 倍数的外部值会保留并显示在分钟 ComboBox 中,
/// 用户真正修改时间(OnTimeChanged)时才对齐到 5 分钟档(WP7 修复:不再静默向下对齐外部值)。
/// </summary>
public partial class DateTimePicker : UserControl
{
    public static readonly DependencyProperty SelectedDateTimeProperty = DependencyProperty.Register(
        nameof(SelectedDateTime), typeof(DateTime), typeof(DateTimePicker),
        // WP7: 默认 default(DateTime) 而非 DateTime.Now。DateTime.Now 在类型加载时求值一次,
        // 所有实例共享同一陈旧时间戳;实例构造时通过 SetCurrentValue 设置真实当前时间。
        new FrameworkPropertyMetadata(default(DateTime), FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnSelectedDateTimeChanged));

    private bool _syncing;

    public DateTime SelectedDateTime
    {
        get => (DateTime)GetValue(SelectedDateTimeProperty);
        set => SetValue(SelectedDateTimeProperty, value);
    }

    public DateTimePicker()
    {
        InitializeComponent();
        // 填充小时 0-23
        for (int h = 0; h < 24; h++)
        {
            HourPart.Items.Add($"{h:00}");
        }
        // 填充分钟 0/5/10/.../55(5 分钟粒度,12 项)
        for (int m = 0; m < 60; m += 5)
        {
            MinutePart.Items.Add($"{m:00}");
        }
        // WP7: 实例级设置当前时间(替代 DP 元数据中的 DateTime.Now)。
        // SetCurrentValue 触发 OnSelectedDateTimeChanged -> SyncFromExternal,正确填充内部控件。
        SetCurrentValue(SelectedDateTimeProperty, DateTime.Now);
    }

    private static void OnSelectedDateTimeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DateTimePicker picker && !picker._syncing)
        {
            picker.SyncFromExternal((DateTime)e.NewValue);
        }
    }

    /// <summary>外部值变化时,拆分到内部 DatePicker 和 ComboBox。</summary>
    private void SyncFromExternal(DateTime value)
    {
        _syncing = true;
        DatePart.SelectedDate = value.Date;
        HourPart.SelectedIndex = value.Hour;
        // WP7 修复:不再静默向下对齐非 5 分钟值(value.Minute / 5 会把 14:57 截断为 14:55)。
        // 若分钟不是 5 的倍数,把该精确值加入 ComboBox(去重)并选中,保留外部精确值。
        // 用户真正修改时间(OnTimeChanged)时才对齐到 5 分钟档。
        if (value.Minute % 5 == 0)
        {
            MinutePart.SelectedIndex = value.Minute / 5;
        }
        else
        {
            var exactLabel = $"{value.Minute:00}";
            // 去重:若已存在同名项(上次已加入)则直接选中,否则加入后再选中
            var existing = MinutePart.Items.IndexOf(exactLabel);
            if (existing < 0)
            {
                // 按数值插入到正确位置,保持分钟列表有序
                int insertAt = MinutePart.Items.Count;
                for (int i = 0; i < MinutePart.Items.Count; i++)
                {
                    if (int.TryParse(MinutePart.Items[i] as string, out var m) && m > value.Minute)
                    {
                        insertAt = i;
                        break;
                    }
                }
                MinutePart.Items.Insert(insertAt, exactLabel);
                existing = insertAt;
            }
            MinutePart.SelectedIndex = existing;
        }
        _syncing = false;
    }

    private void OnDateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        MergeToSelected();
    }

    private void OnTimeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        // 控件初始化时 ComboBox 填充会触发 SelectionChanged,此时 SelectedIndex 可能未就绪
        if (HourPart.SelectedIndex < 0 || MinutePart.SelectedIndex < 0) return;
        // WP7: 用户真正修改时间时,对齐到 5 分钟档(移除之前为保留外部精确值而加入的非标准项)
        NormalizeMinuteItems();
        MergeToSelected();
    }

    /// <summary>
    /// WP7: 用户修改时间后,把分钟 ComboBox 恢复为标准 5 分钟档(0/5/.../55)。
    /// SyncFromExternal 可能因外部非 5 分钟值而加入精确项,用户开始交互时应清理,
    /// 避免 ComboBox 累积非标准项。当前选中值按 5 分钟向下对齐(用户主动改时间的语义)。
    /// </summary>
    private void NormalizeMinuteItems()
    {
        if (MinutePart.Items.Count == 12) return; // 已是标准 12 项,无需处理
        _syncing = true;
        var currentMinute = MinutePart.SelectedIndex >= 0
            ? int.Parse((string)MinutePart.Items[MinutePart.SelectedIndex])
            : 0;
        MinutePart.Items.Clear();
        for (int m = 0; m < 60; m += 5)
        {
            MinutePart.Items.Add($"{m:00}");
        }
        MinutePart.SelectedIndex = Math.Min(currentMinute / 5, 11);
        _syncing = false;
    }

    /// <summary>合并 DatePicker 日期 + ComboBox 时分,写回 SelectedDateTime。</summary>
    private void MergeToSelected()
    {
        var date = DatePart.SelectedDate ?? DateTime.Today;
        var hour = HourPart.SelectedIndex;
        var minute = MinutePart.SelectedIndex >= 0
            ? int.Parse((string)MinutePart.Items[MinutePart.SelectedIndex])
            : 0;
        if (hour < 0) hour = 0;
        _syncing = true;
        SelectedDateTime = date.Date + new TimeSpan(hour, minute, 0);
        _syncing = false;
    }
}
