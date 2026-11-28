using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskIoStats.Anomaly;
using DiskIoStats.Export;
using DiskIoStats.Helpers;
using DiskIoStats.History;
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
    private string _replayStatusText = "选择日期并拖动时间轴查看该分钟快照";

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

        var next = ReplayMinuteOfDay + n;
        if (next < 0)
        {
            ReplayDate = ReplayDate.Date.AddDays(-1);
            ReplayMinuteOfDay = 1439;
            return;
        }

        if (next > 1439)
        {
            ReplayDate = ReplayDate.Date.AddDays(1);
            ReplayMinuteOfDay = 0;
            return;
        }

        ReplayMinuteOfDay = next;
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
        ReplayStatusText = "正在查询该分钟快照…";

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
                                : $"{ev.StartedAt:HH:mm} 起",
                            Summary = ev.RuleSummary,
                            StatusText = ev.Status.ToString(),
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

                    ReplayStatusText = "查询失败，请稍后重试";
                    IsQueryingReplay = false;
                });
            }
        });
    }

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
        ReplayStatusText = ReplayDisks.Count == 0 && ReplayLegacyDisks.Count == 0 && appCount == 0
            ? "该分钟没有明细（空库或尚未落盘）"
            : $"物理盘 {ReplayDisks.Count} 块 · 旧卷参考 {ReplayLegacyDisks.Count} 条 · 应用 {appCount} 个";
    }

    [RelayCommand]
    public void ExportHistoryJson()
    {
        var from = ReplayDate.Date;
        var to = from.AddDays(1).AddTicks(-1);
        var dlg = new SaveFileDialog
        {
            Filter = "JSON 文件 (*.json)|*.json",
            FileName = $"历史_{from:yyyyMMdd}.json"
        };
        if (dlg.ShowDialog() != true)
        {
            return;
        }

        var path = dlg.FileName;
        ReplayExportStatusText = "正在导出 JSON…";
        _ = Task.Run(() =>
        {
            try
            {
                var daily = _store.QueryDailySummaries(from, to);
                var events = _store.QueryAnomalyEvents(from, to);
                using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
                JsonHistoryExporter.Write(stream, from, to, daily, events);
                _dispatch(() => ReplayExportStatusText = $"已导出到 {Path.GetFileName(path)}");
            }
            catch (Exception ex)
            {
                ErrorLogger.Log(ex, "HistoryViewModel.ExportHistoryJson");
                _dispatch(() => ReplayExportStatusText = "导出失败，请查看错误日志");
            }
        });
    }
}
