using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DiskIoStats.Collector;
using DiskIoStats.Helpers;
using DiskIoStats.History;
using DiskIoStats.Localization;
using DiskIoStats.Stats;

namespace DiskIoStats.ViewModels;

/// <summary>
/// 物理磁盘设备层采集接线:独立于逻辑卷采集器、StatsAggregator 和分钟账本。
/// 采集/聚合/写盘失败都不阻断卷、应用和 SMART 路径。
/// </summary>
public partial class MainViewModel
{
    private IPhysicalDiskIoCollector? _physicalDiskCollector;
    private StatsAggregator? _physicalAggregator;
    private readonly PhysicalDiskMinuteAccumulator _physicalMinuteAccumulator = new();
    private readonly List<PhysicalDiskDevice> _physicalDevices = new();
    private readonly Dictionary<string, PhysicalDiskViewModel> _physicalDiskMap =
        new(StringComparer.Ordinal);

    /// <summary>物理盘卡片集合。只有清单可确认时才会移除设备。</summary>
    public ObservableCollection<PhysicalDiskViewModel> PhysicalDisks { get; } = new();

    /// <summary>暂停/重置/关闭时递增,使在途采样结果无法回填到新一轮统计。</summary>
    private int _physicalSampleGeneration;

    /// <summary>
    /// 最近一次已应用物理采样的分钟(UTC)。分钟桶只有早于该分钟才可能不再收到迟到样本,
    /// 因此它决定已闭合桶何时允许提交并从累加器移除。
    /// </summary>
    private DateTime _physicalAppliedSampleMinuteUtc = DateTime.MinValue;

    /// <summary>物理分钟落库串行链:后提交的快照必须后写,旧快照不得覆盖新快照。</summary>
    private readonly object _physicalPersistGate = new();
    private Task _physicalPersistTail = Task.CompletedTask;

    /// <summary>测试接缝:在排队写入真正落库前注入延迟,验证旧写入不会越过暂停/关闭同步写。</summary>
    internal Action? BeforePhysicalMinutePersistForTesting { get; set; }

    internal PhysicalDiskMinuteAccumulator PhysicalMinuteAccumulatorForTesting =>
        _physicalMinuteAccumulator;

    internal StatsAggregator? PhysicalAggregatorForTesting => _physicalAggregator;

    /// <summary>物理盘设备清单(本期采集到的、身份可确认的设备)。</summary>
    internal IReadOnlyList<PhysicalDiskDevice> PhysicalDiskDevices => _physicalDevices;

    /// <summary>物理盘采集状态/降级说明;null 表示无异常。</summary>
    [ObservableProperty]
    private string? _physicalDiskStatusText;

    /// <summary>本轮物理盘清单是否可用于退出现存设备。</summary>
    [ObservableProperty]
    private bool _physicalDiskTopologyKnown;

    internal void AttachPhysicalDiskCollector(IPhysicalDiskIoCollector collector)
    {
        _physicalDiskCollector = collector;
        _physicalAggregator = new StatsAggregator(_settings.SampleIntervalSeconds);
    }

    internal void RefreshPhysicalDisksSync()
    {
        var collector = _physicalDiskCollector;
        if (collector is null) return;

        var generation = Volatile.Read(ref _physicalSampleGeneration);
        PhysicalDiskBatch? batch;
        try
        {
            batch = collector.Collect();
        }
        catch (Exception ex)
        {
            PhysicalDiskStatusText = L.Format("PhysicalDisk.CollectFailed", ex.Message);
            return;
        }

        if (IsPaused || generation != Volatile.Read(ref _physicalSampleGeneration)) return;
        if (batch is not null) ApplyPhysicalBatch(batch);
    }

    internal async Task RefreshPhysicalDisksAsync()
    {
        var collector = _physicalDiskCollector;
        if (collector is null) return;

        var generation = Volatile.Read(ref _physicalSampleGeneration);
        PhysicalDiskBatch? batch = null;
        string? error = null;
        try
        {
            await RunTrackedBackground(() =>
            {
                try
                {
                    batch = collector.Collect();
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
            });
        }
        catch (OperationCanceledException) when (_disposing)
        {
            return;
        }

        if (_disposing || IsPaused || generation != Volatile.Read(ref _physicalSampleGeneration))
        {
            return;
        }
        if (error is not null)
        {
            PhysicalDiskStatusText = L.Format("PhysicalDisk.CollectFailed", error);
            return;
        }
        if (batch is not null) ApplyPhysicalBatch(batch);
    }

    internal void ApplyPhysicalBatch(PhysicalDiskBatch batch)
    {
        PhysicalDiskTopologyKnown = batch.TopologyKnown;
        PhysicalDiskStatusText = string.IsNullOrWhiteSpace(batch.StatusText) ? null : batch.StatusText;

        if (batch.TopologyKnown)
        {
            _physicalDevices.Clear();
            _physicalDevices.AddRange(batch.Readings.Select(r => r.Device));
        }

        var aggregator = _physicalAggregator;
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reading in batch.Readings)
        {
            activeKeys.Add(reading.Device.Key);
            if (!_physicalDiskMap.TryGetValue(reading.Device.Key, out var vm))
            {
                vm = new PhysicalDiskViewModel(reading.Device);
                _physicalDiskMap[reading.Device.Key] = vm;
                PhysicalDisks.Add(vm);
            }
            else
            {
                vm.UpdateDevice(reading.Device);
            }

            if (reading.Interval is not { } interval)
            {
                var hasObserved = aggregator?.GetAccumulators().ContainsKey(reading.Device.Key) == true;
                vm.MarkMissing(hasObserved
                    ? L.Get("PhysicalDisk.Missing.ThisRound")
                    : L.Get("PhysicalDisk.Missing.WarmingUp"));
                continue;
            }

            vm.UpdateSpeed(interval.ReadBytesPerSec, interval.WriteBytesPerSec);
            aggregator?.AddSample(interval);
            var appliedMinuteUtc =
                PhysicalDiskMinuteAccumulator.FloorToMinuteUtc(interval.Timestamp);
            if (appliedMinuteUtc > _physicalAppliedSampleMinuteUtc)
            {
                _physicalAppliedSampleMinuteUtc = appliedMinuteUtc;
            }
            if (_currentSessionId > 0)
            {
                _physicalMinuteAccumulator.Add(new PhysicalDiskMinuteSample(
                    _currentSessionId,
                    reading.Device.Key,
                    reading.Device.Label,
                    interval.Timestamp,
                    interval.IntervalReadBytes ?? 0,
                    interval.IntervalWriteBytes ?? 0,
                    interval.ReadBytesPerSec,
                    interval.WriteBytesPerSec));
            }
        }

        if (batch.TopologyKnown)
        {
            foreach (var stale in _physicalDiskMap.Keys.Where(k => !activeKeys.Contains(k)).ToList())
            {
                if (_physicalDiskMap.Remove(stale, out var vm))
                {
                    PhysicalDisks.Remove(vm);
                }
            }
            // M-Low:已拔出设备的聚合器累积器/采样时间同步清理,避免盘符/设备键复用或合计残读旧数据。
            aggregator?.PurgeStaleDisks(activeKeys);
        }

        ReorderPhysicalDisks();

        var accs = aggregator?.GetAccumulators();
        if (accs is not null)
        {
            foreach (var vm in PhysicalDisks)
            {
                if (accs.TryGetValue(vm.DeviceKey, out var acc))
                {
                    vm.ApplyAccumulator(acc);
                }
            }
        }

        RefreshPhysicalDiskSummaries();
        RefreshOverviewProperties();
    }
    /// <summary>
    /// 分钟 tick:提交已闭合的物理盘桶。闭合边界取"已应用采样"的最新分钟而不是墙钟,
    /// 这样仍在途、会被稍后应用的上一分钟样本仍能并回原桶,不会以迟到部分覆盖已落库累计。
    /// 写入成功后才确认版本,失败保留待下一轮重试。
    /// </summary>
    private void RecordPhysicalDiskMinuteSnapshot()
    {
        if (_currentSessionId <= 0 || _disposing) return;
        if (_physicalAppliedSampleMinuteUtc == DateTime.MinValue) return;

        var boundaryMinuteUtc = _physicalAppliedSampleMinuteUtc;
        var snapshot = _physicalMinuteAccumulator.SnapshotClosed(boundaryMinuteUtc);
        if (snapshot.Count == 0) return;

        var rows = snapshot.Select(b => b.Stat).ToList();
        _ = RunPhysicalDiskMinutePersist(() =>
        {
            BeforePhysicalMinutePersistForTesting?.Invoke();
            if (_historyStore.TryUpsertPhysicalDiskMinutes(rows))
            {
                _physicalMinuteAccumulator.Acknowledge(
                    snapshot, boundaryMinuteUtc, removeCurrentMinute: false);
            }
        });
    }

    /// <summary>
    /// 同步提交物理盘桶。暂停时快照包含当前分钟但只确认已闭合桶,
    /// 恢复后同一分钟继续采样会以完整桶覆盖;关闭时全部确认。
    /// 写前先等待已排队的旧快照,避免旧写入在新快照之后落库造成回退。
    /// </summary>
    private void FlushPhysicalDiskMinuteSync(DateTime now, bool acknowledgeCurrentMinute)
    {
        if (_currentSessionId <= 0) return;

        WaitForPhysicalDiskMinuteWrites();
        var currentMinuteUtc = PhysicalDiskMinuteAccumulator.FloorToMinuteUtc(now);
        var snapshot = _physicalMinuteAccumulator.SnapshotAll();
        if (snapshot.Count == 0) return;

        var rows = snapshot.Select(b => b.Stat).ToList();
        if (_historyStore.TryUpsertPhysicalDiskMinutes(rows))
        {
            _physicalMinuteAccumulator.Acknowledge(
                snapshot, currentMinuteUtc, acknowledgeCurrentMinute);
        }
    }

    /// <summary>
    /// 物理盘分钟写入按提交顺序串行执行:后提交的快照总是后落库,
    /// 避免旧后台任务晚完成时用旧桶覆盖暂停/关闭刚写入的完整桶。
    /// </summary>
    private Task RunPhysicalDiskMinutePersist(Action action)
    {
        // 在同一把锁内完成"取前序 + 排队 + 更新队尾",并发提交也不会插队。
        lock (_physicalPersistGate)
        {
            var previous = _physicalPersistTail;
            var task = RunDiskMinutePersist(() =>
            {
                try { previous.Wait(); } catch { /* 前序失败不阻断后续快照 */ }
                action();
            });
            if (!ReferenceEquals(task, Task.CompletedTask))
            {
                _physicalPersistTail = task;
            }
            return task;
        }
    }

    private void WaitForPhysicalDiskMinuteWrites()
    {
        Task tail;
        lock (_physicalPersistGate)
        {
            tail = _physicalPersistTail;
        }
        if (tail.IsCompleted) return;
        try { tail.Wait(); } catch { /* 前序失败不阻断同步尾段写入 */ }
    }

    /// <summary>物理盘实时汇总(本次启动后),供概览/磁盘页使用。</summary>
    internal (long ReadBytes, long WriteBytes) GetPhysicalSinceStartTotals()
    {
        var aggregator = _physicalAggregator;
        if (aggregator is null) return (0, 0);
        long read = 0, write = 0;
        foreach (var acc in aggregator.GetAccumulators().Values)
        {
            read += acc.SinceStartReadBytes;
            write += acc.SinceStartWriteBytes;
        }
        return (read, write);
    }

    /// <summary>
    /// 展示顺序与采集顺序解耦:按最小盘符升序(C→D→E),无盘符排最后;
    /// 用 Move 调整原集合,保留同一 ViewModel 的曲线、累计和状态。
    /// </summary>
    private void ReorderPhysicalDisks()
    {
        if (PhysicalDisks.Count < 2) return;
        var ordered = PhysicalDisks
            .OrderBy(vm => vm.SortDriveLetter, StringComparer.Ordinal)
            .ThenBy(vm => vm.Device.Number)
            .ToList();
        for (var target = 0; target < ordered.Count; target++)
        {
            var current = PhysicalDisks.IndexOf(ordered[target]);
            if (current >= 0 && current != target)
            {
                PhysicalDisks.Move(current, target);
            }
        }
    }

    private void RefreshPhysicalDiskSummaries()
    {
        var totals = GetPhysicalSinceStartTotals();
        PhysicalTotalReadText = FormatHelper.FormatBytes(totals.ReadBytes);
        PhysicalTotalWriteText = FormatHelper.FormatBytes(totals.WriteBytes);
        PhysicalDeviceCountText = PhysicalDisks.Count == 0
            ? L.Get("PhysicalDisk.Count.None")
            : L.Plural("PhysicalDisk.Count.Singular", "PhysicalDisk.Count.Plural", PhysicalDisks.Count, PhysicalDisks.Count);
        OnPropertyChanged(nameof(OverviewHighestWriteName));
        OnPropertyChanged(nameof(OverviewHighestWriteRateText));
        OnPropertyChanged(nameof(OverviewHighestReadName));
        OnPropertyChanged(nameof(OverviewHighestReadRateText));
        OnPropertyChanged(nameof(PhysicalDiskStatusSummaryText));
        OnPropertyChanged(nameof(HasPhysicalDiskStatus));
        OnPropertyChanged(nameof(DiskSummaryOnlineText));
        OnPropertyChanged(nameof(DiskSummaryAlertText));
        OnPropertyChanged(nameof(DiskTotalWriteSpeedText));
        OnPropertyChanged(nameof(DiskTotalReadSpeedText));
        OnPropertyChanged(nameof(DiskTotalSpeedText));
        OnPropertyChanged(nameof(DiskHighestWriteName));
        OnPropertyChanged(nameof(DiskHighestWriteSpeed));
        OnPropertyChanged(nameof(DiskHighestReadName));
        OnPropertyChanged(nameof(DiskHighestReadSpeed));
        OnPropertyChanged(nameof(PhysicalDiskEmptyStateText));
        OnPropertyChanged(nameof(PhysicalDiskCountLabelText));
    }

    public string PhysicalDiskEmptyStateText => string.IsNullOrWhiteSpace(PhysicalDiskStatusText)
        ? L.Get("PhysicalDisk.Empty.Discovering")
        : PhysicalDiskStatusText;

    [ObservableProperty]
    private string _physicalTotalReadText = "0 B";

    [ObservableProperty]
    private string _physicalTotalWriteText = "0 B";

    [ObservableProperty]
    private string _physicalDeviceCountText = L.Get("PhysicalDisk.Count.None");

    public bool HasPhysicalDiskStatus => !string.IsNullOrWhiteSpace(PhysicalDiskStatusText);

    public string PhysicalDiskStatusSummaryText => PhysicalDiskStatusText ?? string.Empty;

}
