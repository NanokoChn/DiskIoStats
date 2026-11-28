using System.Windows;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Views;

/// <summary>
/// 应用详情弹窗(需求4/5):进程实例 + 实际读写文件两页签。
/// 1-8 行按内容增长(SizeToContent=Height),超出内部滚动+虚拟化;高度上限由 MaxHeight 限制为屏幕工作区 80%。
/// </summary>
public partial class AppDetailWindow : Window
{
    public AppDetailWindowViewModel ViewModel { get; }

    public AppDetailWindow(AppDetailWindowViewModel viewModel)
    {
        InitializeComponent();
        // WP5:窗口 handle 创建后按当前 resolved 主题切换标题栏(沉浸式暗色)。
        App.WireTitleBarThemeOnSourceInitialized(this);
        ViewModel = viewModel;
        DataContext = viewModel;
        // MaxHeight 限制为屏幕工作区 80%(避免超长列表撑满屏幕),宽度可调
        MaxHeight = SystemParameters.WorkArea.Height * 0.8;
    }

    /// <summary>关闭时清空窗口数据(不再为 UI 维持滚动窗口)。</summary>
    protected override void OnClosed(EventArgs e)
    {
        ViewModel.ClearWindow();
        base.OnClosed(e);
    }
}
