using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using DiskIoStats.Controls;
using DiskIoStats.History;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

/// <summary>
/// SMART Phase 2 Task 6:应用占比条(AppContributionSegment 归一化 / Top 10 + "其余已归属"合并 /
/// 盘筛选 / 空态标志 / AppContributionBar 数据契约:Ratio 0-1 不越界、ColorKey 解析、分段宽度)。
/// 依赖 HistoryStoreTests.AssemblyInit 已注册 SQLitePCL native provider。
/// </summary>
[TestClass]
public class SmartPhase2ShareBarTests
{
    // ============== BuildShareSegments:归一化与合并语义 ==============

    [TestMethod]
    public void BuildShareSegments_RatiosNormalizedTo01_SumToOne()
    {
        var rows = new[]
        {
            new AppDiskShare { AppName = "A", TotalBytes = 100 },
            new AppDiskShare { AppName = "B", TotalBytes = 300 },
            new AppDiskShare { AppName = "C", TotalBytes = 600 },
        };
        var segments = HistoryViewModel.BuildShareSegments(rows);

        Assert.AreEqual(3, segments.Count);
        // 装配按总量降序:先 C(0.6) 后 B(0.3) 再 A(0.1)
        Assert.AreEqual(0.6, segments[0].Ratio, 1e-9, "C=600/1000 → 0.6");
        Assert.AreEqual(0.3, segments[1].Ratio, 1e-9, "B=300/1000 → 0.3");
        Assert.AreEqual(0.1, segments[2].Ratio, 1e-9, "A=100/1000 → 0.1");
        foreach (var s in segments)
        {
            Assert.IsTrue(s.Ratio >= 0 && s.Ratio <= 1, $"Ratio 必须在 [0,1],实际 {s.Ratio}");
        }
        Assert.AreEqual(1.0, segments.Sum(s => s.Ratio), 1e-9, "各段比例之和应为 1(归一 0-1)");
    }

    [TestMethod]
    public void BuildShareSegments_PercentText_FormatsOneDecimal()
    {
        var rows = new[]
        {
            new AppDiskShare { AppName = "A", TotalBytes = 234 },
            new AppDiskShare { AppName = "B", TotalBytes = 766 },
        };
        var segments = HistoryViewModel.BuildShareSegments(rows);
        // 装配按总量降序:B(766) 在前
        Assert.AreEqual("76.6%", segments[0].PercentText, "0.766 → 76.6%");
        Assert.AreEqual("23.4%", segments[1].PercentText, "0.234 → 23.4%");
    }

    [TestMethod]
    public void BuildShareSegments_Top10PlusRest_MergesRemainingAttributedApps()
    {
        // 12 个已归属应用:前 10 名单独成段,后 2 名合并为 "其余已归属"(只合并真实返回行)
        var rows = new List<AppDiskShare>();
        for (var i = 1; i <= 12; i++)
        {
            rows.Add(new AppDiskShare { AppName = $"App{i:D2}", TotalBytes = 1000 - i * 10 });
        }
        var segments = HistoryViewModel.BuildShareSegments(rows);

        Assert.AreEqual(11, segments.Count, "Top 10 + 1 个'其余已归属'合并段");
        Assert.AreEqual("App01", segments[0].Name, "总量最大者排第一");
        Assert.AreEqual("App10", segments[9].Name, "第 10 名单独成段");
        Assert.AreEqual("其余已归属", segments[10].Name, "第 11/12 名合并为'其余已归属'");
        Assert.AreEqual(rows[10].TotalBytes + rows[11].TotalBytes, segments[10].Bytes,
            "'其余已归属'字节 = 其余真实返回行之和,不虚构字节");
        Assert.AreEqual(1.0, segments.Sum(s => s.Ratio), 1e-9, "合并后仍归一 0-1");
        Assert.IsTrue(segments.All(s => s.Bytes > 0), "所有段字节必须为正(全 0 段不生成)");
    }

    [TestMethod]
    public void BuildShareSegments_OrdersByTotalDesc_ThenName()
    {
        var rows = new[]
        {
            new AppDiskShare { AppName = "Zebra", TotalBytes = 50 },
            new AppDiskShare { AppName = "Alpha", TotalBytes = 50 },
            new AppDiskShare { AppName = "Beta", TotalBytes = 200 },
        };
        var segments = HistoryViewModel.BuildShareSegments(rows);
        CollectionAssert.AreEqual(new[] { "Beta", "Alpha", "Zebra" },
            segments.Select(s => s.Name).ToList(),
            "按总量降序,同量按应用名升序(确定性)");
    }

    [TestMethod]
    public void BuildShareSegments_ColorKeys_ByRankAndRestUsesShareRest()
    {
        var rows = new List<AppDiskShare>();
        for (var i = 1; i <= 12; i++)
        {
            rows.Add(new AppDiskShare { AppName = $"App{i:D2}", TotalBytes = 1200 - i * 10 });
        }
        var segments = HistoryViewModel.BuildShareSegments(rows);

        Assert.AreEqual("SharePalette1Brush", segments[0].ColorKey);
        Assert.AreEqual("SharePalette10Brush", segments[9].ColorKey, "第 10 名用调色板第 10 色");
        Assert.AreEqual("ShareRestBrush", segments[10].ColorKey, "'其余已归属'用灰");
        Assert.AreEqual("SharePalette4Brush", HistoryViewModel.SharePaletteKey(3), "索引 0 基 → 键 1 基");
    }

    [TestMethod]
    public void BuildShareSegments_EmptyOrAllZero_ReturnsEmpty()
    {
        Assert.AreEqual(0, HistoryViewModel.BuildShareSegments(null!).Count);
        Assert.AreEqual(0, HistoryViewModel.BuildShareSegments(Array.Empty<AppDiskShare>()).Count);
        Assert.AreEqual(0, HistoryViewModel.BuildShareSegments(new[]
        {
            new AppDiskShare { AppName = "A", TotalBytes = 0 },
            new AppDiskShare { AppName = "B", TotalBytes = 0 },
        }).Count, "全 0 返回空列表 → 调用方显示空态,不显示全零占比条");
    }

    // ============== VM:盘筛选 / 空态标志(真实 HistoryStore) ==============

    private string _tempDir = string.Empty;
    private HistoryStore? _store;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "DiskIoStats_ShareBar_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { _store?.Dispose(); } catch { }
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 文件锁定等 */ }
    }

    private HistoryViewModel CreateVm()
    {
        _store?.Dispose();
        _store = new HistoryStore(_tempDir);
        var vm = new HistoryViewModel(_store, action => action());
        vm.AutoQueryEnabled = false;
        return vm;
    }

    private static void WriteAppDisk(HistoryStore store, string app, string disk, long bytes, DateTime minute)
    {
        store.UpsertAppDiskMinuteStats(new[]
        {
            new AppDiskMinuteStat
            {
                SessionId = 1, AppName = app, DiskId = disk, MinuteStart = minute,
                ReadBytes = bytes / 2, WriteBytes = bytes - bytes / 2, SampleCount = 1
            }
        });
    }

    [TestMethod]
    public async Task QueryAppSharesAsync_DiskFilter_OnlyThatDiskAppear()
    {
        var vm = CreateVm();
        var minute = new DateTime(2026, 8, 8, 10, 0, 0);
        WriteAppDisk(_store!, "A", "C:", 100, minute);
        WriteAppDisk(_store!, "B", "D:", 200, minute);
        WriteAppDisk(_store!, "A", "D:", 300, minute);

        await vm.QueryAppSharesAsync(minute.AddMinutes(-5), minute.AddMinutes(5), "C:");
        Assert.IsTrue(vm.HasShareData);
        CollectionAssert.AreEqual(new[] { "A" }, vm.ShareSegments.Select(s => s.Name).ToList(),
            "盘筛选 C: 只应出现 C: 上的应用");
        Assert.AreEqual("100.0%", vm.ShareSegments[0].PercentText, "C: 上只有 A,占 100%");

        await vm.QueryAppSharesAsync(minute.AddMinutes(-5), minute.AddMinutes(5), "D:");
        CollectionAssert.AreEqual(new[] { "A", "B" }, vm.ShareSegments.Select(s => s.Name).ToList(),
            "盘筛选 D: 应出现 D: 上的 A/B");
        Assert.AreEqual(0.6, vm.ShareSegments[0].Ratio, 1e-9, "A 在 D: 上 300/500 = 0.6");
    }

    [TestMethod]
    public async Task QueryAppSharesAsync_AllDisks_IncludesAll()
    {
        var vm = CreateVm();
        var minute = new DateTime(2026, 8, 8, 10, 0, 0);
        WriteAppDisk(_store!, "A", "C:", 100, minute);
        WriteAppDisk(_store!, "B", "D:", 200, minute);

        await vm.QueryAppSharesAsync(minute.AddMinutes(-5), minute.AddMinutes(5), diskId: null);
        CollectionAssert.AreEqual(new[] { "B", "A" }, vm.ShareSegments.Select(s => s.Name).ToList(),
            "不筛选时按总量降序聚合全部盘");
        Assert.AreEqual(1.0, vm.ShareSegments.Sum(s => s.Ratio), 1e-9);
    }

    [TestMethod]
    public async Task QueryAppSharesAsync_NoData_SetsEmptyStateFlag()
    {
        var vm = CreateVm();
        var from = new DateTime(2026, 8, 8, 10, 0, 0);
        await vm.QueryAppSharesAsync(from, from.AddHours(1), diskId: null);

        Assert.IsFalse(vm.HasShareData, "无 app_disk 行 → 空态标志");
        Assert.AreEqual(0, vm.ShareSegments.Count, "不产生全零占比条");
        Assert.IsTrue(vm.HasShareStatus);
        Assert.IsTrue(vm.ShareStatusText.Contains("高级精准定位") && vm.ShareStatusText.Contains("文件读写"),
            $"空态文案应说明如何产生数据,实际: {vm.ShareStatusText}");
    }

    [TestMethod]
    public void RefreshShareDisks_PopulatesOptions_PreservesValidSelection()
    {
        var vm = CreateVm();
        vm.SelectedShareDisk = "C:";
        // 无任何已知盘(anomaly_events 为空)时回落 "全部磁盘"
        vm.RefreshShareDisks();
        Assert.IsTrue(vm.ShareDiskOptions.Any(o => o.Key == HistoryFilterKeys.AllDisks));
        Assert.AreEqual(HistoryFilterKeys.AllDisks, vm.SelectedShareDisk, "无盘列表时回落'全部磁盘'哨兵");
    }

    // ============== AppContributionBar 数据契约(纯函数) ==============

    [TestMethod]
    public void ComputeSegmentWidths_SumFillsUsableWidth()
    {
        // 三段,可用宽 100,间隙 1:宽度之和 = 100 - 1×(3-1) = 98
        var widths = AppContributionBar.ComputeSegmentWidths(new[] { 0.5, 0.3, 0.2 }, 100, 1.0);
        Assert.AreEqual(3, widths.Length);
        Assert.AreEqual(98.0, widths.Sum(), 1e-9, "宽度之和恰好填满可用宽(含尾差补偿)");
        Assert.IsTrue(widths.All(w => w >= 0), "宽度不得为负");
        Assert.IsTrue(widths[0] > widths[1] && widths[1] > widths[2], "比例大的段宽度更大");
    }

    [TestMethod]
    public void ComputeSegmentWidths_OutOfRangeRatios_Clamped()
    {
        // Ratio 越界(负值/超大)防御性归一:总和按实际和,负值按 0
        var widths = AppContributionBar.ComputeSegmentWidths(new[] { -5.0, 2.0, 2.0 }, 100, 1.0);
        Assert.AreEqual(0.0, widths[0], "负 Ratio 按 0 处理");
        Assert.AreEqual(98.0, widths.Sum(), 1e-9, "仍填满可用宽");
        Assert.IsTrue(widths.All(w => w >= 0));
    }

    [TestMethod]
    public void ComputeSegmentWidths_AllZeroOrEmpty_ReturnsZeros()
    {
        CollectionAssert.AreEqual(new double[] { 0, 0 }, AppContributionBar.ComputeSegmentWidths(new[] { 0.0, 0.0 }, 100, 1.0));
        Assert.AreEqual(0, AppContributionBar.ComputeSegmentWidths(Array.Empty<double>(), 100, 1.0).Length);
        CollectionAssert.AreEqual(new double[] { 0 }, AppContributionBar.ComputeSegmentWidths(new[] { 0.5 }, 0, 1.0),
            "可用宽 ≤ 0 时所有宽度为 0(布局未就绪,不抛异常)");
    }

    [TestMethod]
    public void ComputeSegmentWidths_SingleSegment_FillsUsable()
    {
        var widths = AppContributionBar.ComputeSegmentWidths(new[] { 1.0 }, 100, 1.0);
        Assert.AreEqual(100.0, widths[0], 1e-9, "单段无间隙,宽度 = 可用宽");
    }

    // ============== AppContributionBar 控件(STA 渲染) ==============

    [TestMethod]
    public void AppContributionBar_Segments_ProduceRectanglesWithExpectedWidths()
    {
        RunOnStaThread(() =>
        {
            var bar = new AppContributionBar { Width = 320 };
            bar.Segments = new[]
            {
                new AppContributionSegment("A", 100, 0.25, "SharePalette1Brush", "25.0%"),
                new AppContributionSegment("B", 300, 0.75, "SharePalette2Brush", "75.0%"),
            };
            bar.Measure(new Size(320, 60));
            bar.Arrange(new Rect(0, 0, 320, 60));
            // 裸 STA 线程(无 Dispatcher 泵送)下布局被延迟到显式 UpdateLayout 才执行
            bar.UpdateLayout();

            Assert.AreEqual(Visibility.Visible, bar.Visibility, "有数据时应可见");
            Assert.AreEqual(2, bar.BarPanel.Children.Count, "每段一个 Rectangle");
            var usable = bar.BarPanel.ActualWidth;
            Assert.IsTrue(usable > 0, "布局后可用宽应有效");
            var expected = AppContributionBar.ComputeSegmentWidths(new[] { 0.25, 0.75 }, usable, 1.0);
            var r0 = (Rectangle)bar.BarPanel.Children[0];
            var r1 = (Rectangle)bar.BarPanel.Children[1];
            Assert.AreEqual(expected[0], r0.Width, "分段宽度 = Ratio × 可用宽(内部换算)");
            Assert.AreEqual(expected[1], r1.Width);
            Assert.AreEqual(expected.Sum(), r0.Width + r1.Width, 1e-9, "整条填满");
            Assert.IsNotNull(r0.ToolTip);
            Assert.IsTrue(r0.ToolTip!.ToString()!.Contains("A"), "tooltip 应含应用名");
            Assert.IsTrue(r0.ToolTip!.ToString()!.Contains("25.0%"), "tooltip 应含百分比");
            Assert.IsTrue(r0.ToolTip!.ToString()!.Contains("100"), "tooltip 应含格式化字节");
        });
    }

    [TestMethod]
    public void AppContributionBar_Segments_ArePositionedSequentially()
    {
        RunOnStaThread(() =>
        {
            var bar = new AppContributionBar { Width = 320 };
            bar.Segments = new[]
            {
                new AppContributionSegment("A", 100, 0.25, "SharePalette1Brush", "25.0%"),
                new AppContributionSegment("B", 300, 0.75, "SharePalette2Brush", "75.0%"),
            };
            bar.Measure(new Size(320, 60));
            bar.Arrange(new Rect(0, 0, 320, 60));
            bar.UpdateLayout();

            var usable = bar.BarPanel.ActualWidth;
            var expected = AppContributionBar.ComputeSegmentWidths(new[] { 0.25, 0.75 }, usable, 1.0);
            var first = (Rectangle)bar.BarPanel.Children[0];
            var second = (Rectangle)bar.BarPanel.Children[1];

            Assert.AreEqual(0d, Canvas.GetLeft(first), 1e-9, "第一段应从占比条左侧开始");
            Assert.AreEqual(expected[0] + 1d, Canvas.GetLeft(second), 1e-9,
                "后续分段应按前段宽度和间隔顺序放置,不能全部叠在起点");
        });
    }

    [TestMethod]
    public void AppContributionBar_ObservableSegments_RebuildAfterCollectionMutation()
    {
        RunOnStaThread(() =>
        {
            var segments = new ObservableCollection<AppContributionSegment>
            {
                new("A", 100, 1.0, "SharePalette1Brush", "100.0%")
            };
            var bar = new AppContributionBar { Width = 320, Segments = segments };
            bar.Measure(new Size(320, 60));
            bar.Arrange(new Rect(0, 0, 320, 60));
            bar.UpdateLayout();

            Assert.AreEqual(1, bar.BarPanel.Children.Count);
            Assert.IsTrue(bar.BarPanel.Children[0] is Rectangle rectangle
                && rectangle.ToolTip?.ToString()?.Contains("A") == true);

            segments.Clear();
            segments.Add(new AppContributionSegment("B", 200, 1.0, "SharePalette2Brush", "100.0%"));
            bar.UpdateLayout();

            Assert.AreEqual(1, bar.BarPanel.Children.Count,
                "原地 Clear/Add 后占比条仍应保留一段新数据");
            Assert.IsTrue(bar.BarPanel.Children[0] is Rectangle updated
                && updated.ToolTip?.ToString()?.Contains("B") == true,
                "占比条不得继续显示旧应用");
        });
    }

    [TestMethod]
    public void AppContributionBar_EmptyOrAllZero_Hidden()
    {
        RunOnStaThread(() =>
        {
            var bar = new AppContributionBar();
            bar.Segments = Array.Empty<AppContributionSegment>();
            Assert.AreEqual(Visibility.Collapsed, bar.Visibility, "空列表隐藏(不显示全零占比条)");

            var allZero = new[]
            {
                new AppContributionSegment("A", 0, 0, "SharePalette1Brush", "0.0%"),
            };
            bar.Segments = allZero;
            Assert.AreEqual(Visibility.Collapsed, bar.Visibility, "全 0 段隐藏");

            bar.Segments = new[]
            {
                new AppContributionSegment("A", 10, 1, "SharePalette1Brush", "100.0%"),
            };
            Assert.AreEqual(Visibility.Visible, bar.Visibility, "有效数据恢复可见");
        });
    }

    [TestMethod]
    public void AppContributionBar_ColorKey_ResolvesToBrush_UnknownKeyFallsBackUnset()
    {
        RunOnStaThread(() =>
        {
            // 控件自带资源时,SetResourceReference(DynamicResource 语义)应解析到该 Brush
            var bar = new AppContributionBar();
            var red = new SolidColorBrush(Colors.Red);
            bar.Resources["SharePalette1Brush"] = red;
            bar.Segments = new[]
            {
                new AppContributionSegment("A", 10, 1.0, "SharePalette1Brush", "100.0%"),
            };
            bar.Measure(new Size(100, 40));
            bar.Arrange(new Rect(0, 0, 100, 40));

            var rect = (Rectangle)bar.BarPanel.Children[0];
            Assert.IsNotNull(rect.Fill, "ColorKey 应解析为 Brush(不传 Brush 进数据)");
            Assert.AreSame(red, rect.Fill, "解析结果应为控件资源中的同名 Brush");

            // 未知键:不抛异常,Fill 保持未设置(null → 透明,不崩溃)
            bar.Segments = new[]
            {
                new AppContributionSegment("A", 10, 1.0, "NoSuchKeyBrush", "100.0%"),
            };
            Assert.IsNull(((Rectangle)bar.BarPanel.Children[0]).Fill, "未知 ColorKey 不应抛异常");
        });
    }

    // ============== 主题成对:占比条调色板 ==============

    [TestMethod]
    public void SharePaletteBrushes_LightAndDark_HaveMatchingPairs()
    {
        var light = File.ReadAllText(FindThemeFile("Light.xaml"));
        var dark = File.ReadAllText(FindThemeFile("Dark.xaml"));

        for (var i = 1; i <= 10; i++)
        {
            var key = $"SharePalette{i}Brush";
            Assert.IsTrue(light.Contains($"x:Key=\"{key}\""), $"Light.xaml 缺少 {key}");
            Assert.IsTrue(dark.Contains($"x:Key=\"{key}\""), $"Dark.xaml 缺少 {key}");
        }
        Assert.IsTrue(light.Contains("x:Key=\"ShareRestBrush\""), "Light.xaml 缺少 ShareRestBrush");
        Assert.IsTrue(dark.Contains("x:Key=\"ShareRestBrush\""), "Dark.xaml 缺少 ShareRestBrush");
    }

    private static string FindThemeFile(string fileName)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            var candidate = System.IO.Path.Combine(dir, "src", "DiskIoStats", "Themes", fileName);
            if (File.Exists(candidate)) return candidate;
            dir = System.IO.Path.GetDirectoryName(dir);
        }
        throw new FileNotFoundException($"Cannot find {fileName}");
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? failure = null;
        var thread = new System.Threading.Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
