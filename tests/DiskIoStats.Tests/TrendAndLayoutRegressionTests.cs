using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Xml.Linq;
using DiskIoStats.Controls;
using DiskIoStats.History;
using DiskIoStats.Localization;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class TrendAndLayoutRegressionTests
{
    [TestMethod]
    public void ProcessListView_Header_SeparatesTitleRowFromWrappingToolbar()
    {
        var xaml = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "ProcessListView.xaml"));
        var start = xaml.IndexOf("<Grid Grid.Row=\"0\" Margin=\"0,0,0,12\">", StringComparison.Ordinal);
        var end = xaml.IndexOf("</WrapPanel>", start, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && end > start, "应找到排行页标题与工具栏区域");

        var section = xaml.Substring(start, end - start);
        Assert.IsTrue(section.Contains("Text=\"{loc:Tr Process.Title}\""),
            "标题独占第一行,不参与工具行挤压");
        Assert.AreEqual("应用排行（进程 I/O）", L.LoadDictionaryForTesting(L.ZhCn)["Process.Title"],
            "标题中文文案应保持不变,仅改为语言包键引用");
        Assert.IsTrue(section.Contains("<WrapPanel Grid.Row=\"1\""),
            "工具行必须使用 WrapPanel,窄窗口换行而不是压扁标题");
        Assert.IsFalse(section.Contains("<StackPanel Grid.Row=\"1\""),
            "工具行不能退回不换行的横向 StackPanel");
    }

    [TestMethod]
    public void ProcessListView_EtwVolumeColumns_UseShortHeadersWithFullTooltips()
    {
        var xaml = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "ProcessListView.xaml"));
        var code = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "ProcessListView.xaml.cs"));
        var zh = L.LoadDictionaryForTesting(L.ZhCn);
        var en = L.LoadDictionaryForTesting(L.EnUs);

        Assert.IsTrue(xaml.Contains("Content=\"{loc:Tr Process.Header.ActualWriteDrive}\" Tag=\"ActualWriteDrive\""),
            "60 DIP 列宽下标题应通过语言包键缩为短标题;Tag 用稳定列 Key(ActualWriteDrive),避免切语言后排序/回填被长名裁切");
        Assert.IsTrue(xaml.Contains("Content=\"{loc:Tr Process.Header.ActualReadDrive}\" Tag=\"ActualReadDrive\""),
            "60 DIP 列宽下标题应通过语言包键缩为短标题;Tag 用稳定列 Key(ActualReadDrive),避免切语言后排序/回填被长名裁切");
        Assert.AreEqual("ETW写卷", zh["Process.Header.ActualWriteDrive"], "中文短标题应保持不变");
        Assert.AreEqual("ETW读卷", zh["Process.Header.ActualReadDrive"], "中文短标题应保持不变");
        Assert.AreEqual("ETW W.", en["Process.Header.ActualWriteDrive"], "英文窄列头必须足够短以适配 60 DIP");
        Assert.AreEqual("ETW R.", en["Process.Header.ActualReadDrive"], "英文窄列头必须足够短以适配 60 DIP");
        Assert.IsTrue(xaml.Contains("ToolTip=\"{loc:Tr Process.Header.ActualWriteDriveTooltip}\""),
            "短标题必须保留完整含义的提示");
        Assert.IsTrue(xaml.Contains("ToolTip=\"{loc:Tr Process.Header.ActualReadDriveTooltip}\""),
            "短标题必须保留完整含义的提示");
        Assert.AreEqual("文件请求写入字节最多的目标卷（ETW，高级精准定位）",
            zh["Process.Header.ActualWriteDriveTooltip"], "中文完整提示应保持不变");
        Assert.AreEqual("文件请求读取字节最多的目标卷（ETW，高级精准定位）",
            zh["Process.Header.ActualReadDriveTooltip"], "中文完整提示应保持不变");
        Assert.IsTrue(code.Contains("_columnWidths.TryAdd(ActualWriteDriveColumn, 60)"),
            "ETW 写卷列宽保持 60 DIP");
        Assert.IsTrue(code.Contains("_columnWidths.TryAdd(ActualReadDriveColumn, 60)"),
            "ETW 读卷列宽保持 60 DIP");
    }

    [TestMethod]
    public void ProcessListView_DetailTrendChart_UsesAxesTimestampsAndUnit()
    {
        var xaml = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "ProcessListView.xaml"));
        var start = xaml.IndexOf("Text=\"{loc:Tr Process.Detail.TrendTitle}\"", StringComparison.Ordinal);
        var end = xaml.IndexOf("<!-- 5. 累计数据", start, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && end > start, "应找到应用详情趋势图区域");
        Assert.AreEqual("最近 60 秒（进程 I/O）", L.LoadDictionaryForTesting(L.ZhCn)["Process.Detail.TrendTitle"],
            "趋势图标题中文文案应保持不变");

        var section = xaml.Substring(start, end - start);
        Assert.IsTrue(section.Contains("ShowAxes=\"True\""), "详情图表必须显示坐标轴");
        Assert.IsTrue(section.Contains("IsInteractive=\"True\""), "详情图表必须支持悬停读数");
        Assert.IsTrue(section.Contains("ValueUnit=\"B/s\""), "纵轴单位应为 B/s");
        Assert.IsTrue(section.Contains("SelectedItem.ReadSpeedSeries"), "读序列应绑定真实采样");
        Assert.IsTrue(section.Contains("SelectedItem.SpeedTimestamps"), "横轴应绑定真实时间戳");
    }

    [TestMethod]
    public void HistoryView_Activation_ShowsLoadingBannerWithProgress()
    {
        var xaml = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "HistoryView.xaml"));
        var start = xaml.IndexOf("首次切页/重新激活时的轻量加载提示", StringComparison.Ordinal);
        var end = xaml.IndexOf("三种子视图切换", start, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && end > start, "应找到历史页加载提示区域");

        var section = xaml.Substring(start, end - start);
        Assert.IsTrue(section.Contains("Binding IsPageLoading"), "加载提示应由 IsPageLoading 驱动");
        Assert.IsTrue(section.Contains("IsIndeterminate=\"True\""), "首次加载使用不确定进度条");
        Assert.IsTrue(section.Contains("Text=\"{loc:Tr History.Page.Loading}\""),
            "应给出明确的加载文案");
        Assert.IsTrue(L.LoadDictionaryForTesting(L.ZhCn)["History.Page.Loading"].Contains("正在加载历史数据"),
            "加载文案中文应保持不变");
    }

    [TestMethod]
    public void HistoryView_ReplayAndSmart_LoadOnlyWhenTabVisible()
    {
        var xaml = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "HistoryView.xaml"));
        var code = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "HistoryView.xaml.cs"));

        Assert.IsTrue(xaml.Contains("SelectedIndex=\"1\""), "默认落在应用趋势而非回放");
        Assert.IsTrue(xaml.Contains("SelectionChanged=\"OnHistoryTabSelectionChanged\""),
            "切换子页应触发按需加载");
        Assert.IsTrue(code.Contains("public async Task OnPageActivatedAsync()"),
            "进入历史页应先加载筛选元数据再查询当前子页");
        Assert.IsTrue(code.Contains("LoadSelectedTabData()"),
            "OnLoaded 与切页都应该走同一按需加载入口");

        var loadStart = code.IndexOf("private void LoadSelectedTabData()", StringComparison.Ordinal);
        Assert.IsTrue(loadStart >= 0, "应找到按需加载实现");
        var loadSection = code.Substring(loadStart, Math.Min(700, code.Length - loadStart));
        Assert.IsTrue(loadSection.Contains("vm.QueryReplay()"), "回放只在回放页可见时查询");
        Assert.IsTrue(loadSection.Contains("vm.EnsureSmartDataAsync()"), "SMART 只在 SMART 页可见时查询");
    }

    [TestMethod]
    public void MainWindow_DiskCards_LeadWithDriveTitleAndModelSubtitle()
    {
        var xaml = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "MainWindow.xaml"));
        var zh = L.LoadDictionaryForTesting(L.ZhCn);

        var overviewTitle = xaml.IndexOf("Text=\"{Binding DriveTitleText}\"", StringComparison.Ordinal);
        var overviewModel = xaml.IndexOf("Text=\"{Binding ModelText}\"", overviewTitle, StringComparison.Ordinal);
        Assert.IsTrue(overviewTitle >= 0 && overviewModel > overviewTitle && overviewModel - overviewTitle < 600,
            "概览卡片应以盘符为主标题、型号为次行");

        var diskTitle = xaml.IndexOf("Text=\"{Binding DiskTitleText}\"", StringComparison.Ordinal);
        var diskSubtitle = xaml.IndexOf("Text=\"{Binding DiskSubtitleText}\"", diskTitle, StringComparison.Ordinal);
        Assert.IsTrue(diskTitle >= 0 && diskSubtitle > diskTitle && diskSubtitle - diskTitle < 600,
            "磁盘页卡片应以盘符为主标题、型号为次行");

        Assert.IsTrue(xaml.Contains("Text=\"{loc:Tr Overview.Disks.Subtitle}\""),
            "概览/磁盘页应通过语言包键标注数据来自物理盘设备计数");
        Assert.IsTrue(zh["Overview.Disks.Subtitle"].Contains("物理盘设备读写"),
            "物理盘设备读写标注的中文文案应保持不变");
        Assert.IsTrue(xaml.Contains("Text=\"{loc:Tr Disk.Page.Subtitle}\""),
            "磁盘页副标题应通过语言包键说明盘符只是卷映射参考");
        Assert.IsTrue(zh["Disk.Page.Subtitle"].Contains("盘符只作卷映射参考"),
            "磁盘页副标题的中文文案应保持不变");
    }

    [TestMethod]
    public void MiniLineChart_ShortSpans_UseSecondResolutionTimeLabels()
    {
        var code = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Controls", "MiniLineChart.xaml.cs"));
        var formatStart = code.IndexOf("HH:mm:ss", StringComparison.Ordinal);
        Assert.IsTrue(formatStart >= 0, "60 秒窗口需要秒级时间标签");
        Assert.IsTrue(code.Contains("TotalSeconds < 120") || code.Contains("TotalSeconds <= 120"),
            "跨度小于 2 分钟时切换到秒级标签,避免同一 HH:mm 重复");
    }

    [TestMethod]
    public async Task QueryDeferredAggregates_WaitsForTrendTaskBeforeStarting()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_DeferredAgg_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var store = new HistoryStore(tempDir);
            var t = DateTime.Now.AddMinutes(-5);
            store.UpsertAppDiskMinuteStats(new[]
            {
                new AppDiskMinuteStat
                {
                    SessionId = 1, AppName = "chrome", DiskId = "D:", MinuteStart = t,
                    ReadBytes = 512, WriteBytes = 256, SampleCount = 1
                }
            });

            using var vm = new HistoryViewModel(store, action => action()) { AutoQueryEnabled = false };
            vm.TrendCaliber = TrendIoCaliber.DiskAttribution;
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var deferred = vm.QueryDeferredAggregatesAsync(gate.Task, version: 0, etwLoaded: true);

            await Task.Delay(120);
            Assert.IsFalse(vm.HasShareStatus, "趋势查询未完成前不得发起占比聚合");
            Assert.IsFalse(vm.HasAppDiskHeatmapStatus, "趋势查询未完成前不得发起热力图聚合");

            gate.SetResult();
            var timeout = DateTime.UtcNow.AddSeconds(5);
            while ((!vm.HasShareStatus || !vm.HasAppDiskHeatmapStatus) && DateTime.UtcNow < timeout)
                await Task.Delay(10);
            await deferred;

            Assert.IsTrue(vm.HasShareStatus, "趋势完成后应补查占比");
            Assert.IsTrue(vm.HasAppDiskHeatmapStatus, "趋势完成后应补查热力图");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [TestMethod]
    public void FilterPanel_GroupsWrapInsteadOfClippingRightControls()
    {
        var xaml = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "ProcessListView.xaml"));
        var start = xaml.IndexOf("按组换行", StringComparison.Ordinal);
        var end = xaml.IndexOf("</WrapPanel>", start, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && end > start, "应找到筛选面板换行区域");

        var section = xaml.Substring(start, end - start);
        Assert.IsTrue(section.Contains("<WrapPanel>"), "筛选条件应在组边界换行");
        Assert.IsTrue(section.Contains("Text=\"{loc:Tr Process.Filter.SpeedThreshold}\"")
                      && section.Contains("FilterSpeedUnit"),
            "阈值的标签、滑块、数值和单位应作为同一组");
        Assert.AreEqual("速度阈值：", L.LoadDictionaryForTesting(L.ZhCn)["Process.Filter.SpeedThreshold"],
            "阈值标签中文文案应保持不变");
    }

    [TestMethod]
    public void RankingRefreshButton_TriggersAsyncProcessSampling()
    {
        var xaml = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "ProcessListView.xaml"));
        Assert.IsTrue(xaml.Contains("RefreshProcessesNowCommand"),
            "排行页刷新应触发进程采样,而不是磁盘采样");
        Assert.IsTrue(
            xaml.Contains("Content=\"{loc:Tr Common.Refresh}\" Style=\"{StaticResource ShellButtonStyle}\" Command=\"{Binding DataContext.RefreshProcessesNowCommand"),
            "刷新按钮文案应走语言包键,命令仍绑定进程采样");
        Assert.IsFalse(xaml.Contains("Command=\"{Binding DataContext.RefreshCommand"),
            "刷新按钮不得继续绑定磁盘 RefreshCommand");
    }

    [TestMethod]
    public void HistoryCaliberButtons_ReserveSpaceBeforeWrappingDescription()
    {
        var xaml = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "HistoryView.xaml"));
        var start = xaml.IndexOf("<!-- 应用统计口径切换 -->", StringComparison.Ordinal);
        var end = xaml.IndexOf("{loc:Tr History.Trend.CaliberNote}", start, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && end > start, "应找到应用统计口径区域");

        var section = xaml.Substring(start, end - start);
        Assert.IsFalse(section.Contains("DockPanel LastChildFill=\"False\""),
            "DockPanel 左先占位会把右侧按钮推出窄窗口");
        Assert.IsTrue(section.Contains("<ColumnDefinition Width=\"*\"/>")
                      && section.Contains("<ColumnDefinition Width=\"Auto\"/>"),
            "按钮组应使用先占位的 Auto 列,说明在剩余宽度换行");
        Assert.IsTrue(section.Contains("{loc:Tr History.Trend.Caliber.Etw}"));
        Assert.IsTrue(L.LoadDictionaryForTesting(L.ZhCn)["History.Trend.Caliber.Etw"].Contains("按盘归因 · 文件层（ETW）"));
    }

    [TestMethod]
    public void MiniLineChart_HoverTooltip_MeasuresWidthAndShowsSeconds()
    {
        var code = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Controls", "MiniLineChart.xaml.cs"));
        Assert.IsTrue(code.Contains("HoverTooltip.Measure"), "悬停提示应按实际宽度限位");
        Assert.IsTrue(code.Contains("DesiredSize.Width"), "限位应使用测量后的宽度");
        Assert.IsTrue(code.Contains("dot.TextWrapping = TextWrapping.Wrap"), "窄图表内提示应可换行");
        Assert.IsTrue(code.Contains("MM-dd HH:mm:ss"), "短跨度悬停时间应显示秒");
    }

    [TestMethod]
    public void MiniLineChart_Redraw_RefreshesHoverForCurrentPointer()
    {
        var code = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Controls", "MiniLineChart.xaml.cs"));
        Assert.IsTrue(code.Contains("RefreshHoverAfterRedraw();"),
            "重绘后必须刷新悬停提示,不能保留上一轮读数");
        Assert.IsTrue(code.Contains("Mouse.GetPosition(ChartCanvas)"),
            "刷新应使用当前鼠标位置重新命中");
    }

    /// <summary>
    /// H-20:缺口占位必须为 (NaN, NaN) 而不是 (0, 0),
    /// 否则悬停判定会把 0.0 当作有效坐标,十字线与圆点漂移到左上角且不回退其他序列。
    /// </summary>
    [TestMethod]
    public void MiniLineChart_GapPoints_AreNaN_AndHoverAnchorSkipsToNextSeries()
    {
        var code = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Controls", "MiniLineChart.xaml.cs"));
        Assert.IsTrue(code.Contains("ptsCache.Add(new Point(double.NaN, double.NaN))"),
            "缺口占位应存 (NaN, NaN),不得存 (0, 0) 让悬停误判为有效点");
        Assert.IsFalse(code.Contains("ptsCache.Add(new Point(0, 0))"),
            "缺口不得再以 (0, 0) 占位");

        var hoverStart = code.IndexOf("private void ShowHover", StringComparison.Ordinal);
        Assert.IsTrue(hoverStart >= 0, "应找到 ShowHover 实现");
        var hoverSection = code.Substring(hoverStart, Math.Min(2400, code.Length - hoverStart));
        Assert.IsTrue(hoverSection.Contains("FindSeriesAnchor(r.ReadPts, r.WritePts, idx)"),
            "竖线定位应优先首序列、首序列缺口时继续遍历后续序列找有效点");
        Assert.IsTrue(hoverSection.Contains("double lineX = w / 2;")
                      && hoverSection.Contains("lineX = Math.Clamp(lineX, 0, w);"),
            "全部序列该点均为缺口时竖线应回退到中线并钳制在绘图宽度内");
        Assert.IsTrue(hoverSection.Contains("else HoverHLine.Opacity = 0;"),
            "十字横线无有效 Y 时应隐藏而不是停留在旧位置");
        Assert.IsTrue(code.Contains("!double.IsNaN(pts[idx].X) && !double.IsNaN(pts[idx].Y)"),
            "IsValidPoint 应同时排除 X/Y 任一 NaN 的缺口占位点");

        var gap = new Point(double.NaN, double.NaN);
        var valid = new Point(120, 40);
        var r0 = new List<Point> { gap };
        Assert.IsFalse(MiniLineChart.IsValidPoint(r0, 0), "NaN 占位点必须判为缺口");
        Assert.IsFalse(MiniLineChart.IsValidPoint(r0, 1), "越界索引应判为无效点");
        Assert.IsNull(MiniLineChart.FindSeriesAnchor(r0, r0, 0),
            "该序列在此索引全为缺口时不得返回 (0,0) 之类的虚假锚点");

        var r1Read = new List<Point> { gap };
        var r1Write = new List<Point> { valid };
        var fallback = MiniLineChart.FindSeriesAnchor(r1Read, r1Write, 0);
        Assert.IsTrue(fallback.HasValue, "读点为缺口时应回退到写点");
        Assert.AreEqual(valid, fallback.Value);

        var readAnchor = MiniLineChart.FindSeriesAnchor(new List<Point> { valid }, new List<Point>(), 0);
        Assert.IsTrue(readAnchor.HasValue, "读点有效时应优先取读点");
        Assert.AreEqual(valid, readAnchor.Value);

        Assert.IsNull(MiniLineChart.FindSeriesAnchor(new List<Point>(), new List<Point>(), 0),
            "越界索引应返回 null 而不是抛出异常");
    }

    [TestMethod]
    public void OverviewPeakColumn_AutomaticallyFitsValueAndUnitInCardHeader()
    {
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var window = XDocument.Load(FindRepoFile("src", "DiskIoStats", "Views", "MainWindow.xaml"));
        var peak = window.Descendants(wpf + "TextBlock").Single(text =>
            ((string?)text.Attribute("Text"))?.StartsWith("{Binding MaxValue, ElementName=MiniChart,", StringComparison.Ordinal) == true);
        var header = peak.Ancestors(wpf + "Grid").First();
        var legend = peak.Ancestors().Single(ancestor => ancestor.Parent == header);
        var columnIndex = (int?)legend.Attribute("Grid.Column") ?? 0;
        var column = header.Element(wpf + "Grid.ColumnDefinitions")!.Elements(wpf + "ColumnDefinition").ElementAt(columnIndex);

        Assert.AreEqual("Auto", (string?)column.Attribute("Width"), "峰值列应按数值和单位测量宽度");
        Assert.IsNull(column.Attribute("MaxWidth"), "峰值列不应因固定上限裁掉速率单位");
    }

    [TestMethod]
    public async Task QueryDeferredAggregates_ProcessCaliber_SkipsEtwOnlyAggregates()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_DeferredSkip_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var store = new HistoryStore(tempDir);
            using var vm = new HistoryViewModel(store, action => action()) { AutoQueryEnabled = false };

            await vm.QueryDeferredAggregatesAsync(Task.CompletedTask, version: 0, etwLoaded: false);

            Assert.IsFalse(vm.HasShareStatus, "进程口径不应查询占比聚合");
            Assert.IsFalse(vm.HasAppDiskHeatmapStatus, "进程口径不应查询热力图聚合");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [TestMethod]
    public async Task SwitchingToEtwCaliber_LoadsEtwTrendOnDemand()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_EtwLazy_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var store = new HistoryStore(tempDir);
            var t = DateTime.Now.AddMinutes(-5);
            store.UpsertAppDiskMinuteStats(new[]
            {
                new AppDiskMinuteStat
                {
                    SessionId = 1, AppName = "chrome", DiskId = "C:", MinuteStart = t,
                    ReadBytes = 4096, WriteBytes = 2048, SampleCount = 1
                }
            });

            using var vm = new HistoryViewModel(store, action => action()) { AutoQueryEnabled = false };
            vm.SelectedApp = HistoryFilterKeys.AllApps;
            var from = DateTime.Now.AddHours(-1);
            var to = DateTime.Now;
            await vm.QueryTrendAsync(null, null, from, to);

            Assert.IsFalse(vm.HasEtwTrendData, "进程口径查询不应预查 ETW");

            vm.TrendCaliber = TrendIoCaliber.DiskAttribution;
            var timeout = DateTime.UtcNow.AddSeconds(5);
            while ((vm.IsQueryingTrend || !vm.HasEtwTrendData || !vm.HasShareStatus || !vm.HasAppDiskHeatmapStatus)
                   && DateTime.UtcNow < timeout)
            {
                await Task.Delay(10);
            }

            Assert.IsTrue(vm.HasEtwTrendData, "切换按盘归因应按需加载 ETW 趋势");
            Assert.IsTrue(vm.TrendReadSeries.Any(v => v > 0), "按盘归因曲线应显示 ETW 数据");
            Assert.IsTrue(vm.HasShareStatus, "切换后应补查占比条");
            Assert.IsTrue(vm.HasAppDiskHeatmapStatus, "切换后应补查热力图");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [TestMethod]
    public async Task FirstActivation_RefreshesDefaultRange_ThenKeepsUserSelection()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_FirstActivation_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var store = new HistoryStore(tempDir);
            using var vm = new HistoryViewModel(store, action => action()) { AutoQueryEnabled = false };
            var startupTo = vm.TrendTo;

            await Task.Delay(50);
            await vm.ActivatePageAsync();

            Assert.IsTrue(vm.TrendTo > startupTo, "首次激活应以当时时间刷新默认区间截止");
            Assert.IsTrue((DateTime.Now - vm.TrendTo).TotalSeconds < 10,
                "默认区间截止应与进入历史页的时间接近");
            Assert.AreEqual(HistoryFilterKeys.AllApps, vm.SelectedApp);

            var customFrom = DateTime.Today.AddDays(-3);
            var customTo = DateTime.Today.AddDays(-2);
            vm.TrendFrom = customFrom;
            vm.TrendTo = customTo;
            await vm.ActivatePageAsync();

            Assert.AreEqual(customFrom, vm.TrendFrom, "后续激活应保留用户选择的范围");
            Assert.AreEqual(customTo, vm.TrendTo, "后续激活应保留用户选择的范围");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// 返工回归:视图层不得再把中文展示文案当逻辑值使用——
    /// 「返回全部应用」必须传哨兵键,方向着色必须比对枚举,Tab 识别必须按稳定 ASCII Tag。
    /// </summary>
    [TestMethod]
    public void Views_DoNotUseChineseDisplayTextAsLogicValues()
    {
        var historyXaml = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "HistoryView.xaml"));
        var historyCode = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "HistoryView.xaml.cs"));
        var mainXaml = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "MainWindow.xaml"));

        Assert.IsFalse(historyXaml.Contains("CommandParameter=\"全部应用\""),
            "「返回全部应用」按钮不得传中文展示文案,否则会按名为\"全部应用\"的应用查询");
        Assert.IsTrue(historyXaml.Contains("CommandParameter=\"{x:Static models:HistoryFilterKeys.AllApps}\""),
            "「返回全部应用」按钮必须传 HistoryFilterKeys.AllApps 哨兵键");

        foreach (var (name, xaml) in new[] { ("HistoryView.xaml", historyXaml), ("MainWindow.xaml", mainXaml) })
        {
            Assert.IsFalse(xaml.Contains("Binding=\"{Binding DirectionText}\" Value=\"写入\""),
                $"{name} 方向触发器不得比对 DirectionText 中文文案");
            Assert.IsFalse(xaml.Contains("Binding=\"{Binding DirectionText}\" Value=\"读取\""),
                $"{name} 方向触发器不得比对 DirectionText 中文文案");
            Assert.IsTrue(xaml.Contains("Binding=\"{Binding Direction}\" Value=\"{x:Static anomaly:AnomalyDirection.Write}\""),
                $"{name} 方向触发器应比对 AnomalyDirection 枚举");
        }

        Assert.IsFalse(historyCode.Contains("Contains(\"回放\")"), "Tab 识别不得依赖中文 Header");
        Assert.IsFalse(historyCode.Contains("Contains(\"应用趋势\")"), "Tab 识别不得依赖中文 Header");
        Assert.IsFalse(historyCode.Contains("Contains(\"SMART\")"), "Tab 识别不得依赖 SMART Header 片段");
        Assert.IsFalse(historyCode.Contains("Header: string"), "Tab 识别不得再读取 Header 展示文案");
        Assert.IsFalse(historyCode.Contains("tab.Header"), "Tab 识别不得再读取 Header 展示文案");

        foreach (var key in new[]
                 {
                     HistoryTabKeys.Replay,
                     HistoryTabKeys.Trend,
                     HistoryTabKeys.Anomalies,
                     HistoryTabKeys.Reports,
                     HistoryTabKeys.Smart
                 })
        {
            Assert.IsTrue(key.All(char.IsAscii), $"Tab Key 必须是 ASCII: {key}");
            Assert.IsTrue(historyXaml.Contains($"Tag=\"{key}\""), $"历史页 TabItem 应带稳定 ASCII Tag={key}");
        }

        Assert.IsTrue(historyCode.Contains("HistoryTabKeys.Replay"), "按需加载应按 Tag 常量识别回放页");
        Assert.IsTrue(historyCode.Contains("HistoryTabKeys.Trend"), "默认落地页应按 Tag 常量识别应用趋势页");
        Assert.IsTrue(historyCode.Contains("HistoryTabKeys.Smart"), "按需加载与托盘入口应按 Tag 常量识别 SMART 页");
    }

    [TestMethod]
    public void MiniLineChart_FiltersNonFiniteValuesFromExtremaAndSegments()
    {
        var code = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Controls", "MiniLineChart.xaml.cs"));
        Assert.IsTrue(code.Contains("double.IsFinite"), "极值/有效值判定应统一用 double.IsFinite 过滤 ±Infinity");

        var list = new List<double> { 10, double.PositiveInfinity, double.NaN, double.NegativeInfinity, 20 };
        var indices = Enumerable.Range(0, list.Count).ToList();
        var starts = MiniLineChart.ComputeSegmentStarts(list, indices);

        CollectionAssert.AreEqual(new[] { 0, 4 }, starts,
            "±Infinity 应与 NaN 一样视为缺口,线段只能从有效有限值重新起段");
        Assert.IsFalse(MiniLineChart.IsValidPoint(new List<Point> { new(double.PositiveInfinity, 1) }, 0),
            "Infinity 坐标不得判为有效悬停点");
        Assert.AreEqual("—", MiniLineChart.FormatSpeed(double.PositiveInfinity),
            "Infinity 速率不得渲染成异常字符串");
        Assert.AreEqual("—", MiniLineChart.FormatSpeed(double.NegativeInfinity),
            "负 Infinity 速率不得渲染成异常字符串");
    }

    [TestMethod]
    public void HistoryView_ThemeRefreshTargetsNamedHeatmapLegendAndDeltaTextBlocks()
    {
        var xaml = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "HistoryView.xaml"));
        var code = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "HistoryView.xaml.cs"));

        Assert.IsTrue(xaml.Contains("x:Name=\"DailyHeatmapItems\""), "日报小时热力图 ItemsControl 应命名以便主题切换刷新");
        Assert.IsTrue(xaml.Contains("x:Name=\"TrendLegendItems\""), "趋势图例 ItemsControl 应命名以便主题切换刷新");
        foreach (var name in new[]
                 {
                     "AnomalyCountDeltaTextBlock", "AnomalyPeakDeltaTextBlock",
                     "ReportReadDeltaTextBlock", "ReportWriteDeltaTextBlock", "ReportAnomalyDeltaTextBlock"
                 })
        {
            Assert.IsTrue(xaml.Contains($"x:Name=\"{name}\""), $"环比前景 TextBlock 应命名: {name}");
        }

        var themeStart = code.IndexOf("private void OnThemeChanged", StringComparison.Ordinal);
        Assert.IsTrue(themeStart >= 0, "应找到 OnThemeChanged 实现");
        var themeSection = code.Substring(themeStart, Math.Min(1600, code.Length - themeStart));
        Assert.IsTrue(themeSection.Contains("DailyHeatmapItems.Items.Refresh()"), "主题切换应刷新日报热力图");
        Assert.IsTrue(themeSection.Contains("TrendLegendItems.Items.Refresh()"), "主题切换应刷新趋势图例");
        Assert.IsTrue(themeSection.Contains("GetBindingExpression(TextBlock.ForegroundProperty)?.UpdateTarget()"),
            "主题切换应强制重算环比前景绑定");
    }

    // ===== P2R-M10:ResponsiveCardPanel 行高缓存失效回归 =====

    [TestMethod]
    public void ResponsiveCardPanel_CollapsedChildToggle_SameWidth_DoesNotReuseStaleRowHeights()
    {
        RunOnStaThread(() =>
        {
            var panel = new ResponsiveCardPanel
            {
                MinColumnWidth = 100,
                MaxColumns = 2,
                ColumnGap = 10,
                RowGap = 10
            };
            var first = new Border { Height = 50 };
            var second = new Border { Height = 80 };
            var third = new Border { Height = 120 };
            panel.Children.Add(first);
            panel.Children.Add(second);
            panel.Children.Add(third);

            panel.Measure(new Size(210, double.PositiveInfinity));
            panel.Arrange(new Rect(0, 0, 210, 210));
            Assert.AreEqual(210d, panel.DesiredSize.Height, 0.01, "初始 2 列 2 行:80 + 120 + 10 间距 = 210");

            // 折叠中间项后同宽直接 Arrange:可见项变为 2(2 列 1 行),行高应为剩余两项最大值 120,
            // 不得复用旧缓存 [80, 120] 的首行 80。
            second.Visibility = Visibility.Collapsed;
            panel.InvalidateArrange();
            panel.Arrange(new Rect(0, 0, 210, 120));

            // Border 显式指定了 Height=50,WPF ArrangeCore 会把 RenderSize.Height 夹在 50;
            // 直接断言布局槽高度(LayoutSlot.Height)才能验证面板 ArrangeOverride 传入的真实行高。
            Assert.AreEqual(120d, LayoutInformation.GetLayoutSlot(first).Height, 0.01,
                "同宽折叠后应刷新为 1 行且行高 120,不得复用旧首行 80");
            Assert.AreEqual(120d, LayoutInformation.GetLayoutSlot(third).Height, 0.01,
                "同宽折叠后两项应在同一行且行高一致");
            Assert.AreEqual(100d, LayoutInformation.GetLayoutSlot(first).Width, 0.01);
            Assert.AreEqual(100d, LayoutInformation.GetLayoutSlot(third).Width, 0.01);
        });
    }

    [TestMethod]
    public void ResponsiveCardPanel_ArrangeWidthDiffersFromMeasure_RemeasuresRowsWithNewWidth()
    {
        RunOnStaThread(() =>
        {
            var panel = new ResponsiveCardPanel
            {
                MinColumnWidth = 100,
                MaxColumns = 2,
                ColumnGap = 10,
                RowGap = 10
            };
            var first = new WidthAwareElement(0.5);
            var second = new WidthAwareElement(0.3);
            panel.Children.Add(first);
            panel.Children.Add(second);

            panel.Measure(new Size(210, double.PositiveInfinity));
            // 2 列,itemWidth=100 → 行高 max(50, 30) = 50
            Assert.AreEqual(50d, panel.DesiredSize.Height, 0.01);

            // 宽度变为 250(仍 2 列,itemWidth=120):必须按新宽度重测行高 max(60, 36)=60,
            // 不能沿用旧 DesiredSize 推出的 50。
            panel.InvalidateArrange();
            panel.Arrange(new Rect(0, 0, 250, 60));
            Assert.AreEqual(120d, first.LastMeasuredWidth, 0.01, "列宽变化后应按新列宽重新 Measure");
            Assert.AreEqual(120d, second.LastMeasuredWidth, 0.01);
            Assert.AreEqual(60d, first.RenderSize.Height, 0.01, "行高应按新宽度重算为 60");
            Assert.AreEqual(60d, second.RenderSize.Height, 0.01);

            // 宽度缩小到 170:ResponsiveCardPanel 为 sealed 且 WPF ArrangeCore 默认会把小于
            // DesiredSize.Width(210) 的 finalRect 抬高回 210,因此通过反射直接向 ArrangeOverride
            // 传入 170(模拟容器裁剪/MaxWidth 场景),验证其退化为 1 列并重测为 85 / 51。
            var singleColumnPanel = new ResponsiveCardPanel
            {
                MinColumnWidth = 100,
                MaxColumns = 2,
                ColumnGap = 10,
                RowGap = 10
            };
            var singleFirst = new WidthAwareElement(0.5);
            var singleSecond = new WidthAwareElement(0.3);
            singleColumnPanel.Children.Add(singleFirst);
            singleColumnPanel.Children.Add(singleSecond);
            singleColumnPanel.Measure(new Size(210, double.PositiveInfinity));
            var arrangeOverride = typeof(ResponsiveCardPanel).GetMethod(
                "ArrangeOverride",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(arrangeOverride);
            arrangeOverride.Invoke(singleColumnPanel, new object[] { new Size(170, 146) });
            Assert.AreEqual(170d, singleFirst.LastMeasuredWidth, 0.01);
            Assert.AreEqual(170d, singleSecond.LastMeasuredWidth, 0.01);
            Assert.AreEqual(85d, singleFirst.RenderSize.Height, 0.01, "单列首行高度应为 85");
            Assert.AreEqual(51d, singleSecond.RenderSize.Height, 0.01, "单列第二行高度应为 51");
        });
    }

    private sealed class WidthAwareElement : FrameworkElement
    {
        private readonly double _heightRatio;

        public WidthAwareElement(double heightRatio) => _heightRatio = heightRatio;

        public double LastMeasuredWidth { get; private set; } = double.NaN;

        protected override Size MeasureOverride(Size availableSize)
        {
            var width = double.IsInfinity(availableSize.Width) ? 0d : availableSize.Width;
            LastMeasuredWidth = width;
            return new Size(width, width * _heightRatio);
        }
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
        {
            ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    private static string FindRepoFile(params string[] relativeParts)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            var candidate = Path.Combine(new[] { dir }.Concat(relativeParts).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir);
        }

        throw new FileNotFoundException($"Cannot find {Path.Combine(relativeParts)}");
    }
}
