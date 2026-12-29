using Microsoft.Data.Sqlite;

namespace DiskIoStats.History;

public sealed partial class HistoryStore
{
    /// <summary>
    /// 写入物理盘分钟桶。同一 (session_id, device_key, minute_start_utc) 按完整桶覆盖,
    /// 调用方负责把同一分钟的多次采样合并成最终值;失败时不推进调用方基线。
    /// </summary>
    internal bool TryUpsertPhysicalDiskMinutes(IReadOnlyList<PhysicalDiskMinuteStat> rows)
    {
        if (rows is null || rows.Count == 0) return true;
        if (IsDbUnavailable())
        {
            MarkWriteUnavailable();
            return false;
        }
        if (FailMinuteWrites)
        {
            MarkWriteUnavailable();
            return false;
        }
        if (rows.Any(r => r.SessionId < 0 || string.IsNullOrWhiteSpace(r.DeviceKey)
            || r.SampleCount <= 0))
        {
            return false;
        }

        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            var ok = TryExecuteInTransaction(tx =>
            {
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO physical_disk_minute_stats
                        (session_id, device_key, minute_start_utc, label,
                         read_bytes, write_bytes, peak_read_bps, peak_write_bps, sample_count)
                    VALUES
                        (@sid, @key, @minute, @label, @rb, @wb, @pr, @pw, @sc)
                    ON CONFLICT(session_id, device_key, minute_start_utc) DO UPDATE SET
                        label          = excluded.label,
                        read_bytes     = excluded.read_bytes,
                        write_bytes    = excluded.write_bytes,
                        peak_read_bps  = excluded.peak_read_bps,
                        peak_write_bps = excluded.peak_write_bps,
                        sample_count   = excluded.sample_count;
                    """;
                var pSid = cmd.Parameters.AddWithValue("@sid", 0L);
                var pKey = cmd.Parameters.AddWithValue("@key", string.Empty);
                var pMinute = cmd.Parameters.AddWithValue("@minute", 0L);
                var pLabel = cmd.Parameters.AddWithValue("@label", string.Empty);
                var pRb = cmd.Parameters.AddWithValue("@rb", 0L);
                var pWb = cmd.Parameters.AddWithValue("@wb", 0L);
                var pPr = cmd.Parameters.AddWithValue("@pr", 0L);
                var pPw = cmd.Parameters.AddWithValue("@pw", 0L);
                var pSc = cmd.Parameters.AddWithValue("@sc", 1);

                foreach (var row in rows)
                {
                    pSid.Value = row.SessionId;
                    pKey.Value = row.DeviceKey;
                    pMinute.Value = ToAlignedUtcSeconds(row.MinuteStartUtc);
                    pLabel.Value = row.Label;
                    pRb.Value = row.ReadBytes;
                    pWb.Value = row.WriteBytes;
                    pPr.Value = row.PeakReadBps;
                    pPw.Value = row.PeakWriteBps;
                    pSc.Value = row.SampleCount;
                    cmd.ExecuteNonQuery();
                }
            }, ex => LogWriteFailure(ex, "HistoryStore.TryUpsertPhysicalDiskMinutes"));
            if (!ok) return false;
            ClearWriteWarning();
            return true;
        }
    }

    /// <summary>
    /// 物理盘历史查询:同一次过滤条件生成按分钟的线,以及按稳定设备键的分盘总量。
    /// 空区间不补 0;有记录的 0 B 分钟保留 0。标签取范围内最近一条可用显示名。
    /// </summary>
    internal PhysicalDiskHistoryRange QueryPhysicalDiskHistory(PhysicalDiskHistoryFilter filter)
    {
        var empty = new PhysicalDiskHistoryRange(
            Array.Empty<DiskIoMinutePoint>(), Array.Empty<PhysicalDiskTotals>());
        if (!TryNormalizeFilter(filter, out var fromSeconds, out var toSeconds, out var sessionId))
        {
            return empty;
        }

        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            if (IsDbUnavailable()) return empty;
            try
            {
                var trend = new List<DiskIoMinutePoint>();
                using (var cmd = _connection.CreateCommand())
                {
                    var where = BuildPhysicalWhere(cmd, "g", fromSeconds, toSeconds, sessionId);
                    cmd.CommandText = $"""
                        SELECT g.minute_start_utc,
                               SUM(g.read_bytes)      AS rb,
                               SUM(g.write_bytes)     AS wb,
                               MAX(g.peak_read_bps)   AS pr,
                               MAX(g.peak_write_bps)  AS pw
                        FROM physical_disk_minute_stats g
                        WHERE {where}
                        GROUP BY g.minute_start_utc
                        ORDER BY g.minute_start_utc ASC;
                        """;
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        trend.Add(new DiskIoMinutePoint
                        {
                            Timestamp = FromUnixSeconds(reader.GetInt64(0)),
                            ReadBytes = reader.GetInt64(1),
                            WriteBytes = reader.GetInt64(2),
                            PeakReadBps = reader.GetInt64(3),
                            PeakWriteBps = reader.GetInt64(4)
                        });
                    }
                }

                var disks = new List<PhysicalDiskTotals>();
                using (var cmd = _connection.CreateCommand())
                {
                    // 同一设备在整个范围内可能出现多个显示名;标签取范围内最近一条,
                    // 但分组始终使用稳定键,不能按标签本身分组。
                    // M-14:观测分钟数按不同 minute_start_utc 去重(与日报口径一致,同分钟跨会话重启不重复计次);
                    // 同分钟多会话时标签固定取 session_id 较大的那条,保证结果确定。
                    var whereForGroup = BuildPhysicalWhere(cmd, "g", fromSeconds, toSeconds, sessionId);
                    var whereForLabel = BuildPhysicalWhere(cmd, "l", fromSeconds, toSeconds, sessionId);
                    cmd.CommandText = $"""
                        SELECT g.device_key,
                               SUM(g.read_bytes)      AS rb,
                               SUM(g.write_bytes)     AS wb,
                               MAX(g.peak_read_bps)   AS pr,
                               MAX(g.peak_write_bps)  AS pw,
                               COUNT(DISTINCT g.minute_start_utc) AS observed,
                               (SELECT l.label FROM physical_disk_minute_stats l
                                WHERE l.device_key = g.device_key AND {whereForLabel}
                                ORDER BY l.minute_start_utc DESC, l.session_id DESC LIMIT 1) AS label
                        FROM physical_disk_minute_stats g
                        WHERE {whereForGroup}
                        GROUP BY g.device_key
                        ORDER BY (SUM(g.read_bytes) + SUM(g.write_bytes)) DESC, g.device_key ASC;
                        """;
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        disks.Add(new PhysicalDiskTotals(
                            reader.GetString(0),
                            reader.IsDBNull(6) ? reader.GetString(0) : reader.GetString(6),
                            reader.GetInt64(1),
                            reader.GetInt64(2),
                            reader.GetInt64(3),
                            reader.GetInt64(4),
                            reader.GetInt32(5)));
                    }
                }

                return new PhysicalDiskHistoryRange(trend, disks);
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.QueryPhysicalDiskHistory");
                return empty;
            }
        }
    }

    /// <summary>查询范围内逐设备分钟明细,供回放/报表在同一快照内生成主表与分盘行。</summary>
    internal IReadOnlyList<PhysicalDiskMinuteStat> QueryPhysicalDiskMinutes(
        PhysicalDiskHistoryFilter filter)
    {
        var result = new List<PhysicalDiskMinuteStat>();
        if (!TryNormalizeFilter(filter, out var fromSeconds, out var toSeconds, out var sessionId))
        {
            return result;
        }

        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            if (IsDbUnavailable()) return result;
            try
            {
                using var cmd = _connection.CreateCommand();
                var where = BuildPhysicalWhere(cmd, "g", fromSeconds, toSeconds, sessionId);
                cmd.CommandText = $"""
                    SELECT session_id, device_key, minute_start_utc, label,
                           read_bytes, write_bytes, peak_read_bps, peak_write_bps, sample_count
                    FROM physical_disk_minute_stats g
                    WHERE {where}
                    ORDER BY g.minute_start_utc ASC, g.device_key ASC;
                    """;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new PhysicalDiskMinuteStat(
                        reader.GetInt64(0),
                        reader.GetString(1),
                        reader.GetString(3),
                        FromUnixSeconds(reader.GetInt64(2)),
                        reader.GetInt64(4),
                        reader.GetInt64(5),
                        reader.GetInt64(6),
                        reader.GetInt64(7),
                        reader.GetInt32(8)));
                }
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.QueryPhysicalDiskMinutes");
            }
        }
        return result;
    }

    internal bool HasPhysicalDiskMinutes(long sessionId)
    {
        if (sessionId <= 0) return false;
        lock (_gate)
        {
            if (IsDbUnavailable()) return false;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText =
                    "SELECT COUNT(*) FROM physical_disk_minute_stats WHERE session_id = @sid";
                cmd.Parameters.AddWithValue("@sid", sessionId);
                return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.HasPhysicalDiskMinutes");
                return false;
            }
        }
    }

    /// <summary>
    /// 在同一只读事务内取得物理日报底表:按日×设备的行用于覆盖校验,
    /// 按日去重分钟的行用于观测分钟数与 CSV,避免两次查询之间新落盘分钟造成口径错位。
    /// 参数为本地日起止(含起不含止),日界按本地时间划分。
    /// </summary>
    internal PhysicalDiskDailyReport QueryPhysicalDiskDailyReport(
        DateTime fromLocal, DateTime toLocalExclusive)
    {
        var empty = new PhysicalDiskDailyReport(
            Array.Empty<PhysicalDiskDailyDeviceTotal>(), Array.Empty<PhysicalDiskDailyTotal>());
        if (fromLocal >= toLocalExclusive) return empty;
        lock (_gate)
        {
            if (IsDbUnavailable()) return empty;
            try
            {
                var fromSeconds = LocalToUtcSeconds(fromLocal);
                var toSeconds = LocalToUtcSeconds(toLocalExclusive);
                using var tx = _connection.BeginTransaction();

                var byDevice = new List<PhysicalDiskDailyDeviceTotal>();
                using (var cmd = _connection.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        SELECT date(minute_start_utc, 'unixepoch', 'localtime') AS day,
                               device_key, SUM(read_bytes), SUM(write_bytes),
                               COUNT(DISTINCT minute_start_utc)
                        FROM physical_disk_minute_stats
                        WHERE minute_start_utc >= @from AND minute_start_utc < @to
                        GROUP BY day, device_key
                        ORDER BY day ASC, device_key ASC;
                        """;
                    cmd.Parameters.AddWithValue("@from", fromSeconds);
                    cmd.Parameters.AddWithValue("@to", toSeconds);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        byDevice.Add(new PhysicalDiskDailyDeviceTotal(
                            DateTime.ParseExact(reader.GetString(0), "yyyy-MM-dd", null),
                            reader.GetString(1),
                            reader.GetInt64(2),
                            reader.GetInt64(3),
                            reader.GetInt32(4)));
                    }
                }

                var distinctMinutes = new List<PhysicalDiskDailyTotal>();
                using (var cmd = _connection.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        SELECT date(minute_start_utc, 'unixepoch', 'localtime') AS day,
                               SUM(read_bytes), SUM(write_bytes),
                               COUNT(DISTINCT minute_start_utc)
                        FROM physical_disk_minute_stats
                        WHERE minute_start_utc >= @from AND minute_start_utc < @to
                        GROUP BY day
                        ORDER BY day ASC;
                        """;
                    cmd.Parameters.AddWithValue("@from", fromSeconds);
                    cmd.Parameters.AddWithValue("@to", toSeconds);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        distinctMinutes.Add(new PhysicalDiskDailyTotal(
                            DateTime.ParseExact(reader.GetString(0), "yyyy-MM-dd", null),
                            reader.GetInt64(1),
                            reader.GetInt64(2),
                            reader.GetInt32(3)));
                    }
                }

                tx.Commit();
                return new PhysicalDiskDailyReport(byDevice, distinctMinutes);
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.QueryPhysicalDiskDailyReport");
                return empty;
            }
        }
    }

    /// <summary>按本地日×小时聚合物理盘读写,供全局热力图。</summary>
    internal IReadOnlyList<PhysicalDiskHourCell> QueryPhysicalDiskHourly(
        DateTime fromLocal, DateTime toLocalExclusive)
    {
        var result = new List<PhysicalDiskHourCell>();
        if (fromLocal >= toLocalExclusive) return result;
        lock (_gate)
        {
            if (IsDbUnavailable()) return result;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    SELECT date(minute_start_utc, 'unixepoch', 'localtime') AS day,
                           CAST(strftime('%H', minute_start_utc, 'unixepoch', 'localtime') AS INTEGER) AS hour,
                           SUM(read_bytes), SUM(write_bytes)
                    FROM physical_disk_minute_stats
                    WHERE minute_start_utc >= @from AND minute_start_utc < @to
                    GROUP BY day, hour
                    ORDER BY day ASC, hour ASC;
                    """;
                cmd.Parameters.AddWithValue("@from", LocalToUtcSeconds(fromLocal));
                cmd.Parameters.AddWithValue("@to", LocalToUtcSeconds(toLocalExclusive));
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new PhysicalDiskHourCell(
                        DateTime.ParseExact(reader.GetString(0), "yyyy-MM-dd", null),
                        reader.GetInt32(1),
                        reader.GetInt64(2),
                        reader.GetInt64(3)));
                }
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.QueryPhysicalDiskHourly");
            }
        }
        return result;
    }

    /// <summary>把"本地日/小时"边界换算为 UTC Unix 秒;Kind 未指定按本地时间解释。</summary>
    private static long LocalToUtcSeconds(DateTime local)
    {
        var value = local.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(local, DateTimeKind.Local)
            : local;
        return new DateTimeOffset(value.ToUniversalTime()).ToUnixTimeSeconds();
    }

    private static bool TryNormalizeFilter(
        PhysicalDiskHistoryFilter filter,
        out long fromSeconds,
        out long toSeconds,
        out long? sessionId)
    {
        fromSeconds = 0;
        toSeconds = 0;
        sessionId = null;

        if (filter.SessionId is { } sid)
        {
            if (sid <= 0) return false;
            sessionId = sid;
            return true;
        }

        if (filter.FromUtc is not { } from || filter.ToUtcExclusive is not { } to || from >= to)
        {
            return false;
        }
        fromSeconds = ToUtcSeconds(from);
        toSeconds = ToUtcSeconds(to);
        return fromSeconds < toSeconds;
    }

    private static string BuildPhysicalWhere(
        SqliteCommand cmd, string alias, long fromSeconds, long toSeconds, long? sessionId)
    {
        if (sessionId is { } sid)
        {
            if (!cmd.Parameters.Contains("@sid"))
            {
                cmd.Parameters.AddWithValue("@sid", sid);
            }
            return $"{alias}.session_id = @sid";
        }
        if (!cmd.Parameters.Contains("@from"))
        {
            cmd.Parameters.AddWithValue("@from", fromSeconds);
            cmd.Parameters.AddWithValue("@to", toSeconds);
        }
        return $"{alias}.minute_start_utc >= @from AND {alias}.minute_start_utc < @to";
    }

    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    private static long ToUtcSeconds(DateTime value) =>
        new DateTimeOffset(AsUtc(value)).ToUnixTimeSeconds();

    private static long ToAlignedUtcSeconds(DateTime value)
    {
        var seconds = ToUtcSeconds(value);
        return seconds - seconds % 60;
    }

    private static DateTime FromUnixSeconds(long seconds) =>
        DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
}
