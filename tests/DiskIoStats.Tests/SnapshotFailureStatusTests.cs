using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Config;
using DiskIoStats.History;
using DiskIoStats.Ipc;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

/// <summary>
/// #9 回归测试:区分"快照请求成功但无新数据"与"快照请求失败"。
///
/// 根因:RefreshActualDiskAttributionAsync 中,GetSnapshotsAsync 失败时返回空列表 + 设置 LastError,
/// 但代码仅用 `if (snapshots.Count == 0)` 判断"无新数据",随后调用 GetStatusAsync 并用其结果
/// 覆盖 ActualDiskAttributionStatusText。这导致:
/// (a) 快照请求失败(网络/TraceHost 内部错误)的真实错误信息被随后的 GetStatus 成功结果覆盖;
/// (b) 用户看到的"状态正常"掩盖了实际的采集故障。
///
/// 修复方向:GetSnapshotsAsync 失败时(snapshots 为空 且 LastError 非空),不应进入"无新数据"分支,
/// 而应将 LastError 写入状态文本,且不被后续 GetStatus 的成功结果覆盖。
///
/// 本测试用注入的 IIpcClient 替身精确控制 GetSnapshotsAsync/GetStatusAsync 的返回值与 LastError,
/// 验证修复后状态文本反映快照失败而非被 GetStatus 覆盖。
/// </summary>
[TestClass]
public sealed class SnapshotFailureStatusTests
{
    /// <summary>
    /// 场景:GetSnapshotsAsync 失败(返回空列表 + 设置 LastError="快照管道中断"),
    /// GetStatusAsync 随后成功(返回健康状态,ETW Running)。
    ///
    /// 修复前(预期失败):状态文本被 GetStatus 的"运行中..."覆盖,LastError 被丢弃。
    /// 修复后(预期通过):状态文本包含快照失败信息(LastError),不被 GetStatus 覆盖。
    /// </summary>
    [TestMethod]
    public async Task RefreshActualDiskAttributionAsync_SnapshotFailureNotOverwrittenByGetStatus()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });

            var snapshotError = "快照管道中断(测试模拟)";
            var fakeClient = new FakeIpcClient
            {
                IsConnectedValue = true,
                // 快照请求"失败":返回空列表 + 设置非空 LastError
                GetSnapshotsResult = Array.Empty<SnapshotRecord>(),
                GetSnapshotsLastError = snapshotError,
                // 状态请求随后"成功":返回健康状态
                GetStatusResult = new TraceHostStatus
                {
                    EtwState = EtwAttributionState.Running,
                    ErrorMessage = null,
                    Coverage = CoverageState.Full,
                    EventsProcessed = 100,
                    MappingHits = 80,
                    UnmappedEvents = 20,
                    FileNameEvents = 50,
                    ResolvedNameEvents = 40,
                    UnresolvedNames = 10,
                    FileKeyMapSize = 1000,
                    FileObjectMapSize = 500,
                    EventsLost = 0,
                    MappingsEvicted = 0,
                    StopFailures = 0,
                    SnapshotDurationMs = 5,
                    SnapshotSkipped = 0,
                    HostInstanceId = Guid.NewGuid(),
                    ServiceStartedAt = DateTime.UtcNow,
                },
                GetStatusLastError = null,  // GetStatus 成功
            };
            viewModel.SetIpcClientForTesting(fakeClient, hostRunning: true);

            await viewModel.RefreshActualDiskAttributionAsync();

            // 核心断言:状态文本应包含快照失败信息,而非被 GetStatus 的"运行中..."覆盖
            StringAssert.Contains(viewModel.ActualDiskAttributionStatusText, snapshotError,
                $"快照请求失败后,状态文本应包含 LastError('{snapshotError}')," +
                $"实际:'{viewModel.ActualDiskAttributionStatusText}'(可能被 GetStatus 成功结果覆盖)");

            // 补充断言:不应显示"运行中"健康状态(那是 GetStatus 的覆盖结果)
            // 注意:此断言可能因 FormatTraceHostStatus 文本变化而脆弱,仅作为辅助验证。
            Assert.IsFalse(
                viewModel.ActualDiskAttributionStatusText.Contains("运行中") &&
                !viewModel.ActualDiskAttributionStatusText.Contains(snapshotError),
                "状态文本不应仅显示健康'运行中'而掩盖快照失败");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 场景:GetSnapshotsAsync 成功返回空列表(TraceHost 采样间隔未到,无新快照)+ LastError 为 null,
    /// GetStatusAsync 成功返回健康状态。
    ///
    /// 修复后(预期通过):这是真正的"无新数据"场景,状态文本应正常显示 GetStatus 的健康状态,
    /// 不应误判为"失败"。
    ///
    /// 此测试确保修复不会把"真正无新数据"误判为失败(避免回归)。
    /// </summary>
    [TestMethod]
    public async Task RefreshActualDiskAttributionAsync_NoNewDataShowsHealthyStatus()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });

            var fakeClient = new FakeIpcClient
            {
                IsConnectedValue = true,
                // 快照请求"成功但无新数据":空列表 + LastError 为 null
                GetSnapshotsResult = Array.Empty<SnapshotRecord>(),
                GetSnapshotsLastError = null,
                // 状态请求成功
                GetStatusResult = new TraceHostStatus
                {
                    EtwState = EtwAttributionState.Running,
                    ErrorMessage = null,
                    Coverage = CoverageState.Full,
                    EventsProcessed = 100,
                    MappingHits = 80,
                    UnmappedEvents = 20,
                    FileNameEvents = 50,
                    ResolvedNameEvents = 40,
                    UnresolvedNames = 10,
                    FileKeyMapSize = 1000,
                    FileObjectMapSize = 500,
                    EventsLost = 0,
                    MappingsEvicted = 0,
                    StopFailures = 0,
                    SnapshotDurationMs = 5,
                    SnapshotSkipped = 0,
                    HostInstanceId = Guid.NewGuid(),
                    ServiceStartedAt = DateTime.UtcNow,
                },
                GetStatusLastError = null,
            };
            viewModel.SetIpcClientForTesting(fakeClient, hostRunning: true);

            await viewModel.RefreshActualDiskAttributionAsync();

            // 真正无新数据:应显示健康状态(运行中),不应显示错误
            StringAssert.Contains(viewModel.ActualDiskAttributionStatusText, "运行中",
                $"真正无新数据(LastError=null)时,状态文本应显示健康状态,实际:'{viewModel.ActualDiskAttributionStatusText}'");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task RefreshActualDiskAttributionAsync_HostRestart_EmptyIncremental_ResetsCursorAndRefetches()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });

            var host1 = Guid.NewGuid();
            var host2 = Guid.NewGuid();
            var now = DateTime.UtcNow;
            var oldSnap = new SnapshotRecord(
                host1, 80, now.AddSeconds(-5), now, now,
                Array.Empty<ProcessDiskIoSample>(), new EtwAttributionStatus());
            var newSnap = new SnapshotRecord(
                host2, 1, now.AddSeconds(-5), now, now,
                Array.Empty<ProcessDiskIoSample>(), new EtwAttributionStatus());

            var fakeClient = new FakeIpcClient
            {
                IsConnectedValue = true,
                GetStatusResult = new TraceHostStatus
                {
                    EtwState = EtwAttributionState.Running,
                    HostInstanceId = host1,
                    ServiceStartedAt = DateTime.UtcNow
                }
            };
            fakeClient.GetSnapshotsHandler = after => after < 80
                ? new[] { oldSnap }
                : Array.Empty<SnapshotRecord>();
            viewModel.SetIpcClientForTesting(fakeClient, hostRunning: true);

            await viewModel.RefreshActualDiskAttributionAsync();
            Assert.AreEqual(80L, GetPrivateLong(viewModel, "_lastSequenceNumber"));

            fakeClient.GetStatusResult = new TraceHostStatus
            {
                EtwState = EtwAttributionState.Running,
                HostInstanceId = host2,
                ServiceStartedAt = DateTime.UtcNow
            };
            fakeClient.GetSnapshotsHandler = after => after == 0
                ? new[] { newSnap }
                : Array.Empty<SnapshotRecord>();

            await viewModel.RefreshActualDiskAttributionAsync();

            CollectionAssert.Contains(fakeClient.SnapshotAfterSequenceCalls, 0L,
                "HostInstanceId 变化且增量空时应从 0 重拉");
            Assert.AreEqual(1L, GetPrivateLong(viewModel, "_lastSequenceNumber"),
                "重启后游标应落到新宿主最新序号,不能卡在旧序号");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private static long GetPrivateLong(object target, string fieldName)
    {
        var field = target.GetType().GetField(fieldName,
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException($"字段 {fieldName} 不存在");
        return (long)field.GetValue(target)!;
    }
}

/// <summary>
/// IIpcClient 测试替身:精确控制每个方法的返回值和 LastError,供 #9 回归测试模拟竞态。
///
/// 设计要点:
/// - GetSnapshotsAsync/GetStatusAsync 各自独立的 LastError 字段,模拟"快照失败但状态成功"
/// - IsConnectedValue 可配置,模拟连接状态
/// - 实际 LastError 属性在每次调用后设置,符合生产 IpcClient 的语义
/// </summary>
internal sealed class FakeIpcClient : IIpcClient
{
    public bool IsConnectedValue { get; set; } = true;
    public bool IsConnected => IsConnectedValue;

    /// <summary>ConnectAsync 的返回值(默认 true;SMART-only 重连失败测试置 false)。</summary>
    public bool ConnectResult { get; set; } = true;

    public ProtocolInfo? ProtocolInfo { get; set; }
    public string? LastError { get; set; }

    public IReadOnlyList<SnapshotRecord> GetSnapshotsResult { get; set; } = Array.Empty<SnapshotRecord>();
    public Func<long, IReadOnlyList<SnapshotRecord>>? GetSnapshotsHandler { get; set; }
    public List<long> SnapshotAfterSequenceCalls { get; } = new();
    public string? GetSnapshotsLastError { get; set; }
    public TraceHostStatus? GetStatusResult { get; set; }
    public string? GetStatusLastError { get; set; }
    public ProtocolInfo? GetProtocolInfoResult { get; set; }
    public IReadOnlyList<DiskIoStats.Attribution.Contracts.SmartSnapshotRecord> GetSmartSnapshotsResult { get; set; } = Array.Empty<DiskIoStats.Attribution.Contracts.SmartSnapshotRecord>();
    public Func<long, IReadOnlyList<DiskIoStats.Attribution.Contracts.SmartSnapshotRecord>>? GetSmartSnapshotsHandler { get; set; }
    public List<long> SmartSnapshotAfterSequenceCalls { get; } = new();
    public string? GetSmartSnapshotsLastError { get; set; }

    public Task<bool> ConnectAsync(string pipeName, string nonce, int timeoutMs = IpcProtocol.ConnectTimeoutMs)
    {
        LastError = null;
        return Task.FromResult(ConnectResult);
    }

    public Task<TraceHostStatus?> GetStatusAsync(CancellationToken ct = default)
    {
        LastError = GetStatusLastError;
        return Task.FromResult(GetStatusResult);
    }

    public Task<IReadOnlyList<SnapshotRecord>> GetSnapshotsAsync(long afterSequence, CancellationToken ct = default)
    {
        SnapshotAfterSequenceCalls.Add(afterSequence);
        LastError = GetSnapshotsLastError;
        if (GetSnapshotsHandler is not null)
        {
            return Task.FromResult(GetSnapshotsHandler(afterSequence));
        }
        return Task.FromResult(GetSnapshotsResult);
    }

    public Task<IReadOnlyList<DiskIoStats.Attribution.Contracts.SmartSnapshotRecord>> GetSmartSnapshotsAsync(long afterSequence, CancellationToken ct = default)
    {
        SmartSnapshotAfterSequenceCalls.Add(afterSequence);
        LastError = GetSmartSnapshotsLastError;
        if (GetSmartSnapshotsHandler is not null)
        {
            return Task.FromResult(GetSmartSnapshotsHandler(afterSequence));
        }
        return Task.FromResult(GetSmartSnapshotsResult);
    }

    public Task<ProtocolInfo?> GetProtocolInfoAsync(CancellationToken ct = default)
    {
        LastError = null;
        return Task.FromResult(GetProtocolInfoResult);
    }

    public Task<bool> StopAsync(CancellationToken ct = default) => Task.FromResult(true);

    public void Disconnect() { }

    public void Dispose() { }
}
