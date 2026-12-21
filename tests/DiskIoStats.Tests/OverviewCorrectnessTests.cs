using DiskIoStats.Anomaly;
using DiskIoStats.History;
using DiskIoStats.Localization;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class OverviewCorrectnessTests
{
    [TestMethod]
    public void OverviewTopAppName_UsesHighestTotalIo_EvenWhenUserSorted()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var vm = new MainViewModel(historyBaseDirectory: directory);
        var now = new DateTime(2026, 8, 13, 12, 0, 0);

        vm.ProcessList.UpdateProcesses(new[]
        {
            new ProcessIoSample("appA", 10, @"C:\appA.exe", 0, 1000, 0, 1000, now),
            new ProcessIoSample("appB", 20, @"C:\appB.exe", 0, 500, 0, 500, now)
        });
        vm.ProcessList.MarkUserSorted();
        vm.ProcessList.UpdateProcesses(new[]
        {
            new ProcessIoSample("appA", 10, @"C:\appA.exe", 0, 100, 0, 100, now.AddSeconds(5)),
            new ProcessIoSample("appB", 20, @"C:\appB.exe", 0, 2000, 0, 2000, now.AddSeconds(5))
        });

        Assert.AreEqual("appA", vm.ProcessList.Processes[0].ProcessName);
        Assert.AreEqual("appB", vm.OverviewTopAppName);
    }

    [TestMethod]
    public void MainWindow_OverviewWriteCard_DoesNotCallCurrentSpeedAPeak()
    {
        var xaml = File.ReadAllText(FindView("MainWindow.xaml"));
        var zh = L.LoadDictionaryForTesting(L.ZhCn);
        Assert.IsFalse(xaml.Contains("所有磁盘峰值"),
            "概览最高写入/读取副标题不应把当前瞬时速度写成峰值");
        Assert.IsTrue(xaml.Contains("ToolTip=\"{loc:Tr Overview.Card.HighestTooltip}\""),
            "概览最高写入/读取应通过语言包键标明当前各盘瞬时最高");
        Assert.IsTrue(zh["Overview.Card.HighestTooltip"].Contains("当前各盘瞬时最高"),
            "中文提示文案应保持不变");
        Assert.IsFalse(zh["Overview.Card.HighestWrite"].Contains("峰值")
                        && zh["Overview.Card.HighestRead"].Contains("峰值"),
            "最高写入/读取标题不应把当前瞬时速度写成峰值");
    }

    [TestMethod]
    public void MainWindow_OverviewAnomalyCard_ActiveEventsUseAlertColorAfterAlerts()
    {
        var xaml = File.ReadAllText(FindView("MainWindow.xaml"));
        var cardStart = xaml.IndexOf("Text=\"{loc:Tr Overview.Anomaly.Title}\"", StringComparison.Ordinal);
        Assert.IsTrue(cardStart >= 0, "应找到概览当前异常卡");
        var styleStart = xaml.LastIndexOf("BasedOn=\"{StaticResource CardBorderStyle}\"", cardStart, StringComparison.Ordinal);
        var styleEnd = xaml.IndexOf("</Style>", styleStart, StringComparison.Ordinal);
        var style = xaml.Substring(styleStart, styleEnd - styleStart);

        var alerts = style.IndexOf("Binding=\"{Binding HasAlerts}\" Value=\"True\"", StringComparison.Ordinal);
        var anomalies = style.IndexOf("Binding=\"{Binding HasActiveAnomalies}\" Value=\"True\"", StringComparison.Ordinal);
        Assert.IsTrue(alerts >= 0 && anomalies >= 0, "当前异常卡背景应同时处理偏高与持续异常");
        Assert.IsTrue(anomalies > alerts,
            "HasActiveAnomalies 触发器须在 HasAlerts 之后,持续异常才能覆盖短时偏高并使用红色");
        Assert.IsTrue(style.Contains("AlertStatusBrush") && style.Contains("WarningStatusBrush"));
        var alertBrush = style.IndexOf("AlertStatusBrush", StringComparison.Ordinal);
        var warningBrush = style.IndexOf("WarningStatusBrush", StringComparison.Ordinal);
        Assert.IsTrue(alertBrush > warningBrush,
            "持续异常应使用 AlertStatusBrush,短时偏高使用 WarningStatusBrush");
    }

    [TestMethod]
    public void MainWindow_OverviewAnomalyActions_DisabledWithoutActiveEvents()
    {
        var xaml = File.ReadAllText(FindView("MainWindow.xaml"));
        Assert.IsTrue(xaml.Contains("Click=\"OnAcknowledgeAnomalyClick\"")
            && xaml.Contains("IsEnabled=\"{Binding HasActiveAnomalies}\""),
            "确认/暂停/忽略在无 Active 事件时应禁用,避免静默无操作");
    }

    [TestMethod]
    public void MainWindow_DiskSummary_LabelsThresholdAsElevatedNotAnomaly()
    {
        var xaml = File.ReadAllText(FindView("MainWindow.xaml"));
        var zh = L.LoadDictionaryForTesting(L.ZhCn);
        var bannerStart = xaml.IndexOf("Text=\"{loc:Tr Disk.Summary.Online}\"", StringComparison.Ordinal);
        var bannerEnd = xaml.IndexOf("DiskTotalReadSpeedText", bannerStart, StringComparison.Ordinal);
        Assert.IsTrue(bannerStart >= 0 && bannerEnd > bannerStart, "应找到磁盘页摘要横幅");
        var banner = xaml.Substring(bannerStart, bannerEnd - bannerStart);
        Assert.IsFalse(banner.Contains("Text=\"异常\""),
            "磁盘页横幅不应把缺测计数标成异常");
        Assert.IsFalse(banner.Contains("{loc:Tr Anomaly."),
            "磁盘页横幅不应引用异常类文案键");
        Assert.IsTrue(banner.Contains("Text=\"{loc:Tr Disk.Summary.Missing}\""),
            "物理盘主区横幅应显示本轮缺测设备数");
        Assert.IsFalse(zh["Disk.Summary.Missing"].Contains("异常"),
            "缺测计数文案不得标成异常");
    }

    [TestMethod]
    public void MainWindow_DiskPage_HasEmptyStateWhenNoPhysicalDisks()
    {
        var xaml = File.ReadAllText(FindView("MainWindow.xaml"));
        var zh = L.LoadDictionaryForTesting(L.ZhCn);
        var diskTab = xaml.IndexOf("Text=\"{loc:Tr Disk.Page.Subtitle}\"", StringComparison.Ordinal);
        Assert.IsTrue(diskTab >= 0);
        Assert.IsTrue(zh["Disk.Page.Subtitle"].Contains("查看每块物理硬盘的物理盘设备读写速度、趋势和周期累计"),
            "磁盘页副标题中文文案应保持不变");
        var nextTab = xaml.IndexOf("ProcessListView", diskTab, StringComparison.Ordinal);
        var diskXaml = xaml.Substring(diskTab, nextTab - diskTab);
        Assert.IsTrue(diskXaml.Contains("Binding=\"{Binding PhysicalDisks.Count}\" Value=\"0\""),
            "磁盘页在没有有效物理盘时应有空状态,不能只剩归零横幅");
        Assert.IsTrue(diskXaml.Contains("Text=\"{Binding PhysicalDiskEmptyStateText}\""),
            "空状态应显示采集器给出的物理盘清单/降级原因");
    }

    [TestMethod]
    public void HistoryView_LiveAnomalyButtonTooltip_DoesNotMixPageNames()
    {
        var xaml = File.ReadAllText(FindView("HistoryView.xaml"));
        Assert.IsFalse(xaml.Contains("跳转到实时异常页(应用趋势/异常回溯)"),
            "历史页跳转 Tooltip 不应把实时异常页与历史 Tab 串名");
        Assert.IsTrue(xaml.Contains("ToolTip=\"{loc:Tr History.Anomaly.OpenLivePageTooltip}\""),
            "应明确跳转到侧栏「异常事件」页");
        Assert.AreEqual("跳转到实时异常事件页",
            L.LoadDictionaryForTesting(L.ZhCn)["History.Anomaly.OpenLivePageTooltip"],
            "跳转 Tooltip 中文文案应保持不变");
    }

    [TestMethod]
    public void SettingsWindow_AlertRules_ExposeCautionThresholdBeforeAdvancedAnomalyGrid()
    {
        var xaml = File.ReadAllText(FindView("SettingsWindow.xaml"));
        var zh = L.LoadDictionaryForTesting(L.ZhCn);
        var tabStart = xaml.IndexOf("{loc:Tr Settings.Tab.Alerts}", StringComparison.Ordinal);
        Assert.IsTrue(tabStart >= 0, "应有预警规则页");
        var tabEnd = xaml.IndexOf("{loc:Tr Settings.Tab.Notifications}", tabStart, StringComparison.Ordinal);
        Assert.IsTrue(tabEnd > tabStart, "预警规则页应位于通知页之前");
        var tab = xaml.Substring(tabStart, tabEnd - tabStart);

        Assert.IsTrue(tab.Contains("{loc:Tr Settings.Alerts.CautionTitle}"),
            "应向普通用户展示短时偏高(黄色状态灯)阈值");
        Assert.IsTrue(zh["Settings.Alerts.CautionTitle"].Contains("短时偏高"),
            "短时偏高标题文案应保留");
        Assert.IsTrue(zh["Settings.Alerts.GlobalHint"].Contains("持续异常"),
            "应说明持续异常与短时偏高的差别");
        Assert.IsTrue(tab.Contains("x:Name=\"CautionWriteMbpsTextBox\""), "短时偏高写入阈值应可编辑");
        Assert.IsTrue(tab.Contains("x:Name=\"CautionReadMbpsTextBox\""), "短时偏高读取阈值应可编辑");
        Assert.IsTrue(tab.Contains("x:Name=\"CautionConsecutiveCountTextBox\""), "短时偏高连续次数应可编辑");

        var caution = tab.IndexOf("CautionWriteMbpsTextBox", StringComparison.Ordinal);
        var expander = tab.IndexOf("<Expander", StringComparison.Ordinal);
        var burst = tab.IndexOf("BurstWriteGbTextBox", StringComparison.Ordinal);
        Assert.IsTrue(expander >= 0 && zh["Settings.Alerts.AdvancedExpander"].Contains("高级"),
            "Burst/Sustained 细节应收入高级折叠区");
        Assert.IsTrue(caution < expander && expander < burst,
            "普通路径应先看到短时偏高,持续异常网格放在高级折叠之后");
    }

    [TestMethod]
    public void MainWindow_SettingsNav_SignalsDialogNotPage()
    {
        var xaml = File.ReadAllText(FindView("MainWindow.xaml"));
        var zh = L.LoadDictionaryForTesting(L.ZhCn);
        Assert.IsTrue(xaml.Contains("x:Name=\"SettingsNavLabel\" Text=\"{loc:Tr Nav.Settings}\""),
            "侧栏设置标签应走语言包键");
        Assert.IsTrue(zh["Nav.Settings"].Contains("设置…"),
            "侧栏设置应带省略号,提示打开对话框而非切页");
        Assert.IsTrue(xaml.Contains("ToolTip=\"{loc:Tr Nav.SettingsTooltip}\""),
            "设置按钮 Tooltip 应走语言包键");
        Assert.IsTrue(zh["Nav.SettingsTooltip"].Contains("打开设置窗口"),
            "设置按钮 Tooltip 应说明打开设置窗口");
    }

    [TestMethod]
    public void MainWindow_OverviewHighIoCard_ShowsProcessIoCaveat()
    {
        var xaml = File.ReadAllText(FindView("MainWindow.xaml"));
        var zh = L.LoadDictionaryForTesting(L.ZhCn);
        var cardStart = xaml.IndexOf("Text=\"{loc:Tr Overview.TopApp.Title}\"", StringComparison.Ordinal);
        Assert.IsTrue(cardStart >= 0);
        var cardEnd = xaml.IndexOf("Text=\"{loc:Tr Overview.TopApp.ViewAll}\"", cardStart, StringComparison.Ordinal);
        var card = xaml.Substring(cardStart, cardEnd - cardStart);
        Assert.IsTrue(card.Contains("Text=\"{loc:Tr Overview.TopApp.Caveat}\""),
            "概览高 IO 列表应通过语言包键说明进程 I/O 口径");
        var caveat = zh["Overview.TopApp.Caveat"];
        Assert.IsTrue(caveat.Contains("网络") && caveat.Contains("进程 I/O") && caveat.Contains("物理盘读写见磁盘页"),
            "概览高 IO 列表应说明进程 I/O 含网络/管道,并指向磁盘页查看物理盘读写");
    }

    [TestMethod]
    public void ProcessListView_ContextMenus_IncludeViewAppAnomalyEvents()
    {
        var xaml = File.ReadAllText(FindView("ProcessListView.xaml"));
        var first = xaml.IndexOf("Header=\"{loc:Tr Process.Menu.ViewAnomalies}\"", StringComparison.Ordinal);
        var second = xaml.IndexOf("Header=\"{loc:Tr Process.Menu.ViewAnomalies}\"", first + 1, StringComparison.Ordinal);
        Assert.IsTrue(first >= 0 && second > first,
            "排行右键菜单与操作菜单都应能跳转到该应用的异常事件");
        Assert.AreEqual("查看该应用异常", L.LoadDictionaryForTesting(L.ZhCn)["Process.Menu.ViewAnomalies"],
            "菜单项中文文案应保持不变");
        Assert.IsTrue(xaml.Contains("Command=\"{Binding ViewAnomalyEventsCommand}\""),
            "菜单项应绑定 ViewAnomalyEventsCommand");
    }

    [TestMethod]
    public void ProcessListView_LastHourColumns_UseSharedBodyStyleNotDisplayMemberBinding()
    {
        var xaml = File.ReadAllText(FindView("ProcessListView.xaml"));
        var writeStart = xaml.IndexOf("x:Name=\"LastHourWriteColumn\"", StringComparison.Ordinal);
        var readStart = xaml.IndexOf("x:Name=\"LastHourReadColumn\"", StringComparison.Ordinal);
        var todayStart = xaml.IndexOf("x:Name=\"TodayReadColumn\"", StringComparison.Ordinal);
        Assert.IsTrue(writeStart >= 0 && readStart > writeStart && todayStart > readStart);

        var lastHour = xaml.Substring(writeStart, todayStart - writeStart);
        Assert.IsFalse(lastHour.Contains("DisplayMemberBinding"),
            "近1h 列用 DisplayMemberBinding 时字号会跟行容器走,虚拟化后各行不一致");
        Assert.IsTrue(lastHour.Contains("DataListBodyTextStyle") && lastHour.Contains("LastHourWriteText")
            && lastHour.Contains("LastHourReadText"),
            "近1h 读写应与本次累计列一样用 DataListBodyTextStyle");
    }

    [TestMethod]
    public void ProcessListView_DetailDrawer_HasCloseButton()
    {
        var xaml = File.ReadAllText(FindView("ProcessListView.xaml"));
        Assert.IsTrue(xaml.Contains("AutomationProperties.Name=\"{loc:Tr Process.Detail.Close}\""),
            "排行详情抽屉应有与异常页一致的关闭按钮");
        Assert.AreEqual("关闭应用详情", L.LoadDictionaryForTesting(L.ZhCn)["Process.Detail.Close"],
            "关闭按钮自动化名称的中文文案应保持不变");
        Assert.IsTrue(xaml.Contains("Command=\"{Binding CloseProcessDetailCommand}\""),
            "关闭按钮应绑定 CloseProcessDetailCommand");
    }

    [TestMethod]
    public void HistoryView_SmartTab_BindsVisibilityToShowSmartTab()
    {
        var xaml = File.ReadAllText(FindView("HistoryView.xaml"));
        Assert.IsTrue(xaml.Contains("Header=\"{loc:Tr History.Tab.Smart}\""), "应保留 SMART 佐证 Tab");
        Assert.AreEqual("SMART 佐证", L.LoadDictionaryForTesting(L.ZhCn)["History.Tab.Smart"],
            "SMART 佐证 Tab 中文文案应保持不变");
        var tab = xaml.IndexOf("Header=\"{loc:Tr History.Tab.Smart}\"", StringComparison.Ordinal);
        var lineStart = xaml.LastIndexOf("<TabItem", tab, StringComparison.Ordinal);
        var lineEnd = xaml.IndexOf('>', tab);
        var header = xaml.Substring(lineStart, lineEnd - lineStart);
        Assert.IsTrue(header.Contains("ShowSmartTab"),
            "未启用且无历史数据时 SMART Tab 应可隐藏");
    }

    [TestMethod]
    public void StatusWarningText_ShowsHistoryWriteFailure_BetweenDiskAndCsv()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var vm = new MainViewModel(historyBaseDirectory: directory);

        vm.HistoryWriteErrorText = "历史数据写入失败，请查看错误日志";
        vm.CsvWriteStatusText = "CSV 写入失败:x";
        Assert.AreEqual("历史数据写入失败，请查看错误日志", vm.StatusWarningText);

        vm.DiskCollectorErrorText = "磁盘采集持续失败:x";
        StringAssert.Contains(vm.StatusWarningText, "磁盘采集持续失败");
    }

    [TestMethod]
    public void ShowAnomalyEventsForApp_FiltersLiveAnomalyPageToThatApp()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var vm = new MainViewModel(historyBaseDirectory: directory);

        vm.ShowAnomalyEventsForApp("chrome");

        Assert.AreEqual(AnomalyObjectFilterKeys.All, vm.AnomalyObjectFilter);
        Assert.AreEqual("chrome", vm.AnomalySearchText);
    }

    [TestMethod]
    public void ProcessItem_ViewAnomalyEventsCommand_RaisesRequest()
    {
        var item = new ProcessItemViewModel("chrome", 1, "0 B/s", "0 B/s", "0 B/s");
        var raised = false;
        item.ViewAnomalyEventsRequested += (_, _) => raised = true;

        Assert.IsTrue(item.ViewAnomalyEventsCommand.CanExecute(null));
        item.ViewAnomalyEventsCommand.Execute(null);
        Assert.IsTrue(raised);
    }

    [TestMethod]
    public void HistoryViewModel_ShowSmartTab_WhenEnabledOrHasHistory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var store = new HistoryStore(directory);
        using var vm = new HistoryViewModel(store, _ => { });
        vm.AutoQueryEnabled = false;

        Assert.IsFalse(vm.ShowSmartTab);

        vm.IsSmartCollectionEnabled = true;
        Assert.IsTrue(vm.ShowSmartTab);

        vm.IsSmartCollectionEnabled = false;
        vm.HasSmartAlerts = true;
        Assert.IsTrue(vm.ShowSmartTab);
    }

    private static string FindView(string fileName)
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
