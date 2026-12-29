using System.Diagnostics;
using DiskIoStats.History;

namespace DiskIoStats.Anomaly;

/// <summary>
/// SMART 磨损告警检测器(纯内存,无 IO,不依赖数据库)。
///
/// 契约(与 AnomalyDetector 同风格但独立状态):
/// - <see cref="Detect"/> 只计算并返回 <see cref="SmartAlertChange"/> 变化,不提交内存状态;
/// - <see cref="Commit"/> 仅在 smart_alerts 事务成功后调用,避免落库失败后状态已前进而永久吞掉告警;
/// - <see cref="RestoreActive"/> 在首次检测前恢复 DB 中 Active 状态,保证程序重启/TraceHost 重启/
///   SMART 连接重建不会重复创建/通知同一 Active 告警(数据库不可用或恢复失败时调用方应跳过本轮检测);
/// - <see cref="Suppress"/> 供 UI"忽略此盘"即时闭环,不要求等待下一次 SMART 快照;
/// - <see cref="ClearVolatileState"/> 仅清易失状态,不改 DB(SMART 关闭时用;TraceHost 重启不得调用)。
///
/// 阈值由每次 Detect 参数传入(调用方使用 SettingsStore.NormalizeSmart 后的值,0 &lt;= threshold &lt; critical &lt;= 100),
/// 无 UpdateSettings:设置保存后下次快照自然生效。
/// </summary>
public sealed class SmartWearDetector
{
    private enum CurrentSeverity
    {
        None,
        Warning,
        Critical
    }

    /// <summary>每盘易失状态。key = normalized physical_serial(Trim + OrdinalIgnoreCase)。</summary>
    private readonly Dictionary<string, WearState> _states = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 单盘检测状态。不变量:字典中存在条目即表示该盘有 Active 告警(Recovered/Suppressed 后移除)。
    /// <see cref="Record"/> 为最近一次已知的 Active 告警完整行,升级/恢复/忽略时作为更新基准,
    /// 从而保留 DetectedAt/NotifiedAt 等字段(行更新不依赖 DB 回查)。
    /// </summary>
    private sealed class WearState
    {
        public CurrentSeverity Severity = CurrentSeverity.None;
        public string? ActiveAlertId;
        public SmartAlertRecord? Record;
    }

    /// <summary>
    /// 计算一轮快照的告警变化。只返回变化不提交内存状态;参数非法时抛 <see cref="ArgumentException"/>。
    /// 快照按 CapturedAt 升序处理、同时间按输入顺序,保证批量补拉时结果确定。
    /// 输入校验:空/空白序列号、Error 非空、WearPercent 为 null 或不在 0-255 时跳过该快照
    /// (NVMe Percentage Used 规范允许超过 100 的累计值,0..255 均合法;
    /// 不依赖 Transport 判断 HDD/SSD,WearPercent == null 即不检测)。
    /// </summary>
    /// <param name="snapshots">本轮已落库的 SMART 快照(调用方保证已持久化)。</param>
    /// <param name="suppressions">抑制规则深快照(检测器不修改该列表,也不读 DB)。</param>
    /// <param name="wearThresholdPercent">告警阈值(0-100)。</param>
    /// <param name="wearCriticalPercent">高危阈值(0-100,须大于告警阈值)。</param>
    public IReadOnlyList<SmartAlertChange> Detect(
        IReadOnlyList<SmartSnapshotRecord> snapshots,
        IReadOnlyList<SuppressionRule> suppressions,
        int wearThresholdPercent,
        int wearCriticalPercent)
    {
        if (snapshots is null) throw new ArgumentNullException(nameof(snapshots));
        if (suppressions is null) throw new ArgumentNullException(nameof(suppressions));
        if (wearThresholdPercent < 0 || wearThresholdPercent >= wearCriticalPercent || wearCriticalPercent > 100)
        {
            throw new ArgumentException(
                "磨损阈值必须满足 0 <= threshold < critical <= 100",
                nameof(wearThresholdPercent));
        }

        // Detect 只计算不提交:在工作副本上推演状态机,Commit 时才应用到真实状态。
        // 记录对象一律 copy-on-write(不原地修改),故工作副本可安全共享 Record 引用。
        var working = new Dictionary<string, WearState>(_states.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, state) in _states)
        {
            working[key] = new WearState
            {
                Severity = state.Severity,
                ActiveAlertId = state.ActiveAlertId,
                Record = state.Record
            };
        }

        // 快照按 CapturedAt 升序(OrderBy 稳定排序,同时间保持输入顺序)。
        var ordered = snapshots.Count > 1
            ? snapshots.OrderBy(s => s.CapturedAt).ToList()
            : snapshots;

        var changes = new List<SmartAlertChange>();
        foreach (var snapshot in ordered)
        {
            var serial = snapshot.PhysicalSerial;
            if (string.IsNullOrWhiteSpace(serial)) continue;          // 空/空白序列号跳过
            if (!string.IsNullOrWhiteSpace(snapshot.Error)) continue; // 读取失败快照跳过
            var wear = snapshot.WearPercent;
            if (wear is null || wear < 0 || wear > 255) continue;     // 无磨损属性(HDD)/非法值跳过(NVMe 允许 0..255)

            var key = serial.Trim();
            var suppressed = IsSuppressed(suppressions, serial, snapshot.CapturedAt);

            if (suppressed)
            {
                // 抑制规则命中:不新建/升级/恢复;若该盘存在 Active,产生一次 Suppressed 变化
                // (同 id 更新 status=Suppressed + SuppressedAt)并清理该盘状态。
                if (working.TryGetValue(key, out var st) && st.ActiveAlertId is not null)
                {
                    var updated = BuildUpdate(st, snapshot,
                        status: SmartAlertStatus.Suppressed,
                        suppressedAt: snapshot.CapturedAt);
                    changes.Add(new SmartAlertChange(updated, SmartAlertAction.Suppressed));
                    working.Remove(key);
                }
                continue;
            }

            if (!working.TryGetValue(key, out var state))
            {
                // None 且 wear >= threshold → 新建 Active(severity = wear >= critical ? Critical : Warning)
                if (wear >= wearThresholdPercent)
                {
                    var alert = new SmartAlertRecord
                    {
                        Id = CreateAlertId(serial, snapshot.CapturedAt),
                        PhysicalSerial = serial,
                        Model = snapshot.Model,
                        WearPercent = wear.Value,
                        Severity = wear >= wearCriticalPercent
                            ? (int)AnomalySeverity.Critical
                            : (int)AnomalySeverity.Warning,
                        Status = SmartAlertStatus.Active,
                        DetectedAt = snapshot.CapturedAt
                    };
                    changes.Add(new SmartAlertChange(alert, SmartAlertAction.Created));
                    working[key] = new WearState
                    {
                        Severity = ToSeverity(alert.Severity),
                        ActiveAlertId = alert.Id,
                        Record = alert
                    };
                }
                continue;
            }

            // Warning 且 wear >= critical → 同 id 升级 Critical(保持 DetectedAt 不变)
            if (state.Severity == CurrentSeverity.Warning && wear >= wearCriticalPercent)
            {
                var updated = BuildUpdate(state, snapshot,
                    wearPercent: wear.Value,
                    severity: (int)AnomalySeverity.Critical);
                changes.Add(new SmartAlertChange(updated, SmartAlertAction.Upgraded));
                working[key] = new WearState
                {
                    Severity = CurrentSeverity.Critical,
                    ActiveAlertId = state.ActiveAlertId,
                    Record = updated
                };
                continue;
            }

            // Active(任意等级)且 wear < threshold → 同 id 标 Recovered(不通知,保留 NotifiedAt)
            if (state.Severity != CurrentSeverity.None && wear < wearThresholdPercent)
            {
                var updated = BuildUpdate(state, snapshot,
                    status: SmartAlertStatus.Recovered,
                    recoveredAt: snapshot.CapturedAt);
                changes.Add(new SmartAlertChange(updated, SmartAlertAction.Recovered));
                working.Remove(key);
            }
            // 其余(持续越阈) → 无变化
        }
        return changes;
    }

    /// <summary>
    /// 提交内存状态。仅在 smart_alerts 事务成功后调用(调用方先 TryUpsertSmartAlerts 再 Commit);
    /// 落库失败时不调用,检测器状态保持原样,下一轮用同一快照重试,避免静默丢告警。
    /// </summary>
    public void Commit(IReadOnlyList<SmartAlertChange> changes)
    {
        if (changes is null) return;
        foreach (var change in changes)
        {
            var serial = change.Alert.PhysicalSerial;
            if (string.IsNullOrWhiteSpace(serial)) continue;
            var key = serial.Trim();
            switch (change.Action)
            {
                case SmartAlertAction.Created:
                    _states[key] = new WearState
                    {
                        Severity = ToSeverity(change.Alert.Severity),
                        ActiveAlertId = change.Alert.Id,
                        Record = change.Alert
                    };
                    break;
                case SmartAlertAction.Upgraded:
                    if (_states.TryGetValue(key, out var up) && up.ActiveAlertId == change.Alert.Id)
                    {
                        up.Severity = ToSeverity(change.Alert.Severity);
                        up.Record = change.Alert;
                    }
                    break;
                case SmartAlertAction.Recovered:
                case SmartAlertAction.Suppressed:
                    _states.Remove(key);
                    break;
            }
        }
    }

    /// <summary>
    /// 首次检测前恢复 DB 中 Active 状态(hydration)。同一序列号若有多行,
    /// 只接受最新 detected_at(同时间取最高等级),并用 Debug.WriteLine 记录日志。
    /// 数据库不可用/恢复失败时调用方应跳过本轮检测,不得把失败误当空状态。
    /// </summary>
    public void RestoreActive(IReadOnlyList<SmartAlertRecord> activeAlerts)
    {
        if (activeAlerts is null) return;
        var best = new Dictionary<string, SmartAlertRecord>(StringComparer.OrdinalIgnoreCase);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var alert in activeAlerts)
        {
            if (alert is null || alert.Status != SmartAlertStatus.Active) continue;
            if (string.IsNullOrWhiteSpace(alert.PhysicalSerial)) continue;
            var key = alert.PhysicalSerial.Trim();
            counts[key] = counts.TryGetValue(key, out var c) ? c + 1 : 1;
            if (!best.TryGetValue(key, out var existing))
            {
                best[key] = alert;
            }
            else if (alert.DetectedAt > existing.DetectedAt
                || (alert.DetectedAt == existing.DetectedAt && alert.Severity > existing.Severity))
            {
                best[key] = alert;
            }
        }
        foreach (var (key, alert) in best)
        {
            if (counts[key] > 1)
            {
                Debug.WriteLine(
                    $"[SmartWearDetector] 序列号 {key} 存在多条 Active 告警,仅采用最新 detected_at({alert.DetectedAt:yyyy-MM-ddTHH:mm:ss})");
            }
            _states[key] = new WearState
            {
                Severity = ToSeverity(alert.Severity),
                ActiveAlertId = alert.Id,
                Record = alert
            };
        }
    }

    /// <summary>
    /// UI"忽略此盘"即时闭环。已有 Active → 产生一次 Suppressed 变化(更新原行 + SuppressedAt),
    /// 返回变化供调用方落库;无 Active → 清理该盘易失状态并返回 null。
    /// 注意:本方法不提交内存状态(与 Detect 同契约),调用方须在 smart_alerts 事务成功后
    /// 调用 <see cref="Commit"/> 应用,落库失败时检测器状态保持原样。
    /// </summary>
    public IReadOnlyList<SmartAlertChange>? Suppress(string serial, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(serial)) return null;
        var key = serial.Trim();
        if (!_states.TryGetValue(key, out var state)) return null;
        if (state.ActiveAlertId is null)
        {
            // 无 Active:清理该盘易失状态(防御性;正常不变量下状态存在即 Active)。
            _states.Remove(key);
            return null;
        }

        var record = state.Record ?? new SmartAlertRecord
        {
            Id = state.ActiveAlertId,
            PhysicalSerial = serial,
            // 防御兜底:默认 Warning(1),保证 Suppressed 行更新不会写出 Info(0) 违反表 CHECK。
            Severity = (int)AnomalySeverity.Warning
        };
        var updated = new SmartAlertRecord
        {
            Id = record.Id,
            PhysicalSerial = record.PhysicalSerial,
            Model = record.Model,
            WearPercent = record.WearPercent,
            Severity = record.Severity,
            Status = SmartAlertStatus.Suppressed,
            DetectedAt = record.DetectedAt,
            RecoveredAt = record.RecoveredAt,
            SuppressedAt = now,
            NotifiedAt = record.NotifiedAt
        };
        return new[] { new SmartAlertChange(updated, SmartAlertAction.Suppressed) };
    }

    /// <summary>
    /// 仅清易失状态,不改 DB。SMART 关闭(Enabled=false)时调用;
    /// TraceHost 停止/重启、IPC 重连、全局暂停均不得调用(Active 状态必须保留,
    /// 重新启用后先 RestoreActive hydration,不得伪造恢复)。
    /// </summary>
    public void ClearVolatileState()
    {
        _states.Clear();
    }

    private static bool IsSuppressed(IReadOnlyList<SuppressionRule> suppressions, string serial, DateTime now)
    {
        var normalizedSerial = serial.Trim();
        foreach (var rule in suppressions)
        {
            if (rule is null) continue;
            // M-2:已过期规则不得继续抑制;带 Type 或 Direction 的规则属于磁盘/应用异常事件类型,
            // 不适用于 SMART 磨损告警(仅 Type 与 Direction 均为 null 的 Disk 级抑制规则生效)。
            if (rule.IsExpired(now) || rule.Type is not null || rule.Direction is not null) continue;
            if (string.Equals(rule.TargetType, "Disk", StringComparison.OrdinalIgnoreCase)
                && string.Equals(rule.TargetValue?.Trim(), normalizedSerial, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 确定性告警 Id:由(规范化序列号, detected_at)派生。
    /// 使"Detect 后未 Commit 时再次 Detect 仍得到同一变化":落库失败重试时 upsert 同 id 覆盖,
    /// 不产生重复 Active 行(去重仍由 Commit 完成);恢复/忽略后新快照时间必然产生新 id。
    /// </summary>
    private static string CreateAlertId(string serial, DateTime detectedAt)
    {
        var key = $"{serial.Trim().ToUpperInvariant()}|{detectedAt.Ticks}";
        var hash = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(key));
        return new Guid(hash).ToString("N");
    }

    /// <summary>
    /// 以状态中已知的 Active 行为基准生成更新行:保留 Id/DetectedAt/NotifiedAt 等原值,
    /// 仅覆盖指定字段。Record 缺失时(防御)用快照字段兜底。
    /// </summary>
    private static SmartAlertRecord BuildUpdate(
        WearState state,
        SmartSnapshotRecord snapshot,
        SmartAlertStatus? status = null,
        int? wearPercent = null,
        int? severity = null,
        DateTime? recoveredAt = null,
        DateTime? suppressedAt = null)
    {
        var record = state.Record ?? new SmartAlertRecord
        {
            Id = state.ActiveAlertId ?? string.Empty,
            PhysicalSerial = snapshot.PhysicalSerial,
            Model = snapshot.Model,
            WearPercent = snapshot.WearPercent ?? 0,
            Severity = (int)AnomalySeverity.Warning,
            DetectedAt = snapshot.CapturedAt
        };
        return new SmartAlertRecord
        {
            Id = record.Id,
            PhysicalSerial = record.PhysicalSerial,
            Model = record.Model,
            WearPercent = wearPercent ?? record.WearPercent,
            Severity = severity ?? record.Severity,
            Status = status ?? record.Status,
            DetectedAt = record.DetectedAt,
            RecoveredAt = recoveredAt ?? record.RecoveredAt,
            SuppressedAt = suppressedAt ?? record.SuppressedAt,
            NotifiedAt = record.NotifiedAt
        };
    }

    private static CurrentSeverity ToSeverity(int severity)
    {
        return severity >= (int)AnomalySeverity.Critical
            ? CurrentSeverity.Critical
            : CurrentSeverity.Warning;
    }
}
