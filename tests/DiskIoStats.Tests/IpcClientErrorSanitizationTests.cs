using System.IO;
using System.IO.Pipes;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Ipc;
using DiskIoStats.TraceHost;

namespace DiskIoStats.Tests;

/// <summary>
/// WP3 回归测试:IPC 客户端 LastError 安全格式化。
///
/// 修复前:IpcClient 把原始 ex.Message 直接写入 LastError,可能暴露管道名/nonce/测试路径。
/// 修复后(WP3):LastError 使用 IpcClientErrors 安全格式(异常类型名 + HResult),
/// 不含原始 ex.Message;完整异常仅写本地错误日志。
///
/// 测试验证:
/// 1. IpcClientErrors 静态方法不暴露原始 ex.Message。
/// 2. IpcClient 连接失败时 LastError 不包含管道名/nonce。
/// 3. IpcClient 请求失败时 LastError 不含原始消息。
/// </summary>
[TestClass]
public sealed class IpcClientErrorSanitizationTests
{
    private static string UniquePipeName() => $"DiskIoStats-Test-{Guid.NewGuid():N}";
    private static string ValidNonce() => Guid.NewGuid().ToString("N");

    // ========== IpcClientErrors 静态方法格式验证 ==========

    [TestMethod]
    public void ConnectIoFailed_DoesNotContainRawMessage()
    {
        var ex = new IOException("敏感路径 C:\\test\\pipe\\abc123");
        var result = IpcClientErrors.ConnectIoFailed(ex);

        // 不应包含原始 ex.Message
        Assert.IsFalse(result.Contains("敏感路径"),
            $"LastError 不应包含原始 ex.Message。实际:'{result}'");
        Assert.IsFalse(result.Contains("pipe"),
            $"LastError 不应包含管道名称片段。实际:'{result}'");
        Assert.IsFalse(result.Contains("abc123"),
            $"LastError 不应包含 nonce 类似文本。实际:'{result}'");

        // 应包含类型名和 HResult
        Assert.IsTrue(result.Contains("IOException"),
            $"LastError 应包含异常类型名。实际:'{result}'");
        Assert.IsTrue(result.Contains("HResult"),
            $"LastError 应包含 HResult。实际:'{result}'");
    }

    [TestMethod]
    public void ConnectFailed_DoesNotContainRawMessage()
    {
        var ex = new InvalidOperationException("管道名 \\\\.\\pipe\\test-nonce123 冲突");
        var result = IpcClientErrors.ConnectFailed(ex);

        Assert.IsFalse(result.Contains("管道名"),
            $"LastError 不应包含原始消息。实际:'{result}'");
        Assert.IsFalse(result.Contains("pipe"),
            $"LastError 不应包含管道名。实际:'{result}'");
        Assert.IsFalse(result.Contains("nonce123"),
            $"LastError 不应包含 nonce。实际:'{result}'");
        Assert.IsTrue(result.Contains("InvalidOperationException"));
        Assert.IsTrue(result.Contains("HResult"));
    }

    [TestMethod]
    public void HandshakeFailed_DoesNotContainRawMessage()
    {
        var ex = new Exception("nonce mismatch: expected abcdef1234567890abcdef1234567890 but got xyz");
        var result = IpcClientErrors.HandshakeFailed(ex);

        Assert.IsFalse(result.Contains("nonce mismatch"),
            $"LastError 不应包含原始 nonce 值。实际:'{result}'");
        Assert.IsFalse(result.Contains("abcdef"),
            $"LastError 不应包含十六进制 nonce 片段。实际:'{result}'");
        Assert.IsTrue(result.Contains("Exception"));
        Assert.IsTrue(result.Contains("HResult"));
    }

    [TestMethod]
    public void RequestFailed_DoesNotContainRawMessage()
    {
        var ex = new IOException("管道 IO 失败: C:\\Users\\test\\path");
        var result = IpcClientErrors.RequestFailed(ex);

        Assert.IsFalse(result.Contains("C:\\Users"),
            $"LastError 不应包含文件路径。实际:'{result}'");
        Assert.IsFalse(result.Contains("test\\path"),
            $"LastError 不应包含测试路径。实际:'{result}'");
        Assert.IsTrue(result.Contains("IOException"));
    }

    [TestMethod]
    public void TraceHostError_UsesSafeCodeFormat()
    {
        var result = IpcClientErrors.TraceHostError(
            IpcErrorCode.Unauthorized,
            "服务端内部异常: System.IO.IOException: The pipe has been ended.");

        // 只暴露错误码和脱敏消息,不重新格式化服务端消息
        Assert.IsTrue(result.Contains("Unauthorized"),
            $"应包含错误码名称。实际:'{result}'");
        // TraceHost 返回的 Message 由服务端负责脱敏;
        // 客户端仅负责不在自己层追加 raw ex.Message
    }

    // ========== IpcClient 真实错误路径验证 ==========

    /// <summary>
    /// 连接不存在管道时,LastError 不应包含管道名。
    /// </summary>
    [TestMethod]
    public async Task ConnectAsync_ToNonexistentPipe_LastErrorDoesNotContainPipeName()
    {
        var pipeName = UniquePipeName();
        using var client = new IpcClient();

        // 连接明确不存在的管道,短超时
        var ok = await client.ConnectAsync(pipeName, ValidNonce(), timeoutMs: 500);
        Assert.IsFalse(ok, "连接不存在管道应失败");

        var error = client.LastError;
        Assert.IsNotNull(error, "LastError 应被设置");

        // LastError 不应包含管道名(nonce 或 pipeName)
        Assert.IsFalse(error.Contains(pipeName),
            $"LastError 不应包含管道名 '{pipeName}'。实际:'{error}'");
    }

    /// <summary>
    /// 连接不存在管道时,LastError 不应包含 nonce 值。
    /// </summary>
    [TestMethod]
    public async Task ConnectAsync_ToNonexistentPipe_LastErrorDoesNotContainNonce()
    {
        var nonce = ValidNonce();
        using var client = new IpcClient();

        var ok = await client.ConnectAsync(UniquePipeName(), nonce, timeoutMs: 500);
        Assert.IsFalse(ok);

        var error = client.LastError;
        Assert.IsNotNull(error);

        // nonce 是 32 位十六进制,不应出现在 LastError 中
        // 检查 nonce 的前 8 位或全量(只在明显泄露时 fail)
        if (error.Contains(nonce[..8]))
        {
            Assert.Fail($"LastError 不应包含 nonce 片段,实际:'{error}'");
        }
    }

    /// <summary>
    /// 握手失败时,LastError 不应包含原始 nonce 值。
    /// 用错误 nonce 连接正确 nonce 的服务端,验证 LastError 不含任一 nonce。
    /// </summary>
    [TestMethod]
    public async Task ConnectAsync_WrongNonce_LastErrorDoesNotContainNonce()
    {
        var pipeName = UniquePipeName();
        var correctNonce = ValidNonce();
        var wrongNonce = "wrong-nonce-0000000000000000";

        var handler = new FakeHandler();
        using var server = new IpcServer(pipeName, correctNonce, handler);
        server.Start();

        try
        {
            using var client = new IpcClient();
            var ok = await client.ConnectAsync(pipeName, wrongNonce);
            Assert.IsFalse(ok, "错误 nonce 握手应失败");

            var error = client.LastError;
            Assert.IsNotNull(error, "LastError 应被设置");

            // LastError 不应包含任一 nonce 值
            Assert.IsFalse(error.Contains(correctNonce),
                $"LastError 不应包含服务端 nonce。实际:'{error}'");
            Assert.IsFalse(error.Contains(wrongNonce),
                $"LastError 不应包含客户端 nonce。实际:'{error}'");
        }
        finally
        {
            server.Stop();
        }
    }

    /// <summary>
    /// 简单请求处理器,供 nonce 错误测试使用。
    /// </summary>
    private sealed class FakeHandler : IIpcRequestHandler
    {
        public TraceHostStatus GetStatus() => new()
        {
            HostInstanceId = Guid.NewGuid(),
            EtwState = EtwAttributionState.Running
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
}
