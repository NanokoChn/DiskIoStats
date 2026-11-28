using Microsoft.Data.Sqlite;

namespace DiskIoStats.History;

public sealed partial class HistoryStore
{
    // ============== smart_alerts(SMART 磨损告警,Phase 3) ==============

    /// <summary>
    /// 批量写入/更新 SMART 磨损告警(单事务)。同 id 走 ON CONFLICT DO UPDATE 覆盖最新状态,
    /// 不重复插行。notified_at 使用 COALESCE(excluded.notified_at, smart_alerts.notified_at):
    /// 恢复/忽略/升级等更新不得抹掉历史通知时间(通知时间由 TryMarkSmartAlertsNotified 单独写入)。
    /// 返回事务成功/失败:失败时调用方不推进检测器状态,下一轮重试,避免静默丢告警。
    /// </summary>
    public bool TryUpsertSmartAlerts(IReadOnlyList<SmartAlertRecord> alerts)
    {
        if (_dbFailed || alerts is null) return false;
        if (FailSmartAlertWrites) return false; // 测试故障注入:仅告警写入失败(快照路径不受影响)
        if (alerts.Count == 0) return true;
        lock (_gate)
        {
            SqliteTransaction? tx = null;
            try
            {
                tx = _connection.BeginTransaction();
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO smart_alerts
                        (id, physical_serial, model, wear_percent, severity, status,
                         detected_at, recovered_at, suppressed_at, notified_at)
                    VALUES
                        (@id, @serial, @model, @wear, @sev, @status,
                         @detected, @recovered, @suppressed, @notified)
                    ON CONFLICT(id) DO UPDATE SET
                        model          = excluded.model,
                        wear_percent   = excluded.wear_percent,
                        severity       = excluded.severity,
                        status         = excluded.status,
                        recovered_at   = excluded.recovered_at,
                        suppressed_at  = excluded.suppressed_at,
                        notified_at    = COALESCE(excluded.notified_at, smart_alerts.notified_at);
                    """;
                var pId = cmd.Parameters.AddWithValue("@id", string.Empty);
                var pSerial = cmd.Parameters.AddWithValue("@serial", string.Empty);
                var pModel = cmd.Parameters.AddWithValue("@model", string.Empty);
                var pWear = cmd.Parameters.AddWithValue("@wear", 0);
                var pSev = cmd.Parameters.AddWithValue("@sev", 0);
                var pStatus = cmd.Parameters.AddWithValue("@status", 0);
                var pDetected = cmd.Parameters.AddWithValue("@detected", string.Empty);
                var pRecovered = cmd.Parameters.AddWithValue("@recovered", (object?)null);
                var pSuppressed = cmd.Parameters.AddWithValue("@suppressed", (object?)null);
                var pNotified = cmd.Parameters.AddWithValue("@notified", (object?)null);

                foreach (var a in alerts)
                {
                    pId.Value = a.Id;
                    pSerial.Value = a.PhysicalSerial;
                    pModel.Value = string.IsNullOrEmpty(a.Model) ? DBNull.Value : a.Model;
                    pWear.Value = a.WearPercent;
                    pSev.Value = a.Severity;
                    pStatus.Value = (int)a.Status;
                    pDetected.Value = FormatDateTime(a.DetectedAt);
                    pRecovered.Value = a.RecoveredAt.HasValue ? FormatDateTime(a.RecoveredAt.Value) : DBNull.Value;
                    pSuppressed.Value = a.SuppressedAt.HasValue ? FormatDateTime(a.SuppressedAt.Value) : DBNull.Value;
                    pNotified.Value = a.NotifiedAt.HasValue ? FormatDateTime(a.NotifiedAt.Value) : DBNull.Value;
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
                return true;
            }
            catch (Exception ex)
            {
                try { tx?.Rollback(); } catch { /* 回滚失败已无法恢复,忽略 */ }
                _logError(ex, "HistoryStore.TryUpsertSmartAlerts");
                return false;
            }
        }
    }

    /// <summary>
    /// 单独更新告警通知时间(事件处理器成功返回后调用)。
    /// 只按 id 更新 notified_at;更新失败只记日志返回 false,调用方不重新派发,
    /// 避免托盘异常造成重复通知。
    /// </summary>
    public bool TryMarkSmartAlertsNotified(IReadOnlyList<string> ids, DateTime notifiedAt)
    {
        if (_dbFailed || ids is null) return false;
        if (FailSmartAlertWrites) return false; // 测试故障注入
        if (ids.Count == 0) return true;
        lock (_gate)
        {
            SqliteTransaction? tx = null;
            try
            {
                tx = _connection.BeginTransaction();
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE smart_alerts SET notified_at = @notifiedAt WHERE id = @id;";
                cmd.Parameters.AddWithValue("@notifiedAt", FormatDateTime(notifiedAt));
                var pId = cmd.Parameters.AddWithValue("@id", string.Empty);
                foreach (var id in ids)
                {
                    pId.Value = id;
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
                return true;
            }
            catch (Exception ex)
            {
                try { tx?.Rollback(); } catch { /* 回滚失败已无法恢复,忽略 */ }
                _logError(ex, "HistoryStore.TryMarkSmartAlertsNotified");
                return false;
            }
        }
    }

    /// <summary>
    /// 查询 SMART 磨损告警。按告警生命周期与查询区间重叠过滤:
    /// <c>detected_at &lt;= @to AND (COALESCE(recovered_at, suppressed_at) IS NULL
    /// OR COALESCE(recovered_at, suppressed_at) &gt;= @from)</c>,
    /// 这样"区间内恢复/忽略但区间外创建"的告警不会消失。
    /// 可选用序列号精确过滤,按 detected_at 倒序返回。
    /// </summary>
    public IReadOnlyList<SmartAlertRecord> QuerySmartAlerts(DateTime from, DateTime to, string? serial, bool throwOnError = false)
    {
        var result = new List<SmartAlertRecord>();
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
                var where = "detected_at <= @to AND (COALESCE(recovered_at, suppressed_at) IS NULL OR COALESCE(recovered_at, suppressed_at) >= @from)";
                if (!string.IsNullOrWhiteSpace(serial))
                {
                    where += " AND physical_serial = @serial";
                    cmd.Parameters.AddWithValue("@serial", serial);
                }
                cmd.CommandText = $"""
                    SELECT id, physical_serial, model, wear_percent, severity, status,
                           detected_at, recovered_at, suppressed_at, notified_at
                    FROM smart_alerts
                    WHERE {where}
                    ORDER BY detected_at DESC;
                    """;
                cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(to));
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(ReadSmartAlert(reader));
                }
            }
            catch (Exception ex) when (!throwOnError)
            {
                _logError(ex, "HistoryStore.QuerySmartAlerts");
            }
        }
        return result;
    }

    /// <summary>
    /// 查询全部 Active 状态告警(供程序启动/SMART 重新启用时检测器 hydration)。
    /// 返回值区分"查询成功"与"查询失败":数据库不可用时 out 置空列表并返回 false,
    /// 调用方不得把失败误判为空表(否则会重复创建/通知同一 Active 告警)。
    /// </summary>
    public bool TryQueryActiveSmartAlerts(out IReadOnlyList<SmartAlertRecord> activeAlerts)
    {
        activeAlerts = Array.Empty<SmartAlertRecord>();
        lock (_gate)
        {
            if (IsDbUnavailable()) return false;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    SELECT id, physical_serial, model, wear_percent, severity, status,
                           detected_at, recovered_at, suppressed_at, notified_at
                    FROM smart_alerts
                    WHERE status = 0
                    ORDER BY detected_at DESC;
                    """;
                using var reader = cmd.ExecuteReader();
                var list = new List<SmartAlertRecord>();
                while (reader.Read())
                {
                    list.Add(ReadSmartAlert(reader));
                }
                activeAlerts = list;
                return true;
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.TryQueryActiveSmartAlerts");
                return false;
            }
        }
    }

    private static SmartAlertRecord ReadSmartAlert(SqliteDataReader reader)
    {
        return new SmartAlertRecord
        {
            Id = reader.GetString(0),
            PhysicalSerial = reader.GetString(1),
            Model = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
            WearPercent = reader.GetInt32(3),
            Severity = reader.GetInt32(4),
            Status = (SmartAlertStatus)reader.GetInt32(5),
            DetectedAt = ParseDateTime(reader.GetString(6)),
            RecoveredAt = reader.IsDBNull(7) ? null : ParseDateTime(reader.GetString(7)),
            SuppressedAt = reader.IsDBNull(8) ? null : ParseDateTime(reader.GetString(8)),
            NotifiedAt = reader.IsDBNull(9) ? null : ParseDateTime(reader.GetString(9))
        };
    }
}
