using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskIoStats.Anomaly;
using DiskIoStats.Export;
using DiskIoStats.Helpers;
using DiskIoStats.History;
using DiskIoStats.Localization;
using Microsoft.Win32;

namespace DiskIoStats.ViewModels;

public sealed class ReplayDiskRow
{
    public string DiskId { get; init; } = "";
    public string ReadText { get; init; } = "";
    public string WriteText { get; init; } = "";
    public string AvgReadText { get; init; } = "";
    public string AvgWriteText { get; init; } = "";
    public string PeakReadText { get; init; } = "";
    public string PeakWriteText { get; init; } = "";
}

public sealed class ReplayAppRow
{
    public string AppName { get; init; } = "";
    public string ReadText { get; init; } = "";
    public string WriteText { get; init; } = "";
}

public sealed class ReplayAnchorRow
{
    public DateTime StartedAt { get; init; }
    public DateTime? EndedAt { get; init; }
    public string TimeText { get; init; } = "";
    public string Summary { get; init; } = "";
    public string StatusText { get; init; } = "";
    public bool IsDimmed { get; init; }
}

public sealed class ReplayShareRow
{
    public string Label { get; init; } = "";
    public string ShareText { get; init; } = "";
}

public partial class HistoryViewModel
{
    private int _replayQueryVersion;
    private System.Threading.Timer? _replayDebounceTimer;

    [ObservableProperty]
    private DateTime _replayDate = DateTime.Today;

    [ObservableProperty]
    private int _replayMinuteOfDay = Math.Clamp((int)DateTime.Now.TimeOfDay.TotalMinutes, 0, 1439);

    [ObservableProperty]
    private string _replayTimeText = DateTime.Now.ToString("yyyy-MM-dd HH:mm");

    [ObservableProperty]
    private string _replayStatusText = L.Get("History.Replay.InitialStatus");

    [ObservableProperty]
    private bool _isQueryingReplay;

    [ObservableProperty]
    private bool _hasReplayDiskShares;

    [ObservableProperty]
    private bool _hasReplayLegacyDisks;

    [ObservableProperty]
    private string _replayExportStatusText = "";

    /// <summary>该分钟的物理盘设备行(Windows 设备计数),回放主表。</summary>
    public ObservableCollection<ReplayDiskRow> ReplayDisks { get; } = new();

    /// <summary>该分钟的旧逻辑卷行,仅作独立参考,不并入物理主表。</summary>
    public ObservableCollection<ReplayDiskRow> ReplayLegacyDisks { get; } = new();
    public ObservableCollection<ReplayAppRow> ReplayApps { get; } = new();
    public ObservableCollection<ReplayAnchorRow> ReplayAnchors { get; } = new();
    public ObservableCollection<ReplayShareRow> ReplayShares { get; } = new();

    public DateTime ReplayMinuteStart => ReplayDate.Date.AddMinutes(ReplayMinuteOfDay);

    partial void OnReplayDateChanged(DateTime value) => ScheduleReplayQuery();

    partial void OnReplayMinuteOfDayChanged(int value) => ScheduleReplayQuery();

    private void ScheduleReplayQuery()
    {
        if (_disposed)
        {
            return;
        }

        _replayDebounceTimer?.Dispose();
        _replayDebounceTimer = new System.Threading.Timer(
            _ =>
            {
                try
                {
                    _dispatch(() =>
                    {
                        if (_disposed)
                        {
                            return;
                        }

                        QueryReplay();
                    });
                }
                catch (InvalidOperationException)
                {
                    // dispatcher gone
                }
            },
            null,
            150,
            Timeout.Infinite);
    }

    [RelayCommand]
    public void StepReplay(object? delta)
    {
        var n = delta switch
        {
            int i => i,
            string s when int.TryParse(s, out var parsed) => parsed,
            _ => 0
        };
        if (n == 0)
        {
            return;
        }

        // 边界保护:ReplayMinuteStart ± n 可能越出 DateTime 可表示范围(如 MinValue 负步进、
        // DateTime.MaxValue.Date 23:59 正步进),直接 AddMinutes 会抛 ArgumentOutOfRangeException;
        // 先按合法分钟区间 [DateTime.MinValue, 9999-12-31 23:59] 钳制实际步进量。
        var origin = ReplayMinuteStart;
        var maxTarget = new DateTime(9999, 12, 31, 23, 59, 0);
        var maxForwardMinutes = (long)(maxTarget - origin).TotalMinutes;
        var maxBackwardMinutes = (long)(origin - DateTime.MinValue).TotalMinutes;
        var clamped = Math.Clamp((long)n, -maxBackwardMinutes, maxForwardMinutes);
        var target = origin.AddMinutes(clamped);
        ReplayDate = target.Date;
        ReplayMinuteOfDay = target.Hour * 60 + target.Minute;
    }

    [RelayCommand]
    public void SeekReplay(ReplayAnchorRow? row)
    {
        if (row is null)
        {
            return;
        }

        ReplayDate = row.StartedAt.Date;
        ReplayMinuteOfDay = (int)row.StartedAt.TimeOfDay.TotalMinutes;
    }

    [RelayCommand]
    public void QueryReplay()
    {
        if (_disposed)
        {
            return;
        }

        var minute = ReplayMinuteStart;
        ReplayTimeText = minute.ToString("yyyy-MM-dd HH:mm");
        var myVersion = ++_replayQueryVersion;
        IsQueryingReplay = true;
        ReplayStatusText = L.Get("History.Replay.Querying");

        _ = Task.Run(() =>
        {
            try
            {
                var physical = _store.QueryPhysicalDiskMinutes(new PhysicalDiskHistoryFilter(
                    minute.ToUniversalTime(),
                    minute.AddMinutes(1).ToUniversalTime()));
                var legacyDisks = _store.QueryMergedDiskMinutes(minute);
                var apps = _store.QueryTopAppsAtMinute(minute, 10);
                var dayStart = minute.Date;
                var events = _store.QueryAnomalyEvents(dayStart, dayStart.AddDays(1).AddTicks(-1));
                var shares = _store.QueryAppDiskShares(minute, minute.AddMinutes(1).AddTicks(-1));
                if (myVersion != _replayQueryVersion)
                {
                    return;
                }

                _dispatch(() =>
                {
                    if (myVersion != _replayQueryVersion || _disposed)
                    {
                        return;
                    }

                    ReplayDisks.Clear();
                    foreach (var disk in BuildPhysicalReplayRows(physical))
                    {
                        ReplayDisks.Add(disk);
                    }

                    ReplayLegacyDisks.Clear();
                    foreach (var disk in legacyDisks)
                    {
                        ReplayLegacyDisks.Add(new ReplayDiskRow
                        {
                            DiskId = disk.DiskId,
                            ReadText = FormatHelper.FormatBytes(disk.ReadBytes),
                            WriteText = FormatHelper.FormatBytes(disk.WriteBytes),
                            AvgReadText = FormatHelper.FormatBytesPerSecond(disk.AvgReadBps),
                            AvgWriteText = FormatHelper.FormatBytesPerSecond(disk.AvgWriteBps),
                            PeakReadText = FormatHelper.FormatBytesPerSecond(disk.PeakReadBps),
                            PeakWriteText = FormatHelper.FormatBytesPerSecond(disk.PeakWriteBps)
                        });
                    }
                    HasReplayLegacyDisks = ReplayLegacyDisks.Count > 0;

                    ReplayApps.Clear();
                    foreach (var app in apps)
                    {
                        ReplayApps.Add(new ReplayAppRow
                        {
                            AppName = app.AppName,
                            ReadText = FormatHelper.FormatBytes(app.ReadBytes),
                            WriteText = FormatHelper.FormatBytes(app.WriteBytes)
                        });
                    }

                    ReplayAnchors.Clear();
                    foreach (var ev in events.OrderBy(e => e.StartedAt))
                    {
                        var dimmed = ev.Status is AnomalyStatus.Ignored or AnomalyStatus.Trusted
                            or AnomalyStatus.Acknowledged;
                        ReplayAnchors.Add(new ReplayAnchorRow
                        {
                            StartedAt = ev.StartedAt,
                            EndedAt = ev.EndedAt,
                            TimeText = ev.EndedAt is { } ended
                                ? $"{ev.StartedAt:HH:mm}–{ended:HH:mm}"
                                : L.Format("History.Replay.AnchorOngoing", ev.StartedAt.ToString("HH:mm", CultureInfo.InvariantCulture)),
                            Summary = ev.RuleSummary,
                            StatusText = MapReplayStatusText(ev.Status),
                            IsDimmed = dimmed
                        });
                    }

                    ReplayShares.Clear();
                    foreach (var share in shares.Take(8))
                    {
                        ReplayShares.Add(new ReplayShareRow
                        {
                            Label = string.IsNullOrWhiteSpace(share.DiskId)
                                ? share.AppName
                                : $"{share.AppName} · {share.DiskId}",
                            ShareText = FormatHelper.FormatBytes(share.TotalBytes)
                        });
                    }

                    HasReplayDiskShares = ReplayShares.Count > 0;
                    ApplyReplayStatus(apps.Count);
                    IsQueryingReplay = false;
                });
            }
            catch
            {
                if (myVersion != _replayQueryVersion)
                {
                    return;
                }

                _dispatch(() =>
                {
                    if (myVersion != _replayQueryVersion || _disposed)
                    {
                        return;
                    }

                    ReplayStatusText = L.Get("History.Replay.QueryFailed");
                    IsQueryingReplay = false;
                });
            }
        });
    }

    /// <summary>
    /// 异常状态展示文案映射:复用现有 Anomaly.Status.* 本地化键(与 AnomalyEventItemViewModel 同款口径)。
    /// </summary>
    internal static string MapReplayStatusText(AnomalyStatus status) => status switch
    {
        AnomalyStatus.Active => L.Get("Anomaly.Status.Active"),
        AnomalyStatus.Recovered => L.Get("Anomaly.Status.Recovered"),
        AnomalyStatus.Acknowledged => L.Get("Anomaly.Status.Acknowledged"),
        AnomalyStatus.Ignored => L.Get("Anomaly.Status.Ignored"),
        AnomalyStatus.Trusted => L.Get("Anomaly.Status.Trusted"),
        _ => status.ToString()
    };

    private static List<ReplayDiskRow> BuildPhysicalReplayRows(
        IReadOnlyList<PhysicalDiskMinuteStat> rows)
    {
        var result = new List<ReplayDiskRow>();
        foreach (var group in rows.GroupBy(r => r.DeviceKey))
        {
            var read = group.Sum(r => r.ReadBytes);
            var write = group.Sum(r => r.WriteBytes);
            var label = group
                .OrderByDescending(r => r.MinuteStartUtc)
                .Select(r => r.Label)
                .FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));
            result.Add(new ReplayDiskRow
            {
                DiskId = label ?? group.Key,
                ReadText = FormatHelper.FormatBytes(read),
                WriteText = FormatHelper.FormatBytes(write),
                AvgReadText = FormatHelper.FormatBytesPerSecond(read / 60),
                AvgWriteText = FormatHelper.FormatBytesPerSecond(write / 60),
                PeakReadText = FormatHelper.FormatBytesPerSecond(group.Max(r => r.PeakReadBps)),
                PeakWriteText = FormatHelper.FormatBytesPerSecond(group.Max(r => r.PeakWriteBps))
            });
        }
        return result
            .OrderBy(r => r.DiskId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void ApplyReplayStatus(int appCount)
    {
        if (ReplayDisks.Count == 0 && ReplayLegacyDisks.Count == 0 && appCount == 0)
        {
            ReplayStatusText = L.Get("History.Replay.Empty");
            return;
        }
        var disks = L.Plural(
            "History.Replay.Summary.Disks.Singular",
            "History.Replay.Summary.Disks.Plural",
            ReplayDisks.Count,
            ReplayDisks.Count);
        var legacy = L.Plural(
            "History.Replay.Summary.Legacy.Singular",
            "History.Replay.Summary.Legacy.Plural",
            ReplayLegacyDisks.Count,
            ReplayLegacyDisks.Count);
        var apps = L.Plural(
            "History.Replay.Summary.Apps.Singular",
            "History.Replay.Summary.Apps.Plural",
            appCount,
            appCount);
        ReplayStatusText = string.Join(" · ", disks, legacy, apps);
    }

    internal string BuildHistoryJsonExportFileName() =>
        L.Format(
            "History.Export.HistoryJson.FileName",
            ReplayDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture));

    [RelayCommand]
    public void ExportHistoryJson()
    {
        var from = ReplayDate.Date;
        var to = from.AddDays(1).AddTicks(-1);
        var dlg = new SaveFileDialog
        {
            Filter = L.Get("History.Export.JsonDialogFilter"),
            FileName = BuildHistoryJsonExportFileName()
        };
        if (dlg.ShowDialog() != true)
        {
            return;
        }

        var path = dlg.FileName;
        ReplayExportStatusText = L.Get("History.Export.Json.InProgress");
        _ = Task.Run(() =>
        {
            try
            {
                var daily = _store.QueryDailySummaries(from, to);
                var events = _store.QueryAnomalyEvents(from, to);
                using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
                JsonHistoryExporter.Write(stream, from, to, daily, events);
                SafeDispatch(() => ReplayExportStatusText = L.Format("History.Export.ExportedTo", Path.GetFileName(path)));
            }
            catch (Exception ex)
            {
                ErrorLogger.Log(ex, "HistoryViewModel.ExportHistoryJson");
                SafeDispatch(() => ReplayExportStatusText = L.Get("History.Export.Failed"));
            }
        });
    }
}
