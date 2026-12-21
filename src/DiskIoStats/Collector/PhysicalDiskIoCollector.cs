using DiskIoStats.Localization;
using DiskIoStats.Models;

namespace DiskIoStats.Collector;

/// <summary>可确认身份的物理磁盘。Key 是设备历史身份,Number 只用于当期计数关联。</summary>
public sealed record PhysicalDiskDevice(
    string Key, string Label, uint Number, IReadOnlyList<string> VolumeIds, string? Model = null);

/// <summary>单个物理盘的本轮读数。Interval 为 null 表示本轮没有可信差分。</summary>
internal sealed record PhysicalDiskReading(PhysicalDiskDevice Device, DiskSample? Interval);

/// <summary>
/// 一轮物理盘采集结果。TopologyKnown=false 时调用方不得据此移除已显示设备。
/// StatusText 给出计数器/身份/清单的降级原因。
/// </summary>
internal sealed record PhysicalDiskBatch(
    IReadOnlyList<PhysicalDiskReading> Readings, bool TopologyKnown, string? StatusText);

/// <summary>Windows PhysicalDisk 实例的一帧原始累计计数。null 表示该方向读取失败。</summary>
internal readonly record struct PhysicalDiskCounterFrame(string InstanceName, long? ReadRaw, long? WriteRaw);

/// <summary>物理磁盘计数器边界(生产=PerformanceCounter,测试=受控帧)。</summary>
internal interface IPhysicalDiskCounterSource : IDisposable
{
    IReadOnlyList<PhysicalDiskCounterFrame> Read();
}

/// <summary>物理磁盘清单描述,不含历史键;键由采集器按 UniqueId 确认结果分配。</summary>
internal sealed record PhysicalDiskDescriptor(
    uint Number,
    string? UniqueIdFormat,
    string? UniqueId,
    string Label,
    IReadOnlyList<string> VolumeIds,
    string? Model = null);

/// <summary>
/// 清单快照。IsKnown 只表示本轮设备清单可用于退出现存设备。
/// Revision 每次成功刷新递增,供采集器确认"设备变化后是否已取得新清单"。
/// </summary>
internal sealed record PhysicalDiskTopologySnapshot(
    IReadOnlyList<PhysicalDiskDescriptor> Devices,
    bool IsKnown,
    string? StatusText,
    long Revision = 0);

/// <summary>物理磁盘清单边界(生产=WMI 异步刷新,测试=固定清单)。</summary>
internal interface IPhysicalDiskTopologyProvider : IDisposable
{
    PhysicalDiskTopologySnapshot GetSnapshot();

    /// <summary>请求尽快重新读取清单(设备变化时缩短最长 3 分钟的陈旧窗口)。</summary>
    void RequestRefresh();
}

internal interface IPhysicalDiskIoCollector : IDisposable
{
    PhysicalDiskBatch Collect();
    void DiscardIntervalBaseline();
}

/// <summary>
/// 物理磁盘设备层读写采集器。从 PhysicalDisk 类别读取两个累计字节计数器,
/// 按可确认设备身份差分出区间字节;盘号只用于当期计数关联,不进入历史键。
/// </summary>
internal sealed class PhysicalDiskIoCollector : IPhysicalDiskIoCollector
{
    /// <summary>同一秒内重复采样时限制速率放大;区间字节本身不受影响。</summary>
    private const double MinRateDeltaSeconds = 0.2;

    private readonly IPhysicalDiskCounterSource _counterSource;
    private readonly IPhysicalDiskTopologyProvider _topology;
    private readonly Func<DateTime> _clock;
    private readonly Func<double> _monotonicSeconds;
    private readonly object _gate = new();
    private readonly Dictionary<uint, CounterBaseline> _baselines = new();
    private readonly Dictionary<uint, TemporaryIdentity> _temporaryIdentities = new();

    /// <summary>
    /// 盘号 → 身份待确认状态。计数回退/实例名变化或实例缺席都会进入此表;
    /// 缺席后必须等实例重现并取得更新清单版本,才允许重新建立可信基线。
    /// </summary>
    private readonly Dictionary<uint, IdentitySuspect> _identitySuspects = new();

    private readonly string _collectorInstanceToken = Guid.NewGuid().ToString("N");
    private IReadOnlyList<PhysicalDiskDevice> _lastKnownDevices = Array.Empty<PhysicalDiskDevice>();
    private long _lastTopologyRevision;
    private bool _hasKnownTopology;
    private int _temporarySequence;
    private bool _disposed;

    public PhysicalDiskIoCollector()
        : this(
            new PerformanceCounterPhysicalDiskCounterSource(),
            new WmiPhysicalDiskTopologyProvider(),
            static () => DateTime.Now,
            static () => System.Diagnostics.Stopwatch.GetTimestamp()
                / (double)System.Diagnostics.Stopwatch.Frequency)
    {
    }

    internal PhysicalDiskIoCollector(
        IPhysicalDiskCounterSource counterSource,
        IPhysicalDiskTopologyProvider topology,
        Func<DateTime>? clock = null,
        Func<double>? monotonicSeconds = null)
    {
        _counterSource = counterSource ?? throw new ArgumentNullException(nameof(counterSource));
        _topology = topology ?? throw new ArgumentNullException(nameof(topology));
        _clock = clock ?? (static () => DateTime.Now);
        _monotonicSeconds = monotonicSeconds ?? (static () => System.Diagnostics.Stopwatch.GetTimestamp()
            / (double)System.Diagnostics.Stopwatch.Frequency);
    }

    public PhysicalDiskBatch Collect()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return new PhysicalDiskBatch(
                    Array.Empty<PhysicalDiskReading>(), false, L.Get("PhysicalDisk.Collector.Disposed"));
            }

            var topology = _topology.GetSnapshot();
            if (!topology.IsKnown)
            {
                // 清单不可用:保留上次可确认设备用于展示,但不得据此移除或差分;
                // 期间无法核验身份,临时身份与待确认标记一律作废,恢复后重新确认。
                _baselines.Clear();
                _temporaryIdentities.Clear();
                _identitySuspects.Clear();
                var retained = _hasKnownTopology
                    ? _lastKnownDevices
                        .Select(d => new PhysicalDiskReading(d, null))
                        .ToList()
                    : new List<PhysicalDiskReading>();
                return new PhysicalDiskBatch(
                    retained, false, topology.StatusText ?? L.Get("PhysicalDisk.Collector.TopologyUnavailable"));
            }

            var notes = new List<string>();
            var accepted = ResolveDevices(topology.Devices, notes);
            _hasKnownTopology = true;
            if (topology.Revision > _lastTopologyRevision)
            {
                // 版本号只记录最近一次成功清单;是否解除待确认按设备在后续轮次单独判断,
                // 避免一次发生在实例重现之前的刷新被误当成身份确认。
                _lastTopologyRevision = topology.Revision;
            }

            IReadOnlyList<PhysicalDiskCounterFrame> frames;
            try
            {
                frames = _counterSource.Read();
            }
            catch (Exception ex)
            {
                _baselines.Clear();
                var devices = accepted
                    .Select(descriptor => BuildDevice(descriptor))
                    .ToList();
                _lastKnownDevices = devices;
                notes.Add(L.Format("PhysicalDisk.Collector.CounterReadFailed", ex.Message));
                return new PhysicalDiskBatch(
                    devices.Select(d => new PhysicalDiskReading(d, null)).ToList(),
                    true,
                    string.Join(";", notes));
            }

            var framesByNumber = new Dictionary<uint, PhysicalDiskCounterFrame>();
            var duplicateNumbers = new HashSet<uint>();
            foreach (var frame in frames)
            {
                if (string.Equals(frame.InstanceName, "_Total", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (TryParseDiskNumber(frame.InstanceName) is not { } number)
                {
                    continue;
                }
                if (!framesByNumber.TryAdd(number, frame))
                {
                    duplicateNumbers.Add(number);
                }
            }

            if (duplicateNumbers.Count > 0)
            {
                notes.Add(L.Get("PhysicalDisk.Collector.DuplicateInstances"));
            }

            var activeNumbers = accepted.Select(d => d.Number).ToHashSet();
            foreach (var stale in _baselines.Keys.Where(k => !activeNumbers.Contains(k)).ToList())
            {
                _baselines.Remove(stale);
            }
            foreach (var stale in _temporaryIdentities.Keys.Where(k => !activeNumbers.Contains(k)).ToList())
            {
                _temporaryIdentities.Remove(stale);
            }
            foreach (var stale in _identitySuspects.Keys.Where(k => !activeNumbers.Contains(k)).ToList())
            {
                _identitySuspects.Remove(stale);
            }

            var now = _clock();
            var monotonicNow = _monotonicSeconds();
            var readings = new List<PhysicalDiskReading>(accepted.Count);
            foreach (var descriptor in accepted.OrderBy(d => d.Number))
            {
                var device = BuildDevice(descriptor);
                PhysicalDiskCounterFrame frame = default;
                var hasFrame = !duplicateNumbers.Contains(descriptor.Number)
                    && framesByNumber.TryGetValue(descriptor.Number, out frame);
                if (!hasFrame
                    || frame.ReadRaw is not { } readRaw
                    || frame.WriteRaw is not { } writeRaw)
                {
                    var hadBaseline = _baselines.Remove(descriptor.Number);
                    if (!duplicateNumbers.Contains(descriptor.Number) && !hasFrame
                        && (hadBaseline || _identitySuspects.ContainsKey(descriptor.Number)))
                    {
                        // 实例缺席可能是同号换盘的前兆;保留盘号待确认状态,避免同名重现后
                        // 直接续用旧身份基线。无基线的长期缺测设备不反复触发刷新。
                        MarkMissingInstance(descriptor.Number, notes);
                    }
                    else if (hasFrame
                        && _identitySuspects.TryGetValue(descriptor.Number, out var irregular))
                    {
                        MarkInstanceReappeared(irregular, notes);
                    }
                    readings.Add(new PhysicalDiskReading(device, null));
                    continue;
                }

                CounterBaseline? previous =
                    _baselines.TryGetValue(descriptor.Number, out var found) ? found : null;
                IdentitySuspect? suspect = _identitySuspects.TryGetValue(descriptor.Number, out var pending)
                    ? pending
                    : null;
                if (suspect is null)
                {
                    var deviceChanged = previous is { } prior
                        && (!string.Equals(prior.InstanceName, frame.InstanceName, StringComparison.Ordinal)
                            || readRaw < prior.ReadRaw
                            || writeRaw < prior.WriteRaw);
                    if (deviceChanged)
                    {
                        // 计数实例名变化或计数回退说明盘号背后的设备/实例已更换:
                        // 先作废旧映射与差分,等新清明确认身份后再记账。
                        suspect = MarkChangedInstance(descriptor.Number, notes);
                    }
                }
                else if (!suspect.FrameSeenSinceMark)
                {
                    // 缺席后以同名重现:先刷新,并要求获得重现之后的新清单版本。
                    MarkInstanceReappeared(suspect, notes);
                }
                else if (_lastTopologyRevision > suspect.RequiredRevision)
                {
                    // 只有实例在场时收到的新清单才算确认;发生在缺席期间的刷新不能自证。
                    _identitySuspects.Remove(descriptor.Number);
                    suspect = null;
                }

                DiskSample? interval = null;
                if (suspect is null
                    && previous is { } last
                    && string.Equals(last.DeviceKey, device.Key, StringComparison.Ordinal))
                {
                    var readBytes = readRaw >= last.ReadRaw ? readRaw - last.ReadRaw : 0;
                    var writeBytes = writeRaw >= last.WriteRaw ? writeRaw - last.WriteRaw : 0;
                    var deltaSeconds = monotonicNow - last.AtMonotonic;
                    interval = new DiskSample(
                        device.Key,
                        ToRate(readBytes, deltaSeconds),
                        ToRate(writeBytes, deltaSeconds),
                        now)
                    {
                        IntervalReadBytes = readBytes,
                        IntervalWriteBytes = writeBytes
                    };
                }

                _baselines[descriptor.Number] = new CounterBaseline(
                    device.Key, frame.InstanceName, readRaw, writeRaw, monotonicNow);
                readings.Add(new PhysicalDiskReading(device, interval));
            }

            if (_identitySuspects.Count > 0)
            {
                notes.Add(L.Get("PhysicalDisk.Collector.IdentityPending"));
            }

            _lastKnownDevices = readings.Select(r => r.Device).ToList();
            return new PhysicalDiskBatch(
                readings,
                true,
                notes.Count == 0 ? null : string.Join(";", notes));
        }
    }

    public void DiscardIntervalBaseline()
    {
        lock (_gate)
        {
            _baselines.Clear();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _baselines.Clear();
        }
        _counterSource.Dispose();
        _topology.Dispose();
    }

    private List<PhysicalDiskDescriptor> ResolveDevices(
        IReadOnlyList<PhysicalDiskDescriptor> descriptors, List<string> notes)
    {
        // 同号多盘或指纹冲突都不能用来把字节归到某个历史身份上。
        var numberCounts = descriptors.GroupBy(d => d.Number).ToDictionary(g => g.Key, g => g.Count());
        var fingerprintCounts = descriptors
            .Select(d => StableFingerprint(d))
            .Where(f => f is not null)
            .GroupBy(f => f!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var accepted = new List<PhysicalDiskDescriptor>(descriptors.Count);
        var rejected = 0;
        foreach (var descriptor in descriptors)
        {
            var fingerprint = StableFingerprint(descriptor);
            var identityTrusted = fingerprint is not null
                && fingerprintCounts[fingerprint] == 1
                && numberCounts[descriptor.Number] == 1;
            if (numberCounts[descriptor.Number] > 1 || (fingerprint is not null && fingerprintCounts[fingerprint] > 1))
            {
                rejected++;
            }
            if (numberCounts[descriptor.Number] > 1)
            {
                _temporaryIdentities.Remove(descriptor.Number);
                continue;
            }
            if (fingerprint is not null && fingerprintCounts[fingerprint] > 1)
            {
                _temporaryIdentities.Remove(descriptor.Number);
                continue;
            }

            if (identityTrusted)
            {
                _temporaryIdentities.Remove(descriptor.Number);
            }
            else
            {
                var signature = $"{descriptor.Label}\u001F{string.Join("\u001E", descriptor.VolumeIds)}";
                if (!_temporaryIdentities.TryGetValue(descriptor.Number, out var temporary)
                    || !string.Equals(temporary.Signature, signature, StringComparison.Ordinal))
                {
                    temporary = new TemporaryIdentity(
                        signature,
                        $"tmp:{_collectorInstanceToken}:{++_temporarySequence}");
                    _temporaryIdentities[descriptor.Number] = temporary;
                }
            }

            accepted.Add(descriptor);
        }

        if (rejected > 0)
        {
            notes.Add(L.Get("PhysicalDisk.Collector.IdentityIncomplete"));
        }
        return accepted;
    }

    private void MarkMissingInstance(uint number, List<string> notes)
    {
        if (!_identitySuspects.TryGetValue(number, out var suspect))
        {
            _identitySuspects[number] = new IdentitySuspect(
                _lastTopologyRevision, frameSeenSinceMark: false);
            _temporaryIdentities.Remove(number);
            _topology.RequestRefresh();
            notes.Add(L.Get("PhysicalDisk.Collector.InstanceMissing"));
            return;
        }

        // 再次缺席:即使缺席期间清单刷新过,也必须在重现后重新确认。
        suspect.FrameSeenSinceMark = false;
        suspect.RequiredRevision = _lastTopologyRevision;
    }

    private IdentitySuspect MarkChangedInstance(uint number, List<string> notes)
    {
        var suspect = new IdentitySuspect(_lastTopologyRevision, frameSeenSinceMark: true);
        _identitySuspects[number] = suspect;
        _temporaryIdentities.Remove(number);
        _topology.RequestRefresh();
        notes.Add(L.Get("PhysicalDisk.Collector.InstanceChanged"));
        return suspect;
    }

    private void MarkInstanceReappeared(IdentitySuspect suspect, List<string> notes)
    {
        if (suspect.FrameSeenSinceMark) return;
        suspect.FrameSeenSinceMark = true;
        suspect.RequiredRevision = _lastTopologyRevision;
        _topology.RequestRefresh();
        notes.Add(L.Get("PhysicalDisk.Collector.InstanceReappeared"));
    }

    private PhysicalDiskDevice BuildDevice(PhysicalDiskDescriptor descriptor)
    {
        var key = StableFingerprint(descriptor)
            ?? _temporaryIdentities[descriptor.Number].Key;
        var volumes = descriptor.VolumeIds
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new PhysicalDiskDevice(key, descriptor.Label, descriptor.Number, volumes, descriptor.Model);
    }

    private static string? StableFingerprint(PhysicalDiskDescriptor descriptor)
    {
        var format = descriptor.UniqueIdFormat?.Trim();
        var uniqueId = descriptor.UniqueId?.Trim();
        if (string.IsNullOrEmpty(format) || string.IsNullOrEmpty(uniqueId))
        {
            return null;
        }
        return $"uid:{format}:{uniqueId}";
    }

    private static uint? TryParseDiskNumber(string instanceName)
    {
        var span = instanceName.AsSpan().TrimStart();
        var length = 0;
        while (length < span.Length && char.IsAsciiDigit(span[length]))
        {
            length++;
        }
        if (length == 0) return null;
        return uint.TryParse(span[..length], out var number) ? number : null;
    }

    private static long ToRate(long bytes, double deltaSeconds)
    {
        if (deltaSeconds <= 0) return 0;
        var rate = bytes / Math.Max(deltaSeconds, MinRateDeltaSeconds);
        return rate >= long.MaxValue ? long.MaxValue : (long)Math.Round(rate);
    }

    private readonly record struct CounterBaseline(
        string DeviceKey, string InstanceName, long ReadRaw, long WriteRaw, double AtMonotonic);

    private readonly record struct TemporaryIdentity(string Signature, string Key);

    /// <summary>
    /// 身份待确认状态。RequiredRevision 是恢复记账前必须超过的清单版本;
    /// FrameSeenSinceMark 用于区分"仍缺席"和"已重现、等待新清单"。
    /// </summary>
    private sealed class IdentitySuspect(long requiredRevision, bool frameSeenSinceMark)
    {
        public long RequiredRevision { get; set; } = requiredRevision;

        public bool FrameSeenSinceMark { get; set; } = frameSeenSinceMark;
    }
}
