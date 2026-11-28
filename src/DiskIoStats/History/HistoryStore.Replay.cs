using DiskIoStats.Anomaly;
using DiskIoStats.Stats;

namespace DiskIoStats.History;

public sealed partial class HistoryStore
{
    public List<TimeSlotSample> QueryTimeSlotSamples(DateTime from, DateTime to)
    {
        var rows = new List<(string Disk, DateTime Minute, long AvgRead, long AvgWrite, int Samples)>();
        lock (_gate)
        {
            if (IsDbUnavailable()) return new List<TimeSlotSample>();
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    SELECT disk_id, minute_start,
                           SUM(avg_read_bps * sample_count) AS ar,
                           SUM(avg_write_bps * sample_count) AS aw,
                           SUM(sample_count) AS sc
                    FROM disk_minute_stats
                    WHERE minute_start >= @from AND minute_start <= @to
                    GROUP BY disk_id, minute_start;
                    """;
                cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(to));
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var sc = reader.GetInt32(4);
                    if (sc <= 0) continue;
                    rows.Add((
                        reader.GetString(0),
                        ParseDateTime(reader.GetString(1)),
                        reader.GetInt64(2) / sc,
                        reader.GetInt64(3) / sc,
                        sc));
                }
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.QueryTimeSlotSamples");
            }
        }

        var samples = new List<TimeSlotSample>(rows.Count * 2);
        foreach (var row in rows)
        {
            samples.Add(new TimeSlotSample(row.Disk, row.Minute, AnomalyDirection.Read, row.AvgRead));
            samples.Add(new TimeSlotSample(row.Disk, row.Minute, AnomalyDirection.Write, row.AvgWrite));
        }

        return samples;
    }

    public List<DiskMinuteStat> QueryMergedDiskMinutes(DateTime minuteStart)
    {
        var result = new List<DiskMinuteStat>();
        var from = minuteStart;
        var to = minuteStart.AddMinutes(1).AddTicks(-1);
        lock (_gate)
        {
            if (IsDbUnavailable()) return result;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    SELECT disk_id,
                           SUM(read_bytes), SUM(write_bytes),
                           MAX(peak_read_bps), MAX(peak_write_bps),
                           SUM(avg_read_bps * sample_count),
                           SUM(avg_write_bps * sample_count),
                           SUM(sample_count)
                    FROM disk_minute_stats
                    WHERE minute_start >= @from AND minute_start <= @to
                    GROUP BY disk_id
                    ORDER BY (SUM(read_bytes) + SUM(write_bytes)) DESC;
                    """;
                cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(to));
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var sc = Math.Max(1, reader.GetInt32(7));
                    result.Add(new DiskMinuteStat
                    {
                        DiskId = reader.GetString(0),
                        MinuteStart = minuteStart,
                        ReadBytes = reader.GetInt64(1),
                        WriteBytes = reader.GetInt64(2),
                        PeakReadBps = reader.GetInt64(3),
                        PeakWriteBps = reader.GetInt64(4),
                        AvgReadBps = reader.GetInt64(5) / sc,
                        AvgWriteBps = reader.GetInt64(6) / sc,
                        SampleCount = sc
                    });
                }
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.QueryMergedDiskMinutes");
            }
        }

        return result;
    }

    public List<AppMinuteStat> QueryTopAppsAtMinute(DateTime minuteStart, int topN = 10)
    {
        var result = new List<AppMinuteStat>();
        var from = minuteStart;
        var to = minuteStart.AddMinutes(1).AddTicks(-1);
        lock (_gate)
        {
            if (IsDbUnavailable()) return result;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    SELECT app_name, minute_start, read_bytes, write_bytes,
                           peak_read_bps, peak_write_bps, avg_read_bps, avg_write_bps, sample_count
                    FROM app_minute_stats
                    WHERE minute_start >= @from AND minute_start <= @to
                    ORDER BY (read_bytes + write_bytes) DESC
                    LIMIT @n;
                    """;
                cmd.Parameters.AddWithValue("@from", FormatDateTime(from));
                cmd.Parameters.AddWithValue("@to", FormatDateTime(to));
                cmd.Parameters.AddWithValue("@n", topN);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new AppMinuteStat
                    {
                        AppName = reader.GetString(0),
                        MinuteStart = ParseDateTime(reader.GetString(1)),
                        ReadBytes = reader.GetInt64(2),
                        WriteBytes = reader.GetInt64(3),
                        PeakReadBps = reader.GetInt64(4),
                        PeakWriteBps = reader.GetInt64(5),
                        AvgReadBps = reader.GetInt64(6),
                        AvgWriteBps = reader.GetInt64(7),
                        SampleCount = reader.GetInt32(8)
                    });
                }
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.QueryTopAppsAtMinute");
            }
        }

        return result;
    }
}
