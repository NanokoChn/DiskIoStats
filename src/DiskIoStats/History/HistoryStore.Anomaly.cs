using System.IO;
using System.Text.Json;
using DiskIoStats.Anomaly;
using DiskIoStats.Helpers;
using Microsoft.Data.Sqlite;

namespace DiskIoStats.History;

public sealed partial class HistoryStore
{

    /// <summary>从 anomaly-events.json 迁移历史事件到 SQLite。已存在同 id 跳过(幂等)。</summary>
    public int MigrateAnomalyEventsFromJson(string jsonPath)
    {
        if (_dbFailed || !File.Exists(jsonPath)) return 0;

        List<AnomalyEvent>? events;
        try
        {
            var json = File.ReadAllText(jsonPath);
            events = JsonSerializer.Deserialize<List<AnomalyEvent>>(json);
        }
        catch
        {
            return 0;
        }
        if (events is null || events.Count == 0) return 0;

        var migrated = 0;
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            var ok = TryExecuteInTransaction(tx =>
            {
                foreach (var ev in events)
                {
                    // 迁移语义:已存在的 id 跳过(INSERT OR IGNORE),不覆盖运行期已更新的事件状态。
                    // ExecuteNonQuery 返回 1 表示新插入,0 表示已存在被忽略。
                    if (UpsertAnomalyEventInternal(cmd => CreateEventInsertIfAbsentCommand(cmd, ev, tx)) > 0) migrated++;
                }
            }, ex => _logError(ex, "HistoryStore.MigrateAnomalyEventsFromJson"));
            if (!ok) return 0;
        }
        return migrated;
    }

    /// <summary>写入或更新单个异常事件。</summary>
    public void UpsertAnomalyEvent(AnomalyEvent ev)
    {
        if (_dbFailed || ev is null) return;
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            TryExecuteInTransaction(tx =>
            {
                UpsertAnomalyEventInternal(cmd => CreateEventInsertCommand(cmd, ev, tx));
            }, ex => _logError(ex, "HistoryStore.UpsertAnomalyEvent"));
        }
    }

    /// <summary>批量写入事件(用于初始化加载全部历史)。</summary>
    public void UpsertAnomalyEvents(IReadOnlyList<AnomalyEvent> events)
    {
        if (_dbFailed || events is null || events.Count == 0) return;
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            TryExecuteInTransaction(tx =>
            {
                foreach (var ev in events)
                {
                    UpsertAnomalyEventInternal(cmd => CreateEventInsertCommand(cmd, ev, tx));
                }
            }, ex => _logError(ex, "HistoryStore.UpsertAnomalyEvents"));
        }
    }

    /// <summary>
    /// 查询异常事件(按时间倒序,可按磁盘/应用筛选)。
    /// throwOnError=true 时传播异常(供 ViewModel 查询路径捕获并显示错误)。
    /// </summary>
    public List<AnomalyEvent> QueryAnomalyEvents(DateTime from, DateTime to, string? diskId = null, string? appName = null, bool throwOnError = false)
    {
        var result = new List<AnomalyEvent>();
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
                var where = "WHERE started_at >= @from AND started_at <= @to";
                if (!string.IsNullOrWhiteSpace(diskId))
                {
                    where += " AND disk_id = @disk";
                    cmd.Parameters.AddWithValue("@disk", diskId);
                }
                // M-13:应用过滤需在内存做(suspected_processes 是 JSON),若先 LIMIT 500 再过滤,
                // 该应用的匹配事件若不在全局最新 500 条内将永远查不到。
                // appName 非空时不加 LIMIT,内存过滤后由调用方分页;无 appName 时保留 500 上限。
                var limitClause = string.IsNullOrWhiteSpace(appName) ? " LIMIT 500" : "";
                cmd.CommandText = $"""
                    SELECT id, disk_id, type, direction, severity, status,
                           started_at, ended_at, peak_bytes_per_sec,
                           total_read_bytes, total_write_bytes, rule_summary,
                           suspected_processes, user_action_at, user_action
                    FROM anomaly_events
                    {where}
                    ORDER BY started_at DESC
                    {limitClause};
                    """;
                cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(to));

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var ev = ReadAnomalyEvent(reader);
                    // 应用过滤需在内存做(suspected_processes 是 JSON)
                    if (!string.IsNullOrWhiteSpace(appName))
                    {
                        var matched = ev.SuspectedProcesses.Any(s =>
                            string.Equals(s.ProcessName, appName, StringComparison.OrdinalIgnoreCase));
                        if (!matched) continue;
                    }
                    result.Add(ev);
                }
            }
            catch (Exception ex) when (!throwOnError)
            {
                // 返回空集(启动加载等路径保持旧行为)
                _logError(ex, "HistoryStore.QueryAnomalyEvents");
            }
        }
        return result;
    }

    // ============== suppression_rules ==============

    /// <summary>
    /// S1:从 anomaly-suppressions.json 迁移抑制规则到 SQLite。已存在同 id 跳过(幂等)。
    /// 迁移语义与 MigrateAnomalyEventsFromJson 一致:INSERT OR IGNORE,不覆盖运行期已更新条目。
    /// </summary>
    public int MigrateSuppressionsFromJson(string jsonPath)
    {
        if (_dbFailed || !File.Exists(jsonPath)) return 0;

        List<SuppressionRule>? rules;
        try
        {
            var json = File.ReadAllText(jsonPath);
            rules = JsonSerializer.Deserialize<List<SuppressionRule>>(json);
        }
        catch
        {
            return 0;
        }
        if (rules is null || rules.Count == 0) return 0;

        var migrated = 0;
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            var ok = TryExecuteInTransaction(tx =>
            {
                foreach (var rule in rules)
                {
                    using var cmd = _connection.CreateCommand();
                    if (CreateSuppressionInsertIfAbsentCommand(cmd, rule, tx) > 0) migrated++;
                }
            }, onFailure: null);
            if (!ok) return 0;
        }
        return migrated;
    }

    /// <summary>S1:批量写入或更新抑制规则(用于保存用户操作)。单事务 upsert。</summary>
    public void UpsertSuppressionRules(IReadOnlyList<SuppressionRule> rules)
    {
        if (_dbFailed || rules is null || rules.Count == 0) return;
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            TryExecuteInTransaction(tx =>
            {
                foreach (var rule in rules)
                {
                    using var cmd = _connection.CreateCommand();
                    CreateSuppressionUpsertCommand(cmd, rule, tx);
                }
            }, ex => _logError(ex, "HistoryStore.UpsertSuppressionRules"));
        }
    }

    /// <summary>
    /// P1-4:单条抑制规则 upsert(用于 Snooze/Trust 去重后写入替换后的单条规则)。
    /// 比 UpsertSuppressionRules(全量列表)更高效:只写一条而非重写整个列表。
    /// </summary>
    public bool UpsertSuppressionRule(SuppressionRule rule)
    {
        if (_dbFailed || rule is null) return false;
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            return TryExecuteInTransaction(tx =>
            {
                using var cmd = _connection.CreateCommand();
                CreateSuppressionUpsertCommand(cmd, rule, tx);
            }, ex => _logError(ex, "HistoryStore.UpsertSuppressionRule"));
        }
    }

    /// <summary>
    /// P1-4:按语义键去重后写入单条抑制规则。在一个事务内先删除同语义键的旧行,
    /// 再 INSERT OR REPLACE 写入新规则。DELETE 使用 SemanticKey 同款规范化:
    /// UPPER(TRIM(target_value)) 匹配,与模型 SemanticKey() 的 Trim+ToUpperInvariant 一致。
    /// </summary>
    public bool UpsertSuppressionRuleWithDedup(SuppressionRule rule)
    {
        return UpsertSuppressionRuleWithDedup(rule, out _);
    }

    /// <summary>
    /// 按语义键替换规则，并返回事务中被替换的旧行，供跨步骤失败时恢复。
    /// </summary>
    internal bool UpsertSuppressionRuleWithDedup(
        SuppressionRule rule,
        out IReadOnlyList<SuppressionRule> replacedRules)
    {
        replacedRules = Array.Empty<SuppressionRule>();
        if (_dbFailed || rule is null) return false;
        var normalizedTv = (rule.TargetValue ?? string.Empty).Trim().ToUpperInvariant();
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            IReadOnlyList<SuppressionRule> replaced = Array.Empty<SuppressionRule>();
            var ok = TryExecuteInTransaction(tx =>
            {
                replaced = ReadSuppressionRulesBySemanticKey(tx, rule, normalizedTv);

                // Delete existing rows matching the same semantic key (normalized comparison)
                using (var delCmd = _connection.CreateCommand())
                {
                    delCmd.Transaction = tx;
                    var sql = "DELETE FROM suppression_rules WHERE target_type = @tt AND UPPER(TRIM(target_value)) = @tv";
                    if (rule.Type.HasValue)
                        sql += " AND type = @type_param";
                    else
                        sql += " AND type IS NULL";
                    if (rule.Direction.HasValue)
                        sql += " AND direction = @dir_param";
                    else
                        sql += " AND direction IS NULL";
                    delCmd.CommandText = sql;
                    delCmd.Parameters.AddWithValue("@tt", rule.TargetType);
                    delCmd.Parameters.AddWithValue("@tv", normalizedTv);
                    if (rule.Type.HasValue)
                        delCmd.Parameters.AddWithValue("@type_param", (int)rule.Type.Value);
                    if (rule.Direction.HasValue)
                        delCmd.Parameters.AddWithValue("@dir_param", (int)rule.Direction.Value);
                    delCmd.ExecuteNonQuery();
                }

                // Insert the new rule
                using (var insCmd = _connection.CreateCommand())
                {
                    insCmd.Transaction = tx;
                    insCmd.CommandText = """
                        INSERT OR REPLACE INTO suppression_rules
                            (id, target_type, target_value, type, direction, created_at, expires_at)
                        VALUES
                            (@id, @tt2, @tv2, @type2, @dir2, @ca2, @ea2);
                        """;
                    insCmd.Parameters.AddWithValue("@id", rule.Id);
                    insCmd.Parameters.AddWithValue("@tt2", rule.TargetType);
                    insCmd.Parameters.AddWithValue("@tv2", rule.TargetValue);
                    insCmd.Parameters.AddWithValue("@type2", rule.Type.HasValue ? (int)rule.Type.Value : (object)DBNull.Value);
                    insCmd.Parameters.AddWithValue("@dir2", rule.Direction.HasValue ? (int)rule.Direction.Value : (object)DBNull.Value);
                    insCmd.Parameters.AddWithValue("@ca2", FormatDateTime(rule.CreatedAt));
                    insCmd.Parameters.AddWithValue("@ea2", rule.ExpiresAt.HasValue ? FormatDateTime(rule.ExpiresAt.Value) : (object)DBNull.Value);
                    insCmd.ExecuteNonQuery();
                }
            }, ex => _logError(ex, "HistoryStore.UpsertSuppressionRuleWithDedup"));
            replacedRules = replaced;
            return ok;
        }
    }

    /// <summary>
    /// P2-11c:按 Id 删除单条抑制规则(用于撤销暂停/信任)。
    /// 返回 true 表示删除成功(DB 执行无异常),false 表示失败(调用方应保留 UI 项)。
    /// </summary>
    /// <summary>
    /// 恢复一次语义替换操作:删除当前替换行并恢复被替换的全部旧行。
    /// 删除与恢复在同一事务中执行,避免告警闭合失败后抑制规则丢失。
    /// </summary>
    internal bool RestoreSuppressionRuleReplacement(
        SuppressionRule replacement,
        IReadOnlyList<SuppressionRule> replacedRules)
    {
        if (_dbFailed || replacement is null) return false;
        var normalizedTv = (replacement.TargetValue ?? string.Empty).Trim().ToUpperInvariant();
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            return TryExecuteInTransaction(tx =>
            {
                using (var delCmd = _connection.CreateCommand())
                {
                    delCmd.Transaction = tx;
                    var sql = "DELETE FROM suppression_rules WHERE target_type = @tt AND UPPER(TRIM(target_value)) = @tv";
                    if (replacement.Type.HasValue)
                        sql += " AND type = @type_param";
                    else
                        sql += " AND type IS NULL";
                    if (replacement.Direction.HasValue)
                        sql += " AND direction = @dir_param";
                    else
                        sql += " AND direction IS NULL";
                    delCmd.CommandText = sql;
                    delCmd.Parameters.AddWithValue("@tt", replacement.TargetType);
                    delCmd.Parameters.AddWithValue("@tv", normalizedTv);
                    if (replacement.Type.HasValue)
                        delCmd.Parameters.AddWithValue("@type_param", (int)replacement.Type.Value);
                    if (replacement.Direction.HasValue)
                        delCmd.Parameters.AddWithValue("@dir_param", (int)replacement.Direction.Value);
                    delCmd.ExecuteNonQuery();
                }

                foreach (var oldRule in replacedRules)
                {
                    using var insCmd = _connection.CreateCommand();
                    CreateSuppressionUpsertCommand(insCmd, oldRule, tx);
                }
            }, ex => _logError(ex, "HistoryStore.RestoreSuppressionRuleReplacement"));
        }
    }

    private List<SuppressionRule> ReadSuppressionRulesBySemanticKey(
        SqliteTransaction tx,
        SuppressionRule rule,
        string normalizedTv)
    {
        var result = new List<SuppressionRule>();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        var sql = """
            SELECT id, target_type, target_value, type, direction,
                   created_at, expires_at
            FROM suppression_rules
            WHERE target_type = @tt AND UPPER(TRIM(target_value)) = @tv
            """;
        if (rule.Type.HasValue)
            sql += " AND type = @type_param";
        else
            sql += " AND type IS NULL";
        if (rule.Direction.HasValue)
            sql += " AND direction = @dir_param";
        else
            sql += " AND direction IS NULL";
        cmd.CommandText = sql + ";";
        cmd.Parameters.AddWithValue("@tt", rule.TargetType);
        cmd.Parameters.AddWithValue("@tv", normalizedTv);
        if (rule.Type.HasValue)
            cmd.Parameters.AddWithValue("@type_param", (int)rule.Type.Value);
        if (rule.Direction.HasValue)
            cmd.Parameters.AddWithValue("@dir_param", (int)rule.Direction.Value);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add(ReadSuppressionRule(reader));
        }
        return result;
    }

    public bool DeleteSuppressionRule(string id)
    {
        if (_dbFailed || string.IsNullOrEmpty(id)) return false;
        lock (_gate)
        {
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "DELETE FROM suppression_rules WHERE id = @id;";
                cmd.Parameters.AddWithValue("@id", id);
                cmd.ExecuteNonQuery();
                return true;
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.DeleteSuppressionRule");
                return false;
            }
        }
    }

    /// <summary>
    /// P1-4:清理已过期的抑制规则(ExpiresAt &lt;= now)。仅 DELETE,不改变 schema。
    /// 永久规则(ExpiresAt IS NULL)不清理。
    /// 在启动加载和低频维护周期(PurgeOldData)调用,保持 DB 和内存一致。
    /// </summary>
    public int DeleteExpiredSuppressionRules(DateTime now)
    {
        if (_dbFailed) return 0;
        var nowStr = FormatDateTime(now);
        lock (_gate)
        {
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "DELETE FROM suppression_rules WHERE expires_at IS NOT NULL AND expires_at <= @now;";
                cmd.Parameters.AddWithValue("@now", nowStr);
                return cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.DeleteExpiredSuppressionRules");
                return 0;
            }
        }
    }

    /// <summary>
    /// 按"异常历史保留天数"仅清理 anomaly_events(保留仍 Active 的事件)。
    /// 供设置保存路径(UpdateRuntimeSettingsAsync)同步异常保留策略使用;
    /// 分钟级明细/会话等表不受异常保留设置影响,仍由 PurgeOldData 按分钟保留天数清理。
    /// </summary>
    public int PurgeAnomalyEvents(int retentionDays)
    {
        if (_dbFailed || retentionDays <= 0) return 0;
        var cutoffStr = FormatDateTime(DateTime.Now.AddDays(-retentionDays));
        lock (_gate)
        {
            try
            {
                using var cmd = _connection.CreateCommand();
                // status != 0 表示非 Active(0),保留仍活跃的事件避免误删(与 PurgeOldData 口径一致)
                cmd.CommandText = "DELETE FROM anomaly_events WHERE started_at < @cutoff AND status != 0;";
                cmd.Parameters.AddWithValue("@cutoff", cutoffStr);
                return cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.PurgeAnomalyEvents");
                return 0;
            }
        }
    }

    /// <summary>S1:查询全部抑制规则(供启动加载)。</summary>
    public List<SuppressionRule> QuerySuppressionRules()
    {
        var result = new List<SuppressionRule>();
        lock (_gate)
        {
            if (IsDbUnavailable()) return result;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    SELECT id, target_type, target_value, type, direction,
                           created_at, expires_at
                    FROM suppression_rules;
                    """;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(ReadSuppressionRule(reader));
                }
            }
            catch
            {
                // 返回空集
            }
        }
        return result;
    }

    /// <summary>迁移专用:INSERT OR IGNORE 语义,已存在同 id 跳过。返回 1=新插入,0=被忽略。</summary>
    private int CreateSuppressionInsertIfAbsentCommand(SqliteCommand cmd, SuppressionRule rule, SqliteTransaction tx)
    {
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO suppression_rules
                (id, target_type, target_value, type, direction, created_at, expires_at)
            VALUES
                (@id, @tt, @tv, @type, @dir, @ca, @ea)
            ON CONFLICT(id) DO NOTHING;
            """;
        BindSuppressionParameters(cmd, rule);
        return cmd.ExecuteNonQuery();
    }

    /// <summary>upsert:INSERT ... ON CONFLICT(id) DO UPDATE。</summary>
    private void CreateSuppressionUpsertCommand(SqliteCommand cmd, SuppressionRule rule, SqliteTransaction tx)
    {
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO suppression_rules
                (id, target_type, target_value, type, direction, created_at, expires_at)
            VALUES
                (@id, @tt, @tv, @type, @dir, @ca, @ea)
            ON CONFLICT(id) DO UPDATE SET
                target_type = excluded.target_type,
                target_value = excluded.target_value,
                type = excluded.type,
                direction = excluded.direction,
                created_at = excluded.created_at,
                expires_at = excluded.expires_at;
            """;
        BindSuppressionParameters(cmd, rule);
        cmd.ExecuteNonQuery();
    }

    private static void BindSuppressionParameters(SqliteCommand cmd, SuppressionRule rule)
    {
        cmd.Parameters.AddWithValue("@id", rule.Id);
        cmd.Parameters.AddWithValue("@tt", rule.TargetType);
        cmd.Parameters.AddWithValue("@tv", rule.TargetValue);
        // 可空枚举:有值存 (int),无值存 NULL(与 anomaly_events 的可空列同惯例)。
        cmd.Parameters.AddWithValue("@type", rule.Type.HasValue ? (int)rule.Type.Value : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@dir", rule.Direction.HasValue ? (int)rule.Direction.Value : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@ca", FormatDateTime(rule.CreatedAt));
        cmd.Parameters.AddWithValue("@ea", rule.ExpiresAt.HasValue ? FormatDateTime(rule.ExpiresAt.Value) : (object)DBNull.Value);
    }

    private static SuppressionRule ReadSuppressionRule(SqliteDataReader reader)
    {
        return new SuppressionRule
        {
            Id = reader.GetString(0),
            TargetType = reader.GetString(1),
            TargetValue = reader.GetString(2),
            Type = reader.IsDBNull(3) ? null : (AnomalyType)reader.GetInt32(3),
            Direction = reader.IsDBNull(4) ? null : (AnomalyDirection)reader.GetInt32(4),
            CreatedAt = ParseDateTime(reader.GetString(5)),
            ExpiresAt = reader.IsDBNull(6) ? null : ParseDateTime(reader.GetString(6))
        };
    }

    // ============== daily_summary ==============

    /// <summary>为指定日期生成 daily_summary(从 app_minute_stats 聚合)。</summary>
    public int GenerateDailySummary(DateTime day)
    {
        if (_dbFailed) return 0;
        var dayDate = day.Date;
        var dayStr = dayDate.ToString("yyyy-MM-dd");
        var from = FormatDateTime(dayDate);
        var to = FormatDateTime(dayDate.AddDays(1).AddSeconds(-1));

        var affected = 0;
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            var ok = TryExecuteInTransaction(tx =>
            {
                // 先删除当天已存在的(支持重算)
                using (var delCmd = _connection.CreateCommand())
                {
                    delCmd.Transaction = tx;
                    delCmd.CommandText = "DELETE FROM daily_summary WHERE day = @day;";
                    delCmd.Parameters.AddWithValue("@day", dayStr);
                    delCmd.ExecuteNonQuery();
                }

                using var aggCmd = _connection.CreateCommand();
                aggCmd.Transaction = tx;
                aggCmd.CommandText = """
                    INSERT INTO daily_summary
                        (day, app_name, total_read, total_write, anomaly_count,
                         peak_hour, peak_read_bps, peak_write_bps)
                    SELECT
                        @day,
                        app_name,
                        SUM(read_bytes),
                        SUM(write_bytes),
                        0,
                        -- 峰值小时:取 read+write 最大的那一行所在小时
                        CAST(strftime('%H',
                            (SELECT minute_start FROM app_minute_stats sub
                             WHERE sub.app_name = app_minute_stats.app_name
                               AND sub.minute_start >= @from AND sub.minute_start <= @to
                             ORDER BY (sub.read_bytes + sub.write_bytes) DESC
                             LIMIT 1)
                        ) AS INTEGER),
                        MAX(peak_read_bps),
                        MAX(peak_write_bps)
                    FROM app_minute_stats
                    WHERE minute_start >= @from AND minute_start <= @to
                    GROUP BY app_name;
                    """;
                aggCmd.Parameters.AddWithValue("@day", dayStr);
                aggCmd.Parameters.AddWithValue("@from", from);
                aggCmd.Parameters.AddWithValue("@to", to);
                affected = aggCmd.ExecuteNonQuery();

                // 读取当天实际已写入的 app_name(区分大小写,与 daily_summary 的 BINARY 主键一致)。
                // 应用名大小写来源不一致时日报会并存 "Chrome" 与 "chrome" 两行,后续必须把每条
                // 异常事件归属到唯一目标行,不能把合并总计同时回填多行造成翻倍。
                var existingApps = new List<string>();
                using (var appsCmd = _connection.CreateCommand())
                {
                    appsCmd.Transaction = tx;
                    appsCmd.CommandText = "SELECT app_name FROM daily_summary WHERE day = @day;";
                    appsCmd.Parameters.AddWithValue("@day", dayStr);
                    using var appsReader = appsCmd.ExecuteReader();
                    while (appsReader.Read())
                    {
                        existingApps.Add(appsReader.GetString(0));
                    }
                }
                var exactApps = new HashSet<string>(existingApps, StringComparer.Ordinal);
                // 忽略大小写匹配时按 Ordinal 排序取首行作为唯一归属目标,保证多行变体只计一次。
                var foldedApps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in existingApps.OrderBy(a => a, StringComparer.Ordinal))
                {
                    foldedApps.TryAdd(name, name);
                }

                // 补充异常计数:统计当天启动的异常事件数,按疑似应用归属
                var countsByApp = new Dictionary<string, int>(StringComparer.Ordinal);
                using (var anomalyCmd = _connection.CreateCommand())
                {
                    anomalyCmd.Transaction = tx;
                    anomalyCmd.CommandText = """
                        SELECT suspected_processes, started_at
                        FROM anomaly_events
                        WHERE started_at >= @from AND started_at <= @to;
                        """;
                    anomalyCmd.Parameters.AddWithValue("@from", from);
                    anomalyCmd.Parameters.AddWithValue("@to", to);
                    using var reader = anomalyCmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var json = reader.GetString(0);
                        var suspects = JsonSerializer.Deserialize<List<AnomalySuspect>>(json) ?? new();
                        // 一条异常事件仅归因到排序第一的嫌疑进程(按总读写速度),
                        // 避免同一事件被 5 个嫌疑进程各计 1 次导致日报 anomaly_count 膨胀。
                        var primary = suspects
                            .Where(s => !string.IsNullOrWhiteSpace(s.ProcessName))
                            .OrderByDescending(s => s.ReadBytesPerSec + s.WriteBytesPerSec)
                            .FirstOrDefault();
                        if (primary is null) continue;
                        var processName = primary.ProcessName;
                        // 归属优先级:精确匹配唯一一行;否则忽略大小写匹配并按 Ordinal 取首行;无匹配则跳过。
                        string? targetApp = exactApps.Contains(processName)
                            ? processName
                            : foldedApps.TryGetValue(processName, out var folded) ? folded : null;
                        if (targetApp is null) continue;
                        countsByApp[targetApp] = countsByApp.TryGetValue(targetApp, out var c) ? c + 1 : 1;
                    }
                }

                foreach (var (appName, count) in countsByApp)
                {
                    using var upd = _connection.CreateCommand();
                    upd.Transaction = tx;
                    // 精确按主键单行回填(去 COLLATE NOCASE):每条异常事件在内存已归属唯一目标行,
                    // 保证 SUM(anomaly_count) 严格等于实际命中的异常事件数。
                    upd.CommandText = """
                        UPDATE daily_summary
                        SET anomaly_count = @cnt
                        WHERE day = @day AND app_name = @app;
                        """;
                    upd.Parameters.AddWithValue("@day", dayStr);
                    upd.Parameters.AddWithValue("@app", appName);
                    upd.Parameters.AddWithValue("@cnt", count);
                    upd.ExecuteNonQuery();
                }
            }, ex => _logError(ex, "HistoryStore.GenerateDailySummary"));
            if (!ok) return 0;
        }
        return affected;
    }

}
