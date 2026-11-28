using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

/// <summary>
/// U1 回归测试:UAC 拒绝后"保存设置"应能重新触发 TraceHost 启动。
/// 覆盖 ShouldRestartTraceHost 状态机判定(纯函数),防止"launcher 缺失但 enabled"
/// 时 needRestart 恒 false 导致高级归因功能静默失效的死胡同回归。
///
/// 签名扩展(Phase 1 SMART):新增 smartEnabled/lastSmartEnabled/smartInterval/lastSmartInterval。
/// ETW 场景的既有用例传入 SMART=false 保持原语义;新增 SMART 专属用例验证 SMART 开关/间隔变更。
/// </summary>
[TestClass]
public sealed class AttributionRestartStateMachineTests
{
    // SMART 固定参数(ETW 场景下 SMART 关闭,不参与判定)
    private const bool SmartOff = false;
    private const int SmartInterval = 3600;

    // ===== 配置未变化 + launcher 状态组合 =====

    /// <summary>正常运行:enabled、launcher 存在且 host 运行 -> 不应重启(避免每次保存设置都中断归因)。</summary>
    [TestMethod]
    public void Enabled_RunningHost_NoRestart()
    {
        Assert.IsFalse(MainViewModel.ShouldRestartTraceHost(
            etwEnabled: true, lastEtwEnabled: true,
            retention: 300, lastRetention: 300,
            topN: 20, lastTopN: 20,
            smartEnabled: SmartOff, lastSmartEnabled: SmartOff,
            smartInterval: SmartInterval, lastSmartInterval: SmartInterval,
            launcherExists: true, hostRunning: true),
            "正常运行状态不应重启 TraceHost");
    }

    /// <summary>U1 核心场景:enabled 但 launcher 缺失(上次 UAC 拒绝/启动失败被清理置 null)-> 必须重启。</summary>
    [TestMethod]
    public void Enabled_LauncherMissing_RequiresRestart()
    {
        Assert.IsTrue(MainViewModel.ShouldRestartTraceHost(
            etwEnabled: true, lastEtwEnabled: true,
            retention: 300, lastRetention: 300,
            topN: 20, lastTopN: 20,
            smartEnabled: SmartOff, lastSmartEnabled: SmartOff,
            smartInterval: SmartInterval, lastSmartInterval: SmartInterval,
            launcherExists: false, hostRunning: false),
            "UAC 拒绝后 launcher 为 null 且 enabled 时必须重启,否则功能静默失效无法恢复");
    }

    /// <summary>enabled 但 host 已退出(崩溃/被强杀)-> 必须重启。</summary>
    [TestMethod]
    public void Enabled_HostNotRunning_RequiresRestart()
    {
        Assert.IsTrue(MainViewModel.ShouldRestartTraceHost(
            etwEnabled: true, lastEtwEnabled: true,
            retention: 300, lastRetention: 300,
            topN: 20, lastTopN: 20,
            smartEnabled: SmartOff, lastSmartEnabled: SmartOff,
            smartInterval: SmartInterval, lastSmartInterval: SmartInterval,
            launcherExists: true, hostRunning: false),
            "host 已退出时应重启");
    }

    // ===== 配置变更组合 =====

    /// <summary>首次启用:enabled 从 false 变 true -> 必须重启。</summary>
    [TestMethod]
    public void FirstEnable_RequiresRestart()
    {
        Assert.IsTrue(MainViewModel.ShouldRestartTraceHost(
            etwEnabled: true, lastEtwEnabled: false,
            retention: 300, lastRetention: 300,
            topN: 20, lastTopN: 20,
            smartEnabled: SmartOff, lastSmartEnabled: SmartOff,
            smartInterval: SmartInterval, lastSmartInterval: SmartInterval,
            launcherExists: true, hostRunning: true),
            "首次启用必须启动 TraceHost");
    }

    /// <summary>关闭:enabled 从 true 变 false -> 必须重启(停止)。</summary>
    [TestMethod]
    public void Disable_RequiresRestart()
    {
        Assert.IsTrue(MainViewModel.ShouldRestartTraceHost(
            etwEnabled: false, lastEtwEnabled: true,
            retention: 300, lastRetention: 300,
            topN: 20, lastTopN: 20,
            smartEnabled: SmartOff, lastSmartEnabled: SmartOff,
            smartInterval: SmartInterval, lastSmartInterval: SmartInterval,
            launcherExists: true, hostRunning: true),
            "关闭时必须停止 TraceHost");
    }

    /// <summary>enabled 时 RetentionSeconds 变更 -> 必须重启。</summary>
    [TestMethod]
    public void RetentionChanged_RequiresRestart()
    {
        Assert.IsTrue(MainViewModel.ShouldRestartTraceHost(
            etwEnabled: true, lastEtwEnabled: true,
            retention: 600, lastRetention: 300,
            topN: 20, lastTopN: 20,
            smartEnabled: SmartOff, lastSmartEnabled: SmartOff,
            smartInterval: SmartInterval, lastSmartInterval: SmartInterval,
            launcherExists: true, hostRunning: true),
            "Retention 变更应重启");
    }

    /// <summary>enabled 时 TopProcessesPerDrive 变更 -> 必须重启。</summary>
    [TestMethod]
    public void TopNChanged_RequiresRestart()
    {
        Assert.IsTrue(MainViewModel.ShouldRestartTraceHost(
            etwEnabled: true, lastEtwEnabled: true,
            retention: 300, lastRetention: 300,
            topN: 50, lastTopN: 20,
            smartEnabled: SmartOff, lastSmartEnabled: SmartOff,
            smartInterval: SmartInterval, lastSmartInterval: SmartInterval,
            launcherExists: true, hostRunning: true),
            "TopN 变更应重启");
    }

    /// <summary>禁用状态下参数变更 -> 不应重启(保持停止)。</summary>
    [TestMethod]
    public void Disabled_RetentionChanged_NoRestart()
    {
        Assert.IsFalse(MainViewModel.ShouldRestartTraceHost(
            etwEnabled: false, lastEtwEnabled: false,
            retention: 600, lastRetention: 300,
            topN: 20, lastTopN: 20,
            smartEnabled: SmartOff, lastSmartEnabled: SmartOff,
            smartInterval: SmartInterval, lastSmartInterval: SmartInterval,
            launcherExists: false, hostRunning: false),
            "未启用时参数变更不应触发启动");
    }

    // ===== U1 回归:UAC 拒绝后重试链 =====

    /// <summary>
    /// U1 完整回归:UAC 拒绝(launcher 清理置 null、lastEnabled 仍 true)后,
    /// 用户不改任何配置再次保存设置,应判定为需重启(触发新一轮 UAC 弹窗重试)。
    /// 修复前:needRestart 恒 false -> 功能静默失效,设置页确定按钮无效。
    /// </summary>
    [TestMethod]
    public void UacDenied_ThenResaveSettings_RequiresRestart()
    {
        Assert.IsTrue(MainViewModel.ShouldRestartTraceHost(
            etwEnabled: true, lastEtwEnabled: true,
            retention: 300, lastRetention: 300,
            topN: 20, lastTopN: 20,
            smartEnabled: SmartOff, lastSmartEnabled: SmartOff,
            smartInterval: SmartInterval, lastSmartInterval: SmartInterval,
            launcherExists: false, hostRunning: false),
            "UAC 拒绝后重开设置页直接确定,应重新尝试启动 TraceHost");
    }

    // ===== SMART 专属用例 =====

    /// <summary>SMART 首次启用(ETW 关闭)-> 必须重启(启动 host)。</summary>
    [TestMethod]
    public void SmartFirstEnable_RequiresRestart()
    {
        Assert.IsTrue(MainViewModel.ShouldRestartTraceHost(
            etwEnabled: false, lastEtwEnabled: false,
            retention: 300, lastRetention: 300,
            topN: 20, lastTopN: 20,
            smartEnabled: true, lastSmartEnabled: false,
            smartInterval: 3600, lastSmartInterval: 3600,
            launcherExists: true, hostRunning: true),
            "SMART 首次启用必须启动 TraceHost");
    }

    /// <summary>SMART 关闭(ETW 仍开)-> 必须重启(SmartCollector 残留需清理)。</summary>
    [TestMethod]
    public void SmartDisable_EtwStillOn_RequiresRestart()
    {
        Assert.IsTrue(MainViewModel.ShouldRestartTraceHost(
            etwEnabled: true, lastEtwEnabled: true,
            retention: 300, lastRetention: 300,
            topN: 20, lastTopN: 20,
            smartEnabled: false, lastSmartEnabled: true,
            smartInterval: 3600, lastSmartInterval: 3600,
            launcherExists: true, hostRunning: true),
            "关闭 SMART 但 ETW 仍开时必须重启,清理 SmartCollector");
    }

    /// <summary>SMART 间隔变更 -> 必须重启(SmartCollector 在 TraceHost 内)。</summary>
    [TestMethod]
    public void SmartIntervalChanged_RequiresRestart()
    {
        Assert.IsTrue(MainViewModel.ShouldRestartTraceHost(
            etwEnabled: false, lastEtwEnabled: false,
            retention: 300, lastRetention: 300,
            topN: 20, lastTopN: 20,
            smartEnabled: true, lastSmartEnabled: true,
            smartInterval: 7200, lastSmartInterval: 3600,
            launcherExists: true, hostRunning: true),
            "SMART 间隔变更应重启 TraceHost");
    }

    /// <summary>SMART-only 模式下 host 未运行 -> 必须重启。</summary>
    [TestMethod]
    public void SmartOnly_HostNotRunning_RequiresRestart()
    {
        Assert.IsTrue(MainViewModel.ShouldRestartTraceHost(
            etwEnabled: false, lastEtwEnabled: false,
            retention: 300, lastRetention: 300,
            topN: 20, lastTopN: 20,
            smartEnabled: true, lastSmartEnabled: true,
            smartInterval: 3600, lastSmartInterval: 3600,
            launcherExists: false, hostRunning: false),
            "SMART-only 模式下 host 未运行时必须重启");
    }

    /// <summary>ETW 和 SMART 都关闭且未变更 -> 不应重启。</summary>
    [TestMethod]
    public void BothDisabled_NoChange_NoRestart()
    {
        Assert.IsFalse(MainViewModel.ShouldRestartTraceHost(
            etwEnabled: false, lastEtwEnabled: false,
            retention: 300, lastRetention: 300,
            topN: 20, lastTopN: 20,
            smartEnabled: false, lastSmartEnabled: false,
            smartInterval: 3600, lastSmartInterval: 3600,
            launcherExists: false, hostRunning: false),
            "两者都关闭且未变更时不应重启");
    }
}
