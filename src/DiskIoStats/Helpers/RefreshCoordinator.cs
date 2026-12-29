using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DiskIoStats.Helpers;

/// <summary>
/// 协调进程刷新与 ETW attribution 两个独立路径的生命周期。
/// 让 MainWindow.OnClosed 可观察在途任务、取消、等待有界时间、观察异常，避免忙等和 fire-and-forget。
/// 线程安全。
///
/// WP3 复审扩展:
/// - Gap 2: 提供两个独立 TryStart/End 单飞门 (process / attribution)，
///   替代 MainWindow 的 bool 守卫;由协调器统一管理重入保护。
/// - Gap 3: Shutdown 返回 ShutdownResult 并支持延迟清理;
///   超时后不立即释放资源,注册 continuation 等待在途任务完成后再清理,避免竞态。
/// </summary>
internal sealed class RefreshCoordinator : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private Task? _processRefreshTask;
    private Task? _attributionRefreshTask;
    private Task? _smartRefreshTask;
    private readonly object _gate = new();
    private volatile bool _disposed;
    private volatile bool _shutdownInitiated;

    // Gap 2: 两个独立单飞门 (0 = 空闲, 1 = 占用)
    private int _processRefreshBusy;
    private int _attributionRefreshBusy;
    private int _smartRefreshBusy;

    // Gap 3: 延迟清理跟踪
    private Task? _deferredCleanupTask;

    // H-5: 令牌延迟释放跟踪。Shutdown 超时后后台在途任务仍在使用 _cts,
    // 立即 Dispose 会触发 ObjectDisposedException;改由延迟清理 continuation 最终释放。
    private int _ctsDisposed;
    private bool _deferCtsDispose;

    /// <summary>供 View 层传递到 ViewModel 方法的外部取消令牌。</summary>
    public CancellationToken Token => _cts.Token;

    /// <summary>当前在途的进程刷新任务（可能为 null）。</summary>
    public Task? InFlightProcessTask
    {
        get { lock (_gate) return _processRefreshTask; }
    }

    /// <summary>当前在途的 attribution 刷新任务（可能为 null）。</summary>
    public Task? InFlightAttributionTask
    {
        get { lock (_gate) return _attributionRefreshTask; }
    }

    // ================= Gap 2: 独立单飞门 =================

    /// <summary>
    /// 尝试获取进程刷新门。返回 false 表示已在途或已发起关闭。
    /// 成功后必须调用 <see cref="EndProcessRefresh"/> 释放。
    /// </summary>
    public bool TryStartProcessRefresh()
    {
        if (_shutdownInitiated) return false;
        return Interlocked.CompareExchange(ref _processRefreshBusy, 1, 0) == 0;
    }

    /// <summary>释放进程刷新门。</summary>
    public void EndProcessRefresh()
    {
        Interlocked.Exchange(ref _processRefreshBusy, 0);
    }

    /// <summary>
    /// 尝试获取 attribution 刷新门。返回 false 表示已在途或已发起关闭。
    /// 成功后必须调用 <see cref="EndAttributionRefresh"/> 释放。
    /// </summary>
    public bool TryStartAttributionRefresh()
    {
        if (_shutdownInitiated) return false;
        return Interlocked.CompareExchange(ref _attributionRefreshBusy, 1, 0) == 0;
    }

    /// <summary>释放 attribution 刷新门。</summary>
    public void EndAttributionRefresh()
    {
        Interlocked.Exchange(ref _attributionRefreshBusy, 0);
    }

    /// <summary>
    /// 尝试获取 SMART 刷新门。返回 false 表示已在途或已发起关闭。
    /// 成功后必须调用 <see cref="EndSmartRefresh"/> 释放。
    /// </summary>
    public bool TryStartSmartRefresh()
    {
        if (_shutdownInitiated) return false;
        return Interlocked.CompareExchange(ref _smartRefreshBusy, 1, 0) == 0;
    }

    /// <summary>释放 SMART 刷新门。</summary>
    public void EndSmartRefresh()
    {
        Interlocked.Exchange(ref _smartRefreshBusy, 0);
    }

    // ================= Track 方法 (不变) =================

    /// <summary>
    /// 记录一个新的进程刷新任务。之前记录的同一路径任务不再跟踪（追踪最新在途即可）。
    /// 自动在 task 完成后清除引用（仅当仍是本 task 时）。
    /// </summary>
    public void TrackProcessRefresh(Task task)
    {
        if (task == null) throw new ArgumentNullException(nameof(task));
        lock (_gate)
        {
            if (_disposed) return;
            _processRefreshTask = task;
        }
        _ = task.ContinueWith(t =>
        {
            ObserveTaskException(t, "RefreshCoordinator.ProcessRefresh");
            lock (_gate)
            {
                if (_processRefreshTask == t)
                    _processRefreshTask = null;
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// 记录一个新的 attribution 刷新任务。
    /// 自动在 task 完成后清除引用（仅当仍是本 task 时）。
    /// </summary>
    public void TrackAttributionRefresh(Task task)
    {
        if (task == null) throw new ArgumentNullException(nameof(task));
        lock (_gate)
        {
            if (_disposed) return;
            _attributionRefreshTask = task;
        }
        _ = task.ContinueWith(t =>
        {
            ObserveTaskException(t, "RefreshCoordinator.AttributionRefresh");
            lock (_gate)
            {
                if (_attributionRefreshTask == t)
                    _attributionRefreshTask = null;
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// 记录一个新的 SMART 刷新任务。之前记录的同一路径任务不再跟踪（追踪最新在途即可）。
    /// 自动在 task 完成后清除引用（仅当仍是本 task 时）。
    /// </summary>
    public void TrackSmartRefresh(Task task)
    {
        if (task == null) throw new ArgumentNullException(nameof(task));
        lock (_gate)
        {
            if (_disposed) return;
            _smartRefreshTask = task;
        }
        _ = task.ContinueWith(t =>
        {
            ObserveTaskException(t, "RefreshCoordinator.SmartRefresh");
            lock (_gate)
            {
                if (_smartRefreshTask == t)
                    _smartRefreshTask = null;
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // ================= Gap 3: 安全关闭 + 延迟清理 =================

    /// <summary>
    /// Shutdown 结果，指示在途任务的完成状态及资源释放时机。
    /// </summary>
    public enum ShutdownResult
    {
        /// <summary>所有在途任务在超时内完成或被取消，资源可立即释放。</summary>
        Completed,
        /// <summary>Shutdown 时无在途任务。</summary>
        NoTasks,
        /// <summary>超时到期仍有任务在途。延迟清理已调度，勿立即释放资源。
        /// 待任务完成后清理操作会在 continuation 中执行。</summary>
        TimedOut
    }

    /// <summary>
    /// 关闭流程：取消在途任务并等待有界时间。
    ///
    /// 行为:
    /// - 取消令牌 + 释放单飞门（让 OnTimerTick finally 能正常退出）。
    /// - 在 timeout 内等待所有在途任务完成。
    /// - 正常/取消完成时立即调用 cleanupAction，返回 Completed/NoTasks。
    /// - 超时且仍有任务时：注册 continuation 在任务全部完成后调用 cleanupAction，
    ///   返回 TimedOut；调用方不可立即释放 cleanupAction 可能访问的资源。
    ///
    /// 调用前应确保定时器已停止（不会再触发新的 TryStart / TrackXxx）。
    /// 可重复调用，仅首次生效。
    /// </summary>
    /// <param name="timeout">最大阻塞等待时间。UI 上下文约 3 秒。</param>
    /// <param name="cleanupAction">
    /// 资源释放回调（_viewModel.Dispose、_historyVm.Dispose 等）。
    /// 在正常路径由 Shutdown 同步调用（UI 线程）；在延迟路径由
    /// continuation 在 ThreadPool 调用——回调内部应自行检查 Dispatcher
    /// 可用性以适配 WPF 线程模型。
    /// </param>
    public ShutdownResult Shutdown(TimeSpan timeout, Action cleanupAction) =>
        Shutdown(timeout, cleanupAction, static (tasks, waitTimeout) =>
            Task.WaitAll(tasks, (int)waitTimeout.TotalMilliseconds));

    /// <summary>
    /// 关闭流程（可注入等待实现）：语义与 <see cref="Shutdown(TimeSpan, Action)"/> 相同，
    /// 但由调用方决定如何等待在途任务。H-5: WPF UI 线程可传入基于
    /// <c>DispatcherFrame</c> 的非阻塞 waiter，避免与捕获了
    /// <c>DispatcherSynchronizationContext</c> 的在途任务死锁满整个超时窗口。
    /// </summary>
    /// <param name="timeout">传给 <paramref name="waitAll"/> 的最大等待时间。</param>
    /// <param name="cleanupAction">资源释放回调（语义同上）。</param>
    /// <param name="waitAll">
    /// 等待实现：入参为待等待任务集合与超时时间，返回 true 表示全部完成。
    /// 若内部抛出 <see cref="AggregateException"/>，其中除取消外的异常会记录到错误日志。
    /// </param>
    public ShutdownResult Shutdown(TimeSpan timeout, Action cleanupAction, Func<Task[], TimeSpan, bool> waitAll)
    {
        if (waitAll == null) throw new ArgumentNullException(nameof(waitAll));

        Task? p, a, s;
        lock (_gate)
        {
            if (_shutdownInitiated) return ShutdownResult.Completed;
            _shutdownInitiated = true;
            p = _processRefreshTask;
            a = _attributionRefreshTask;
            s = _smartRefreshTask;
            // R-M4: 只要存在在途任务就先标记延迟释放 _cts,
            // 防止并发/重入的 Dispose 在等待期间提前释放仍在被任务使用的令牌。
            if (p != null || a != null || s != null)
            {
                _deferCtsDispose = true;
            }
        }

        // 释放单飞门：允许 OnTimerTick 的 finally 块正常执行，避免假死锁
        Interlocked.Exchange(ref _processRefreshBusy, 0);
        Interlocked.Exchange(ref _attributionRefreshBusy, 0);
        Interlocked.Exchange(ref _smartRefreshBusy, 0);

        try { _cts.Cancel(); } catch (ObjectDisposedException) { }

        var waitList = new List<Task>(3);
        if (p != null) waitList.Add(p);
        if (a != null) waitList.Add(a);
        if (s != null) waitList.Add(s);

        if (waitList.Count == 0)
        {
            SafeInvoke(cleanupAction, "RefreshCoordinator.Shutdown.NoTasks");
            return ShutdownResult.NoTasks;
        }

        bool allCompleted = false;
        try
        {
            allCompleted = waitAll(waitList.ToArray(), timeout);
        }
        catch (AggregateException ex)
        {
            foreach (var inner in ex.InnerExceptions)
            {
                if (inner is OperationCanceledException) continue;
                ErrorLogger.Log(inner, "RefreshCoordinator.Shutdown");
            }
            // 重新检查：即使 AggregateException 也可能任务实际已完成
            allCompleted = (p == null || p.IsCompleted)
                && (a == null || a.IsCompleted)
                && (s == null || s.IsCompleted);
        }

        if (allCompleted)
        {
            SafeInvoke(cleanupAction, "RefreshCoordinator.Shutdown.Completed");
            // R-M4: 所有任务已完成,解除延迟释放标记;若期间 Dispose 已执行(观察到 defer=true 未释放),
            // 由此处补一次幂等释放,避免 _cts 泄漏。
            bool disposedNow;
            lock (_gate)
            {
                _deferCtsDispose = false;
                disposedNow = _disposed;
            }
            if (disposedNow)
            {
                DisposeCtsOnce();
            }
            return ShutdownResult.Completed;
        }

        // 超时：至少一个任务仍在运行 → 注册延迟清理 continuation，
        // 并在 continuation 的 finally 中释放 _cts（此时在途任务已结束，不再触碰令牌）。
        List<Task> remaining;
        lock (_gate)
        {
            _deferCtsDispose = true;
            remaining = new List<Task>(3);
            if (p != null && !p.IsCompleted) remaining.Add(p);
            if (a != null && !a.IsCompleted) remaining.Add(a);
            if (s != null && !s.IsCompleted) remaining.Add(s);
        }

        var deferredTask = Task.WhenAll(remaining).ContinueWith(t =>
        {
            ObserveTaskException(t, "RefreshCoordinator.DeferredCleanup");
            try
            {
                SafeInvoke(cleanupAction, "RefreshCoordinator.DeferredCleanup");
            }
            finally
            {
                DisposeCtsOnce();
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

        lock (_gate)
        {
            _deferredCleanupTask = deferredTask;
        }

        return ShutdownResult.TimedOut;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!_shutdownInitiated)
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        bool deferCtsDispose;
        Task? deferred;
        lock (_gate)
        {
            deferCtsDispose = _deferCtsDispose;
            deferred = _deferredCleanupTask;
        }

        // H-5: 延迟清理尚未完成时不提前释放 _cts，由 continuation 的 finally 负责释放；
        // 若延迟清理已完成（已释放或即将由幂等的 DisposeCtsOnce 兜底），此处补一次安全释放。
        if (!deferCtsDispose || (deferred != null && deferred.IsCompleted))
        {
            DisposeCtsOnce();
        }

        // 若延迟清理已完成，观察异常（不阻塞）
        if (deferred != null && deferred.IsCompleted)
        {
            ObserveTaskException(deferred, "RefreshCoordinator.Dispose");
        }
    }

    // ================= 私有辅助 =================

    /// <summary>H-5: 幂等释放 _cts，仅首个调用者生效；释放失败不抛出。</summary>
    private void DisposeCtsOnce()
    {
        if (Interlocked.Exchange(ref _ctsDisposed, 1) == 0)
        {
            try { _cts.Dispose(); } catch { }
        }
    }

    private static void SafeInvoke(Action? action, string errorSource)
    {
        if (action == null) return;
        try { action(); }
        catch (Exception ex) { ErrorLogger.Log(ex, errorSource); }
    }

    private static void ObserveTaskException(Task task, string source)
    {
        if (task.IsFaulted && task.Exception != null)
        {
            foreach (var ex in task.Exception.InnerExceptions)
            {
                if (ex is OperationCanceledException) continue;
                ErrorLogger.Log(ex, source);
            }
        }
    }
}
