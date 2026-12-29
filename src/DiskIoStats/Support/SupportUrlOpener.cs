using System.Diagnostics;
using System.IO;

namespace DiskIoStats.Support;

internal static class SupportUrlOpener
{
    internal static Action<string>? OverrideForTests;

    public static bool TryOpen(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        // P2R-M3:拒绝控制字符、内部空白与反斜杠,避免 URL 解析差异绕过出口校验。
        var trimmed = url.Trim();
        if (trimmed.Any(char.IsControl)
            || trimmed.Any(char.IsWhiteSpace)
            || trimmed.Contains('\\'))
        {
            return false;
        }

        // P2R-M3:拒绝 authority 中原样出现的 '@',覆盖 Uri.UserInfo 为空串的 "https://@host" 情形。
        var schemeSeparatorIndex = trimmed.IndexOf("://", StringComparison.Ordinal);
        var rawAuthority = schemeSeparatorIndex >= 0 ? trimmed[(schemeSeparatorIndex + 3)..] : trimmed;
        var rawAuthorityEnd = rawAuthority.IndexOfAny(new[] { '/', '?', '#' });
        if (rawAuthorityEnd >= 0)
        {
            rawAuthority = rawAuthority.Substring(0, rawAuthorityEnd);
        }
        if (rawAuthority.Contains('@'))
        {
            return false;
        }

        // M-19:出口级校验,仅允许不带凭据的绝对 HTTPS URL,防止 file://、http:// 或嵌入 UserInfo
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.Authority.Contains('@')
            || string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        // P2R-M3:统一传递规范化后的绝对 URI,而非原始输入。
        var normalized = uri.AbsoluteUri;

        if (OverrideForTests is not null)
        {
            OverrideForTests(normalized);
            return true;
        }

        try
        {
            Process.Start(new ProcessStartInfo(normalized) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryOpenFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return false;
        }

        // P2R-M3:规范化并去掉非根目录尾部 \/ ,避免作为参数传递时尾部反斜杠被转义。
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch
        {
            return false;
        }
        var root = Path.GetPathRoot(fullPath);
        if (!string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
        {
            fullPath = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        if (OverrideForTests is not null)
        {
            OverrideForTests(fullPath);
            return true;
        }

        try
        {
            // M-19:不经 shell 拼接参数,用 ArgumentList 传递规范化后的绝对路径,
            // 避免尾部反斜杠在引号字符串中被转义导致打开错误位置
            var startInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "explorer.exe"),
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add(fullPath);
            Process.Start(startInfo);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
