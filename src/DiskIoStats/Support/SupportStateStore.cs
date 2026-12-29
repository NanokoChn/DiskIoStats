using System.IO;
using System.Text.Json;
using DiskIoStats.Helpers;

namespace DiskIoStats.Support;

/// <summary>读写 %AppData%\DiskIoStats\support-state.json。首次生成 InstallId 立即落盘。</summary>
internal static class SupportStateStore
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static string? _directoryOverride;
    private static SupportState? _cached;

    internal static string? DirectoryOverride
    {
        get => _directoryOverride;
        set
        {
            lock (Gate)
            {
                _directoryOverride = value;
                _cached = null;
            }
        }
    }

    internal static string CurrentDirectory =>
        _directoryOverride
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DiskIoStats");

    internal static string CurrentFilePath => Path.Combine(CurrentDirectory, "support-state.json");

    public static SupportState Load()
    {
        lock (Gate)
        {
            if (_cached is not null)
            {
                // M-15:返回副本,避免调用方就地改写共享缓存导致其他线程读到脏数据
                return _cached.Clone();
            }

            SupportState state;
            try
            {
                if (File.Exists(CurrentFilePath))
                {
                    var json = File.ReadAllText(CurrentFilePath);
                    state = JsonSerializer.Deserialize<SupportState>(json, JsonOptions) ?? new SupportState();
                }
                else
                {
                    state = new SupportState();
                }
            }
            catch (Exception ex)
            {
                ErrorLogger.Log(ex, "SupportStateStore.Load");
                state = new SupportState();
            }

            var needsSave = false;
            if (string.IsNullOrWhiteSpace(state.InstallId) || !Guid.TryParse(state.InstallId, out _))
            {
                state.InstallId = Guid.NewGuid().ToString("D");
                needsSave = true;
            }

            if (state.LastNotifiedBuild < 0)
            {
                state.LastNotifiedBuild = 0;
                needsSave = true;
            }

            if (state.FailedUpdateStreak < 0)
            {
                state.FailedUpdateStreak = 0;
                needsSave = true;
            }

            if (state.GitHubFailedUpdateStreak < 0)
            {
                state.GitHubFailedUpdateStreak = 0;
                needsSave = true;
            }

            _cached = state.Clone();
            if (needsSave)
            {
                SaveCore(state);
            }

            return state.Clone();
        }
    }

    public static bool Save(SupportState state)
    {
        lock (Gate)
        {
            // M-15:仅落盘成功后才更新内存缓存,避免写入失败污染缓存
            var saved = SaveCore(state);
            if (saved)
            {
                _cached = state.Clone();
            }

            return saved;
        }
    }

    /// <summary>测试隔离:清空缓存。不删文件。</summary>
    internal static void ResetCache()
    {
        lock (Gate)
        {
            _cached = null;
        }
    }

    private static bool SaveCore(SupportState state)
    {
        try
        {
            Directory.CreateDirectory(CurrentDirectory);
            var tmp = CurrentFilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOptions));
            File.Move(tmp, CurrentFilePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "SupportStateStore.Save");
            return false;
        }
    }
}
