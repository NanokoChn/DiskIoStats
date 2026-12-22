using System.IO;
using DiskIoStats.Localization;

namespace DiskIoStats.Support;

/// <summary>整目录就地覆盖安装前的可写性与磁盘空间检查。</summary>
internal static class UpdateInstallEligibility
{
    public const string ErrorNotWritable = "not_writable";
    public const string ErrorInsufficientSpace = "insufficient_space";
    public const long MinimumFreeBytes = 300L * 1024 * 1024;
    private const string ProbePrefix = ".diskiostats-write-test-";

    public static bool CanApplyInPlace(string? appDir, long zipSizeBytes, out string errorCode, out string message)
    {
        errorCode = "";
        message = "";

        if (string.IsNullOrWhiteSpace(appDir) || !Directory.Exists(appDir))
        {
            errorCode = ErrorNotWritable;
            message = L.Get("Support.GitHub.NotWritable");
            return false;
        }

        var probePath = Path.Combine(appDir, ProbePrefix + Guid.NewGuid().ToString("N"));
        try
        {
            using (var stream = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.WriteByte(0);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            errorCode = ErrorNotWritable;
            message = L.Get("Support.GitHub.NotWritable");
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(probePath))
                {
                    File.Delete(probePath);
                }
            }
            catch
            {
                // 探测文件删除失败不影响判定。
            }
        }

        var requiredBytes = ComputeRequiredFreeBytes(zipSizeBytes);
        if (!HasEnoughSpace(appDir, requiredBytes) || !HasEnoughSpace(Path.GetTempPath(), requiredBytes))
        {
            errorCode = ErrorInsufficientSpace;
            message = L.Get("Support.GitHub.InsufficientSpace");
            return false;
        }

        return true;
    }

    private static long ComputeRequiredFreeBytes(long zipSizeBytes)
    {
        if (zipSizeBytes <= 0)
        {
            return MinimumFreeBytes;
        }

        if (zipSizeBytes > long.MaxValue / 3)
        {
            return long.MaxValue;
        }

        return Math.Max(zipSizeBytes * 3L, MinimumFreeBytes);
    }

    private static bool HasEnoughSpace(string path, long requiredBytes)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root))
            {
                return true;
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                return true;
            }

            return drive.AvailableFreeSpace >= requiredBytes;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 无法获取 DriveInfo 时不误杀,跳过空间检查。
            return true;
        }
    }
}