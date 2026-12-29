using DiskIoStats.Localization;
using DiskIoStats.Models;
using DiskIoStats.Stats;

namespace DiskIoStats.Anomaly;

public sealed partial class AnomalyDetector
{
    private readonly Dictionary<string, RuleState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _defaultApplicationStateKeys = new(StringComparer.OrdinalIgnoreCase);
    private AnomalyRuleSettings _settings;
    private TimeSlotBaseline? _timeSlotBaseline;

    public string? CautionStatusText { get; private set; }

    public IReadOnlyDictionary<string, string> ActiveRuleHits { get; private set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>本轮采样是否达到持续偏高速度门槛（不含仅注意档）。供异常率窗口使用。</summary>
    public bool CurrentSampleHigh { get; private set; }

    /// <summary>
    /// 连续空样本轮次计数(H-06):用于区分"采集器预热返回空集"与"运行期全量磁盘消失"。
    /// 仅当连续空样本 ≥ 2 轮时才恢复磁盘类 Active 异常,避免首次预热误恢复导致状态闪烁。
    /// </summary>
    private int _emptySampleCount;

    /// <summary>
    /// 每次 Update 调用时构建的事件 ID → 事件查找字典,将 O(n) 的 FirstOrDefault 降为 O(1)。
    /// 仅在 Update 执行期间有效,Update 结束后置 null。
    /// </summary>
    private Dictionary<string, AnomalyEvent?>? _eventById;

    public AnomalyDetector(AnomalyRuleSettings settings)
    {
        _settings = settings.Clone();
    }

    public void SetTimeSlotBaseline(TimeSlotBaseline? baseline) => _timeSlotBaseline = baseline;

    public void UpdateSettings(AnomalyRuleSettings settings)
    {
        _settings = settings.Clone();
    }

    /// <summary>
    /// 更新配置并清理已删除/停用应用规则的残留状态(H-05)。
    /// 旧 _settings 中存在但新 settings 中已删除或 Enabled=false 的应用规则,
    /// 其 _states 中的 RuleState 与 ActiveEventId 不会再进入 UpdateApplicationRules 的恢复逻辑,
    /// 导致异常永久显示"持续中"。此处主动恢复对应 Active 事件并移除状态。
    /// M-15:对仍存在但参数(阈值/窗口)变化的规则,重置其 RuleState 的窗口队列与持续时长,
    /// 避免新规则在旧累计基础上继续计算导致误触发。保留 Active 事件不强制 Recover。
    /// </summary>
    /// <param name="settings">新配置。</param>
    /// <param name="events">当前事件列表(用于把 Active 事件标 Recovered)。</param>
    /// <param name="changed">接收被恢复的事件(供调用方持久化与刷新 UI)。</param>
    public void UpdateSettings(AnomalyRuleSettings settings, List<AnomalyEvent> events, List<AnomalyEvent> changed)
    {
        var now = DateTime.Now;
        var oldRules = _settings.ApplicationRules ?? new List<ApplicationAnomalyRuleSettings>();
        var newRules = settings.ApplicationRules ?? new List<ApplicationAnomalyRuleSettings>();

        // 新规则中仍启用且 ProcessName 非空的 key -> 规则映射(用于判断旧规则是否消失/停用,以及参数是否变化)
        // H-17:手动循环构建(后覆前),避免重复规范键导致 ToDictionary 抛 ArgumentException 中断保存。
        var newActiveRulesByKey = new Dictionary<string, ApplicationAnomalyRuleSettings>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in newRules)
        {
            if (rule is not null && rule.Enabled && !string.IsNullOrWhiteSpace(rule.ProcessName))
            {
                newActiveRulesByKey[GetApplicationStateKey(rule)] = rule;
            }
        }
        var newActiveKeys = newActiveRulesByKey.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var oldRule in oldRules)
        {
            if (string.IsNullOrWhiteSpace(oldRule.ProcessName))
            {
                continue;
            }
            var oldKey = GetApplicationStateKey(oldRule);
            // 旧规则在新配置中不存在或已停用 -> 恢复其 Active 事件并清理状态
            if (!newActiveKeys.Contains(oldKey))
            {
                RecoverApplicationState(oldKey, AnomalyDirection.Write, events, changed, now);
                RecoverApplicationState(oldKey, AnomalyDirection.Read, events, changed, now);
                // 移除该规则的两个方向状态(key 格式与 GetState 一致:{stateKey}|{direction}|{type})
                _states.Remove($"{oldKey}|{AnomalyDirection.Write}|{AnomalyType.ApplicationLimit}");
                _states.Remove($"{oldKey}|{AnomalyDirection.Read}|{AnomalyType.ApplicationLimit}");
            }
            else if (newActiveRulesByKey.TryGetValue(oldKey, out var newRule))
            {
                // M-15:规则仍存在但参数变化 -> 重置窗口队列/持续时长/峰值,
                // 避免降低阈值后立即误触发,或增大窗口后带入旧窗口数据。
                if (HasApplicationRuleParameterChanged(oldRule, newRule))
                {
                    ResetApplicationRuleState(oldKey, AnomalyDirection.Write);
                    ResetApplicationRuleState(oldKey, AnomalyDirection.Read);
                }
            }
        }

        _settings = settings.Clone();
    }

    /// <summary>
    /// 判断应用规则的关键参数是否变化(M-15):阈值、窗口、方向限制等。
    /// 参数变化时需要重置 RuleState,避免旧累计影响新规则的判定。
    /// </summary>
    private static bool HasApplicationRuleParameterChanged(
        ApplicationAnomalyRuleSettings oldRule, ApplicationAnomalyRuleSettings newRule)
    {
        return oldRule.WriteBytesPerSecLimit != newRule.WriteBytesPerSecLimit
            || oldRule.ReadBytesPerSecLimit != newRule.ReadBytesPerSecLimit
            || oldRule.SustainedMinutes != newRule.SustainedMinutes
            || oldRule.LastHourWriteBytesLimit != newRule.LastHourWriteBytesLimit
            || oldRule.LastHourReadBytesLimit != newRule.LastHourReadBytesLimit;
    }

    /// <summary>重置应用规则指定方向的 RuleState(M-15),保留 ActiveEventId。</summary>
    private void ResetApplicationRuleState(string stateKey, AnomalyDirection direction)
    {
        var key = $"{stateKey}|{direction}|{AnomalyType.ApplicationLimit}";
        if (_states.TryGetValue(key, out var state))
        {
            state.Reset();
        }
    }

    /// <summary>
    /// 暂停恢复后重置所有规则状态:清空 LastTimestamp、_aboveThresholdSince、WindowBytes 等,
    /// 使下一样本的 Δt 仅覆盖恢复后区间,不计入暂停时长,避免误触发 Burst/SustainedHigh/LowSustained。
    /// 与 StatsAggregator.OnResume() 配合使用。
    /// </summary>
    public void OnResume()
    {
        foreach (var state in _states.Values)
        {
            state.Reset();
        }
    }

    /// <summary>
    /// 清理指定事件对应 RuleState 的 ActiveEventId(M-01)。
    /// Snooze/Trust 等操作把事件标为 Ignored/Trusted 后,若不清 ActiveEventId,
    /// 检测器通过不限状态的 FindEvent 找到旧事件,认为"已有事件在追踪"而不再新建,
    /// 导致"暂停 1 小时"退化为"忽略到异常完全结束"。
    /// 磁盘类事件按 diskId|direction|type 清理;应用类按 APP|/DEFAULTAPP| 前缀的
    /// 路径/名称候选键清理,且仅清理事件所属方向(M-1,避免孤儿化另一方向的活跃事件)。
    /// </summary>
    public void ClearActiveEventId(AnomalyEvent ev)
    {
        if (ev.Type == AnomalyType.ApplicationLimit)
        {
            // 应用类状态键有四种可能(事件对象上无字段区分来源规则,按路径/名称候选键逐一清理):
            // - 自定义规则:APP|{rule.ExecutablePath} 或 APP|{rule.ProcessName}(规则未填路径时按名称)
            // - 默认规则:DEFAULTAPP|{suspect.ExecutablePath} 或 DEFAULTAPP|{suspect.ProcessName}
            // M-1:只清理事件自身方向的状态键,避免单方向 Snooze/Trust 把另一方向的活跃事件
            // 变成无人引用的孤儿事件(误停止对另一方向的追踪)。
            var suspect = ev.SuspectedProcesses.FirstOrDefault();
            if (suspect is null) return;
            var candidates = new List<string>(2);
            var executablePath = suspect.ExecutablePath?.Trim();
            if (!string.IsNullOrWhiteSpace(executablePath)) candidates.Add(executablePath);
            var processName = suspect.ProcessName?.Trim();
            if (!string.IsNullOrWhiteSpace(processName)) candidates.Add(processName);
            foreach (var value in candidates)
            {
                foreach (var prefix in new[] { "APP", "DEFAULTAPP" })
                {
                    ClearStateActiveEventId($"{prefix}|{value}|{ev.Direction}|{AnomalyType.ApplicationLimit}");
                }
            }
        }
        else
        {
            // 磁盘类:key 为 {diskId}|{direction}|{type}
            ClearStateActiveEventId($"{ev.DiskId}|{ev.Direction}|{ev.Type}");
        }
    }

    private void ClearStateActiveEventId(string stateKey)
    {
        if (_states.TryGetValue(stateKey, out var state))
        {
            state.ActiveEventId = null;
        }
    }

    /// <summary>
    /// Runs a detection cycle over the provided disk samples. The caller is responsible for
    /// cleaning expired suppression rules from <paramref name="suppressions"/> before calling;
    /// a stale-entry guard is present in <see cref="IsSuppressed"/> for defense-in-depth.
    /// </summary>
    public IReadOnlyList<AnomalyEvent> Update(
        IReadOnlyList<DiskSample> samples,
        IReadOnlyList<AnomalySuspect> suspects,
        List<AnomalyEvent> events,
        List<SuppressionRule> suppressions,
        int fallbackSampleIntervalSeconds,
        IReadOnlyDictionary<string, IReadOnlyList<AnomalySuspect>>? suspectsByDrive = null)
    {
        if (!_settings.Enabled)
        {
            return Array.Empty<AnomalyEvent>();
        }

        var changed = new List<AnomalyEvent>();
        var now = samples.Count > 0 ? samples.Max(s => s.Timestamp) : DateTime.Now;
        // P1-4:Caller is responsible for cleaning expired rules from suppressions before calling Update.
        // Defensive IsExpired checks in IsSuppressed guard against stale entries.

        // 构建事件 ID -> 事件的查找字典,将 O(n) 的 FirstOrDefault 降为 O(1)。
        // 异常事件列表可能积累数百条,每次采样周期的多次查找会线性叠加。
        _eventById = new Dictionary<string, AnomalyEvent?>(events.Count, StringComparer.Ordinal);
        foreach (var ev in events)
        {
            _eventById[ev.Id] = ev;
        }

        foreach (var sample in samples)
        {
            var diskRule = FindDiskRule(sample.DiskId);
            // 按磁盘过滤 suspects(ETW 单盘归因模式):优先用该盘上的进程 IO 构建专属 suspects,
            // 使异常事件的 SuspectedProcesses 反映真正在该盘读写的进程,而非进程总速度(跨盘)。
            // suspectsByDrive 为 null(非高级模式)或该盘无归因数据时,fallback 到全局 suspects。
            var diskSuspects = suspectsByDrive is not null && suspectsByDrive.TryGetValue(sample.DiskId, out var ds)
                ? ds
                : suspects;
            UpdateDirection(sample, AnomalyDirection.Write, sample.WriteBytesPerSec, diskRule, diskSuspects, events, suppressions, fallbackSampleIntervalSeconds, changed);
            UpdateDirection(sample, AnomalyDirection.Read, sample.ReadBytesPerSec, diskRule, diskSuspects, events, suppressions, fallbackSampleIntervalSeconds, changed);
        }

        UpdateApplicationRules(suspects, events, suppressions, fallbackSampleIntervalSeconds, changed, now);

        // 清理不再活跃的磁盘状态:磁盘移除后,其 diskId|direction|type 的 RuleState 残留无意义。
        // 仅保留本轮 samples 中出现的 diskId 对应的 key;跳过应用规则状态(以 APP| 或 DEFAULTAPP| 开头)。
        // 磁盘移除后不再有样本,UpdateRule 的恢复分支永不被触发,因此此处需主动恢复仍 Active 的事件,
        // 避免孤儿事件永久停留在"当前异常"页签(M1 修复)。
        // H-06:即使本轮样本为空也要恢复(采集器全量失效/Dispose 后不应让异常永久 Active);
        //      用连续空样本计数区分预热(首轮空集不恢复)与运行期全量消失(连续 ≥2 轮才恢复)。
        if (samples.Count > 0)
        {
            _emptySampleCount = 0;
        }
        else
        {
            _emptySampleCount++;
        }

        if (_states.Count > 0 && (samples.Count > 0 || _emptySampleCount >= 2))
        {
            var activeDiskIds = samples.Count > 0
                ? samples.Select(s => s.DiskId).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var staleKeys = _states.Keys
                .Where(k => !k.StartsWith("APP|", StringComparison.OrdinalIgnoreCase)
                            && !k.StartsWith("DEFAULTAPP|", StringComparison.OrdinalIgnoreCase)
                            && !activeDiskIds.Contains(k.Split('|')[0]))
                .ToList();
            foreach (var key in staleKeys)
            {
                if (_states.TryGetValue(key, out var state) && state.ActiveEventId is not null)
                {
                    var activeEvent = FindActiveEvent(events, state.ActiveEventId);
                    if (activeEvent is not null)
                    {
                        activeEvent.Status = AnomalyStatus.Recovered;
                        activeEvent.EndedAt = now;
                        changed.Add(activeEvent);
                    }
                    state.ActiveEventId = null;
                }
                _states.Remove(key);
            }
        }

        _eventById = null;
        RefreshActiveHits(events);
        RefreshCaution(samples);
        RefreshCurrentSampleHigh(samples);
        return changed;
    }

    /// <summary>
    /// 按 ID 查找活跃事件。优先使用 _eventById 字典(O(1)),回退到线性扫描(O(n))。
    /// 仅返回 Status == Active 的事件。
    /// </summary>
    private AnomalyEvent? FindActiveEvent(List<AnomalyEvent> events, string? eventId)
    {
        if (eventId is null) return null;
        if (_eventById is not null && _eventById.TryGetValue(eventId, out var ev) && ev is not null)
        {
            return ev.Status == AnomalyStatus.Active ? ev : null;
        }
        return events.FirstOrDefault(e => e.Id == eventId && e.Status == AnomalyStatus.Active);
    }

    /// <summary>
    /// 按 ID 查找事件(不限状态)。优先使用 _eventById 字典(O(1)),回退到线性扫描(O(n))。
    /// </summary>
    private AnomalyEvent? FindEvent(List<AnomalyEvent> events, string? eventId)
    {
        if (eventId is null) return null;
        if (_eventById is not null && _eventById.TryGetValue(eventId, out var ev))
        {
            return ev;
        }
        return events.FirstOrDefault(e => e.Id == eventId);
    }

    private void UpdateDirection(
        DiskSample sample,
        AnomalyDirection direction,
        long bytesPerSec,
        DiskAnomalyRuleSettings? diskRule,
        IReadOnlyList<AnomalySuspect> suspects,
        List<AnomalyEvent> events,
        IReadOnlyList<SuppressionRule> suppressions,
        int fallbackSampleIntervalSeconds,
        List<AnomalyEvent> changed)
    {
        var deltaSeconds = GetDeltaSeconds(sample, direction, fallbackSampleIntervalSeconds);
        // 采集器已差分出区间精确字节时直接采用:rate × Δt 会把两个采样间隙内的突发摊平,
        // 实测 211 MB 亚秒级写入在 NextValue() 口径下读作 0 字节,会漏报 Burst。
        var exactBytes = direction == AnomalyDirection.Write ? sample.IntervalWriteBytes : sample.IntervalReadBytes;
        var bytes = exactBytes ?? ToBytes(bytesPerSec, deltaSeconds);

        // 按异常方向排序 suspects:写入异常按 WriteBytesPerSec 排序,读取异常按 ReadBytesPerSec 排序。
        // 之前 suspects 按总速度(Read+Write)排序,导致写入异常中可能列出读速高但写速低的应用。
        var directionSuspects = direction == AnomalyDirection.Write
            ? suspects.OrderByDescending(s => s.WriteBytesPerSec).Take(5).ToList()
            : suspects.OrderByDescending(s => s.ReadBytesPerSec).Take(5).ToList();

        UpdateRule(
            sample,
            direction,
            bytesPerSec,
            bytes,
            AnomalyType.Burst,
            TimeSpan.FromMinutes(Math.Max(1, _settings.BurstWindowMinutes)),
            direction == AnomalyDirection.Write ? _settings.BurstWriteBytes : _settings.BurstReadBytes,
            minimumBytes: 0,
            speedThreshold: 0,
            directionSuspects,
            events,
            suppressions,
            changed);

        UpdateRule(
            sample,
            direction,
            bytesPerSec,
            bytes,
            AnomalyType.SustainedHigh,
            TimeSpan.FromMinutes(Math.Max(1, GetSustainedHighMinutes(diskRule))),
            totalBytesThreshold: 0,
            minimumBytes: 0,
            speedThreshold: GetSustainedHighThreshold(direction, diskRule, sample.DiskId, sample.Timestamp),
            directionSuspects,
            events,
            suppressions,
            changed);

        UpdateRule(
            sample,
            direction,
            bytesPerSec,
            bytes,
            AnomalyType.LowSustained,
            TimeSpan.FromMinutes(Math.Max(1, _settings.LowSustainedMinutes)),
            totalBytesThreshold: 0,
            minimumBytes: direction == AnomalyDirection.Write
                ? _settings.LowSustainedWriteMinimumBytes
                : _settings.LowSustainedReadMinimumBytes,
            speedThreshold: direction == AnomalyDirection.Write
                ? _settings.LowSustainedWriteBytesPerSec
                : _settings.LowSustainedReadBytesPerSec,
            directionSuspects,
            events,
            suppressions,
            changed);
    }


    private void UpdateRule(
        DiskSample sample,
        AnomalyDirection direction,
        long bytesPerSec,
        long bytes,
        AnomalyType type,
        TimeSpan window,
        long totalBytesThreshold,
        long minimumBytes,
        long speedThreshold,
        IReadOnlyList<AnomalySuspect> suspects,
        List<AnomalyEvent> events,
        IReadOnlyList<SuppressionRule> suppressions,
        List<AnomalyEvent> changed)
    {
        var state = GetState(sample.DiskId, direction, type);
        // Burst 快速恢复:计算恢复速度阈值 = 触发阈值按窗口时长均摊的 50%。
        // 连续 3 个采样周期低于此值即恢复,无需等窗口数据全部滑出。
        var recoverySpeedThreshold = type == AnomalyType.Burst && totalBytesThreshold > 0
            ? (long)(totalBytesThreshold / window.TotalSeconds * 0.5)
            : 0;
        state.Add(sample.Timestamp, bytesPerSec, bytes, window, speedThreshold, recoverySpeedThreshold);

        var isTriggered = type switch
        {
            AnomalyType.Burst => state.WindowBytes >= totalBytesThreshold,
            AnomalyType.SustainedHigh => state.AboveThresholdDuration >= window,
            AnomalyType.LowSustained => state.AboveThresholdDuration >= window && state.AboveThresholdBytes >= minimumBytes,
            _ => false
        };

        // Burst 特殊恢复:窗口中旧数据可能使 isTriggered 持续 true,但当前 IO 已恢复正常。
        // 若当前速度按窗口时长推算的总量不足阈值的 10%,认为异常已结束,立即恢复。
        // 避免用户看到"IO 已正常但异常仍持续"的困惑(B1 修复)。
        if (type == AnomalyType.Burst && isTriggered && state.ActiveEventId is not null
            && totalBytesThreshold > 0
            && bytesPerSec * window.TotalSeconds < totalBytesThreshold * 0.1)
        {
            isTriggered = false;
        }

        // Burst 连续低速快速恢复:连续 3 个采样周期速度低于恢复阈值(触发均摊的 50%),
        // 即使 WindowBytes 仍超阈值也立即恢复。最坏情况延迟 3 个采样周期(约 15 秒),
        // 而非等满整个窗口(默认 60 秒)。
        if (type == AnomalyType.Burst && isTriggered && state.ActiveEventId is not null
            && state.BelowThresholdConsecutiveCount >= 3)
        {
            isTriggered = false;
        }

        if (isTriggered)
        {
            var trackedEvent = state.ActiveEventId is null
                ? null
                : FindEvent(events, state.ActiveEventId);

            if (trackedEvent is null)
            {
                if (IsSuppressed(sample.DiskId, type, direction, suspects, suppressions, sample.Timestamp))
                {
                    return;
                }

                trackedEvent = CreateEvent(sample, direction, type, state, suspects);
                events.Insert(0, trackedEvent);
                _eventById?.Add(trackedEvent.Id, trackedEvent);
                state.ActiveEventId = trackedEvent.Id;
                changed.Add(trackedEvent);
                return;
            }

            // 同时累加读和写两个方向的字节,避免写异常时读取量永远为 0(B4 修复)。
            // bytes 是当前方向的增量,另一方向从 sample 计算。
            // 优先使用样本的区间精确字节(与 UpdateDirection 同源口径),仅在缺失时
            // 才按当前方向反推的 Δt 估算;主方向速度降为 0 时 Δt 会退化为 0,不能用它估另一方向。
            var otherDirection = direction == AnomalyDirection.Write ? AnomalyDirection.Read : AnomalyDirection.Write;
            var otherBytesPerSec = direction == AnomalyDirection.Write ? sample.ReadBytesPerSec : sample.WriteBytesPerSec;
            var deltaSeconds = bytesPerSec > 0 ? bytes / (double)bytesPerSec : 0;
            var exactOtherBytes = direction == AnomalyDirection.Write
                ? sample.IntervalReadBytes
                : sample.IntervalWriteBytes;
            var otherBytes = exactOtherBytes ?? ToBytes(otherBytesPerSec, deltaSeconds);
            ApplyEventTotals(trackedEvent, direction, bytes, otherDirection, otherBytes, bytesPerSec, suspects);
            if (trackedEvent.Status == AnomalyStatus.Active)
            {
                changed.Add(trackedEvent);
            }
            return;
        }

        if (state.ActiveEventId is not null)
        {
            var activeEvent = FindActiveEvent(events, state.ActiveEventId);
            if (activeEvent is not null)
            {
                activeEvent.Status = AnomalyStatus.Recovered;
                activeEvent.EndedAt = sample.Timestamp;
                changed.Add(activeEvent);
            }
            state.ActiveEventId = null;
            // 修复重复报告:同步重置窗口状态。Burst 滑动窗口(默认 10 分钟)中的残留数据
            // 会在下一个 tick 使 WindowBytes 仍超阈值 -> isTriggered=true -> 因 ActiveEventId
            // 已清空走新建事件,形成"恢复->新建"循环。Reset() 清空 Window/WindowBytes/
            // BelowThresholdConsecutiveCount 等,使下一样本如同首次采样,彻底消除循环。
            // 对 SustainedHigh/LowSustained 无副作用(其判定基于 AboveThresholdDuration,
            // 在 state.Add 中速度低于阈值时已重置)。
            state.Reset();
        }
    }

    private static AnomalyEvent CreateEvent(
        DiskSample sample,
        AnomalyDirection direction,
        AnomalyType type,
        RuleState state,
        IReadOnlyList<AnomalySuspect> suspects)
    {
        // StartedAt 用当前触发时刻(当前样本时间),而非滑动窗口首样本时间。
        // 窗口首样本可能比触发时刻早数分钟(Burst 窗口),导致持续时间虚高。
        var ev = new AnomalyEvent
        {
            DiskId = sample.DiskId,
            Direction = direction,
            Type = type,
            Severity = direction == AnomalyDirection.Write ? AnomalySeverity.Warning : AnomalySeverity.Info,
            StartedAt = sample.Timestamp,
            PeakBytesPerSec = state.PeakBytesPerSec,
            RuleSummary = BuildRuleSummary(type, direction),
            SuspectedProcesses = suspects.Take(5).ToList()
        };
        ev.TotalReadBytes = direction == AnomalyDirection.Read ? state.WindowBytes : 0;
        ev.TotalWriteBytes = direction == AnomalyDirection.Write ? state.WindowBytes : 0;
        return ev;
    }

    private static AnomalyEvent CreateApplicationEvent(
        string ruleSummary,
        AnomalySuspect suspect,
        AnomalyDirection direction,
        RuleState state,
        long lastHourBytes,
        DateTime now)
    {
        // StartedAt 用当前触发时刻,而非滑动窗口首样本时间(同 CreateEvent 修复)。
        var ev = new AnomalyEvent
        {
            DiskId = AnomalyConstants.ApplicationDiskId,
            Direction = direction,
            Type = AnomalyType.ApplicationLimit,
            Severity = direction == AnomalyDirection.Write ? AnomalySeverity.Warning : AnomalySeverity.Info,
            StartedAt = now,
            PeakBytesPerSec = state.PeakBytesPerSec,
            RuleSummary = ruleSummary,
            SuspectedProcesses = new List<AnomalySuspect> { suspect }
        };
        ev.TotalReadBytes = direction == AnomalyDirection.Read ? lastHourBytes : 0;
        ev.TotalWriteBytes = direction == AnomalyDirection.Write ? lastHourBytes : 0;
        return ev;
    }

    private static void ApplyEventTotals(
        AnomalyEvent ev,
        AnomalyDirection direction,
        long bytes,
        AnomalyDirection otherDirection,
        long otherBytes,
        long bytesPerSec,
        IReadOnlyList<AnomalySuspect> suspects)
    {
        // 累加当前方向字节
        if (direction == AnomalyDirection.Read)
        {
            ev.TotalReadBytes += bytes;
        }
        else
        {
            ev.TotalWriteBytes += bytes;
        }

        // 同时累加另一方向字节,使异常事件的读写量都可见(B4 修复)
        if (otherDirection == AnomalyDirection.Read)
        {
            ev.TotalReadBytes += otherBytes;
        }
        else
        {
            ev.TotalWriteBytes += otherBytes;
        }

        ev.PeakBytesPerSec = Math.Max(ev.PeakBytesPerSec, bytesPerSec);
        ev.SuspectedProcesses = suspects.Take(5).ToList();
    }

    private static bool IsSuppressed(
        string diskId,
        AnomalyType type,
        AnomalyDirection direction,
        IReadOnlyList<AnomalySuspect> suspects,
        IReadOnlyList<SuppressionRule> suppressions,
        DateTime now)
    {
        // Caller is responsible for cleaning expired rules from the list before passing it.
        // F-21:补上与 Update() 注释承诺一致的过期防御检查(defense-in-depth):
        // 调用方清理与本检查之间存在时间窗,过期规则残留时不得继续抑制新事件。
        foreach (var rule in suppressions)
        {
            if (rule.IsExpired(now))
            {
                continue;
            }
            if (rule.Type is not null && rule.Type != type)
            {
                continue;
            }
            if (rule.Direction is not null && rule.Direction != direction)
            {
                continue;
            }

            if (rule.TargetType == "Disk" && string.Equals(rule.TargetValue, diskId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (rule.TargetType == "Application")
            {
                // F-08:磁盘类事件的 suspects 是全局 Top 嫌疑列表(最多 5 个),被信任应用
                // 出现在列表任意位置都会整条抑制磁盘事件,导致其他应用引发的异常被误吞。
                // 磁盘类事件仅按首要嫌疑匹配;应用类事件的 suspects 本就只含该应用,不受影响。
                var candidates = type == AnomalyType.ApplicationLimit
                    ? suspects
                    : (IReadOnlyList<AnomalySuspect>)suspects.Take(1).ToList();
                if (candidates.Any(s =>
                        string.Equals(s.ExecutablePath, rule.TargetValue, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(s.ProcessName, rule.TargetValue, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private RuleState GetState(string diskId, AnomalyDirection direction, AnomalyType type)
    {
        var key = $"{diskId}|{direction}|{type}";
        if (!_states.TryGetValue(key, out var state))
        {
            state = new RuleState();
            _states[key] = state;
        }

        return state;
    }

    private DiskAnomalyRuleSettings? FindDiskRule(string diskId)
    {
        return (_settings.DiskRules ?? new List<DiskAnomalyRuleSettings>())
            .FirstOrDefault(rule => rule.Enabled
                && string.Equals(rule.DiskId, diskId, StringComparison.OrdinalIgnoreCase));
    }

    private long GetSustainedHighThreshold(AnomalyDirection direction, DiskAnomalyRuleSettings? diskRule, string diskId, DateTime at)
    {
        long fixedThreshold;
        if (diskRule is not null)
        {
            fixedThreshold = direction == AnomalyDirection.Write
                ? diskRule.SustainedHighWriteBytesPerSec
                : diskRule.SustainedHighReadBytesPerSec;
        }
        else
        {
            fixedThreshold = direction == AnomalyDirection.Write
                ? _settings.SustainedHighWriteBytesPerSec
                : _settings.SustainedHighReadBytesPerSec;
        }

        if (!_settings.TimeSlotBaselineEnabled || _timeSlotBaseline is null)
        {
            return fixedThreshold;
        }

        return _timeSlotBaseline.ResolveSustainedHighThreshold(fixedThreshold, diskId, direction, at);
    }

    private void RefreshActiveHits(List<AnomalyEvent> events)
    {
        var hits = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ev in events)
        {
            if (ev.Status is AnomalyStatus.Trusted or AnomalyStatus.Ignored)
            {
                continue;
            }

            if (ev.Status != AnomalyStatus.Active)
            {
                continue;
            }

            foreach (var suspect in ev.SuspectedProcesses ?? new List<AnomalySuspect>())
            {
                if (string.IsNullOrWhiteSpace(suspect.ProcessName))
                {
                    continue;
                }

                hits.TryAdd(suspect.ProcessName, ev.RuleSummary);
            }
        }

        ActiveRuleHits = hits;
    }

    private void RefreshCaution(IReadOnlyList<DiskSample> samples)
    {
        CautionStatusText = null;
        if (!_settings.CautionThresholdEnabled || samples.Count == 0)
        {
            return;
        }

        foreach (var sample in samples)
        {
            var writeFloor = GetSustainedHighThreshold(AnomalyDirection.Write, FindDiskRule(sample.DiskId), sample.DiskId, sample.Timestamp) / 2;
            var readFloor = GetSustainedHighThreshold(AnomalyDirection.Read, FindDiskRule(sample.DiskId), sample.DiskId, sample.Timestamp) / 2;
            if (writeFloor > 0 && sample.WriteBytesPerSec >= writeFloor && sample.WriteBytesPerSec < writeFloor * 2)
            {
                CautionStatusText = L.Format("Anomaly.Caution.Write", sample.DiskId);
                return;
            }

            if (readFloor > 0 && sample.ReadBytesPerSec >= readFloor && sample.ReadBytesPerSec < readFloor * 2)
            {
                CautionStatusText = L.Format("Anomaly.Caution.Read", sample.DiskId);
                return;
            }
        }
    }

    private void RefreshCurrentSampleHigh(IReadOnlyList<DiskSample> samples)
    {
        CurrentSampleHigh = false;
        foreach (var sample in samples)
        {
            var writeLimit = GetSustainedHighThreshold(AnomalyDirection.Write, FindDiskRule(sample.DiskId), sample.DiskId, sample.Timestamp);
            var readLimit = GetSustainedHighThreshold(AnomalyDirection.Read, FindDiskRule(sample.DiskId), sample.DiskId, sample.Timestamp);
            if ((writeLimit > 0 && sample.WriteBytesPerSec >= writeLimit)
                || (readLimit > 0 && sample.ReadBytesPerSec >= readLimit))
            {
                CurrentSampleHigh = true;
                return;
            }
        }
    }

    private int GetSustainedHighMinutes(DiskAnomalyRuleSettings? diskRule)
    {
        return diskRule?.SustainedHighMinutes ?? _settings.SustainedHighMinutes;
    }

    private static bool MatchesApplicationRule(AnomalySuspect suspect, ApplicationAnomalyRuleSettings rule)
    {
        // H-04:规则含 ExecutablePath 时仅允许路径匹配,路径不等直接返回 false,
        // 避免路径限定失效导致误匹配其他目录下的同名进程。
        // R-M6:规则与嫌疑进程两侧统一 Trim 后比较,与状态键规范化口径一致。
        var rulePath = rule.ExecutablePath?.Trim();
        if (!string.IsNullOrWhiteSpace(rulePath))
        {
            return string.Equals(suspect.ExecutablePath?.Trim(), rulePath, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(suspect.ProcessName?.Trim(), rule.ProcessName?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasApplicationRule(
        AnomalySuspect suspect,
        IReadOnlyList<ApplicationAnomalyRuleSettings> applicationRules)
    {
        return applicationRules.Any(rule => !string.IsNullOrWhiteSpace(rule.ProcessName)
            && MatchesApplicationRule(suspect, rule));
    }

    internal static string GetApplicationStateKey(ApplicationAnomalyRuleSettings rule)
    {
        var value = string.IsNullOrWhiteSpace(rule.ExecutablePath) ? rule.ProcessName : rule.ExecutablePath;
        return $"APP|{value?.Trim() ?? string.Empty}";
    }

    private static string GetDefaultApplicationStateKey(AnomalySuspect suspect)
    {
        var value = string.IsNullOrWhiteSpace(suspect.ExecutablePath) ? suspect.ProcessName : suspect.ExecutablePath;
        return $"DEFAULTAPP|{value?.Trim() ?? string.Empty}";
    }

    private double GetDeltaSeconds(DiskSample sample, AnomalyDirection direction, int fallbackSampleIntervalSeconds)
    {
        var state = GetState(sample.DiskId, direction, AnomalyType.Burst);
        if (state.LastTimestamp is null)
        {
            state.LastTimestamp = sample.Timestamp;
            return Math.Max(1, fallbackSampleIntervalSeconds);
        }

        var seconds = (sample.Timestamp - state.LastTimestamp.Value).TotalSeconds;
        state.LastTimestamp = sample.Timestamp;
        if (seconds <= 0)
        {
            return Math.Max(1, fallbackSampleIntervalSeconds);
        }
        // M-09:系统睡眠/长时间挂起后 Δt 可能达数小时,直接乘入速率会误触发 Burst/持续写入;
        //      限制上限为 max(10×采样周期, 60秒),超限回落到采样周期。
        // BUG7 修复:回落值用 Math.Max(1,...) 保护,避免 fallbackSampleIntervalSeconds 为 0/负时返回非法 delta。
        var maxDelta = Math.Max(fallbackSampleIntervalSeconds * 10.0, 60.0);
        return seconds > maxDelta ? Math.Max(1, fallbackSampleIntervalSeconds) : seconds;
    }

    private static long ToBytes(long bytesPerSec, double deltaSeconds)
    {
        var value = bytesPerSec * deltaSeconds;
        return value >= long.MaxValue ? long.MaxValue : (long)Math.Round(value);
    }

    private static string BuildRuleSummary(AnomalyType type, AnomalyDirection direction)
    {
        var directionText = direction == AnomalyDirection.Write
            ? L.Get("Anomaly.Summary.Direction.Write")
            : L.Get("Anomaly.Summary.Direction.Read");
        return type switch
        {
            AnomalyType.Burst => L.Format("Anomaly.Summary.Burst", directionText),
            AnomalyType.SustainedHigh => L.Format("Anomaly.Summary.SustainedHigh", directionText),
            AnomalyType.LowSustained => L.Format("Anomaly.Summary.LowSustained", directionText),
            AnomalyType.ApplicationLimit => L.Format("Anomaly.Summary.ApplicationLimit", directionText),
            AnomalyType.SlowIo => L.Get("Anomaly.Summary.SlowIo"),
            _ => direction == AnomalyDirection.Write ? L.Get("Common.Write") : L.Get("Common.Read")
        };
    }

    private static string BuildApplicationRuleSummary(ApplicationAnomalyRuleSettings rule, AnomalyDirection direction)
    {
        var directionText = direction == AnomalyDirection.Write
            ? L.Get("Anomaly.Summary.Direction.Write")
            : L.Get("Anomaly.Summary.Direction.Read");
        return L.Format("Anomaly.Summary.ApplicationRule", rule.ProcessName, directionText);
    }

    private sealed class RuleState
    {
        public Queue<StateSample> Window { get; } = new();

        public DateTime? LastTimestamp { get; set; }

        public long WindowBytes { get; private set; }

        public long AboveThresholdBytes { get; private set; }

        public TimeSpan AboveThresholdDuration { get; private set; }

        /// <summary>
        /// 当前连续超阈值段的起始时刻。低于阈值时清空,
        /// 确保 AboveThresholdDuration 仅反映连续超阈值时长而非整个窗口跨度。
        /// </summary>
        private DateTime? _aboveThresholdSince;

        public long PeakBytesPerSec { get; private set; }

        public string? ActiveEventId { get; set; }

        /// <summary>
        /// 连续低速采样周期计数(Burst 快速恢复):当速度低于恢复阈值时递增,
        /// 高于时重置。达到阈值后即使 WindowBytes 仍超触发阈值也立即恢复,
        /// 避免用户看到"IO 已正常但异常仍持续"的困惑。
        /// </summary>
        public int BelowThresholdConsecutiveCount { get; private set; }

        public void Add(DateTime timestamp, long bytesPerSec, long bytes, TimeSpan window, long speedThreshold, long recoverySpeedThreshold = 0, TimeSpan? maxSampleGap = null)
        {
            // H-18:样本间隔异常(系统睡眠/长时间挂起/进程间歇重启未走 OnResume)或系统时钟回拨时
            // 先清空连续计时、滑窗与峰值,防止跨间隙的 _aboveThresholdSince 虚涨、负 AboveThresholdDuration
            // 或旧尖峰/旧样本污染,导致首帧误报。
            if (LastTimestamp is { } last
                && (timestamp < last || (maxSampleGap is { } gap && timestamp - last > gap)))
            {
                Window.Clear();
                WindowBytes = 0;
                _aboveThresholdSince = null;
                AboveThresholdBytes = 0;
                AboveThresholdDuration = TimeSpan.Zero;
                PeakBytesPerSec = 0;
                BelowThresholdConsecutiveCount = 0;
            }
            LastTimestamp = timestamp;

            Window.Enqueue(new StateSample(timestamp, bytes, bytesPerSec));
            WindowBytes += bytes;
            PeakBytesPerSec = Math.Max(PeakBytesPerSec, bytesPerSec);

            var cutoff = timestamp - window;
            while (Window.Count > 0 && Window.Peek().Timestamp < cutoff)
            {
                var old = Window.Dequeue();
                WindowBytes -= old.Bytes;
            }

            if (speedThreshold > 0 && bytesPerSec >= speedThreshold)
            {
                // 进入连续超阈值段:记录起始时刻(仅首次)
                _aboveThresholdSince ??= timestamp;
                AboveThresholdBytes += bytes;
                AboveThresholdDuration = timestamp - _aboveThresholdSince.Value;
            }
            else if (speedThreshold > 0)
            {
                // 低于阈值:中断连续段,清空累计
                _aboveThresholdSince = null;
                AboveThresholdBytes = 0;
                AboveThresholdDuration = TimeSpan.Zero;
                // H-18:无活跃事件时重置峰值,避免数小时前的瞬时尖峰永久污染后续事件峰值。
                if (ActiveEventId is null)
                {
                    PeakBytesPerSec = bytesPerSec;
                }
            }

            // Burst 快速恢复:连续低速计数
            if (recoverySpeedThreshold > 0 && bytesPerSec < recoverySpeedThreshold)
            {
                BelowThresholdConsecutiveCount++;
            }
            else
            {
                BelowThresholdConsecutiveCount = 0;
            }
        }

        /// <summary>
        /// 暂停恢复后重置全部运行时状态,使下一样本如同首次采样:
        /// 清空窗口队列、上次采样时间、连续超阈值计时、峰值速度。
        /// ActiveEventId 保留(由 Update 的磁盘移除恢复逻辑负责清理)。
        /// </summary>
        public void Reset()
        {
            Window.Clear();
            WindowBytes = 0;
            AboveThresholdBytes = 0;
            AboveThresholdDuration = TimeSpan.Zero;
            _aboveThresholdSince = null;
            LastTimestamp = null;
            PeakBytesPerSec = 0;
            BelowThresholdConsecutiveCount = 0;
        }
    }

    private readonly record struct StateSample(DateTime Timestamp, long Bytes, long BytesPerSec);
}
