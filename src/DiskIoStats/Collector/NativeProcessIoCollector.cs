using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using DiskIoStats.Models;
using Microsoft.Win32.SafeHandles;

namespace DiskIoStats.Collector;

/// <summary>
/// 使用 Windows GetProcessIoCounters 读取进程累计 I/O, 再按 PID 做差分计算速率。
/// 使用 SafeProcessHandle 替代原始 IntPtr,确保异步异常(ThreadAbortException 等)时句柄不会泄漏。
/// </summary>
public sealed class NativeProcessIoCollector : IProcessIoCollector
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private readonly ProcessIoRateTracker _rateTracker = new();

    // 类级别复用 StringBuilder,避免每进程每周期分配 32KB 造成 GC 压力。
    // GetSamples 在同一后台线程串行调用,无并发风险。
    private readonly StringBuilder _pathBuilder = new(32768);

    public IReadOnlyList<ProcessIoSample> GetSamples()
    {
        var now = DateTime.Now;
        var snapshots = new List<ProcessIoCounterSnapshot>();

        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                var pid = process.Id;
                var name = TryGetProcessName(process);
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                if (!TryGetProcessDetails(pid, out var counters, out var executablePath))
                {
                    continue;
                }

                var startTime = TryGetStartTime(process);
                snapshots.Add(new ProcessIoCounterSnapshot(
                    pid,
                    name,
                    executablePath,
                    counters.ReadTransferCount,
                    counters.WriteTransferCount,
                    now,
                    startTime));
            }
        }

        return _rateTracker.Update(snapshots);
    }

    public void DiscardRateBaseline() => _rateTracker.Reset();

    public void Dispose()
    {
        _rateTracker.Reset();
    }

    private static string? TryGetProcessName(Process process)
    {
        try
        {
            return process.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 读取进程启动时间。系统进程或权限不足时会抛 Win32Exception,捕获后返回 null。
    /// </summary>
    private static DateTime? TryGetStartTime(Process process)
    {
        try
        {
            return process.StartTime;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 使用 SafeProcessHandle 打开进程并读取 I/O 计数器和可执行路径。
    /// using 确定性释放句柄,避免依赖 GC 终结器导致采样周期内句柄堆积(H-02)。
    /// </summary>
    private bool TryGetProcessDetails(int pid, out IoCounters counters, out string? executablePath)
    {
        counters = default;
        executablePath = null;

        using var handle = OpenProcessSafe(ProcessQueryLimitedInformation, false, (uint)pid);
        if (handle.IsInvalid)
        {
            return false;
        }

        // GetProcessIoCounters 失败时提前返回,不查询路径(避免无效开销)
        if (!GetProcessIoCounters(handle.DangerousGetHandle(), out counters))
        {
            return false;
        }

        executablePath = TryQueryExecutablePath(handle.DangerousGetHandle());
        return true;
    }

    /// <summary>
    /// 查询进程完整可执行路径。复用类级别 StringBuilder 避免每进程分配 32KB。
    /// </summary>
    private string? TryQueryExecutablePath(IntPtr handle)
    {
        _pathBuilder.Clear();
        _pathBuilder.EnsureCapacity(32768);
        var size = _pathBuilder.Capacity;
        return QueryFullProcessImageName(handle, 0, _pathBuilder, ref size)
            ? _pathBuilder.ToString(0, size)
            : null;
    }

    /// <summary>
    /// 使用 SafeProcessHandle 包装 OpenProcess,确保句柄在异常路径下也能被释放。
    /// </summary>
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "OpenProcess")]
    private static extern SafeProcessHandle OpenProcessSafe(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out IoCounters lpIoCounters);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }
}
