using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using DiskIoStats.Config;
using DiskIoStats.Helpers;
using DiskIoStats.Support;
using DiskIoStats.Views;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class SupportFeatureTests
{
    private string _tempDir = "";

    /// <summary>
    /// 进入本类前的日志重定向目录。清理时必须还原成它而不是 null:
    /// AssemblyInitialize 已把日志重定向到程序集临时目录,置 null 会让本类之后的所有测试
    /// 重新写入用户真实 %AppData%\DiskIoStats\error-*.log(实测泄漏)。
    /// </summary>
    private string? _previousErrorLogDir;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats-support-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        SupportStateStore.DirectoryOverride = _tempDir;
        SupportStateStore.ResetCache();
        _previousErrorLogDir = ErrorLogger.LogDirectoryOverride;
        ErrorLogger.LogDirectoryOverride = _tempDir;
        SupportUrlOpener.OverrideForTests = null;
    }

    [TestCleanup]
    public void Cleanup()
    {
        SupportStateStore.ResetCache();
        SupportStateStore.DirectoryOverride = null;
        ErrorLogger.LogDirectoryOverride = _previousErrorLogDir;
        SupportUrlOpener.OverrideForTests = null;
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // 测试隔离目录清理失败不影响其他用例
        }
    }

    [TestMethod]
    public void AppVersionInfo_BuildPositive_AndInformationalVersionHasNoGitSha()
    {
        Assert.IsTrue(AppVersionInfo.Build > 0, "DiskIoStats.Build 必须来自 Directory.Build.props 且 > 0");
        Assert.IsFalse(AppVersionInfo.InformationalVersion.Contains('+'),
            $"InformationalVersion 不应包含 git SHA: {AppVersionInfo.InformationalVersion}");
        Assert.AreEqual("beta", AppVersionInfo.Channel);
        Assert.IsFalse(AppVersionInfo.HasNetworkOrigin, "开发构建 Origin 必须为空");
    }

    [TestMethod]
    public void SupportClient_TryCreateProduction_IsNullWhenOriginEmpty()
    {
        Assert.IsNull(SupportClient.TryCreateProduction());
        Assert.IsFalse(SupportClient.CreateProductionHandler().AllowAutoRedirect);
        Assert.AreEqual(
            DecompressionMethods.GZip | DecompressionMethods.Deflate,
            SupportClient.CreateProductionHandler().AutomaticDecompression);
        Assert.IsFalse(SupportEndpoints.IsHttpsOrigin(""));
        Assert.IsFalse(SupportEndpoints.IsHttpsOrigin("http://example.com"));
        Assert.IsFalse(SupportEndpoints.IsHttpsOrigin("https://user:pass@example.com"));
        Assert.IsTrue(SupportEndpoints.IsHttpsOrigin("https://example.com"));
        Assert.ThrowsException<ArgumentException>(() =>
            new SupportClient("http://origin.test", new StubHttpHandler()));
    }

    [TestMethod]
    public async Task SupportClient_HttpTimeout_IsFailureNotCancel()
    {
        using var client = new SupportClient("https://origin.test", new StubHttpHandler
        {
            Responder = _ => throw new TaskCanceledException()
        });
        var outcome = await client.GetLatestAsync("beta", CancellationToken.None);
        Assert.IsFalse(outcome.Succeeded);
        Assert.IsFalse(outcome.WasSkipped);
        Assert.AreEqual("暂时无法检查更新", outcome.StatusText);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        try
        {
            await client.GetLatestAsync("beta", cts.Token);
            Assert.Fail("调用方取消应抛出 OperationCanceledException");
        }
        catch (OperationCanceledException)
        {
            // HttpClient 取消表现为 TaskCanceledException,属于 OperationCanceledException
        }
    }

    [TestMethod]
    public async Task UpdateCoordinator_HttpTimeout_WritesFailureLedger()
    {
        var now = DateTimeOffset.Parse("2026-08-14T08:00:00Z");
        using var coordinator = new UpdateCoordinator(
            () => new SupportClient("https://origin.test", new StubHttpHandler
            {
                Responder = _ => throw new TaskCanceledException()
            }),
            _ => { },
            clock: () => now);

        var outcome = await coordinator.CheckAsync(true, true, 1, CancellationToken.None);
        Assert.IsFalse(outcome.Succeeded);
        Assert.AreEqual(1, SupportStateStore.Load().FailedUpdateStreak);
        Assert.IsFalse(string.IsNullOrWhiteSpace(SupportStateStore.Load().LastFailedUpdateCheckUtc));
    }

    [TestMethod]
    public void SupportStateStore_FirstLoad_PersistsInstallIdImmediately()
    {
        var state = SupportStateStore.Load();
        Assert.IsTrue(Guid.TryParse(state.InstallId, out _));
        Assert.IsTrue(File.Exists(SupportStateStore.CurrentFilePath), "首次生成 InstallId 必须立即写出 support-state.json");

        SupportStateStore.ResetCache();
        var again = SupportStateStore.Load();
        Assert.AreEqual(state.InstallId, again.InstallId);
    }

    [TestMethod]
    public void SupportStateStore_Load_ReturnsDefensiveCopy()
    {
        var first = SupportStateStore.Load();
        first.LastSuccessfulUpdateCheckUtc = "2026-08-01T00:00:00Z";
        first.FailedUpdateStreak = 99;

        var second = SupportStateStore.Load();
        Assert.AreNotSame(first, second, "Load 应返回独立副本,不暴露共享可变缓存");
        Assert.IsNull(second.LastSuccessfulUpdateCheckUtc, "外部就地改写不应影响后续 Load 结果");
        Assert.AreEqual(0, second.FailedUpdateStreak);
    }

    [TestMethod]
    public void SupportStateStore_Load_NormalizesNegativeGitHubFailedUpdateStreak()
    {
        File.WriteAllText(
            SupportStateStore.CurrentFilePath,
            """{"InstallId":"11111111-1111-1111-1111-111111111111","GitHubFailedUpdateStreak":-3}""");
        SupportStateStore.ResetCache();

        var state = SupportStateStore.Load();
        Assert.AreEqual(0, state.GitHubFailedUpdateStreak);

        SupportStateStore.ResetCache();
        Assert.AreEqual(0, SupportStateStore.Load().GitHubFailedUpdateStreak);
        var json = File.ReadAllText(SupportStateStore.CurrentFilePath);
        StringAssert.Contains(json, "\"GitHubFailedUpdateStreak\": 0");
    }

    [TestMethod]
    public void SupportUrlOpener_TryOpen_OnlyAllowsCleanHttpsUrl()
    {
        var opened = new List<string>();
        SupportUrlOpener.OverrideForTests = opened.Add;

        Assert.IsFalse(SupportUrlOpener.TryOpen("file:///C:/Windows/System32/calc.exe"));
        Assert.IsFalse(SupportUrlOpener.TryOpen("http://github.com/NanokoChn/DiskIoStats/releases"));
        Assert.IsFalse(SupportUrlOpener.TryOpen("https://user:pass@github.com/NanokoChn/DiskIoStats/releases"));
        Assert.IsFalse(SupportUrlOpener.TryOpen(""));
        Assert.AreEqual(0, opened.Count, "被拒绝的 URL 不应到达打开出口");

        Assert.IsTrue(SupportUrlOpener.TryOpen(" https://github.com/NanokoChn/DiskIoStats/releases "));
        CollectionAssert.AreEqual(
            new[] { "https://github.com/NanokoChn/DiskIoStats/releases" },
            opened);
    }

    /// <summary>
    /// P2R-M3 回归:TryOpen 拒绝控制字符、内部空白、反斜杠与空凭据/空 Host 绕过,
    /// 放行合法 HTTPS 并向出口传入规范化后的 AbsoluteUri。
    /// </summary>
    [TestMethod]
    public void SupportUrlOpener_TryOpen_RejectsUnsafeVariants_AndPassesNormalizedAbsoluteUri()
    {
        var opened = new List<string>();
        SupportUrlOpener.OverrideForTests = opened.Add;

        foreach (var rejected in new[]
                 {
                     "https://@github.com/a",
                     "https://github.com/a\r\nb",
                     "https://github.com/a\tb",
                     "https://github.com/a b",
                     "https:\\\\github.com/a"
                 })
        {
            Assert.IsFalse(SupportUrlOpener.TryOpen(rejected), $"应拒绝不安全 URL:{rejected}");
        }
        Assert.AreEqual(0, opened.Count, "被拒绝的 URL 不应到达打开出口");

        Assert.IsTrue(SupportUrlOpener.TryOpen("HTTPS://GitHub.com"));
        CollectionAssert.AreEqual(new[] { "https://github.com/" }, opened,
            "应传规范化后的 AbsoluteUri");
    }

    /// <summary>
    /// P2R-M3 回归:TryOpenFolder 对非根目录去掉尾部反斜杠/正斜杠,不存在目录返回 false。
    /// </summary>
    [TestMethod]
    public void SupportUrlOpener_TryOpenFolder_NormalizesTrailingSeparator_AndRejectsMissingDirectory()
    {
        var opened = new List<string>();
        SupportUrlOpener.OverrideForTests = opened.Add;
        var directory = Path.Combine(_tempDir, "My Dir");
        Directory.CreateDirectory(directory);

        Assert.IsTrue(SupportUrlOpener.TryOpenFolder(directory + "\\"));
        Assert.AreEqual(1, opened.Count);
        Assert.AreEqual(Path.GetFullPath(directory), opened[0]);
        Assert.IsFalse(opened[0].EndsWith("\\"), "非根目录不应保留尾部反斜杠");

        Assert.IsFalse(SupportUrlOpener.TryOpenFolder(Path.Combine(_tempDir, "missing-dir")));
        Assert.AreEqual(1, opened.Count, "不存在的目录不应到达打开出口");
    }

    [TestMethod]
    public void ApplyDefaultsTo_ResetsUpdateSwitch_DoesNotTouchSupportState()
    {
        var state = SupportStateStore.Load();
        state.LastSuccessfulUpdateCheckUtc = "2026-08-01T00:00:00Z";
        SupportStateStore.Save(state);

        var settings = new AppSettings { CheckForUpdatesOnStartup = false };
        SettingsWindow.ApplyDefaultsTo(settings);
        Assert.IsTrue(settings.CheckForUpdatesOnStartup);

        SupportStateStore.ResetCache();
        Assert.AreEqual("2026-08-01T00:00:00Z", SupportStateStore.Load().LastSuccessfulUpdateCheckUtc);
        Assert.AreEqual(state.InstallId, SupportStateStore.Load().InstallId);
    }

    [TestMethod]
    public void SettingsSave_DoesNotWriteUpdateLedgerFields()
    {
        var settingsDir = Path.Combine(_tempDir, "settings");
        Directory.CreateDirectory(settingsDir);
        var settingsPath = Path.Combine(settingsDir, "settings.json");
        Assert.IsTrue(SettingsStore.SaveToPath(new AppSettings(), settingsDir, settingsPath));
        var json = File.ReadAllText(settingsPath);
        Assert.IsFalse(json.Contains("LastSuccessfulUpdateCheckUtc", StringComparison.Ordinal));
        Assert.IsFalse(json.Contains("InstallId", StringComparison.Ordinal));
        Assert.IsTrue(json.Contains("CheckForUpdatesOnStartup", StringComparison.Ordinal));
    }

    [TestMethod]
    public void UpdateCheckPolicy_SuccessCooldown_AndFailureBackoff_AndClockSkew()
    {
        var now = DateTimeOffset.Parse("2026-08-14T08:00:00Z");
        var success = new SupportState
        {
            LastSuccessfulUpdateCheckUtc = UpdateCheckPolicy.FormatUtc(now.AddHours(-2))
        };
        Assert.IsTrue(UpdateCheckPolicy.ShouldSkipAutomatic(success, checkEnabled: true, now));

        var failed = new SupportState
        {
            FailedUpdateStreak = 1,
            LastFailedUpdateCheckUtc = UpdateCheckPolicy.FormatUtc(now.AddMinutes(-30))
        };
        Assert.IsTrue(UpdateCheckPolicy.ShouldSkipAutomatic(failed, checkEnabled: true, now));
        Assert.IsFalse(UpdateCheckPolicy.ShouldSkipAutomatic(failed, checkEnabled: true, now.AddHours(2)));

        var skewed = new SupportState
        {
            LastSuccessfulUpdateCheckUtc = UpdateCheckPolicy.FormatUtc(now.AddHours(2))
        };
        Assert.IsFalse(UpdateCheckPolicy.ShouldSkipAutomatic(skewed, checkEnabled: true, now),
            "时钟超前超过 1 小时的成功时间戳应视为无效,允许再检查");
    }

    [TestMethod]
    public void LatestManifestParser_RejectsUnsafeDownloadUrlAndRequiresFullFolderFalse()
    {
        Assert.IsFalse(TryParse("""{"version":"1","build":2,"downloadUrl":"http://github.com/a/b/releases/tag/v1"}"""));
        Assert.IsFalse(TryParse("""{"version":"1","build":2,"downloadUrl":"https://user:pw@github.com/a/b/releases/tag/v1"}"""));
        Assert.IsFalse(TryParse("""{"version":"1","build":2,"downloadUrl":"https://github.com/a/b/releases/tag/v1?x=1"}"""));
        Assert.IsFalse(TryParse("""{"version":"1","build":2,"downloadUrl":"https://github.com/a/b/archive/v1"}"""));
        Assert.IsFalse(TryParse("""{"version":"1","build":2,"downloadUrl":"https://example.com/a/b/releases/tag/v1"}"""));
        Assert.IsFalse(TryParse("""{"version":"1","build":2,"downloadUrl":"https://github.com/a/b/releases/tag/v1","requiresFullFolder":false}"""));
        Assert.IsTrue(TryParse("""{"version":"0.9.0-beta.2","build":10,"downloadUrl":"https://github.com/OWNER/REPO/releases/tag/v0.9.0-beta.2"}"""));
        Assert.IsTrue(TryParse("""{"version":"0.9.0","build":10,"downloadUrl":"https://www.github.com/OWNER/REPO/releases/latest"}"""));
    }

    [TestMethod]
    public async Task SupportClient_ValidNewerJson_ParsesAndUsesOnlyOrigin()
    {
        var handler = new StubHttpHandler
        {
            Responder = _ => JsonResponse(ValidManifestJson(build: AppVersionInfo.Build + 5))
        };
        using var client = new SupportClient("https://origin.test", handler, disposeHandler: true);
        var outcome = await client.GetLatestAsync("beta", CancellationToken.None);
        Assert.IsTrue(outcome.Succeeded);
        Assert.AreEqual(AppVersionInfo.Build + 5, outcome.Manifest!.Build);
        Assert.AreEqual(1, handler.Urls.Count);
        StringAssert.StartsWith(handler.Urls[0], "https://origin.test/diskiostats/beta/latest.json");
        Assert.IsFalse(handler.Urls[0].Contains("api.github.com", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task SupportClient_RedirectTimeoutCorruptAndOversized_FailWithoutFollowing()
    {
        using var redirectClient = new SupportClient("https://origin.test", new StubHttpHandler
        {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                Headers = { Location = new Uri("https://evil.example/latest.json") }
            }
        });
        var redirect = await redirectClient.GetLatestAsync("beta", CancellationToken.None);
        Assert.IsFalse(redirect.Succeeded);

        using var badJson = new SupportClient("https://origin.test", new StubHttpHandler
        {
            Responder = _ => JsonResponse("{not-json")
        });
        Assert.IsFalse((await badJson.GetLatestAsync("beta", CancellationToken.None)).Succeeded);

        using var oversized = new SupportClient("https://origin.test", new StubHttpHandler
        {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(new string('x', SupportEndpoints.LatestMaxBytes + 8)))
            }
        });
        Assert.IsFalse((await oversized.GetLatestAsync("beta", CancellationToken.None)).Succeeded);
    }

    [TestMethod]
    public async Task UpdateCoordinator_AutomaticCooldownAndNotifyOnce()
    {
        var now = DateTimeOffset.Parse("2026-08-14T08:00:00Z");
        var calls = 0;
        var notifies = 0;
        var handler = new StubHttpHandler
        {
            Responder = _ =>
            {
                calls++;
                return JsonResponse(ValidManifestJson(build: 50));
            }
        };

        using var coordinator = new UpdateCoordinator(
            () => new SupportClient("https://origin.test", handler, disposeHandler: false),
            _ => { },
            (_, _) => notifies++,
            () => now);

        var first = await coordinator.CheckAsync(true, true, localBuild: 1, CancellationToken.None);
        Assert.IsTrue(first.Succeeded);
        Assert.AreEqual(1, calls);
        Assert.AreEqual(1, notifies);
        Assert.AreEqual(50, SupportStateStore.Load().LastNotifiedBuild);

        var skipped = await coordinator.CheckAsync(true, true, localBuild: 1, CancellationToken.None);
        Assert.IsTrue(skipped.WasSkipped);
        Assert.AreEqual(1, calls, "成功后 24h 内自动路径不得再发 HTTP");
        Assert.AreEqual(1, notifies, "同一 LastNotifiedBuild 不得再气泡");

        now = now.AddHours(25);
        using var later = new UpdateCoordinator(
            () => new SupportClient("https://origin.test", handler, disposeHandler: false),
            _ => { },
            (_, _) => notifies++,
            () => now);
        var again = await later.CheckAsync(true, true, localBuild: 1, CancellationToken.None);
        Assert.IsTrue(again.Succeeded);
        Assert.AreEqual(2, calls);
        Assert.AreEqual(1, notifies);
    }

    [TestMethod]
    public async Task UpdateCoordinator_FailureBackoff_BlocksAutomatic_NotManual()
    {
        var now = DateTimeOffset.Parse("2026-08-14T08:00:00Z");
        var calls = 0;
        var handler = new StubHttpHandler
        {
            Responder = _ =>
            {
                calls++;
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }
        };
        using var coordinator = new UpdateCoordinator(
            () => new SupportClient("https://origin.test", handler, disposeHandler: false),
            _ => { },
            clock: () => now);

        Assert.IsFalse((await coordinator.CheckAsync(true, true, 1, CancellationToken.None)).Succeeded);
        Assert.AreEqual(1, calls);
        Assert.AreEqual(1, SupportStateStore.Load().FailedUpdateStreak);

        var skipped = await coordinator.CheckAsync(true, true, 1, CancellationToken.None);
        Assert.IsTrue(skipped.WasSkipped);
        Assert.AreEqual(1, calls);

        var manual = await coordinator.CheckAsync(false, true, 1, CancellationToken.None);
        Assert.IsFalse(manual.Succeeded);
        Assert.AreEqual(2, calls, "手动检查不受失败退避限制");
    }

    [TestMethod]
    public void BalloonClickRouter_LaterUpdateWins_ThenCloseHintClears()
    {
        var router = new BalloonClickRouter();
        router.SetAnomaly();
        router.SetUpdate("https://github.com/OWNER/REPO/releases/tag/v1");
        var first = router.Consume();
        Assert.AreEqual(BalloonNavigationKind.Update, first.Kind);
        Assert.AreEqual("https://github.com/OWNER/REPO/releases/tag/v1", first.UpdateUrl);

        router.SetUpdate("https://github.com/OWNER/REPO/releases/latest");
        router.SetNone();
        var afterHint = router.Consume();
        Assert.AreEqual(BalloonNavigationKind.None, afterHint.Kind);
        Assert.IsNull(afterHint.UpdateUrl);
    }

    [TestMethod]
    public void FeedbackComposer_ValidateRedactTruncateAndEnvelope()
    {
        Assert.AreEqual("请填写意见内容", FeedbackComposer.Validate("bug", "  ", null));
        Assert.IsNull(FeedbackComposer.Validate("suggestion", "界面可以更清楚", "a@b.c"));

        var profile = @"C:\Users\alice";
        var redacted = FeedbackComposer.Redact($"{profile}\\AppData\\error.log alice boom", profile, "alice");
        Assert.IsFalse(redacted.Contains(profile, StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(redacted.Contains("alice", StringComparison.Ordinal));
        StringAssert.Contains(redacted, "<user>");

        var logPath = Path.Combine(_tempDir, $"error-{DateTime.Now:yyyy-MM-dd}.log");
        File.WriteAllBytes(logPath, Encoding.UTF8.GetBytes(new string('z', FeedbackComposer.ErrorLogMaxBytes + 32)));
        var (text, truncated) = FeedbackComposer.ReadTodayErrorLog(_tempDir, DateTimeOffset.Now);
        Assert.IsTrue(truncated);
        Assert.IsTrue(Encoding.UTF8.GetByteCount(text!) <= FeedbackComposer.ErrorLogMaxBytes + 8);

        var envelope = UpdateCoordinator.CreateEnvelope(new AppSettings(), traceHostPath: null);
        var json = JsonSerializer.Serialize(new FeedbackRequest { Envelope = envelope, Category = "bug", Body = "x" }, FeedbackJson.Options);
        StringAssert.Contains(json, "installId");
        StringAssert.Contains(json, "traceHostFileVersion");
        Assert.IsFalse(json.Contains("history.db", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(json.Contains("serial", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(string.IsNullOrWhiteSpace(envelope.InstallId));
    }

    [TestMethod]
    public void FeedbackComposer_ReadTodayErrorLog_LockedFile_DoesNotThrow()
    {
        var path = Path.Combine(_tempDir, $"error-{DateTime.Now:yyyy-MM-dd}.log");
        File.WriteAllText(path, "locked");
        using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var (text, truncated) = FeedbackComposer.ReadTodayErrorLog(_tempDir, DateTimeOffset.Now);
        Assert.IsNull(text);
        Assert.IsFalse(truncated);
    }

    [TestMethod]
    public async Task FeedbackClient_204_PersistsCooldownAcrossReload()
    {
        var handler = new StubHttpHandler
        {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.NoContent)
        };
        using var client = new SupportClient("https://origin.test", handler);
        var outcome = await client.SendFeedbackAsync(new FeedbackRequest
        {
            Category = "bug",
            Body = "repro",
            Envelope = UpdateCoordinator.CreateEnvelope(new AppSettings(), null)
        }, CancellationToken.None);
        Assert.IsTrue(outcome.Succeeded);

        var state = SupportStateStore.Load();
        var now = DateTimeOffset.UtcNow;
        state.LastFeedbackSubmitUtc = UpdateCheckPolicy.FormatUtc(now);
        SupportStateStore.Save(state);
        SupportStateStore.ResetCache();
        Assert.IsTrue(UpdateCheckPolicy.IsFeedbackCoolingDown(SupportStateStore.Load(), now.AddMinutes(1)));
        Assert.IsFalse(UpdateCheckPolicy.IsFeedbackCoolingDown(SupportStateStore.Load(), now.AddMinutes(11)));
        StringAssert.EndsWith(handler.Urls[0], "/diskiostats/api/feedback");
    }

    [TestMethod]
    public async Task FeedbackClient_200OkTrue_Succeeds_HtmlOrBare200_Fails()
    {
        using var okClient = new SupportClient("https://origin.test", new StubHttpHandler
        {
            Responder = _ => JsonResponse("""{"ok":true}""")
        });
        Assert.IsTrue((await okClient.SendFeedbackAsync(new FeedbackRequest
        {
            Category = "bug",
            Body = "repro"
        }, CancellationToken.None)).Succeeded);

        using var htmlClient = new SupportClient("https://origin.test", new StubHttpHandler
        {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html>interstitial</html>", Encoding.UTF8, "text/html")
            }
        });
        Assert.IsFalse((await htmlClient.SendFeedbackAsync(new FeedbackRequest
        {
            Category = "bug",
            Body = "repro"
        }, CancellationToken.None)).Succeeded);

        using var timeoutClient = new SupportClient("https://origin.test", new StubHttpHandler
        {
            Responder = _ => throw new TaskCanceledException()
        });
        Assert.IsFalse((await timeoutClient.SendFeedbackAsync(new FeedbackRequest
        {
            Category = "bug",
            Body = "repro"
        }, CancellationToken.None)).Succeeded);
    }

    [TestMethod]
    public void FormatManualCheckStatus_ShowsNewVersionOrLatest()
    {
        Assert.IsTrue(LatestManifestParser.TryParse(ValidManifestJson(9), true, out var manifest, out _));
        var newer = LatestCheckOutcome.Ok(manifest!);
        StringAssert.StartsWith(FeedbackComposer.FormatManualCheckStatus(newer, localBuild: 1), "发现新版本");
        Assert.AreEqual("已是最新版本", FeedbackComposer.FormatManualCheckStatus(newer, localBuild: 99));
        Assert.AreEqual("暂时无法检查更新", FeedbackComposer.FormatManualCheckStatus(LatestCheckOutcome.Fail(""), 1));
    }

    private static bool TryParse(string json) =>
        LatestManifestParser.TryParse(json, enforceGitHubHost: true, out _, out _);

    private static string ValidManifestJson(int build) =>
        $$"""{"schemaVersion":1,"version":"0.9.0-beta.2","build":{{build}},"notes":"请下载完整 zip，先托盘退出再覆盖整个目录。","downloadUrl":"https://github.com/OWNER/REPO/releases/tag/v0.9.0-beta.2","requiresFullFolder":true}""";

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        public List<string> Urls { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.OK);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri?.ToString() ?? "");
            return Task.FromResult(Responder(request));
        }
    }
}
