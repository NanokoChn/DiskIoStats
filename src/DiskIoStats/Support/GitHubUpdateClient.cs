using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;

namespace DiskIoStats.Support;

/// <summary>
/// GitHub Releases 直连更新客户端:API 检查 + 手动跟随白名单重定向的流式下载 + 强校验。
/// 通过注入 HttpMessageHandler 在测试中完全隔离网络。
/// </summary>
internal sealed class GitHubUpdateClient : IDisposable
{
    private readonly HttpClient _http;

    public GitHubUpdateClient(HttpMessageHandler? handler = null, bool disposeHandler = true)
    {
        var effectiveHandler = handler ?? CreateProductionHandler();
        _http = new HttpClient(effectiveHandler, disposeHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            $"DiskIoStats/{AppVersionInfo.InformationalVersion}");
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "Accept",
            "application/vnd.github+json");
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "X-GitHub-Api-Version",
            "2022-11-28");
        _http.DefaultRequestHeaders.CacheControl = new CacheControlHeaderValue { NoCache = true };
    }

    public static HttpClientHandler CreateProductionHandler()
    {
        return new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = true,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
    }

    public async Task<GitHubCheckOutcome> CheckLatestAsync(
        string currentVersion,
        string channel,
        CancellationToken cancellationToken,
        string? apiUrlOverride = null)
    {
        var url = string.IsNullOrWhiteSpace(apiUrlOverride)
            ? GitHubReleaseEndpoints.ReleasesApiUrl
            : apiUrlOverride.Trim();
        if (!GitHubReleaseEndpoints.IsAllowedApiUrl(url))
        {
            return FailCheck("invalid", L.Get("Support.GitHub.CheckFailed"));
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(GitHubReleaseEndpoints.ApiTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (IsRateLimited(response))
            {
                return FailCheck("rate_limited", L.Get("Support.GitHub.RateLimited"));
            }

            if ((int)response.StatusCode is >= 300 and < 400)
            {
                return FailCheck("invalid", L.Get("Support.GitHub.CheckFailed"));
            }

            if (!response.IsSuccessStatusCode)
            {
                return FailCheck("network", L.Get("Support.GitHub.CheckFailed"));
            }

            var body = await SupportClient
                .ReadLimitedStringAsync(response, GitHubReleaseEndpoints.ApiMaxBytes, timeoutCts.Token)
                .ConfigureAwait(false);
            if (body is null)
            {
                return FailCheck("invalid", L.Get("Support.GitHub.CheckFailed"));
            }

            if (!GitHubReleaseParser.TrySelectLatestRelease(
                    body,
                    currentVersion,
                    channel,
                    out var latest,
                    out var hasUpdate,
                    out var parseError))
            {
                return FailCheck(
                    "invalid",
                    string.IsNullOrWhiteSpace(parseError) ? L.Get("Support.GitHub.CheckFailed") : parseError);
            }

            var statusText = hasUpdate && latest is not null
                ? L.Format("Support.GitHub.NewVersionFound", latest.DisplayVersion)
                : L.Get("Support.GitHub.AlreadyLatest");
            return new GitHubCheckOutcome(true, hasUpdate, latest, "", statusText);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            ErrorLogger.Log(new TimeoutException("GitHubUpdateClient.CheckLatest timed out"), "GitHubUpdateClient.CheckLatest");
            return FailCheck("network", L.Get("Support.GitHub.CheckFailed"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorLogger.Log(ex, "GitHubUpdateClient.CheckLatest");
            return FailCheck("network", L.Get("Support.GitHub.CheckFailed"));
        }
    }

    public async Task<GitHubDownloadOutcome> DownloadAndVerifyAsync(
        GitHubReleaseInfo release,
        string stagingRoot,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!release.HasChecksumSource)
        {
            return FailDownload("checksum_missing", L.Get("Support.GitHub.ChecksumMissing"));
        }

        if (!GitHubReleaseEndpoints.IsAllowedAssetDownloadUrl(release.ZipDownloadUrl))
        {
            return FailDownload("redirect_blocked", L.Get("Support.GitHub.DownloadFailed"));
        }

        if (string.IsNullOrWhiteSpace(stagingRoot))
        {
            return FailDownload("download_failed", L.Get("Support.GitHub.DownloadFailed"));
        }

        var zipFileName = Path.GetFileName(release.ZipAssetName);
        if (string.IsNullOrWhiteSpace(zipFileName))
        {
            return FailDownload("download_failed", L.Get("Support.GitHub.DownloadFailed"));
        }

        string? zipPath = null;
        string? extractDir = null;
        try
        {
            string? fileHash = null;
            if (!string.IsNullOrWhiteSpace(release.Sha256AssetUrl))
            {
                var checksumText = await FetchChecksumTextAsync(release.Sha256AssetUrl!, cancellationToken)
                    .ConfigureAwait(false);
                if (checksumText is null
                    || !GitHubReleaseParser.TryParseChecksumFile(checksumText, release.ZipAssetName, out var parsedHash))
                {
                    return FailDownload("checksum_missing", L.Get("Support.GitHub.ChecksumMissing"));
                }

                fileHash = parsedHash;
            }

            var digestHash = NormalizeDigest(release.AssetDigestSha256);
            if (fileHash is not null
                && digestHash is not null
                && !string.Equals(fileHash, digestHash, StringComparison.Ordinal))
            {
                return FailDownload("checksum_mismatch", L.Get("Support.GitHub.ChecksumMismatch"));
            }

            var expectedHash = fileHash ?? digestHash;
            if (string.IsNullOrEmpty(expectedHash))
            {
                return FailDownload("checksum_missing", L.Get("Support.GitHub.ChecksumMissing"));
            }

            var stagingFull = Path.GetFullPath(stagingRoot);
            Directory.CreateDirectory(stagingFull);
            zipPath = Path.Combine(stagingFull, zipFileName);
            extractDir = Path.Combine(stagingFull, "extract");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(GitHubReleaseEndpoints.DownloadTimeout);

            var download = await DownloadZipAsync(
                    release.ZipDownloadUrl,
                    zipPath,
                    progress,
                    timeoutCts.Token)
                .ConfigureAwait(false);
            if (download.ErrorCode is not null)
            {
                TryDeleteFile(zipPath);
                return FailDownload(
                    download.ErrorCode,
                    string.IsNullOrWhiteSpace(download.ErrorMessage)
                        ? L.Get("Support.GitHub.DownloadFailed")
                        : download.ErrorMessage!);
            }

            var computedBytes = Convert.FromHexString(download.Sha256Hex!);
            var expectedBytes = Convert.FromHexString(expectedHash);
            if (computedBytes.Length != expectedBytes.Length
                || !CryptographicOperations.FixedTimeEquals(computedBytes, expectedBytes))
            {
                TryDeleteFile(zipPath);
                return FailDownload("checksum_mismatch", L.Get("Support.GitHub.ChecksumMismatch"));
            }

            if (Directory.Exists(extractDir))
            {
                TryDeleteDirectory(extractDir);
            }

            if (!ExtractAndValidateArchive(
                    zipPath,
                    extractDir,
                    out var payloadDir,
                    out var extractErrorCode,
                    out var extractErrorMessage))
            {
                CleanupOnFailure(zipPath, extractDir);
                return FailDownload(
                    extractErrorCode,
                    string.IsNullOrWhiteSpace(extractErrorMessage)
                        ? L.Get("Support.GitHub.ZipInvalid")
                        : extractErrorMessage);
            }

            TryDeleteFile(zipPath);
            return new GitHubDownloadOutcome(true, stagingFull, payloadDir, "", "");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            CleanupOnFailure(zipPath, extractDir);
            ErrorLogger.Log(new TimeoutException("GitHubUpdateClient.Download timed out"), "GitHubUpdateClient.Download");
            return FailDownload("download_failed", L.Get("Support.GitHub.DownloadFailed"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CleanupOnFailure(zipPath, extractDir);
            ErrorLogger.Log(ex, "GitHubUpdateClient.Download");
            return FailDownload("download_failed", L.Get("Support.GitHub.DownloadFailed"));
        }
    }

    public static bool ExtractAndValidateArchive(
        string zipPath,
        string extractDir,
        out string payloadDir,
        out string errorCode,
        out string errorMessage)
    {
        payloadDir = "";
        errorCode = "";
        errorMessage = "";
        if (string.IsNullOrWhiteSpace(zipPath)
            || !File.Exists(zipPath)
            || string.IsNullOrWhiteSpace(extractDir))
        {
            return ZipInvalid(out errorCode, out errorMessage);
        }

        try
        {
            var extractRoot = Path.GetFullPath(extractDir);
            Directory.CreateDirectory(extractRoot);
            var extractPrefix = extractRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                + Path.DirectorySeparatorChar;

            using var archive = ZipFile.OpenRead(zipPath);
            if (archive.Entries.Count > GitHubReleaseEndpoints.MaxZipEntries)
            {
                return ZipInvalid(out errorCode, out errorMessage);
            }

            long declaredTotal = 0;
            long actualTotal = 0;
            var buffer = new byte[81920];

            foreach (var entry in archive.Entries)
            {
                var fullName = entry.FullName ?? string.Empty;
                if (fullName.Length == 0)
                {
                    continue;
                }

                if (fullName.IndexOf('\0') >= 0
                    || Path.IsPathRooted(fullName)
                    || fullName.StartsWith("/", StringComparison.Ordinal)
                    || fullName.StartsWith("\\", StringComparison.Ordinal)
                    || fullName.Contains(':'))
                {
                    return ZipInvalid(out errorCode, out errorMessage);
                }

                foreach (var segment in fullName.Split('/', '\\'))
                {
                    if (segment == "..")
                    {
                        return ZipInvalid(out errorCode, out errorMessage);
                    }
                }

                // Windows FILE_ATTRIBUTE_REPARSE_POINT 位于低 16 位属性字(0x0400);
                // 原 0x0400_0000 实际落在高字,是 Unix S_ISGID,会误杀带 setgid 的普通文件。
                if ((entry.ExternalAttributes & 0x0000_0400) != 0)
                {
                    return ZipInvalid(out errorCode, out errorMessage);
                }

                var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
                if (unixMode == 0xA000)
                {
                    return ZipInvalid(out errorCode, out errorMessage);
                }

                var destinationPath = Path.GetFullPath(Path.Combine(extractRoot, fullName));
                if (!destinationPath.StartsWith(extractPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return ZipInvalid(out errorCode, out errorMessage);
                }

                var isDirectory = fullName.EndsWith("/", StringComparison.Ordinal)
                                  || fullName.EndsWith("\\", StringComparison.Ordinal)
                                  || string.IsNullOrEmpty(entry.Name);
                if (isDirectory)
                {
                    Directory.CreateDirectory(destinationPath);
                    continue;
                }

                // 先比较剩余配额再累加,避免 entry.Length 为负数或超大值导致 declaredTotal 溢出绕过上限
                if (entry.Length < 0
                    || entry.Length > GitHubReleaseEndpoints.MaxExtractedBytes - declaredTotal)
                {
                    errorCode = "size_limit";
                    errorMessage = L.Get("Support.GitHub.ZipInvalid");
                    return false;
                }
                declaredTotal += entry.Length;

                var parentDirectory = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrEmpty(parentDirectory))
                {
                    Directory.CreateDirectory(parentDirectory);
                }

                using var input = entry.Open();
                using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                while (true)
                {
                    var read = input.Read(buffer, 0, buffer.Length);
                    if (read == 0)
                    {
                        break;
                    }

                    actualTotal += read;
                    if (actualTotal > GitHubReleaseEndpoints.MaxExtractedBytes)
                    {
                        errorCode = "size_limit";
                        errorMessage = L.Get("Support.GitHub.ZipInvalid");
                        return false;
                    }

                    output.Write(buffer, 0, read);
                }
            }

            var directExe = Path.Combine(extractRoot, "DiskIoStats.exe");
            string? payloadRoot = null;
            if (File.Exists(directExe))
            {
                payloadRoot = extractRoot;
            }
            else
            {
                var topDirectories = Directory.GetDirectories(extractRoot);
                if (topDirectories.Length == 1)
                {
                    var nestedExe = Path.Combine(topDirectories[0], "DiskIoStats.exe");
                    if (File.Exists(nestedExe))
                    {
                        payloadRoot = topDirectories[0];
                    }
                }
            }

            if (payloadRoot is null)
            {
                return ZipInvalid(out errorCode, out errorMessage);
            }

            var exeInfo = new FileInfo(Path.Combine(payloadRoot, "DiskIoStats.exe"));
            if (!exeInfo.Exists || exeInfo.Length <= 0)
            {
                return ZipInvalid(out errorCode, out errorMessage);
            }

            payloadDir = payloadRoot;
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException
                                      or IOException
                                      or UnauthorizedAccessException
                                      or NotSupportedException
                                      or ArgumentException)
        {
            return ZipInvalid(out errorCode, out errorMessage);
        }
    }

    public void Dispose() => _http.Dispose();

    private static bool ZipInvalid(out string errorCode, out string errorMessage)
    {
        errorCode = "zip_invalid";
        errorMessage = L.Get("Support.GitHub.ZipInvalid");
        return false;
    }

    private static bool IsRateLimited(HttpResponseMessage response)
    {
        var code = (int)response.StatusCode;
        if (code == 429)
        {
            return true;
        }

        if (code != 403)
        {
            return false;
        }

        if (!response.Headers.TryGetValues("X-RateLimit-Remaining", out var values))
        {
            return false;
        }

        foreach (var value in values)
        {
            if (string.Equals(value.Trim(), "0", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string? NormalizeDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        var text = digest.Trim().ToLowerInvariant();
        if (text.Length != 64)
        {
            return null;
        }

        foreach (var ch in text)
        {
            var isHex = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f');
            if (!isHex)
            {
                return null;
            }
        }

        return text;
    }

    private static GitHubCheckOutcome FailCheck(string errorCode, string statusText) =>
        new(false, false, null, errorCode, statusText);

    private static GitHubDownloadOutcome FailDownload(string errorCode, string errorMessage) =>
        new(false, null, null, errorCode, errorMessage);

    private static void CleanupOnFailure(string? zipPath, string? extractDir)
    {
        TryDeleteFile(zipPath);
        TryDeleteDirectory(extractDir);
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 清理失败不影响主流程;后续 staging 目录清理会再次尝试。
        }
    }

    private static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // 清理失败不影响主流程。
        }
    }

    private async Task<string?> FetchChecksumTextAsync(string url, CancellationToken cancellationToken)
    {
        if (!GitHubReleaseEndpoints.IsAllowedAssetDownloadUrl(url))
        {
            return null;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(GitHubReleaseEndpoints.ApiTimeout);
        try
        {
            var fetch = await SendWithRedirectsAsync(url, timeoutCts.Token).ConfigureAwait(false);
            if (fetch.ErrorCode is not null || fetch.Response is null)
            {
                return null;
            }

            using var response = fetch.Response;
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            return await SupportClient
                .ReadLimitedStringAsync(response, GitHubReleaseEndpoints.ChecksumMaxBytes, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "GitHubUpdateClient.FetchChecksum");
            return null;
        }
    }

    private async Task<RedirectFetchResult> SendWithRedirectsAsync(string startUrl, CancellationToken token)
    {
        if (!GitHubReleaseEndpoints.IsAllowedAssetDownloadUrl(startUrl))
        {
            return new RedirectFetchResult(null, "redirect_blocked");
        }

        var currentUri = new Uri(startUrl, UriKind.Absolute);
        for (var hop = 0; hop <= GitHubReleaseEndpoints.MaxRedirects; hop++)
        {
            if (!GitHubReleaseEndpoints.IsAllowedAssetDownloadUrl(currentUri.AbsoluteUri))
            {
                return new RedirectFetchResult(null, "redirect_blocked");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400)
            {
                var location = response.Headers.Location;
                if (location is null || hop == GitHubReleaseEndpoints.MaxRedirects)
                {
                    response.Dispose();
                    return new RedirectFetchResult(null, "redirect_blocked");
                }

                Uri? nextUri;
                if (location.IsAbsoluteUri)
                {
                    nextUri = location;
                }
                else if (!Uri.TryCreate(currentUri, location, out nextUri))
                {
                    response.Dispose();
                    return new RedirectFetchResult(null, "redirect_blocked");
                }

                response.Dispose();
                if (nextUri is null || !GitHubReleaseEndpoints.IsAllowedAssetDownloadUrl(nextUri.AbsoluteUri))
                {
                    return new RedirectFetchResult(null, "redirect_blocked");
                }

                currentUri = nextUri;
                continue;
            }

            return new RedirectFetchResult(response, null);
        }

        return new RedirectFetchResult(null, "redirect_blocked");
    }

    private async Task<DownloadFetchResult> DownloadZipAsync(
        string url,
        string zipPath,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken token)
    {
        var fetch = await SendWithRedirectsAsync(url, token).ConfigureAwait(false);
        if (fetch.ErrorCode is not null || fetch.Response is null)
        {
            return new DownloadFetchResult(
                null,
                fetch.ErrorCode ?? "download_failed",
                L.Get("Support.GitHub.DownloadFailed"));
        }

        using var response = fetch.Response;
        if (!response.IsSuccessStatusCode)
        {
            return new DownloadFetchResult(null, "download_failed", L.Get("Support.GitHub.DownloadFailed"));
        }

        var totalBytes = response.Content.Headers.ContentLength;
        if (totalBytes is <= 0)
        {
            totalBytes = null;
        }

        if (totalBytes is > GitHubReleaseEndpoints.MaxZipBytes)
        {
            return new DownloadFetchResult(null, "size_limit", L.Get("Support.GitHub.DownloadFailed"));
        }

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long received = 0;
        progress?.Report(new UpdateDownloadProgress(0, totalBytes));

        await using (var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
        await using (var destination = new FileStream(
                         zipPath,
                         FileMode.Create,
                         FileAccess.Write,
                         FileShare.None,
                         81920,
                         useAsync: true))
        {
            var buffer = new byte[81920];
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                received += read;
                if (received > GitHubReleaseEndpoints.MaxZipBytes)
                {
                    return new DownloadFetchResult(null, "size_limit", L.Get("Support.GitHub.DownloadFailed"));
                }

                sha.AppendData(buffer, 0, read);
                await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                progress?.Report(new UpdateDownloadProgress(received, totalBytes));
            }
        }

        if (received <= 0)
        {
            return new DownloadFetchResult(null, "download_failed", L.Get("Support.GitHub.DownloadFailed"));
        }

        var hashHex = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        return new DownloadFetchResult(hashHex, null, null);
    }

    private sealed record RedirectFetchResult(HttpResponseMessage? Response, string? ErrorCode);

    private sealed record DownloadFetchResult(string? Sha256Hex, string? ErrorCode, string? ErrorMessage);
}