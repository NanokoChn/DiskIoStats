using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class NotificationGatingTests
{
    /// <summary>
    /// 三个通知渠道全部关闭时,ShouldNotify 应返回 false,
    /// 即使从未通知过也应被渠道总开关拦截。
    /// </summary>
    [TestMethod]
    public void ShouldNotify_AllChannelsDisabled_ReturnsFalse()
    {
        var result = MainViewModel.ShouldNotify(
            anyChannelEnabled: false,
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: null,
            now: new DateTime(2026, 7, 5, 12, 0, 0),
            out _);

        Assert.IsFalse(result);
    }

    /// <summary>
    /// 从未通知过(lastNotificationTime 为 null)且至少一个渠道开启时,
    /// ShouldNotify 应返回 true(首次通知放行)。
    /// </summary>
    [TestMethod]
    public void ShouldNotify_FirstNotification_PassesCooldown()
    {
        var result = MainViewModel.ShouldNotify(
            anyChannelEnabled: true,
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: null,
            now: new DateTime(2026, 7, 5, 12, 0, 0),
            out var notificationTime);

        Assert.IsTrue(result);
        Assert.AreEqual(new DateTime(2026, 7, 5, 12, 0, 0), notificationTime);
    }

    /// <summary>
    /// 上次通知后仍在冷却时间内时,ShouldNotify 应返回 false(不重复触发)。
    /// </summary>
    [TestMethod]
    public void ShouldNotify_WithinCooldown_ReturnsFalse()
    {
        var last = new DateTime(2026, 7, 5, 12, 0, 0);
        var now = last.AddMinutes(3); // 冷却 5 分钟,仅过 3 分钟

        var result = MainViewModel.ShouldNotify(
            anyChannelEnabled: true,
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: last,
            now: now,
            out _);

        Assert.IsFalse(result);
    }

    /// <summary>
    /// 上次通知后已超过冷却时间时,ShouldNotify 应返回 true(允许新通知)。
    /// </summary>
    [TestMethod]
    public void ShouldNotify_AfterCooldown_ReturnsTrue()
    {
        var last = new DateTime(2026, 7, 5, 12, 0, 0);
        var now = last.AddMinutes(6); // 冷却 5 分钟,已过 6 分钟

        var result = MainViewModel.ShouldNotify(
            anyChannelEnabled: true,
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: last,
            now: now,
            out var notificationTime);

        Assert.IsTrue(result);
        Assert.AreEqual(now, notificationTime);
    }

    /// <summary>
    /// 冷却时间为 0(用户禁用冷却)时,即使刚通知过也应允许新事件通知。
    /// </summary>
    [TestMethod]
    public void ShouldNotify_ZeroCooldown_AllowsImmediateRetrigger()
    {
        var last = new DateTime(2026, 7, 5, 12, 0, 0);
        var now = last.AddSeconds(1); // 仅过 1 秒,但冷却为 0

        var result = MainViewModel.ShouldNotify(
            anyChannelEnabled: true,
            cooldown: TimeSpan.Zero,
            lastNotificationTime: last,
            now: now,
            out _);

        Assert.IsTrue(result);
    }

    /// <summary>
    /// 冷却为 0 且从未通知过时,首次通知应放行。
    /// </summary>
    [TestMethod]
    public void ShouldNotify_ZeroCooldown_FirstNotification_Passes()
    {
        var result = MainViewModel.ShouldNotify(
            anyChannelEnabled: true,
            cooldown: TimeSpan.Zero,
            lastNotificationTime: null,
            now: new DateTime(2026, 7, 5, 12, 0, 0),
            out _);

        Assert.IsTrue(result);
    }

    /// <summary>
    /// 恰好在冷却边界(等于冷却时长)时应允许通知(使用 &lt; 而非 &lt;=)。
    /// </summary>
    [TestMethod]
    public void ShouldNotify_ExactlyAtCooldownBoundary_ReturnsTrue()
    {
        var last = new DateTime(2026, 7, 5, 12, 0, 0);
        var now = last.AddMinutes(5); // 冷却 5 分钟,正好 5 分钟

        var result = MainViewModel.ShouldNotify(
            anyChannelEnabled: true,
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: last,
            now: now,
            out _);

        Assert.IsTrue(result);
    }

    /// <summary>
    /// 渠道开启但仅差 1 秒达到冷却边界时,仍应被冷却拦截。
    /// </summary>
    [TestMethod]
    public void ShouldNotify_OneSecondBeforeCooldownBoundary_ReturnsFalse()
    {
        var last = new DateTime(2026, 7, 5, 12, 0, 0);
        var now = last.AddMinutes(5).AddSeconds(-1); // 冷却 5 分钟,差 1 秒

        var result = MainViewModel.ShouldNotify(
            anyChannelEnabled: true,
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: last,
            now: now,
            out _);

        Assert.IsFalse(result);
    }

    /// <summary>
    /// 仅开启一个渠道(如 NotifyByTrayBalloon)时,渠道总开关应为 true,通知放行。
    /// </summary>
    [TestMethod]
    public void ShouldNotify_SingleChannelEnabled_Passes()
    {
        var result = MainViewModel.ShouldNotify(
            anyChannelEnabled: true,
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: null,
            now: new DateTime(2026, 7, 5, 12, 0, 0),
            out _);

        Assert.IsTrue(result);
    }

    // ===== U4: 冷却期内新事件不得永久失去通知 =====

    /// <summary>
    /// U4 核心场景:冷却窗口内新出现的事件不应被标记"已通知"——
    /// 冷却结束后事件仍在持续时,下一 tick 应能补发通知。
    /// 修复前:标记在冷却判定之前,冷却窗口内的事件被提前 Add,永久失去通知。
    /// </summary>
    [TestMethod]
    public void ShouldSendNotification_WithinCooldown_DoesNotMarkNotified()
    {
        var notifiedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var last = new DateTime(2026, 7, 5, 12, 0, 0);
        var now = last.AddMinutes(2); // 冷却 5 分钟,仍在冷却内

        var result = MainViewModel.ShouldSendNotification(
            "event-B", notifiedIds,
            anyChannelEnabled: true,
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: last,
            now: now,
            out _);

        Assert.IsFalse(result, "冷却内不应通知");
        Assert.IsFalse(notifiedIds.Contains("event-B"),
            "冷却内的新事件不应被标记已通知——冷却结束后应能补发(U4)");
    }

    /// <summary>
    /// U4:冷却窗口内被抑制的事件,冷却结束后同一事件(仍在持续)再次判定应补发通知。
    /// </summary>
    [TestMethod]
    public void ShouldSendNotification_AfterCooldown_SameEventGetsNotified()
    {
        var notifiedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var last = new DateTime(2026, 7, 5, 12, 0, 0);

        // 冷却内第一次判定:抑制且不标记
        MainViewModel.ShouldSendNotification(
            "event-B", notifiedIds,
            anyChannelEnabled: true,
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: last,
            now: last.AddMinutes(2),
            out _);

        // 冷却结束后同一事件再次判定:应通知并标记
        var after = last.AddMinutes(6);
        var result = MainViewModel.ShouldSendNotification(
            "event-B", notifiedIds,
            anyChannelEnabled: true,
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: last,
            now: after,
            out var notificationTime);

        Assert.IsTrue(result, "冷却结束后同一持续事件应补发通知(U4)");
        Assert.AreEqual(after, notificationTime);
        Assert.IsTrue(notifiedIds.Contains("event-B"), "补发后应标记已通知");
    }

    /// <summary>
    /// U4:已通知过的事件应被去重跳过,不重复通知(维持每事件一次语义)。
    /// </summary>
    [TestMethod]
    public void ShouldSendNotification_AlreadyNotified_Skipped()
    {
        var notifiedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "event-A" };
        var now = new DateTime(2026, 7, 5, 12, 0, 0);

        var result = MainViewModel.ShouldSendNotification(
            "event-A", notifiedIds,
            anyChannelEnabled: true,
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: null,
            now: now,
            out _);

        Assert.IsFalse(result, "已通知过的事件不应重复通知");
    }

    /// <summary>
    /// 渠道全关时事件应被标记已通知但不弹出(避免重新启用渠道后积压通知涌入,维持原设计)。
    /// </summary>
    [TestMethod]
    public void ShouldSendNotification_AllChannelsDisabled_MarksWithoutNotify()
    {
        var notifiedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var result = MainViewModel.ShouldSendNotification(
            "event-C", notifiedIds,
            anyChannelEnabled: false,
            cooldown: TimeSpan.FromMinutes(5),
            lastNotificationTime: null,
            now: new DateTime(2026, 7, 5, 12, 0, 0),
            out _);

        Assert.IsFalse(result, "渠道全关不应通知");
        Assert.IsTrue(notifiedIds.Contains("event-C"),
            "渠道全关时标记已通知,避免重新启用后积压(U4 保留原设计)");
    }

    /// <summary>
    /// 冷却为 0(用户禁用冷却)时,事件应直接通知并标记。
    /// </summary>
    [TestMethod]
    public void ShouldSendNotification_ZeroCooldown_NotifiesAndMarks()
    {
        var notifiedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var last = new DateTime(2026, 7, 5, 12, 0, 0);

        var result = MainViewModel.ShouldSendNotification(
            "event-D", notifiedIds,
            anyChannelEnabled: true,
            cooldown: TimeSpan.Zero,
            lastNotificationTime: last,
            now: last.AddSeconds(1),
            out _);

        Assert.IsTrue(result, "冷却为 0 时应立即通知");
        Assert.IsTrue(notifiedIds.Contains("event-D"));
    }
}
