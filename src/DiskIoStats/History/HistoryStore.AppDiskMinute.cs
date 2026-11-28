using Microsoft.Data.Sqlite;

namespace DiskIoStats.History;

public sealed partial class HistoryStore
{
    // ============== app_disk_minute_stats ==============

    /// <summary>
    /// 批量 upsert 应用×盘分钟统计,单事务包裹降低 fsync 开销。
    /// 同一 (session_id, app_name, disk_id, minute_start) 已存在时累加字节与 sample_count。
    /// 供分钟定时器把 ETW 归因窗口按 WindowEndedAt 归属的分钟桶一次写入。
    /// </summary>
    public void UpsertAppDiskMinuteStats(IReadOnlyList<AppDiskMinuteStat> stats)
    {
        if (stats is null || stats.Count == 0) return;
        if (IsDbUnavailable())
        {
            MarkWriteUnavailable();
            return;
        }
        // BH-009:拒绝 BeginSession 失败哨兵 session_id(<0),避免污染历史关联。
        if (stats.Any(s => s.SessionId < 0)) return;
        lock (_gate)
        {
            using var tx = _connection.BeginTransaction();
            try
            {
                // 循环外创建一次命令并预编译 SQL,循环内仅更新参数值,避免重复编译。
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO app_disk_minute_stats
                        (session_id, app_name, disk_id, minute_start, read_bytes, write_bytes, sample_count)
                    VALUES
                        (@sid, @app, @disk, @min, @rb, @wb, @sc)
                    ON CONFLICT(session_id, app_name, disk_id, minute_start) DO UPDATE SET
                        read_bytes   = read_bytes   + excluded.read_bytes,
                        write_bytes  = write_bytes  + excluded.write_bytes,
                        sample_count = sample_count + excluded.sample_count;
                    """;
                var pSid = cmd.Parameters.AddWithValue("@sid", 0L);
                var pApp = cmd.Parameters.AddWithValue("@app", string.Empty);
                var pDisk = cmd.Parameters.AddWithValue("@disk", string.Empty);
                var pMin = cmd.Parameters.AddWithValue("@min", string.Empty);
                var pRb = cmd.Parameters.AddWithValue("@rb", 0L);
                var pWb = cmd.Parameters.AddWithValue("@wb", 0L);
                var pSc = cmd.Parameters.AddWithValue("@sc", 0);

                foreach (var stat in stats)
                {
                    pSid.Value = stat.SessionId;
                    pApp.Value = stat.AppName;
                    pDisk.Value = stat.DiskId;
                    pMin.Value = FormatDateTime(stat.MinuteStart);
                    pRb.Value = stat.ReadBytes;
                    pWb.Value = stat.WriteBytes;
                    pSc.Value = stat.SampleCount;
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
                ClearWriteWarning();
            }
            catch (Exception ex)
            {
                tx.Rollback();
                LogWriteFailure(ex, "HistoryStore.UpsertAppDiskMinuteStats");
            }
        }
    }

    /// <summary>
    /// 应用×盘热力图查询:先按应用总量(读+写)选 Top-N 应用,再返回这些应用的全部
    /// app_name × disk_id 聚合行。不能用 (app_name, disk_id) 直接 LIMIT 冒充 Top-N 应用。
    /// 返回行同时含 ReadBytes/WriteBytes/TotalBytes,供 Task 7 直接装配矩阵。
    /// </summary>
    public List<AppDiskShare> QueryAppDiskHeatmap(DateTime from, DateTime to, int topN = 10)
    {
        var result = new List<AppDiskShare>();
        lock (_gate)
        {
            if (IsDbUnavailable()) return result;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    WITH top_apps AS (
                        SELECT app_name, SUM(read_bytes + write_bytes) AS total_bytes
                        FROM app_disk_minute_stats
                        WHERE minute_start >= @from AND minute_start <= @to
                          AND disk_id <> '<unknown>'
                        GROUP BY app_name
                        ORDER BY total_bytes DESC, app_name
                        LIMIT @topN
                    )
                    SELECT s.app_name, s.disk_id,
                           SUM(s.read_bytes) AS read_bytes,
                           SUM(s.write_bytes) AS write_bytes,
                           SUM(s.read_bytes + s.write_bytes) AS total_bytes
                    FROM app_disk_minute_stats s
                    INNER JOIN top_apps a ON a.app_name = s.app_name
                    WHERE s.minute_start >= @from AND s.minute_start <= @to
                      AND s.disk_id <> '<unknown>'
                    GROUP BY s.app_name, s.disk_id
                    ORDER BY s.app_name, s.disk_id;
                    """;
                cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(to));
                cmd.Parameters.AddWithValue("@topN", topN);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new AppDiskShare
                    {
                        AppName = reader.GetString(0),
                        DiskId = reader.GetString(1),
                        ReadBytes = reader.GetInt64(2),
                        WriteBytes = reader.GetInt64(3),
                        TotalBytes = reader.GetInt64(4)
                    });
                }
            }
            catch (Exception ex)
            {
                // 查询失败返回空集,UI 显示空状态
                _logError(ex, "HistoryStore.QueryAppDiskHeatmap");
            }
        }
        return result;
    }

    /// <summary>
    /// 应用占比数据:按应用聚合 read/write/total(跨盘合计),可选 disk_id 精确过滤。
    /// 按总量降序返回全量已归属应用,由调用方(VM)自行选取 Top 10 与"其余已归属"合并;
    /// 未归属/未覆盖数据不得虚构为某个应用。
    /// </summary>
    /// <param name="excludeUnknownDisk">
    /// true 时排除 disk_id='&lt;unknown&gt;' 行,供"按盘归因"排行使用;
    /// 默认 false 保持占比条既有行为(目标盘未解析但仍能识别应用的行仍计入占比)。
    /// </param>
    public List<AppDiskShare> QueryAppDiskShares(
        DateTime from, DateTime to, string? diskId = null, bool excludeUnknownDisk = false)
    {
        var result = new List<AppDiskShare>();
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            if (IsDbUnavailable()) return result;
            try
            {
                using var cmd = _connection.CreateCommand();
                var whereSql = "WHERE minute_start >= @from AND minute_start <= @to";
                if (!string.IsNullOrWhiteSpace(diskId))
                {
                    whereSql += " AND disk_id = @disk";
                    cmd.Parameters.AddWithValue("@disk", diskId);
                }
                else if (excludeUnknownDisk)
                {
                    whereSql += " AND disk_id <> '<unknown>'";
                }
                cmd.CommandText = $"""
                    SELECT app_name,
                           SUM(read_bytes)  AS rb,
                           SUM(write_bytes) AS wb,
                           SUM(read_bytes) + SUM(write_bytes) AS total
                    FROM app_disk_minute_stats
                    {whereSql}
                    GROUP BY app_name
                    ORDER BY total DESC, app_name;
                    """;
                cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(to));

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new AppDiskShare
                    {
                        AppName = reader.GetString(0),
                        ReadBytes = reader.GetInt64(1),
                        WriteBytes = reader.GetInt64(2),
                        TotalBytes = reader.GetInt64(3)
                    });
                }
            }
            catch (Exception ex)
            {
                // 查询失败返回空集,UI 显示空状态
                _logError(ex, "HistoryStore.QueryAppDiskShares");
            }
        }
        return result;
    }
}
