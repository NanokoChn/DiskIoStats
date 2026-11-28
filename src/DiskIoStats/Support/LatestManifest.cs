namespace DiskIoStats.Support;

internal sealed class LatestManifest
{
    public int SchemaVersion { get; init; } = 1;
    public string Version { get; init; } = "";
    public int Build { get; init; }
    public string? ReleasedAt { get; init; }
    public string? Notes { get; init; }
    public string DownloadUrl { get; init; } = "";
    public string? Sha256 { get; init; }
    public bool RequiresFullFolder { get; init; } = true;
    public bool Mandatory { get; init; }
}
