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

        if (OverrideForTests is not null)
        {
            OverrideForTests(url);
            return true;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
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

        if (OverrideForTests is not null)
        {
            OverrideForTests(path);
            return true;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }
}
