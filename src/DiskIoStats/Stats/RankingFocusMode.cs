using DiskIoStats.Localization;

namespace DiskIoStats.Stats;

/// <summary>排行主数字列口径：速率 / 本次累计 / 近 1 小时。禁止第四套「当日累计」。</summary>
public static class RankingFocusMode
{
    public const string Speed = "Speed";
    public const string SinceStart = "SinceStart";
    public const string LastHour = "LastHour";

    public static readonly string[] Options = [Speed, SinceStart, LastHour];

    public static string Normalize(string? value)
    {
        if (string.Equals(value, SinceStart, StringComparison.OrdinalIgnoreCase))
        {
            return SinceStart;
        }

        if (string.Equals(value, LastHour, StringComparison.OrdinalIgnoreCase))
        {
            return LastHour;
        }

        return Speed;
    }

    public static string DisplayName(string mode) => Normalize(mode) switch
    {
        SinceStart => L.Get("Ranking.DisplayName.SinceStart"),
        LastHour => L.Get("Ranking.DisplayName.LastHour"),
        _ => L.Get("Ranking.DisplayName.Speed")
    };

    public static string TotalHeader(string mode) => Normalize(mode) switch
    {
        SinceStart => L.Get("Ranking.Header.Total.SinceStart"),
        LastHour => L.Get("Ranking.Header.Total.LastHour"),
        _ => L.Get("Ranking.Header.Total.Speed")
    };

    public static string WriteHeader(string mode) => Normalize(mode) switch
    {
        SinceStart => L.Get("Ranking.Header.Write.SinceStart"),
        LastHour => L.Get("Ranking.Header.Write.LastHour"),
        _ => L.Get("Ranking.Header.Write.Speed")
    };

    public static string ReadHeader(string mode) => Normalize(mode) switch
    {
        SinceStart => L.Get("Ranking.Header.Read.SinceStart"),
        LastHour => L.Get("Ranking.Header.Read.LastHour"),
        _ => L.Get("Ranking.Header.Read.Speed")
    };
}
