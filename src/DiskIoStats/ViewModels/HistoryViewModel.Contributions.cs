using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskIoStats.Helpers;
using DiskIoStats.History;

namespace DiskIoStats.ViewModels;

public enum TrendContributionSortColumn
{
    Application,
    Total,
    Read,
    Write,
    Share
}

public partial class HistoryViewModel
{
    private const int TrendContributionLimit = 10;
    private TrendContributionSortColumn _contributionSortColumn = TrendContributionSortColumn.Total;
    private ListSortDirection _contributionSortDirection = ListSortDirection.Descending;

    [ObservableProperty]
    private string _trendContributionCoverageText = string.Empty;

    public string TrendContributionApplicationHeader => ContributionHeader("应用", TrendContributionSortColumn.Application);
    public string TrendContributionTotalHeader => ContributionHeader("总读写", TrendContributionSortColumn.Total);
    public string TrendContributionReadHeader => ContributionHeader("总读", TrendContributionSortColumn.Read);
    public string TrendContributionWriteHeader => ContributionHeader("总写", TrendContributionSortColumn.Write);
    public string TrendContributionShareHeader => ContributionHeader("占比", TrendContributionSortColumn.Share);

    [RelayCommand]
    public void SortTrendContributions(TrendContributionSortColumn column)
    {
        bool descending = column == _contributionSortColumn
            ? _contributionSortDirection == ListSortDirection.Ascending
            : column != TrendContributionSortColumn.Application;
        _contributionSortColumn = column;
        _contributionSortDirection = descending ? ListSortDirection.Descending : ListSortDirection.Ascending;

        OnPropertyChanged(nameof(TrendContributionApplicationHeader));
        OnPropertyChanged(nameof(TrendContributionTotalHeader));
        OnPropertyChanged(nameof(TrendContributionReadHeader));
        OnPropertyChanged(nameof(TrendContributionWriteHeader));
        OnPropertyChanged(nameof(TrendContributionShareHeader));
        RebuildTrendContributions();
    }

    private string ContributionHeader(string label, TrendContributionSortColumn column)
    {
        if (column != _contributionSortColumn) return label;

        return label + (_contributionSortDirection == ListSortDirection.Descending ? " ↓" : " ↑");
    }

    private void RebuildTrendContributions()
    {
        var source = IsDiskAttributionCaliber ? _etwContributions : _processContributions;
        bool descending = _contributionSortDirection == ListSortDirection.Descending;
        IOrderedEnumerable<AppContribution> ordered;
        if (_contributionSortColumn == TrendContributionSortColumn.Application)
        {
            ordered = descending
                ? source.OrderByDescending(c => c.AppName, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(c => c.AppName, StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            // 占比使用全量读写作为固定分母，与总读写字节排序等价。
            Func<AppContribution, long> key = _contributionSortColumn switch
            {
                TrendContributionSortColumn.Read => c => c.TotalRead,
                TrendContributionSortColumn.Write => c => c.TotalWrite,
                _ => c => c.TotalRead + c.TotalWrite
            };
            ordered = (descending ? source.OrderByDescending(key) : source.OrderBy(key))
                .ThenBy(c => c.AppName, StringComparer.OrdinalIgnoreCase);
        }

        var visible = ordered.ThenBy(c => c.AppName, StringComparer.Ordinal).Take(TrendContributionLimit).ToArray();
        long allRead = source.Sum(c => c.TotalRead);
        long allWrite = source.Sum(c => c.TotalWrite);

        TrendContributions.Clear();
        foreach (var contribution in visible)
        {
            TrendContributions.Add(new AppContributionRow(contribution, allRead + allWrite));
        }

        HasContributions = visible.Length > 0;
        TrendContributionCoverageText = HasContributions
            ? $"显示 {visible.Length} / {source.Count} 个应用 · 榜单 / 全部应用 · "
                + $"读 {FormatContributionCoverage(visible.Sum(c => c.TotalRead), allRead)} · "
                + $"写 {FormatContributionCoverage(visible.Sum(c => c.TotalWrite), allWrite)}"
            : string.Empty;
    }

    private static string FormatContributionCoverage(long visibleBytes, long totalBytes)
    {
        var sizes = $"{FormatHelper.FormatBytes(visibleBytes)} / {FormatHelper.FormatBytes(totalBytes)}";
        return totalBytes > 0 ? $"{sizes}（{FormatSharePercent((double)visibleBytes / totalBytes)}）" : sizes;
    }
}
