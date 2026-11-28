namespace DiskIoStats.Support;

/// <summary>
/// 发布方介绍站根地址。空字符串表示本构建未配置联网(关于仍可用,检查更新/反馈隐藏)。
/// GitHub 仓库不编译在此,只出现在 Origin 上的 latest.json.downloadUrl。
/// </summary>
internal static class SupportEndpoints
{
    public const string Origin = "";

    public const string LatestPathPrefix = "/diskiostats/";
    public const string FeedbackPath = "/diskiostats/api/feedback";
    public const int LatestMaxBytes = 65536;
    public const int FeedbackMaxBytes = 512 * 1024;
    public static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(8);

    /// <summary>空 Origin 或非 HTTPS 均不可用。明文 HTTP 直接拒绝。</summary>
    public static bool IsHttpsOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin)
            || !Uri.TryCreate(origin, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
               && string.IsNullOrEmpty(uri.UserInfo);
    }
}
