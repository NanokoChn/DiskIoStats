using System.Net;
using System.Net.Http;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;
using DiskIoStats.Support;

namespace DiskIoStats.Tests;

/// <summary>
/// i18n(Task 4)英文模式回归:托盘提示在 en-US 下使用整句模板,
/// 超长进程名仍只截断中间且保留尾部速率;支持/更新/反馈文案在 en-US 下为英文且不泄漏 CJK。
/// 所有用例都必须在 finally 中 ResetForTesting,避免污染其他测试。
/// </summary>
[TestClass]
public sealed class TrayTopWriterTextEnglishTests
{
    private static readonly System.Text.RegularExpressions.Regex CjkRegex =
        new("[\u4e00-\u9fff]", System.Text.RegularExpressions.RegexOptions.Compiled);

    [TestMethod]
    public void TrayTopWriterText_English_PausedAndIdle_UseEnglishTemplates()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            var paused = TrayTopWriterText.Format(true, "chrome", 12_000_000);
            var idle = TrayTopWriterText.Format(false, null, 0);

            Assert.AreEqual("Monitoring paused", paused);
            StringAssert.Contains(idle, "no active writes");
            Assert.IsFalse(CjkRegex.IsMatch(paused), $"暂停文案不应含 CJK:{paused}");
            Assert.IsFalse(CjkRegex.IsMatch(idle), $"空闲文案不应含 CJK:{idle}");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void TrayTopWriterText_English_ActiveWriter_KeepsNameAndSpeed()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            var speed = FormatHelper.FormatBytesPerSecond(12 * 1024 * 1024);
            var text = TrayTopWriterText.Format(false, "chrome", 12 * 1024 * 1024);

            Assert.AreEqual($"Top writer (Process I/O): chrome ({speed})", text);
            Assert.IsFalse(CjkRegex.IsMatch(text), $"活动文案不应含 CJK:{text}");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    /// <summary>英文模板下超长进程名仍只截断中间,前缀与尾部速率必须完整保留。</summary>
    [TestMethod]
    public void TrayTopWriterText_English_LongProcessName_KeepsPrefixAndTailSpeed()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            var longName = new string('a', 400);
            var speed = FormatHelper.FormatBytesPerSecond(123456789);
            var text = TrayTopWriterText.Format(false, longName, 123456789);

            Assert.IsTrue(text.Length <= TrayTopWriterText.MaxLength,
                $"长度 {text.Length} 不应超过 {TrayTopWriterText.MaxLength}");
            StringAssert.StartsWith(text, "Top writer (Process I/O): ");
            StringAssert.EndsWith(text, $" ({speed})");
            StringAssert.Contains(text, "…");
            Assert.IsFalse(text.Contains(longName), "超长进程名必须被中间截断");
            Assert.IsFalse(CjkRegex.IsMatch(text), $"截断后文案不应含 CJK:{text}");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    /// <summary>英文模板下刚好放得下时不截断,完整保留进程名。</summary>
    [TestMethod]
    public void TrayTopWriterText_English_ExactFit_DoesNotTruncate()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            const string prefix = "Top writer (Process I/O): ";
            var tail = $" ({FormatHelper.FormatBytesPerSecond(1)})";
            var name = new string('b', TrayTopWriterText.MaxLength - prefix.Length - tail.Length);
            var text = TrayTopWriterText.Format(false, name, 1);

            Assert.AreEqual(TrayTopWriterText.MaxLength, text.Length);
            StringAssert.Contains(text, name);
            Assert.IsFalse(text.Contains("…"));
        }
        finally
        {
            L.ResetForTesting();
        }
    }
}

/// <summary>
/// i18n(Task 4)英文模式回归:支持/更新/反馈面向用户的文案在 en-US 下为英文,
/// 同时 ASCII 契约键(usability/confusing/bug/suggestion)与 JSON 信封字段保持不变。
/// </summary>
[TestClass]
public sealed class SupportEnglishTextTests
{
    private static readonly System.Text.RegularExpressions.Regex CjkRegex =
        new("[\u4e00-\u9fff]", System.Text.RegularExpressions.RegexOptions.Compiled);

    [TestMethod]
    public void FeedbackCategories_English_KeepAsciiKeysAndEnglishLabels()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            var categories = FeedbackComposer.Categories;
            CollectionAssert.AreEquivalent(
                new[] { "usability", "confusing", "bug", "suggestion" },
                categories.Keys.ToArray(),
                "反馈类型 ASCII 键是提交契约,不得随语言变化");

            foreach (var pair in categories)
            {
                Assert.IsFalse(string.IsNullOrWhiteSpace(pair.Value), $"{pair.Key} 的展示名不应为空");
                Assert.IsFalse(CjkRegex.IsMatch(pair.Value), $"{pair.Key} 的展示名不应含 CJK:{pair.Value}");
            }
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void FeedbackValidate_English_ReturnsEnglishMessages()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            Assert.AreEqual("Please write your feedback", FeedbackComposer.Validate("bug", "  ", null));
            Assert.AreEqual("Please choose a feedback type", FeedbackComposer.Validate("nope", "x", null));
            Assert.AreEqual("The email address is not valid", FeedbackComposer.Validate("bug", "x", "not-an-email"));
            Assert.AreEqual(
                "The message cannot exceed 4000 characters",
                FeedbackComposer.Validate("bug", new string('x', FeedbackComposer.BodyMaxLength + 1), null));
            Assert.IsNull(FeedbackComposer.Validate("suggestion", "clearer UI", "a@b.c"));
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void FormatManualCheckStatus_English_ReturnsEnglishTexts()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            Assert.IsTrue(LatestManifestParser.TryParse(ValidManifestJson(9), true, out var manifest, out _));
            var newer = LatestCheckOutcome.Ok(manifest!);

            StringAssert.StartsWith(FeedbackComposer.FormatManualCheckStatus(newer, localBuild: 1), "New version");
            Assert.AreEqual("You are on the latest version",
                FeedbackComposer.FormatManualCheckStatus(newer, localBuild: 99));
            Assert.AreEqual("Cannot check for updates right now",
                FeedbackComposer.FormatManualCheckStatus(LatestCheckOutcome.Fail(""), 1));
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void UpdateBalloonText_English_UsesEnglishCoreAndKeepsNote()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            Assert.IsTrue(LatestManifestParser.TryParse(ValidManifestJson(9), true, out var manifest, out _));
            var text = UpdateBalloonText.Format("v1.1.0", manifest!);

            StringAssert.StartsWith(text, "Current v1.1.0 → Latest v0.9.0-beta.2");
            Assert.IsFalse(CjkRegex.IsMatch(text), $"更新气泡不应含 CJK:{text}");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public async Task SupportClient_English_FailureStatusesAreEnglish()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            using var timeoutClient = new SupportClient("https://origin.test", new StubHttpHandler
            {
                Responder = _ => throw new TaskCanceledException()
            });
            var latest = await timeoutClient.GetLatestAsync("beta", CancellationToken.None);
            Assert.IsFalse(latest.Succeeded);
            Assert.AreEqual("Cannot check for updates right now", latest.StatusText);

            using var feedbackClient = new SupportClient("https://origin.test", new StubHttpHandler
            {
                Responder = _ => throw new TaskCanceledException()
            });
            var feedback = await feedbackClient.SendFeedbackAsync(
                new FeedbackRequest { Category = "bug", Body = "repro" },
                CancellationToken.None);
            Assert.IsFalse(feedback.Succeeded);
            Assert.AreEqual("Sending failed", feedback.Message);
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    private static string ValidManifestJson(int build) =>
        $$"""{"schemaVersion":1,"version":"0.9.0-beta.2","build":{{build}},"notes":"Download the full zip and overwrite the whole folder.","downloadUrl":"https://github.com/OWNER/REPO/releases/tag/v0.9.0-beta.2","requiresFullFolder":true}""";

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.OK);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(Responder(request));
        }
    }
}
