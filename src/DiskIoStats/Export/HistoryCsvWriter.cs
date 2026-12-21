using System.IO;
using System.Text;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;

namespace DiskIoStats.Export;

/// <summary>
/// 历史页 CSV 导出服务(P2-11f):统一趋势/异常/日报三种导出为可测试的后台写入。
/// 在后台线程构建内容并写入文件,捕获 UnauthorizedAccess/IOException 等常见 I/O 故障,
/// 失败时返回结构化结果而非抛出,供 UI 显示成功或失败提示。保留 UTF-8 BOM 和现有列格式。
/// </summary>
public static class HistoryCsvWriter
{
    /// <summary>
    /// 将文本内容写入指定路径。UTF-8 BOM,与历史导出原有行为一致。
    /// 返回 (success, errorMessage):成功时 errorMessage 为 null。
    /// 调用方负责在 UI 线程展示结果;此方法本身不涉及 Dispatcher。
    /// </summary>
    public static (bool Success, string? ErrorMessage) Write(string path, string content)
    {
        try
        {
            File.WriteAllText(path, content, new UTF8Encoding(true));
            return (true, null);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
        {
            // 可恢复的 I/O 故障:目录无权限、文件被占用、路径非法等。
            // 详细异常写本地错误日志,UI 只展示友好提示(不含完整路径/堆栈)。
            ErrorLogger.Log(ex, "HistoryCsvWriter.Write");
            return (false, GetUserFriendlyMessage(ex));
        }
        catch (Exception ex)
        {
            // 兜底:其他未预期异常同样记录,避免导出路径裸抛导致 UI 崩溃。
            ErrorLogger.Log(ex, "HistoryCsvWriter.Write");
            return (false, GetUserFriendlyMessage(ex));
        }
    }

    /// <summary>
    /// 把异常转为用户可读的简短提示。不含完整路径/堆栈,避免敏感信息泄露到 UI。
    /// </summary>
    private static string GetUserFriendlyMessage(Exception ex)
    {
        // 常见 I/O 错误给出可操作提示,其余给出通用失败提示。
        return ex switch
        {
            UnauthorizedAccessException => L.Get("History.CsvError.NoPermission"),
            DirectoryNotFoundException => L.Get("History.CsvError.DirectoryMissing"),
            IOException => L.Get("History.CsvError.FileInUse"),
            _ => L.Get("History.CsvError.Generic")
        };
    }

    /// <summary>CSV 字段转义:包含逗号、引号、换行时用双引号包裹,内部双引号翻倍。</summary>
    public static string EscapeCsv(string field)
    {
        if (string.IsNullOrEmpty(field)) return string.Empty;
        if (field.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0) return field;
        return "\"" + field.Replace("\"", "\"\"") + "\"";
    }
}
