using System.Text.Json;
using DiskIoStats.Attribution.Contracts;

namespace DiskIoStats.Tests;

/// <summary>
/// SMART IPC 契约测试。
///
/// 覆盖:
/// - IpcRequest.GetSmartSnapshots 的 IsValid() 校验(上限更新到 GetSmartSnapshots=6)
/// - IpcResponse 带 SmartSnapshots 的 JSON 往返序列化
/// - 旧 IpcResponse(JSON 无 SmartSnapshots 字段)反序列化后 SmartSnapshots == null(向后兼容)
/// - SmartDiskSnapshot 多盘符 LogicalDrives 序列化
/// - SmartDiskSnapshot 缺属性(null)序列化
/// </summary>
[TestClass]
public sealed class IpcSmartContractTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    [TestMethod]
    public void IpcRequest_GetSmartSnapshots_IsValid()
    {
        var req = new IpcRequest(IpcRequestKind.GetSmartSnapshots, AfterSequence: 0);
        Assert.IsTrue(req.IsValid());

        // 带序列号
        var reqWithSeq = new IpcRequest(IpcRequestKind.GetSmartSnapshots, AfterSequence: 42);
        Assert.IsTrue(reqWithSeq.IsValid());
    }

    [TestMethod]
    public void IpcRequest_GetSmartSnapshots_NegativeSequence_Invalid()
    {
        var req = new IpcRequest(IpcRequestKind.GetSmartSnapshots, AfterSequence: -1);
        Assert.IsFalse(req.IsValid());
    }

    [TestMethod]
    public void IpcResponse_SmartSnapshots_JsonRoundTrip()
    {
        var snapshot = new SmartDiskSnapshot(
            PhysicalSerial: "WD-WMC1S0123456",
            Model: "WDC WD500GB",
            LogicalDrives: new[] { "C:", "D:" },
            PowerOnHours: 12345,
            WearPercent: 42,
            TotalBytesWritten: 1_000_000_000L,
            TotalBytesRead: 2_000_000_000L,
            Transport: "SATA",
            Error: null);

        var record = new SmartSnapshotRecord(
            HostInstanceId: Guid.NewGuid(),
            SequenceNumber: 1,
            GeneratedAt: DateTime.UtcNow,
            Disks: new[] { snapshot });

        var response = new IpcResponse(
            IpcResponseKind.SmartSnapshots,
            SmartSnapshots: new[] { record });

        var json = JsonSerializer.Serialize(response, JsonOptions);
        var deserialized = JsonSerializer.Deserialize<IpcResponse>(json, JsonOptions);

        Assert.IsNotNull(deserialized);
        Assert.AreEqual(IpcResponseKind.SmartSnapshots, deserialized.Kind);
        Assert.IsNotNull(deserialized.SmartSnapshots);
        Assert.AreEqual(1, deserialized.SmartSnapshots.Count);

        var disk = deserialized.SmartSnapshots[0].Disks[0];
        Assert.AreEqual("WD-WMC1S0123456", disk.PhysicalSerial);
        Assert.AreEqual(2, disk.LogicalDrives.Count);
        Assert.AreEqual("C:", disk.LogicalDrives[0]);
        Assert.AreEqual("D:", disk.LogicalDrives[1]);
        Assert.AreEqual(42, disk.WearPercent);
        Assert.AreEqual(1_000_000_000L, disk.TotalBytesWritten);
        Assert.IsNull(disk.Error);
    }

    [TestMethod]
    public void IpcResponse_OldFormat_NoSmartSnapshotsField_DeserializesToNull()
    {
        // 模拟旧版 IpcResponse(JSON 无 SmartSnapshots 字段,只有 Kind + Error)
        // 不含 Status 嵌套对象(避免 EtwAttributionState 枚举序列化差异),聚焦 SmartSnapshots 兼容性
        var oldJson = """
            {"Kind":0,"Error":{"Code":4,"Message":"InvalidRequestKind"}}
            """;

        var deserialized = JsonSerializer.Deserialize<IpcResponse>(oldJson, JsonOptions);

        Assert.IsNotNull(deserialized);
        Assert.AreEqual(IpcResponseKind.Error, deserialized.Kind);
        // 旧版无 SmartSnapshots 字段 -> 反序列化为 null(向后兼容)
        Assert.IsNull(deserialized.SmartSnapshots);
    }

    [TestMethod]
    public void SmartDiskSnapshot_NullAttributes_SerializeCorrectly()
    {
        // HDD:无磨损%,无累计读写,只有通电时长
        var snapshot = new SmartDiskSnapshot(
            PhysicalSerial: "ST500DM001-1ER14",
            Model: "Seagate",
            LogicalDrives: new[] { "E:" },
            PowerOnHours: 50000,
            WearPercent: null,
            TotalBytesWritten: null,
            TotalBytesRead: null,
            Transport: "SATA",
            Error: null);

        var json = JsonSerializer.Serialize(snapshot, JsonOptions);
        var deserialized = JsonSerializer.Deserialize<SmartDiskSnapshot>(json, JsonOptions);

        Assert.IsNotNull(deserialized);
        Assert.AreEqual(50000, deserialized.PowerOnHours);
        Assert.IsNull(deserialized.WearPercent);
        Assert.IsNull(deserialized.TotalBytesWritten);
    }

    [TestMethod]
    public void SmartDiskSnapshot_WithError_SerializeCorrectly()
    {
        // USB 桥接盘读取失败
        var snapshot = new SmartDiskSnapshot(
            PhysicalSerial: "USB-123456",
            Model: "USB Bridge",
            LogicalDrives: Array.Empty<string>(),
            PowerOnHours: null,
            WearPercent: null,
            TotalBytesWritten: null,
            TotalBytesRead: null,
            Transport: "Unknown",
            Error: "USB bridge does not support SMART passthrough");

        var json = JsonSerializer.Serialize(snapshot, JsonOptions);
        var deserialized = JsonSerializer.Deserialize<SmartDiskSnapshot>(json, JsonOptions);

        Assert.IsNotNull(deserialized);
        Assert.IsNotNull(deserialized.Error);
        Assert.AreEqual(0, deserialized.LogicalDrives.Count);
    }
}
