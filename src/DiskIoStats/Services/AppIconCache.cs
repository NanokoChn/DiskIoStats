using System.Collections.Concurrent;
using System.Drawing;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DiskIoStats.Services;

/// <summary>
/// 进程 exe 图标缓存。按 exe 路径提取图标一次并缓存为 ImageSource。
/// 提取失败(权限不足/文件不存在/已退出)返回 null,UI 降级为不显示图标。
/// L-02:加容量上限 + LRU 淘汰,避免长期运行且应用/路径变化频繁时内存缓慢增长。
/// </summary>
public static class AppIconCache
{
    /// <summary>缓存容量上限(LRU)。</summary>
    private const int MaxCapacity = 256;
    /// <summary>M-17:Windows 路径不区分大小写,与 _lruNodes 使用同一比较器,避免同一 exe 重复提取并占满容量。</summary>
    private static readonly ConcurrentDictionary<string, ImageSource?> _cache =
        new(StringComparer.OrdinalIgnoreCase);
    /// <summary>LRU 访问顺序记录(key 按最近访问追加,超出容量时移除头部)。</summary>
    private static readonly object _lruLock = new();
    private static readonly LinkedList<string> _lruOrder = new();
    private static readonly Dictionary<string, LinkedListNode<string>> _lruNodes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 按 exe 路径获取 16x16 图标。路径无效或提取失败返回 null。
    /// 线程安全,同一路径只提取一次。
    /// </summary>
    public static ImageSource? GetIcon(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return null;
        }

        // 性能补救:已缓存的路径直接返回,跳过 GetOrAdd 工厂和 TouchLru 加锁。
        // 绝大多数进程采样轮次中路径不变,此处命中率高,避免每进程每次加锁。
        if (_cache.TryGetValue(executablePath, out var cached))
        {
            // 已缓存:仅更新 LRU 访问顺序(轻量操作)
            TouchLruUpdate(executablePath);
            return cached;
        }

        // 首次访问或已被 LRU 淘汰:提取图标并加入缓存
        ImageSource? icon = null;
        try
        {
            if (File.Exists(executablePath))
            {
                using var extractedIcon = Icon.ExtractAssociatedIcon(executablePath);
                if (extractedIcon is not null)
                {
                    // 转换为 BitmapSource 并冻结,使跨线程可用
                    var bitmap = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                        extractedIcon.Handle,
                        System.Windows.Int32Rect.Empty,
                        BitmapSizeOptions.FromWidthAndHeight(16, 16));
                    bitmap.Freeze();
                    icon = bitmap;
                }
            }
        }
        catch
        {
            // 权限不足/文件锁定/格式异常:降级为无图标
        }

        return TouchLruAdd(executablePath, icon);
    }

    /// <summary>已缓存路径更新 LRU 访问顺序(移到链表尾部)。</summary>
    private static void TouchLruUpdate(string path)
    {
        lock (_lruLock)
        {
            if (_lruNodes.TryGetValue(path, out var node))
            {
                _lruOrder.Remove(node);
                _lruOrder.AddLast(node);
            }
        }
    }

    /// <summary>
    /// 新加入缓存的路径与图标在同一把锁内写入,并淘汰超容量条目,保证 _cache 与 LRU 容量一致。
    /// P2R-M5:并发未命中时可能已有其它线程写入有效图标,不得用后到的 null 覆盖;
    /// 返回最终缓存值(既有有效图标优先),避免把刚失败的 null 返回给调用方。
    /// </summary>
    private static ImageSource? TouchLruAdd(string path, ImageSource? icon)
    {
        lock (_lruLock)
        {
            if (_lruNodes.TryGetValue(path, out var existing))
            {
                _cache.TryGetValue(path, out var current);
                if (current is null && icon is not null)
                {
                    _cache[path] = icon;
                    current = icon;
                }
                if (!ReferenceEquals(_lruOrder.Last, existing))
                {
                    _lruOrder.Remove(existing);
                    _lruOrder.AddLast(existing);
                }
                return current;
            }

            _cache[path] = icon;
            var node = _lruOrder.AddLast(path);
            _lruNodes[path] = node;

            while (_lruOrder.Count > MaxCapacity)
            {
                var oldest = _lruOrder.First;
                if (oldest is null) break;
                _lruOrder.RemoveFirst();
                _lruNodes.Remove(oldest.Value);
                _cache.TryRemove(oldest.Value, out _);
            }

            return icon;
        }
    }
}
