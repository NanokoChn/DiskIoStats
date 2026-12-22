using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DiskIoStats.Localization;

namespace DiskIoStats.Support;

/// <summary>解析 GitHub Releases API 响应、版本号、校验文件与双语更新说明。</summary>
internal static class GitHubReleaseParser
{
    private const int Sha256HexLength = 64;
    private const string WindowsX64Token = "win-x64";

    private static readonly string[] NonReleaseTokens = { "debug", "symbols" };
    private static readonly Regex HeadingRegex = new(@"^\s*(#{1,6})\s+(.*\S)\s*$", RegexOptions.Compiled);

    public static bool TryParseSemVer(string? raw, out SemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var text = raw.Trim();
        if (text.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            text = text[1..];
        }

        var plusIndex = text.IndexOf('+');
        if (plusIndex >= 0)
        {
            text = text[..plusIndex];
        }

        if (text.Length == 0)
        {
            return false;
        }

        string[] prerelease = Array.Empty<string>();
        var core = text;
        var dashIndex = text.IndexOf('-');
        if (dashIndex >= 0)
        {
            core = text[..dashIndex];
            var preText = text[(dashIndex + 1)..];
            if (preText.Length == 0)
            {
                return false;
            }

            prerelease = preText.Split('.');
            foreach (var identifier in prerelease)
            {
                if (identifier.Length == 0 || !IsValidPrereleaseIdentifier(identifier))
                {
                    return false;
                }
            }
        }

        var parts = core.Split('.');
        if (parts.Length != 3
            || !TryParseCorePart(parts[0], out var major)
            || !TryParseCorePart(parts[1], out var minor)
            || !TryParseCorePart(parts[2], out var patch))
        {
            return false;
        }

        version = new SemVer(major, minor, patch, prerelease);
        return true;
    }

    public static bool TrySelectLatestRelease(
        string json,
        string currentVersion,
        string channel,
        out GitHubReleaseInfo? latest,
        out bool hasUpdate,
        out string error)
    {
        latest = null;
        hasUpdate = false;
        error = "";

        if (!TryParseSemVer(currentVersion, out var localVersion))
        {
            error = L.Get("Support.GitHub.CheckFailed");
            return false;
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            error = L.Get("Support.GitHub.CheckFailed");
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            error = L.Get("Support.GitHub.CheckFailed");
            return false;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                error = L.Get("Support.GitHub.CheckFailed");
                return false;
            }

            var isStableChannel = string.Equals(channel?.Trim(), "stable", StringComparison.OrdinalIgnoreCase);
            GitHubReleaseInfo? best = null;
            SemVer bestVersion = default;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (GetBool(item, "draft") == true)
                {
                    continue;
                }

                var jsonPrerelease = GetBool(item, "prerelease");

                var tag = GetString(item, "tag_name");
                if (!TryParseSemVer(tag, out var version))
                {
                    continue;
                }

                if (isStableChannel && (jsonPrerelease == true || version.Prerelease.Length > 0))
                {
                    continue;
                }

                var htmlUrl = GetString(item, "html_url");
                if (!GitHubReleaseEndpoints.IsAllowedReleasePageUrl(htmlUrl))
                {
                    continue;
                }

                var assets = ReadAssets(item);
                var selectedAsset = SelectZipAsset(assets);
                if (selectedAsset is null)
                {
                    continue;
                }

                var checksumUrl = SelectChecksumAssetUrl(assets, selectedAsset.Name);
                var digest = ExtractSha256Digest(selectedAsset.Digest);
                var isPrerelease = jsonPrerelease ?? version.Prerelease.Length > 0;

                var info = new GitHubReleaseInfo(
                    TagName: tag!.Trim(),
                    DisplayVersion: StripLeadingV(tag),
                    IsPrerelease: isPrerelease,
                    HtmlUrl: htmlUrl!.Trim(),
                    Body: GetString(item, "body") ?? string.Empty,
                    PublishedAt: ParsePublishedAt(GetString(item, "published_at")),
                    ZipAssetName: selectedAsset.Name,
                    ZipDownloadUrl: selectedAsset.Url,
                    ZipSizeBytes: selectedAsset.Size,
                    Sha256AssetUrl: checksumUrl,
                    AssetDigestSha256: digest);

                if (best is null || version.CompareTo(bestVersion) > 0)
                {
                    best = info;
                    bestVersion = version;
                }
            }

            latest = best;
            hasUpdate = best is not null && bestVersion.CompareTo(localVersion) > 0;
            return true;
        }
    }

    public static bool TryParseChecksumFile(string text, string zipFileName, out string sha256Hex)
    {
        sha256Hex = "";
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(zipFileName))
        {
            return false;
        }

        var lines = text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();
        if (lines.Count == 0)
        {
            return false;
        }

        string? matched = null;
        string? bareHash = null;
        foreach (var line in lines)
        {
            if (line.StartsWith('#'))
            {
                continue;
            }

            var separator = line.IndexOfAny([' ', '\t']);
            string hashToken;
            string rest;
            if (separator < 0)
            {
                hashToken = line;
                rest = string.Empty;
            }
            else
            {
                hashToken = line[..separator];
                rest = line[(separator + 1)..].Trim();
            }

            if (!IsSha256Hex(hashToken))
            {
                continue;
            }

            var normalizedHash = hashToken.ToLowerInvariant();
            if (rest.Length == 0)
            {
                bareHash ??= normalizedHash;
                continue;
            }

            if (rest[0] == '*')
            {
                rest = rest[1..].Trim();
            }

            if (rest.StartsWith("./", StringComparison.Ordinal))
            {
                rest = rest[2..];
            }

            if (string.Equals(rest, zipFileName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                matched ??= normalizedHash;
            }
        }

        if (matched is not null)
        {
            sha256Hex = matched;
            return true;
        }

        if (lines.Count == 1 && bareHash is not null)
        {
            sha256Hex = bareHash;
            return true;
        }

        return false;
    }

    public static string ExtractLocalizedNotesPreview(string? body, bool isEnglish, int maxLength = 220)
    {
        if (string.IsNullOrWhiteSpace(body) || maxLength <= 0)
        {
            return string.Empty;
        }

        var normalized = body.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');

        var foundSection = false;
        var inTargetSection = false;
        var targetHeadingLevel = 0;
        string? contentLine = null;

        foreach (var rawLine in lines)
        {
            var headingMatch = HeadingRegex.Match(rawLine);
            if (headingMatch.Success)
            {
                var level = headingMatch.Groups[1].Value.Length;
                var headingText = headingMatch.Groups[2].Value.Trim();
                if (inTargetSection)
                {
                    if (level <= targetHeadingLevel)
                    {
                        break;
                    }

                    continue;
                }

                if (IsTargetHeading(headingText, isEnglish))
                {
                    foundSection = true;
                    inTargetSection = true;
                    targetHeadingLevel = level;
                }

                continue;
            }

            if (!inTargetSection)
            {
                continue;
            }

            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            contentLine = CleanLine(trimmed);
            if (contentLine.Length > 0)
            {
                break;
            }
        }

        if (!foundSection)
        {
            foreach (var rawLine in lines)
            {
                if (HeadingRegex.IsMatch(rawLine))
                {
                    continue;
                }

                var trimmed = rawLine.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                contentLine = CleanLine(trimmed);
                if (contentLine.Length > 0)
                {
                    break;
                }
            }
        }

        if (string.IsNullOrEmpty(contentLine))
        {
            return string.Empty;
        }

        if (contentLine.Length <= maxLength)
        {
            return contentLine;
        }

        if (maxLength == 1)
        {
            return "…";
        }

        return contentLine[..(maxLength - 1)].TrimEnd() + "…";
    }

    private static bool TryParseCorePart(string text, out int value)
    {
        value = 0;
        if (text.Length == 0)
        {
            return false;
        }

        foreach (var ch in text)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool IsValidPrereleaseIdentifier(string identifier)
    {
        foreach (var ch in identifier)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch == '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSha256Hex(string? value)
    {
        if (value is null || value.Length != Sha256HexLength)
        {
            return false;
        }

        foreach (var ch in value)
        {
            var isHex = (ch >= '0' && ch <= '9')
                        || (ch >= 'a' && ch <= 'f')
                        || (ch >= 'A' && ch <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    private static string StripLeadingV(string tag)
    {
        var trimmed = tag.Trim();
        return trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? trimmed[1..] : trimmed;
    }

    private static DateTimeOffset? ParsePublishedAt(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static string? SelectChecksumAssetUrl(List<AssetDto> assets, string zipAssetName)
    {
        var directName = zipAssetName + ".sha256";
        string? sumsUrl = null;
        foreach (var asset in assets)
        {
            if (!GitHubReleaseEndpoints.IsAllowedAssetDownloadUrl(asset.Url))
            {
                continue;
            }

            if (string.Equals(asset.Name, directName, StringComparison.OrdinalIgnoreCase))
            {
                return asset.Url;
            }

            if (sumsUrl is null
                && string.Equals(asset.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
            {
                sumsUrl = asset.Url;
            }
        }

        return sumsUrl;
    }

    private static AssetDto? SelectZipAsset(List<AssetDto> assets)
    {
        AssetDto? best = null;
        var bestScore = -1;
        foreach (var asset in assets)
        {
            if (string.IsNullOrWhiteSpace(asset.Name)
                || asset.Name.Contains('/')
                || asset.Name.Contains('\\')
                || asset.Name.Contains("..", StringComparison.Ordinal)
                || !asset.Name.Contains("DiskIoStats", StringComparison.OrdinalIgnoreCase)
                || !asset.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!GitHubReleaseEndpoints.IsAllowedAssetDownloadUrl(asset.Url))
            {
                continue;
            }

            if (asset.Size <= 0 || asset.Size > GitHubReleaseEndpoints.MaxZipBytes)
            {
                continue;
            }

            var score = 0;
            var isNonRelease = NonReleaseTokens.Any(token =>
                asset.Name.Contains(token, StringComparison.OrdinalIgnoreCase));
            if (!isNonRelease)
            {
                score += 2;
            }

            if (asset.Name.Contains(WindowsX64Token, StringComparison.OrdinalIgnoreCase))
            {
                score += 1;
            }

            if (score > bestScore
                || (score == bestScore
                    && best is not null
                    && string.CompareOrdinal(asset.Name, best.Name) < 0))
            {
                best = asset;
                bestScore = score;
            }
        }

        return best;
    }

    private static string? ExtractSha256Digest(string? digest)
    {
        const string prefix = "sha256:";
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        var trimmed = digest.Trim();
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var hex = trimmed[prefix.Length..].Trim();
        return IsSha256Hex(hex) ? hex.ToLowerInvariant() : null;
    }

    private static List<AssetDto> ReadAssets(JsonElement release)
    {
        var result = new List<AssetDto>();
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = GetString(asset, "name");
            var url = GetString(asset, "browser_download_url");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            long size = 0;
            if (asset.TryGetProperty("size", out var sizeElement)
                && sizeElement.ValueKind == JsonValueKind.Number)
            {
                sizeElement.TryGetInt64(out size);
            }

            result.Add(new AssetDto(name.Trim(), url.Trim(), size, GetString(asset, "digest")));
        }

        return result;
    }

    private static string? GetString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static bool? GetBool(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static bool IsTargetHeading(string headingText, bool isEnglish)
    {
        var text = headingText.Trim().TrimEnd(':').Trim();
        if (isEnglish)
        {
            return text.Equals("English", StringComparison.OrdinalIgnoreCase)
                   || text.StartsWith("English ", StringComparison.OrdinalIgnoreCase)
                   || text.StartsWith("English(", StringComparison.OrdinalIgnoreCase);
        }

        return text.Contains("中文", StringComparison.Ordinal)
               || text.Equals("Chinese", StringComparison.OrdinalIgnoreCase)
               || text.StartsWith("Chinese ", StringComparison.OrdinalIgnoreCase);
    }

    private static string CleanLine(string line)
    {
        var text = line.Trim();
        if (text.Length >= 2 && (text[0] == '-' || text[0] == '*' || text[0] == '+') && char.IsWhiteSpace(text[1]))
        {
            text = text[2..].Trim();
        }

        var chars = new List<char>(text.Length);
        var lastWasSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace)
                {
                    chars.Add(' ');
                }
                lastWasSpace = true;
            }
            else
            {
                chars.Add(ch);
                lastWasSpace = false;
            }
        }

        return new string(chars.ToArray()).Trim();
    }

    private sealed record AssetDto(string Name, string Url, long Size, string? Digest);
}