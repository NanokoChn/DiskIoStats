using DiskIoStats.Anomaly;
using DiskIoStats.History;

namespace DiskIoStats.Tests;

/// <summary>
/// SmartWearDetector 单元测试(fake SmartSnapshotRecord 直喂,位置参数构造,仿 AnomalyDetectorTests)。
/// 覆盖:新建 Warning/直接 Critical、升级同 id、持续越阈去重、回落 Recovered、恢复后再越阈新 id、
/// WearPercent=null 不产出、抑制命中无产出、已有 Active 命中忽略 → Suppressed 同 id + 撤销后重新越阈新 id、
/// 阈值即时生效、非法阈值抛异常、Detect 未 Commit 再次 Detect 仍得同一变化(Commit 后才去重)、
/// RestoreActive hydration 去重。
/// </summary>
[TestClass]
public sealed class SmartWearDetectorTests
{
    private static readonly DateTime T0 = new(2026, 8, 9, 10, 0, 0);

    private static SmartSnapshotRecord Snap(string serial, int? wear, DateTime captured, string? error = null, string model = "M1")
    {
        return new SmartSnapshotRecord
        {
            PhysicalSerial = serial,
            WearPercent = wear,
            CapturedAt = captured,
            Model = model,
            Error = error
        };
    }

    private static SuppressionRule DiskRule(string serial)
    {
        return new SuppressionRule { TargetType = "Disk", TargetValue = serial };
    }

    private static SmartAlertRecord ActiveAlert(string id, string serial, int wear, int severity, DateTime detected, DateTime? notifiedAt = null)
    {
        return new SmartAlertRecord
        {
            Id = id,
            PhysicalSerial = serial,
            Model = "M1",
            WearPercent = wear,
            Severity = severity,
            Status = SmartAlertStatus.Active,
            DetectedAt = detected,
            NotifiedAt = notifiedAt
        };
    }

    // ===== 新建 =====

    [TestMethod]
    public void Detect_WearAtThreshold_CreatesWarningAlert()
    {
        var detector = new SmartWearDetector();
        var changes = detector.Detect(
            new[] { Snap("SN-001", 82, T0) },
            Array.Empty<SuppressionRule>(),
            wearThresholdPercent: 80,
            wearCriticalPercent: 95);

        Assert.AreEqual(1, changes.Count, "磨损 82 >= 阈值 80 应新建 1 条告警");
        var change = changes[0];
        Assert.AreEqual(SmartAlertAction.Created, change.Action);
        Assert.AreEqual(SmartAlertStatus.Active, change.Alert.Status);
        Assert.AreEqual((int)AnomalySeverity.Warning, change.Alert.Severity, "82 < 95 应为 Warning(1)");
        Assert.AreEqual(82, change.Alert.WearPercent);
        Assert.AreEqual("SN-001", change.Alert.PhysicalSerial);
        Assert.AreEqual(T0, change.Alert.DetectedAt);
        Assert.IsFalse(string.IsNullOrEmpty(change.Alert.Id), "新建告警应有 Guid Id");
        Assert.IsNull(change.Alert.RecoveredAt);
        Assert.IsNull(change.Alert.SuppressedAt);
    }

    [TestMethod]
    public void Detect_WearAtOrAboveCritical_CreatesCriticalAlert()
    {
        var detector = new SmartWearDetector();
        var changes = detector.Detect(
            new[] { Snap("SN-002", 96, T0) },
            Array.Empty<SuppressionRule>(),
            wearThresholdPercent: 80,
            wearCriticalPercent: 95);

        Assert.AreEqual(1, changes.Count);
        Assert.AreEqual(SmartAlertAction.Created, changes[0].Action);
        Assert.AreEqual((int)AnomalySeverity.Critical, changes[0].Alert.Severity, "96 >= 95 应为 Critical(2)");
    }

    [TestMethod]
    public void Detect_NvmeWear101To255_CreatesCriticalAndPreservesValue()
    {
        var detector = new SmartWearDetector();
        var changes = detector.Detect(
            new[]
            {
                Snap("SN-NVME-125", 125, T0),
                Snap("SN-NVME-255", 255, T0)
            },
            Array.Empty<SuppressionRule>(),
            wearThresholdPercent: 80,
            wearCriticalPercent: 95);

        Assert.AreEqual(2, changes.Count, "NVMe Percentage Used 101..255 合法,应正常触发告警");
        var at125 = changes.Single(c => c.Alert.PhysicalSerial == "SN-NVME-125");
        var at255 = changes.Single(c => c.Alert.PhysicalSerial == "SN-NVME-255");
        Assert.AreEqual(SmartAlertAction.Created, at125.Action);
        Assert.AreEqual((int)AnomalySeverity.Critical, at125.Alert.Severity, "125 >= 95 应判 Critical");
        Assert.AreEqual(125, at125.Alert.WearPercent, "应保留真实磨损值 125");
        Assert.AreEqual(SmartAlertAction.Created, at255.Action);
        Assert.AreEqual((int)AnomalySeverity.Critical, at255.Alert.Severity, "255 >= 95 应判 Critical");
        Assert.AreEqual(255, at255.Alert.WearPercent, "应保留真实磨损值 255");
    }

    [TestMethod]
    public void Detect_WarningThenWear125_UpgradesToCriticalAndPreservesValue()
    {
        var detector = new SmartWearDetector();
        var created = detector.Detect(
            new[] { Snap("SN-NVME-UPGRADE", 82, T0) },
            Array.Empty<SuppressionRule>(),
            80, 95);
        Assert.AreEqual(1, created.Count);
        detector.Commit(created);

        var upgraded = detector.Detect(
            new[] { Snap("SN-NVME-UPGRADE", 125, T0.AddHours(1)) },
            Array.Empty<SuppressionRule>(),
            80, 95);

        Assert.AreEqual(1, upgraded.Count, "82 → 125 应触发 Warning → Critical 升级");
        Assert.AreEqual(SmartAlertAction.Upgraded, upgraded[0].Action);
        Assert.AreEqual(created[0].Alert.Id, upgraded[0].Alert.Id, "升级必须复用原 id");
        Assert.AreEqual((int)AnomalySeverity.Critical, upgraded[0].Alert.Severity);
        Assert.AreEqual(125, upgraded[0].Alert.WearPercent, "升级后应保留真实磨损值 125");
    }

    // ===== 升级 =====

    [TestMethod]
    public void Detect_WarningThenCritical_UpgradesSameId()
    {
        var detector = new SmartWearDetector();
        var created = detector.Detect(
            new[] { Snap("SN-003", 82, T0) },
            Array.Empty<SuppressionRule>(),
            80, 95);
        Assert.AreEqual(1, created.Count);
        var createdId = created[0].Alert.Id;
        detector.Commit(created);

        var upgraded = detector.Detect(
            new[] { Snap("SN-003", 96, T0.AddHours(1)) },
            Array.Empty<SuppressionRule>(),
            80, 95);

        Assert.AreEqual(1, upgraded.Count, "82 → 96 应产生 1 条升级变化");
        Assert.AreEqual(SmartAlertAction.Upgraded, upgraded[0].Action);
        Assert.AreEqual(createdId, upgraded[0].Alert.Id, "升级必须复用原 id");
        Assert.AreEqual((int)AnomalySeverity.Critical, upgraded[0].Alert.Severity);
        Assert.AreEqual(96, upgraded[0].Alert.WearPercent);
        Assert.AreEqual(T0, upgraded[0].Alert.DetectedAt, "升级不得改变 DetectedAt");
    }

    [TestMethod]
    public void Detect_ContinuousAboveThreshold_NoChangeAfterCommit()
    {
        var detector = new SmartWearDetector();
        var created = detector.Detect(new[] { Snap("SN-004", 82, T0) }, Array.Empty<SuppressionRule>(), 80, 95);
        detector.Commit(created);

        // 持续越阈但未到 critical 升级线(Warning 状态):无变化
        Assert.AreEqual(0, detector.Detect(new[] { Snap("SN-004", 85, T0.AddHours(1)) }, Array.Empty<SuppressionRule>(), 80, 95).Count,
            "Warning 状态持续越阈(未达 critical)不应重复产出");

        // 升到 Critical(合法升级,仅 1 次)
        var upgraded = detector.Detect(new[] { Snap("SN-004", 96, T0.AddHours(2)) }, Array.Empty<SuppressionRule>(), 80, 95);
        Assert.AreEqual(1, upgraded.Count);
        Assert.AreEqual(SmartAlertAction.Upgraded, upgraded[0].Action);
        detector.Commit(upgraded);

        // 已 Critical 后持续越阈(更高值):无新变化(去重)
        Assert.AreEqual(0, detector.Detect(new[] { Snap("SN-004", 97, T0.AddHours(3)) }, Array.Empty<SuppressionRule>(), 80, 95).Count);
        Assert.AreEqual(0, detector.Detect(new[] { Snap("SN-004", 85, T0.AddHours(4)) }, Array.Empty<SuppressionRule>(), 80, 95).Count,
            "已 Critical 后低于 critical 但高于 threshold 也不应有变化");
    }

    // ===== 恢复 =====

    [TestMethod]
    public void Detect_WearBelowThreshold_RecoversSameId()
    {
        var detector = new SmartWearDetector();
        var created = detector.Detect(new[] { Snap("SN-005", 82, T0) }, Array.Empty<SuppressionRule>(), 80, 95);
        detector.Commit(created);

        var recovered = detector.Detect(
            new[] { Snap("SN-005", 79, T0.AddHours(2)) },
            Array.Empty<SuppressionRule>(),
            80, 95);

        Assert.AreEqual(1, recovered.Count, "磨损回落到阈值下应标 Recovered");
        Assert.AreEqual(SmartAlertAction.Recovered, recovered[0].Action);
        Assert.AreEqual(created[0].Alert.Id, recovered[0].Alert.Id, "恢复必须复用原 id(同一行)");
        Assert.AreEqual(SmartAlertStatus.Recovered, recovered[0].Alert.Status);
        Assert.AreEqual(T0.AddHours(2), recovered[0].Alert.RecoveredAt);
        Assert.IsNull(recovered[0].Alert.NotifiedAt, "恢复不通知,NotifiedAt 保持 null");
        Assert.AreEqual(T0, recovered[0].Alert.DetectedAt, "恢复不得改变 DetectedAt");
    }

    [TestMethod]
    public void Detect_RecoveredThenAboveThreshold_CreatesNewId()
    {
        var detector = new SmartWearDetector();
        var created = detector.Detect(new[] { Snap("SN-006", 82, T0) }, Array.Empty<SuppressionRule>(), 80, 95);
        detector.Commit(created);
        var oldId = created[0].Alert.Id;

        detector.Commit(detector.Detect(new[] { Snap("SN-006", 79, T0.AddHours(1)) }, Array.Empty<SuppressionRule>(), 80, 95));

        var again = detector.Detect(new[] { Snap("SN-006", 90, T0.AddHours(2)) }, Array.Empty<SuppressionRule>(), 80, 95);
        Assert.AreEqual(1, again.Count, "恢复后再越阈应新建告警");
        Assert.AreEqual(SmartAlertAction.Created, again[0].Action);
        Assert.AreNotEqual(oldId, again[0].Alert.Id, "恢复后的新告警必须使用新 id");
    }

    // ===== 输入校验 =====

    [TestMethod]
    public void Detect_InvalidSnapshots_SkippedWithoutOutput()
    {
        var detector = new SmartWearDetector();
        var snapshots = new[]
        {
            Snap("", 90, T0),                    // 空序列号
            Snap("   ", 90, T0.AddMinutes(1)),   // 空白序列号
            Snap("SN-HDD", null, T0.AddMinutes(2)), // HDD 无磨损属性
            Snap("SN-ERR", 90, T0.AddMinutes(3), error: "SMART read failed"), // 读取失败
            Snap("SN-901", 256, T0.AddMinutes(4)), // 超出 0-255(NVMe Percentage Used 上限 255)
            Snap("SN-NEG", -1, T0.AddMinutes(5))   // 负值
        };

        var changes = detector.Detect(snapshots, Array.Empty<SuppressionRule>(), 80, 95);
        Assert.AreEqual(0, changes.Count, "所有非法输入都应被跳过,不产出告警");
    }

    // ===== 抑制 =====

    [TestMethod]
    public void Detect_SuppressionRuleHit_NoOutputWhenNoActive()
    {
        var detector = new SmartWearDetector();
        var changes = detector.Detect(
            new[] { Snap("SN-007", 96, T0) },
            new[] { DiskRule("SN-007") },
            80, 95);

        Assert.AreEqual(0, changes.Count, "命中抑制规则时即使越阈也不得新建告警");
    }

    [TestMethod]
    public void Detect_ActiveAlertWithRuleHit_SuppressedSameId_ThenNewIdAfterRuleRemoved()
    {
        var detector = new SmartWearDetector();
        var created = detector.Detect(new[] { Snap("SN-008", 82, T0) }, Array.Empty<SuppressionRule>(), 80, 95);
        detector.Commit(created);
        var oldId = created[0].Alert.Id;

        // 已有 Active 告警命中忽略 → 产生 Suppressed 同 id 变化
        var suppressed = detector.Detect(
            new[] { Snap("SN-008", 90, T0.AddHours(1)) },
            new[] { DiskRule("SN-008") },
            80, 95);
        Assert.AreEqual(1, suppressed.Count);
        Assert.AreEqual(SmartAlertAction.Suppressed, suppressed[0].Action);
        Assert.AreEqual(oldId, suppressed[0].Alert.Id, "忽略必须更新原行,使用原 id");
        Assert.AreEqual(SmartAlertStatus.Suppressed, suppressed[0].Alert.Status);
        Assert.AreEqual(T0.AddHours(1), suppressed[0].Alert.SuppressedAt);
        detector.Commit(suppressed);

        // 规则仍命中:无 Active 状态,无产出
        Assert.AreEqual(0, detector.Detect(new[] { Snap("SN-008", 95, T0.AddHours(2)) }, new[] { DiskRule("SN-008") }, 80, 95).Count);

        // 撤销规则后重新越阈 → 新 id
        var again = detector.Detect(new[] { Snap("SN-008", 90, T0.AddHours(3)) }, Array.Empty<SuppressionRule>(), 80, 95);
        Assert.AreEqual(1, again.Count, "撤销抑制后重新越阈应新建告警");
        Assert.AreEqual(SmartAlertAction.Created, again[0].Action);
        Assert.AreNotEqual(oldId, again[0].Alert.Id, "忽略后的新告警必须使用新 id");
    }

    /// <summary>
    /// M-2 回归:序列号与抑制规则目标值带首尾空白时,Trim 后按 OrdinalIgnoreCase 匹配仍应命中抑制。
    /// </summary>
    [TestMethod]
    public void Detect_SuppressionRuleWithWhitespaceSerial_TrimsBothSides()
    {
        var detector = new SmartWearDetector();
        var changes = detector.Detect(
            new[] { Snap("  SN-WS  ", 96, T0) },
            new[] { DiskRule(" SN-WS ") },
            80, 95);

        Assert.AreEqual(0, changes.Count, "序列号与规则目标值应 Trim 后匹配,命中抑制不新建告警");
    }

    /// <summary>
    /// M-2 回归:已过期的 SuppressionRule 不得继续抑制新 SMART 告警(按快照 CapturedAt 判定)。
    /// </summary>
    [TestMethod]
    public void Detect_ExpiredSuppressionRule_DoesNotSuppress()
    {
        var detector = new SmartWearDetector();
        var rule = DiskRule("SN-EXP");
        rule.ExpiresAt = T0.AddMinutes(-1);

        var changes = detector.Detect(
            new[] { Snap("SN-EXP", 96, T0) },
            new[] { rule },
            80, 95);

        Assert.AreEqual(1, changes.Count, "已过期抑制规则不得继续抑制 SMART 告警");
        Assert.AreEqual(SmartAlertAction.Created, changes[0].Action);
    }

    /// <summary>
    /// M-2 回归:带 AnomalyType 的事件抑制规则不适用于 SMART 磨损告警(仅 Type 为 null 的 Disk 规则生效)。
    /// </summary>
    [TestMethod]
    public void Detect_SuppressionRuleWithEventType_DoesNotSuppressSmartAlert()
    {
        var detector = new SmartWearDetector();
        var rule = DiskRule("SN-TYPE");
        rule.Type = AnomalyType.Burst;

        var changes = detector.Detect(
            new[] { Snap("SN-TYPE", 96, T0) },
            new[] { rule },
            80, 95);

        Assert.AreEqual(1, changes.Count, "带 AnomalyType 的事件抑制规则不得抑制 SMART 磨损告警");
        Assert.AreEqual(SmartAlertAction.Created, changes[0].Action);
    }

    /// <summary>
    /// Low 回归:带 Direction 的抑制规则属于方向性事件规则,不得抑制 SMART 磨损告警
    /// (仅 Type 与 Direction 均为 null 的 Disk 级规则生效)。
    /// </summary>
    [TestMethod]
    public void Detect_SuppressionRuleWithDirection_DoesNotSuppressSmartAlert()
    {
        var detector = new SmartWearDetector();
        var rule = DiskRule("SN-DIR");
        rule.Direction = AnomalyDirection.Write;

        var changes = detector.Detect(
            new[] { Snap("SN-DIR", 96, T0) },
            new[] { rule },
            80, 95);

        Assert.AreEqual(1, changes.Count, "带 Direction 的抑制规则不得抑制 SMART 磨损告警");
        Assert.AreEqual(SmartAlertAction.Created, changes[0].Action);
    }

    // ===== 阈值即时生效 =====

    [TestMethod]
    public void Detect_ThresholdsTakeEffectPerCall()
    {
        var detector = new SmartWearDetector();
        var snapshot = new[] { Snap("SN-009", 85, T0) };

        // 同一快照:高阈值参数下无产出,低阈值参数下产出 —— 阈值即时生效,无需重启/重配
        Assert.AreEqual(0, detector.Detect(snapshot, Array.Empty<SuppressionRule>(), 90, 95).Count);
        var changes = detector.Detect(snapshot, Array.Empty<SuppressionRule>(), 80, 95);
        Assert.AreEqual(1, changes.Count);
        Assert.AreEqual(SmartAlertAction.Created, changes[0].Action);
    }

    [TestMethod]
    public void Detect_InvalidThresholds_ThrowArgumentException()
    {
        var detector = new SmartWearDetector();
        var snapshot = new[] { Snap("SN-010", 85, T0) };

        Assert.ThrowsException<ArgumentException>(() => detector.Detect(snapshot, Array.Empty<SuppressionRule>(), -1, 95), "负阈值应被拒绝");
        Assert.ThrowsException<ArgumentException>(() => detector.Detect(snapshot, Array.Empty<SuppressionRule>(), 80, 80), "threshold == critical 应被拒绝");
        Assert.ThrowsException<ArgumentException>(() => detector.Detect(snapshot, Array.Empty<SuppressionRule>(), 80, 101), "critical > 100 应被拒绝");
        Assert.ThrowsException<ArgumentException>(() => detector.Detect(snapshot, Array.Empty<SuppressionRule>(), 95, 70), "threshold > critical 应被拒绝");
    }

    // ===== Detect 不提交 / Commit 才去重 =====

    [TestMethod]
    public void Detect_WithoutCommit_ReturnsSameChangeRepeatedly()
    {
        var detector = new SmartWearDetector();
        var first = detector.Detect(new[] { Snap("SN-011", 82, T0) }, Array.Empty<SuppressionRule>(), 80, 95);
        var second = detector.Detect(new[] { Snap("SN-011", 82, T0) }, Array.Empty<SuppressionRule>(), 80, 95);

        Assert.AreEqual(1, second.Count, "未 Commit 时再次 Detect 仍应得到同一变化(可重试)");
        Assert.AreEqual(first[0].Alert.Id, second[0].Alert.Id, "未 Commit 重试应复用同一告警 id");
        Assert.AreEqual(SmartAlertAction.Created, second[0].Action);
    }

    [TestMethod]
    public void Detect_AfterCommit_Deduplicates()
    {
        var detector = new SmartWearDetector();
        detector.Commit(detector.Detect(new[] { Snap("SN-012", 82, T0) }, Array.Empty<SuppressionRule>(), 80, 95));
        Assert.AreEqual(0, detector.Detect(new[] { Snap("SN-012", 82, T0) }, Array.Empty<SuppressionRule>(), 80, 95).Count,
            "Commit 后同状态再次 Detect 不应重复产出");
    }

    [TestMethod]
    public void Detect_BackfillSequence_DeterministicLifecycle()
    {
        // 批量补拉(单次 Detect 含完整生命周期):新建 → 升级 → 恢复,结果确定且 id 一致
        var detector = new SmartWearDetector();
        var changes = detector.Detect(
            new[]
            {
                Snap("SN-013", 82, T0),
                Snap("SN-013", 96, T0.AddHours(1)),
                Snap("SN-013", 79, T0.AddHours(2))
            },
            Array.Empty<SuppressionRule>(),
            80, 95);

        Assert.AreEqual(3, changes.Count, "补拉应产生 Created + Upgraded + Recovered 三个变化");
        Assert.AreEqual(SmartAlertAction.Created, changes[0].Action);
        Assert.AreEqual(SmartAlertAction.Upgraded, changes[1].Action);
        Assert.AreEqual(SmartAlertAction.Recovered, changes[2].Action);
        Assert.AreEqual(changes[0].Alert.Id, changes[1].Alert.Id, "升级复用创建 id");
        Assert.AreEqual(changes[0].Alert.Id, changes[2].Alert.Id, "恢复复用创建 id");
        Assert.AreEqual(T0, changes[2].Alert.DetectedAt, "生命周期内 DetectedAt 保持不变");
    }

    // ===== RestoreActive(hydration) =====

    [TestMethod]
    public void RestoreActive_ThenContinuousAboveThreshold_NoNewAlert()
    {
        var detector = new SmartWearDetector();
        detector.RestoreActive(new[] { ActiveAlert("hydrated-1", "SN-014", 82, (int)AnomalySeverity.Warning, T0) });

        var changes = detector.Detect(new[] { Snap("SN-014", 85, T0.AddHours(1)) }, Array.Empty<SuppressionRule>(), 80, 95);
        Assert.AreEqual(0, changes.Count, "hydration 后持续越阈不得重复创建/通知同一 Active 告警");
    }

    [TestMethod]
    public void RestoreActive_MultipleRowsSameSerial_KeepsLatest()
    {
        var detector = new SmartWearDetector();
        detector.RestoreActive(new[]
        {
            ActiveAlert("old-id", "SN-015", 82, (int)AnomalySeverity.Warning, T0),
            ActiveAlert("new-id", "SN-015", 85, (int)AnomalySeverity.Warning, T0.AddHours(1))
        });

        // 只接受最新 detected_at 的行:Suppress 变化应引用 new-id
        var suppressed = detector.Suppress("SN-015", T0.AddHours(2));
        Assert.IsNotNull(suppressed);
        Assert.AreEqual("new-id", suppressed![0].Alert.Id, "同一序列号多行应只接受最新 detected_at");
    }

    [TestMethod]
    public void RestoreActive_SameDetectedAt_HighestSeverityWins()
    {
        var detector = new SmartWearDetector();
        detector.RestoreActive(new[]
        {
            ActiveAlert("warn-id", "SN-016", 82, (int)AnomalySeverity.Warning, T0),
            ActiveAlert("crit-id", "SN-016", 90, (int)AnomalySeverity.Critical, T0)
        });

        var suppressed = detector.Suppress("SN-016", T0.AddHours(1));
        Assert.IsNotNull(suppressed);
        Assert.AreEqual("crit-id", suppressed![0].Alert.Id, "同时间多行应取最高等级");
        Assert.AreEqual((int)AnomalySeverity.Critical, suppressed[0].Alert.Severity);
    }

    [TestMethod]
    public void RestoreActive_IgnoresNonActiveAndEmptySerial()
    {
        var detector = new SmartWearDetector();
        detector.RestoreActive(new[]
        {
            new SmartAlertRecord { Id = "recovered", PhysicalSerial = "SN-017", Status = SmartAlertStatus.Recovered, DetectedAt = T0 },
            new SmartAlertRecord { Id = "empty", PhysicalSerial = "  ", Status = SmartAlertStatus.Active, DetectedAt = T0 }
        });

        // 无有效 Active 状态:越阈应新建(而非被 hydration 误吞)
        var changes = detector.Detect(new[] { Snap("SN-017", 82, T0) }, Array.Empty<SuppressionRule>(), 80, 95);
        Assert.AreEqual(1, changes.Count, "非 Active/空序列号行不得参与 hydration");
    }

    // ===== Suppress =====

    [TestMethod]
    public void Suppress_WithoutCommit_KeepsState_ThenCommitClears()
    {
        var detector = new SmartWearDetector();
        var created = detector.Detect(new[] { Snap("SN-018", 82, T0) }, Array.Empty<SuppressionRule>(), 80, 95);
        detector.Commit(created);
        var oldId = created[0].Alert.Id;

        var suppressed = detector.Suppress("SN-018", T0.AddHours(1));
        Assert.IsNotNull(suppressed);
        Assert.AreEqual(1, suppressed!.Count);
        Assert.AreEqual(SmartAlertAction.Suppressed, suppressed[0].Action);
        Assert.AreEqual(oldId, suppressed[0].Alert.Id, "忽略必须更新原行 id");
        Assert.AreEqual(T0.AddHours(1), suppressed[0].Alert.SuppressedAt);

        // 未 Commit:内存状态仍是 Active,再次 Detect 越阈不应新建(落库失败语义)
        Assert.AreEqual(0, detector.Detect(new[] { Snap("SN-018", 90, T0.AddHours(2)) }, Array.Empty<SuppressionRule>(), 80, 95).Count,
            "Suppress 未 Commit 时检测器状态应保持原样(落库失败不吞告警)");

        // Commit 后:该盘状态已清理,重新越阈 → 新 id
        detector.Commit(suppressed);
        var again = detector.Detect(new[] { Snap("SN-018", 90, T0.AddHours(3)) }, Array.Empty<SuppressionRule>(), 80, 95);
        Assert.AreEqual(1, again.Count);
        Assert.AreNotEqual(oldId, again[0].Alert.Id, "忽略并提交后重新越阈应产生新 id");
    }

    [TestMethod]
    public void Suppress_NoActive_ReturnsNull()
    {
        var detector = new SmartWearDetector();
        Assert.IsNull(detector.Suppress("SN-UNKNOWN", T0), "无 Active 状态时应返回 null(无需落库)");
        Assert.IsNull(detector.Suppress("", T0), "空序列号应返回 null");
    }

    [TestMethod]
    public void Suppress_And_Upgrade_PreserveNotifiedAtAndDetectedAt()
    {
        // hydration 行带 NotifiedAt(历史已通知),后续升级/忽略行更新不得丢失
        var notifiedAt = new DateTime(2026, 8, 9, 9, 0, 0);
        var detector = new SmartWearDetector();
        detector.RestoreActive(new[] { ActiveAlert("n-1", "SN-019", 82, (int)AnomalySeverity.Warning, T0, notifiedAt) });

        var upgraded = detector.Detect(new[] { Snap("SN-019", 96, T0.AddHours(1)) }, Array.Empty<SuppressionRule>(), 80, 95);
        Assert.AreEqual(1, upgraded.Count);
        Assert.AreEqual(SmartAlertAction.Upgraded, upgraded[0].Action);
        Assert.AreEqual(notifiedAt, upgraded[0].Alert.NotifiedAt, "升级不得抹掉已通知时间");
        Assert.AreEqual(T0, upgraded[0].Alert.DetectedAt, "升级不得改变 DetectedAt");
        detector.Commit(upgraded);

        var suppressed = detector.Suppress("SN-019", T0.AddHours(2));
        Assert.IsNotNull(suppressed);
        Assert.AreEqual(notifiedAt, suppressed![0].Alert.NotifiedAt, "忽略不得抹掉已通知时间");
    }

    // ===== 多盘独立 =====

    [TestMethod]
    public void Detect_DisksAreIndependent()
    {
        var detector = new SmartWearDetector();
        var changes = detector.Detect(
            new[]
            {
                Snap("SN-A", 90, T0),   // 越阈 → 新建
                Snap("SN-B", 10, T0)    // 未越阈 → 无
            },
            Array.Empty<SuppressionRule>(),
            80, 95);

        Assert.AreEqual(1, changes.Count, "各盘状态独立,未越阈的盘不应受影响");
        Assert.AreEqual("SN-A", changes[0].Alert.PhysicalSerial);
    }

    [TestMethod]
    public void ClearVolatileState_ResetsAllDisks()
    {
        var detector = new SmartWearDetector();
        detector.Commit(detector.Detect(new[] { Snap("SN-C", 82, T0) }, Array.Empty<SuppressionRule>(), 80, 95));

        detector.ClearVolatileState();
        Assert.IsNull(detector.Suppress("SN-C", T0.AddHours(1)), "清空易失状态后不应再有该盘 Active");

        // 重新越阈应新建(SMART 重新启用后先 RestoreActive hydration,再检测)
        var changes = detector.Detect(new[] { Snap("SN-C", 82, T0.AddHours(2)) }, Array.Empty<SuppressionRule>(), 80, 95);
        Assert.AreEqual(1, changes.Count);
        Assert.AreEqual(SmartAlertAction.Created, changes[0].Action);
    }
}
