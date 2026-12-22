using System.Text.RegularExpressions;

namespace DiskIoStats.Support;

/// <summary>GitHub Releases 直连更新的地址白名单与硬上限。</summary>
internal static class GitHubReleaseEndpoints
{
    public const string Owner = "NanokoChn";
    public const string Repo = "DiskIoStats";
    public const string ReleasesApiUrl = "https://api.github.com/repos/NanokoChn/DiskIoStats/releases?per_page=15";
    public const string ReleasesPageUrl = "https://github.com/NanokoChn/DiskIoStats/releases";
    public static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(12);
    public static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);
    public const int ApiMaxBytes = 512 * 1024;
    public const int ChecksumMaxBytes = 4096;
    public const long MaxZipBytes = 300L * 1024 * 1024;
    public const long MaxExtractedBytes = 600L * 1024 * 1024;
    public const int MaxZipEntries = 500;
    public const int MaxRedirects = 5;

    private const string ApiHost = "api.github.com";

    private static readonly Regex ReleasePagePath = new(
        @"^/NanokoChn/DiskIoStats/releases(/tag/[^/]+)?/?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> ReleasePageHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "www.github.com"
    };

    private static readonly HashSet<string> AssetDownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com"
    };

    public static bool IsAllowedApiUrl(string? url)
    {
        return TryParseSafeHttps(url, out var uri)
               && string.Equals(uri.Host, ApiHost, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAllowedReleasePageUrl(string? url)
    {
        return TryParseSafeHttps(url, out var uri)
               && ReleasePageHosts.Contains(uri.Host)
               && ReleasePagePath.IsMatch(uri.AbsolutePath);
    }

    public static bool IsAllowedAssetDownloadUrl(string? url)
    {
        return TryParseSafeHttps(url, out var uri)
               && AssetDownloadHosts.Contains(uri.Host);
    }

    private static bool TryParseSafeHttps(string? url, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || !parsed.IsDefaultPort
            || string.IsNullOrEmpty(parsed.Host))
        {
            return false;
        }

        uri = parsed;
        return true;
    }
}