using System.Management;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;

namespace DiskIoStats.Collector;

/// <summary>
/// 通过 WMI MSFT_Disk / MSFT_Partition 读取物理盘身份与卷映射。
/// 查询在后台刷新,采样 tick 只读取最近一次快照,不重复查询 WMI。
/// </summary>
internal sealed class WmiPhysicalDiskTopologyProvider : IPhysicalDiskTopologyProvider
{
    private const string StorageNamespace = @"\\.\root\Microsoft\Windows\Storage";
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan FailureRetryInterval = TimeSpan.FromSeconds(15);

    private readonly object _gate = new();
    private readonly Func<PhysicalDiskTopologySnapshot> _query;
    private PhysicalDiskTopologySnapshot? _snapshot;
    private DateTime _lastRefreshAt;
    private long _revision;
    private bool _lastRefreshFailed;
    private bool _refreshRunning;
    private bool _disposed;

    public WmiPhysicalDiskTopologyProvider()
        : this(static () => QueryTopology())
    {
        RequestRefresh();
    }

    /// <summary>测试接缝:注入清单读取,验证刷新失败/恢复时的快照与版本语义。</summary>
    internal WmiPhysicalDiskTopologyProvider(Func<PhysicalDiskTopologySnapshot> query)
    {
        _query = query ?? throw new ArgumentNullException(nameof(query));
    }

    public PhysicalDiskTopologySnapshot GetSnapshot()
    {
        lock (_gate)
        {
            if (_snapshot is null)
            {
                return new PhysicalDiskTopologySnapshot(
                    Array.Empty<PhysicalDiskDescriptor>(), false, L.Get("PhysicalDisk.Topology.Loading"));
            }
            var interval = _lastRefreshFailed ? FailureRetryInterval : RefreshInterval;
            if (DateTime.UtcNow - _lastRefreshAt >= interval)
            {
                RequestRefreshLocked();
            }
            return _snapshot;
        }
    }

    public void RequestRefresh()
    {
        lock (_gate)
        {
            RequestRefreshLocked();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
    }

    private void RequestRefreshLocked()
    {
        if (_disposed || _refreshRunning) return;
        _refreshRunning = true;
        _ = Task.Run(Refresh);
    }

    private void Refresh()
    {
        PhysicalDiskTopologySnapshot snapshot;
        try
        {
            snapshot = _query();
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "WmiPhysicalDiskTopologyProvider.Refresh");
            snapshot = new PhysicalDiskTopologySnapshot(
                Array.Empty<PhysicalDiskDescriptor>(), false,
                L.Format("PhysicalDisk.Topology.Unavailable", ex.Message));
        }

        lock (_gate)
        {
            _refreshRunning = false;
            if (_disposed) return;
            // 刷新失败时不得继续把旧清单当作已确认身份使用;保留失败状态,
            // 由采集器暂停记账并按更短间隔重试,直到新的成功清单返回。
            _lastRefreshFailed = !snapshot.IsKnown;
            if (snapshot.IsKnown)
            {
                _revision++;
                snapshot = snapshot with { Revision = _revision };
            }
            _snapshot = snapshot;
            _lastRefreshAt = DateTime.UtcNow;
        }
    }

    /// <summary>同步执行一次刷新(仅供测试驱动状态机)。</summary>
    internal void RefreshSynchronouslyForTesting() => Refresh();

    private static PhysicalDiskTopologySnapshot QueryTopology()
    {
        var partitions = QueryPartitions(out var partitionError);
        var devices = new List<PhysicalDiskDescriptor>();
        var query = new ObjectQuery(
            "SELECT Number, UniqueIdFormat, UniqueId, Model, SerialNumber FROM MSFT_Disk");
        var scope = new ManagementScope(StorageNamespace);
        using var searcher = new ManagementObjectSearcher(scope, query);
        using var collection = searcher.Get();
        foreach (var raw in collection)
        {
            using var disk = (ManagementObject)raw;
            if (ToUInt32(disk["Number"]) is not { } number) continue;
            var model = ToText(disk["Model"]);
            var serial = ToText(disk["SerialNumber"]);
            var label = BuildLabel(number, model, serial);
            partitions.TryGetValue(number, out var volumes);
            devices.Add(new PhysicalDiskDescriptor(
                number,
                ToText(disk["UniqueIdFormat"]),
                ToText(disk["UniqueId"]),
                label,
                volumes ?? new List<string>(),
                model));
        }
        return new PhysicalDiskTopologySnapshot(
            devices,
            true,
            partitionError is null ? null : L.Format("PhysicalDisk.Topology.PartitionMapUnavailable", partitionError));
    }

    private static Dictionary<uint, List<string>> QueryPartitions(out string? error)
    {
        error = null;
        var result = new Dictionary<uint, List<string>>();
        try
        {
            var query = new ObjectQuery("SELECT DiskNumber, DriveLetter FROM MSFT_Partition");
            var scope = new ManagementScope(StorageNamespace);
            using var searcher = new ManagementObjectSearcher(scope, query);
            using var collection = searcher.Get();
            foreach (var raw in collection)
            {
                using var partition = (ManagementObject)raw;
                if (ToUInt32(partition["DiskNumber"]) is not { } number) continue;
                var letter = ParseDriveLetter(partition["DriveLetter"]);
                if (letter is null) continue;
                if (!result.TryGetValue(number, out var letters))
                {
                    letters = new List<string>();
                    result[number] = letters;
                }
                if (!letters.Contains(letter, StringComparer.OrdinalIgnoreCase))
                {
                    letters.Add(letter);
                }
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        return result;
    }

    internal static string BuildLabel(uint number, string? model, string? serial)
    {
        var hasModel = !string.IsNullOrWhiteSpace(model);
        var hasSerial = !string.IsNullOrWhiteSpace(serial)
            && !string.Equals(model, serial, StringComparison.OrdinalIgnoreCase);
        if (hasModel && hasSerial) return $"{model} ({serial})";
        if (hasModel) return model!;
        if (hasSerial) return serial!;
        return L.Format("PhysicalDisk.Title.ByNumber", number);
    }

    internal static string? ParseDriveLetter(object? raw)
    {
        switch (raw)
        {
            case null:
                return null;
            case string text when text.Length > 0:
                return NormalizeLetter(text[0]);
            case char character:
                return NormalizeLetter(character);
            default:
                try
                {
                    var code = Convert.ToUInt16(raw);
                    return code is >= 'A' and <= 'Z' ? $"{(char)code}:" : null;
                }
                catch
                {
                    return null;
                }
        }
    }

    private static string? NormalizeLetter(char letter)
    {
        var upper = char.ToUpperInvariant(letter);
        return upper is >= 'A' and <= 'Z' ? $"{upper}:" : null;
    }

    private static uint? ToUInt32(object? raw)
    {
        if (raw is null) return null;
        try
        {
            return Convert.ToUInt32(raw);
        }
        catch
        {
            return null;
        }
    }

    private static string? ToText(object? raw)
    {
        var text = Convert.ToString(raw)?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }
}
