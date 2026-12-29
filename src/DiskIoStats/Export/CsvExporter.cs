using System.Globalization;
using System.IO;
using System.Text;
using DiskIoStats.Helpers;
using DiskIoStats.Models;

namespace DiskIoStats.Export;

/// <summary>
/// CSV 日志写入器:缓冲批量 flush、按大小滚动、可 Dispose 释放残留缓冲。
/// 字段顺序固定:Timestamp,Disk,ReadBytesPerSec,WriteBytesPerSec,AccumulatedReadBytes,AccumulatedWriteBytes。
/// 时间为 ISO 8601 本地时间(带时区偏移);数值用 InvariantCulture 写入以避免千分位逗号破坏 CSV。
/// 缺失值用空字符串占位而非省略列(当前实现两个参数均非空,空值兜底为后续扩展保留)。
/// 写入句柄使用 FileShare.Read 允许外部程序在运行期间只读查看 CSV。
/// 故障重试策略(M-12 增强):OpenWriter/WriteLine/Flush 失败后关闭 writer,按指数退避
/// (5s -> 30s -> 5min)延迟重试,避免每次采样都尝试重开文件导致 error.log 重复刷屏。
/// </summary>
public sealed class CsvExporter : IDisposable
{
    public const string HeaderLine =
        "Timestamp,Disk,ReadBytesPerSec,WriteBytesPerSec,AccumulatedReadBytes,AccumulatedWriteBytes";

    private readonly string _currentFilePath;
    private readonly int _flushInterval;
    private readonly CsvLogRollingPolicy _rollingPolicy;
    private readonly Func<Stream, StreamWriter> _writerFactory;
    private StreamWriter? _writer;
    private int _pendingCount;
    private bool _disposed;

    /// <summary>OpenWriter 失败是否已记录到 error.log,避免重复刷日志。</summary>
    private bool _openWriterErrorLogged;
    /// <summary>当前连续写入故障是否已记录,成功 Flush 后重置,避免磁盘满时刷日志。</summary>
    private bool _writerIoErrorLogged;

    /// <summary>
    /// 上次故障时间戳,用于指数退避判断:在退避窗口内不重试 OpenWriter,避免高频采样刷屏。
    /// </summary>
    private DateTime _lastFailureTime = DateTime.MinValue;
    /// <summary>
    /// 当前退避档索引(单一状态机,P2-1 修复):初始 -1 表示无退避;
    /// Open/Write/Flush 任一失败推进一档(0->1->2,封顶 2),成功后重置为 -1。
    /// </summary>
    private int _backoffIndex = -1;
    private static readonly int[] BackoffSteps = { 5, 30, 300 };

    /// <summary>
    /// CSV 写入是否健康(供 UI 绑定状态栏提示)。false 时表示当前文件不可写,
    /// 上层应在状态栏显示"CSV 写入失败"。恢复后自动回到 true。
    /// </summary>
    public bool IsHealthy => _writer is not null || !_hasPersistentFailure;
    private bool _hasPersistentFailure;

    /// <summary>最近一次故障的简短描述(供 UI 状态栏展示),健康时为 null。</summary>
    public string? LastFailureMessage { get; private set; }

    public CsvExporter(string directory, int flushInterval, long maxFileSizeBytes, int maxArchiveCount)
        : this(
            directory,
            flushInterval,
            maxFileSizeBytes,
            maxArchiveCount,
            stream => new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = false
            })
    {
    }

    internal CsvExporter(
        string directory,
        int flushInterval,
        long maxFileSizeBytes,
        int maxArchiveCount,
        Func<Stream, StreamWriter> writerFactory)
    {
        // 目录不存在自动创建;失败抛出由调用方决定是否降级
        Directory.CreateDirectory(directory);

        _currentFilePath = Path.Combine(directory, CsvLogRollingPolicy.ActiveFileName);
        _writerFactory = writerFactory ?? throw new ArgumentNullException(nameof(writerFactory));
        // flushInterval <= 0 视为每次都 flush(等价于 1),避免永远不 flush
        _flushInterval = flushInterval < 1 ? 1 : flushInterval;
        _rollingPolicy = new CsvLogRollingPolicy(directory, maxFileSizeBytes, maxArchiveCount);

        // 启动时若已有活动文件已超上限,先滚动再追加,避免在超大文件上继续追加
        if (_rollingPolicy.ShouldRoll(_currentFilePath))
        {
            _rollingPolicy.Roll(_currentFilePath);
        }

        // 懒加载:不在构造函数中调 OpenWriter,避免构造期间抛出可恢复异常导致状态不一致。
        // 首次 Append/Flush 时按需 OpenWriter,失败走退避路径。
    }

    /// <summary>
    /// 追加一行采样记录。内部累计计数,达到 flushInterval 才真正落盘。
    /// </summary>
    public void Append(DiskSample sample, DiskAccumulator accumulator)
    {
        if (_disposed)
        {
            return;
        }
        // M-12:writer 为 null 时按退避策略尝试重建(上次写入失败后已关闭)
        if (_writer is null)
        {
            if (!TryReopenWriterWithBackoff())
            {
                return;
            }
        }

        // 时间 ISO 8601 本地;速率与累计量用 InvariantCulture 避免逗号千分位
        var line = string.Join(',',
            sample.Timestamp.ToString("o", CultureInfo.InvariantCulture),
            EscapeField(sample.DiskId),
            sample.ReadBytesPerSec.ToString(CultureInfo.InvariantCulture),
            sample.WriteBytesPerSec.ToString(CultureInfo.InvariantCulture),
            accumulator.SinceStartReadBytes.ToString(CultureInfo.InvariantCulture),
            accumulator.SinceStartWriteBytes.ToString(CultureInfo.InvariantCulture));

        try
        {
            _writer!.WriteLine(line);
            _pendingCount++;
            if (_pendingCount >= _flushInterval)
            {
                Flush();
            }
        }
        catch (Exception ex)
        {
            // M-12:写入失败(磁盘满/独占等)后关闭 writer,下次 Append 按 Backoff 重建,
            // 避免 StreamWriter 进入 faulted 状态后持续失败导致余下时间全部停止写 CSV。
            HandleWriterFailure(ex, "CsvExporter.Append");
        }
    }

    /// <summary>
    /// 把缓冲写入磁盘并检查是否需要滚动归档。
    /// </summary>
    public void Flush()
    {
        if (_disposed)
        {
            return;
        }
        // M-12:writer 为 null 时按退避策略尝试重建
        if (_writer is null)
        {
            if (!TryReopenWriterWithBackoff()) return;
        }

        try
        {
            _writer!.Flush();
        }
        catch (Exception ex)
        {
            // M-12:Flush 失败同样关闭 writer,下次按 Backoff 重建
            HandleWriterFailure(ex, "CsvExporter.Flush");
            return;
        }
        _pendingCount = 0;
        _writerIoErrorLogged = false;
        // 成功 Flush:重置退避,清除故障状态
        _backoffIndex = -1;
        _hasPersistentFailure = false;
        LastFailureMessage = null;

        // flush 后检查文件大小:达到上限则滚动归档,重新打开新文件继续写入
        if (_rollingPolicy.ShouldRoll(_currentFilePath))
        {
            CloseWriter();
            _rollingPolicy.Roll(_currentFilePath);
            OpenWriter();
        }
    }

    /// <summary>
    /// 按指数退避策略尝试重建 writer。在退避窗口内直接返回 false,避免高频采样刷屏。
    /// P2-1:用单一 _backoffIndex 驱动 BackoffSteps,避免 Open 与 Write/Flush 推进方式不一致导致跳档。
    /// </summary>
    private bool TryReopenWriterWithBackoff()
    {
        if (_backoffIndex >= 0)
        {
            var backoffSeconds = BackoffSteps[_backoffIndex];
            var elapsed = (DateTime.Now - _lastFailureTime).TotalSeconds;
            if (elapsed < backoffSeconds)
            {
                return false; // 仍在退避窗口内,跳过本次
            }
        }

        OpenWriter();
        return _writer is not null;
    }

    /// <summary>
    /// 打开(或重新打开)写入器。文件存在且非空则按追加模式打开,不重复写表头;
    /// 新文件或空文件则写入表头。
    /// </summary>
    private void OpenWriter()
    {
        Stream? stream = null;
        StreamWriter? writer = null;
        try
        {
            var needHeader = !File.Exists(_currentFilePath) || new FileInfo(_currentFilePath).Length == 0;
            // FileShare.Read:允许外部进程只读查看 CSV
            stream = new FileStream(_currentFilePath, FileMode.Append, FileAccess.Write, FileShare.Read);
            // 生产工厂使用 UTF-8 无 BOM；内部注入点让测试覆盖完整重开链路。
            writer = _writerFactory(stream);
            // writer 已接管 stream(StreamWriter.Dispose 会释放底层流),此后只负责释放 writer。
            stream = null;
            if (needHeader)
            {
                writer.WriteLine(HeaderLine);
            }
            // M-3:表头写入等全部成功后再提交 _writer;失败路径由 catch 释放本地 writer,
            // 避免半初始化 writer 泄漏文件句柄或残留在 _writer 上。
            _writer = writer;
            writer = null;
            // 打开成功:重置错误标志,使下次失败可再次记录。
            // P1 复审:不在此处重置 _backoffIndex--仅"打开文件成功"不代表数据已落盘,
            // 若随后 WriteLine/Flush 持续失败,HandleWriterFailure 需能从当前档继续推进到 30/300,
            // 而非每次被 OpenWriter 重置回 -1 再卡在第一档 5s。退避仅在 Flush 成功后重置。
            _openWriterErrorLogged = false;
            _hasPersistentFailure = false;
            LastFailureMessage = null;
        }
        catch (Exception ex)
        {
            // 清理半初始化资源:有 writer 时由 writer 释放(其持有 stream),否则释放已打开的 stream。
            try
            {
                if (writer is not null)
                {
                    writer.Dispose();
                }
                else if (stream is not null)
                {
                    stream.Dispose();
                }
            }
            catch
            {
                // 释放失败不覆盖原始打开异常
            }

            // 打开失败(权限/路径非法/文件被独占)置 null,后续 Append 按退避跳过;
            // 至少记录一次到 error.log,使故障可诊断而非完全无感知
            _writer = null;
            // P2-1:统一用 AdvanceBackoff 推进退避档(5->30->300),不重复公式导致跳档
            AdvanceBackoff();
            _hasPersistentFailure = true;
            LastFailureMessage = ex.Message;
            if (!_openWriterErrorLogged)
            {
                _openWriterErrorLogged = true;
                ErrorLogger.Log(ex, "CsvExporter.OpenWriter");
            }
        }
    }

    private void CloseWriter()
    {
        var writer = _writer;
        _writer = null;
        if (writer is null)
        {
            return;
        }

        try
        {
            writer.Flush();
        }
        catch
        {
            // Flush 失败仍必须继续 Dispose，避免底层文件句柄泄漏。
        }

        try
        {
            writer.Dispose();
        }
        catch
        {
            // 关闭路径不再抛出，后续由退避重建 writer。
        }
    }

    private void HandleWriterFailure(Exception exception, string operation)
    {
        CloseWriter();
        // P2-1:统一用 AdvanceBackoff 推进退避档(5->30->300),与 OpenWriter 共用同一状态机
        AdvanceBackoff();
        _hasPersistentFailure = true;
        LastFailureMessage = exception.Message;
        if (_writerIoErrorLogged)
        {
            return;
        }

        _writerIoErrorLogged = true;
        ErrorLogger.Log(exception, operation);
    }

    /// <summary>
    /// 推进退避档位(P2-1 单一状态机):首次失败进到 0(5s),后续 1(30s)、2(300s)封顶。
    /// Open/Write/Flush 失败共用,确保不会因不同推进公式导致跳档。
    /// </summary>
    private void AdvanceBackoff()
    {
        _backoffIndex = _backoffIndex < 0
            ? 0
            : Math.Min(_backoffIndex + 1, BackoffSteps.Length - 1);
        _lastFailureTime = DateTime.Now;
    }

    /// <summary>
    /// CSV 字段转义:包含逗号、引号、换行时用双引号包裹,内部双引号翻倍;
    /// 字符串以公式起始字符开头时前置单引号中和,防 CSV 公式注入(CWE-1236)。
    /// 当前 DiskId 通常是 "C:" 等盘符不会触发,但保留以应对未来扩展。
    /// P2R-M1:中和逻辑复用 HistoryCsvWriter.NeutralizeFormulaInjection,避免重复实现漂移。
    /// </summary>
    private static string EscapeField(string field)
    {
        if (string.IsNullOrEmpty(field))
        {
            return field;
        }
        var neutralized = HistoryCsvWriter.NeutralizeFormulaInjection(field);
        if (neutralized.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0)
        {
            return neutralized;
        }
        return "\"" + neutralized.Replace("\"", "\"\"") + "\"";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        // M-3:退出前仅刷出并关闭当前 writer,确保不丢数据;
        // writer 为 null 时不得调用 Flush/OpenWriter 重开一个空新文件再关闭。
        if (_writer is null)
        {
            return;
        }
        try
        {
            _writer.Flush();
        }
        catch
        {
            // Flush 失败仍继续关闭,避免底层文件句柄泄漏
        }
        CloseWriter();
    }
}
