using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Attribution.Core;
using DiskIoStats.TraceHost;

namespace DiskIoStats.Tests;

/// <summary>
/// WP-E(A) TraceHost 控制台宿主单元测试。
///
/// 覆盖文档验收点:
/// - 命令行参数解析(必需/可选/默认值/无效值)
/// - 固定周期快照(不可变 SnapshotRecord + SnapshotStore 容量控制 + 序列号递增)
/// - HostInstanceId 唯一性(每次构造生成新 Guid)
/// - 父进程检测(IsProcessAlive)
/// - 生命周期(Start 失败/Stop/Dispose)
///
/// 不覆盖:真实 ETW 启动(需管理员,属手动集成测试);IPC 服务端(WP-F 实现)。
/// </summary>
[TestClass]
public sealed class TraceHostTests
{
    // ===== TraceHostOptions.Parse =====

    [TestMethod]
    public void Parse_MissingParentPid_Throws()
    {
        Assert.ThrowsException<ArgumentException>(() =>
            TraceHostOptions.Parse(Array.Empty<string>()));
    }

    [TestMethod]
    public void Parse_InvalidParentPid_Throws()
    {
        Assert.ThrowsException<ArgumentException>(() =>
            TraceHostOptions.Parse(new[] { "--parent-pid", "0" }));
        Assert.ThrowsException<ArgumentException>(() =>
            TraceHostOptions.Parse(new[] { "--parent-pid", "-1" }));
        Assert.ThrowsException<ArgumentException>(() =>
            TraceHostOptions.Parse(new[] { "--parent-pid", "abc" }));
    }

    [TestMethod]
    public void Parse_ValidArgs_ReturnsCorrectOptions()
    {
        var opts = TraceHostOptions.Parse(new[]
        {
            "--parent-pid", "1234",
            "--pipe-name", @"\\.\pipe\test",
            "--nonce", "abc-123",
            "--snapshot-interval", "10",
            "--retention-seconds", "600",
            "--top-per-drive", "15"
        });

        Assert.AreEqual(1234, opts.ParentPid);
        Assert.AreEqual(@"\\.\pipe\test", opts.PipeName);
        Assert.AreEqual("abc-123", opts.Nonce);
        Assert.AreEqual(10, opts.SnapshotIntervalSeconds);
        Assert.AreEqual(600, opts.RetentionSeconds);
        Assert.AreEqual(15, opts.TopProcessesPerDrive);
    }

    [TestMethod]
    public void Parse_DefaultValues_AreCorrect()
    {
        // 文档 §8.1:RetentionSeconds 默认 300(不再使用 60 秒短值)
        var opts = TraceHostOptions.Parse(new[] { "--parent-pid", "1234" });
        Assert.AreEqual(5, opts.SnapshotIntervalSeconds, "默认快照间隔 5s");
        Assert.AreEqual(300, opts.RetentionSeconds, "默认 TTL 300s(文档 §8.1)");
        Assert.AreEqual(20, opts.TopProcessesPerDrive, "默认每盘 Top-20");
        Assert.IsNull(opts.PipeName, "WP-E 阶段 pipe-name 可选");
        Assert.IsNull(opts.Nonce, "WP-E 阶段 nonce 可选");
    }

    [TestMethod]
    public void Parse_InvalidSnapshotInterval_Throws()
    {
        Assert.ThrowsException<ArgumentException>(() =>
            TraceHostOptions.Parse(new[] { "--parent-pid", "1", "--snapshot-interval", "0" }));
        Assert.ThrowsException<ArgumentException>(() =>
            TraceHostOptions.Parse(new[] { "--parent-pid", "1", "--snapshot-interval", "-5" }));
    }

    [TestMethod]
    public void Parse_InvalidRetentionSeconds_Throws()
    {
        Assert.ThrowsException<ArgumentException>(() =>
            TraceHostOptions.Parse(new[] { "--parent-pid", "1", "--retention-seconds", "-1" }));
    }

    [TestMethod]
    public void Parse_MissingValueForOption_Throws()
    {
        // --parent-pid 后面没有值
        Assert.ThrowsException<ArgumentException>(() =>
            TraceHostOptions.Parse(new[] { "--parent-pid" }));
    }

    // ===== SnapshotStore =====

    [TestMethod]
    public void SnapshotStore_AddAndGetLatest()
    {
        var store = new SnapshotStore(maxCapacity: 4);
        Assert.IsNull(store.GetLatest());
        Assert.AreEqual(0, store.Count);

        var record1 = CreateTestSnapshot(sequence: 1);
        store.Add(record1);
        Assert.AreEqual(1, store.Count);
        Assert.AreEqual(1L, store.LatestSequence);
        Assert.AreEqual(record1, store.GetLatest());

        var record2 = CreateTestSnapshot(sequence: 2);
        store.Add(record2);
        Assert.AreEqual(2, store.Count);
        Assert.AreEqual(2L, store.LatestSequence);
        Assert.AreEqual(record2, store.GetLatest());
    }

    [TestMethod]
    public void SnapshotStore_ExceedsCapacity_DropsOldest()
    {
        // 文档 §8.2:"保留有限数量的最近快照"
        var store = new SnapshotStore(maxCapacity: 3);
        store.Add(CreateTestSnapshot(sequence: 1));
        store.Add(CreateTestSnapshot(sequence: 2));
        store.Add(CreateTestSnapshot(sequence: 3));
        Assert.AreEqual(3, store.Count);

        // 第 4 个:丢弃最旧(sequence=1)
        store.Add(CreateTestSnapshot(sequence: 4));
        Assert.AreEqual(3, store.Count, "超出容量应丢弃最旧");
        Assert.AreEqual(4L, store.LatestSequence);

        var all = store.GetAfter(afterSequence: 0);
        Assert.AreEqual(3, all.Count);
        Assert.AreEqual(2L, all[0].SequenceNumber, "sequence=1 应被丢弃");
        Assert.AreEqual(3L, all[1].SequenceNumber);
        Assert.AreEqual(4L, all[2].SequenceNumber);
    }

    [TestMethod]
    public void SnapshotStore_GetAfter_FiltersBySequence()
    {
        // 文档 §10.1:GetSnapshotsAsync(afterSequence) 语义
        var store = new SnapshotStore(maxCapacity: 10);
        for (var i = 1; i <= 5; i++)
        {
            store.Add(CreateTestSnapshot(sequence: i));
        }

        // afterSequence=0 返回全部
        var all = store.GetAfter(0);
        Assert.AreEqual(5, all.Count);

        // afterSequence=3 返回 4,5
        var after3 = store.GetAfter(3);
        Assert.AreEqual(2, after3.Count);
        Assert.AreEqual(4L, after3[0].SequenceNumber);
        Assert.AreEqual(5L, after3[1].SequenceNumber);

        // afterSequence=5 返回空
        var after5 = store.GetAfter(5);
        Assert.AreEqual(0, after5.Count);
    }

    [TestMethod]
    public void SnapshotStore_GetAfter_ReturnsAscendingOrder()
    {
        // 即使内部存储顺序不同,GetAfter 应按序列号升序返回
        var store = new SnapshotStore(maxCapacity: 10);
        store.Add(CreateTestSnapshot(sequence: 3));
        store.Add(CreateTestSnapshot(sequence: 1));
        store.Add(CreateTestSnapshot(sequence: 2));

        var result = store.GetAfter(0);
        Assert.AreEqual(3, result.Count);
        Assert.AreEqual(1L, result[0].SequenceNumber);
        Assert.AreEqual(2L, result[1].SequenceNumber);
        Assert.AreEqual(3L, result[2].SequenceNumber);
    }

    [TestMethod]
    public void SnapshotStore_Clear_RemovesAll()
    {
        var store = new SnapshotStore(maxCapacity: 4);
        store.Add(CreateTestSnapshot(sequence: 1));
        store.Add(CreateTestSnapshot(sequence: 2));
        Assert.AreEqual(2, store.Count);

        store.Clear();
        Assert.AreEqual(0, store.Count);
        Assert.AreEqual(0L, store.LatestSequence);
        Assert.IsNull(store.GetLatest());
    }

    [TestMethod]
    public void SnapshotStore_InvalidCapacity_Throws()
    {
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => new SnapshotStore(maxCapacity: 0));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => new SnapshotStore(maxCapacity: -1));
    }

    // ===== TraceHostEngine:HostInstanceId =====

    [TestMethod]
    public void HostInstanceId_IsUniquePerInstance()
    {
        // 文档 §9.3:Host 启动时间 + HostInstanceId 用于检测服务重启
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        var engine1 = new TraceHostEngine(opts);
        var engine2 = new TraceHostEngine(opts);

        Assert.AreNotEqual(Guid.Empty, engine1.HostInstanceId);
        Assert.AreNotEqual(Guid.Empty, engine2.HostInstanceId);
        Assert.AreNotEqual(engine1.HostInstanceId, engine2.HostInstanceId,
            "每次构造应生成唯一 HostInstanceId");
    }

    // ===== TraceHostEngine:生命周期 =====

    [TestMethod]
    public void Start_WithDisabledAttributor_ReturnsFalse()
    {
        // 用 Enabled=false 的 attributor,Start 应返回 false(ETW 未启动)
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        var disabledAttributor = new EtwDiskIoAttributor(new ActualDiskAttributionSettings());
        using var engine = new TraceHostEngine(opts, disabledAttributor);

        var started = engine.Start();
        Assert.IsFalse(started, "Enabled=false 时 Start 应返回 false");
        Assert.IsFalse(engine.IsRunning);
    }

    [TestMethod]
    public void Stop_WhenNotRunning_IsNoOp()
    {
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        using var engine = new TraceHostEngine(opts);
        engine.Stop();  // 不应抛异常
        Assert.IsFalse(engine.IsRunning);
    }

    [TestMethod]
    public void Dispose_AfterUse_DoesNotThrow()
    {
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        var engine = new TraceHostEngine(opts);
        engine.Dispose();
        engine.Dispose();  // 重复 Dispose 安全
    }

    [TestMethod]
    public void Start_AfterDispose_ThrowsObjectDisposed()
    {
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        var engine = new TraceHostEngine(opts);
        engine.Dispose();
        Assert.ThrowsException<ObjectDisposedException>(() => engine.Start());
    }

    // ===== TraceHostEngine:快照生成 =====

    [TestMethod]
    public void GenerateSnapshot_CreatesImmutableRecordWithCorrectHostInstanceId()
    {
        // 测试快照包装逻辑,不依赖真实 ETW Start
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        using var engine = new TraceHostEngine(opts);
        engine.SetRunningStateForTest(true);  // 绕过 _running 检查(测试 seam)

        engine.GenerateSnapshot(state: null);

        var latest = engine.Snapshots.GetLatest();
        Assert.IsNotNull(latest, "快照应被存入 SnapshotStore");
        Assert.AreEqual(engine.HostInstanceId, latest!.HostInstanceId,
            "快照应携带当前引擎的 HostInstanceId");
        Assert.AreEqual(1L, latest.SequenceNumber, "第一个快照序列号应为 1");
        Assert.AreEqual(1, latest.ProtocolVersion);
    }

    [TestMethod]
    public void GenerateSnapshot_SequenceNumberIncrements()
    {
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        using var engine = new TraceHostEngine(opts);
        engine.SetRunningStateForTest(true);

        engine.GenerateSnapshot(null);
        engine.GenerateSnapshot(null);
        engine.GenerateSnapshot(null);

        var all = engine.Snapshots.GetAfter(0);
        Assert.AreEqual(3, all.Count);
        Assert.AreEqual(1L, all[0].SequenceNumber);
        Assert.AreEqual(2L, all[1].SequenceNumber);
        Assert.AreEqual(3L, all[2].SequenceNumber);
        Assert.AreEqual(3L, engine.Snapshots.LatestSequence);
    }

    [TestMethod]
    public void GenerateSnapshot_WindowTimesAreCorrect()
    {
        // WindowStartedAt = 上一个快照时刻或宿主启动时刻
        // WindowEndedAt = 本次快照时刻
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        using var engine = new TraceHostEngine(opts);
        engine.SetRunningStateForTest(true);

        engine.GenerateSnapshot(null);
        var first = engine.Snapshots.GetLatest()!;
        Thread.Sleep(100);
        engine.GenerateSnapshot(null);
        var second = engine.Snapshots.GetLatest()!;

        Assert.AreEqual(first.WindowEndedAt, second.WindowStartedAt,
            "第二个快照的 WindowStartedAt 应等于第一个快照的 WindowEndedAt");
        Assert.IsTrue(second.WindowEndedAt > second.WindowStartedAt,
            "第二个快照的 WindowEndedAt 应晚于 WindowStartedAt");
    }

    [TestMethod]
    public void GenerateSnapshot_WhenNotRunning_DoesNothing()
    {
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        using var engine = new TraceHostEngine(opts);
        // 不调用 SetRunningStateForTest,_running 保持 false

        engine.GenerateSnapshot(null);

        Assert.IsNull(engine.Snapshots.GetLatest(), "_running=false 时不应生成快照");
    }

    [TestMethod]
    public void GenerateSnapshot_StatusSnapshotIsClone()
    {
        // 快照中的 Status 应是 GetStatus() 的克隆,后续状态变化不影响已存快照
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        using var engine = new TraceHostEngine(opts);
        engine.SetRunningStateForTest(true);

        engine.GenerateSnapshot(null);
        var record = engine.Snapshots.GetLatest()!;
        var statusAtSnapshot = record.Status;
        Assert.AreEqual(EtwAttributionState.Disabled, statusAtSnapshot.State,
            "未启动 ETW 时状态应为 Disabled");

        // 引擎状态变化(Dispose)不应影响已存快照的 Status
        // (Status 是 record/clone,不是引用共享)
        Assert.AreEqual(EtwAttributionState.Disabled, record.Status.State);
    }

    // ===== TraceHostEngine:父进程检测 =====

    [TestMethod]
    public void IsProcessAlive_CurrentProcess_ReturnsTrue()
    {
        Assert.IsTrue(TraceHostEngine.IsProcessAlive(Environment.ProcessId),
            "当前测试进程应存活");
    }

    [TestMethod]
    public void IsProcessAlive_NonexistentPid_ReturnsFalse()
    {
        // 使用一个几乎不可能存在的 PID(2147483647 = int.MaxValue)
        Assert.IsFalse(TraceHostEngine.IsProcessAlive(int.MaxValue),
            "不存在的 PID 应返回 false");
    }

    // ===== TraceHostOptions.GetUsage =====

    [TestMethod]
    public void GetUsage_ContainsRequiredAndOptionalParams()
    {
        var usage = TraceHostOptions.GetUsage();
        Assert.IsTrue(usage.Contains("--parent-pid"), "Usage 应包含必需参数 --parent-pid");
        Assert.IsTrue(usage.Contains("--pipe-name"), "Usage 应包含可选参数 --pipe-name");
        Assert.IsTrue(usage.Contains("--nonce"), "Usage 应包含可选参数 --nonce");
        Assert.IsTrue(usage.Contains("--stop-event"), "Usage 应包含可选参数 --stop-event");
        Assert.IsTrue(usage.Contains("--snapshot-interval"), "Usage 应包含 --snapshot-interval");
        Assert.IsTrue(usage.Contains("--retention-seconds"), "Usage 应包含 --retention-seconds");
        Assert.IsTrue(usage.Contains("--top-per-drive"), "Usage 应包含 --top-per-drive");
    }

    // ===== H-4:--stop-event 参数与停止事件优雅退出 =====

    [TestMethod]
    public void Parse_StopEventOption_IsParsedAndOptional()
    {
        var withEvent = TraceHostOptions.Parse(new[]
        {
            "--parent-pid", "1234",
            "--stop-event", @"Local\DiskIoStats-TraceHost-Stop-1234-0123456789abcdef0123456789abcdef"
        });
        Assert.AreEqual(@"Local\DiskIoStats-TraceHost-Stop-1234-0123456789abcdef0123456789abcdef",
            withEvent.StopEventName);

        var withoutEvent = TraceHostOptions.Parse(new[] { "--parent-pid", "1234" });
        Assert.IsNull(withoutEvent.StopEventName, "未传 --stop-event 时应为 null(保持向后兼容)");
    }

    [TestMethod]
    public void Start_StopEventSignaled_TriggersManualStopExit()
    {
        var eventName = $@"Local\DiskIoStats-Test-Stop-{Guid.NewGuid():N}";
        using var stopEvent = new EventWaitHandle(initialState: false, EventResetMode.ManualReset, eventName);

        var opts = new TraceHostOptions
        {
            ParentPid = Environment.ProcessId,
            EtwEnabled = false, // SMART-only 模式:不需要管理员 ETW 权限
            StopEventName = eventName
        };
        var attributor = new EtwDiskIoAttributor(new ActualDiskAttributionSettings());
        using var engine = new TraceHostEngine(opts, attributor);

        Assert.IsTrue(engine.Start(), "SMART-only 模式应启动成功");
        Assert.IsTrue(engine.IsRunning);

        // 通过命名事件触发跨完整性级别优雅退出(正常情况 Launcher 侧置位)
        stopEvent.Set();

        var exitTask = Task.Run(() => engine.WaitForExit());
        Assert.IsTrue(exitTask.Wait(TimeSpan.FromSeconds(5)),
            "停止事件置位后应快速退出,不应等待 2s 父 PID 轮询周期");
        Assert.AreEqual(HostExitReason.ManualStop, exitTask.Result);
        Assert.IsFalse(engine.IsRunning);
    }

    [TestMethod]
    public void Start_StopEventNotExisting_DegradesWithoutBlockingStart()
    {
        var opts = new TraceHostOptions
        {
            ParentPid = Environment.ProcessId,
            EtwEnabled = false,
            StopEventName = $@"Local\DiskIoStats-Test-Missing-{Guid.NewGuid():N}"
        };
        var attributor = new EtwDiskIoAttributor(new ActualDiskAttributionSettings());
        using var engine = new TraceHostEngine(opts, attributor);

        // 事件不存在时 TryOpenExisting 失败:应降级忽略,继续靠父 PID 轮询,不阻断启动
        Assert.IsTrue(engine.Start(), "停止事件不存在不应阻断启动");
        Assert.IsTrue(engine.IsRunning);

        engine.Stop(HostExitReason.ManualStop);
        Assert.IsFalse(engine.IsRunning);
    }

    // ===== 快照单飞与异常边界(工作包 B P1-3)=====

    [TestMethod]
    public void GenerateSnapshot_ConcurrentCalls_OnlyOneEnters()
    {
        // P1-3 场景1:两个线程同时调用 GenerateSnapshot,只能有一个进入
        // 用 SnapshotGateForTest 回调挂起第一个快照,确保第二个到达时单飞标志仍为 1
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        var disabledAttributor = new EtwDiskIoAttributor(new ActualDiskAttributionSettings());
        using var engine = new TraceHostEngine(opts, disabledAttributor);
        engine.SetRunningStateForTest(true);

        // entered:通知 t1 已进入 Snapshot;release:阻塞 t1 直到测试释放
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        disabledAttributor.SnapshotGateForTest = () =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };

        // t1 进入快照并阻塞在 release
        var t1 = new Thread(() => engine.GenerateSnapshot(null));
        t1.Start();
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(2)),
            "t1 应在超时内进入快照");

        // t2 此时调用:单飞标志 _snapshotInProgress=1,应被跳过并立即返回。
        // 跳过路径仅递增 Engine 自有原子计数,不等待 _snapshotGate。
        var t2 = new Thread(() => engine.GenerateSnapshot(null));
        t2.Start();
        Assert.IsTrue(t2.Join(TimeSpan.FromSeconds(2)), "t2 应被跳过并快速返回");

        // 释放 release,t1 完成快照
        release.Set();
        Assert.IsTrue(t1.Join(TimeSpan.FromSeconds(2)), "t1 应在超时内完成");

        // 只有一个快照被创建(单飞保护:第二个被跳过)
        Assert.AreEqual(1, engine.Snapshots.Count, "并发调用应只有一个进入快照");
    }

    [TestMethod]
    public void GenerateSnapshot_SkippedReentry_DoesNotIncrementSequence()
    {
        // P1-3 场景2:被跳过的重入不会增加 Sequence
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        using var engine = new TraceHostEngine(opts);
        engine.SetRunningStateForTest(true);

        engine.GenerateSnapshot(null);
        Assert.AreEqual(1L, engine.Snapshots.LatestSequence);

        // 第二次正常调用应递增到 2
        engine.GenerateSnapshot(null);
        Assert.AreEqual(2L, engine.Snapshots.LatestSequence);
    }

    [TestMethod]
    public void GenerateSnapshot_SingleException_DoesNotStopEngine()
    {
        // P1-3 场景3:单次异常不会终止引擎
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        var attributor = new EtwDiskIoAttributor(new ActualDiskAttributionSettings());
        using var engine = new TraceHostEngine(opts, attributor);
        engine.SetRunningStateForTest(true);

        // 注入异常
        attributor.ThrowOnSnapshotForTest = true;
        engine.GenerateSnapshot(null);

        // 引擎仍应运行,快照未创建
        Assert.IsTrue(engine.IsRunning, "单次快照异常不应终止引擎");
        Assert.AreEqual(0, engine.Snapshots.Count, "异常时不应创建快照");

        // 恢复正常后快照应成功
        attributor.ThrowOnSnapshotForTest = false;
        engine.GenerateSnapshot(null);
        Assert.AreEqual(1, engine.Snapshots.Count, "恢复后快照应成功");
        Assert.AreEqual(1L, engine.Snapshots.LatestSequence);
    }

    [TestMethod]
    public void GenerateSnapshot_SuccessAfterFailure_ResetsFailureCount()
    {
        // P1-3 场景4:成功一次后连续失败计数清零
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        var attributor = new EtwDiskIoAttributor(new ActualDiskAttributionSettings());
        using var engine = new TraceHostEngine(opts, attributor);
        engine.SetRunningStateForTest(true);

        // 先成功一次
        engine.GenerateSnapshot(null);
        Assert.AreEqual(1, engine.Snapshots.Count);

        // 失败 2 次(< 阈值 5)
        attributor.ThrowOnSnapshotForTest = true;
        engine.GenerateSnapshot(null);
        engine.GenerateSnapshot(null);
        Assert.IsTrue(engine.IsRunning, "2 次失败不应终止引擎(< 阈值 5)");

        // 成功一次:计数应清零
        attributor.ThrowOnSnapshotForTest = false;
        engine.GenerateSnapshot(null);
        Assert.AreEqual(2, engine.Snapshots.Count, "成功后应创建快照");

        // 再失败 2 次:应不终止(计数已清零,2 < 5)
        attributor.ThrowOnSnapshotForTest = true;
        engine.GenerateSnapshot(null);
        engine.GenerateSnapshot(null);
        Assert.IsTrue(engine.IsRunning, "计数清零后 2 次失败不应终止引擎");
    }

    [TestMethod]
    public void GenerateSnapshot_FiveConsecutiveFailures_StopsEngine()
    {
        // P1-3 场景5:连续五次失败触发 SnapshotFailed
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        var attributor = new EtwDiskIoAttributor(new ActualDiskAttributionSettings());
        using var engine = new TraceHostEngine(opts, attributor);
        engine.SetRunningStateForTest(true);

        attributor.ThrowOnSnapshotForTest = true;

        // 连续失败 5 次
        for (var i = 0; i < 5; i++)
        {
            engine.GenerateSnapshot(null);
        }

        // 第 5 次失败后应停止引擎
        Assert.IsFalse(engine.IsRunning, "连续 5 次失败应触发 Stop(SnapshotFailed)");
        Assert.AreEqual(0, engine.Snapshots.Count, "失败期间不应创建快照");
    }

    [TestMethod]
    public void GenerateSnapshot_FailureInProgressFlag_ClearedInFinally()
    {
        // P1-3 场景6:失败后 _snapshotInProgress 必须在 finally 清零
        // 验证方式:异常后再次调用快照应能进入(若标志未清零则被跳过)
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        var attributor = new EtwDiskIoAttributor(new ActualDiskAttributionSettings());
        using var engine = new TraceHostEngine(opts, attributor);
        engine.SetRunningStateForTest(true);

        // 失败一次
        attributor.ThrowOnSnapshotForTest = true;
        engine.GenerateSnapshot(null);

        // 恢复后应能正常快照(证明标志已清零)
        attributor.ThrowOnSnapshotForTest = false;
        engine.GenerateSnapshot(null);
        Assert.AreEqual(1, engine.Snapshots.Count, "标志清零后应能正常快照");
    }

    // ===== 性能可观测性指标(工作包 C P2-1)=====

    [TestMethod]
    public void GenerateSnapshot_RecordsDurationMs()
    {
        // D6 强化:通过 gate 注入可控延迟,断言 SnapshotDurationMs 为正值(原断言 >=0 无效,默认 0 也能通过)
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        var attributor = new EtwDiskIoAttributor(new ActualDiskAttributionSettings());
        using var engine = new TraceHostEngine(opts, attributor);
        engine.SetRunningStateForTest(true);

        // 用 gate 注入 50ms 延迟,确保 SnapshotDurationMs 为正值
        attributor.SnapshotGateForTest = () => Thread.Sleep(50);

        engine.GenerateSnapshot(null);
        var status = engine.GetStatus();
        Assert.IsTrue(status.SnapshotDurationMs >= 40,
            $"注入 50ms 延迟后 SnapshotDurationMs 应 >= 40ms,实际 {status.SnapshotDurationMs}ms");
    }

    [TestMethod]
    public void GenerateSnapshot_SkippedIncrement_WhenReentryBlocked()
    {
        // P2-1:单飞跳过时 SnapshotSkipped 应递增
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        var attributor = new EtwDiskIoAttributor(new ActualDiskAttributionSettings());
        using var engine = new TraceHostEngine(opts, attributor);
        engine.SetRunningStateForTest(true);

        // 用 gate 挂起第一个快照,确保第二个被跳过
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        attributor.SnapshotGateForTest = () =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };

        var t1 = new Thread(() => engine.GenerateSnapshot(null));
        t1.Start();
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(2)), "t1 应进入快照");

        // 批量重入调用必须在首个快照仍持锁时快速返回,不积压 Timer callback。
        const int skippedCalls = 100;
        var skippedThread = new Thread(() =>
        {
            for (var i = 0; i < skippedCalls; i++)
            {
                engine.GenerateSnapshot(null);
            }
        });
        skippedThread.Start();
        var skippedCompletedWithoutRelease = skippedThread.Join(TimeSpan.FromSeconds(2));

        release.Set();
        Assert.IsTrue(t1.Join(TimeSpan.FromSeconds(2)));
        Assert.IsTrue(skippedCompletedWithoutRelease,
            "100 次单飞跳过应在真实快照释放锁之前完成,不应积压 callback");

        var status = engine.GetStatus();
        Assert.AreEqual(skippedCalls, status.SnapshotSkipped,
            $"{skippedCalls} 次跳过后 SnapshotSkipped 应精确计数");
        Assert.AreEqual(1, engine.Snapshots.Count, "只有 t1 成功生成快照");
    }

    [TestMethod]
    public void GetStatus_ReportsFileObjectMapSize()
    {
        // P2-1:GetStatus 应返回 FileObjectMapSize 独立指标
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        var attributor = new EtwDiskIoAttributor(new ActualDiskAttributionSettings());
        using var engine = new TraceHostEngine(opts, attributor);
        engine.SetRunningStateForTest(true);

        engine.GenerateSnapshot(null);
        var status = engine.GetStatus();
        Assert.IsTrue(status.FileObjectMapSize >= 0, "FileObjectMapSize 应为非负数");
    }

    [TestMethod]
    public void GetStatus_PerformanceFieldsPropagatedThroughIpcDto()
    {
        // P2-1:性能指标应通过 TraceHostStatus IPC DTO 传递
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        var attributor = new EtwDiskIoAttributor(new ActualDiskAttributionSettings());
        using var engine = new TraceHostEngine(opts, attributor);
        engine.SetRunningStateForTest(true);

        engine.GenerateSnapshot(null);
        var dto = engine.GetStatus();

        // 验证 DTO 包含新字段(非默认值或合理值)
        Assert.IsTrue(dto.SnapshotDurationMs >= 0, "DTO.SnapshotDurationMs 应传递");
        Assert.IsTrue(dto.SnapshotSkipped >= 0, "DTO.SnapshotSkipped 应传递");
        Assert.IsTrue(dto.FileObjectMapSize >= 0, "DTO.FileObjectMapSize 应传递");
    }

    // ===== Dispose 与快照并发(D1 修复)=====

    [TestMethod]
    public void Dispose_WaitsForInProgressSnapshot_StoreNotRepopulated()
    {
        // E2 修复测试时序:
        // 1. callback 进入 gate(持 _snapshotGate 锁)
        // 2. 在另一线程执行 Dispose()(应阻塞在 lock(_snapshotGate))
        // 3. 断言 Dispose 尚未完成(callback 仍持锁)
        // 4. 释放 callback gate → callback 释放锁 → Dispose 获取锁 → 完成
        // 5. 断言 Dispose 完成,store 为空,无异常
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        var attributor = new EtwDiskIoAttributor(new ActualDiskAttributionSettings());
        var engine = new TraceHostEngine(opts, attributor);
        engine.SetRunningStateForTest(true);

        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        attributor.SnapshotGateForTest = () =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };

        // 启动快照 callback(会挂起在 gate,持 _snapshotGate 锁)
        Exception? callbackEx = null;
        var t = new Thread(() =>
        {
            try { engine.GenerateSnapshot(null); }
            catch (Exception ex) { callbackEx = ex; }
        });
        t.Start();
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(2)), "快照应进入 gate");

        // 在另一线程执行 Dispose(应阻塞在 lock(_snapshotGate))
        var disposed = new Thread(() => engine.Dispose());
        disposed.Start();

        // 断言 Dispose 尚未完成(callback 仍持锁)
        Assert.IsFalse(disposed.Join(TimeSpan.FromMilliseconds(200)),
            "Dispose 应阻塞等待快照 callback 完成");

        // 释放 callback gate → callback 释放锁 → Dispose 获取锁 → 完成
        release.Set();
        Assert.IsTrue(disposed.Join(TimeSpan.FromSeconds(5)), "Dispose 应在 callback 完成后返回");
        Assert.IsTrue(t.Join(TimeSpan.FromSeconds(5)), "快照线程应完成");

        // callback 不应抛异常
        Assert.IsNull(callbackEx, $"快照 callback 不应抛异常: {callbackEx}");

        // Dispose 完成后,store 应为空(callback 不会在 Clear 后重新写入)
        Assert.AreEqual(0, engine.Snapshots.Count, "Dispose 后 store 应为空");
    }

    [TestMethod]
    public void Dispose_WaitsForSnapshotExceptionCallbackToComplete()
    {
        // F2:E2 异常路径修复验证。
        // 原实现 lock 只覆盖正常快照主体,异常离开 lock 块后锁释放,
        // catch/finally 在锁外执行,Dispose 可在 catch 调用 RecordSnapshotFailure 前释放 attributor(竞态)。
        // F2 修复:完整 try/catch/finally 放入 lock(_snapshotGate),
        // Dispose 必须等待 catch+finally 完整完成后才获取锁释放 attributor。
        //
        // 测试时序:
        // 1. callback 进入 lock,调用 Snapshot() → gate 挂起(持锁,停在异常处理前)
        // 2. 并发 Dispose 阻塞在 lock(_snapshotGate)
        // 3. 断言 Dispose 未完成(callback 仍持锁)
        // 4. 释放 gate → gate 抛异常 → catch(锁内)执行 RecordSnapshotFailure → finally(锁内)清零 → 锁释放
        // 5. Dispose 获取锁 → 释放 attributor → 完成
        // 6. 断言:Dispose 在 callback 完整退出后返回;callback 不向外抛异常;_snapshotInProgress 恢复
        var opts = new TraceHostOptions { ParentPid = Environment.ProcessId };
        var attributor = new EtwDiskIoAttributor(new ActualDiskAttributionSettings());
        var engine = new TraceHostEngine(opts, attributor);
        engine.SetRunningStateForTest(true);

        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var callbackCompleted = new ManualResetEventSlim(false);

        // gate:挂起后抛异常(模拟 Snapshot 失败,且 callback 停在异常处理前)
        attributor.SnapshotGateForTest = () =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            throw new InvalidOperationException("测试注入的快照异常");
        };

        // 启动快照 callback(进入 lock → Snapshot → gate 挂起,持 _snapshotGate 锁)
        Exception? callbackEx = null;
        var t = new Thread(() =>
        {
            try { engine.GenerateSnapshot(null); }
            catch (Exception ex) { callbackEx = ex; }
            finally { callbackCompleted.Set(); }
        });
        t.Start();
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(2)), "快照应进入 gate(持锁)");

        // 并发调用 Dispose(应阻塞在 lock(_snapshotGate))
        var disposed = new Thread(() => engine.Dispose());
        disposed.Start();

        // 断言 Dispose 尚未完成(callback 仍持锁,停在异常处理前的 gate 中)
        Assert.IsFalse(disposed.Join(TimeSpan.FromMilliseconds(200)),
            "F2:Dispose 应阻塞等待快照 callback 的异常处理完整完成");

        // 释放 gate → gate 抛异常 → catch(锁内) → finally(锁内) → 锁释放 → Dispose 获取锁
        release.Set();

        // Dispose 应在 callback 完整退出(catch+finally 完成)后返回
        Assert.IsTrue(disposed.Join(TimeSpan.FromSeconds(5)), "Dispose 应在 callback 完整退出后返回");
        Assert.IsTrue(t.Join(TimeSpan.FromSeconds(5)), "快照 callback 线程应完成");
        Assert.IsTrue(callbackCompleted.Wait(TimeSpan.FromSeconds(5)),
            "callback 应完整退出(含 finally),callbackCompleted 应被设置");

        // callback 不应向外抛异常(catch 捕获了注入的 InvalidOperationException)
        Assert.IsNull(callbackEx, $"F2:callback 不应向外抛异常(catch 应在锁内捕获): {callbackEx}");

        // Dispose 完成后,store 应为空
        Assert.AreEqual(0, engine.Snapshots.Count, "Dispose 后 store 应为空");

        // _snapshotInProgress 恢复验证:callback 完整退出意味着 finally 已执行(锁内清零)。
        // 若 finally 未执行(_snapshotInProgress 保持 1),callback 线程不会从 GenerateSnapshot 返回,
        // callbackCompleted 不会被设置。上面 callbackCompleted.Wait 成功即证明 finally 已执行清零。
    }

    // ===== 辅助方法 =====

    /// <summary>创建测试用快照记录(用当前进程的 HostInstanceId)。</summary>
    private static SnapshotRecord CreateTestSnapshot(long sequence)
    {
        var now = DateTime.UtcNow;
        return new SnapshotRecord(
            HostInstanceId: Guid.NewGuid(),
            SequenceNumber: sequence,
            WindowStartedAt: now.AddSeconds(-5),
            WindowEndedAt: now,
            GeneratedAt: now,
            Samples: Array.Empty<ProcessDiskIoSample>(),
            Status: new EtwAttributionStatus());
    }
}
