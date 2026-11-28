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

// Ctrl+C 处理:优雅停止
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    Console.Error.WriteLine("[TraceHost] 收到 Ctrl+C,正在停止...");
    engine.Stop(HostExitReason.ManualStop);
};

Console.Out.WriteLine($"[TraceHost] 启动中 HostInstanceId={engine.HostInstanceId} ParentPid={options.ParentPid}");
Console.Out.WriteLine($"[TraceHost] 模式: ETW={options.EtwEnabled} SMART={options.SmartEnabled} SnapshotInterval={options.SnapshotIntervalSeconds}s Retention={options.RetentionSeconds}s TopPerDrive={options.TopProcessesPerDrive} SmartInterval={options.SmartIntervalSeconds}s");
Console.Out.WriteLine($"[TraceHost] PipeName={(options.PipeName ?? "<未指定,WP-F 将启用>")} Nonce={(options.Nonce ?? "<未指定,WP-F 将启用>")}");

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
