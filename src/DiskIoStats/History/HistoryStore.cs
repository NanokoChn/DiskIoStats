using System.Data;
using System.IO;
using System.Text.Json;
using DiskIoStats.Anomaly;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;
using Microsoft.Data.Sqlite;

namespace DiskIoStats.History;

/// <summary>
/// SQLite 历史数据存储。管理 %AppData%\DiskIoStats\history.db,包含多张业务表与元数据表:
/// 1. app_minute_stats      —— 每应用每分钟聚合(速度峰值/均值、累计字节)
/// 2. disk_minute_stats     —— 每会话、每磁盘、每分钟聚合
/// 3. anomaly_events        —— 异常事件(迁移自 anomaly-events.json)
/// 4. daily_summary         —— 每应用每天汇总(总读/总写/异常次数/峰值时段)
/// 5. sessions              —— 运行会话边界
/// 6. suppression_rules     —— 抑制规则(确认/忽略/暂停/信任,迁移自 anomaly-suppressions.json)
/// 7. smart_snapshots       —— 只读 SMART 快照(每盘每小时累计值,保留 365 天)
/// 8. app_disk_minute_stats —— 应用×盘每分钟聚合(热力图)
/// 9. smart_alerts          —— SMART 磨损告警(Active/Recovered/Suppressed,保留 365 天)
/// 元数据表 schema_version 记录数据库版本。
///
/// 设计约束:
/// - 写入失败吞异常,不阻断监控主流程(沿用 SettingsStore/AnomalyHistoryStore 约定)。
/// - WAL 模式提升读并发,避免阻塞采集线程。
/// - 连接字符串使用 Pooling=False,因桌面单进程且生命周期与 App 相同;长期连接复用单个 SqliteConnection。
/// - 线程安全:所有公共方法内部加锁,可被多线程(采集 timer / 日报收尾 / UI 查询)安全调用。
/// </summary>
public sealed partial class HistoryStore : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly SqliteConnection _connection;
    private readonly Action<Exception, string> _logError;
    private readonly object _gate = new();
    private bool _initialized;
    private bool _dbFailed;

    /// <summary>
    /// 当前数据库 schema 版本基线。schema_version 表此前只建不写(P2 修复),
    /// 从版本 1 开始记录;历史兼容迁移仍以结构探测为准,该值仅供诊断与后续演进。
    /// </summary>
    internal const int CurrentSchemaVersion = 1;

    /// <summary>
    /// S2:数据库不可用判定。除 <see cref="_dbFailed"/>(构造期打开失败)外,还需覆盖
    /// 运行期连接被关闭的路径(Dispose 竞态/IO 异常后连接失效):此时 _dbFailed 仍为 false,
    /// 但 ExecuteReader 会抛 "ExecuteReader can only be called when the connection is open",
    /// 查询方法应统一走"数据库不可用"降级而非暴露底层异常。
    /// </summary>
    private bool IsDbUnavailable()
    {
        return _dbFailed || _connection.State != ConnectionState.Open;
    }

    /// <summary>测试辅助:暴露内部同步锁,供测试阻塞写入制造时序(如 Dispose drain 竞态测试)。</summary>
    internal object SyncGate => _gate;

    /// <summary>测试辅助:在查询获取数据库锁前注入 Dispose,覆盖连接生命周期竞态。</summary>
    internal Action? BeforeHistoryStoreLockForTesting { get; set; }

    /// <summary>
    /// 测试故障注入:置 true 时 TryUpsertSmartAlerts/TryMarkSmartAlertsNotified 直接返回 false,
    /// 模拟"快照落库正常、SMART 告警写入失败",供 MainViewModel 游标保留与重试语义集成测试使用。
    /// 仅测试程序集经 InternalsVisibleTo 访问,生产代码不设置。
    /// </summary>
    internal bool FailSmartAlertWrites;

    /// <summary>
    /// 测试故障注入:置 true 时 UpsertMinuteStat(s)/UpsertDiskMinuteStats 直接记写入失败并返回,
    /// 供同一实例验证 LastWriteWarning 在失败后成功写入会清空,以及分钟基线失败重试。
    /// </summary>
    internal bool FailMinuteWrites;

    /// <summary>测试用:QueryDailySummaries 调用次数计数,用于验证 30 天日报查询次数为固定常数。</summary>
    internal int _queryDailySummariesCallCount;

    /// <summary>
    /// 测试故障注入:置 true 时带 throwOnError 的日报查询直接抛出,
    /// 模拟应用参考查询失败,验证物理盘主区仍可独立展示。
    /// </summary>
    internal bool FailDailySummaryQueries;

    public HistoryStore(string? baseDirectory = null)
        : this(baseDirectory, ErrorLogger.Log)
    {
    }

    internal HistoryStore(string? baseDirectory, Action<Exception, string> logError)
    {
        _logError = logError ?? throw new ArgumentNullException(nameof(logError));
        var directory = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DiskIoStats");
        var dbPath = Path.Combine(directory, "history.db");

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };
        _connection = new SqliteConnection(builder.ToString());
        try
        {
            Directory.CreateDirectory(directory);
            _connection.Open();
            EnsureSchema();
        }
        catch (Exception ex)
        {
            // 数据库打开失败(WAL 损坏/磁盘错误/权限问题)不阻断应用启动。
            // 后续公共方法调用会因连接未打开而抛异常,被各方法 catch 吞掉,
            // 历史功能降级为不可用但不崩溃应用。
            _dbFailed = true;
            _logError(ex, "HistoryStore.Initialize");
            LastWriteWarning = WriteFailureUserMessage;
        }
    }

    /// <summary>最近一次历史写入失败的用户可见提示;成功写入后清空。供状态栏聚合。</summary>
    public string? LastWriteWarning { get; private set; }

    private static string WriteFailureUserMessage => L.Get("History.WriteFailureWarning");

    private void LogWriteFailure(Exception ex, string context)
    {
        _logError(ex, context);
        LastWriteWarning = WriteFailureUserMessage;
    }

    private void MarkWriteUnavailable()
    {
        LastWriteWarning = WriteFailureUserMessage;
    }

    private void ClearWriteWarning()
    {
        LastWriteWarning = null;
    }

    /// <summary>
    /// H-10:写/维护事务统一守卫。调用方必须已持有 <see cref="_gate"/>。
    /// 1) 锁内先复检 <see cref="IsDbUnavailable"/>,避免 Dispose 并发关闭连接后
    ///    _connection.BeginTransaction() 抛出未捕获的 InvalidOperationException;
    /// 2) 事务对象在 try 内创建、finally 中确定性 Dispose,无论 BeginTransaction /
    ///    ExecuteNonQuery / Commit 哪一步抛错都不会泄漏 SqliteTransaction;
    /// 3) 失败时经 <see cref="SafeRollback"/> 回滚(SQLite 在 SQLITE_FULL/SQLITE_IOERR
    ///    等错误下可能已自动回滚,不得让二次回滚异常逃逸),再由 onFailure 记录日志,
    ///    调用方据返回值保持原有返回值/提示语义。
    /// </summary>
    private bool TryExecuteInTransaction(Action<SqliteTransaction> body, Action<Exception>? onFailure)
    {
        if (IsDbUnavailable())
        {
            // 与原先 BeginTransaction 抛异常后进入 catch 的日志/警告语义保持一致。
            onFailure?.Invoke(new InvalidOperationException("HistoryStore 数据库不可用"));
            return false;
        }

        SqliteTransaction? tx = null;
        try
        {
            tx = _connection.BeginTransaction();
            body(tx);
            tx.Commit();
            return true;
        }
        catch (Exception ex)
        {
            SafeRollback(tx);
            onFailure?.Invoke(ex);
            return false;
        }
        finally
        {
            tx?.Dispose();
        }
    }

    /// <summary>
    /// H-10:安全回滚。SQLite 在 SQLITE_FULL/SQLITE_IOERR 等错误下可能已自动回滚事务,
    /// 此时 tx.Rollback() 会抛二次异常逃出 catch 并跳过日志/警告;此处吞掉回滚异常,
    /// 保证原始写入失败的处理路径完整执行。
    /// </summary>
    private static void SafeRollback(SqliteTransaction? tx)
    {
        try
        {
            tx?.Rollback();
        }
        catch
        {
            // 事务可能已由 SQLite 自动回滚,忽略二次异常
        }
    }

    /// <summary>在指定事务内读取单个标量字符串;NULL 或 DBNull 返回 null。</summary>
    private string? ReadScalarString(SqliteTransaction tx, string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        var value = cmd.ExecuteScalar();
        return value is null || value == DBNull.Value
            ? null
            : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>在指定事务内按单个命名参数读取标量字符串;NULL 或 DBNull 返回 null。</summary>
    private string? ReadScalarString(SqliteTransaction tx, string sql, string parameterName, object? parameterValue)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue(parameterName, parameterValue ?? DBNull.Value);
        var value = cmd.ExecuteScalar();
        return value is null || value == DBNull.Value
            ? null
            : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>取多个 ISO8601 字符串(可空)中的非空最大值;全部为空返回 null。</summary>
    private static string? MaxIsoString(params string?[] values)
    {
        string? max = null;
        foreach (var value in values)
        {
            if (string.IsNullOrEmpty(value)) continue;
            if (max is null || string.CompareOrdinal(value, max) > 0)
            {
                max = value;
            }
        }
        return max;
    }

    // ============== Schema ==============

    private void EnsureSchema()
    {
        lock (_gate)
        {
            if (_initialized) return;

            Execute("PRAGMA journal_mode=WAL;");
            Execute("PRAGMA synchronous=NORMAL;");
            Execute("PRAGMA foreign_keys=ON;");

            Execute("""
                CREATE TABLE IF NOT EXISTS app_minute_stats (
                    app_name       TEXT    NOT NULL,
                    minute_start   TEXT    NOT NULL,
                    read_bytes     INTEGER NOT NULL,
                    write_bytes    INTEGER NOT NULL,
                    peak_read_bps  INTEGER NOT NULL,
                    peak_write_bps INTEGER NOT NULL,
                    avg_read_bps   INTEGER NOT NULL,
                    avg_write_bps  INTEGER NOT NULL,
                    sample_count   INTEGER NOT NULL DEFAULT 1,
                    PRIMARY KEY (app_name, minute_start)
                ) WITHOUT ROWID;
                """);

            Execute("CREATE INDEX IF NOT EXISTS idx_app_minute_time ON app_minute_stats(minute_start);");

            Execute("""
                CREATE TABLE IF NOT EXISTS anomaly_events (
                    id                 TEXT PRIMARY KEY,
                    disk_id            TEXT NOT NULL,
                    type               INTEGER NOT NULL,
                    direction          INTEGER NOT NULL,
                    severity           INTEGER NOT NULL,
                    status             INTEGER NOT NULL,
                    started_at         TEXT NOT NULL,
                    ended_at           TEXT,
                    peak_bytes_per_sec INTEGER NOT NULL,
                    total_read_bytes   INTEGER NOT NULL,
                    total_write_bytes  INTEGER NOT NULL,
                    rule_summary       TEXT NOT NULL,
                    suspected_processes TEXT NOT NULL,
                    user_action_at     TEXT,
                    user_action        TEXT
                ) WITHOUT ROWID;
                """);

            Execute("CREATE INDEX IF NOT EXISTS idx_anomaly_started ON anomaly_events(started_at);");
            Execute("CREATE INDEX IF NOT EXISTS idx_anomaly_disk ON anomaly_events(disk_id);");

            Execute("""
                CREATE TABLE IF NOT EXISTS daily_summary (
                    day             TEXT NOT NULL,
                    app_name        TEXT NOT NULL,
                    total_read      INTEGER NOT NULL,
                    total_write     INTEGER NOT NULL,
                    anomaly_count   INTEGER NOT NULL DEFAULT 0,
                    peak_hour       INTEGER,
                    peak_read_bps   INTEGER NOT NULL,
                    peak_write_bps  INTEGER NOT NULL,
                    PRIMARY KEY (day, app_name)
                ) WITHOUT ROWID;
                """);

            Execute("CREATE INDEX IF NOT EXISTS idx_daily_day ON daily_summary(day);");

            // disk_minute_stats 表:每磁盘每分钟聚合,供"上次运行回顾"按盘展示真实会话总量。
            // 取代过去从 anomaly_events 反推各盘统计的口径(异常事件只覆盖异常期间,不能代表整次运行)。
            // 新表单独迁移,不修改旧表;旧会话无此表数据时回顾页显示兼容提示。
            // Fix-C:增加 session_id 列,主键改为 (session_id, disk_id, minute_start),
            // 确保快速关闭重启时两次会话不会 upsert 到同一行。
            Execute("""
                CREATE TABLE IF NOT EXISTS disk_minute_stats (
                    session_id     INTEGER NOT NULL DEFAULT 0,
                    disk_id        TEXT    NOT NULL,
                    minute_start   TEXT    NOT NULL,
                    read_bytes     INTEGER NOT NULL,
                    write_bytes    INTEGER NOT NULL,
                    peak_read_bps  INTEGER NOT NULL,
                    peak_write_bps INTEGER NOT NULL,
                    avg_read_bps   INTEGER NOT NULL,
                    avg_write_bps  INTEGER NOT NULL,
                    sample_count   INTEGER NOT NULL DEFAULT 1,
                    PRIMARY KEY (session_id, disk_id, minute_start)
                ) WITHOUT ROWID;
                """);

            // Fix-C:旧表迁移 — 若表已存在但无 session_id 列,重建表带新主键
            MigrateDiskMinuteStatsSchema();

            Execute("CREATE INDEX IF NOT EXISTS idx_disk_minute_time ON disk_minute_stats(minute_start);");
            Execute("CREATE INDEX IF NOT EXISTS idx_disk_minute_disk ON disk_minute_stats(disk_id);");
            Execute("CREATE INDEX IF NOT EXISTS idx_disk_minute_session ON disk_minute_stats(session_id);");

            // physical_disk_minute_stats 表:Windows PhysicalDisk 设备层分钟账本。
            // 独立成表而不是给 disk_minute_stats 加 ID 前缀:旧程序继续读取原表,
            // 回退时不会把物理盘与逻辑卷两层相加。minute_start_utc 为对齐 60 s 的 UTC Unix 秒。
            // 主键含 session_id,同一分钟重复提交时按完整桶覆盖(非累加)。
            Execute("""
                CREATE TABLE IF NOT EXISTS physical_disk_minute_stats (
                    session_id        INTEGER NOT NULL,
                    device_key        TEXT    NOT NULL,
                    minute_start_utc  INTEGER NOT NULL,
                    label             TEXT    NOT NULL,
                    read_bytes        INTEGER NOT NULL,
                    write_bytes       INTEGER NOT NULL,
                    peak_read_bps     INTEGER NOT NULL,
                    peak_write_bps    INTEGER NOT NULL,
                    sample_count      INTEGER NOT NULL CHECK(sample_count > 0),
                    PRIMARY KEY (session_id, device_key, minute_start_utc)
                ) WITHOUT ROWID;
                """);
            Execute("CREATE INDEX IF NOT EXISTS idx_physical_disk_minute_time ON physical_disk_minute_stats(minute_start_utc);");

            // smart_snapshots 表:只读 SMART 快照(物理盘序列号 + 时间戳)。
            // 每小时轮询一次,存原始累计值(通电小时/磨损%/累计读写字节),供趋势图差分计算。
            // 独立保留 365 天(PurgeSmartData),不复用 PurgeOldData 的 90 天 cutoff。
            // logical_drives 为 JSON 数组(物理盘可含多分区),error 记录读取失败原因供诊断。
            Execute("""
                CREATE TABLE IF NOT EXISTS smart_snapshots (
                    physical_serial     TEXT    NOT NULL,
                    captured_at         TEXT    NOT NULL,
                    power_on_hours      INTEGER,
                    wear_percent        INTEGER,
                    total_bytes_written INTEGER,
                    total_bytes_read    INTEGER,
                    transport           TEXT    NOT NULL,
                    model               TEXT    NOT NULL,
                    logical_drives      TEXT    NOT NULL DEFAULT '[]',
                    error               TEXT,
                    PRIMARY KEY (physical_serial, captured_at)
                );
                """);

            Execute("CREATE INDEX IF NOT EXISTS idx_smart_serial_time ON smart_snapshots(physical_serial, captured_at);");

            // app_disk_minute_stats 表:应用×盘每分钟聚合,供热力图(Phase 2)。
            // 数据来源:ETW 归因快照(每盘 Top-N 进程),Phase 1 只建表不落库(落库移至 Phase 2)。
            // 主键含 session_id,与 disk_minute_stats 同款会话关联。ON CONFLICT 累加。
            Execute("""
                CREATE TABLE IF NOT EXISTS app_disk_minute_stats (
                    session_id   INTEGER NOT NULL DEFAULT 0,
                    app_name     TEXT    NOT NULL,
                    disk_id      TEXT    NOT NULL,
                    minute_start TEXT    NOT NULL,
                    read_bytes   INTEGER NOT NULL,
                    write_bytes  INTEGER NOT NULL,
                    sample_count INTEGER NOT NULL DEFAULT 1,
                    PRIMARY KEY (session_id, app_name, disk_id, minute_start)
                ) WITHOUT ROWID;
                """);

            Execute("CREATE INDEX IF NOT EXISTS idx_app_disk_time ON app_disk_minute_stats(minute_start);");
            Execute("CREATE INDEX IF NOT EXISTS idx_app_disk_app ON app_disk_minute_stats(app_name);");
            // Phase 2:按盘筛选查询(QueryAppDiskShares 的 disk_id 精确过滤)。
            Execute("CREATE INDEX IF NOT EXISTS idx_app_disk_disk ON app_disk_minute_stats(disk_id);");


            // sessions 表:记录每次应用运行周期(启动→退出),供概览页"上次运行回看"使用。
            // 启动时插入 started_at,下次启动时补全最近一行 ended_at(若仍为 NULL,说明上次未正常退出)。
            Execute("""
                CREATE TABLE IF NOT EXISTS sessions (
                    id          INTEGER PRIMARY KEY AUTOINCREMENT,
                    started_at  TEXT NOT NULL,
                    ended_at    TEXT
                );
                """);

            // schema 版本表(后续演进用)
            Execute("""
                CREATE TABLE IF NOT EXISTS schema_version (
                    version INTEGER PRIMARY KEY,
                    applied_at TEXT NOT NULL
                );
                """);

            // S1:抑制规则表。异常事件已迁移为 SQLite 单写,抑制规则此前仅 JSON 持久化,
            // 此表让两者同路径,消除 JSON 单点风险。type/direction 为可空枚举,存 INTEGER NULL。
            Execute("""
                CREATE TABLE IF NOT EXISTS suppression_rules (
                    id           TEXT PRIMARY KEY,
                    target_type  TEXT NOT NULL,
                    target_value TEXT NOT NULL,
                    type         INTEGER,
                    direction    INTEGER,
                    created_at   TEXT NOT NULL,
                    expires_at   TEXT
                ) WITHOUT ROWID;
                """);

            Execute("CREATE INDEX IF NOT EXISTS idx_suppression_target ON suppression_rules(target_type, target_value);");

            // monitoring_gaps 表:记录手动暂停造成的 OS 覆盖缺口,不修改 sessions 既有 schema。
            Execute("""
                CREATE TABLE IF NOT EXISTS monitoring_gaps (
                    id         INTEGER PRIMARY KEY AUTOINCREMENT,
                    started_at TEXT NOT NULL,
                    ended_at   TEXT
                );
                """);

            Execute("CREATE INDEX IF NOT EXISTS idx_monitoring_gaps_time ON monitoring_gaps(started_at, ended_at);");

            // 上次进程异常退出时开放的暂停缺口只能延伸到本次启动,不能污染之后的窗口。
            CloseOpenMonitoringGaps(DateTime.Now);

            // smart_alerts 表:SMART 磨损告警(Phase 3)。
            // severity 只存 AnomalySeverity.Warning=1 / Critical=2(Info=0 不入表,CHECK 约束兜底);
            // status 0=Active / 1=Recovered / 2=Suppressed(SmartAlertStatus)。
            // detected_at 为告警生命周期起点,recovered_at/suppressed_at 为终点(可空 = 仍活跃),
            // 查询按生命周期与区间重叠过滤。notified_at 为通知事件已派发时间(可空,更新不得抹掉)。
            // 独立保留 365 天(PurgeSmartData),不复用 PurgeOldData 的 90 天 cutoff。
            Execute("""
                CREATE TABLE IF NOT EXISTS smart_alerts (
                    id           TEXT    PRIMARY KEY,
                    physical_serial TEXT NOT NULL,
                    model        TEXT,
                    wear_percent INTEGER NOT NULL,
                    severity     INTEGER NOT NULL CHECK (severity IN (1, 2)),
                    status       INTEGER NOT NULL DEFAULT 0 CHECK (status IN (0, 1, 2)),
                    detected_at  TEXT    NOT NULL,
                    recovered_at TEXT,
                    suppressed_at TEXT,
                    notified_at  TEXT
                ) WITHOUT ROWID;
                """);

            Execute("CREATE INDEX IF NOT EXISTS idx_smart_alerts_serial ON smart_alerts(physical_serial, detected_at);");

            // 对账结果(设备计数 ↔ OS 逻辑盘统计):一个窗口 = 同一物理盘相邻两次 SMART 快照之间。
            // 派生数据,可重算 → 同键幂等覆盖(与 smart_snapshots 同语义,与 disk_minute_stats 的累加相反)。
            // 独立新增表而非给 smart_snapshots 加列:已有表 schema 是仓库级禁区。
            // state 取 ReconcileState 的整数值(0..7),顺序是契约,不得重排。
            // 保留策略跟随 PurgeSmartData(365 天),避免"快照还在、对账先没了"。
            Execute("""
                CREATE TABLE IF NOT EXISTS io_reconciliation (
                    physical_serial     TEXT    NOT NULL,
                    window_from         TEXT    NOT NULL,
                    window_to           TEXT    NOT NULL,
                    disk_ids            TEXT    NOT NULL DEFAULT '[]',
                    transport           TEXT    NOT NULL,
                    state               INTEGER NOT NULL,
                    window_seconds      REAL    NOT NULL,
                    covered_seconds     REAL    NOT NULL,
                    device_read_bytes   INTEGER,
                    device_write_bytes  INTEGER,
                    os_read_bytes       INTEGER NOT NULL DEFAULT 0,
                    os_write_bytes      INTEGER NOT NULL DEFAULT 0,
                    read_ratio          REAL,
                    write_ratio         REAL,
                    quantization_bytes  INTEGER NOT NULL DEFAULT 0,
                    computed_at         TEXT    NOT NULL,
                    PRIMARY KEY (physical_serial, window_from, window_to)
                ) WITHOUT ROWID;
                """);

            Execute("CREATE INDEX IF NOT EXISTS idx_reconcile_serial_time ON io_reconciliation(physical_serial, window_to);");

            // P2:schema_version 此前只建表从未写入(E1 实测空表),与文档"记录数据库版本"不符。
            // 现补记当前版本基线。历史迁移(MigrateDiskMinuteStatsSchema)仍按结构探测,
            // 不依赖此表判定——旧库(空表)与新库行为一致,仅供诊断与后续演进参考。
            // INSERT OR IGNORE 保证幂等,不覆盖已有记录的 applied_at。
            using (var versionCmd = _connection.CreateCommand())
            {
                versionCmd.CommandText =
                    "INSERT OR IGNORE INTO schema_version (version, applied_at) VALUES (@version, @appliedAt);";
                versionCmd.Parameters.AddWithValue("@version", CurrentSchemaVersion);
                versionCmd.Parameters.AddWithValue("@appliedAt", FormatDateTime(DateTime.Now));
                versionCmd.ExecuteNonQuery();
            }

            _initialized = true;
        }
    }

    /// <summary>
    /// Fix-C:迁移 disk_minute_stats 表,确保包含 session_id 列且主键为 (session_id, disk_id, minute_start)。
    /// 若表已存在但使用旧主键 (disk_id, minute_start),则重建表:旧数据 session_id 设为 0(无法追溯)。
    /// 幂等:仅当 session_id 列存在且复合主键顺序正确时直接返回。
    /// P2(第四轮复审):单事务原子化(rename→create→copy→verify→drop),避免中断后数据困在 _old 表;
    /// 迁移失败记录明确错误而非静默吞掉;启动时识别并恢复残留 _old 表(旧版本非原子迁移中断残留)。
    /// </summary>
    private void MigrateDiskMinuteStatsSchema()
    {
        // 同时读取列与主键序号。仅检查 session_id 是否存在会漏掉
        // "已有该列、但主键仍为旧结构"的过渡 schema。
        var primaryKeyOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using (var schemaCmd = _connection.CreateCommand())
        {
            schemaCmd.CommandText = "PRAGMA table_info('disk_minute_stats');";
            using var reader = schemaCmd.ExecuteReader();
            while (reader.Read())
            {
                primaryKeyOrder[reader.GetString(1)] = reader.GetInt32(5);
            }
        }

        if (primaryKeyOrder.Count == 0) return;

        var hasSessionId = primaryKeyOrder.ContainsKey("session_id");
        var hasExpectedPrimaryKey = hasSessionId
            && primaryKeyOrder.GetValueOrDefault("session_id") == 1
            && primaryKeyOrder.GetValueOrDefault("disk_id") == 2
            && primaryKeyOrder.GetValueOrDefault("minute_start") == 3
            && primaryKeyOrder
                .Where(pair => pair.Value > 0)
                .All(pair => pair.Key.Equals("session_id", StringComparison.OrdinalIgnoreCase)
                    || pair.Key.Equals("disk_id", StringComparison.OrdinalIgnoreCase)
                    || pair.Key.Equals("minute_start", StringComparison.OrdinalIgnoreCase));

        if (hasExpectedPrimaryKey)
        {
            // 已迁移:恢复残留 _old 表数据(旧版本非原子迁移中断可能导致 _old 残留)
            RecoverOldDiskMinuteTableIfNeeded();
            return;
        }

        // 单事务重建,确保 rename→create→copy→drop 原子完成。
        // 使用独立临时表名,避免与旧版本遗留的 disk_minute_stats_old 冲突。
        // 中断时事务自动回滚,表名恢复为 disk_minute_stats(旧表),下次启动重试。
        using var tx = _connection.BeginTransaction();
        try
        {
            // rename 旧表
            using (var cmd = _connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "ALTER TABLE disk_minute_stats RENAME TO disk_minute_stats_migration_old;";
                cmd.ExecuteNonQuery();
            }
            // create 新表(带 session_id,复合主键)
            using (var cmd = _connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    CREATE TABLE disk_minute_stats (
                        session_id     INTEGER NOT NULL DEFAULT 0,
                        disk_id        TEXT    NOT NULL,
                        minute_start   TEXT    NOT NULL,
                        read_bytes     INTEGER NOT NULL,
                        write_bytes    INTEGER NOT NULL,
                        peak_read_bps  INTEGER NOT NULL,
                        peak_write_bps INTEGER NOT NULL,
                        avg_read_bps   INTEGER NOT NULL,
                        avg_write_bps  INTEGER NOT NULL,
                        sample_count   INTEGER NOT NULL DEFAULT 1,
                        PRIMARY KEY (session_id, disk_id, minute_start)
                    ) WITHOUT ROWID;
                    """;
                cmd.ExecuteNonQuery();
            }
            // 统计旧表行数(供复制后校验)
            long oldCount;
            using (var cmd = _connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT COUNT(*) FROM disk_minute_stats_migration_old;";
                oldCount = (long)cmd.ExecuteScalar()!;
            }
            // 无 session_id 的旧表数据归入兼容会话 0；若列已存在则保留原会话关联。
            using (var cmd = _connection.CreateCommand())
            {
                cmd.Transaction = tx;
                var sessionIdExpression = hasSessionId ? "session_id" : "0";
                cmd.CommandText = $"""
                    INSERT INTO disk_minute_stats
                        (session_id, disk_id, minute_start, read_bytes, write_bytes,
                         peak_read_bps, peak_write_bps, avg_read_bps, avg_write_bps, sample_count)
                    SELECT {sessionIdExpression}, disk_id, minute_start, read_bytes, write_bytes,
                           peak_read_bps, peak_write_bps, avg_read_bps, avg_write_bps, sample_count
                    FROM disk_minute_stats_migration_old;
                    """;
                cmd.ExecuteNonQuery();
            }
            // P2:校验复制行数一致,不一致则回滚(数据完整性优先)
            long newCount;
            using (var cmd = _connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT COUNT(*) FROM disk_minute_stats;";
                newCount = (long)cmd.ExecuteScalar()!;
            }
            if (newCount != oldCount)
            {
                throw new InvalidOperationException(
                    $"disk_minute_stats 迁移行数不匹配:旧表 {oldCount} 行,新表 {newCount} 行,回滚以保护数据");
            }
            // 删除旧表(同一事务内,commit 后才真正生效)
            using (var cmd = _connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DROP TABLE disk_minute_stats_migration_old;";
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            RecoverOldDiskMinuteTableIfNeeded();
        }
        catch (Exception ex)
        {
            // 回滚后恢复原表。向构造函数报告失败,由其将历史功能明确降级为不可用，
            // 避免继续使用错误 schema 并静默丢失分钟记录。
            try { tx.Rollback(); } catch { /* 回滚失败已无法恢复,忽略 */ }
            throw new InvalidOperationException("disk_minute_stats schema 迁移失败，已回滚", ex);
        }
    }

    /// <summary>
    /// P2:恢复残留的 disk_minute_stats_old 表数据。
    /// 旧版本非原子迁移(rename 后中断)可能导致 _old 残留:EnsureSchema 创建新空表(带 session_id),
    /// 旧数据被困在 _old。本方法将 _old 数据 merge 到当前表(session_id=0,主键冲突跳过),然后 DROP _old。
    /// 仅在当前 disk_minute_stats 已有 session_id 列时调用(INSERT 需要 session_id 列存在)。
    /// </summary>
    private void RecoverOldDiskMinuteTableIfNeeded()
    {
        bool oldExists;
        using (var cmd = _connection.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='disk_minute_stats_old'";
            oldExists = Convert.ToInt64(cmd.ExecuteScalar()) > 0;
        }
        if (!oldExists) return;

        try
        {
            using var tx = _connection.BeginTransaction();
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = tx;
            // merge:INSERT OR IGNORE 跳过主键冲突(session_id=0 + disk_id + minute_start)
            cmd.CommandText = """
                INSERT OR IGNORE INTO disk_minute_stats
                    (session_id, disk_id, minute_start, read_bytes, write_bytes,
                     peak_read_bps, peak_write_bps, avg_read_bps, avg_write_bps, sample_count)
                SELECT 0, disk_id, minute_start, read_bytes, write_bytes,
                       peak_read_bps, peak_write_bps, avg_read_bps, avg_write_bps, sample_count
                FROM disk_minute_stats_old;
                """;
            cmd.ExecuteNonQuery();
            cmd.CommandText = "DROP TABLE disk_minute_stats_old;";
            cmd.ExecuteNonQuery();
            tx.Commit();
            System.Diagnostics.Debug.WriteLine("[HistoryStore] 已恢复 disk_minute_stats_old 残留数据并清理");
        }
        catch (Exception ex)
        {
            // 恢复失败仍吞异常不阻断启动,但记录错误便于排查 _old 残留数据未恢复。
            _logError(ex, "HistoryStore.RecoverOldDiskMinuteTableIfNeeded");
        }
    }

    // ============== sessions ==============

    /// <summary>
    /// 开启一次新的运行会话:补全所有未结束(ended_at IS NULL)的会话 ended_at,
    /// 再插入新会话 started_at=now。返回新会话的 id。
    /// 最新一条遗留开放会话沿用三张分钟表的最大分钟时间;更早的遗留开放会话只按
    /// 自身 session_id 的分钟记录(并受下一条会话 started_at 上界截断)补全,
    /// 避免旧崩溃会话被全局最新分钟拉长成幽灵长区间。
    /// 在 App 启动时调用一次。
    /// </summary>
    public long BeginSession()
    {
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            if (IsDbUnavailable())
            {
                _logError(new InvalidOperationException("HistoryStore 数据库不可用"), "HistoryStore.BeginSession");
                return -1;
            }
            long newId = -1;
            var ok = TryExecuteInTransaction(tx =>
            {
                // R-H1:先查出全部未闭合会话(id 升序)。仅对最新一条沿用全局最大分钟时间,
                // 更早的遗留开放会话逐个按自身统计闭合并受下一条会话 started_at 上界截断,
                // 防止 1 个月前崩溃的旧会话被全局 maxMinute 拉长到今天并与后续会话重叠。
                var openSessions = new List<(long Id, string StartedAt)>();
                using (var openCmd = _connection.CreateCommand())
                {
                    openCmd.Transaction = tx;
                    openCmd.CommandText = "SELECT id, started_at FROM sessions WHERE ended_at IS NULL ORDER BY id ASC;";
                    using var openReader = openCmd.ExecuteReader();
                    while (openReader.Read())
                    {
                        openSessions.Add((openReader.GetInt64(0), openReader.GetString(1)));
                    }
                }

                if (openSessions.Count > 0)
                {
                    var latestOpen = openSessions[^1];
                    // 补全最近一个未正常关闭的会话(ended_at 仍为 NULL)。
                    // Fix-5:ended_at 取 app_minute_stats / disk_minute_stats /
                    // physical_disk_minute_stats 中最新分钟时间的较大值,避免进程采集关闭但
                    // 磁盘统计正常时会话退化成零时长;均无数据时回退到 started_at(极短会话)。
                    // H-12:三张表的最大时间拆为 3 个可分别命中索引的独立聚合查询
                    // (idx_app_minute_time / idx_disk_minute_time / idx_physical_disk_minute_time),
                    // 避免原先 UNION ALL 复合子查询与 strftime 包裹索引列导致每次启动全表扫描 90 天大表。
                    // SQLite 标量 MAX(a,b) 任一参数为 NULL 会返回 NULL,故在 C# 中先取非空最大值,
                    // SQL 中再用 MAX(COALESCE(@maxMinute, started_at), started_at) 保证
                    // ended_at 非 NULL 且 >= started_at。
                    var appMax = ReadScalarString(tx, "SELECT MAX(minute_start) FROM app_minute_stats;");
                    var diskMax = ReadScalarString(tx, "SELECT MAX(minute_start) FROM disk_minute_stats;");
                    var physicalMax = ReadScalarString(tx, """
                        SELECT strftime('%Y-%m-%dT%H:%M:%S', MAX(minute_start_utc), 'unixepoch', 'localtime')
                        FROM physical_disk_minute_stats;
                        """);
                    var maxMinute = MaxIsoString(appMax, diskMax, physicalMax);

                    using (var closeCmd = _connection.CreateCommand())
                    {
                        closeCmd.Transaction = tx;
                        closeCmd.CommandText = """
                            UPDATE sessions SET ended_at = MAX(COALESCE(@maxMinute, started_at), started_at)
                            WHERE id = @id;
                            """;
                        closeCmd.Parameters.AddWithValue("@maxMinute", (object?)maxMinute ?? DBNull.Value);
                        closeCmd.Parameters.AddWithValue("@id", latestOpen.Id);
                        closeCmd.ExecuteNonQuery();
                    }

                    // R-H1:更早的遗留开放会话按自身 session_id 的分钟记录闭合(均走主键前缀),
                    // 并受下一条会话 started_at 作上界截断;无自身统计时回退为自身 started_at。
                    for (var i = 0; i < openSessions.Count - 1; i++)
                    {
                        var (sessionId, startedAt) = openSessions[i];
                        var ownDiskMax = ReadScalarString(tx,
                            "SELECT MAX(minute_start) FROM disk_minute_stats WHERE session_id = @sid;",
                            "@sid", sessionId);
                        var ownPhysicalMax = ReadScalarString(tx, """
                            SELECT strftime('%Y-%m-%dT%H:%M:%S', MAX(minute_start_utc), 'unixepoch', 'localtime')
                            FROM physical_disk_minute_stats WHERE session_id = @sid;
                            """, "@sid", sessionId);
                        var ownMax = MaxIsoString(ownDiskMax, ownPhysicalMax);
                        var nextStartedAt = ReadScalarString(tx,
                            "SELECT MIN(started_at) FROM sessions WHERE id > @id;",
                            "@id", sessionId);

                        var endedAt = ownMax ?? startedAt;
                        if (!string.IsNullOrEmpty(nextStartedAt)
                            && string.CompareOrdinal(endedAt, nextStartedAt) > 0)
                        {
                            endedAt = nextStartedAt;
                        }
                        if (string.CompareOrdinal(endedAt, startedAt) < 0)
                        {
                            endedAt = startedAt;
                        }

                        using var oldCloseCmd = _connection.CreateCommand();
                        oldCloseCmd.Transaction = tx;
                        oldCloseCmd.CommandText = "UPDATE sessions SET ended_at = @endedAt WHERE id = @id;";
                        oldCloseCmd.Parameters.AddWithValue("@endedAt", endedAt);
                        oldCloseCmd.Parameters.AddWithValue("@id", sessionId);
                        oldCloseCmd.ExecuteNonQuery();
                    }
                }

                // 插入新会话
                using (var insertCmd = _connection.CreateCommand())
                {
                    insertCmd.Transaction = tx;
                    insertCmd.CommandText = """
                        INSERT INTO sessions (started_at, ended_at) VALUES (@now, NULL);
                        SELECT last_insert_rowid();
                        """;
                    insertCmd.Parameters.AddWithValue("@now", FormatDateTime(DateTime.Now));
                    newId = (long)insertCmd.ExecuteScalar()!;
                }
            }, ex => _logError(ex, "HistoryStore.BeginSession"));
            return ok ? newId : -1;
        }
    }

    /// <summary>
    /// 结束当前会话:把最近一个未结束(ended_at IS NULL)的会话置 ended_at=now。
    /// 在 App 优雅关闭时调用,使本次会话立即可被"上次运行回看"查询到,
    /// 而不必等下次启动 BeginSession 补全。失败不阻断关闭流程。
    /// </summary>
    public void EndSession()
    {
        BeforeHistoryStoreLockForTesting?.Invoke();
        lock (_gate)
        {
            if (IsDbUnavailable()) return;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    UPDATE sessions SET ended_at = @now
                    WHERE id = (SELECT id FROM sessions WHERE ended_at IS NULL ORDER BY id DESC LIMIT 1);
                    """;
                cmd.Parameters.AddWithValue("@now", FormatDateTime(DateTime.Now));
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                // 关闭路径上的写失败不阻断
                _logError(ex, "HistoryStore.EndSession");
            }
        }
    }

    /// <summary>
    /// 查询上一次已结束的会话(ended_at IS NOT NULL,按 id 降序取首个)。
    /// 跳过持续时间不足 5 分钟的极短会话,避免短暂打开后关闭导致"上次运行"指向短会话(B2 修复)。
    /// 用于概览页"上次运行回看"。若无已结束会话返回 null。
    /// </summary>
    public SessionRecord? GetLastFinishedSession()
    {
        lock (_gate)
        {
            if (IsDbUnavailable()) return null;
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    SELECT id, started_at, ended_at FROM sessions
                    WHERE ended_at IS NOT NULL
                      AND (julianday(ended_at) - julianday(started_at)) * 1440 >= 5
                    ORDER BY id DESC LIMIT 1;
                    """;
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    return new SessionRecord
                    {
                        Id = reader.GetInt64(0),
                        StartedAt = ParseDateTime(reader.GetString(1)),
                        EndedAt = ParseDateTime(reader.GetString(2))
                    };
                }
            }
            catch (Exception ex)
            {
                _logError(ex, "HistoryStore.GetLastFinishedSession");
            }
            return null;
        }
    }

    /// <summary>
    /// Fix-D 测试辅助:按 id 查询会话记录(不受 5 分钟时长过滤限制)。
    /// 供测试验证崩溃恢复时 ended_at >= started_at。
    /// 注:ended_at 为 NULL(未结束)时返回 DateTime.MinValue,与真实时间区分。
    /// </summary>

    private void Execute(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private int UpsertAnomalyEventInternal(Action<SqliteCommand> prepareCommand)
    {
        // H-11:不再静默吞掉单条 SQL 失败;异常交由外层事务块 SafeRollback 并记录日志,
        // 避免批量事务在部分失败后仍正常 Commit 造成半截提交。
        using var cmd = _connection.CreateCommand();
        prepareCommand(cmd);
        return cmd.ExecuteNonQuery();
    }

    private void CreateEventInsertCommand(SqliteCommand cmd, AnomalyEvent ev, SqliteTransaction tx)
    {
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO anomaly_events
                (id, disk_id, type, direction, severity, status,
                 started_at, ended_at, peak_bytes_per_sec,
                 total_read_bytes, total_write_bytes, rule_summary,
                 suspected_processes, user_action_at, user_action)
            VALUES
                (@id, @disk, @type, @dir, @sev, @stat,
                 @start, @end, @peak,
                 @trb, @twb, @rule,
                 @sus, @uat, @ua)
            ON CONFLICT(id) DO UPDATE SET
                disk_id = excluded.disk_id,
                type = excluded.type,
                direction = excluded.direction,
                severity = excluded.severity,
                status = excluded.status,
                ended_at = excluded.ended_at,
                peak_bytes_per_sec = excluded.peak_bytes_per_sec,
                total_read_bytes = excluded.total_read_bytes,
                total_write_bytes = excluded.total_write_bytes,
                rule_summary = excluded.rule_summary,
                suspected_processes = excluded.suspected_processes,
                user_action_at = excluded.user_action_at,
                user_action = excluded.user_action;
            """;
        BindEventParameters(cmd, ev);
    }

    /// <summary>
    /// 迁移专用:INSERT OR IGNORE 语义,已存在同 id 跳过(不覆盖运行期已更新的事件)。
    /// ExecuteNonQuery 返回 1=新插入,0=被忽略。
    /// </summary>
    private void CreateEventInsertIfAbsentCommand(SqliteCommand cmd, AnomalyEvent ev, SqliteTransaction tx)
    {
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO anomaly_events
                (id, disk_id, type, direction, severity, status,
                 started_at, ended_at, peak_bytes_per_sec,
                 total_read_bytes, total_write_bytes, rule_summary,
                 suspected_processes, user_action_at, user_action)
            VALUES
                (@id, @disk, @type, @dir, @sev, @stat,
                 @start, @end, @peak,
                 @trb, @twb, @rule,
                 @sus, @uat, @ua)
            ON CONFLICT(id) DO NOTHING;
            """;
        BindEventParameters(cmd, ev);
    }

    private static void BindEventParameters(SqliteCommand cmd, AnomalyEvent ev)
    {
        cmd.Parameters.AddWithValue("@id", ev.Id);
        cmd.Parameters.AddWithValue("@disk", ev.DiskId);
        cmd.Parameters.AddWithValue("@type", (int)ev.Type);
        cmd.Parameters.AddWithValue("@dir", (int)ev.Direction);
        cmd.Parameters.AddWithValue("@sev", (int)ev.Severity);
        cmd.Parameters.AddWithValue("@stat", (int)ev.Status);
        cmd.Parameters.AddWithValue("@start", FormatDateTime(ev.StartedAt));
        cmd.Parameters.AddWithValue("@end", ev.EndedAt.HasValue ? FormatDateTime(ev.EndedAt.Value) : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@peak", ev.PeakBytesPerSec);
        cmd.Parameters.AddWithValue("@trb", ev.TotalReadBytes);
        cmd.Parameters.AddWithValue("@twb", ev.TotalWriteBytes);
        cmd.Parameters.AddWithValue("@rule", ev.RuleSummary);
        cmd.Parameters.AddWithValue("@sus", JsonSerializer.Serialize(ev.SuspectedProcesses, JsonOptions));
        cmd.Parameters.AddWithValue("@uat", ev.UserActionAt.HasValue ? FormatDateTime(ev.UserActionAt.Value) : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@ua", (object?)ev.UserAction ?? DBNull.Value);
    }

    private static AnomalyEvent ReadAnomalyEvent(SqliteDataReader reader)
    {
        var ev = new AnomalyEvent
        {
            Id = reader.GetString(0),
            DiskId = reader.GetString(1),
            Type = (AnomalyType)reader.GetInt32(2),
            Direction = (AnomalyDirection)reader.GetInt32(3),
            Severity = (AnomalySeverity)reader.GetInt32(4),
            Status = (AnomalyStatus)reader.GetInt32(5),
            StartedAt = ParseDateTime(reader.GetString(6)),
            EndedAt = reader.IsDBNull(7) ? null : ParseDateTime(reader.GetString(7)),
            PeakBytesPerSec = reader.GetInt64(8),
            TotalReadBytes = reader.GetInt64(9),
            TotalWriteBytes = reader.GetInt64(10),
            RuleSummary = reader.GetString(11),
            SuspectedProcesses = JsonSerializer.Deserialize<List<AnomalySuspect>>(reader.GetString(12)) ?? new(),
            UserActionAt = reader.IsDBNull(13) ? null : ParseDateTime(reader.GetString(13)),
            UserAction = reader.IsDBNull(14) ? null : reader.GetString(14)
        };
        return ev;
    }

    /// <summary>本地时间 → ISO8601 字符串(便于 SQLite 字符串比较与排序)。</summary>
    private static string FormatDateTime(DateTime dt)
    {
        return dt.ToString("yyyy-MM-ddTHH:mm:ss");
    }

    private static DateTime ParseDateTime(string s)
    {
        return DateTime.ParseExact(s, "yyyy-MM-ddTHH:mm:ss", null);
    }

    /// <summary>热力图单个单元格:某日期某小时的读/写/总字节。</summary>
    public sealed class HourlyHeatCell
    {
        public string DayText { get; set; } = string.Empty;
        public int Hour { get; set; }
        public long ReadBytes { get; set; }
        public long WriteBytes { get; set; }
        public long TotalBytes { get; set; }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            // 正常关闭时执行 WAL checkpoint,将 WAL 文件内容合并到主数据库,
            // 降低异常终止后 WAL/SHM 文件残留导致 SQLITE_IOERR 的风险。
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                cmd.ExecuteNonQuery();
            }
            catch { /* checkpoint 失败不影响关闭 */ }

            try { _connection.Dispose(); } catch { /* 忽略关闭异常 */ }
        }
    }
}
