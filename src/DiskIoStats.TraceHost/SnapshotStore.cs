using System.Collections.Concurrent;
using DiskIoStats.Attribution.Contracts;

namespace DiskIoStats.TraceHost;

/// <summary>
/// 固定周期快照的有限历史缓存(文档 §8.2:"保留有限数量的最近快照")。
///
/// 线程安全:快照由定时器线程写入,由 IPC 服务线程读取(WP-F 实现)。
/// 使用 ConcurrentQueue + 容量上限,超出时丢弃最旧快照。
///
/// 语义:
/// - <see cref="Add"/> 添加新快照,超出容量时丢弃最旧
/// - <see cref="GetLatest"/> 返回最新快照(可能为 null)
/// - <see cref="GetAfter"/> 返回序列号大于 afterSequence 的所有快照(按序列号升序)
/// - 客户端可重试读取同一序列号,IPC 失败不消费数据
/// </summary>
public sealed class SnapshotStore
{
    private readonly ConcurrentQueue<SnapshotRecord> _queue = new();
    private readonly int _maxCapacity;
    private SnapshotRecord? _latest;
    private long _latestSequence;

    /// <param name="maxCapacity">保留的最近快照数量,超出时丢弃最旧。默认 16(覆盖最近 ~80s @ 5s 间隔)。</param>
    public SnapshotStore(int maxCapacity = 16)
    {
        if (maxCapacity < 1) throw new ArgumentOutOfRangeException(nameof(maxCapacity), "容量必须 >= 1");
        _maxCapacity = maxCapacity;
    }

    /// <summary>当前缓存的快照数量(诊断用)。</summary>
    public int Count => _queue.Count;

    /// <summary>最新快照的序列号(0 表示尚无快照)。</summary>
    public long LatestSequence => _latestSequence;

    /// <summary>添加新快照。超出容量时丢弃最旧。线程安全。</summary>
    public void Add(SnapshotRecord snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _queue.Enqueue(snapshot);
        // 单独维护最新快照引用:ConcurrentQueue.TryPeek 返回头部(最旧),无法直接取最新
        Volatile.Write(ref _latest, snapshot);
        Interlocked.Exchange(ref _latestSequence, snapshot.SequenceNumber);

        // 容量控制:丢弃最旧快照
        while (_queue.Count > _maxCapacity && _queue.TryDequeue(out _))
        {
            // 丢弃
        }
    }

    /// <summary>获取最新快照(可能为 null)。线程安全。</summary>
    public SnapshotRecord? GetLatest()
    {
        return Volatile.Read(ref _latest);
    }

    /// <summary>
    /// 获取序列号大于 afterSequence 的所有快照(按序列号升序)。
    /// 用于客户端"按序列号增量读取"(文档 §10.1 GetSnapshotsAsync(afterSequence))。
    /// afterSequence=0 返回所有缓存快照。
    /// 线程安全。
    /// </summary>
    public IReadOnlyList<SnapshotRecord> GetAfter(long afterSequence)
    {
        var result = new List<SnapshotRecord>();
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

    /// <summary>清空所有快照(宿主停止时调用)。</summary>
    public void Clear()
    {
        while (_queue.TryDequeue(out _)) { }
        Volatile.Write(ref _latest, null);
        Interlocked.Exchange(ref _latestSequence, 0);
    }
}
