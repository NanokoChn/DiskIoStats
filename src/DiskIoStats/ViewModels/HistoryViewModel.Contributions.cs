using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskIoStats.Helpers;
using DiskIoStats.History;
using DiskIoStats.Localization;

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

    public string TrendContributionApplicationHeader => ContributionHeader(L.Get("History.Contribution.Header.App"), TrendContributionSortColumn.Application);
    public string TrendContributionTotalHeader => ContributionHeader(L.Get("History.Contribution.Header.Total"), TrendContributionSortColumn.Total);
    public string TrendContributionReadHeader => ContributionHeader(L.Get("History.Contribution.Header.Read"), TrendContributionSortColumn.Read);
    public string TrendContributionWriteHeader => ContributionHeader(L.Get("History.Contribution.Header.Write"), TrendContributionSortColumn.Write);
    public string TrendContributionShareHeader => ContributionHeader(L.Get("History.Contribution.Header.Share"), TrendContributionSortColumn.Share);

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
            ? L.Format("History.Contribution.Coverage",
                visible.Length,
                source.Count,
                FormatContributionCoverage(visible.Sum(c => c.TotalRead), allRead),
                FormatContributionCoverage(visible.Sum(c => c.TotalWrite), allWrite))
            : string.Empty;
    }

    private static string FormatContributionCoverage(long visibleBytes, long totalBytes)
    {
        var sizes = $"{FormatHelper.FormatBytes(visibleBytes)} / {FormatHelper.FormatBytes(totalBytes)}";
        return totalBytes > 0
            ? L.Format("History.Contribution.CoverageWithPercent", sizes, FormatSharePercent((double)visibleBytes / totalBytes))
            : sizes;
    }
}
