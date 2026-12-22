namespace DiskIoStats.Support;

internal sealed record GitHubReleaseInfo(
    string TagName,
    string DisplayVersion,
    bool IsPrerelease,
    string HtmlUrl,
    string Body,
    DateTimeOffset? PublishedAt,
    string ZipAssetName,
    string ZipDownloadUrl,
    long ZipSizeBytes,
    string? Sha256AssetUrl,
    string? AssetDigestSha256)
{
    public bool HasChecksumSource =>
        !string.IsNullOrWhiteSpace(Sha256AssetUrl) || !string.IsNullOrWhiteSpace(AssetDigestSha256);
}

internal readonly record struct SemVer(int Major, int Minor, int Patch, string[] Prerelease) : IComparable<SemVer>
{
    public int CompareTo(SemVer other)
    {
        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0) return cmp;
        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0) return cmp;
        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0) return cmp;

        var left = Prerelease ?? Array.Empty<string>();
        var right = other.Prerelease ?? Array.Empty<string>();
        var leftIsPre = left.Length > 0;
        var rightIsPre = right.Length > 0;
        if (!leftIsPre && !rightIsPre) return 0;
        if (!leftIsPre) return 1;
        if (!rightIsPre) return -1;

        var shared = Math.Min(left.Length, right.Length);
        for (var i = 0; i < shared; i++)
        {
            var l = left[i] ?? string.Empty;
            var r = right[i] ?? string.Empty;
            var lNumeric = IsNumericIdentifier(l);
            var rNumeric = IsNumericIdentifier(r);
            if (lNumeric && rNumeric)
            {
                var numeric = CompareNumericIdentifier(l, r);
                if (numeric != 0) return numeric;
            }
            else if (lNumeric != rNumeric)
            {
                return lNumeric ? -1 : 1;
            }
            else
            {
                var text = string.CompareOrdinal(l, r);
                if (text != 0) return text;
            }
        }

        return left.Length.CompareTo(right.Length);
    }

    private static bool IsNumericIdentifier(string value)
    {
        if (value.Length == 0) return false;
        foreach (var ch in value)
        {
            if (ch is < '0' or > '9') return false;
        }
        return true;
    }

    private static int CompareNumericIdentifier(string left, string right)
    {
        var l = left.TrimStart('0');
        var r = right.TrimStart('0');
        if (l.Length == 0) l = "0";
        if (r.Length == 0) r = "0";
        var lengthCmp = l.Length.CompareTo(r.Length);
        return lengthCmp != 0 ? lengthCmp : string.CompareOrdinal(l, r);
    }
}

internal readonly record struct UpdateDownloadProgress(long BytesReceived, long? TotalBytes);

internal sealed record GitHubCheckOutcome(
    bool Succeeded,
    bool HasUpdate,
    GitHubReleaseInfo? Release,
    string ErrorCode,
    string StatusText,
    bool WasSkipped = false);

internal sealed record GitHubDownloadOutcome(
    bool Succeeded,
    string? StagingDir,
    string? PayloadDir,
    string? ErrorCode,
    string ErrorMessage);