using System.Text.RegularExpressions;
using DiskIoStats.Ipc;

namespace DiskIoStats.Tests;

/// <summary>
/// WP-G TraceHostLauncher 单元测试。
///
/// 覆盖 ADR §六 + 文档 §12.3:
/// - 构造:ParentPid/PipeName/Nonce 字段设置与格式
/// - 管道名格式:\\.\pipe\DiskIoStats-TraceHost-{WpfPid}-{nonce}(ADR §六)
/// - nonce 格式:32 位十六进制(Guid N 格式)
/// - Start 不存在路径返回 false(不触发真实 UAC)
/// - IsHostRunning/Stop/Dispose 在未启动状态下的安全行为
///
/// 不覆盖(无法自动化):
/// - 真实 UAC 提权启动 TraceHost.exe(需交互式 UAC 确认)
/// - 真实进程生命周期管理(Kill entireProcessTree)
/// 这些路径由管理员手动集成测试覆盖(文档 §12.3)。
/// </summary>
[TestClass]
public sealed class TraceHostLauncherTests
{
    // ===== 构造:字段设置 =====

    [TestMethod]
    public void Constructor_SetsParentPid()
    {
        var pid = 12345;
        var launcher = new TraceHostLauncher(pid);

        Assert.AreEqual(pid, launcher.ParentPid);
    }

    [TestMethod]
    public void Constructor_GeneratesNonce()
    {
        var launcher = new TraceHostLauncher(12345);

        Assert.IsFalse(string.IsNullOrEmpty(launcher.Nonce), "Nonce 不应为空");
    }

    [TestMethod]
    public void Constructor_GeneratesPipeName()
    {
        var launcher = new TraceHostLauncher(12345);

        Assert.IsFalse(string.IsNullOrEmpty(launcher.PipeName), "PipeName 不应为空");
    }

    // ===== 管道名格式(ADR §六) =====

    [TestMethod]
    public void Constructor_PipeNameFollowsAdrFormat()
    {
        var pid = 67890;
        var launcher = new TraceHostLauncher(pid);

        // ADR §六:管道名格式 \\.\pipe\DiskIoStats-TraceHost-{WpfPid}-{nonce}
        var expectedPrefix = $@"\\.\pipe\DiskIoStats-TraceHost-{pid}-";
        Assert.IsTrue(launcher.PipeName.StartsWith(expectedPrefix, StringComparison.Ordinal),
            $"PipeName 应以 '{expectedPrefix}' 开头,实际:{launcher.PipeName}");
        Assert.IsTrue(launcher.PipeName.EndsWith(launcher.Nonce, StringComparison.Ordinal),
            $"PipeName 应以 nonce 结尾,实际:{launcher.PipeName}, nonce:{launcher.Nonce}");
    }

    [TestMethod]
    public void Constructor_PipeNameContainsPidAndNonce()
    {
        var pid = 11111;
        var launcher = new TraceHostLauncher(pid);

        // 完整格式校验:前缀 + pid + nonce
        var expected = $@"\\.\pipe\DiskIoStats-TraceHost-{pid}-{launcher.Nonce}";
        Assert.AreEqual(expected, launcher.PipeName, "PipeName 应严格匹配 ADR 格式");
    }

    // ===== nonce 格式(32 位十六进制) =====

    [TestMethod]
    public void Constructor_NonceIs32CharHexString()
    {
        var launcher = new TraceHostLauncher(12345);

        // Guid.ToString("N") 产生 32 位十六进制(无连字符)
        Assert.AreEqual(32, launcher.Nonce.Length,
            $"Nonce 应为 32 位,实际:{launcher.Nonce.Length} 位");
        Assert.IsTrue(Regex.IsMatch(launcher.Nonce, @"^[0-9a-f]{32}$"),
            $"Nonce 应为 32 位小写十六进制,实际:{launcher.Nonce}");
    }

    [TestMethod]
    public void Constructor_MultipleInstances_GenerateDifferentNonces()
    {
        // 多个 launcher 实例的 nonce 应不同(唯一性 + 不可猜测)
        var nonces = new HashSet<string>();
        for (var i = 0; i < 10; i++)
        {
            var launcher = new TraceHostLauncher(12345);
            Assert.IsTrue(nonces.Add(launcher.Nonce), $"第 {i} 个实例的 nonce 与之前重复:{launcher.Nonce}");
        }
    }

    [TestMethod]
    public void Constructor_DifferentPids_GenerateDifferentPipeNames()
    {
        var launcher1 = new TraceHostLauncher(11111);
        var launcher2 = new TraceHostLauncher(22222);

        Assert.AreNotEqual(launcher1.PipeName, launcher2.PipeName,
            "不同 PID 的 PipeName 应不同(避免多实例冲突)");
    }

    // ===== Start 错误路径(不触发真实 UAC) =====

    [TestMethod]
    public void Start_NonExistentPath_ReturnsFalseAndSetsLastError()
    {
        var launcher = new TraceHostLauncher(12345);

        // 传入明确不存在的路径,避免触发 FindTraceHostPath(可能找到测试环境的 TraceHost.exe)
        var ok = launcher.Start(traceHostPath: @"Z:\nonexistent\DiskIoStats.TraceHost.exe");

        Assert.IsFalse(ok, "不存在路径应启动失败");
        Assert.IsNotNull(launcher.LastError, "LastError 应被设置");
        Assert.IsFalse(launcher.IsHostRunning, "失败后 IsHostRunning 应为 false");
    }

    [TestMethod]
    public void Start_EmptyPath_ReturnsFalseAndSetsLastError()
    {
        var launcher = new TraceHostLauncher(12345);

        // 传入空路径,File.Exists 返回 false
        var ok = launcher.Start(traceHostPath: "");

        Assert.IsFalse(ok);
        Assert.IsNotNull(launcher.LastError);
    }

    // ===== 未启动状态下的安全行为 =====

    [TestMethod]
    public void IsHostRunning_WhenNotStarted_ReturnsFalse()
    {
        var launcher = new TraceHostLauncher(12345);

        Assert.IsFalse(launcher.IsHostRunning, "未启动时 IsHostRunning 应为 false");
    }

    [TestMethod]
    public void Stop_WhenNotStarted_IsNoOp()
    {
        var launcher = new TraceHostLauncher(12345);

        // 未启动 Stop 不应抛异常
        launcher.Stop();
        launcher.Stop();  // 重复 Stop 安全

        Assert.IsFalse(launcher.IsHostRunning);
    }

    [TestMethod]
    public void Dispose_WhenNotStarted_DoesNotThrow()
    {
        var launcher = new TraceHostLauncher(12345);

        launcher.Dispose();  // 未启动 Dispose 不应抛异常
    }

    [TestMethod]
    public void Dispose_CalledMultipleTimes_IsSafe()
    {
        var launcher = new TraceHostLauncher(12345);

        launcher.Dispose();
        launcher.Dispose();  // 重复 Dispose 安全
        launcher.Dispose();
    }

    // ===== LastError 初始状态 =====

    [TestMethod]
    public void LastError_InitiallyNull()
    {
        var launcher = new TraceHostLauncher(12345);

        Assert.IsNull(launcher.LastError, "初始 LastError 应为 null");
    }

    [TestMethod]
    public void FindTraceHostPath_SameDirectory_Wins()
    {
        var dir = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", "th-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var exe = Path.Combine(dir, "DiskIoStats.TraceHost.exe");
            File.WriteAllText(exe, "stub");
            Assert.AreEqual(exe, TraceHostLauncher.FindTraceHostPath(dir));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void FindTraceHostPath_DeployedFolder_DoesNotWalkToPlantedSrcTree()
    {
        var root = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", "desk-" + Guid.NewGuid().ToString("N"));
        var planted = Path.Combine(root, "src", "DiskIoStats.TraceHost", "bin", "Release", "net8.0-windows");
        Directory.CreateDirectory(planted);
        try
        {
            File.WriteAllText(Path.Combine(planted, "DiskIoStats.TraceHost.exe"), "planted");
            Assert.IsNull(TraceHostLauncher.FindTraceHostPath(root),
                "非构建输出目录不得向父目录搜索 TraceHost,避免 UAC 提权执行植入文件");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void FindTraceHostPath_BuildOutput_WalksToSiblingTraceHostBin()
    {
        var repo = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", "repo-" + Guid.NewGuid().ToString("N"));
        var wpfOut = Path.Combine(repo, "src", "DiskIoStats", "bin", "Release", "net8.0-windows");
        var hostOut = Path.Combine(repo, "src", "DiskIoStats.TraceHost", "bin", "Release", "net8.0-windows");
        Directory.CreateDirectory(wpfOut);
        Directory.CreateDirectory(hostOut);
        try
        {
            var exe = Path.Combine(hostOut, "DiskIoStats.TraceHost.exe");
            File.WriteAllText(exe, "dev");
            Assert.AreEqual(exe, TraceHostLauncher.FindTraceHostPath(wpfOut));
        }
        finally
        {
            try { Directory.Delete(repo, recursive: true); } catch { }
        }
    }
}
