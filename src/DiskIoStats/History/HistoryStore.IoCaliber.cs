namespace DiskIoStats.History;

/// <summary>
/// 历史页"逻辑盘设备读写 / 应用按盘归因"双口径查询。
///
/// 数据边界(必须与 UI 文案一致):
/// - disk_minute_stats:LogicalDisk 逻辑盘设备计数,按盘符/卷聚合,不是物理硬盘拆分。
/// - app_disk_minute_stats:ETW FileIO 文件层按目标盘归因,含页缓存、每盘每窗口 Top-N 截断;
///   &lt;unknown&gt; 目标盘包含无法解析盘符的本地文件/管道等,不计入"按盘"合计,由调用方单列。
/// </summary>
public sealed partial class HistoryStore
{
    /// <summary>
    /// 查询 [from, to] 内所有逻辑盘的分钟读写聚合(跨盘、跨会话 SUM)。
    /// PeakReadBps/PeakWriteBps 取该分钟各盘分钟峰值的最大值,即"单盘最高采样",不是跨盘合计。
    /// </summary>
    public List<DiskIoMinutePoint> QueryDiskMinuteTrend(DateTime from, DateTime to, bool throwOnError = false)
    {
        var result = new List<DiskIoMinutePoint>();
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            if (IsDbUnavailable())
            {
                if (throwOnError) throw new InvalidOperationException("HistoryStore 数据库不可用");
                return result;
            }
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    SELECT minute_start,
                           SUM(read_bytes)      AS rb,
                           SUM(write_bytes)     AS wb,
                           MAX(peak_read_bps)   AS pr,
                           MAX(peak_write_bps)  AS pw
                    FROM disk_minute_stats
                    WHERE minute_start >= @from AND minute_start <= @to
                    GROUP BY minute_start
                    ORDER BY minute_start ASC;
                    """;
                cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(to));

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new DiskIoMinutePoint
                    {
                        Timestamp = ParseDateTime(reader.GetString(0)),
                        ReadBytes = reader.GetInt64(1),
                        WriteBytes = reader.GetInt64(2),
                        PeakReadBps = reader.GetInt64(3),
                        PeakWriteBps = reader.GetInt64(4)
                    });
                }
            }
            catch (Exception ex) when (!throwOnError)
            {
                _logError(ex, "HistoryStore.QueryDiskMinuteTrend");
            }
        }
        return result;
    }

    /// <summary>
    /// 查询 [from, to] 内按逻辑盘聚合的读写汇总。
    /// 历史数据可能同时存在 "C:" / "C:\" 两种写法,查询后在内存按规范化盘符合并。
    /// </summary>
    public List<DiskBreakdownRow> QueryDiskBreakdown(DateTime from, DateTime to, bool throwOnError = false)
    {
        var result = new List<DiskBreakdownRow>();
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            if (IsDbUnavailable())
            {
                if (throwOnError) throw new InvalidOperationException("HistoryStore 数据库不可用");
                return result;
            }
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    SELECT disk_id,
                           SUM(read_bytes)      AS rb,
                           SUM(write_bytes)     AS wb,
                           MAX(peak_read_bps)   AS pr,
                           MAX(peak_write_bps)  AS pw
                    FROM disk_minute_stats
                    WHERE minute_start >= @from AND minute_start <= @to
                    GROUP BY disk_id;
                    """;
                cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(to));

                var merged = new Dictionary<string, DiskBreakdownRow>(StringComparer.Ordinal);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var diskId = NormalizeDiskId(reader.GetString(0));
                    if (string.IsNullOrEmpty(diskId)) continue;

                    if (!merged.TryGetValue(diskId, out var row))
                    {
                        row = new DiskBreakdownRow { DiskId = diskId };
                        merged[diskId] = row;
                    }
                    row.ReadBytes += reader.GetInt64(1);
                    row.WriteBytes += reader.GetInt64(2);
                    row.PeakReadBps = Math.Max(row.PeakReadBps, reader.GetInt64(3));
                    row.PeakWriteBps = Math.Max(row.PeakWriteBps, reader.GetInt64(4));
                }

                result = merged.Values
                    .OrderByDescending(r => r.ReadBytes + r.WriteBytes)
                    .ThenBy(r => r.DiskId, StringComparer.Ordinal)
                    .ToList();
            }
            catch (Exception ex) when (!throwOnError)
            {
                _logError(ex, "HistoryStore.QueryDiskBreakdown");
            }
        }
        return result;
    }

    /// <summary>
    /// 查询 ETW 按盘归因的分钟趋势。<paramref name="appName"/> 为空时汇总所有已归因应用。
    /// 固定排除 &lt;unknown&gt; 目标盘,避免把管道/未解析路径混进"按盘"口径。
    /// </summary>
    public List<AppDiskTrendPoint> QueryAppDiskTrend(
        DateTime from, DateTime to, string? appName = null, bool throwOnError = false)
    {
        var result = new List<AppDiskTrendPoint>();
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            if (IsDbUnavailable())
            {
                if (throwOnError) throw new InvalidOperationException("HistoryStore 数据库不可用");
                return result;
            }
            try
            {
                using var cmd = _connection.CreateCommand();
                var whereSql = """
                    WHERE minute_start >= @from AND minute_start <= @to
                      AND disk_id <> '<unknown>'
                    """;
                if (!string.IsNullOrWhiteSpace(appName))
                {
                    whereSql += " AND app_name = @app";
                    cmd.Parameters.AddWithValue("@app", appName);
                }
                cmd.CommandText = $"""
                    SELECT minute_start,
                           SUM(read_bytes)  AS rb,
                           SUM(write_bytes) AS wb
                    FROM app_disk_minute_stats
                    {whereSql}
                    GROUP BY minute_start
                    ORDER BY minute_start ASC;
                    """;
                cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(to));

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new AppDiskTrendPoint
                    {
                        Timestamp = ParseDateTime(reader.GetString(0)),
                        ReadBytes = reader.GetInt64(1),
                        WriteBytes = reader.GetInt64(2)
                    });
                }
            }
            catch (Exception ex) when (!throwOnError)
            {
                _logError(ex, "HistoryStore.QueryAppDiskTrend");
            }
        }
        return result;
    }

    /// <summary>
    /// 判断 [from, to] 内是否存在任意 ETW 归因行(含 &lt;unknown&gt; 目标盘)。
    /// 用于区分"ETW 未产生数据"与"所选应用没有归因",避免误显示开启 CTA。
    /// </summary>
    public bool QueryAppDiskHasAnyData(DateTime from, DateTime to)
    {
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            if (IsDbUnavailable()) return false;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    SELECT EXISTS(
                        SELECT 1 FROM app_disk_minute_stats
                        WHERE minute_start >= @from AND minute_start <= @to
                        LIMIT 1);
                    """;
                cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(to));
                return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.QueryAppDiskHasAnyData");
                return false;
            }
        }
    }

    /// <summary>
    /// 查询目标盘无法解析(&lt;unknown&gt;)的 ETW 归因字节合计,供 UI 单列"未识别目标盘"。
    /// </summary>
    public AppDiskUnknownTotals QueryAppDiskUnknownTotals(
        DateTime from, DateTime to, string? appName = null, bool throwOnError = false)
    {
        var result = new AppDiskUnknownTotals();
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            if (IsDbUnavailable())
            {
                if (throwOnError) throw new InvalidOperationException("HistoryStore 数据库不可用");
                return result;
            }
            try
            {
                using var cmd = _connection.CreateCommand();
                var whereSql = """
                    WHERE minute_start >= @from AND minute_start <= @to
                      AND disk_id = '<unknown>'
                    """;
                if (!string.IsNullOrWhiteSpace(appName))
                {
                    whereSql += " AND app_name = @app";
                    cmd.Parameters.AddWithValue("@app", appName);
                }
                cmd.CommandText = $"""
                    SELECT COALESCE(SUM(read_bytes), 0),
                           COALESCE(SUM(write_bytes), 0)
                    FROM app_disk_minute_stats
                    {whereSql};
                    """;
                cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(to));

                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    result.ReadBytes = reader.GetInt64(0);
                    result.WriteBytes = reader.GetInt64(1);
                }
            }
            catch (Exception ex) when (!throwOnError)
            {
                _logError(ex, "HistoryStore.QueryAppDiskUnknownTotals");
            }
        }
        return result;
    }
}
