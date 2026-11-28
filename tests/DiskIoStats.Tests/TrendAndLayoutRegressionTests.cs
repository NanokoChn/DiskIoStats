using System.Xml.Linq;
using DiskIoStats.History;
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
        Assert.IsTrue(section.Contains("Text=\"应用排行（进程 I/O）\""),
            "标题独占第一行,不参与工具行挤压");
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

        Assert.IsTrue(xaml.Contains("Content=\"ETW写卷\" Tag=\"ETW写卷\""),
            "60 DIP 列宽下标题应缩为 ETW写卷,且 Tag 保持一致避免排序时被长名回填裁切");
        Assert.IsTrue(xaml.Contains("Content=\"ETW读卷\" Tag=\"ETW读卷\""),
            "60 DIP 列宽下标题应缩为 ETW读卷,且 Tag 保持一致避免排序时被长名回填裁切");
        Assert.IsTrue(xaml.Contains("ToolTip=\"文件请求写入字节最多的目标卷（ETW，高级精准定位）\""),
            "短标题必须保留完整含义的提示");
        Assert.IsTrue(code.Contains("_columnWidths.TryAdd(ActualWriteDriveColumn, 60)"),
            "ETW 写卷列宽保持 60 DIP");
        Assert.IsTrue(code.Contains("_columnWidths.TryAdd(ActualReadDriveColumn, 60)"),
            "ETW 读卷列宽保持 60 DIP");
    }

    [TestMethod]
    public void ProcessListView_DetailTrendChart_UsesAxesTimestampsAndUnit()
    {
        var xaml = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "ProcessListView.xaml"));
        var start = xaml.IndexOf("最近 60 秒（进程 I/O）", StringComparison.Ordinal);
        var end = xaml.IndexOf("<!-- 5. 累计数据", start, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && end > start, "应找到应用详情趋势图区域");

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
        Assert.IsTrue(section.Contains("正在加载历史数据"), "应给出明确的加载文案");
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

        var overviewTitle = xaml.IndexOf("Text=\"{Binding DriveTitleText}\"", StringComparison.Ordinal);
        var overviewModel = xaml.IndexOf("Text=\"{Binding ModelText}\"", overviewTitle, StringComparison.Ordinal);
        Assert.IsTrue(overviewTitle >= 0 && overviewModel > overviewTitle && overviewModel - overviewTitle < 600,
            "概览卡片应以盘符为主标题、型号为次行");

        var diskTitle = xaml.IndexOf("Text=\"{Binding DiskTitleText}\"", StringComparison.Ordinal);
        var diskSubtitle = xaml.IndexOf("Text=\"{Binding DiskSubtitleText}\"", diskTitle, StringComparison.Ordinal);
        Assert.IsTrue(diskTitle >= 0 && diskSubtitle > diskTitle && diskSubtitle - diskTitle < 600,
            "磁盘页卡片应以盘符为主标题、型号为次行");

        Assert.IsTrue(xaml.Contains("物理盘设备读写"),
            "概览/磁盘页应标注数据来自物理盘设备计数");
        Assert.IsTrue(xaml.Contains("盘符只作卷映射参考"),
            "磁盘页副标题应说明盘符只是卷映射参考");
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
        Assert.IsTrue(section.Contains("速度阈值：") && section.Contains("FilterSpeedUnit"),
            "阈值的标签、滑块、数值和单位应作为同一组");
    }

    [TestMethod]
    public void RankingRefreshButton_TriggersAsyncProcessSampling()
    {
        var xaml = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "ProcessListView.xaml"));
        Assert.IsTrue(xaml.Contains("RefreshProcessesNowCommand"),
            "排行页刷新应触发进程采样,而不是磁盘采样");
        Assert.IsFalse(xaml.Contains("Content=\"刷新\" Style=\"{StaticResource ShellButtonStyle}\" Command=\"{Binding DataContext.RefreshCommand"),
            "刷新按钮不得继续绑定磁盘 RefreshCommand");
    }

    [TestMethod]
    public void HistoryCaliberButtons_ReserveSpaceBeforeWrappingDescription()
    {
        var xaml = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "HistoryView.xaml"));
        var start = xaml.IndexOf("应用统计口径", StringComparison.Ordinal);
        var end = xaml.IndexOf("读写占比与应用×盘热力图", start, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && end > start, "应找到应用统计口径区域");

        var section = xaml.Substring(start, end - start);
        Assert.IsFalse(section.Contains("DockPanel LastChildFill=\"False\""),
            "DockPanel 左先占位会把右侧按钮推出窄窗口");
        Assert.IsTrue(section.Contains("<ColumnDefinition Width=\"*\"/>")
                      && section.Contains("<ColumnDefinition Width=\"Auto\"/>"),
            "按钮组应使用先占位的 Auto 列,说明在剩余宽度换行");
        Assert.IsTrue(section.Contains("按盘归因 · 文件层（ETW）"));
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
            vm.SelectedApp = "全部应用";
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
            Assert.AreEqual("全部应用", vm.SelectedApp);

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
