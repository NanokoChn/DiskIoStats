using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DiskIoStats.Controls;

/// <summary>
/// 统一的描边矢量图标。所有图标使用 24x24 坐标系，由 Viewbox 按目标尺寸缩放，
/// 避免字体字形因系统版本、字体回退和 DPI 缩放产生粗细与基线差异。
/// </summary>
public sealed class VectorIcon : Control
{
    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(
        nameof(Data),
        typeof(Geometry),
        typeof(VectorIcon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IconStrokeThicknessProperty = DependencyProperty.Register(
        nameof(IconStrokeThickness),
        typeof(double),
        typeof(VectorIcon),
        new FrameworkPropertyMetadata(1.75, FrameworkPropertyMetadataOptions.AffectsRender));

    public Geometry? Data
    {
        get => (Geometry?)GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public double IconStrokeThickness
    {
        get => (double)GetValue(IconStrokeThicknessProperty);
        set => SetValue(IconStrokeThicknessProperty, value);
    }
}
