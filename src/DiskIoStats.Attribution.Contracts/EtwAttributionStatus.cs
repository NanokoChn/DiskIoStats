namespace DiskIoStats.Attribution.Contracts;

/// <summary>
/// ETW 高级定位采集状态快照,供 UI 显示运行状态、权限失败原因、事件丢失/未映射计数。
/// 文档要求:"必须显示权限失败、事件丢失和映射失败,不能把它们静默显示为零"。
/// </summary>
public sealed class EtwAttributionStatus
{
    /// <summary>采集状态。</summary>
    public EtwAttributionState State { get; set; } = EtwAttributionState.Disabled;

    /// <summary>失败原因(权限不足、会话已存在、启用提供者失败等)。State=Failed/PermissionDenied 时非空。</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>累计处理的 FileIO Read/Write 事件数(用于评估流量与诊断静默)。</summary>
    public long EventsProcessed { get; set; }

    /// <summary>FileKey 未命中路径映射表的事件数(归因失败,UI 应可见)。</summary>
    public long UnmappedEvents { get; set; }

    /// <summary>
    /// P0:累计处理的字节数(所有 FileIO Read/Write 事件)。
    /// 与 <see cref="UnmappedBytes"/> 配合计算未识别字节占比,比 <see cref="UnmappedEvents"/>(事件计数)
    /// 更准确地反映归因质量 — 少量大文件未映射比多个小事件未映射影响更大。
    /// </summary>
    public long TotalBytes { get; set; }

    /// <summary>
    /// P0:累计未归因字节数(归 unknown 或因 pending 容量溢出/Close 丢失)。
    /// 修复:原 Aggregator 仅计事件数(_unmappedEvents),AddPending 溢出和 OnFileClosed 路径
    /// 只计事件不计字节,导致 unknown 字节系统性低估,质量阈值判定不准。
    /// </summary>
    public long UnmappedBytes { get; set; }

    /// <summary>收到的 FileIOName 事件数。</summary>
    public long FileNameEvents { get; set; }

    /// <summary>收到的 FileIOFileCreate 事件数(文件新建场景,WP-A Gate A 诊断)。</summary>
    public long FileCreateEvents { get; set; }

    /// <summary>收到的 FileIOFileRundown 事件数(ETW 启动时对已存在文件对象的补发,WP-A Gate A 核心诊断)。</summary>
    public long FileRundownEvents { get; set; }

    /// <summary>成功解析到逻辑盘符的 FileIOName 事件数。</summary>
    public long ResolvedNameEvents { get; set; }

    /// <summary>读写事件命中 FileKey 映射的次数(不含回填)。</summary>
    public long MappingHits { get; set; }

    /// <summary>S8 回填次数:pending 事件因 Create/Name 到达而成功归因的次数。</summary>
    public long BackfilledEvents { get; set; }

    /// <summary>当前 pending 缓存中的事件数(等待 Create/Name 回填,诊断用)。</summary>
    public int PendingEventCount { get; set; }

    /// <summary>FileIOName 事件到达但路径无法解析到盘符的事件数(如 UNC/裸文件名)。</summary>
    public long UnresolvedNames { get; set; }

    /// <summary>ETW 缓冲区丢失事件数(来自会话统计,反映采集过载)。</summary>
    public long EventsLost { get; set; }

    /// <summary>累计因达到容量上限而被 LRU 驱逐的 FileKey→盘符映射条目数(文档 §8.1:必须记录驱逐计数)。
    /// 驱逐意味着对应 FileKey 的后续 IO 会归 &lt;unknown&gt;,导致 CoverageState 降级为 Partial。</summary>
    public long EvictedMappings { get; set; }

    /// <summary>当前 FileKey→盘符 映射表条目数(诊断用:为0说明 resolver 未建立映射或 FileIOName 事件未触发)。</summary>
    public int FileKeyMapSize { get; set; }

    // ===== 分类错误诊断(工作包 B P1-2:拆分 StopFailures 为语义阶段)=====
    // 原 StopFailures 混合了 Rundown/Shutdown/Snapshot 三类失败,UI 无法区分。
    // 现拆分为独立计数 + 最后错误信息,StopFailures 保留为三者之和(兼容旧 UI)。

    private int _rundownFailures;
    private int _shutdownFailures;
    private int _snapshotFailures;

    /// <summary>Rundown 预收集阶段的失败次数(会话启动/停止/Dispose/线程异常)。</summary>
    public int RundownFailures
    {
        get => _rundownFailures;
        set => _rundownFailures = value;
    }

    /// <summary>主会话停止/释放资源时的失败次数(session.Stop/Dispose、source.StopProcessing、thread.Join)。</summary>
    public int ShutdownFailures
    {
        get => _shutdownFailures;
        set => _shutdownFailures = value;
    }

    /// <summary>快照生成失败次数(由 TraceHostEngine 记录,attributor 本身不递增)。</summary>
    public int SnapshotFailures
    {
        get => _snapshotFailures;
        set => _snapshotFailures = value;
    }

    /// <summary>
    /// 停止/释放资源时的总失败次数(兼容字段)。
    /// 保留用于旧 UI 显示和 IPC JSON 兼容。新代码应使用分类字段。
    /// </summary>
    /// <remarks>
    /// E4/F1 修复兼容:
    /// - 序列化:输出 getter 计算值,旧客户端可读取。
    /// - 反序列化:setter 存入 _legacyStopFailures,不破坏分类字段。
    /// - getter:分类字段非零时以分类总和为准;分类全零时回退到 legacy 值(旧 JSON 兼容)。
    /// - Clone():分类字段独立复制;legacy 值也需复制(旧 JSON round-trip)。
    /// </remarks>
    public int StopFailures
    {
        get
        {
            var categorized = _rundownFailures + _shutdownFailures + _snapshotFailures;
            // F1:分类字段非零时以分类总和为准;全零时回退到 legacy(旧 JSON 兼容)
            return categorized != 0 ? categorized : _legacyStopFailures;
        }
        set
        {
            // E4:存入 legacy field,不清零分类字段,不累加(避免双重计数)
            _legacyStopFailures = value;
        }
    }
    private int _legacyStopFailures;

    /// <summary>最后错误阶段(如 "Rundown"/"Shutdown"/"Snapshot"),null 表示无错误。</summary>
    /// <remarks>WP8-9: 读写受 _failureGate 锁保护,确保三个 Last* 字段原子快照。</remarks>
    public string? LastFailureStage
    {
        get { lock (_failureGate) return _lastFailureStage; }
        set { lock (_failureGate) _lastFailureStage = value; }
    }
    private string? _lastFailureStage;

    /// <summary>最后错误消息(非敏感,不含完整文件路径)。null 表示无错误。</summary>
    public string? LastFailureMessage
    {
        get { lock (_failureGate) return _lastFailureMessage; }
        set { lock (_failureGate) _lastFailureMessage = value; }
    }
    private string? _lastFailureMessage;

    /// <summary>最后错误时刻(UTC)。null 表示无错误。</summary>
    public DateTime? LastFailureAt
    {
        get { lock (_failureGate) return _lastFailureAt; }
        set { lock (_failureGate) _lastFailureAt = value; }
    }
    private DateTime? _lastFailureAt;

    // WP8-9: 保护三个 Last* 失败字段的原子性(计数仍用 Interlocked)
    private readonly object _failureGate = new();

    /// <summary>
    /// WP8-P2b: 在单个锁内原子读取三个失败字段(Stage/Message/At),返回不可变快照。
    /// 原 Clone() 通过三个独立属性 getter 读取,各加锁一次,并发 RecordFailure 可在读取间隙更新字段,
    /// 导致 Clone 读到跨事件的组合(如 Stage 来自第 N 次、At 来自第 N+1 次)。
    /// RecordFailure 已在单个锁内写三字段(写侧原子),此方法使读侧同样原子。
    /// </summary>
    /// <returns>三字段快照。无失败时 Stage/Message 为 null,At 为 null。</returns>
    internal (string? Stage, string? Message, DateTime? At) GetFailureSnapshot()
    {
        lock (_failureGate)
        {
            return (_lastFailureStage, _lastFailureMessage, _lastFailureAt);
        }
    }

    /// <summary>
    /// WP8-P2b: 将失败快照直接写入实例的私有字段(绕过属性 getter 的独立锁),用于 Clone。
    /// 调用前应已通过 <see cref="GetFailureSnapshot"/> 获取原子快照。
    /// </summary>
    internal void SetFailureSnapshotRaw(string? stage, string? message, DateTime? at)
    {
        _lastFailureStage = stage;
        _lastFailureMessage = message;
        _lastFailureAt = at;
    }

    // ===== 性能可观测性指标(工作包 C P2-1)=====
    // 由 TraceHostEngine.GenerateSnapshot 测量并回填,用于诊断快照性能和单飞跳过。
    // 不在高频 ETW 事件回调中写入,仅在 5s 快照周期更新一次。
    // D4 修复:SnapshotSkipped 使用 Interlocked 保护,避免多 Timer callback 并发跳过时丢失增量。

    /// <summary>最近一次快照耗时(毫秒)。0 表示尚未测量。用于检测快照是否跟不上采样周期。</summary>
    public long SnapshotDurationMs { get; set; }

    private long _snapshotSkipped;
    /// <summary>累计因单飞保护被跳过的快照次数(D4:Interlocked 保护)。非零说明快照耗时长于采样周期。</summary>
    public long SnapshotSkipped
    {
        get => Interlocked.Read(ref _snapshotSkipped);
        set => Interlocked.Exchange(ref _snapshotSkipped, value);
    }

    /// <summary>
    /// 递增快照跳过计数(D4:线程安全递增,供 TraceHostEngine.IncrementSnapshotSkipped 调用)。
    /// </summary>
    public void IncrementSnapshotSkipped() => Interlocked.Increment(ref _snapshotSkipped);

    /// <summary>
    /// 当前 FileObject→盘符 映射表条目数(独立于 FileKeyMapSize 的合并值)。
    /// 用于诊断 FileKey 与 FileObject 映射表分布是否失衡。
    /// </summary>
    public int FileObjectMapSize { get; set; }

    /// <summary>WP8-5: 窗口峰值条目数(单次窗口内 _window 最大 (pid,drive) 组合数,供容量规划)。</summary>
    public int PeakWindowEntries { get; set; }

    /// <summary>
    /// 记录一次失败(线程安全,工作包 B P1-2)。
    /// 内部使用 Interlocked 保护,避免调用处散落计数操作。
    /// D5/E6 修复:不传任意 exception.Message(含空格路径无法可靠脱敏),
    /// 只传异常类型名 + HResult(若有),防止通过 IPC 泄露文件路径(ADR 约束)。
    /// </summary>
    /// <param name="stage">失败阶段:"Rundown"/"Shutdown"/"Snapshot"。</param>
    /// <param name="exception">异常对象(可选,仅提取类型名和 HResult)。</param>
    public void RecordFailure(string stage, Exception? exception = null)
    {
        switch (stage)
        {
            case "Rundown":
                Interlocked.Increment(ref _rundownFailures);
                break;
            case "Shutdown":
                Interlocked.Increment(ref _shutdownFailures);
                break;
            case "Snapshot":
                Interlocked.Increment(ref _snapshotFailures);
                break;
            default:
                Interlocked.Increment(ref _shutdownFailures);
                break;
        }
        // WP8-9: 三个字段在锁内原子更新,避免 Clone 读到不一致状态
        lock (_failureGate)
        {
            _lastFailureStage = stage;
            _lastFailureMessage = FormatSafeErrorMessage(exception);
            _lastFailureAt = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// 格式化安全的错误消息(D5/E6 修复):只传异常类型名和 HResult,不传 Message。
    /// exception.Message 可能含绝对路径(含空格路径无法可靠脱敏),违反 ADR"IPC 不传完整文件路径"约束。
    /// 返回格式:"IOException(HResult=0x80070005)" 或 null。
    /// </summary>
    private static string? FormatSafeErrorMessage(Exception? exception)
    {
        if (exception == null) return null;

        var typeName = exception.GetType().Name;
        // HResult 是稳定错误码,不含路径/用户名/参数
        var hr = exception.HResult;
        if (hr != 0)
        {
            return $"{typeName}(HResult=0x{hr:X})";
        }
        return typeName;
    }

    /// <summary>
    /// 采集覆盖状态(文档 §9.2):反映归因数据的完整性,与 AttributionConfidence(单次归因可信度)独立。
    /// 由 EtwDiskIoAttributor 根据 EventsLost/UnmappedEvents/UnresolvedNames/EvictedMappings 计算。
    /// - Full:有事件且所有完整性计数器均为 0
    /// - Partial:存在事件丢失、未映射、未解析或映射驱逐
    /// - Unknown:数据不足(EventsProcessed=0)
    /// </summary>
    public CoverageState Coverage { get; set; } = CoverageState.Unknown;

    // ===== P0 归因质量状态机 =====
    // 方案 §6 "unknown 的真实定位":未识别字节占比低于 1% 为正常损耗,
    // 连续 3 个窗口高于 1% 为质量下降,单窗口高于 5% 立即告警。
    // Coverage 反映"是否有完整性缺口",AttributionQuality 反映"缺口严重程度",两者互补。

    /// <summary>
    /// P0:上一次快照窗口的未识别字节占比(0~1)。
    /// 由 EtwDiskIoAttributor.Snapshot() 从 Aggregator.LastWindowUnmappedRatio 同步。
    /// GetStatus() 只读不推进状态机。
    /// </summary>
    public double LastWindowUnmappedRatio { get; set; }

    /// <summary>
    /// P0:当前归因质量状态。由状态机推进,仅在快照周期更新一次。
    /// - <see cref="AttributionQualityState.Normal"/>:未识别占比 ≤ 1%(正常损耗)
    /// - <see cref="AttributionQualityState.Degraded"/>:连续 3 个窗口未识别占比 > 1%
    /// - <see cref="AttributionQualityState.Alert"/>:单窗口未识别占比 > 5%(立即告警)
    /// </summary>
    public AttributionQualityState AttributionQuality { get; set; } = AttributionQualityState.Normal;

    /// <summary>P0:连续未识别占比 > 1% 的窗口数(状态机内部计数器)。</summary>
    public int ConsecutiveHighWindows { get; set; }

    /// <summary>
    /// P0:推进归因质量状态机。仅在 EtwDiskIoAttributor.Snapshot() 中调用(每 5s 一次),
    /// 不在 GetStatus() 中调用(避免 UI 轮询时重复推进)。
    /// 规则:
    /// - 占比 > 5%:立即告警(Alert),同时计入连续窗口
    /// - 占比 > 1%:连续窗口数++,达到 3 则降级(Degraded)
    /// - 占比 ≤ 1%:重置连续窗口数为 0,恢复 Normal
    /// </summary>
    /// <param name="windowRatio">本次快照窗口的未识别字节占比(0~1)。</param>
    public void UpdateAttributionQuality(double windowRatio)
    {
        LastWindowUnmappedRatio = windowRatio;
        AttributionQuality = AttributionQualityCalculator.Update(
            windowRatio, ConsecutiveHighWindows, out var newConsecutive);
        ConsecutiveHighWindows = newConsecutive;
    }

    /// <summary>最后一次成功产出样本的时刻。</summary>
    public DateTime? LastUpdate { get; set; }

    /// <summary>会话启动时刻。</summary>
    public DateTime? StartedAt { get; set; }

    public EtwAttributionStatus Clone()
    {
            // WP8-P2b: 通过 GetFailureSnapshot 在单个锁内原子读取三字段,
            // 避免原实现三个独立属性 getter 各加锁一次导致读到跨事件组合。
            var failure = GetFailureSnapshot();
            var clone = new EtwAttributionStatus
            {
            State = State,
            ErrorMessage = ErrorMessage,
            EventsProcessed = EventsProcessed,
            UnmappedEvents = UnmappedEvents,
            TotalBytes = TotalBytes,
            UnmappedBytes = UnmappedBytes,
            FileNameEvents = FileNameEvents,
            FileCreateEvents = FileCreateEvents,
            FileRundownEvents = FileRundownEvents,
            ResolvedNameEvents = ResolvedNameEvents,
            MappingHits = MappingHits,
            BackfilledEvents = BackfilledEvents,
            PendingEventCount = PendingEventCount,
            UnresolvedNames = UnresolvedNames,
            EventsLost = EventsLost,
            EvictedMappings = EvictedMappings,
            FileKeyMapSize = FileKeyMapSize,
            RundownFailures = RundownFailures,
            ShutdownFailures = ShutdownFailures,
            SnapshotFailures = SnapshotFailures,
            // WP8-P2b: 原子快照赋值(下方 SetFailureSnapshotRaw 直接写私有字段,绕过 getter 锁)
            SnapshotDurationMs = SnapshotDurationMs,
            SnapshotSkipped = SnapshotSkipped,
            FileObjectMapSize = FileObjectMapSize,
            PeakWindowEntries = PeakWindowEntries,
            Coverage = Coverage,
            LastWindowUnmappedRatio = LastWindowUnmappedRatio,
            AttributionQuality = AttributionQuality,
            ConsecutiveHighWindows = ConsecutiveHighWindows,
            LastUpdate = LastUpdate,
            StartedAt = StartedAt
        };
        // WP8-P2b: 用原子快照直接写入 clone 的私有字段(绕过属性 getter 的独立锁)
        clone.SetFailureSnapshotRaw(failure.Stage, failure.Message, failure.At);
        // F1:复制 legacy 值(旧 JSON round-trip 兼容),不能通过 StopFailures setter(会被 getter 计算值覆盖)
        clone._legacyStopFailures = _legacyStopFailures;
        return clone;
    }
}

/// <summary>
/// ETW 高级定位采集状态机。
/// </summary>
public enum EtwAttributionState
{
    /// <summary>未启用(配置关闭或尚未启动)。</summary>
    Disabled,

    /// <summary>正在采集(ETW 会话已启动,事件流处理中)。</summary>
    Running,

    /// <summary>已正常停止。</summary>
    Stopped,

    /// <summary>权限不足(需管理员权限启动内核 ETW 会话)。</summary>
    PermissionDenied,

    /// <summary>启动或运行期出错(非权限,如会话已存在、提供者启用失败)。</summary>
    Failed
}

/// <summary>
/// P0:归因质量状态(方案 §6 "unknown 的真实定位")。
/// 与 <see cref="CoverageState"/> 互补:Coverage 反映"是否有完整性缺口",
/// AttributionQuality 反映"缺口严重程度"(基于未识别字节占比阈值)。
/// </summary>
public enum AttributionQualityState
{
    /// <summary>未识别占比 ≤ 1%(正常损耗,ETW 不可避免)。</summary>
    Normal,

    /// <summary>连续 3 个窗口未识别占比 > 1%(质量下降,应提示用户)。</summary>
    Degraded,

    /// <summary>单窗口未识别占比 > 5%(立即告警,可能存在映射缺口或采集过载)。</summary>
    Alert
}

/// <summary>
/// P0:归因质量状态机纯函数计算器(支持确定性单元测试)。
/// 不依赖 ETW 实现或 Aggregator,仅根据输入的窗口占比和连续计数器计算新状态。
/// </summary>
public static class AttributionQualityCalculator
{
    /// <summary>降级阈值:未识别占比 > 1% 开始计入连续窗口。</summary>
    public const double DegradedThreshold = 0.01;

    /// <summary>告警阈值:单窗口未识别占比 > 5% 立即告警。</summary>
    public const double AlertThreshold = 0.05;

    /// <summary>触发降级所需的连续窗口数。</summary>
    public const int ConsecutiveWindowsForDegraded = 3;

    /// <summary>
    /// 推进归因质量状态机(纯函数,无副作用)。
    ///
    /// 规则(方案 §6):
    /// - 占比 > 5%(AlertThreshold):立即告警,同时计入连续窗口(Alert 是 Degraded 的超集)
    /// - 占比 > 1%(DegradedThreshold):连续窗口数++,达到 3 则降级
    /// - 占比 ≤ 1%:重置连续窗口数为 0,恢复 Normal
    ///
    /// 设计决策:Alert 不重置连续窗口数,这样当占比从 > 5% 降至 1%~5% 区间时,
    /// 若连续窗口已 ≥ 3,会平滑过渡到 Degraded 而非 Normal。
    /// 只有占比降至 ≤ 1% 才认为真正恢复。
    /// </summary>
    /// <param name="windowRatio">本次快照窗口的未识别字节占比(0~1)。</param>
    /// <param name="currentConsecutiveHigh">当前连续 > 1% 窗口数。</param>
    /// <param name="newConsecutiveHigh">输出:更新后的连续 > 1% 窗口数。</param>
    /// <returns>新的归因质量状态。</returns>
    public static AttributionQualityState Update(
        double windowRatio, int currentConsecutiveHigh, out int newConsecutiveHigh)
    {
        if (windowRatio > AlertThreshold)
        {
            // > 5%:立即告警,同时计入连续窗口(Alert 是 Degraded 的超集)
            newConsecutiveHigh = currentConsecutiveHigh + 1;
            return AttributionQualityState.Alert;
        }

        if (windowRatio > DegradedThreshold)
        {
            // > 1%:计入连续窗口,达到 3 则降级
            newConsecutiveHigh = currentConsecutiveHigh + 1;
            return newConsecutiveHigh >= ConsecutiveWindowsForDegraded
                ? AttributionQualityState.Degraded
                : AttributionQualityState.Normal;
        }

        // ≤ 1%:正常损耗,重置连续窗口
        newConsecutiveHigh = 0;
        return AttributionQualityState.Normal;
    }
}
