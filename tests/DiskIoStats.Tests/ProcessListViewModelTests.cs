using DiskIoStats.Config;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class ProcessListViewModelTests
{
    [TestMethod]
    public void UpdateProcesses_GroupsSamplesByProcessNameAndSumsCumulativeBytes()
    {
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("chrome", 10, @"C:\Program Files\Chrome\chrome.exe", 1000, 2000, 100, 200, now),
            new ProcessIoSample("chrome", 11, @"C:\Program Files\Chrome\chrome.exe", 3000, 4000, 300, 400, now),
            new ProcessIoSample("notepad", 20, @"C:\Windows\System32\notepad.exe", 500, 500, 50, 50, now)
        });

        Assert.AreEqual(2, viewModel.Processes.Count);
        Assert.AreEqual("chrome", viewModel.Processes[0].ProcessName);
        Assert.AreEqual("多个", viewModel.Processes[0].PidText);
        Assert.AreEqual(2, viewModel.Processes[0].InstanceCount);
        Assert.AreEqual("2 个", viewModel.Processes[0].InstanceCountText);
        Assert.AreEqual("C:", viewModel.Processes[0].AppDriveText);
        Assert.AreEqual(@"C:\Program Files\Chrome\chrome.exe", viewModel.Processes[0].ExecutablePathText);
        Assert.AreEqual("路径完整", viewModel.Processes[0].LocationCompletenessText);
        Assert.AreEqual("3.91 KB", viewModel.Processes[0].SinceStartReadText);
        Assert.AreEqual("5.86 KB", viewModel.Processes[0].SinceStartWriteText);
        Assert.AreEqual("3.91 KB", viewModel.Processes[0].LastHourReadText);
        Assert.AreEqual("5.86 KB", viewModel.Processes[0].LastHourWriteText);
        Assert.AreEqual("3.91 KB", viewModel.Processes[0].TodayReadText);
        Assert.AreEqual("5.86 KB", viewModel.Processes[0].TodayWriteText);
        Assert.AreEqual("400 B/s", viewModel.Processes[0].ReadSpeedText);
        Assert.AreEqual("600 B/s", viewModel.Processes[0].WriteSpeedText);
        Assert.AreEqual("1000 B/s", viewModel.Processes[0].TotalSpeedText);
    }

    [TestMethod]
    public void ResetSinceStart_LeavesLastHourAndTodayTotals()
    {
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("chrome", 10, @"C:\Program Files\Chrome\chrome.exe", 1000, 2000, 100, 200, now)
        });

        viewModel.ResetSinceStart();
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("chrome", 10, @"C:\Program Files\Chrome\chrome.exe", 500, 600, 50, 60, now.AddSeconds(5))
        });

        Assert.AreEqual("500 B", viewModel.Processes[0].SinceStartReadText);
        Assert.AreEqual("600 B", viewModel.Processes[0].SinceStartWriteText);
        Assert.AreEqual("1.46 KB", viewModel.Processes[0].LastHourReadText);
        Assert.AreEqual("2.54 KB", viewModel.Processes[0].LastHourWriteText);
        Assert.AreEqual("1.46 KB", viewModel.Processes[0].TodayReadText);
        Assert.AreEqual("2.54 KB", viewModel.Processes[0].TodayWriteText);
    }

    /// <summary>
    /// P0-6 排序混乱根因回归:SinceStart*/LastHour*/Today* 累计字节(原始 long)必须在
    /// 后续 UpdateProcesses 中同步更新,而非冻结在构造时的初始值。
    /// 原实现这些属性为只读 { get; }(构造赋值),Update 不刷新,导致按这些列排序时
    /// 值陈旧、顺序接近随机。
    /// </summary>
    [TestMethod]
    public void UpdateProcesses_RefreshesCumulativeRawBytesOnSubsequentSamples()
    {
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        // 第一次采样:chrome 读 1000、写 2000
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("chrome", 10, @"C:\Program Files\Chrome\chrome.exe", 1000, 2000, 100, 200, now)
        });

        var item = viewModel.Processes[0];
        Assert.AreEqual(1000L, item.SinceStartReadBytes);
        Assert.AreEqual(2000L, item.SinceStartWriteBytes);
        Assert.AreEqual(1000L, item.LastHourReadBytes);
        Assert.AreEqual(2000L, item.LastHourWriteBytes);
        Assert.AreEqual(1000L, item.TodayReadBytes);
        Assert.AreEqual(2000L, item.TodayWriteBytes);

        // 第二次采样:同名 chrome(diff 更新复用同一 VM),读再 +500、写再 +600
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("chrome", 10, @"C:\Program Files\Chrome\chrome.exe", 500, 600, 50, 60, now.AddSeconds(5))
        });

        // 同一 VM 实例被复用(diff 更新),引用不变
        Assert.AreSame(item, viewModel.Processes[0]);
        // 累计字节已同步刷新(原 bug:这些值冻结在 1000/2000 不变)
        Assert.AreEqual(1500L, item.SinceStartReadBytes);
        Assert.AreEqual(2600L, item.SinceStartWriteBytes);
        Assert.AreEqual(1500L, item.LastHourReadBytes);
        Assert.AreEqual(2600L, item.LastHourWriteBytes);
        Assert.AreEqual(1500L, item.TodayReadBytes);
        Assert.AreEqual(2600L, item.TodayWriteBytes);
    }

    [TestMethod]
    public void UpdateProcesses_LatestChartPoint_UsesCurrentRoundTimestamp()
    {
        var viewModel = new ProcessListViewModel();
        var t0 = new DateTime(2026, 11, 23, 17, 42, 5, DateTimeKind.Local);

        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("chrome", 10, @"C:\Program Files\Chrome\chrome.exe", 0, 0, 100, 50, t0)
        });
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("chrome", 10, @"C:\Program Files\Chrome\chrome.exe", 1024, 2048, 300, 150, t0.AddSeconds(5))
        });

        var item = viewModel.Processes[0];
        Assert.AreEqual(t0.AddSeconds(5), item.SampleTimestamp);
        Assert.AreEqual(t0.AddSeconds(5), item.SpeedTimestamps[^1],
            "趋势图最新点时间必须与本轮采样时间一致,不能沿用上一轮");
        Assert.AreEqual(300d, item.ReadSpeedSeries[^1], "最新点时间与读速应来自同一采样");
        Assert.AreEqual(150d, item.WriteSpeedSeries[^1], "最新点时间与写速应来自同一采样");
    }

    [TestMethod]
    public void UpdateProcesses_ExposesProcessLocationCompletenessForMergedApps()
    {
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("worker", 10, @"C:\Tools\worker.exe", 100, 100, 10, 10, now),
            new ProcessIoSample("worker", 11, @"D:\Tools\worker.exe", 100, 3000, 10, 300, now),
            new ProcessIoSample("worker", 12, null, 100, 200, 10, 20, now)
        });

        var item = viewModel.Processes[0];

        Assert.AreEqual("worker", item.ProcessName);
        Assert.AreEqual("多个", item.PidText);
        Assert.AreEqual(3, item.InstanceCount);
        Assert.AreEqual("3 个", item.InstanceCountText);
        Assert.AreEqual(2, item.ExecutablePathCount);
        Assert.AreEqual(@"D:\Tools\worker.exe", item.ExecutablePath);
        Assert.AreEqual(@"D:\Tools\worker.exe（另 1 个路径）", item.ExecutablePathText);
        Assert.AreEqual("D: +1", item.AppDriveText);
        Assert.AreEqual("部分路径未知（2/3）", item.LocationCompletenessText);
        Assert.AreEqual("可执行文件所在盘：D: +1；已识别 2 个路径", item.LocationSummaryText);
    }

    [TestMethod]
    public void GetApplicationAnomalyCandidates_IncludesAllSampledApps()
    {
        // 原 TopN=20 截断已移除,全部采样应用都进入 Processes 和异常候选。
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var samples = Enumerable.Range(1, 21)
            .Select(i => new ProcessIoSample(
                $"app{i}",
                i,
                $@"C:\Tools\app{i}.exe",
                0,
                i == 1 ? 10_000 : 1,
                0,
                i == 1 ? 1 : 1000 - i,
                now))
            .ToArray();

        viewModel.UpdateProcesses(samples);

        // 全部 21 个应用都在列表中(不再有 TopN 截断)
        Assert.AreEqual(21, viewModel.Processes.Count);
        // 低速应用 app1 也在列表中
        Assert.IsTrue(viewModel.Processes.Any(item => item.ProcessName == "app1"));
        // 异常候选也包含全部应用(本就基于全集,不受列表显示影响)
        Assert.IsTrue(viewModel.GetApplicationAnomalyCandidates(now, TimeSpan.FromSeconds(10))
            .Any(suspect => suspect.ProcessName == "app1" && suspect.LastHourWriteBytes == 10_000));
    }

    [TestMethod]
    public void GetApplicationAnomalyCandidates_ExcludesStaleCandidates()
    {
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("writer", 10, @"C:\Tools\writer.exe", 0, 1000, 0, 10, now)
        });

        var candidates = viewModel.GetApplicationAnomalyCandidates(now.AddSeconds(11), TimeSpan.FromSeconds(10));

        Assert.AreEqual(0, candidates.Count);
    }

    [TestMethod]
    public void UpdateProcesses_RemovesExpiredSamplesFromApplicationLastHourWindow()
    {
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("writer", 10, @"C:\Tools\writer.exe", 0, 600, 0, 10, now)
        });
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("writer", 10, @"C:\Tools\writer.exe", 0, 600, 0, 10, now.AddMinutes(61))
        });

        Assert.AreEqual(1, viewModel.Processes.Count);
        Assert.AreEqual("600 B", viewModel.Processes[0].LastHourWriteText);
        Assert.AreEqual("1.17 KB", viewModel.Processes[0].TodayWriteText);
    }

    [TestMethod]
    public void UpdateProcesses_ReusesSelectedItemAndRefreshesProcessIdentityMetadata()
    {
        var viewModel = new ProcessListViewModel();
        var firstTimestamp = new DateTime(2026, 7, 4, 12, 0, 0);
        var firstStartTime = firstTimestamp.AddHours(-2);

        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("worker", 10, @"C:\Tools\worker.exe", 100, 200, 10, 20,
                firstTimestamp, firstStartTime)
        });
        var selected = viewModel.Processes[0];
        viewModel.SelectedProcess = selected;

        var secondTimestamp = firstTimestamp.AddSeconds(5);
        var secondStartTime = secondTimestamp.AddMinutes(-10);
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("worker", 20, @"D:\Apps\worker.exe", 300, 400, 30, 40,
                secondTimestamp, secondStartTime)
        });

        Assert.AreSame(selected, viewModel.Processes[0]);
        Assert.AreSame(selected, viewModel.SelectedProcess);
        Assert.AreEqual(20, selected.Pid);
        Assert.AreEqual("20", selected.PidText);
        Assert.AreEqual(@"D:\Apps\worker.exe", selected.ExecutablePath);
        Assert.AreEqual(@"D:\Apps\worker.exe", selected.ExecutablePathText);
        Assert.AreEqual("D:", selected.AppDriveText);
        Assert.AreEqual(secondStartTime, selected.StartTime);
        Assert.AreNotEqual("N/A", selected.RunningDurationText);
    }

    /// <summary>P0-4 回归:盘符筛选选中具体盘后可切回"全部"(等价 null)。</summary>
    [TestMethod]
    public void FilterDrive_CanSwitchBackToAll()
    {
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("app1", 10, @"C:\app1.exe", 100, 100, 10, 10, now),
            new ProcessIoSample("app2", 20, @"D:\app2.exe", 100, 100, 10, 10, now)
        });

        Assert.AreEqual(2, viewModel.Processes.Count);
        Assert.IsTrue(viewModel.AvailableDrives.Any(o => o.Key == "C:"));
        Assert.IsTrue(viewModel.AvailableDrives.Any(o => o.Key == "D:"));

        viewModel.FilterDrive = "C:";
        Assert.AreEqual("C:", viewModel.FilterDrive);
        Assert.AreEqual(1, viewModel.FilteredProcesses.Count);

        viewModel.FilterDrive = ProcessFilterKeys.All;

        Assert.AreEqual(ProcessFilterKeys.All, viewModel.FilterDrive);
        Assert.IsTrue(viewModel.AvailableDrives.Any(o => o.Key == ProcessFilterKeys.All));
        Assert.AreEqual(2, viewModel.FilteredProcesses.Count);
    }

    /// <summary>P0-6 回归:用户排序后,实时刷新不应打乱用户排序。</summary>
    [TestMethod]
    public void UserSort_PersistsAcrossRefresh()
    {
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        // 第一次采样:appA总速度更高,排前面
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("appA", 10, @"C:\appA.exe", 0, 1000, 0, 1000, now),
            new ProcessIoSample("appB", 20, @"C:\appB.exe", 0, 500, 0, 500, now)
        });

        Assert.AreEqual("appA", viewModel.Processes[0].ProcessName);
        Assert.AreEqual("appB", viewModel.Processes[1].ProcessName);

        // 标记用户已手动排序
        viewModel.MarkUserSorted();

        // 第二次采样:appB总速度反超
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("appA", 10, @"C:\appA.exe", 0, 100, 0, 100, now.AddSeconds(5)),
            new ProcessIoSample("appB", 20, @"C:\appB.exe", 0, 2000, 0, 2000, now.AddSeconds(5))
        });

        // 用户排序期间,顺序保持不变
        Assert.AreEqual("appA", viewModel.Processes[0].ProcessName);
        Assert.AreEqual("appB", viewModel.Processes[1].ProcessName);
        Assert.AreEqual("appB", viewModel.OverviewProcesses[0].ProcessName,
            "概览高 IO 列表应按总速度排序,不受排行页用户排序影响");
    }

    /// <summary>概览迷你榜在用户未排序时仍按总速度取前 5。</summary>
    [TestMethod]
    public void OverviewProcesses_FollowsTotalIoWhenNotUserSorted()
    {
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("appA", 10, @"C:\appA.exe", 0, 100, 0, 100, now),
            new ProcessIoSample("appB", 20, @"C:\appB.exe", 0, 2000, 0, 2000, now)
        });

        Assert.AreEqual("appB", viewModel.OverviewProcesses[0].ProcessName);
        Assert.AreEqual("appA", viewModel.OverviewProcesses[1].ProcessName);
    }

    /// <summary>P0-6 回归:ResetUserSort后恢复实时排序。</summary>
    [TestMethod]
    public void ResetUserSort_RestoresRealtimeSort()
    {
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("appA", 10, @"C:\appA.exe", 0, 1000, 0, 1000, now),
            new ProcessIoSample("appB", 20, @"C:\appB.exe", 0, 500, 0, 500, now)
        });

        viewModel.MarkUserSorted();
        Assert.IsTrue(viewModel.IsUserSorted);

        // 执行重置
        viewModel.ResetUserSortCommand.Execute(null);
        Assert.IsFalse(viewModel.IsUserSorted);

        // 再采样,此时应恢复自动排序
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("appA", 10, @"C:\appA.exe", 0, 100, 0, 100, now.AddSeconds(5)),
            new ProcessIoSample("appB", 20, @"C:\appB.exe", 0, 2000, 0, 2000, now.AddSeconds(5))
        });

        Assert.AreEqual("appB", viewModel.Processes[0].ProcessName);
        Assert.AreEqual("appA", viewModel.Processes[1].ProcessName);
    }

    /// <summary>P1-15 回归:"全部"模式下,曾出现的应用即使退出也保留(灰显)。</summary>
    [TestMethod]
    public void AllMode_ExitedApp_StaysInList()
    {
        var viewModel = new ProcessListViewModel();
        viewModel.FilterActivity = ProcessFilterKeys.All;
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        // appA 出现
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("appA", 10, @"C:\appA.exe", 0, 1000, 0, 1000, now),
            new ProcessIoSample("appB", 20, @"C:\appB.exe", 0, 500, 0, 500, now)
        });
        Assert.IsTrue(viewModel.Processes.Any(p => p.ProcessName == "appA"));
        Assert.IsFalse(viewModel.Processes.First(p => p.ProcessName == "appA").IsExited);

        // appA 退出,但仍保留在全部模式
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("appB", 20, @"C:\appB.exe", 0, 600, 0, 600, now.AddSeconds(301)) // 超过 300 秒保留窗口
        });
        Assert.IsTrue(viewModel.Processes.Any(p => p.ProcessName == "appA"), "全部模式下退出应用应保留");
        Assert.IsTrue(viewModel.Processes.First(p => p.ProcessName == "appA").IsExited, "应灰显标记已退出");
    }

    /// <summary>P1-15 回归:"仅活跃"模式行为不变,退出超窗口仍移除。</summary>
    [TestMethod]
    public void ActiveMode_ExitedApp_RemovedAfterRetention()
    {
        var viewModel = new ProcessListViewModel();
        viewModel.FilterActivity = ProcessFilterKeys.Active;
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        // appA 出现
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("appA", 10, @"C:\appA.exe", 0, 1000, 0, 1000, now),
            new ProcessIoSample("appB", 20, @"C:\appB.exe", 0, 500, 0, 500, now)
        });
        Assert.IsTrue(viewModel.Processes.Any(p => p.ProcessName == "appA"));

        // appA 退出且超过保留窗口
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("appB", 20, @"C:\appB.exe", 0, 600, 0, 600, now.AddSeconds(301))
        });
        Assert.IsFalse(viewModel.Processes.Any(p => p.ProcessName == "appA"), "仅活跃模式退出超窗口应移除");
    }

    [TestMethod]
    public void CloseProcessDetailCommand_ClearsSelectedProcess()
    {
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("chrome", 10, @"C:\Program Files\Chrome\chrome.exe", 1000, 2000, 100, 200, now)
        });
        viewModel.SelectedProcess = viewModel.Processes[0];

        Assert.IsTrue(viewModel.CloseProcessDetailCommand.CanExecute(null));
        viewModel.CloseProcessDetailCommand.Execute(null);

        Assert.IsNull(viewModel.SelectedProcess);
    }
}
