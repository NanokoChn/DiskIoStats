using DiskIoStats.Attribution.Contracts;

namespace DiskIoStats.Attribution.Core;

/// <summary>
/// 按逻辑盘符归属进程 I/O 的聚合器(纯逻辑,不依赖 TraceEvent)。
/// 接收来自 ETW 事件的原始调用(FileKey、PID、字节数、方向),完成"事件→盘符"映射与聚合。
/// 与 ETW 会话管理解耦,便于用合成数据单元测试映射/聚合/快照逻辑。
/// </summary>
/// <remarks>
/// 线程安全:ETW 事件回调在 source.Process() 后台线程触发,Snapshot 由采样定时器/UI 线程调用,
/// 故所有读写经 _gate 锁串行化。事件流量下锁竞争极低(单回调线程 + 周期性快照)。
///
/// 关联键(Windows ETW 合约):
/// - FileIOName 事件提供 FileKey + FileName,经 ILogicalDriveResolver 解析为 DriveResolution
/// - 只有 IsResolved=true 时建立 FileKey→盘符映射;未解析时不建映射,后续 IO 归 &lt;unknown&gt; (Low)
/// - FileIOReadWrite 事件的 FileKey 与 FileIOName 的 FileKey 关联(TraceEvent 库已处理原生 FileObject↔FileKey 映射)
/// - FileIOClose(FileIOSimpleOpTraceData) 的 FileKey 用于清理映射
///
/// S8 时序修复(Gate A 实验报告 §5.3):
/// Read/Write 事件的 FileKey 可能在 Create 事件之前被处理,导致映射未命中。
/// 修复:未映射事件进入 pending 缓存,Create/Name 事件到达后回填归因。
/// pendingRetentionSeconds=0 时禁用 pending(立即归 &lt;unknown&gt;,用于旧测试兼容)。
///
/// 映射生命周期(文档 §8.1):
/// - 主要清理由 FileIOClose 驱动(OnFileClosed 移除映射)
/// - TTL 仅作漏 Close 的兜底(retentionSeconds),不再使用 60 秒短值
/// - 必须设置映射容量上限(MaxFileKeyMapSize)和驱逐计数(_evictedMappings),
///   避免长期服务无界增长;达到上限时按 LRU(最久未见)驱逐并计数
/// </remarks>
public sealed class DriveAttributionAggregator
{
    private readonly object _gate = new();
    // FileKey→盘符映射。只存盘符不存完整路径(隐私)。
    private readonly Dictionary<ulong, MappingEntry> _fileKeyToDrive = new();
    // FileObject→盘符映射(P1:双重查找)。FileIOCreate(opcode 64)提供 FileObject→FileName,
    // FileIOReadWrite 同时有 FileKey 和 FileObject。先查 FileKey,未命中再查 FileObject。
    private readonly Dictionary<ulong, MappingEntry> _fileObjectToDrive = new();
    private readonly Dictionary<(int pid, string drive), AggregatedEntry> _window = new();

    // S8 修复:未映射事件 pending 缓存,等待 Create/Name 回填
    private readonly Dictionary<ulong, List<PendingEvent>> _pendingByFileKey = new();

    private readonly int _retentionSeconds;
    private readonly int _pendingRetentionSeconds;
    private readonly int _maxFileKeyMapSize;
    // FileObject 映射容量上限(修复:原实现仅依赖 TTL 清理,突发文件活动时可能快速增长)
    // 与 _maxFileKeyMapSize 一致,达到上限时按 LRU 驱逐
    private readonly int _maxFileObjectMapSize;
    private long _eventsProcessed;
    private long _unmappedEvents;
    private long _unresolvedNames;
    private long _fileNameEvents;
    private long _fileCreateEvents;
    private long _fileRundownEvents;
    private long _resolvedNameEvents;
    private long _mappingHits;
    private long _backfilledEvents;
    private long _evictedMappings;

    // P0 归因质量:字节级统计。_unmappedEvents 是事件计数(次),无法计算"未识别字节占比"。
    // 新增字节级计数器,供质量阈值(<1%正常 / 连续3窗>1%降级 / 单窗>5%告警)使用。
    private long _totalBytes;              // 累计处理字节数(所有 OnFileIo 事件)
    private long _unmappedBytes;           // 累计未归因字节数(归 unknown 或因容量/Close 丢失)
    private long _windowTotalBytes;        // 当前窗口(两次 Snapshot 之间)总字节数
    private long _windowUnmappedBytes;     // 当前窗口未归因字节数
    // WP8-5: 窗口峰值条目数(单次窗口内 _window 最大条目数,供容量规划)
    private int _peakWindowEntries;
    // 上一次 Snapshot 的窗口未识别占比(0~1),供质量状态机判定
    private double _lastWindowUnmappedRatio;

    // pending 容量上限,防 ETW 突发流量下无界增长
    private const int MaxPendingPerFileKey = 64;
    private const int MaxPendingTotal = 10000;

    // FileKey→盘符映射表默认容量上限(文档 §8.1:必须设置映射容量上限)
    // 65536 条目 × ~40 字节 ≈ 2.6MB 内存预算,覆盖典型工作集。
    private const int DefaultMaxFileKeyMapSize = 65536;

    // P1:每个聚合样本最多保留的文件路径数(按读写量降序),超出则丢弃最小的。
    // 控制内存:每个 FileAgg ~64 字节,10 条 × 每窗口数百样本 ≈ 数百 KB。
    private const int MaxTopFilesPerSample = 10;

    /// <param name="retentionSeconds">映射条目保留秒数(映射 TTL);超时未更新的条目在 Snapshot 时清理。
    /// 防止漏掉 Close 事件时映射无界增长。0 表示不启用 TTL(仅靠 Close 清理)。</param>
    /// <param name="pendingRetentionSeconds">未映射事件 pending 缓存秒数;超过该时长未收到 Create/Name 的
    /// pending 事件在 Snapshot 时归 &lt;unknown&gt; Low。0 表示禁用 pending(立即归 &lt;unknown&gt;,旧行为)。
    /// 生产默认 5s:S8 实验显示 Create 通常在 Read 后毫秒级到达,5s 足够覆盖事件乱序窗口。</param>
    /// <param name="maxFileKeyMapSize">FileKey→盘符映射表容量上限(文档 §8.1)。达到上限时按 LRU 驱逐。
    /// 默认 65536;测试可传入小值验证驱逐逻辑。最小值 1。</param>
    public DriveAttributionAggregator(int retentionSeconds = 60, int pendingRetentionSeconds = 5,
        int maxFileKeyMapSize = DefaultMaxFileKeyMapSize)
    {
        _retentionSeconds = Math.Max(0, retentionSeconds);
        _pendingRetentionSeconds = Math.Max(0, pendingRetentionSeconds);
        _maxFileKeyMapSize = Math.Max(1, maxFileKeyMapSize);
        // FileObject 映射与 FileKey 映射使用相同容量上限(修复:原实现无硬上限)
        _maxFileObjectMapSize = Math.Max(1, maxFileKeyMapSize);
    }

    /// <summary>
    /// 记录 FileKey→盘符映射(由 FileIOName/FileCreate/FileRundown 事件触发)。
    /// 路径解析已由 ILogicalDriveResolver 完成,聚合器只接收解析结果。
    /// 只有 IsResolved=true 时才建立映射;未解析时不建映射,增加未解析计数。
    /// 同一 FileKey 多次命名时覆盖(文件流可能被复用)。
    /// WP-A Gate A:通过 eventType 区分 Name/Create/Rundown,用于验证 FileRundown 补齐行为。
    /// S8 修复:建立映射后回填该 FileKey 的 pending 事件。
    /// </summary>
    public void OnFileNamed(ulong fileKey, DriveResolution resolution, DateTime timestamp,
        FileNameEventType eventType = FileNameEventType.Name, string? filePath = null)
    {
        lock (_gate)
        {
            // FileNameEvents 始终统计三类事件总数(向后兼容现有 UI 文本与测试语义)
            _fileNameEvents++;
            if (eventType == FileNameEventType.Create) _fileCreateEvents++;
            else if (eventType == FileNameEventType.Rundown) _fileRundownEvents++;
            if (!resolution.IsResolved)
            {
                _unresolvedNames++;
                return;
            }
            _resolvedNameEvents++;

            // 容量上限检查(文档 §8.1):仅在新键(非覆盖)且达到上限时触发批量 LRU 驱逐
            // 修复(审查报告问题8):原实现每次新增都 O(n) 扫描找最旧项,满载后形成延迟尖峰
            // 改为批量驱逐 10% 旧项,减少驱逐频率和锁持有时间
            if (!_fileKeyToDrive.ContainsKey(fileKey) && _fileKeyToDrive.Count >= _maxFileKeyMapSize)
            {
                EvictOldestMappingsBatch();
            }

            // P1:同时保留完整文件路径(NT 路径),供 OnFileIo 命中时归因到具体文件。
            _fileKeyToDrive[fileKey] = new MappingEntry { Drive = resolution.Drive, FilePath = filePath, LastSeen = timestamp };

            // S8 回填:将该 FileKey 的 pending 事件归因到刚解析的盘符
            if (_pendingByFileKey.TryGetValue(fileKey, out var pending) && pending.Count > 0)
            {
                foreach (var e in pending)
                {
                    // Fix-3:回填成功时将 pending 字节计入当前窗口的 total(作为已归因)
                    _windowTotalBytes += e.Bytes;
                    // P1:回填时也带上刚解析的文件路径
                    ApplyToWindow(e.Pid, resolution.Drive, e.ProcessName, e.ExecutablePath,
                        e.Bytes, e.IsWrite, e.Timestamp, AttributionConfidence.High, filePath);
                    _backfilledEvents++;
                }
                pending.Clear();
                _pendingByFileKey.Remove(fileKey);
            }
        }
    }

    /// <summary>
    /// 记录 FileObject→盘符映射(P1:双重查找)。
    /// 由 FileIOCreate(opcode 64)事件触发,该事件提供 FileObject + FileName(直接从 payload 提取)。
    /// FileIOReadWrite 事件同时包含 FileKey 和 FileObject,先查 FileKey 未命中再查 FileObject。
    /// </summary>
    public void OnFileObjectNamed(ulong fileObject, DriveResolution resolution, DateTime timestamp, string? filePath = null)
    {
        lock (_gate)
        {
            if (!resolution.IsResolved)
            {
                _unresolvedNames++;
                return;
            }
            _resolvedNameEvents++;

            // 容量上限检查(修复:原实现无硬上限,突发文件活动时可能快速增长)
            // 仅在新键(非覆盖)且达到上限时触发批量 LRU 驱逐,与 _fileKeyToDrive 策略一致
            if (!_fileObjectToDrive.ContainsKey(fileObject) && _fileObjectToDrive.Count >= _maxFileObjectMapSize)
            {
                EvictOldestFileObjectMappingsBatch();
            }

            _fileObjectToDrive[fileObject] = new MappingEntry { Drive = resolution.Drive, FilePath = filePath, LastSeen = timestamp };
        }
    }

    /// <summary>
    /// FileIOClose 事件处理。
    ///
    /// 设计决策:Close 后**不立即删除映射**,仅清理 pending。映射仅靠 TTL(300s)和容量上限清理。
    ///
    /// 根因(生产实测):短生命周期文件(DLL加载、配置读取)的典型模式是 打开→少量IO→关闭。
    /// 若 Close 立即删除映射,映射在两次 Snapshot(5s)之间就被销毁,导致:
    /// - 45个名称事件建立44个映射,但42个被 Close 清理,映射表只剩2条
    /// - 命中率仅 0.9%(55/5859),大部分 IO 归 unknown
    ///
    /// Close 后保留映射的安全性:
    /// - FileKey 复用时,新文件打开会触发 Name/Create 事件,覆盖旧映射到新盘符
    /// - Gate A S5 证实 Close+重开无误归因(新 Name 事件更新映射)
    /// - TTL(300s)和容量上限(65536)防止映射无界增长
    /// - Windows Cache Manager 对已关闭文件的缓存 IO 仍能命中映射(归因到正确盘符)
    ///
    /// S8:Close 时该 FileKey 的 pending 事件永远无法回填,归 unmapped。
    /// </summary>
    public void OnFileClosed(ulong fileKey)
    {
        lock (_gate)
        {
            // 不删除 _fileKeyToDrive 映射,仅靠 TTL 和容量上限清理。
            // 这样短生命周期文件的 IO 仍能在 TTL 窗口内命中映射。
            // pending 事件永远等不到 Create,归 unmapped
            if (_pendingByFileKey.TryGetValue(fileKey, out var pending))
            {
                foreach (var e in pending)
                {
                    // Fix-3:Close 时 pending 字节计入当前窗口的 total 和 unmapped
                    _windowTotalBytes += e.Bytes;
                    // Fix-E:同时调用 ApplyToWindow,使这些字节进入 <unknown> 快照,
                    // 与质量计数(_unmappedBytes)口径一致。原实现只更新计数不进快照,
                    // 导致质量状态报告这些字节但应用/目标盘明细静默少算。
                    ApplyToWindow(e.Pid, "<unknown>", e.ProcessName, e.ExecutablePath,
                        e.Bytes, e.IsWrite, e.Timestamp, AttributionConfidence.Low, null);
                    _unmappedBytes += e.Bytes;
                    _windowUnmappedBytes += e.Bytes;
                }
                _unmappedEvents += pending.Count;
                pending.Clear();
                _pendingByFileKey.Remove(fileKey);
            }
        }
    }

    /// <summary>
    /// 聚合一次 FileIO Read/Write 事件。
    /// </summary>
    /// <param name="pid">进程 ID(来自事件头)。</param>
    /// <param name="processName">进程名。</param>
    /// <param name="exePath">可执行路径,可能为 null。</param>
    /// <param name="fileKey">文件流标识符(FileIOReadWrite.FileKey,与 FileIOName.FileKey 关联)。</param>
    /// <param name="fileObject">文件对象指针(FileIOReadWrite.FileObject,与 FileIOCreate.FileObject 关联)。</param>
    /// <param name="bytes">本次事件传输字节数。</param>
    /// <param name="isWrite">true=写,false=读。</param>
    /// <param name="timestamp">事件时刻。</param>
    public void OnFileIo(int pid, string processName, string? exePath, ulong fileKey, ulong fileObject, long bytes, bool isWrite, DateTime timestamp)
    {
        if (bytes <= 0) return;
        lock (_gate)
        {
            _eventsProcessed++;
            _totalBytes += bytes;
            // Fix-3:窗口字节统计(_windowTotalBytes)不再在此处全局累加。
            // pending 字节在最终归因时(回填/Close/超时)才计入对应窗口的 total 和 unmapped,
            // 确保分子(unknown)和分母(total)始终归属同一统计窗口,避免跨快照错位。
            // P1:双重查找 — 先查 FileKey,未命中再查 FileObject
            if (_fileKeyToDrive.TryGetValue(fileKey, out var mapping))
            {
                // FileKey 映射命中:直接归因
                _windowTotalBytes += bytes;
                _mappingHits++;
                mapping.LastSeen = timestamp;  // 刷新 TTL
                ApplyToWindow(pid, mapping.Drive, processName, exePath, bytes, isWrite, timestamp, AttributionConfidence.High, mapping.FilePath);
            }
            else if (fileObject != 0 && _fileObjectToDrive.TryGetValue(fileObject, out var objMapping))
            {
                // FileObject 映射命中(P1:双重查找):归因到 FileIOCreate 建立的盘符
                _windowTotalBytes += bytes;
                _mappingHits++;
                objMapping.LastSeen = timestamp;
                ApplyToWindow(pid, objMapping.Drive, processName, exePath, bytes, isWrite, timestamp, AttributionConfidence.High, objMapping.FilePath);
            }
            else
            {
                // 双重查找均未命中:S8 修复 — 进入 pending 等待 Create 回填
                if (_pendingRetentionSeconds > 0)
                {
                    // Fix-3:pending 路径暂不计入窗口 total/unmapped,等最终归因时再计入
                    AddPending(fileKey, pid, processName, exePath, bytes, isWrite, timestamp);
                }
                else
                {
                    // pending 禁用(旧行为):立即归 <unknown> Low
                    _windowTotalBytes += bytes;
                    _unmappedEvents++;
                    _unmappedBytes += bytes;
                    _windowUnmappedBytes += bytes;
                    ApplyToWindow(pid, "<unknown>", processName, exePath, bytes, isWrite, timestamp, AttributionConfidence.Low, null);
                }
            }
        }
    }

    /// <summary>
    /// 产出当前窗口的快照,并重置窗口累计(保留 FileKey→Drive 映射表)。
    /// 按 TargetDrive 分组,每组取 topN(文档:TopProcessesPerDrive 语义为"每盘 Top-N")。
    /// 同时清理超过 retentionSeconds 未更新的映射条目(防漏 Close 导致无界增长)。
    /// S8:清理超时的 pending 事件,归 <unknown> Low。
    /// </summary>
    public IReadOnlyList<ProcessDiskIoSample> Snapshot(DateTime now, int topN)
    {
        lock (_gate)
        {
            // pending TTL 清理:超时未回填的事件归 <unknown> Low
            FlushExpiredPending(now);

            // 映射 TTL 清理:移除超时未更新的映射(防漏 Close)。同时清理 FileKey 和 FileObject 映射。
            if (_retentionSeconds > 0)
            {
                var cutoff = now.AddSeconds(-_retentionSeconds);
                if (_fileKeyToDrive.Count > 0)
                {
                    var expired = _fileKeyToDrive
                        .Where(kv => kv.Value.LastSeen < cutoff)
                        .Select(kv => kv.Key)
                        .ToList();
                    foreach (var k in expired) _fileKeyToDrive.Remove(k);
                }
                if (_fileObjectToDrive.Count > 0)
                {
                    var expiredObj = _fileObjectToDrive
                        .Where(kv => kv.Value.LastSeen < cutoff)
                        .Select(kv => kv.Key)
                        .ToList();
                    foreach (var k in expiredObj) _fileObjectToDrive.Remove(k);
                }
            }

            var list = new List<ProcessDiskIoSample>(_window.Count);
            foreach (var kv in _window)
            {
                var e = kv.Value;
                if (e.ReadBytes <= 0 && e.WriteBytes <= 0) continue;

                // P1:构造 Top-N 文件列表(按读写总量降序)
                var topFiles = e.Files.Count > 0
                    ? (IReadOnlyList<FileIoStat>)e.Files
                        .Select(f => new FileIoStat(f.Key, f.Value.ReadBytes, f.Value.WriteBytes))
                        .OrderByDescending(f => f.ReadBytes + f.WriteBytes)
                        .Take(MaxTopFilesPerSample)
                        .ToList()
                    : ProcessDiskIoSample.EmptyTopFiles;

                list.Add(new ProcessDiskIoSample(
                    kv.Key.pid,
                    e.ProcessName ?? string.Empty,
                    e.ExecutablePath,
                    kv.Key.drive,
                    e.ReadBytes,
                    e.WriteBytes,
                    now,
                    e.Confidence,
                    topFiles));
            }
            // 每盘 Top-N:按 TargetDrive 分组,每组取 topN,然后合并
            // 避免热门盘(如 C:)挤掉其他盘(如 D:)的全部结果
            if (topN > 0)
            {
                list = list
                    .GroupBy(s => s.TargetDrive)
                    .SelectMany(g => g
                        .OrderByDescending(s => s.ReadBytes + s.WriteBytes)
                        .Take(topN))
                    .OrderByDescending(s => s.ReadBytes + s.WriteBytes)
                    .ToList();
            }
            else
            {
                list.Sort((a, b) => (b.ReadBytes + b.WriteBytes).CompareTo(a.ReadBytes + a.WriteBytes));
            }
            // 重置窗口累计,保留 _fileKeyToDrive(跨窗口有效)
            // P0:计算本次窗口的未识别字节占比,供归因质量状态机判定
            _lastWindowUnmappedRatio = _windowTotalBytes > 0
                ? (double)_windowUnmappedBytes / _windowTotalBytes
                : 0;
            _windowTotalBytes = 0;
            _windowUnmappedBytes = 0;
            _window.Clear();
            // 注意: _peakWindowEntries 不在 Snapshot 重置,保留历史峰值
            return list;
        }
    }

    /// <summary>当前累计处理事件数(供状态反馈)。</summary>
    public long EventsProcessed
    {
        get { lock (_gate) return _eventsProcessed; }
    }

    /// <summary>当前累计未映射事件数(归 &lt;unknown&gt; 的事件数,含 pending 超时和 Close 时未回填的)。
    /// 文档要求不可静默为零。</summary>
    public long UnmappedEvents
    {
        get { lock (_gate) return _unmappedEvents; }
    }

    /// <summary>当前累计未解析的 FileIOName 事件数(路径无法解析到盘符,如 UNC/裸文件名)。</summary>
    public long UnresolvedNames
    {
        get { lock (_gate) return _unresolvedNames; }
    }

    /// <summary>收到的 FileIOName 事件数，用于区分“名称事件未投递”与后续关联失败。
    /// 含 Name + Create + Rundown 三类(与 EtwDiskIoAttributor 三路订阅一致)。</summary>
    public long FileNameEvents
    {
        get { lock (_gate) return _fileNameEvents; }
    }

    /// <summary>收到的 FileIOFileCreate 事件数(WP-A Gate A 诊断:文件新建)。</summary>
    public long FileCreateEvents
    {
        get { lock (_gate) return _fileCreateEvents; }
    }

    /// <summary>收到的 FileIOFileRundown 事件数(WP-A Gate A 核心诊断:ETW 启动时补齐已有文件对象)。</summary>
    public long FileRundownEvents
    {
        get { lock (_gate) return _fileRundownEvents; }
    }

    /// <summary>成功解析到逻辑盘符并建立映射的 FileIOName 事件数。</summary>
    public long ResolvedNameEvents
    {
        get { lock (_gate) return _resolvedNameEvents; }
    }

    /// <summary>读写事件命中 FileKey 映射的次数(不含回填)。</summary>
    public long MappingHits
    {
        get { lock (_gate) return _mappingHits; }
    }

    /// <summary>S8 回填次数:pending 事件因 Create/Name 到达而成功归因的次数。</summary>
    public long BackfilledEvents
    {
        get { lock (_gate) return _backfilledEvents; }
    }

    /// <summary>当前 pending 缓存中的事件数(等待 Create/Name 回填)。</summary>
    public int PendingEventCount
    {
        get { lock (_gate) return _pendingByFileKey.Values.Sum(l => l.Count); }
    }

    /// <summary>累计因达到容量上限而被 LRU 驱逐的映射条目数(文档 §8.1:必须记录驱逐计数)。
    /// 驱逐会导致该 FileKey 的后续 IO 归 &lt;unknown&gt;,UI 应通过 CoverageState=Partial 反映。</summary>
    public long EvictedMappings
    {
        get { lock (_gate) return _evictedMappings; }
    }

    /// <summary>
    /// P0:累计处理的字节数(所有 OnFileIo 事件)。与 UnmappedBytes 配合计算未识别字节占比。
    /// </summary>
    public long TotalBytes
    {
        get { lock (_gate) return _totalBytes; }
    }

    /// <summary>
    /// P0:累计未归因字节数(归 unknown 或因 pending 容量溢出/Close 丢失)。
    /// 修复:AddPending 溢出和 OnFileClosed 原先只计事件数不计字节数,导致 unknown 字节系统性低估。
    /// </summary>
    public long UnmappedBytes
    {
        get { lock (_gate) return _unmappedBytes; }
    }

    /// <summary>
    /// P0:上一次 Snapshot 窗口的未识别字节占比(0~1)。
    /// 供归因质量状态机判定:&lt;1%正常 / 连续3窗&gt;1%降级 / 单窗&gt;5%告警。
    /// 窗口无 IO 时为 0(不触发告警)。
    /// </summary>
    public double LastWindowUnmappedRatio
    {
        get { lock (_gate) return _lastWindowUnmappedRatio; }
    }

    /// <summary>当前映射表条目数(诊断用,反映文件对象活跃度)。含 FileKey 和 FileObject 两个映射表。</summary>
    public int FileKeyMapSize
    {
        get { lock (_gate) return _fileKeyToDrive.Count + _fileObjectToDrive.Count; }
    }

    /// <summary>
    /// 当前 FileObject→盘符 映射表条目数(工作包 C P2-1:独立可观测性指标)。
    /// FileKeyMapSize 是合并值;此字段单独暴露 FileObject map 大小,用于诊断映射表分布。
    /// </summary>
    public int FileObjectMapSize
    {
        get { lock (_gate) return _fileObjectToDrive.Count; }
    }

    /// <summary>WP8-5: 窗口峰值条目数(单次窗口内 _window 最大 (pid,drive) 组合数,供容量规划)。</summary>
    public int PeakWindowEntries
    {
        get { lock (_gate) return _peakWindowEntries; }
    }

    /// <summary>全量重置(会话停止/重启时调用)。</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _fileKeyToDrive.Clear();
            _fileObjectToDrive.Clear();
            _pendingByFileKey.Clear();
            _window.Clear();
            _eventsProcessed = 0;
            _unmappedEvents = 0;
            _unresolvedNames = 0;
            _fileNameEvents = 0;
            _fileCreateEvents = 0;
            _fileRundownEvents = 0;
            _resolvedNameEvents = 0;
            _mappingHits = 0;
            _backfilledEvents = 0;
            _evictedMappings = 0;
            _totalBytes = 0;
            _unmappedBytes = 0;
            _windowTotalBytes = 0;
            _windowUnmappedBytes = 0;
            _lastWindowUnmappedRatio = 0;
            _peakWindowEntries = 0;
        }
    }

    // ===== 内部方法 =====

    /// <summary>将一次 IO 累加到窗口(直接命中和回填共用)。</summary>
    /// <param name="filePath">P1:本次 IO 命中的文件路径(NT 路径),来自 MappingEntry.FilePath。
    /// null 表示无路径信息(pending/unmapped 事件),不纳入文件级聚合。</param>
    private void ApplyToWindow(int pid, string drive, string? processName, string? exePath,
        long bytes, bool isWrite, DateTime timestamp, AttributionConfidence confidence, string? filePath)
    {
        var key = (pid, drive);
        if (!_window.TryGetValue(key, out var entry))
        {
            entry = new AggregatedEntry
            {
                ProcessName = processName,
                ExecutablePath = exePath,
                Confidence = confidence
            };
            _window[key] = entry;
            // WP8-5: 跟踪窗口峰值条目数
            if (_window.Count > _peakWindowEntries) _peakWindowEntries = _window.Count;
        }
        else
        {
            // 进程名/路径可能在后续样本变化(如首次仅拿到 PID),更新为最新
            if (!string.IsNullOrEmpty(processName)) entry.ProcessName = processName;
            if (exePath is not null) entry.ExecutablePath = exePath;
            // 置信度只升不降:一旦有过路径命中即标 High
            if (confidence == AttributionConfidence.High) entry.Confidence = confidence;
        }
        if (isWrite) entry.WriteBytes += bytes; else entry.ReadBytes += bytes;
        entry.LastSeen = timestamp;

        // P1:文件级聚合。有路径时累加到该文件条目,Snapshot 时取 Top-N。
        if (!string.IsNullOrEmpty(filePath))
        {
            if (!entry.Files.TryGetValue(filePath, out var fileAgg))
            {
                // 达到 Top-N 上限时丢弃最小的(避免无界增长)
                if (entry.Files.Count >= MaxTopFilesPerSample)
                {
                    // 手动查找读写量最小的文件条目(避免 MinBy 可空类型复杂性)
                    string? minPath = null;
                    long minTotal = long.MaxValue;
                    FileAgg? minAgg = null;
                    foreach (var f in entry.Files)
                    {
                        var total = f.Value.ReadBytes + f.Value.WriteBytes;
                        if (total < minTotal)
                        {
                            minTotal = total;
                            minPath = f.Key;
                            minAgg = f.Value;
                        }
                    }
                    // 新文件 IO 量大于最小条目才替换(否则不值得替换)
                    if (minAgg is not null && minTotal < bytes)
                    {
                        entry.Files.Remove(minPath!);
                        fileAgg = new FileAgg();
                        entry.Files[filePath] = fileAgg;
                    }
                }
                else
                {
                    fileAgg = new FileAgg();
                    entry.Files[filePath] = fileAgg;
                }
            }
            if (fileAgg is not null)
            {
                if (isWrite) fileAgg.WriteBytes += bytes; else fileAgg.ReadBytes += bytes;
            }
        }
    }

    /// <summary>添加 pending 事件(带容量控制)。</summary>
    private void AddPending(ulong fileKey, int pid, string? processName, string? exePath,
        long bytes, bool isWrite, DateTime timestamp)
    {
        // 总容量检查
        if (_pendingByFileKey.Count >= MaxPendingTotal && !_pendingByFileKey.ContainsKey(fileKey))
        {
            // Fix-3:溢出时立即归 unknown,分子分母计入同一窗口
            // Fix-E:同时调用 ApplyToWindow 使字节进入 <unknown> 快照,与质量计数口径一致
            _windowTotalBytes += bytes;
            ApplyToWindow(pid, "<unknown>", processName, exePath,
                bytes, isWrite, timestamp, AttributionConfidence.Low, null);
            _unmappedEvents++;
            _unmappedBytes += bytes;
            _windowUnmappedBytes += bytes;
            return;
        }

        if (!_pendingByFileKey.TryGetValue(fileKey, out var pending))
        {
            pending = new List<PendingEvent>();
            _pendingByFileKey[fileKey] = pending;
        }

        // 单 FileKey 容量检查(同一文件对象突发大量 IO)
        if (pending.Count >= MaxPendingPerFileKey)
        {
            // Fix-3:溢出时立即归 unknown,分子分母计入同一窗口
            // Fix-E:同时调用 ApplyToWindow 使字节进入 <unknown> 快照,与质量计数口径一致
            _windowTotalBytes += bytes;
            ApplyToWindow(pid, "<unknown>", processName, exePath,
                bytes, isWrite, timestamp, AttributionConfidence.Low, null);
            _unmappedEvents++;
            _unmappedBytes += bytes;
            _windowUnmappedBytes += bytes;
            return;
        }

        pending.Add(new PendingEvent
        {
            Pid = pid,
            ProcessName = processName,
            ExecutablePath = exePath,
            Bytes = bytes,
            IsWrite = isWrite,
            Timestamp = timestamp
        });
    }

    /// <summary>
    /// 批量 LRU 驱逐(修复审查报告问题8 + 第二轮验证 P2)。
    /// 策略:一次驱逐 10% 旧项(至少 1 项),减少驱逐频率。
    /// 修复(第二轮验证 P2):原实现用 OrderBy 全量排序(O(n log n) + 大量内存分配),
    /// 改为 PriorityQueue 受限候选选择(O(n log k)),k = batchSize,显著降低单次锁内停顿。
    /// </summary>
    private void EvictOldestMappingsBatch()
    {
        if (_fileKeyToDrive.Count == 0) return;
        var batchSize = Math.Max(1, _maxFileKeyMapSize / 10);
        // O(n log k) 受限候选选择:用最大堆找最旧的 batchSize 项
        // 堆按 LastSeen 排序(最大堆),堆顶是当前候选中最新的项
        // 遍历所有项,保留 LastSeen 最小的 batchSize 项
        var heap = new PriorityQueue<ulong, long>(Comparer<long>.Create((a, b) => b.CompareTo(a)));
        foreach (var kv in _fileKeyToDrive)
        {
            if (heap.Count < batchSize)
            {
                heap.Enqueue(kv.Key, kv.Value.LastSeen.Ticks);
            }
            else if (heap.TryPeek(out _, out var maxLastSeen) && kv.Value.LastSeen.Ticks < maxLastSeen)
            {
                heap.Dequeue();
                heap.Enqueue(kv.Key, kv.Value.LastSeen.Ticks);
            }
        }

        var evictedCount = heap.Count;
        while (heap.Count > 0)
        {
            _fileKeyToDrive.Remove(heap.Dequeue());
        }
        _evictedMappings += evictedCount;
    }

    /// <summary>
    /// FileObject 映射批量 LRU 驱逐(与 EvictOldestMappingsBatch 策略一致)。
    /// 修复:原实现 _fileObjectToDrive 无容量控制;批量驱逐减少锁持有时间。
    /// 修复(第二轮验证 P2):Orderby 全量排序改为 O(n log k) 受限候选选择。
    /// </summary>
    private void EvictOldestFileObjectMappingsBatch()
    {
        if (_fileObjectToDrive.Count == 0) return;
        var batchSize = Math.Max(1, _maxFileObjectMapSize / 10);
        var heap = new PriorityQueue<ulong, long>(Comparer<long>.Create((a, b) => b.CompareTo(a)));
        foreach (var kv in _fileObjectToDrive)
        {
            if (heap.Count < batchSize)
            {
                heap.Enqueue(kv.Key, kv.Value.LastSeen.Ticks);
            }
            else if (heap.TryPeek(out _, out var maxLastSeen) && kv.Value.LastSeen.Ticks < maxLastSeen)
            {
                heap.Dequeue();
                heap.Enqueue(kv.Key, kv.Value.LastSeen.Ticks);
            }
        }

        var evictedCount = heap.Count;
        while (heap.Count > 0)
        {
            _fileObjectToDrive.Remove(heap.Dequeue());
        }
        _evictedMappings += evictedCount;
    }

    /// <summary>清理超时的 pending 事件,归 <unknown> Low。</summary>
    private void FlushExpiredPending(DateTime now)
    {
        if (_pendingRetentionSeconds <= 0 || _pendingByFileKey.Count == 0) return;

        var cutoff = now.AddSeconds(-_pendingRetentionSeconds);
        // 收集所有过期 FileKey(用最早事件时间戳判断)
        var expiredKeys = _pendingByFileKey
            .Where(kv => kv.Value.Count > 0 && kv.Value[0].Timestamp < cutoff)
            .Select(kv => kv.Key)
            .ToList();

        foreach (var k in expiredKeys)
        {
            if (_pendingByFileKey.TryGetValue(k, out var pending))
            {
                // 归 <unknown> Low
                foreach (var e in pending)
                {
                    // Fix-3:超时 pending 字节计入当前窗口的 total 和 unmapped
                    _windowTotalBytes += e.Bytes;
                    ApplyToWindow(e.Pid, "<unknown>", e.ProcessName, e.ExecutablePath,
                        e.Bytes, e.IsWrite, e.Timestamp, AttributionConfidence.Low, null);
                    _unmappedEvents++;
                    _unmappedBytes += e.Bytes;
                    _windowUnmappedBytes += e.Bytes;
                }
                pending.Clear();
                _pendingByFileKey.Remove(k);
            }
        }
    }

    private sealed class MappingEntry
    {
        public string Drive = "<unknown>";
        /// <summary>P1:完整 NT 文件路径,供 OnFileIo 命中时归因到具体文件。null 表示无路径信息。</summary>
        public string? FilePath;
        public DateTime LastSeen;
    }

    private sealed class AggregatedEntry
    {
        public string? ProcessName;
        public string? ExecutablePath;
        public long ReadBytes;
        public long WriteBytes;
        public AttributionConfidence Confidence = AttributionConfidence.Low;
        public DateTime LastSeen;
        /// <summary>P1:按文件路径聚合的读写量。Snapshot 时取 Top-N 输出。上限 MaxTopFilesPerSample。</summary>
        public readonly Dictionary<string, FileAgg> Files = new();
    }

    /// <summary>P1:单文件读写累计,附属于 AggregatedEntry。</summary>
    private sealed class FileAgg
    {
        public long ReadBytes;
        public long WriteBytes;
    }

    private sealed class PendingEvent
    {
        public int Pid;
        public string? ProcessName;
        public string? ExecutablePath;
        public long Bytes;
        public bool IsWrite;
        public DateTime Timestamp;
    }
}
