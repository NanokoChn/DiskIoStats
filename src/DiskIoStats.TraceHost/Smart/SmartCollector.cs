using System.Collections.Concurrent;
using DiskIoStats.Attribution.Contracts;

namespace DiskIoStats.TraceHost.Smart;

/// <summary>
/// SMART 快照缓存记录(IPC 传输层,对应一次轮询的所有物理盘快照)。
/// </summary>
public sealed class SmartSnapshotEntry
{
    public long SequenceNumber { get; init; }
    public DateTime GeneratedAt { get; init; }
    public Guid HostInstanceId { get; init; }
    public IReadOnlyList<SmartDiskSnapshot> Disks { get; init; } = Array.Empty<SmartDiskSnapshot>();
}

/// <summary>
/// SMART 采集调度器:独立 Timer 定期枚举物理盘并读取 SMART,包装为快照存入环形缓存。
///
/// 设计要点(响应审查 P1-4/P1-6):
/// - 独立于 ETW 的 SnapshotStore,有自己的序号空间和 Timer。
/// - 构造接收 HostInstanceId,快照携带该字段供客户端检测重启。
/// - 首次启动立即采集(dueTime=0),后续按 interval 周期采集。
/// - 环形缓存容量按 interval 动态计算,保证至少 8 小时窗口。
/// - 线程安全:Timer 线程写入,IPC 线程读取,用 ConcurrentQueue + Volatile。
/// - 读取失败不抛异常,返回带 Error 的 snapshot(分层降级)。
/// </summary>
public sealed class SmartCollector : IDisposable
{
    private readonly Guid _hostInstanceId;
    private readonly PhysicalDiskEnumerator _enumerator;
    private readonly SmartReader _reader;
    private readonly int _intervalSeconds;
    private readonly ConcurrentQueue<SmartSnapshotEntry> _queue = new();
    private readonly int _maxCapacity;
    private SmartSnapshotEntry? _latest;
    private long _latestSequence;
    private long _sequenceCounter;
    private Timer? _timer;
    private volatile bool _disposed;
    private volatile bool _running;

    /// <param name="hostInstanceId">宿主实例 ID(每次启动生成新 Guid,客户端检测重启用)。</param>
    /// <param name="enumerator">物理盘枚举器。</param>
    /// <param name="reader">SMART 读取器。</param>
    /// <param name="intervalSeconds">轮询间隔(秒,最小 1800)。</param>
    public SmartCollector(Guid hostInstanceId, PhysicalDiskEnumerator enumerator, SmartReader reader, int intervalSeconds)
    {
        _hostInstanceId = hostInstanceId;
        _enumerator = enumerator ?? throw new ArgumentNullException(nameof(enumerator));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));

        if (intervalSeconds < 1800) intervalSeconds = 1800;
        _intervalSeconds = intervalSeconds;

        // 环形缓存容量:保证至少 8 小时窗口。
        // 8h / interval = 8*3600 / interval。最小 16 条(覆盖最小间隔 1800s 的 8h = 16 条)。
        var capacity = (8 * 3600) / intervalSeconds;
        if (capacity < 16) capacity = 16;
        _maxCapacity = capacity;
    }

    /// <summary>最新快照序列号(0 = 尚无快照)。</summary>
    public long LatestSequence => Volatile.Read(ref _latestSequence);

    /// <summary>当前缓存数量(诊断用)。</summary>
    public int Count => _queue.Count;

    /// <summary>启动采集 Timer。重复调用安全(已运行则 no-op)。</summary>
    public void Start()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SmartCollector));
        if (_running) return;
        _running = true;

        // dueTime=0:立即首次采集(响应审查 P1-4"立即首次采集")
        // period=interval:后续周期采集
        _timer = new Timer(CollectTick, null,
            dueTime: TimeSpan.Zero,
            period: TimeSpan.FromSeconds(_intervalSeconds));
    }

    /// <summary>
    /// 获取序列号大于 afterSequence 的所有 SMART 快照(按序列号升序)。
    /// afterSequence=0 返回所有缓存快照。线程安全。
    /// </summary>
    public IReadOnlyList<SmartSnapshotEntry> GetAfter(long afterSequence)
    {
        var result = new List<SmartSnapshotEntry>();
        foreach (var s in _queue)
        {
            if (s.SequenceNumber > afterSequence)
            {
                result.Add(s);
            }
        }
        result.Sort((a, b) => a.SequenceNumber.CompareTo(b.SequenceNumber));
        return result;
    }

    /// <summary>获取最新快照(可能为 null)。线程安全。</summary>
    public SmartSnapshotEntry? GetLatest()
    {
        return Volatile.Read(ref _latest);
    }

    /// <summary>清空缓存(宿主停止时调用)。</summary>
    public void Clear()
    {
        while (_queue.TryDequeue(out _)) { }
        Volatile.Write(ref _latest, null);
        Interlocked.Exchange(ref _latestSequence, 0);
    }

    /// <summary>
    /// LBA × 扇区大小换算为字节数(防溢出):
    /// checked 乘法溢出、输入为负或扇区大小非法时返回 null,避免回绕成负数写入快照。
    /// </summary>
    internal static long? ComputeTotalBytes(long? lba, int sectorSize)
    {
        if (!lba.HasValue || lba.Value < 0 || sectorSize <= 0) return null;
        try
        {
            return checked(lba.Value * (long)sectorSize);
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    /// <summary>Timer callback:枚举物理盘 + 读取 SMART + 存入缓存。</summary>
    private void CollectTick(object? state)
    {
        if (_disposed || !_running) return;

        SmartSnapshotEntry entry;
        try
        {
            var disks = _enumerator.Enumerate();
            var snapshots = new List<SmartDiskSnapshot>(disks.Count);

            foreach (var disk in disks)
            {
                var reading = _reader.ReadSmart(disk);

                // 采集 DTO -> IPC DTO 映射:
                // TotalLba × LogicalSectorSize = TotalBytes(采集侧换算)
                // NVMe 侧 LogicalSectorSize 承载 spec 固定的 512000(千个 512 字节块),换算可靠。
                // SATA 侧 241/242 的计数单位由厂商自定义:本机 LITEON CV1-8B256-HP 实测
                // Δ241=16 / 512 MiB、Δ241=64 / 2 GiB、Δ242=64 / 2 GiB(未缓冲读),即单位为 32 MiB,
                // 按 BytesPerSector=512 换算会低估 65536 倍。因此该字节数只能作为"按 512 字节 LBA
                // 假设的估计值",对账层必须按盘标定单位后才能把它当增量真值。
                // 读侧换算表在主程序 DiskIoStats/History/DeviceCounterUnits.cs(只登记实测过的型号);
                // 采集侧维持 512 编码不动,历史行量纲不变,新老快照可用同一套换算。
                long? totalBytesWritten = ComputeTotalBytes(reading.TotalLbaWritten, reading.LogicalSectorSize);
                long? totalBytesRead = ComputeTotalBytes(reading.TotalLbaRead, reading.LogicalSectorSize);

                snapshots.Add(new SmartDiskSnapshot(
                    PhysicalSerial: reading.SerialNumber,
                    Model: reading.Model,
                    LogicalDrives: reading.LogicalDrives,
                    PowerOnHours: reading.PowerOnHours,
                    WearPercent: reading.WearPercent,
                    TotalBytesWritten: totalBytesWritten,
                    TotalBytesRead: totalBytesRead,
                    Transport: reading.Transport,
                    Error: reading.Error));
            }

            var seq = Interlocked.Increment(ref _sequenceCounter);
            entry = new SmartSnapshotEntry
            {
                SequenceNumber = seq,
                GeneratedAt = DateTime.UtcNow,
                HostInstanceId = _hostInstanceId,
                Disks = snapshots
            };
        }
        catch (Exception)
        {
            // 采集异常不终止 Timer,等待下次 tick 重试
            return;
        }

        _queue.Enqueue(entry);
        Volatile.Write(ref _latest, entry);
        Interlocked.Exchange(ref _latestSequence, entry.SequenceNumber);

        // 容量控制:丢弃最旧
        while (_queue.Count > _maxCapacity && _queue.TryDequeue(out _)) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;

        var timer = _timer;
        _timer = null;
        timer?.Dispose();

        Clear();
    }
}
