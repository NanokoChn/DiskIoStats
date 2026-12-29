using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DiskIoStats.Config;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;
using DiskIoStats.Support;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class GitHubUpdaterTests
{
    private const string ZipName = "DiskIoStats-0.10.0-win-x64.zip";
    private const string OtherZipName = "DiskIoStats-0.10.0.zip";

    private string _tempDir = "";
    private string? _previousErrorLogDir;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats-github-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        SupportStateStore.DirectoryOverride = _tempDir;
        SupportStateStore.ResetCache();
        _previousErrorLogDir = ErrorLogger.LogDirectoryOverride;
        ErrorLogger.LogDirectoryOverride = _tempDir;
    }

    [TestCleanup]
    public void Cleanup()
    {
        SupportStateStore.ResetCache();
        SupportStateStore.DirectoryOverride = null;
        ErrorLogger.LogDirectoryOverride = _previousErrorLogDir;
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响其他测试
        }
    }

    // ===== SemVer =====

    [TestMethod]
    public void SemVer_ParseAndCompare_FollowsSemVer2Rules()
    {
        Assert.IsTrue(GitHubReleaseParser.TryParseSemVer("v0.9.0-beta.3", out var beta3));
        Assert.AreEqual(0, beta3.Major);
        Assert.AreEqual(9, beta3.Minor);
        Assert.AreEqual(0, beta3.Patch);
        CollectionAssert.AreEqual(new[] { "beta", "3" }, beta3.Prerelease);

        Assert.IsTrue(GitHubReleaseParser.TryParseSemVer("0.9.0-beta.10", out var beta10));
        Assert.IsTrue(GitHubReleaseParser.TryParseSemVer("0.9.0", out var stable090));
        Assert.AreEqual(0, stable090.Prerelease.Length);

        Assert.IsTrue(GitHubReleaseParser.TryParseSemVer("1.0.0-rc.1+build.meta", out var rc1));
        Assert.AreEqual(1, rc1.Major);
        Assert.AreEqual(0, rc1.Minor);
        Assert.AreEqual(0, rc1.Patch);
        CollectionAssert.AreEqual(new[] { "rc", "1" }, rc1.Prerelease);

        Assert.IsTrue(GitHubReleaseParser.TryParseSemVer("v1.0.0+meta", out var metaOnly));
        Assert.AreEqual(0, metaOnly.Prerelease.Length);

        foreach (var invalid in new[] { "", "v1.2", "abc", "1.2.3-", "1.2.3.4", "1.x.0", "1.2.3-rc..1" })
        {
            Assert.IsFalse(GitHubReleaseParser.TryParseSemVer(invalid, out _), $"应拒绝非法版本号:{invalid}");
        }

        Assert.IsTrue(GitHubReleaseParser.TryParseSemVer("0.9.0-beta.2", out var beta2));
        Assert.IsTrue(beta2.CompareTo(beta10) < 0, "beta.2 < beta.10(数值比较)");
        Assert.IsTrue(beta10.CompareTo(stable090) < 0, "beta.10 < 0.9.0(正式版 > 预发布)");
        Assert.IsTrue(stable090.CompareTo(rc1) < 0, "0.9.0 < 1.0.0-rc.1");

        Assert.IsTrue(GitHubReleaseParser.TryParseSemVer("0.9.0+sha.abc", out var stableWithMeta));
        Assert.AreEqual(0, stable090.CompareTo(stableWithMeta), "忽略 +meta");

        Assert.IsTrue(GitHubReleaseParser.TryParseSemVer("1.0.0-alpha", out var alpha));
        Assert.IsTrue(GitHubReleaseParser.TryParseSemVer("1.0.0-alpha.1", out var alpha1));
        Assert.IsTrue(GitHubReleaseParser.TryParseSemVer("1.0.0-1", out var numericPre));
        Assert.IsTrue(GitHubReleaseParser.TryParseSemVer("1.0.0-beta", out var betaWord));
        Assert.IsTrue(alpha.CompareTo(alpha1) < 0, "前缀相同段少者更小");
        Assert.IsTrue(numericPre.CompareTo(alpha) < 0, "数字标识 < 非数字标识");
        Assert.IsTrue(alpha.CompareTo(betaWord) < 0, "非数字按 Ordinal 序");
    }

    // ===== Release parser =====

    [TestMethod]
    public void Parser_BetaChannel_AcceptsPrereleaseAndStable_PicksHighestSemVer()
    {
        var json = ReleasesJson(
            StandardRelease("v0.9.5"),
            StandardRelease("v0.10.0-beta.1", prerelease: true),
            StandardRelease("v0.9.4"));

        Assert.IsTrue(
            GitHubReleaseParser.TrySelectLatestRelease(json, "0.9.0-beta.3", "beta", out var latest, out var hasUpdate, out var error),
            error);
        Assert.IsTrue(hasUpdate);
        Assert.IsNotNull(latest);
        Assert.AreEqual("v0.10.0-beta.1", latest!.TagName);
        Assert.AreEqual("0.10.0-beta.1", latest.DisplayVersion);
        Assert.IsTrue(latest.IsPrerelease);
        Assert.AreEqual("", error);
        Assert.AreEqual(ChecksumUrl("v0.10.0-beta.1"), latest.Sha256AssetUrl);
        Assert.IsTrue(latest.HasChecksumSource);
    }

    [TestMethod]
    public void Parser_StableChannel_SkipsPrerelease_AndDraft_AndKeepsAlreadyLatest()
    {
        var json = ReleasesJson(
            StandardRelease("v1.0.0-beta.1", prerelease: true),
            StandardRelease("v2.0.0", draft: true),
            StandardRelease("v0.9.5"));

        Assert.IsTrue(
            GitHubReleaseParser.TrySelectLatestRelease(json, "0.9.0", "stable", out var latest, out var hasUpdate, out _));
        Assert.IsNotNull(latest);
        Assert.AreEqual("v0.9.5", latest!.TagName);
        Assert.IsTrue(hasUpdate);

        Assert.IsTrue(
            GitHubReleaseParser.TrySelectLatestRelease(json, "0.9.5", "stable", out var same, out var sameHasUpdate, out _));
        Assert.AreEqual("v0.9.5", same!.TagName);
        Assert.IsFalse(sameHasUpdate, "同版本不应判定为有更新");

        var onlyPrerelease = ReleasesJson(StandardRelease("v1.0.0-beta.1", prerelease: true));
        Assert.IsTrue(
            GitHubReleaseParser.TrySelectLatestRelease(onlyPrerelease, "0.9.0", "stable", out var none, out var noneUpdate, out _));
        Assert.IsNull(none);
        Assert.IsFalse(noneUpdate);
    }

    [TestMethod]
    public void Parser_SelectsZipAndChecksumAssets_PrefersReleaseBuildAndWinX64()
    {
        var zipDebug = Asset(
            "DiskIoStats-0.10.0-win-x64-debug.zip",
            ZipDownloadUrl("v0.10.0", "DiskIoStats-0.10.0-win-x64-debug.zip"),
            2048);
        var zipNoRid = Asset(OtherZipName, ZipDownloadUrl("v0.10.0", OtherZipName), 2048);
        var zipWin = Asset(ZipName, ZipDownloadUrl("v0.10.0", ZipName), 2048);
        var sha = Asset(ZipName + ".sha256", ChecksumUrl("v0.10.0", ZipName), 128);
        var sums = Asset(
            "SHA256SUMS.txt",
            "https://github.com/NanokoChn/DiskIoStats/releases/download/v0.10.0/SHA256SUMS.txt",
            200);
        var release = Release("v0.10.0", assets: new object[] { zipDebug, zipNoRid, zipWin, sha, sums });
        var json = ReleasesJson(release);

        Assert.IsTrue(
            GitHubReleaseParser.TrySelectLatestRelease(json, "0.9.0", "beta", out var latest, out _, out var error),
            error);
        Assert.AreEqual(ZipName, latest!.ZipAssetName);
        Assert.AreEqual(ZipDownloadUrl("v0.10.0", ZipName), latest.ZipDownloadUrl);
        Assert.AreEqual(2048, latest.ZipSizeBytes);
        Assert.AreEqual(ChecksumUrl("v0.10.0", ZipName), latest.Sha256AssetUrl);

        var sumsOnly = Release(
            "v0.10.0",
            assets: new[]
            {
                (object)Asset(ZipName, ZipDownloadUrl("v0.10.0", ZipName), 2048),
                sums
            });
        Assert.IsTrue(
            GitHubReleaseParser.TrySelectLatestRelease(ReleasesJson(sumsOnly), "0.9.0", "beta", out var latestSums, out _, out _));
        Assert.AreEqual(
            "https://github.com/NanokoChn/DiskIoStats/releases/download/v0.10.0/SHA256SUMS.txt",
            latestSums!.Sha256AssetUrl);
    }

    [TestMethod]
    public void Parser_ParsesDigest_AndRejectsInvalidHostsAndHttp()
    {
        var upperHex = new string('A', 64);
        var release = StandardRelease("v0.10.0", digest: "sha256:" + upperHex);
        Assert.IsTrue(
            GitHubReleaseParser.TrySelectLatestRelease(ReleasesJson(release), "0.9.0", "beta", out var latest, out _, out _));
        Assert.AreEqual(new string('a', 64), latest!.AssetDigestSha256);

        var badDigest = StandardRelease("v0.10.0", digest: "md5:abc");
        Assert.IsTrue(
            GitHubReleaseParser.TrySelectLatestRelease(ReleasesJson(badDigest), "0.9.0", "beta", out var latestBad, out _, out _));
        Assert.IsNull(latestBad!.AssetDigestSha256);

        var badZipHost = Release(
            "v0.10.0",
            assets: new object[] { Asset(ZipName, "https://evil.example/" + ZipName, 2048) });
        Assert.IsTrue(
            GitHubReleaseParser.TrySelectLatestRelease(ReleasesJson(badZipHost), "0.9.0", "beta", out var none, out var hasUpdate, out _));
        Assert.IsNull(none);
        Assert.IsFalse(hasUpdate);

        var httpZip = Release(
            "v0.10.0",
            assets: new object[] { Asset(ZipName, "http://github.com/NanokoChn/DiskIoStats/releases/download/v0.10.0/" + ZipName, 2048) });
        Assert.IsTrue(
            GitHubReleaseParser.TrySelectLatestRelease(ReleasesJson(httpZip), "0.9.0", "beta", out var noneHttp, out _, out _));
        Assert.IsNull(noneHttp);

        var badPage = Release("v0.10.0", htmlUrl: "https://evil.example/NanokoChn/DiskIoStats/releases/tag/v0.10.0");
        Assert.IsTrue(
            GitHubReleaseParser.TrySelectLatestRelease(ReleasesJson(badPage), "0.9.0", "beta", out var nonePage, out _, out _));
        Assert.IsNull(nonePage);

        Assert.IsTrue(GitHubReleaseEndpoints.IsAllowedReleasePageUrl("https://github.com/NanokoChn/DiskIoStats/releases"));
        Assert.IsTrue(GitHubReleaseEndpoints.IsAllowedReleasePageUrl("https://www.github.com/NanokoChn/DiskIoStats/releases/tag/v0.9.0"));
        Assert.IsFalse(GitHubReleaseEndpoints.IsAllowedReleasePageUrl("http://github.com/NanokoChn/DiskIoStats/releases/tag/v0.9.0"));
        Assert.IsFalse(GitHubReleaseEndpoints.IsAllowedReleasePageUrl("https://github.com/Other/Repo/releases/tag/v0.9.0"));
        Assert.IsTrue(GitHubReleaseEndpoints.IsAllowedApiUrl(GitHubReleaseEndpoints.ReleasesApiUrl));
        Assert.IsFalse(GitHubReleaseEndpoints.IsAllowedApiUrl("https://api.github.com.evil.example/repos/x"));
        Assert.IsTrue(GitHubReleaseEndpoints.IsAllowedAssetDownloadUrl("https://release-assets.githubusercontent.com/x/y"));
        Assert.IsFalse(GitHubReleaseEndpoints.IsAllowedAssetDownloadUrl("https://user:pass@github.com/x/y"));
        Assert.IsFalse(GitHubReleaseEndpoints.IsAllowedAssetDownloadUrl("https://github.com:8443/x/y"));
    }

    [TestMethod]
    public void Parser_ExtractsBilingualNotesPreview_ByLanguage_AndTruncates()
    {
        var body = "## English\n- Direct GitHub update check\n- Safer installer\n\n## 中文\n- 新增 GitHub 直连检查更新\n- 更安全的安装流程\n";
        Assert.AreEqual("Direct GitHub update check", GitHubReleaseParser.ExtractLocalizedNotesPreview(body, isEnglish: true));
        Assert.AreEqual("新增 GitHub 直连检查更新", GitHubReleaseParser.ExtractLocalizedNotesPreview(body, isEnglish: false));

        var longBody = "## English\n" + new string('a', 400) + "\n";
        var preview = GitHubReleaseParser.ExtractLocalizedNotesPreview(longBody, isEnglish: true, maxLength: 40);
        Assert.IsTrue(preview.Length <= 40, $"截断后长度应 <= 40,实际 {preview.Length}");
        StringAssert.EndsWith(preview, "…");

        Assert.AreEqual("", GitHubReleaseParser.ExtractLocalizedNotesPreview("", isEnglish: true));
        Assert.AreEqual("", GitHubReleaseParser.ExtractLocalizedNotesPreview("   ", isEnglish: false));
        Assert.AreEqual("plain first line", GitHubReleaseParser.ExtractLocalizedNotesPreview("plain first line\nsecond line", isEnglish: true));
    }

    // ===== Checksum parser =====

    [TestMethod]
    public void ChecksumParser_SupportsGnuBinaryAndBareHash_RejectsMismatch()
    {
        var hash = new string('a', 64);
        var upper = hash.ToUpperInvariant();

        Assert.IsTrue(GitHubReleaseParser.TryParseChecksumFile($"{upper}  DiskIoStats.zip\n", "DiskIoStats.zip", out var gnu));
        Assert.AreEqual(hash, gnu);

        Assert.IsTrue(GitHubReleaseParser.TryParseChecksumFile($"{hash} *DiskIoStats.zip\r\n", "DiskIoStats.zip", out var binary));
        Assert.AreEqual(hash, binary);

        Assert.IsTrue(GitHubReleaseParser.TryParseChecksumFile(hash + "\n", "DiskIoStats.zip", out var bare));
        Assert.AreEqual(hash, bare);

        var multi = $"{new string('b', 64)}  other.zip\n{hash}  DISKIOSTATS.ZIP\n";
        Assert.IsTrue(GitHubReleaseParser.TryParseChecksumFile(multi, "DiskIoStats.zip", out var matched));
        Assert.AreEqual(hash, matched);

        Assert.IsFalse(GitHubReleaseParser.TryParseChecksumFile($"{hash}  other.zip\n", "DiskIoStats.zip", out _));
        Assert.IsFalse(
            GitHubReleaseParser.TryParseChecksumFile(
                $"{hash}  other.zip\n{new string('c', 64)}  another.zip\n",
                "DiskIoStats.zip",
                out _));
        Assert.IsFalse(GitHubReleaseParser.TryParseChecksumFile(new string('a', 63), "DiskIoStats.zip", out _));
        Assert.IsFalse(GitHubReleaseParser.TryParseChecksumFile(new string('z', 64), "DiskIoStats.zip", out _));
    }

    // ===== GitHubUpdateClient: check =====

    [TestMethod]
    public async Task Client_CheckLatest_Success_SetsUnifiedHeaders_ParsesUpdate()
    {
        var handler = new StubHttpHandler
        {
            Responder = _ => TextResponse(ReleasesJson(StandardRelease("v0.10.0")))
        };
        using var client = new GitHubUpdateClient(handler, disposeHandler: false);
        var outcome = await client.CheckLatestAsync("0.9.0-beta.3", "beta", CancellationToken.None);

        Assert.IsTrue(outcome.Succeeded);
        Assert.IsTrue(outcome.HasUpdate);
        Assert.AreEqual("", outcome.ErrorCode);
        Assert.AreEqual("v0.10.0", outcome.Release!.TagName);
        StringAssert.Contains(outcome.StatusText, "0.10.0");
        Assert.AreEqual(1, handler.Requests.Count);
        Assert.AreEqual(GitHubReleaseEndpoints.ReleasesApiUrl, handler.Requests[0].Url);

        var headers = handler.Requests[0].Headers;
        StringAssert.StartsWith(headers["User-Agent"], "DiskIoStats/");
        Assert.AreEqual("application/vnd.github+json", headers["Accept"]);
        Assert.AreEqual("2022-11-28", headers["X-GitHub-Api-Version"]);
        StringAssert.Contains(headers["Cache-Control"], "no-cache");
    }

    [TestMethod]
    public async Task Client_CheckLatest_ApiUrlOverride_AllowedOnlyForApiHost()
    {
        var overrideUrl = "https://api.github.com/repos/NanokoChn/DiskIoStats/releases?per_page=5";
        var handler = new StubHttpHandler
        {
            Responder = _ => TextResponse(ReleasesJson(StandardRelease("v0.10.0")))
        };
        using var client = new GitHubUpdateClient(handler, disposeHandler: false);

        var outcome = await client.CheckLatestAsync("0.9.0", "stable", CancellationToken.None, overrideUrl);
        Assert.IsTrue(outcome.Succeeded);
        Assert.AreEqual(overrideUrl, handler.Requests[0].Url);

        var rejected = await client.CheckLatestAsync("0.9.0", "stable", CancellationToken.None, "https://evil.example/releases");
        Assert.IsFalse(rejected.Succeeded);
        Assert.AreEqual("invalid", rejected.ErrorCode);
        Assert.AreEqual(1, handler.Requests.Count, "非法 apiUrlOverride 不得发出请求");
    }

    [TestMethod]
    public async Task Client_CheckLatest_RateLimited429And403_ReturnsRateLimited()
    {
        using (var client = new GitHubUpdateClient(new StubHttpHandler
        {
            Responder = _ => new HttpResponseMessage((HttpStatusCode)429)
        }, disposeHandler: false))
        {
            var outcome = await client.CheckLatestAsync("0.9.0", "beta", CancellationToken.None);
            Assert.IsFalse(outcome.Succeeded);
            Assert.AreEqual("rate_limited", outcome.ErrorCode);
            Assert.AreEqual(L.Get("Support.GitHub.RateLimited"), outcome.StatusText);
        }

        using (var client = new GitHubUpdateClient(new StubHttpHandler
        {
            Responder = _ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
                response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
                return response;
            }
        }, disposeHandler: false))
        {
            var outcome = await client.CheckLatestAsync("0.9.0", "beta", CancellationToken.None);
            Assert.IsFalse(outcome.Succeeded);
            Assert.AreEqual("rate_limited", outcome.ErrorCode);
        }

        using (var client = new GitHubUpdateClient(new StubHttpHandler
        {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        }, disposeHandler: false))
        {
            var outcome = await client.CheckLatestAsync("0.9.0", "beta", CancellationToken.None);
            Assert.IsFalse(outcome.Succeeded);
            Assert.AreEqual("network", outcome.ErrorCode);
        }
    }

    [TestMethod]
    public async Task Client_CheckLatest_RejectsOversizeMalformedRedirectTimeoutAndCancel()
    {
        using (var client = new GitHubUpdateClient(new StubHttpHandler
        {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[GitHubReleaseEndpoints.ApiMaxBytes + 16])
            }
        }, disposeHandler: false))
        {
            Assert.AreEqual(
                "invalid",
                (await client.CheckLatestAsync("0.9.0", "beta", CancellationToken.None)).ErrorCode);
        }

        using (var client = new GitHubUpdateClient(new StubHttpHandler
        {
            Responder = _ => TextResponse("{not-json")
        }, disposeHandler: false))
        {
            Assert.AreEqual(
                "invalid",
                (await client.CheckLatestAsync("0.9.0", "beta", CancellationToken.None)).ErrorCode);
        }

        var redirectHandler = new StubHttpHandler
        {
            Responder = _ => RedirectResponse("https://evil.example/releases")
        };
        using (var client = new GitHubUpdateClient(redirectHandler, disposeHandler: false))
        {
            var outcome = await client.CheckLatestAsync("0.9.0", "beta", CancellationToken.None);
            Assert.IsFalse(outcome.Succeeded);
            Assert.AreEqual(1, redirectHandler.Requests.Count, "API 重定向不得自动跟随");
        }

        using (var client = new GitHubUpdateClient(new StubHttpHandler
        {
            Responder = _ => throw new TaskCanceledException()
        }, disposeHandler: false))
        {
            var outcome = await client.CheckLatestAsync("0.9.0", "beta", CancellationToken.None);
            Assert.IsFalse(outcome.Succeeded);
            Assert.AreEqual("network", outcome.ErrorCode);
        }

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using (var client = new GitHubUpdateClient(new StubHttpHandler
        {
            Responder = _ => throw new TaskCanceledException()
        }, disposeHandler: false))
        {
            try
            {
                await client.CheckLatestAsync("0.9.0", "beta", cts.Token);
                Assert.Fail("调用方取消应抛出 OperationCanceledException");
            }
            catch (OperationCanceledException)
            {
                // 调用方主动取消必须向上传播,而不是吞成失败结果
            }
        }
    }

    // ===== GitHubUpdateClient: download & verify =====

    [TestMethod]
    public async Task Client_DownloadAndVerify_StreamsZip_VerifiesSha256_ExtractsFlatAndWrapped()
    {
        foreach (var wrapped in new[] { false, true })
        {
            var (zip, hash) = BuildAppZip(wrapped);
            var zipUrl = ZipDownloadUrl();
            var checksumUrl = ChecksumUrl();
            var handler = new StubHttpHandler
            {
                Responder = request =>
                {
                    var url = request.RequestUri!.AbsoluteUri;
                    if (url == checksumUrl) return TextResponse($"{hash}  {ZipName}\n");
                    if (url == zipUrl) return BytesResponse(zip);
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
            };

            var release = MakeRelease(ZipName, zipUrl, checksumUrl);
            var staging = Path.Combine(_tempDir, wrapped ? "staging-wrapped" : "staging-flat");
            var progressEvents = new List<UpdateDownloadProgress>();
            var progress = new SynchronousProgress<UpdateDownloadProgress>(progressEvents.Add);

            using var client = new GitHubUpdateClient(handler, disposeHandler: false);
            var outcome = await client.DownloadAndVerifyAsync(release, staging, progress, CancellationToken.None);

            Assert.IsTrue(outcome.Succeeded, outcome.ErrorMessage);
            Assert.AreEqual("", outcome.ErrorCode);
            Assert.AreEqual(Path.GetFullPath(staging), outcome.StagingDir);
            Assert.IsNotNull(outcome.PayloadDir);
            Assert.IsTrue(File.Exists(Path.Combine(outcome.PayloadDir!, "DiskIoStats.exe")));
            Assert.AreEqual(
                "new-exe",
                File.ReadAllText(Path.Combine(outcome.PayloadDir!, "DiskIoStats.exe")));
            Assert.IsTrue(File.Exists(Path.Combine(outcome.PayloadDir!, "readme.txt")));
            Assert.IsTrue(progressEvents.Count > 0, "应上报下载进度");
            Assert.IsTrue(progressEvents.Any(p => p.BytesReceived > 0));
            if (wrapped)
            {
                StringAssert.EndsWith(outcome.PayloadDir!, "DiskIoStats-0.10.0");
            }
            Assert.IsFalse(
                Directory.EnumerateFiles(staging, "*.zip").Any(),
                "解压成功后应清理 zip 临时文件");
        }
    }

    [TestMethod]
    public async Task Client_DownloadAndVerify_RejectsChecksumMismatch_DigestConflict_MissingAndInvalidZip()
    {
        var (zip, hash) = BuildAppZip();
        var wrongHash = new string('0', 64);

        // 校验文件哈希不匹配
        var mismatchHandler = new StubHttpHandler
        {
            Responder = request => request.RequestUri!.AbsoluteUri == ChecksumUrl()
                ? TextResponse($"{wrongHash}  {ZipName}")
                : BytesResponse(zip)
        };
        using (var client = new GitHubUpdateClient(mismatchHandler, disposeHandler: false))
        {
            var staging = Path.Combine(_tempDir, "mismatch");
            var outcome = await client.DownloadAndVerifyAsync(
                MakeRelease(ZipName, ZipDownloadUrl(), ChecksumUrl()),
                staging,
                null,
                CancellationToken.None);
            Assert.IsFalse(outcome.Succeeded);
            Assert.AreEqual("checksum_mismatch", outcome.ErrorCode);
            Assert.IsFalse(
                Directory.Exists(staging) && Directory.EnumerateFiles(staging, "*.zip").Any(),
                "失败后应清理临时下载文件");
        }

        // digest 与校验文件冲突:下载 zip 前就拒绝
        var conflictHandler = new StubHttpHandler
        {
            Responder = request => request.RequestUri!.AbsoluteUri == ChecksumUrl()
                ? TextResponse($"{hash}  {ZipName}")
                : BytesResponse(zip)
        };
        using (var client = new GitHubUpdateClient(conflictHandler, disposeHandler: false))
        {
            var outcome = await client.DownloadAndVerifyAsync(
                MakeRelease(ZipName, ZipDownloadUrl(), ChecksumUrl(), digest: wrongHash),
                Path.Combine(_tempDir, "conflict"),
                null,
                CancellationToken.None);
            Assert.IsFalse(outcome.Succeeded);
            Assert.AreEqual("checksum_mismatch", outcome.ErrorCode);
            Assert.AreEqual(1, conflictHandler.Requests.Count, "冲突应在下载 zip 前拒绝");
            Assert.IsTrue(conflictHandler.Requests.All(r => r.Url != ZipDownloadUrl()));
        }

        // 仅有 digest 也应通过
        var digestOnlyHandler = new StubHttpHandler { Responder = _ => BytesResponse(zip) };
        using (var client = new GitHubUpdateClient(digestOnlyHandler, disposeHandler: false))
        {
            var outcome = await client.DownloadAndVerifyAsync(
                MakeRelease(ZipName, ZipDownloadUrl(), null, digest: hash),
                Path.Combine(_tempDir, "digest-only"),
                null,
                CancellationToken.None);
            Assert.IsTrue(outcome.Succeeded, outcome.ErrorMessage);
            Assert.AreEqual(1, digestOnlyHandler.Requests.Count);
        }

        // 缺失任何校验来源:不发起请求
        var missingHandler = new StubHttpHandler();
        using (var client = new GitHubUpdateClient(missingHandler, disposeHandler: false))
        {
            var outcome = await client.DownloadAndVerifyAsync(
                MakeRelease(ZipName, ZipDownloadUrl()),
                Path.Combine(_tempDir, "missing"),
                null,
                CancellationToken.None);
            Assert.IsFalse(outcome.Succeeded);
            Assert.AreEqual("checksum_missing", outcome.ErrorCode);
            Assert.AreEqual(0, missingHandler.Requests.Count);
        }

        // 校验文件超长:拒绝
        var oversizedChecksumHandler = new StubHttpHandler
        {
            Responder = request => request.RequestUri!.AbsoluteUri == ChecksumUrl()
                ? TextResponse(new string('x', GitHubReleaseEndpoints.ChecksumMaxBytes + 32))
                : BytesResponse(zip)
        };
        using (var client = new GitHubUpdateClient(oversizedChecksumHandler, disposeHandler: false))
        {
            var outcome = await client.DownloadAndVerifyAsync(
                MakeRelease(ZipName, ZipDownloadUrl(), ChecksumUrl()),
                Path.Combine(_tempDir, "checksum-oversize"),
                null,
                CancellationToken.None);
            Assert.IsFalse(outcome.Succeeded);
            Assert.AreEqual("checksum_missing", outcome.ErrorCode);
        }

        // 非 zip 数据:zip_invalid
        var garbage = Encoding.UTF8.GetBytes("this is not a zip archive");
        var garbageHandler = new StubHttpHandler
        {
            Responder = request => request.RequestUri!.AbsoluteUri == ChecksumUrl()
                ? TextResponse($"{Sha256Hex(garbage)}  {ZipName}")
                : BytesResponse(garbage)
        };
        using (var client = new GitHubUpdateClient(garbageHandler, disposeHandler: false))
        {
            var outcome = await client.DownloadAndVerifyAsync(
                MakeRelease(ZipName, ZipDownloadUrl(), ChecksumUrl()),
                Path.Combine(_tempDir, "garbage"),
                null,
                CancellationToken.None);
            Assert.IsFalse(outcome.Succeeded);
            Assert.AreEqual("zip_invalid", outcome.ErrorCode);
        }
    }

    [TestMethod]
    public async Task Client_DownloadAndVerify_FollowsWhitelistedRedirects_BlocksMaliciousAndExcess()
    {
        var (zip, hash) = BuildAppZip();
        var zipUrl = ZipDownloadUrl();
        var checksumUrl = ChecksumUrl();
        var objectUrl = "https://objects.githubusercontent.com/github-production-release-asset-123/" + ZipName;

        var handler = new StubHttpHandler
        {
            Responder = request =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url == checksumUrl) return TextResponse($"{hash}  {ZipName}");
                if (url == zipUrl) return RedirectResponse(objectUrl);
                if (url == objectUrl) return BytesResponse(zip);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        };
        using (var client = new GitHubUpdateClient(handler, disposeHandler: false))
        {
            var outcome = await client.DownloadAndVerifyAsync(
                MakeRelease(ZipName, zipUrl, checksumUrl),
                Path.Combine(_tempDir, "redirect-ok"),
                null,
                CancellationToken.None);
            Assert.IsTrue(outcome.Succeeded, outcome.ErrorMessage);
            Assert.IsTrue(handler.Requests.Any(r => r.Url == objectUrl));
        }

        // 相对 Location 基于当前 URI 合成绝对 URI
        var relativeHandler = new StubHttpHandler
        {
            Responder = request =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url == checksumUrl) return TextResponse($"{hash}  {ZipName}");
                if (url == zipUrl) return RedirectResponse("/NanokoChn/DiskIoStats/releases/download/v0.10.0/other-asset");
                if (url.EndsWith("/other-asset", StringComparison.Ordinal)) return BytesResponse(zip);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        };
        using (var client = new GitHubUpdateClient(relativeHandler, disposeHandler: false))
        {
            var outcome = await client.DownloadAndVerifyAsync(
                MakeRelease(ZipName, zipUrl, checksumUrl),
                Path.Combine(_tempDir, "redirect-relative"),
                null,
                CancellationToken.None);
            Assert.IsTrue(outcome.Succeeded, outcome.ErrorMessage);
        }

        // 恶意域重定向:拦截且不发出跨站请求
        var evilHandler = new StubHttpHandler
        {
            Responder = request =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url == checksumUrl) return TextResponse($"{hash}  {ZipName}");
                if (url == zipUrl) return RedirectResponse("https://evil.example/" + ZipName);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        };
        using (var client = new GitHubUpdateClient(evilHandler, disposeHandler: false))
        {
            var outcome = await client.DownloadAndVerifyAsync(
                MakeRelease(ZipName, zipUrl, checksumUrl),
                Path.Combine(_tempDir, "redirect-evil"),
                null,
                CancellationToken.None);
            Assert.IsFalse(outcome.Succeeded);
            Assert.AreEqual("redirect_blocked", outcome.ErrorCode);
            Assert.IsFalse(evilHandler.Requests.Any(r => r.Url.Contains("evil.example", StringComparison.OrdinalIgnoreCase)));
        }

        // 超过最大重定向次数
        var loopHandler = new StubHttpHandler
        {
            Responder = request =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url == checksumUrl) return TextResponse($"{hash}  {ZipName}");
                if (url == zipUrl) return RedirectResponse(zipUrl);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        };
        using (var client = new GitHubUpdateClient(loopHandler, disposeHandler: false))
        {
            var outcome = await client.DownloadAndVerifyAsync(
                MakeRelease(ZipName, zipUrl, checksumUrl),
                Path.Combine(_tempDir, "redirect-loop"),
                null,
                CancellationToken.None);
            Assert.IsFalse(outcome.Succeeded);
            Assert.AreEqual("redirect_blocked", outcome.ErrorCode);
            Assert.AreEqual(
                GitHubReleaseEndpoints.MaxRedirects + 1,
                loopHandler.Requests.Count(r => r.Url == zipUrl));
        }

        // 下载 500:download_failed
        var failHandler = new StubHttpHandler
        {
            Responder = request => request.RequestUri!.AbsoluteUri == checksumUrl
                ? TextResponse($"{hash}  {ZipName}")
                : new HttpResponseMessage(HttpStatusCode.InternalServerError)
        };
        using (var client = new GitHubUpdateClient(failHandler, disposeHandler: false))
        {
            var outcome = await client.DownloadAndVerifyAsync(
                MakeRelease(ZipName, zipUrl, checksumUrl),
                Path.Combine(_tempDir, "download-500"),
                null,
                CancellationToken.None);
            Assert.IsFalse(outcome.Succeeded);
            Assert.AreEqual("download_failed", outcome.ErrorCode);
        }
    }

    [TestMethod]
    public async Task Client_DownloadAndVerify_RejectsZipSlip_RootedPaths_Symlink_TooManyEntriesAndEmptyExe()
    {
        var checksumUrl = ChecksumUrl();

        async Task<GitHubDownloadOutcome> RunWithZip(byte[] zipBytes, string folderName)
        {
            var hash = Sha256Hex(zipBytes);
            var handler = new StubHttpHandler
            {
                Responder = request => request.RequestUri!.AbsoluteUri == checksumUrl
                    ? TextResponse($"{hash}  {ZipName}")
                    : BytesResponse(zipBytes)
            };
            using var client = new GitHubUpdateClient(handler, disposeHandler: false);
            return await client.DownloadAndVerifyAsync(
                MakeRelease(ZipName, ZipDownloadUrl(), checksumUrl),
                Path.Combine(_tempDir, folderName),
                null,
                CancellationToken.None);
        }

        var slipZip = CreateZip(
            ("DiskIoStats.exe", Encoding.UTF8.GetBytes("exe")),
            ("../evil.exe", Encoding.UTF8.GetBytes("evil")));
        var slip = await RunWithZip(slipZip, "zip-slip");
        Assert.IsFalse(slip.Succeeded);
        Assert.AreEqual("zip_invalid", slip.ErrorCode);
        Assert.IsFalse(File.Exists(Path.Combine(_tempDir, "zip-slip", "evil.exe")));

        var rootedZip = CreateZip(
            ("DiskIoStats.exe", Encoding.UTF8.GetBytes("exe")),
            ("C:\\evil.exe", Encoding.UTF8.GetBytes("evil")));
        var rooted = await RunWithZip(rootedZip, "zip-rooted");
        Assert.IsFalse(rooted.Succeeded);
        Assert.AreEqual("zip_invalid", rooted.ErrorCode);

        byte[] symlinkZip;
        using (var ms = new MemoryStream())
        {
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var exe = archive.CreateEntry("DiskIoStats.exe");
                using (var stream = exe.Open())
                {
                    stream.Write(Encoding.UTF8.GetBytes("exe"));
                }

                var link = archive.CreateEntry("link");
                link.ExternalAttributes = unchecked((int)0xA1FF0000);
                using (var stream = link.Open())
                {
                    stream.Write(Encoding.UTF8.GetBytes("target"));
                }
            }
            symlinkZip = ms.ToArray();
        }
        var symlink = await RunWithZip(symlinkZip, "zip-symlink");
        Assert.IsFalse(symlink.Succeeded);
        Assert.AreEqual("zip_invalid", symlink.ErrorCode);

        var emptyExeZip = CreateZip(("DiskIoStats.exe", Array.Empty<byte>()));
        var emptyExe = await RunWithZip(emptyExeZip, "zip-empty-exe");
        Assert.IsFalse(emptyExe.Succeeded);
        Assert.AreEqual("zip_invalid", emptyExe.ErrorCode);

        // 超过 MaxZipEntries
        using (var ms = new MemoryStream())
        {
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var exe = archive.CreateEntry("DiskIoStats.exe");
                using (var stream = exe.Open())
                {
                    stream.Write(Encoding.UTF8.GetBytes("exe"));
                }
                for (var i = 0; i < GitHubReleaseEndpoints.MaxZipEntries; i++)
                {
                    archive.CreateEntry($"f{i}.txt");
                }
            }
            var tooManyEntries = await RunWithZip(ms.ToArray(), "zip-too-many");
            Assert.IsFalse(tooManyEntries.Succeeded);
            Assert.AreEqual("zip_invalid", tooManyEntries.ErrorCode);
        }

        // 缺少 DiskIoStats.exe
        var noExeZip = CreateZip(("readme.txt", Encoding.UTF8.GetBytes("hi")));
        var noExe = await RunWithZip(noExeZip, "zip-no-exe");
        Assert.IsFalse(noExe.Succeeded);
        Assert.AreEqual("zip_invalid", noExe.ErrorCode);
    }

    [TestMethod]
    public async Task Client_DownloadAndVerify_UnixSetGidIsNotReparsePoint_ButWindowsReparsePointIsRejected()
    {
        var checksumUrl = ChecksumUrl();

        byte[] BuildZipWithAttributes(int externalAttributes)
        {
            using var ms = new MemoryStream();
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var exe = archive.CreateEntry("DiskIoStats.exe");
                using (var stream = exe.Open())
                {
                    stream.Write(Encoding.UTF8.GetBytes("exe"));
                }

                var regular = archive.CreateEntry("readme.txt");
                regular.ExternalAttributes = externalAttributes;
                using (var stream = regular.Open())
                {
                    stream.Write(Encoding.UTF8.GetBytes("hi"));
                }
            }
            return ms.ToArray();
        }

        async Task<GitHubDownloadOutcome> RunWithAttributes(int attributes, string folderName)
        {
            var zipBytes = BuildZipWithAttributes(attributes);
            var hash = Sha256Hex(zipBytes);
            var handler = new StubHttpHandler
            {
                Responder = request => request.RequestUri!.AbsoluteUri == checksumUrl
                    ? TextResponse($"{hash}  {ZipName}")
                    : BytesResponse(zipBytes)
            };
            using var client = new GitHubUpdateClient(handler, disposeHandler: false);
            return await client.DownloadAndVerifyAsync(
                MakeRelease(ZipName, ZipDownloadUrl(), checksumUrl),
                Path.Combine(_tempDir, folderName),
                null,
                CancellationToken.None);
        }

        // 高字 0x0400 是 Unix S_ISGID,不是 Windows ReparsePoint,不应误判为非法归档
        var setgid = await RunWithAttributes(unchecked((int)0x0400_0000), "zip-unix-setgid");
        Assert.IsTrue(setgid.Succeeded, $"Unix setgid 不应被误判为 ReparsePoint: {setgid.ErrorCode}");

        // 低字 0x0400 是 Windows FILE_ATTRIBUTE_REPARSE_POINT,必须拒绝
        var reparse = await RunWithAttributes(0x0400, "zip-windows-reparse");
        Assert.IsFalse(reparse.Succeeded);
        Assert.AreEqual("zip_invalid", reparse.ErrorCode);
    }

    // ===== UpdateInstallEligibility =====

    [TestMethod]
    public void Eligibility_ChecksWritableDirectory_AndDiskSpace()
    {
        var appDir = Path.Combine(_tempDir, "app-ok");
        Directory.CreateDirectory(appDir);

        Assert.IsTrue(UpdateInstallEligibility.CanApplyInPlace(appDir, 1024, out var code, out var message), message);
        Assert.AreEqual("", code);
        Assert.AreEqual("", message);
        Assert.AreEqual(
            0,
            Directory.GetFiles(appDir, ".diskiostats-write-test-*").Length,
            "可写性探测文件必须清理");

        var missing = Path.Combine(_tempDir, "does-not-exist");
        Assert.IsFalse(UpdateInstallEligibility.CanApplyInPlace(missing, 1024, out code, out message));
        Assert.AreEqual(UpdateInstallEligibility.ErrorNotWritable, code);
        Assert.IsFalse(string.IsNullOrWhiteSpace(message));

        Assert.IsFalse(UpdateInstallEligibility.CanApplyInPlace("", 1024, out code, out _));
        Assert.AreEqual(UpdateInstallEligibility.ErrorNotWritable, code);
        Assert.IsFalse(UpdateInstallEligibility.CanApplyInPlace(null, 1024, out code, out _));
        Assert.AreEqual(UpdateInstallEligibility.ErrorNotWritable, code);

        Assert.IsFalse(UpdateInstallEligibility.CanApplyInPlace(appDir, long.MaxValue, out code, out _));
        Assert.AreEqual(UpdateInstallEligibility.ErrorInsufficientSpace, code);
    }

    // ===== UpdateApplyScriptBuilder =====

    [TestMethod]
    public void ApplyScript_IsPureAscii_AndReadsAllPathsFromPlanJson()
    {
        var script = UpdateApplyScriptBuilder.BuildScriptContent();
        Assert.IsTrue(script.Length > 200);
        Assert.IsTrue(script.All(ch => ch <= 0x7F), "脚本必须为纯 ASCII");
        StringAssert.Contains(script, "param([Parameter(Mandatory=$true)][string]$PlanPath)");
        StringAssert.Contains(script, "ConvertFrom-Json");
        StringAssert.Contains(script, "ReadAllText($PlanPath");

        var plan = new UpdateApplyPlan(
            1,
            @"C:\app",
            @"C:\payload",
            @"C:\backup",
            @"C:\app\DiskIoStats.exe",
            "DiskIoStats.exe",
            @"C:\log.txt",
            @"C:\staging");
        Assert.AreEqual(script, plan.BuildScriptContent());
    }

    [TestMethod]
    public void Installer_ResolvePowerShellPath_PrefersSystemWindowsPowerShell()
    {
        var path = UpdateInstaller.ResolvePowerShellPath();
        Assert.IsTrue(
            path == "powershell.exe" || File.Exists(path),
            $"解析到的 PowerShell 路径不存在:{path}");
    }

    [TestMethod]
    public async Task ApplyScript_NormalOverwrite_ReplacesFiles_CleansBackupPayloadAndStaging()
    {
        var root = Path.Combine(_tempDir, "normal");
        var appDir = Path.Combine(root, "app");
        var stagingDir = Path.Combine(root, "staging");
        // P2R-H2:与生产布局一致,backup/payload 位于 stagingDir 之下,才允许被安全删除
        var payloadDir = Path.Combine(stagingDir, "payload");
        var backupDir = Path.Combine(stagingDir, "backup");
        var logPath = Path.Combine(root, "update.log");
        Directory.CreateDirectory(Path.Combine(appDir, "old-sub"));
        Directory.CreateDirectory(Path.Combine(payloadDir, "old-sub"));

        File.WriteAllText(Path.Combine(appDir, "DiskIoStats.exe"), "old-exe");
        File.WriteAllText(Path.Combine(appDir, "old.txt"), "old-content");
        File.WriteAllText(Path.Combine(appDir, "keep.txt"), "keep-content");
        File.WriteAllText(Path.Combine(appDir, "old-sub", "nested.txt"), "old-nested");

        File.WriteAllText(Path.Combine(payloadDir, "DiskIoStats.exe"), "new-exe");
        File.WriteAllText(Path.Combine(payloadDir, "old.txt"), "new-content");
        File.WriteAllText(Path.Combine(payloadDir, "old-sub", "nested.txt"), "new-nested");
        File.WriteAllText(Path.Combine(payloadDir, "added.txt"), "added");

        using var parent = StartShortLivedParent(300);
        var plan = new UpdateApplyPlan(
            parent.Id,
            appDir,
            payloadDir,
            backupDir,
            Path.Combine(appDir, "DiskIoStats.exe"),
            "DiskIoStats.exe",
            logPath,
            stagingDir,
            WaitTimeoutSeconds: 30,
            SkipRelaunch: true);

        var result = await RunApplyScriptAsync(plan, root);
        Assert.AreEqual(
            0,
            result.ExitCode,
            $"stdout={result.StdOut}\nstderr={result.StdErr}\nlog={(File.Exists(logPath) ? File.ReadAllText(logPath) : "<none>")}");

        Assert.AreEqual("new-exe", File.ReadAllText(Path.Combine(appDir, "DiskIoStats.exe")));
        Assert.AreEqual("new-content", File.ReadAllText(Path.Combine(appDir, "old.txt")));
        Assert.AreEqual("new-nested", File.ReadAllText(Path.Combine(appDir, "old-sub", "nested.txt")));
        Assert.AreEqual("added", File.ReadAllText(Path.Combine(appDir, "added.txt")));
        Assert.AreEqual("keep-content", File.ReadAllText(Path.Combine(appDir, "keep.txt")));
        Assert.IsFalse(Directory.Exists(backupDir), "成功后应清理 backup 目录");
        Assert.IsFalse(Directory.Exists(payloadDir), "成功后应清理 payload 目录");
        Assert.IsFalse(Directory.Exists(stagingDir), "成功后应清理 staging 目录");
        Assert.IsTrue(File.Exists(logPath));
    }

    [TestMethod]
    public async Task ApplyScript_MissingPayloadExe_ExitsNonZero_AndLeavesAppDirUntouched()
    {
        var root = Path.Combine(_tempDir, "missing-exe");
        var appDir = Path.Combine(root, "app");
        var payloadDir = Path.Combine(root, "payload");
        var backupDir = Path.Combine(root, "backup");
        var stagingDir = Path.Combine(root, "staging");
        var logPath = Path.Combine(root, "update.log");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(payloadDir);
        File.WriteAllText(Path.Combine(appDir, "DiskIoStats.exe"), "old-exe");
        File.WriteAllText(Path.Combine(appDir, "old.txt"), "old-content");
        File.WriteAllText(Path.Combine(payloadDir, "old.txt"), "new-content");

        using var parent = StartShortLivedParent(10);
        parent.WaitForExit();
        var plan = new UpdateApplyPlan(
            parent.Id,
            appDir,
            payloadDir,
            backupDir,
            Path.Combine(appDir, "DiskIoStats.exe"),
            "DiskIoStats.exe",
            logPath,
            stagingDir,
            WaitTimeoutSeconds: 5,
            SkipRelaunch: true);

        var result = await RunApplyScriptAsync(plan, root);
        Assert.AreNotEqual(0, result.ExitCode);
        Assert.AreEqual("old-exe", File.ReadAllText(Path.Combine(appDir, "DiskIoStats.exe")));
        Assert.AreEqual("old-content", File.ReadAllText(Path.Combine(appDir, "old.txt")));
        Assert.IsFalse(Directory.Exists(backupDir), "校验失败不应创建 backup");
        Assert.IsTrue(File.Exists(logPath));
    }

    [TestMethod]
    public async Task ApplyScript_OverwriteFailure_RollsBackAndReturnsNonZero()
    {
        var root = Path.Combine(_tempDir, "rollback");
        var appDir = Path.Combine(root, "app");
        var stagingDir = Path.Combine(root, "staging");
        // P2R-H2:与生产布局一致,backup/payload 位于 stagingDir 之下,才允许被安全删除
        var payloadDir = Path.Combine(stagingDir, "payload");
        var backupDir = Path.Combine(stagingDir, "backup");
        var logPath = Path.Combine(root, "update.log");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(payloadDir);

        File.WriteAllText(Path.Combine(appDir, "DiskIoStats.exe"), "old-exe");
        File.WriteAllText(Path.Combine(appDir, "old.txt"), "orig-old");
        File.WriteAllText(Path.Combine(appDir, "blocker"), "orig-blocker");

        File.WriteAllText(Path.Combine(payloadDir, "DiskIoStats.exe"), "new-exe");
        File.WriteAllText(Path.Combine(payloadDir, "old.txt"), "new-old");
        File.WriteAllText(Path.Combine(payloadDir, "added.txt"), "new-added");
        Directory.CreateDirectory(Path.Combine(payloadDir, "blocker"));
        File.WriteAllText(Path.Combine(payloadDir, "blocker", "child.txt"), "new-child");

        using var parent = StartShortLivedParent(10);
        parent.WaitForExit();
        var plan = new UpdateApplyPlan(
            parent.Id,
            appDir,
            payloadDir,
            backupDir,
            Path.Combine(appDir, "DiskIoStats.exe"),
            "DiskIoStats.exe",
            logPath,
            stagingDir,
            WaitTimeoutSeconds: 5,
            SkipRelaunch: true);

        var result = await RunApplyScriptAsync(plan, root);
        Assert.AreEqual(60, result.ExitCode, "覆盖失败回滚应返回 60");
        Assert.AreEqual("old-exe", File.ReadAllText(Path.Combine(appDir, "DiskIoStats.exe")));
        Assert.AreEqual("orig-old", File.ReadAllText(Path.Combine(appDir, "old.txt")));
        Assert.AreEqual("orig-blocker", File.ReadAllText(Path.Combine(appDir, "blocker")));
        Assert.IsFalse(
            File.Exists(Path.Combine(appDir, "added.txt")),
            "回滚应删除部分覆盖时新增的文件");
        Assert.IsFalse(Directory.Exists(backupDir), "回滚后应清理 backup 目录");
        Assert.IsFalse(Directory.Exists(payloadDir), "回滚后应清理 payload 目录");
        Assert.IsTrue(File.Exists(logPath));
        var log = File.ReadAllText(logPath);
        StringAssert.Contains(log, "Overwrite failed");
    }

    /// <summary>
    /// P2R-H2 回归:覆盖失败后回滚期间存在单文件复制失败(只读目标文件)时,
    /// 必须返回 60 且保留 backupDir 供人工恢复;仅全量回滚成功时才清理 backupDir。
    /// </summary>
    [TestMethod]
    public async Task ApplyScript_RollbackPartialFailure_Exit60_AndPreservesBackupForRecovery()
    {
        var script = UpdateApplyScriptBuilder.BuildScriptContent();
        StringAssert.Contains(script, "function Test-SafeSubdirForDelete");
        StringAssert.Contains(script, "function Remove-SafeSubdir");

        var root = Path.Combine(_tempDir, "rollback-partial");
        var appDir = Path.Combine(root, "app");
        var stagingDir = Path.Combine(root, "staging");
        var payloadDir = Path.Combine(stagingDir, "payload");
        var backupDir = Path.Combine(stagingDir, "backup");
        var logPath = Path.Combine(root, "update.log");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(payloadDir);

        File.WriteAllText(Path.Combine(appDir, "DiskIoStats.exe"), "old-exe");
        File.WriteAllText(Path.Combine(appDir, "old.txt"), "orig-old");
        File.WriteAllText(Path.Combine(appDir, "blocker"), "orig-blocker");
        // 只读目标文件:回滚 Copy-Tree -ContinueOnError $true 无法覆盖它,模拟单文件回滚失败
        var lockedPath = Path.Combine(appDir, "locked.txt");
        File.WriteAllText(lockedPath, "orig-locked");
        File.SetAttributes(lockedPath, FileAttributes.ReadOnly);

        File.WriteAllText(Path.Combine(payloadDir, "DiskIoStats.exe"), "new-exe");
        File.WriteAllText(Path.Combine(payloadDir, "old.txt"), "new-old");
        Directory.CreateDirectory(Path.Combine(payloadDir, "blocker"));
        File.WriteAllText(Path.Combine(payloadDir, "blocker", "child.txt"), "new-child");

        try
        {
            using var parent = StartShortLivedParent(10);
            parent.WaitForExit();
            var plan = new UpdateApplyPlan(
                parent.Id,
                appDir,
                payloadDir,
                backupDir,
                Path.Combine(appDir, "DiskIoStats.exe"),
                "DiskIoStats.exe",
                logPath,
                stagingDir,
                WaitTimeoutSeconds: 5,
                SkipRelaunch: true);

            var result = await RunApplyScriptAsync(plan, root);

            Assert.AreEqual(
                60,
                result.ExitCode,
                $"stdout={result.StdOut}\nstderr={result.StdErr}\nlog={(File.Exists(logPath) ? File.ReadAllText(logPath) : "<none>")}");
            Assert.AreEqual("orig-locked", File.ReadAllText(lockedPath));
            Assert.AreEqual("old-exe", File.ReadAllText(Path.Combine(appDir, "DiskIoStats.exe")));
            Assert.IsTrue(Directory.Exists(backupDir), "回滚存在单文件失败时 backupDir 必须保留供人工恢复");
            Assert.IsTrue(File.Exists(Path.Combine(backupDir, "locked.txt")), "backup 中应保留原始文件");
            Assert.IsFalse(Directory.Exists(payloadDir), "回滚后仍应清理已下载 payload");
            var log = File.ReadAllText(logPath);
            StringAssert.Contains(log, "Overwrite failed");
            StringAssert.Contains(log, "backup kept at", "日志应记录保留 backup 路径");
        }
        finally
        {
            // 清理只读属性,避免临时目录删除失败
            try
            {
                foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
            }
            catch
            {
                // 清理失败不影响断言结论
            }
        }
    }

    [TestMethod]
    public async Task ApplyScript_ParentWaitTimeout_ExitsNonZero_WithoutTouchingAppDir()
    {
        var root = Path.Combine(_tempDir, "timeout");
        var appDir = Path.Combine(root, "app");
        var payloadDir = Path.Combine(root, "payload");
        var backupDir = Path.Combine(root, "backup");
        var stagingDir = Path.Combine(root, "staging");
        var logPath = Path.Combine(root, "update.log");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(payloadDir);
        File.WriteAllText(Path.Combine(appDir, "DiskIoStats.exe"), "old-exe");
        File.WriteAllText(Path.Combine(appDir, "old.txt"), "old-content");
        File.WriteAllText(Path.Combine(payloadDir, "DiskIoStats.exe"), "new-exe");
        File.WriteAllText(Path.Combine(payloadDir, "old.txt"), "new-content");

        var plan = new UpdateApplyPlan(
            Process.GetCurrentProcess().Id,
            appDir,
            payloadDir,
            backupDir,
            Path.Combine(appDir, "DiskIoStats.exe"),
            "DiskIoStats.exe",
            logPath,
            stagingDir,
            WaitTimeoutSeconds: 1,
            SkipRelaunch: true);

        var stopwatch = Stopwatch.StartNew();
        var result = await RunApplyScriptAsync(plan, root);
        stopwatch.Stop();

        Assert.AreNotEqual(0, result.ExitCode);
        Assert.IsTrue(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(800), "应等待父进程超时");
        Assert.AreEqual("old-exe", File.ReadAllText(Path.Combine(appDir, "DiskIoStats.exe")));
        Assert.AreEqual("old-content", File.ReadAllText(Path.Combine(appDir, "old.txt")));
        Assert.IsFalse(Directory.Exists(backupDir));
        var log = File.ReadAllText(logPath);
        StringAssert.Contains(log, "did not exit");
    }

    // ===== GitHubUpdateCoordinator =====

    [TestMethod]
    public async Task Coordinator_AutomaticCooldown_ManualAlwaysRuns_AndNotifyOncePerTag()
    {
        var now = DateTimeOffset.Parse("2026-12-22T00:00:00Z");
        var calls = 0;
        var handler = new StubHttpHandler
        {
            Responder = _ =>
            {
                calls++;
                return TextResponse(ReleasesJson(StandardRelease(
                    "v0.10.0",
                    body: "## English\nDirect GitHub update check\n\n## 中文\n新增直连检查更新\n")));
            }
        };
        var logs = new List<string>();
        var notifications = new List<(string Text, GitHubReleaseInfo Release)>();
        using var coordinator = new GitHubUpdateCoordinator(
            () => new GitHubUpdateClient(handler, disposeHandler: false),
            logs.Add,
            (text, release) => notifications.Add((text, release)),
            () => now,
            () => "0.9.0-beta.3",
            () => "beta");

        var first = await coordinator.CheckAsync(true, true, CancellationToken.None);
        Assert.IsTrue(first.Succeeded);
        Assert.IsTrue(first.HasUpdate);
        Assert.AreEqual(1, calls);
        Assert.AreEqual(1, notifications.Count);
        Assert.AreEqual("v0.10.0", notifications[0].Release.TagName);
        StringAssert.Contains(notifications[0].Text, "0.9.0-beta.3");
        StringAssert.Contains(notifications[0].Text, "0.10.0");
        Assert.AreEqual(1, logs.Count);

        var state = SupportStateStore.Load();
        Assert.AreEqual("v0.10.0", state.LastGitHubNotifiedTag);
        Assert.IsFalse(string.IsNullOrWhiteSpace(state.LastGitHubUpdateCheckUtc));
        Assert.AreEqual(0, state.GitHubFailedUpdateStreak);
        Assert.IsNull(state.LastSuccessfulUpdateCheckUtc, "GitHub 账本必须独立于 Origin 账本");
        Assert.AreEqual(0, state.LastNotifiedBuild);

        var skipped = await coordinator.CheckAsync(true, true, CancellationToken.None);
        Assert.IsTrue(skipped.WasSkipped);
        Assert.IsFalse(skipped.Succeeded);
        Assert.AreEqual("skipped", skipped.ErrorCode);
        Assert.AreEqual(L.Get("Support.GitHub.Skipped"), skipped.StatusText);
        Assert.AreEqual(1, calls, "成功冷却期内自动检查不得再发 HTTP");

        var manual = await coordinator.CheckAsync(false, true, CancellationToken.None);
        Assert.IsTrue(manual.Succeeded);
        Assert.AreEqual(2, calls, "手动检查不受冷却限制");
        Assert.AreEqual(1, notifications.Count, "手动检查不触发自动通知");

        now = now.AddHours(25);
        var later = await coordinator.CheckAsync(true, true, CancellationToken.None);
        Assert.IsTrue(later.Succeeded);
        Assert.IsTrue(later.HasUpdate);
        Assert.AreEqual(3, calls);
        Assert.AreEqual(1, notifications.Count, "同一 TagName 不得重复通知");

        handler.Responder = _ =>
        {
            calls++;
            return TextResponse(ReleasesJson(StandardRelease("v0.11.0")));
        };
        now = now.AddHours(25);
        var newer = await coordinator.CheckAsync(true, true, CancellationToken.None);
        Assert.IsTrue(newer.Succeeded);
        Assert.AreEqual(4, calls);
        Assert.AreEqual(2, notifications.Count);
        Assert.AreEqual("v0.11.0", notifications[^1].Release.TagName);
        Assert.AreEqual("v0.11.0", SupportStateStore.Load().LastGitHubNotifiedTag);
    }

    [TestMethod]
    public async Task Coordinator_FailureBackoff_IndependentLedger_ManualBypass_StartupDisabled()
    {
        var now = DateTimeOffset.Parse("2026-12-22T00:00:00Z");
        var calls = 0;
        var handler = new StubHttpHandler
        {
            Responder = _ =>
            {
                calls++;
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }
        };
        using var coordinator = new GitHubUpdateCoordinator(
            () => new GitHubUpdateClient(handler, disposeHandler: false),
            _ => { },
            clock: () => now,
            currentVersionProvider: () => "0.9.0-beta.3",
            channelProvider: () => "beta");

        var disabled = await coordinator.CheckAsync(true, false, CancellationToken.None);
        Assert.IsTrue(disabled.WasSkipped);
        Assert.AreEqual(0, calls, "启动检查关闭时自动路径不得发 HTTP");

        var first = await coordinator.CheckAsync(true, true, CancellationToken.None);
        Assert.IsFalse(first.Succeeded);
        Assert.AreEqual("network", first.ErrorCode);
        Assert.AreEqual(1, calls);

        var state = SupportStateStore.Load();
        Assert.AreEqual(1, state.GitHubFailedUpdateStreak);
        Assert.IsFalse(string.IsNullOrWhiteSpace(state.LastGitHubFailedUpdateCheckUtc));
        Assert.AreEqual(0, state.FailedUpdateStreak, "Origin 失败账本必须保持独立");
        Assert.IsNull(state.LastFailedUpdateCheckUtc);
        Assert.IsNull(state.LastSuccessfulUpdateCheckUtc);

        var skipped = await coordinator.CheckAsync(true, true, CancellationToken.None);
        Assert.IsTrue(skipped.WasSkipped);
        Assert.AreEqual(1, calls, "失败退避期内自动检查应跳过");

        var manual = await coordinator.CheckAsync(false, true, CancellationToken.None);
        Assert.IsFalse(manual.Succeeded);
        Assert.IsTrue(manual.ErrorCode == "network");
        Assert.AreEqual(2, calls, "手动检查不受失败退避限制");
        Assert.AreEqual(2, SupportStateStore.Load().GitHubFailedUpdateStreak);

        now = now.AddHours(5);
        var afterBackoff = await coordinator.CheckAsync(true, true, CancellationToken.None);
        Assert.IsFalse(afterBackoff.WasSkipped);
        Assert.AreEqual(3, calls);
    }

    // ===== Settings / state =====

    [TestMethod]
    public void AppSettings_CheckGitHubUpdatesOnStartup_DefaultsFalse_AndCloneCopies()
    {
        var settings = new AppSettings();
        Assert.IsFalse(settings.CheckGitHubUpdatesOnStartup, "默认必须为 false,确保零未授权出站请求");

        settings.CheckGitHubUpdatesOnStartup = true;
        var clone = settings.Clone();
        Assert.IsTrue(clone.CheckGitHubUpdatesOnStartup, "Clone 必须复制 CheckGitHubUpdatesOnStartup");

        clone.CheckGitHubUpdatesOnStartup = false;
        Assert.IsTrue(settings.CheckGitHubUpdatesOnStartup, "修改副本不得影响原对象");
    }

    [TestMethod]
    public void SupportState_Clone_CopiesGitHubLedgerFields()
    {
        var state = new SupportState
        {
            LastGitHubUpdateCheckUtc = "2026-12-22T00:00:00Z",
            LastGitHubFailedUpdateCheckUtc = "2026-12-21T00:00:00Z",
            GitHubFailedUpdateStreak = 2,
            LastGitHubNotifiedTag = "v0.10.0"
        };

        var clone = state.Clone();
        Assert.AreEqual(state.LastGitHubUpdateCheckUtc, clone.LastGitHubUpdateCheckUtc);
        Assert.AreEqual(state.LastGitHubFailedUpdateCheckUtc, clone.LastGitHubFailedUpdateCheckUtc);
        Assert.AreEqual(state.GitHubFailedUpdateStreak, clone.GitHubFailedUpdateStreak);
        Assert.AreEqual(state.LastGitHubNotifiedTag, clone.LastGitHubNotifiedTag);
    }

    // ===== Task B: 退出钩子 / UI 接线 / 安全加固回归 =====

    [TestMethod]
    public void App_RequestExitForUpdate_DoesNotExitWhenLauncherFails()
    {
        var exitCalls = 0;

        Assert.IsFalse(App.RequestExitForUpdate(() => false, () => exitCalls++));
        Assert.AreEqual(0, exitCalls, "launchUpdater 返回 false 时不得退出应用");

        Assert.IsFalse(App.RequestExitForUpdate(
            () => throw new InvalidOperationException("launch failed"),
            () => exitCalls++));
        Assert.AreEqual(0, exitCalls, "launchUpdater 抛异常时不得退出应用");
    }

    [TestMethod]
    public void App_RequestExitForUpdate_ExitsOnceWhenLauncherSucceeds()
    {
        var launchCalls = 0;
        var exitCalls = 0;

        var result = App.RequestExitForUpdate(
            () =>
            {
                launchCalls++;
                return true;
            },
            () => exitCalls++);

        Assert.IsTrue(result);
        Assert.AreEqual(1, launchCalls);
        Assert.AreEqual(1, exitCalls, "launchUpdater 成功后应调用一次退出动作");
    }

    [TestMethod]
    public void SettingsWindow_AboutCard_ExposesGitHubControlsWithoutOrigin()
    {
        var xaml = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "SettingsWindow.xaml"));
        foreach (var marker in new[]
                 {
                     "AboutGitHubPanel",
                     "CheckGitHubUpdatesOnStartupCheckBox",
                     "CheckGitHubUpdatesButton",
                     "OpenReleasePageButton",
                     "DownloadAndInstallButton",
                     "UpdateDownloadProgressBar"
                 })
        {
            Assert.IsTrue(xaml.Contains(marker, StringComparison.Ordinal), $"SettingsWindow.xaml 应包含 {marker}");
        }

        var settingsCode = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "SettingsWindow.xaml.cs"));
        Assert.IsTrue(
            settingsCode.Contains("AboutGitHubPanel.Visibility = Visibility.Visible", StringComparison.Ordinal),
            "AboutGitHubPanel 应始终可见,不依赖 HasNetworkOrigin");

        var mainCode = File.ReadAllText(FindRepoFile("src", "DiskIoStats", "Views", "MainWindow.xaml.cs"));
        var start = mainCode.IndexOf("private void StartStartupGitHubUpdateCheck", StringComparison.Ordinal);
        Assert.IsTrue(start >= 0, "MainWindow.xaml.cs 应包含 StartStartupGitHubUpdateCheck");
        var end = mainCode.IndexOf("private static bool IsSameApplicationRule", start, StringComparison.Ordinal);
        Assert.IsTrue(end > start, "应能定位 StartStartupGitHubUpdateCheck 方法边界");
        var method = mainCode.Substring(start, end - start);
        Assert.IsTrue(
            method.Contains("if (!_viewModel.CreateSettingsSnapshot().CheckGitHubUpdatesOnStartup)", StringComparison.Ordinal),
            "启动检查必须严格受 CheckGitHubUpdatesOnStartup 门控");
        Assert.IsTrue(
            method.Contains("startupCheckEnabled: true", StringComparison.Ordinal),
            "门控通过后启动检查才向 coordinator 传入 startupCheckEnabled: true");
    }

    [TestMethod]
    public void UpdateApplyScriptBuilder_IncludesCimFallbackForElevatedTraceHost()
    {
        var script = UpdateApplyScriptBuilder.BuildScriptContent();
        StringAssert.Contains(script, "Get-CimInstance Win32_Process");
        StringAssert.Contains(script, "ExecutablePath");
        Assert.IsTrue(script.All(ch => ch <= 127), "脚本必须保持纯 ASCII");
    }

    [TestMethod]
    public void UpdateApplyScriptBuilder_ConservativelyWaitsUnreadableTraceHost_AndRelaunchesOnFailure()
    {
        var script = UpdateApplyScriptBuilder.BuildScriptContent();
        Assert.IsTrue(script.All(ch => ch <= 127), "脚本必须保持纯 ASCII");

        // H-4: 失败分支重拉原程序的辅助函数(保留 skipRelaunch 语义)
        StringAssert.Contains(script, "function Try-RelaunchOriginal");
        StringAssert.Contains(script, "if ($skipRelaunch) { return }");
        StringAssert.Contains(script, "[System.IO.File]::Exists($exePath)");
        StringAssert.Contains(script, "Start-Process -FilePath $exePath -WorkingDirectory $appDir | Out-Null");

        // H-4: 路径为空/不可读(典型为提权 TraceHost)时保守加入 $alive,而不是首轮即 break
        StringAssert.Contains(script, "elseif ([string]::IsNullOrWhiteSpace($procPath)) {");
        StringAssert.Contains(script, "$traceDeadline = (Get-Date).AddSeconds(10)");

        // H-4: 前置失败分支在退出前重拉原程序,退出码保持不变
        foreach (var exitCode in new[] { 30, 40, 41, 42, 50, 90 })
        {
            var exitIndex = script.IndexOf("exit " + exitCode, StringComparison.Ordinal);
            Assert.IsTrue(exitIndex >= 0, $"脚本应保留 exit {exitCode} 分支");
            var windowStart = Math.Max(0, exitIndex - 300);
            var preceding = script.Substring(windowStart, exitIndex - windowStart);
            Assert.IsTrue(
                preceding.Contains("Try-RelaunchOriginal", StringComparison.Ordinal),
                $"exit {exitCode} 前应调用 Try-RelaunchOriginal");
        }
    }

    [DataTestMethod]
    [DataRow("app-missing", 40)]
    [DataRow("payload-missing", 41)]
    [DataRow("payload-exe-missing", 42)]
    public async Task ApplyScript_PreApplyFailure_ExitsNonZero_AndLeavesAppDirUntouched(string scenario, int expectedExitCode)
    {
        var root = Path.Combine(_tempDir, "pre-" + scenario);
        var appDir = Path.Combine(root, "app");
        var payloadDir = Path.Combine(root, "payload");
        var backupDir = Path.Combine(root, "backup");
        var stagingDir = Path.Combine(root, "staging");
        var logPath = Path.Combine(root, "update.log");
        var exePath = Path.Combine(appDir, "DiskIoStats.exe");

        if (scenario != "app-missing")
        {
            Directory.CreateDirectory(appDir);
            File.WriteAllText(exePath, "old-exe");
            File.WriteAllText(Path.Combine(appDir, "old.txt"), "old-content");
        }
        if (scenario == "payload-exe-missing")
        {
            Directory.CreateDirectory(payloadDir);
            File.WriteAllText(Path.Combine(payloadDir, "other.txt"), "new-content");
        }

        using var parent = StartShortLivedParent(10);
        parent.WaitForExit();
        var plan = new UpdateApplyPlan(
            parent.Id,
            appDir,
            payloadDir,
            backupDir,
            exePath,
            "DiskIoStats.exe",
            logPath,
            stagingDir,
            WaitTimeoutSeconds: 5,
            SkipRelaunch: true);

        var result = await RunApplyScriptAsync(plan, root);

        Assert.AreEqual(
            expectedExitCode,
            result.ExitCode,
            $"stdout={result.StdOut}\nstderr={result.StdErr}\nlog={(File.Exists(logPath) ? File.ReadAllText(logPath) : "<none>")}");
        Assert.IsFalse(Directory.Exists(backupDir), "前置失败不应创建 backup");
        if (scenario != "app-missing")
        {
            Assert.AreEqual("old-exe", File.ReadAllText(exePath));
            Assert.AreEqual("old-content", File.ReadAllText(Path.Combine(appDir, "old.txt")));
        }
        if (scenario == "payload-exe-missing")
        {
            Assert.AreEqual("new-content", File.ReadAllText(Path.Combine(payloadDir, "other.txt")));
        }
        Assert.IsTrue(File.Exists(logPath), "前置失败应写入日志");
    }

    [TestMethod]
    public async Task ApplyScript_PreApplyFailure_WithoutSkipRelaunch_RelaunchesOriginalExecutable()
    {
        var root = Path.Combine(_tempDir, "relaunch");
        var appDir = Path.Combine(root, "app");
        var payloadDir = Path.Combine(root, "payload-missing");
        var backupDir = Path.Combine(root, "backup");
        var stagingDir = Path.Combine(root, "staging");
        var logPath = Path.Combine(root, "update.log");
        var exePath = Path.Combine(appDir, "DiskIoStats.exe");
        Directory.CreateDirectory(appDir);

        // R-H6: 端到端验证 Try-RelaunchOriginal —— 用系统自带 whoami.exe 作为占位原程序,
        // 立即退出、无副作用,无需额外编译可执行文件。
        var whoami = Path.Combine(Environment.SystemDirectory, "whoami.exe");
        Assert.IsTrue(File.Exists(whoami), $"找不到系统 whoami.exe: {whoami}");
        File.Copy(whoami, exePath);

        using var parent = StartShortLivedParent(10);
        parent.WaitForExit();
        var plan = new UpdateApplyPlan(
            parent.Id,
            appDir,
            payloadDir,
            backupDir,
            exePath,
            "DiskIoStats.exe",
            logPath,
            stagingDir,
            WaitTimeoutSeconds: 5,
            SkipRelaunch: false);

        var result = await RunApplyScriptAsync(plan, root);

        Assert.AreEqual(
            41,
            result.ExitCode,
            $"stdout={result.StdOut}\nstderr={result.StdErr}\nlog={(File.Exists(logPath) ? File.ReadAllText(logPath) : "<none>")}");
        Assert.IsTrue(File.Exists(logPath), "前置失败应写入日志");
        var log = File.ReadAllText(logPath);
        StringAssert.Contains(log, "Payload directory missing");
        StringAssert.Contains(log, "Relaunched original executable: " + exePath,
            "SkipRelaunch=false 时前置失败分支必须真实调用 Try-RelaunchOriginal");
        Assert.IsFalse(Directory.Exists(backupDir), "前置失败不应创建 backup");
    }

    [TestMethod]
    public async Task UpdateApplyScriptBuilder_TestProcessAlive_TreatsUnreadableHasExitedAsAlive()
    {
        var script = UpdateApplyScriptBuilder.BuildScriptContent();
        var start = script.IndexOf("function Test-ProcessAlive", StringComparison.Ordinal);
        Assert.IsTrue(start >= 0, "脚本应包含 Test-ProcessAlive 函数");
        var end = script.IndexOf("\n}\n", start, StringComparison.Ordinal);
        Assert.IsTrue(end > start, "应能定位 Test-ProcessAlive 函数结尾");
        var functionText = script.Substring(start, end + 3 - start);

        // 用 PowerShell 直接执行生成脚本中的真实 Test-ProcessAlive 函数:
        // 模拟对象覆盖 HasExited 抛 Access denied / 已退出 / 运行中 / 进程不存在四种情况。
        var probeScript = "$ErrorActionPreference = 'Stop'\n"
            + functionText
            + "\n"
            + """
$elevated = [pscustomobject]@{}
$elevated | Add-Member -MemberType ScriptProperty -Name HasExited -Value { throw [System.UnauthorizedAccessException]::new('Access is denied') }
$exited = [pscustomobject]@{ HasExited = $true }
$running = [pscustomobject]@{ HasExited = $false }
$global:mockProc = $null
function global:Get-Process { param([int]$Id, $ErrorAction) return $global:mockProc }

$global:mockProc = $elevated
$elevatedResult = Test-ProcessAlive -ProcessId 4242
$global:mockProc = $exited
$exitedResult = Test-ProcessAlive -ProcessId 4242
$global:mockProc = $running
$runningResult = Test-ProcessAlive -ProcessId 4242
$global:mockProc = $null
$missingResult = Test-ProcessAlive -ProcessId 4242
Write-Output ("elevated={0};exited={1};running={2};missing={3}" -f $elevatedResult, $exitedResult, $runningResult, $missingResult)
""";

        var probePath = Path.Combine(_tempDir, "test-process-alive-probe.ps1");
        File.WriteAllText(probePath, probeScript, new UTF8Encoding(false));

        var result = await RunPowerShellFileAsync(probePath);

        Assert.AreEqual(
            0,
            result.ExitCode,
            $"stdout={result.StdOut}\nstderr={result.StdErr}");
        StringAssert.Contains(
            result.StdOut,
            "elevated=True;exited=False;running=True;missing=False",
            "HasExited 抛 Access denied 时必须保守返回 alive,已退出/不存在返回 false");
    }

    [TestMethod]
    public void GitHubReleaseParser_RejectsPathSeparatorsInZipAssetName()
    {
        foreach (var badName in new[]
                 {
                     "../DiskIoStats-0.10.0.zip",
                     "sub/DiskIoStats-0.10.0.zip",
                     "sub\\DiskIoStats-0.10.0.zip",
                     "DiskIoStats..0.10.0.zip"
                 })
        {
            var release = Release(
                "v0.10.0",
                assets: new object[] { Asset(badName, ZipDownloadUrl(), 2048) });
            Assert.IsTrue(
                GitHubReleaseParser.TrySelectLatestRelease(
                    ReleasesJson(release),
                    "0.9.0",
                    "beta",
                    out var latest,
                    out var hasUpdate,
                    out _),
                $"解析应正常返回但拒绝资产名:{badName}");
            Assert.IsNull(latest, $"异常资产名应被拒绝:{badName}");
            Assert.IsFalse(hasUpdate);
        }
    }

    // ===== helpers =====

    private static string FindRepoFile(params string[] relativeParts)
    {
        var probe = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(probe))
        {
            if (File.Exists(Path.Combine(probe, "DiskIoStats.sln")))
            {
                return Path.Combine(new[] { probe }.Concat(relativeParts).ToArray());
            }
            probe = Path.GetDirectoryName(probe);
        }

        throw new FileNotFoundException("找不到仓库根目录(DiskIoStats.sln)");
    }

    private static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static byte[] CreateZip(params (string Name, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                using var stream = entry.Open();
                stream.Write(content, 0, content.Length);
            }
        }
        return ms.ToArray();
    }

    private static (byte[] Zip, string Hash) BuildAppZip(bool wrapped = false)
    {
        var prefix = wrapped ? "DiskIoStats-0.10.0/" : "";
        var zip = CreateZip(
            (prefix + "DiskIoStats.exe", Encoding.UTF8.GetBytes("new-exe")),
            (prefix + "readme.txt", Encoding.UTF8.GetBytes("hello")));
        return (zip, Sha256Hex(zip));
    }

    private static string ZipDownloadUrl(string tag = "v0.10.0", string name = ZipName) =>
        $"https://github.com/NanokoChn/DiskIoStats/releases/download/{tag}/{name}";

    private static string ChecksumUrl(string tag = "v0.10.0", string name = ZipName) =>
        $"https://github.com/NanokoChn/DiskIoStats/releases/download/{tag}/{name}.sha256";

    private static string ReleasePageUrl(string tag = "v0.10.0") =>
        $"https://github.com/NanokoChn/DiskIoStats/releases/tag/{tag}";

    private static Dictionary<string, object?> Asset(string name, string url, long size, string? digest = null)
    {
        var asset = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["browser_download_url"] = url,
            ["size"] = size
        };
        if (digest is not null)
        {
            asset["digest"] = digest;
        }
        return asset;
    }

    private static Dictionary<string, object?> Release(
        string tag,
        bool prerelease = false,
        bool draft = false,
        string? htmlUrl = null,
        string? body = null,
        object[]? assets = null)
    {
        return new Dictionary<string, object?>
        {
            ["tag_name"] = tag,
            ["name"] = tag,
            ["draft"] = draft,
            ["prerelease"] = prerelease,
            ["html_url"] = htmlUrl ?? ReleasePageUrl(tag),
            ["body"] = body ?? "",
            ["published_at"] = "2026-12-01T00:00:00Z",
            ["assets"] = assets ?? Array.Empty<object>()
        };
    }

    private static Dictionary<string, object?> StandardRelease(
        string tag,
        bool prerelease = false,
        bool draft = false,
        string? digest = null,
        string? body = null)
    {
        var assets = new List<object>
        {
            Asset(ZipName, ZipDownloadUrl(tag, ZipName), 2048, digest),
            Asset(ZipName + ".sha256", ChecksumUrl(tag, ZipName), 128)
        };
        return Release(tag, prerelease, draft, body: body, assets: assets.ToArray());
    }

    private static string ReleasesJson(params Dictionary<string, object?>[] releases) => JsonSerializer.Serialize(releases);

    private static GitHubReleaseInfo MakeRelease(
        string zipName,
        string zipUrl,
        string? checksumUrl = null,
        string? digest = null)
    {
        return new GitHubReleaseInfo(
            TagName: "v0.10.0",
            DisplayVersion: "0.10.0",
            IsPrerelease: false,
            HtmlUrl: ReleasePageUrl(),
            Body: "",
            PublishedAt: null,
            ZipAssetName: zipName,
            ZipDownloadUrl: zipUrl,
            ZipSizeBytes: 2048,
            Sha256AssetUrl: checksumUrl,
            AssetDigestSha256: digest);
    }

    private static HttpResponseMessage TextResponse(string text, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(text, Encoding.UTF8, "application/json")
        };

    private static HttpResponseMessage BytesResponse(byte[] bytes, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new ByteArrayContent(bytes)
        };

    private static HttpResponseMessage RedirectResponse(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private static Process StartShortLivedParent(int sleepMilliseconds)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = UpdateInstaller.ResolvePowerShellPath(),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add($"Start-Sleep -Milliseconds {sleepMilliseconds}");
        return Process.Start(startInfo)!;
    }

    private async Task<ScriptRunResult> RunApplyScriptAsync(UpdateApplyPlan plan, string root)
    {
        Directory.CreateDirectory(plan.StagingDir);
        var scriptPath = Path.Combine(plan.StagingDir, UpdateInstaller.ScriptFileName);
        var planPath = Path.Combine(root, UpdateInstaller.PlanFileName);
        var utf8 = new UTF8Encoding(false);
        File.WriteAllText(scriptPath, plan.BuildScriptContent(), utf8);
        File.WriteAllText(planPath, JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true }), utf8);

        return await RunPowerShellFileAsync(scriptPath, "-PlanPath", planPath);
    }

    private static async Task<ScriptRunResult> RunPowerShellFileAsync(string scriptPath, params string[] extraArgs)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = UpdateInstaller.ResolvePowerShellPath(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(scriptPath);
        foreach (var arg in extraArgs)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // 忽略清理失败
            }
            throw;
        }

        return new ScriptRunResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private sealed record CapturedRequest(string Url, Dictionary<string, string> Headers);

    private sealed record ScriptRunResult(int ExitCode, string StdOut, string StdErr);

    private sealed class SynchronousProgress<T> : IProgress<T>
    {
        private readonly Action<T> _callback;

        public SynchronousProgress(Action<T> callback) => _callback = callback;

        public void Report(T value) => _callback(value);
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = new();

        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }
            foreach (var header in request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            {
                headers[header.Key] = string.Join(",", header.Value);
            }

            Requests.Add(new CapturedRequest(request.RequestUri?.AbsoluteUri ?? "", headers));
            return Task.FromResult(Responder(request));
        }
    }
}