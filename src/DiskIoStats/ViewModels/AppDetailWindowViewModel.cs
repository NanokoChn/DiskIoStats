using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskIoStats.Helpers;

namespace DiskIoStats.ViewModels;

/// <summary>
/// 应用详情弹窗 ViewModel(需求4/5)。
/// 承载「进程实例」页签(实例列表)和「实际读写文件」页签(30秒滚动窗口)。
/// 弹窗打开时实时刷新文件数据;关闭后不再维护窗口数据。
/// </summary>
public sealed partial class AppDetailWindowViewModel : ObservableObject
{
    /// <summary>滚动窗口保留时长(秒)。</summary>
    public const int RollingWindowSeconds = 30;

    /// <summary>滚动窗口最大条目数。</summary>
    public const int MaxEntries = 100;

    private readonly object _gate = new();
    private readonly Dictionary<string, RollingFileEntry> _entriesByKey = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>应用名(弹窗标题)。</summary>
    [ObservableProperty]
    private string _applicationName = string.Empty;

    /// <summary>是否处于高级精准定位运行中(决定文件页签可见性)。</summary>
    [ObservableProperty]
    private bool _isActualDiskAttributionRunning;

    /// <summary>进程实例列表(从选中 ProcessItemViewModel.Instances 同步)。</summary>
    public ObservableCollection<ProcessInstanceInfo> Instances { get; } = new();

    /// <summary>文件滚动窗口条目(按总 I/O 降序,UI 绑定)。</summary>
    public ObservableCollection<RollingFileEntry> Files { get; } = new();

    /// <summary>同步进程实例(从选中应用拉取)。</summary>
    public void SyncInstances(IEnumerable<ProcessInstanceInfo> instances)
    {
        Instances.Clear();
        foreach (var inst in instances)
        {
            Instances.Add(inst);
        }
    }

    /// <summary>
    /// 追加本采样窗口的文件 IO 数据(由 MainViewModel.RefreshActualDiskAttributionAsync 后调用)。
    /// 规范化路径去重、合并读写字节、更新最后访问时间、淘汰 &gt;30s、保留 Top 100。
    /// </summary>
    public void AppendFileSnapshot(IEnumerable<(string FilePath, long ReadBytes, long WriteBytes)> snapshot, DateTime observedAt)
    {
        lock (_gate)
        {
            foreach (var (filePath, readBytes, writeBytes) in snapshot)
            {
                if (string.IsNullOrEmpty(filePath)) continue;
                var normalized = NormalizePath(filePath);
                if (string.IsNullOrEmpty(normalized)) continue;

                if (_entriesByKey.TryGetValue(normalized, out var existing))
                {
                    // 同路径合并:累加读写字节、更新最后访问时间,保留首次解析的显示路径
                    existing.ReadBytes += readBytes;
                    existing.WriteBytes += writeBytes;
                    existing.LastSeenAt = observedAt;
                }
                else
                {
                    _entriesByKey[normalized] = new RollingFileEntry
                    {
                        NormalizedPath = normalized,
                        DisplayPath = filePath,
                        ReadBytes = readBytes,
                        WriteBytes = writeBytes,
                        FirstSeenAt = observedAt,
                        LastSeenAt = observedAt,
                        Drive = ExtractDrive(normalized)
                    };
                }
            }

            // 淘汰 >30s
            var cutoff = observedAt.AddSeconds(-RollingWindowSeconds);
            var stale = _entriesByKey.Where(kv => kv.Value.LastSeenAt < cutoff).Select(kv => kv.Key).ToList();
            foreach (var key in stale)
            {
                _entriesByKey.Remove(key);
            }

            // 按总 I/O 降序取 Top 100,刷新 UI 集合
            var sorted = _entriesByKey.Values
                .OrderByDescending(e => e.ReadBytes + e.WriteBytes)
                .Take(MaxEntries)
                .ToList();

            Files.Clear();
            foreach (var e in sorted)
            {
                Files.Add(e);
            }
        }
    }

    /// <summary>清空窗口数据(弹窗关闭后)。</summary>
    public void ClearWindow()
    {
        lock (_gate)
        {
            _entriesByKey.Clear();
            Files.Clear();
        }
    }

    /// <summary>
    /// P2复审:轻量清理过期条目(停止采样/无快照时也保证 30s 过期)。
    /// 由 MainWindow 的每秒 timer 调用,淘汰 LastSeenAt 早于 now-30s 的条目并刷新 UI 集合。
    /// </summary>
    public void PurgeExpired(DateTime now)
    {
        lock (_gate)
        {
            if (_entriesByKey.Count == 0) return;
            var cutoff = now.AddSeconds(-RollingWindowSeconds);
            var stale = _entriesByKey.Where(kv => kv.Value.LastSeenAt < cutoff).Select(kv => kv.Key).ToList();
            if (stale.Count == 0) return;
            foreach (var key in stale)
            {
                _entriesByKey.Remove(key);
            }
            var sorted = _entriesByKey.Values
                .OrderByDescending(e => e.ReadBytes + e.WriteBytes)
                .Take(MaxEntries)
                .ToList();
            Files.Clear();
            foreach (var e in sorted)
            {
                Files.Add(e);
            }
        }
    }

    /// <summary>路径规范化(需求5去重规则):去除 \\?\ 前缀、统一分隔符、大小写不敏感比较键。</summary>
    private static string NormalizePath(string path)
    {
        var p = path.Trim();
        // 去除 \\?\ 和 \??\ 等价前缀
        if (p.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase)) p = p[4..];
        else if (p.StartsWith(@"\??\", StringComparison.OrdinalIgnoreCase)) p = p[4..];
        // 统一分隔符 / -> \
        p = p.Replace('/', '\\');
        // 尝试 GetFullPath 规范化(. 和 ..),失败则用原值
        try
        {
            p = Path.GetFullPath(p);
        }
        catch
        {
            // 路径含非法字符或设备路径时保留规范化后的形式
        }
        // 比较键不区分大小写:盘符大写,其余保留原样(显示用 DisplayPath)
        if (p.Length >= 2 && p[1] == ':')
        {
            p = char.ToUpperInvariant(p[0]) + p[1..];
        }
        return p;
    }

    /// <summary>从路径提取盘符(如 C:)。</summary>
    private static string ExtractDrive(string path) =>
        path.Length >= 2 && path[1] == ':' ? path[..2] : string.Empty;

    /// <summary>打开文件所在位置(需求5):explorer /select,;文件已删除时退化为打开父目录;不可用禁用。
    /// P2复审:封装异常处理,非法设备路径/Explorer 启动失败等不冒泡到 UI。</summary>
    [RelayCommand]
    private void OpenFileLocation(RollingFileEntry? entry)
    {
        if (entry is null || string.IsNullOrEmpty(entry.DisplayPath)) return;
        TryOpenLocation(entry.DisplayPath);
    }

    /// <summary>尝试打开文件所在位置；预期的路径、权限、IO 与 Explorer 启动失败会记录日志且不阻断 UI。</summary>
    private static void TryOpenLocation(string displayPath)
    {
        try
        {
            string? targetPath = null;
            string? parentDir = null;

            // 解析路径与父目录；预期异常统一由外层记录，避免静默失败。
            if (File.Exists(displayPath))
            {
                targetPath = displayPath;
            }
            else if (Directory.Exists(displayPath))
            {
                targetPath = displayPath;
            }
            else
            {
                // 文件已删除:退化为父目录
                parentDir = Path.GetDirectoryName(displayPath);
            }

            string? openPath = targetPath ?? (parentDir is not null && Directory.Exists(parentDir) ? parentDir : null);
            if (openPath is null) return;

            bool selectFile = targetPath is not null && File.Exists(targetPath);
            var arguments = selectFile ? $"/select,\"{openPath}\"" : $"\"{openPath}\"";
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = arguments,
                UseShellExecute = true
            });
        }
        catch (Exception ex) when (ex is ArgumentException
            or SecurityException
            or UnauthorizedAccessException
            or IOException
            or Win32Exception
            or InvalidOperationException)
        {
            ErrorLogger.Log(ex, "AppDetailWindowViewModel.TryOpenLocation");
        }
    }
}

/// <summary>滚动文件条目(30秒窗口内聚合)。</summary>
public sealed class RollingFileEntry : ObservableObject
{
    public string NormalizedPath { get; set; } = string.Empty;
    public string DisplayPath { get; set; } = string.Empty;

    private long _readBytes;
    public long ReadBytes
    {
        get => _readBytes;
        set => SetProperty(ref _readBytes, value);
    }

    private long _writeBytes;
    public long WriteBytes
    {
        get => _writeBytes;
        set => SetProperty(ref _writeBytes, value);
    }

    public long TotalBytes => ReadBytes + WriteBytes;

    public DateTime FirstSeenAt { get; set; }
    public DateTime LastSeenAt { get; set; }

    public string Drive { get; set; } = string.Empty;

    /// <summary>最后访问时间显示文本。</summary>
    public string LastSeenText => LastSeenAt.ToString("HH:mm:ss");

    /// <summary>是否可打开所在位置(文件或父目录存在)。P2复审:异常安全,设备路径不抛。</summary>
    public bool CanOpenLocation
    {
        get
        {
            try
            {
                return File.Exists(DisplayPath) || Directory.Exists(DisplayPath)
                    || (Path.GetDirectoryName(DisplayPath) is string p && Directory.Exists(p));
            }
            catch (Exception ex) when (ex is ArgumentException
                or SecurityException
                or UnauthorizedAccessException
                or IOException)
            {
                ErrorLogger.Log(ex, "RollingFileEntry.CanOpenLocation");
                return false;
            }
        }
    }
}
