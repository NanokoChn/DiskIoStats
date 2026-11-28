namespace DiskIoStats.History;

/// <summary>
/// 物理磁盘设备层分钟记录(对应 physical_disk_minute_stats 一行)。
/// 独立于卷/应用表,避免旧程序把两层相加;同一主键写入时按完整桶覆盖。
/// </summary>
internal sealed record PhysicalDiskMinuteStat(
    long SessionId,
    string DeviceKey,
    string Label,
    DateTime MinuteStartUtc,
    long ReadBytes,
    long WriteBytes,
    long PeakReadBps,
    long PeakWriteBps,
    int SampleCount);

/// <summary>物理盘历史查询条件:提供半开 UTC 区间,或正数会话 ID。</summary>
internal readonly record struct PhysicalDiskHistoryFilter(
    DateTime? FromUtc = null,
    DateTime? ToUtcExclusive = null,
    long? SessionId = null);

/// <summary>单块物理盘在查询范围内的汇总。</summary>
internal sealed record PhysicalDiskTotals(
    string DeviceKey,
    string Label,
    long ReadBytes,
    long WriteBytes,
    long PeakReadBps,
    long PeakWriteBps,
    int ObservedMinutes);

/// <summary>
/// 物理盘历史查询结果:Trend 为按分钟跨盘汇总的线,Disks 为按稳定键分组的分盘总量。
/// 空分钟不补 0;有记录且实测为 0 的分钟保留 0。
/// </summary>
internal sealed record PhysicalDiskHistoryRange(
    IReadOnlyList<DiskIoMinutePoint> Trend,
    IReadOnlyList<PhysicalDiskTotals> Disks);

/// <summary>物理盘按本地日聚合(供日报柱状图与周报)。</summary>
internal sealed record PhysicalDiskDailyTotal(
    DateTime Day, long ReadBytes, long WriteBytes, int ObservedMinutes);

/// <summary>物理盘按本地日×设备聚合,供周报校验两期设备集合与逐日覆盖。</summary>
internal sealed record PhysicalDiskDailyDeviceTotal(
    DateTime Day,
    string DeviceKey,
    long ReadBytes,
    long WriteBytes,
    int ObservedMinutes);

/// <summary>
/// 同一读事务内取得的物理日报底表:按设备行用于覆盖校验,
/// 按日去重分钟行用于展示观测分钟,避免两次查询之间新落盘分钟造成口径错位。
/// </summary>
internal sealed record PhysicalDiskDailyReport(
    IReadOnlyList<PhysicalDiskDailyDeviceTotal> ByDevice,
    IReadOnlyList<PhysicalDiskDailyTotal> DistinctMinutes);

/// <summary>物理盘按本地日×小时聚合(供日报全局热力图)。</summary>
internal sealed record PhysicalDiskHourCell(
    DateTime Day, int Hour, long ReadBytes, long WriteBytes)
{
    public long TotalBytes => ReadBytes + WriteBytes;
}
