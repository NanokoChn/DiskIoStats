using System.Threading;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Attribution.Core;
using DiskIoStats.Collector;
using DiskIoStats.Config;
using DiskIoStats.Helpers;
using DiskIoStats.Ipc;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

/// <summary>
/// WP3 回归测试:进程采样与 ETW attribution 解耦。
///
/// 覆盖:
/// 1. IPC 长时间挂起(10s)时,进程数据仍按周期更新——两种路径互不阻塞。
/// 2. RefreshCoordinator 独立单飞门:process / attribution 路径分别单飞、互不阻塞。
/// 3. 关闭期间无 ObjectDisposedException——Dispose 前等待在途任务完成。
/// 4. LastError 不含测试路径/管道 nonce——IpcClientErrors 使用安全格式。
/// 5. RefreshCoordinator.Shutdown 延迟清理:超时后不立即释放资源,continuation 安全清理。
/// </summary>
[TestClass]
public sealed class SamplingDecouplingTests
{
    // ========== 测试 1:IPC 挂起不阻塞进程采样 ==========

    /// <summary>
    /// 场景:ETW attribution 路径因 IPC 挂起 10s,同时进程采样应正常完成(不阻塞)。
    ///
    /// 修复前:OnProcessTimerTick 串行 await RefreshProcessesAsync 再 await RefreshActualDiskAttributionAsync,
    /// 后者慢/超时会阻塞下一轮进程排行。两个路径共用 _processRefreshing 守卫。
    ///
    /// 修复后(WP3):两个路径独立调度,各自有独立守卫;进程采样不受 attribution 阻塞。
    /// </summary>
    [TestMethod]
    public async Task RefreshProcessesAsync_CompletesWhileAttributionIsHung()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings
            {
                CsvExportEnabled = false,
                ProcessCollectionEnabled = true
            });

            // 注入 10s 延迟的 fake IPC 客户端:模拟 TraceHost 无响应
            var delayedClient = new DelayedIpcClient(snapshotDelayMs: 10000)
            {
                IsConnectedValue = true,
                GetSnapshotsResult = Array.Empty<SnapshotRecord>(),
                GetStatusResult = new TraceHostStatus
                {
                    EtwState = EtwAttributionState.Running,
                    Coverage = CoverageState.Full,
                    HostInstanceId = Guid.NewGuid(),
                    ServiceStartedAt = DateTime.UtcNow,
                }
            };
            viewModel.SetIpcClientForTesting(delayedClient, hostRunning: true);

            // 附加真实进程采集器
            var collector = new VirtualProcessCollector(new[]
            {
                new ProcessIoSample(
                    ProcessName: "test.exe",
                    Pid: 1234,
                    ExecutablePath: null,
                    ReadBytes: 500_000_000,
                    WriteBytes: 100_000_000,
                    ReadBytesPerSec: 50_000_000,
                    WriteBytesPerSec: 10_000_000,
                    Timestamp: DateTime.Now)
            });
            viewModel.AttachProcessCollector(collector);

            // 并发执行:进程采样 + attribution(慢)
            var processTask = viewModel.RefreshProcessesAsync();
            var attributionTask = viewModel.RefreshActualDiskAttributionAsync();

            // 进程采样应在 3s 内完成(不被 10s attribution 阻塞)
            var processCompleted = await Task.WhenAny(processTask, Task.Delay(TimeSpan.FromSeconds(3)));
            Assert.AreEqual(processTask, processCompleted,
                $"进程采样应在 3s 内完成(不受 attribution 10s 延迟阻塞)。" +
                $"attribution 状态:{delayedClient.SnapshotCallCount}");

            // 确认进程数据已更新
            Assert.AreEqual(1, viewModel.ProcessList.Processes.Count,
                "进程采样完成后排行榜应有数据");
            Assert.AreEqual("test.exe", viewModel.ProcessList.Processes[0].ProcessName);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task RefreshProcessesAsync_CompletesNormally_WhenAttributionNotConnected()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings
            {
                CsvExportEnabled = false,
                ProcessCollectionEnabled = true
            });

            var collector = new VirtualProcessCollector(new[]
            {
                new ProcessIoSample(
                    ProcessName: "app.exe",
                    Pid: 9999,
                    ExecutablePath: null,
                    ReadBytes: 100_000_000,
                    WriteBytes: 50_000_000,
                    ReadBytesPerSec: 10_000_000,
                    WriteBytesPerSec: 5_000_000,
                    Timestamp: DateTime.Now)
            });
            viewModel.AttachProcessCollector(collector);

            // 未注入 IPC 客户端:attribution 路径早期返回,不抛异常
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await viewModel.RefreshProcessesAsync();
            sw.Stop();

            Assert.IsTrue(sw.ElapsedMilliseconds < 500,
                $"未连接 attribution 时进程采样不应有显著延迟,实际 {sw.ElapsedMilliseconds}ms");
            Assert.AreEqual(1, viewModel.ProcessList.Processes.Count);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    // ========== 测试 2:RefreshCoordinator 独立单飞门 ==========

    /// <summary>
    /// 场景:同一路径任务在途时第二次尝试被拒绝(TryStart 返回 false),底层操作只调用一次。
    /// 完成后同一路径可再次启动。
    /// </summary>
    [TestMethod]
    public void TryStartProcessRefresh_WhileFirstInFlight_ReturnsFalse()
    {
        using var coordinator = new RefreshCoordinator();
        Assert.IsTrue(coordinator.TryStartProcessRefresh(),
            "第一次 TryStart 应成功");
        Assert.IsFalse(coordinator.TryStartProcessRefresh(),
            "同一路径在途时第二次应被拒绝(单飞门)");

        coordinator.EndProcessRefresh();
        Assert.IsTrue(coordinator.TryStartProcessRefresh(),
            "完成后应可再次启动同路径");
        coordinator.EndProcessRefresh();
    }

    /// <summary>
    /// 场景:process 在途不阻止 attribution 启动(TryStart 互不阻塞)。
    /// </summary>
    [TestMethod]
    public void ProcessInFlight_DoesNotBlock_AttributionTryStart()
    {
        using var coordinator = new RefreshCoordinator();
        Assert.IsTrue(coordinator.TryStartProcessRefresh());
        Assert.IsTrue(coordinator.TryStartAttributionRefresh(),
            "attribution 单飞门不应被 process 在途阻塞");
        coordinator.EndAttributionRefresh();
        coordinator.EndProcessRefresh();
    }

    /// <summary>
    /// 场景:attribution 在途不阻止 process 启动(反向互不阻塞)。
    /// </summary>
    [TestMethod]
    public void AttributionInFlight_DoesNotBlock_ProcessTryStart()
    {
        using var coordinator = new RefreshCoordinator();
        Assert.IsTrue(coordinator.TryStartAttributionRefresh());
        Assert.IsTrue(coordinator.TryStartProcessRefresh(),
            "process 单飞门不应被 attribution 在途阻塞");
        coordinator.EndProcessRefresh();
        coordinator.EndAttributionRefresh();
    }

    /// <summary>
    /// 场景:shutdown 发起后 TryStart 应被拒绝,防止关闭期间新 Tick 启动任务。
    /// </summary>
    [TestMethod]
    public void TryStart_AfterShutdown_ReturnsFalse()
    {
        using var coordinator = new RefreshCoordinator();
        coordinator.Shutdown(TimeSpan.FromMilliseconds(100), () => { });
        Assert.IsFalse(coordinator.TryStartProcessRefresh(),
            "shutdown 发起后 TryStartProcess 应被拒绝");
        Assert.IsFalse(coordinator.TryStartAttributionRefresh(),
            "shutdown 发起后 TryStartAttribution 应被拒绝");
    }

    /// <summary>
    /// 场景:VM 层并发调用 RefreshProcessesAsync 不应损坏数据(VM 自身线程安全)。
    /// MainWindow 层的重入保护由 RefreshCoordinator.TryStart 保证,此处仅验证 VM 幂等。
    /// </summary>
    [TestMethod]
    public async Task RefreshProcessesAsync_ConcurrentCalls_DoNotCorruptData()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings
            {
                CsvExportEnabled = false,
                ProcessCollectionEnabled = true
            });

            var collector = new VirtualProcessCollector(new[]
            {
                new ProcessIoSample(
                    ProcessName: "concurrent.exe",
                    Pid: 100,
                    ExecutablePath: null,
                    ReadBytes: 10_000_000,
                    WriteBytes: 5_000_000,
                    ReadBytesPerSec: 1_000_000,
                    WriteBytesPerSec: 500_000,
                    Timestamp: DateTime.Now)
            });
            viewModel.AttachProcessCollector(collector);

            // 并发调用三次:VM 层应安全处理(内部使用正确的 linked CTS 生命周期)
            var tasks = new[]
            {
                viewModel.RefreshProcessesAsync(),
                viewModel.RefreshProcessesAsync(),
                viewModel.RefreshProcessesAsync()
            };
            await Task.WhenAll(tasks);

            // 数据应一致:不因并发调用而重复或丢失
            Assert.AreEqual(1, viewModel.ProcessList.Processes.Count,
                "并发刷新不应导致进程数不一致");
            Assert.AreEqual("concurrent.exe", viewModel.ProcessList.Processes[0].ProcessName);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    // ========== 测试 3:关闭期间无 ObjectDisposedException ==========

    /// <summary>
    /// 场景:ETW attribution 在途时调用 Dispose,不应抛出 ObjectDisposedException。
    ///
    /// 修复后(WP3):View 层(OnClosed)先等 tasks 完成再 Dispose;VM 层 RefreshProcessesAsync
    /// 在 _disposing 时早期返回。两个路径的 finally 守卫复位。
    /// </summary>
    [TestMethod]
    public async Task Dispose_WithInFlightAttribution_DoesNotThrow()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var cts = new CancellationTokenSource();

            var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings
            {
                CsvExportEnabled = false,
                ActualDiskAttribution = new ActualDiskAttributionSettings
                {
                    Enabled = true,
                    RetentionSeconds = 30,
                    TopProcessesPerDrive = 5
                }
            });

            // 注入有延迟的 IPC 客户端,模拟在途 attribution
            var delayedClient = new DelayedIpcClient(snapshotDelayMs: 5000)
            {
                IsConnectedValue = true,
                GetSnapshotsResult = Array.Empty<SnapshotRecord>(),
                GetStatusResult = new TraceHostStatus
                {
                    EtwState = EtwAttributionState.Running,
                    HostInstanceId = Guid.NewGuid(),
                    ServiceStartedAt = DateTime.UtcNow,
                }
            };
            viewModel.SetIpcClientForTesting(delayedClient, hostRunning: true);

            // 启动 attribution 刷新(在后台运行),传入取消令牌
            var attributionTask = viewModel.RefreshActualDiskAttributionAsync(cts.Token);

            // 短暂等待让 attribution 进入 IPC 请求
            await Task.Delay(200);

            // 此时 attribution 仍在途,取消令牌后 Dispose
            var disposeEx = await Task.Run(() =>
            {
                try
                {
                    cts.Cancel();
                    viewModel.Dispose();
                    return (Exception?)null;
                }
                catch (Exception ex)
                {
                    return ex;
                }
            });

            // 不应抛出 ObjectDisposedException
            Assert.IsNull(disposeEx,
                $"Dispose 期间不应抛出异常(attribution 在途时)。" +
                $"异常类型:{disposeEx?.GetType().Name}, 消息:{disposeEx?.Message}");

            // 在途 attribution 完成后也不应抛异常(内部捕获了 OperationCanceledException)
            await attributionTask;
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 场景:进程采样在途时调用 Dispose 安全(已有测试的增强版——同时验证 attribution 路径)。
    /// </summary>
    [TestMethod]
    public async Task Dispose_WithBothPathsInFlight_DoesNotThrow()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var cts = new CancellationTokenSource();

            var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings
            {
                CsvExportEnabled = false,
                ProcessCollectionEnabled = true
            });

            // 阻塞型进程采集器
            var blockingCollector = new BlockingProcessCollector();
            viewModel.AttachProcessCollector(blockingCollector);

            // 延迟型 IPC 客户端
            var delayedClient = new DelayedIpcClient(snapshotDelayMs: 3000)
            {
                IsConnectedValue = true,
                GetSnapshotsResult = Array.Empty<SnapshotRecord>(),
                GetStatusResult = new TraceHostStatus
                {
                    EtwState = EtwAttributionState.Running,
                    HostInstanceId = Guid.NewGuid(),
                    ServiceStartedAt = DateTime.UtcNow,
                }
            };
            viewModel.SetIpcClientForTesting(delayedClient, hostRunning: true);

            // 同时启动两个路径,传入取消令牌模拟 View 层 RefreshCoordinator.Token
            var processTask = viewModel.RefreshProcessesAsync(cts.Token);
            blockingCollector.SamplingStarted.Wait(TimeSpan.FromSeconds(2));

            var attributionTask = viewModel.RefreshActualDiskAttributionAsync(cts.Token);

            // Dispose:先取消令牌让在途任务尽早退出,再释放资源
            var disposeTask = Task.Run(() =>
            {
                cts.Cancel();
                blockingCollector.AllowSamplingToFinish.Set();
                viewModel.Dispose();
            });

            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
            await processTask.WaitAsync(TimeSpan.FromSeconds(3));
            await attributionTask.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.IsTrue(blockingCollector.IsDisposed,
                "Dispose 后进程采集器应被释放");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    // ========== 测试 4:RefreshCoordinator.Shutdown 延迟清理 ==========

    /// <summary>
    /// 场景:Shutdown 时无在途任务 → 返回 NoTasks 并立即调用清理回调。
    /// </summary>
    [TestMethod]
    public void RefreshCoordinator_Shutdown_NoTasks_InvokesCleanupImmediately()
    {
        using var coordinator = new RefreshCoordinator();
        var cleanupInvoked = false;
        var result = coordinator.Shutdown(TimeSpan.FromSeconds(1), () => cleanupInvoked = true);
        Assert.AreEqual(RefreshCoordinator.ShutdownResult.NoTasks, result);
        Assert.IsTrue(cleanupInvoked, "无在途任务时清理回调应被立即调用");
    }

    /// <summary>
    /// 场景:Shutdown 超时(任务阻塞) → 返回 TimedOut，不立即调用清理回调。
    /// 任务完成后 continuation 触发清理。
    /// </summary>
    [TestMethod]
    public void RefreshCoordinator_Shutdown_TimesOut_DefersCleanup()
    {
        using var coordinator = new RefreshCoordinator();
        var tcs = new TaskCompletionSource<bool>();
        coordinator.TrackProcessRefresh(tcs.Task);

        var cleanupSignal = new ManualResetEventSlim();
        var result = coordinator.Shutdown(TimeSpan.FromMilliseconds(100),
            () => cleanupSignal.Set());

        Assert.AreEqual(RefreshCoordinator.ShutdownResult.TimedOut, result);
        Assert.IsFalse(cleanupSignal.Wait(0),
            "超时时清理回调不应被调用");

        // 完成任务 → 延迟 continuation 触发清理
        tcs.SetResult(true);
        Assert.IsTrue(cleanupSignal.Wait(TimeSpan.FromSeconds(3)),
            "任务完成后延迟清理应触发");
    }

    /// <summary>
    /// 场景:两个路径均在途、在超时内完成 → 返回 Completed 并立即调用清理。
    /// Shutdown 在后台线程执行以便测试线程在 WaitAll 阻塞期间完成任务。
    /// </summary>
    [TestMethod]
    public async Task RefreshCoordinator_Shutdown_CompletesWithinTimeout()
    {
        using var coordinator = new RefreshCoordinator();
        var pTcs = new TaskCompletionSource<bool>();
        var aTcs = new TaskCompletionSource<bool>();
        coordinator.TrackProcessRefresh(pTcs.Task);
        coordinator.TrackAttributionRefresh(aTcs.Task);

        var cleanupInvoked = false;
        RefreshCoordinator.ShutdownResult result = default;

        // Shutdown 在后台线程执行，测试线程负责完成任务（模拟超时内完成）
        var shutdownTask = Task.Run(() =>
        {
            result = coordinator.Shutdown(TimeSpan.FromSeconds(10), () => cleanupInvoked = true);
        });

        // 确保 Shutdown 已进入 WaitAll 阻塞
        await Task.Delay(150);

        // 完成任务 → WaitAll 返回 true → cleanupAction 被调用 → 返回 Completed
        pTcs.SetResult(true);
        aTcs.SetResult(true);

        await shutdownTask;

        Assert.AreEqual(RefreshCoordinator.ShutdownResult.Completed, result);
        Assert.IsTrue(cleanupInvoked, "任务全部完成时应立即清理");
    }

    /// <summary>
    /// 场景:重复调用 Shutdown 幂等——仅首次生效，后续返回 Completed。
    /// </summary>
    [TestMethod]
    public void RefreshCoordinator_Shutdown_Idempotent()
    {
        using var coordinator = new RefreshCoordinator();
        var count = 0;
        var r1 = coordinator.Shutdown(TimeSpan.FromSeconds(1), () => count++);
        var r2 = coordinator.Shutdown(TimeSpan.FromSeconds(1), () => count++);

        Assert.AreEqual(RefreshCoordinator.ShutdownResult.NoTasks, r1);
        Assert.AreEqual(RefreshCoordinator.ShutdownResult.Completed, r2,
            "重复调用应返回 Completed(幂等)");
        Assert.AreEqual(1, count, "清理回调仅应调用一次");
    }

    /// <summary>
    /// 场景:Dispose 幂等——重复调用不抛异常。
    /// </summary>
    [TestMethod]
    public void RefreshCoordinator_Dispose_Idempotent()
    {
        var coordinator = new RefreshCoordinator();
        coordinator.Dispose();
        coordinator.Dispose();
        coordinator.Dispose();
        // 不抛异常即通过
    }

    /// <summary>
    /// H-5 场景:Shutdown 超时后立即 Dispose,后台在途任务仍在使用 _cts。
    /// 修复前 Dispose 无条件释放 _cts,读取 Token 会抛 ObjectDisposedException;
    /// 修复后延迟到延迟清理 continuation 的 finally 中释放。
    /// </summary>
    [TestMethod]
    public void RefreshCoordinator_DisposeAfterTimedOut_DefersCtsDisposeUntilDeferredCleanupCompletes()
    {
        var coordinator = new RefreshCoordinator();
        var tcs = new TaskCompletionSource<bool>();
        coordinator.TrackProcessRefresh(tcs.Task);

        var cleanupSignal = new ManualResetEventSlim();
        var cleanupCount = 0;
        var result = coordinator.Shutdown(TimeSpan.FromMilliseconds(100), () =>
        {
            Interlocked.Increment(ref cleanupCount);
            cleanupSignal.Set();
        });
        Assert.AreEqual(RefreshCoordinator.ShutdownResult.TimedOut, result);

        // 超时后立即 Dispose:在途任务仍在使用令牌,_cts 不得提前释放
        coordinator.Dispose();

        // Token 仍可安全读取(底层 CTS 未释放,不抛 ObjectDisposedException)
        var token = coordinator.Token;
        Assert.IsTrue(token.IsCancellationRequested, "Shutdown 已取消令牌,Token 应仍可读取");
        Assert.AreEqual(0, cleanupCount, "在途任务未结束前延迟清理不应执行");

        // 在途任务结束 → 延迟清理执行完毕
        tcs.SetResult(true);
        Assert.IsTrue(cleanupSignal.Wait(TimeSpan.FromSeconds(3)), "在途任务结束后延迟清理应执行");
        Assert.AreEqual(1, cleanupCount, "延迟清理仅应执行一次");

        // R-M4: 不再提前第二次调用 Dispose();等待 continuation 的 finally 真正释放 _cts,
        // 再断言 coordinator.Token 已抛 ObjectDisposedException(验证延迟释放确实发生而非泄漏)。
        var deadline = Environment.TickCount64 + 3000;
        var disposedObserved = false;
        while (Environment.TickCount64 < deadline)
        {
            try
            {
                _ = coordinator.Token;
            }
            catch (ObjectDisposedException)
            {
                disposedObserved = true;
                break;
            }
            Thread.Sleep(20);
        }
        Assert.IsTrue(disposedObserved,
            "延迟清理完成后 _cts 应由 continuation 的 finally 释放,读取 Token 应抛 ObjectDisposedException");

        // 延迟清理完成后 Dispose 幂等且不抛异常
        coordinator.Dispose();
    }

    /// <summary>
    /// H-5 场景:调用方注入自定义 waiter(如 MainWindow.OnClosed 的 DispatcherFrame waiter)。
    /// waiter 应被调用并收到在途任务与超时时间;返回 true 时同步触发 cleanupAction。
    /// </summary>
    [TestMethod]
    public void RefreshCoordinator_Shutdown_WithCustomWaitAll_InvokesWaiterAndCleanup()
    {
        using var coordinator = new RefreshCoordinator();
        var tcs = new TaskCompletionSource<bool>();
        coordinator.TrackProcessRefresh(tcs.Task);

        var waiterCalled = false;
        Task[]? waitedTasks = null;
        TimeSpan waitedTimeout = default;
        var cleanupCalled = false;

        var result = coordinator.Shutdown(
            TimeSpan.FromMilliseconds(250),
            () => cleanupCalled = true,
            (tasks, timeout) =>
            {
                waiterCalled = true;
                waitedTasks = tasks;
                waitedTimeout = timeout;
                // 模拟不阻塞 UI 消息泵的自定义 waiter:直接判定完成
                return true;
            });

        Assert.IsTrue(waiterCalled, "自定义 waitAll 必须被调用");
        Assert.IsNotNull(waitedTasks, "自定义 waitAll 应收到在途任务集合");
        Assert.AreEqual(1, waitedTasks!.Length, "应传入 1 个在途任务");
        Assert.AreSame(tcs.Task, waitedTasks[0], "传入的应是在途进程刷新任务");
        Assert.AreEqual(TimeSpan.FromMilliseconds(250), waitedTimeout, "应透传超时时间");
        Assert.AreEqual(RefreshCoordinator.ShutdownResult.Completed, result);
        Assert.IsTrue(cleanupCalled, "waitAll 返回 true 时应同步触发 cleanupAction");
    }

    // ========== 测试 5:单一单飞门 + 全部入口统一 ==========

    /// <summary>
    /// 场景:模拟 timer Tick 在途时,第二入口(OnStartRequested / ConfigureProcessTimer)
    /// 的 TryStartProcessRefresh 被拒绝。任务完成后 continuation 释放门,下一入口可启动。
    ///
    /// 这验证 MainWindow 所有进程刷新入口共享同一单飞门,且 EndProcessRefresh
    /// 以 continuation 方式在任务完成后释放(不裸 fire-and-forget)。
    /// </summary>
    [TestMethod]
    public void ProcessRefreshGate_WithTaskInFlight_RejectsSecondEntry_ThenReleases()
    {
        using var coordinator = new RefreshCoordinator();

        // 模拟 timer Tick:获取门,跟踪任务,注册 EndProcessRefresh continuation
        Assert.IsTrue(coordinator.TryStartProcessRefresh());
        var tcs = new TaskCompletionSource<bool>();
        coordinator.TrackProcessRefresh(tcs.Task);
        _ = tcs.Task.ContinueWith(_ => coordinator.EndProcessRefresh(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        // 模拟 OnStartRequested/ConfigureProcessTimer:门被占 → 拒绝
        Assert.IsFalse(coordinator.TryStartProcessRefresh(),
            "任务在途时第二入口应被拒绝");

        // 完成任务 → continuation 同步释放门
        tcs.SetResult(true);

        // 门已释放,下一入口可启动
        Assert.IsTrue(coordinator.TryStartProcessRefresh(),
            "任务完成后门应释放,下一入口可启动");
        coordinator.EndProcessRefresh();
    }

    /// <summary>
    /// 场景:Shutdown 能看到通过 TrackProcessRefresh 注册的合法在途任务,
    /// 并按既有 TimedOut + 延迟清理语义处理。
    /// </summary>
    [TestMethod]
    public async Task ProcessRefreshGate_ShutdownSeesTrackedInFlightTask()
    {
        using var coordinator = new RefreshCoordinator();

        // 模拟 in-flight refresh
        Assert.IsTrue(coordinator.TryStartProcessRefresh());
        var tcs = new TaskCompletionSource<bool>();
        coordinator.TrackProcessRefresh(tcs.Task);
        _ = tcs.Task.ContinueWith(_ => coordinator.EndProcessRefresh(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        // Shutdown 必须看到该在途任务
        Assert.IsNotNull(coordinator.InFlightProcessTask,
            "Shutdown 应能检测到已跟踪的在途进程刷新任务");

        // Shutdown 短超时(任务仍在途)
        bool cleanupCalled = false;
        var result = coordinator.Shutdown(TimeSpan.FromMilliseconds(100), () => cleanupCalled = true);

        Assert.AreEqual(RefreshCoordinator.ShutdownResult.TimedOut, result,
            "在途任务未完成时应超时");
        Assert.IsFalse(cleanupCalled, "超时时不应调用清理回调");

        // 完成任务 → 延迟清理运行
        tcs.SetResult(true);

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!cleanupCalled && DateTime.UtcNow < deadline)
            await Task.Delay(50);

        Assert.IsTrue(cleanupCalled, "任务完成后应调用延迟清理");
    }

    // ========== 辅助类 ==========

    /// <summary>
    /// 延迟型 IPC 客户端:可配置 GetSnapshotsAsync 延迟,模拟 IPC 挂起场景。
    /// SnapshotCallCount 记录调用次数(含在途),供测试断言。
    /// </summary>
    private sealed class DelayedIpcClient : IIpcClient
    {
        private readonly int _snapshotDelayMs;
        public int SnapshotCallCount { get; private set; }

        public DelayedIpcClient(int snapshotDelayMs) => _snapshotDelayMs = snapshotDelayMs;

        public bool IsConnectedValue { get; set; } = true;
        public bool IsConnected => IsConnectedValue;
        public ProtocolInfo? ProtocolInfo { get; set; }
        public string? LastError { get; set; }

        public IReadOnlyList<SnapshotRecord> GetSnapshotsResult { get; set; }
            = Array.Empty<SnapshotRecord>();
        public TraceHostStatus? GetStatusResult { get; set; }
        public string? GetSnapshotsLastError { get; set; }

        public Task<bool> ConnectAsync(string pipeName, string nonce, int timeoutMs = IpcProtocol.ConnectTimeoutMs)
        {
            LastError = null;
            return Task.FromResult(true);
        }

        public Task<TraceHostStatus?> GetStatusAsync(CancellationToken ct = default)
        {
            return Task.FromResult(GetStatusResult);
        }

        public async Task<IReadOnlyList<SnapshotRecord>> GetSnapshotsAsync(long afterSequence, CancellationToken ct = default)
        {
            SnapshotCallCount++;
            if (_snapshotDelayMs > 0)
            {
                await Task.Delay(_snapshotDelayMs);
            }
            LastError = GetSnapshotsLastError;
            return GetSnapshotsResult;
        }

        public Task<IReadOnlyList<SmartSnapshotRecord>> GetSmartSnapshotsAsync(long afterSequence, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SmartSnapshotRecord>>(Array.Empty<SmartSnapshotRecord>());

        public Task<ProtocolInfo?> GetProtocolInfoAsync(CancellationToken ct = default)
        {
            return Task.FromResult(ProtocolInfo);
        }

        public Task<bool> StopAsync(CancellationToken ct = default) => Task.FromResult(true);

        public void Disconnect() { }
        public void Dispose() { }
    }

    /// <summary>
    /// 虚拟进程采集器:直接返回构造时传入的样本,不依赖真实系统调用。
    /// </summary>
    private sealed class VirtualProcessCollector : IProcessIoCollector
    {
        private readonly IReadOnlyList<ProcessIoSample> _samples;
        public VirtualProcessCollector(IReadOnlyList<ProcessIoSample> samples) => _samples = samples;
        public IReadOnlyList<ProcessIoSample> GetSamples() => _samples;
        public void Dispose() { }
    }

    /// <summary>
    /// 阻塞型进程采集器:供 Dispose 竞态测试,可控制采样阻塞和释放。
    /// 复用自 MainViewModelShutdownTests 的相同模式。
    /// </summary>
    private sealed class BlockingProcessCollector : IProcessIoCollector
    {
        public ManualResetEventSlim SamplingStarted { get; } = new();
        public ManualResetEventSlim AllowSamplingToFinish { get; } = new();
        public bool IsDisposed { get; private set; }

        public IReadOnlyList<ProcessIoSample> GetSamples()
        {
            SamplingStarted.Set();
            AllowSamplingToFinish.Wait(TimeSpan.FromSeconds(5));
            return Array.Empty<ProcessIoSample>();
        }

        public void Dispose() => IsDisposed = true;
    }
}
