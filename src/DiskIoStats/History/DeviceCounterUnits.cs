namespace DiskIoStats.History;

/// <summary>
/// 一个设备累计计数的量纲:库里存的值(<c>smart_snapshots.total_bytes_*</c>)每 1 个计数步长代表多少
/// 采集侧字节,以及每 1 个原始计数代表多少**真实**字节;未标定时只保留采集编码,不产出真实字节。
/// </summary>
/// <param name="StoredBytesPerCount">采集侧编码:存进库的值 = 原始计数 × 该系数。</param>
/// <param name="RealBytesPerCount">真实步长:null = 没有已知真实字节,不能换算或参与真实字节判断。</param>
internal sealed record DeviceCounterUnit(int StoredBytesPerCount, long? RealBytesPerCount)
{
    /// <summary>参与判定的最小量化单位(真实字节);null = 单位未标定,不得上下偏差结论。</summary>
    internal long? QuantizationBytes => RealBytesPerCount;

    /// <summary>是否已标定(真实步长由实测确定)。</summary>
    internal bool IsCalibrated => RealBytesPerCount is not null;

    /// <summary>
    /// 将库里的采集编码字节换成真实字节。
    /// 未标定、负值、非完整采集单位或乘法溢出时返回 null,不猜测或截断量纲。
    /// </summary>
    internal long? ToKnownRealBytes(long? encodedBytes)
    {
        if (encodedBytes is null
            || RealBytesPerCount is null
            || StoredBytesPerCount <= 0
            || encodedBytes.Value < 0
            || encodedBytes.Value % StoredBytesPerCount != 0)
        {
            return null;
        }

        try
        {
            return checked((encodedBytes.Value / StoredBytesPerCount) * RealBytesPerCount.Value);
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    /// <summary>保留库里的采集编码字节;该值不能被当作真实字节展示或参与真实字节对账。</summary>
    internal long? ToEncodedBytes(long? encodedBytes) => encodedBytes;
}

/// <summary>
/// 设备累计读写计数 → 真实字节的量纲登记表(读写两侧共用,在消费侧换算:不改采集进程、不改已入库的历史行)。
///
/// 库里的 <c>total_bytes_read/written</c> 是采集侧按 <c>原始计数 × BytesPerSector</c> 折算的估计值:
/// NVMe 的 DataUnits 步长由 spec 固定为 512,000 B,采集侧已按此换算,存的就是真实字节;
/// SATA 241/242 的步长由厂商自定义(Intel/LITEON 为 32 MiB、SandForce/Apple 为 GiB、ATP 为 NAND 扇区),
/// 按 512 B 折算会低估数万倍。未登记的型号保留采集编码并判 <see cref="ReconcileState.NeedsUnitCalibration"/>,不把编码值当作真实字节。
///
/// 登记门槛:该型号的 (a) 采集侧编码确为 原始计数 × 512、(b) 真实步长由**受控读写实测**确定。
/// 不能照抄厂商手册或从 OS 统计反推 —— 反推等于用被校验的一方给校验方定标,偏差会被抹平成"在容差内"。
/// </summary>
internal static class DeviceCounterUnits
{
    /// <summary>SATA 采集侧编码:原始计数 × BytesPerSector(本机各盘均为 512)。</summary>
    private const int SataStoredBytesPerCount = 512;

    /// <summary>NVMe DataUnits:spec 固定每单位 1000 个 512 B 扇区,采集侧已按此换算。</summary>
    private static readonly DeviceCounterUnit Nvme = new(512_000, 512_000);

    /// <summary>实测过步长的型号 → 每 1 个原始计数的真实字节(读写共用同一标度)。</summary>
    private static readonly Dictionary<string, long> MeasuredModels = new(StringComparer.OrdinalIgnoreCase)
    {
        // 本机 E:。写:2026-09-21 受控写入两次各 1 GiB(合计 2 GiB,逐 MiB fsync)→ Δ241=66;
        // 读:同期未缓冲读 1 GiB → Δ242=38。见 docs/etw/GateA实验报告/IoReconciliation_2026-09-21.md。
        ["LITEON CV1-8B256-HP"] = 33_554_432,
    };

    /// <summary>读侧量纲。NVMe 恒可信;SATA 按型号查实测表;其余一律未标定。</summary>
    internal static DeviceCounterUnit ForRead(SmartSnapshotRecord? snapshot) => Resolve(snapshot);

    /// <summary>写侧量纲。本机型号读写同标度,分开留口以便按属性各自登记。</summary>
    internal static DeviceCounterUnit ForWrite(SmartSnapshotRecord? snapshot) => Resolve(snapshot);

    private static DeviceCounterUnit Resolve(SmartSnapshotRecord? snapshot)
    {
        if (snapshot is null) return new DeviceCounterUnit(SataStoredBytesPerCount, null);
        if (string.Equals(snapshot.Transport, "NVMe", StringComparison.OrdinalIgnoreCase)) return Nvme;
        var model = snapshot.Model?.Trim() ?? string.Empty;
        return MeasuredModels.TryGetValue(model, out var realBytes)
            ? new DeviceCounterUnit(SataStoredBytesPerCount, realBytes)
            : new DeviceCounterUnit(SataStoredBytesPerCount, null);
    }
}
