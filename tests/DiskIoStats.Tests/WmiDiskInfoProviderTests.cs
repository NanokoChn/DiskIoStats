using DiskIoStats.Collector;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class WmiDiskInfoProviderTests
{
    /// <summary>
    /// Size 有值且大于 0 时,IsReady 应为 true(已就绪的固定盘)。
    /// 回归 B10:之前 IsReady 硬编码 true,现在基于 Size 判定。
    /// </summary>
    [TestMethod]
    public void BuildDiskInfo_ReadyDisk_HasSize_ReturnsIsReadyTrue()
    {
        var info = WmiDiskInfoProvider.BuildDiskInfo("C:", 3u, 500L * 1024 * 1024 * 1024, "System");

        Assert.AreEqual("C:", info.DriveLetter);
        Assert.AreEqual("Fixed", info.DriveType);
        Assert.IsTrue(info.IsReady);
        Assert.AreEqual("System", info.VolumeLabel);
    }

    /// <summary>
    /// Size 为 null 时(未插入媒体的可移动盘/光盘),IsReady 应为 false。
    /// 这是 B10 修复的核心场景:之前硬编码 true 会误显示未就绪盘。
    /// </summary>
    [TestMethod]
    public void BuildDiskInfo_EmptyRemovableDisk_NullSize_ReturnsIsReadyFalse()
    {
        var info = WmiDiskInfoProvider.BuildDiskInfo("E:", 2u, null, null);

        Assert.AreEqual("E:", info.DriveLetter);
        Assert.AreEqual("Removable", info.DriveType);
        Assert.IsFalse(info.IsReady);
        Assert.IsNull(info.VolumeLabel);
    }

    /// <summary>
    /// Size 为 0 时(极端情况),IsReady 应为 false。
    /// </summary>
    [TestMethod]
    public void BuildDiskInfo_ZeroSize_ReturnsIsReadyFalse()
    {
        var info = WmiDiskInfoProvider.BuildDiskInfo("D:", 5u, 0L, null);

        Assert.AreEqual("CDROM", info.DriveType);
        Assert.IsFalse(info.IsReady);
    }

    /// <summary>
    /// Size 超过 uint.MaxValue(4GB)时应正确解析为 ulong 且 IsReady 为 true,
    /// 验证 SafeGetULong 不会因 Convert.ToUInt32 溢出而误判。
    /// </summary>
    [TestMethod]
    public void BuildDiskInfo_LargeDisk_Over4GB_ReturnsIsReadyTrue()
    {
        var info = WmiDiskInfoProvider.BuildDiskInfo("C:", 3u, 1L * 1024 * 1024 * 1024 * 1024, null);

        Assert.AreEqual("Fixed", info.DriveType);
        Assert.IsTrue(info.IsReady);
    }

    /// <summary>
    /// DriveType 未知时,DriveType 字段应为 "Unknown",不影响 IsReady 判定。
    /// </summary>
    [TestMethod]
    public void BuildDiskInfo_UnknownDriveType_ReturnsUnknownType()
    {
        var info = WmiDiskInfoProvider.BuildDiskInfo("Z:", 99u, 1024L, null);

        Assert.AreEqual("Unknown", info.DriveType);
        Assert.IsTrue(info.IsReady);
    }

    /// <summary>
    /// DriveType 为 null 时(WMI 字段缺失),应降级为 "Unknown" 而非抛异常。
    /// </summary>
    [TestMethod]
    public void BuildDiskInfo_NullDriveType_ReturnsUnknownType()
    {
        var info = WmiDiskInfoProvider.BuildDiskInfo("Z:", null, 1024L, null);

        Assert.AreEqual("Unknown", info.DriveType);
    }

    /// <summary>
    /// Size 为非数字字符串时(WMI 返回异常值),应降级为 IsReady=false 而非抛异常。
    /// </summary>
    [TestMethod]
    public void BuildDiskInfo_InvalidSize_ReturnsIsReadyFalse()
    {
        var info = WmiDiskInfoProvider.BuildDiskInfo("Y:", 3u, "not-a-number", null);

        Assert.IsFalse(info.IsReady);
    }
}
