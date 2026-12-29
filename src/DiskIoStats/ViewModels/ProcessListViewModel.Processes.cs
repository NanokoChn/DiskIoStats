using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskIoStats.Anomaly;
using DiskIoStats.Config;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;
using DiskIoStats.Models;
using DiskIoStats.Stats;

namespace DiskIoStats.ViewModels;

public partial class ProcessListViewModel
{
    public void UpdateProcesses(IReadOnlyList<ProcessIoSample> samples, int sampleIntervalSeconds = 5)
    {
        IsCollectionEnabled = true;
        DateTime currentTime = samples.Count > 0 ? samples.Max(s => s.Timestamp) : DateTime.Now;
        // 跨零点检测:取样本中的最大日期,而非仅 samples[0].Timestamp.Date,
        // 避免隐式依赖"同 tick 所有样本时间戳一致"这一不变式(L1 修复)。
        if (samples.Count > 0)
        {
            var latestDate = samples.Max(s => s.Timestamp.Date);
            if (latestDate != _todayBaseDate)
            {
                foreach (var accumulator in _accumulators.Values)
                {
                    accumulator.ResetToday();
                }
                _todayBaseDate = latestDate;
            }
        }

        var appSamples = samples
            .GroupBy(s => s.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var groupSamples = g.ToList();
                var pids = groupSamples.Select(s => s.Pid).Where(pid => pid > 0).Distinct().OrderBy(pid => pid).ToArray();
                var instanceCount = pids.Length > 0 ? pids.Length : groupSamples.Count;
                var sampleTime = groupSamples.Max(s => s.Timestamp);
                var readBytes = groupSamples.Sum(s => s.ReadBytes);
                var writeBytes = groupSamples.Sum(s => s.WriteBytes);
                var read = groupSamples.Sum(s => s.ReadBytesPerSec);
                var write = groupSamples.Sum(s => s.WriteBytesPerSec);
                var primarySample = groupSamples
                    .OrderByDescending(s => s.TotalBytesPerSec)
                    .ThenByDescending(s => s.WriteBytesPerSec)
                    .ThenBy(s => s.Pid)
                    .First();
                var executablePaths = groupSamples
                    .Select(s => s.ExecutablePath)
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Select(path => path!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var knownPathInstanceCount = groupSamples.Count(s => !string.IsNullOrWhiteSpace(s.ExecutablePath));
                var appDrives = executablePaths
                    .Select(GetDriveText)
                    .Where(drive => drive != "N/A")
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(drive => drive, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var pidText = pids.Length switch
                {
                    0 => "N/A",
                    1 => pids[0].ToString(),
                    _ => L.Get("Process.Pid.Multiple")
                };
                var primaryExecutablePath = string.IsNullOrWhiteSpace(primarySample.ExecutablePath)
                    ? executablePaths.FirstOrDefault()
                    : primarySample.ExecutablePath;
                var primaryPid = primarySample.Pid > 0
                    ? primarySample.Pid
                    : pids.FirstOrDefault();
                var instanceCountText = instanceCount <= 0 ? "N/A" : L.Format("Process.InstanceCount", instanceCount);
                var executablePathText = BuildExecutablePathText(primaryExecutablePath, executablePaths.Length);
                var primaryAppDrive = string.IsNullOrWhiteSpace(primaryExecutablePath)
                    ? null
                    : GetDriveText(primaryExecutablePath);
                var appDriveText = BuildAppDriveText(appDrives, primaryAppDrive);
                var locationCompletenessText = BuildLocationCompletenessText(instanceCount, knownPathInstanceCount);
                var locationSummaryText = BuildLocationSummaryText(appDriveText, executablePaths.Length);

                if (!_accumulators.TryGetValue(g.Key, out var accumulator))
                {
                    accumulator = new ProcessIoAccumulator();
                    _accumulators[g.Key] = accumulator;
                }
                accumulator.ApplySample(readBytes, writeBytes, sampleTime);

                // 构建实例明细列表(P1-4):每个 PID 的读写速度与运行时长
                var instances = groupSamples
                    .Where(s => s.Pid > 0)
                    .GroupBy(s => s.Pid)
                    .Select(pg =>
                    {
                        var pgSamples = pg.ToList();
                        var pgWrite = pgSamples.Sum(s => s.WriteBytesPerSec);
                        var pgRead = pgSamples.Sum(s => s.ReadBytesPerSec);
                        var pgStartTime = pgSamples.Max(s => s.StartTime);
                        return new ProcessInstanceInfo(
                            pg.Key,
                            FormatHelper.FormatBytesPerSecond(pgWrite),
                            FormatHelper.FormatBytesPerSecond(pgRead),
                            ProcessItemViewModel.FormatRunningDuration(pgStartTime));
                    })
                    .OrderBy(i => i.Pid)
                    .ToList();

                return new
                {
                    ProcessName = g.Key,
                    Pid = pids.Length == 1 ? pids[0] : primaryPid,
                    PidText = pidText,
                    ExecutablePath = primaryExecutablePath,
                    ExecutablePathText = executablePathText,
                    AppDriveText = appDriveText,
                    InstanceCount = instanceCount,
                    InstanceCountText = instanceCountText,
                    ExecutablePathCount = executablePaths.Length,
                    LocationCompletenessText = locationCompletenessText,
                    LocationSummaryText = locationSummaryText,
                    SampleTime = sampleTime,
                    Read = read,
                    Write = write,
                    StartTime = primarySample.StartTime,
                    Accumulator = accumulator,
                    Instances = instances
                };
            })
            .ToList();

        var top = appSamples
            .OrderByDescending(s => s.Read + s.Write)
            .Select(s => new ProcessItemViewModel(
                s.ProcessName,
                s.Pid,
                s.PidText,
                FormatHelper.FormatBytesPerSecond(s.Read),
                FormatHelper.FormatBytesPerSecond(s.Write),
                FormatHelper.FormatBytesPerSecond(s.Read + s.Write),
                FormatHelper.FormatBytes(s.Accumulator.SinceStartReadBytes),
                FormatHelper.FormatBytes(s.Accumulator.SinceStartWriteBytes),
                FormatHelper.FormatBytes(s.Accumulator.LastHourReadBytes),
                FormatHelper.FormatBytes(s.Accumulator.LastHourWriteBytes),
                FormatHelper.FormatBytes(s.Accumulator.TodayReadBytes),
                FormatHelper.FormatBytes(s.Accumulator.TodayWriteBytes),
                s.ExecutablePath,
                s.ExecutablePathText,
                s.AppDriveText,
                s.InstanceCount,
                s.InstanceCountText,
                s.ExecutablePathCount,
                s.LocationCompletenessText,
                s.LocationSummaryText,
                s.SampleTime,
                s.Read,
                s.Write,
                s.Accumulator.SinceStartReadBytes,
                s.Accumulator.SinceStartWriteBytes,
                s.Accumulator.LastHourReadBytes,
                s.Accumulator.LastHourWriteBytes,
                s.Accumulator.TodayReadBytes,
                s.Accumulator.TodayWriteBytes,
                s.StartTime))
            .ToList();

        _applicationAnomalyCandidates = appSamples
            .Select(s => CreateAnomalySuspect(
                s.ProcessName,
                s.PidText,
                s.ExecutablePath,
                FormatHelper.FormatBytesPerSecond(s.Read),
                FormatHelper.FormatBytesPerSecond(s.Write),
                s.Read,
                s.Write,
                s.Accumulator.LastHourReadBytes,
                s.Accumulator.LastHourWriteBytes,
                s.Accumulator.SinceStartReadBytes,
                s.Accumulator.SinceStartWriteBytes,
                s.SampleTime))
            .ToList();

        // diff 更新:保留已有 VM 并更新属性,避免 Clear+Add 导致选中状态丢失和菜单漂移(B6 修复)。
        var newByName = top.ToDictionary(i => i.ProcessName, StringComparer.OrdinalIgnoreCase);
        // 实例明细按应用名索引(P1-4),供 diff 更新与新 VM 初始化使用
        var instancesByName = appSamples
            .ToDictionary(s => s.ProcessName, s => s.Instances, StringComparer.OrdinalIgnoreCase);

        // 记录本轮采样中所有应用(含跌出 TopN 的)的最后可见时间,用于已退出应用保留判定(F1)
        var allSampleAppNames = appSamples
            .Select(s => s.ProcessName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in allSampleAppNames)
        {
            _lastSeenTime[name] = currentTime;
        }

        // P1-15:记录会话内曾出现的应用名,供"全部"模式保留。
        foreach (var name in allSampleAppNames)
        {
            _seenAppNames.Add(name);
        }

        // 更新已有 VM;已退出应用在保留窗口内继续显示(速度清零、灰显),超时再移除(F1)
        // 选中项锁定:选中的应用不从 Processes 移除,即使跌出 TopN 或退出超时
        for (int i = Processes.Count - 1; i >= 0; i--)
        {
            var existing = Processes[i];
            if (newByName.TryGetValue(existing.ProcessName, out var fresh))
            {
                // M-07:同步更新会变化的元数据(InstanceCount/SampleTimestamp 等)
                // 累计字节也同步更新(P0-6 排序混乱根因:原为构造时冻结值)
                existing.Update(fresh.ReadBytesPerSec, fresh.WriteBytesPerSec,
                    fresh.ReadSpeedText, fresh.WriteSpeedText, fresh.TotalSpeedText,
                    fresh.SinceStartReadText, fresh.SinceStartWriteText,
                    fresh.LastHourReadText, fresh.LastHourWriteText,
                    fresh.TodayReadText, fresh.TodayWriteText,
                    fresh.SinceStartReadBytes, fresh.SinceStartWriteBytes,
                    fresh.LastHourReadBytes, fresh.LastHourWriteBytes,
                    fresh.TodayReadBytes, fresh.TodayWriteBytes,
                    sampleTimestamp: fresh.SampleTimestamp);
                existing.UpdateMetadata(
                    fresh.Pid, fresh.PidText, fresh.ExecutablePath, fresh.ExecutablePathText,
                    fresh.AppDriveText, fresh.InstanceCount, fresh.InstanceCountText,
                    fresh.ExecutablePathCount, fresh.LocationCompletenessText, fresh.LocationSummaryText,
                    fresh.SampleTimestamp, fresh.StartTime);
                // 同步实例明细列表(P1-4)
                if (instancesByName.TryGetValue(existing.ProcessName, out var freshInstances))
                {
                    existing.UpdateInstances(freshInstances);
                }
                existing.IsExited = false;
                newByName.Remove(existing.ProcessName);
            }
            else if (ReferenceEquals(existing, SelectedProcess))
            {
                // 选中项锁定:即使不在 TopN 或已退出,也保留在列表中
                if (!allSampleAppNames.Contains(existing.ProcessName))
                {
                    // 应用已退出:清零速度、标记已退出、保留累计字节与趋势图历史数据
                    existing.Update(0, 0, "0 B/s", "0 B/s", "0 B/s",
                        existing.SinceStartReadText, existing.SinceStartWriteText,
                        existing.LastHourReadText, existing.LastHourWriteText,
                        existing.TodayReadText, existing.TodayWriteText,
                        existing.SinceStartReadBytes, existing.SinceStartWriteBytes,
                        existing.LastHourReadBytes, existing.LastHourWriteBytes,
                        existing.TodayReadBytes, existing.TodayWriteBytes);
                    existing.IsExited = true;
                }
                else
                {
                    // M-08:仍在采样中但跌出 TopN,用完整 appSamples 中的数据更新选中项,
                    // 避免速度/累计文本冻结在最后一次 TopN 数据。
                    // M-07:同步更新元数据(InstanceCount/SampleTimestamp 等)。
                    var freshSample = appSamples.FirstOrDefault(s =>
                        string.Equals(s.ProcessName, existing.ProcessName, StringComparison.OrdinalIgnoreCase));
                    if (freshSample is not null)
                    {
                        existing.Update(
                            freshSample.Read, freshSample.Write,
                            FormatHelper.FormatBytesPerSecond(freshSample.Read),
                            FormatHelper.FormatBytesPerSecond(freshSample.Write),
                            FormatHelper.FormatBytesPerSecond(freshSample.Read + freshSample.Write),
                            FormatHelper.FormatBytes(freshSample.Accumulator.SinceStartReadBytes),
                            FormatHelper.FormatBytes(freshSample.Accumulator.SinceStartWriteBytes),
                            FormatHelper.FormatBytes(freshSample.Accumulator.LastHourReadBytes),
                            FormatHelper.FormatBytes(freshSample.Accumulator.LastHourWriteBytes),
                            FormatHelper.FormatBytes(freshSample.Accumulator.TodayReadBytes),
                            FormatHelper.FormatBytes(freshSample.Accumulator.TodayWriteBytes),
                            freshSample.Accumulator.SinceStartReadBytes,
                            freshSample.Accumulator.SinceStartWriteBytes,
                            freshSample.Accumulator.LastHourReadBytes,
                            freshSample.Accumulator.LastHourWriteBytes,
                            freshSample.Accumulator.TodayReadBytes,
                            freshSample.Accumulator.TodayWriteBytes,
                            sampleTimestamp: freshSample.SampleTime);
                        existing.UpdateMetadata(
                            freshSample.Pid, freshSample.PidText, freshSample.ExecutablePath,
                            freshSample.ExecutablePathText, freshSample.AppDriveText,
                            freshSample.InstanceCount, freshSample.InstanceCountText,
                            freshSample.ExecutablePathCount, freshSample.LocationCompletenessText,
                            freshSample.LocationSummaryText, freshSample.SampleTime, freshSample.StartTime);
                        if (instancesByName.TryGetValue(existing.ProcessName, out var freshInstances))
                        {
                            existing.UpdateInstances(freshInstances);
                        }
                        existing.IsExited = false;
                    }
                }
            }
            else if (allSampleAppNames.Contains(existing.ProcessName))
            {
                // 仍在采样中但跌出 TopN:正常移除,不作为已退出保留
                UnsubscribeItem(existing);
                Processes.RemoveAt(i);
            }
            else if (_lastSeenTime.TryGetValue(existing.ProcessName, out var lastSeen)
                && (currentTime - lastSeen).TotalSeconds <= ExitedRetentionSeconds)
            {
                // 已退出但在保留窗口内:清零速度、保留累计字节、标记已退出
                existing.Update(0, 0, "0 B/s", "0 B/s", "0 B/s",
                    existing.SinceStartReadText, existing.SinceStartWriteText,
                    existing.LastHourReadText, existing.LastHourWriteText,
                    existing.TodayReadText, existing.TodayWriteText,
                    existing.SinceStartReadBytes, existing.SinceStartWriteBytes,
                    existing.LastHourReadBytes, existing.LastHourWriteBytes,
                    existing.TodayReadBytes, existing.TodayWriteBytes);
                existing.IsExited = true;
            }
            else if (FilterActivity == ProcessFilterKeys.All && _seenAppNames.Contains(existing.ProcessName))
            {
                // P1-15:"全部"模式下,会话内曾出现的应用即使超过保留窗口也保留(灰显),直到应用重启。
                existing.Update(0, 0, "0 B/s", "0 B/s", "0 B/s",
                    existing.SinceStartReadText, existing.SinceStartWriteText,
                    existing.LastHourReadText, existing.LastHourWriteText,
                    existing.TodayReadText, existing.TodayWriteText,
                    existing.SinceStartReadBytes, existing.SinceStartWriteBytes,
                    existing.LastHourReadBytes, existing.LastHourWriteBytes,
                    existing.TodayReadBytes, existing.TodayWriteBytes);
                existing.IsExited = true;
            }
            else
            {
                // 超过保留窗口:移除
                UnsubscribeItem(existing);
                Processes.RemoveAt(i);
                // H-14:仍在 _accumulators 中的应用由 GetAccumulatorSnapshot 淘汰时一并清理 _lastSeenTime;
                // 若在此提前删除,GetAccumulatorSnapshot 会把"不在 _lastSeenTime"误判或永远无法完成 L-02 淘汰。
                if (!_accumulators.ContainsKey(existing.ProcessName))
                {
                    _lastSeenTime.Remove(existing.ProcessName);
                }
            }
        }

        // 清理过期的 lastSeen 条目(应用已退出且超过保留窗口,且不在当前列表中),避免字典无限增长。
        // H-14:仍在 _accumulators 中的键交给 GetAccumulatorSnapshot 读取最后可见时间后再统一清理,
        // 否则 5 秒周期的本清理会让 60 秒周期的退出应用淘汰(L-02)永久失效并导致内存泄漏与全 0 行写入。
        if (samples.Count > 0)
        {
            var staleKeys = _lastSeenTime
                .Where(kv => (currentTime - kv.Value).TotalSeconds > ExitedRetentionSeconds)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var key in staleKeys)
            {
                if (_accumulators.ContainsKey(key))
                {
                    continue;
                }
                _lastSeenTime.Remove(key);
            }
        }

        // 添加新出现的 VM
        foreach (var (_, item) in newByName)
        {
            item.ConfigureApplicationRuleRequested += OnConfigureApplicationRuleRequested;
            item.ViewAnomalyEventsRequested += OnViewAnomalyEventsRequested;
            item.ViewDetailsRequested += OnViewDetailsRequested;
            item.IgnoreThisSessionRequested += OnIgnoreThisSessionRequested;
            item.HideApplicationRequested += OnHideApplicationRequested;
            // 初始化实例明细列表(P1-4)
            if (instancesByName.TryGetValue(item.ProcessName, out var freshInstances))
            {
                item.UpdateInstances(freshInstances);
            }
            Processes.Add(item);
        }

        // 速率图断点阈值随当前应用采样周期调整(5/10/30/60 秒),避免慢采样被判成缺样。
        foreach (var item in Processes)
        {
            item.SetSampleIntervalSeconds(sampleIntervalSeconds);
        }

        // P0-6 修复:用户手动排序后跳过自动排序,避免与 CollectionViewSource 列头排序冲突导致跳动。
        ApplyOverlays();
        if (!_userSorted)
        {
            // 按当前排行焦点口径降序(Move diff 保持引用与选中状态不变)
            var sortedTargets = Processes.OrderByDescending(p => p.FocusTotalBytes).ToList();
            var currentIndex = new Dictionary<ProcessItemViewModel, int>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < Processes.Count; i++)
            {
                currentIndex[Processes[i]] = i;
            }
            for (int i = 0; i < sortedTargets.Count; i++)
            {
                if (i < Processes.Count && ReferenceEquals(Processes[i], sortedTargets[i]))
                {
                    continue; // 已在正确位置
                }
                if (currentIndex.TryGetValue(sortedTargets[i], out var j) && j > i)
                {
                    Processes.Move(j, i);
                    // Move(j, i) 后 [i..j] 区间元素各后移一位,更新受影响的索引
                    for (int k = i + 1; k <= j && k < Processes.Count; k++)
                    {
                        currentIndex[Processes[k]] = k;
                    }
                    currentIndex[Processes[i]] = i;
                }
            }
        }

        // OverviewProcesses 取前 5(概览页迷你列表) — 使用 diff 更新避免 Clear+Add 导致容器重建和 UI 闪烁
        var top5 = Processes
            .OrderByDescending(p => p.TotalBytesPerSec)
            .Take(5)
            .ToList();
        // 移除不在 top5 中的条目
        for (int i = OverviewProcesses.Count - 1; i >= 0; i--)
        {
            if (!top5.Contains(OverviewProcesses[i]))
            {
                OverviewProcesses.RemoveAt(i);
            }
        }
        // 插入/移动以匹配 top5 的顺序
        for (int i = 0; i < top5.Count; i++)
        {
            if (i < OverviewProcesses.Count && ReferenceEquals(OverviewProcesses[i], top5[i]))
                continue; // 位置正确,跳过
            // 检查该项是否已在列表的其他位置
            var existingIdx = -1;
            for (int j = i; j < OverviewProcesses.Count; j++)
            {
                if (ReferenceEquals(OverviewProcesses[j], top5[i]))
                {
                    existingIdx = j;
                    break;
                }
            }
            if (existingIdx >= 0)
            {
                OverviewProcesses.Move(existingIdx, i);
            }
            else
            {
                OverviewProcesses.Insert(i, top5[i]);
            }
        }

        StatusText = L.Plural(
            "Process.Status.Updated",
            "Process.Status.UpdatedPlural",
            top.Count,
            DateTime.Now.ToString("HH:mm:ss"),
            top.Count,
            samples.Count);

        UpdateAvailableDrives();
        ApplyFilters();
    }

    /// <summary>暂停/恢复/睡眠等明确中断:让每条应用曲线在下一采样点前断开。</summary>
    internal void MarkSpeedBreakAll()
    {
        foreach (var item in Processes)
        {
            item.MarkSpeedBreak();
        }
    }

    public void ApplyRuleHits(IReadOnlyDictionary<string, string> hits)
    {
        _ruleHits = hits ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ApplyOverlays();
    }

    public long TopWriteBytesPerSec => Processes.Count == 0 ? 0 : Processes.Max(p => p.WriteBytesPerSec);

    public string? TopWriteProcessName
    {
        get
        {
            ProcessItemViewModel? best = null;
            foreach (var process in Processes)
            {
                if (process.WriteBytesPerSec <= 0)
                {
                    continue;
                }

                if (best is null || process.WriteBytesPerSec > best.WriteBytesPerSec)
                {
                    best = process;
                }
            }

            return best?.ProcessName;
        }
    }

    public void ApplyOverlays()
    {
        foreach (var item in Processes)
        {
            _ruleHits.TryGetValue(item.ProcessName, out var hint);
            item.SetSparklineEnabled(ShowSparklineColumn);
            item.ApplyRankingOverlay(RankingFocus, hint);
        }
    }

    partial void OnShowSparklineColumnChanged(bool value) => ApplyOverlays();

    partial void OnRankingFocusChanged(string value)
    {
        ApplyOverlays();
        ColumnLayoutVersion++;
    }

    /// <summary>
    /// 取消 ProcessItemViewModel 的全部事件订阅,作为防御性编程:
    /// 移除时显式取消,避免已退出进程的命令意外触发。
    /// </summary>
    private void UnsubscribeItem(ProcessItemViewModel item)
    {
        item.ConfigureApplicationRuleRequested -= OnConfigureApplicationRuleRequested;
        item.ViewAnomalyEventsRequested -= OnViewAnomalyEventsRequested;
        item.ViewDetailsRequested -= OnViewDetailsRequested;
        item.IgnoreThisSessionRequested -= OnIgnoreThisSessionRequested;
        item.HideApplicationRequested -= OnHideApplicationRequested;
    }
}
