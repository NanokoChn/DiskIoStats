using System.Runtime.InteropServices;
using DiskIoStats.Attribution.Contracts;

namespace DiskIoStats.Attribution.Core;

/// <summary>
/// 基于 QueryDosDevice 的 NT 设备路径 → 逻辑盘符解析器。
///
/// 启动时调用 QueryDosDevice 获取所有盘符及其 NT 设备路径,建立映射表:
///   C:  → \Device\HarddiskVolume3
///   D:  → \Device\HarddiskVolume5
/// 收到 ETW FileIOName 事件的 NT 路径(如 \Device\HarddiskVolume3\work\a.bin)时,
/// 按最长前缀匹配解析为 C:。
///
/// 无盘符卷、UNC 路径(\\server\share)、裸文件名、无法识别路径 → Unknown(Low 置信度)。
/// </summary>
public sealed class QueryDosDeviceDriveResolver : ILogicalDriveResolver
{
    // FileIOName payloads are observed as either NT device paths or DOS paths on supported Windows builds.
    private const int MaxPathChars = 32768;

    /// <summary>NT 设备路径 → 盘符 的前缀映射,按 NT 路径长度降序排列(最长前缀优先匹配)。</summary>
    private volatile KeyValuePair<string, string>[] _prefixMap = Array.Empty<KeyValuePair<string, string>>();

    public QueryDosDeviceDriveResolver()
    {
        Refresh();
    }

    /// <summary>
    /// 测试专用构造:直接注入 NT 设备前缀 → 盘符映射(跳过 QueryDosDevice 调用)。
    /// 仅 DiskIoStats.Tests 通过 InternalsVisibleTo 使用,生产环境使用无参构造。
    /// </summary>
    internal QueryDosDeviceDriveResolver(IEnumerable<KeyValuePair<string, string>> prefixMap)
    {
        var map = new List<KeyValuePair<string, string>>(prefixMap);
        // 与 Refresh 一致:按 NT 路径长度降序排序,确保最长前缀优先匹配
        map.Sort((a, b) => b.Key.Length.CompareTo(a.Key.Length));
        _prefixMap = map.ToArray();
    }

    public void Refresh()
    {
        ApplyRefreshedMap(QueryAllDriveMappings());
    }

    /// <summary>
    /// 测试 seam:用自定义映射来源执行一次刷新。
    /// provider 抛异常或返回空集合等价于枚举失败,用于验证"失败保留旧映射"。
    /// </summary>
    internal void RefreshFromProvider(Func<IReadOnlyList<KeyValuePair<string, string>>> provider)
    {
        List<KeyValuePair<string, string>> map;
        try
        {
            var provided = provider() ?? Array.Empty<KeyValuePair<string, string>>();
            map = new List<KeyValuePair<string, string>>(provided);
        }
        catch
        {
            map = new List<KeyValuePair<string, string>>();
        }
        ApplyRefreshedMap(map);
    }

    /// <summary>
    /// 逐盘枚举 NT 设备映射:Environment.GetLogicalDrives() 发现盘符,
    /// 逐个调用 QueryDosDevice(driveLetter, ...) 查询(避免无界 QueryDosDevice(null) 超出 32K 缓冲)。
    /// 任一步失败只跳过该项;整轮异常返回空列表,由 ApplyRefreshedMap 决定是否保留旧映射。
    /// </summary>
    private static List<KeyValuePair<string, string>> QueryAllDriveMappings()
    {
        var map = new List<KeyValuePair<string, string>>();
        var buffer = new char[MaxPathChars];

        try
        {
            var drives = Environment.GetLogicalDrives();
            foreach (var rawDrive in drives)
            {
                if (string.IsNullOrWhiteSpace(rawDrive)) continue;

                // GetLogicalDrives 返回 "C:\" 形式,去掉尾部反斜杠得到 "C:"
                var drive = rawDrive.TrimEnd('\\', '/');
                if (drive.Length != 2 || drive[1] != ':') continue;
                drive = char.ToUpperInvariant(drive[0]) + ":";

                uint pathChars;
                try
                {
                    pathChars = QueryDosDevice(drive, buffer, buffer.Length);
                }
                catch
                {
                    continue;
                }
                if (pathChars == 0) continue;

                var ntPaths = ParseNullSeparatedStrings(buffer, (int)pathChars);
                foreach (var ntPath in ntPaths)
                {
                    if (!string.IsNullOrEmpty(ntPath))
                    {
                        map.Add(new(ntPath, drive));
                    }
                }
            }
        }
        catch
        {
            // 盘符枚举失败:返回空列表(由 ApplyRefreshedMap 保留既有映射)
        }

        return map;
    }

    private void ApplyRefreshedMap(List<KeyValuePair<string, string>> map)
    {
        // 整轮枚举失败或结果为空且已有非空 _prefixMap:保留旧映射,不清空
        if (map.Count == 0 && _prefixMap.Length > 0)
        {
            return;
        }

        // 按 NT 路径长度降序排序:最长前缀优先匹配
        // 场景:\Device\HarddiskVolume3 比 \Device\HarddiskVolume3ShadowCopy1 短,
        // 若短前缀在前会误匹配。降序确保最长匹配。
        map.Sort((a, b) => b.Key.Length.CompareTo(a.Key.Length));
        _prefixMap = map.ToArray();
    }

    /// <summary>
    /// 解析 NT 设备路径为逻辑盘符(最长前缀匹配)。
    /// </summary>
    public DriveResolution Resolve(string? ntPath)
    {
        if (string.IsNullOrWhiteSpace(ntPath)) return DriveResolution.Unknown;

        var path = ntPath;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            path = path[4..];
        }
        else if (path.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            path = path[4..];
        }

        // 新版 Windows 内核会话可能直接提供 DOS 路径（C:\...），而非 NT 设备路径。
        // 此时无需 QueryDosDevice 映射；UNC/卷 GUID 路径仍保持 Unknown。
        if (path.Length >= 2
            && char.IsAsciiLetter(path[0])
            && path[1] == ':'
            && (path.Length == 2 || path[2] == '\\' || path[2] == '/'))
        {
            return DriveResolution.Resolved(string.Concat(char.ToUpperInvariant(path[0]), ':'));
        }

        var map = _prefixMap;
        foreach (var kv in map)
        {
            if (MatchesDevicePrefix(path, kv.Key))
            {
                return DriveResolution.Resolved(kv.Value);
            }
        }
        return DriveResolution.Unknown;
    }

    /// <summary>
    /// 将 NT 设备路径转换为用户可读的 DOS 路径(如 C:\Users\file.txt)。
    /// 复用 Resolve 的前缀匹配逻辑:找到 NT 设备前缀后用盘符替换。
    /// 无法转换时(网络路径 \Device\Mup\...、裸文件名等)返回原始路径。
    /// </summary>
    public string? TryConvertToDosPath(string? ntPath)
    {
        if (string.IsNullOrWhiteSpace(ntPath)) return ntPath;

        var path = ntPath;
        // 去掉 NT 对象前缀
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            path = path[4..];
        }
        else if (path.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            path = path[4..];
        }

        // 已经是 DOS 路径(C:\...) — 直接返回
        if (path.Length >= 2
            && char.IsAsciiLetter(path[0])
            && path[1] == ':'
            && (path.Length == 2 || path[2] == '\\' || path[2] == '/'))
        {
            return char.ToUpperInvariant(path[0]) + ":" + path.Substring(2);
        }

        // NT 设备路径:用最长前缀匹配找到盘符,替换前缀部分
        var map = _prefixMap;
        foreach (var kv in map)
        {
            if (MatchesDevicePrefix(path, kv.Key))
            {
                var remainder = path[kv.Key.Length..];
                // 确保替换后路径格式正确: \Device\HarddiskVolume3\Users\... → C:\Users\...
                // 如果 remainder 以 \ 开头,直接拼接;否则补一个 \
                if (remainder.Length == 0)
                    return kv.Value + @"\";
                if (remainder[0] == '\\' || remainder[0] == '/')
                    return kv.Value + remainder;
                return kv.Value + @"\" + remainder;
            }
        }

        // 无法转换(网络路径、裸文件名等):返回去前缀后的原始路径
        return path;
    }

    /// <summary>
    /// 一次调用同时返回盘符解析结果 + DOS 路径(修复:原 Resolve + TryConvertToDosPath 各扫描一次前缀表)。
    /// 单次扫描前缀表,高频回调内避免重复匹配,降低 ETW 高负载下的 CPU 和锁竞争。
    /// </summary>
    public (DriveResolution resolution, string? dosPath) ResolveWithDosPath(string? ntPath)
    {
        if (string.IsNullOrWhiteSpace(ntPath)) return (DriveResolution.Unknown, ntPath);

        var path = ntPath;
        // 去掉 NT 对象前缀
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            path = path[4..];
        }
        else if (path.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            path = path[4..];
        }

        // 已经是 DOS 路径(C:\...) — 直接返回
        if (path.Length >= 2
            && char.IsAsciiLetter(path[0])
            && path[1] == ':'
            && (path.Length == 2 || path[2] == '\\' || path[2] == '/'))
        {
            var drive = string.Concat(char.ToUpperInvariant(path[0]), ':');
            var dosPath = drive + path.Substring(2);
            return (DriveResolution.Resolved(drive), dosPath);
        }

        // NT 设备路径:单次最长前缀匹配,同时构造 resolution 和 dosPath
        var map = _prefixMap;
        foreach (var kv in map)
        {
            if (MatchesDevicePrefix(path, kv.Key))
            {
                var remainder = path[kv.Key.Length..];
                string dosPath;
                if (remainder.Length == 0)
                    dosPath = kv.Value + @"\";
                else if (remainder[0] == '\\' || remainder[0] == '/')
                    dosPath = kv.Value + remainder;
                else
                    dosPath = kv.Value + @"\" + remainder;
                return (DriveResolution.Resolved(kv.Value), dosPath);
            }
        }

        // 无法解析:resolution=Unknown, dosPath=去前缀后的原始路径
        return (DriveResolution.Unknown, path);
    }

    /// <summary>
    /// H-8: 设备前缀匹配必须带路径分隔符边界校验。
    /// 仅检查 StartsWith 时,\Device\HarddiskVolume1 会误匹配 \Device\HarddiskVolume10\... 或
    /// \Device\HarddiskVolume1ShadowCopy1\...(并拼出伪造 DOS 路径 C:\0\...、C:\ShadowCopy1\...)。
    /// 要求前缀之后为字符串结尾或 \ / 分隔符;前缀本身以分隔符结尾时边界已自带,直接放行。
    /// </summary>
    private static bool MatchesDevicePrefix(string path, string devicePrefix)
    {
        if (devicePrefix.Length == 0 || path.Length < devicePrefix.Length) return false;
        if (!path.StartsWith(devicePrefix, StringComparison.OrdinalIgnoreCase)) return false;
        if (devicePrefix.EndsWith('\\') || devicePrefix.EndsWith('/')) return true;
        return path.Length == devicePrefix.Length
            || path[devicePrefix.Length] == '\\'
            || path[devicePrefix.Length] == '/';
    }

    /// <summary>
    /// 解析 QueryDosDevice 返回的双 null 结尾字符串列表。
    /// 格式:"entry1\0entry2\0\0"
    /// </summary>
    private static List<string> ParseNullSeparatedStrings(char[] buffer, int length)
    {
        var result = new List<string>();
        int start = 0;
        for (int i = 0; i < length; i++)
        {
            if (buffer[i] == '\0')
            {
                if (i > start)
                {
                    result.Add(new string(buffer, start, i - start));
                }
                start = i + 1;
                // 双 null 结尾:连续两个 \0 表示列表结束
                if (start >= length || buffer[start] == '\0') break;
            }
        }
        return result;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string? lpDeviceName, char[] lpTargetPath, int ucchMax);
}
