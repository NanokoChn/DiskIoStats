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

public partial class MainViewModel
{
    /// <summary>
    /// BH-003:判定异常历史是否应立即落盘。
    /// 新建 Active / 非 Active 状态变化 / EndedAt·UserActionAt 变化 → 立即;
    /// 已存在 Active 的纯指标更新 → 仅当距上次落盘 ≥ throttleSeconds。
    /// </summary>
    internal static bool ShouldPersistAnomalyChanges(
        IReadOnlyList<AnomalyEvent> changed,
        IReadOnlySet<string> previousActiveIds,
        DateTime now,
        DateTime lastPersistTime,
        double throttleSeconds = 60)
    {
        if (changed.Count == 0) return false;

        var hasStatusChange = changed.Any(e =>
            e.EndedAt is not null
            || e.UserActionAt is not null
            || e.Status != AnomalyStatus.Active
            || !previousActiveIds.Contains(e.Id));

        return hasStatusChange
            || (now - lastPersistTime).TotalSeconds >= throttleSeconds;
    }

    internal void UpdateAnomalies(IReadOnlyList<DiskSample> samples)
    {
        if (_settings.AnomalyRules?.Enabled != true)
        {
            // 异常检测被关闭:将所有仍 Active 的事件转为 Recovered 并持久化,
            // 避免概览"当前异常"区块残留告警(此前此处直接 return 导致状态冻结)。
            var now = DateTime.Now;
            var hadActive = false;
            foreach (var ev in _anomalyHistory.Where(e => e.Status == AnomalyStatus.Active))
            {
                ev.Status = AnomalyStatus.Recovered;
                ev.EndedAt ??= now;
                hadActive = true;
            }

            if (hadActive)
            {
                var historyCopy = _anomalyHistory.Select(CloneAnomalyEvent).ToList();
                _ = PersistAnomalyHistoryAsync(historyCopy);
            }

            RefreshAnomalyEventViewModels();
            RefreshAnomalyStatusBarText();
            RefreshRankingSignals();
            return;
        }

        var candidateTime = samples.Count > 0 ? samples.Max(s => s.Timestamp) : DateTime.Now;
        var candidateMaxAge = TimeSpan.FromSeconds(Math.Max(1, ProcessSampleIntervalSeconds) * 2);

        // 按总读写速度降序排序后再传入检测器,使磁盘类异常事件快照里的
        // SuspectedProcesses 为真正造成异常的主因应用(而非任意顺序)。
        var suspects = ProcessList.GetApplicationAnomalyCandidates(candidateTime, candidateMaxAge)
            .Where(s => !IsSessionIgnored(s.ProcessName) && !IsSessionIgnored(s.ExecutablePath))
            .GroupBy(s => string.IsNullOrWhiteSpace(s.ExecutablePath) ? s.ProcessName : s.ExecutablePath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderByDescending(s => s.ReadBytesPerSec + s.WriteBytesPerSec)
            .ToList();

        // 问题2修复:优先用 ETW 单盘归因数据构建磁盘专属 suspects。
        // ActualDriveSamples 仅在 TraceHost 运行(高级模式)时有数据;为空时 fallback 到上方进程总速度。
        // 单盘归因使异常事件的 SuspectedProcesses 反映真正在该盘读写的进程,而非进程总速度(跨盘)。
        Dictionary<string, IReadOnlyList<AnomalySuspect>>? suspectsByDrive = null;
        if (ActualDriveSamples.Count > 0)
        {
            suspectsByDrive = ActualDriveSamples
                .Where(s => !IsSessionIgnored(s.ProcessName) && !IsSessionIgnored(s.ExecutablePath))
                .GroupBy(s => s.TargetDrive, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => (IReadOnlyList<AnomalySuspect>)g
                        .GroupBy(s => s.ExecutablePath ?? s.ProcessName, StringComparer.OrdinalIgnoreCase)
                        .Select(grp => grp.OrderByDescending(s => s.ReadBytes + s.WriteBytes).First())
                        .Select(s => new AnomalySuspect(
                            s.ProcessName,
                            s.Pid.ToString(),
                            s.ExecutablePath,
                            // ETW 是采样窗口内的文件请求字节,不是每秒速率;显示层不得加 /s。
                            FormatHelper.FormatBytes(s.ReadBytes),
                            FormatHelper.FormatBytes(s.WriteBytes),
                            // ReadBytes/WriteBytes 是 ETW 采样窗口内字节(非速率),填入 ReadBytesPerSec
                            // 字段用于排序。同一磁盘所有 suspects 来自同一窗口,字节排序与速率排序等价。
                            s.ReadBytes,
                            s.WriteBytes,
                            0, 0, 0, 0,
                            s.Timestamp)
                        {
                            Source = AnomalySuspectSource.FileRequest
                        })
                        .OrderByDescending(s => s.ReadBytesPerSec + s.WriteBytesPerSec)
                        .Take(20)
                        .ToList(),
                    StringComparer.OrdinalIgnoreCase);
        }

        // WP2:抑制规则过期清理在同周期内与 DB 同步执行,减少 DB 负担。
        // 内存已在同一 if 内清除过期项,之后直接取快照传给 Detector。
        var tickNow = samples.Count > 0 ? samples.Max(s => s.Timestamp) : DateTime.Now;
        if ((tickNow - _lastSuppressionCleanupTime).TotalSeconds >= 60)
        {
            _lastSuppressionCleanupTime = tickNow;
            _suppressionRules.RemoveAll(r => r.IsExpired(tickNow));
            try { _historyStore.DeleteExpiredSuppressionRules(tickNow); }
            catch { /* 维护操作失败不阻断异常检测 */ }
        }

        // Pass a snapshot to the detector — it must never mutate or filter the list.
        var cleanSuppressions = _suppressionRules.ToList();
        // BH-003:更新前快照已有 Active Id,用于区分「新建 Active」与「纯指标更新」。
        var previousActiveIds = _anomalyHistory
            .Where(e => e.Status == AnomalyStatus.Active)
            .Select(e => e.Id)
            .ToHashSet(StringComparer.Ordinal);
        var changed = _anomalyDetector.Update(
            samples,
            suspects,
            _anomalyHistory,
            cleanSuppressions,
            _settings.SampleIntervalSeconds,
            suspectsByDrive);

        if (changed.Count == 0)
        {
            RefreshAnomalySummary();
            OnPropertyChanged(nameof(FilteredAnomalyEvents));
            RefreshAnomalyStatusBarText();
            RefreshRankingSignals();
            return;
        }

        ApplyAnomalyRetention();

        // 状态变化(新建 Active / 恢复 / 用户操作字段)立即持久化;
        // 已存在 Active 的纯指标更新节流到最多每 60 秒一次。
        var nowPersist = DateTime.Now;
        var shouldPersist = ShouldPersistAnomalyChanges(
            changed, previousActiveIds, nowPersist, _lastAnomalyPersistTime, throttleSeconds: 60);

        if (shouldPersist)
        {
            _lastAnomalyPersistTime = nowPersist;
            // SQLite 持久化移至后台线程,避免异常事件多时阻塞 UI 线程。
            // H-01:深拷贝事件快照,避免后台序列化读到 UI 线程继续 mutate 的中间态;
            //      通过 SemaphoreSlim 串行闸门保证多次写盘按发起顺序执行,不乱序覆盖较新状态。
            var historyCopy = _anomalyHistory.Select(CloneAnomalyEvent).ToList();
            _ = PersistAnomalyHistoryAsync(historyCopy);
        }
        RefreshAnomalyEventViewModels();

        // 通知渠道开关:全部关闭时仅标记已通知不弹出,避免重新启用渠道后积压通知涌入。
        // WP4:Windows Toast 保持隐藏,从"任一通知渠道启用"判断中移除。
        // 当前可用渠道:状态栏(AnomalyStatusBarText)+ 托盘气泡(AnomalyNotificationRequested)。
        var anyChannelEnabled = _settings.NotifyByTrayBalloon
            || _settings.NotifyInStatusBar;

        // WP4:关闭 NotifyInStatusBar 时清理残留的旧 AnomalyStatusBarText,避免切换后仍显示。
        // 由 NotificationChannelRouter 统一处理,确保生产与分析路径一致。
        var shouldClearStatusBar = !_settings.NotifyInStatusBar && AnomalyStatusBarText is not null;

        var cooldown = TimeSpan.FromSeconds(Math.Max(0, _settings.NotificationCooldownSeconds));

        foreach (var ev in changed.Where(e => e.Status == AnomalyStatus.Active))
        {
            // U4:每事件去重 + 冷却判定的组合语义在 ShouldSendNotification 内统一处理:
            // - 已通知过的事件跳过(去重);
            // - 渠道全关:标记已通知但不弹出,避免重新启用渠道后积压通知涌入(原设计);
            // - 冷却中:不标记——事件仍在持续时,冷却结束后下一 tick 会补发通知。
            // 修复前 Add 在冷却判定之前执行,冷却窗口内新出现的事件被提前标记为
            // "已通知",冷却结束后该事件永久失去通知(第二个异常事件被静默吞掉)。
            if (!ShouldSendNotification(
                    ev.Id, _notifiedAnomalyIds, anyChannelEnabled, cooldown,
                    _lastNotificationTime, DateTime.Now, out var now))
            {
                continue;
            }

            _lastNotificationTime = now;
            // WP4:通过 NotificationChannelRouter 分发异常通知(托盘气泡 + 状态栏,不含 Toast)。
            NotificationChannelRouter.Dispatch(
                trayEnabled: _settings.NotifyByTrayBalloon,
                trayMessage: BuildAnomalyNotification(ev),
                trayAction: msg => AnomalyNotificationRequested?.Invoke(this, msg),
                statusBarEnabled: _settings.NotifyInStatusBar,
                statusBarMessage: BuildAnomalyStatusBarText(ev),
                statusBarAction: msg => AnomalyStatusBarText = msg,
                shouldClearStatusBar: shouldClearStatusBar,
                clearStatusBar: () => AnomalyStatusBarText = null);
            // 仅第一次异常事件触发清理,避免循环内重复执行
            shouldClearStatusBar = false;
        }

        RefreshAnomalyStatusBarText();
        RefreshRankingSignals();
    }

    /// <summary>
    /// 串行化异常持久化(H-01):通过 SemaphoreSlim 保证多次写盘按发起顺序执行,
    /// 避免乱序覆盖较新状态。深快照已在调用方完成,此处仅负责顺序写盘。
    /// P2R-H4:使用独立的 _anomalyPersistCts(不再复用 _cts),并把任务登记到
    /// _anomalyPersistTasks;Dispose 时 _cts.Cancel() 不会取消已排队的用户操作写盘,
    /// 待有界 drain 完成后再释放 HistoryStore。
    /// </summary>
    private Task PersistAnomalyHistoryAsync(List<AnomalyEvent> historyCopy)
    {
        Task task;
        lock (_anomalyPersistTasksGate)
        {
            if (_disposing)
            {
                // Dispose 已开始:不再接受新任务,已入队任务由 Dispose 统一 drain。
                return Task.CompletedTask;
            }
            task = PersistAnomalyHistoryCoreAsync(historyCopy);
            _anomalyPersistTasks.Add(task);
        }

        _ = task.ContinueWith(
            completedTask =>
            {
                lock (_anomalyPersistTasksGate)
                {
                    _anomalyPersistTasks.Remove(completedTask);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    private async Task PersistAnomalyHistoryCoreAsync(List<AnomalyEvent> historyCopy)
    {
        var token = _anomalyPersistCts.Token;
        var acquired = false;
        try
        {
            await _anomalyPersistGate.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            if (token.IsCancellationRequested) return;
            // WaitAsync 在闸门空闲时可能同步完成，因此必须显式把 SQLite 写入移到线程池，
            // 才能保证调用方（通常是 UI 采样 tick）不会被批量 upsert 阻塞。
            await Task.Run(() => _historyStore.UpsertAnomalyEvents(historyCopy), token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* Dispose 在 drain 后取消,正常退出 */ }
        finally
        {
            if (acquired) _anomalyPersistGate.Release();
        }
    }

    /// <summary>
    /// 深拷贝 AnomalyEvent(H-01):后台序列化读到的必须是不可变快照,
    /// 避免与 UI 线程继续 mutate 同一对象产生数据竞争。SuspectedProcesses 列表一并复制。
    /// </summary>
    private static AnomalyEvent CloneAnomalyEvent(AnomalyEvent src)
    {
        return new AnomalyEvent
        {
            Id = src.Id,
            DiskId = src.DiskId,
            Type = src.Type,
            Direction = src.Direction,
            Severity = src.Severity,
            Status = src.Status,
            StartedAt = src.StartedAt,
            EndedAt = src.EndedAt,
            PeakBytesPerSec = src.PeakBytesPerSec,
            TotalReadBytes = src.TotalReadBytes,
            TotalWriteBytes = src.TotalWriteBytes,
            RuleSummary = src.RuleSummary,
            SuspectedProcesses = src.SuspectedProcesses.ToList(),
            UserActionAt = src.UserActionAt,
            UserAction = src.UserAction,
        };
    }

    /// <summary>
    /// 深拷贝 SuppressionRule(H-01):与 CloneAnomalyEvent 同理,保证后台写盘读到不可变快照。
    /// </summary>
    private static SuppressionRule CloneSuppressionRule(SuppressionRule src)
    {
        return new SuppressionRule
        {
            Id = src.Id,
            TargetType = src.TargetType,
            TargetValue = src.TargetValue,
            Type = src.Type,
            Direction = src.Direction,
            CreatedAt = src.CreatedAt,
            ExpiresAt = src.ExpiresAt,
        };
    }

    /// <summary>
    /// 通知门控:渠道总开关 + 全局冷却。抽出为 internal static 方法以便单元测试,
    /// 不依赖 WPF/采集器/磁盘 I/O。
    /// 返回 true 时通过 out 参数回传本次判定使用的时刻,供调用方更新 _lastNotificationTime。
    /// </summary>
    /// <param name="anyChannelEnabled">三个渠道是否至少有一个开启。</param>
    /// <param name="cooldown">全局冷却时长(已规范化为非负)。</param>
    /// <param name="lastNotificationTime">上次通知时刻(null 表示从未通知过)。</param>
    /// <param name="now">当前时刻(由调用方传入,便于测试注入)。</param>
    /// <param name="notificationTime">当返回 true 时,回传应记录的通知时刻(即 now)。</param>
    internal static bool ShouldNotify(
        bool anyChannelEnabled,
        TimeSpan cooldown,
        DateTime? lastNotificationTime,
        DateTime now,
        out DateTime notificationTime)
    {
        notificationTime = now;
        if (!anyChannelEnabled)
        {
            return false;
        }
        if (lastNotificationTime.HasValue && now - lastNotificationTime.Value < cooldown)
        {
            return false;
        }
        return true;
    }

    /// <summary>
    /// U4:单事件通知判定(去重 + 渠道总开关 + 冷却)的组合语义,抽出为 internal static 供单元测试。
    /// 修复前通知循环把"标记已通知"放在冷却判定之前:冷却窗口内新出现的事件被提前
    /// Add 到 _notifiedAnomalyIds,冷却结束后该事件(仍在 changed 中持续)被去重跳过,
    /// 导致第二个异常事件永久失去通知。本方法保证:
    /// - 已通知过的事件:去重跳过(不重复通知);
    /// - 渠道全关:标记已通知但不弹出,避免重新启用渠道后积压通知涌入(维持原设计);
    /// - 冷却中:不标记——事件仍在持续时,冷却结束后下一 tick 会再次判定并补发通知。
    /// </summary>
    /// <param name="eventId">事件 Id(去重键)。</param>
    /// <param name="notifiedIds">已通知 Id 集合(调用方持有,本方法可能向其写入)。</param>
    /// <param name="anyChannelEnabled">渠道是否至少有一个开启。</param>
    /// <param name="cooldown">全局冷却时长(已规范化为非负)。</param>
    /// <param name="lastNotificationTime">上次通知时刻(null 表示从未通知过)。</param>
    /// <param name="now">当前时刻(由调用方传入,便于测试注入)。</param>
    /// <param name="notificationTime">当返回 true 时,回传应记录的通知时刻(即 now)。</param>
    internal static bool ShouldSendNotification(
        string eventId,
        HashSet<string> notifiedIds,
        bool anyChannelEnabled,
        TimeSpan cooldown,
        DateTime? lastNotificationTime,
        DateTime now,
        out DateTime notificationTime)
    {
        notificationTime = now;

        // 每事件去重:已通知过的事件仅通知一次
        if (notifiedIds.Contains(eventId))
        {
            return false;
        }

        if (!ShouldNotify(anyChannelEnabled, cooldown, lastNotificationTime, now, out notificationTime))
        {
            if (!anyChannelEnabled)
            {
                // 渠道全关:标记已通知但不弹出(避免重新启用渠道后积压通知涌入)
                notifiedIds.Add(eventId);
            }
            // 冷却中:不标记——事件持续时冷却结束后可补发通知(U4 修复)
            return false;
        }

        // 允许通知:记录本次通知时刻并标记已通知
        notifiedIds.Add(eventId);
        return true;
    }

    private void LoadAnomalyHistoryIfNeeded()
    {
        if (_anomalyHistoryLoaded)
        {
            return;
        }

        // 迁移:把 anomaly-events.json 的历史事件导入 SQLite(幂等,已存在同 id 跳过)。
        // 迁移成功后,主加载路径切到 SQLite;失败则回退到旧 JSON 加载,保证监控不中断。
        var jsonPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DiskIoStats", "anomaly-events.json");
        var migrated = 0;
        try { migrated = _historyStore.MigrateAnomalyEventsFromJson(jsonPath); }
        catch { /* 迁移失败不阻断,后续按 SQLite 现状加载 */ }

        _anomalyHistory.Clear();
        var fromDb = _historyStore.QueryAnomalyEvents(
            DateTime.Now.AddDays(-365), DateTime.Now);
        if (fromDb.Count > 0 || migrated > 0 || File.Exists(jsonPath))
        {
            // SQLite 已有数据(或刚迁移),从 SQLite 加载
            _anomalyHistory.AddRange(fromDb);

            // 迁移可能部分失败:JSON 中有但 SQLite 中无的事件在当前会话不可见。
            // 从 JSON 补充 SQLite 中缺失的事件(按 Id 去重),保证当前会话历史完整。
            // 下次启动 MigrateAnomalyEventsFromJson(幂等)会重试导入剩余事件。
            if (File.Exists(jsonPath))
            {
                var existingIds = fromDb.Select(e => e.Id).ToHashSet();
                var fromJson = _anomalyHistoryStore.LoadEvents();
                foreach (var ev in fromJson)
                {
                    if (existingIds.Add(ev.Id))
                    {
                        _anomalyHistory.Add(ev);
                    }
                }
            }
        }
        else
        {
            // 首次启动且无 JSON,从旧 store 加载(通常为空)
            _anomalyHistory.AddRange(_anomalyHistoryStore.LoadEvents());
        }

        _suppressionRules.Clear();
        // S1:抑制规则与异常事件同路径迁移到 SQLite。迁移幂等(已存在同 id 跳过),
        // 失败不阻断;迁移后主加载路径切到 SQLite,无 DB 数据且无 JSON 时回退旧 store。
        var suppressionJsonPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DiskIoStats", "anomaly-suppressions.json");
        try { _historyStore.MigrateSuppressionsFromJson(suppressionJsonPath); }
        catch { /* 迁移失败不阻断,后续按 SQLite 现状加载 */ }

        // P1-4:启动加载时清理 DB 中已过期的抑制规则(上次运行遗留的 Snooze)。
        // 永久规则(ExpiresAt IS NULL)不清理。在 QuerySuppressionRules 之前执行,
        // 使加载到内存的列表不包含已过期项,减少热路径首次 Update 的清理量。
        try { _historyStore.DeleteExpiredSuppressionRules(DateTime.Now); }
        catch { /* 清理失败不阻断,后续 UpdateAnomalies 的 RemoveAll 兜底 */ }

        var fromDbRules = _historyStore.QuerySuppressionRules();
        if (fromDbRules.Count > 0 || File.Exists(suppressionJsonPath))
        {
            _suppressionRules.AddRange(fromDbRules);
            // 技术债:迁移完成且 DB 已有数据时,删除冗余的旧 JSON 迁移源
            // (anomaly-suppressions.json 已被 SQLite 取代)。仅当 DB 数据非空时删除——
            // DB 不可用(_dbFailed 返回空)或首次无数据时保留文件,避免数据丢失。
            if (fromDbRules.Count > 0 && File.Exists(suppressionJsonPath))
            {
                try { File.Delete(suppressionJsonPath); }
                catch { /* 删除失败不阻断,下次启动迁移仍幂等 */ }
            }
        }
        else
        {
            // 首次启动且无 JSON,从旧 store 加载(通常为空)
            _suppressionRules.AddRange(_anomalyHistoryStore.LoadSuppressions());
        }
        // P1-4:内存兜底清理(JSON 回退路径可能含已过期项)。
        _suppressionRules.RemoveAll(r => r.IsExpired(DateTime.Now));
        _anomalyHistoryLoaded = true;

        // 应用重启意味着上一会话已结束,将历史 Active 事件恢复为 Recovered。
        // 否则用户一打开就看到"异常持续中",但实际 IO 已恢复正常。
        // 如果异常仍在继续,AnomalyDetector 会在下次采样时重新检测并创建新事件。
        var recoveryTime = DateTime.Now;
        var hadActive = false;
        foreach (var ev in _anomalyHistory.Where(e => e.Status == AnomalyStatus.Active))
        {
            ev.Status = AnomalyStatus.Recovered;
            ev.EndedAt ??= recoveryTime;
            hadActive = true;
        }

        // M-02:启动恢复后立即持久化,使历史页(SQLite 主数据源)同步显示 Recovered,
        // 避免下次启动重复恢复同一批事件。与 UpdateAnomalies 的恢复路径一致。
        if (hadActive)
        {
            _historyStore.UpsertAnomalyEvents(_anomalyHistory);
        }
    }

    private void ApplyAnomalyRetention()
    {
        var rules = _settings.AnomalyRules ?? new AnomalyRuleSettings();
        // H-07:Active 事件不因常规保留策略删除,与 DB 侧(status != 0)对齐,
        // 避免长时间持续的真实异常从当前列表消失后被检测器生成重复事件。
        if (string.Equals(rules.RetentionMode, "Count", StringComparison.OrdinalIgnoreCase))
        {
            var keep = Math.Max(1, rules.RetentionCount);
            // 按 StartedAt 降序排,仅裁剪非 Active 的超出部分;Active 始终保留。
            var ordered = _anomalyHistory
                .OrderByDescending(e => e.Status == AnomalyStatus.Active)
                .ThenByDescending(e => e.StartedAt)
                .ToList();
            if (ordered.Count > keep)
            {
                var removed = ordered.Skip(keep).Where(e => e.Status != AnomalyStatus.Active).ToList();
                foreach (var ev in removed)
                {
                    _anomalyHistory.Remove(ev);
                }
            }
        }
        else
        {
            var cutoff = DateTime.Now.AddDays(-Math.Max(1, rules.RetentionDays));
            _anomalyHistory.RemoveAll(e => e.StartedAt < cutoff && e.Status != AnomalyStatus.Active);
        }

        // L-02:清理 _notifiedAnomalyIds 中已不在历史列表的 Id,避免长期运行后单调增长。
        // 仍 Active 的事件保留在历史列表中,其 Id 也自然保留。
        if (_notifiedAnomalyIds.Count > 0)
        {
            var currentIds = _anomalyHistory.Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _notifiedAnomalyIds.RemoveWhere(id => !currentIds.Contains(id));
        }
    }

    private void RefreshAnomalyEventViewModels()
    {
        // 增量更新：按 Id diff 同步 AnomalyEvents，避免 Clear() 全量重建导致
        // ListBox SelectedItem 失配 -> TwoWay 回写 SelectedAnomalyEvent=null -> 详情抽屉收回。
        // 选中项保持同一 VM 实例（字段经 UpdateFrom 刷新），抽屉稳定不收回。
        var orderedModels = _anomalyHistory
            .OrderByDescending(e => e.Status == AnomalyStatus.Active)
            .ThenByDescending(e => e.StartedAt)
            .Take(200)
            .ToList();

        var existingById = new Dictionary<string, AnomalyEventItemViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var vm in AnomalyEvents)
        {
            existingById[vm.Id] = vm;
        }

        var newIds = orderedModels.Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 按新顺序重建集合：已有项 UpdateFrom 刷新字段，新项插入新 VM。
        // 使用临时列表构建目标顺序，再与当前集合对齐，减少 ObservableCollection 增删抖动。
        var targetList = new List<AnomalyEventItemViewModel>(orderedModels.Count);
        foreach (var ev in orderedModels)
        {
            if (existingById.TryGetValue(ev.Id, out var existingVm))
            {
                existingVm.UpdateFrom(ev);
                targetList.Add(existingVm);
            }
            else
            {
                targetList.Add(new AnomalyEventItemViewModel(ev));
            }
        }

        // 移除不在新集合中的项
        for (int i = AnomalyEvents.Count - 1; i >= 0; i--)
        {
            if (!newIds.Contains(AnomalyEvents[i].Id))
            {
                AnomalyEvents.RemoveAt(i);
            }
        }

        // 按目标顺序插入/重排缺失项
        for (int i = 0; i < targetList.Count; i++)
        {
            var currentAtI = i < AnomalyEvents.Count ? AnomalyEvents[i] : null;
            if (!ReferenceEquals(currentAtI, targetList[i]))
            {
                // 若该项已在集合后部，先移除再插入到当前位置
                int existingIndex = -1;
                for (int j = i + 1; j < AnomalyEvents.Count; j++)
                {
                    if (ReferenceEquals(AnomalyEvents[j], targetList[i]))
                    {
                        existingIndex = j;
                        break;
                    }
                }
                if (existingIndex >= 0)
                {
                    AnomalyEvents.RemoveAt(existingIndex);
                }
                AnomalyEvents.Insert(i, targetList[i]);
            }
        }

        // SelectedAnomalyEvent 仍指向原实例（字段已刷新），无需重解析。
        // 仅当选中项被移除（不在新集合）时，由 ListBox SelectedItem 失配自然清空。
        OnPropertyChanged(nameof(HasFilteredAnomalyEvents));
        OnPropertyChanged(nameof(ActiveTabCount));
        OnPropertyChanged(nameof(HistoryTabCount));
        OnPropertyChanged(nameof(IgnoredTabCount));
        OnPropertyChanged(nameof(StatsActiveCount));
        OnPropertyChanged(nameof(StatsTodayCount));
        OnPropertyChanged(nameof(StatsRecoveredCount));
        OnPropertyChanged(nameof(StatsUnacknowledgedCount));
        OnPropertyChanged(nameof(StatsIgnoredCount));
        RefreshAnomalySummary();
        OnPropertyChanged(nameof(FilteredAnomalyEvents));
    }

    private void RefreshAnomalySummary()
    {
        // 刷新活动异常事件的持续时间文本,使其随时间增长(B6 修复)
        foreach (var vm in AnomalyEvents)
        {
            if (vm.Status == AnomalyStatus.Active)
            {
                vm.RefreshDuration();
            }
        }

        var active = _anomalyHistory
            .Where(e => e.Status == AnomalyStatus.Active)
            .OrderByDescending(e => e.StartedAt)
            .ToList();
        HasActiveAnomalies = active.Count > 0;

        // 概览"疑似应用"榜:从所有活跃异常事件聚合嫌疑进程,按总读写速度降序取 Top5。
        // 仅活跃异常时填充,无活跃异常时清空(UI 借此隐藏该区块)。
        ActiveAnomalySuspects.Clear();
        if (active.Count > 0)
        {
            foreach (var suspect in active
                .SelectMany(e => e.SuspectedProcesses)
                .GroupBy(s => string.IsNullOrWhiteSpace(s.ExecutablePath) ? s.ProcessName : s.ExecutablePath,
                         StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(s => s.ReadBytesPerSec + s.WriteBytesPerSec).First())
                .OrderByDescending(s => s.ReadBytesPerSec + s.WriteBytesPerSec)
                .Take(5))
            {
                ActiveAnomalySuspects.Add(suspect);
            }
        }

        // 仅在嫌疑应用列表内容变化时重置轮播索引,避免每次采样(1s)都重置导致 3s 轮播计时器无法推进。
        var newSignature = string.Join("|", ActiveAnomalySuspects.Select(s =>
            string.IsNullOrWhiteSpace(s.ExecutablePath) ? s.ProcessName : s.ExecutablePath));
        if (newSignature != _lastSuspectSignature)
        {
            CurrentAnomalyIndex = 0;
            _lastSuspectSignature = newSignature;
        }
        else if (CurrentAnomalyIndex >= ActiveAnomalySuspects.Count)
        {
            // 列表未变但条目减少导致索引越界,回绕到 0
            CurrentAnomalyIndex = 0;
        }
        OnPropertyChanged(nameof(CurrentAnomalySuspect));
        OnPropertyChanged(nameof(PreviousAnomalySuspect));
        OnPropertyChanged(nameof(NextAnomalySuspect));
        OnPropertyChanged(nameof(HasMultipleAnomalySuspects));
        OnPropertyChanged(nameof(AnomalyCarouselPositionText));
        OnPropertyChanged(nameof(OverviewSuspectCaveatText));
        OnPropertyChanged(nameof(HasOverviewSuspectCaveat));
        UpdateAnomalyCarouselTimer();

        AnomalySummaryText = active.Count == 0
            ? L.Get("Anomaly.Summary.None")
            : L.Plural(
                "Anomaly.Summary.Active.Singular",
                "Anomaly.Summary.Active.Plural",
                active.Count,
                active.Count,
                BuildAnomalyNotification(active[0]));
        _anomalyRateWindow.Add(DateTime.Now, _anomalyDetector.CurrentSampleHigh);
        RefreshOverviewProperties();
    }

    /// <summary>
    /// WP4 最后:按当前设置和 Active 异常集合刷新 AnomalyStatusBarText。
    /// NotifyInStatusBar=true:有 Active 选最新一条构造摘要;无 Active、无注意档、
    /// 无基线学习提示、偏高采样占比为 0 时清 null（安静机不常驻 0%）。
    /// NotifyInStatusBar=false:清理旧文本。
    /// 仅操作状态栏文本,不触发通知/不绕过冷却/不操作托盘。
    /// </summary>
    private void RefreshAnomalyStatusBarText()
    {
        if (!_settings.NotifyInStatusBar)
        {
            AnomalyStatusBarText = null;
            return;
        }

        var parts = new List<string>();
        var active = _anomalyHistory
            .Where(e => e.Status == AnomalyStatus.Active)
            .OrderByDescending(e => e.StartedAt)
            .ToList();
        if (active.Count > 0)
        {
            parts.Add(BuildAnomalyStatusBarText(active[0]));
        }

        if (!string.IsNullOrWhiteSpace(_anomalyDetector.CautionStatusText))
        {
            parts.Add(_anomalyDetector.CautionStatusText);
        }

        if (_settings.AnomalyRules?.TimeSlotBaselineEnabled == true && !_timeSlotBaseline.IsReady)
        {
            parts.Add(L.Plural(
                "Status.BaselineLearning.Singular",
                "Status.BaselineLearning.Plural",
                _timeSlotBaseline.DaysRemaining,
                _timeSlotBaseline.DaysRemaining));
        }

        var now = DateTime.Now;
        var ratePercent = (int)Math.Round(_anomalyRateWindow.Rate(now) * 100);
        if (ratePercent > 0)
        {
            parts.Add(_anomalyRateWindow.FormatStatus(now));
        }

        AnomalyStatusBarText = parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    /// <summary>
    /// 根据当前嫌疑应用数量启停轮播计时器。多于 1 项时启动(3 秒间隔),
    /// 单项或无活跃异常时停止;索引越界时回绕到 0,避免删除项后访问越界。
    /// </summary>
    private void UpdateAnomalyCarouselTimer()
    {
        if (ActiveAnomalySuspects.Count > 1)
        {
            if (_anomalyCarouselTimer is null)
            {
                _anomalyCarouselTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                _anomalyCarouselTimer.Tick += OnAnomalyCarouselTick;
            }
            _anomalyCarouselTimer.Start();
        }
        else
        {
            _anomalyCarouselTimer?.Stop();
        }
    }

    /// <summary>轮播计时器回调:推进索引并回绕,触发拨盘中央/上下行刷新。</summary>
    private void OnAnomalyCarouselTick(object? sender, EventArgs e)
    {
        if (ActiveAnomalySuspects.Count == 0)
        {
            CurrentAnomalyIndex = 0;
            return;
        }
        if (CurrentAnomalyIndex >= ActiveAnomalySuspects.Count)
        {
            CurrentAnomalyIndex = 0;
        }
        else
        {
            CurrentAnomalyIndex = (CurrentAnomalyIndex + 1) % ActiveAnomalySuspects.Count;
        }
    }

    private AnomalyEvent? FindAnomaly(AnomalyEventItemViewModel? item)
    {
        return item is null ? null : _anomalyHistory.FirstOrDefault(e => e.Id == item.Id);
    }

    private void OnProcessApplicationRuleRequested(object? sender, ProcessItemViewModel item)
    {
        ApplicationRuleRequested?.Invoke(this, item);
    }

    private void OnProcessViewAnomalyEventsRequested(object? sender, ProcessItemViewModel item)
    {
        if (!string.IsNullOrWhiteSpace(item.ProcessName))
        {
            ShowAnomalyEventsForApp(item.ProcessName);
        }

        ViewAnomalyEventsRequested?.Invoke(this, item);
    }

    /// <summary>
    /// "本次忽略此应用":将会话内抑制该应用的异常疑似参与。
    /// 仅内存集合,不写入 settings.json 或 AnomalyHistoryStore,重启后清空。
    /// </summary>
    private void OnProcessIgnoreApplicationRequested(object? sender, ProcessItemViewModel item)
    {
        if (!string.IsNullOrWhiteSpace(item.ProcessName))
        {
            _sessionIgnoredApplications.Add(item.ProcessName);
        }
        if (!string.IsNullOrWhiteSpace(item.ExecutablePath))
        {
            _sessionIgnoredApplications.Add(item.ExecutablePath);
        }
    }

    private static bool IsSameApplicationRule(ApplicationAnomalyRuleSettings left, ApplicationAnomalyRuleSettings right)
    {
        // R-M6:两侧统一 Trim 后比较,与 SettingsStore 规范化及检测器规则匹配口径一致。
        var leftPath = left.ExecutablePath?.Trim();
        var rightPath = right.ExecutablePath?.Trim();
        if (!string.IsNullOrWhiteSpace(leftPath) || !string.IsNullOrWhiteSpace(rightPath))
        {
            return string.Equals(leftPath, rightPath, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(left.ProcessName?.Trim(), right.ProcessName?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <param name="clearDetectorBinding">
    /// true:清理检测器 ActiveEventId(Snooze/Trust —— 已有抑制规则,到期后需能重建新 Active)。
    /// false:保留绑定(确认/本次忽略 —— 条件仍成立时不立即重报,恢复后自然解绑再允许新事件)。
    /// </param>
    private void UpdateAnomalyUserAction(
        AnomalyEventItemViewModel? item,
        AnomalyStatus status,
        string action,
        bool clearDetectorBinding)
    {
        var ev = FindAnomaly(item);
        if (ev is null)
        {
            return;
        }

        ev.Status = status;
        ev.UserAction = action;
        ev.UserActionAt = DateTime.Now;
        ev.EndedAt ??= DateTime.Now;
        // M-01 / BH-001:仅 Snooze/Trust 清 ActiveEventId。
        // 「本次忽略」若也清理且无抑制规则,下一采样会立刻 CreateEvent 重建 Active。
        if (clearDetectorBinding)
        {
            _anomalyDetector.ClearActiveEventId(ev);
        }
        // M-23:用户操作写盘统一经 _anomalyPersistGate 串行(深快照 + 线程池写入),
        // 不再在 UI 线程同步写 SQLite,也避免被已排队的旧快照后台写入覆盖回 Active。
        var historyCopy = _anomalyHistory.Select(CloneAnomalyEvent).ToList();
        _ = PersistAnomalyHistoryAsync(historyCopy);
        RefreshAnomalyEventViewModels();
        RefreshAnomalyStatusBarText();
    }

    private static string BuildAnomalyNotification(AnomalyEvent ev)
    {
        var direction = ev.Direction == AnomalyDirection.Write
            ? L.Get("Anomaly.Summary.Direction.Write")
            : L.Get("Anomaly.Summary.Direction.Read");
        var isAppEvent = AnomalyConstants.IsApplicationEvent(ev);
        var peakSource = isAppEvent
            ? L.Get("Anomaly.PeakSource.ProcessIo")
            : L.Get("Anomaly.PeakSource.LogicalVolume");
        var suspect = ev.SuspectedProcesses.FirstOrDefault()?.ProcessName;
        var suspectText = string.IsNullOrWhiteSpace(suspect)
            ? L.Get("Anomaly.Notification.NoSuspect")
            : L.Format("Anomaly.Notification.Suspect", suspect);
        return L.Format(
            "Anomaly.Notification.Body",
            ev.DiskId,
            ev.RuleSummary,
            peakSource,
            direction,
            FormatHelper.FormatBytesPerSecond(ev.PeakBytesPerSec),
            suspectText);
    }

    /// <summary>
    /// WP4:构造状态栏异常摘要文本,格式简洁适合顶部状态栏持续显示。
    /// 与 BuildAnomalyNotification 不同:不含详细峰值/疑似应用,仅磁盘+类型+方向。
    /// </summary>
    private static string BuildAnomalyStatusBarText(AnomalyEvent ev)
    {
        var direction = ev.Direction == AnomalyDirection.Write
            ? L.Get("Anomaly.Summary.Direction.Write")
            : L.Get("Anomaly.Summary.Direction.Read");
        var isAppEvent = AnomalyConstants.IsApplicationEvent(ev);
        return isAppEvent
            ? L.Format("Anomaly.StatusBar.App", direction)
            : L.Format("Anomaly.StatusBar.Disk", ev.DiskId, direction);
    }

    /// <summary>
    /// 构造单条提示文案:严格用"偏高"而非恐慌性措辞(spec 明确要求)。
    /// </summary>
    private static string BuildAlertText(ThresholdAlert alert)
    {
        var direction = alert.Direction == ThresholdDirection.Read
            ? L.Get("Common.Read")
            : L.Get("Common.Write");
        var current = FormatHelper.FormatBytesPerSecond(alert.CurrentValue);
        var threshold = FormatHelper.FormatBytesPerSecond(alert.ThresholdValue);
        return L.Format("Alert.ThresholdHigh", alert.DiskId, direction, current, threshold);
    }

    /// <summary>
    /// 判断应用是否被会话内忽略(进程名或可执行路径匹配)。
    /// </summary>
    private bool IsSessionIgnored(string? value)
    {
        return !string.IsNullOrWhiteSpace(value) && _sessionIgnoredApplications.Contains(value);
    }

}
