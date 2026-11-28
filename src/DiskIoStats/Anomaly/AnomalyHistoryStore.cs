using System.IO;
using System.Text.Json;
using DiskIoStats.Helpers;

namespace DiskIoStats.Anomaly;

public sealed class AnomalyHistoryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _historyPath;
    private readonly string _suppressionPath;

    public AnomalyHistoryStore(string? baseDirectory = null)
    {
        var directory = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DiskIoStats");
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex)
        {
            // 目录不可创建(路径被文件占用/无权限)时降级:后续 Load 返回空列表,不阻断启动。
            ErrorLogger.Log(ex, "AnomalyHistoryStore.CreateDirectory");
        }
        _historyPath = Path.Combine(directory, "anomaly-events.json");
        _suppressionPath = Path.Combine(directory, "anomaly-suppressions.json");
    }

    public List<AnomalyEvent> LoadEvents()
    {
        return Load<List<AnomalyEvent>>(_historyPath) ?? new List<AnomalyEvent>();
    }

    public List<SuppressionRule> LoadSuppressions()
    {
        return Load<List<SuppressionRule>>(_suppressionPath) ?? new List<SuppressionRule>();
    }

    public void SaveEvents(IReadOnlyList<AnomalyEvent> events)
    {
        Save(_historyPath, events);
    }

    // P2-6:SaveSuppressions 已删除(只有定义无调用,死代码)。
    // 抑制规则持久化已迁移到 SQLite(HistoryStore.UpsertSuppressionRule)。
    // LoadSuppressions 保留:启动迁移路径仍需读取旧 JSON(anomaly-suppressions.json)。

    private static T? Load<T>(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return default;
            }

            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, $"AnomalyHistoryStore.Load<{typeof(T).Name}>");
            return default;
        }
    }

    private static void Save<T>(string path, T value)
    {
        try
        {
            var json = JsonSerializer.Serialize(value, JsonOptions);
            // 原子替换:File.Move 在 NTFS 同卷下使用 MoveFileEx,比 Copy+Delete 更安全。
            // 临时文件名带 GUID 后缀,避免并发 Task.Run 写同一 .tmp 互相覆盖(H-01)。
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, $"AnomalyHistoryStore.Save<{typeof(T).Name}>");
            // History persistence is useful but must not interrupt monitoring.
        }
    }
}
