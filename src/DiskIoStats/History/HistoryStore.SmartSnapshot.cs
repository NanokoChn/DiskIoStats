using Microsoft.Data.Sqlite;

namespace DiskIoStats.History;

public sealed partial class HistoryStore
{
    // ============== smart_snapshots ==============

    /// <summary>
    /// 批量写入 SMART 快照(单事务)。同一 (physical_serial, captured_at) 幂等覆盖(非累加)。
    /// 与 disk_minute_stats 的累加不同:SMART 是累计值快照,每次覆盖即可。
    /// 返回事务成功/失败:Phase 3 起调用方只在成功后推进 SMART 游标并检测,
    /// 失败时保留游标等待下一轮重试,避免"游标已前进但快照/告警丢失"。
    /// </summary>
    public bool TryUpsertSmartSnapshots(IReadOnlyList<SmartSnapshotRecord> snapshots)
    {
        if (_dbFailed || snapshots is null) return false;
        if (snapshots.Count == 0) return true;
        lock (_gate)
        {
            SqliteTransaction? tx = null;
            try
            {
                tx = _connection.BeginTransaction();
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO smart_snapshots
                        (physical_serial, captured_at, power_on_hours, wear_percent,
                         total_bytes_written, total_bytes_read, transport, model,
                         logical_drives, error)
                    VALUES
                        (@serial, @captured, @poh, @wp, @tbw, @tbr, @transport, @model, @drives, @error)
                    ON CONFLICT(physical_serial, captured_at) DO UPDATE SET
                        power_on_hours      = excluded.power_on_hours,
                        wear_percent        = excluded.wear_percent,
                        total_bytes_written = excluded.total_bytes_written,
                        total_bytes_read    = excluded.total_bytes_read,
                        transport           = excluded.transport,
                        model               = excluded.model,
                        logical_drives      = excluded.logical_drives,
                        error               = excluded.error;
                    """;
                var pSerial = cmd.Parameters.AddWithValue("@serial", string.Empty);
                var pCaptured = cmd.Parameters.AddWithValue("@captured", string.Empty);
                var pPoh = cmd.Parameters.AddWithValue("@poh", (object?)null);
                var pWp = cmd.Parameters.AddWithValue("@wp", (object?)null);
                var pTbw = cmd.Parameters.AddWithValue("@tbw", (object?)null);
                var pTbr = cmd.Parameters.AddWithValue("@tbr", (object?)null);
                var pTransport = cmd.Parameters.AddWithValue("@transport", string.Empty);
                var pModel = cmd.Parameters.AddWithValue("@model", string.Empty);
                var pDrives = cmd.Parameters.AddWithValue("@drives", "[]");
                var pError = cmd.Parameters.AddWithValue("@error", (object?)null);

                foreach (var s in snapshots)
                {
                    pSerial.Value = s.PhysicalSerial;
                    pCaptured.Value = FormatDateTime(s.CapturedAt);
                    pPoh.Value = s.PowerOnHours is null ? DBNull.Value : s.PowerOnHours;
                    pWp.Value = s.WearPercent is null ? DBNull.Value : s.WearPercent;
                    pTbw.Value = s.TotalBytesWritten is null ? DBNull.Value : s.TotalBytesWritten;
                    pTbr.Value = s.TotalBytesRead is null ? DBNull.Value : s.TotalBytesRead;
                    pTransport.Value = s.Transport;
                    pModel.Value = s.Model;
                    pDrives.Value = string.IsNullOrEmpty(s.LogicalDrives) ? "[]" : s.LogicalDrives;
                    pError.Value = string.IsNullOrEmpty(s.Error) ? DBNull.Value : s.Error;
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
                return true;
            }
            catch (Exception ex)
            {
                try { tx?.Rollback(); } catch { /* 回滚失败已无法恢复,忽略 */ }
                _logError(ex, "HistoryStore.UpsertSmartSnapshots");
                return false;
            }
        }
    }

    /// <summary>
    /// 旧签名兼容入口:吞掉返回值,行为与 <see cref="TryUpsertSmartSnapshots"/> 完全一致。
    /// Task 3 接入后调用点应切换到 Try 版本以判断提交结果。
    /// </summary>
    public void UpsertSmartSnapshots(IReadOnlyList<SmartSnapshotRecord> snapshots)
    {
        TryUpsertSmartSnapshots(snapshots);
    }

    /// <summary>
    /// 查询指定物理盘在时间范围内的 SMART 快照(按 captured_at 升序)。
    /// 返回原始累计值,差分在调用方算。
    /// </summary>
    public List<SmartSnapshotRecord> QuerySmartSnapshots(string physicalSerial, DateTime from, DateTime to, bool throwOnError = false)
    {
        var result = new List<SmartSnapshotRecord>();
        if (string.IsNullOrWhiteSpace(physicalSerial)) return result;
        lock (_gate)
        {
            if (IsDbUnavailable()) return result;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    SELECT physical_serial, captured_at, power_on_hours, wear_percent,
                           total_bytes_written, total_bytes_read, transport, model,
                           logical_drives, error
                    FROM smart_snapshots
                    WHERE physical_serial = @serial AND captured_at >= @from AND captured_at <= @to
                    ORDER BY captured_at ASC;
                    """;
                cmd.Parameters.AddWithValue("@serial", physicalSerial);
                cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(to));
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new SmartSnapshotRecord
                    {
                        PhysicalSerial = reader.GetString(0),
                        CapturedAt = ParseDateTime(reader.GetString(1)),
                        PowerOnHours = reader.IsDBNull(2) ? null : reader.GetInt32(2),
                        WearPercent = reader.IsDBNull(3) ? null : reader.GetInt32(3),
                        TotalBytesWritten = reader.IsDBNull(4) ? null : reader.GetInt64(4),
                        TotalBytesRead = reader.IsDBNull(5) ? null : reader.GetInt64(5),
                        Transport = reader.GetString(6),
                        Model = reader.GetString(7),
                        LogicalDrives = reader.GetString(8),
                        Error = reader.IsDBNull(9) ? null : reader.GetString(9)
                    });
                }
            }
            catch (Exception ex) when (!throwOnError)
            {
                _logError(ex, "HistoryStore.QuerySmartSnapshots");
            }
        }
        return result;
    }

    /// <summary>
    /// 查询所有物理盘的序列号列表(去重),供 UI 盘选择下拉。
    /// </summary>
    public List<string> ListSmartSerials()
    {
        var result = new List<string>();
        lock (_gate)
        {
            if (IsDbUnavailable()) return result;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "SELECT DISTINCT physical_serial FROM smart_snapshots ORDER BY physical_serial;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(reader.GetString(0));
                }
            }
            catch
            {
                // 返回空集
            }
        }
        return result;
    }

    /// <summary>
    /// 清理超过保留天数的 SMART 数据:smart_snapshots(按 captured_at)、
    /// io_reconciliation(派生对账结果,按 window_to)与
    /// smart_alerts(仅已结束的告警,按 recovered_at/suppressed_at;Active 告警永不清理,
    /// 供 hydration 去重,数量极小)在同一事务内按同一 cutoff 删除。
    /// 独立保留策略(默认 365 天),不复用 PurgeOldData 的 90 天 cutoff(365 天趋势需要更长历史)。
    /// 返回值为本次两个表合计删除行数。
    /// </summary>
    public int PurgeSmartData(int retentionDays = 365)
    {
        if (_dbFailed || retentionDays <= 0) return 0;
        var cutoff = FormatDateTime(DateTime.Now.AddDays(-retentionDays));
        var total = 0;
        lock (_gate)
        {
            SqliteTransaction? tx = null;
            try
            {
                tx = _connection.BeginTransaction();
                using (var cmd = _connection.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "DELETE FROM smart_snapshots WHERE captured_at < @cutoff;";
                    cmd.Parameters.AddWithValue("@cutoff", cutoff);
                    total += cmd.ExecuteNonQuery();
                }
                using (var cmd = _connection.CreateCommand())
                {
                    // 对账结果与 SMART 快照同生命周期:窗口右端已过期即整行丢弃(派生数据可重算)。
                    cmd.Transaction = tx;
                    cmd.CommandText = "DELETE FROM io_reconciliation WHERE window_to < @cutoff;";
                    cmd.Parameters.AddWithValue("@cutoff", cutoff);
                    total += cmd.ExecuteNonQuery();
                }
                using (var cmd = _connection.CreateCommand())
                {
                    // 已结束的暂停缺口与 SMART/对账数据共同保留 365 天;开放缺口不能按年龄删除。
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        DELETE FROM monitoring_gaps
                        WHERE ended_at IS NOT NULL AND ended_at < @cutoff;
                        """;
                    cmd.Parameters.AddWithValue("@cutoff", cutoff);
                    total += cmd.ExecuteNonQuery();
                }
                using (var cmd = _connection.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        DELETE FROM smart_alerts
                        WHERE status != 0
                          AND COALESCE(recovered_at, suppressed_at) IS NOT NULL
                          AND COALESCE(recovered_at, suppressed_at) < @cutoff;
                        """;
                    cmd.Parameters.AddWithValue("@cutoff", cutoff);
                    total += cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
            catch
            {
                try { tx?.Rollback(); } catch { /* 回滚失败已无法恢复,忽略 */ }
                return 0;
            }
        }
        return total;
    }

    // ============== 物理盘 ↔ 逻辑盘映射辅助(Phase 2 SMART 佐证) ==============

    /// <summary>
    /// 规范化逻辑盘 ID:去空白、去尾部反斜杠/斜杠(C:\ → C:)、转大写。
    /// 空或纯空白输入返回空串。用于 SMART logical_drives 与 disk_minute_stats.disk_id
    /// 的统一比对键(盘符大小写不敏感)。
    /// </summary>
    public static string NormalizeDiskId(string? diskId)
    {
        if (string.IsNullOrWhiteSpace(diskId)) return string.Empty;
        return diskId.Trim().TrimEnd('\\', '/').ToUpperInvariant();
    }

    /// <summary>
    /// 解析 smart_snapshots.logical_drives(JSON 数组)为规范化盘 ID 列表
    /// (去 \ 尾缀、转大写、去重、丢弃空项)。
    /// 非法 JSON / 空数组返回空列表 = 无映射;调用方据此显示"OS 对照不可用",
    /// 不得把单个默认盘符硬塞进去。
    /// </summary>
    public static IReadOnlyList<string> ParseLogicalDrives(string? logicalDrivesJson)
    {
        if (string.IsNullOrWhiteSpace(logicalDrivesJson)) return Array.Empty<string>();
        List<string>? raw;
        try
        {
            raw = System.Text.Json.JsonSerializer.Deserialize<List<string>>(logicalDrivesJson, JsonOptions);
        }
        catch
        {
            // 非法 JSON 视为无映射
            return Array.Empty<string>();
        }
        if (raw is null || raw.Count == 0) return Array.Empty<string>();

        var result = new List<string>(raw.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in raw)
        {
            var n = NormalizeDiskId(d);
            if (string.IsNullOrEmpty(n) || !seen.Add(n)) continue;
            result.Add(n);
        }
        return result;
    }

    /// <summary>
    /// 获取指定物理盘最新一条 SMART 快照(captured_at DESC,最多 1 条)。
    /// 数据库不可用或该序列号无记录时返回 null。
    /// 调用方用 <see cref="ParseLogicalDrives"/> 从返回记录的 LogicalDrives 得到规范化盘 ID 列表,
    /// 再参与 OS 侧 disk_id IN 查询。
    /// </summary>
    public SmartSnapshotRecord? GetLatestSmartSnapshot(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return null;
        lock (_gate)
        {
            if (IsDbUnavailable()) return null;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    SELECT physical_serial, captured_at, power_on_hours, wear_percent,
                           total_bytes_written, total_bytes_read, transport, model,
                           logical_drives, error
                    FROM smart_snapshots
                    WHERE physical_serial = @serial
                    ORDER BY captured_at DESC
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("@serial", serial);
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) return null;
                return new SmartSnapshotRecord
                {
                    PhysicalSerial = reader.GetString(0),
                    CapturedAt = ParseDateTime(reader.GetString(1)),
                    PowerOnHours = reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    WearPercent = reader.IsDBNull(3) ? null : reader.GetInt32(3),
                    TotalBytesWritten = reader.IsDBNull(4) ? null : reader.GetInt64(4),
                    TotalBytesRead = reader.IsDBNull(5) ? null : reader.GetInt64(5),
                    Transport = reader.GetString(6),
                    Model = reader.GetString(7),
                    LogicalDrives = reader.GetString(8),
                    Error = reader.IsDBNull(9) ? null : reader.GetString(9)
                };
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.GetLatestSmartSnapshot");
                return null;
            }
        }
    }
}
