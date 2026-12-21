using System.Diagnostics;
using System.IO;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Localization;

namespace DiskIoStats.Ipc;

/// <summary>
/// TraceHost 辅助进程启动器(WP-G:WPF 端按需 UAC 提权启动 TraceHost.exe)。
///
/// 职责:
/// 1. 生成 nonce + 管道名(ADR §六:管道名格式 \\.\pipe\DiskIoStats-TraceHost-{WpfPid}-{nonce})
/// 2. 以 requireAdministrator 启动 TraceHost.exe(app.manifest 自动触发 UAC)
/// 3. 传入命令行参数(--pipe-name --parent-pid --nonce --snapshot-interval --retention --top-processes)
/// 4. 提供 TraceHost 进程引用(WPF 可检查是否已退出)
/// 5. 停止/终止 TraceHost 进程
///
/// 安全(ADR §六):
/// - nonce:Guid.NewGuid().ToString("N"),32 位十六进制,通过命令行传递
/// - 管道名包含 WpfPid + nonce,确保唯一性和不可猜测
/// - WPF 退出时终止 TraceHost(TraceHost 也会通过 parentPid 轮询自行退出,双保险)
/// </summary>
public sealed class TraceHostLauncher : IDisposable
{
    /// <summary>管道名(启动后可用,供 IpcClient 连接)。</summary>
    public string PipeName { get; }

    /// <summary>nonce(32 位十六进制,握手校验用)。</summary>
    public string Nonce { get; }

    /// <summary>WPF 进程 PID(作为 TraceHost 的 parent-pid)。</summary>
    public int ParentPid { get; }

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
        PipeName = $@"\\.\pipe\DiskIoStats-TraceHost-{parentPid}-{Nonce}";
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
            return false;
        }
        catch (Exception ex)
        {
            LastError = L.Format("Ipc.Launcher.StartException", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 等待已确认的优雅关闭请求完成；未确认、超时或等待失败时强制终止。
    /// IPC 请求由调用方负责发送，启动器只管理进程生命周期。
    /// </summary>
    public async Task StopAsync(bool gracefulStopAcknowledged, int gracefulExitTimeoutMs = 5000)
    {
        var proc = HostProcess;
        if (proc == null) return;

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
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(2000);
            }
        }
        catch
        {
            // 关闭路径不向上抛出；父进程退出监控仍是最后一道兜底。
        }
        finally
        {
            try { proc.Dispose(); } catch { }
            HostProcess = null;
        }
    }

    /// <summary>立即终止 TraceHost；优雅关闭应由调用方使用 <see cref="StopAsync"/>。</summary>
    public void Stop()
    {
        var proc = HostProcess;
        if (proc == null) return;

        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 忽略关闭错误
        }
        finally
        {
            try { proc.Dispose(); } catch { }
            HostProcess = null;
        }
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
               $"--smart-interval {smartInterval}";
    }

    /// <summary>查找 TraceHost.exe 路径。生产调用不传 baseDirectory,使用当前 AppDomain 基目录。</summary>
    /// <param name="baseDirectory">探测起点;null 时用 AppDomain.CurrentDomain.BaseDirectory。</param>
    /// <returns>路径;未找到返回 null。</returns>
    internal static string? FindTraceHostPath(string? baseDirectory = null)
    {
        var exeName = "DiskIoStats.TraceHost.exe";
        var baseDir = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppDomain.CurrentDomain.BaseDirectory
            : baseDirectory;

        // 1. 同目录(部署场景:WPF 和 TraceHost 在同一目录)
        var sameDir = Path.Combine(baseDir, exeName);
        if (File.Exists(sameDir)) return sameDir;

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
    }
}
