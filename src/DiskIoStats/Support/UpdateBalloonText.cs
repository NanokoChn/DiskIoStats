namespace DiskIoStats.Support;

internal static class UpdateBalloonText
{
    public static string Format(string currentVersion, LatestManifest remote)
    {
        var notes = FirstLine(remote.Notes);
        var core = $"当前 v{TrimV(currentVersion)} → 最新 v{TrimV(remote.Version)}";
        return string.IsNullOrWhiteSpace(notes) ? core : $"{core} · {notes}";
    }

    private static string TrimV(string version)
    {
        var v = (version ?? string.Empty).Trim();
        return v.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? v[1..] : v;
    }

    private static string FirstLine(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes))
        {
            return string.Empty;
        }

        var line = notes.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0].Trim();
        return line.Length <= 80 ? line : line[..79] + "…";
    }
}
