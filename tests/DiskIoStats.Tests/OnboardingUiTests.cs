using System.Text.RegularExpressions;
using DiskIoStats.Localization;

namespace DiskIoStats.Tests;

/// <summary>
/// 首次引导三步分页 XAML 契约回归测试。
/// 从测试输出目录向上定位仓库后读取 OnboardingWindow.xaml,不硬编码机器路径。
/// 覆盖:窗口尺寸与最小尺寸、三个具名页面与三个独立滚动容器、图片素材、固定导航、
/// 预警档位默认值、精简免责声明、主题资源与无装饰动画/滚轮翻页。
/// </summary>
[TestClass]
public sealed class OnboardingUiTests
{
    private static readonly string XamlPath = FindOnboardingWindowXaml();
    private static readonly string Xaml = File.ReadAllText(XamlPath);
    private static readonly string CodeBehind = File.ReadAllText(XamlPath + ".cs");

    [TestMethod]
    public void OnboardingWindow_SizeAndResize_MatchesSpec()
    {
        Assert.IsTrue(Xaml.Contains("Width=\"760\""), "默认宽度应为 760");
        Assert.IsTrue(Xaml.Contains("Height=\"620\""), "默认高度应为 620");
        Assert.IsTrue(Xaml.Contains("MinWidth=\"680\""), "最小宽度应为 680");
        Assert.IsTrue(Xaml.Contains("MinHeight=\"560\""), "最小高度应为 560");
        Assert.IsTrue(Xaml.Contains("ResizeMode=\"CanResizeWithGrip\""),
            "窗口应可调整大小(CanResizeWithGrip)");
    }

    [TestMethod]
    public void OnboardingWindow_HasExactlyThreeNamedPages_EachWithIndependentScrollViewer()
    {
        for (var page = 1; page <= 3; page++)
        {
            Assert.IsTrue(Xaml.Contains($"x:Name=\"Page{page}Panel\""),
                $"缺少第 {page} 页容器 Page{page}Panel");
            Assert.IsTrue(Xaml.Contains($"x:Name=\"Page{page}ScrollViewer\""),
                $"缺少第 {page} 页独立滚动容器 Page{page}ScrollViewer");
        }

        var panelCount = Regex.Matches(Xaml, "x:Name=\"Page\\d+Panel\"").Count;
        Assert.AreEqual(3, panelCount, "页面容器应恰好为 3 个");
        Assert.IsFalse(Xaml.Contains("x:Name=\"Page4Panel\""), "不应存在第 4 个页面容器");

        var scrollViewerCount = Regex.Matches(Xaml, "<ScrollViewer").Count;
        Assert.AreEqual(3, scrollViewerCount, "页内 ScrollViewer 应恰好为 3 个(每页独立滚动)");

        var autoScrollCount = Regex.Matches(Xaml, "VerticalScrollBarVisibility=\"Auto\"").Count;
        Assert.IsTrue(autoScrollCount >= 3, "每个页面滚动容器都应启用纵向自动滚动");
    }

    [TestMethod]
    public void OnboardingWindow_HasFixedNavigation_WithProgressTextAndAccessibleButtons()
    {
        Assert.IsTrue(Xaml.Contains("x:Name=\"PageProgressText\""), "应有步骤文字 PageProgressText");
        foreach (var button in new[] { "SkipButton", "PreviousButton", "PrimaryButton" })
        {
            Assert.IsTrue(Xaml.Contains($"x:Name=\"{button}\""), $"缺少导航按钮 {button}");
            var openingTag = ExtractOpeningTag(Xaml, $"x:Name=\"{button}\"");
            Assert.IsTrue(openingTag.Contains("AutomationProperties.Name="),
                $"{button} 应声明 AutomationProperties.Name");
        }
    }

    [TestMethod]
    public void OnboardingWindow_PresetRadios_KeepRecommendedDefault()
    {
        Assert.IsTrue(Xaml.Contains("x:Name=\"RelaxedRadio\""), "应保留宽松档位 RelaxedRadio");
        Assert.IsTrue(Xaml.Contains("x:Name=\"RecommendedRadio\""), "应保留推荐档位 RecommendedRadio");
        Assert.IsTrue(Xaml.Contains("x:Name=\"StrictRadio\""), "应保留严格档位 StrictRadio");
        Assert.IsTrue(Xaml.Contains("x:Name=\"RecommendedRadio\" GroupName=\"Preset\" IsChecked=\"True\"")
            || Xaml.Contains("IsChecked=\"True\"") && Regex.Match(
                Xaml, "x:Name=\"RecommendedRadio\"[^>]*").Value.Contains("IsChecked=\"True\""),
            "推荐档应默认选中 IsChecked=True");
    }

    [TestMethod]
    public void OnboardingWindow_UsesPurposeBuiltAndRealProductImages()
    {
        Assert.IsTrue(Xaml.Contains("/Assets/onboarding-hero.png"), "欢迎页应使用专属磁盘活动插画");
        Assert.IsTrue(Xaml.Contains("/Assets/onboarding-overview.png"), "排查页应使用真实产品概览截图");
        Assert.IsTrue(Xaml.Contains("/Assets/disk-system.png"), "设置页应复用系统盘图片素材");
    }

    [TestMethod]
    public void OnboardingWindow_CopyIsShortAndKeepsEssentialBoundary()
    {
        // i18n(Task 4):引导文案已迁到语言包,XAML 只保留 {loc:Tr ...} 键。
        // 断言范围改为 XAML + zh-CN 引导文案,保持"文案精简且保留边界说明"的原语义。
        var zh = L.LoadDictionaryForTesting(L.ZhCn);
        var onboardingCopy = string.Join(
            "\n",
            zh.Where(pair => pair.Key.StartsWith("Onboarding.", StringComparison.Ordinal))
                .Select(pair => pair.Value));
        var copy = Xaml + "\n" + onboardingCopy;

        Assert.IsTrue(Xaml.Contains("{loc:Tr Onboarding.TimeTag}"), "时间标签应走语言包键");
        Assert.IsTrue(Xaml.Contains("{loc:Tr Onboarding.Page3.BoundaryBody}"), "使用边界文案应走语言包键");
        Assert.IsTrue(copy.Contains("约 30 秒 · 可跳过"), "时间标签应独立显示并反映精简后的流程");
        Assert.IsTrue(copy.Contains("数据仅供排查参考"), "应保留数据用途边界");
        Assert.IsTrue(copy.Contains("不会清理、修复或杀毒"), "应说明工具不会执行破坏性处理");
        Assert.IsTrue(copy.Contains("重要数据请保持独立备份"), "应提示重要数据独立备份");
        Assert.IsFalse(copy.Contains("程序所在盘 vs 实际读写盘"), "首启流程不应提前讲解高级术语");
        Assert.IsFalse(copy.Contains("需要按需授予管理员权限"), "首启流程不应承载高级权限说明");
    }

    [TestMethod]
    public void OnboardingWindow_UsesThemeResources_NoGradientGlassOrWheelFlip()
    {
        Assert.IsTrue(Xaml.Contains("DynamicResource"), "应复用现有动态主题资源");
        Assert.IsFalse(Xaml.Contains("LinearGradientBrush"), "不应出现渐变画刷(LinearGradientBrush)");
        Assert.IsFalse(Xaml.Contains("BlurEffect"), "不应出现玻璃/模糊效果(BlurEffect)");
        Assert.IsFalse(Xaml.Contains("MouseWheel"), "不应订阅滚轮翻页事件(滚轮只滚动当前页)");
    }

    [TestMethod]
    public void OnboardingWindow_NavigationButtons_WireExpectedClickHandlers()
    {
        Assert.IsTrue(Xaml.Contains("Click=\"OnPreviousClick\""), "上一步应绑定 OnPreviousClick");
        Assert.IsTrue(Xaml.Contains("Click=\"OnPrimaryClick\""), "主按钮(下一步/开始使用)应绑定 OnPrimaryClick");
        Assert.IsTrue(Xaml.Contains("Click=\"OnLaterClick\""), "跳过引导应绑定 OnLaterClick");
    }

    [TestMethod]
    public void OnboardingWindow_PrimaryAction_UsesThemeForegroundOnAccentBackground()
    {
        var styleTag = ExtractOpeningTag(Xaml, "x:Key=\"PrimaryActionButtonStyle\"");
        var styleStart = Xaml.IndexOf(styleTag, StringComparison.Ordinal);
        var styleEnd = Xaml.IndexOf("</Style>", styleStart, StringComparison.Ordinal);
        var style = Xaml.Substring(styleStart, styleEnd - styleStart);

        Assert.IsTrue(style.Contains("Property=\"Background\" Value=\"{DynamicResource AccentBrush}\""),
            "主操作按钮应使用蓝色强调背景");
        Assert.IsTrue(style.Contains("Property=\"Foreground\" Value=\"{DynamicResource PrimaryButtonForegroundBrush}\""),
            "主操作按钮文字应使用主题主按钮前景,暗色下保证对比度");
        Assert.IsTrue(style.Contains("TextElement.Foreground=\"{DynamicResource PrimaryButtonForegroundBrush}\""),
            "按钮模板必须显式覆盖全局 TextBlock 前景色");
        Assert.IsTrue(Xaml.Contains("x:Name=\"PrimaryButtonText\"") &&
                      Xaml.Contains("Foreground=\"{DynamicResource PrimaryButtonForegroundBrush}\""),
            "主按钮具名 TextBlock 应绑定主题前景");
        Assert.IsFalse(style.Contains("Value=\"#FFFFFF\""),
            "不得硬编码白字,暗色强调蓝上对比度不足");
        Assert.IsTrue(CodeBehind.Contains("PrimaryButtonText.Text = primaryText;"),
            "翻页时应只更新具名文字，不能用字符串替换按钮内容");
        Assert.IsFalse(CodeBehind.Contains("PrimaryButton.Content = primaryText;"),
            "字符串内容会重新生成受全局样式覆盖的黑色文字");
    }

    private static string ExtractOpeningTag(string content, string marker)
    {
        var markerIndex = content.IndexOf(marker, StringComparison.Ordinal);
        Assert.IsTrue(markerIndex >= 0, $"未找到标记: {marker}");
        var tagStart = content.LastIndexOf("<", markerIndex, StringComparison.Ordinal);
        var tagEnd = content.IndexOf(">", markerIndex, StringComparison.Ordinal);
        Assert.IsTrue(tagStart >= 0 && tagEnd > tagStart, $"无法定位标记所在标签: {marker}");
        return content.Substring(tagStart, tagEnd - tagStart + 1);
    }

    private static string FindOnboardingWindowXaml()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "DiskIoStats.sln")))
            {
                var candidate = Path.Combine(dir, "src", "DiskIoStats", "Views", "OnboardingWindow.xaml");
                if (File.Exists(candidate)) return candidate;
            }
            dir = Path.GetDirectoryName(dir);
        }
        throw new FileNotFoundException("无法从输出目录定位 OnboardingWindow.xaml");
    }
}
