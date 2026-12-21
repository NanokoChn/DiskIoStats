using System.Reflection;
using System.Xml.Linq;
using DiskIoStats.Localization;
using DiskIoStats.Views;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class Wp6ResponsiveLayoutTests
{
    [DataTestMethod]
    [DataRow(979, true)]
    [DataRow(1120, true)]
    [DataRow(1199, true)]
    [DataRow(1200, false)]
    [DataRow(1600, false)]
    public void ShouldAutoCollapseSidebar_UsesContentWidthThreshold(double width, bool expected)
    {
        var method = typeof(MainWindow).GetMethod(
            "ShouldAutoCollapseSidebar",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.IsNotNull(method, "主窗口应提供可测试的自动侧栏折叠策略");
        Assert.AreEqual(expected, (bool)method.Invoke(null, [width])!);
    }

    [DataTestMethod]
    [DataRow(700, 280)]
    [DataRow(980, 296)]
    [DataRow(1120, 340)]
    [DataRow(1600, 380)]
    public void ComputeAnomalyDrawerWidth_ClampsToResponsiveRange(double windowWidth, double expected)
    {
        var method = typeof(MainWindow).GetMethod(
            "ComputeAnomalyDrawerWidth",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.IsNotNull(method, "异常详情抽屉应使用可测试的响应式宽度策略");
        var actual = (double)method.Invoke(null, [windowWidth])!;
        Assert.AreEqual(expected, actual, 1.0);
    }

    [TestMethod]
    public void MainWindow_CollapsedSidebar_DrawsDividerAboveMainContent()
    {
        var xaml = File.ReadAllText(FindProjectFile("MainWindow.xaml"));
        var sidebarStart = xaml.IndexOf("<Border Grid.Column=\"0\"", StringComparison.Ordinal);
        var mainContentStart = xaml.IndexOf("<Grid Grid.Column=\"1\"", sidebarStart, StringComparison.Ordinal);

        Assert.IsTrue(sidebarStart >= 0 && mainContentStart > sidebarStart,
            "应找到侧栏和主内容的根布局");

        var sidebar = xaml.Substring(sidebarStart, mainContentStart - sidebarStart);
        Assert.IsTrue(sidebar.Contains("Panel.ZIndex=\"1\""),
            "折叠侧栏的右侧分隔线应位于主内容之上,避免边界被覆盖");
        Assert.IsTrue(sidebar.Contains("SnapsToDevicePixels=\"True\""),
            "折叠侧栏分隔线应对齐到设备像素,避免边界缺笔");
    }

    [TestMethod]
    public void HistoryView_TrendDiskBreakdown_DeviceColumnSharesAutoWidthWithTooltip()
    {
        var xaml = File.ReadAllText(FindProjectFile("HistoryView.xaml"));
        var itemsStart = xaml.IndexOf("ItemsSource=\"{Binding DiskBreakdownRows}\"", StringComparison.Ordinal);
        var start = xaml.LastIndexOf("Grid.IsSharedSizeScope=\"True\"", itemsStart, StringComparison.Ordinal);
        var end = xaml.IndexOf("<!-- 应用统计口径切换 -->", itemsStart, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && end > start, "应找到趋势设备明细区域");

        var section = xaml.Substring(start, end - start);
        Assert.IsTrue(section.Contains("Grid.IsSharedSizeScope=\"True\""),
            "表头与各盘的设备列必须共享同一宽度");
        Assert.IsTrue(section.Contains("Width=\"Auto\" MinWidth=\"70\" MaxWidth=\"220\""),
            "设备列应自适应内容并限制最大宽度");
        Assert.IsTrue(section.Contains("SharedSizeGroup=\"TrendDiskBreakdownName\""),
            "设备列应使用共享尺寸组");
        Assert.IsTrue(section.Contains("MaxWidth=\"220\" TextTrimming=\"CharacterEllipsis\""),
            "设备名 TextBlock 自身必须受最大宽度约束,省略号才会生效");
        Assert.IsTrue(section.Contains("ToolTip=\"{Binding DiskId}\""),
            "被截断时仍应能查看完整设备名");
    }

    [TestMethod]
    public void MainWindow_StatusBar_RuntimeKeepsFixedWidthAndFullTooltip()
    {
        var xaml = File.ReadAllText(FindProjectFile("MainWindow.xaml"));
        var start = xaml.IndexOf("<!-- 状态摘要让出固定宽度给运行时长", StringComparison.Ordinal);
        var end = xaml.IndexOf("<!-- 持续警告/通知独占次行", start, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && end > start, "应找到顶部状态摘要与运行时长区域");

        var section = xaml.Substring(start, end - start);
        Assert.IsFalse(section.Contains("Orientation=\"Horizontal\""),
            "摘要与运行时长不能放在无限测量的横向 StackPanel 中");
        Assert.IsTrue(section.Contains("Grid.Column=\"1\""), "状态摘要应占用受约束的剩余宽度");
        Assert.IsTrue(section.Contains("Grid.Column=\"2\""), "运行时长应使用独立的固定宽度列");
        Assert.IsTrue(section.Contains("MaxWidth=\"220\""),
            "运行时长自身应有最大宽度(i18n Task 3 由 180 放宽到 220 吸收英文膨胀),极窄时以省略号收尾而非硬裁切");
        Assert.IsTrue(section.Contains("ToolTip=\"{Binding AppRunningTimeText}\""),
            "运行时长被截断时应能查看完整内容");
        Assert.IsTrue(section.Contains("ToolTip=\"{Binding GlobalStatusSummaryText}\""),
            "状态摘要被截断时应能查看完整内容");

        var noticesStart = end;
        var noticesEnd = xaml.IndexOf("</Grid>", noticesStart, StringComparison.Ordinal);
        var notices = xaml.Substring(noticesStart, noticesEnd - noticesStart);
        Assert.IsTrue(notices.Contains("Grid.Row=\"1\" Grid.Column=\"1\" Grid.ColumnSpan=\"2\""),
            "警告与通知应放在次行,不挤占运行时长");
    }

    [TestMethod]
    public void MainWindow_OverviewCompactLastHour_SplitsReadAndWriteOntoSeparateLines()
    {
        var xaml = File.ReadAllText(FindProjectFile("MainWindow.xaml"));
        var zh = L.LoadDictionaryForTesting(L.ZhCn);
        var start = xaml.IndexOf(
            "Text=\"{loc:Tr Common.Range.LastHour}\" Style=\"{StaticResource MetricLabelStyle}\"", StringComparison.Ordinal);
        var end = xaml.IndexOf("Grid.Column=\"4\"", start, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && end > start, "应找到概览紧凑模式的近 1 小时块");
        Assert.AreEqual("近 1 小时", zh["Common.Range.LastHour"], "近 1 小时标签的中文文案应保持不变");

        var section = xaml.Substring(start, end - start);
        Assert.IsTrue(section.Contains("LastHourWriteText"));
        Assert.IsTrue(section.Contains("LastHourReadText"));
        Assert.IsFalse(section.Contains("Orientation=\"Horizontal\""),
            "读写不得挤在一行,否则窄窗口会截掉单位");
        Assert.IsFalse(section.Contains("  /  "), "读写应分行显示");
        Assert.IsTrue(section.Contains("ToolTip=\"{Binding LastHourWriteText}\""),
            "极窄窗口下仍可通过提示查看完整写入读数");
    }

    [TestMethod]
    public void MainWindow_OverviewCard_HeaderContainsChartLegendAndPlotHasNoSideColumn()
    {
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var window = XDocument.Load(FindProjectFile("MainWindow.xaml"));
        var overview = window.Descendants(wpf + "ItemsControl")
            .Single(items => (string?)items.Attribute(xaml + "Name") == "OverviewDiskItems");
        var title = overview.Descendants(wpf + "TextBlock")
            .Single(text => (string?)text.Attribute("Text") == "{Binding DriveTitleText}");
        var peak = overview.Descendants(wpf + "TextBlock")
            .Single(text => ((string?)text.Attribute("Text"))?.Contains("Binding MaxValue") == true);
        var header = title.Ancestors(wpf + "Grid").First();
        Assert.AreSame(header, peak.Ancestors(wpf + "Grid").First(),
            "折线峰值与盘符应位于同一个卡片头部");
        var headerLabels = header.Descendants(wpf + "TextBlock").Select(text => (string?)text.Attribute("Text"));
        var zh = L.LoadDictionaryForTesting(L.ZhCn);
        CollectionAssert.IsSubsetOf(new[] { "{loc:Tr Common.Write}", "{loc:Tr Common.Read}" }, headerLabels.ToArray(),
            "两条曲线的图例应跟随峰值移动到卡片头部,并通过语言包键取文案");
        CollectionAssert.IsSubsetOf(new[] { "写入", "读取" }, new[] { zh["Common.Write"], zh["Common.Read"] },
            "图例中文文案应保持不变");

        var chart = overview.Descendants().Single(element => element.Name.LocalName == "MiniLineChart");
        Assert.IsNull(chart.Parent!.Attribute("Grid.Column"), "折线图不应偏移到侧列之后");
        Assert.IsNull(chart.Parent!.Element(wpf + "Grid.ColumnDefinitions"), "折线图应使用卡片内容的整行宽度");
    }

    [TestMethod]
    public void MainWindow_LogicalVolumeRow_ContainsVerificationWithinIdentityColumn()
    {
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var window = XDocument.Load(FindProjectFile("MainWindow.xaml"));
        var zh = L.LoadDictionaryForTesting(L.ZhCn);
        var volume = window.Descendants(wpf + "Expander")
            .Single(element => (string?)element.Attribute("Header") == "{loc:Tr Disk.LogicalVolumeDetails}");
        Assert.IsTrue(zh["Disk.LogicalVolumeDetails"].StartsWith("逻辑卷明细", StringComparison.Ordinal),
            "逻辑卷明细标题的中文文案应保持不变");
        var row = volume.Descendants(wpf + "DataTemplate").Single().Descendants(wpf + "Grid").First();
        var columns = row.Element(wpf + "Grid.ColumnDefinitions")!.Elements(wpf + "ColumnDefinition");
        Assert.IsTrue(((string?)columns.First().Attribute("Width"))?.EndsWith('*') == true,
            "卷身份列在宽窗口应使用可用空间，避免对账徽标始终被固定列宽裁切");

        var verification = row.Descendants(wpf + "TextBlock")
            .Single(text => (string?)text.Attribute("Text") == "{Binding DeviceVerificationText}");
        Assert.AreEqual("Wrap", (string?)verification.Attribute("TextWrapping"),
            "卷对账徽标在窄窗口须能从列内换行");
        Assert.IsFalse(verification.Ancestors(wpf + "StackPanel")
            .Any(panel => (string?)panel.Attribute("Orientation") == "Horizontal"),
            "卷对账徽标不能通过横向 StackPanel 绕过列宽约束");
    }

    [TestMethod]
    public void MainWindow_CollapsedSidebarToggle_HasUnclippedBreathingRoom()
    {
        var xaml = File.ReadAllText(FindProjectFile("MainWindow.xaml"));
        var code = File.ReadAllText(FindProjectCsFile("MainWindow.xaml.cs"));
        var headerStart = xaml.IndexOf("x:Name=\"SidebarHeaderPanel\"", StringComparison.Ordinal);
        var headerEnd = xaml.IndexOf("x:Name=\"SidebarHeaderDivider\"", headerStart, StringComparison.Ordinal);

        Assert.IsTrue(headerStart >= 0 && headerEnd > headerStart,
            "应找到侧栏标题区域");

        var header = xaml.Substring(headerStart, headerEnd - headerStart);
        Assert.IsFalse(header.Contains("x:Name=\"SidebarHeaderRow\" ClipToBounds=\"True\""),
            "折叠按钮所在标题行不应裁切按钮边缘");
        Assert.IsTrue(code.Contains("new Thickness(12, 16, 12, 12)"),
            "折叠状态标题区域应为按钮左右各保留可见边缘空间");
    }

    private static string FindProjectFile(string fileName)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir, "src", "DiskIoStats", "Views", fileName);
            if (File.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir);
        }

        throw new FileNotFoundException($"Cannot find {fileName}");
    }

    private static string FindProjectCsFile(string fileName)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir, "src", "DiskIoStats", "Views", fileName);
            if (File.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir);
        }

        throw new FileNotFoundException($"Cannot find {fileName}");
    }
}
