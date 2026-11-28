using System.IO;
using System.Text;
using System.Text.Json;
using DiskIoStats.Anomaly;
using DiskIoStats.History;

namespace DiskIoStats.Export;

/// <summary>按范围导出历史 JSON（日报与异常事件）。按日导出时数据量小，一次序列化即可。</summary>
public static class JsonHistoryExporter
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true
    };

    public static void Write(
        Stream stream,
        DateTime from,
        DateTime to,
        IReadOnlyList<DailySummary> daily,
        IReadOnlyList<AnomalyEvent> events)
    {
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true);
        var payload = new HistoryExportDocument
        {
            From = from.ToString("yyyy-MM-dd"),
            To = to.ToString("yyyy-MM-dd"),
            DailySummaries = daily,
            AnomalyEvents = events
        };
        writer.Write(JsonSerializer.Serialize(payload, Options));
        writer.Flush();
    }

    private sealed class HistoryExportDocument
    {
        public string From { get; set; } = "";
        public string To { get; set; } = "";
        public IReadOnlyList<DailySummary> DailySummaries { get; set; } = Array.Empty<DailySummary>();
        public IReadOnlyList<AnomalyEvent> AnomalyEvents { get; set; } = Array.Empty<AnomalyEvent>();
    }
}
