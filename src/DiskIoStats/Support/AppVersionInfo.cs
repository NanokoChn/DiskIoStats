using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace DiskIoStats.Support;

/// <summary>从主程序集读取单一来源版本(Directory.Build.props)。</summary>
internal static class AppVersionInfo
{
    private static readonly Assembly Assembly = typeof(AppVersionInfo).Assembly;

    public static string InformationalVersion { get; } =
        Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? Assembly.GetName().Version?.ToString()
        ?? "0.0.0";

    public static string FileVersion { get; } =
        Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version
        ?? InformationalVersion;

    public static int Build { get; } = ReadBuild();

    public static string Channel { get; } =
        InformationalVersion.Contains("-beta", StringComparison.OrdinalIgnoreCase)
        || InformationalVersion.Contains("-rc", StringComparison.OrdinalIgnoreCase)
            ? "beta"
            : "stable";

    public static bool HasNetworkOrigin => SupportEndpoints.IsHttpsOrigin(SupportEndpoints.Origin);

    public static string? ReadTraceHostFileVersion(string? traceHostPath)
    {
        if (traceHostPath is not { Length: > 0 } path || !File.Exists(path))
        {
            return null;
        }

        try
        {
            return FileVersionInfo.GetVersionInfo(path).FileVersion;
        }
        catch
        {
            return null;
        }
    }

    private static int ReadBuild()
    {
        var value = Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "DiskIoStats.Build")
            ?.Value;
        return int.TryParse(value, out var build) && build > 0 ? build : 0;
    }
}
