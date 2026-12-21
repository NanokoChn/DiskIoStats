using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using DiskIoStats.Config;
using DiskIoStats.Localization;

namespace DiskIoStats.Views;

/// <summary>
/// WP9.7 首次启动引导对话框。三步分页:核心价值、最短排查路径、提醒方式与边界说明。
/// 用户点"开始使用"应用所选档位;点"跳过引导"保持默认值。两者都标记 OnboardingCompleted 并落盘,
/// 避免每次启动重复弹出。复用 SettingsWindow 的视觉约定(主题画刷/字体/标题栏)。
/// </summary>
public partial class OnboardingWindow : Window
{
    /// <summary>引导结果:是否完成,以及用户选择的阈值档位(点"跳过引导"时为 null)。</summary>
    public record OnboardingResult(ThresholdPreset? AppliedPreset);

    private readonly OnboardingPageState _pageState = new();
    private readonly ScrollViewer[] _pageScrollViewers;
    private readonly Border[] _progressIndicators;

    private OnboardingWindow()
    {
        InitializeComponent();
        App.WireTitleBarThemeOnSourceInitialized(this);

        _pageScrollViewers =
        [
            Page1ScrollViewer, Page2ScrollViewer, Page3ScrollViewer
        ];
        _progressIndicators =
        [
            ProgressIndicator1, ProgressIndicator2, ProgressIndicator3
        ];
        UpdatePage();
    }

    /// <summary>
    /// 模态显示首次引导对话框。返回用户选择的档位(null 表示"跳过引导",保持默认值)。
    /// 调用方负责把 OnboardingCompleted 置 true 并落盘。
    /// 居中由 WindowStartupLocation=CenterScreen 保证(无 Owner 场景下的正确居中,
    /// 此前尝试以未 Show 的主窗口为 Owner 会抛 InvalidOperationException)。
    /// </summary>
    public static OnboardingResult ShowOnboarding()
    {
        var window = new OnboardingWindow();
        window.ShowDialog();
        return window._result;
    }

    private OnboardingResult _result = new(null);

    /// <summary>
    /// 把 _pageState 映射到界面:只显示当前页、更新进度指示与步骤文字、
    /// 同步上一步可用性与主按钮(下一步/开始使用)文字、工具提示与自动化名称,
    /// 并把当前页滚动复位到顶部。进度强调只使用现有动态主题资源,不硬编码颜色。
    /// </summary>
    private void UpdatePage()
    {
        var index = _pageState.CurrentPageIndex;

        for (var i = 0; i < _pageScrollViewers.Length; i++)
        {
            _pageScrollViewers[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
        }

        for (var i = 0; i < _progressIndicators.Length; i++)
        {
            _progressIndicators[i].SetResourceReference(
                Border.BackgroundProperty,
                i <= index ? "AccentBrush" : "DividerBrush");
        }

        PageProgressText.Text = L.Format("Onboarding.StepProgress", index + 1, _pageState.PageCount);
        PreviousButton.IsEnabled = _pageState.CanGoBack;

        var isLastPage = _pageState.IsLastPage;
        var primaryText = isLastPage ? L.Get("Onboarding.Start") : L.Get("Onboarding.Next");
        PrimaryButtonText.Text = primaryText;
        PrimaryButton.ToolTip = isLastPage ? L.Get("Onboarding.StartTooltip") : L.Get("Onboarding.NextTooltip");
        AutomationProperties.SetName(PrimaryButton, primaryText);

        _pageScrollViewers[index].ScrollToTop();
    }

    private void OnPreviousClick(object sender, RoutedEventArgs e)
    {
        _pageState.MovePrevious();
        UpdatePage();
    }

    private void OnPrimaryClick(object sender, RoutedEventArgs e)
    {
        // 前三页"下一步"只切页,不写入设置
        if (!_pageState.IsLastPage)
        {
            _pageState.MoveNext();
            UpdatePage();
            return;
        }

        // 末页"开始使用"沿用原确定行为:读取选中档位并返回 OnboardingResult
        var preset = StrictRadio.IsChecked == true
            ? ThresholdPreset.Strict
            : RelaxedRadio.IsChecked == true
                ? ThresholdPreset.Relaxed
                : ThresholdPreset.Recommended;
        _result = new OnboardingResult(preset);
        DialogResult = true;
    }

    private void OnLaterClick(object sender, RoutedEventArgs e)
    {
        _result = new OnboardingResult(null);
        DialogResult = false;
    }
}
