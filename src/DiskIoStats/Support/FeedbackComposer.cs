using System.IO;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;

namespace DiskIoStats.Support;

internal sealed class FeedbackRequest
{
    public int SchemaVersion { get; set; } = 1;
    public string Category { get; set; } = "";
    public string Body { get; set; } = "";
    public string? Email { get; set; }
    public FeedbackEnvelope Envelope { get; set; } = new();
    public string? ErrorLog { get; set; }
    public bool ErrorLogTruncated { get; set; }
}

internal sealed class FeedbackEnvelope
{
    public string InformationalVersion { get; set; } = "";
    public int Build { get; set; }
    public string Channel { get; set; } = "";
    public string OsDescription { get; set; } = "";
    public string OsArchitecture { get; set; } = "";
    public bool TraceHostPresent { get; set; }
    public string? TraceHostFileVersion { get; set; }
    public string InstallId { get; set; } = "";
    public bool ActualDiskAttributionEnabled { get; set; }
    public bool SmartEnabled { get; set; }
}

internal static class FeedbackComposer
{
    public const int ErrorLogMaxBytes = 256 * 1024;
    public const int BodyMaxLength = 4000;

    /// <summary>
    /// 反馈类型：ASCII 键（usability/confusing/bug/suggestion）是提交到服务器的稳定契约，不可本地化；
    /// 展示名按当前语言解析，故每次读取都重建字典，避免静态初始化时语言尚未确定。
    /// </summary>
    public static IReadOnlyDictionary<string, string> Categories => new Dictionary<string, string>
    {
        ["usability"] = L.Get("Support.Feedback.Category.Usability"),
        ["confusing"] = L.Get("Support.Feedback.Category.Confusing"),
        ["bug"] = L.Get("Support.Feedback.Category.Bug"),
        ["suggestion"] = L.Get("Support.Feedback.Category.Suggestion")
    };

    public static string Redact(string text, string? userProfile, string? userName)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var result = text;
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            result = result.Replace(userProfile, "<user>", StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(userName))
        {
            result = result.Replace(userName, "<user>", StringComparison.OrdinalIgnoreCase);
        }

        return result;
    }

    public static (string? text, bool truncated) ReadTodayErrorLog(string logDirectory, DateTimeOffset now)
    {
        var path = Path.Combine(logDirectory, $"error-{now.ToLocalTime():yyyy-MM-dd}.log");
        try
        {
            if (!File.Exists(path))
            {
                return (null, false);
            }

            var bytes = File.ReadAllBytes(path);
            if (bytes.Length <= ErrorLogMaxBytes)
            {
                return (System.Text.Encoding.UTF8.GetString(bytes), false);
            }

            var slice = bytes.AsSpan(bytes.Length - ErrorLogMaxBytes).ToArray();
            return (System.Text.Encoding.UTF8.GetString(slice), true);
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "FeedbackComposer.ReadTodayErrorLog");
            return (null, false);
        }
    }

    public static bool IsLikelyEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return true;
        }

        email = email.Trim();
        if (email.Length > 254)
        {
            return false;
        }

        var at = email.IndexOf('@');
        return at > 0 && at < email.Length - 1 && email.IndexOf('@', at + 1) < 0;
    }

    public static string? Validate(string? categoryKey, string? body, string? email)
    {
        if (string.IsNullOrWhiteSpace(categoryKey) || !Categories.ContainsKey(categoryKey))
        {
            return L.Get("Support.Feedback.Error.NoCategory");
        }

        body = (body ?? "").Trim();
        if (body.Length == 0)
        {
            return L.Get("Support.Feedback.Error.EmptyBody");
        }

        if (body.Length > BodyMaxLength)
        {
            return L.Format("Support.Feedback.Error.BodyTooLong", BodyMaxLength);
        }

        if (!IsLikelyEmail(email))
        {
            return L.Get("Support.Feedback.Error.InvalidEmail");
        }

        return null;
    }

    public static string FormatManualCheckStatus(LatestCheckOutcome outcome, int localBuild)
    {
        if (outcome.WasSkipped)
        {
            return "";
        }

        if (outcome.Succeeded && outcome.Manifest is not null)
        {
            if (outcome.Manifest.Build > localBuild)
            {
                var text = L.Format("Support.Update.NewVersionFound", outcome.Manifest.Version);
                if (!string.IsNullOrWhiteSpace(outcome.Manifest.Notes))
                {
                    var notes = outcome.Manifest.Notes.Trim();
                    if (notes.Length > 200)
                    {
                        notes = notes[..200];
                    }

                    text += "\n" + notes;
                }

                return text;
            }

            return L.Get("Support.Update.AlreadyLatest");
        }

        return string.IsNullOrWhiteSpace(outcome.StatusText)
            ? L.Get("Support.Update.CheckFailed")
            : outcome.StatusText;
    }
}
