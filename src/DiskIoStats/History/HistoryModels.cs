namespace DiskIoStats.History;

/// <summary>
/// 每应用每分钟聚合统计(对应 app_minute_stats 表一行)。
/// minute_start 为该分钟起点(秒/毫秒归零),用于按分钟对齐 PRIMARY KEY。
/// </summary>
public sealed class AppMinuteStat
{
    public string AppName { get; set; } = string.Empty;

    /// <summary>分钟起点(本地时间,ISO8601 字符串存储)。</summary>
    public DateTime MinuteStart { get; set; }

    public long ReadBytes { get; set; }

    public long WriteBytes { get; set; }

    public long PeakReadBps { get; set; }

    public long PeakWriteBps { get; set; }

    public long AvgReadBps { get; set; }

    public long AvgWriteBps { get; set; }

    public int SampleCount { get; set; }
}

/// <summary>
/// 每应用每天汇总(对应 daily_summary 表一行)。
/// day 为本地日期(yyyy-MM-dd)。peak_hour 为读写峰值所在小时(0-23)。
/// </summary>
public sealed class DailySummary
{
    public DateTime Day { get; set; }

    public string AppName { get; set; } = string.Empty;

    public long TotalRead { get; set; }

    public long TotalWrite { get; set; }

    public int AnomalyCount { get; set; }

    public int? PeakHour { get; set; }

    public long PeakReadBps { get; set; }

    public long PeakWriteBps { get; set; }
}

/// <summary>
/// 历史趋势查询结果点(供 UI 曲线绑定)。
/// </summary>
public sealed class HistoryTrendPoint
{
    public DateTime Timestamp { get; set; }

    public long ReadBytes { get; set; }

    public long WriteBytes { get; set; }

    public long PeakReadBps { get; set; }

    public long PeakWriteBps { get; set; }
}

/// <summary>
/// 逻辑盘分钟读写点(来自 disk_minute_stats 按分钟跨盘汇总)。
/// 供历史页"逻辑盘设备读写"趋势与汇总卡使用;这是卷/盘符级设备计数,不是物理硬盘拆分。
/// </summary>
public sealed class DiskIoMinutePoint
{
    public DateTime Timestamp { get; set; }

    public long ReadBytes { get; set; }

    public long WriteBytes { get; set; }

    /// <summary>该分钟内所有盘的单分钟峰值最大值(来自各盘 DiskMinuteSpeedAggregator)。</summary>
    public long PeakReadBps { get; set; }

    public long PeakWriteBps { get; set; }
}

/// <summary>
/// 逻辑盘读写汇总行(按 disk_id 聚合),供历史页按盘明细表。
/// </summary>
public sealed class DiskBreakdownRow
{
    public string DiskId { get; set; } = string.Empty;

    public long ReadBytes { get; set; }

    public long WriteBytes { get; set; }

    public long PeakReadBps { get; set; }

    public long PeakWriteBps { get; set; }
}

/// <summary>
/// ETW 按盘归因的分钟趋势点(来自 app_disk_minute_stats,已排除 &lt;unknown&gt; 目标盘)。
/// 只有字节,没有峰值列;速度由调用方按分钟均值换算。
/// </summary>
public sealed class AppDiskTrendPoint
{
    public DateTime Timestamp { get; set; }

    public long ReadBytes { get; set; }

    public long WriteBytes { get; set; }
}

/// <summary>
/// ETW 归因中目标盘无法解析(&lt;unknown&gt;)的字节合计,供页面单列"未识别目标盘"。
/// </summary>
public sealed class AppDiskUnknownTotals
{
    public long ReadBytes { get; set; }

    public long WriteBytes { get; set; }
}

/// <summary>
/// 应用趋势查询参数。AppName 为空时查询所有应用汇总。
/// </summary>
public sealed class HistoryTrendQuery
{
    public string? AppName { get; set; }

    public DateTime From { get; set; }

    public DateTime To { get; set; }
}

/// <summary>
/// 每磁盘每分钟聚合统计(对应 disk_minute_stats 表一行)。
/// minute_start 为该分钟起点(秒/毫秒归零)。主键为 (session_id, disk_id, minute_start)。
/// 供"上次运行回顾"按盘展示真实会话总量,取代过去从异常事件反推的口径。
/// Fix-C:增加 session_id 列,确保快速关闭重启时两次会话不会 upsert 到同一行。
/// </summary>
public sealed class DiskMinuteStat
{
    /// <summary>Fix-C:所属会话 ID(sessions 表的 id 列)。</summary>
    public long SessionId { get; set; }

    public string DiskId { get; set; } = string.Empty;

    /// <summary>分钟起点(本地时间,ISO8601 字符串存储)。</summary>
    public DateTime MinuteStart { get; set; }

    public long ReadBytes { get; set; }

    public long WriteBytes { get; set; }

    public long PeakReadBps { get; set; }

    public long PeakWriteBps { get; set; }

    public long AvgReadBps { get; set; }

    public long AvgWriteBps { get; set; }

    public int SampleCount { get; set; }
}

/// <summary>
/// 单磁盘在一次会话时间范围内的汇总(供回顾页每盘卡片展示)。
/// </summary>
public sealed class DiskSessionSummary
{
    public string DiskId { get; set; } = string.Empty;

    public long TotalRead { get; set; }

    public long TotalWrite { get; set; }

    public long PeakReadBps { get; set; }

    public long PeakWriteBps { get; set; }

    public int SampleCount { get; set; }

    /// <summary>该盘在会话期间的异常事件数(来自 anomaly_events,仅作辅助参考)。</summary>
    public int AnomalyCount { get; set; }
}

/// <summary>
/// 单个应用在指定时间范围内的读写贡献汇总(供贡献排行)。
/// </summary>
public sealed class AppContribution
{
    public string AppName { get; set; } = string.Empty;
    public long TotalRead { get; set; }
    public long TotalWrite { get; set; }
    public long PeakReadBps { get; set; }
    public long PeakWriteBps { get; set; }
}

/// <summary>
/// 每应用每盘每分钟聚合统计(对应 app_disk_minute_stats 表一行)。
/// 主键为 (session_id, app_name, disk_id, minute_start),ON CONFLICT 累加。
/// 数据来源:ETW 归因快照(Phase 2 落库),sample_count 为 ETW 窗口数。
/// </summary>
public sealed class AppDiskMinuteStat
{
    /// <summary>所属会话 ID(sessions 表的 id 列,表 PK 含 session_id,不依赖默认 0)。</summary>
    public long SessionId { get; set; }

    public string AppName { get; set; } = string.Empty;

    /// <summary>分钟起点(本地时间,ISO8601 字符串存储)。</summary>
    public DateTime MinuteStart { get; set; }

    public string DiskId { get; set; } = string.Empty;

    public long ReadBytes { get; set; }

    public long WriteBytes { get; set; }

    /// <summary>ETW 窗口数(每窗口内同一 app×disk 只计 1)。</summary>
    public int SampleCount { get; set; }
}

/// <summary>
/// 应用×盘聚合行(占比条与热力图共用)。
/// 占比条查询(QueryAppDiskShares)按应用聚合,此时 DiskId 为空;
/// 热力图查询(QueryAppDiskHeatmap)按 (app_name, disk_id) 聚合,此时 DiskId 为具体盘符。
/// </summary>
public sealed class AppDiskShare
{
    public string AppName { get; set; } = string.Empty;

    public string DiskId { get; set; } = string.Empty;

    public long ReadBytes { get; set; }

    public long WriteBytes { get; set; }

    public long TotalBytes { get; set; }
}

/// <summary>
/// 一次应用运行会话记录(启动→退出),对应 sessions 表一行。
/// 供概览页"上次运行回看"使用。
/// </summary>
public sealed class SessionRecord
{
    public long Id { get; set; }

    public DateTime StartedAt { get; set; }

    public DateTime EndedAt { get; set; }
}

/// <summary>
/// 只读 SMART 快照(DB 版,对应 smart_snapshots 表一行)。
/// 存原始累计值,差分在查询时算。主键 (physical_serial, captured_at)。
/// 与 IPC 版 SmartDiskSnapshot 的区别:DB 版按物理盘+时间戳单行存储,
/// logical_drives 序列化为 JSON 字符串。
/// </summary>
public sealed class SmartSnapshotRecord
{
    /// <summary>物理盘序列号(SMART 绑物理盘)。</summary>
    public string PhysicalSerial { get; set; } = string.Empty;

    /// <summary>快照采集时刻(本地时间,ISO8601)。</summary>
    public DateTime CapturedAt { get; set; }

    /// <summary>通电时长(小时)。null = 读取失败。</summary>
    public int? PowerOnHours { get; set; }

    /// <summary>SSD 磨损百分比(0-100)。null = 无此属性(HDD)或读取失败。</summary>
    public int? WearPercent { get; set; }

    /// <summary>累计写入字节数(已换算)。null = 读取失败。</summary>
    public long? TotalBytesWritten { get; set; }

    /// <summary>累计读取字节数(已换算)。null = 读取失败。</summary>
    public long? TotalBytesRead { get; set; }

    /// <summary>传输类型:"NVMe" / "SATA" / "Unknown"。</summary>
    public string Transport { get; set; } = string.Empty;

    /// <summary>磁盘型号。</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>逻辑盘符列表(JSON 数组字符串,如 "[\"C:\",\"D:\"]")。</summary>
    public string LogicalDrives { get; set; } = "[]";

    /// <summary>读取失败错误描述。null = 读取成功(部分属性仍可能为 null)。</summary>
    public string? Error { get; set; }
}

/// <summary>
/// SMART 快照查询参数。
/// </summary>
public sealed class SmartSnapshotQuery
{
    /// <summary>物理盘序列号(必填)。</summary>
    public string PhysicalSerial { get; set; } = string.Empty;

    public DateTime From { get; set; }

    public DateTime To { get; set; }
}

/// <summary>
/// 单小时盘级趋势点(OS 侧,来自 disk_minute_stats 的小时 SUM)。
/// Hour 为整点(本地时间),ReadBytes/WriteBytes 为该小时桶内真实字节总和。
/// HasData=false 表示该小时无真实数据(范围外空洞,不补零)。
/// </summary>
public sealed class DiskTrendHour
{
    public DateTime Hour { get; set; }

    public long ReadBytes { get; set; }

    public long WriteBytes { get; set; }

    public bool HasData { get; set; }
}

/// <summary>
/// 盘级小时趋势查询结果(QueryDiskTrendHours)。
/// EarliestDataAt/LatestDataAt 为实际数据覆盖边界,供 UI 推导 OS 覆盖范围
/// (不写死 90 天;超出实际覆盖的区域显示"OS 数据不可用")。
/// </summary>
public sealed class DiskTrendQueryResult
{
    public IReadOnlyList<DiskTrendHour> Points { get; set; } = Array.Empty<DiskTrendHour>();

    public DateTime? EarliestDataAt { get; set; }

    public DateTime? LatestDataAt { get; set; }
}

/// <summary>
/// 天×盘热力图单元格:某天某(规范化后)盘的读写总字节。
/// HasData=false 表示该单元超出实际覆盖范围(不以 0 伪装历史空洞)。
/// </summary>
public sealed class DiskDayHeatCell
{
    public DateTime Day { get; set; }

    public string DiskId { get; set; } = string.Empty;

    public long TotalBytes { get; set; }

    public bool HasData { get; set; }
}

/// <summary>
/// 天×盘热力图查询结果(QueryDiskDayHeatmap)。
/// EarliestDay/LatestDay 为实际有数据的最早/最晚日期。
/// </summary>
public sealed class DiskDayHeatmapResult
{
    public IReadOnlyList<DiskDayHeatCell> Cells { get; set; } = Array.Empty<DiskDayHeatCell>();

    public DateTime? EarliestDay { get; set; }

    public DateTime? LatestDay { get; set; }
}

/// <summary>
/// SMART/OS 双源趋势点(小时轴,供 SMART 佐证折线图绑定)。
/// SMART 侧 = 累计快照差分按时间重叠比例分配后的 B/h;OS 侧 = disk_minute_stats 小时 SUM。
/// 任一来源无真实数据的字段为 null;HasData=false 表示该整点两个来源均无数据(图表断线,不连 0)。
/// </summary>
public sealed class SmartTrendPoint
{
    public DateTime Timestamp { get; set; }

    public double? SmartReadBytesPerHour { get; set; }

    public double? OsReadBytesPerHour { get; set; }

    public double? SmartWriteBytesPerHour { get; set; }

    public double? OsWriteBytesPerHour { get; set; }

    public bool HasData { get; set; }
}

/// <summary>
/// SMART 健康指标点(磨损%/通电小时)。
/// 绝对累计值,不做差分;某指标为 null 表示该快照无此属性或读取失败。
/// </summary>
public sealed class SmartHealthPoint
{
    public DateTime Timestamp { get; set; }

    public double? WearPercent { get; set; }

    public double? PowerOnHours { get; set; }

    public bool HasData { get; set; }
}

/// <summary>
/// SMART 磨损告警状态。
/// Active=当前活跃;Recovered=磨损回落到阈值下标为已恢复(不通知);Suppressed=用户忽略此盘(不通知)。
/// Suppressed 与 Recovered 语义不同:Suppressed 由抑制规则/忽略操作产生,恢复后重新越阈会新建新 id 告警。
/// </summary>
public enum SmartAlertStatus
{
    Active = 0,
    Recovered = 1,
    Suppressed = 2
}

/// <summary>
/// SMART 磨损告警(对应 smart_alerts 表一行)。
/// Severity 复用 <see cref="DiskIoStats.Anomaly.AnomalySeverity"/> 的实际枚举值:
/// Warning=1 / Critical=2,禁止 Info=0 写入(表 CHECK 约束兜底)。
/// </summary>
public sealed class SmartAlertRecord
{
    /// <summary>告警唯一 Id(Guid 字符串)。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>物理盘序列号(SMART 绑物理盘)。</summary>
    public string PhysicalSerial { get; set; } = string.Empty;

    /// <summary>磁盘型号(展示用)。</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>告警时的磨损百分比(0-100)。</summary>
    public int WearPercent { get; set; }

    /// <summary>告警等级:AnomalySeverity.Warning=1 / Critical=2(Info=0 禁止写入)。</summary>
    public int Severity { get; set; }

    public SmartAlertStatus Status { get; set; } = SmartAlertStatus.Active;

    /// <summary>首次检测到告警的时间(升级/恢复/忽略均不改变)。</summary>
    public DateTime DetectedAt { get; set; }

    /// <summary>磨损回落到阈值下的时间(Recovered)。null = 尚未恢复。</summary>
    public DateTime? RecoveredAt { get; set; }

    /// <summary>用户忽略此盘的时间(Suppressed)。null = 未被忽略。</summary>
    public DateTime? SuppressedAt { get; set; }

    /// <summary>
    /// 通知事件已派发的时间。null = 渠道关闭未派发或尚未派发。
    /// 仅 Created/Upgraded 且托盘渠道开启时填写;Recovered/Suppressed 不通知,
    /// 更新行时不得用空值覆盖已有时间(upsert 用 COALESCE 保留)。
    /// </summary>
    public DateTime? NotifiedAt { get; set; }
}

/// <summary>
/// SMART 告警变化动作(检测器唯一输出)。
/// Created/Upgraded 且托盘渠道开启时派发通知;Recovered/Suppressed 不通知。
/// </summary>
public enum SmartAlertAction
{
    Created,
    Upgraded,
    Recovered,
    Suppressed
}

/// <summary>
/// 一次 SMART 告警变化:告警行 + 动作。
/// 由 <see cref="DiskIoStats.Anomaly.SmartWearDetector"/> 产出,
/// 落库成功后调用方再 <c>Commit</c> 提交检测器内存状态。
/// </summary>
public sealed record SmartAlertChange(SmartAlertRecord Alert, SmartAlertAction Action);


/// <summary>
/// 对账用 OS 侧窗口样本(<see cref="HistoryStore.QueryOsWindowSample"/>)。
/// 只描述"OS 在这一窗格里看到了多少字节、看得全不全",不做任何判定
/// (判定在 HistoryViewModel 的对账纯函数里,便于固定输入做单测)。
/// </summary>
public sealed class OsWindowSample
{
    /// <summary>false = 盘符映射不可得或库不可用,调用方不得把本样本当"OS 侧 0 字节"。</summary>
    public bool Available { get; set; }

    /// <summary>窗口两端 = 相邻两次 SMART 快照时刻(本地时间,未对齐)。</summary>
    public DateTime From { get; set; }

    public DateTime To { get; set; }

    /// <summary>分钟行对齐后的窗口两端:ceil(From) 与 floor(To)。SUM 只覆盖这段。</summary>
    public DateTime AlignedFrom { get; set; }

    public DateTime AlignedTo { get; set; }

    public double AlignedSeconds { get; set; }

    /// <summary>参与聚合的规范化盘符集合(一个物理盘可挂多个盘符)。</summary>
    public IReadOnlyList<string> DiskIds { get; set; } = Array.Empty<string>();

    public long ReadBytes { get; set; }

    public long WriteBytes { get; set; }

    /// <summary>与窗口相交的会话数。&gt;1 表示窗口中间应用停过,OS 半边有覆盖缺口。</summary>
    public int IntersectingSessionCount { get; set; }

    /// <summary>会话边界 ∩ 窗口 的秒数合计(覆盖度分子)。</summary>
    public double CoveredSeconds { get; set; }

    /// <summary>窗口与手动暂停记录的监控缺口相交时为 true,优先于会话覆盖度判定。</summary>
    public bool HasMonitoringGap { get; set; }
}


/// <summary>
/// 一个 SMART 窗口(相邻两次快照之间)的对账判定结果状态。
/// 数值稳定,直接落库到 io_reconciliation.state,不要重排。
/// </summary>
public enum ReconcileState
{
    /// <summary>快照不足两条或时间戳非递增:这一轮没有可判定的窗口。</summary>
    NotCollected = 0,

    /// <summary>设备侧计数单位未知(如 SATA 241/242 由厂商自定义):只登记,不判偏差。</summary>
    NeedsUnitCalibration = 1,

    /// <summary>该窗口拿不到设备侧增量:属性缺失/读取失败/机械盘无累计读写属性/计数回绕成负。</summary>
    NoDeviceCounter = 2,

    /// <summary>OS 半边覆盖不足(窗口跨会话、盘符映射不可得、覆盖秒数占比过低):OS 少记不是测量偏差。</summary>
    OsCoverageInsufficient = 3,

    /// <summary>样本太小(任一方向的 OS 或设备增量不足量化单位的整数倍):比值记下来但不作判定。</summary>
    SmallSample = 4,

    /// <summary>OS 与设备计数在容差内一致。</summary>
    WithinTolerance = 5,

    /// <summary>OS 比设备计数多记超过容差:怀疑重复累加、标签错位或口径含非磁盘 IO。</summary>
    OsOverReports = 6,

    /// <summary>OS 比设备计数少记超过容差:怀疑采样间隙漏掉突发或盘符映射不全。</summary>
    OsUnderReports = 7
}

/// <summary>
/// 单个窗口的对账结论(纯函数产物,字段与 io_reconciliation 列一一对应)。
/// 读、写两个方向各自算 ratio;state 取两方向中"最需要关注"的那一侧
/// (超容差 > 样本不足 > 在容差内),避免把一个方向异常藏在一个合并状态里。
/// </summary>
public readonly record struct ReconcileOutcome(
    ReconcileState State,
    long? DeviceReadBytes,
    long? DeviceWriteBytes,
    long OsReadBytes,
    long OsWriteBytes,
    double? ReadRatio,
    double? WriteRatio,
    double WindowSeconds,
    double CoveredSeconds,
    double AlignedSeconds,
    long QuantizationBytes);


/// <summary>
/// 一个 SMART 窗口的对账记录 = <see cref="ReconcileOutcome"/> 的落库形态(io_reconciliation 行)。
/// 比值非有限(设备侧没动、OS 却记到字节)时不存 Infinity:该信息已在
/// <see cref="State"/> 里,列上写 NULL,避免 SQLite 实数列出现不可比较的哨兵值。
/// </summary>
public sealed class ReconciliationRecord
{
    public string PhysicalSerial { get; set; } = string.Empty;

    /// <summary>窗口两端 = 相邻两条 SMART 快照的 captured_at(本地时间)。</summary>
    public DateTime WindowFrom { get; set; }

    public DateTime WindowTo { get; set; }

    /// <summary>参与 OS 侧聚合的规范化盘符(JSON 数组),"[]" = 映射不可得。</summary>
    public string DiskIds { get; set; } = "[]";

    public string Transport { get; set; } = string.Empty;

    public ReconcileState State { get; set; }

    public double WindowSeconds { get; set; }

    public double CoveredSeconds { get; set; }

    /// <summary>设备侧增量(已按分钟行对齐窗口分摊)。null = 该方向没有可用的设备计数。</summary>
    public long? DeviceReadBytes { get; set; }

    public long? DeviceWriteBytes { get; set; }

    public long OsReadBytes { get; set; }

    public long OsWriteBytes { get; set; }

    public double? ReadRatio { get; set; }

    public double? WriteRatio { get; set; }

    /// <summary>判定所用的设备量化单位字节数,0 = 单位未知(不参与判定)。long 防止 ≥2 GiB 步长溢出。</summary>
    public long QuantizationBytes { get; set; }

    public DateTime ComputedAt { get; set; }

    /// <summary>
    /// 由相邻两条快照 + 判定结果生成记录:窗口两端直接取快照时刻,盘符取右端快照的映射,
    /// 调用方不再自己拼时间,避免窗口边界与快照错位。
    /// </summary>
    public static ReconciliationRecord FromOutcome(
        SmartSnapshotRecord previous, SmartSnapshotRecord current,
        IReadOnlyList<string> diskIds, ReconcileOutcome outcome)
        => new()
        {
            PhysicalSerial = current.PhysicalSerial,
            WindowFrom = previous.CapturedAt,
            WindowTo = current.CapturedAt,
            DiskIds = diskIds is null || diskIds.Count == 0
                ? "[]"
                : System.Text.Json.JsonSerializer.Serialize(diskIds),
            Transport = current.Transport,
            State = outcome.State,
            WindowSeconds = outcome.WindowSeconds,
            CoveredSeconds = outcome.CoveredSeconds,
            DeviceReadBytes = outcome.DeviceReadBytes,
            DeviceWriteBytes = outcome.DeviceWriteBytes,
            OsReadBytes = outcome.OsReadBytes,
            OsWriteBytes = outcome.OsWriteBytes,
            ReadRatio = Finite(outcome.ReadRatio),
            WriteRatio = Finite(outcome.WriteRatio),
            QuantizationBytes = outcome.QuantizationBytes,
            ComputedAt = DateTime.Now,
        };

    private static double? Finite(double? ratio)
        => ratio is null || double.IsFinite(ratio.Value) ? ratio : null;
}
