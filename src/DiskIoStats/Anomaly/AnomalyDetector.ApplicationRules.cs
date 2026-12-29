using DiskIoStats.Localization;
using DiskIoStats.Models;

namespace DiskIoStats.Anomaly;

public sealed partial class AnomalyDetector
{
    private void UpdateApplicationRules(
        IReadOnlyList<AnomalySuspect> suspects,
        List<AnomalyEvent> events,
        IReadOnlyList<SuppressionRule> suppressions,
        int fallbackSampleIntervalSeconds,
        List<AnomalyEvent> changed,
        DateTime now)
    {
        var applicationRules = _settings.ApplicationRules ?? new List<ApplicationAnomalyRuleSettings>();
        foreach (var rule in applicationRules.Where(rule => rule.Enabled && !string.IsNullOrWhiteSpace(rule.ProcessName)))
        {
            var suspect = suspects.FirstOrDefault(s => MatchesApplicationRule(s, rule));
            if (suspect is null)
            {
                RecoverApplicationRule(rule, AnomalyDirection.Write, events, changed, now);
                RecoverApplicationRule(rule, AnomalyDirection.Read, events, changed, now);
                // H-18:进程退出/离线时显式重置两个方向的 RuleState。
                // 否则 _aboveThresholdSince 与峰值永久冻结,重启后首帧即按离线前累计时长误报或残留旧峰值。
                var offlineKey = GetApplicationStateKey(rule);
                ResetApplicationRuleState(offlineKey, AnomalyDirection.Write);
                ResetApplicationRuleState(offlineKey, AnomalyDirection.Read);
                continue;
            }

            UpdateApplicationRuleDirection(
                rule,
                suspect,
                AnomalyDirection.Write,
                suspect.WriteBytesPerSec,
                suspect.LastHourWriteBytes,
                rule.WriteBytesPerSecLimit,
                rule.LastHourWriteBytesLimit,
                events,
                suppressions,
                fallbackSampleIntervalSeconds,
                changed,
                now);

            UpdateApplicationRuleDirection(
                rule,
                suspect,
                AnomalyDirection.Read,
                suspect.ReadBytesPerSec,
                suspect.LastHourReadBytes,
                rule.ReadBytesPerSecLimit,
                rule.LastHourReadBytesLimit,
                events,
                suppressions,
                fallbackSampleIntervalSeconds,
                changed,
                now);
        }

        UpdateDefaultApplicationRules(
            suspects,
            applicationRules,
            events,
            suppressions,
            fallbackSampleIntervalSeconds,
            changed,
            now);
    }

    private void UpdateDefaultApplicationRules(
        IReadOnlyList<AnomalySuspect> suspects,
        IReadOnlyList<ApplicationAnomalyRuleSettings> applicationRules,
        List<AnomalyEvent> events,
        IReadOnlyList<SuppressionRule> suppressions,
        int fallbackSampleIntervalSeconds,
        List<AnomalyEvent> changed,
        DateTime now)
    {
        if (!_settings.DefaultApplicationRulesEnabled)
        {
            RecoverMissingDefaultApplicationRules(new HashSet<string>(StringComparer.OrdinalIgnoreCase), events, changed, now);
            return;
        }

        var currentStateKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var suspect in suspects.Where(s => !HasApplicationRule(s, applicationRules)))
        {
            var stateKey = GetDefaultApplicationStateKey(suspect);
            currentStateKeys.Add(stateKey);
            _defaultApplicationStateKeys.Add(stateKey);

            UpdateApplicationRuleDirection(
                stateKey,
                L.Get("Anomaly.Summary.DefaultApplication.Write"),
                suspect,
                AnomalyDirection.Write,
                suspect.WriteBytesPerSec,
                suspect.LastHourWriteBytes,
                _settings.DefaultApplicationWriteBytesPerSecLimit,
                _settings.DefaultApplicationLastHourWriteBytesLimit,
                _settings.DefaultApplicationSustainedMinutes,
                events,
                suppressions,
                fallbackSampleIntervalSeconds,
                changed,
                now);

            UpdateApplicationRuleDirection(
                stateKey,
                L.Get("Anomaly.Summary.DefaultApplication.Read"),
                suspect,
                AnomalyDirection.Read,
                suspect.ReadBytesPerSec,
                suspect.LastHourReadBytes,
                _settings.DefaultApplicationReadBytesPerSecLimit,
                _settings.DefaultApplicationLastHourReadBytesLimit,
                _settings.DefaultApplicationSustainedMinutes,
                events,
                suppressions,
                fallbackSampleIntervalSeconds,
                changed,
                now);
        }

        RecoverMissingDefaultApplicationRules(currentStateKeys, events, changed, now);

        // 清理已恢复且不再活跃应用的 stateKey,避免 _defaultApplicationStateKeys 随应用进出无限增长。
        // 仅保留当前仍在窗口内的应用 key,其余移除(对应 state 已在 RecoverMissingDefaultApplicationRules 中处理)。
        _defaultApplicationStateKeys.IntersectWith(currentStateKeys);
    }

    private void UpdateApplicationRuleDirection(
        ApplicationAnomalyRuleSettings rule,
        AnomalySuspect suspect,
        AnomalyDirection direction,
        long bytesPerSec,
        long lastHourBytes,
        long speedLimit,
        long lastHourLimit,
        List<AnomalyEvent> events,
        IReadOnlyList<SuppressionRule> suppressions,
        int fallbackSampleIntervalSeconds,
        List<AnomalyEvent> changed,
        DateTime now)
    {
        UpdateApplicationRuleDirection(
            GetApplicationStateKey(rule),
            BuildApplicationRuleSummary(rule, direction),
            suspect,
            direction,
            bytesPerSec,
            lastHourBytes,
            speedLimit,
            lastHourLimit,
            rule.SustainedMinutes,
            events,
            suppressions,
            fallbackSampleIntervalSeconds,
            changed,
            now);
    }

    private void UpdateApplicationRuleDirection(
        string stateKey,
        string ruleSummary,
        AnomalySuspect suspect,
        AnomalyDirection direction,
        long bytesPerSec,
        long lastHourBytes,
        long speedLimit,
        long lastHourLimit,
        int sustainedMinutes,
        List<AnomalyEvent> events,
        IReadOnlyList<SuppressionRule> suppressions,
        int fallbackSampleIntervalSeconds,
        List<AnomalyEvent> changed,
        DateTime now)
    {
        var window = TimeSpan.FromMinutes(Math.Max(1, sustainedMinutes));
        var state = GetState(stateKey, direction, AnomalyType.ApplicationLimit);
        // H-18:与 GetDeltaSeconds 的 M-09 口径一致,跨未检测睡眠/进程间歇重启的超长间隔清空连续计时与峰值。
        var maxSampleGap = TimeSpan.FromSeconds(Math.Max(10 * Math.Max(1, fallbackSampleIntervalSeconds), 60));
        state.Add(
            now,
            bytesPerSec,
            ToBytes(bytesPerSec, Math.Max(1, fallbackSampleIntervalSeconds)),
            window,
            Math.Max(1, speedLimit),
            0,
            maxSampleGap);

        var speedTriggered = speedLimit > 0 && state.AboveThresholdDuration >= window;
        var hourTriggered = lastHourLimit > 0 && lastHourBytes >= lastHourLimit;
        if (!speedTriggered && !hourTriggered)
        {
            RecoverApplicationState(stateKey, direction, events, changed, now);
            return;
        }

        var trackedEvent = state.ActiveEventId is null
            ? null
            : FindEvent(events, state.ActiveEventId);

        if (trackedEvent is null)
        {
            var eventSuspects = new[] { suspect };
            if (IsSuppressed(AnomalyConstants.ApplicationDiskId, AnomalyType.ApplicationLimit, direction, eventSuspects, suppressions, now))
            {
                return;
            }

            trackedEvent = CreateApplicationEvent(ruleSummary, suspect, direction, state, lastHourBytes, now);
            events.Insert(0, trackedEvent);
            _eventById?.Add(trackedEvent.Id, trackedEvent);
            state.ActiveEventId = trackedEvent.Id;
            changed.Add(trackedEvent);
            return;
        }

        // 同时更新读和写两个方向的累计量,避免写异常时读取量永远为 0(B4 修复)。
        // 当前方向的 lastHourBytes 已传入,另一方向从 suspect 获取。
        if (direction == AnomalyDirection.Read)
        {
            trackedEvent.TotalReadBytes = Math.Max(trackedEvent.TotalReadBytes, lastHourBytes);
            trackedEvent.TotalWriteBytes = Math.Max(trackedEvent.TotalWriteBytes, suspect.LastHourWriteBytes);
        }
        else
        {
            trackedEvent.TotalWriteBytes = Math.Max(trackedEvent.TotalWriteBytes, lastHourBytes);
            trackedEvent.TotalReadBytes = Math.Max(trackedEvent.TotalReadBytes, suspect.LastHourReadBytes);
        }
        trackedEvent.PeakBytesPerSec = Math.Max(trackedEvent.PeakBytesPerSec, bytesPerSec);
        trackedEvent.SuspectedProcesses = new List<AnomalySuspect> { suspect };
        if (trackedEvent.Status == AnomalyStatus.Active)
        {
            changed.Add(trackedEvent);
        }
    }

    private void RecoverApplicationRule(
        ApplicationAnomalyRuleSettings rule,
        AnomalyDirection direction,
        List<AnomalyEvent> events,
        List<AnomalyEvent> changed,
        DateTime now)
    {
        RecoverApplicationState(GetApplicationStateKey(rule), direction, events, changed, now);
    }

    private void RecoverApplicationState(
        string stateKey,
        AnomalyDirection direction,
        List<AnomalyEvent> events,
        List<AnomalyEvent> changed,
        DateTime now)
    {
        var state = GetState(stateKey, direction, AnomalyType.ApplicationLimit);
        if (state.ActiveEventId is null)
        {
            return;
        }

        var activeEvent = FindActiveEvent(events, state.ActiveEventId);
        if (activeEvent is not null)
        {
            activeEvent.Status = AnomalyStatus.Recovered;
            activeEvent.EndedAt = now;
            changed.Add(activeEvent);
        }
        state.ActiveEventId = null;
        // H-18:事件恢复后重置该方向 RuleState(峰值/连续计时/滑窗),
        // 避免旧尖峰污染后续事件或离线前的累计时长残留。
        state.Reset();
    }

    private void RecoverMissingDefaultApplicationRules(
        IReadOnlySet<string> currentStateKeys,
        List<AnomalyEvent> events,
        List<AnomalyEvent> changed,
        DateTime now)
    {
        foreach (var stateKey in _defaultApplicationStateKeys.Except(currentStateKeys, StringComparer.OrdinalIgnoreCase).ToList())
        {
            RecoverApplicationState(stateKey, AnomalyDirection.Write, events, changed, now);
            RecoverApplicationState(stateKey, AnomalyDirection.Read, events, changed, now);
            // F-19:应用离开嫌疑窗口后回收 RuleState 本体。_states 中 DEFAULTAPP| 条目
            // 此前无任何清理路径,常驻运行时随历史出现过的应用无界增长
            // (与 UpdateSettings 对被删除/停用自定义规则的 _states.Remove 处理对齐)。
            _states.Remove($"{stateKey}|{AnomalyDirection.Write}|{AnomalyType.ApplicationLimit}");
            _states.Remove($"{stateKey}|{AnomalyDirection.Read}|{AnomalyType.ApplicationLimit}");
        }
    }
}
