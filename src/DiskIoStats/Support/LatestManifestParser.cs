using System.Text.Json;
using System.Text.RegularExpressions;
using DiskIoStats.Localization;

namespace DiskIoStats.Support;

/// <summary>解析并校验 latest.json。生产路径强制 GitHub Release 页;测试可关闭主机白名单。</summary>
internal static class LatestManifestParser
{
    private static readonly Regex ReleasePath = new(
        @"^/[^/]+/[^/]+/releases/(tag/[^/]+|latest)/?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static bool TryParse(string json, bool enforceGitHubHost, out LatestManifest? manifest, out string error)
    {
        manifest = null;
        error = L.Get("Support.Manifest.Invalid");
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        LatestManifestDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<LatestManifestDto>(json, JsonOptions);
        }
        catch
        {
            error = L.Get("Support.Manifest.NotJson");
            return false;
        }

        if (dto is null)
        {
            return false;
        }

        var schema = dto.SchemaVersion ?? 1;
        if (schema > 1 && (dto.Build is null || string.IsNullOrWhiteSpace(dto.DownloadUrl)))
        {
            error = L.Get("Support.Manifest.UnknownSchema");
            return false;
        }

        if (dto.Build is null or <= 0)
        {
            error = L.Get("Support.Manifest.InvalidBuild");
            return false;
        }

        if (string.IsNullOrWhiteSpace(dto.Version))
        {
            error = L.Get("Support.Manifest.MissingVersion");
            return false;
        }

        if (string.IsNullOrWhiteSpace(dto.DownloadUrl)
            || !TryValidateDownloadUrl(dto.DownloadUrl, enforceGitHubHost, out var normalizedUrl))
        {
            error = L.Get("Support.Manifest.InvalidDownloadUrl");
            return false;
        }

        if (dto.RequiresFullFolder == false)
        {
            error = L.Get("Support.Manifest.FullFolderOnly");
            return false;
        }

        manifest = new LatestManifest
        {
            SchemaVersion = schema,
            Version = dto.Version.Trim(),
            Build = dto.Build.Value,
            ReleasedAt = dto.ReleasedAt,
            Notes = dto.Notes,
            DownloadUrl = normalizedUrl,
            Sha256 = dto.Sha256,
            RequiresFullFolder = dto.RequiresFullFolder ?? true,
            Mandatory = dto.Mandatory ?? false
        };
        error = "";
        return true;
    }

    public static bool TryValidateDownloadUrl(string url, bool enforceGitHubHost, out string normalized)
    {
        normalized = "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        if (!uri.IsDefaultPort)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        if (enforceGitHubHost)
        {
            if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Host, "www.github.com", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (!ReleasePath.IsMatch(uri.AbsolutePath))
        {
            return false;
        }

        normalized = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return true;
    }

    private sealed class LatestManifestDto
    {
        public int? SchemaVersion { get; set; }
        public string? Version { get; set; }
        public int? Build { get; set; }
        public string? ReleasedAt { get; set; }
        public string? Notes { get; set; }
        public string? DownloadUrl { get; set; }
        public string? Sha256 { get; set; }
        public bool? RequiresFullFolder { get; set; }
        public bool? Mandatory { get; set; }
    }
}
