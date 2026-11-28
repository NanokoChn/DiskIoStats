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
        SinceStart => "本次",
        LastHour => "近 1h",
        _ => "速率"
    };

    public static string TotalHeader(string mode) => Normalize(mode) switch
    {
        SinceStart => "本次合计",
        LastHour => "近1h合计",
        _ => "总速度"
    };

    public static string WriteHeader(string mode) => Normalize(mode) switch
    {
        SinceStart => "本次写",
        LastHour => "近1h写入",
        _ => "写入"
    };

    public static string ReadHeader(string mode) => Normalize(mode) switch
    {
        SinceStart => "本次读",
        LastHour => "近1h读取",
        _ => "读取"
    };
}
