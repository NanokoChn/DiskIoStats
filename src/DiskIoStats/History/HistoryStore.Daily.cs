using System.IO;
using System.Text.Json;
using System.Threading;
using DiskIoStats.Anomaly;
using Microsoft.Data.Sqlite;

namespace DiskIoStats.History;

public sealed partial class HistoryStore
{
    /// <summary>
    /// 查询日报(指定日期范围,按总读写量倒序)。
    /// throwOnError=true 时传播异常(供 ViewModel 查询路径捕获并显示错误)。
    /// </summary>
    public List<DailySummary> QueryDailySummaries(DateTime from, DateTime to, string? appName = null, bool throwOnError = false)
    {
        Interlocked.Increment(ref _queryDailySummariesCallCount);
        if (FailDailySummaryQueries && throwOnError)
        {
            throw new InvalidOperationException("模拟日报查询失败");
        }
        var result = new List<DailySummary>();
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
                var where = "WHERE day >= @from AND day <= @to";
                if (!string.IsNullOrWhiteSpace(appName))
                {
                    where += " AND app_name = @app";
                    cmd.Parameters.AddWithValue("@app", appName);
                }
                cmd.CommandText = $"""
                    SELECT day, app_name, total_read, total_write,
                           anomaly_count, peak_hour, peak_read_bps, peak_write_bps
                    FROM daily_summary
                    {where}
                    ORDER BY day DESC, (total_read + total_write) DESC;
                    """;
                cmd.Parameters.AddWithValue("@from", from.ToString("yyyy-MM-dd"));
                cmd.Parameters.AddWithValue("@to", to.ToString("yyyy-MM-dd"));

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new DailySummary
                    {
                        Day = DateTime.ParseExact(reader.GetString(0), "yyyy-MM-dd", null),
                        AppName = reader.GetString(1),
                        TotalRead = reader.GetInt64(2),
                        TotalWrite = reader.GetInt64(3),
                        AnomalyCount = reader.GetInt32(4),
                        PeakHour = reader.IsDBNull(5) ? null : reader.GetInt32(5),
                        PeakReadBps = reader.GetInt64(6),
                        PeakWriteBps = reader.GetInt64(7)
                    });
                }
            }
            catch (Exception ex) when (!throwOnError)
            {
                _logError(ex, "HistoryStore.QueryDailySummaries");
            }
        }
        return result;
    }

    /// <summary>检查指定日期的 daily_summary 是否已生成(用于"每天首次启动时"判断)。</summary>
    public bool HasDailySummary(DateTime day)
    {
        lock (_gate)
        {
            if (IsDbUnavailable()) return false;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM daily_summary WHERE day = @day;";
                cmd.Parameters.AddWithValue("@day", day.Date.ToString("yyyy-MM-dd"));
                var count = Convert.ToInt64(cmd.ExecuteScalar());
                return count > 0;
            }
            catch
            {
                return false;
            }
        }
    }

    // ============== 体积控制 ==============

    /// <summary>
    /// 清理超过保留天数的旧数据:app_minute_stats、disk_minute_stats、app_disk_minute_stats、
    /// sessions。不同时清理 anomaly_events（由 PurgeAnomalyEvents 按异常保留策略处理）。
    /// 同时清理已过期的 suppression_rules(ExpiresAt <= now)。
    /// 默认保留 90 天。daily_summary 不清理(年度汇总用)。smart_snapshots 独立 365 天策略不动。
    /// </summary>
    public int PurgeOldData(int retentionDays = 90)
    {
        if (_dbFailed || retentionDays <= 0) return 0;
        var cutoff = DateTime.Now.AddDays(-retentionDays);
        var cutoffStr = FormatDateTime(cutoff);
        var nowStr = FormatDateTime(DateTime.Now);

        var total = 0;
        lock (_gate)
        {
            using var tx = _connection.BeginTransaction();
            try
            {
                using (var cmd = _connection.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "DELETE FROM app_minute_stats WHERE minute_start < @cutoff;";
                    cmd.Parameters.AddWithValue("@cutoff", cutoffStr);
                    total += cmd.ExecuteNonQuery();
                }
                using (var cmd = _connection.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "DELETE FROM disk_minute_stats WHERE minute_start < @cutoff;";
                    cmd.Parameters.AddWithValue("@cutoff", cutoffStr);
                    total += cmd.ExecuteNonQuery();
                }
                // 物理盘分钟账本使用 UTC Unix 秒,与本地 cutoff 比较前换算成同一时刻。
                using (var cmd = _connection.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "DELETE FROM physical_disk_minute_stats WHERE minute_start_utc < @cutoff;";
                    cmd.Parameters.AddWithValue("@cutoff", new DateTimeOffset(cutoff.ToUniversalTime()).ToUnixTimeSeconds());
                    total += cmd.ExecuteNonQuery();
                }
                // app_disk_minute_stats:与 app_minute_stats/disk_minute_stats 共用同一 cutoff(Phase 2 落库后启用)。
                // 不设独立保留常量,一律使用调用方传入 retentionDays 推导的 cutoff。
                using (var cmd = _connection.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "DELETE FROM app_disk_minute_stats WHERE minute_start < @cutoff;";
                    cmd.Parameters.AddWithValue("@cutoff", cutoffStr);
                    total += cmd.ExecuteNonQuery();
                }
                // sessions:清理 90 天前已结束的会话(ended_at 非空且早于 cutoff)。
                // 未结束的会话(ended_at IS NULL)保留,避免误删当前会话。
                using (var cmd = _connection.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "DELETE FROM sessions WHERE ended_at IS NOT NULL AND ended_at < @cutoff;";
                    cmd.Parameters.AddWithValue("@cutoff", cutoffStr);
                    total += cmd.ExecuteNonQuery();
                }
                // suppression_rules:清理已过期的规则(ExpiresAt <= now)。
                // 永久规则(ExpiresAt IS NULL)不清理。
                using (var cmd = _connection.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "DELETE FROM suppression_rules WHERE expires_at IS NOT NULL AND expires_at <= @now;";
                    cmd.Parameters.AddWithValue("@now", nowStr);
                    total += cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                return 0;
            }

            // 技术债:运行期 WAL 体积控制。大删除(如 90 天清理)后 WAL 中残留大量
            // 已删除页,若不 checkpoint 会持续膨胀(当前仅 Dispose 时 TRUNCATE)。
            // PASSIVE 不阻塞其他连接、不强制刷新,失败不影响清理结果。
            try
            {
                using var ckpt = _connection.CreateCommand();
                ckpt.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
                ckpt.ExecuteNonQuery();
            }
            catch
            {
                // checkpoint 失败不影响数据清理结果
            }
        }
        return total;
    }

    // ============== Helpers ==============
}
