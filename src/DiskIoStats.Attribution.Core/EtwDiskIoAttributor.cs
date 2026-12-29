using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using DiskIoStats.Attribution.Contracts;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;
using Microsoft.Win32.SafeHandles;

namespace DiskIoStats.Attribution.Core;

/// <summary>
/// ETW 高级精准定位采集器:启动内核 ETW 会话,捕获 FileIO 事件,
/// 通过 FileKey→盘符映射,将进程的读/写字节归属到目标盘符。
///
/// 架构边界(文档):
/// - 主程序保持 asInvoker;本 POC 在进程内直接启动 ETW(测试需提权)。
///   Phase 2 将提取为按需 UAC 提权的独立 TraceHost + 受限命名管道。
/// - 不修改现有 NativeProcessIoCollector / ProcessIoSample 语义;产出的 ProcessDiskIoSample
///   独立存放,不混入既有累计统计。
/// - 默认不持久化文件路径;聚合器只存盘符不存完整路径。
///
/// ETW 事件关联键(Windows ETW 合约,经微软官方文档 evntrace.h 确认):
/// - 关键字:DiskIO | DiskFileIO | FileIOInit
///   - DiskFileIO(0x200): FileIo_Name 事件(建立 FileKey→盘符映射)
///     微软文档明确要求"必须同时启用 EVENT_TRACE_FLAG_DISK_IO",否则 Name 事件不触发
///   - DiskIO(0x100): DiskIo_TypeGroup1/3(物理盘 I/O),是 DiskFileIO 的前置要求
///   - FileIOInit(0x04000000): FileIo_ReadWrite(归因)+ FileIo_SimpleOp(Close 清理映射)
///     + FileIo_Create + FileIo_Info + FileIo_DirEnum
/// - FileIOName 事件提供 NT 路径(如 \Device\HarddiskVolume3\work\a.bin),
///   经 ILogicalDriveResolver(QueryDosDevice) 解析为逻辑盘符 C:
/// - FileIOReadWrite 事件的 FileKey 与 FileIOName 的 FileKey 关联
///   (TraceEvent 库已处理原生 FileObject↔FileKey 映射)
///
/// 权限:内核 ETW 会话(Event Trace System Logger)需管理员权限。非提权启动时
/// 状态降级为 PermissionDenied,不抛异常、不崩溃。
/// </summary>
public sealed class EtwDiskIoAttributor : IDisposable
{
    /// <summary>
    /// ETW 内核会话名。使用 KernelTraceEventParser.KernelSessionName("NT Kernel Logger")而非自定义名,
    /// 因为 TraceEvent 库在 Win8+ 上对非 KernelSessionName 的会话使用 EVENT_TRACE_SYSTEM_LOGGER_MODE 路径,
    /// 该路径在 Windows 11 24H2 上可能返回 ERROR_NO_SYSTEM_RESOURCES (0x800705AA)。
    /// 使用 KernelSessionName 走传统 ETWKernelControl.StartKernelSession 路径,兼容性更好。
    /// 限制:系统全局只能有一个 "NT Kernel Logger" 会话,TraceEvent 库遇到冲突(0xB7)会自动停止旧会话并重试。
    /// </summary>
    private readonly string _sessionName = KernelTraceEventParser.KernelSessionName;
    private readonly DriveAttributionAggregator _aggregator;
    private readonly ILogicalDriveResolver _driveResolver;
    private readonly EtwAttributionStatus _status = new();
    private readonly object _gate = new();
    private readonly int _topN;
    private readonly ActualDiskAttributionSettings _settings;

    private TraceEventSession? _session;
    private ETWTraceEventSource? _source;
    private Thread? _processingThread;
    private bool _disposed;
    // WP8-P1d: 测试 seam,验证 Dispose 是否真正调用(GetStatus 无 disposed 检查,无法用于断言)。
    internal bool IsDisposed => _disposed;
    // volatile: ProcessingLoop finally 不持 _gate 直接写,Stop 在 _gate 内读,需保证可见性
    private volatile bool _running;
    // WP8-1: Starting 状态门,防止 Rundown(锁外执行)期间并发 Start/Stop/Dispose 产生竞态
    private volatile bool _starting;
    // 每次 Start 分配唯一代次。Stop/Dispose 取消时递增，防止新 Start 把 _starting 重新设为 true
    // 后，旧 Start 误把新代次的 Starting 状态当成自己的发布许可（ABA）。
    private long _startGeneration;
    // WP8-P2a: 显式停止标志。Stop/Dispose 在摘取资源前置位,ProcessingLoop.finally 据此区分
    // "Stop/Dispose 触发的正常返回"(不重启)与"意外自然返回"(应触发重启)。
    // 原实现仅靠 _running 判断,但 Stop/Dispose 与 finally 都写 _running,无法可靠区分两种来源。
    private volatile bool _stopping;
    // H-2: 每次实际创建 "NT Kernel Logger" 会话(主会话或 Rundown 会话)时递增的代次。
    // 延迟清理线程(EtwRundown-Cleanup / EtwSession-Cleanup)执行 Stop() 前核对代次,
    // 若已有更新一代会话启动,绝不可按全局会话名 Stop(会误杀新会话)。
    private long _kernelSessionGeneration;
    // H-2: 保护"读取代次 + Stop 会话"与"递增代次 + 创建新会话"之间的短临界区。
    // 锁顺序:_gate -> _kernelControlGate;绝不在本锁内执行 Thread.Sleep/Join,避免死锁。
    private readonly object _kernelControlGate = new();
    // H-2: 当前主会话 _session 对应的内核会话代次,供 Stop/Dispose 摘取后传给清理逻辑。
    // 受 _gate 保护(Start 写入,Stop/Dispose/CleanupSession 读取)。
    private long _sessionGeneration;

    // 测试 seam(P1-3):设为 true 后 Snapshot() 抛异常,用于测试 TraceHostEngine 的快照异常边界。
    // 生产代码不使用;仅 DiskIoStats.Tests 通过 InternalsVisibleTo 访问。
    internal bool ThrowOnSnapshotForTest { get; set; }

    // 测试 seam(P1-3):快照挂起点。非 null 时 Snapshot() 入口 Invoke(),用于测试单飞保护的并发时序。
    // 测试在回调中先通知"已进入"再阻塞,实现可靠的并发控制。生产代码保持 null,?.Invoke() 无开销。
    internal Action? SnapshotGateForTest { get; set; }

    // 工作包 C P2-1:性能指标 internal 方法。
    // GetStatus() 返回 Clone,直接在 clone 上设置字段不影响内部 _status。
    // 这些方法直接操作内部 _status,供 TraceHostEngine 在快照生命周期中调用。
    // 同时修复工作包 B P1-2 的 RecordFailure clone 失效问题。

    /// <summary>在内部 _status 上记录快照失败(修复:GetStatus() 返回 clone 导致 RecordFailure 失效)。</summary>
    internal void RecordSnapshotFailure(Exception ex) => _status.RecordFailure("Snapshot", ex);

    /// <summary>在内部 _status 上递增快照跳过计数(D4:委托给 EtwAttributionStatus.IncrementSnapshotSkipped,Interlocked 保护)。</summary>
    internal void IncrementSnapshotSkipped() => _status.IncrementSnapshotSkipped();

    /// <summary>在内部 _status 上设置最近一次快照耗时。</summary>
    internal void SetSnapshotDurationMs(long ms) => _status.SnapshotDurationMs = ms;

    // Rundown 基线是否已完整建立(修复:审查报告问题3,CoverageState.Full 误判)
    // Rundown 成功完成时设为 true,允许 ComputeCoverage 在计数全零时返回 Full
    // 当前实现中 Rundown 无法证明"已覆盖所有长生命周期句柄",保守起见保持 false
    // 未来若增加 Rundown 完整性校验(如比对系统打开文件数),可在校验通过后设为 true
#pragma warning disable CS0649 // 字段默认 false 是设计意图(保守判定永远 Partial)
    private readonly bool _rundownBaselineEstablished = false;
#pragma warning restore CS0649

    // WP8-3: 已删除 _processInfoCache。原缓存因 (pid, startTime) 键设计无法在查询前命中,
    // 实际每次仍需调用 Process.GetProcessById,无加速效果。改为直接解析。

    // M-10: 盘符映射低频刷新间隔(热插拔新盘最终可映射),避免每个快照都调用 QueryDosDevice。
    private static readonly long DriveRefreshIntervalTicks = TimeSpan.TicksPerHour;
    private long _lastDriveRefreshUtcTicks;

    /// <summary>
    /// WP8-6: 当 ProcessingLoop 意外退出(非 Stop/Dispose 触发)时回调。
    /// TraceHostEngine 订阅此事件实现有界退避重启(1s/5s/30s,最大 3 次)。
    /// 生产环境仅 TraceHostEngine 订阅;测试可选。
    /// </summary>
    internal Action<EtwAttributionState, string?>? OnUnexpectedStop { get; set; }

    /// <summary>
    /// WP-A Gate A 诊断回调:每个 Name/Create/Rundown 事件触发时回调。
    /// 测试设置此回调以记录 Opcode/FileKey/文件名/解析结果/时间顺序。
    /// 生产环境保持 null(无开销)。internal 限定仅测试可访问。
    /// </summary>
    internal Action<FileNameEventType, ulong, string, DriveResolution, int, DateTime>? NameEventDiagnosed { get; set; }

    /// <summary>
    /// 用默认 QueryDosDevice 解析器构造。生产环境用此构造。
    /// </summary>
    public EtwDiskIoAttributor(ActualDiskAttributionSettings settings)
        : this(settings, new QueryDosDeviceDriveResolver())
    {
    }

    /// <summary>
    /// 注入解析器构造。单元测试用 fake resolver 替换,避免调用真实 QueryDosDevice。
    /// </summary>
    public EtwDiskIoAttributor(ActualDiskAttributionSettings settings, ILogicalDriveResolver driveResolver)
    {
        _settings = settings ?? new ActualDiskAttributionSettings();
        _driveResolver = driveResolver ?? throw new ArgumentNullException(nameof(driveResolver));
        // pendingRetentionSeconds=15s:Gate A S8 实验显示 Create 事件通常在 Read 后毫秒级到达,
        // 但生产环境可能因 ETW 缓冲调度延迟更久。15s 在内存预算和归因覆盖率间取平衡。
        // 注意:对已打开文件(无 Create 事件)无效,pending 超时后仍归 unknown。
        _aggregator = new DriveAttributionAggregator(_settings.RetentionSeconds, pendingRetentionSeconds: 15);
        _topN = Math.Max(1, _settings.TopProcessesPerDrive);
    }

    /// <summary>当前是否正在采集(供调用方判断是否需要 Stop)。</summary>
    public bool IsRunning
    {
        get { lock (_gate) return _running; }
    }

    /// <summary>
    /// 启动 ETW 会话。失败时设置状态(Disabled/PermissionDenied/Failed)并返回 false,不抛异常。
    /// 重复 Start:若已在运行,直接返回 true。
    ///
    /// 配置契约(P0-2):
    /// - settings.Enabled=false 时直接返回 false,状态 Disabled,不创建 ETW 会话
    /// </summary>
    public bool Start()
    {
        long startGeneration;
        // WP8-1: 锁内仅做前置检查和状态转换,Rundown 锁外执行
        // WP8-P1d: _starting 期间 Stop/Dispose 会 Monitor.Wait 等待 Start 发布资源或放弃 _starting。
        //          Start 在所有退出路径(成功/失败/异常)清除 _starting 后必须 PulseAll 唤醒等待者。
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(EtwDiskIoAttributor));
            if (_running) return true;
            if (_starting) return false; // WP8-1: 并发 Start 防御

            // 配置契约:Enabled=false 时不启动
            if (!_settings.Enabled)
            {
                _status.State = EtwAttributionState.Disabled;
                _status.ErrorMessage = "高级精准定位未启用(settings.ActualDiskAttribution.Enabled=false)。";
                return false;
            }

            // 权限预检:内核 ETW 会话需管理员
            if (!IsAdministrator())
            {
                _status.State = EtwAttributionState.PermissionDenied;
                _status.ErrorMessage = "需要管理员权限启动内核 ETW 会话。请以管理员身份运行,或等待 Phase 2 的 TraceHost 提权辅助进程。";
                return false;
            }

            _starting = true;
            startGeneration = ++_startGeneration;
        }

        try
        {
            // WP8-1: 锁外执行 Rundown(含 Sleep 2s + Join 3s,不阻塞 Stop/Dispose)
            _driveResolver.Refresh();
            Interlocked.Exchange(ref _lastDriveRefreshUtcTicks, DateTime.UtcNow.Ticks);
            CollectRundownMappings();

            // WP8-1: 重新进入锁,检查是否在 Rundown 期间被 Stop/Dispose
            lock (_gate)
            {
                if (_disposed || !IsStartGenerationCurrentLocked(startGeneration))
                {
                    // 超时取消只使代次失效，_starting 在旧调用真正退出前保持 true，
                    // 从而阻止第二个 Rundown 与旧调用并行。由旧调用在这里最终清门。
                    if (_starting)
                    {
                        _starting = false;
                        Monitor.PulseAll(_gate);
                    }
                    return false;
                }

                try
                {
                    // H-2: 递增内核会话代次并创建新会话必须在 _kernelControlGate 内原子完成,
                    // 确保旧会话的延迟清理线程看到代次不匹配后不会按全局名误杀新会话。
                    // 先初始化以满足 catch 中的明确赋值要求(实际在 lock 内立即赋值)。
                    long sessionGeneration = 0;
                    lock (_kernelControlGate)
                    {
                        sessionGeneration = Interlocked.Increment(ref _kernelSessionGeneration);
                        _sessionGeneration = sessionGeneration;
                        _session = new TraceEventSession(_sessionName)
                        {
                            StopOnDispose = true,
                            // WP8-4: BufferSizeMB 加上限 128MB,防止高核机器(128核->256MB)过度分配
                            BufferSizeMB = ComputeBufferSizeMB(Environment.ProcessorCount)
                        };
                    }
                    // 启用 DiskIO | DiskFileIO | FileIOInit：
                    // - DiskFileIO(0x200): FileIo_Name(建立 FileKey->盘符映射)
                    //   微软文档明确:"you must also enable EVENT_TRACE_FLAG_DISK_IO"
                    // - DiskIO(0x100): DiskIo_TypeGroup1/3(物理盘 I/O),是 DiskFileIO 的前置要求
                    //   不启用 DiskIO 时 FileIo_Name 事件不触发(实测:映射表=0、盘符未知=0、已处理>0)
                    // - FileIOInit(0x04000000): FileIo_ReadWrite(归因,有 FileKey)+ FileIo_Create +
                    //   FileIo_SimpleOp(FileIOClose 清理映射)+ FileIo_Info + FileIo_DirEnum
                    // 不启用 Process(0x1):曾尝试用它让 TraceEvent 库自动跟踪新进程名,但与 DiskFileIO
                    //   同时启用导致 ERROR_NO_SYSTEM_RESOURCES (0x800705AA)。改用 Snapshot 时
                    //   Process.GetProcessById 补充进程名,无需 ETW Process 事件。
                    // 不启用 FileIO(0x02000000):只启用 FileIo_OpEnd,不提供文件名,对归因无收益且翻倍事件流量。
                    var keywords = KernelTraceEventParser.Keywords.DiskIO
                        | KernelTraceEventParser.Keywords.DiskFileIO
                        | KernelTraceEventParser.Keywords.FileIOInit;
                    // EnableKernelProvider 返回值语义:true=会话已存在并重启;false=新建会话成功(非失败)。
                    // 真正的失败(权限不足/资源不足等)会通过 Marshal.ThrowExceptionForHR 抛异常,不会返回 false。
                    // 曾错误地把 false 当作失败处理,导致 ETW 会话被 Dispose 后返回失败。
                    try
                    {
                        _session.EnableKernelProvider(keywords);
                    }
                    catch (Exception ex)
                    {
                        _status.State = EtwAttributionState.Failed;
                        _status.ErrorMessage = $"EnableKernelProvider(DiskIO|DiskFileIO|FileIOInit) 失败: {ex.Message}";
                        // H-2: 经代次守卫停止/释放,避免按全局会话名误杀其他会话
                        if (_session is not null)
                        {
                            StopAndDisposeSessionGuarded(_session, sessionGeneration, "Shutdown");
                        }
                        _session = null;
                        _starting = false;
                        Monitor.PulseAll(_gate); // WP8-P1d
                        return false;
                    }

                    _source = (ETWTraceEventSource)_session.Source;
                    // WP-A Gate A:三路分别订阅并标记事件类型,用于验证 FileRundown 补齐行为
                    _source.Kernel.FileIOName += OnFileName;
                    _source.Kernel.FileIOFileCreate += OnFileCreate;
                    _source.Kernel.FileIOFileRundown += OnFileRundown;
                    _source.Kernel.FileIORead += OnFileRead;
                    _source.Kernel.FileIOWrite += OnFileWrite;
                    _source.Kernel.FileIOClose += OnFileClose;
                    // P1:订阅 FileIOCreate(opcode 64),提供 FileObject->FileName 直接映射
                    _source.Kernel.FileIOCreate += OnFileCreateOp64;

                    // P1-3: 先设状态再启动线程,避免 ProcessingLoop 异常在 Start 设状态前覆盖
                    _running = true;
                    _stopping = false; // WP8-P2a: 新会话启动,清除显式停止标志
                    _status.State = EtwAttributionState.Running;
                    _status.ErrorMessage = null;
                    _status.StartedAt = DateTime.Now;
                    _status.LastUpdate = DateTime.Now;

                    _processingThread = new Thread(ProcessingLoop)
                    {
                        IsBackground = true,
                        Name = "EtwAttribution-Process"
                    };
                    _processingThread.Start();
                    _starting = false;
                    Monitor.PulseAll(_gate); // WP8-P1d: 唤醒等待的 Stop/Dispose,资源已发布
                    return true;
                }
                catch (Exception ex)
                {
                    _status.State = EtwAttributionState.Failed;
                    _status.ErrorMessage = ex.Message;
                    _running = false;
                    _starting = false;
                    Monitor.PulseAll(_gate); // WP8-P1d
                    CleanupSession();
                    return false;
                }
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                // Rundown/Refresh 在锁外失败。若本代次已被取消，不得覆盖新 Start 的状态。
                if (IsStartGenerationCurrentLocked(startGeneration))
                {
                    _status.State = EtwAttributionState.Failed;
                    _status.ErrorMessage = ex.Message;
                    _running = false;
                    _starting = false;
                    Monitor.PulseAll(_gate);
                }
                else if (_starting)
                {
                    // 已取消的旧 Start 退出：只释放生命周期门，不覆盖取消后的状态。
                    _starting = false;
                    Monitor.PulseAll(_gate);
                }
            }
            return false;
        }
    }

    /// <summary>必须持有 _gate；同时核对状态与启动代次，避免 _starting 的 ABA。</summary>
    private bool IsStartGenerationCurrentLocked(long startGeneration)
        => _starting && startGeneration == _startGeneration;

    /// <summary>
    /// 停止 ETW 会话并清理。两阶段(P1b):锁内摘取资源 -> 锁外停止/Join -> 锁内发布状态。
    /// 可重复调用;CleanupSession 内部 null 检查保证幂等。
    /// </summary>
    public void Stop()
    {
        // 阶段1:锁内摘取资源,标记停止
        TraceEventSession? session;
        ETWTraceEventSource? source;
        Thread? thread;
        long sessionGeneration;
        lock (_gate)
        {
            // WP8-P1d(返工二): 若 Start 正在进行(_starting=true,Rundown 锁外执行中),循环等待它完成。
            // 超时后必须取消 Start(清 _starting + PulseAll),否则 Start 会在 Rundown 完成后发布 session,
            // 而 Stop 已摘取到空资源提前返回,导致该 session 永远无法被清理(泄漏 + 全局 ETW 残留)。
            if (_starting && !_disposed)
            {
                if (!WaitForStartingToClearLocked(TimeSpan.FromSeconds(15)))
                {
                    // 超时:Start 仍卡在 Rundown。取消它:清 _starting 使 Start 的 post-Rundown 锁内检查
                    // (_disposed || !_starting) 命中并放弃发布 session。
                    // 失效当前代次，但保持 _starting=true，直到旧 Start 真正退出。
                    // 这样新的 Start 会返回 false，不会与仍在进行的 Rundown 重叠。
                    _startGeneration++;
                    Monitor.PulseAll(_gate);
                }
            }

            if (!_running && _session is null && _source is null) return;
            _running = false;
            _stopping = true; // WP8-P2a: 标记显式停止,ProcessingLoop.finally 据此不触发重启
            session = _session;
            source = _source;
            thread = _processingThread;
            sessionGeneration = _sessionGeneration;
            _session = null;
            _source = null;
            _processingThread = null;
        }

        // 阶段2:锁外停止资源(耗时:Stop/Dispose/Join)
        if (CleanupResources(session, source, thread, sessionGeneration))
        {
            _aggregator.Reset();
        }

        // 阶段3:锁内发布最终状态
        // ProcessingLoop.finally 通常已设 Stopped;Join 超时则在此兜底
        lock (_gate)
        {
            _starting = false; // WP8-1: 确保 Starting 状态清除
            Monitor.PulseAll(_gate); // WP8-P1d: 唤醒可能等待的 Start/Dispose
            if (_status.State == EtwAttributionState.Running)
            {
                _status.State = EtwAttributionState.Stopped;
            }
            _status.LastUpdate = DateTime.Now;
            // P0-6:Aggregator 已 Reset,归因质量状态机也应归零
            _status.TotalBytes = 0;
            _status.UnmappedBytes = 0;
            _status.LastWindowUnmappedRatio = 0;
            _status.AttributionQuality = AttributionQualityState.Normal;
            _status.ConsecutiveHighWindows = 0;
        }
    }

    /// <summary>
    /// WP8-P1d(返工二): 循环等待 _starting 被清除,带总时限。
    /// 单次 Monitor.Wait 在 Start 的 Rundown 超过等待时长时会过早返回(_starting 仍为 true),
    /// 导致 Stop/Dispose 摘取到空资源提前返回,而 Start 随后会发布无法被清理的 session(泄漏)。
    /// 循环 Wait 直到 _starting==false 或总时限耗尽。必须持 _gate 锁调用。
    ///
    /// 返工二(规范轴 P1): 超时后必须取消 Start,否则 Start 仍在 Rundown 后会发布 session。
    /// 调用方在返回 false 时应递增 _startGeneration 使当前 Start 失效，但保持 _starting=true
    /// 直到旧 Start 真正退出，防止新的 Rundown 与旧调用重叠。
    /// </summary>
    /// <param name="totalTimeout">总等待时限。</param>
    /// <returns>true 表示 _starting 已由 Start 自身清除;false 表示总时限耗尽(调用方需失效当前代次)。</returns>
    private bool WaitForStartingToClearLocked(TimeSpan totalTimeout)
    {
        var deadline = DateTime.UtcNow + totalTimeout;
        while (_starting && !_disposed)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) return false; // 总时限耗尽
            // 单次等待不超过剩余时间;PulseAll 唤醒后循环重新检查 _starting
            if (!Monitor.Wait(_gate, remaining))
            {
                // Wait 超时(无 PulseAll):再次检查 _starting
                if (_starting) return false;
            }
        }
        return !_starting;
    }

    /// <summary>
    /// 产出当前窗口的 Top-N 归因样本,并重置窗口累计。
    /// 在此解析 PID→可执行路径和进程名(低频,避免影响事件回调)。
    /// </summary>
    public IReadOnlyList<ProcessDiskIoSample> Snapshot()
    {
        // 测试 seam(P1-3):模拟快照异常
        if (ThrowOnSnapshotForTest)
            throw new InvalidOperationException("测试注入的快照异常");

        // 测试 seam(P1-3):挂起点,让测试控制快照完成时机以验证单飞保护
        SnapshotGateForTest?.Invoke();

        // M-10: 低频(每小时)刷新盘符映射,使热插拔新盘最终可映射
        MaybeRefreshDriveMap();

        var now = DateTime.Now;
        var raw = _aggregator.Snapshot(now, _topN);
        if (raw.Count == 0)
        {
            // P0-6:空窗口也需推进质量状态机(占比为 0 → 恢复 Normal,重置连续计数)
            lock (_gate)
            {
                _status.LastUpdate = now;
                _status.TotalBytes = _aggregator.TotalBytes;
                _status.UnmappedBytes = _aggregator.UnmappedBytes;
                _status.UpdateAttributionQuality(_aggregator.LastWindowUnmappedRatio);
            }
            return Array.Empty<ProcessDiskIoSample>();
        }

        var enriched = new List<ProcessDiskIoSample>(raw.Count);
        // M-8: 单窗口内按 PID 去重,多盘同 PID 只解析一次
        var pidCache = new Dictionary<int, (string? exePath, string? processName)>();
        foreach (var s in raw)
        {
            if (!pidCache.TryGetValue(s.Pid, out var processInfo))
            {
                processInfo = ResolveProcessInfo(s.Pid);
                pidCache[s.Pid] = processInfo;
            }
            var (exePath, processName) = processInfo;
            // 补充进程名:ETW data.ProcessName 对已运行进程可能为空或 "PID:xxx",
            // 用 Process.GetProcessById 查询的名称替换。
            // 统一去 .exe 后缀:ETW 内核进程名通常带 .exe(如 "chrome.exe"),
            // 而 System.Diagnostics.Process.ProcessName 不带(如 "chrome"),
            // WPF 主列表用后者聚合,不去后缀会导致按名匹配失败。
            var rawName = string.IsNullOrEmpty(s.ProcessName) || s.ProcessName.StartsWith("PID:", StringComparison.Ordinal)
                ? (processName ?? s.ProcessName)
                : s.ProcessName;
            var finalProcessName = NormalizeProcessName(rawName);
            enriched.Add(s with
            {
                ExecutablePath = exePath ?? s.ExecutablePath,
                ProcessName = finalProcessName
            });
        }

        lock (_gate)
        {
            _status.LastUpdate = now;
            _status.EventsProcessed = _aggregator.EventsProcessed;
            _status.UnmappedEvents = _aggregator.UnmappedEvents;
            _status.TotalBytes = _aggregator.TotalBytes;
            _status.UnmappedBytes = _aggregator.UnmappedBytes;
            _status.FileNameEvents = _aggregator.FileNameEvents;
            _status.FileCreateEvents = _aggregator.FileCreateEvents;
            _status.FileRundownEvents = _aggregator.FileRundownEvents;
            _status.ResolvedNameEvents = _aggregator.ResolvedNameEvents;
            _status.MappingHits = _aggregator.MappingHits;
            _status.BackfilledEvents = _aggregator.BackfilledEvents;
            _status.PendingEventCount = _aggregator.PendingEventCount;
            _status.UnresolvedNames = _aggregator.UnresolvedNames;
            _status.EventsLost = TryReadEventsLost(_session, _status.EventsLost);
            _status.EvictedMappings = _aggregator.EvictedMappings;
            _status.FileKeyMapSize = _aggregator.FileKeyMapSize;
            _status.FileObjectMapSize = _aggregator.FileObjectMapSize;
            _status.PeakWindowEntries = _aggregator.PeakWindowEntries;
            _status.Coverage = ComputeCoverage();
            // P0-6:推进归因质量状态机(仅在快照周期,不在 GetStatus 轮询时)
            _status.UpdateAttributionQuality(_aggregator.LastWindowUnmappedRatio);
        }
        return enriched;
    }

    /// <summary>获取状态快照(线程安全克隆,供 UI 显示)。</summary>
    public EtwAttributionStatus GetStatus()
    {
        lock (_gate)
        {
            _status.EventsProcessed = _aggregator.EventsProcessed;
            _status.UnmappedEvents = _aggregator.UnmappedEvents;
            _status.TotalBytes = _aggregator.TotalBytes;
            _status.UnmappedBytes = _aggregator.UnmappedBytes;
            _status.FileNameEvents = _aggregator.FileNameEvents;
            _status.FileCreateEvents = _aggregator.FileCreateEvents;
            _status.FileRundownEvents = _aggregator.FileRundownEvents;
            _status.ResolvedNameEvents = _aggregator.ResolvedNameEvents;
            _status.MappingHits = _aggregator.MappingHits;
            _status.BackfilledEvents = _aggregator.BackfilledEvents;
            _status.PendingEventCount = _aggregator.PendingEventCount;
            _status.UnresolvedNames = _aggregator.UnresolvedNames;
            _status.EventsLost = TryReadEventsLost(_session, _status.EventsLost);
            _status.EvictedMappings = _aggregator.EvictedMappings;
            _status.FileKeyMapSize = _aggregator.FileKeyMapSize;
            _status.FileObjectMapSize = _aggregator.FileObjectMapSize;
            _status.PeakWindowEntries = _aggregator.PeakWindowEntries;
            _status.Coverage = ComputeCoverage();
            // P0-6:GetStatus 只同步只读字段,不推进质量状态机(避免 UI 轮询重复推进)
            _status.LastWindowUnmappedRatio = _aggregator.LastWindowUnmappedRatio;
            return _status.Clone();
        }
    }

    /// <summary>
    /// 计算采集覆盖状态(文档 §9.2)。
    /// 工作包 A P0-2:委托给 <see cref="CoverageCalculator.Compute"/> 纯函数,支持确定性单元测试。
    /// 必须在 _gate 锁内调用(读取 _status 字段)。
    /// </summary>
    private CoverageState ComputeCoverage()
    {
        return CoverageCalculator.Compute(
            state: _status.State,
            eventsProcessed: _status.EventsProcessed,
            eventsLost: _status.EventsLost,
            unmappedEvents: _status.UnmappedEvents,
            unresolvedNames: _status.UnresolvedNames,
            evictedMappings: _status.EvictedMappings,
            baselineEstablished: _rundownBaselineEstablished);
    }

    /// <summary>
    /// 预收集 Rundown 映射（借鉴 wtrace / Process Hacker 的双会话策略）。
    ///
    /// 启动一个 2 秒的短 ETW 会话,启用 DiskFileIO|DiskIO 关键字。
    /// 会话停止时 Windows 内核会枚举所有已打开的文件对象,触发 FileIOFileRundown 事件。
    /// 这些事件提供 FileKey + FileName,经解析后预填充聚合器的 FileKey→盘符映射表。
    ///
    /// 这样主会话启动时,已打开文件的 IO 就能命中映射,归因到正确盘符。
    /// 预计将归因覆盖率从 ~1% 提升到 70-85%（取决于系统活跃文件数）。
    ///
    /// 注意:Rundown 会话使用独立的会话名,避免与主会话冲突。
    /// 使用 KernelSessionName("NT Kernel Logger")因为 SystemLogger 模式在 Win11 24H2 上有 0x800705AA 问题。
    /// 但系统全局只能有一个 "NT Kernel Logger" 会话,所以 Rundown 会话必须先停止,主会话才能启动。
    /// </summary>
    private void CollectRundownMappings()
    {
        var rundownSessionName = KernelTraceEventParser.KernelSessionName;
        TraceEventSession? rundownSession = null;
        ETWTraceEventSource? rundownSource = null;
        // WP8-P1b: 只有 rundown 线程已退出(Join 成功)时才 Dispose session。
        // 线程仍在 Process() 时 Dispose 它正在使用的 session 会造成 use-after-dispose。
        // 超时未退出的 session 交给 StopOnDispose + GC 兜底,不在此强制 Dispose。
        // 返工修复:原外层 catch 无条件设 canDisposeSession=true,若异常发生在 rundownThread.Start()
        // 之后(如 Thread.Sleep 被中断),线程仍在运行,此时 Dispose 会 use-after-dispose。
        // 改为追踪 rundownThread 引用,异常路径检查线程是否已退出后再决定。
        Thread? rundownThread = null;
        var canDisposeSession = false;
        // H-2: Rundown 会话代次与是否已成功 Stop 标记
        long rundownGeneration = 0;
        var rundownStopped = false;
        try
        {
            // H-2: 与主会话一致,递增代次并创建会话在 _kernelControlGate 内原子完成
            lock (_kernelControlGate)
            {
                rundownGeneration = Interlocked.Increment(ref _kernelSessionGeneration);
                rundownSession = new TraceEventSession(rundownSessionName)
                {
                    StopOnDispose = true,
                    // WP8-4: 与主会话一致,BufferSizeMB 加上限 128MB
                    BufferSizeMB = ComputeBufferSizeMB(Environment.ProcessorCount)
                };
            }

            var rundownKeywords = KernelTraceEventParser.Keywords.DiskIO
                | KernelTraceEventParser.Keywords.DiskFileIO;
            try
            {
                rundownSession.EnableKernelProvider(rundownKeywords);
            }
            catch
            {
                // Rundown 会话启动失败不阻断主会话,只是缺少预填充映射
                canDisposeSession = true; // 未启动处理线程,可安全 Dispose
                return;
            }

            rundownSource = (ETWTraceEventSource)rundownSession.Source;
            var rundownCount = 0;

            // 订阅 FileRundown 事件,预填充聚合器映射表
            rundownSource.Kernel.FileIOFileRundown += (FileIONameTraceData data) =>
            {
                var (resolution, dosPath) = _driveResolver.ResolveWithDosPath(data.FileName);
                _aggregator.OnFileNamed(data.FileKey, resolution, data.TimeStamp, FileNameEventType.Rundown, dosPath);
                rundownCount++;
            };

            // 同时订阅 FileIOName 和 FileIOFileCreate（会话运行期间也可能有新文件打开）
            rundownSource.Kernel.FileIOName += (FileIONameTraceData data) =>
            {
                var (resolution, dosPath) = _driveResolver.ResolveWithDosPath(data.FileName);
                _aggregator.OnFileNamed(data.FileKey, resolution, data.TimeStamp, FileNameEventType.Name, dosPath);
            };
            rundownSource.Kernel.FileIOFileCreate += (FileIONameTraceData data) =>
            {
                var (resolution, dosPath) = _driveResolver.ResolveWithDosPath(data.FileName);
                _aggregator.OnFileNamed(data.FileKey, resolution, data.TimeStamp, FileNameEventType.Create, dosPath);
            };

            // 在后台线程处理事件,2 秒后停止会话
            // Stop() 会触发内核枚举已打开文件,产生 FileRundown 事件
            rundownThread = new Thread(() =>
            {
                try { rundownSource.Process(); }
                catch (Exception ex) { _status.RecordFailure("Rundown", ex); /* Rundown 会话异常不阻断主会话 */ }
            })
            { IsBackground = true, Name = "EtwRundown-Process" };
            rundownThread.Start();

            // 等待 2 秒让 Rundown 事件收集,然后停止会话
            // Stop() 触发 FileRundown 事件(内核枚举已打开文件),Process() 会处理这些事件后返回
            Thread.Sleep(2000);
            try
            {
                rundownSession.Stop();
                // H-2: Stop 已成功完成,先关闭 StopOnDispose 再置 stopped 标记:
                // 若关闭失败(异常)则不标记已停止,由 finally 的代次守卫路径兜底,
                // 避免后续 Dispose 再次按全局会话名 Stop 误杀新会话。
                rundownSession.StopOnDispose = false;
                rundownStopped = true;
            }
            catch (Exception ex) { _status.RecordFailure("Rundown", ex); }
            // 修复(第二轮验证 P2):检查 Join 返回值,超时计入失败
            try
            {
                if (!rundownThread.Join(TimeSpan.FromSeconds(3)))
                {
                    // WP8-2: Join 超时后先 StopProcessing 中断事件循环,再二次有界 Join
                    try { rundownSource.StopProcessing(); } catch { }
                    if (rundownThread.Join(TimeSpan.FromSeconds(2)))
                    {
                        // WP8-P1b: 二次 Join 成功,线程已退出,可安全 Dispose session
                        canDisposeSession = true;
                    }
                    else
                    {
                        // WP8-P1b: 二次 Join 仍超时,线程仍在 Process() 中。
                        // 不得 Dispose 它正在使用的 session,记录失败并放弃 Dispose(StopOnDispose + GC 兜底)。
                        _status.RecordFailure("Rundown", null);
                        canDisposeSession = false;
                    }
                }
                else
                {
                    // 首次 Join 成功,线程已退出,可安全 Dispose session
                    canDisposeSession = true;
                }
            }
            catch (Exception ex) { _status.RecordFailure("Rundown", ex); }
        }
        catch (Exception ex)
        {
            // Rundown 预收集失败不阻断主会话启动,只是缺少预填充映射
            _status.RecordFailure("Rundown", ex);
            // 异常可能发生在处理线程启动后、正常 Stop 之前（例如调用线程被 Interrupt）。
            // 必须先请求事件循环和会话停止，再由 finally 的清理线程等待并释放。
            try { rundownSource?.StopProcessing(); } catch { }
            try
            {
                if (rundownSession is not null)
                {
                    rundownSession.Stop();
                    // H-2: 先关闭 StopOnDispose 再置 stopped 标记(理由同上)
                    rundownSession.StopOnDispose = false;
                    rundownStopped = true;
                }
            }
            catch { }
            canDisposeSession = rundownThread is null || !rundownThread.IsAlive;
        }
        finally
        {
            // WP8-P1b(返工二): 线程已退出时立即 Dispose session;
            // 线程仍存活时启动专用清理线程确定性接管(WP8 要求,不依赖 GC,不残留全局 ETW session)。
            // finally 再做一次防御性检查:rundownThread 可能仍存活(Join 超时或异常路径)。
            if (canDisposeSession && (rundownThread is null || !rundownThread.IsAlive))
            {
                if (rundownSession is not null)
                {
                    if (rundownStopped)
                    {
                        // H-2: 已成功 Stop 且 StopOnDispose=false,Dispose 不会再按全局会话名触发 Stop
                        try { rundownSession.Dispose(); } catch (Exception ex) { _status.RecordFailure("Rundown", ex); }
                    }
                    else
                    {
                        // 尚未成功停止(如 EnableKernelProvider 失败):经代次守卫停止/释放
                        StopAndDisposeSessionGuarded(rundownSession, rundownGeneration, "Rundown");
                    }
                }
            }
            else if (rundownSession is not null && rundownThread is not null && rundownThread.IsAlive)
            {
                // 专用清理线程:持续 Join(无超时)等待 rundown 线程真正退出,退出后再 Dispose session。
                // rundownSource.StopProcessing 已在二次 Join 失败路径调用(或外层异常未调用,
                // 但 rundown 线程的 Process() 在 session.Stop() 后会自然返回),线程最终会退出。
                var cleanupThread = new Thread(() =>
                {
                    try
                    {
                        rundownThread.Join();
                        if (rundownStopped)
                        {
                            // H-2: 已成功 Stop 且 StopOnDispose=false,直接 Dispose 不会按全局名 Stop
                            try { rundownSession.Dispose(); } catch (Exception ex) { _status.RecordFailure("Rundown", ex); }
                        }
                        else
                        {
                            // H-2: 代次守卫:若主会话已以新代次启动,仅 Disable Stop + Dispose,不 Stop 新会话
                            StopAndDisposeSessionGuarded(rundownSession, rundownGeneration, "Rundown");
                        }
                    }
                    catch (Exception ex)
                    {
                        _status.RecordFailure("Rundown", ex);
                    }
                })
                { IsBackground = true, Name = "EtwRundown-Cleanup" };
                cleanupThread.Start();
            }
        }
    }

    private void ProcessingLoop()
    {
        try
        {
            _source?.Process();
        }
        catch (Exception ex)
        {
            // P1b:异常路径设 Failed,finally 不覆盖
            lock (_gate)
            {
                _status.State = EtwAttributionState.Failed;
                _status.ErrorMessage = "事件处理循环异常: " + ex.Message;
            }
        }
        finally
        {
            // P1b:正常返回也必须清除 _running 并发布 Stopped
            _running = false;
            EtwAttributionState finalState;
            string? errorMsg;
            bool wasStopping;
            lock (_gate)
            {
                finalState = _status.State;
                errorMsg = _status.ErrorMessage;
                wasStopping = _stopping; // WP8-P2a: 捕获是否由 Stop/Dispose 触发
                if (finalState != EtwAttributionState.Failed)
                {
                    _status.State = EtwAttributionState.Stopped;
                }
                _status.LastUpdate = DateTime.Now;
            }

            // WP8-6 + WP8-P2a: 通知 TraceHostEngine 意外退出,触发有界退避重启。
            // 触发条件:异常(Failed)或非 Stop/Dispose 触发的意外自然返回(_stopping==false)。
            // 原实现仅 finalState==Failed 才触发,导致 _source.Process() 意外正常返回时不重启(注释与代码不符)。
            // 现用 _stopping 区分:Stop/Dispose 摘取资源前置 _stopping=true,不重启;
            // 其他原因(会话被外部停止/源自然结束)的返回 _stopping 仍为 false,应触发重启。
            if (!wasStopping)
            {
                OnUnexpectedStop?.Invoke(finalState == EtwAttributionState.Failed
                    ? EtwAttributionState.Failed
                    : EtwAttributionState.Stopped, errorMsg);
            }
        }
    }

    private void OnFileName(FileIONameTraceData data)
    {
        // FileIOName 提供 NT 路径(如 \Device\HarddiskVolume3\work\a.bin),
        // 经 ILogicalDriveResolver 解析为逻辑盘符,TryConvertToDosPath 转为 C:\work\a.bin
        var (resolution, dosPath) = _driveResolver.ResolveWithDosPath(data.FileName);
        _aggregator.OnFileNamed(data.FileKey, resolution, data.TimeStamp, FileNameEventType.Name, dosPath);
        NameEventDiagnosed?.Invoke(FileNameEventType.Name, data.FileKey, data.FileName, resolution, (int)data.Opcode, data.TimeStamp);
    }

    private void OnFileCreate(FileIONameTraceData data)
    {
        // FileIOFileCreate 与 FileIOName 载荷类型相同,但语义为"文件新建"
        var (resolution, dosPath) = _driveResolver.ResolveWithDosPath(data.FileName);
        _aggregator.OnFileNamed(data.FileKey, resolution, data.TimeStamp, FileNameEventType.Create, dosPath);
        NameEventDiagnosed?.Invoke(FileNameEventType.Create, data.FileKey, data.FileName, resolution, (int)data.Opcode, data.TimeStamp);
    }

    private void OnFileRundown(FileIONameTraceData data)
    {
        // FileIOFileRundown:ETW 启动时对已存在文件对象补发,WP-A Gate A 核心验证点
        var (resolution, dosPath) = _driveResolver.ResolveWithDosPath(data.FileName);
        _aggregator.OnFileNamed(data.FileKey, resolution, data.TimeStamp, FileNameEventType.Rundown, dosPath);
        NameEventDiagnosed?.Invoke(FileNameEventType.Rundown, data.FileKey, data.FileName, resolution, (int)data.Opcode, data.TimeStamp);
    }

    private void OnFileRead(FileIOReadWriteTraceData data)
    {
        // P1:同时传 FileKey 和 FileObject,聚合器做双重查找
        _aggregator.OnFileIo(data.ProcessID, data.ProcessName, null, data.FileKey, (ulong)data.FileObject, data.IoSize, isWrite: false, data.TimeStamp);
    }

    private void OnFileWrite(FileIOReadWriteTraceData data)
    {
        _aggregator.OnFileIo(data.ProcessID, data.ProcessName, null, data.FileKey, (ulong)data.FileObject, data.IoSize, isWrite: true, data.TimeStamp);
    }

    private void OnFileClose(FileIOSimpleOpTraceData data)
    {
        _aggregator.OnFileClosed(data.FileKey);
    }

    /// <summary>
    /// P1:FileIOCreate(opcode 64)事件回调。
    /// FileIOCreateTraceData.FileName 直接从 payload 提取(不依赖字典查找),
    /// 且提供 FileObject→FileName 映射。经解析后建立 FileObject→盘符映射。
    /// </summary>
    private void OnFileCreateOp64(FileIOCreateTraceData data)
    {
        var (resolution, dosPath) = _driveResolver.ResolveWithDosPath(data.FileName);
        _aggregator.OnFileObjectNamed((ulong)data.FileObject, resolution, data.TimeStamp, dosPath);
    }

    /// <summary>
    /// M-10: 距上次盘符刷新超过 1 小时时调用一次 resolver.Refresh()(低频、开销可忽略)。
    /// CompareExchange 抢占刷新权,避免并发 Snapshot 重复刷新;刷新异常不影响快照。
    /// </summary>
    private void MaybeRefreshDriveMap()
    {
        var nowTicks = DateTime.UtcNow.Ticks;
        var lastTicks = Interlocked.Read(ref _lastDriveRefreshUtcTicks);
        if (lastTicks != 0 && nowTicks - lastTicks < DriveRefreshIntervalTicks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastDriveRefreshUtcTicks, nowTicks, lastTicks) != lastTicks)
        {
            return;
        }

        try
        {
            _driveResolver.Refresh();
        }
        catch
        {
            // 盘符刷新失败保留旧映射,不阻断快照
        }
    }

    /// <summary>
    /// WP8-3 / M-8: 解析 PID->(可执行路径, 进程名)。
    /// 先在独立 try 中读取 ProcessName,再在独立 try 中查询可执行路径:
    /// PPL/System/Defender 等受保护进程的路径查询可能拒绝访问,但仍应保留进程名。
    /// 进程退出时返回 (null, null)。
    /// </summary>
    internal (string? exePath, string? processName) ResolveProcessInfo(int pid)
    {
        string? processName = null;
        try
        {
            using var p = Process.GetProcessById(pid);
            processName = p.ProcessName;
        }
        catch
        {
            // 进程已退出 / 权限不足 -> 保留 null,继续尝试路径解析(通常同样失败)
        }

        string? exePath = null;
        try
        {
            exePath = TryQueryFullProcessImagePath(pid);
        }
        catch
        {
            // 路径查询失败(受保护进程 / 进程已退出):忽略,至少保留 ProcessName
        }

        return (exePath, processName);
    }

    /// <summary>
    /// 通过 OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION) + QueryFullProcessImageNameW 获取可执行路径。
    /// 相比 Process.MainModule,对部分受保护进程更宽容;失败返回 null。
    /// </summary>
    private static string? TryQueryFullProcessImagePath(int pid)
    {
        if (pid <= 0) return null;

        using var handle = new SafeProcessHandle(
            OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid),
            ownsHandle: true);
        if (handle.IsInvalid) return null;

        var builder = new StringBuilder(1024);
        var size = (uint)builder.Capacity;
        if (!QueryFullProcessImageNameW(handle, 0, builder, ref size))
        {
            return null;
        }

        return size > 0 ? builder.ToString(0, (int)size) : null;
    }

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        SafeProcessHandle hProcess,
        uint dwFlags,
        StringBuilder lpExeName,
        ref uint lpdwSize);

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// H-1: 安全读取 ETW 会话的 EventsLost。
    /// ETW 内核会话被外部抢占、停止或处于关闭竞态时,TraceEventSession.EventsLost 内部调用
    /// ControlTrace 可能抛出 COMException(0x80071069 ERROR_WMI_INSTANCE_NOT_FOUND) /
    /// ObjectDisposedException / InvalidOperationException。此处统一保护,避免 Snapshot/GetStatus 崩溃。
    /// 会话为 null 时返回 0;读取抛异常时保留上次已知值 fallbackValue。
    /// </summary>
    internal static long TryReadEventsLost(TraceEventSession? session, long fallbackValue)
    {
        if (session is null) return 0;
        return TryReadEventsLostCore(() => session.EventsLost, fallbackValue);
    }

    /// <summary>
    /// H-1 测试 seam:注入 EventsLost 读取委托,验证异常时不抛出且保留回退值。
    /// 返回/回退值使用 long,避免 EventsLost 由 int 截断。
    /// </summary>
    internal static long TryReadEventsLostCore(Func<long>? readEventsLost, long fallbackValue)
    {
        if (readEventsLost is null) return 0;
        try
        {
            return readEventsLost();
        }
        catch (COMException)
        {
            // 会话已停止/关闭(如 0x80071069 ERROR_WMI_INSTANCE_NOT_FOUND):保留上次已知值
            return fallbackValue;
        }
        catch (ObjectDisposedException)
        {
            return fallbackValue;
        }
        catch (InvalidOperationException)
        {
            return fallbackValue;
        }
    }

    /// <summary>
    /// H-2: 判断已捕获代次的会话是否仍为当前一代。
    /// 仅代次匹配时才允许按全局会话名 Stop;不匹配说明已有新会话启动,Stop 会误杀新会话。
    /// </summary>
    internal static bool ShouldStopSessionForGeneration(long capturedGeneration, long currentGeneration)
        => capturedGeneration == currentGeneration;

    /// <summary>
    /// H-2: 带代次守卫的 Stop + Dispose。
    /// 在 _kernelControlGate 内原子核对代次并执行 Stop,避免"检查通过 -> 新会话启动 -> Stop"竞态;
    /// 代次不匹配时绝不调用 Stop,先将 StopOnDispose 置 false 再 Dispose,仅释放当前句柄不按全局名停止新会话。
    /// 锁内仅执行 ControlTrace/Dispose 等短操作,不执行 Sleep/Join,避免死锁。
    /// </summary>
    private void StopAndDisposeSessionGuarded(TraceEventSession session, long capturedGeneration, string failureStage)
    {
        lock (_kernelControlGate)
        {
            if (ShouldStopSessionForGeneration(capturedGeneration, Volatile.Read(ref _kernelSessionGeneration)))
            {
                try { session.Stop(); } catch (Exception ex) { _status.RecordFailure(failureStage, ex); }
            }
            // 无论是否真正 Stop,均关闭 StopOnDispose:
            // 防止后续 Dispose 再次按全局会话名 ControlTrace(STOP) 误杀已启动的新会话。
            try { session.StopOnDispose = false; } catch (Exception ex) { _status.RecordFailure(failureStage, ex); }
            try { session.Dispose(); } catch (Exception ex) { _status.RecordFailure(failureStage, ex); }
        }
    }

    /// <summary>
    /// WP8-P2d: 计算 ETW 会话 BufferSizeMB 的纯函数(主会话与 Rundown 会话共用)。
    /// 公式:Math.Min(128, Math.Max(64, processorCount * 2))。
    /// - 下限 64MB:保证低核机器有足够缓冲,避免事件丢失。
    /// - 上限 128MB:防止高核机器(如 128 核 -> 256MB)过度分配。
    /// 提取为可测纯函数,避免测试只能复制公式而无法覆盖生产实现。
    /// </summary>
    /// <param name="processorCount">逻辑处理器数(Environment.ProcessorCount)。</param>
    /// <returns>BufferSizeMB,范围 [64, 128]。</returns>
    internal static int ComputeBufferSizeMB(int processorCount)
        => Math.Min(128, Math.Max(64, processorCount * 2));

    /// <summary>
    /// 规范化进程名:去掉 .exe 后缀,与 System.Diagnostics.Process.ProcessName 格式一致。
    /// ETW 内核进程名通常带 .exe(如 "chrome.exe"),主列表用 Process.ProcessName(如 "chrome"),
    /// 不统一格式会导致 WPF 端按 ProcessName 匹配主列表失败。
    /// </summary>
    private static string NormalizeProcessName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return name[..^4];
        return name;
    }

    /// <summary>停止并释放摘取的资源(锁外调用,可耗时)。</summary>
    /// <remarks>
    /// WP8-P1c: 清理顺序修正。原顺序先 session.Stop/Dispose 再 source.StopProcessing + thread.Join,
    /// 导致处理线程的 Process() 在 session 已 Dispose 后仍可能访问 source/session(use-after-dispose)。
    /// 正确顺序:先通知 source 停止处理(让处理线程退出)-> Join 等线程退出 -> 再 Stop/Dispose session
    /// -> 最后取消订阅事件。确保处理线程不再访问资源后才 Dispose 它们。
    /// WP8-P1b(返工二): Join 超时意味着处理线程可能仍在 Process() 中访问 session/source,
    /// 此时不得在当前线程 Stop/Dispose session(否则 use-after-dispose)。
    /// WP8 明确要求确定性接管(专用清理线程或等价机制),不能只依赖 GC(可能残留全局 ETW session)。
    /// 修复:超时分支启动专用清理线程,持续 Join(无超时)等待处理线程真正退出,退出后再 Stop/Dispose session。
    /// 清理线程是后台线程,不阻塞调用方(Stop/Dispose 已返回),且确保 session 最终被释放。
    /// </remarks>
    private bool CleanupResources(TraceEventSession? session, ETWTraceEventSource? source, Thread? thread, long sessionGeneration)
    {
        // 阶段1:先请求 source 停止处理,让 ProcessingLoop 线程的 Process() 退出
        if (source is not null)
        {
            try { source.StopProcessing(); } catch (Exception ex) { _status.RecordFailure("Shutdown", ex); }
        }

        // 阶段2:等待处理线程退出(此时它不再访问 session/source)
        // Thread.Join(TimeSpan) 超时返回 false 而非抛异常,检查返回值。
        var threadExited = true;
        if (thread is not null && thread.IsAlive)
        {
            try
            {
                if (!thread.Join(TimeSpan.FromSeconds(2)))
                {
                    // Join 超时:处理线程未在 2 秒内退出,仍可能访问 session/source。
                    // 不得在当前线程 Stop/Dispose session(会 use-after-dispose)。
                    threadExited = false;
                    _status.RecordFailure("Shutdown", null);
                }
            }
            catch (Exception ex) { _status.RecordFailure("Shutdown", ex); }
        }

        // 阶段3:在线程已退出时立即 Stop/Dispose session;
        // 超时则启动专用清理线程确定性接管(WP8 要求,不依赖 GC)。
        if (session is not null)
        {
            if (threadExited)
            {
                // H-2: 经代次守卫 Stop/Dispose,若已有更新一代会话启动则跳过 Stop,避免误杀新会话
                StopAndDisposeSessionGuarded(session, sessionGeneration, "Shutdown");
            }
            else
            {
                // WP8-P1b(返工二): 专用清理线程接管。持续 Join(无超时)等待处理线程真正退出,
                // 退出后再 Stop/Dispose session。确保 session 最终被释放,不依赖 GC,不残留全局 ETW session。
                // 清理线程是后台线程,不阻塞调用方。source 已在阶段1 StopProcessing,处理线程最终会退出。
                var cleanupThread = new Thread(() =>
                {
                    try
                    {
                        // 无超时 Join:等待处理线程真正退出。source.StopProcessing 已请求退出,
                        // Process() 会在处理完当前事件后返回。极端情况下可能较久,但不会无限阻塞
                        // (ETW 事件循环在 StopProcessing 后必然返回)。
                        thread?.Join();
                        UnsubscribeSource(source);
                        // H-2: 经代次守卫 Stop/Dispose;等待期间若新主会话已启动,仅释放旧会话句柄不按名 Stop
                        StopAndDisposeSessionGuarded(session, sessionGeneration, "Shutdown");
                    }
                    catch (Exception ex)
                    {
                        _status.RecordFailure("Shutdown", ex);
                    }
                })
                { IsBackground = true, Name = "EtwSession-Cleanup" };
                cleanupThread.Start();
            }
        }

        // 处理线程已退出时当前线程取消订阅；超时路径由专用清理线程在 Join 后执行。
        if (threadExited)
        {
            UnsubscribeSource(source);
        }

        // false 表示旧处理线程仍可能回调聚合器；调用方不得 Reset 共享聚合器。
        return threadExited;
    }

    private void UnsubscribeSource(ETWTraceEventSource? source)
    {
        if (source is null) return;
        try
        {
            source.Kernel.FileIOName -= OnFileName;
            source.Kernel.FileIOFileCreate -= OnFileCreate;
            source.Kernel.FileIOFileRundown -= OnFileRundown;
            source.Kernel.FileIORead -= OnFileRead;
            source.Kernel.FileIOWrite -= OnFileWrite;
            source.Kernel.FileIOClose -= OnFileClose;
            try { source.Kernel.FileIOCreate -= OnFileCreateOp64; } catch (Exception ex) { _status.RecordFailure("Shutdown", ex); }
        }
        catch (Exception ex) { _status.RecordFailure("Shutdown", ex); }
    }

    /// <summary>Start() 异常路径的清理(锁内调用,用当前字段)。</summary>
    private void CleanupSession()
    {
        CleanupResources(_session, _source, _processingThread, _sessionGeneration);
        _session = null;
        _source = null;
        _processingThread = null;
    }

    public void Dispose()
    {
        // P1b:两阶段。阶段1锁内摘取 + 标记 disposed
        TraceEventSession? session;
        ETWTraceEventSource? source;
        Thread? thread;
        long sessionGeneration;
        lock (_gate)
        {
            if (_disposed) return;
            // WP8-P1d(返工二): 若 Start 正在进行(_starting=true,Rundown 锁外执行中),循环等待它完成。
            // 超时后必须取消 Start(清 _starting + PulseAll),否则 Start 会在 Rundown 完成后发布 session,
            // 而 Dispose 已摘取到空资源并标记 _disposed,导致该 session 永远无法被清理(泄漏 + 全局 ETW 残留)。
            if (_starting)
            {
                if (!WaitForStartingToClearLocked(TimeSpan.FromSeconds(15)))
                {
                    // 超时:Start 仍卡在 Rundown。取消它:清 _starting 使 Start 的 post-Rundown 锁内检查
                    // (_disposed || !_starting) 命中并放弃发布 session。
                    _startGeneration++;
                    Monitor.PulseAll(_gate);
                }
            }
            _running = false;
            _stopping = true; // WP8-P2a: 标记显式停止,ProcessingLoop.finally 据此不触发重启
            // WP8-P1d(返工): 在摘取引用后立即设置 _disposed,关闭"阶段1释放锁 -> CleanupResources 期间
            // 并发 Start 创建新 session -> 阶段3 才设 _disposed -> 新 session 永远无法被清理"的竞态窗口。
            _disposed = true;
            session = _session;
            source = _source;
            thread = _processingThread;
            sessionGeneration = _sessionGeneration;
            _session = null;
            _source = null;
            _processingThread = null;
            Monitor.PulseAll(_gate); // 唤醒可能等待的 Start(_disposed 已设置,Start 会抛 ObjectDisposedException)
        }

        // 阶段2:锁外停止资源
        if (CleanupResources(session, source, thread, sessionGeneration))
        {
            _aggregator.Reset();
        }

        // 阶段3:锁内发布最终状态
        lock (_gate)
        {
            _starting = false; // WP8-1: 确保 Starting 状态清除
            Monitor.PulseAll(_gate); // WP8-P1d: 唤醒可能等待的 Start
            if (_status.State == EtwAttributionState.Running)
            {
                _status.State = EtwAttributionState.Stopped;
            }
            _status.LastUpdate = DateTime.Now;
            // P0-6:Aggregator 已 Reset,归因质量状态机也应归零
            _status.TotalBytes = 0;
            _status.UnmappedBytes = 0;
            _status.LastWindowUnmappedRatio = 0;
            _status.AttributionQuality = AttributionQualityState.Normal;
            _status.ConsecutiveHighWindows = 0;
        }
    }
}
