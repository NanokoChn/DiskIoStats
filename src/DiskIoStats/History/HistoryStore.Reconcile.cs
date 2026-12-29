using Microsoft.Data.Sqlite;

namespace DiskIoStats.History;

public sealed partial class HistoryStore
{
    // ============== 对账(设备计数 ↔ OS 逻辑盘统计):OS 半边读取 ==============

    /// <summary>
    /// 对账 OS 半边:把"某物理盘的盘符集合在 <paramref name="from"/>~<paramref name="to"/> 窗口内的
    /// OS 侧读写量"聚合成一个可判定的样本。设备半边由调用方从 <see cref="SmartSnapshotRecord"/>
    /// 相邻两条快照差分得到,状态判定在 HistoryViewModel 的纯函数里做(此处不判定)。
    ///
    /// 两个必须显式交给调用方的事实:
    /// 1) <b>整分钟对齐</b>:行 <c>minute_start = M</c> 覆盖 <c>[M, M+60s)</c>,窗口两端收缩到分钟边界
    ///    (<c>alignedFrom = ceil(from)</c>、<c>alignedTo = floor(to)</c>),只统计完整落在窗口内的分钟行;
    ///    设备侧增量需按 <see cref="OsWindowSample.AlignedSeconds"/>/<c>窗口原始秒数</c> 同比例分摊,
    ///    否则两端各差最多 1 分钟。
    /// 2) <b>OS 侧只在应用运行时存在</b>:SMART 计数连续增长,而 <c>disk_minute_stats</c> 只在会话内落盘。
    ///    窗口若跨会话(中间停过应用),OS 增量必然小于设备增量 —— 那不是测量偏差,是覆盖缺口。
    ///    故一并返回与窗口相交的会话数与覆盖秒数,由调用方按覆盖度决定"不判定"。
    ///
    /// 空闲盘缺行按 0 参与求和:<c>RecordDiskMinuteSnapshot</c> 对 delta=0 且 peak=0 的盘不落行(#23 设计),
    /// 缺分钟行不等于数据缺失,不能据此判"覆盖不足"。
    /// 盘符映射不可得(logical_drives 非法 JSON/空)时返回 <see cref="OsWindowSample.Available"/> = false,
    /// 绝不硬塞某个默认盘符或伪造 0 字节。
    /// </summary>
    public OsWindowSample QueryOsWindowSample(IReadOnlyList<string> diskIds, DateTime from, DateTime to)
    {
        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (diskIds is not null)
        {
            foreach (var d in diskIds)
            {
                var n = NormalizeDiskId(d);
                if (string.IsNullOrEmpty(n) || !seen.Add(n)) continue;
                normalized.Add(n);
            }
        }

        var fromFloor = new DateTime(from.Year, from.Month, from.Day, from.Hour, from.Minute, 0);
        // ceil():已经在分钟起点上就不要再加一分钟,否则会把首分钟整行误排出去。
        var alignedFrom = from > fromFloor ? fromFloor.AddMinutes(1) : fromFloor;
        var alignedTo = new DateTime(to.Year, to.Month, to.Day, to.Hour, to.Minute, 0);
        var sample = new OsWindowSample
        {
            Available = normalized.Count > 0,
            From = from,
            To = to,
            AlignedFrom = alignedFrom,
            AlignedTo = alignedTo,
            AlignedSeconds = alignedTo > alignedFrom ? (alignedTo - alignedFrom).TotalSeconds : 0,
            DiskIds = normalized,
        };
        if (normalized.Count == 0 || to <= from) return sample;

        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            if (IsDbUnavailable()) { sample.Available = false; return sample; }
            try
            {
                using (var cmd = _connection.CreateCommand())
                {
                    var inSql = BuildDiskIdInClause(cmd, "disk_id", normalized);
                    cmd.CommandText = $"""
                        SELECT COALESCE(SUM(read_bytes), 0), COALESCE(SUM(write_bytes), 0)
                        FROM disk_minute_stats
                        WHERE {inSql} AND minute_start >= @from AND minute_start < @to;
                        """;
                    cmd.Parameters.AddWithValue("@from", FormatDateTime(alignedFrom));
                    cmd.Parameters.AddWithValue("@to", FormatDateTime(alignedTo));
                    using var reader = cmd.ExecuteReader();
                    if (reader.Read())
                    {
                        sample.ReadBytes = reader.GetInt64(0);
                        sample.WriteBytes = reader.GetInt64(1);
                    }
                }

                using (var cmd = _connection.CreateCommand())
                {
                    // ended_at 为 NULL = 仍在运行的会话(例如启动即被对账的当前会话),按窗口右端截断。
                    cmd.CommandText = """
                        SELECT started_at, COALESCE(ended_at, @to)
                        FROM sessions
                        WHERE started_at < @to AND COALESCE(ended_at, @to) > @from;
                        """;
                    cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                    cmd.Parameters.AddWithValue("@to", FormatDateTime(to));
                    var intervals = new List<(DateTime Start, DateTime End)>();
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var start = ParseDateTime(reader.GetString(0));
                        var end = ParseDateTime(reader.GetString(1));
                        if (end <= start) continue;
                        var clampedStart = start > from ? start : from;
                        var clampedEnd = end < to ? end : to;
                        if (clampedEnd <= clampedStart) continue;
                        intervals.Add((clampedStart, clampedEnd));
                    }
                    sample.IntersectingSessionCount = intervals.Count;

                    // R-H1:会话区间可能彼此重叠(历史异常残留/时钟回拨),直接累加 overlap 会虚高
                    // CoveredSeconds 甚至超过窗口总秒数;按起点排序合并重叠区间后再累加覆盖秒数。
                    double covered = 0;
                    if (intervals.Count > 0)
                    {
                        intervals.Sort(static (a, b) => a.Start.CompareTo(b.Start));
                        var currentStart = intervals[0].Start;
                        var currentEnd = intervals[0].End;
                        for (var i = 1; i < intervals.Count; i++)
                        {
                            var (nextStart, nextEnd) = intervals[i];
                            if (nextStart <= currentEnd)
                            {
                                if (nextEnd > currentEnd) currentEnd = nextEnd;
                            }
                            else
                            {
                                covered += (currentEnd - currentStart).TotalSeconds;
                                currentStart = nextStart;
                                currentEnd = nextEnd;
                            }
                        }
                        covered += (currentEnd - currentStart).TotalSeconds;
                    }
                    sample.CoveredSeconds = covered;
                }

                using (var cmd = _connection.CreateCommand())
                {
                    // 手动暂停是 OS 侧覆盖缺口,即使 sessions 覆盖度看起来完整也不能判定。
                    cmd.CommandText = """
                        SELECT EXISTS(
                            SELECT 1
                            FROM monitoring_gaps
                            WHERE started_at < @to
                              AND COALESCE(ended_at, @to) > @from
                        );
                        """;
                    cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                    cmd.Parameters.AddWithValue("@to", FormatDateTime(to));
                    sample.HasMonitoringGap = Convert.ToInt32(
                        cmd.ExecuteScalar(),
                        System.Globalization.CultureInfo.InvariantCulture) != 0;
                }
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.QueryOsWindowSample");
                sample.Available = false;
            }
        }
        return sample;
    }

    // ============== 对账结果 io_reconciliation ==============

    /// <summary>
    /// 批量写入对账结果(单事务)。同一 (physical_serial, window_from, window_to) 幂等<b>覆盖</b>:
    /// 对账是可从 smart_snapshots + disk_minute_stats 重算的派生数据,重算不得累加
    /// (与 <see cref="TryUpsertSmartSnapshots"/> 同语义,与 disk_minute_stats 的累加语义相反)。
    /// </summary>
    public bool TryUpsertReconciliations(IReadOnlyList<ReconciliationRecord> rows)
    {
        if (_dbFailed || rows is null) return false;
        if (rows.Count == 0) return true;

        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            return TryExecuteInTransaction(tx =>
            {
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO io_reconciliation
                        (physical_serial, window_from, window_to, disk_ids, transport, state,
                         window_seconds, covered_seconds, device_read_bytes, device_write_bytes,
                         os_read_bytes, os_write_bytes, read_ratio, write_ratio,
                         quantization_bytes, computed_at)
                    VALUES
                        (@serial, @from, @to, @disks, @transport, @state,
                         @windowSeconds, @covered, @devRead, @devWrite,
                         @osRead, @osWrite, @readRatio, @writeRatio,
                         @quantum, @computed)
                    ON CONFLICT(physical_serial, window_from, window_to) DO UPDATE SET
                        disk_ids           = excluded.disk_ids,
                        transport          = excluded.transport,
                        state              = excluded.state,
                        window_seconds     = excluded.window_seconds,
                        covered_seconds    = excluded.covered_seconds,
                        device_read_bytes  = excluded.device_read_bytes,
                        device_write_bytes = excluded.device_write_bytes,
                        os_read_bytes      = excluded.os_read_bytes,
                        os_write_bytes     = excluded.os_write_bytes,
                        read_ratio         = excluded.read_ratio,
                        write_ratio        = excluded.write_ratio,
                        quantization_bytes = excluded.quantization_bytes,
                        computed_at        = excluded.computed_at;
                    """;
                var pSerial = cmd.Parameters.AddWithValue("@serial", string.Empty);
                var pFrom = cmd.Parameters.AddWithValue("@from", string.Empty);
                var pTo = cmd.Parameters.AddWithValue("@to", string.Empty);
                var pDisks = cmd.Parameters.AddWithValue("@disks", "[]");
                var pTransport = cmd.Parameters.AddWithValue("@transport", string.Empty);
                var pState = cmd.Parameters.AddWithValue("@state", 0);
                var pWindow = cmd.Parameters.AddWithValue("@windowSeconds", 0.0);
                var pCovered = cmd.Parameters.AddWithValue("@covered", 0.0);
                var pDevRead = cmd.Parameters.AddWithValue("@devRead", (object?)null);
                var pDevWrite = cmd.Parameters.AddWithValue("@devWrite", (object?)null);
                var pOsRead = cmd.Parameters.AddWithValue("@osRead", 0L);
                var pOsWrite = cmd.Parameters.AddWithValue("@osWrite", 0L);
                var pReadRatio = cmd.Parameters.AddWithValue("@readRatio", (object?)null);
                var pWriteRatio = cmd.Parameters.AddWithValue("@writeRatio", (object?)null);
                var pQuantum = cmd.Parameters.AddWithValue("@quantum", 0L);
                var pComputed = cmd.Parameters.AddWithValue("@computed", string.Empty);

                foreach (var r in rows)
                {
                    pSerial.Value = r.PhysicalSerial;
                    pFrom.Value = FormatDateTime(r.WindowFrom);
                    pTo.Value = FormatDateTime(r.WindowTo);
                    pDisks.Value = string.IsNullOrEmpty(r.DiskIds) ? "[]" : r.DiskIds;
                    pTransport.Value = r.Transport;
                    pState.Value = (int)r.State;
                    pWindow.Value = r.WindowSeconds;
                    pCovered.Value = r.CoveredSeconds;
                    pDevRead.Value = r.DeviceReadBytes is null ? DBNull.Value : r.DeviceReadBytes;
                    pDevWrite.Value = r.DeviceWriteBytes is null ? DBNull.Value : r.DeviceWriteBytes;
                    pOsRead.Value = r.OsReadBytes;
                    pOsWrite.Value = r.OsWriteBytes;
                    pReadRatio.Value = r.ReadRatio is null ? DBNull.Value : r.ReadRatio;
                    pWriteRatio.Value = r.WriteRatio is null ? DBNull.Value : r.WriteRatio;
                    pQuantum.Value = r.QuantizationBytes;
                    pComputed.Value = FormatDateTime(r.ComputedAt);
                    cmd.ExecuteNonQuery();
                }
            }, ex => _logError(ex, "HistoryStore.UpsertReconciliations"));
        }
    }

    /// <summary>
    /// 查询对账结果(<paramref name="physicalSerial"/> 为 null = 全部盘;按 window_to 升序)。
    /// 时间过滤作用在窗口右端,与 <see cref="QuerySmartSnapshots"/> 的 captured_at 语义一致。
    /// </summary>
    public List<ReconciliationRecord> QueryReconciliations(string? physicalSerial, DateTime? from = null, DateTime? to = null)
    {
        var result = new List<ReconciliationRecord>();
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            if (IsDbUnavailable()) return result;
            try
            {
                using var cmd = _connection.CreateCommand();
                var sql = """
                    SELECT physical_serial, window_from, window_to, disk_ids, transport, state,
                           window_seconds, covered_seconds, device_read_bytes, device_write_bytes,
                           os_read_bytes, os_write_bytes, read_ratio, write_ratio,
                           quantization_bytes, computed_at
                    FROM io_reconciliation
                    WHERE 1 = 1
                    """;
                if (!string.IsNullOrWhiteSpace(physicalSerial))
                {
                    sql += " AND physical_serial = @serial";
                    cmd.Parameters.AddWithValue("@serial", physicalSerial);
                }
                if (from is not null)
                {
                    sql += " AND window_to >= @from";
                    cmd.Parameters.AddWithValue("@from", FormatDateTime(from.Value));
                }
                if (to is not null)
                {
                    sql += " AND window_to <= @to";
                    cmd.Parameters.AddWithValue("@to", FormatDateTime(to.Value));
                }
                cmd.CommandText = sql + " ORDER BY window_to ASC;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new ReconciliationRecord
                    {
                        PhysicalSerial = reader.GetString(0),
                        WindowFrom = ParseDateTime(reader.GetString(1)),
                        WindowTo = ParseDateTime(reader.GetString(2)),
                        DiskIds = reader.GetString(3),
                        Transport = reader.GetString(4),
                        State = (ReconcileState)reader.GetInt32(5),
                        WindowSeconds = reader.GetDouble(6),
                        CoveredSeconds = reader.GetDouble(7),
                        DeviceReadBytes = reader.IsDBNull(8) ? null : reader.GetInt64(8),
                        DeviceWriteBytes = reader.IsDBNull(9) ? null : reader.GetInt64(9),
                        OsReadBytes = reader.GetInt64(10),
                        OsWriteBytes = reader.GetInt64(11),
                        ReadRatio = reader.IsDBNull(12) ? null : reader.GetDouble(12),
                        WriteRatio = reader.IsDBNull(13) ? null : reader.GetDouble(13),
                        QuantizationBytes = reader.GetInt64(14),
                        ComputedAt = ParseDateTime(reader.GetString(15)),
                    });
                }
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.QueryReconciliations");
            }
        }
        return result;
    }
}
