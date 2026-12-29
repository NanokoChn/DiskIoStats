using System.Diagnostics;
using System.IO;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Localization;

namespace DiskIoStats.Ipc;

/// <summary>
/// TraceHost 辅助进程启动器(WP-G:WPF 端按需 UAC 提权启动 TraceHost.exe)。
///
/// 职责:
/// 1. 生成 nonce + 裸管道名(管道名与 nonce 解耦,格式 DiskIoStats-TraceHost-{WpfPid}-{随机 Guid})
/// 2. 以 requireAdministrator 启动 TraceHost.exe(app.manifest 自动触发 UAC)
/// 3. 传入命令行参数(--pipe-name --parent-pid --nonce --snapshot-interval --retention --top-processes --stop-event)
/// 4. 提供 TraceHost 进程引用(WPF 可检查是否已退出)
/// 5. 停止/终止 TraceHost 进程(优先通过停止事件通知提权进程优雅退出)
///
/// 安全(ADR §六):
/// - nonce:Guid.NewGuid().ToString("N"),32 位十六进制,仅通过命令行传递,不进入管道名
/// - 管道名包含 WpfPid + 独立随机 Guid,确保唯一性;握手秘钥(nonce)与管道名彻底解耦
/// - WPF 退出时通过停止事件 + 终止 TraceHost(TraceHost 也会通过 parentPid 轮询自行退出,双保险)
/// </summary>
public sealed class TraceHostLauncher : IDisposable
{
    /// <summary>管道名(裸管道名,启动后可用,供 IpcClient 连接)。</summary>
    public string PipeName { get; }

    /// <summary>nonce(32 位十六进制,握手校验用)。</summary>
    public string Nonce { get; }

    /// <summary>跨完整性级别停止事件名(Launcher 创建,提权 TraceHost 打开并等待置位)。</summary>
    public string StopEventName { get; private set; }

    /// <summary>WPF 进程 PID(作为 TraceHost 的 parent-pid)。</summary>
    public int ParentPid { get; }

    // H-4:跨完整性级别停止事件。Medium IL 的 WPF 无法 Kill High IL 的 TraceHost,
    // 通过 Local\ 命名事件通知 TraceHost 主动优雅退出。
    private EventWaitHandle? _stopEvent;
    // R-M3: 当前事件名是否已被一次 Start 使用过;再次 Start 必须轮换新名称,
    // 避免复用旧名打开到残留事件或与上一次启动冲突。
    private bool _stopEventNameUsed;

    // R-M3: 未能强杀且进程仍存活时,停止事件句柄延迟释放的保留时长。
    // 提权 TraceHost 可能仍在启动/打开事件阶段,保留已置位事件让其能主动退出。
    private const int StopEventRetentionMs = 10_000;

    /// <summary>TraceHost 进程(启动后可用,null=未启动/已退出)。</summary>
    public Process? HostProcess { get; private set; }

    /// <summary>TraceHost 是否仍在运行。</summary>
    public bool IsHostRunning
    {
        get
        {
            try
            {
                return HostProcess != null && !HostProcess.HasExited;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>最后一次错误信息(诊断用)。</summary>
    public string? LastError { get; private set; }

    /// <summary>构造启动器,生成 nonce 和管道名。</summary>
    /// <param name="parentPid">WPF 进程 PID(TraceHost 监控此 PID,退出时自行终止)。</param>
    public TraceHostLauncher(int parentPid)
    {
        ParentPid = parentPid;
        Nonce = Guid.NewGuid().ToString("N");
        // C-1:管道名与握手秘钥解耦,并使用裸管道名(.NET 期望的形式,不带 \\.\pipe\ 前缀,
        // 否则会被规范化为 \\.\pipe\pipe\...)。nonce 不出现在管道名中。
        PipeName = $"DiskIoStats-TraceHost-{parentPid}-{Guid.NewGuid():N}";
        // H-4:Local\ 命名空间仅本机可见,停止事件名同样与 nonce 无关
        StopEventName = NewStopEventName(parentPid);
    }

    /// <summary>为指定父 PID 生成新的停止事件名(Local\ 会话作用域 + 随机 Guid)。</summary>
    private static string NewStopEventName(int parentPid) =>
        $@"Local\DiskIoStats-TraceHost-Stop-{parentPid}-{Guid.NewGuid():N}";

    /// <summary>
    /// R-M3: 创建停止事件。同一 Launcher 再次 Start 或同名事件已存在(createdNew=false)时,
    /// 轮换新的 GUID 事件名并重试一次,避免复用旧事件导致信号错投/丢失。
    /// 创建失败返回 null(静默降级,不阻断启动)。
    /// </summary>
    private EventWaitHandle? TryCreateStopEvent()
    {
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (_stopEventNameUsed)
                {
                    StopEventName = NewStopEventName(ParentPid);
                }

                var handle = new EventWaitHandle(
                    initialState: false,
                    EventResetMode.ManualReset,
                    StopEventName,
                    out var createdNew);
                if (createdNew)
                {
                    _stopEventNameUsed = true;
                    return handle;
                }

                // 同名事件已存在(上次启动残留或同名冲突):释放并强制下一轮轮换新名重试。
                try { handle.Dispose(); } catch { }
                _stopEventNameUsed = true;
            }
        }
        catch
        {
            // 创建失败静默降级,不阻断启动
        }

        return null;
    }

    /// <summary>
    /// 启动 TraceHost.exe(UAC 提权)。
    /// TraceHost.exe 的 app.manifest 设置了 requireAdministrator,Process.Start 自动触发 UAC。
    /// </summary>
    /// <param name="traceHostPath">TraceHost.exe 路径(null=自动查找)。</param>
    /// <param name="snapshotIntervalSeconds">快照间隔(默认 5s)。</param>
    /// <param name="retentionSeconds">映射 TTL(默认 300s)。</param>
    /// <param name="topProcessesPerDrive">每盘 Top-N(默认 20)。</param>
    /// <returns>true=启动成功;false=失败(见 <see cref="LastError"/>)。</returns>
    public bool Start(
        string? traceHostPath = null,
        int snapshotIntervalSeconds = 5,
        int retentionSeconds = 300,
        int topProcessesPerDrive = 20,
        bool etwEnabled = true,
        bool smartEnabled = false,
        int smartIntervalSeconds = 3600)
    {
        if (HostProcess != null && !HostProcess.HasExited)
        {
            LastError = L.Get("Ipc.Launcher.AlreadyRunning");
            return true;  // 幂等
        }

        try
        {
            var path = traceHostPath ?? FindTraceHostPath();
            if (path == null)
            {
                LastError = L.Get("Ipc.Launcher.HostNotFound");
                return false;
            }

            // H-4/R-M3:在 Process.Start 前创建命名停止事件(ManualReset,初始未置位),
            // 提权 TraceHost 启动后打开同名事件等待置位。必须放在构建命令行参数之前,
            // 因为 TryCreateStopEvent 在再次启动/名称冲突时可能轮换 StopEventName。
            DisposeStopEvent();
            _stopEvent = TryCreateStopEvent();

            var args = BuildCommandLineArgs(snapshotIntervalSeconds, retentionSeconds, topProcessesPerDrive,
                etwEnabled, smartEnabled, smartIntervalSeconds);

            var startInfo = new ProcessStartInfo
            {
                FileName = path,
                Arguments = args,
                UseShellExecute = true,  // UAC 提权需要 UseShellExecute=true
                WindowStyle = ProcessWindowStyle.Hidden  // 隐藏控制台窗口
            };

            HostProcess = Process.Start(startInfo);
            if (HostProcess == null)
            {
                LastError = L.Get("Ipc.Launcher.StartReturnedNull");
                DisposeStopEvent();
                return false;
            }

            LastError = null;
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // UAC 拒绝(NativeErrorCode=1223)或其他系统错误
            LastError = ex.NativeErrorCode == 1223
                ? L.Get("Ipc.Launcher.UacCancelled")
                : L.Format("Ipc.Launcher.StartFailed", ex.NativeErrorCode, ex.Message);
            DisposeStopEvent();
            return false;
        }
        catch (Exception ex)
        {
            LastError = L.Format("Ipc.Launcher.StartException", ex.Message);
            DisposeStopEvent();
            return false;
        }
    }

    /// <summary>
    /// 等待已确认的优雅关闭请求完成；未确认、超时或等待失败时强制终止。
    /// IPC 请求由调用方负责发送，启动器只管理进程生命周期。
    /// </summary>
    public async Task StopAsync(bool gracefulStopAcknowledged, int gracefulExitTimeoutMs = 5000)
    {
        // H-4:等待/终止进程前先置位停止事件,通知提权 TraceHost 主动优雅退出
        //(Medium IL 无法 Kill High IL 进程,事件是可靠的通知通道)
        SignalStopEvent();

        var proc = HostProcess;
        if (proc == null)
        {
            // R-M3: 可能刚创建事件、TraceHost 尚未打开:延迟保留事件句柄,避免丢信号
            ReleaseStopEvent(keepAliveForTarget: true);
            return;
        }

        var keepStopEvent = false;
        try
        {
            if (!proc.HasExited && gracefulStopAcknowledged)
            {
                try
                {
                    using var cts = new CancellationTokenSource(gracefulExitTimeoutMs);
                    await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 超时后由下方强制终止兜底。
                }
            }

            if (!proc.HasExited)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(2000);
                }
                catch
                {
                    // R-M3: Kill 失败(典型:Medium IL 无法强杀 High IL 提权进程)。
                    // 停止事件仍是唯一通知通道:短暂等待后按进程是否仍存活决定是否保留事件。
                    await Task.Delay(Math.Min(gracefulExitTimeoutMs, 2000)).ConfigureAwait(false);
                }
            }

            keepStopEvent = IsProcessStillRunning(proc);
        }
        catch
        {
            // 关闭路径不向上抛出；父进程退出监控仍是最后一道兜底。
            keepStopEvent = IsProcessStillRunning(proc);
        }
        finally
        {
            try { proc.Dispose(); } catch { }
            HostProcess = null;
            ReleaseStopEvent(keepStopEvent);
        }
    }

    /// <summary>立即终止 TraceHost；优雅关闭应由调用方使用 <see cref="StopAsync"/>。</summary>
    public void Stop()
    {
        // H-4:先置位停止事件,再尝试终止进程
        SignalStopEvent();

        var proc = HostProcess;
        if (proc == null)
        {
            // R-M3: 尚未持有进程引用时延迟释放已置位事件,覆盖"事件已建、进程刚启动"的窗口
            ReleaseStopEvent(keepAliveForTarget: true);
            return;
        }

        var keepStopEvent = false;
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(2000);
            }
            keepStopEvent = IsProcessStillRunning(proc);
        }
        catch
        {
            // 忽略关闭错误(典型:Medium IL 无法 Kill High IL,由停止事件兜底)
            // R-M3: 进程可能仍存活,必须保留已置位事件让 TraceHost 能打开并自行退出。
            keepStopEvent = true;
        }
        finally
        {
            try { proc.Dispose(); } catch { }
            HostProcess = null;
            ReleaseStopEvent(keepStopEvent);
        }
    }

    /// <summary>安全判断进程是否仍在运行;读取失败时保守视为仍存活。</summary>
    private static bool IsProcessStillRunning(Process proc)
    {
        try
        {
            return !proc.HasExited;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// R-M3: 释放停止事件句柄。若目标进程可能仍存活(如 Kill 权限不足),延迟 10 秒后台释放,
    /// 确保提权 TraceHost 仍有时间打开已置位事件并主动退出;不保留已释放的 Process 对象。
    /// </summary>
    private void ReleaseStopEvent(bool keepAliveForTarget)
    {
        if (!keepAliveForTarget)
        {
            DisposeStopEvent();
            return;
        }

        var stopEvent = Interlocked.Exchange(ref _stopEvent, null);
        if (stopEvent == null) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(StopEventRetentionMs).ConfigureAwait(false);
            }
            catch
            {
                // 忽略取消/异常,始终完成句柄释放
            }
            try { stopEvent.Dispose(); } catch { }
        });
    }

    /// <summary>置位停止事件(失败/未创建时静默忽略)。</summary>
    private void SignalStopEvent()
    {
        try { _stopEvent?.Set(); } catch { }
    }

    /// <summary>安全释放停止事件句柄并置 null(重复调用安全)。</summary>
    private void DisposeStopEvent()
    {
        var stopEvent = Interlocked.Exchange(ref _stopEvent, null);
        try { stopEvent?.Dispose(); } catch { }
    }

    /// <summary>构建命令行参数。</summary>
    private string BuildCommandLineArgs(int snapshotInterval, int retention, int topN,
        bool etwEnabled, bool smartEnabled, int smartInterval)
    {
        // TraceHostOptions.Parse 支持的参数名
        return $"--parent-pid {ParentPid} " +
               $"--pipe-name \"{PipeName}\" " +
               $"--nonce {Nonce} " +
               $"--snapshot-interval {snapshotInterval} " +
               $"--retention-seconds {retention} " +
               $"--top-per-drive {topN} " +
               $"--etw-enabled {etwEnabled.ToString().ToLowerInvariant()} " +
               $"--smart-enabled {smartEnabled.ToString().ToLowerInvariant()} " +
               $"--smart-interval {smartInterval} " +
               $"--stop-event \"{StopEventName}\"";
    }

    /// <summary>查找 TraceHost.exe 路径。生产调用不传 baseDirectory,使用当前 AppDomain 基目录。</summary>
    /// <param name="baseDirectory">探测起点;null 时用 AppDomain.CurrentDomain.BaseDirectory。</param>
    /// <returns>路径;未找到返回 null。</returns>
    internal static string? FindTraceHostPath(string? baseDirectory = null)
    {
        var exeName = "DiskIoStats.TraceHost.exe";
        var hasExplicitBaseDirectory = !string.IsNullOrWhiteSpace(baseDirectory);
        var baseDir = hasExplicitBaseDirectory
            ? baseDirectory!
            : AppDomain.CurrentDomain.BaseDirectory;

        // 1. 同目录(部署场景:WPF 和 TraceHost 在同一目录)
        var sameDir = Path.Combine(baseDir, exeName);
        if (File.Exists(sameDir)) return sameDir;

#if !DEBUG
        // Release 生产路径(baseDirectory 为 null)只查找同目录,绝不向上回溯到盘符根目录;
        // 显式 baseDirectory 仅测试使用,保留开发目录回溯以便单元测试可验证。
        if (!hasExplicitBaseDirectory) return null;
#endif

        // 2. 仅开发构建输出目录才向上查找兄弟 TraceHost 工程输出。
        //    桌面/拷贝部署目录若也走父目录搜索,可能命中用户植入的
        //    src\DiskIoStats.TraceHost\bin\...\DiskIoStats.TraceHost.exe 并以 UAC 启动。
        var sep = Path.DirectorySeparatorChar;
        var isBuildOutput =
            baseDir.Contains($"{sep}bin{sep}Debug{sep}", StringComparison.OrdinalIgnoreCase)
            || baseDir.Contains($"{sep}bin{sep}Release{sep}", StringComparison.OrdinalIgnoreCase);
        if (!isBuildOutput) return null;

        //    向上逐级查找比固定级数更稳健:WPF Release 输出在 win-x64 子目录(6 级到根),
        //    Debug 输出在 net8.0-windows(5 级到根),固定级数无法同时覆盖。
        //    与主程序自身配置一致优先(否则 Debug 主程序会启动 Release 旧构建的 TraceHost)。
        var dir = new DirectoryInfo(baseDir);
        var isDebugBuild = baseDir.Contains($"{sep}bin{sep}Debug{sep}", StringComparison.OrdinalIgnoreCase);
        var primaryConfig = isDebugBuild ? "Debug" : "Release";
        var fallbackConfig = isDebugBuild ? "Release" : "Debug";
        while (dir != null)
        {
            var traceHostBin = Path.Combine(dir.FullName, "src", "DiskIoStats.TraceHost", "bin");
            if (Directory.Exists(traceHostBin))
            {
                var candidates = new[]
                {
                    Path.Combine(traceHostBin, primaryConfig, "net8.0-windows", exeName),
                    Path.Combine(traceHostBin, fallbackConfig, "net8.0-windows", exeName)
                };
                foreach (var path in candidates)
                {
                    if (File.Exists(path)) return path;
                }
            }
            dir = dir.Parent;
        }

        return null;
    }

    public void Dispose()
    {
        Stop();
        DisposeStopEvent();
    }
}
