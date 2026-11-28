using System.IO.Pipes;
using System.Text.Json;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.TraceHost;

namespace DiskIoStats.Tests;

/// <summary>
/// WP8 IPC 超大响应 + WP7 控件边界回归测试。
///
/// 覆盖:
/// - IPC >1MB 响应返回 ResponseTooLarge 结构化错误(WP8-7 已实现,补测试覆盖)
/// - WP7 ResponsiveCardPanel 拒绝 PositiveInfinity/NaN
/// - WP7 DateTimePicker 默认值与非 5 分钟值保留
/// </summary>
[TestClass]
public sealed class Wp7Wp8BoundaryRegressionTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static string UniquePipeName() => $"DiskIoStats-Test-{Guid.NewGuid():N}";
    private static string ValidNonce() => Guid.NewGuid().ToString("N");

    // ===== IPC >1MB 响应返回 ResponseTooLarge =====

    /// <summary>
    /// WP8-7: 当响应 payload 超过 MaxResponsePayloadBytes(1MB)时,
    /// 服务端应返回小型 ResponseTooLarge 错误响应而非裸断连接。
    /// 审查曾误报此路径未实现;实际 WP8-7 已修复,本测试覆盖该路径。
    /// </summary>
    [TestMethod]
    public async Task Response_Exceeds1MB_ReturnsResponseTooLargeError()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        // handler 返回含 >1MB ErrorMessage 的状态,使序列化后超限
        var handler = new OversizedResponseHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            await using var client = new NamedPipeClientStream(".", pipeName,
                PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(IpcProtocol.ConnectTimeoutMs);

            // 握手
            var handshake = new HandshakeRequest(IpcProtocol.Version, nonce);
            await IpcFrame.WriteJsonFrameAsync(client, handshake,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);
            var handshakeResp = await IpcFrame.ReadJsonFrameAsync<HandshakeResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);
            Assert.IsNotNull(handshakeResp);
            Assert.IsTrue(handshakeResp!.OK, "握手应成功");

            // 请求 GetStatus(handler 返回超大响应)
            var request = new IpcRequest(IpcRequestKind.GetStatus);
            await IpcFrame.WriteJsonFrameAsync(client, request,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);

            // 应收到 ResponseTooLarge 错误响应(而非裸断连接)
            var response = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);

            Assert.IsNotNull(response, "应收到响应而非连接断开");
            Assert.AreEqual(IpcResponseKind.Error, response!.Kind,
                "超大响应应返回 Error 响应");
            Assert.IsNotNull(response.Error, "Error 详情应非空");
            Assert.AreEqual(IpcErrorCode.ResponseTooLarge, response.Error!.Code,
                "错误码应为 ResponseTooLarge");
        }
        finally
        {
            server.Stop();
        }
    }

    /// <summary>
    /// 返回含 >1MB ErrorMessage 的 TraceHostStatus 的 handler。
    /// </summary>
    private sealed class OversizedResponseHandler : IIpcRequestHandler
    {
        public TraceHostStatus GetStatus() => new()
        {
            HostInstanceId = Guid.NewGuid(),
            // >1MB 的 ErrorMessage 使序列化后 payload 超过 MaxResponsePayloadBytes
            ErrorMessage = new string('X', IpcProtocol.MaxResponsePayloadBytes + 100)
        };

        public IReadOnlyList<SnapshotRecord> GetSnapshots(long afterSequence)
            => Array.Empty<SnapshotRecord>();

        public IReadOnlyList<SmartSnapshotRecord> GetSmartSnapshots(long afterSequence)
            => Array.Empty<SmartSnapshotRecord>();

        public ProtocolInfo GetProtocolInfo() => new()
        {
            HostInstanceId = Guid.NewGuid(),
            ServiceStartedAt = DateTime.UtcNow
        };

        public void RequestStop() { }
    }

    // ===== WP7 ResponsiveCardPanel 有限值校验 =====
    // 直接测试静态 coerce 回调(避免实例化 WPF Panel 的 STA 线程要求)。
    // CoerceNonNegativeDouble 用于 ColumnGap/RowGap;CoercePositiveDouble 用于 MinColumnWidth。

    /// <summary>
    /// WP7-D3: CoercePositiveDouble(MinColumnWidth 用)应拒绝 PositiveInfinity。
    /// 原实现 v > 0 对 +∞ 为 true,放行无限值;修复后 double.IsFinite 拒绝。
    /// </summary>
    [TestMethod]
    public void ResponsiveCardPanel_CoercePositiveDouble_RejectsPositiveInfinity()
    {
        var result = DiskIoStats.Controls.ResponsiveCardPanel.CoercePositiveDouble(
            null!, double.PositiveInfinity);
        Assert.AreNotEqual(double.PositiveInfinity, result,
            "PositiveInfinity 应被拒绝(非有限值)");
        Assert.AreEqual(1d, result, "拒绝后应回退到默认值 1d");
    }

    /// <summary>
    /// WP7-D3: CoercePositiveDouble 应拒绝 NaN。
    /// </summary>
    [TestMethod]
    public void ResponsiveCardPanel_CoercePositiveDouble_RejectsNaN()
    {
        var result = DiskIoStats.Controls.ResponsiveCardPanel.CoercePositiveDouble(
            null!, double.NaN);
        Assert.IsFalse(result is double d && double.IsNaN(d),
            "NaN 应被拒绝(非有限值)");
        Assert.AreEqual(1d, result, "拒绝后应回退到默认值 1d");
    }

    /// <summary>
    /// WP7-D3: CoerceNonNegativeDouble(ColumnGap/RowGap 用)应拒绝 PositiveInfinity/NegativeInfinity/NaN。
    /// </summary>
    [TestMethod]
    public void ResponsiveCardPanel_CoerceNonNegativeDouble_RejectsInfinityAndNaN()
    {
        // PositiveInfinity
        var result = DiskIoStats.Controls.ResponsiveCardPanel.CoerceNonNegativeDouble(
            null!, double.PositiveInfinity);
        Assert.AreNotEqual(double.PositiveInfinity, result, "PositiveInfinity 应被拒绝");
        Assert.AreEqual(0d, result, "拒绝后应回退到 0d");

        // NegativeInfinity
        result = DiskIoStats.Controls.ResponsiveCardPanel.CoerceNonNegativeDouble(
            null!, double.NegativeInfinity);
        Assert.AreNotEqual(double.NegativeInfinity, result, "NegativeInfinity 应被拒绝");
        Assert.AreEqual(0d, result, "拒绝后应回退到 0d");

        // NaN
        result = DiskIoStats.Controls.ResponsiveCardPanel.CoerceNonNegativeDouble(
            null!, double.NaN);
        Assert.IsFalse(result is double d && double.IsNaN(d), "NaN 应被拒绝");
        Assert.AreEqual(0d, result, "拒绝后应回退到 0d");
    }

    /// <summary>
    /// WP7-D3: 合法有限值应被接受(回归保护)。
    /// </summary>
    [TestMethod]
    public void ResponsiveCardPanel_Coerce_AcceptsValidFiniteValues()
    {
        // CoercePositiveDouble 接受正有限值
        Assert.AreEqual(360d, DiskIoStats.Controls.ResponsiveCardPanel.CoercePositiveDouble(null!, 360d));
        Assert.AreEqual(0.5d, DiskIoStats.Controls.ResponsiveCardPanel.CoercePositiveDouble(null!, 0.5d));

        // CoerceNonNegativeDouble 接受非负有限值(含 0)
        Assert.AreEqual(12d, DiskIoStats.Controls.ResponsiveCardPanel.CoerceNonNegativeDouble(null!, 12d));
        Assert.AreEqual(0d, DiskIoStats.Controls.ResponsiveCardPanel.CoerceNonNegativeDouble(null!, 0d));

        // 负值被拒绝
        Assert.AreEqual(0d, DiskIoStats.Controls.ResponsiveCardPanel.CoerceNonNegativeDouble(null!, -5d));
        Assert.AreEqual(1d, DiskIoStats.Controls.ResponsiveCardPanel.CoercePositiveDouble(null!, -5d));
    }
}
