using System.IO;
using System.Text.Json;
using DiskIoStats.Anomaly;
using Microsoft.Data.Sqlite;

namespace DiskIoStats.History;

public sealed partial class HistoryStore
{
    internal SessionRecord? GetSessionById(long id)
    {
        lock (_gate)
        {
            if (IsDbUnavailable()) return null;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "SELECT id, started_at, ended_at FROM sessions WHERE id = @id";
                cmd.Parameters.AddWithValue("@id", id);
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    return new SessionRecord
                    {
                        Id = reader.GetInt64(0),
                        StartedAt = ParseDateTime(reader.GetString(1)),
                        EndedAt = reader.IsDBNull(2) ? DateTime.MinValue : ParseDateTime(reader.GetString(2))
                    };
                }
            }
            catch { }
            return null;
        }
    }

    /// <summary>
    /// 测试辅助:统计 ended_at IS NULL 的开放会话数量。
    /// 供崩溃恢复测试断言"恢复后只有一个开放会话"。
    /// </summary>
    internal int CountOpenSessions()
    {
        lock (_gate)
        {
            if (IsDbUnavailable()) return 0;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM sessions WHERE ended_at IS NULL";
                return Convert.ToInt32(cmd.ExecuteScalar());
            }
            catch { return 0; }
        }
    }

    // ============== app_minute_stats ==============

    /// <summary>
    /// 写入或合并一行分钟统计。同一 (app_name, minute_start) 已存在时累加字节、刷新峰值。
    /// sample_count 自增,avg 在读取时按字节/sample_count 反推(此处不重算 avg)。
    /// </summary>
    public void UpsertMinuteStat(AppMinuteStat stat)
    {
        if (stat is null) return;
        if (IsDbUnavailable())
        {
            MarkWriteUnavailable();
            return;
        }
        if (FailMinuteWrites)
        {
            MarkWriteUnavailable();
            return;
        }
        lock (_gate)
        {
            using var tx = _connection.BeginTransaction();
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO app_minute_stats
                        (app_name, minute_start, read_bytes, write_bytes,
                         peak_read_bps, peak_write_bps, avg_read_bps, avg_write_bps, sample_count)
                    VALUES
                        (@app, @min, @rb, @wb, @pr, @pw, @ar, @aw, 1)
                    ON CONFLICT(app_name, minute_start) DO UPDATE SET
                        read_bytes     = read_bytes     + excluded.read_bytes,
                        write_bytes    = write_bytes    + excluded.write_bytes,
                        peak_read_bps  = MAX(peak_read_bps,  excluded.peak_read_bps),
                        peak_write_bps = MAX(peak_write_bps, excluded.peak_write_bps),
                        avg_read_bps   = CAST((avg_read_bps * sample_count + excluded.avg_read_bps) AS REAL) / (sample_count + 1),
                        avg_write_bps  = CAST((avg_write_bps * sample_count + excluded.avg_write_bps) AS REAL) / (sample_count + 1),
                        sample_count   = sample_count + 1;
                    """;
                cmd.Parameters.AddWithValue("@app", stat.AppName);
                cmd.Parameters.AddWithValue("@min", FormatDateTime(stat.MinuteStart));
                cmd.Parameters.AddWithValue("@rb", stat.ReadBytes);
                cmd.Parameters.AddWithValue("@wb", stat.WriteBytes);
                cmd.Parameters.AddWithValue("@pr", stat.PeakReadBps);
                cmd.Parameters.AddWithValue("@pw", stat.PeakWriteBps);
                cmd.Parameters.AddWithValue("@ar", stat.AvgReadBps);
                cmd.Parameters.AddWithValue("@aw", stat.AvgWriteBps);
                cmd.ExecuteNonQuery();
                tx.Commit();
                ClearWriteWarning();
            }
            catch (Exception ex)
            {
                tx.Rollback();
                LogWriteFailure(ex, "HistoryStore.UpsertMinuteStat");
            }
        }
    }

    /// <summary>
    /// 批量 upsert,单事务包裹降低 fsync 开销。供每分钟定时器一次写入所有应用。
    /// </summary>
    public void UpsertMinuteStats(IReadOnlyList<AppMinuteStat> stats)
    {
        if (stats is null || stats.Count == 0) return;
        if (IsDbUnavailable())
        {
            MarkWriteUnavailable();
            return;
        }
        if (FailMinuteWrites)
        {
            MarkWriteUnavailable();
            return;
        }
        lock (_gate)
        {
            using var tx = _connection.BeginTransaction();
            try
            {
                // 循环外创建一次命令并预编译 SQL,循环内仅更新参数值,避免重复编译。
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO app_minute_stats
                        (app_name, minute_start, read_bytes, write_bytes,
                         peak_read_bps, peak_write_bps, avg_read_bps, avg_write_bps, sample_count)
                    VALUES
                        (@app, @min, @rb, @wb, @pr, @pw, @ar, @aw, 1)
                    ON CONFLICT(app_name, minute_start) DO UPDATE SET
                        read_bytes     = read_bytes     + excluded.read_bytes,
                        write_bytes    = write_bytes    + excluded.write_bytes,
                        peak_read_bps  = MAX(peak_read_bps,  excluded.peak_read_bps),
                        peak_write_bps = MAX(peak_write_bps, excluded.peak_write_bps),
                        avg_read_bps   = CAST((avg_read_bps * sample_count + excluded.avg_read_bps) AS REAL) / (sample_count + 1),
                        avg_write_bps  = CAST((avg_write_bps * sample_count + excluded.avg_write_bps) AS REAL) / (sample_count + 1),
                        sample_count   = sample_count + 1;
                    """;
                var pApp = cmd.Parameters.AddWithValue("@app", string.Empty);
                var pMin = cmd.Parameters.AddWithValue("@min", string.Empty);
                var pRb = cmd.Parameters.AddWithValue("@rb", 0L);
                var pWb = cmd.Parameters.AddWithValue("@wb", 0L);
                var pPr = cmd.Parameters.AddWithValue("@pr", 0L);
                var pPw = cmd.Parameters.AddWithValue("@pw", 0L);
                var pAr = cmd.Parameters.AddWithValue("@ar", 0L);
                var pAw = cmd.Parameters.AddWithValue("@aw", 0L);

                foreach (var stat in stats)
                {
                    pApp.Value = stat.AppName;
                    pMin.Value = FormatDateTime(stat.MinuteStart);
                    pRb.Value = stat.ReadBytes;
                    pWb.Value = stat.WriteBytes;
                    pPr.Value = stat.PeakReadBps;
                    pPw.Value = stat.PeakWriteBps;
                    pAr.Value = stat.AvgReadBps;
                    pAw.Value = stat.AvgWriteBps;
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
                ClearWriteWarning();
            }
            catch (Exception ex)
            {
                tx.Rollback();
                LogWriteFailure(ex, "HistoryStore.UpsertMinuteStats");
            }
        }
    }

    /// <summary>
    /// 查询趋势:返回 [from, to] 区间内按分钟升序的数据点。
    /// appName 为空时汇总所有应用(按 minute_start 聚合)。
    /// throwOnError=true 时传播异常(供 ViewModel 查询路径捕获并显示错误);
    /// 默认 false(启动加载等路径保持返回空集的旧行为)。
    /// </summary>
    public List<HistoryTrendPoint> QueryTrend(HistoryTrendQuery query, bool throwOnError = false)
    {
        var result = new List<HistoryTrendPoint>();
        if (query is null) return result;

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
                if (string.IsNullOrWhiteSpace(query.AppName))
                {
                    cmd.CommandText = """
                        SELECT minute_start,
                               SUM(read_bytes)     AS rb,
                               SUM(write_bytes)    AS wb,
                               MAX(peak_read_bps)  AS pr,
                               MAX(peak_write_bps) AS pw
                        FROM app_minute_stats
                        WHERE minute_start >= @from AND minute_start <= @to
                        GROUP BY minute_start
                        ORDER BY minute_start ASC;
                        """;
                }
                else
                {
                    cmd.CommandText = """
                        SELECT minute_start, read_bytes, write_bytes, peak_read_bps, peak_write_bps
                        FROM app_minute_stats
                        WHERE app_name = @app AND minute_start >= @from AND minute_start <= @to
                        ORDER BY minute_start ASC;
                        """;
                    cmd.Parameters.AddWithValue("@app", query.AppName);
                }
                cmd.Parameters.AddWithValue("@from", FormatDateTime(query.From));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(query.To));

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new HistoryTrendPoint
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
                // 查询失败返回空集,UI 显示空状态(启动加载等路径保持旧行为)
                _logError(ex, "HistoryStore.QueryTrend");
            }
        }
        return result;
    }

    /// <summary>列出所有曾采集过的应用名(去重,字母序)。</summary>
    public List<string> ListKnownApps()
    {
        var apps = new List<string>();
        lock (_gate)
        {
            if (IsDbUnavailable()) return apps;
            try
            {
                using var cmd = _connection.CreateCommand();
                // WITHOUT ROWID 表的主键以 app_name 开头,逐次跳到下一个不同应用名,
                // 避免 DISTINCT 全表扫描数百万分钟行。名称数量通常只有数百个。
                cmd.CommandText = """
                    WITH RECURSIVE app_names(name) AS (
                        SELECT MIN(app_name) FROM app_minute_stats
                        UNION ALL
                        SELECT (
                            SELECT MIN(app_name)
                            FROM app_minute_stats
                            WHERE app_name > app_names.name
                        )
                        FROM app_names
                        WHERE app_names.name IS NOT NULL
                    )
                    SELECT name FROM app_names WHERE name IS NOT NULL;
                    """;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    apps.Add(reader.GetString(0));
                }
            }
            catch
            {
                // 忽略,返回空集
            }
        }
        return apps;
    }

    /// <summary>
    /// 查询指定时间范围内各应用的读写贡献排行(按总读写量降序)。
    /// 供历史页"全部应用"查询时显示贡献排行。从 app_minute_stats 按应用聚合。
    /// </summary>
    public List<AppContribution> QueryAppContributions(DateTime from, DateTime to, bool throwOnError = false)
    {
        var result = new List<AppContribution>();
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
                    SELECT app_name,
                           SUM(read_bytes)     AS rb,
                           SUM(write_bytes)    AS wb,
                           MAX(peak_read_bps)  AS pr,
                           MAX(peak_write_bps) AS pw
                    FROM app_minute_stats
                    WHERE minute_start >= @from AND minute_start <= @to
                    GROUP BY app_name
                    ORDER BY (SUM(read_bytes) + SUM(write_bytes)) DESC;
                    """;
                cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(to));
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new AppContribution
                    {
                        AppName = reader.GetString(0),
                        TotalRead = reader.GetInt64(1),
                        TotalWrite = reader.GetInt64(2),
                        PeakReadBps = reader.GetInt64(3),
                        PeakWriteBps = reader.GetInt64(4)
                    });
                }
            }
            catch (Exception ex) when (!throwOnError)
            {
                _logError(ex, "HistoryStore.QueryAppContributions");
            }
        }
        return result;
    }

    /// <summary>列出异常事件中出现过的磁盘 ID(去重,字母序),供历史页磁盘筛选下拉。</summary>
    /// <summary>
    /// 按半开区间读取 ETW 已识别的文件请求目标卷(排除 &lt;unknown&gt;),
    /// 供文件占比筛选只提供本次成功查询实际出现过的卷。
    /// </summary>
    public List<string> ListAppDiskTargetVolumes(DateTime from, DateTime toExclusive)
    {
        var disks = new List<string>();
        if (from >= toExclusive) return disks;
        lock (_gate)
        {
            if (IsDbUnavailable()) return disks;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    SELECT DISTINCT disk_id
                    FROM app_disk_minute_stats
                    WHERE minute_start >= @from AND minute_start < @to
                      AND disk_id <> '' AND disk_id <> '<unknown>'
                    ORDER BY disk_id ASC;
                    """;
                cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(toExclusive));
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    disks.Add(reader.GetString(0));
                }
            }
            catch
            {
                // 忽略,返回空集
            }
        }
        return disks;
    }

    public List<string> ListKnownDisks()
    {
        var disks = new List<string>();
        lock (_gate)
        {
            if (IsDbUnavailable()) return disks;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "SELECT DISTINCT disk_id FROM anomaly_events ORDER BY disk_id ASC;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    disks.Add(reader.GetString(0));
                }
            }
            catch
            {
                // 忽略,返回空集
            }
        }
        return disks;
    }

    /// <summary>
    /// 查询小时级热力图聚合:以日期(行) × 小时 0-23(列)为维度,聚合读+写总字节。
    /// 用于历史页「峰值时段热力图」。appName 为空时汇总全部应用。
    /// 长时间区间(如 30 天)约 720 格,属可控范围。
    /// </summary>
    public List<HourlyHeatCell> QueryHourlyHeatmap(DateTime from, DateTime to, string? appName = null, bool throwOnError = false)
    {
        var result = new List<HourlyHeatCell>();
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
                var whereSql = "WHERE minute_start >= @from AND minute_start <= @to";
                if (!string.IsNullOrWhiteSpace(appName))
                {
                    whereSql += " AND app_name = @app";
                    cmd.Parameters.AddWithValue("@app", appName);
                }
                cmd.CommandText = $"""
                    SELECT date(minute_start) AS day,
                           CAST(strftime('%H', minute_start) AS INTEGER) AS hour,
                           SUM(read_bytes)  AS rb,
                           SUM(write_bytes) AS wb,
                           SUM(read_bytes) + SUM(write_bytes) AS total
                    FROM app_minute_stats
                    {whereSql}
                    GROUP BY day, hour
                    ORDER BY day ASC, hour ASC;
                    """;
                cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(to));

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new HourlyHeatCell
                    {
                        DayText = reader.GetString(0),
                        Hour = reader.GetInt32(1),
                        ReadBytes = reader.GetInt64(2),
                        WriteBytes = reader.GetInt64(3),
                        TotalBytes = reader.GetInt64(4)
                    });
                }
            }
            catch (Exception ex) when (!throwOnError)
            {
                _logError(ex, "HistoryStore.QueryHourlyHeatmap");
            }
        }
        return result;
    }

    // ============== disk_minute_stats ==============

    /// <summary>
    /// 批量 upsert 按盘分钟统计,单事务包裹降低 fsync 开销。供每分钟定时器一次写入所有磁盘。
}
