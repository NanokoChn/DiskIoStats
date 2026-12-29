using System.IO;
using System.Text.Json;
using DiskIoStats.Anomaly;
using Microsoft.Data.Sqlite;

namespace DiskIoStats.History;

public sealed partial class HistoryStore
{
    /// Fix-C:同一 (session_id, disk_id, minute_start) 已存在时累加字节、刷新峰值、重算均值。
    /// session_id 确保快速关闭重启时两次会话不会 upsert 到同一行。
    /// </summary>
    /// <returns>写入成功为 true;数据库不可用、故障注入或异常为 false(调用方不得推进 baseline)。</returns>
    public bool UpsertDiskMinuteStats(IReadOnlyList<DiskMinuteStat> stats)
    {
        if (stats is null || stats.Count == 0) return true;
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
        // BH-009:拒绝 BeginSession 失败哨兵 session_id(<0),避免污染历史关联。
        // session_id=0 保留兼容(崩溃补全测试/旧路径);生产写入由 VM 保证使用正数会话 id。
        if (stats.Any(s => s.SessionId < 0)) return true;
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            var ok = TryExecuteInTransaction(tx =>
            {
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO disk_minute_stats
                        (session_id, disk_id, minute_start, read_bytes, write_bytes,
                         peak_read_bps, peak_write_bps, avg_read_bps, avg_write_bps, sample_count)
                    VALUES
                        (@sid, @disk, @min, @rb, @wb, @pr, @pw, @ar, @aw, @sc)
                    ON CONFLICT(session_id, disk_id, minute_start) DO UPDATE SET
                        read_bytes     = read_bytes     + excluded.read_bytes,
                        write_bytes    = write_bytes    + excluded.write_bytes,
                        peak_read_bps  = MAX(peak_read_bps,  excluded.peak_read_bps),
                        peak_write_bps = MAX(peak_write_bps, excluded.peak_write_bps),
                        avg_read_bps   = CASE WHEN (sample_count + excluded.sample_count) > 0
                                               THEN CAST((avg_read_bps * sample_count + excluded.avg_read_bps * excluded.sample_count) AS REAL) / (sample_count + excluded.sample_count)
                                               ELSE 0 END,
                        avg_write_bps  = CASE WHEN (sample_count + excluded.sample_count) > 0
                                               THEN CAST((avg_write_bps * sample_count + excluded.avg_write_bps * excluded.sample_count) AS REAL) / (sample_count + excluded.sample_count)
                                               ELSE 0 END,
                        sample_count   = sample_count + excluded.sample_count;
                    """;
                var pSid = cmd.Parameters.AddWithValue("@sid", 0L);
                var pDisk = cmd.Parameters.AddWithValue("@disk", string.Empty);
                var pMin = cmd.Parameters.AddWithValue("@min", string.Empty);
                var pRb = cmd.Parameters.AddWithValue("@rb", 0L);
                var pWb = cmd.Parameters.AddWithValue("@wb", 0L);
                var pPr = cmd.Parameters.AddWithValue("@pr", 0L);
                var pPw = cmd.Parameters.AddWithValue("@pw", 0L);
                var pAr = cmd.Parameters.AddWithValue("@ar", 0L);
                var pAw = cmd.Parameters.AddWithValue("@aw", 0L);
                var pSc = cmd.Parameters.AddWithValue("@sc", 0);

                foreach (var stat in stats)
                {
                    pSid.Value = stat.SessionId;
                    // M-12:写入前统一规范化盘符(去空白/去尾部斜杠/转大写),
                    // 让新行只存 "C:" 形态;非盘符值(如 "应用")规范化后保持原样。
                    pDisk.Value = NormalizeDiskId(stat.DiskId);
                    pMin.Value = FormatDateTime(stat.MinuteStart);
                    pRb.Value = stat.ReadBytes;
                    pWb.Value = stat.WriteBytes;
                    pPr.Value = stat.PeakReadBps;
                    pPw.Value = stat.PeakWriteBps;
                    // R-H4:SampleCount<=0 的行没有有效样本均值,写侧同步兜底为 0,
                    // 避免冲突更新除零返回 NULL 触发 NOT NULL 回滚。
                    pAr.Value = stat.SampleCount > 0 ? stat.AvgReadBps : 0L;
                    pAw.Value = stat.SampleCount > 0 ? stat.AvgWriteBps : 0L;
                    pSc.Value = stat.SampleCount;
                    cmd.ExecuteNonQuery();
                }
            }, ex => LogWriteFailure(ex, "HistoryStore.UpsertDiskMinuteStats"));
            if (!ok) return false;
            ClearWriteWarning();
            return true;
        }
    }

    /// <summary>
    /// Fix-B/Fix-C:查询指定会话各磁盘的汇总(总读写、峰值速度、样本数)。
    /// 按 session_id 查询,不再依赖模糊时间范围,解决:
    /// - 首个部分分钟被排除(minute_start 向下取整 < started_at)
    /// - 同一分钟两个会话串数据(主键无 session_id)
    /// </summary>
    public List<DiskSessionSummary> QueryDiskSessionSummaries(long sessionId)
    {
        var result = new List<DiskSessionSummary>();
        lock (_gate)
        {
            if (IsDbUnavailable()) return result;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    SELECT disk_id,
                           SUM(read_bytes)     AS rb,
                           SUM(write_bytes)    AS wb,
                           MAX(peak_read_bps)  AS pr,
                           MAX(peak_write_bps) AS pw,
                           SUM(sample_count)   AS sc
                    FROM disk_minute_stats
                    WHERE session_id = @sid
                    GROUP BY disk_id
                    ORDER BY (SUM(read_bytes) + SUM(write_bytes)) DESC;
                    """;
                cmd.Parameters.AddWithValue("@sid", sessionId);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new DiskSessionSummary
                    {
                        DiskId = reader.GetString(0),
                        TotalRead = reader.GetInt64(1),
                        TotalWrite = reader.GetInt64(2),
                        PeakReadBps = reader.GetInt64(3),
                        PeakWriteBps = reader.GetInt64(4),
                        SampleCount = reader.GetInt32(5)
                    });
                }
            }
            catch (Exception ex)
            {
                // 返回空集
                _logError(ex, "HistoryStore.QueryDiskSessionSummaries");
            }
        }
        return result;
    }

    /// <summary>
    /// Fix-B/Fix-C:查询指定会话指定磁盘的分钟趋势(按 minute_start 升序),供回顾页每盘展开趋势。
    /// </summary>
    public List<DiskMinuteStat> QueryDiskMinuteTrend(long sessionId, string diskId)
    {
        var result = new List<DiskMinuteStat>();
        var normalizedDiskId = NormalizeDiskId(diskId);
        if (string.IsNullOrEmpty(normalizedDiskId)) return result;
        lock (_gate)
        {
            if (IsDbUnavailable()) return result;
            try
            {
                using var cmd = _connection.CreateCommand();
                // M-12:查询侧与写侧同规则归一后再匹配,兼容历史 "C:\" / "c:" 行;
                // 归一表达式无法命中盘符前缀索引(只靠 session_id 过滤后在会话内行上求值),
                // 单会话行数有限,暂以兼容为先;待历史数据全量归一化后可改回裸列 disk_id = @disk。
                var inSql = BuildDiskIdInClause(cmd, "disk_id", new[] { normalizedDiskId });
                cmd.CommandText = $"""
                    SELECT minute_start, read_bytes, write_bytes,
                           peak_read_bps, peak_write_bps, avg_read_bps, avg_write_bps, sample_count
                    FROM disk_minute_stats
                    WHERE session_id = @sid AND {inSql}
                    ORDER BY minute_start ASC;
                    """;
                cmd.Parameters.AddWithValue("@sid", sessionId);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new DiskMinuteStat
                    {
                        SessionId = sessionId,
                        DiskId = normalizedDiskId,
                        MinuteStart = ParseDateTime(reader.GetString(0)),
                        ReadBytes = reader.GetInt64(1),
                        WriteBytes = reader.GetInt64(2),
                        PeakReadBps = reader.GetInt64(3),
                        PeakWriteBps = reader.GetInt64(4),
                        AvgReadBps = reader.GetInt64(5),
                        AvgWriteBps = reader.GetInt64(6),
                        SampleCount = reader.GetInt32(7)
                    });
                }
            }
            catch (Exception ex)
            {
                // 返回空集
                _logError(ex, "HistoryStore.QueryDiskMinuteTrend");
            }
        }
        return result;
    }

    /// <summary>
    /// Fix-B/Fix-C:检查指定会话是否存在 disk_minute_stats 数据。
    /// 按 session_id 查询,不再依赖时间范围。
    /// </summary>
    public bool HasDiskMinuteStats(long sessionId)
    {
        lock (_gate)
        {
            if (IsDbUnavailable()) return false;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM disk_minute_stats WHERE session_id = @sid";
                cmd.Parameters.AddWithValue("@sid", sessionId);
                return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.HasDiskMinuteStats");
                return false;
            }
        }
    }

    // ============== 盘级小时趋势 / 天×盘热力图(Phase 2 SMART 佐证) ==============

    /// <summary>
    /// Phase 2:查询多个逻辑盘在 [from, to] 内的小时级读写聚合(OS 侧对照)。
    /// 盘 ID 先规范化(去尾部反斜杠、转大写、去重;C:\ 与 C: 视为同一盘),
    /// SQL 使用参数化 IN 列表(匹配列同样先归一,历史 "C:\" / "c:" 行也能命中),按 strftime 小时桶 SUM(read_bytes)/SUM(write_bytes)。
    /// EarliestDataAt/LatestDataAt 为范围内该组盘的实际最早/最晚数据时刻,
    /// 供 UI 推导真实 OS 覆盖范围(不写死 90 天);无数据时两者为 null。
    /// </summary>
    public DiskTrendQueryResult QueryDiskTrendHours(IReadOnlyList<string> diskIds, DateTime from, DateTime to)
    {
        var empty = new DiskTrendQueryResult { Points = Array.Empty<DiskTrendHour>(), EarliestDataAt = null, LatestDataAt = null };
        if (diskIds is null || diskIds.Count == 0) return empty;

        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in diskIds)
        {
            var n = NormalizeDiskId(d);
            if (string.IsNullOrEmpty(n) || !seen.Add(n)) continue;
            normalized.Add(n);
        }
        if (normalized.Count == 0) return empty;

        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            if (IsDbUnavailable()) return empty;
            try
            {
                var points = new List<DiskTrendHour>();
                DateTime? earliest = null, latest = null;
                using (var cmd = _connection.CreateCommand())
                {
                    var inSql = BuildDiskIdInClause(cmd, "disk_id", normalized);
                    cmd.CommandText = $"""
                        SELECT strftime('%Y-%m-%dT%H:00:00', minute_start) AS hour,
                               SUM(read_bytes)  AS rb,
                               SUM(write_bytes) AS wb,
                               MIN(minute_start) AS first_min,
                               MAX(minute_start) AS last_min
                        FROM disk_minute_stats
                        WHERE {inSql} AND minute_start >= @from AND minute_start <= @to
                        GROUP BY hour
                        ORDER BY hour ASC;
                        """;
                    cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                    cmd.Parameters.AddWithValue("@to", FormatDateTime(to));
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        points.Add(new DiskTrendHour
                        {
                            Hour = ParseDateTime(reader.GetString(0)),
                            ReadBytes = reader.GetInt64(1),
                            WriteBytes = reader.GetInt64(2),
                            HasData = true
                        });
                        var first = ParseDateTime(reader.GetString(3));
                        var last = ParseDateTime(reader.GetString(4));
                        if (earliest is null || first < earliest) earliest = first;
                        if (latest is null || last > latest) latest = last;
                    }
                }
                return new DiskTrendQueryResult { Points = points, EarliestDataAt = earliest, LatestDataAt = latest };
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.QueryDiskTrendHours");
                return empty;
            }
        }
    }

    /// <summary>
    /// Phase 2:天×盘热力图聚合:按 date(minute_start) + 规范化盘 ID 分组返回
    /// 读写总字节,并返回实际最早/最晚数据日。
    /// 历史数据中同一盘可能存在 "C:" 与 "C:\" 两种写法,查询后内存合并。
    /// 仅返回真实数据行(HasData=true);覆盖范围外的缺失组合由 UI 标记 HasData=false,不补零。
    /// </summary>
    public DiskDayHeatmapResult QueryDiskDayHeatmap(DateTime from, DateTime to)
    {
        var result = new DiskDayHeatmapResult { Cells = Array.Empty<DiskDayHeatCell>(), EarliestDay = null, LatestDay = null };
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            if (IsDbUnavailable()) return result;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    SELECT date(minute_start) AS day, disk_id,
                           SUM(read_bytes) + SUM(write_bytes) AS total
                    FROM disk_minute_stats
                    WHERE minute_start >= @from AND minute_start <= @to
                    GROUP BY day, disk_id
                    ORDER BY day ASC, disk_id ASC;
                    """;
                cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(to));
                using var reader = cmd.ExecuteReader();

                var merged = new Dictionary<(DateTime Day, string DiskId), long>();
                var days = new HashSet<DateTime>();
                while (reader.Read())
                {
                    var day = DateTime.ParseExact(reader.GetString(0), "yyyy-MM-dd", null);
                    var disk = NormalizeDiskId(reader.GetString(1));
                    if (string.IsNullOrEmpty(disk)) continue;
                    var key = (day, disk);
                    merged[key] = merged.GetValueOrDefault(key) + reader.GetInt64(2);
                    days.Add(day);
                }

                var cells = new List<DiskDayHeatCell>(merged.Count);
                foreach (var (key, total) in merged)
                {
                    cells.Add(new DiskDayHeatCell
                    {
                        Day = key.Day,
                        DiskId = key.DiskId,
                        TotalBytes = total,
                        HasData = true
                    });
                }
                cells.Sort(static (a, b) => a.Day != b.Day
                    ? a.Day.CompareTo(b.Day)
                    : string.CompareOrdinal(a.DiskId, b.DiskId));
                result.Cells = cells;
                result.EarliestDay = days.Count > 0 ? days.Min() : null;
                result.LatestDay = days.Count > 0 ? days.Max() : null;
                return result;
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.QueryDiskDayHeatmap");
                return result;
            }
        }
    }

    /// <summary>
    /// 构建参数化 IN 子句(如 UPPER(RTRIM(TRIM(disk_id), '\/')) IN (@d0, @d1)),避免字符串拼接注入风险。
    /// M-12:历史行可能存有未规范化的 "C:\" / "c:" 写法,SQL 侧按与 <see cref="NormalizeDiskId"/>
    /// 同款的归一规则(去首尾空白 → 去尾部 \ 与 / → 转大写)后再比较,保证旧行也能命中求和。
    /// 参数名以 @d 前缀 + 序号命名,保证唯一。
    /// </summary>
    private static string BuildDiskIdInClause(SqliteCommand cmd, string column, IReadOnlyList<string> ids)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("UPPER(RTRIM(TRIM(").Append(column).Append("), '\\/')) IN (");
        for (int i = 0; i < ids.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            var name = "@d" + i;
            sb.Append(name);
            cmd.Parameters.AddWithValue(name, ids[i]);
        }
        sb.Append(')');
        return sb.ToString();
    }

    // ============== anomaly_events ==============
}
