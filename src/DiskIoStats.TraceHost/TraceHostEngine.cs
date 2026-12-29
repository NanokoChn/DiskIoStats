using System.Diagnostics;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Attribution.Core;
using DiskIoStats.TraceHost.Smart;

namespace DiskIoStats.TraceHost;

/// <summary>
/// TraceHost 核心引擎(方案 A 按需 UAC 提权宿主)。
///
/// 职责:
/// 1. 持有 <see cref="EtwDiskIoAttributor"/> 并管理其生命周期(Start/Stop)
/// 2. 固定周期生成不可变快照(文档 §8.2),存入 <see cref="SnapshotStore"/>
/// 3. 父 WPF 进程监控(ADR §六:轮询 parentPid,2s 间隔,父进程退出则 TraceHost 退出)
/// 4. HostInstanceId 管理(每次启动生成新 Guid,客户端检测重启)
/// 5. 生命周期信号(WaitForExit 阻塞直到父进程退出/Ctrl+C/Stop 调用)
/// 6. IPC 服务端(WP-F:管道名 + nonce 提供时启动,接受 WPF 客户端请求)
///
/// 线程安全:
/// - 快照定时器在 ThreadPool 线程触发
/// - 父进程监控在专用后台线程
/// - IPC 监听在专用后台线程
/// - Stop 可从任意线程调用
/// - SnapshotStore 自身线程安全
/// </summary>
public sealed class TraceHostEngine : IIpcRequestHandler, IDisposable
{
    /// <summary>宿主实例 ID,每次启动生成新 Guid。客户端通过此 ID 检测服务重启。</summary>
    public Guid HostInstanceId { get; } = Guid.NewGuid();

    private readonly TraceHostOptions _options;
    private readonly EtwDiskIoAttributor _attributor;
    private readonly SnapshotStore _snapshotStore;
    private readonly Func<bool> _restartEtw;
    private readonly TimeSpan[] _retryBackoffs;
    private readonly ManualResetEventSlim _exitSignal = new(initialState: false);

    private Timer? _snapshotTimer;
    private Thread? _parentWatcherThread;
    private IpcServer? _ipcServer;
    private SmartCollector? _smartCollector;
    // H-4:跨完整性级别停止事件(Launcher 置位,本进程等待置位后优雅退出)
    private EventWaitHandle? _stopEvent;
    private volatile bool _disposed;
    private volatile bool _running;
    private DateTime _lastSnapshotAt;
    private long _sequenceCounter;

    // D1 修复:Dispose 等待已开始的快照 callback 完成,避免竞态访问已释放资源。
    // 用 _snapshotGate 锁协调:callback 持锁执行,Dispose 持锁等待。
    // 比 Timer.Dispose(WaitHandle) 更可靠:覆盖直接调用和 Timer callback 两种场景。
    private readonly object _snapshotGate = new();

    // 父进程 PID 复用防御:记录父进程启动时间,若 PID 被复用为新进程则视为父进程已退出
    private DateTime? _parentProcessStartTime;

    // 快照单飞保护:防止上一次快照未完成时定时器重入(修复:原实现无单飞保护,慢快照可并发执行)
    private int _snapshotInProgress; // 0=空闲, 1=进行中
    // 快照单飞跳过计数归 TraceHostEngine 所有,避免跳过路径为访问 attributor 而等待 _snapshotGate。
    // Timer 重入时只做原子递增并立即返回,防止慢快照期间积压线程池 callback。
    private long _snapshotSkipped;
    // 快照连续失败计数:达到阈值后停止引擎(修复:原实现无异常边界,Timer 回调异常会终止 TraceHost)
    private int _snapshotConsecutiveFailures;
    private const int MaxSnapshotConsecutiveFailures = 5;

    // WP8-6: ProcessingLoop 退避重启状态
    private int _processingRetryCount;
    private const int MaxProcessingRetries = 3;
    private static readonly int[] RetryBackoffSeconds = [1, 5, 30];
    private static readonly TimeSpan RetryBudgetResetDelay = TimeSpan.FromSeconds(30);
    private readonly object _retryGate = new();
    private Timer? _retryBudgetResetTimer;

    // R-M1: Start/Stop/Dispose 生命周期锁。Stop 可能在 Start 任一启动阶段并发到达,
    // 通过 _stopRequested 记录停止意图,Start 在各关键步骤前检查并统一回滚已创建资源。
    private readonly object _lifecycleGate = new();
    private bool _stopRequested;
    // R-H5: Dispose 幂等保护(程序退出回调可能与 using 块并发/重复进入 Dispose)。
    private int _disposeStarted;
    // WP8-P2c: 是否已因重试耗尽而降级停止。ScheduleRestart 达上限设 true,供 GetStatus 报告最终降级。
    private bool _etwDegraded;

    /// <summary>宿主启动时刻(UTC)。</summary>
    public DateTime StartedAtUtc { get; private set; }

    /// <summary>快照存储(供 WP-F IPC 服务端读取)。</summary>
    public SnapshotStore Snapshots => _snapshotStore;

    /// <summary>当前是否正在运行。</summary>
    public bool IsRunning => _running;

    /// <summary>使用的归因采集器(供诊断和测试访问)。</summary>
    internal EtwDiskIoAttributor Attributor => _attributor;

    /// <summary>
    /// 测试用:强制设置 _running 状态。仅用于不依赖真实 ETW Start 的快照生成测试。
    /// 生产代码不应调用;Start/Stop 负责 _running 生命周期。
    /// </summary>
    internal void SetRunningStateForTest(bool running) => _running = running;

    /// <summary>
    /// 生产构造:根据 options 创建 EtwDiskIoAttributor(使用 QueryDosDeviceDriveResolver)。
    /// </summary>
    public TraceHostEngine(TraceHostOptions options)
        : this(options, CreateAttributorFromOptions(options))
    {
    }

    /// <summary>
    /// 测试构造:注入已创建的 attributor(可用 fake resolver 或 Enabled=false 配置)。
    /// </summary>
    internal TraceHostEngine(
        TraceHostOptions options,
        EtwDiskIoAttributor attributor,
        Func<bool>? restartEtw = null,
        TimeSpan[]? retryBackoffs = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _attributor = attributor ?? throw new ArgumentNullException(nameof(attributor));
        _snapshotStore = new SnapshotStore(maxCapacity: 16);
        _restartEtw = restartEtw ?? RestartEtw;
        _retryBackoffs = retryBackoffs is { Length: > 0 }
            ? retryBackoffs.ToArray()
            : RetryBackoffSeconds.Select(seconds => TimeSpan.FromSeconds(seconds)).ToArray();
    }

    private bool RestartEtw()
    {
        _attributor.Stop();
        return _attributor.Start();
    }

    private static EtwDiskIoAttributor CreateAttributorFromOptions(TraceHostOptions options)
    {
        var settings = new ActualDiskAttributionSettings
        {
            // 双模式:EtwEnabled=false 时 attributor 不启动 ETW 会话(SMART-only 模式)。
            Enabled = options.EtwEnabled,  // 原:硬编码 true;现:由 options 控制
            RetentionSeconds = options.RetentionSeconds,
            TopProcessesPerDrive = options.TopProcessesPerDrive
        };
        return new EtwDiskIoAttributor(settings);
    }

    /// <summary>
    /// 启动引擎:按模式启动 ETW 会话(可选) + 快照定时器(可选) + SMART 采集器(可选) + 父进程监控 + IPC。
    /// 双模式:EtwEnabled=false 时跳过 ETW 启动和快照定时器(SMART-only 模式)。
    /// 返回 false 表示启动失败(ETW 启动失败或 IPC/SMART 初始化失败),不抛异常。
    /// </summary>
    public bool Start()
    {
        lock (_lifecycleGate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(TraceHostEngine));
            if (_running) return true;
            _stopRequested = false;
            _running = true;
        }

        // 启动前重置运行状态,确保 ETW 启动期间并发 GetStatus()/GetSnapshots() 看到一致状态。
        StartedAtUtc = DateTime.UtcNow;
        _lastSnapshotAt = StartedAtUtc;
        _exitReason = HostExitReason.Unknown;
        _snapshotConsecutiveFailures = 0;
        _etwDegraded = false;
        lock (_retryGate)
        {
            _retryState = null;
            _processingRetryCount = 0;
        }

        // 记录父进程启动时间,用于 PID 复用防御
        _parentProcessStartTime = TryGetProcessStartTime(_options.ParentPid);

        // P1-6: 统一异常回滚。Start 中任一子系统初始化抛异常时,清理已启动的部分资源,
        // 避免留下半启动进程(ETW 已开但 IPC 未就绪,或 SmartCollector 已启动但 Timer 异常)。
        try
        {
            // H-4(TraceHost 侧):打开 Launcher 预先创建的停止事件;打不开则降级为父 PID 轮询
            OpenStopEventIfConfigured();

            // R-M1: 打开停止事件后、启动任何子系统前检查是否已收到停止请求。
            if (AbortStartIfStopRequested()) return false;

            // C-1 修复:先启动 IPC 服务端(绑定期望父 PID),再启动 ETW(含 2s+ Rundown),
            // 消除 ETW 启动空窗期间命名管道未监听、被低权限进程抢注同名管道的窗口。
            // ADR §六:WPF 启动 TraceHost 时传入 --pipe-name --nonce,TraceHost 创建带 DACL 的管道
            // (R-M1: _running 已在生命周期锁内提前置 true,ETW 启动期间的 IPC 请求(含 Stop)可被正确处理。)
            if (!string.IsNullOrWhiteSpace(_options.PipeName)
                && !string.IsNullOrWhiteSpace(_options.Nonce))
            {
                _ipcServer = new IpcServer(
                    _options.PipeName, _options.Nonce, this, expectedParentPid: _options.ParentPid);
                if (AbortStartIfStopRequested()) return false;
                _ipcServer.Start();
            }

            // 双模式:仅在 EtwEnabled 时启动 ETW(可能因权限或配置失败)
            if (_options.EtwEnabled)
            {
                // 启动 ETW(可能因权限或配置失败)
                if (!_attributor.Start())
                {
                    // ETW 启动失败:返回 false 前停止并释放已启动的 IPC 服务端,避免半启动残留。
                    // (保留 attributor 未释放,供 Program.cs 读取 GetStatus() 诊断失败原因。)
                    _running = false;
                    try { _ipcServer?.Stop(); } catch { }
                    try { _ipcServer?.Dispose(); } catch { }
                    _ipcServer = null;
                    DisposeStopEvent();
                    return false;
                }

                // R-M1: ETW 启动期间(含 2s+ Rundown)Stop 可能已到达,返回前必须检查并回滚
                if (AbortStartIfStopRequested()) return false;

                // WP8-6: 订阅 ProcessingLoop 意外退出回调,触发有界退避重启(仅 ETW 模式)
                _attributor.OnUnexpectedStop = OnProcessingLoopStopped;
            }

            // R-M1: 创建定时器/采集器/父进程监控线程前检查停止请求
            if (AbortStartIfStopRequested()) return false;

            // 快照定时器:仅在 ETW 模式时创建(SMART-only 无 ETW 数据可快照)
            if (_options.EtwEnabled)
            {
                _snapshotTimer = new Timer(GenerateSnapshot, null,
                    dueTime: TimeSpan.FromSeconds(_options.SnapshotIntervalSeconds),
                    period: TimeSpan.FromSeconds(_options.SnapshotIntervalSeconds));
            }

            // SMART 采集:仅在 SmartEnabled 时启动(独立于 ETW)
            // 响应审查 P1-4:dueTime=0 立即首次采集
            if (_options.SmartEnabled)
            {
                if (AbortStartIfStopRequested()) return false;
                _smartCollector = new SmartCollector(
                    HostInstanceId,
                    new PhysicalDiskEnumerator(),
                    new SmartReader(),
                    _options.SmartIntervalSeconds);
                _smartCollector.Start();
            }

            if (AbortStartIfStopRequested()) return false;

            // 父进程监控:后台线程轮询 parentPid(优先等待停止事件)
            _parentWatcherThread = new Thread(ParentWatcherLoop)
            {
                IsBackground = true,
                Name = "TraceHost-ParentWatcher"
            };
            _parentWatcherThread.Start();

            return true;
        }
        catch (Exception ex)
        {
            // P1-6: 统一异常回滚。清理已启动的部分资源,避免半启动进程残留。
            System.Diagnostics.Trace.WriteLine(
                $"[TraceHostEngine.Start] 异常: {ex.Message}。回滚已启动资源。");
            RollbackStartedResources();
            return false;
        }
    }

    /// <summary>
    /// R-M1: 在生命周期锁内检查是否已请求停止或已释放;命中时统一回滚已创建资源并返回 true。
    /// </summary>
    private bool AbortStartIfStopRequested()
    {
        lock (_lifecycleGate)
        {
            if (!_stopRequested && !_disposed) return false;
        }

        RollbackStartedResources();
        return true;
    }

    /// <summary>
    /// R-M1: 统一回滚 Start 已创建/启动的部分资源(异常路径与停止请求路径共用)。
    /// </summary>
    private void RollbackStartedResources()
    {
        lock (_lifecycleGate)
        {
            _running = false;
        }

        try { _smartCollector?.Dispose(); } catch { }
        _smartCollector = null;

        try { _ipcServer?.Stop(); } catch { }
        try { _ipcServer?.Dispose(); } catch { }
        _ipcServer = null;

        DisposeStopEvent();

        var timer = _snapshotTimer;
        _snapshotTimer = null;
        timer?.Dispose();

        if (_options.EtwEnabled)
        {
            try { _attributor.Stop(); } catch { }
            try { _attributor.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// H-4:打开 Launcher 预先创建的停止事件(可选)。
    /// 打开失败则降级忽略,继续依靠父 PID 轮询检测退出。
    /// </summary>
    private void OpenStopEventIfConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.StopEventName)) return;

        try
        {
            if (EventWaitHandle.TryOpenExisting(_options.StopEventName, out var stopEvent))
            {
                _stopEvent = stopEvent;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine(
                $"[TraceHostEngine.Start] 打开停止事件失败,降级为父 PID 轮询: {ex.GetType().Name}");
            _stopEvent = null;
        }
    }

    /// <summary>释放停止事件句柄并置 null(重复调用安全)。</summary>
    private void DisposeStopEvent()
    {
        var stopEvent = Interlocked.Exchange(ref _stopEvent, null);
        try { stopEvent?.Dispose(); } catch { }
    }

    /// <summary>
    /// 阻塞当前线程直到收到退出信号(父进程退出/Ctrl+C/Stop 调用)。
    /// 返回退出原因。
    /// </summary>
    public HostExitReason WaitForExit()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(TraceHostEngine));
        _exitSignal.Wait();
        return _exitReason;
    }

    private volatile HostExitReason _exitReason = HostExitReason.Unknown;

    /// <summary>停止引擎:停止 IPC + 停止定时器 + 停止 ETW + 清理。可重复调用。</summary>
    public void Stop(HostExitReason reason = HostExitReason.ManualStop)
    {
        // R-M1: 无条件记录停止意图(即使 _running 当前为 false),
        // 让正在进入/进行中的 Start 感知并回滚,避免 Stop 落空后 Start 继续启动子系统。
        lock (_lifecycleGate)
        {
            _stopRequested = true;
        }

        if (!_running) return;
        _running = false;
        lock (_retryGate)
        {
            _retryBudgetResetTimer?.Dispose();
            _retryBudgetResetTimer = null;
        }
        _exitReason = reason;

        // 先停止 IPC,避免新请求进入
        try { _ipcServer?.Stop(); } catch { }

        _exitSignal.Set();
    }

    /// <summary>
    /// #1 修复:IPC Stop 请求的入口。仅设置退出信号,不立即停止 IPC。
    ///
    /// 设计权衡:Stop() 会调用 _ipcServer.Stop(),后者 Dispose 当前活动连接(_activeConnection),
    /// 这会中断正在处理的 Stop 请求的响应写入。RequestStop() 只设置信号,
    /// 让 HandleRequest 完成 Stop 响应写入并返回客户端,然后主循环(WaitForExit 返回后)
    /// 通过 Program.cs 的 using 块调用 Dispose() 完成完整清理(停止 IPC + 释放 ETW)。
    ///
    /// 调用顺序:客户端 Stop 请求 -> HandleRequest -> RequestStop() 设置信号 ->
    ///   响应写回客户端 -> HandleConnection 退出 -> 监听线程退出(无新流创建) ->
    ///   WaitForExit 返回 -> Program.cs using 块 -> engine.Dispose() -> ETW 清理。
    /// </summary>
    public void RequestStop()
    {
        // R-M1: 与 Stop 一致记录停止意图,防止与 Start 生命周期竞态。
        lock (_lifecycleGate)
        {
            _stopRequested = true;
        }

        if (!_running) return;
        _running = false;
        _exitReason = HostExitReason.ManualStop;
        // 不调用 _ipcServer.Stop():避免 Dispose 当前活动连接,导致 Stop 响应写入失败。
        // 监听循环在下一轮 _running 检查时退出,不再创建新流接受新请求。
        _exitSignal.Set();
    }

    /// <summary>
    /// 快照生成回调(由定时器触发,也可由测试手动调用)。
    /// 调用 EtwDiskIoAttributor.Snapshot() 获取当前窗口样本,
    /// 包装为不可变 SnapshotRecord 存入 SnapshotStore。
    ///
    /// 修复(单飞保护 + 异常边界 + 生命周期协调):
    /// - 原实现无单飞保护:慢快照(高 IOPS 下 TTL 扫描 + Top-N 排序耗时长)会被下一轮定时器重入,
    ///   导致 _lastSnapshotAt、序列号和窗口语义交叉,增加锁等待。
    /// - 原实现无异常边界:Timer 回调中的未处理异常会直接终止 TraceHost 进程。
    /// - F2 修复:原 D1 实现的 lock 只覆盖正常快照主体,异常路径(catch)和 finally 仍在锁外,
    ///   Dispose 可在 catch 调用 RecordSnapshotFailure 前释放 attributor(竞态)。
    /// 修复:
    /// - 使用 Interlocked.CompareExchange 做单飞保护,忙时跳过本轮。
    /// - try/catch 包裹快照生成,连续失败达到阈值后停止引擎。
    /// - F2:完整 try/catch/finally 放入 lock(_snapshotGate),
    ///   确保 Dispose 等待真实快照 callback 完整退出(含异常处理和 finally 清零)后再释放 attributor。
    /// - 单飞跳过路径仅原子递增 Engine 自有计数,不访问 attributor 也不等待生命周期锁。
    /// </summary>
    internal void GenerateSnapshot(object? state)
    {
        // F2:用 _snapshotGate 锁覆盖真实快照 callback 的完整生命周期(包括异常处理、finally)。
        // Dispose 持同一锁等待,确保 callback 不会在 Dispose 释放 attributor 后访问它。
        if (!_running || _disposed) return;

        // 单飞保护:若上一次快照仍在进行,跳过本轮(避免重入导致窗口语义交叉)
        if (Interlocked.CompareExchange(ref _snapshotInProgress, 1, 0) != 0)
        {
            // 跳过路径不访问可释放的 attributor,因此无需等待 _snapshotGate。
            // 这是 Timer 重入热路径:必须立即返回,避免慢快照导致 callback 积压。
            Interlocked.Increment(ref _snapshotSkipped);
            return;
        }

        var sw = Stopwatch.StartNew();
        // F2:完整 try/catch/finally 放入锁内,确保 Dispose 等待异常处理和 finally 清零完成。
        // 原实现 lock 在 try 内部,异常离开 lock 块后锁释放,catch/finally 在锁外执行,
        // Dispose 可在 catch/finally 执行前释放 attributor(竞态)。
        lock (_snapshotGate)
        {
            try
            {
                // 双重检查:持锁后可能 Dispose 已设置 _disposed
                if (_disposed || !_running) return;

                var now = DateTime.UtcNow;
                var windowStarted = _lastSnapshotAt;
                var samples = _attributor.Snapshot();
                var status = _attributor.GetStatus();
                status.SnapshotSkipped = Interlocked.Read(ref _snapshotSkipped);
                var sequence = Interlocked.Increment(ref _sequenceCounter);

                var record = new SnapshotRecord(
                    HostInstanceId: HostInstanceId,
                    SequenceNumber: sequence,
                    WindowStartedAt: windowStarted,
                    WindowEndedAt: now,
                    GeneratedAt: now,
                    Samples: samples,
                    Status: status);

                _snapshotStore.Add(record);
                _lastSnapshotAt = now;
                _snapshotConsecutiveFailures = 0;
            }
            catch (Exception ex)
            {
                // F2:catch 在锁内,Dispose 必须等待异常处理完成
                _snapshotConsecutiveFailures++;
                if (!_disposed) _attributor.RecordSnapshotFailure(ex);
                if (_snapshotConsecutiveFailures >= MaxSnapshotConsecutiveFailures)
                {
                    Stop(HostExitReason.SnapshotFailed);
                }
            }
            finally
            {
                // F2:finally 在锁内,确保 Dispose 等待 _snapshotInProgress 清零
                sw.Stop();
                if (!_disposed) _attributor.SetSnapshotDurationMs(sw.ElapsedMilliseconds);
                Interlocked.Exchange(ref _snapshotInProgress, 0);
            }
        }
    }

    /// <summary>
    /// WP8-6: ProcessingLoop 意外退出时的回调。
    /// 有界退避重启(1s/5s/30s,最大 3 次)。
    /// 权限/会话冲突不可无限重试,超限后降级。
    ///
    /// WP8-P2(返工二): 状态机语义修正。
    /// _processingRetryCount 表示"已发生的重试尝试次数"(无论触发来源)。
    /// 每次 ScheduleRestart 调用都递增计数并据此选择退避档位、检查上限。
    /// 原实现用 isInitialRetry 区分"ProcessingLoop 退出触发"与"Start 失败再调度",
    /// 导致 Start 失败路径(isInitialRetry=false)不递增计数,重试永久停留在计数 1(5s 档),
    /// 永远到不了 30s,也永不降级(无限后台重试)。
    /// 修正:统一在 ScheduleRestart 入口递增计数,两条路径共用同一状态机。
    /// </summary>
    private void OnProcessingLoopStopped(EtwAttributionState state, string? errorMsg)
    {
        if (_disposed || !_running) return;
        ScheduleRestart(errorMsg);
    }

    /// <summary>
    /// WP8-P2(返工二): 调度一次延迟重启。
    /// 每次调用都递增 _processingRetryCount 并据此选择退避档位;达到上限则降级停止。
    /// ProcessingLoop 意外退出和 Start 失败两条路径共用此方法,确保计数和退避档位正确推进。
    ///
    /// 退避档位映射(RetryBackoffSeconds=[1,5,30],MaxProcessingRetries=3):
    /// - 第 1 次重试(count 递增到 1): 1s
    /// - 第 2 次重试(count 递增到 2): 5s
    /// - 第 3 次重试(count 递增到 3): 30s
    /// - 第 3 次重试的 Start 若再失败,再次调用 ScheduleRestart 时 count 已达上限 -> 降级停止。
    /// </summary>
    /// <param name="reason">重启原因(诊断日志)。</param>
    private void ScheduleRestart(string? reason)
    {
        if (_disposed || !_running) return;

        int attempt;
        TimeSpan backoff;
        DateTime nextRetryAt;
        lock (_retryGate)
        {
            if (_disposed || !_running) return;
            // 同一时刻只允许一个待执行重试；重复的意外退出通知不创建并行重启链。
            if (_retryState?.NextRetryAtUtc is not null) return;

            _retryBudgetResetTimer?.Dispose();
            _retryBudgetResetTimer = null;
            attempt = ++_processingRetryCount;
            if (attempt > MaxProcessingRetries)
            {
                _etwDegraded = true;
                _retryState = new EtwRetryState(attempt, null, reason);
                backoff = TimeSpan.Zero;
                nextRetryAt = default;
            }
            else
            {
                backoff = _retryBackoffs[Math.Min(attempt - 1, _retryBackoffs.Length - 1)];
                nextRetryAt = DateTime.UtcNow.Add(backoff);
                _retryState = new EtwRetryState(attempt, nextRetryAt, reason);
            }
        }

        if (attempt > MaxProcessingRetries)
        {
            System.Diagnostics.Trace.WriteLine(
                $"[TraceHostEngine] ETW 重试已达上限({MaxProcessingRetries} 次),放弃重启并降级停止。原因: {reason}");
            Stop(HostExitReason.EtwStartFailed);
            return;
        }

        System.Diagnostics.Trace.WriteLine(
            $"[TraceHostEngine] ETW 将在 {backoff.TotalSeconds:0.###}s 后重试(第 {attempt}/{MaxProcessingRetries} 次,下次预计 {nextRetryAt:O})。原因: {reason}");

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                Thread.Sleep(backoff);
                if (_disposed || !_running) return;
                lock (_retryGate)
                {
                    // 已被成功恢复、停止或后继状态替换时，本工作项失效。
                    if (_retryState is null
                        || _retryState.Attempt != attempt
                        || _retryState.NextRetryAtUtc is null)
                    {
                        return;
                    }
                    _retryState = _retryState with { NextRetryAtUtc = null };
                }

                // 先 Stop 清理旧会话,再 Start 重建。
                // Stop 在此线程调用是安全的:它摘取资源后锁外清理,不阻塞 IPC/Timer。
                if (!_restartEtw())
                {
                    // WP8-P2: Start 失败时再次调度下一次退避(计数会递增),
                    // 而非立即降级,确保 1s->5s->30s 三阶段退避完整执行。
                    System.Diagnostics.Trace.WriteLine(
                        $"[TraceHostEngine] ETW 重启 Start 失败(第 {attempt} 次),将调度下一次退避重试。");
                    ScheduleRestart($"Start() 返回 false(第 {attempt} 次重试)");
                }
                else
                {
                    OnRestartSucceeded();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine(
                    $"[TraceHostEngine] ETW 重启异常: {ex.GetType().Name}");
                // 异常也走重新调度路径,保持退避语义一致
                ScheduleRestart($"重启异常: {ex.GetType().Name}");
            }
        });
    }

    /// <summary>
    /// 重启成功后立即清除“待重试”展示；预算在稳定运行一段时间后才恢复，
    /// 避免瞬时成功让持续故障无限获得新的三次机会。
    /// </summary>
    private void OnRestartSucceeded()
    {
        lock (_retryGate)
        {
            if (_disposed || !_running) return;
            _retryState = null;
            _etwDegraded = false;
            _retryBudgetResetTimer?.Dispose();
            _retryBudgetResetTimer = new Timer(
                _ => ResetRetryBudgetAfterStableRun(),
                null,
                RetryBudgetResetDelay,
                Timeout.InfiniteTimeSpan);
        }
    }

    private void ResetRetryBudgetAfterStableRun()
    {
        lock (_retryGate)
        {
            if (!_disposed && _running && _retryState is null && !_etwDegraded)
            {
                _processingRetryCount = 0;
            }
            _retryBudgetResetTimer?.Dispose();
            _retryBudgetResetTimer = null;
        }
    }

    /// <summary>
    /// WP8-P2c: 当前 ETW 重试状态快照(供 GetStatus 报告重试次数/下次重试时间/降级信息)。
    /// ScheduleRestart 设置；Start 成功后清除，避免 UI 报告已经过期的下一次重试。
    /// 非管理员环境 Start 持续失败时,UI 可据此显示"正在重试(N/3),预计 Xs 后再次尝试"。
    /// NextRetryAtUtc 为 null 表示已降级停止(无待执行重试)。
    /// </summary>
    internal sealed record EtwRetryState(int Attempt, DateTime? NextRetryAtUtc, string? LastReason);
    private EtwRetryState? _retryState;

    /// <summary>
    /// 父进程监控循环:每 2s 检查 parentPid 是否存活。
    /// 父进程退出 → 触发 Stop(ParentExited)。
    /// ADR §六:不使用 Job Object,轮询 + 超时已足够。
    /// </summary>
    private void ParentWatcherLoop()
    {
        var parentPid = _options.ParentPid;
        while (_running && !_disposed)
        {
            try
            {
                // H-4:优先等待跨完整性级别停止事件(Launcher 置位后立即唤醒并优雅退出);
                // 未配置或打开失败时降级为 2s 休眠轮询父 PID。
                var stopEvent = _stopEvent;
                if (stopEvent != null)
                {
                    bool signaled;
                    try
                    {
                        signaled = stopEvent.WaitOne(2000);
                    }
                    catch (ObjectDisposedException)
                    {
                        // Dispose 已释放事件句柄:监控线程退出
                        return;
                    }

                    if (signaled)
                    {
                        Stop(HostExitReason.ManualStop);
                        return;
                    }
                }
                else
                {
                    Thread.Sleep(2000);
                }

                if (!_running) break;

                // 检查父进程是否存活(含 PID 复用检测)
                if (!IsParentProcessAlive(parentPid))
                {
                    Stop(HostExitReason.ParentExited);
                    return;
                }
            }
            catch (ThreadInterruptedException)
            {
                // Stop() 中断线程时退出
                return;
            }
            catch
            {
                // 忽略单次检测异常,继续轮询
            }
        }
    }

    /// <summary>
    /// 检查指定 PID 的进程是否存活(静态方法,不含 PID 复用检测,供测试使用)。
    /// 修复:释放 Process 对象避免句柄泄漏。
    /// </summary>
    internal static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;  // PID 不存在
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;  // 权限不足访问
        }
        catch (InvalidOperationException)
        {
            return false;  // 进程已退出
        }
    }

    /// <summary>
    /// 检查父进程是否存活(实例方法,含 PID 复用检测)。
    /// 修复:释放 Process 对象避免句柄泄漏;增加 PID 复用检测(启动时间不匹配则视为父进程已退出)。
    /// </summary>
    internal bool IsParentProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            // PID 复用防御:若记录了父进程启动时间,检查当前进程启动时间是否匹配
            // PID 被回收后分配给新进程,启动时间必然不同 → 视为父进程已退出
            if (_parentProcessStartTime.HasValue)
            {
                var currentStartTime = proc.StartTime;
                if (currentStartTime != _parentProcessStartTime.Value)
                {
                    return false;  // PID 被复用
                }
            }
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;  // PID 不存在
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;  // 权限不足访问
        }
        catch (InvalidOperationException)
        {
            return false;  // 进程已退出
        }
    }

    /// <summary>获取指定 PID 进程的启动时间(用于 PID 复用检测)。失败返回 null。</summary>
    private static DateTime? TryGetProcessStartTime(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.StartTime;
        }
        catch
        {
            return null;
        }
    }

    // ===== IIpcRequestHandler 实现(WP-F:IPC 请求处理) =====

    /// <summary>
    /// 获取采集状态(文档 §10.1 GetStatusAsync)。
    /// 从 EtwAttributionStatus 映射到 IPC 传输的 TraceHostStatus。
    /// </summary>
    public TraceHostStatus GetStatus()
    {
        var s = _attributor.GetStatus();
        var snapshotSkipped = Interlocked.Read(ref _snapshotSkipped);
        EtwRetryState? retryState;
        bool etwDegraded;
        lock (_retryGate)
        {
            retryState = _retryState;
            etwDegraded = _etwDegraded;
        }

        return new TraceHostStatus
        {
            ProtocolVersion = IpcProtocol.Version,
            HostInstanceId = HostInstanceId,
            ServiceStartedAt = StartedAtUtc,
            EtwState = s.State,
            LastHealthyAt = (s.State == EtwAttributionState.Running && string.IsNullOrEmpty(s.ErrorMessage))
                ? s.LastUpdate : null,
            EventsProcessed = s.EventsProcessed,
            FileNameEvents = s.FileNameEvents,
            ResolvedNameEvents = s.ResolvedNameEvents,
            MappingHits = s.MappingHits,
            UnmappedEvents = s.UnmappedEvents,
            UnresolvedNames = s.UnresolvedNames,
            EventsLost = s.EventsLost,
            FileKeyMapSize = s.FileKeyMapSize,
            MappingsEvicted = s.EvictedMappings,
            StopFailures = s.StopFailures,  // E4:恢复兼容赋值(旧客户端读取)
            RundownFailures = s.RundownFailures,
            ShutdownFailures = s.ShutdownFailures,
            SnapshotFailures = s.SnapshotFailures,
            LastFailureStage = s.LastFailureStage,
            LastFailureMessage = s.LastFailureMessage,
            LastFailureAt = s.LastFailureAt,
            SnapshotDurationMs = s.SnapshotDurationMs,
            SnapshotSkipped = snapshotSkipped,
            FileObjectMapSize = s.FileObjectMapSize,
            PeakWindowEntries = s.PeakWindowEntries,
            LatestSequenceNumber = _snapshotStore.LatestSequence,
            Coverage = s.Coverage,
            TotalBytes = s.TotalBytes,
            UnmappedBytes = s.UnmappedBytes,
            LastWindowUnmappedRatio = s.LastWindowUnmappedRatio,
            AttributionQuality = s.AttributionQuality,
            ConsecutiveHighWindows = s.ConsecutiveHighWindows,
            ErrorMessage = s.ErrorMessage,
            // WP8-P2c: 报告 ETW 重试与降级状态(文档 §10.2 要求:下次重试时间、当前重试次数、最终降级)
            EtwRetryAttempt = retryState?.Attempt ?? 0,
            EtwNextRetryAtUtc = retryState?.NextRetryAtUtc,
            EtwDegraded = etwDegraded,
            EtwRetryLastReason = retryState?.LastReason
        };
    }

    /// <summary>
    /// 获取序列号大于 afterSequence 的快照(文档 §10.1 GetSnapshotsAsync)。
    /// 返回的是不可变快照,IPC 发送失败不会消费数据(可重试)。
    /// </summary>
    public IReadOnlyList<SnapshotRecord> GetSnapshots(long afterSequence)
    {
        return _snapshotStore.GetAfter(afterSequence);
    }

    /// <summary>
    /// 获取序列号大于 afterSequence 的 SMART 快照(文档 §10.1 GetSmartSnapshotsAsync)。
    /// SMART-only 模式或双模式时可用。未启用 SMART 时返回空列表。
    /// </summary>
    public IReadOnlyList<SmartSnapshotRecord> GetSmartSnapshots(long afterSequence)
    {
        if (_smartCollector == null) return Array.Empty<SmartSnapshotRecord>();

        var entries = _smartCollector.GetAfter(afterSequence);
        if (entries.Count == 0) return Array.Empty<SmartSnapshotRecord>();

        var result = new List<SmartSnapshotRecord>(entries.Count);
        foreach (var entry in entries)
        {
            result.Add(new SmartSnapshotRecord(
                HostInstanceId: entry.HostInstanceId,
                SequenceNumber: entry.SequenceNumber,
                GeneratedAt: entry.GeneratedAt,
                Disks: entry.Disks));
        }
        return result;
    }

    /// <summary>
    /// 获取协议信息(文档 §10.1 GetProtocolInfoAsync)。
    /// 客户端握手成功后查询服务端能力。
    /// </summary>
    public ProtocolInfo GetProtocolInfo()
    {
        return new ProtocolInfo
        {
            ProtocolVersion = IpcProtocol.Version,
            HostInstanceId = HostInstanceId,
            ServiceStartedAt = StartedAtUtc,
            MaxRequestPayloadBytes = IpcProtocol.MaxRequestPayloadBytes,
            MaxResponsePayloadBytes = IpcProtocol.MaxResponsePayloadBytes,
            Capabilities = 0
        };
    }

    public void Dispose()
    {
        // R-H5: 幂等保护,避免退出回调与 using 块并发/重复进入清理流程。
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
        lock (_lifecycleGate)
        {
            _disposed = true;
            _stopRequested = true;
            _running = false;
        }
        _exitSignal.Set();
        lock (_retryGate)
        {
            _retryBudgetResetTimer?.Dispose();
            _retryBudgetResetTimer = null;
        }

        // 释放 IPC 服务端
        try { _ipcServer?.Dispose(); } catch { }
        _ipcServer = null;

        // 停止 Timer(不再触发新 callback)
        var timer = _snapshotTimer;
        _snapshotTimer = null;
        timer?.Dispose();

        // 停止 SMART 采集(在 ETW 清理之前,避免 SMART Timer 与 ETW Dispose 竞态)
        try { _smartCollector?.Dispose(); } catch { }
        _smartCollector = null;

        // D1 + WP8-8 修复:持 _snapshotGate 锁等待正在执行的 callback 完成。
        // WP8-8: 加超时(10s)防止死锁导致 Dispose 无限阻塞。
        // WP8-P1a: 超时后进入安全降级--不强制 Dispose attributor(callback 可能仍持锁访问它,
        // 强制 Dispose 会造成 use-after-dispose/数据竞争/关闭崩溃)。
        // 仅清理不依赖 callback 的资源(IPC/Timer/store);attributor 释放只在已获取锁时进行。
        var lockAcquired = false;
        try
        {
            Monitor.TryEnter(_snapshotGate, TimeSpan.FromSeconds(10), ref lockAcquired);
            if (!lockAcquired)
            {
                // 超时降级:callback 仍可能持锁访问 attributor,不可 Dispose。
                // 记录后跳过 attributor 释放,避免 use-after-dispose。
                System.Diagnostics.Trace.WriteLine(
                    "[TraceHostEngine.Dispose] 等待 _snapshotGate 超时(10s),快照 callback 可能仍持有 attributor。安全降级:不释放 attributor,仅清理 IPC/Timer/store。");
            }

            // 中断父进程监控线程
            _parentWatcherThread?.Interrupt();
            if (_parentWatcherThread?.IsAlive == true)
            {
                _parentWatcherThread.Join(TimeSpan.FromSeconds(2));
            }
            _parentWatcherThread = null;

            // H-4:在父进程监控线程退出后释放停止事件句柄
            DisposeStopEvent();

            // WP8-P1a: 仅在已获取锁(即 callback 已完整退出)时才释放 attributor。
            // 超时分支跳过 attributor 释放,避免 callback 仍在访问它时强制 Dispose。
            // 双模式:SMART-only(EtwEnabled=false)时 attributor 未启动,跳过 Stop/Dispose。
            if (lockAcquired && _options.EtwEnabled)
            {
                try { _attributor.Stop(); } catch { }
                try { _attributor.Dispose(); } catch { }
            }

            _snapshotStore.Clear();
        }
        finally
        {
            if (lockAcquired) Monitor.Exit(_snapshotGate);
        }
    }
}

/// <summary>TraceHost 退出原因(供诊断和日志)。</summary>
public enum HostExitReason
{
    /// <summary>未知(尚未触发退出)。</summary>
    Unknown,

    /// <summary>父 WPF 进程退出(轮询检测到 parentPid 不存在)。</summary>
    ParentExited,

    /// <summary>手动调用 Stop()(WPF 主动通知停止或 Ctrl+C)。</summary>
    ManualStop,

    /// <summary>ETW 启动失败(权限不足或提供者启用失败)。</summary>
    EtwStartFailed,

    /// <summary>快照连续失败达到阈值(防止持续异常状态)。</summary>
    SnapshotFailed
}
