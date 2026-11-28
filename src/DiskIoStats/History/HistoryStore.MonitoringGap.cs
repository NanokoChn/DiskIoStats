namespace DiskIoStats.History;

public sealed partial class HistoryStore
{
    /// <summary>开始记录一次手动暂停造成的 OS 覆盖缺口。</summary>
    public long BeginMonitoringGap(DateTime startedAt)
    {
        if (_dbFailed) return -1;

        lock (_gate)
        {
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO monitoring_gaps (started_at, ended_at)
                    VALUES (@startedAt, NULL);
                    SELECT last_insert_rowid();
                    """;
                cmd.Parameters.AddWithValue("@startedAt", FormatDateTime(startedAt));
                return (long)cmd.ExecuteScalar()!;
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.BeginMonitoringGap");
                return -1;
            }
        }
    }

    /// <summary>关闭指定暂停缺口；已关闭或不存在的缺口不会被改写。</summary>
    public bool CloseMonitoringGap(long id, DateTime endedAt)
    {
        if (_dbFailed || id <= 0) return false;

        lock (_gate)
        {
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    UPDATE monitoring_gaps
                    SET ended_at = @endedAt
                    WHERE id = @id AND ended_at IS NULL;
                    """;
                cmd.Parameters.AddWithValue("@endedAt", FormatDateTime(endedAt));
                cmd.Parameters.AddWithValue("@id", id);
                return cmd.ExecuteNonQuery() > 0;
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.CloseMonitoringGap");
                return false;
            }
        }
    }

    /// <summary>启动时关闭上次异常退出遗留的所有开放缺口。</summary>
    public int CloseOpenMonitoringGaps(DateTime endedAt)
    {
        if (_dbFailed) return 0;

        lock (_gate)
        {
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    UPDATE monitoring_gaps
                    SET ended_at = @endedAt
                    WHERE ended_at IS NULL;
                    """;
                cmd.Parameters.AddWithValue("@endedAt", FormatDateTime(endedAt));
                return cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.CloseOpenMonitoringGaps");
                return 0;
            }
        }
    }

    /// <summary>
    /// 判断半开窗口 [from,to) 是否与任一监控缺口相交。
    /// 严格使用 started_at &lt; to 且 ended_at &gt; from，边界相接不算重叠。
    /// </summary>
    internal bool HasMonitoringGap(DateTime from, DateTime to)
    {
        if (_dbFailed || to <= from) return false;

        lock (_gate)
        {
            try
            {
                using var cmd = _connection.CreateCommand();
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
                return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0;
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.HasMonitoringGap");
                return false;
            }
        }
    }
}
