using System.Runtime.InteropServices;
using DiskIoStats.TraceHost;

// WP-E(A):TraceHost 控制台宿主入口。
// 方案 A:按需 UAC 提权(app.manifest 申请 requireAdministrator),WPF 以 asInvoker 启动本进程。
// WP-E 阶段仅通过控制台输出验证快照生成;IPC 服务端在 WP-F 实现。

if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
{
    Console.Out.WriteLine(TraceHostOptions.GetUsage());
    return 0;
}

TraceHostOptions options;
try
{
    options = TraceHostOptions.Parse(args);
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine($"参数错误: {ex.Message}");
    Console.Error.WriteLine();
    Console.Error.WriteLine(TraceHostOptions.GetUsage());
    return 2;
}

using var engine = new TraceHostEngine(options);
// R-H5: 主线程 Dispose 完成信号。控制台关闭/注销/关机与 ProcessExit 回调等待它,
// 确保内核 ETW 会话("NT Kernel Logger")真正停止后再交还 OS,避免被抢先强杀。
using var shutdownCompleted = new ManualResetEventSlim(false);
// 0=尚未进入主运行阶段(Start 失败/尚未成功);1=Start 成功后的主运行阶段
var engineStarted = 0;

// H-2/R-H5:统一兜底停止(幂等且不抛异常),尽量优雅停掉内核 ETW 会话。
// waitForDispose=true 时(控制台关闭/注销/关机、ProcessExit)有界等待主线程 Dispose 完成;
// 绝不无限阻塞,且仅在已进入主运行阶段且主线程尚未 Set 时等待,避免与主线程竞态双 Dispose。
void StopEngineSafely(bool waitForDispose)
{
    try { engine.Stop(HostExitReason.ManualStop); } catch { }
    if (!waitForDispose || Volatile.Read(ref engineStarted) != 1) return;
    try
    {
        if (!shutdownCompleted.IsSet)
        {
            shutdownCompleted.Wait(TimeSpan.FromSeconds(4));
        }
    }
    catch (ObjectDisposedException)
    {
        // 主线程已完成收尾并释放等待原语:无需再等待
    }
}

// Ctrl+C 处理:优雅停止(进程继续由主线程 WaitForExit 返回后走 finally Dispose)
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    Console.Error.WriteLine("[TraceHost] 收到 Ctrl+C,正在停止...");
    StopEngineSafely(waitForDispose: false);
};

// H-2:进程退出兜底(AppDomain.ProcessExit),等待主线程完成 Dispose
AppDomain.CurrentDomain.ProcessExit += (_, _) => StopEngineSafely(waitForDispose: true);

// H-2/R-H5:控制台关闭/注销/关机兜底(Win32 SetConsoleCtrlHandler,静态委托防 GC 回收)。
// Ctrl+C/Ctrl+Break 走 CancelKeyPress 路径;关闭/注销/关机在回调内等待 Dispose 完成(有界 4s)。
ConsoleCtrlHandler.Register(waitForDispose => StopEngineSafely(waitForDispose));

Console.Out.WriteLine($"[TraceHost] 启动中 HostInstanceId={engine.HostInstanceId} ParentPid={options.ParentPid}");
Console.Out.WriteLine($"[TraceHost] 模式: ETW={options.EtwEnabled} SMART={options.SmartEnabled} SnapshotInterval={options.SnapshotIntervalSeconds}s Retention={options.RetentionSeconds}s TopPerDrive={options.TopProcessesPerDrive} SmartInterval={options.SmartIntervalSeconds}s");
Console.Out.WriteLine($"[TraceHost] PipeName={(options.PipeName ?? "<未指定,WP-F 将启用>")} Nonce={(string.IsNullOrWhiteSpace(options.Nonce) ? "<未指定>" : "<已设置>")}");

try
{
    if (!engine.Start())
    {
        // 双模式:ETW 模式失败报 ETW 错误,SMART-only 模式报 SMART/IPC 错误
        if (options.EtwEnabled)
        {
            var status = engine.Attributor.GetStatus();
            Console.Error.WriteLine($"[TraceHost] ETW 启动失败: State={status.State}, Error={status.ErrorMessage}");
        }
        else
        {
            Console.Error.WriteLine("[TraceHost] SMART/IPC 启动失败");
        }
        return 3;
    }

    Volatile.Write(ref engineStarted, 1);

    if (options.EtwEnabled)
    {
        Console.Out.WriteLine($"[TraceHost] ETW 已启动,开始生成快照(每 {options.SnapshotIntervalSeconds}s 一次)。按 Ctrl+C 停止。");
    }
    else
    {
        Console.Out.WriteLine("[TraceHost] SMART-only 模式,ETW 未启动。按 Ctrl+C 停止。");
    }

    // 后台线程:周期性输出最新快照摘要(仅 ETW 模式,SMART-only 无 ETW 快照)
    if (options.EtwEnabled)
    {
    var outputThread = new Thread(() =>
    {
        long lastPrintedSeq = 0;
        while (engine.IsRunning)
        {
            Thread.Sleep(1000);
            var latest = engine.Snapshots.GetLatest();
            if (latest is null || latest.SequenceNumber == lastPrintedSeq) continue;
            lastPrintedSeq = latest.SequenceNumber;

            var status = latest.Status;
            Console.Out.WriteLine(
                $"[TraceHost] 快照 #{latest.SequenceNumber} @{latest.WindowEndedAt:HH:mm:ss} " +
                $"样本={latest.Samples.Count} 状态={status.State} 覆盖={status.Coverage} " +
                $"处理={status.EventsProcessed} 未映射={status.UnmappedEvents} " +
                $"映射表={status.FileKeyMapSize} 驱逐={status.EvictedMappings}");

            // 输出 Top-3 样本(诊断用)
            foreach (var s in latest.Samples.Take(3))
            {
                Console.Out.WriteLine(
                    $"  PID={s.Pid} {s.ProcessName} 盘={s.TargetDrive} " +
                    $"读={s.ReadBytes} 写={s.WriteBytes} 置信={s.Confidence}");
            }
        }
    })
    { IsBackground = true, Name = "TraceHost-ConsoleOutput" };
    outputThread.Start();
    }

    var reason = engine.WaitForExit();
    Console.Out.WriteLine($"[TraceHost] 退出,原因: {reason}");
    return 0;
}
finally
{
    // R-H5: 主线程显式 Dispose(停止内核 ETW 会话),完成后通知等待中的退出回调。
    // engine.Dispose() 已幂等,顶部 using 再释放一次为安全 no-op。
    try { engine.Dispose(); } catch { }
    shutdownCompleted.Set();
}

/// <summary>
/// H-2:Win32 控制台控制处理器注册。在控制台关闭 / 注销 / 关机时兜底触发优雅停止。
/// 静态字段保持委托引用,防止被 GC 回收后非托管回调访问失效委托。
/// </summary>
internal static class ConsoleCtrlHandler
{
    private const uint CtrlCEvent = 0;
    private const uint CtrlBreakEvent = 1;
    private const uint CtrlCloseEvent = 2;
    private const uint CtrlLogoffEvent = 5;
    private const uint CtrlShutdownEvent = 6;

    private delegate bool HandlerRoutine(uint dwCtrlType);

    // 保持静态委托引用,防止被 GC 回收
    private static HandlerRoutine? _handlerRoutine;
    // 参数:waitForDispose=true 表示关闭/注销/关机(需要等待主线程 Dispose 停掉 ETW 会话)
    private static Action<bool>? _onStop;

    /// <summary>注册控制台控制处理器(重复调用安全,失败不抛异常)。</summary>
    internal static void Register(Action<bool> onStop)
    {
        _onStop = onStop;
        if (_handlerRoutine != null) return;

        _handlerRoutine = HandleConsoleCtrl;
        try
        {
            SetConsoleCtrlHandler(_handlerRoutine, add: true);
        }
        catch
        {
            // 注册失败不阻断宿主启动(ProcessExit / CancelKeyPress 仍生效)
        }
    }

    private static bool HandleConsoleCtrl(uint ctrlType)
    {
        try
        {
            switch (ctrlType)
            {
                case CtrlCEvent:
                case CtrlBreakEvent:
                    // Ctrl+C/Ctrl+Break 进程仍会继续运行,由 CancelKeyPress + 主线程收尾,无需等待
                    _onStop?.Invoke(false);
                    break;
                case CtrlCloseEvent:
                case CtrlLogoffEvent:
                case CtrlShutdownEvent:
                    // 控制台关闭/注销/关机:OS 即将终止进程,等待主线程 Dispose 停掉 ETW 会话
                    _onStop?.Invoke(true);
                    break;
            }
        }
        catch
        {
            // 非托管回调禁止向外抛异常
        }

        // 返回 false:交还系统默认处理(.NET 的 CancelKeyPress 仍能收到 Ctrl+C)
        return false;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(HandlerRoutine handler, [MarshalAs(UnmanagedType.Bool)] bool add);
}
