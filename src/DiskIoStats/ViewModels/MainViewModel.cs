using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskIoStats.Anomaly;
using DiskIoStats.Collector;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Attribution.Core;
using DiskIoStats.Config;
using DiskIoStats.Export;
using DiskIoStats.Helpers;
using DiskIoStats.History;
using DiskIoStats.Ipc;
using DiskIoStats.Localization;
using DiskIoStats.Models;
using DiskIoStats.Services;
using DiskIoStats.Stats;

namespace DiskIoStats.ViewModels;

/// <summary>
/// 顶部状态灯语义状态(4 态)。XAML DataTrigger 通过 x:Static 映射到主题 Brush。
/// </summary>
public enum MonitoringStatusLightState
{
    Unready,
    Normal,
    Caution,
    Alert
}

/// <summary>
/// 主界面 ViewModel。持有采集器与统计聚合器,暴露 Refresh / Start / Pause / Reset 命令。
/// 采样定时器(DispatcherTimer)由 View 持有,ViewModel 通过事件通知 View 启停 / 重启。
/// </summary>
public partial class MainViewModel : ObservableObject, IDisposable
{
    private IDiskIoCollector? _collector;
    private StatsAggregator? _aggregator;

    /// <summary>测试辅助:暴露内部聚合器,供测试注入磁盘采样数据(绕过真实磁盘采集)。</summary>
    internal StatsAggregator? AggregatorForTesting => _aggregator;
    private AppSettings _settings = new();
    private readonly Dictionary<string, DiskViewModel> _diskMap = new();

    /// <summary>
    /// 窗口生命周期取消令牌(M-11):所有后台 Task.Run 传入此 token,
    /// Dispose 时 Cancel,避免在途任务在连接 Dispose 后继续访问已释放资源。
    /// </summary>
    private readonly CancellationTokenSource _cts = new();
    private readonly object _backgroundTasksGate = new();
    private readonly HashSet<Task> _backgroundTasks = new();
    private volatile bool _disposing;

    /// <summary>
    /// P1-3(第四轮复审):磁盘分钟持久化专用取消令牌,独立于 _cts。
    /// Dispose 时 _cts.Cancel() 取消采集任务,但不取消已排队的磁盘分钟写入任务,
    /// 避免"写入已排队但未执行"时被取消导致分钟批次丢失(baseline 已推进、聚合器已重置,
    /// 同步 flush 无法重建)。Dispose 会先 drain 这些任务再写尾段。
    /// </summary>
    private readonly CancellationTokenSource _diskMinutePersistCts = new();
    private readonly object _diskPersistGate = new();
    private readonly HashSet<Task> _diskMinutePersistTasks = new();
    /// <summary>分钟基线世代:Reset 递增后,在途 persist 不得回写旧 SinceStart 或重置已清空的聚合器。</summary>
    private int _diskMinuteBaselineGeneration;

    // 标记 ApplySettings 完成,避免初始化时 SelectedSampleInterval 变更触发持久化与 timer 重启
    private bool _settingsApplied;

    private CsvExporter? _csvExporter;
    private ThresholdMonitor? _thresholdMonitor;
    private readonly AnomalyHistoryStore _anomalyHistoryStore = new();
    /// <summary>
    /// 异常持久化串行闸门(H-01):保证后台 Task.Run 写盘任务按发起顺序串行执行,
    /// 避免乱序覆盖较新状态。配合深快照与唯一临时文件名彻底消除竞态。
    /// </summary>
    private readonly SemaphoreSlim _anomalyPersistGate = new(1, 1);
    /// <summary>
    /// P2R-H4:异常历史持久化专用取消令牌与任务跟踪集合,独立于 _cts。
    /// Dispose 时 _cts.Cancel() 取消采集任务,但已排队的用户操作写盘(确认/忽略/延后/信任)
    /// 不得被取消;Dispose 会在 _historyStore.Dispose() 之前有界 drain 这些任务。
    /// </summary>
    private readonly CancellationTokenSource _anomalyPersistCts = new();
    private readonly object _anomalyPersistTasksGate = new();
    private readonly HashSet<Task> _anomalyPersistTasks = new();
    /// <summary>
    /// SQLite 历史存储。迁移自 anomaly-events.json,现作为异常事件 + app_minute_stats + daily_summary 的统一持久层。
    /// 事件运行期仅写 SQLite；旧 JSON 仅保留启动迁移读取，抑制规则继续使用独立 JSON。
    /// 通过构造函数注入 baseDirectory,便于单元测试用临时目录隔离(避免 testhost 进程无法访问真实 %AppData%\DiskIoStats\history.db)。
    /// </summary>
    private readonly HistoryStore _historyStore;
    private readonly List<AnomalyEvent> _anomalyHistory = new();
    private readonly List<SuppressionRule> _suppressionRules = new();
    private readonly HashSet<string> _notifiedAnomalyIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 上次异常持久化时刻(风险A修复):Active 事件每轮采样都会更新峰值/疑似进程并加入 changed,
    /// 若每次都全量写 SQLite 会导致高频磁盘写入。状态变化(新建/恢复)立即持久化;
    /// 纯指标更新节流到最多每 60 秒持久化一次,分钟落盘兜底同步指标。
    /// </summary>
    private DateTime _lastAnomalyPersistTime = DateTime.MinValue;

    /// <summary>
    /// 上一次运行期 PurgeOldData 执行时刻。每 6 小时触发一次,避免 7×24 长期运行时
    /// app_minute_stats/disk_minute_stats 无限增长(启动时清理不够,需运行期定期清理)。
    /// </summary>
    private DateTime _lastPurgeTime = DateTime.MinValue;

    /// <summary>
    /// F-06:运行期磁盘采集连续失败计数。达到 <see cref="DiskCollectFailureWarningThreshold"/>
    /// 后写入 DiskCollectorErrorText 使故障在状态栏可见;成功一次即归零并清除。
    /// </summary>
    private int _consecutiveDiskCollectFailures;

    /// <summary>连续失败多少次后升级为状态栏持续警告(过滤单次瞬时故障)。</summary>
    private const int DiskCollectFailureWarningThreshold = 3;

    /// <summary>
    /// WP2:上一次抑制规则过期清理时刻。最多每 60 秒执行一次内存+DB 同步清理,
    /// 保证 1h Snooze 延迟不超过 1 分钟。
    /// </summary>
    private DateTime _lastSuppressionCleanupTime = DateTime.MinValue;

    /// <summary>
    /// 上一次异常通知时刻,用于全局通知冷却(NotificationCooldownSeconds)。
    /// 与 _notifiedAnomalyIds 配合:后者做每事件去重,前者做全局频率限制。
    /// </summary>
    private DateTime? _lastNotificationTime;

    /// <summary>
    /// 会话内忽略的应用集合(进程名或可执行路径)。"本次忽略此应用"加入,
    /// 不写入永久规则,重启后清空。被忽略的应用不再作为异常疑似进程参与通知。
    /// </summary>
    private readonly HashSet<string> _sessionIgnoredApplications = new(StringComparer.OrdinalIgnoreCase);
    private AnomalyDetector _anomalyDetector = new(new AnomalyRuleSettings());
    private bool _anomalyHistoryLoaded;

    /// <summary>
    /// 上一次分钟落盘时各应用的累计字节快照,用于计算本分钟增量。
    /// 重启后为空,首分钟 delta = 当前累计(即重启后首分钟的读写量)。
    /// </summary>
    private readonly Dictionary<string, (long read, long write)> _lastMinuteAccumulators = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 应用级分钟速度聚合器:每个进程采样 tick 累加同一应用所有实例的速率,
    /// 供 RecordMinuteSnapshot 写入真实峰值/均值(替代原来的"分钟 tick 瞬时值"近似)。
    /// key 与应用累计器一致(进程名,大小写不敏感)。
    /// </summary>
    private readonly Dictionary<string, DiskMinuteSpeedAggregator> _appMinuteSpeedAggregators = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 进程采集世代:暂停/重置/关闭采集时递增。RefreshProcessesAsync 在后台采集返回后比对世代,
    /// 丢弃跨越暂停/重置边界的在途样本,避免旧数据回填累计器或分钟速度聚合器。
    /// </summary>
    private int _processSampleGeneration;

    /// <summary>进程采样单飞门:定时 tick 与排行页手动刷新共享,避免并发读取采集器。</summary>
    private int _processRefreshGate;

    /// <summary>
    /// 进程列表/累计器/分钟速度聚合器的更新闸门。
    /// 生产路径在 UI 线程串行,但并发 RefreshProcessesAsync(测试/手动刷新)可能在不同线程完成;
    /// 这组状态不是线程安全的,必须串行更新。
    /// </summary>
    private readonly object _processListUpdateGate = new();

    /// <summary>Fix-C:当前会话 ID(BeginSession 返回值),供 disk_minute_stats 关联会话。</summary>
    private long _currentSessionId = -1;

    /// <summary>当前手动暂停对应的监控缺口 ID;开放缺口在恢复时关闭。</summary>
    private long? _monitoringGapId;

    /// <summary>
    /// Phase 2:ETW 归因窗口 → app×盘 分钟桶累加器(消费原始 SnapshotRecord,按 WindowEndedAt 归属分钟)。
    /// 线程契约:仅 UI 线程访问(_attributionTimer/_minuteTimer 均为 DispatcherTimer),无需锁。
    /// </summary>
    private readonly AppDiskMinuteAccumulator _appDiskAccumulator = new();

    /// <summary>Phase 2 测试注入:替换 app_disk 落库写入方(生产=HistoryStore,测试=捕获/抛异常 writer)。</summary>
    internal Action<IReadOnlyList<AppDiskMinuteStat>>? AppDiskPersistOverride;

    /// <summary>ProcessCollection/全局暂停期间置位:恢复首刷丢弃 TraceHost 积压旧窗口,只推进游标不入桶。</summary>
    private bool _dropAttributionBacklogOnResume;

    /// <summary>Phase 2 测试辅助:检查累加器是否有未落盘桶。</summary>
    internal bool AppDiskAccumulatorHasPendingForTesting => _appDiskAccumulator.HasPending;

    /// <summary>测试辅助:暴露当前会话 ID,供测试查询 disk_minute_stats。</summary>
    internal long CurrentSessionIdForTesting => _currentSessionId;

    /// <summary>测试辅助:等待当前已排队的磁盘分钟持久化任务(含失败回滚)全部完成。</summary>
    internal Task WaitForPendingWritesForTesting()
    {
        Task[] tasks;
        lock (_diskPersistGate)
        {
            tasks = _diskMinutePersistTasks.ToArray();
        }
        return tasks.Length == 0 ? Task.CompletedTask : Task.WhenAll(tasks);
    }

    /// <summary>
    /// R-M10:磁盘分钟写失败回滚时,把失败批次的峰值/样本数合并回 UI 线程聚合器的调度入口。
    /// WPF 运行时投递到应用 Dispatcher(已在 UI 线程则直接执行);
    /// 无 Application/Dispatcher 的单元测试环境回退内联执行,保证回滚合并仍生效。
    /// </summary>
    private readonly Action<Action> _dispatch;

    /// <summary>
    /// 按盘分钟落盘基线:记录每磁盘上次落盘时的 SinceStart 累计字节。
    /// 与 _lastMinuteAccumulators 对称,供 disk_minute_stats 计算 per-minute 增量。
    /// 重置后清空,首分钟 delta = 当前累计。
    /// </summary>
    private readonly Dictionary<string, (long read, long write)> _lastDiskMinuteAccumulators = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// H-13:按盘分钟基线与世代计数的并发保护门。
    /// UI 线程(RecordDiskMinuteSnapshot/Reset/FlushDiskMinuteStatsSync)与后台
    /// RunDiskMinutePersist 写入失败回滚路径都会访问 _lastDiskMinuteAccumulators 和世代计数,
    /// 统一在锁内读写,避免非线程安全字典的并发撕裂/枚举异常与非原子回滚。
    /// 仅保护内存状态,不跨任何 IO 调用持有。
    /// </summary>
    private readonly object _diskMinuteBaselineGate = new();

    /// <summary>
    /// Fix-6:按盘分钟内速度聚合器。在每次磁盘采样时更新(峰值取 MAX、均值累加),
    /// 在 RecordDiskMinuteSnapshot 落盘时读取并重置。
    /// 修复:原实现用 ReadSpeedSeries 末值同时写入 Peak 和 Avg,不符合字段语义。
    /// </summary>
    private readonly Dictionary<string, DiskMinuteSpeedAggregator> _diskMinuteAggregators = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Fix-6:分钟内速度聚合状态(峰值/均值/样本数)。</summary>
    private sealed class DiskMinuteSpeedAggregator
    {
        public long PeakReadBps;
        public long PeakWriteBps;
        public long SumReadBps;
        public long SumWriteBps;
        public int SampleCount;

        public void Update(long readBps, long writeBps)
        {
            if (readBps > PeakReadBps) PeakReadBps = readBps;
            if (writeBps > PeakWriteBps) PeakWriteBps = writeBps;
            SumReadBps += readBps;
            SumWriteBps += writeBps;
            SampleCount++;
        }

        public long AvgReadBps => SampleCount > 0 ? SumReadBps / SampleCount : 0;
        public long AvgWriteBps => SampleCount > 0 ? SumWriteBps / SampleCount : 0;

        /// <summary>
        /// R-M10:写失败回滚时把已落盘失败批次的峰值/均值/样本数并回聚合器,
        /// 避免 UI 线程已同步 Reset 后在重试前无新样本时峰值/样本数永久丢失。
        /// 仅供 UI 线程调用(后台线程不得直接触碰 minAgg)。
        /// </summary>
        public void MergeFromSnapshot(
            long peakReadBps, long peakWriteBps, long avgReadBps, long avgWriteBps, int sampleCount)
        {
            if (sampleCount <= 0) return;
            if (peakReadBps > PeakReadBps) PeakReadBps = peakReadBps;
            if (peakWriteBps > PeakWriteBps) PeakWriteBps = peakWriteBps;
            SumReadBps += avgReadBps * sampleCount;
            SumWriteBps += avgWriteBps * sampleCount;
            SampleCount += sampleCount;
        }

        public void Reset()
        {
            PeakReadBps = 0;
            PeakWriteBps = 0;
            SumReadBps = 0;
            SumWriteBps = 0;
            SampleCount = 0;
        }
    }

    // 进程采集器独立于磁盘采集器,周期由 ProcessSampleIntervalSeconds 控制
    private IProcessIoCollector? _processCollector;

    // WP-G:IPC 客户端 + TraceHost 启动器(替代进程内 EtwDiskIoAttributor)。
    // WPF(asInvoker)通过 UAC 提权的 TraceHost.exe 采集 ETW 数据,通过命名管道 IPC 获取归因结果。
    // 生命周期:ApplySettings/UpdateRuntimeSettings 据配置启停;Dispose 时释放。
    // #9:字段类型为 IIpcClient(抽象),生产用 IpcClient,测试可注入替身模拟快照失败/状态成功竞态。
    private IIpcClient? _ipcClient;
    private TraceHostLauncher? _launcher;
    // 增量快照:记录上次消费的序列号,下次只请求 > 此序列号的新快照
    private long _lastSequenceNumber;
    // HostInstanceId 检测:TraceHost 重启后 HostInstanceId 改变,需重置序列号(文档 §12.2.3)
    private Guid? _lastHostInstanceId;
    // 记录当前所用配置,仅在实际变更时重启 TraceHost(避免每次保存设置都中断归因)
    private bool _etwAttributorLastEnabled;
    private int _etwAttributorLastRetention;
    private int _etwAttributorLastTopN;
    private readonly SemaphoreSlim _actualDiskAttributionSettingsGate = new(1, 1);

    // IPC 串行门(响应审查 P0-3):ETW 刷新(5s)和 SMART 刷新(1h)共用同一 IIpcClient,
    // 两个异步 Timer 的 await 间隙可能交叉读写同一管道。该门串行化所有 IPC 刷新操作。
    // 锁序:_actualDiskAttributionSettingsGate -> _ipcGate(设置门持有后才向内取 IPC 门)。
    private readonly SemaphoreSlim _ipcGate = new(1, 1);

    /// <summary>
    /// M-24:SMART 刷新后处理串行门。IPC 门只覆盖拉取快照;落库/告警检测/对账在门外后台执行,
    /// 用此门保持"后一轮不会与前一轮 DB/检测/游标处理交叉"的既有串行语义。
    /// </summary>
    private readonly SemaphoreSlim _smartPersistenceGate = new(1, 1);

    // SMART 只读采集:独立于 ETW 的物理盘健康数据(磨损%/读写量/通电时长)。
    // 与 ETW 共用同一 TraceHost 进程 + 同一 IPC 连接,故需串行门防止并发管道访问。
    private long _smartLastSequenceNumber;
    // 独立于 ETW 的 HostInstanceId 检测:ETW 5s 刷新几乎总先更新共享 _lastHostInstanceId,
    // 导致 SMART 路径检测不到 TraceHost 重启 -> 序列号不重置 -> 永久不推进 -> 数据丢失。
    private Guid? _smartLastHostInstanceId;
    private bool _smartLastEnabled;
    private int _smartLastInterval;

    /// <summary>SMART 磨损告警检测器(纯内存状态机,无 IO)。阈值每次 Detect 从最新 _settings.Smart 读取,即时生效。</summary>
    private readonly SmartWearDetector _smartWearDetector = new();

    /// <summary>
    /// 检测器 Active 状态是否已从 smart_alerts 完成 hydration。
    /// false 时(首次启用/启动、SMART 禁用后重新启用)检测前先 TryQueryActiveSmartAlerts;
    /// 恢复失败则本轮跳过告警检测并显示降级文案,下一轮重试(不能把失败误当空表,否则重复告警)。
    /// </summary>
    private bool _smartAlertHydrated;

    /// <summary>
    /// P2R-H3:SMART 检测器互斥门。保护非线程安全的 SmartWearDetector._states 与
    /// _smartAlertHydrated 读写(UI 忽略操作 vs 后台 Task.Run 检测)。
    /// 锁内严禁执行 SQLite IO 或 _dispatch,只做纯内存状态操作。
    /// </summary>
    private readonly object _smartWearGate = new();

    /// <summary>
    /// P2R-H3:SMART 检测代次。SMART 禁用(Enabled true→false)时在锁内递增,
    /// 使禁用前启动的在途后台检测(含 hydration/落库/Commit)全部作废,绝不复活旧内存状态。
    /// </summary>
    private int _smartWearGeneration;

    /// <summary>
    /// 测试辅助:注入 IPC 客户端替身和伪启动器,供 #9 等回归测试模拟快照失败/状态成功竞态。
    /// 同时标记 _etwAttributorLastEnabled=true,使 RefreshActualDiskAttributionAsync 进入主刷新路径。
    /// 生产代码不调用。
    /// </summary>
    internal void SetIpcClientForTesting(IIpcClient client, bool hostRunning = true)
    {
        _ipcClient = client;
        _etwAttributorLastEnabled = true;
        if (hostRunning)
        {
            // 注入伪启动器:仅满足 _launcher != null && _launcher.IsHostRunning 的前置检查
            _launcher = new TraceHostLauncher(Environment.ProcessId);
        }
    }

    // IPC 自动重连状态机(工作包 A P0-1:从散落字段提取为独立状态对象,支持确定性单元测试)
    // 退避策略:1s, 2s, 4s, 8s, 16s(指数退避,上限 16s),最多 10 次后放弃
    // 只在真正连接失败后递增计数器,退避窗口内不消耗尝试次数
    private readonly IpcReconnectCoordinator _ipcReconnect = new();

    // 工作包 C P2-1:客户端侧 IPC 性能指标
    // IpcReconnectCount:累计真实连接失败次数(从 _ipcReconnect.FailureCount 读取)
    // LastIpcRoundTripMs:最近一次 GetStatus+GetSnapshots 往返耗时,反映管道通信性能
    private long _ipcReconnectCount;
    private long _lastIpcRoundTripMs;

    // ETW 归因结果缓存:跨快照保留 High 置信度归因,避免空窗口清空已归因的盘符。
    // 根因:TraceHost 每5秒生成快照且窗口被清空(破坏性读取),大部分窗口无 High 样本,
    // 传空字典会导致 UpdateActualDrives 把之前的归因结果重置为 "—"。
    // 修复:仅在有新 High 样本时更新对应应用的盘符;空窗口保留上次归因结果。
    // TraceHost 重启(HostInstanceId 变化)、停用、崩溃退出或放弃 IPC 重连(F-16)时清空缓存。
    private readonly Dictionary<string, string> _lastWriteDriveByApp = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _lastReadDriveByApp = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 应用启动时刻,用于计算顶部状态栏"运行时长"文本。由字段初始化器赋值,
    /// 随每次采样刷新 AppRunningTimeText。
    /// </summary>
    private readonly DateTime _appStartTime = DateTime.Now;

    [ObservableProperty]
    private ObservableCollection<DiskViewModel> _disks = new();

    [ObservableProperty]
    private ObservableCollection<LocalizedOption> _overviewDiskViewOptions = new(OverviewDiskViewModes.Options);

    [ObservableProperty]
    private string _selectedOverviewDiskView = OverviewDiskViewModes.Cards;

    public bool IsOverviewCardDiskView
    {
        get => SelectedOverviewDiskView == OverviewDiskViewModes.Cards;
        set
        {
            if (value)
            {
                SelectedOverviewDiskView = OverviewDiskViewModes.Cards;
            }
        }
    }

    public bool IsOverviewCompactDiskView
    {
        get => SelectedOverviewDiskView == OverviewDiskViewModes.Compact;
        set
        {
            if (value)
            {
                SelectedOverviewDiskView = OverviewDiskViewModes.Compact;
            }
        }
    }

    /// <summary>
    /// 进程排行榜子 ViewModel。View 通过 {Binding ProcessList.Processes} 等绑定。
    /// 一次性创建,进程采集完成后由 RefreshProcessesAsync 在 UI 线程更新其集合。
    /// </summary>
    public ProcessListViewModel ProcessList { get; } = new();

    /// <summary>
    /// 高级精准定位:当前窗口的"进程→实际目标盘"归因样本(Top-N)。
    /// 仅在 <see cref="IsActualDiskAttributionRunning"/> 为 true 时有数据。
    /// 与 ProcessList.Processes 严格隔离:后者是全局聚合(按应用名),前者是按盘符+PID 归因。
    /// UI 仅在高级模式运行时显示该明细,不替换"程序盘"列。
    /// </summary>
    [ObservableProperty]
    private ObservableCollection<ProcessDiskIoSample> _actualDriveSamples = new();

    /// <summary>P2:当前选中应用的文件级归因(Top-N 文件路径+读写量),供右侧详情面板展示。
    /// 从 ActualDriveSamples 中按选中应用名筛选并合并 TopFiles。仅高级模式运行时有数据。</summary>
    [ObservableProperty]
    private ObservableCollection<FileIoStat> _selectedProcessActualFiles = new();

    /// <summary>应用详情弹窗 ViewModel(需求4/5)。弹窗未打开时为 null;打开时由归因刷新推送文件数据。</summary>
    private AppDetailWindowViewModel? _appDetailVm;

    /// <summary>应用详情弹窗是否已打开(供 View 判断是否推送文件数据)。</summary>
    public bool IsAppDetailOpen => _appDetailVm is not null;

    /// <summary>高级精准定位采集器是否正在运行(供 UI 判断是否显示"实际目标盘"明细)。</summary>
    [ObservableProperty]
    private bool _isActualDiskAttributionRunning;

    /// <summary>
    /// 高级精准定位状态文本(供 UI 显示运行状态/权限失败/未映射/未解析/丢失事件数)。
    /// 文档要求:"必须显示权限失败、事件丢失和映射失败,不能把它们静默显示为零"。
    /// P2:运行中的完整技术指标(事件计数/映射表/IPC 耗时等)移至
    /// <see cref="ActualDiskAttributionStatusDetailText"/>(ToolTip),本属性只保留
    /// 普通用户可理解的摘要;失败/丢失/质量降级仍在摘要中可见,不静默。
    /// </summary>
    [ObservableProperty]
    private string _actualDiskAttributionStatusText = L.Get("Attribution.Status.Disabled");

    /// <summary>
    /// P2:高级精准定位技术明细(完整计数器/映射表/IPC 指标),悬停状态文本时以 ToolTip 展示。
    /// null 表示无明细(未运行/失败态),WPF 对 null ToolTip 不显示提示框。
    /// </summary>
    [ObservableProperty]
    private string? _actualDiskAttributionStatusDetailText;

    /// <summary>
    /// 是否显示高级精准定位状态面板(包括错误信息)。
    /// 修复:原面板仅在 IsActualDiskAttributionRunning=true 时可见,导致启动失败/连接失败时
    /// 错误信息被折叠隐藏,用户无法看到任何反馈。现改为:禁用时隐藏,启用/错误/运行时均可见。
    /// </summary>
    [ObservableProperty]
    private bool _showAttributionStatus;

    /// <summary>SMART 只读采集是否正在运行(供 UI 判断是否显示 SMART 状态)。</summary>
    [ObservableProperty]
    private bool _isSmartRunning;

    /// <summary>SMART 状态文本(供 UI 显示运行/未启用/失败状态)。Phase 1 仅诊断状态行。</summary>
    [ObservableProperty]
    private string _smartStatusText = L.Get("Smart.Status.Disabled");

    /// <summary>是否显示 SMART 状态面板(禁用时隐藏,启用/错误/运行时可见)。</summary>
    [ObservableProperty]
    private bool _showSmartStatus;

    /// <summary>
    /// SQLite 历史存储，供历史页查询及异常事件写入，线程安全（内部加锁）。
    /// 旧事件 JSON 迁移读取与抑制规则存储由独立的 _anomalyHistoryStore 负责。
    /// </summary>
    public HistoryStore HistoryStore => _historyStore;

    public MainViewModel(string? historyBaseDirectory = null)
    {
        _dispatch = action =>
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                action();
                return;
            }
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                // Dispatcher 已关闭:丢弃无意义的 UI 合并,避免访问已停止的调度队列。
                return;
            }
            if (dispatcher.CheckAccess())
            {
                action();
                return;
            }
            try
            {
                dispatcher.BeginInvoke(action);
            }
            catch (InvalidOperationException) { /* Dispatcher 已关闭/不可用,丢弃 UI 合并 */ }
            catch (TaskCanceledException) { /* Dispatcher 关闭中取消 */ }
        };

        // historyBaseDirectory 为空时退回 %AppData%\DiskIoStats(生产默认);测试传入临时目录隔离 SQLite 文件。
        _historyStore = new HistoryStore(historyBaseDirectory);
        HistoryWriteErrorText = _historyStore.LastWriteWarning;
        ProcessList.ApplicationRuleRequested += OnProcessApplicationRuleRequested;
        ProcessList.ViewAnomalyEventsRequested += OnProcessViewAnomalyEventsRequested;
        ProcessList.IgnoreApplicationRequested += OnProcessIgnoreApplicationRequested;
        ProcessList.ColumnVisibilityPreferenceChanged += (_, _) => ApplyActualDriveColumnVisibility();

        // P2:用户切换选中应用时立即刷新文件级归因(右侧详情面板"实际读写文件")。
        // 根因:UpdateSelectedProcessActualFiles 原本只在采样 tick 末尾调用(最多 5 秒延迟),
        // 用户切换应用时文件列表不会立即刷新,体验上表现为"文件路径不显示"。
        // 订阅 PropertyChanged 在 SelectedProcess 变化时立即触发,从 ActualDriveSamples 现有数据刷新。
        ProcessList.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(ProcessListViewModel.SelectedProcess))
            {
                UpdateSelectedProcessActualFiles();
            }
            else if (e.PropertyName == nameof(ProcessListViewModel.RankingFocus))
            {
                PersistRankingFocusIfChanged();
            }
        };

        // 开启新会话:补全上次未正常关闭的会话 ended_at,并插入本次会话。
        // 失败不阻断启动(数据库异常时仅影响"上次运行回看"功能)。
        try
        {
            _currentSessionId = _historyStore.BeginSession();
            // 检查是否存在可回看的上次会话(已结束),控制概览页"查看"按钮启用状态
            HasLastSession = _historyStore.GetLastFinishedSession() is not null;
        }
        catch { /* 忽略:会话埋点失败不影响监控主流程 */ }

        // 采样随构造后的定时器立即开始(启动路径不经过 Start()),分钟窗口起点也必须在此刻起算;
        // 否则会话第一行的标签会退化成"第一个 tick 所在分钟",把启动到分钟边界之间的字节记到下一分钟。
        _lastMinuteSnapshotAt = DateTime.Now;

        // P0-2 修复:AnomalyEvents 异步填充后触发筛选重评估,避免跳转筛选时集合未就绪导致筛选为空。
        AnomalyEvents.CollectionChanged += (_, _) => RefreshAnomalyFilter();

        // Subscribe to Disks collection changed and initialize AnomalyDiskFilterOptions
        _disks.CollectionChanged += OnDisksCollectionChanged;
        RefreshAnomalyDiskFilterOptions();
    }

    /// <summary>
    /// 进程采集周期(秒),独立于磁盘采集(默认 5,来自配置,View 据此设置进程 timer 间隔)。
    /// </summary>
    public int ProcessSampleIntervalSeconds { get; private set; } = 5;

    /// <summary>SMART 轮询间隔(秒),供 MainWindow 配置 _smartTimer。取自 SmartSettings.PollIntervalSeconds。</summary>
    public int SmartPollIntervalSeconds => _settings.Smart.PollIntervalSeconds;

    /// <summary>
    /// 是否启用进程 I/O 排行榜采集。
    /// </summary>
    public bool ProcessCollectionEnabled { get; private set; } = true;

    /// <summary>SMART 只读采集是否启用(取自 SmartSettings.Enabled)。供 MainWindow 判断是否启停 _smartTimer。</summary>
    public bool IsSmartEnabled => _settings.Smart.Enabled;

    /// <summary>ETW 高级精准定位是否启用(取自 _etwAttributorLastEnabled)。attribution timer 无条件启动,
    /// SMART-only 空 tick 由 RefreshActualDiskAttributionAsync 入口保护短路,本属性保留供诊断/外部检查。</summary>
    public bool IsEtwAttributionEnabled => _etwAttributorLastEnabled;

    /// <summary>
    /// P1-1/WP4:首个有效磁盘样本是否已收到。应用启动、暂停后恢复、采样重新配置后置为 false;
    /// 在 ApplySamples 收到首个非空样本后置为 true。用于控制顶部状态灯和状态文案。
    /// 避免零速率但有效采样被永远判为未就绪(count>0 即有效,与速率无关)。
    /// </summary>
    private volatile bool _hasReceivedValidDiskSample;

    /// <summary>测试/外部可读的监控就绪标志。</summary>
    public bool HasReceivedValidDiskSample => _hasReceivedValidDiskSample;

    /// <summary>WP4:重置监控就绪状态(暂停恢复、采样周期变更时调用)。</summary>
    internal void ResetMonitoringReadyState()
    {
        _hasReceivedValidDiskSample = false;
        RefreshOverviewProperties();
    }

    [ObservableProperty]
    private string _statusText = L.Get("Status.Initializing");

    /// <summary>
    /// 持久化警告文本(独立于 StatusText,不被 Refresh 覆盖)。
    /// 用于启动时配置加载失败、采集器不可用等需要持续可见的提示;
    /// null 时表示无警告,UI 应回退显示 StatusText。
    /// </summary>
    [ObservableProperty]
    private string? _persistentWarningText;

    /// <summary>
    /// CSV 写入状态文本(供状态栏展示)。null/空 表示正常,非空表示当前故障原因。
    /// 由采样循环根据 CsvExporter.IsHealthy + LastFailureMessage 同步。
    /// </summary>
    [ObservableProperty]
    private string? _csvWriteStatusText;

    /// <summary>
    /// 磁盘采集器错误文本(供状态栏持久展示)。
    /// null 表示采集器正常;非空表示创建失败,UI 持续显示直到下次成功 AttachCollector。
    /// </summary>
    [ObservableProperty]
    private string? _diskCollectorErrorText;

    /// <summary>历史库写入失败提示。null 表示正常;由 HistoryStore.LastWriteWarning 同步到状态栏。</summary>
    [ObservableProperty]
    private string? _historyWriteErrorText;

    /// <summary>
    /// 顶部状态栏"监控已运行"文本(如"监控已运行 · 1:12:23"),随每次采样刷新。
    /// </summary>
    [ObservableProperty]
    private string _appRunningTimeText = L.Format("Status.RunningTime", "0:00:00");

    /// <summary>
    /// 显式暂停状态,替代 MonitorStatusText 对中文字符串的包含判断。
    /// TrayHost 订阅 PausedStateChanged 以同步托盘菜单文本。
    /// </summary>
    public bool IsPaused { get; private set; }

    /// <summary>重置成功短暂反馈(需求10):Reset 后约 800ms 内为 true,按钮显示"已重置",随后恢复。</summary>
    [ObservableProperty]
    private bool _isResetFlash;

    /// <summary>P2复审:复用单一重置反馈 timer,避免连续重置时多个 timer 互相提前清除反馈。</summary>
    private System.Windows.Threading.DispatcherTimer? _resetFlashTimer;

    /// <summary>重置按钮显示文本:反馈期间显示"已重置",否则"重置"。</summary>
    public string ResetButtonText => IsResetFlash ? L.Get("Status.ResetDone") : L.Get("Status.Reset");

    /// <summary>暂停/恢复状态变更时触发,TrayHost 订阅以同步菜单文本。</summary>
    public event EventHandler<bool>? PausedStateChanged;

    public event EventHandler? TrayStatusTextChanged;

    public string TrayStatusText { get; private set; } = TrayTopWriterText.Format(false, null, 0);

    private readonly TimeSlotBaseline _timeSlotBaseline = new();
    private readonly AnomalyRateWindow _anomalyRateWindow = new();

    /// <summary>关闭窗口时最小化到托盘(配置驱动)。</summary>
    public bool CloseToTrayEnabled => _settings.CloseToTrayEnabled;

    /// <summary>首次"关闭即最小化到托盘"提示是否已展示(供主窗口决定是否弹窗)。</summary>
    public bool CloseToTrayHintShown => _settings.CloseToTrayHintShown;

    /// <summary>启动后最小化到托盘(配置驱动)。</summary>
    public bool MinimizeToTrayOnStartup => _settings.MinimizeToTrayOnStartup;

    /// <summary>异常时弹出托盘气泡通知(配置驱动)。TrayHost 在 ShowBalloonTip 前检查。</summary>
    public bool NotifyByTrayBalloon => _settings.NotifyByTrayBalloon;

    public string MonitorStatusText
    {
        get
        {
            if (IsPaused)
            {
                return StatusText;
            }

            if (!ProcessCollectionEnabled)
            {
                return L.Format("Status.DataUpdatedAt", DateTime.Now.ToString("HH:mm:ss"));
            }

            return StatusText;
        }
    }

    public string OverviewActiveAnomalyText => HasActiveAnomalies
        ? L.Plural(
            "Overview.Anomaly.Active.Singular",
            "Overview.Anomaly.Active.Plural",
            ActiveAnomalyCount,
            ActiveAnomalyCount)
        : L.Get("Overview.Anomaly.None");

    /// <summary>
    /// 当前活跃异常事件数(直接查 _anomalyHistory,与 HasActiveAnomalies 同源),
    /// 避免此前经 AnomalyEvents VM 字符串快照统计导致的计数不同步。
    /// </summary>
    private int ActiveAnomalyCount => _anomalyHistory.Count(e => e.Status == AnomalyStatus.Active);

    /// <summary>
    /// 当前有有效样本（非缺测/预热）的最高速设备;名称与速率分开绑定,
    /// 窄窗口下只截断名称,不挤掉速率和单位。
    /// </summary>
    private PhysicalDiskViewModel? FindHighestPhysical(bool write)
    {
        PhysicalDiskViewModel? best = null;
        long bestRate = -1;
        foreach (var disk in PhysicalDisks)
        {
            if (!disk.IsStatusNormal) continue;
            var rate = write ? disk.WriteBytesPerSec : disk.ReadBytesPerSec;
            if (rate > bestRate)
            {
                bestRate = rate;
                best = disk;
            }
        }
        return best;
    }

    public string OverviewHighestWriteName => FindHighestPhysical(write: true)?.DriveTitleText ?? L.Get("Overview.Highest.NoSample");

    public string OverviewHighestWriteRateText => FindHighestPhysical(write: true)?.WriteSpeedText ?? "—";

    public string OverviewHighestReadName => FindHighestPhysical(write: false)?.DriveTitleText ?? L.Get("Overview.Highest.NoSample");

    public string OverviewHighestReadRateText => FindHighestPhysical(write: false)?.ReadSpeedText ?? "—";

    public string OverviewLogText => _settings.CsvExportEnabled
        ? L.Format("Overview.Log.CsvOn", _settings.CsvFlushInterval)
        : L.Get("Overview.Log.CsvOff");

    public string DiskSummaryOnlineText
    {
        get
        {
            var count = PhysicalDisks.Count;
            return L.Plural("Disk.Summary.Count.Singular", "Disk.Summary.Count.Plural", count, count);
        }
    }

    /// <summary>设备卡数量只在身份/清单可确认时用于主统计;缺测按"本轮无有效差分"计数。</summary>
    public string DiskSummaryAlertText
    {
        get
        {
            var count = PhysicalDisks.Count(d => !d.IsStatusNormal);
            return L.Plural("Disk.Summary.Count.Singular", "Disk.Summary.Count.Plural", count, count);
        }
    }

    public string DiskHighestWriteName => FindHighestPhysical(write: true)?.DriveTitleText ?? L.Get("Disk.Highest.NoSample");

    public string DiskHighestWriteSpeed => FindHighestPhysical(write: true)?.WriteSpeedText ?? "—";

    public string DiskHighestReadName => FindHighestPhysical(write: false)?.DriveTitleText ?? L.Get("Disk.Highest.NoSample");

    public string DiskHighestReadSpeed => FindHighestPhysical(write: false)?.ReadSpeedText ?? "—";

    /// <summary>有设备卡但没有一块本轮拿到有效差分时,合计显示"缺测"而不是实测 0 B/s。</summary>
    private bool HasLivePhysicalSpeed =>
        PhysicalDisks.Any(d => d.IsStatusNormal);

    private string FormatPhysicalTotalSpeed(Func<PhysicalDiskViewModel, long> selector) =>
        PhysicalDisks.Count == 0
            ? "—"
            : HasLivePhysicalSpeed
                ? FormatHelper.FormatBytesPerSecond(PhysicalDisks.Sum(selector))
                : L.Get("Disk.Total.Missing");

    public string DiskTotalWriteSpeedText => FormatPhysicalTotalSpeed(d => d.WriteBytesPerSec);

    public string DiskTotalReadSpeedText => FormatPhysicalTotalSpeed(d => d.ReadBytesPerSec);

    public string DiskTotalSpeedText => FormatPhysicalTotalSpeed(d => d.TotalBytesPerSec);

    public string DiskDataUpdatedText => DateTime.Now.ToString("HH:mm:ss");

    /// <summary>
    /// 顶部状态栏摘要文案(不含状态灯):状态描述 + 磁盘数。
    /// WP4:未收到首个有效磁盘样本时显示灰色"正在检测磁盘活动…",不提前显示绿灯"监控正常"。
    /// </summary>
    public string GlobalStatusSummaryText
    {
        get
        {
            // F-05:暂停状态优先。此前暂停后仍显示"监控正常",与实际(采集已停、累计冻结)矛盾,
            // 且与托盘菜单"继续监控"互相打架。
            if (IsPaused)
            {
                return L.Get("Status.Global.Paused");
            }

            if (!IsMonitoringReady)
            {
                return L.Get("Status.Global.Detecting");
            }

            var status = HasActiveAnomalies
                ? L.Plural(
                    "Status.Global.Anomaly.Singular",
                    "Status.Global.Anomaly.Plural",
                    ActiveAnomalyCount,
                    ActiveAnomalyCount)
                : HasAlerts ? L.Get("Status.Global.Alert") : L.Get("Status.Global.Normal");
            return L.Plural(
                "Status.Global.Summary.Singular",
                "Status.Global.Summary.Plural",
                PhysicalDisks.Count,
                status,
                PhysicalDisks.Count);
        }
    }

    /// <summary>
    /// 状态栏右侧持续警告文案(A2/B14):聚合 PersistentWarningText、DiskCollectorErrorText、
    /// HistoryWriteErrorText、CsvWriteStatusText,按优先级取第一个非空值。null 时 UI 隐藏该 TextBlock。
    /// 任一源变更时通过 OnPropertyChanged 触发刷新(见各属性 setter 后调用 RefreshStatusWarning)。
    /// </summary>
    public string? StatusWarningText
    {
        get
        {
            if (!string.IsNullOrEmpty(PersistentWarningText)) return PersistentWarningText;
            if (!string.IsNullOrEmpty(DiskCollectorErrorText)) return DiskCollectorErrorText;
            if (!string.IsNullOrEmpty(HistoryWriteErrorText)) return HistoryWriteErrorText;
            return CsvWriteStatusText;
        }
    }

    /// <summary>聚合警告属性变更通知(供三源 setter 调用)。</summary>
    private void RefreshStatusWarning() => OnPropertyChanged(nameof(StatusWarningText));

    /// <summary>
    /// WP4:异常通知状态栏文本(NOT 采集/配置/CSV 错误,独立分层不互相覆盖)。
    /// NotifyInStatusBar 开启时,由 UpdateAnomalies 设置最新异常摘要;null 时 UI 隐藏。
    /// </summary>
    [ObservableProperty]
    private string? _anomalyStatusBarText;

    /// <summary>
    /// WP4:独立瞬时通知文本(如首次关闭到托盘的回退提示)。
    /// 不覆盖 AnomalyStatusBarText/StatusWarningText。由 DispatcherTimer 在到期后清空。
    /// null 时 UI 隐藏。
    /// </summary>
    [ObservableProperty]
    private string? _transientNoticeText;

    /// <summary>
    /// WP4:设置相关通知文本(如主题应用失败安全提示)。
    /// 独立于 TransientNoticeText/StatusWarningText,不被采样循环覆盖。
    /// null 时 UI 隐藏。
    /// </summary>
    [ObservableProperty]
    private string? _settingsNoticeText;

    private System.Windows.Threading.DispatcherTimer? _transientNoticeTimer;

    /// <summary>
    /// WP4:显示瞬时非模态提示文本,到期后自动清空。
    /// 使用单个可复用的 DispatcherTimer,由 VM 生命周期管理(Dispose 时释放)。
    /// </summary>
    internal void ShowTransientNotice(string text, TimeSpan duration)
    {
        TransientNoticeText = text;
        if (_transientNoticeTimer is null)
        {
            _transientNoticeTimer = new System.Windows.Threading.DispatcherTimer();
            _transientNoticeTimer.Tick += (_, _) =>
            {
                _transientNoticeTimer.Stop();
                TransientNoticeText = null;
            };
        }
        _transientNoticeTimer.Stop();
        _transientNoticeTimer.Interval = duration;
        _transientNoticeTimer.Start();
    }

    /// <summary>
    /// M-24:监控就绪判定——逻辑卷有效样本或物理盘清单任一就绪即视为已就绪,
    /// 避免逻辑卷采集失败但物理盘正常时状态灯与摘要长期停留在未就绪灰态。
    /// </summary>
    private bool IsMonitoringReady => _hasReceivedValidDiskSample || PhysicalDisks.Count > 0;

    /// <summary>顶部状态灯语义状态:暂停/未就绪灰色、正常绿、有风险黄、异常红。XAML DataTrigger 通过 x:Static 映射主题 Brush。
    /// F-05:暂停时不得显示绿灯"监控正常",与 GlobalStatusSummaryText 的暂停分支保持一致。</summary>
    public MonitoringStatusLightState StatusLightState => IsPaused || !IsMonitoringReady
        ? MonitoringStatusLightState.Unready
        : HasActiveAnomalies
        ? MonitoringStatusLightState.Alert
        : HasAlerts ? MonitoringStatusLightState.Caution : MonitoringStatusLightState.Normal;

    /// <summary>当前状态卡主文案。</summary>
    public string OverviewCurrentStateText => HasActiveAnomalies
        ? L.Plural(
            "Overview.State.Anomaly.Singular",
            "Overview.State.Anomaly.Plural",
            ActiveAnomalyCount,
            ActiveAnomalyCount)
        : HasAlerts ? L.Get("Overview.State.Alert") : L.Get("Overview.State.Normal");

    /// <summary>当前状态卡副标题。</summary>
    public string OverviewCurrentStateSubtitle => HasActiveAnomalies
        ? L.Get("Overview.State.Subtitle.Anomaly")
        : HasAlerts ? L.Get("Overview.State.Subtitle.Alert") : L.Get("Overview.State.Subtitle.Normal");

    /// <summary>活跃应用卡:当前 IO 最高的应用名。</summary>
    public string OverviewTopAppName
    {
        get
        {
            var p = ProcessList.OverviewProcesses.FirstOrDefault();
            return p is null ? L.Get("Overview.TopApp.NoData") : p.ProcessName;
        }
    }

    /// <summary>活跃应用卡:当前 IO 最高应用的写入速度文本。</summary>
    public string OverviewTopAppSpeed
    {
        get
        {
            var p = ProcessList.OverviewProcesses.FirstOrDefault();
            return p is null ? "-" : FormatHelper.FormatBytesPerSecond(p.WriteBytesPerSec);
        }
    }

    /// <summary>活跃应用卡:速度行(方向 + 数值),整句本地化,避免 XAML 用 StringFormat 拼中文。</summary>
    public string OverviewTopAppSpeedLineText => L.Format("Overview.Card.WriteLine", OverviewTopAppSpeed);

    /// <summary>概览"磁盘状态"标题旁的物理盘数量标签(含括号,单复数)。</summary>
    public string PhysicalDiskCountLabelText
    {
        get
        {
            var count = PhysicalDisks.Count;
            return L.Plural(
                "Overview.Disks.CountLabel.Singular",
                "Overview.Disks.CountLabel.Plural",
                count,
                count);
        }
    }

    /// <summary>活跃应用卡:当前 IO 最高应用的真实图标(从 exe 提取)。</summary>
    public ImageSource? OverviewTopAppIcon => AppIconCache.GetIcon(ProcessList.OverviewProcesses.FirstOrDefault()?.ExecutablePath);

    public string GlobalStatusTitle => HasActiveAnomalies
        ? L.Plural(
            "Overview.GlobalTitle.Anomaly.Singular",
            "Overview.GlobalTitle.Anomaly.Plural",
            ActiveAnomalyCount,
            ActiveAnomalyCount)
        : HasAlerts ? L.Get("Overview.State.Alert") : L.Get("Overview.State.Normal");

    public string GlobalStatusDescription => HasActiveAnomalies
        ? AnomalySummaryText
        : HasAlerts && ActiveAlerts.Count > 0
            ? ActiveAlerts[0]
            : L.Get("Overview.GlobalDescription.NoActivity");

    /// <summary>
    /// 概览状态卡在无 Active 异常事件时的正文。
    /// BH-002:须尊重 HasAlerts,避免标题「偏高」与正文「系统运行稳定」并存。
    /// </summary>
    public string OverviewAnomalyEmptyBodyText => HasAlerts
        ? L.Get("Overview.AnomalyEmptyBody.Alert")
        : L.Get("Overview.AnomalyEmptyBody.Normal");

    /// <summary>概览快捷处理目标:优先匹配当前轮播嫌疑所属 Active 事件,否则取最近 Active。</summary>
    public AnomalyEventItemViewModel? ResolveOverviewAnomalyTarget()
    {
        var active = AnomalyEvents.Where(a => a.Status == AnomalyStatus.Active).ToList();
        if (active.Count == 0) return null;

        var suspect = CurrentAnomalySuspect;
        if (suspect is not null && !string.IsNullOrWhiteSpace(suspect.ProcessName))
        {
            var match = active.FirstOrDefault(a =>
                a.HasSuspectedProcesses &&
                a.SuspectedProcesses.Any(s =>
                    string.Equals(s.ProcessName, suspect.ProcessName, StringComparison.OrdinalIgnoreCase)));
            if (match is not null) return match;
        }

        return active[0];
    }

    /// <summary>
    /// 概览嫌疑区 caveat:未开 ETW 时进程 I/O 含网络/管道,避免用户把「疑似应用」当成目标盘归属。
    /// </summary>
    public string? OverviewSuspectCaveatText =>
        HasActiveAnomalies && !IsActualDiskAttributionRunning
            ? L.Get("Overview.SuspectCaveat")
            : null;

    public bool HasOverviewSuspectCaveat => !string.IsNullOrEmpty(OverviewSuspectCaveatText);
    [ObservableProperty]
    private ObservableCollection<int> _sampleIntervalOptions = new(new[] { 1, 5, 10, 30 });

    [ObservableProperty]
    private int _selectedSampleInterval = 1;

    /// <summary>应用排行采样周期可选项(与磁盘采样解耦,白名单 {5,10,30,60})。</summary>
    [ObservableProperty]
    private ObservableCollection<int> _processSampleIntervalOptions = new(new[] { 5, 10, 30, 60 });

    /// <summary>当前应用排行采样周期(秒),顶部 ComboBox 双向绑定。变更后写设置并重启进程 timer。</summary>
    [ObservableProperty]
    private int _selectedProcessSampleInterval = 5;

    /// <summary>顶部异常提示文案列表(每条对应一个活跃告警)。绑定到顶部提示区。</summary>
    [ObservableProperty]
    private ObservableCollection<string> _activeAlerts = new();

    /// <summary>当前是否存在活跃告警(用于切换提示区颜色与可见性)。</summary>
    [ObservableProperty]
    private bool _hasAlerts;

    [ObservableProperty]
    private ObservableCollection<AnomalyEventItemViewModel> _anomalyEvents = new();

    /// <summary>
    /// 异常事件页右侧详情抽屉当前选中的事件(null 时抽屉关闭)。
    /// 点击表格行时设置,点击抽屉关闭按钮时置 null。
    /// </summary>
    [ObservableProperty]
    private AnomalyEventItemViewModel? _selectedAnomalyEvent;

    /// <summary>
    /// 当前活跃异常的疑似应用(概览页"当前异常"卡片的"疑似应用"区绑定)。从所有 Active 事件的
    /// SuspectedProcesses 聚合,按总读写速度降序取 Top5。无活跃异常时集合为空。
    /// 此前该区域误绑 OverviewProcesses(通用 Top5,现仍被"最近高 IO 应用"卡片使用),
    /// 导致异常归因到正常应用;改为本集合后只显示真实嫌疑进程。
    /// </summary>
    [ObservableProperty]
    private ObservableCollection<AnomalySuspect> _activeAnomalySuspects = new();

    /// <summary>
    /// 异常疑似应用轮播当前索引(概览"当前异常"卡片拨盘式展示)。
    /// 每 3 秒自增并回绕;仅在 ActiveAnomalySuspects.Count > 1 时计时器运行。
    /// </summary>
    [ObservableProperty]
    private int _currentAnomalyIndex;

    /// <summary>
    /// 异常疑似应用轮播计时器。每 3 秒推进 CurrentAnomalyIndex,
    /// 仅在存在多个嫌疑应用时启动,无活跃异常或单一嫌疑时停止。
    /// </summary>
    private DispatcherTimer? _anomalyCarouselTimer;

    /// <summary>
    /// 上一次刷新时的嫌疑应用签名(进程名拼接),用于判断列表内容是否变化。
    /// 仅在内容变化时重置 CurrentAnomalyIndex,避免每次采样都重置导致轮播失效。
    /// </summary>
    private string _lastSuspectSignature = string.Empty;

    /// <summary>
    /// 轮播中央展示的嫌疑应用(拨盘中心,大字高亮)。无活跃异常时为 null。
    /// </summary>
    public AnomalySuspect? CurrentAnomalySuspect =>
        ActiveAnomalySuspects.Count > 0 ? ActiveAnomalySuspects[CurrentAnomalyIndex] : null;

    /// <summary>
    /// 轮播上方(上一个)嫌疑应用,模糊小字展示。少于 2 项时为 null(隐藏上下行)。
    /// </summary>
    public AnomalySuspect? PreviousAnomalySuspect
    {
        get
        {
            if (ActiveAnomalySuspects.Count < 2) return null;
            var idx = CurrentAnomalyIndex - 1;
            if (idx < 0) idx = ActiveAnomalySuspects.Count - 1;
            return ActiveAnomalySuspects[idx];
        }
    }

    /// <summary>
    /// 轮播下方(下一个)嫌疑应用,模糊小字展示。少于 2 项时为 null。
    /// </summary>
    public AnomalySuspect? NextAnomalySuspect
    {
        get
        {
            if (ActiveAnomalySuspects.Count < 2) return null;
            var idx = CurrentAnomalyIndex + 1;
            if (idx >= ActiveAnomalySuspects.Count) idx = 0;
            return ActiveAnomalySuspects[idx];
        }
    }

    /// <summary>是否存在多个嫌疑应用(决定轮播上下行与位置指示是否显示)。</summary>
    public bool HasMultipleAnomalySuspects => ActiveAnomalySuspects.Count > 1;

    /// <summary>轮播位置文本(如 "1 / 3"),仅多项时展示。</summary>
    public string AnomalyCarouselPositionText =>
        ActiveAnomalySuspects.Count > 1
            ? $"{CurrentAnomalyIndex + 1} / {ActiveAnomalySuspects.Count}"
            : string.Empty;

    /// <summary>异常事件页的磁盘筛选。WP7-R2:默认"全部"与下拉 options 对齐，修复筛选器显示空白。</summary>
    [ObservableProperty]
    private string _anomalyDiskFilter = AnomalyDiskFilterKeys.All;

    /// <summary>异常事件页签选中项:<see cref="AnomalyTabKeys"/> 定义的稳定 Key。</summary>
    [ObservableProperty]
    private string _selectedAnomalyTab = AnomalyTabKeys.Active;

    /// <summary>当前异常页签计数(Active 状态)。</summary>
    public int ActiveTabCount => _anomalyHistory.Count(e => e.Status == AnomalyStatus.Active);

    /// <summary>历史事件页签计数(Recovered + Acknowledged)。</summary>
    public int HistoryTabCount => _anomalyHistory.Count(e => e.Status is AnomalyStatus.Recovered or AnomalyStatus.Acknowledged);

    /// <summary>已忽略页签计数(Ignored + Trusted)。</summary>
    public int IgnoredTabCount => _anomalyHistory.Count(e => e.Status is AnomalyStatus.Ignored or AnomalyStatus.Trusted);

    /// <summary>统计卡:当前异常数(Active 状态)。</summary>
    public int StatsActiveCount => _anomalyHistory.Count(e => e.Status == AnomalyStatus.Active);

    /// <summary>统计卡:今日事件数(今日开始的所有事件)。</summary>
    public int StatsTodayCount => _anomalyHistory.Count(e => e.StartedAt >= DateTime.Today);

    /// <summary>统计卡:已恢复数(Recovered 状态)。</summary>
    public int StatsRecoveredCount => _anomalyHistory.Count(e => e.Status == AnomalyStatus.Recovered);

    /// <summary>统计卡:未确认数(Active + Recovered,未经用户确认/忽略/信任的事件)。</summary>
    public int StatsUnacknowledgedCount => _anomalyHistory.Count(e => e.Status is AnomalyStatus.Active or AnomalyStatus.Recovered);

    /// <summary>统计卡:已忽略数(Ignored + Trusted)。</summary>
    public int StatsIgnoredCount => _anomalyHistory.Count(e => e.Status is AnomalyStatus.Ignored or AnomalyStatus.Trusted);

    /// <summary>筛选栏:时间范围(<see cref="AnomalyTimeFilterKeys"/>)。默认最近 24 小时。</summary>
    [ObservableProperty]
    private string _anomalyTimeFilter = AnomalyTimeFilterKeys.Last24Hours;

    /// <summary>筛选栏:事件对象(<see cref="AnomalyObjectFilterKeys"/>)。</summary>
    [ObservableProperty]
    private string _anomalyObjectFilter = AnomalyObjectFilterKeys.All;

    /// <summary>筛选栏:方向(<see cref="AnomalyDirectionFilterKeys"/>)。</summary>
    [ObservableProperty]
    private string _anomalyDirectionFilter = AnomalyDirectionFilterKeys.All;

    /// <summary>筛选栏:状态(<see cref="AnomalyStatusFilterKeys"/>)。</summary>
    [ObservableProperty]
    private string _anomalyStatusFilter = AnomalyStatusFilterKeys.All;

    /// <summary>筛选栏:级别(<see cref="AnomalySeverityFilterKeys"/>)。</summary>
    [ObservableProperty]
    private string _anomalyTypeFilter = AnomalySeverityFilterKeys.All;

    /// <summary>筛选栏:搜索文本(匹配磁盘ID/事件对象/主嫌疑应用名)。</summary>
    [ObservableProperty]
    private string _anomalySearchText = string.Empty;

    public ObservableCollection<LocalizedOption> AnomalyTimeFilterOptions { get; } = new(new[]
    {
        new LocalizedOption(AnomalyTimeFilterKeys.All, L.Get("Filter.All")),
        new LocalizedOption(AnomalyTimeFilterKeys.Today, L.Get("Common.Range.Today")),
        new LocalizedOption(AnomalyTimeFilterKeys.Last24Hours, L.Get("Filter.Time.Last24Hours")),
        new LocalizedOption(AnomalyTimeFilterKeys.Last7Days, L.Get("Filter.Time.Last7Days"))
    });

    public ObservableCollection<LocalizedOption> AnomalyObjectFilterOptions { get; } = new(new[]
    {
        new LocalizedOption(AnomalyObjectFilterKeys.All, L.Get("Filter.All")),
        new LocalizedOption(AnomalyObjectFilterKeys.Disk, L.Get("Filter.Object.Disk")),
        new LocalizedOption(AnomalyObjectFilterKeys.Application, L.Get("Filter.Object.Application"))
    });

    public ObservableCollection<LocalizedOption> AnomalyDirectionFilterOptions { get; } = new(new[]
    {
        new LocalizedOption(AnomalyDirectionFilterKeys.All, L.Get("Filter.All")),
        new LocalizedOption(AnomalyDirectionFilterKeys.Write, L.Get("Common.Write")),
        new LocalizedOption(AnomalyDirectionFilterKeys.Read, L.Get("Common.Read"))
    });

    public ObservableCollection<LocalizedOption> AnomalyStatusFilterOptions { get; } = new(new[]
    {
        new LocalizedOption(AnomalyStatusFilterKeys.All, L.Get("Filter.All")),
        new LocalizedOption(AnomalyStatusFilterKeys.Active, L.Get("Anomaly.Status.Active")),
        new LocalizedOption(AnomalyStatusFilterKeys.Recovered, L.Get("Anomaly.Status.Recovered")),
        new LocalizedOption(AnomalyStatusFilterKeys.Acknowledged, L.Get("Anomaly.Status.Acknowledged")),
        new LocalizedOption(AnomalyStatusFilterKeys.Ignored, L.Get("Anomaly.Status.Ignored"))
    });

    public ObservableCollection<LocalizedOption> AnomalyTypeFilterOptions { get; } = new(new[]
    {
        new LocalizedOption(AnomalySeverityFilterKeys.All, L.Get("Filter.All")),
        new LocalizedOption(AnomalySeverityFilterKeys.Critical, L.Get("Anomaly.Severity.Critical")),
        new LocalizedOption(AnomalySeverityFilterKeys.Warning, L.Get("Anomaly.Severity.Warning")),
        new LocalizedOption(AnomalySeverityFilterKeys.Info, L.Get("Anomaly.Severity.Info"))
    });

    /// <summary>异常事件页磁盘筛选可选列表(首项"全部",其余来自当前磁盘集合)。</summary>
    public ObservableCollection<LocalizedOption> AnomalyDiskFilterOptions { get; } =
        new() { new LocalizedOption(AnomalyDiskFilterKeys.All, L.Get("Filter.All")) };

    /// <summary>筛选后的异常事件(按页签 + 磁盘筛选 + 筛选栏)。</summary>
    public IEnumerable<AnomalyEventItemViewModel> FilteredAnomalyEvents
    {
        get
        {
            var query = AnomalyEvents.AsEnumerable();

            query = SelectedAnomalyTab switch
            {
                AnomalyTabKeys.Active => query.Where(e => e.Status == AnomalyStatus.Active),
                AnomalyTabKeys.History => query.Where(e => e.Status is AnomalyStatus.Recovered or AnomalyStatus.Acknowledged),
                AnomalyTabKeys.Ignored => query.Where(e => e.Status is AnomalyStatus.Ignored or AnomalyStatus.Trusted),
                _ => query
            };

            if (!string.IsNullOrEmpty(AnomalyDiskFilter) && AnomalyDiskFilter.Trim() != AnomalyDiskFilterKeys.All)
            {
                var filter = AnomalyDiskFilter.Trim();
                query = query.Where(e =>
                    string.Equals(e.DiskId?.Trim(), filter, StringComparison.OrdinalIgnoreCase));
            }

            if (AnomalyTimeFilter != AnomalyTimeFilterKeys.All)
            {
                var cutoff = AnomalyTimeFilter switch
                {
                    AnomalyTimeFilterKeys.Today => DateTime.Today,
                    AnomalyTimeFilterKeys.Last24Hours => DateTime.Now.AddHours(-24),
                    AnomalyTimeFilterKeys.Last7Days => DateTime.Now.AddDays(-7),
                    _ => DateTime.MinValue
                };
                if (cutoff > DateTime.MinValue)
                    query = query.Where(e => e.StartedAt >= cutoff);
            }

            if (AnomalyObjectFilter == AnomalyObjectFilterKeys.Disk)
                query = query.Where(e => !e.IsApplicationEvent);
            else if (AnomalyObjectFilter == AnomalyObjectFilterKeys.Application)
                query = query.Where(e => e.IsApplicationEvent);

            // 方向筛选直接比对枚举,不再反查 DirectionText 文案;未知 Key 与旧实现一致返回空集。
            query = AnomalyDirectionFilter switch
            {
                AnomalyDirectionFilterKeys.All => query,
                AnomalyDirectionFilterKeys.Write => query.Where(e => e.Direction == AnomalyDirection.Write),
                AnomalyDirectionFilterKeys.Read => query.Where(e => e.Direction == AnomalyDirection.Read),
                _ => query.Where(_ => false)
            };

            if (AnomalyStatusFilter != AnomalyStatusFilterKeys.All)
            {
                query = AnomalyStatusFilter switch
                {
                    AnomalyStatusFilterKeys.Active => query.Where(e => e.Status == AnomalyStatus.Active),
                    AnomalyStatusFilterKeys.Recovered => query.Where(e => e.Status == AnomalyStatus.Recovered),
                    AnomalyStatusFilterKeys.Acknowledged => query.Where(e => e.Status == AnomalyStatus.Acknowledged),
                    AnomalyStatusFilterKeys.Ignored => query.Where(e => e.Status is AnomalyStatus.Ignored or AnomalyStatus.Trusted),
                    _ => query
                };
            }

            if (AnomalyTypeFilter != AnomalySeverityFilterKeys.All)
            {
                query = AnomalyTypeFilter switch
                {
                    AnomalySeverityFilterKeys.Critical => query.Where(e => e.Severity == AnomalySeverity.Critical),
                    AnomalySeverityFilterKeys.Warning => query.Where(e => e.Severity == AnomalySeverity.Warning),
                    AnomalySeverityFilterKeys.Info => query.Where(e => e.Severity == AnomalySeverity.Info),
                    _ => query
                };
            }

            if (!string.IsNullOrWhiteSpace(AnomalySearchText))
            {
                var search = AnomalySearchText.Trim();
                query = query.Where(e =>
                    e.DiskId.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    e.EventObjectText.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    e.PrimarySuspectText.Contains(search, StringComparison.OrdinalIgnoreCase));
            }

            return query;
        }
    }

    /// <summary>当前筛选结果是否非空(供事件页空状态绑定,与 FilteredAnomalyEvents 同步刷新)。</summary>
    public bool HasFilteredAnomalyEvents => FilteredAnomalyEvents.Any();

    /// <summary>异常事件页顶部简化监控状态栏文本(如"监控正常 · 3 个磁盘 · 已运行 12 分 5 秒")。</summary>
    public string AnomalyPageStatusBarText
    {
        get
        {
            var diskCount = Disks.Count;
            var elapsed = DateTime.Now - _appStartTime;
            var elapsedText = FormatElapsed(elapsed);
            var status = IsPaused ? L.Get("AnomalyPage.Status.Paused") : L.Get("AnomalyPage.Status.Normal");
            return L.Plural(
                "AnomalyPage.StatusBar.Singular",
                "AnomalyPage.StatusBar.Plural",
                diskCount,
                status,
                diskCount,
                elapsedText);
        }
    }

    /// <summary>刷新所有 Active 事件的持续时间文本(由 View 的 timer 每秒调用)。</summary>
    public void RefreshActiveAnomalyDurations()
    {
        foreach (var ev in AnomalyEvents)
        {
            if (ev.Status == AnomalyStatus.Active)
            {
                ev.RefreshDuration();
            }
        }
        OnPropertyChanged(nameof(AnomalyPageStatusBarText));
    }

    /// <summary>格式化运行时长(小时/分/秒),按当前语言渲染单位。</summary>
    private static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed.TotalHours >= 1)
            return L.Format("Common.Duration.HoursMinutes", (int)elapsed.TotalHours, elapsed.Minutes);
        if (elapsed.TotalMinutes >= 1)
            return L.Format("Common.Duration.MinutesSeconds", (int)elapsed.TotalMinutes, elapsed.Seconds);
        return L.Format("Common.Duration.Seconds", (int)elapsed.TotalSeconds);
    }

    /// <summary>设置磁盘筛选并刷新视图。</summary>
    public void SetAnomalyDiskFilter(string diskId)
    {
        AnomalyDiskFilter = diskId;
        RefreshAnomalyFilter();
    }

    /// <summary>从应用排行跳转到实时异常事件页时,按应用名搜索磁盘事件与应用事件。</summary>
    public void ShowAnomalyEventsForApp(string processName)
    {
        AnomalyObjectFilter = AnomalyObjectFilterKeys.All;
        AnomalySearchText = processName ?? string.Empty;
    }

    /// <summary>清除磁盘筛选。</summary>
    public void ClearAnomalyDiskFilter()
    {
        AnomalyDiskFilter = AnomalyDiskFilterKeys.All;
        RefreshAnomalyFilter();
    }

    /// <summary>切换页签时刷新筛选。</summary>
    partial void OnSelectedAnomalyTabChanged(string value)
    {
        RefreshAnomalyFilter();
    }

    partial void OnAnomalyTimeFilterChanged(string value) => RefreshAnomalyFilter();
    partial void OnAnomalyObjectFilterChanged(string value) => RefreshAnomalyFilter();
    partial void OnAnomalyDirectionFilterChanged(string value) => RefreshAnomalyFilter();
    partial void OnAnomalyStatusFilterChanged(string value) => RefreshAnomalyFilter();
    partial void OnAnomalyTypeFilterChanged(string value) => RefreshAnomalyFilter();
    partial void OnAnomalySearchTextChanged(string value) => RefreshAnomalyFilter();

    /// <summary>清除所有筛选条件(含磁盘筛选)。P0-3:统一清除,符合用户直觉。</summary>
    [RelayCommand]
    private void ClearAnomalyFilters()
    {
        AnomalyTimeFilter = AnomalyTimeFilterKeys.Last24Hours;
        AnomalyObjectFilter = AnomalyObjectFilterKeys.All;
        AnomalyDirectionFilter = AnomalyDirectionFilterKeys.All;
        AnomalyStatusFilter = AnomalyStatusFilterKeys.All;
        AnomalyTypeFilter = AnomalySeverityFilterKeys.All;
        AnomalySearchText = string.Empty;
        AnomalyDiskFilter = AnomalyDiskFilterKeys.All; // P0-3:一并清除磁盘筛选(WP7-R2:用"全部"哨兵而非 null,保持下拉可读)
    }

    /// <summary>
    /// 生成当前筛选结果(FilteredAnomalyEvents)的 CSV 字符串(含 UTF-8 BOM 前缀)。
    /// 列:时间/事件对象/异常类型/方向/严重程度/峰值/持续时间/累计数据量/状态/主嫌疑应用/额外应用数。
    /// 包含逗号、引号或换行的字段用双引号包裹并转义内部引号(RFC 4180)。
    /// </summary>
    public string GetAnomalyEventsCsv()
    {
        var sb = new StringBuilder();
        // UTF-8 BOM:确保 Excel 正确识别中文(Excel 默认 GBK,无 BOM 会乱码)
        sb.Append('\uFEFF');
        sb.AppendLine(L.Get("Anomaly.Export.CsvHeader"));
        foreach (var e in FilteredAnomalyEvents)
        {
            sb.AppendLine(string.Join(",",
                CsvEscape(e.StartedAtText),
                CsvEscape(e.EventObjectText),
                CsvEscape(e.TypeText),
                CsvEscape(e.DirectionText),
                CsvEscape(e.SeverityText),
                CsvEscape(e.PeakText),
                CsvEscape(e.DurationText),
                CsvEscape(e.TotalDataText),
                CsvEscape(e.StatusText),
                CsvEscape(e.PrimarySuspectText),
                e.AdditionalSuspectCount.ToString()));
        }
        return sb.ToString();
    }

    /// <summary>CSV 字段转义(RFC 4180):含逗号/引号/换行时用双引号包裹,内部引号双写。</summary>
    private static string CsvEscape(string? field)
    {
        if (string.IsNullOrEmpty(field))
        {
            return string.Empty;
        }
        if (field.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
        {
            return $"\"{field.Replace("\"", "\"\"")}\"";
        }
        return field;
    }

    /// <summary>刷新筛选相关属性的通知。</summary>
    private void RefreshAnomalyFilter()
    {
        OnPropertyChanged(nameof(FilteredAnomalyEvents));
        OnPropertyChanged(nameof(HasFilteredAnomalyEvents));
    }

    [ObservableProperty]
    private string _anomalySummaryText = L.Get("Anomaly.Summary.None");

    [ObservableProperty]
    private bool _hasActiveAnomalies;

    /// <summary>View 订阅以启动定时器并立即刷新一次。</summary>
    public event EventHandler? StartRequested;

    /// <summary>View 订阅以停止定时器(冻结采集)。</summary>
    public event EventHandler? PauseRequested;

    /// <summary>View 订阅以按新采样周期重启定时器并立即刷新一次。</summary>
    public event EventHandler? SampleIntervalChanged;

    /// <summary>View 订阅以打开设置窗口。</summary>
    public event EventHandler? SettingsRequested;

    /// <summary>View 订阅以打开设置窗口并定位到指定设置 Tab。</summary>
    public event EventHandler<int>? SettingsTabRequested;

    /// <summary>View 订阅以按最新进程采集设置重启或停止进程 timer。</summary>
    public event EventHandler? ProcessCollectionSettingsChanged;

    /// <summary>SMART 设置变更(Enabled/PollIntervalSeconds)时触发,供 MainWindow 重配 _smartTimer。</summary>
    public event EventHandler? SmartSettingsChanged;

    public event EventHandler<string>? AnomalyNotificationRequested;

    /// <summary>SMART 磨损告警通知请求(告警变化落库并 Commit 成功后派发)。TrayHost 订阅显示托盘气泡。
    /// 独立于 AnomalyNotificationRequested(后者耦合 ETW suspectsByDrive,不复用)。</summary>
    public event EventHandler<string>? SmartAlertRequested;

    public event EventHandler<ProcessItemViewModel>? ApplicationRuleRequested;

    /// <summary>从应用排行查看该应用的实时异常事件。MainWindow 订阅以切到异常事件页。</summary>
    public event EventHandler<ProcessItemViewModel>? ViewAnomalyEventsRequested;

    partial void OnStatusTextChanged(string value)
    {
        OnPropertyChanged(nameof(MonitorStatusText));
    }

    // A2/B14:三源警告任一变更时刷新聚合属性 StatusWarningText,驱动状态栏右侧警告 UI
    partial void OnPersistentWarningTextChanged(string? value) => RefreshStatusWarning();
    partial void OnDiskCollectorErrorTextChanged(string? value) => RefreshStatusWarning();
    partial void OnHistoryWriteErrorTextChanged(string? value) => RefreshStatusWarning();
    partial void OnCsvWriteStatusTextChanged(string? value) => RefreshStatusWarning();

    /// <summary>
    /// 轮播索引变更时同步刷新中央/上一个/下一个嫌疑应用及位置文本绑定。
    /// </summary>
    partial void OnCurrentAnomalyIndexChanged(int value)
    {
        OnPropertyChanged(nameof(CurrentAnomalySuspect));
        OnPropertyChanged(nameof(PreviousAnomalySuspect));
        OnPropertyChanged(nameof(NextAnomalySuspect));
        OnPropertyChanged(nameof(AnomalyCarouselPositionText));
    }

    public void AttachCollector(IDiskIoCollector collector)
    {
        _collector = collector;
    }

    /// <summary>
    /// 挂载进程采集器。采集器创建失败时由调用方捕获异常并调用 SetProcessCollectorError。
    /// </summary>
    public void AttachProcessCollector(IProcessIoCollector collector)
    {
        _processCollector = collector;
    }

    /// <summary>
    /// 进程采集器创建失败时设置错误状态(不影响磁盘采集主流程)。
    /// </summary>
    public void SetProcessCollectorError(string message)
    {
        ProcessList.SetError(L.Format("Status.ProcessCollectorUnavailable", message));
    }

    /// <summary>
    /// 触发一次进程采集。采集动作在后台线程执行(Task.Run),完成后切回 UI 线程更新排行榜。
    /// 后台线程读取避免阻塞 UI(spec 风险点对策:进程实例数多 + 多计数器 NextValue 有开销)。
    /// 单飞门:定时采样与手动刷新不会并发读取同一采集器;暂停期间手动刷新不采样。
    /// </summary>
    /// <param name="ct">外部取消令牌（如窗口关闭信号），默认不取消。</param>
    public async Task RefreshProcessesAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || IsPaused) return;
        if (Interlocked.CompareExchange(ref _processRefreshGate, 1, 0) != 0) return;
        try
        {
            await RefreshProcessesCoreAsync(ct);
        }
        finally
        {
            Interlocked.Exchange(ref _processRefreshGate, 0);
        }
    }

    private async Task RefreshProcessesCoreAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;

        if (!ProcessCollectionEnabled)
        {
            ProcessList.SetDisabled();
            // 关闭进程采集后 _accumulators 会被清空;分钟基线若保留,
            // 重新开启时新累计从 0 开始、旧基线仍在,首段增量会被夹成 0(少记)。
            _lastMinuteAccumulators.Clear();
            _appMinuteSpeedAggregators.Clear();
            Interlocked.Increment(ref _processSampleGeneration);
            _processCollector?.DiscardRateBaseline();
            return;
        }

        if (_processCollector is null)
        {
            return;
        }

        var collector = _processCollector;
        var generation = Volatile.Read(ref _processSampleGeneration);
        IReadOnlyList<ProcessIoSample>? samples = null;
        string? error = null;

        try
        {
            await RunTrackedBackground(() =>
            {
                try
                {
                    samples = collector.GetSamples();
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
            }, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_disposing || ct.IsCancellationRequested) return;
        // 采集期间发生暂停/重置/关闭采集:丢弃这批旧样本,不更新列表/累计器/分钟速度聚合器。
        // 同时清掉在途采样刚写回的原始基线,确保重开首帧只建立新基线。
        if (!ProcessCollectionEnabled || generation != Volatile.Read(ref _processSampleGeneration))
        {
            collector.DiscardRateBaseline();
            return;
        }

        // await 完成后回到 UI 线程(SynchronizationContext 自动调度),更新 ObservableCollection
        // 窗口关闭后 Dispatcher 可能不可用,捕获异常避免崩溃
        try
        {
            if (error is not null)
            {
                ProcessList.SetError(error);
            }
            else if (samples is not null)
            {
                lock (_processListUpdateGate)
                {
                    // 等锁期间可能发生暂停/重置/关闭采集,进门后再校验一次世代。
                    if (!ProcessCollectionEnabled || generation != Volatile.Read(ref _processSampleGeneration))
                    {
                        collector.DiscardRateBaseline();
                        return;
                    }
                    ProcessList.UpdateProcesses(samples, ProcessSampleIntervalSeconds);
                    UpdateAppMinuteSpeedAggregators(samples);
                    RefreshRankingSignals();
                }
            }
        }
        catch
        {
            // Dispatcher 已不可用,忽略本次更新
        }
    }

    /// <summary>排行页“刷新”:立即触发一次异步进程采样,复用单飞门与暂停状态。</summary>
    [RelayCommand]
    private async Task RefreshProcessesNowAsync()
    {
        await RefreshProcessesAsync();
    }

    /// <summary>
    /// 将本轮进程采样按应用名汇总后喂给分钟速度聚合器,供分钟行记录真实峰值/均值。
    /// 与 ProcessList 的分组口径一致:同名多实例合并;本轮无采样的应用不更新。
    /// </summary>
    private void UpdateAppMinuteSpeedAggregators(IReadOnlyList<ProcessIoSample> samples)
    {
        foreach (var group in samples.GroupBy(s => s.ProcessName, StringComparer.OrdinalIgnoreCase))
        {
            var readBps = group.Sum(s => s.ReadBytesPerSec);
            var writeBps = group.Sum(s => s.WriteBytesPerSec);
            if (!_appMinuteSpeedAggregators.TryGetValue(group.Key, out var agg))
            {
                agg = new DiskMinuteSpeedAggregator();
                _appMinuteSpeedAggregators[group.Key] = agg;
            }
            agg.Update(readBps, writeBps);
        }
    }

    /// <summary>
    /// 上一次分钟落盘(或采样窗口重新起算)的时刻,用于推导"本轮字节覆盖的窗口起点"。
    /// 暂停恢复 / 电源恢复时重置为恢复瞬间:暂停与睡眠期间不落盘,
    /// 沿用旧游标会把恢复后的字节记进恢复之前的那一分钟。
    /// </summary>
    private DateTime? _lastMinuteSnapshotAt;

    /// <summary>
    /// 本轮落盘行的标签 = 窗口**中点**所在的自然分钟,即"这一行的字节多数来自哪一分钟"。
    ///
    /// 不能用"当前时刻所在分钟"(会把刚结束那一分钟的字节记进下一行的标签),也不能用
    /// "当前时刻减一分钟"(暂停/Reset 的尾部落盘发生在分钟中间,减一分钟会把尾段字节
    /// 灌进上一分钟已闭合的行——upsert 是累加语义,导致上一分钟虚高、本分钟丢失)。
    ///
    /// 也不能用窗口起点的 floor():分钟落盘 tick 的相位会在边界两侧摆动,起点一旦滑到上一分钟内,
    /// 整行标签就系统性前移一分钟,而"标签严格递增"的兜底只会把前移不断累积、永不回正
    /// (2026-09-20 会话 2228 实测:墙钟 23:46:49 时最新标签已是 23:51,中间还出现无行分钟;
    /// 23:37:22 写入的 300 MB 被记到 23:39 行)。取中点不需要跨轮状态,相位摆回来标签就跟着摆回来。
    /// </summary>
    internal static DateTime ResolveRowMinuteStart(DateTime windowStartedAt, DateTime windowEndedAt)
    {
        var midpoint = windowStartedAt.AddMinutes((windowEndedAt - windowStartedAt).TotalMinutes / 2.0);
        return new DateTime(midpoint.Year, midpoint.Month, midpoint.Day, midpoint.Hour, midpoint.Minute, 0);
    }

    /// <summary>
    /// 短于此的窗口不落盘。紧贴边界早触发的 tick 会让定时器在最小间隔(250 ms)后再补一发,
    /// 那一发只含 0~1 个样本:写出来是一行伪分钟行(sample_count=1、均值/峰值按零点几秒算出虚高),
    /// 还白占一个分钟标签。这里直接不写、也不推进游标,把这点字节并入下一个窗口。
    /// 暂停 / Reset / 进程退出这类没有"下一次"的显式落盘用 force 绕过该规则,避免丢掉尾段。
    /// </summary>
    private static readonly TimeSpan MinRecordedMinuteWindow = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 每分钟落盘一次 app_minute_stats:从 ProcessList 取累计字节快照,
    /// 与上次快照差值得到本分钟增量字节,峰值/均值用当前采样速度近似。
    /// 由 MainWindow 的分钟 DispatcherTimer 在 UI 线程调用(与进程采集同线程,无需加锁)。
    /// 行标签由窗口起止时刻推导,见 <see cref="ResolveRowMinuteStart(DateTime, DateTime)"/>。
    /// </summary>
    /// <param name="force">true=短窗口也落盘(暂停、Reset、关闭尾段等路径)。</param>
    public void RecordMinuteSnapshot(bool force = false) => RecordMinuteSnapshot(force, DateTime.Now);

    /// <summary>
    /// 测试接缝:模拟一次分钟落盘 tick。把窗口起点回退 <paramref name="windowSeconds"/> 秒,
    /// 使窗口长度与生产路径(约 60 秒)同量级 —— 短于 <see cref="MinRecordedMinuteWindow"/> 的窗口
    /// 会被延后合并而不落盘,直接连调 RecordMinuteSnapshot 的用例因此看不到行。
    /// </summary>
    internal void MinuteTickForTesting(double windowSeconds = 60)
    {
        var now = DateTime.Now;
        _lastMinuteSnapshotAt = now.AddSeconds(-windowSeconds);
        RecordMinuteSnapshot(force: false, now);
    }

    /// <summary>可注入 <paramref name="now"/> 的重载,便于用固定 tick 序列断言标签归属与短窗口延后。</summary>
    internal void RecordMinuteSnapshot(bool force, DateTime now)
    {
        var windowStartedAt = _lastMinuteSnapshotAt ?? now;
        if (!force && now - windowStartedAt < MinRecordedMinuteWindow)
        {
            return;
        }

        var currentMinuteStart = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);
        var minuteStart = ResolveRowMinuteStart(windowStartedAt, now);
        _lastMinuteSnapshotAt = now;

        // 按盘分钟落盘:独立于进程采集,只要磁盘监控在运行(聚合器有数据)就记录。
        // 供"上次运行回顾"按盘展示真实会话总量,取代从异常事件反推的口径。
        RecordDiskMinuteSnapshot(minuteStart);
        RecordPhysicalDiskMinuteSnapshot();

        // Phase 2:app_disk 分钟桶落盘。位于 ProcessCollectionEnabled 提前返回之前——
        // 桶来自 ETW 归因窗口(attribution timer 受进程采集门控,关闭时无新数据),
        // 但已关闭分钟仍需落盘,不能因进程采集分支提前返回而积压不落库。
        // 这里传"当前分钟"作关闭边界(桶自身按 WindowEndedAt 归属自然分钟),语义与行标签无关。
        var appDiskStats = _appDiskAccumulator.DrainClosed(currentMinuteStart);
        if (appDiskStats.Count > 0)
        {
            PersistAppDiskMinuteStats(appDiskStats);
        }

        if (!ProcessCollectionEnabled)
        {
            // M-22:进程采集关闭时仍按既有 60 分钟节流刷新时段基线,保证 7×24 长跑自动更新。
            ApplyTimeSlotBaselineSetting();
            return;
        }

        var snapshot = ProcessList.GetAccumulatorSnapshot();
        // R-M11:snapshot 为空(最后一个应用被淘汰)时不得提前返回跳过残留清理与 6 小时 purge;
        // 后续 stats 构建/写入在空集合下自然跳过,仅清理与维护仍必须执行。
        var stats = new List<AppMinuteStat>(snapshot.Count);

        foreach (var (appName, sinceStartRead, sinceStartWrite, readBps, writeBps) in snapshot)
        {
            var hasLast = _lastMinuteAccumulators.TryGetValue(appName, out var last);
            var lastRead = hasLast ? last.read : 0;
            var lastWrite = hasLast ? last.write : 0;
            // 增量 = 当前累计 - 上次累计;重置后累计归零会导致负数,夹到 0
            var deltaRead = Math.Max(0, sinceStartRead - lastRead);
            var deltaWrite = Math.Max(0, sinceStartWrite - lastWrite);

            // 真实分钟内峰值/均值来自每个进程采样 tick 的累加器;
            // 启动初期尚无 tick 时回落到当前速率,避免写 0。
            _appMinuteSpeedAggregators.TryGetValue(appName, out var speedAgg);
            var peakRead = speedAgg?.PeakReadBps ?? readBps;
            var peakWrite = speedAgg?.PeakWriteBps ?? writeBps;
            var avgRead = speedAgg?.AvgReadBps ?? readBps;
            var avgWrite = speedAgg?.AvgWriteBps ?? writeBps;

            _lastMinuteAccumulators[appName] = (sinceStartRead, sinceStartWrite);

            // H-14:全零空闲分钟行不写入 app_minute_stats(与按盘分钟 #23 修复对齐),
            // 仍推进基线并重置速度聚合器,避免残留峰值/样本数污染下一活跃分钟。
            if (deltaRead == 0 && deltaWrite == 0 && peakRead == 0 && peakWrite == 0)
            {
                speedAgg?.Reset();
                continue;
            }

            stats.Add(new AppMinuteStat
            {
                AppName = appName,
                MinuteStart = minuteStart,
                ReadBytes = deltaRead,
                WriteBytes = deltaWrite,
                PeakReadBps = peakRead,
                PeakWriteBps = peakWrite,
                AvgReadBps = avgRead,
                AvgWriteBps = avgWrite
            });
        }

        // SQLite 写入移至后台专用持久化队列(独立 token + Dispose drain),避免每分钟一次的 IO 阻塞 UI 线程。
        // HistoryStore 内部有 lock(_gate) 保护并发安全。
        // H-15:与其余 3 张分钟表一致,使用 RunDiskMinutePersist,避免被 Dispose 的 _cts.Cancel 取消。
        if (stats.Count > 0)
        {
            var statsCopy = stats;
            _ = RunDiskMinutePersist(() => _historyStore.UpsertMinuteStats(statsCopy));
        }

        // 分钟行已消费本轮峰值/均值,重置聚合器,避免下一分钟重复携带旧峰值。
        foreach (var stat in stats)
        {
            if (_appMinuteSpeedAggregators.TryGetValue(stat.AppName, out var agg))
            {
                agg.Reset();
            }
        }

        // 清理已退出应用的分钟基线/速度聚合器,避免长期运行+应用频繁启停导致字典无限增长。
        // 注意:不能只在 Count 不相等时清理;keys 集合可能数量相同但内容不同,旧基线会残留
        // 并在同名应用重新出现时把首段增量夹成 0。
        var activeApps = snapshot.Select(s => s.Item1).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in _lastMinuteAccumulators.Keys.Where(k => !activeApps.Contains(k)).ToList())
        {
            _lastMinuteAccumulators.Remove(key);
        }
        foreach (var key in _appMinuteSpeedAggregators.Keys.Where(k => !activeApps.Contains(k)).ToList())
        {
            _appMinuteSpeedAggregators.Remove(key);
        }

        // 运行期定期清理:每 6 小时触发一次 PurgeOldData,避免 7×24 长期运行时
        // app_minute_stats/disk_minute_stats/sessions/suppression_rules 无限增长。
        // 启动时已清理一次(_lastPurgeTime 在 InitializeAsync 中设为当前时间),此处覆盖运行期。
        if ((now - _lastPurgeTime).TotalHours >= 6)
        {
            _lastPurgeTime = now;
            _ = RunTrackedBackground(() =>
            {
                try
                {
                    _historyStore.PurgeOldData(retentionDays: _settings.MinuteRetentionDays);
                    // SMART 独立保留策略:365 天(比常规 90 天更长,因趋势分析需更长历史)
                    _historyStore.PurgeSmartData(retentionDays: 365);
                }
                catch { /* 维护性操作失败不阻断 */ }
            });
        }

        // M-22:分钟 tick 顺带按既有 60 分钟节流刷新时段异常基线,确保 7×24 长跑自动更新。
        ApplyTimeSlotBaselineSetting();
    }

    /// <summary>
    /// 按盘分钟落盘:从 StatsAggregator 取每磁盘 SinceStart 累计快照,
    /// 与上次快照差值得到本分钟增量字节。
    /// Fix-6:峰值/均值/样本数从 _diskMinuteAggregators 读取(每次磁盘采样时维护),
    /// 不再用 ReadSpeedSeries 末值近似。落盘后重置聚合器。
    /// Fix-2:SampleCount 从聚合器读取真实值(原实现始终为 0,导致 upsert 均值除零)。
    /// </summary>
    private void RecordDiskMinuteSnapshot(DateTime minuteStart)
    {
        if (_currentSessionId <= 0) return;

        var aggregator = _aggregator;
        if (aggregator is null) return;

        var accs = aggregator.GetAccumulators();
        if (accs.Count == 0) return;

        var stats = new List<DiskMinuteStat>(accs.Count);
        var pendingBaselines = new List<(string diskId, long prevRead, long prevWrite, long nextRead, long nextWrite, long peakRead, long peakWrite, long avgRead, long avgWrite, int sampleCount)>();
        foreach (var (diskId, acc) in accs)
        {
            // Fix-6:从分钟内速度聚合器读取真实的峰值/均值/样本数
            _diskMinuteAggregators.TryGetValue(diskId, out var minAgg);
            long peakRead = minAgg?.PeakReadBps ?? 0;
            long peakWrite = minAgg?.PeakWriteBps ?? 0;
            long avgRead = minAgg?.AvgReadBps ?? 0;
            long avgWrite = minAgg?.AvgWriteBps ?? 0;
            int sampleCount = minAgg?.SampleCount ?? 0;

            bool hasLast;
            (long read, long write) last;
            lock (_diskMinuteBaselineGate)
            {
                hasLast = _lastDiskMinuteAccumulators.TryGetValue(diskId, out last);
            }
            var lastRead = hasLast ? last.read : 0;
            var lastWrite = hasLast ? last.write : 0;
            // 增量 = 当前累计 - 上次累计;重置后累计归零会导致负数,夹到 0
            var deltaRead = Math.Max(0, acc.SinceStartReadBytes - lastRead);
            var deltaWrite = Math.Max(0, acc.SinceStartWriteBytes - lastWrite);

            // #23 修复:空闲磁盘(delta=0 且 peak=0)不落盘,但仍必须推进 baseline 并重置 minAgg,
            // 避免下一活跃分钟被旧基线/旧 Peak 污染。
            // 残留非零 Peak(跨分钟时序缺陷)的"伪空闲"也按空闲处理:不落盘 0 字节+残留 Peak 的虚假记录,
            // 同样推进 baseline + Reset minAgg。
            var isIdle = deltaRead == 0 && deltaWrite == 0 && peakRead == 0 && peakWrite == 0;
            var hasStalePeakOnly = deltaRead == 0 && deltaWrite == 0 && (peakRead > 0 || peakWrite > 0);

            if (isIdle || hasStalePeakOnly)
            {
                // 空闲盘无需落盘,可立即推进 baseline,避免下一活跃分钟被旧基线污染。
                lock (_diskMinuteBaselineGate)
                {
                    _lastDiskMinuteAccumulators[diskId] = (acc.SinceStartReadBytes, acc.SinceStartWriteBytes);
                }
                minAgg?.Reset();
                continue;
            }

            stats.Add(new DiskMinuteStat
            {
                SessionId = _currentSessionId,
                DiskId = diskId,
                MinuteStart = minuteStart,
                ReadBytes = deltaRead,
                WriteBytes = deltaWrite,
                PeakReadBps = peakRead,
                PeakWriteBps = peakWrite,
                AvgReadBps = avgRead,
                AvgWriteBps = avgWrite,
                SampleCount = sampleCount
            });
            // H-13:在 UI 线程读完峰值/均值/样本数并构造行后立即同步重置分钟内聚合器,
            // 与 RecordMinuteSnapshot 处理 _appMinuteSpeedAggregators 的方式一致。
            // 后台持久化绝不再触碰 minAgg,避免与下一秒 UI 采样并发撕裂字段,
            // 以及写成功后误清空已落入下一分钟的峰值与样本数。
            minAgg?.Reset();
            pendingBaselines.Add((diskId, lastRead, lastWrite, acc.SinceStartReadBytes, acc.SinceStartWriteBytes,
                peakRead, peakWrite, avgRead, avgWrite, sampleCount));
            // 先暂推进基线,避免在途 persist 期间下一 tick 用旧游标把同一 delta 再加一遍。
            // 写入失败且世代未变时回滚,供下一分钟重试。
            lock (_diskMinuteBaselineGate)
            {
                _lastDiskMinuteAccumulators[diskId] = (acc.SinceStartReadBytes, acc.SinceStartWriteBytes);
            }
        }

        if (stats.Count > 0)
        {
            var statsCopy = stats;
            var baselinesCopy = pendingBaselines;
            int persistGeneration;
            lock (_diskMinuteBaselineGate)
            {
                persistGeneration = _diskMinuteBaselineGeneration;
            }
            _ = RunDiskMinutePersist(() =>
            {
                var written = _historyStore.UpsertDiskMinuteStats(statsCopy);
                if (written)
                {
                    return;
                }
                // H-13 + R-H4:世代检查、CAS 校验与写失败基线回滚在锁内原子完成,
                // 避免与 UI 线程 Reset/下一次快照并发修改字典或读到过期世代。
                // CAS 仅当当前基线仍等于本批次推进的 nextRead/nextWrite 时才回退到 prev:
                // 防止第 1 分钟乱序失败覆盖第 2 分钟已推进的基线(双计),也防止复活已移除磁盘。
                List<(string diskId, long peakRead, long peakWrite, long avgRead, long avgWrite, int sampleCount)>? restoreSamples = null;
                lock (_diskMinuteBaselineGate)
                {
                    if (persistGeneration != _diskMinuteBaselineGeneration)
                    {
                        return;
                    }
                    foreach (var (diskId, prevRead, prevWrite, nextRead, nextWrite, peakRead, peakWrite, avgRead, avgWrite, sampleCount) in baselinesCopy)
                    {
                        if (!_lastDiskMinuteAccumulators.TryGetValue(diskId, out var current)
                            || current.read != nextRead
                            || current.write != nextWrite)
                        {
                            continue;
                        }
                        _lastDiskMinuteAccumulators[diskId] = (prevRead, prevWrite);
                        restoreSamples ??= new();
                        restoreSamples.Add((diskId, peakRead, peakWrite, avgRead, avgWrite, sampleCount));
                    }
                }
                if (restoreSamples is null)
                {
                    return;
                }
                // R-M10:回到 UI 线程把失败批次峰值/均值/样本数合并回 minAgg(绝不在后台线程碰 minAgg)。
                var restoreCopy = restoreSamples;
                _dispatch(() =>
                {
                    lock (_diskMinuteBaselineGate)
                    {
                        if (persistGeneration != _diskMinuteBaselineGeneration)
                        {
                            return;
                        }
                    }
                    foreach (var (diskId, peakRead, peakWrite, avgRead, avgWrite, sampleCount) in restoreCopy)
                    {
                        if (_diskMinuteAggregators.TryGetValue(diskId, out var agg))
                        {
                            agg.MergeFromSnapshot(peakRead, peakWrite, avgRead, avgWrite, sampleCount);
                        }
                    }
                });
            });
        }

        // 清理已移除磁盘的基线条目,避免盘符复用时残留旧数据
        lock (_diskMinuteBaselineGate)
        {
            if (_lastDiskMinuteAccumulators.Count > accs.Count)
            {
                var activeDisks = accs.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var staleKeys = _lastDiskMinuteAccumulators.Keys
                    .Where(k => !activeDisks.Contains(k))
                    .ToList();
                foreach (var key in staleKeys)
                {
                    _lastDiskMinuteAccumulators.Remove(key);
                    _diskMinuteAggregators.Remove(key);
                }
            }
        }
    }

    /// <summary>
    /// Fix-A:同步构建并写入按盘分钟统计,供 Dispose 关闭路径使用。
    /// 不通过 RunTrackedBackground(会被 disposing 拒绝),直接同步调用 HistoryStore。
    /// 行标签与 <see cref="RecordMinuteSnapshot"/> 同源(同一窗口中点规则),避免同一窗口
    /// 在两条路径下被记到不同分钟。
    /// </summary>
    private void FlushDiskMinuteStatsSync(DateTime? explicitMinuteStart = null)
    {
        if (_currentSessionId <= 0) return;

        var aggregator = _aggregator;
        if (aggregator is null) return;

        var now = DateTime.Now;
        var windowStartedAt = _lastMinuteSnapshotAt ?? now;
        // 关闭尾段没有下一次落盘,不受短窗口延后约束;标签与定时路径同源(窗口中点所在分钟)。
        var minuteStart = explicitMinuteStart ?? ResolveRowMinuteStart(windowStartedAt, now);
        if (!explicitMinuteStart.HasValue)
        {
            _lastMinuteSnapshotAt = now;
        }
        var accs = aggregator.GetAccumulators();
        if (accs.Count == 0) return;

        var stats = new List<DiskMinuteStat>(accs.Count);
        var pendingBaselines = new List<(string diskId, long read, long write, DiskMinuteSpeedAggregator? agg)>();
        foreach (var (diskId, acc) in accs)
        {
            _diskMinuteAggregators.TryGetValue(diskId, out var minAgg);
            long peakRead = minAgg?.PeakReadBps ?? 0;
            long peakWrite = minAgg?.PeakWriteBps ?? 0;
            long avgRead = minAgg?.AvgReadBps ?? 0;
            long avgWrite = minAgg?.AvgWriteBps ?? 0;
            int sampleCount = minAgg?.SampleCount ?? 0;

            bool hasLast;
            (long read, long write) last;
            lock (_diskMinuteBaselineGate)
            {
                hasLast = _lastDiskMinuteAccumulators.TryGetValue(diskId, out last);
            }
            var lastRead = hasLast ? last.read : 0;
            var lastWrite = hasLast ? last.write : 0;
            var deltaRead = Math.Max(0, acc.SinceStartReadBytes - lastRead);
            var deltaWrite = Math.Max(0, acc.SinceStartWriteBytes - lastWrite);

            // #23 修复:空闲/伪空闲磁盘不落盘,但仍推进 baseline + Reset minAgg(与 RecordDiskMinuteSnapshot 对称)
            var isIdle = deltaRead == 0 && deltaWrite == 0 && peakRead == 0 && peakWrite == 0;
            var hasStalePeakOnly = deltaRead == 0 && deltaWrite == 0 && (peakRead > 0 || peakWrite > 0);

            if (isIdle || hasStalePeakOnly)
            {
                lock (_diskMinuteBaselineGate)
                {
                    _lastDiskMinuteAccumulators[diskId] = (acc.SinceStartReadBytes, acc.SinceStartWriteBytes);
                }
                minAgg?.Reset();
                continue;
            }

            stats.Add(new DiskMinuteStat
            {
                SessionId = _currentSessionId,
                DiskId = diskId,
                MinuteStart = minuteStart,
                ReadBytes = deltaRead,
                WriteBytes = deltaWrite,
                PeakReadBps = peakRead,
                PeakWriteBps = peakWrite,
                AvgReadBps = avgRead,
                AvgWriteBps = avgWrite,
                SampleCount = sampleCount
            });
            pendingBaselines.Add((diskId, acc.SinceStartReadBytes, acc.SinceStartWriteBytes, minAgg));
        }

        if (stats.Count > 0 && _historyStore.UpsertDiskMinuteStats(stats))
        {
            // H-13:与后台持久化路径共用同一把锁保护基线字典。
            lock (_diskMinuteBaselineGate)
            {
                foreach (var (diskId, read, write, _) in pendingBaselines)
                {
                    _lastDiskMinuteAccumulators[diskId] = (read, write);
                }
            }
            foreach (var (_, _, _, agg) in pendingBaselines)
            {
                agg?.Reset();
            }
        }
    }

    /// <summary>
    /// H-15:应用分钟统计同步尾段落盘,供 Dispose 关闭路径使用。
    /// 与 FlushDiskMinuteStatsSync 对称:从 ProcessList.GetAccumulatorSnapshot() 计算
    /// 最后一段应用增量(过滤全 0 空闲行),同步写入 app_minute_stats,
    /// 避免短会话丢失最后一分钟数据或排队任务被取消丢失。
    /// </summary>
    private void FlushAppMinuteStatsSync(DateTime? explicitMinuteStart = null)
    {
        if (!ProcessCollectionEnabled) return;

        var snapshot = ProcessList.GetAccumulatorSnapshot();
        if (snapshot.Count == 0) return;

        var now = DateTime.Now;
        var windowStartedAt = _lastMinuteSnapshotAt ?? now;
        var minuteStart = explicitMinuteStart ?? ResolveRowMinuteStart(windowStartedAt, now);
        if (!explicitMinuteStart.HasValue)
        {
            _lastMinuteSnapshotAt = now;
        }

        var stats = new List<AppMinuteStat>(snapshot.Count);
        foreach (var (appName, sinceStartRead, sinceStartWrite, readBps, writeBps) in snapshot)
        {
            var hasLast = _lastMinuteAccumulators.TryGetValue(appName, out var last);
            var lastRead = hasLast ? last.read : 0;
            var lastWrite = hasLast ? last.write : 0;
            var deltaRead = Math.Max(0, sinceStartRead - lastRead);
            var deltaWrite = Math.Max(0, sinceStartWrite - lastWrite);

            _appMinuteSpeedAggregators.TryGetValue(appName, out var speedAgg);
            var peakRead = speedAgg?.PeakReadBps ?? readBps;
            var peakWrite = speedAgg?.PeakWriteBps ?? writeBps;
            var avgRead = speedAgg?.AvgReadBps ?? readBps;
            var avgWrite = speedAgg?.AvgWriteBps ?? writeBps;

            _lastMinuteAccumulators[appName] = (sinceStartRead, sinceStartWrite);

            // 全 0 空闲行不落盘,仍推进基线并重置速度聚合器(与 RecordMinuteSnapshot 对齐)。
            if (deltaRead == 0 && deltaWrite == 0 && peakRead == 0 && peakWrite == 0)
            {
                speedAgg?.Reset();
                continue;
            }

            stats.Add(new AppMinuteStat
            {
                AppName = appName,
                MinuteStart = minuteStart,
                ReadBytes = deltaRead,
                WriteBytes = deltaWrite,
                PeakReadBps = peakRead,
                PeakWriteBps = peakWrite,
                AvgReadBps = avgRead,
                AvgWriteBps = avgWrite
            });
            speedAgg?.Reset();
        }

        if (stats.Count > 0)
        {
            _historyStore.UpsertMinuteStats(stats);
        }
    }

    /// <summary>
    /// U1:判定是否需重启 TraceHost(纯函数,便于单测)。
    /// 除配置变更(ETW Enabled/Retention/TopN、SMART Enabled/Interval)外,
    /// 任一启用但 launcher 缺失或 host 未运行时也必须重启--
    /// 否则 UAC 拒绝后 launcher 被清理置 null、last enabled 仍为 true,
    /// 后续保存设置 needRestart 恒为 false,功能静默失效无法恢复(死胡同)。
    /// </summary>
    internal static bool ShouldRestartTraceHost(
        bool etwEnabled, bool lastEtwEnabled,
        int retention, int lastRetention,
        int topN, int lastTopN,
        bool smartEnabled, bool lastSmartEnabled,
        int smartInterval, int lastSmartInterval,
        bool launcherExists, bool hostRunning)
    {
        var hostEnabled = etwEnabled || smartEnabled;
        var lastHostEnabled = lastEtwEnabled || lastSmartEnabled;

        // ETW 或 SMART 任一开关变更 -> 重启
        if (etwEnabled != lastEtwEnabled || smartEnabled != lastSmartEnabled) return true;
        // SMART 间隔变更 -> 重启(SmartCollector 在 TraceHost 内,需重启进程)
        if (smartEnabled && smartInterval != lastSmartInterval) return true;
        // ETW 参数变更 -> 重启
        if (etwEnabled && (retention != lastRetention || topN != lastTopN)) return true;
        // 任一启用但 host 未运行 -> 重启(死胡同恢复)
        if (hostEnabled && (!launcherExists || !hostRunning)) return true;
        return false;
    }

    /// <summary>
    /// WP-G:据配置启停高级精准定位 + SMART 只读采集(UAC 提权 TraceHost + IPC 客户端)。
    /// ETW 和 SMART 共用同一 TraceHost 进程,任一启用即启动 host。
    /// 仅在 ETW(Enabled/Retention/TopN)或 SMART(Enabled/Interval)实际变更时重启 TraceHost。
    /// UAC 拒绝/启动失败时分别显示明确错误,不崩溃。
    /// </summary>
    private async Task ApplyActualDiskAttributionSettingsAsync(ActualDiskAttributionSettings config)
    {
        var smartConfig = _settings.Smart;
        try
        {
            await _actualDiskAttributionSettingsGate.WaitAsync(_cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            var etwEnabled = config.Enabled;
            var retention = config.RetentionSeconds;
            var topN = config.TopProcessesPerDrive;
            var smartEnabled = smartConfig.Enabled;
            var smartInterval = smartConfig.PollIntervalSeconds;
            var hostEnabled = etwEnabled || smartEnabled;

            // U1:提取为纯函数便于单测。关键修复:enabled 但 launcher 缺失(上次 UAC 拒绝/
            // 启动失败后被清理置 null)或 host 未运行时,也必须视为需重启--否则 UAC 误点
            // 取消后 last enabled 已为 true,后续保存设置 needRestart 恒为 false,
            // 功能静默失效且无法通过设置页恢复,形成死胡同。
            var needRestart = ShouldRestartTraceHost(
                etwEnabled, _etwAttributorLastEnabled,
                retention, _etwAttributorLastRetention,
                topN, _etwAttributorLastTopN,
                smartEnabled, _smartLastEnabled,
                smartInterval, _smartLastInterval,
                _launcher != null, _launcher?.IsHostRunning == true);

            if (!needRestart) return;

            await StopTraceHostAsync();
            if (_cts.IsCancellationRequested) return;

            _etwAttributorLastEnabled = etwEnabled;
            _etwAttributorLastRetention = retention;
            _etwAttributorLastTopN = topN;
            _smartLastEnabled = smartEnabled;
            _smartLastInterval = smartInterval;

            // 两者都未启用:清空各自状态
            if (!hostEnabled)
            {
                IsActualDiskAttributionRunning = false;
                ShowAttributionStatus = false;
                ActualDiskAttributionStatusText = L.Get("Attribution.Status.Disabled");
                IsSmartRunning = false;
                ShowSmartStatus = false;
                SmartStatusText = L.Get("Smart.Status.Disabled");
                ApplyActualDriveColumnVisibility();
                _lastWriteDriveByApp.Clear();
                _lastReadDriveByApp.Clear();
                ProcessList.UpdateActualDrives(new Dictionary<string, string>(), new Dictionary<string, string>());
                return;
            }

            _launcher = new TraceHostLauncher(Environment.ProcessId);
            var hostStarted = _launcher.Start(
                snapshotIntervalSeconds: _settings.ProcessSampleIntervalSeconds,
                retentionSeconds: retention,
                topProcessesPerDrive: topN,
                etwEnabled: etwEnabled,
                smartEnabled: smartEnabled,
                smartIntervalSeconds: smartInterval);

            if (!hostStarted)
            {
                // 按启用模式分别写文案
                if (etwEnabled)
                {
                    IsActualDiskAttributionRunning = false;
                    ShowAttributionStatus = true;
                    ActualDiskAttributionStatusText = L.Format(
                        "Attribution.Status.StartFailed",
                        _launcher.LastError ?? L.Get("Common.UnknownError"));
                }
                else
                {
                    ShowAttributionStatus = false;
                }
                if (smartEnabled)
                {
                    IsSmartRunning = false;
                    ShowSmartStatus = true;
                    SmartStatusText = L.Format(
                        "Smart.Status.StartFailed",
                        _launcher.LastError ?? L.Get("Common.UnknownError"));
                }
                else
                {
                    ShowSmartStatus = false;
                }
                // BH-005:与设置页「无权限时自动降级为未启用」一致——启动失败回滚 Enabled 并落盘,
                // 避免勾选仍为开、运行态却失败的矛盾。用户可再次打开设置重试。
                DisableFailedTraceHostFeatures(etwEnabled, smartEnabled);
                ApplyActualDriveColumnVisibility();
                _launcher.Dispose();
                _launcher = null;
                return;
            }

            _ipcClient = new IpcClient();
            var connected = await TryConnectIpcAsync(retryCount: 5, delayMs: 500, _cts.Token);
            if (_cts.IsCancellationRequested) return;

            // 按启用模式分别设置运行状态
            IsActualDiskAttributionRunning = connected && etwEnabled;
            IsSmartRunning = connected && smartEnabled;
            if (etwEnabled)
            {
                EnsureActualDriveColumnsVisible();
            }
            ApplyActualDriveColumnVisibility();

            if (!connected)
            {
                // 连接失败:按启用模式分别写文案
                if (etwEnabled)
                {
                    ShowAttributionStatus = true;
                    ActualDiskAttributionStatusText = L.Format(
                        "Attribution.Status.ConnectFailed",
                        _ipcClient.LastError ?? L.Get("Common.UnknownError"));
                }
                else
                {
                    ShowAttributionStatus = false;
                }
                if (smartEnabled)
                {
                    ShowSmartStatus = true;
                    SmartStatusText = L.Format(
                        "Smart.Status.ConnectFailed",
                        _ipcClient.LastError ?? L.Get("Common.UnknownError"));
                }
                else
                {
                    ShowSmartStatus = false;
                }
                return;
            }

            // 连接成功:按启用模式分别写状态文案
            if (etwEnabled)
            {
                ShowAttributionStatus = true;
                // P0-2:GetStatus 是 IPC 操作,经 _ipcGate 与刷新互斥(防交叉读写同一管道)。
                // 锁序:_actualDiskAttributionSettingsGate -> _ipcGate。
                TraceHostStatus? status = null;
                if (await _ipcGate.WaitAsync(TimeSpan.FromSeconds(15), _cts.Token))
                {
                    try
                    {
                        status = await _ipcClient.GetStatusAsync(_cts.Token);
                    }
                    finally
                    {
                        _ipcGate.Release();
                    }
                }
                if (_cts.IsCancellationRequested) return;
                ActualDiskAttributionStatusText = status != null
                    ? FormatTraceHostStatus(status)
                    : L.Get("Attribution.Status.ConnectedPending");
            }
            else
            {
                // SMART-only:不显示 ETW 文案,不把 EtwState=Disabled 当失败
                ShowAttributionStatus = false;
            }

            if (smartEnabled)
            {
                ShowSmartStatus = true;
                SmartStatusText = L.Get("Smart.Status.ConnectedWaiting");
            }
            else
            {
                ShowSmartStatus = false;
                SmartStatusText = L.Get("Smart.Status.Disabled");
            }
        }
        catch (OperationCanceledException)
        {
            // 窗口关闭时取消尚未完成的连接重试。
        }
        catch (Exception ex)
        {
            // 按启用模式分别复位:SMART-only 不得显示 ETW 文案,反之亦然
            if (config.Enabled)
            {
                IsActualDiskAttributionRunning = false;
                ShowAttributionStatus = true;
                ActualDiskAttributionStatusText = L.Format("Attribution.Status.ConfigFailed", ex.Message);
            }
            if (_settings.Smart.Enabled)
            {
                IsSmartRunning = false;
                ShowSmartStatus = true;
                SmartStatusText = L.Format("Smart.Status.ConfigFailed", ex.Message);
            }
            ErrorLogger.Log(ex, "MainViewModel.ApplyActualDiskAttributionSettingsAsync");
        }
        finally
        {
            _actualDiskAttributionSettingsGate.Release();
        }
    }

    /// <summary>
    /// P1复审:统一计算实际盘列最终显示状态。
    /// 最终显示 = IsActualDiskAttributionRunning && ColumnConfigs 中该列 Visible(用户配置)。
    /// 在连接成功/断开/重连/关闭等所有运行态变更点调用,取代散点的 ShowActual*Column 直接赋值。
    /// </summary>
    private void ApplyActualDriveColumnVisibility()
    {
        var configs = ProcessList.ColumnConfigs;
        var writeCol = configs.FirstOrDefault(c => c.Key == ProcessColumnKeys.ActualWriteDrive);
        var readCol = configs.FirstOrDefault(c => c.Key == ProcessColumnKeys.ActualReadDrive);
        bool running = IsActualDiskAttributionRunning;
        ProcessList.ShowActualWriteDriveColumn = running && (writeCol?.Visible ?? false);
        ProcessList.ShowActualReadDriveColumn = running && (readCol?.Visible ?? false);
    }

    /// <summary>
    /// 需求3:启用高级精准定位时,若实际盘列未被用户显式配置(UserConfigured=false),
    /// 自动设为可见并前置到"应用"列之后。用户主动隐藏/调序后(UserConfigured=true)不再覆盖。
    /// 关闭高级模式时不改布局(由 ApplyActualDriveColumnVisibility 按运行态隐藏,保留配置)。
    /// </summary>
    private void EnsureActualDriveColumnsVisible()
    {
        var configs = ProcessList.ColumnConfigs;
        var writeCol = configs.FirstOrDefault(c => c.Key == ProcessColumnKeys.ActualWriteDrive);
        var readCol = configs.FirstOrDefault(c => c.Key == ProcessColumnKeys.ActualReadDrive);
        if (writeCol is null || readCol is null) return;

        bool changed = false;
        // P1复审:仅当 UserConfigured=false(用户未主动配置)时才自动设为可见。
        // 用户主动隐藏(UserConfigured=true && Visible=false)后不再强制开启。
        if (!writeCol.UserConfigured && !writeCol.Visible) { writeCol.Visible = true; changed = true; }
        if (!readCol.UserConfigured && !readCol.Visible) { readCol.Visible = true; changed = true; }

        // 前置到"应用"列之后(仅当两列均 UserConfigured=false,即用户未主动调过序)
        if (!writeCol.UserConfigured && !readCol.UserConfigured)
        {
            int appIdx = -1;
            for (int i = 0; i < configs.Count; i++)
            {
                if (configs[i].Key == ProcessColumnKeys.App) { appIdx = i; break; }
            }
            if (appIdx >= 0)
            {
                // 期望顺序:App, ActualWriteDrive, ActualReadDrive, ...
                // 先移除再按序插回 appIdx+1 位置
                int wIdx = configs.IndexOf(writeCol);
                if (wIdx >= 0) configs.Move(wIdx, appIdx + 1);
                int rIdx = configs.IndexOf(readCol);
                if (rIdx >= 0) configs.Move(rIdx, appIdx + 2);
                changed = true;
            }
        }
        if (changed)
        {
            ProcessList.SyncShowFlagsFromConfigs();
            ProcessList.ColumnLayoutVersion++;
        }
    }

    /// <summary>
    /// 停止 TraceHost + 断开 IPC + 清理状态，不阻塞 UI 线程。
    /// P0-1/R3:停止路径与在途刷新互斥——优雅 Stop 请求与 client.Dispose 必须在 _ipcGate 内完成;
    /// 闸门 5s 超时则放弃优雅路径直接强杀进程(在途请求随进程终止以 IOException/超时降级),
    /// 不得在闸门外 dispose 仍在使用的 client。锁序:_actualDiskAttributionSettingsGate -> _ipcGate。
    /// </summary>
    private async Task StopTraceHostAsync()
    {
        var (client, launcher) = DetachTraceHost();
        var gateAcquired = await _ipcGate.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await StopTraceHostProcessAsync(client, launcher, ipcGateHeld: gateAcquired, stopCt: _cts.Token);
        }
        finally
        {
            if (gateAcquired) _ipcGate.Release();
        }
        ResetTraceHostState();
    }

    private (IIpcClient? client, TraceHostLauncher? launcher) DetachTraceHost()
    {
        var result = (_ipcClient, _launcher);
        _ipcClient = null;
        _launcher = null;
        return result;
    }

    private static async Task StopTraceHostProcessAsync(
        IIpcClient? client,
        TraceHostLauncher? launcher,
        bool ipcGateHeld,
        CancellationToken stopCt = default)
    {
        var acknowledged = false;
        // 仅在持有 IPC 闸门时执行优雅停止与 client 释放;
        // 闸门超时(ipcGateHeld=false)时跳过,由进程强杀兜底,避免在途 client 被闸门外 dispose。
        // stopCt 传递到 StopAsync 底层(linked CTS):取消/超时后不再等待,直接进入 Dispose 与强杀,
        // 避免"外层 WaitAsync 已超时但底层 Stop 请求仍占用管道"的残留窗口。
        // 注:Dispose 同步路径(_cts 已取消)传 default,保持原强杀语义。
        if (ipcGateHeld && client is not null)
        {
            try
            {
                if (client.IsConnected)
                {
                    acknowledged = await client.StopAsync(stopCt).WaitAsync(TimeSpan.FromSeconds(3));
                }
            }
            catch { /* IPC 失败时由进程强杀兜底 */ }
            finally
            {
                try { client.Dispose(); } catch { }
            }
        }

        if (launcher is not null)
        {
            await launcher.StopAsync(acknowledged);
        }
    }

    /// <summary>Dispose 专用同步包装；异步工作在线程池执行，避免 UI continuation 死锁。</summary>
    private void StopTraceHost()
    {
        var (client, launcher) = DetachTraceHost();
        try
        {
            // 同步等待闸门(5s):Dispose 路径与在途刷新互斥;超时则跳过优雅 IPC 停止直接强杀。
            // 锁序:_actualDiskAttributionSettingsGate -> _ipcGate(Dispose 前 Shutdown 已取消在途刷新)。
            var gateAcquired = _ipcGate.Wait(TimeSpan.FromSeconds(5));
            try
            {
                Task.Run(() => StopTraceHostProcessAsync(client, launcher, ipcGateHeld: gateAcquired))
                    .GetAwaiter().GetResult();
            }
            catch { /* 关闭路径不阻断 */ }
            finally
            {
                if (gateAcquired) _ipcGate.Release();
            }
        }
        catch { /* 关闭路径不阻断 */ }
        ResetTraceHostState();
    }

    /// <summary>
    /// BH-005:TraceHost 启动失败时回滚对应功能的 Enabled 并落盘,与设置页「降级为未启用」一致。
    /// </summary>
    private void DisableFailedTraceHostFeatures(bool etwWasRequested, bool smartWasRequested)
    {
        if (etwWasRequested)
        {
            _settings.ActualDiskAttribution.Enabled = false;
            _etwAttributorLastEnabled = false;
        }
        if (smartWasRequested)
        {
            _settings.Smart.Enabled = false;
            _smartLastEnabled = false;
        }
        try { SettingsStore.Save(_settings); }
        catch (Exception ex) { ErrorLogger.Log(ex, "MainViewModel.DisableFailedTraceHostFeatures"); }
        OnPropertyChanged(nameof(IsSmartEnabled));
        OnPropertyChanged(nameof(IsEtwAttributionEnabled));
    }

    private void ResetTraceHostState()
    {
        _lastSequenceNumber = 0;
        _lastHostInstanceId = null;
        _smartLastSequenceNumber = 0;
        _smartLastHostInstanceId = null;
        _lastWriteDriveByApp.Clear();
        _lastReadDriveByApp.Clear();
        ActualDriveSamples.Clear();
        // Phase 2:TraceHost 重启/ETW 关闭清理未闭合 app_disk 桶。已关闭分钟已在分钟 tick 落盘,
        // 未闭合桶(当前分钟)显式丢弃——分钟级数据可丢,不静默遗漏。
        _appDiskAccumulator.Clear();
        // 重置重连状态
        _ipcReconnect.Reset();
    }

    /// <summary>
    /// 异步尝试连接 IPC(修复第二轮验证 P2:原 TryConnectIpc 用 Task.Run(...).GetAwaiter().GetResult() 同步阻塞 UI)。
    /// 用于重连路径,避免阻塞 UI 线程。
    /// </summary>
    private async Task<bool> TryConnectIpcAsync(
        int retryCount,
        int delayMs,
        CancellationToken cancellationToken = default)
    {
        // H-16:入口捕获局部引用,全程使用局部变量并检查是否已脱离,
        // 彻底消除与 StopTraceHost/DetachTraceHost 的 TOCTOU NRE。
        var launcher = _launcher;
        var ipcClient = _ipcClient;
        if (launcher == null || ipcClient == null) return false;

        bool IsDetached() =>
            cancellationToken.IsCancellationRequested
            || !ReferenceEquals(launcher, _launcher)
            || !ReferenceEquals(ipcClient, _ipcClient);

        // P0-1/R3:连接/重连与在途请求互斥——ConnectAsync 内部 Disconnect 旧流,
        // 若与在途刷新并发会导致旧请求读到半截响应;闸门 5s 超时则跳过本轮重连。
        bool gateAcquired;
        try
        {
            gateAcquired = await _ipcGate.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        if (!gateAcquired)
        {
            // R-M5:已脱离/取消时不再向可能已释放的旧客户端写错误。
            if (!IsDetached())
            {
                ipcClient.LastError = L.Get("Ipc.GateTimeoutSkipReconnect");
            }
            return false;
        }

        try
        {
            if (IsDetached()) return false;

            for (var i = 0; i < retryCount; i++)
            {
                if (IsDetached()) return false;

                // 检查 TraceHost 是否仍在运行(UAC 拒绝后可能已退出)
                if (!launcher.IsHostRunning)
                {
                    ipcClient.LastError = L.Get("Ipc.TraceHostExited");
                    return false;
                }

                // C-1:连接前强绑定服务端 PID,防止命名管道被同机其他进程抢先冒充。
                // 仅具体 IpcClient 支持该属性,测试注入的 IIpcClient 替身不受影响。
                if (ipcClient is IpcClient concreteClient)
                {
                    // R-M5:局部捕获宿主进程并防御进程退出/释放竞态;拿不到有效服务端 PID 时
                    // 不跳过校验,直接返回 false。
                    var hostProc = launcher.HostProcess;
                    try
                    {
                        concreteClient.ExpectedServerPid = hostProc is { HasExited: false } ? hostProc.Id : null;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException
                        or ObjectDisposedException
                        or System.ComponentModel.Win32Exception)
                    {
                        return false;
                    }
                    if (concreteClient.ExpectedServerPid is null)
                    {
                        return false;
                    }
                }

                // 真正的 async 调用,不阻塞 UI 线程
                var connected = await ipcClient.ConnectAsync(
                    launcher.PipeName, launcher.Nonce, timeoutMs: 2000);
                if (IsDetached()) return false;

                if (connected) return true;

                // 短暂等待后重试(异步等待,不阻塞 UI)
                if (delayMs > 0 && i < retryCount - 1)
                {
                    await Task.Delay(delayMs, cancellationToken);
                    if (IsDetached()) return false;
                }
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _ipcGate.Release();
        }
    }

    /// <summary>
    /// WP-G:通过 IPC 获取增量快照,更新 ActualDriveSamples 集合。
    /// 由 MainWindow 复用进程采样 tick 调用(async,UI 线程安全)。
    /// 未启用/未连接时为空操作。TraceHost 重启(HostInstanceId 变化)时重置序列号。
    /// </summary>
    /// <param name="ct">外部取消令牌（如窗口关闭信号），默认不取消。</param>
    public async Task RefreshActualDiskAttributionAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return;
        // SMART-only 模式(ETW 未启用)短路:attribution timer 可能仍随进程采集启动,
        // 但不应发出任何 ETW IPC 请求或改写状态。
        if (!_etwAttributorLastEnabled) return;

        // WP3:捕获本地引用防御 TOCTOU 竞态——Dispose 或 DetachTraceHost() 可能置空 _ipcClient,
        // 此时在途的 RefreshActualDiskAttributionAsync 若仍访问 _ipcClient 会 NRE。
        var ipcClient = _ipcClient;
        var launcher = _launcher;

        // F-16:TraceHost 崩溃检测不依赖 ipcClient.IsConnected——命名管道断开的感知可能
        // 滞后一拍(IsConnected 在下一次 I/O 失败前仍返回 true),期间"实际读写盘"列会
        // 冻结旧值且无任何过期标记。按宿主进程存活直接判定:
        // HostProcess != null 区分"已启动后退出"(崩溃/被终止)与"从未启动"
        // (启动失败/测试注入的伪启动器),后者不走此分支。
        if (launcher is { HostProcess: not null } && !launcher.IsHostRunning)
        {
            ActualDiskAttributionStatusText = L.Get("Attribution.Status.HostExited");
            ClearActualDriveAttributionDisplay();
            return;
        }

        if (ipcClient == null || !ipcClient.IsConnected || launcher == null)
        {
            // TraceHost 未在运行且功能仍启用(启动失败/UAC 拒绝等):
            // 提示重新启用,并清理可能残留的归因展示(F-16)。
            if (launcher != null && !launcher.IsHostRunning && _etwAttributorLastEnabled)
            {
                ActualDiskAttributionStatusText = L.Get("Attribution.Status.HostExited");
                ClearActualDriveAttributionDisplay();
                return;
            }

            // TraceHost 仍运行但 IPC 已断开:尝试自动重连(修复:原实现直接 return,UI 静默停留旧数据)
            // 触发场景:IPC 服务端 10 秒超时缺陷(已修复)、网络抖动、管道临时异常等
            if (launcher != null && launcher.IsHostRunning && ipcClient != null && _etwAttributorLastEnabled)
            {
                // 超过最大重连次数:停止重连,提示用户手动重新启用。
                // F-16:放弃重连后归因数据已过期,同样清理展示,不留冻结旧值。
                if (_ipcReconnect.IsExhausted)
                {
                    ActualDiskAttributionStatusText = L.Format(
                        "Attribution.Status.ReconnectExhausted", _ipcReconnect.FailureCount);
                    ClearActualDriveAttributionDisplay();
                    return;
                }

                // 退避检查:未到下次重连时间则跳过(不递增计数器,不消耗尝试次数)
                var now = DateTime.UtcNow;
                if (!_ipcReconnect.CanAttempt(now))
                {
                    ActualDiskAttributionStatusText = L.Format(
                        "Attribution.Status.DisconnectedWaiting", _ipcReconnect.FailureCount);
                    ShowAttributionStatus = true;
                    return;
                }

                ActualDiskAttributionStatusText = L.Format(
                    "Attribution.Status.Reconnecting", _ipcReconnect.FailureCount + 1);
                ShowAttributionStatus = true;

                // 执行重连(单次尝试,异步不阻塞 UI);H-16:透传取消令牌,取消时不再计为一次重连失败。
                var reconnected = await TryConnectIpcAsync(retryCount: 1, delayMs: 0, ct);
                if (ct.IsCancellationRequested) return;
                if (!reconnected)
                {
                    // 真正连接失败:递增计数器并设置下次重连时间(指数退避)
                    _ipcReconnect.RecordFailure(DateTime.UtcNow);
                    return;
                }

                // R-M8:重连返回后先重读局部引用并校验,通过后才记录成功/改运行状态与列可见性,
                // 避免取消、脱离、断开或功能已关闭时误报运行中。
                ipcClient = _ipcClient;
                launcher = _launcher;
                if (ipcClient == null || !ipcClient.IsConnected || launcher == null
                    || !_etwAttributorLastEnabled || ct.IsCancellationRequested)
                {
                    return;
                }

                // 重连成功:重置计数器和退避时间,继续后续刷新
                _ipcReconnect.RecordSuccess();
                IsActualDiskAttributionRunning = true;
                ApplyActualDriveColumnVisibility();
                // 注意:不重置 _lastSequenceNumber,TraceHost 仍在运行,序列号连续
            }
            else if (launcher == null && !_etwAttributorLastEnabled)
            {
                // 功能未启用:清空归因结果
                ProcessList.UpdateActualDrives(new Dictionary<string, string>(), new Dictionary<string, string>());
            }

            // 重连后需要重新检查连接状态
            if (ipcClient == null || !ipcClient.IsConnected || launcher == null)
            {
                return;
            }
        }
        else
        {
            // 连接正常:仅清零失败计数,不递增累计重连次数(E1 修复)
            _ipcReconnect.RecordNormalConnectionSuccess();
        }

        if (ct.IsCancellationRequested) return;

        // 获取增量快照(序列号 > _lastSequenceNumber)
        // 工作包 C P2-1:测量 IPC 往返耗时(诊断管道通信性能)
        var ipcSw = Stopwatch.StartNew();
        // #9 修复:在 GetSnapshotsAsync 前后比较 LastError,精确判断"快照请求失败"。
        // GetSnapshotsAsync 失败时返回空列表并设置 LastError,与"成功但无新数据"(空列表 + LastError=null)
        // 不可区分,仅靠 snapshots.Count==0 会把失败误判为"无新数据"。
        // P0-1: IPC 串行门覆盖 ETW 刷新的 IPC 往返,防止与 SMART 刷新交叉读写同一管道。
        bool gateAcquired;
        try
        {
            gateAcquired = await _ipcGate.WaitAsync(TimeSpan.FromSeconds(15), ct);
        }
        catch (OperationCanceledException)
        {
            return; // 窗口关闭/暂停取消等待,按取消处理
        }
        if (!gateAcquired)
        {
            return; // 闸门超时,跳过本轮
        }

        IReadOnlyList<SnapshotRecord> snapshots;
        TraceHostStatus? status = null;
        try
        {
            // R-M8:等门期间客户端可能已脱离/断开或取消,复检后再发请求,
            // 避免对已释放的旧客户端读写管道。
            if (!ReferenceEquals(ipcClient, _ipcClient) || !ipcClient.IsConnected || ct.IsCancellationRequested)
            {
                return;
            }
            ipcClient.LastError = null;

            // P0-2:取消令牌已传到底层 IpcClient(linked CTS),取消时底层请求真正中止,
            // OperationCanceledException 向上传播,由调用方按取消处理(闸门 finally 释放时管道空闲)。
            try { snapshots = await ipcClient.GetSnapshotsAsync(_lastSequenceNumber, ct); }
            catch (OperationCanceledException) { return; }

            var snapshotError = ipcClient.LastError;

            try { status = await ipcClient.GetStatusAsync(ct); }
            catch (OperationCanceledException) { return; }

            ipcSw.Stop();
            _lastIpcRoundTripMs = ipcSw.ElapsedMilliseconds;
            _ipcReconnectCount = _ipcReconnect.TotalReconnectCount;

            // #9:快照请求失败(snapshotError 非空)时,状态文本必须反映失败,不被后续 GetStatus 成功结果覆盖。
            // 仅当快照真正成功(LastError=null)且无新数据(snapshots.Count==0)时,才显示 GetStatus 健康状态。
            // TraceHost 重启后序列号从 0 重计,GetAfter(旧游标)为空;若此时直接 return,HostInstanceId
            // 检测永远走不到,增量游标会永久卡死。空增量且状态成功时必须比对 HostInstanceId。
            if (snapshots.Count == 0)
            {
                if (snapshotError != null)
                {
                    // 快照请求失败:显示失败信息,优先于 GetStatus(可能成功)覆盖
                    ActualDiskAttributionStatusText = L.Format("Attribution.Status.SnapshotFailed", snapshotError);
                    ShowAttributionStatus = true;
                    return;
                }

                if (status != null
                    && _lastHostInstanceId is { } previousHost
                    && previousHost != status.HostInstanceId)
                {
                    _appDiskAccumulator.Clear();
                    _lastSequenceNumber = 0;
                    _lastWriteDriveByApp.Clear();
                    _lastReadDriveByApp.Clear();
                    if (ct.IsCancellationRequested) return;
                    try { snapshots = await ipcClient.GetSnapshotsAsync(0, ct); }
                    catch (OperationCanceledException) { return; }
                    if (ipcClient.LastError != null)
                    {
                        ActualDiskAttributionStatusText = L.Format("Attribution.Status.SnapshotFailed", ipcClient.LastError);
                        ShowAttributionStatus = true;
                        return;
                    }
                    if (snapshots.Count == 0)
                    {
                        _lastHostInstanceId = status.HostInstanceId;
                        ActualDiskAttributionStatusText = FormatTraceHostStatus(status);
                        return;
                    }

                    _lastHostInstanceId = status.HostInstanceId;
                }
                else
                {
                    if (status != null)
                    {
                        ActualDiskAttributionStatusText = FormatTraceHostStatus(status);
                    }
                    return;
                }
            }

        // 检测 HostInstanceId 变化(TraceHost 重启,文档 §12.2.3)
        var latestHostId = snapshots[^1].HostInstanceId;
        if (_lastHostInstanceId != null && _lastHostInstanceId != latestHostId)
        {
            // 不允许旧 TraceHost 的未闭合 app_disk 桶跨 HostInstanceId 合并。
            _appDiskAccumulator.Clear();
            // TraceHost 重启:丢弃旧序列号状态,重新开始
            _lastSequenceNumber = 0;
            _lastWriteDriveByApp.Clear();
            _lastReadDriveByApp.Clear();
            if (ct.IsCancellationRequested) return;
            // 重新获取从 0 开始的所有快照(取消令牌传到底层,防止闸门释放后孤儿请求占用管道)
            try { snapshots = await ipcClient.GetSnapshotsAsync(0, ct); }
            catch (OperationCanceledException) { return; }
            if (snapshots.Count == 0) return;
            latestHostId = snapshots[^1].HostInstanceId;
        }
        _lastHostInstanceId = latestHostId;

        // 更新序列号为最新快照的序列号
        _lastSequenceNumber = snapshots[^1].SequenceNumber;

        // Phase 2:ProcessCollection/暂停恢复首刷丢弃 backlog——只推进游标,不入桶、不显示。
        // 关闭/暂停期间 TraceHost 已生成的旧窗口不得在恢复后补写为 app_disk 数据。
        if (_dropAttributionBacklogOnResume)
        {
            _dropAttributionBacklogOnResume = false;
            return;
        }

        // Phase 2:原始窗口累加。每个 SnapshotRecord 窗口独立计 Windows(UI 按 (Pid, TargetDrive)
        // 合并成一行不影响 sample_count);HostInstanceId 变化重拉时 snapshots 已是最新完整批次,
        // 不会重复累加旧批次。
        _appDiskAccumulator.AddSnapshots(_currentSessionId, snapshots);

        // 合并所有增量快照的样本(非仅取最后一条)。
        // 根因:TraceHost 快照是破坏性读取(窗口清空),每个5秒窗口的样本独立。
        // 若 WPF 轮询间隔 >5s 导致积压多个快照,只取最后一条会丢弃前面窗口的 High 样本。
        // 合并策略:按 (Pid, TargetDrive) 合并字节数,保留 High 置信度优先。
        var allSamples = new List<ProcessDiskIoSample>();
        foreach (var snap in snapshots)
            allSamples.AddRange(snap.Samples);
        var samples = allSamples
            .GroupBy(s => (s.Pid, s.TargetDrive))
            .Select(g =>
            {
                var first = g
                    // M-Low:优先用 High 置信度且带进程名的样本作为合并基准,避免盲取首条
                    // 让低置信度/无进程名样本覆盖真实归因字段。
                    .OrderByDescending(s => (s.Confidence == AttributionConfidence.High, !string.IsNullOrEmpty(s.ProcessName)))
                    .First();
                // P1:合并多个快照的 TopFiles(按 FilePath 聚合读写量,再取 Top 10)
                // null 防御:旧版 TraceHost(无 P1)序列化的 JSON 不含 TopFiles 字段,
                // 反序列化后为 null。用 ?? 空集合保证 IPC 向前兼容,避免 NRE。
                var mergedTopFiles = g
                    .SelectMany(s => s.TopFiles ?? Array.Empty<FileIoStat>())
                    .GroupBy(f => f.FilePath)
                    .Select(fg => new FileIoStat(fg.Key, fg.Sum(f => f.ReadBytes), fg.Sum(f => f.WriteBytes)))
                    .OrderByDescending(f => f.ReadBytes + f.WriteBytes)
                    .Take(10)
                    .ToList();
                return first with
                {
                    ReadBytes = g.Sum(s => s.ReadBytes),
                    WriteBytes = g.Sum(s => s.WriteBytes),
                    TopFiles = mergedTopFiles
                };
            })
            .ToList();

        ActualDriveSamples.Clear();
        foreach (var s in samples)
        {
            ActualDriveSamples.Add(s);
        }

        if (status != null)
        {
            ActualDiskAttributionStatusText = FormatTraceHostStatus(status);
        }

        // 按 ProcessName 聚合(非 PID):主列表按应用名聚合,ETW 样本的 PID 是子进程,
        // 多进程应用的子进程 PID 不命中主实例 PID。按 ProcessName 聚合同名所有实例。
        // 分别取写入量最大/读取量最大的盘符,低置信度(Low)不参与(避免 <unknown> 误导)。
        // 防御性过滤:跳过 ProcessName 为空的样本(进程已退出且补充失败)。
        var nameToWriteDrive = samples
            .Where(s => s.Confidence == AttributionConfidence.High && s.WriteBytes > 0
                   && !string.IsNullOrEmpty(s.TargetDrive) && !string.IsNullOrEmpty(s.ProcessName))
            .GroupBy(s => s.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(s => s.WriteBytes).First().TargetDrive,
                StringComparer.OrdinalIgnoreCase);
        var nameToReadDrive = samples
            .Where(s => s.Confidence == AttributionConfidence.High && s.ReadBytes > 0
                   && !string.IsNullOrEmpty(s.TargetDrive) && !string.IsNullOrEmpty(s.ProcessName))
            .GroupBy(s => s.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(s => s.ReadBytes).First().TargetDrive,
                StringComparer.OrdinalIgnoreCase);

        // 累积归因:仅在有新 High 样本时更新对应应用的盘符,空窗口保留上次归因结果。
        // 根因修复:TraceHost 快照是破坏性读取(窗口清空),大部分5秒窗口无 High 样本,
        // 传空字典会清空之前已归因的盘符,导致"刚开始有数据,后续很快丢失"。
        foreach (var kv in nameToWriteDrive) _lastWriteDriveByApp[kv.Key] = kv.Value;
        foreach (var kv in nameToReadDrive) _lastReadDriveByApp[kv.Key] = kv.Value;

        ProcessList.UpdateActualDrives(_lastWriteDriveByApp, _lastReadDriveByApp);

        // P2:更新选中应用的文件级归因(供右侧详情面板展示)。
        // 从 ActualDriveSamples 按选中应用名筛选,合并所有盘符的 TopFiles,再取 Top 10。
        UpdateSelectedProcessActualFiles();
        // M-21:仅在本轮拿到新快照时推送详情弹窗,避免切行选进程重复累加旧快照,
        // 也避免收起抽屉(SelectedProcess == null)时弹窗停更。
        PushActualFilesToAppDetail();
        }
        finally
        {
            _ipcGate.Release();
        }
    }

    /// <summary>
    /// F-16:TraceHost 已退出/放弃 IPC 重连后统一清理归因展示状态。
    /// 隐藏"实际读写盘"列并把行值重置为 "—",避免崩溃后列冻结旧值且无过期标记;
    /// 同时清空快照缓存与文件级归因面板(数据已过期,保留会误导)。
    /// 不触碰序列号/HostInstanceId 等 IPC 状态,重新启用时由 ResetTraceHostState 统一重置。
    /// </summary>
    private void ClearActualDriveAttributionDisplay()
    {
        IsActualDiskAttributionRunning = false;
        ShowAttributionStatus = true;
        // P2:技术明细 ToolTip 同步清空,避免停止后悬停仍显示过期指标
        ActualDiskAttributionStatusDetailText = null;
        ApplyActualDriveColumnVisibility();
        _lastWriteDriveByApp.Clear();
        _lastReadDriveByApp.Clear();
        ActualDriveSamples.Clear();
        ProcessList.UpdateActualDrives(new Dictionary<string, string>(), new Dictionary<string, string>());
        UpdateSelectedProcessActualFiles();
    }

    /// <summary>P2:根据 ProcessList.SelectedProcess 从 ActualDriveSamples 筛选并合并 TopFiles。</summary>
    private void UpdateSelectedProcessActualFiles()
    {
        SelectedProcessActualFiles.Clear();
        var selectedName = ProcessList.SelectedProcess?.ProcessName;
        if (string.IsNullOrEmpty(selectedName) || ActualDriveSamples.Count == 0) return;

        // 按应用名匹配(忽略大小写,与 UpdateActualDrives 聚合逻辑一致),仅 High 置信度
        // null 防御:同 RefreshActualDiskAttributionAsync,兼容旧版 TraceHost 无 TopFiles 字段的 JSON。
        var mergedFiles = ActualDriveSamples
            .Where(s => s.Confidence == AttributionConfidence.High
                   && !string.IsNullOrEmpty(s.ProcessName)
                   && string.Equals(s.ProcessName, selectedName, StringComparison.OrdinalIgnoreCase))
            .SelectMany(s => s.TopFiles ?? Array.Empty<FileIoStat>())
            .GroupBy(f => f.FilePath)
            .Select(g => new FileIoStat(g.Key, g.Sum(f => f.ReadBytes), g.Sum(f => f.WriteBytes)))
            .OrderByDescending(f => f.ReadBytes + f.WriteBytes)
            .Take(10)
            .ToList();

        foreach (var f in mergedFiles)
        {
            SelectedProcessActualFiles.Add(f);
        }
    }

    /// <summary>
    /// M-21:把本轮新快照的文件数据推送到当前应用详情弹窗的 30 秒滚动窗口。
    /// 只由 RefreshActualDiskAttributionAsync 在新快照到达后调用;按弹窗持有的稳定应用标识
    /// (ApplicationName)过滤,而非 ProcessList.SelectedProcess,避免切选中项导致文件错位。
    /// </summary>
    private void PushActualFilesToAppDetail()
    {
        if (_appDetailVm is null || string.IsNullOrEmpty(_appDetailVm.ApplicationName))
        {
            return;
        }

        var detailName = _appDetailVm.ApplicationName;
        var detailFiles = ActualDriveSamples
            .Where(s => s.Confidence == AttributionConfidence.High
                   && !string.IsNullOrEmpty(s.ProcessName)
                   && string.Equals(s.ProcessName, detailName, StringComparison.OrdinalIgnoreCase))
            .SelectMany(s => s.TopFiles ?? Array.Empty<FileIoStat>())
            .GroupBy(f => f.FilePath)
            .Select(g => new FileIoStat(g.Key, g.Sum(f => f.ReadBytes), g.Sum(f => f.WriteBytes)))
            .OrderByDescending(f => f.ReadBytes + f.WriteBytes)
            .Take(10)
            .ToList();
        var snapshot = detailFiles.Select(f => (f.FilePath, f.ReadBytes, f.WriteBytes));
        _appDetailVm.AppendFileSnapshot(snapshot, DateTime.Now);
    }

    /// <summary>
    /// 打开应用详情弹窗(需求4)。由 ProcessListView 双击/右键"查看应用详情"触发。
    /// 返回弹窗 ViewModel,由 View 创建 Window 并 Show。null 表示无可展示应用。
    /// 修复(P1复审):单实例--若已有弹窗,先关闭旧的;按传入 item 的应用名过滤文件,而非 SelectedProcess。
    /// </summary>
    public AppDetailWindowViewModel? OpenAppDetail(ProcessItemViewModel item)
    {
        if (item is null) return null;
        // 单实例:关闭上一个弹窗的窗口数据(若存在),避免多窗口 _appDetailVm 引用错乱
        _appDetailVm?.ClearWindow();
        _appDetailVm = null;

        var vm = new AppDetailWindowViewModel
        {
            ApplicationName = item.ProcessName,
            IsActualDiskAttributionRunning = IsActualDiskAttributionRunning
        };
        vm.SyncInstances(item.Instances);
        // 立即推送该应用的当前窗口文件数据(按 item.ProcessName 过滤,而非 SelectedProcess)
        if (IsActualDiskAttributionRunning)
        {
            var detailFiles = ActualDriveSamples
                .Where(s => s.Confidence == AttributionConfidence.High
                       && !string.IsNullOrEmpty(s.ProcessName)
                       && string.Equals(s.ProcessName, item.ProcessName, StringComparison.OrdinalIgnoreCase))
                .SelectMany(s => s.TopFiles ?? Array.Empty<FileIoStat>())
                .GroupBy(f => f.FilePath)
                .Select(g => new FileIoStat(g.Key, g.Sum(f => f.ReadBytes), g.Sum(f => f.WriteBytes)))
                .OrderByDescending(f => f.ReadBytes + f.WriteBytes)
                .Take(10)
                .ToList();
            var snapshot = detailFiles.Select(f => (f.FilePath, f.ReadBytes, f.WriteBytes));
            vm.AppendFileSnapshot(snapshot, DateTime.Now);
        }
        _appDetailVm = vm;
        return vm;
    }

    /// <summary>弹窗关闭后清空引用(由 View 在 Closed 中调用)。
    /// 修复(P1复审):传入关闭的 VM 校验,仅当与当前 _appDetailVm 一致时才清空,
    /// 避免旧窗口关闭回调清空新窗口的 VM(单实例下通常一致,但防御性校验更稳)。</summary>
    public void CloseAppDetail(AppDetailWindowViewModel? vm = null)
    {
        if (vm is null || ReferenceEquals(vm, _appDetailVm))
        {
            _appDetailVm?.ClearWindow();
            _appDetailVm = null;
        }
    }

    /// <summary>P2复审:每秒清理弹窗 30s 滚动窗口过期条目(停止采样/无快照时也保证过期)。
    /// 由 MainWindow 的 _anomalyDurationTimer 调用。弹窗未打开时 no-op。</summary>
    public void PurgeAppDetailFileWindow()
    {
        _appDetailVm?.PurgeExpired(DateTime.Now);
    }

    /// <summary>
    /// 格式化 TraceHost 状态为 UI 文本(WP-G:从 IPC 获取的 TraceHostStatus)。
    /// 文档要求:权限失败/事件丢失/映射失败必须可见,不能静默为零(无假成功状态)。
    /// 覆盖状态(Full/Partial/Unknown)必须明确提示,Partial/Unknown 不显示为"精准成功"。
    /// 工作包 C P2-1:改为实例方法以访问客户端侧 IPC 性能指标(_lastIpcRoundTripMs/_ipcReconnectCount)。
    /// </summary>
    private string FormatTraceHostStatus(TraceHostStatus status)
    {
        var coverageText = status.Coverage switch
        {
            CoverageState.Full => L.Get("Attribution.Coverage.Full"),
            // 补充原因说明:ETW Name 事件只在文件打开时触发,已打开文件不产生 Name 事件,
            // 其 IO 归因为 unknown 是预期行为(非 bug)。随运行时间增长,新打开文件增多,覆盖率会提高。
            CoverageState.Partial => L.Get("Attribution.Coverage.Partial"),
            CoverageState.Unknown => L.Get("Attribution.Coverage.Unknown"),
            _ => L.Get("Attribution.Coverage.UnknownShort")
        };

        // 工作包 B P1-2:分类错误诊断,仅在有失败时显示
        var failureText = FormatFailureSummary(status);

        if (status.EtwState == EtwAttributionState.Running)
        {
            // P2:状态行只保留普通用户可理解的摘要;完整技术指标进 ToolTip 明细。
            // 失败/丢失/质量降级必须保留在摘要中("不能静默显示为零"),但用通俗措辞。
            var skippedText = status.SnapshotSkipped > 0
                ? L.Format("Attribution.Detail.Skipped", status.SnapshotSkipped)
                : string.Empty;
            ActualDiskAttributionStatusDetailText = L.Format(
                "Attribution.Detail.Line",
                status.EventsProcessed,
                status.MappingHits,
                status.UnmappedEvents,
                status.FileNameEvents,
                status.ResolvedNameEvents,
                status.UnresolvedNames,
                status.FileKeyMapSize,
                status.FileObjectMapSize,
                status.EventsLost,
                status.MappingsEvicted,
                FormatAttributionQuality(status),
                status.SnapshotDurationMs,
                skippedText,
                _lastIpcRoundTripMs,
                _ipcReconnectCount,
                failureText,
                coverageText);

            var summary = L.Format("Attribution.Summary.Running", status.Coverage switch
            {
                CoverageState.Full => L.Get("Attribution.Summary.CoverageFull"),
                CoverageState.Partial => L.Get("Attribution.Summary.CoveragePartial"),
                _ => L.Get("Attribution.Summary.CoverageBuilding")
            });
            if (status.EventsLost > 0)
            {
                summary += L.Format("Attribution.Summary.EventsLost", status.EventsLost);
            }
            if (status.TotalBytes > 0 && status.AttributionQuality != AttributionQualityState.Normal)
            {
                summary += status.AttributionQuality == AttributionQualityState.Alert
                    ? L.Get("Attribution.Summary.QualityAlert")
                    : L.Get("Attribution.Summary.QualityDegraded");
            }
            if (failureText.Length > 0)
            {
                summary += L.Get("Attribution.Summary.RecentFailures");
            }
            return summary;
        }

        // 非运行态无技术明细,清空避免 ToolTip 残留过期指标
        ActualDiskAttributionStatusDetailText = null;
        return status.EtwState switch
        {
            EtwAttributionState.PermissionDenied => L.Format("Attribution.State.PermissionDenied", status.ErrorMessage),
            EtwAttributionState.Failed => L.Format("Attribution.State.Failed", status.ErrorMessage),
            EtwAttributionState.Stopped => status.StopFailures > 0
                ? L.Format("Attribution.State.StoppedWithFailures", failureText.TrimStart(' ', '·'))
                : L.Get("Attribution.State.Stopped"),
            _ => L.Get("Attribution.State.Disabled")
        };
    }

    /// <summary>
    /// 格式化分类错误摘要(工作包 B P1-2)。
    /// 输出格式:" · Rundown N · 停止 N · 快照 N · 最后:阶段@消息"
    /// 无失败时返回空字符串。
    /// </summary>
    private static string FormatFailureSummary(TraceHostStatus status)
    {
        if (status.StopFailures == 0 && string.IsNullOrEmpty(status.LastFailureStage))
            return string.Empty;

        var parts = new List<string>();
        if (status.RundownFailures > 0)
            parts.Add($"Rundown {status.RundownFailures}");
        if (status.ShutdownFailures > 0)
            parts.Add(L.Format("Attribution.Failure.Shutdown", status.ShutdownFailures));
        if (status.SnapshotFailures > 0)
            parts.Add(L.Format("Attribution.Failure.Snapshot", status.SnapshotFailures));

        var summary = parts.Count > 0 ? " · " + string.Join(" · ", parts) : string.Empty;

        // 附加最后错误(截断过长的消息)
        if (!string.IsNullOrEmpty(status.LastFailureStage))
        {
            var msg = status.LastFailureMessage;
            if (!string.IsNullOrEmpty(msg) && msg.Length > 60)
                msg = msg[..60] + "...";
            summary += L.Format(
                "Attribution.Failure.Last",
                status.LastFailureStage,
                msg ?? L.Get("Common.Unknown"));
        }
        return summary;
    }

    /// <summary>
    /// P0-7:格式化归因质量诊断信息(方案 §6 "unknown 的真实定位")。
    /// 显示未识别字节占比和归因质量状态,使用"未识别"而非内部值"&lt;unknown&gt;"。
    /// 仅在 TotalBytes > 0 时显示(无数据时不显示,避免误导)。
    /// 输出格式:" · 未识别 2.3%(质量:降级)"
    /// </summary>
    private static string FormatAttributionQuality(TraceHostStatus status)
    {
        if (status.TotalBytes <= 0) return string.Empty;

        var pct = status.LastWindowUnmappedRatio * 100;
        var qualityText = status.AttributionQuality switch
        {
            AttributionQualityState.Normal => L.Get("Attribution.Quality.Normal"),
            AttributionQualityState.Degraded => L.Get("Attribution.Quality.Degraded"),
            AttributionQualityState.Alert => L.Get("Attribution.Quality.Alert"),
            _ => L.Get("Attribution.Quality.Unknown")
        };
        return L.Format("Attribution.Quality.UnmappedLine", pct, qualityText);
    }

    /// <summary>
    /// 重建 CsvExporter:先释放旧实例(避免文件句柄泄漏),再按配置创建新实例。
    /// CsvExportEnabled=false 时不创建;构造异常降级为 null,不阻断主流程。
    /// ApplySettings 与 UpdateRuntimeSettings 共用此方法,避免重复代码(B5)。
    /// </summary>
    private void ReconfigureCsvExporter(AppSettings settings)
    {
        _csvExporter?.Dispose();
        _csvExporter = null;
        CsvWriteStatusText = null;
        if (!settings.CsvExportEnabled)
        {
            return;
        }
        try
        {
            _csvExporter = new CsvExporter(
                settings.ResolveCsvDirectory(),
                settings.CsvFlushInterval,
                settings.CsvMaxFileSizeBytes,
                settings.CsvMaxArchiveCount);
        }
        catch (Exception ex)
        {
            // 构造失败(目录无法创建等)降级为不写 CSV,记录到 error.log 供诊断
            _csvExporter = null;
            CsvWriteStatusText = L.Format("Status.CsvInitFailed", ex.Message);
            ErrorLogger.Log(ex, "MainViewModel.ReconfigureCsvExporter");
        }
    }

    /// <summary>
    /// 重建 ThresholdMonitor:按配置的读写阈值与连续次数构造。
    /// ApplySettings 与 UpdateRuntimeSettings 共用此方法(B5)。
    /// </summary>
    private void ReconfigureThresholdMonitor(AppSettings settings)
    {
        _thresholdMonitor = new ThresholdMonitor(
            settings.ReadThresholdBytesPerSec,
            settings.WriteThresholdBytesPerSec,
            settings.ThresholdConsecutiveCount);
    }

    /// <summary>
    /// 应用配置:构造聚合器、设置初始采样周期。
    /// 在 View 订阅事件之后调用,避免初始化触发 timer 重启。
    /// </summary>
    public void ApplySettings(AppSettings settings)
    {
        _settings = settings.Clone();
        _aggregator = new StatsAggregator(settings.SampleIntervalSeconds);
        if (_physicalAggregator is not null)
        {
            _physicalAggregator = new StatsAggregator(settings.SampleIntervalSeconds);
        }

        ReconfigureCsvExporter(settings);
        ReconfigureThresholdMonitor(settings);

        LoadAnomalyHistoryIfNeeded();
        _anomalyDetector = new AnomalyDetector(settings.AnomalyRules ?? new AnomalyRuleSettings());
        ApplyTimeSlotBaselineSetting();
        ApplyAnomalyRetention();
        RefreshAnomalyEventViewModels();

        // 启动时补算昨天的 daily_summary(若尚未生成)并清理 90 天前旧数据。
        // 放后台线程避免阻塞 UI;失败不影响监控主流程。
        _lastPurgeTime = DateTime.Now; // 避免运行期定期清理在启动后立即重复触发
        _lastSuppressionCleanupTime = DateTime.Now;
        // 设备计数校验状态来自上一次运行留下的对账结果:启用 SMART 时启动即恢复,不等下一轮采集;
        // 未启用 SMART 时这条调用会把药丸清空(界面与没启用该功能时一致)。
        RefreshDeviceVerificationBadges();
        _ = RunTrackedBackground(() =>
        {
            try
            {
                var yesterday = DateTime.Now.Date.AddDays(-1);
                if (!_historyStore.HasDailySummary(yesterday))
                {
                    _historyStore.GenerateDailySummary(yesterday);
                }
                _historyStore.PurgeOldData(retentionDays: _settings.MinuteRetentionDays);
            }
            catch
            {
                // 维护性操作失败不阻断
            }

            // 升级后首启库里还没有对账结论:补算最近一小段历史,让卡片不必等一整轮 SMART 采集。
            // 只在启用 SMART 时做(否则没有任何快照可判),窗口长度受限以免启动即扫全库。
            if (!_settings.Smart.Enabled) return;
            try
            {
                var now = DateTime.Now;
                ReconcileSmartWindows(now.Subtract(StartupReconcileLookback), now);
            }
            catch
            {
                // 派生数据,失败等下一轮采集自然补上
            }
        });

        // 进程采集周期独立于磁盘采集,View 据此设置进程 timer 间隔
        var processCollectionWasEnabled = ProcessCollectionEnabled;
        ProcessSampleIntervalSeconds = NormalizeProcessSampleInterval(settings.ProcessSampleIntervalSeconds);
        ProcessCollectionEnabled = settings.ProcessCollectionEnabled;
        if (!ProcessCollectionEnabled)
        {
            // 关闭进程采集时丢弃当前 app_disk 未闭合桶;重新启用后的首刷不得补写停用期间 backlog。
            DropAttributionBacklogOnPause();
            ProcessList.SetDisabled();
            _lastMinuteAccumulators.Clear();
            _appMinuteSpeedAggregators.Clear();
            Interlocked.Increment(ref _processSampleGeneration);
            // 原始差分基线同样作废,停用期间累计的字节不得进入重开后的首个样本。
            _processCollector?.DiscardRateBaseline();
        }
        else if (!processCollectionWasEnabled)
        {
            // 重开首帧只建立基线。
            _processCollector?.DiscardRateBaseline();
        }
        _settings.ProcessSampleIntervalSeconds = ProcessSampleIntervalSeconds;
        ProcessList.ApplySettings(_settings);
        AutoStartManager.SetEnabled(_settings.StartWithWindows);

        _settingsApplied = false;
        // M-10:规范化采样周期,避免损坏配置导致 MainWindow 构造时 TimeSpan.FromSeconds 崩溃
        SelectedSampleInterval = SettingsStore.NormalizeSampleInterval(settings.SampleIntervalSeconds);
        // 同步应用排行采样周期(此时 _settingsApplied=false,不触发 OnSelectedProcessSampleIntervalChanged 的保存)
        SelectedProcessSampleInterval = ProcessSampleIntervalSeconds;
        _settingsApplied = true;
        // P0-2a:据配置启停 ETW 高级精准定位(Enabled/TopN/Retention 变化时重启会话)
        RefreshOverviewProperties();
    }

    /// <summary>窗口加载后异步启动高级精准定位，避免构造期间阻塞 UI。</summary>
    public Task InitializeActualDiskAttributionAsync()
        => ApplyActualDiskAttributionSettingsAsync(_settings.ActualDiskAttribution.Clone());

    /// <summary>
    /// 首次启用 SMART 时使用的短重试入口。
    /// TraceHost 会在启动后立即调度首采样，但首个 IPC 拉取可能先于采集回调入队，
    /// 此时普通刷新会拿到空列表并等待下一次周期。仅首采样在短窗口内重试，
    /// 不改变正常的 SMART 周期刷新间隔。
    /// </summary>
    internal async Task RefreshSmartInitialSampleAsync(CancellationToken ct = default)
    {
        const int maxAttempts = 5;
        var previousSequenceNumber = _smartLastSequenceNumber;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            await RefreshSmartAsync(ct);

            if (_smartLastSequenceNumber != previousSequenceNumber)
            {
                return;
            }

            if (attempt + 1 < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
                previousSequenceNumber = _smartLastSequenceNumber;
            }
        }
    }

    /// <summary>
    /// SMART 定期刷新:从 TraceHost 拉取增量 SMART 快照并落库。
    /// 独立于 ETW 刷新(RefreshActualDiskAttributionAsync),但共用同一 IPC 连接。
    /// 失败设 SmartStatusText,不互相覆盖 ETW 状态。
    /// </summary>
    public async Task RefreshSmartAsync(CancellationToken ct = default)
    {
        // P2R-H3:捕获本次刷新所属的 SMART 检测代次;若期间禁用 SMART(代次递增),
        // 后台检测阶段必须放弃 hydration/落库/Commit,避免复活禁用后的旧内存状态。
        var smartWearGeneration = ReadSmartWearGeneration();
        var ipcClient = _ipcClient;
        if (ipcClient == null || !ipcClient.IsConnected)
        {
            // P1-3: SMART-only 模式下无 ETW 刷新路径恢复连接,需自行尝试重连。
            // ETW 模式下连接恢复由 RefreshActualDiskAttributionAsync 负责,这里不重复。
            if (!_etwAttributorLastEnabled && _smartLastEnabled && _launcher?.IsHostRunning == true)
            {
                var connected = await TryConnectIpcAsync(retryCount: 1, delayMs: 500, ct);
                if (ct.IsCancellationRequested) return;
                if (!connected)
                {
                    SmartStatusText = L.Format(
                        "Smart.Status.ConnectFailed",
                        ipcClient?.LastError ?? L.Get("Common.UnknownError"));
                    return;
                }
                ipcClient = _ipcClient;
                if (ipcClient == null || !ipcClient.IsConnected) return;
            }
            else
            {
                return;
            }
        }

        // M-24:SMART 刷新端到端串行门(跨 IPC 拉取 + 后台落库/检测/游标推进),
        // 避免后一轮在前一轮游标尚未推进时重复拉取同一批快照。
        try
        {
            await _smartPersistenceGate.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return; // 窗口关闭/暂停取消等待,按取消处理
        }

        try
        {
            // IPC 串行门:防止 ETW 刷新和 SMART 刷新在 await 间隙交叉读写同一管道
            bool gateAcquired;
            try
            {
                gateAcquired = await _ipcGate.WaitAsync(TimeSpan.FromSeconds(15), ct);
            }
            catch (OperationCanceledException)
            {
                return; // 窗口关闭/暂停取消等待,按取消处理
            }
            if (!gateAcquired)
            {
                return; // 闸门超时(>单请求 10s 超时),跳过本轮
            }

            // M-24:IPC 门只包住 IPC 请求本身;快照落库/告警检测/对账在 IPC 门释放后于后台执行,
            // 避免持 IPC 门做 SQLite IO。通过 await Task.Run 等待后台完成后再返回,
            // 保持 await RefreshSmartAsync() 的完成契约。
            List<History.SmartSnapshotRecord>? dbRecords = null;
            long nextSequence = _smartLastSequenceNumber;
            Guid? nextHostInstanceId = _smartLastHostInstanceId;
            IReadOnlyList<SuppressionRule> suppressionRulesSnapshot = Array.Empty<SuppressionRule>();
            AppSettings settingsSnapshot = new();
            try
            {
                // R-M12:等门期间客户端可能已被脱离/替换或取消,复检通过后才发 SMART 请求。
                if (!ReferenceEquals(ipcClient, _ipcClient) || !ipcClient.IsConnected || ct.IsCancellationRequested)
                {
                    return;
                }
                ipcClient.LastError = null;
                var snapshots = await ipcClient.GetSmartSnapshotsAsync(_smartLastSequenceNumber, ct);

                if (ipcClient.LastError != null)
                {
                    // IPC 失败:更新 SMART 状态文本,不覆盖 ETW 状态
                    SmartStatusText = L.Format("Smart.Status.DataFailed", ipcClient.LastError);
                    return;
                }

                if (snapshots.Count == 0)
                {
                    // 与 ETW 同款:空增量可能是采样未到,也可能是 TraceHost 重启后序号归零。
                    TraceHostStatus? smartStatus = null;
                    try { smartStatus = await ipcClient.GetStatusAsync(ct); }
                    catch (OperationCanceledException) { return; }

                    if (smartStatus != null
                        && _smartLastHostInstanceId is { } previousSmartHost
                        && previousSmartHost != smartStatus.HostInstanceId)
                    {
                        // Low:用局部 retrySeq 发起重试,成功前不提前改写共享游标,
                        // 避免取消/失败留下"序列号已归零但宿主尚未确认"的半更新状态。
                        const long retrySeq = 0;
                        try { snapshots = await ipcClient.GetSmartSnapshotsAsync(retrySeq, ct); }
                        catch (OperationCanceledException) { return; }
                        if (ipcClient.LastError != null)
                        {
                            SmartStatusText = L.Format("Smart.Status.DataFailed", ipcClient.LastError);
                            return;
                        }
                        if (snapshots.Count == 0)
                        {
                            // 重试成功确认新宿主暂无快照:推进宿主与序列号,避免下一轮仍用旧序号永久空增量。
                            _smartLastHostInstanceId = smartStatus.HostInstanceId;
                            _smartLastSequenceNumber = retrySeq;
                            return;
                        }
                    }
                    else
                    {
                        return;
                    }
                }

                // 落库:将 IPC SmartSnapshotRecord 中的 SmartDiskSnapshot 转为 DB SmartSnapshotRecord。
                // 游标推进(序列号 + HostInstanceId)推迟到 TryUpsertSmartSnapshots 成功后执行:
                // 提交失败时保留游标,下一轮按同一序号重拉重试,避免"游标已前进但快照/告警丢失"。
                dbRecords = new List<History.SmartSnapshotRecord>();
                nextSequence = _smartLastSequenceNumber;
                nextHostInstanceId = _smartLastHostInstanceId;
                foreach (var entry in snapshots)
                {
                    // HostInstanceId 变更检测(独立字段):TraceHost 重启后重置 SMART 序列号。
                    // 不能复用 ETW 的 _lastHostInstanceId:ETW 5s 刷新几乎总先更新它,
                    // 导致 SMART 路径检测不到变化 -> 序列号不重置 -> 永久不推进 -> 数据丢失。
                    if (nextHostInstanceId.HasValue && entry.HostInstanceId != nextHostInstanceId)
                    {
                        nextSequence = 0;
                    }
                    nextHostInstanceId = entry.HostInstanceId;

                    foreach (var disk in entry.Disks)
                    {
                        dbRecords.Add(new History.SmartSnapshotRecord
                        {
                            PhysicalSerial = disk.PhysicalSerial,
                            CapturedAt = entry.GeneratedAt.ToLocalTime(),
                            PowerOnHours = disk.PowerOnHours,
                            WearPercent = disk.WearPercent,
                            TotalBytesWritten = disk.TotalBytesWritten,
                            TotalBytesRead = disk.TotalBytesRead,
                            Transport = disk.Transport,
                            Model = disk.Model,
                            LogicalDrives = System.Text.Json.JsonSerializer.Serialize(disk.LogicalDrives),
                            Error = disk.Error
                        });
                    }
                    nextSequence = Math.Max(nextSequence, entry.SequenceNumber);
                }

                // 后台处理前在调用线程做快照,避免与设置/抑制规则变更并发读可变集合。
                suppressionRulesSnapshot = _suppressionRules.ToList();
                settingsSnapshot = _settings.Clone();
            }
            catch (OperationCanceledException)
            {
                // 窗口关闭/暂停时取消
            }
            catch (Exception ex)
            {
                SmartStatusText = L.Format("Smart.Status.RefreshFailed", ex.Message);
                ErrorLogger.Log(ex, "MainViewModel.RefreshSmartAsync");
            }
            finally
            {
                _ipcGate.Release();
            }

            if (dbRecords is null || dbRecords.Count == 0)
            {
                return;
            }

            try
            {
                await Task.Run(
                        () => PersistSmartSnapshots(
                            dbRecords,
                            nextSequence,
                            nextHostInstanceId,
                            suppressionRulesSnapshot,
                            settingsSnapshot,
                            smartWearGeneration),
                        ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 窗口关闭/暂停时取消
            }
            catch (Exception ex)
            {
                var message = L.Format("Smart.Status.RefreshFailed", ex.Message);
                _dispatch(() => SmartStatusText = message);
                ErrorLogger.Log(ex, "MainViewModel.RefreshSmartAsync");
            }
        }
        finally
        {
            _smartPersistenceGate.Release();
        }
    }

    /// <summary>
    /// M-24:在后台线程完成 SMART 快照落库、磨损告警检测与对账。
    /// 游标仅在快照落库与告警检测均成功后推进;UI 属性更新统一通过 _dispatch 回到 UI 线程。
    /// </summary>
    private void PersistSmartSnapshots(
        List<History.SmartSnapshotRecord> dbRecords,
        long nextSequence,
        Guid? nextHostInstanceId,
        IReadOnlyList<SuppressionRule> suppressionRulesSnapshot,
        AppSettings settingsSnapshot,
        int smartWearGeneration)
    {
        // 快照事务成功后才进入告警检测;失败保留游标、本轮跳过检测,
        // 下一轮用同一快照重试(IPC 增量按序号拉取,游标未推进自然重拉)。
        if (!_historyStore.TryUpsertSmartSnapshots(dbRecords))
        {
            var failedMessage = L.Get("Smart.Status.SnapshotPersistFailed");
            _dispatch(() => SmartStatusText = failedMessage);
            ErrorLogger.Log(new InvalidOperationException("SMART 快照落库失败,游标未推进,等待下一轮重试"),
                "MainViewModel.RefreshSmartAsync");
            return;
        }

        var errorRecords = dbRecords.Where(record => !string.IsNullOrWhiteSpace(record.Error)).ToList();
        string statusText;
        if (errorRecords.Count == 0)
        {
            statusText = L.Format("Smart.Status.Healthy", dbRecords.Count);
        }
        else
        {
            var firstError = errorRecords[0].Error;
            statusText = errorRecords.Count == dbRecords.Count
                ? L.Format("Smart.Status.ReadFailed", errorRecords.Count, firstError)
                : L.Format("Smart.Status.PartialFailed", dbRecords.Count - errorRecords.Count, errorRecords.Count, firstError);
        }
        _dispatch(() => SmartStatusText = statusText);

        // 磨损告警检测闭环:快照成功且检测闭环完成(含无变化)才推进游标。
        // 检测未完成(hydration 失败/告警落库失败)时保留游标,下一轮 IPC 按原序号重拉
        // 同一批次:快照落库幂等、告警 id 确定性重算同 id、upsert 幂等覆盖,不丢告警。
        // 检测失败路径已在 RunSmartWearDetection 内设置可诊断降级文案(覆盖上方正常文案)。
        if (!RunSmartWearDetection(dbRecords, suppressionRulesSnapshot, settingsSnapshot, smartWearGeneration))
        {
            return;
        }
        _smartLastHostInstanceId = nextHostInstanceId;
        _smartLastSequenceNumber = nextSequence;

        // 对账挂在游标推进之后:快照与告警闭环都已完成,这里只补派生的窗口判定。
        ReconcileSmartWindows(
            dbRecords.Min(r => r.CapturedAt).AddSeconds(-1),
            dbRecords.Max(r => r.CapturedAt).AddSeconds(1));
    }

    public AppSettings CreateSettingsSnapshot()
    {
        return _settings.Clone();
    }

    /// <summary>P2R-H3:读取当前 SMART 检测代次(锁内保证可见性)。</summary>
    private int ReadSmartWearGeneration()
    {
        lock (_smartWearGate)
        {
            return _smartWearGeneration;
        }
    }

    /// <summary>P2R-H3:后台检测阶段核对代次是否仍与发起刷新时一致(禁用后不复活旧状态)。</summary>
    private bool IsSmartWearGenerationCurrent(int smartWearGeneration)
    {
        lock (_smartWearGate)
        {
            return _smartWearGeneration == smartWearGeneration;
        }
    }

    /// <summary>
    /// SMART 磨损告警检测闭环(hydration → Detect → 变化落库 → Commit → 通知)。
    /// M-24:该方法由后台任务执行(不持有 IPC 门),UI 属性变更与通知派发统一经 _dispatch 回到 UI 线程。
    /// HistoryStore 自带线程锁,告警变化量级极小。
    /// </summary>
    /// <param name="dbRecords">本轮已成功落库的快照(快照事务已提交)。</param>
    /// <param name="suppressionRulesSnapshot">调用线程预先拷贝的抑制规则快照,避免与 UI 线程修改并发读取。</param>
    /// <param name="settingsSnapshot">调用线程预先克隆的设置快照,保证阈值/通知开关判定一致。</param>
    /// <returns>
    /// true = 检测闭环完成(含无需检测的 changes.Count==0),调用方可推进 SMART 游标;
    /// false = 检测未完成(hydration 失败或告警变化落库失败),调用方必须保留游标,
    /// 下一轮 IPC 按原序号重拉同一批次重试(检测 id 由 (serial, detected_at) 确定性派生,
    /// 重算同 id、upsert 幂等覆盖,不重复创建告警)。
    /// </returns>
    private bool RunSmartWearDetection(
        IReadOnlyList<History.SmartSnapshotRecord> dbRecords,
        IReadOnlyList<SuppressionRule> suppressionRulesSnapshot,
        AppSettings settingsSnapshot,
        int smartWearGeneration)
    {
        // P2R-H3:检测器与 hydration 标记统一由 _smartWearGate 保护;锁内只做内存读写,
        // SQLite IO 与 _dispatch 一律在锁外执行,避免死锁/长阻塞。
        // 1) hydration:首次启用/启动或 SMART 重新启用后,先从 smart_alerts 恢复 Active 状态,
        //    避免程序重启/TraceHost 重启/连接重建后重复创建并通知同一告警。
        bool needHydration;
        lock (_smartWearGate)
        {
            if (_smartWearGeneration != smartWearGeneration)
            {
                // SMART 已禁用(代次变化):在途检测立即作废,不恢复/不提交任何内存状态。
                return false;
            }
            needHydration = !_smartAlertHydrated;
        }

        if (needHydration)
        {
            if (_historyStore.TryQueryActiveSmartAlerts(out var activeAlerts))
            {
                lock (_smartWearGate)
                {
                    if (_smartWearGeneration != smartWearGeneration)
                    {
                        return false;
                    }
                    _smartWearDetector.RestoreActive(activeAlerts);
                    _smartAlertHydrated = true;
                }
            }
            else
            {
                if (!IsSmartWearGenerationCurrent(smartWearGeneration))
                {
                    return false;
                }
                // 数据库不可用或查询失败:本轮跳过告警检测,显示可诊断的降级文案,下一轮重试。
                // 不能把失败误判为空表——否则会重复创建/通知同一 Active 告警。
                var unavailableText = L.Get("Smart.Status.AlertUnavailable");
                _dispatch(() => SmartStatusText = unavailableText);
                return false;
            }
        }

        // 2) 阈值每次从本轮设置快照读取(设置保存后下次快照自然生效,无需重启)。
        var threshold = settingsSnapshot.Smart.WearThresholdPercent;
        var critical = settingsSnapshot.Smart.WearCriticalPercent;
        if (threshold < 0 || critical > 100 || threshold >= critical)
        {
            // 防御:非法阈值回退默认(正常路径已被 SettingsStore.NormalizeSmart 兜底),
            // 避免单次损坏配置让整个 SMART 刷新链路报错。
            threshold = 80;
            critical = 95;
        }

        // 3) 检测:抑制规则使用调用线程已做的深快照(检测器不读 DB、
        //    不共享可变 List,UI 查询线程可安全并发)。
        IReadOnlyList<SmartAlertChange> changes;
        lock (_smartWearGate)
        {
            if (_smartWearGeneration != smartWearGeneration)
            {
                return false;
            }
            changes = _smartWearDetector.Detect(dbRecords, suppressionRulesSnapshot, threshold, critical);
        }
        if (changes.Count == 0) return IsSmartWearGenerationCurrent(smartWearGeneration);

        // 4) 变化落库(同步小事务):成功才 Commit 检测器状态;失败保留旧状态与游标,
        //    下一轮 Detect 重算同一变化(upsert 同 id 幂等覆盖),不静默丢告警。
        //    落库前核对代次:禁用后在途检测不得继续写告警。
        if (!IsSmartWearGenerationCurrent(smartWearGeneration))
        {
            return false;
        }
        if (!_historyStore.TryUpsertSmartAlerts(changes.Select(c => c.Alert).ToList()))
        {
            if (!IsSmartWearGenerationCurrent(smartWearGeneration))
            {
                return false;
            }
            var persistFailedText = L.Get("Smart.Status.AlertPersistFailed");
            _dispatch(() => SmartStatusText = persistFailedText);
            ErrorLogger.Log(new InvalidOperationException("SMART 告警变化落库失败,检测器状态未提交,游标保留,下一轮重试"),
                "MainViewModel.RunSmartWearDetection");
            return false;
        }
        lock (_smartWearGate)
        {
            if (_smartWearGeneration != smartWearGeneration)
            {
                // 禁用已发生:DB 可能已落库,但绝不提交内存状态/复活检测器状态。
                return false;
            }
            _smartWearDetector.Commit(changes);
        }
        if (!IsSmartWearGenerationCurrent(smartWearGeneration))
        {
            return false;
        }

        // 5) 通知:气泡与状态栏独立。关闭气泡时仍可写状态栏;两者都关则仅落库。
        var alertMessages = changes
            .Where(change => change.Action is SmartAlertAction.Created or SmartAlertAction.Upgraded)
            .Select(change => BuildSmartAlertNotification(change, settingsSnapshot.Smart))
            .ToList();
        if (settingsSnapshot.NotifyInStatusBar && alertMessages.Count > 0)
        {
            var statusBarMessage = alertMessages[0];
            _dispatch(() => AnomalyStatusBarText = statusBarMessage);
        }
        if (!settingsSnapshot.NotifyByTrayBalloon) return true;
        var pendingNotifications = changes
            .Where(change => change.Action is SmartAlertAction.Created or SmartAlertAction.Upgraded)
            .ToList();
        if (pendingNotifications.Count == 0) return true;
        _dispatch(() =>
        {
            var notifiedIds = new List<string>();
            foreach (var change in pendingNotifications)
            {
                try
                {
                    // 处理器(托盘气泡)异常不得破坏 SMART 刷新:逐条捕获并记日志。
                    SmartAlertRequested?.Invoke(this, BuildSmartAlertNotification(change, settingsSnapshot.Smart));
                    notifiedIds.Add(change.Alert.Id);
                }
                catch (Exception ex)
                {
                    ErrorLogger.Log(ex, "MainViewModel.SmartAlertRequested");
                }
            }
            if (notifiedIds.Count > 0)
            {
                // Invoke 未抛异常后写 NotifiedAt;失败只记日志(HistoryStore 内部已记),不重新派发,
                // 避免托盘异常造成重复通知。
                _historyStore.TryMarkSmartAlertsNotified(notifiedIds, DateTime.Now);
            }
        });
        return true;
    }

    /// <summary>
    /// 构造 SMART 磨损告警通知文案(克制、不恐吓,品牌人格):
    /// 新建:「磁盘 X 磨损% 已达 N%(阈值 T%),建议关注」;升级:「磁盘 X 磨损% 已升至 N%,达到高危阈值 C%」。
    /// </summary>
    private static string BuildSmartAlertNotification(SmartAlertChange change, SmartSettings smartSettings)
    {
        var alert = change.Alert;
        var label = string.IsNullOrWhiteSpace(alert.Model) ? alert.PhysicalSerial : alert.Model;
        return change.Action == SmartAlertAction.Upgraded
            ? L.Format("Smart.Alert.Upgraded", label, alert.WearPercent, smartSettings.WearCriticalPercent)
            : L.Format("Smart.Alert.Created", label, alert.WearPercent, smartSettings.WearThresholdPercent);
    }

    /// <summary>
    /// 忽略此盘(Task 6 UI 调用):创建永久抑制规则(TargetType="Disk", TargetValue=physical_serial,
    /// 无过期;设置页可撤销)并即时闭合该盘当前 Active 告警(Suppressed 行更新 + SuppressedAt)。
    /// 抑制规则值域纪律:SMART 规则 TargetValue 是 physical_serial,与异常事件逻辑盘符值域不同,互不干扰。
    /// 闭合优先走检测器内存状态(Suppress);检测器无该盘状态(尚未 hydration 或该盘本无内存状态)时
    /// 从 DB 兜底查询该序列号 Active 告警并闭合,保证 hydration 完成前点击"忽略此盘"也能立即生效。
    /// 返回 true 表示规则写入 + Active 告警闭合均成功;失败不改变内存规则/检测器状态。
    /// </summary>
    public bool IgnoreSmartDiskAlert(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return false;

        var rule = new SuppressionRule
        {
            TargetType = "Disk",
            TargetValue = serial,
            Type = null,
            Direction = null,
            ExpiresAt = null // 永久:磨损不会短期恢复,Snooze 语义不适用
        };
        IReadOnlyList<SuppressionRule> replacedRules;
        if (!UpsertSuppressionRuleWithDedup(rule, out replacedRules))
        {
            ErrorLogger.Log(new InvalidOperationException("忽略 SMART 盘失败:无法写入抑制规则"),
                "MainViewModel.IgnoreSmartDiskAlert");
            return false;
        }

        try
        {
            // P2R-H3:检测器内存读写统一在 _smartWearGate 内完成;DB 查询/落库在锁外执行。
            // 已有 Active → Suppressed 变化(更新原行 + SuppressedAt);无 Active → 清理该盘易失状态。
            int smartWearGeneration;
            IReadOnlyList<SmartAlertChange>? changes;
            bool fromDetector;
            lock (_smartWearGate)
            {
                smartWearGeneration = _smartWearGeneration;
                changes = _smartWearDetector.Suppress(serial, DateTime.Now);
                fromDetector = changes is { Count: > 0 };
            }

            if (!fromDetector)
            {
                // 检测器无该盘内存状态(未 hydration 或该盘本无状态):从 DB 兜底闭合,
                // 避免 DB Active 行一直保持 Active 直到下次新快照。
                changes = TryBuildSuppressedChangesFromDb(serial, out var dbQueryFailed);
                if (dbQueryFailed)
                {
                    // DB 查询失败:无法确认/闭合 Active 告警,视为闭合失败(与现有失败语义一致)。
                    ErrorLogger.Log(new InvalidOperationException("忽略 SMART 盘失败:无法查询 Active 告警"),
                        "MainViewModel.IgnoreSmartDiskAlert");
                    RollbackIgnoredRule(rule, replacedRules);
                    return false;
                }
            }

            if (changes is { Count: > 0 })
            {
                if (!_historyStore.TryUpsertSmartAlerts(changes.Select(c => c.Alert).ToList()))
                {
                    // 告警闭合落库失败:回滚刚写入的抑制规则,保持"失败不改变内存规则/检测器"语义;
                    // 检测器状态未 Commit,保持旧态(若变化来自检测器)。
                    ErrorLogger.Log(new InvalidOperationException("忽略 SMART 盘失败:告警闭合落库失败"),
                        "MainViewModel.IgnoreSmartDiskAlert");
                    RollbackIgnoredRule(rule, replacedRules);
                    return false;
                }
                if (fromDetector)
                {
                    // 仅检测器来源的变化需要 Commit 内存状态;DB 兜底来源无需 Commit
                    // (检测器本无该盘状态,且规则已写入内存列表,下次 Detect 命中规则不重建告警)。
                    // 若期间 SMART 已禁用(代次变化),检测器状态已被 ClearVolatileState 清理,不得再 Commit 复活。
                    lock (_smartWearGate)
                    {
                        if (_smartWearGeneration == smartWearGeneration)
                        {
                            _smartWearDetector.Commit(changes);
                        }
                    }
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "MainViewModel.IgnoreSmartDiskAlert");
            return false;
        }
    }

    /// <summary>
    /// DB 兜底:检测器无该盘内存状态时,查询该序列号仍 Active 的告警并构造 Suppressed 更新行。
    /// 保留原 Model/WearPercent/Severity/DetectedAt/NotifiedAt;Status=Suppressed,SuppressedAt=now。
    /// </summary>
    /// <returns>null = 未找到 Active 告警(无需闭合,属正常);out dbQueryFailed=true 表示查询失败(视为闭合失败)。</returns>
    private IReadOnlyList<SmartAlertChange>? TryBuildSuppressedChangesFromDb(string serial, out bool dbQueryFailed)
    {
        dbQueryFailed = false;
        if (!_historyStore.TryQueryActiveSmartAlerts(out var activeAlerts))
        {
            dbQueryFailed = true;
            return null;
        }
        var now = DateTime.Now;
        var key = serial.Trim();
        var active = activeAlerts.FirstOrDefault(a =>
            a.Status == SmartAlertStatus.Active
            && !string.IsNullOrWhiteSpace(a.PhysicalSerial)
            && string.Equals(a.PhysicalSerial.Trim(), key, StringComparison.OrdinalIgnoreCase));
        if (active is null) return null;

        var updated = new SmartAlertRecord
        {
            Id = active.Id,
            PhysicalSerial = active.PhysicalSerial,
            Model = active.Model,
            WearPercent = active.WearPercent,
            Severity = active.Severity,
            Status = SmartAlertStatus.Suppressed,
            DetectedAt = active.DetectedAt,
            RecoveredAt = active.RecoveredAt,
            SuppressedAt = now,
            NotifiedAt = active.NotifiedAt
        };
        return new[] { new SmartAlertChange(updated, SmartAlertAction.Suppressed) };
    }

    /// <summary>
    /// 忽略失败时恢复规则替换前的 DB + 内存状态。
    /// UpsertSuppressionRuleWithDedup 会先删除同语义旧行,因此不能只删除新规则;
    /// 必须在事务中恢复全部被替换旧行,否则已有抑制规则会在失败路径下丢失。
    /// 检测器状态未 Commit,保持旧态。
    /// </summary>
    private void RollbackIgnoredRule(
        SuppressionRule rule,
        IReadOnlyList<SuppressionRule> replacedRules)
    {
        if (!_historyStore.RestoreSuppressionRuleReplacement(rule, replacedRules))
        {
            ErrorLogger.Log(new InvalidOperationException("忽略 SMART 盘失败:抑制规则回滚失败"),
                "MainViewModel.RollbackIgnoredRule");
            return;
        }
        _suppressionRules.RemoveAll(r => r.SemanticKey() == rule.SemanticKey());
        _suppressionRules.AddRange(replacedRules);
    }

    /// <summary>
    /// 尝试标记"关闭即最小化到托盘"首次提示已展示,并持久化到 settings.json。
    /// 已为 true 时幂等返回 true（不重复保存）。
    /// Save 失败时回滚内存标志并返回 false，保留 SettingsStore 自己的日志。
    /// </summary>
    public bool TryMarkCloseToTrayHintShown()
    {
        if (_settings.CloseToTrayHintShown)
        {
            return true;
        }
        _settings.CloseToTrayHintShown = true;
        if (SettingsStore.Save(_settings))
        {
            return true;
        }
        // 持久化失败：回滚内存标志，不阻塞后续重试
        _settings.CloseToTrayHintShown = false;
        return false;
    }

    /// <summary>WP4:供 ThemeSettingsCoordinator 回滚当前运行时 settings.Theme 到旧值。</summary>
    internal void RollbackRuntimeTheme(string theme)
    {
        _settings.Theme = theme;
    }

    public async Task AddOrUpdateApplicationRuleAsync(ApplicationAnomalyRuleSettings rule)
    {
        var next = _settings.Clone();
        next.AnomalyRules ??= new AnomalyRuleSettings();
        next.AnomalyRules.ApplicationRules ??= new List<ApplicationAnomalyRuleSettings>();
        next.AnomalyRules.ApplicationRules.RemoveAll(existing =>
            IsSameApplicationRule(existing, rule));
        next.AnomalyRules.ApplicationRules.Add(rule.Clone());
        await UpdateRuntimeSettingsAsync(next);
    }

    public async Task<SettingsPersistResult> UpdateRuntimeSettingsAsync(AppSettings settings)
    {
        var normalized = settings.Clone();
        normalized.ProcessSampleIntervalSeconds = NormalizeProcessSampleInterval(normalized.ProcessSampleIntervalSeconds);
        normalized.SampleIntervalSeconds = SettingsStore.NormalizeSampleInterval(normalized.SampleIntervalSeconds);
        normalized.CsvFlushInterval = normalized.CsvFlushInterval < 1 ? 1 : normalized.CsvFlushInterval;
        // R-M7:运行期保存与启动 Load() 共用同一套异常规则规范化(去重/Trim/空项清理),
        // 避免运行态规则与重启后读回结果不一致。
        SettingsStore.NormalizeAnomalyRules(normalized);

        var processCollectionWasEnabled = _settings.ProcessCollectionEnabled;
        var processChanged = normalized.ProcessCollectionEnabled != _settings.ProcessCollectionEnabled
            || normalized.ProcessSampleIntervalSeconds != _settings.ProcessSampleIntervalSeconds;
        // P2:磁盘采样周期此前只在顶部 ComboBox 变更路径同步运行态,
        // "恢复默认"等设置保存路径改变 SampleIntervalSeconds 后聚合器/磁盘 timer/ComboBox
        // 仍用旧周期,直到重启才生效——此处捕获变化,下方统一同步。
        var diskIntervalChanged = normalized.SampleIntervalSeconds != _settings.SampleIntervalSeconds;

        // SMART 禁用检测:本方法是 SMART Enabled 保存路径,在覆盖 _settings 前捕获旧值,
        // 用于 true→false 时清除检测器易失状态(见下方 _settings = normalized 之后的处理)。
        var smartEnabledBefore = _settings.Smart.Enabled;
        // M-22:捕获时段基线的旧规则,用于判断是否需要立即刷新基线(不沿用 60 分钟节流)。
        var timeSlotBaselineWasEnabled = _settings.AnomalyRules?.TimeSlotBaselineEnabled == true;
        var timeSlotLookbackDaysBefore = _settings.AnomalyRules?.TimeSlotLookbackDays;

        // WP4:关闭 NotifyInStatusBar 时清理残留的旧 AnomalyStatusBarText
        if (!normalized.NotifyInStatusBar && AnomalyStatusBarText is not null)
        {
            AnomalyStatusBarText = null;
        }

        _settings = normalized;

        if (smartEnabledBefore != normalized.Smart.Enabled)
        {
            // SMART 开关当场改变 → 药丸立刻跟着走:关掉即清空(不等 24 小时过期),
            // 重新启用即用库里既有结论恢复,不必等下一轮采集。
            RefreshDeviceVerificationBadges();
        }

        if (smartEnabledBefore && !normalized.Smart.Enabled)
        {
            // SMART 禁用(Enabled true→false):清检测器易失状态并重置 hydration 标记,
            // 重新启用后下次检测前重新 hydration。不得把 DB 中 Active 告警标为 Recovered——
            // Active 状态保留,重新启用后继续去重(不重复创建/通知)。
            // TraceHost 停止/重启、IPC 重连、全局暂停均不清除 Active 状态。
            // P2R-H3:锁内递增代次使在途后台检测作废,避免其在禁用后 Commit/RestoreActive
            // 复活过期内存状态;检测器读写统一受 _smartWearGate 保护。
            lock (_smartWearGate)
            {
                _smartWearGeneration++;
                _smartWearDetector.ClearVolatileState();
                _smartAlertHydrated = false;
            }
        }

        if (processChanged && !normalized.ProcessCollectionEnabled)
        {
            // 设置页关闭进程采集时立即丢弃内存 backlog,并让恢复后的首刷继续丢弃旧窗口。
            DropAttributionBacklogOnPause();
        }

        ReconfigureCsvExporter(_settings);
        ReconfigureThresholdMonitor(_settings);
        // H-05:用带 events 的重载,使已删除/停用应用规则的残留 Active 事件被恢复并清理状态。
        var settingsChangedEvents = new List<AnomalyEvent>();
        _anomalyDetector.UpdateSettings(
            _settings.AnomalyRules ?? new AnomalyRuleSettings(),
            _anomalyHistory,
            settingsChangedEvents);
        ApplyAnomalyRetention();
        // M-22:设置热重载同步时段基线:新开启或回看天数变化时清节流时间戳立即生效,
        // 其余情况沿用既有 60 分钟节流(ApplyTimeSlotBaselineSetting 内部判定)。
        var timeSlotRulesAfter = _settings.AnomalyRules;
        if (timeSlotRulesAfter?.TimeSlotBaselineEnabled == true
            && (!timeSlotBaselineWasEnabled
                || timeSlotRulesAfter.TimeSlotLookbackDays != timeSlotLookbackDaysBefore))
        {
            _lastBaselineRefresh = DateTime.MinValue;
        }
        ApplyTimeSlotBaselineSetting();
        // H-07:Days 模式时把异常保留策略同步到 SQLite,使历史页展示与设置一致;
        // Count 模式 DB 无对应语义(按条数裁剪仅适用于内存列表)。
        // 注意:异常保留天数只影响 anomaly_events。分钟级明细/会话等表由 PurgeOldData
        // 按 90 天维护策略清理(启动 + 每 6 小时),不得在此复用异常保留天数,
        // 否则默认 30 天设置会静默删除 30-90 天的分钟级历史(F-01 修复)。
        var retentionRules = _settings.AnomalyRules ?? new AnomalyRuleSettings();
        if (!string.Equals(retentionRules.RetentionMode, "Count", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                _historyStore.PurgeAnomalyEvents(Math.Max(1, retentionRules.RetentionDays));
                // SMART 独立保留策略:365 天,不受异常保留策略影响
                _historyStore.PurgeSmartData(retentionDays: 365);
            }
            catch { /* DB 清理失败不阻断设置保存 */ }
        }
        // H-05:若有规则状态变更(被恢复的事件),持久化并刷新 UI
        if (settingsChangedEvents.Count > 0)
        {
            var historyCopy = _anomalyHistory.Select(CloneAnomalyEvent).ToList();
            _ = PersistAnomalyHistoryAsync(historyCopy);
        }
        RefreshAnomalyEventViewModels();

        ProcessSampleIntervalSeconds = _settings.ProcessSampleIntervalSeconds;
        ProcessCollectionEnabled = _settings.ProcessCollectionEnabled;
        ProcessList.ApplySettings(_settings);
        var autoStartOk = AutoStartManager.SetEnabled(_settings.StartWithWindows);

        // 同步顶部采样 ComboBox(临时关闭守卫,避免 OnSelectedSampleIntervalChanged/
        // OnSelectedProcessSampleIntervalChanged 重复保存;SettingsStore.Save 在下方统一执行)
        _settingsApplied = false;
        SelectedSampleInterval = _settings.SampleIntervalSeconds;
        SelectedProcessSampleInterval = ProcessSampleIntervalSeconds;
        _settingsApplied = true;

        var saveOk = SettingsStore.Save(_settings);

        if (!ProcessCollectionEnabled)
        {
            ProcessList.SetDisabled();
            _lastMinuteAccumulators.Clear();
            _appMinuteSpeedAggregators.Clear();
            Interlocked.Increment(ref _processSampleGeneration);
            // 兜底:停用期间任何在途采样完成后都不得把旧基线写回。
            _processCollector?.DiscardRateBaseline();
        }
        else if (processChanged && !processCollectionWasEnabled)
        {
            // 重开首帧只建立基线,不把停用期间累计的字节算进历史。
            _processCollector?.DiscardRateBaseline();
        }

        if (processChanged)
        {
            ProcessCollectionSettingsChanged?.Invoke(this, EventArgs.Empty);
        }
        // P2:磁盘采样周期变化时同步运行态(聚合器周期 + 就绪状态 + 通知 MainWindow 重配磁盘 timer),
        // 与 OnSelectedSampleIntervalChanged 的 ComboBox 路径保持一致。
        if (diskIntervalChanged)
        {
            if (_aggregator is not null)
            {
                _aggregator.SampleIntervalSeconds = _settings.SampleIntervalSeconds;
            }
            if (_physicalAggregator is not null)
            {
                _physicalAggregator.SampleIntervalSeconds = _settings.SampleIntervalSeconds;
            }
            ResetMonitoringReadyState();
            SampleIntervalChanged?.Invoke(this, EventArgs.Empty);
        }
        // P0-2a:据配置启停 ETW 高级精准定位 + SMART 只读采集(Enabled/TopN/Retention/SMART 变化时重启 TraceHost)
        await ApplyActualDiskAttributionSettingsAsync(_settings.ActualDiskAttribution.Clone());
        // SMART 设置变更通知(供 MainWindow 重配 _smartTimer 间隔与启停)
        SmartSettingsChanged?.Invoke(this, EventArgs.Empty);
        RefreshOverviewProperties();

        // A3:返回保存与自启结果,供调用方(SettingsWindow 确定按钮)弹框提示用户
        return new SettingsPersistResult(saveOk, autoStartOk);
    }

    /// <summary>
    /// 同步刷新:仅用于启动预热与 Start/SampleIntervalChanged 立即触发
    /// (首轮返回空集;丢弃基线后的首轮返回 0 速率占位样本)。
    /// 周期性采集走 RefreshAsync 后台线程,避免阻塞 UI。
    /// </summary>
    [RelayCommand]
    public void Refresh()
    {
        // 物理盘与卷采集相互独立:任一路径失败都不阻断另一条。
        RefreshPhysicalDisksSync();
        if (_collector is null)
        {
            StatusText = L.Get("Status.CollectorNotReady");
            return;
        }
        if (_aggregator is null)
        {
            StatusText = L.Get("Status.AggregatorNotReady");
            return;
        }

        IReadOnlyList<DiskSample> samples;
        try
        {
            samples = _collector.GetSamples();
        }
        catch (Exception ex)
        {
            ReportDiskCollectFailure(ex.Message);
            return;
        }
        ReportDiskCollectSuccess();
        ApplySamples(samples);
    }

    /// <summary>
    /// 后台线程采样:仅 GetSamples 在 Task.Run 中执行(读性能计数器有开销),
    /// await 切回 UI 线程后调用 ApplySamples 做聚合/阈值/CSV,保证这些非线程安全组件单线程访问。
    /// 性能计数器实例非线程安全,由调用方(MainWindow 的 _diskRefreshing 重入保护)确保不并发调用。
    /// </summary>
    public async Task RefreshAsync()
    {
        // 物理与卷两路采样共用同一暂停/重置世代:任一 await 期间世代变化都不得继续应用。
        var generation = Volatile.Read(ref _physicalSampleGeneration);
        // 物理盘采样不依赖卷采集器;先独立读取并应用,再走原有卷/应用链路。
        await RefreshPhysicalDisksAsync();
        if (_disposing || IsPaused
            || generation != Volatile.Read(ref _physicalSampleGeneration)) return;
        if (_collector is null)
        {
            StatusText = L.Get("Status.CollectorNotReady");
            return;
        }
        if (_aggregator is null)
        {
            StatusText = L.Get("Status.AggregatorNotReady");
            return;
        }

        // 捕获局部引用避免 await 期间 _collector 被替换(理论上不会,防御性写法)
        var collector = _collector;
        IReadOnlyList<DiskSample>? samples = null;
        string? error = null;
        try
        {
            await RunTrackedBackground(() =>
            {
                try
                {
                    samples = collector.GetSamples();
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
            });
        }
        catch (OperationCanceledException) when (_disposing)
        {
            return;
        }

        if (_disposing || IsPaused
            || generation != Volatile.Read(ref _physicalSampleGeneration)) return;

        // await 完成后回到 UI 线程(SynchronizationContext 自动调度),后续聚合/阈值/CSV 在 UI 线程做
        if (error is not null)
        {
            ReportDiskCollectFailure(error);
            return;
        }
        if (samples is null)
        {
            return;
        }
        ReportDiskCollectSuccess();
        ApplySamples(samples);
    }

    /// <summary>
    /// F-06:运行期采集失败此前只写入无任何 XAML 绑定的孤儿属性 StatusText,
    /// 性能计数器持续故障时状态条永远停留"正在检测磁盘活动…",构成无提示死胡同。
    /// 现连续失败达到阈值后写入 DiskCollectorErrorText,经 StatusWarningText 聚合通道
    /// 在状态栏持续可见;恢复成功后自动清除(仅清除本路径写入的运行期错误,
    /// 不影响启动路径 MainWindow 写入的"采集器不可用"——该场景下无采集成功可言)。
    /// </summary>
    private void ReportDiskCollectFailure(string message)
    {
        StatusText = L.Format("Status.CollectFailed", message);
        _consecutiveDiskCollectFailures++;
        if (_consecutiveDiskCollectFailures == DiskCollectFailureWarningThreshold)
        {
            ErrorLogger.Log(new InvalidOperationException($"磁盘采集连续 {_consecutiveDiskCollectFailures} 次失败:{message}"),
                "MainViewModel.ReportDiskCollectFailure");
        }
        if (_consecutiveDiskCollectFailures >= DiskCollectFailureWarningThreshold)
        {
            DiskCollectorErrorText = L.Format("Status.DiskCollectPersistentFailure", message);
        }
    }

    private void ReportDiskCollectSuccess()
    {
        if (_consecutiveDiskCollectFailures == 0)
        {
            return;
        }
        _consecutiveDiskCollectFailures = 0;
        DiskCollectorErrorText = null;
    }

    /// <summary>
    /// 把一批采样纳入聚合器并刷新 UI:累计量累加、DiskViewModel 更新、CSV 写入、阈值监控、顶部提示。
    /// 由 Refresh(同步预热)与 RefreshAsync(后台采样后)在 UI 线程调用。
    /// </summary>
    private void ApplySamples(IReadOnlyList<DiskSample> samples)
    {
        var aggregator = _aggregator;
        if (aggregator is null)
        {
            return;
        }

        try
        {
            // 采集器首次调用返回空集(预热阶段),不更新 UI 数据,只更新状态文案
            if (samples.Count == 0 && Disks.Count == 0)
            {
                StatusText = L.Get("Status.WarmingUp");
                return;
            }

            // WP4:收到首个有效采样(count>0 即有效,零速率也算)后标记监控就绪,
            // 驱动顶部状态灯从灰色"正在检测…"切换为绿色"监控正常"。
            if (samples.Count > 0)
            {
                _hasReceivedValidDiskSample = true;
            }

            // 先纳入聚合器(更新累计量与速度序列),统一获取一次累计量供 CSV 与 VM 使用
            foreach (var s in samples)
            {
                aggregator.AddSample(s);
                // Fix-6:维护按盘分钟内速度聚合(峰值取 MAX、均值累加、样本数++),
                // 供 RecordDiskMinuteSnapshot 落盘时使用,取代 ReadSpeedSeries 末值近似。
                if (!_diskMinuteAggregators.TryGetValue(s.DiskId, out var minAgg))
                {
                    minAgg = new DiskMinuteSpeedAggregator();
                    _diskMinuteAggregators[s.DiskId] = minAgg;
                }
                minAgg.Update(s.ReadBytesPerSec, s.WriteBytesPerSec);
            }
            var accs = aggregator.GetAccumulators();

            // 收集本周期所有活跃告警(跨磁盘)
            var alertsThisRound = new List<ThresholdAlert>();

            // 刷新 DiskViewModel + 写 CSV + 更新阈值监控
            foreach (var s in samples)
            {
                if (!_diskMap.TryGetValue(s.DiskId, out var vm))
                {
                    vm = new DiskViewModel(s.DiskId);
                    // 启动后第一批卡片晚于 SMART 的启动 hydrate:创建时直接取缓存,不必等下一轮对账。
                    (string Text, string Info) cachedVerification;
                    bool hasCachedVerification;
                    lock (_verificationGate)
                    {
                        hasCachedVerification = _verificationByDisk.TryGetValue(s.DiskId, out cachedVerification);
                    }
                    if (hasCachedVerification)
                    {
                        vm.DeviceVerificationText = cachedVerification.Text;
                        vm.DeviceVerificationInfo = string.IsNullOrEmpty(cachedVerification.Info)
                            ? DiskViewModel.VerificationToolTipBase
                            : cachedVerification.Info;
                    }
                    _diskMap[s.DiskId] = vm;
                }
                vm.UpdateSpeed(s.ReadBytesPerSec, s.WriteBytesPerSec);

                // CSV:每采样一行,内部缓冲批量 flush;accumulator 缺失则跳过该行(不写部分字段)
                if (_csvExporter is not null && accs.TryGetValue(s.DiskId, out var csvAcc))
                {
                    _csvExporter.Append(s, csvAcc);
                }

                // 阈值:连续超阈值才提示,瞬时尖峰(1次)不提示;返回该磁盘当前告警
                if (_thresholdMonitor is not null)
                {
                    var diskAlerts = _thresholdMonitor.Update(s.DiskId, s.ReadBytesPerSec, s.WriteBytesPerSec);
                    if (diskAlerts.Count > 0)
                    {
                        alertsThisRound.AddRange(diskAlerts);
                    }
                }
            }

            // 用聚合后的累计量更新每个磁盘 VM
            foreach (var vm in Disks)
            {
                if (accs.TryGetValue(vm.DiskId, out var acc))
                {
                    vm.ApplyAccumulator(acc);
                }
            }
            ApplyDiskOrdering();

            // 更新顶部异常提示集合(先清空再重建)
            UpdateActiveAlerts(alertsThisRound);
            UpdateAnomalies(samples);

            // 清理已移除磁盘的残留状态,防止盘符复用时误算/误报。
            // 空样本轮不做清理:采集器返回空集只可能是预热首轮或已无任何可用计数器,
            // 此时当作"磁盘全部消失"处理会把三档累计(含无法再水化的"当天")一起抹掉。
            var activeDiskIds = samples.Select(s => s.DiskId).ToHashSet();
            if (activeDiskIds.Count > 0)
            {
                _aggregator?.PurgeStaleDisks(activeDiskIds);
                _thresholdMonitor?.PurgeStaleDisks(activeDiskIds);

                // H-03:从 _diskMap 移除已消失盘符,使 ApplyDiskOrdering 重建时不再保留僵尸盘。
                // 采集器侧已周期性重枚举移除消失盘符的计数器,此处同步清理 VM 侧映射。
                if (_diskMap.Count > 0)
                {
                    var staleVmKeys = _diskMap.Keys
                        .Where(k => !activeDiskIds.Contains(k))
                        .ToList();
                    foreach (var key in staleVmKeys)
                    {
                        _diskMap.Remove(key);
                    }
                }
            }

            StatusText = L.Format("Status.DataUpdatedAt", DateTime.Now.ToString("HH:mm:ss"));
            UpdateAppRunningTime();
            RefreshOverviewProperties();
            // 同步 CSV 写入状态到状态栏(A1):故障时持续显示"CSV 写入失败:xxx",
            // 恢复后自动清空。仅当 CsvExportEnabled=true 时才有意义。
            UpdateCsvWriteStatusText();
            RefreshHistoryWriteWarning();
        }
        catch (Exception ex)
        {
            // B3:此 try 块除采集外还包含聚合器更新/CSV 写入/阈值监控/VM 更新等整条链路,
            // 任一环节异常都会被误显示为"采集失败"。修复:记录 error.log 供排查
            // (此前完全无日志,持续异常时状态栏永远"采集失败"且无法区分根因),
            // 并用"数据处理失败"文案与真正的采集失败(RefreshAsync 内捕获)区分。
            ErrorLogger.Log(ex, "MainViewModel.ApplySamples");
            StatusText = L.Format("Status.DataProcessFailed", ex.Message);
            RefreshOverviewProperties();
        }
    }

    /// <summary>同步 HistoryStore 写入失败到状态栏。恢复写入后自动清空。</summary>
    private void RefreshHistoryWriteWarning()
    {
        var warning = _historyStore.LastWriteWarning;
        if (HistoryWriteErrorText != warning)
        {
            HistoryWriteErrorText = warning;
        }
    }

    /// <summary>
    /// 同步 CsvExporter 健康状态到 CsvWriteStatusText,供 UI 状态栏展示。
    /// - 未启用 CSV:不显示
    /// - 健康:清空文本
    /// - 故障:显示"CSV 写入失败:xxx"持续可见
    /// </summary>
    private void UpdateCsvWriteStatusText()
    {
        if (_csvExporter is null)
        {
            // CsvExportEnabled=false 时 _csvExporter 本就是 null,不应显示故障;
            // 仅在已启用且构造失败(ReconfigureCsvExporter 设置过文本)时保留提示
            return;
        }
        if (_csvExporter.IsHealthy)
        {
            if (CsvWriteStatusText is not null)
            {
                CsvWriteStatusText = null;
            }
        }
        else
        {
            var msg = _csvExporter.LastFailureMessage ?? L.Get("Status.CsvFileNotWritable");
            var text = L.Format("Status.CsvWriteFailed", msg);
            if (CsvWriteStatusText != text)
            {
                CsvWriteStatusText = text;
            }
        }
    }

    [RelayCommand]
    public void Start()
    {
        // 先关闭本次暂停的 OS 覆盖缺口,再恢复采样基线和定时器。
        if (_monitoringGapId is long gapId && _historyStore.CloseMonitoringGap(gapId, DateTime.Now))
        {
            _monitoringGapId = null;
        }

        // WP4:恢复后重置监控就绪状态,使顶部状态灯在下一个有效样本前显示灰色。
        ResetMonitoringReadyState();
        // 恢复后清空上次采样时间,使下一样本的 Δt 仅覆盖恢复后区间,不计入暂停时长
        DiscardBaselinesForResume();
        // 恢复点显式断开速率曲线,避免短暂停被画成连续采样。
        ProcessList.MarkSpeedBreakAll();
        // 暂停期间不落盘。恢复瞬间就是新窗口的起点:据此起算游标,
        // 使恢复后第一个 tick 的字节落在恢复时刻所在分钟,而不是下一分钟。
        _lastMinuteSnapshotAt = DateTime.Now;
        IsPaused = false;
        OnPropertyChanged(nameof(IsPaused));
        RefreshRankingSignals();
        PausedStateChanged?.Invoke(this, false);
        StartRequested?.Invoke(this, EventArgs.Empty);
        OnPropertyChanged(nameof(ToggleMonitorButtonText));
        // F-05:IsPaused 在上方 ResetMonitoringReadyState 的通知之后才置 false,
        // 需再通知一次使状态条/状态灯/运行时长立即脱离"已暂停"文案。
        UpdateAppRunningTime();
        RefreshOverviewProperties();
    }

    /// <summary>
    /// 系统电源恢复后调用(M-09):清空采样时间基线与异常检测窗口,并丢弃采集器的累计计数器
    /// 差分基线,使睡眠期间的磁盘 I/O 不计入累计量与"近 1 小时"窗口;
    /// 重置监控就绪状态,使下一个有效磁盘样本前显示灰色"正在检测磁盘活动…"。
    /// 不改变暂停状态(睡眠前若在监控,恢复后继续监控)。
    /// 暂停状态下仅跳过(暂停后不重置就绪,恢复由 Start() 负责)。
    /// </summary>
    public void OnPowerResume()
    {
        if (IsPaused) return;
        // WP4:系统睡眠恢复后重置就绪状态,使下一有效磁盘样本前保持灰色检测状态
        ResetMonitoringReadyState();
        DiscardBaselinesForResume();
        // 睡眠期间不落盘,醒来瞬间是新窗口起点(与 Start 一致),
        // 否则会沿用睡眠前的游标把唤醒后的字节灌进早已结束的那一分钟。
        _lastMinuteSnapshotAt = DateTime.Now;
        ProcessList.MarkSpeedBreakAll();
    }

    /// <summary>
    /// 暂停恢复与电源恢复共用的基线丢弃:聚合器与异常检测窗口复位、采集器丢弃累计计数器差分基线,
    /// 使暂停/睡眠期间的 I/O 不计入累计量与速率窗口。
    /// </summary>
    private void DiscardBaselinesForResume()
    {
        _aggregator?.OnResume();
        _physicalAggregator?.OnResume();
        _anomalyDetector.OnResume();
        _collector?.DiscardIntervalBaseline();
        _physicalDiskCollector?.DiscardIntervalBaseline();
        _processCollector?.DiscardRateBaseline();
    }

    [RelayCommand]
    public void Pause()
    {
        // 必须早于 PauseRequested:订阅者会停止采样,缺口起点应覆盖从用户点击暂停开始的整段时间。
        if (_monitoringGapId is null)
        {
            var gapId = _historyStore.BeginMonitoringGap(DateTime.Now);
            if (gapId > 0) _monitoringGapId = gapId;
        }
        Interlocked.Increment(ref _processSampleGeneration);
        Interlocked.Increment(ref _physicalSampleGeneration);
        ProcessList.MarkSpeedBreakAll();
        PauseRequested?.Invoke(this, EventArgs.Empty);
        IsPaused = true;
        OnPropertyChanged(nameof(IsPaused));
        RefreshRankingSignals();
        PausedStateChanged?.Invoke(this, true);
        StatusText = L.Get("Status.Global.Paused");
        OnPropertyChanged(nameof(ToggleMonitorButtonText));
        // F-05:暂停后采样回调停止,状态条/状态灯/运行时长不会再被采样路径刷新,
        // 必须在此主动通知,否则界面停留在"监控正常"+绿灯。
        UpdateAppRunningTime();
        RefreshOverviewProperties();
    }

    /// <summary>
    /// 切换监控运行状态:运行中→暂停,暂停中→继续。
    /// 供顶部操作区单按钮使用(替代开始/暂停两个独立按钮)。
    /// </summary>
    [RelayCommand]
    public void ToggleMonitor()
    {
        if (IsPaused)
        {
            Start();
        }
        else
        {
            Pause();
        }
    }

    /// <summary>顶部按钮文本:运行中显示"暂停",暂停中显示"继续"。</summary>
    public string ToggleMonitorButtonText => IsPaused ? L.Get("Status.Resume") : L.Get("Status.Pause");

    [RelayCommand]
    public void Reset()
    {
        // 卷采集器不可用时物理盘仍可能独立运行,不能因卷聚合器为空跳过重置。
        if (_aggregator is null && _physicalAggregator is null)
        {
            return;
        }
        // 先作废在途分钟 persist 的基线回写,再落盘当前不足一分钟的增量并清空累计。
        // H-13:世代递增与字典清空统一在 _diskMinuteBaselineGate 内完成。
        lock (_diskMinuteBaselineGate)
        {
            _diskMinuteBaselineGeneration++;
        }
        RecordMinuteSnapshot(force: true);
        lock (_diskMinuteBaselineGate)
        {
            _diskMinuteBaselineGeneration++;
        }
        // RecordMinuteSnapshot 只会落盘已闭合分钟;当前分钟桶属于重置前状态,必须显式丢弃。
        _appDiskAccumulator.Clear();

        // 仅清"本次启动后"累计与速度序列;"最近1小时"与"当天"按各自规则继续
        _aggregator?.ResetSinceStart();
        _physicalAggregator?.ResetSinceStart();
        Interlocked.Increment(ref _physicalSampleGeneration);
        // 阈值计数也一并清零,避免重置后历史计数残留导致误报
        _thresholdMonitor?.Reset();
        if (_aggregator is not null)
        {
            var accs = _aggregator.GetAccumulators();
            foreach (var vm in Disks)
            {
                if (accs.TryGetValue(vm.DiskId, out var acc))
                {
                    vm.ApplyAccumulator(acc);
                }
            }
        }
        // 物理盘卡片与概览合计同步清零,避免重置后仍显示重置前的本次启动累计。
        var physicalAccs = _physicalAggregator?.GetAccumulators();
        if (physicalAccs is not null)
        {
            foreach (var vm in PhysicalDisks)
            {
                if (physicalAccs.TryGetValue(vm.DeviceKey, out var acc))
                {
                    vm.ApplyAccumulator(acc);
                }
            }
        }
        RefreshPhysicalDiskSummaries();
        // 清空顶部异常提示
        ActiveAlerts.Clear();
        HasAlerts = false;
        ProcessList.ResetSinceStart();
        // H-08:清空分钟落盘基线,否则下次 RecordMinuteSnapshot 会用"重置后新累计 - 重置前旧基线"
        // 得到负值被夹成 0,导致重置后首个分钟区间的有效读写量丢失。
        _lastMinuteAccumulators.Clear();
        _appMinuteSpeedAggregators.Clear();
        Interlocked.Increment(ref _processSampleGeneration);
        lock (_diskMinuteBaselineGate)
        {
            _lastDiskMinuteAccumulators.Clear();
        }
        // Fix-6:重置分钟内速度聚合器
        foreach (var agg in _diskMinuteAggregators.Values) agg.Reset();
        StatusText = L.Get("Status.ResetDoneDetail");
        RefreshOverviewProperties();

        // 需求10:重置成功短暂反馈(约800ms 显示"已重置"),随后恢复普通状态,不持续高亮。
        // P2复审:复用单一 timer(Stop/Start),连续重置时重置计时,避免旧 timer 提前清除新反馈。
        IsResetFlash = true;
        OnPropertyChanged(nameof(ResetButtonText));
        if (_resetFlashTimer is null)
        {
            _resetFlashTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
            _resetFlashTimer.Tick += (_, _) =>
            {
                _resetFlashTimer?.Stop();
                IsResetFlash = false;
                OnPropertyChanged(nameof(ResetButtonText));
            };
        }
        _resetFlashTimer.Stop();  // 连续重置:先停掉旧计时,重新开始 800ms
        _resetFlashTimer.Start();
    }

    // CommunityToolkit.Mvvm 生成的 OnXxxChanged partial 钩子:采样周期下拉变更时触发
    partial void OnSelectedSampleIntervalChanged(int value)
    {
        if (!_settingsApplied)
        {
            return;
        }
        // 仅接受合法值,非法值忽略(不改回 SelectedSampleInterval 避免回调重入)
        if (value != 1 && value != 5 && value != 10 && value != 30)
        {
            return;
        }
        _settings.SampleIntervalSeconds = value;
        if (_aggregator is not null)
        {
            _aggregator.SampleIntervalSeconds = value;
        }
        // M-22:物理盘聚合器采样周期同样跟随顶部周期下拉热更新。
        if (_physicalAggregator is not null)
        {
            _physicalAggregator.SampleIntervalSeconds = value;
        }
        SettingsStore.Save(_settings);
        // WP4:采样重新配置后重置监控就绪状态,下一样本前显示灰色"正在检测…"。
        ResetMonitoringReadyState();
        SampleIntervalChanged?.Invoke(this, EventArgs.Empty);
    }

    // 应用排行采样周期下拉变更:写设置、保存、同步 ProcessSampleIntervalSeconds(ConfigureProcessTimer 读它)、
    // 复用 ProcessCollectionSettingsChanged 事件通知 View 重启进程 timer。不影响磁盘采样周期。
    partial void OnSelectedProcessSampleIntervalChanged(int value)
    {
        if (!_settingsApplied)
        {
            return;
        }
        // 仅接受白名单 {5,10,30,60},非法值忽略
        if (value != 5 && value != 10 && value != 30 && value != 60)
        {
            return;
        }
        _settings.ProcessSampleIntervalSeconds = value;
        ProcessSampleIntervalSeconds = value;
        SettingsStore.Save(_settings);
        // 复用现有事件,MainWindow.OnProcessCollectionSettingsChanged -> ConfigureProcessTimer 会读取
        // ProcessSampleIntervalSeconds 重启 _processTimer,不影响磁盘采样周期。
        ProcessCollectionSettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSelectedOverviewDiskViewChanged(string value)
    {
        OnPropertyChanged(nameof(IsOverviewCardDiskView));
        OnPropertyChanged(nameof(IsOverviewCompactDiskView));
    }

    /// <summary>当磁盘集合变化时同步刷新 AnomalyDiskFilterOptions。</summary>
    partial void OnDisksChanged(
        ObservableCollection<DiskViewModel>? oldValue,
        ObservableCollection<DiskViewModel> newValue)
    {
        // M-Low:两参回调中 oldValue 才是旧集合;单参回调时字段已赋新值,旧订阅无法退订。
        if (oldValue is not null)
        {
            oldValue.CollectionChanged -= OnDisksCollectionChanged;
        }
        if (newValue is not null)
        {
            newValue.CollectionChanged += OnDisksCollectionChanged;
        }
        RefreshAnomalyDiskFilterOptions();
    }

    private void OnDisksCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        RefreshAnomalyDiskFilterOptions();
    }

    private void RefreshAnomalyDiskFilterOptions()
    {
        var drives = Disks
            .Select(d => d.DiskId)
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 保留"全部"在首位,其余按盘符同步;Key 即盘符,Label 当前语言下与盘符一致。
        for (int i = AnomalyDiskFilterOptions.Count - 1; i >= 1; i--)
        {
            if (!drives.Contains(AnomalyDiskFilterOptions[i].Key, StringComparer.OrdinalIgnoreCase))
                AnomalyDiskFilterOptions.RemoveAt(i);
        }
        foreach (var drive in drives)
        {
            if (!AnomalyDiskFilterOptions.Any(o => string.Equals(o.Key, drive, StringComparison.OrdinalIgnoreCase)))
                AnomalyDiskFilterOptions.Add(new LocalizedOption(drive, drive));
        }
    }

    /// <summary>P1-11:选"全部"等价清除筛选;同时刷新视图。WP7-R2:不再把"全部"折算成 null,
    /// 否则 ComboBox SelectedItem 变空导致筛选器显示空白;由筛选逻辑把"全部"/空一并视为不过滤。</summary>
    partial void OnAnomalyDiskFilterChanged(string value)
    {
        RefreshAnomalyFilter();
    }

    private void ApplyDiskOrdering()
    {
        if (_diskMap.Count == 0)
        {
            return;
        }

        var ordered = SortDisksForOverview(_diskMap.Values, null).ToList();
        if (Disks.Count == ordered.Count && Disks.Zip(ordered).All(pair => ReferenceEquals(pair.First, pair.Second)))
        {
            return;
        }

        // 使用 Move 操作调整顺序,维持对象引用,避免虚拟化面板闪烁(L2 优化)。
        // 步骤:1) 添加新增磁盘 2) 移除消失磁盘 3) Move 调整到目标位置
        foreach (var disk in ordered)
        {
            if (!Disks.Contains(disk))
            {
                Disks.Add(disk);
            }
        }
        for (int i = Disks.Count - 1; i >= 0; i--)
        {
            if (!ordered.Contains(Disks[i]))
            {
                Disks.RemoveAt(i);
            }
        }
        for (int i = 0; i < ordered.Count; i++)
        {
            var currentIndex = Disks.IndexOf(ordered[i]);
            if (currentIndex != i)
            {
                Disks.Move(currentIndex, i);
            }
        }
    }

    internal static IReadOnlyList<DiskViewModel> SortDisksForOverview(
        IEnumerable<DiskViewModel> disks,
        string? sortMode)
    {
        return sortMode switch
        {
            OverviewDiskSortModes.WriteFirst or OverviewDiskSortModes.WriteSpeed => disks
                .OrderByDescending(d => d.WriteBytesPerSec)
                .ThenBy(d => d.DiskId, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            OverviewDiskSortModes.ReadFirst or OverviewDiskSortModes.ReadSpeed => disks
                .OrderByDescending(d => d.ReadBytesPerSec)
                .ThenBy(d => d.DiskId, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            OverviewDiskSortModes.TotalSpeed => disks
                .OrderByDescending(d => d.TotalBytesPerSec)
                .ThenBy(d => d.DiskId, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            _ => disks
                .OrderBy(d => d.DiskId, StringComparer.OrdinalIgnoreCase)
                .ToList()
        };
    }

    [RelayCommand]
    public void OpenSettings()
    {
        SettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void OpenSettingsTab(string? tabIndexText)
    {
        if (!int.TryParse(tabIndexText, out var selectedTabIndex))
        {
            selectedTabIndex = 0;
        }

        SettingsTabRequested?.Invoke(this, selectedTabIndex);
    }

    [RelayCommand]
    public void AcknowledgeAnomaly(AnomalyEventItemViewModel? item)
    {
        UpdateAnomalyUserAction(item, AnomalyStatus.Acknowledged, AnomalyUserActions.Acknowledge, clearDetectorBinding: false);
    }

    [RelayCommand]
    public void IgnoreAnomalyOnce(AnomalyEventItemViewModel? item)
    {
        // BH-001:保留检测器绑定,条件仍成立时不立即重建 Active;恢复后再偏高才允许新事件。
        UpdateAnomalyUserAction(item, AnomalyStatus.Ignored, AnomalyUserActions.IgnoreOnce, clearDetectorBinding: false);
    }

    [RelayCommand]
    public void SnoozeAnomaly(AnomalyEventItemViewModel? item)
    {
        var ev = FindAnomaly(item);
        if (ev is null)
        {
            return;
        }

        SuppressionRule rule;
        if (ev.Type == AnomalyType.ApplicationLimit)
        {
            // F-04 修复:应用类事件的 DiskId 字面值恒为"应用",按 Disk 目标建规则会命中
            // IsSuppressed 的磁盘分支,1 小时内误抑制所有应用的同类新事件。
            // 改按首嫌疑建 Application 目标规则,只抑制该应用。
            var suspect = ev.SuspectedProcesses.FirstOrDefault();
            if (suspect is null)
            {
                ErrorLogger.Log(new InvalidOperationException("Snooze 失败:应用类事件缺少嫌疑进程"),
                    "MainViewModel.SnoozeAnomaly");
                return;
            }
            rule = new SuppressionRule
            {
                TargetType = "Application",
                TargetValue = string.IsNullOrWhiteSpace(suspect.ExecutablePath) ? suspect.ProcessName : suspect.ExecutablePath,
                Type = ev.Type,
                Direction = ev.Direction,
                ExpiresAt = DateTime.Now.AddHours(1)
            };
        }
        else
        {
            rule = new SuppressionRule
            {
                TargetType = "Disk",
                TargetValue = ev.DiskId,
                Type = ev.Type,
                Direction = ev.Direction,
                ExpiresAt = DateTime.Now.AddHours(1)
            };
        }
        if (!UpsertSuppressionRuleWithDedup(rule))
        {
            ErrorLogger.Log(new InvalidOperationException("Snooze 失败:无法写入抑制规则"),
                "MainViewModel.SnoozeAnomaly");
            return;
        }
        UpdateAnomalyUserAction(item, AnomalyStatus.Ignored, AnomalyUserActions.SnoozeOneHour, clearDetectorBinding: true);
    }

    [RelayCommand]
    public void TrustAnomalyApplication(AnomalyEventItemViewModel? item)
    {
        var ev = FindAnomaly(item);
        var suspect = ev?.SuspectedProcesses.FirstOrDefault();
        if (ev is null || suspect is null)
        {
            ShowTransientNotice(L.Get("Anomaly.Trust.NoSuspect"), TimeSpan.FromSeconds(4));
            return;
        }

        var rule = new SuppressionRule
        {
            TargetType = "Application",
            TargetValue = string.IsNullOrWhiteSpace(suspect.ExecutablePath) ? suspect.ProcessName : suspect.ExecutablePath,
            Direction = ev.Direction
        };
        if (!UpsertSuppressionRuleWithDedup(rule))
        {
            ErrorLogger.Log(new InvalidOperationException("永久信任失败:无法写入抑制规则"),
                "MainViewModel.TrustAnomalyApplication");
            return;
        }
        UpdateAnomalyUserAction(item, AnomalyStatus.Trusted, AnomalyUserActions.TrustApplication, clearDetectorBinding: true);
    }

    /// <summary>
    /// P1-4:按语义键去重的 upsert。DB 事务内先删除同语义键旧行再写入新规则,
    /// 成功后更新内存。失败不产生仅当前会话生效的 Snooze/Trust。
    /// 返回 true 表示 DB+内存均成功,调用方应在此时才更新事件状态。
    /// </summary>
    private bool UpsertSuppressionRuleWithDedup(SuppressionRule rule)
    {
        return UpsertSuppressionRuleWithDedup(rule, out _);
    }

    private bool UpsertSuppressionRuleWithDedup(
        SuppressionRule rule,
        out IReadOnlyList<SuppressionRule> replacedRules)
    {
        if (!_historyStore.UpsertSuppressionRuleWithDedup(rule, out replacedRules))
        {
            return false;
        }
        var semanticKey = rule.SemanticKey();
        _suppressionRules.RemoveAll(r => r.SemanticKey() == semanticKey);
        _suppressionRules.Add(rule);
        return true;
    }

    /// <summary>
    /// P2-11c:撤销抑制规则(暂停/信任)。从内存和 DB 同时删除,允许异常重新产生提醒。
    /// </summary>
    [RelayCommand]
    public void RemoveSuppressionRule(string? ruleId)
    {
        TryRemoveSuppressionRule(ruleId);
    }

    /// <summary>
    /// P2-11c:撤销抑制规则的内部实现,返回 true 表示内存和 DB 均成功删除。
    /// DB 删除优先:DB 成功后才提交内存删除,避免失败导致重启后规则回流。
    /// </summary>
    internal bool TryRemoveSuppressionRule(string? ruleId)
    {
        if (string.IsNullOrEmpty(ruleId)) return false;
        var dbDeleted = _historyStore.DeleteSuppressionRule(ruleId);
        if (!dbDeleted) return false;
        var removed = _suppressionRules.RemoveAll(r => r.Id == ruleId);
        if (removed == 0) return false;
        // 清理检测器对应 RuleState 的 ActiveEventId,使撤销后能重新创建新 Active 事件。
        RefreshAnomalyEventViewModels();
        return true;
    }

    /// <summary>
    /// P2-11c:返回当前抑制规则的只读快照(供 SettingsWindow 显示管理列表)。
    /// </summary>
    public IReadOnlyList<SuppressionRule> GetSuppressionRulesSnapshot()
    {
        return _suppressionRules.ToList();
    }

    public void Dispose()
    {
        // M-11:先取消所有后台任务,短暂等待在途写盘完成,再释放资源,
        // 避免在途 Task 在连接 Dispose 后继续访问已释放的 HistoryStore/采集器。
        Task[] backgroundTasks;
        Task[] diskPersistTasks;
        Task[] anomalyPersistTasks;
        lock (_backgroundTasksGate)
        {
            if (_disposing)
            {
                return;
            }
            _disposing = true;
            // P1-3:_cts.Cancel 取消采集任务,但不取消磁盘分钟持久化任务(用独立 token)。
            _cts.Cancel();
            backgroundTasks = _backgroundTasks.ToArray();
        }
        // P1-3:提取已排队的磁盘分钟持久化任务(独立 token,未被 _cts.Cancel 取消)
        lock (_diskPersistGate)
        {
            diskPersistTasks = _diskMinutePersistTasks.ToArray();
        }
        // P2R-H4:提取已排队的异常写盘任务(独立 token,未被 _cts.Cancel 取消)
        lock (_anomalyPersistTasksGate)
        {
            anomalyPersistTasks = _anomalyPersistTasks.ToArray();
        }
        try
        {
            // 只等待纯后台工作任务，不等待需要回到 UI 线程的 async 方法 continuation。
            Task.WaitAll(backgroundTasks, TimeSpan.FromSeconds(3));
        }
        catch { /* 取消、任务异常或超时均不阻断关闭 */ }
        // P2R-H4:有界 drain 异常写盘任务(独立 token),确保用户确认/忽略/延后/信任操作不因关窗丢失。
        try
        {
            Task.WaitAll(anomalyPersistTasks, TimeSpan.FromSeconds(5));
        }
        catch { /* 写盘任务异常或超时不阻断关闭 */ }
        try
        {
            // 等待串行持久化闸门释放(最多 5 秒),确认在途异常写盘结束
            _anomalyPersistGate.Wait(TimeSpan.FromSeconds(5));
        }
        catch { /* 超时不阻断关闭 */ }
        try { _anomalyPersistCts.Cancel(); } catch { /* 已 drain 完,取消仅为释放资源 */ }
        // P2R-M8:有界等待在途 SMART 落库/检测退出,确保 HistoryStore 释放前不会与其并发访问。
        try
        {
            _smartPersistenceGate.Wait(TimeSpan.FromSeconds(5));
        }
        catch { /* 超时不阻断关闭 */ }
        // P1-3:确定性 drain 已排队的磁盘分钟持久化任务,确保 Dispose 前的分钟批次落盘。
        // 这些任务用独立 token,_cts.Cancel 不会取消它们;全部完成后再写尾段,
        // 否则 FlushDiskMinuteStatsSync 因 baseline 已推进而 delta=0,丢失该批次。
        try
        {
            Task.WaitAll(diskPersistTasks);
        }
        catch { /* 写入任务异常不阻断关闭；HistoryStore 已按约定降级 */ }

        // 先 flush CSV 残留缓冲,再释放采集器(磁盘 + 进程),
        // 然后补全当前会话的 ended_at(使本次运行立即可被"上次运行回看"查询),
        // 最后关闭 SQLite 连接。
        _anomalyCarouselTimer?.Stop();
        _transientNoticeTimer?.Stop();
        // P2-7:停止重置闪烁计时器,避免 Dispose 后 Tick 仍回调访问已释放资源。
        _resetFlashTimer?.Stop();
        _csvExporter?.Dispose();
        // Fix-A:关闭前补写最后不足一分钟的按盘数据,避免短会话完全没有按盘记录。
        // 必须在 _collector?.Dispose() 之前调用,此时聚合器仍有有效的 SinceStart 累计。
        // P1-3:此时已 drain 完磁盘分钟持久化任务,baseline 为最后一次成功快照的值,
        // FlushDiskMinuteStatsSync 写入的是"最后一次快照→Dispose 时刻"的增量。
        var disposeNow = DateTime.Now;
        var disposeMinuteStart = ResolveRowMinuteStart(_lastMinuteSnapshotAt ?? disposeNow, disposeNow);
        _lastMinuteSnapshotAt = disposeNow;
        try { FlushDiskMinuteStatsSync(disposeMinuteStart); } catch { /* 关闭路径不阻断 */ }
        // H-15:同步补写最后一段应用分钟增量的尾段落盘(_disposing 后后台调度被拒绝,
        // 且 app_minute_stats 已迁入独立持久化队列,需在进程采集器释放前同步兜底)。
        try { FlushAppMinuteStatsSync(disposeMinuteStart); } catch { /* 关闭路径不阻断 */ }
        // 物理盘分钟桶与卷分钟同批关闭语义:提交已收集尾段后再释放采集器。
        try { FlushPhysicalDiskMinuteSync(DateTime.Now, acknowledgeCurrentMinute: true); }
        catch { /* 关闭路径不阻断 */ }
        // Phase 2:正常关闭先交接当前 app_disk 桶(DrainAll + 同步写)再释放 HistoryStore。
        // 已关闭分钟此前已随分钟 tick 落盘;此处兜底当前分钟,避免短会话丢失最后一分钟数据。
        try { FlushAppDiskMinuteBucketSync(); } catch { /* 关闭路径不阻断 */ }
        _collector?.Dispose();
        _physicalDiskCollector?.Dispose();
        _processCollector?.Dispose();
        // WP-G:释放 IPC 客户端 + TraceHost 启动器(停止 TraceHost 进程)
        StopTraceHost();
        try { _historyStore.EndSession(); } catch { /* 关闭路径不阻断 */ }
        _historyStore.Dispose();
        _cts.Dispose();
        _diskMinutePersistCts.Dispose();
        _anomalyPersistCts.Dispose();
    }

    /// <summary>
    /// 统一启动并跟踪窗口生命周期内的后台工作。Dispose 先阻止新增任务、取消未启动任务，
    /// 再等待已启动任务退出，避免采集器或 HistoryStore 释放后仍被后台访问。
    /// </summary>
    private Task RunTrackedBackground(Action action)
    {
        Task task;
        lock (_backgroundTasksGate)
        {
            if (_disposing)
            {
                return Task.CompletedTask;
            }

            task = Task.Run(action, _cts.Token);
            _backgroundTasks.Add(task);
        }

        _ = task.ContinueWith(
            completedTask =>
            {
                lock (_backgroundTasksGate)
                {
                    _backgroundTasks.Remove(completedTask);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    /// <summary>
    /// 支持外部取消令牌的后台任务跟踪。用链接 token 使 _cts(Dispose 范围)与
    /// 外部 ct(单次调用范围)均可取消新启动的任务。
    ///
    /// WP3 复审修复:原 using var linkedCts 在方法返回 Task 时立即 Dispose,
    /// 解除 linked CTS 对 _cts/外部 ct 的取消传播回调;修复为 linked CTS 存活到
    /// task 完成并在 continuation 中确定性地 Dispose。
    /// </summary>
    private Task RunTrackedBackground(Action action, CancellationToken ct)
    {
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct);
        Task task;
        lock (_backgroundTasksGate)
        {
            if (_disposing)
            {
                linkedCts.Dispose();
                return Task.CompletedTask;
            }

            try
            {
                task = Task.Run(action, linkedCts.Token);
            }
            catch
            {
                linkedCts.Dispose();
                throw;
            }
            _backgroundTasks.Add(task);
        }

        // 不持有锁注册 continuation:配合 ExecuteSynchronously 在 antecedent 已完成时
        // 同步执行 continuation,不会死锁(因已释放 _backgroundTasksGate)。
        _ = task.ContinueWith(
            completedTask =>
            {
                linkedCts.Dispose();
                lock (_backgroundTasksGate)
                {
                    _backgroundTasks.Remove(completedTask);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    /// <summary>
    /// Phase 2:app_disk 分钟落盘。与磁盘分钟同调度(RunDiskMinutePersist:独立 token + Dispose drain),
    /// _disposing 使调度拒绝时同步写入兜底(不能清空后无记录)。失败由 UpsertAppDiskMinuteStats 内部
    /// catch 记日志丢弃(分钟级数据可丢,不重试)。测试可注入 <see cref="AppDiskPersistOverride"/>。
    /// </summary>
    private void PersistAppDiskMinuteStats(IReadOnlyList<AppDiskMinuteStat> stats)
    {
        var overrideWriter = AppDiskPersistOverride;
        if (overrideWriter is not null)
        {
            try { overrideWriter(stats); }
            catch (Exception ex) { ErrorLogger.Log(ex, "MainViewModel.AppDiskPersistOverride"); }
            return;
        }

        var task = RunDiskMinutePersist(() => _historyStore.UpsertAppDiskMinuteStats(stats));
        if (ReferenceEquals(task, Task.CompletedTask))
        {
            // _disposing 使调度拒绝:关闭专用同步写入(此时 HistoryStore 尚未 Dispose)
            try { _historyStore.UpsertAppDiskMinuteStats(stats); }
            catch (Exception ex) { ErrorLogger.Log(ex, "MainViewModel.UpsertAppDiskMinuteStats"); }
        }
    }

    /// <summary>
    /// Phase 2:正常关闭时同步交接当前 app_disk 桶(DrainAll 含当前分钟)并写入。
    /// 调用时机:Dispose 中 _disposing 置位后、HistoryStore.Dispose 前(磁盘分钟任务已 drain)。
    /// </summary>
    internal void FlushAppDiskMinuteBucketSync()
    {
        var stats = _appDiskAccumulator.DrainAll();
        if (stats.Count == 0) return;

        var overrideWriter = AppDiskPersistOverride;
        if (overrideWriter is not null)
        {
            try { overrideWriter(stats); }
            catch (Exception ex) { ErrorLogger.Log(ex, "MainViewModel.AppDiskPersistOverride"); }
            return;
        }

        try { _historyStore.UpsertAppDiskMinuteStats(stats); }
        catch (Exception ex) { ErrorLogger.Log(ex, "MainViewModel.FlushAppDiskMinuteBucketSync"); }
    }

    /// <summary>
    /// 暂停或关闭进程采集前:落盘未满的磁盘/应用/app_disk 分钟桶,避免丢数(BH-S01)。
    /// </summary>
    internal void FlushPendingMinuteStatsOnPause()
    {
        try { RecordMinuteSnapshot(force: true); }
        catch (Exception ex) { ErrorLogger.Log(ex, "MainViewModel.FlushPendingMinuteStatsOnPause.Record"); }
        try { FlushAppDiskMinuteBucketSync(); }
        catch (Exception ex) { ErrorLogger.Log(ex, "MainViewModel.FlushPendingMinuteStatsOnPause.AppDisk"); }
        try { FlushPhysicalDiskMinuteSync(DateTime.Now, acknowledgeCurrentMinute: false); }
        catch (Exception ex) { ErrorLogger.Log(ex, "MainViewModel.FlushPendingMinuteStatsOnPause.Physical"); }
    }

    /// <summary>标记恢复监控后的首刷丢弃 TraceHost 暂停期间积压窗口。</summary>
    internal void MarkAttributionBacklogDropOnResume()
    {
        _dropAttributionBacklogOnResume = true;
    }

    /// <summary>
    /// 进程采集关闭/暂停路径:先落盘未满分钟桶,再标记恢复首刷丢弃 TraceHost backlog。
    /// 不再 Clear 丢弃已采集的当前分钟数据。
    /// </summary>
    internal void DropAttributionBacklogOnPause()
    {
        FlushPendingMinuteStatsOnPause();
        MarkAttributionBacklogDropOnResume();
    }

    /// <summary>
    /// P1-3(第四轮复审):磁盘分钟持久化专用任务调度。
    /// 使用独立 token(_diskMinutePersistCts),不受 _cts.Cancel() 影响,
    /// 确保 Dispose 时已排队的写入任务能完成。Dispose 会先 drain 这些任务再写尾段。
    /// 非空闲盘在调用线程上暂推进基线;写入失败且世代未变时按 CAS 校验回滚,并回并失败批次峰值/样本数。
    /// </summary>
    private Task RunDiskMinutePersist(Action action)
    {
        Task task;
        lock (_diskPersistGate)
        {
            if (_disposing)
            {
                return Task.CompletedTask;
            }
            task = Task.Run(action, _diskMinutePersistCts.Token);
            _diskMinutePersistTasks.Add(task);
        }

        _ = task.ContinueWith(
            completedTask =>
            {
                lock (_diskPersistGate)
                {
                    _diskMinutePersistTasks.Remove(completedTask);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    /// <summary>
    /// 重建顶部异常提示集合。无告警时清空,HasAlerts=false,UI 显示"磁盘读写正常"。
    /// </summary>
    private void UpdateActiveAlerts(IReadOnlyList<ThresholdAlert> alerts)
    {
        foreach (var disk in Disks)
        {
            disk.ResetStatusInfo();
        }

        ActiveAlerts.Clear();
        foreach (var a in alerts)
        {
            ActiveAlerts.Add(BuildAlertText(a));
            var disk = Disks.FirstOrDefault(d => string.Equals(d.DiskId, a.DiskId, StringComparison.OrdinalIgnoreCase));
            if (disk is not null)
            {
                var direction = a.Direction == ThresholdDirection.Read
                    ? L.Get("Common.Read")
                    : L.Get("Common.Write");
                disk.ApplyAlertStatus(direction, a.CurrentValue, a.ThresholdValue);
            }
        }
        HasAlerts = ActiveAlerts.Count > 0;
        RefreshOverviewProperties();
    }

    private static int NormalizeProcessSampleInterval(int value)
    {
        return value switch
        {
            5 or 10 or 30 or 60 => value,
            < 5 => 5,
            < 10 => 10,
            < 30 => 30,
            _ => 60
        };
    }

    // ============== 上次运行回看(概览页临时加载上次会话历史数据) ==============

    /// <summary>是否处于"上次运行回看"模式(概览页临时展示历史数据,实时区域遮罩变灰)。</summary>
    [ObservableProperty]
    private bool _isHistoryReviewMode;

    /// <summary>回看模式下的会话时间范围文本(如"上次运行 07-08 14:30 ~ 07-08 18:45")。</summary>
    [ObservableProperty]
    private string _historyReviewSessionText = string.Empty;

    /// <summary>回看模式下的总读取量(汇总)。</summary>
    [ObservableProperty]
    private string _historyReviewTotalReadText = "—";

    /// <summary>回看模式下的总写入量(汇总)。</summary>
    [ObservableProperty]
    private string _historyReviewTotalWriteText = "—";

    /// <summary>回看模式下的异常事件数(汇总)。</summary>
    [ObservableProperty]
    private string _historyReviewAnomalyCountText = "—";

    /// <summary>回看模式下的峰值写入速度(汇总)。</summary>
    [ObservableProperty]
    private string _historyReviewPeakWriteText = "—";

    /// <summary>
    /// 回看模式下的各盘读取明细,格式 "C: 1.2 GB · D: 3.4 GB"。
    /// 数据来自 disk_minute_stats(整次会话的按盘真实总量),取代过去从异常事件反推的口径。
    /// </summary>
    [ObservableProperty]
    private string _historyReviewDiskReadBreakdownText = "—";

    /// <summary>回看模式下的各盘写入明细,格式同读取明细。数据来自 disk_minute_stats。</summary>
    [ObservableProperty]
    private string _historyReviewDiskWriteBreakdownText = "—";

    /// <summary>
    /// 回看模式下是否有按盘数据。升级前的旧会话未记录 physical_disk_minute_stats,
    /// 为 false 时显示明确的"无物理盘采样"说明,并单列旧卷参考。
    /// </summary>
    [ObservableProperty]
    private bool _historyReviewDiskDataAvailable = true;

    /// <summary>回看无物理盘记录时的说明文本(可能提示下方旧卷明细)。</summary>
    [ObservableProperty]
    private string _historyReviewNoPhysicalText = string.Empty;

    /// <summary>旧版逻辑卷明细参考(仅当该会话存在旧卷记录时显示)。</summary>
    [ObservableProperty]
    private string _historyReviewLegacyVolumeText = string.Empty;

    /// <summary>回看模式下的读写趋势曲线读取序列。</summary>
    [ObservableProperty]
    private ObservableCollection<double> _historyReviewReadSeries = new();

    /// <summary>回看模式下的读写趋势曲线写入序列。</summary>
    [ObservableProperty]
    private ObservableCollection<double> _historyReviewWriteSeries = new();

    /// <summary>回看模式下的读写趋势曲线时间戳序列。</summary>
    [ObservableProperty]
    private ObservableCollection<DateTime> _historyReviewTimestamps = new();

    /// <summary>回看模式下的异常事件列表(取最近 20 条)。</summary>
    [ObservableProperty]
    private ObservableCollection<AnomalyEventItemViewModel> _historyReviewAnomalies = new();

    /// <summary>是否有可回看的上次会话数据(无已结束会话时为 false,按钮禁用)。</summary>
    [ObservableProperty]
    private bool _hasLastSession;

    /// <summary>回顾自动返回倒计时剩余秒数(需求8:默认10秒,归零自动退出;UI 绑定显示)。</summary>
    [ObservableProperty]
    private int _reviewCountdownSeconds;

    /// <summary>回顾倒计时是否暂停(需求8:鼠标悬停/键盘焦点/打开详情时暂停)。</summary>
    [ObservableProperty]
    private bool _isReviewCountdownPaused;

    /// <summary>回顾倒计时总时长(秒)。</summary>
    public const int ReviewAutoReturnSeconds = 10;

    /// <summary>进入"上次运行回看"模式:加载上次会话的趋势/异常/汇总,概览页实时区域遮罩变灰。
    /// 需求8:再次点击回顾按钮(已在回顾模式)立即返回实时。</summary>
    [RelayCommand]
    public void EnterHistoryReview()
    {
        // 需求8:再次点击立即返回实时
        if (IsHistoryReviewMode)
        {
            ExitHistoryReview();
            return;
        }
        ReviewCountdownSeconds = ReviewAutoReturnSeconds;
        IsReviewCountdownPaused = false;
        LoadLastSessionData();
    }

    /// <summary>退出"上次运行回看"模式,恢复实时视图。</summary>
    [RelayCommand]
    public void ExitHistoryReview()
    {
        IsHistoryReviewMode = false;
        ReviewCountdownSeconds = 0;
        IsReviewCountdownPaused = false;
    }

    /// <summary>倒计时每秒递减(由 View 的 DispatcherTimer 调用)。归零时自动退出回顾。
    /// IsReviewCountdownPaused 为 true 时跳过递减。</summary>
    public void TickReviewCountdown()
    {
        if (!IsHistoryReviewMode || IsReviewCountdownPaused) return;
        if (ReviewCountdownSeconds > 0)
        {
            ReviewCountdownSeconds--;
            if (ReviewCountdownSeconds == 0)
            {
                ExitHistoryReview();
            }
        }
    }

    /// <summary>手动交互后重新从 10 秒计时(需求8:手动交互后可重新计时)。</summary>
    public void ResetReviewCountdown()
    {
        if (IsHistoryReviewMode)
        {
            ReviewCountdownSeconds = ReviewAutoReturnSeconds;
        }
    }

    /// <summary>加载上次会话数据(后台查询,完成后切 UI 线程更新绑定属性)。</summary>
    private void LoadLastSessionData()
    {
        _ = RunTrackedBackground(() =>
        {
            var session = _historyStore.GetLastFinishedSession();
            if (session is null)
            {
                App.Current?.Dispatcher.BeginInvoke(() => HasLastSession = false);
                return;
            }

            var s = session;
            var anomalies = _historyStore.QueryAnomalyEvents(s.StartedAt, s.EndedAt, diskId: null);

            // 回看主指标与曲线只取物理盘设备层分钟记录;旧卷单独作为参考,不补进物理主图。
            var physical = _historyStore.QueryPhysicalDiskHistory(
                new PhysicalDiskHistoryFilter(SessionId: s.Id));
            var physicalTrend = physical.Trend;

            // 旧版逻辑卷记录保留为独立参考(仅整次会话的按盘总量)。
            var diskSummaries = _historyStore.QueryDiskSessionSummaries(s.Id);
            var hasLegacyVolumeData = _historyStore.HasDiskMinuteStats(s.Id);

            App.Current?.Dispatcher.BeginInvoke(() =>
            {
                HistoryReviewReadSeries.Clear();
                HistoryReviewWriteSeries.Clear();
                HistoryReviewTimestamps.Clear();
                // 缺口处插入一个 NaN 断点,避免上次会话曲线跨缺测分钟连成一条假连续线。
                var reviewTimes = HistoryViewModel.InsertMinuteGapMarkers(
                    physicalTrend.Select(p => p.Timestamp)).ToList();
                var reviewByTime = physicalTrend.ToDictionary(p => p.Timestamp);
                foreach (var t in reviewTimes)
                {
                    if (reviewByTime.TryGetValue(t, out var p))
                    {
                        HistoryReviewReadSeries.Add(p.ReadBytes / 60.0);
                        HistoryReviewWriteSeries.Add(p.WriteBytes / 60.0);
                    }
                    else
                    {
                        HistoryReviewReadSeries.Add(double.NaN);
                        HistoryReviewWriteSeries.Add(double.NaN);
                    }
                    // 图表按 UTC 定位并在显示层转本地,回拨小时的两个分钟不会重合丢点。
                    HistoryReviewTimestamps.Add(t);
                }

                HistoryReviewAnomalies.Clear();
                foreach (var ev in anomalies.Take(20))
                {
                    HistoryReviewAnomalies.Add(new AnomalyEventItemViewModel(ev));
                }

                HistoryReviewSessionText = L.Format(
                    "HistoryReview.Session",
                    s.StartedAt.ToString("MM-dd HH:mm"),
                    s.EndedAt.ToString("HH:mm"));
                HistoryReviewTotalReadText = physicalTrend.Count == 0 ? "—"
                    : FormatHelper.FormatBytes(physicalTrend.Sum(p => p.ReadBytes));
                HistoryReviewTotalWriteText = physicalTrend.Count == 0 ? "—"
                    : FormatHelper.FormatBytes(physicalTrend.Sum(p => p.WriteBytes));
                HistoryReviewAnomalyCountText = anomalies.Count == 0
                    ? "—"
                    : L.Plural(
                        "HistoryReview.AnomalyCount.Singular",
                        "HistoryReview.AnomalyCount.Plural",
                        anomalies.Count,
                        anomalies.Count);
                HistoryReviewPeakWriteText = physicalTrend.Count == 0 ? "—"
                    : FormatHelper.FormatBytesPerSecond(physicalTrend.Max(p => p.PeakWriteBps));

                var (diskRead, diskWrite) = BuildPhysicalDiskBreakdown(physical.Disks);
                HistoryReviewDiskReadBreakdownText = diskRead;
                HistoryReviewDiskWriteBreakdownText = diskWrite;
                HistoryReviewDiskDataAvailable = physicalTrend.Count > 0;
                HistoryReviewNoPhysicalText = physicalTrend.Count > 0
                    ? string.Empty
                    : hasLegacyVolumeData
                        ? L.Get("HistoryReview.NoPhysical.WithLegacy")
                        : L.Get("HistoryReview.NoPhysical.WithoutLegacy");

                var (legacyRead, legacyWrite) = BuildDiskBreakdown(diskSummaries);
                HistoryReviewLegacyVolumeText = hasLegacyVolumeData
                    ? L.Format("HistoryReview.LegacyVolume", legacyRead, legacyWrite)
                    : string.Empty;

                HasLastSession = true;
                IsHistoryReviewMode = true;
            });
        });
    }

    /// <summary>
    /// 将按盘会话汇总生成各盘读取/写入明细文本。
    /// 格式 "C: 1.2 GB · D: 3.4 GB";无数据时两段均返回 "—"。
    /// 按盘符升序排列。
    /// </summary>
    internal static (string ReadText, string WriteText) BuildDiskBreakdown(
        IReadOnlyList<DiskSessionSummary> diskSummaries)
    {
        if (diskSummaries is null || diskSummaries.Count == 0)
            return ("—", "—");

        // Fix-F:Distinct 去重,避免数据库存在大小写不同的同盘记录(C: / c:)时输出两次 C:。
        var disks = diskSummaries
            .Select(d => d.DiskId.ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Fix-7:改用大小写不敏感 GroupBy + Sum,避免数据库存在大小写不同的同盘记录时
        // ToDictionary 触发重复键异常。
        var readMap = diskSummaries
            .GroupBy(d => d.DiskId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key.ToUpperInvariant(), g => g.Sum(d => d.TotalRead), StringComparer.OrdinalIgnoreCase);
        var writeMap = diskSummaries
            .GroupBy(d => d.DiskId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key.ToUpperInvariant(), g => g.Sum(d => d.TotalWrite), StringComparer.OrdinalIgnoreCase);

        var readParts = disks
            .Select(d => $"{d} {FormatHelper.FormatBytes(readMap.TryGetValue(d, out var rv) ? rv : 0)}");
        var writeParts = disks
            .Select(d => $"{d} {FormatHelper.FormatBytes(writeMap.TryGetValue(d, out var wv) ? wv : 0)}");
        return (string.Join(" · ", readParts), string.Join(" · ", writeParts));
    }

    /// <summary>
    /// 物理盘会话明细文本。同名设备用稳定键短后缀区分,避免两块同型号盘不可辨。
    /// </summary>
    internal static (string ReadText, string WriteText) BuildPhysicalDiskBreakdown(
        IReadOnlyList<PhysicalDiskTotals> disks)
    {
        if (disks is null || disks.Count == 0) return ("—", "—");

        var labelCounts = disks
            .GroupBy(d => d.Label, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        string Display(PhysicalDiskTotals disk)
        {
            if (labelCounts[disk.Label] <= 1) return disk.Label;
            var suffix = disk.DeviceKey.Length <= 6
                ? disk.DeviceKey
                : disk.DeviceKey[^6..];
            return $"{disk.Label} [{suffix}]";
        }

        var readParts = disks
            .OrderBy(d => d.Label, StringComparer.Ordinal)
            .Select(d => $"{Display(d)} {FormatHelper.FormatBytes(d.ReadBytes)}");
        var writeParts = disks
            .OrderBy(d => d.Label, StringComparer.Ordinal)
            .Select(d => $"{Display(d)} {FormatHelper.FormatBytes(d.WriteBytes)}");
        return (string.Join(" · ", readParts), string.Join(" · ", writeParts));
    }

    /// <summary>
    /// 刷新"监控已运行"文本,格式为 H:MM:SS(如 1:12:23)。
    /// 与 StatusText("数据更新于")同处刷新,保证顶部状态栏两行同步更新。
    /// </summary>
    private void UpdateAppRunningTime()
    {
        var elapsed = DateTime.Now - _appStartTime;
        var text = L.Format(
            "Status.RunningTime",
            $"{(int)elapsed.TotalHours}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}");
        // F-05:暂停期间该文本不再被采样回调刷新而静默冻结,补"已暂停"标记消除歧义
        AppRunningTimeText = IsPaused ? L.Format("Status.RunningTimePaused", text) : text;
    }

    private void RefreshOverviewProperties()
    {
        OnPropertyChanged(nameof(MonitorStatusText));
        OnPropertyChanged(nameof(GlobalStatusSummaryText));
        OnPropertyChanged(nameof(OverviewCurrentStateText));
        OnPropertyChanged(nameof(OverviewActiveAnomalyText));
        OnPropertyChanged(nameof(OverviewHighestWriteName));
        OnPropertyChanged(nameof(OverviewHighestWriteRateText));
        OnPropertyChanged(nameof(OverviewHighestReadName));
        OnPropertyChanged(nameof(OverviewHighestReadRateText));
        OnPropertyChanged(nameof(OverviewLogText));
        OnPropertyChanged(nameof(DiskSummaryOnlineText));
        OnPropertyChanged(nameof(DiskSummaryAlertText));
        OnPropertyChanged(nameof(DiskHighestWriteName));
        OnPropertyChanged(nameof(DiskHighestWriteSpeed));
        OnPropertyChanged(nameof(DiskHighestReadName));
        OnPropertyChanged(nameof(DiskHighestReadSpeed));
        OnPropertyChanged(nameof(DiskTotalWriteSpeedText));
        OnPropertyChanged(nameof(DiskTotalReadSpeedText));
        OnPropertyChanged(nameof(DiskTotalSpeedText));
        OnPropertyChanged(nameof(DiskDataUpdatedText));
        OnPropertyChanged(nameof(GlobalStatusTitle));
        OnPropertyChanged(nameof(GlobalStatusDescription));
        OnPropertyChanged(nameof(OverviewAnomalyEmptyBodyText));
        OnPropertyChanged(nameof(OverviewSuspectCaveatText));
        OnPropertyChanged(nameof(HasOverviewSuspectCaveat));
        OnPropertyChanged(nameof(StatusLightState));
        OnPropertyChanged(nameof(OverviewCurrentStateSubtitle));
        OnPropertyChanged(nameof(OverviewTopAppName));
        OnPropertyChanged(nameof(OverviewTopAppSpeed));
        OnPropertyChanged(nameof(OverviewTopAppSpeedLineText));
        OnPropertyChanged(nameof(OverviewTopAppIcon));
    }

    partial void OnHasAlertsChanged(bool value)
    {
        OnPropertyChanged(nameof(OverviewAnomalyEmptyBodyText));
    }

    partial void OnIsActualDiskAttributionRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(OverviewSuspectCaveatText));
        OnPropertyChanged(nameof(HasOverviewSuspectCaveat));
    }
}
