using DiskIoStats.Config;
using DiskIoStats.Models;
using DiskIoStats.Stats;
using DiskIoStats.ViewModels;
using System.Reflection;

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
    /// M-Low 回归:ResetSinceStart 必须立即清零已有行(含已退出仍保留的行)的 SinceStart 展示/字节,
    /// 不能等到下一轮采样才刷新(退出行不再采样会永久显示旧累计)。
    /// </summary>
    [TestMethod]
    public void ResetSinceStart_ImmediatelyClearsExistingRowsIncludingExited()
    {
        var viewModel = new ProcessListViewModel();
        viewModel.FilterActivity = ProcessFilterKeys.All;
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("appA", 10, @"C:\appA.exe", 1000, 2000, 100, 200, now),
            new ProcessIoSample("appB", 20, @"C:\appB.exe", 500, 600, 50, 60, now)
        });
        // appA 退出但仍保留在“全部”列表(灰显行),验证其累计也会被同步清零。
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("appB", 20, @"C:\appB.exe", 700, 800, 50, 60, now.AddSeconds(301))
        });
        viewModel.RankingFocus = RankingFocusMode.SinceStart;
        var exited = viewModel.Processes.Single(p => p.ProcessName == "appA");
        var active = viewModel.Processes.Single(p => p.ProcessName == "appB");
        Assert.IsTrue(exited.IsExited, "前置条件:appA 应标记为已退出");
        Assert.AreNotEqual("0 B", exited.SinceStartReadText);
        Assert.IsTrue(exited.FocusReadBytes > 0 && exited.FocusWriteBytes > 0,
            "前置条件:SinceStart 口径下 Focus* 应反映累计字节");

        viewModel.ResetSinceStart();

        foreach (var row in new[] { exited, active })
        {
            Assert.AreEqual("0 B", row.SinceStartReadText, $"{row.ProcessName} 读累计展示应立即清零");
            Assert.AreEqual("0 B", row.SinceStartWriteText, $"{row.ProcessName} 写累计展示应立即清零");
            Assert.AreEqual(0L, row.SinceStartReadBytes, $"{row.ProcessName} 读累计字节应立即清零");
            Assert.AreEqual(0L, row.SinceStartWriteBytes, $"{row.ProcessName} 写累计字节应立即清零");
            // P2R-M9:RankingFocus=SinceStart 时 Focus* 覆盖层必须随重置同步清零。
            Assert.AreEqual(0L, row.FocusReadBytes, $"{row.ProcessName} FocusReadBytes 应立即清零");
            Assert.AreEqual(0L, row.FocusWriteBytes, $"{row.ProcessName} FocusWriteBytes 应立即清零");
            Assert.AreEqual(0L, row.FocusTotalBytes, $"{row.ProcessName} FocusTotalBytes 应立即清零");
            Assert.AreEqual("0 B", row.FocusReadText, $"{row.ProcessName} FocusReadText 应立即清零");
            Assert.AreEqual("0 B", row.FocusWriteText, $"{row.ProcessName} FocusWriteText 应立即清零");
        }
    }

    /// <summary>M-Low 回归:SetDisabled 清空 _seenAppNames,避免重开采集后残留历史应用。</summary>
    [TestMethod]
    public void SetDisabled_ClearsSeenAppNames()
    {
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("chrome", 10, @"C:\Program Files\Chrome\chrome.exe", 100, 200, 10, 20, now)
        });
        var seen = ReadSeenAppNames(viewModel);
        Assert.IsTrue(seen.Contains("chrome"), "前置条件:采样后应记录曾出现应用名");

        viewModel.SetDisabled();

        Assert.AreEqual(0, ReadSeenAppNames(viewModel).Count, "停用采集后 _seenAppNames 应清空");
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

    [TestMethod]
    public void GetAccumulatorSnapshot_EvictsExitedAppAfterUpdateProcessesCleanup()
    {
        // H-14/L-02 回归:曾有 I/O 的应用退出超过保留窗口后,5 秒周期的 UpdateProcesses
        // 不得提前删掉它的 _lastSeenTime;先 UpdateProcesses 再 GetAccumulatorSnapshot
        // 必须能正确淘汰该应用且同步清理 _lastSeenTime,避免 7×24 内存泄漏与全 0 行写入。
        var viewModel = new ProcessListViewModel();
        var oldTime = DateTime.Now.AddSeconds(-310);

        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("worker", 10, @"C:\Tools\worker.exe", 100, 200, 10, 20, oldTime)
        });
        // 第二次采样只剩 other,时间已超过 worker 的最后可见时间 300 秒以上。
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("other", 20, @"C:\Tools\other.exe", 10, 10, 1, 1, DateTime.Now)
        });

        Assert.IsTrue(ReadLastSeenTime(viewModel).ContainsKey("worker"),
            "UpdateProcesses 清理过期条目时必须保留仍在 _accumulators 中的键,供 GetAccumulatorSnapshot 淘汰");

        var snapshot = viewModel.GetAccumulatorSnapshot();

        // R-M11:淘汰当轮仍返回最后一次累计快照供上层消费未落盘增量,随后从内存移除,下一轮不再出现。
        var evictedRows = snapshot
            .Where(s => string.Equals(s.AppName, "worker", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.AreEqual(1, evictedRows.Count, "淘汰当轮应返回最后一次累计快照供上层落盘");
        Assert.AreEqual(100L, evictedRows[0].SinceStartRead);
        Assert.AreEqual(200L, evictedRows[0].SinceStartWrite);
        Assert.IsTrue(snapshot.Any(s => string.Equals(s.AppName, "other", StringComparison.OrdinalIgnoreCase)),
            "仍在活跃采样的应用不应被淘汰");
        Assert.IsFalse(ReadLastSeenTime(viewModel).ContainsKey("worker"),
            "淘汰后应同步清理 _lastSeenTime,避免字典泄漏");
        Assert.IsFalse(ReadAccumulators(viewModel).Contains("worker"),
            "淘汰后应移除 _accumulators 条目");
        Assert.IsFalse(viewModel.GetAccumulatorSnapshot().Any(s =>
                string.Equals(s.AppName, "worker", StringComparison.OrdinalIgnoreCase)),
            "淘汰后的下一轮快照不得再次出现该应用");
    }

    [TestMethod]
    public void GetAccumulatorSnapshot_ActiveZeroSpeedApp_IsNotEvicted()
    {
        // R-M11:活跃采样但本轮速度恰为 0 的应用,即使累计字节为 0 也不得被误判为死条目淘汰。
        var viewModel = new ProcessListViewModel();
        var now = DateTime.Now;

        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("idle", 30, @"C:\Tools\idle.exe", 100, 200, 0, 0, now)
        });
        // 下一轮仍活跃采样但本轮速度恰为 0:UpdateProcesses 刷新 _lastSeenTime,不得按退出超窗口淘汰。
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("idle", 30, @"C:\Tools\idle.exe", 0, 0, 0, 0, now.AddSeconds(5))
        });

        var snapshot = viewModel.GetAccumulatorSnapshot();

        Assert.IsTrue(snapshot.Any(s => string.Equals(s.AppName, "idle", StringComparison.OrdinalIgnoreCase)),
            "活跃但速度为 0 的应用不得被 GetAccumulatorSnapshot 误淘汰");
        Assert.IsTrue(ReadAccumulators(viewModel).Contains("idle"),
            "活跃但速度为 0 的应用应保留在 _accumulators 中");
    }

    [TestMethod]
    public void GetAccumulatorSnapshot_ExpiredAppWithIo_ReturnsFinalSnapshotOnlyOnce()
    {
        // R-M11:超 300s 退出的有 I/O 应用在淘汰当轮返回最后一次累计快照,下一轮不再出现。
        var viewModel = new ProcessListViewModel();
        var oldTime = DateTime.Now.AddSeconds(-310);

        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("legacy", 40, @"C:\Tools\legacy.exe", 400, 800, 40, 80, oldTime)
        });
        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("active", 41, @"C:\Tools\active.exe", 10, 10, 1, 1, DateTime.Now)
        });

        var first = viewModel.GetAccumulatorSnapshot();
        var legacyRows = first
            .Where(s => string.Equals(s.AppName, "legacy", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.AreEqual(1, legacyRows.Count, "超 300s 退出的有 I/O 应用在淘汰当轮应返回最后一次快照");
        Assert.AreEqual(400L, legacyRows[0].SinceStartRead);
        Assert.AreEqual(800L, legacyRows[0].SinceStartWrite);

        var second = viewModel.GetAccumulatorSnapshot();
        Assert.IsFalse(second.Any(s => string.Equals(s.AppName, "legacy", StringComparison.OrdinalIgnoreCase)),
            "淘汰后的下一轮快照不得再出现该应用");
    }

    private static Dictionary<string, DateTime> ReadLastSeenTime(ProcessListViewModel viewModel)
    {
        var field = typeof(ProcessListViewModel).GetField("_lastSeenTime",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.IsNotNull(field);
        return (Dictionary<string, DateTime>)field!.GetValue(viewModel)!;
    }

    private static HashSet<string> ReadSeenAppNames(ProcessListViewModel viewModel)
    {
        var field = typeof(ProcessListViewModel).GetField("_seenAppNames",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.IsNotNull(field);
        return (HashSet<string>)field!.GetValue(viewModel)!;
    }

    private static System.Collections.IDictionary ReadAccumulators(ProcessListViewModel viewModel)
    {
        var field = typeof(ProcessListViewModel).GetField("_accumulators",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.IsNotNull(field);
        return (System.Collections.IDictionary)field!.GetValue(viewModel)!;
    }
}
