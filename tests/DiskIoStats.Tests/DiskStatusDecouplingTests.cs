using DiskIoStats.Collector;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

/// <summary>
/// Task 2 回归:磁盘卡片状态判断只认 <see cref="DiskStatusKind"/> / <c>IsStatusNormal</c>,
/// 不再反查中文展示文案;文案本地化后逻辑分支仍然成立。
/// </summary>
[TestClass]
public sealed class DiskStatusDecouplingTests
{
    private static PhysicalDiskViewModel CreatePhysical() => new(
        new PhysicalDiskDevice("key-0", "磁盘 0", 0, new[] { "C:" }, "TestModel"));

    [TestMethod]
    public void PhysicalDisk_Initial_IsWarmingUpNotNormal()
    {
        var disk = CreatePhysical();

        Assert.AreEqual(DiskStatusKind.WarmingUp, disk.StatusKind);
        Assert.IsFalse(disk.IsStatusNormal);
        Assert.IsFalse(disk.IsStatusAlert);
    }

    [TestMethod]
    public void PhysicalDisk_UpdateSpeed_SetsNormal()
    {
        var disk = CreatePhysical();

        disk.UpdateSpeed(100, 200);

        Assert.AreEqual(DiskStatusKind.Normal, disk.StatusKind);
        Assert.IsTrue(disk.IsStatusNormal);
        Assert.AreEqual("正常", disk.StatusText, "展示文案保持不变");
    }

    [TestMethod]
    public void PhysicalDisk_MarkMissing_SetsMissing()
    {
        var disk = CreatePhysical();
        disk.UpdateSpeed(100, 200);

        disk.MarkMissing("计数器不可用");

        Assert.AreEqual(DiskStatusKind.Missing, disk.StatusKind);
        Assert.IsFalse(disk.IsStatusNormal);
        Assert.AreEqual("计数器不可用", disk.StatusText);
    }

    [TestMethod]
    public void PhysicalDisk_UpdateSpeedAfterMissing_ReturnsToNormal()
    {
        var disk = CreatePhysical();
        disk.MarkMissing("计数器不可用");

        disk.UpdateSpeed(1, 1);

        Assert.IsTrue(disk.IsStatusNormal);
    }

    [TestMethod]
    public void LogicalDisk_Initial_IsNormal()
    {
        var disk = new DiskViewModel("C:");

        Assert.AreEqual(DiskStatusKind.Normal, disk.StatusKind);
        Assert.IsTrue(disk.IsStatusNormal, "初始化保持 normal 语义,与既有行为一致");
        Assert.IsFalse(disk.IsStatusAlert);
    }

    [TestMethod]
    public void LogicalDisk_ApplyAlertStatus_SetsAlert()
    {
        var disk = new DiskViewModel("C:");

        disk.ApplyAlertStatus("写入", 900, 500);

        Assert.AreEqual(DiskStatusKind.Alert, disk.StatusKind);
        Assert.IsFalse(disk.IsStatusNormal);
        Assert.IsTrue(disk.IsStatusAlert);
        Assert.AreEqual("读写偏高", disk.StatusText);
    }

    [TestMethod]
    public void LogicalDisk_ResetStatusInfo_BackToNormal()
    {
        var disk = new DiskViewModel("C:");
        disk.ApplyAlertStatus("写入", 900, 500);

        disk.ResetStatusInfo();

        Assert.AreEqual(DiskStatusKind.Normal, disk.StatusKind);
        Assert.IsTrue(disk.IsStatusNormal);
        Assert.IsFalse(disk.IsStatusAlert);
    }

    /// <summary>状态枚举变化必须同步通知 IsStatusNormal / IsStatusAlert,供 XAML DataTrigger 使用。</summary>
    [TestMethod]
    public void StatusKindChange_NotifiesIsStatusNormalAndAlert()
    {
        var disk = new DiskViewModel("C:");
        var notified = new List<string>();
        disk.PropertyChanged += (_, e) => notified.Add(e.PropertyName!);

        disk.ApplyAlertStatus("写入", 900, 500);

        CollectionAssert.Contains(notified, nameof(DiskViewModel.IsStatusNormal));
        CollectionAssert.Contains(notified, nameof(DiskViewModel.IsStatusAlert));
    }

    /// <summary>展示文案变化不得影响状态语义:直接改 StatusText 不应把状态改成"正常"。</summary>
    [TestMethod]
    public void StatusTextChange_DoesNotFlipSemanticStatus()
    {
        var disk = new DiskViewModel("C:");
        disk.ApplyAlertStatus("写入", 900, 500);

        disk.StatusText = "正常";

        Assert.IsFalse(disk.IsStatusNormal, "状态语义只由 StatusKind 决定,不反查展示文案");
        Assert.IsTrue(disk.IsStatusAlert);
    }
}
