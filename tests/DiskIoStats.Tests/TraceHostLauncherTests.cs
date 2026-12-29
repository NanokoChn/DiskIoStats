using System.Text.RegularExpressions;
using DiskIoStats.Ipc;

namespace DiskIoStats.Tests;

/// <summary>
/// WP-G TraceHostLauncher 单元测试。
///
/// 覆盖 ADR §六 + 文档 §12.3:
/// - 构造:ParentPid/PipeName/Nonce/StopEventName 字段设置与格式
/// - 管道名格式:裸管道名 DiskIoStats-TraceHost-{WpfPid}-{随机 32 位十六进制}(C-1:不含 Nonce、无 \\.\pipe\ 前缀)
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

    // ===== 管道名格式(C-1 安全格式:裸名 + 与 nonce 解耦) =====

    [TestMethod]
    public void Constructor_PipeNameFollowsSecureBareFormat()
    {
        var pid = 67890;
        var launcher = new TraceHostLauncher(pid);

        // C-1:裸管道名(.NET 期望的形式,不带 \\.\pipe\ 前缀,否则会被规范化为 \\.\pipe\pipe\...)
        Assert.IsFalse(launcher.PipeName.StartsWith(@"\\.\pipe\", StringComparison.Ordinal),
            $"PipeName 不应带 \\\\.\\pipe\\ 前缀,实际:{launcher.PipeName}");

        var prefix = $"DiskIoStats-TraceHost-{pid}-";
        Assert.IsTrue(launcher.PipeName.StartsWith(prefix, StringComparison.Ordinal),
            $"PipeName 应以 '{prefix}' 开头,实际:{launcher.PipeName}");

        var suffix = launcher.PipeName[prefix.Length..];
        Assert.IsTrue(Regex.IsMatch(suffix, @"^[0-9a-f]{32}$"),
            $"PipeName 后缀应为 32 位小写十六进制,实际:{suffix}");
    }

    [TestMethod]
    public void Constructor_PipeNameIsDecoupledFromNonce()
    {
        var pid = 11111;
        var launcher = new TraceHostLauncher(pid);

        // C-1:握手秘钥(nonce)不得出现在管道名中
        Assert.IsFalse(launcher.PipeName.Contains(launcher.Nonce, StringComparison.Ordinal),
            $"PipeName 不得包含 Nonce。PipeName={launcher.PipeName}, Nonce={launcher.Nonce}");
        Assert.IsFalse(launcher.StopEventName.Contains(launcher.Nonce, StringComparison.Ordinal),
            "StopEventName 也不得包含 Nonce");
    }

    [TestMethod]
    public void Constructor_MultipleInstances_SamePid_GenerateUniquePipeNames()
    {
        // 同一 PID 多实例(重启/多宿主)的管道名也应唯一
        var pid = 11111;
        var names = new HashSet<string>();
        for (var i = 0; i < 10; i++)
        {
            var launcher = new TraceHostLauncher(pid);
            Assert.IsTrue(names.Add(launcher.PipeName), $"第 {i} 个实例的 PipeName 与之前重复:{launcher.PipeName}");
        }
    }

    [TestMethod]
    public void Constructor_StopEventNameUsesLocalScopeAndPid()
    {
        var pid = 24680;
        var launcher = new TraceHostLauncher(pid);

        var prefix = $@"Local\DiskIoStats-TraceHost-Stop-{pid}-";
        Assert.IsTrue(launcher.StopEventName.StartsWith(prefix, StringComparison.Ordinal),
            $"StopEventName 应以 '{prefix}' 开头,实际:{launcher.StopEventName}");
        var suffix = launcher.StopEventName[prefix.Length..];
        Assert.IsTrue(Regex.IsMatch(suffix, @"^[0-9a-f]{32}$"),
            $"StopEventName 后缀应为 32 位小写十六进制,实际:{suffix}");
    }

    [TestMethod]
    public void BuildCommandLineArgs_ForwardsPipeNameAndStopEvent()
    {
        var launcher = new TraceHostLauncher(12345);
        var method = typeof(TraceHostLauncher).GetMethod(
            "BuildCommandLineArgs",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.IsNotNull(method, "应存在 BuildCommandLineArgs 私有方法");

        var args = (string)method!.Invoke(launcher, new object[] { 5, 300, 20, true, false, 3600 })!;

        StringAssert.Contains(args, $"--pipe-name \"{launcher.PipeName}\"");
        StringAssert.Contains(args, $"--nonce {launcher.Nonce}");
        StringAssert.Contains(args, $"--stop-event \"{launcher.StopEventName}\"");
        Assert.IsFalse(args.Contains(@"\\.\pipe\"), "命令行不得再传递带 \\\\.\\pipe\\ 前缀的旧管道名");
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
    public async Task StopAsync_WhenNotStarted_AndRepeatedCalls_AreSafe()
    {
        var launcher = new TraceHostLauncher(12345);

        await launcher.StopAsync(gracefulStopAcknowledged: false);
        await launcher.StopAsync(gracefulStopAcknowledged: true, gracefulExitTimeoutMs: 100);
        launcher.Stop();   // 与 StopAsync 混用重复关闭安全
        await launcher.StopAsync(gracefulStopAcknowledged: false);

        Assert.IsFalse(launcher.IsHostRunning);
        launcher.Dispose();
    }

    // ===== R-M3: Start 失败释放事件 & 再次 Start 轮换事件名 =====

    [TestMethod]
    public void Start_Failure_ReleasesStopEvent_AndRotatesEventNameOnRetry()
    {
        var launcher = new TraceHostLauncher(12345);
        var firstName = launcher.StopEventName;

        // 不存在路径:创建停止事件后 Process.Start 抛 Win32Exception → 失败路径必须释放事件
        Assert.IsFalse(launcher.Start(traceHostPath: @"Z:\nonexistent\DiskIoStats.TraceHost.exe"));
        Assert.IsNotNull(launcher.LastError, "失败应设置 LastError");
        Assert.IsNull(GetStopEvent(launcher), "Start 失败路径应释放已创建的停止事件");
        Assert.IsFalse(launcher.IsHostRunning);

        // 再次 Start 必须轮换停止事件名,避免复用上一次的旧事件名
        Assert.IsFalse(launcher.Start(traceHostPath: @"Z:\nonexistent\DiskIoStats.TraceHost.exe"));
        var secondName = launcher.StopEventName;
        Assert.AreNotEqual(firstName, secondName, "再次 Start 应轮换停止事件名");
        var prefix = $@"Local\DiskIoStats-TraceHost-Stop-{launcher.ParentPid}-";
        Assert.IsTrue(secondName.StartsWith(prefix, StringComparison.Ordinal),
            $"轮换后的事件名应保持 Local\\ 作用域与 PID 前缀,实际:{secondName}");
        Assert.IsNull(GetStopEvent(launcher), "第二次 Start 失败后也不得泄漏停止事件");

        launcher.Stop();
        launcher.Stop();
        launcher.Dispose();
    }

    private static EventWaitHandle? GetStopEvent(TraceHostLauncher launcher)
    {
        var field = typeof(TraceHostLauncher).GetField(
            "_stopEvent",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.IsNotNull(field, "应存在 _stopEvent 私有字段");
        return (EventWaitHandle?)field!.GetValue(launcher);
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
