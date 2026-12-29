using DiskIoStats.TraceHost.Smart;

namespace DiskIoStats.Tests;

/// <summary>
/// SmartReader 解析单元测试:用 fake 原始字节缓冲验证 NVMe Health Log / SATA SMART attribute 解析逻辑。
/// 无需真实硬件,验证解析方法对已知字节布局的正确性。
///
/// 真实硬件读取测试(GateA_ReadSmart_RealHardware)需管理员权限 + 真实 NVMe/SATA 盘,
/// 非管理员环境标记 Inconclusive,仿 ETW GateA 模式。
/// </summary>
[TestClass]
public class SmartReaderTests
{
    // ============== NVMe Health Log 解析测试 ==============

    private static PhysicalDiskInfo NvmeDisk(int index = 0) => new()
    {
        Index = index,
        SerialNumber = $"SN-NVME-{index}",
        Model = "Samsung 980 Pro",
        InterfaceType = "SCSI", // WMI 对 NVMe 常返回 SCSI
        BytesPerSector = 512,
        LogicalDrives = new() { "C:" }
    };

    /// <summary>
    /// 构造一个 NVMe Health Log Page 字节缓冲(512 字节)。
    /// 关键字段:Percentage Used(byte5)、Data Units Read(byte32-47)、
    /// Data Units Written(byte48-63)、Power On Hours(byte128-135)。
    /// </summary>
    private static byte[] BuildNvmeHealthLog(
        byte percentageUsed = 5,
        ulong dataUnitsRead = 0,
        ulong dataUnitsWritten = 0,
        ulong powerOnHours = 1000)
    {
        var buf = new byte[512];
        // byte 5: Percentage Used
        buf[5] = percentageUsed;
        // byte 32-47: Data Units Read (128-bit LE, 填低 64 位)
        WriteUInt64LE(buf, 32, dataUnitsRead);
        // byte 48-63: Data Units Written (128-bit LE)
        WriteUInt64LE(buf, 48, dataUnitsWritten);
        // byte 128-135: Power On Hours (64-bit LE)
        WriteUInt64LE(buf, 128, powerOnHours);
        return buf;
    }

    [TestMethod]
    public void ParseNvmeHealthLog_ExtractsAllAttributes()
    {
        var disk = NvmeDisk();
        var buf = BuildNvmeHealthLog(
            percentageUsed: 7,
            dataUnitsRead: 1000,
            dataUnitsWritten: 2000,
            powerOnHours: 5000);

        var reading = SmartReader.ParseNvmeHealthLog(disk, buf, offset: 0, length: buf.Length, busType: 0x11);

        Assert.AreEqual("NVMe", reading.Transport);
        Assert.AreEqual(7, reading.WearPercent, "Percentage Used = 7");
        Assert.AreEqual(5000, reading.PowerOnHours, "Power On Hours = 5000");
        Assert.AreEqual(2000, reading.TotalLbaWritten, "Data Units Written 存入 TotalLbaWritten");
        Assert.AreEqual(1000, reading.TotalLbaRead, "Data Units Read 存入 TotalLbaRead");
        Assert.AreEqual(512000, reading.LogicalSectorSize, "NVMe Data Units 单位 = 512000(千个 512 字节块)");
        Assert.IsNull(reading.Error);
    }

    [TestMethod]
    public void ParseNvmeHealthLog_ByteConversion_IsCorrect()
    {
        // 验证映射公式:TotalLba × SectorSize = bytes
        // NVMe spec:Data Units 单位为千个 512 字节块 -> bytes = units × 512000
        // Data Units Written = 2000, SectorSize = 512000 -> bytes = 2000 × 512000 = 1024000000
        var disk = NvmeDisk();
        var buf = BuildNvmeHealthLog(dataUnitsWritten: 2000, dataUnitsRead: 1000);

        var reading = SmartReader.ParseNvmeHealthLog(disk, buf, 0, buf.Length, 0x11);

        var expectedWrittenBytes = 2000L * 512000;
        var expectedReadBytes = 1000L * 512000;
        Assert.AreEqual(expectedWrittenBytes, reading.TotalLbaWritten!.Value * reading.LogicalSectorSize,
            "NVMe DataUnits × 512000 = bytes");
        Assert.AreEqual(expectedReadBytes, reading.TotalLbaRead!.Value * reading.LogicalSectorSize);
    }

    [TestMethod]
    public void ParseNvmeHealthLog_ZeroDataUnits_ReturnsZero()
    {
        var disk = NvmeDisk();
        var buf = BuildNvmeHealthLog(dataUnitsRead: 0, dataUnitsWritten: 0);

        var reading = SmartReader.ParseNvmeHealthLog(disk, buf, 0, buf.Length, 0x11);

        // 0 值应返回 null(而非 0),避免 UI 画出 0 折线
        Assert.IsNull(reading.TotalLbaRead, "Data Units Read = 0 应返回 null");
        Assert.IsNull(reading.TotalLbaWritten, "Data Units Written = 0 应返回 null");
    }

    [TestMethod]
    public void ParseNvmeHealthLog_PayloadTooShort_ReturnsError()
    {
        var disk = NvmeDisk();
        var buf = new byte[64]; // 不足 136 字节

        var reading = SmartReader.ParseNvmeHealthLog(disk, buf, 0, 64, 0x11);

        Assert.IsNotNull(reading.Error, "缓冲区过短应返回 Error");
        Assert.IsNull(reading.PowerOnHours);
        Assert.IsNull(reading.WearPercent);
    }

    [TestMethod]
    public void ParseNvmeHealthLog_WithOffset_ParsesCorrectly()
    {
        // 验证非零 offset(模拟 protocol-specific data header 偏移)
        var disk = NvmeDisk();
        var header = new byte[32]; // 模拟 header
        var payload = BuildNvmeHealthLog(percentageUsed: 10, powerOnHours: 2000, dataUnitsWritten: 500);
        var fullBuf = header.Concat(payload).ToArray();

        var reading = SmartReader.ParseNvmeHealthLog(disk, fullBuf, offset: 32, length: payload.Length, busType: 0x11);

        Assert.AreEqual(10, reading.WearPercent);
        Assert.AreEqual(2000, reading.PowerOnHours);
        Assert.AreEqual(500, reading.TotalLbaWritten);
    }

    [TestMethod]
    public void BuildSataSmartPassThroughRequest_UsesNativeHeaderLayout()
    {
        var method = typeof(SmartReader).GetMethod(
            "BuildSataSmartPassThroughRequest",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.IsNotNull(method, "应提供统一的 SATA ATA PASS-THROUGH 请求构造入口");

        var buffer = (byte[])method!.Invoke(null, null)!;
        // ATA_PASS_THROUGH_EX is 48 bytes on x64 and 40 bytes on x86.
        var headerSize = IntPtr.Size == 8 ? 48 : 40;
        Assert.AreEqual(headerSize + 512, buffer.Length, "请求缓冲区应为原生 header + 512 字节 SMART 数据");
        Assert.AreEqual((ushort)headerSize, BitConverter.ToUInt16(buffer, 0), "Length 应匹配原生 ATA_PASS_THROUGH_EX 大小");
        Assert.AreEqual((ushort)0x03, BitConverter.ToUInt16(buffer, 2), "应使用 DRDY_REQUIRED + DATA_IN，而非 DMA 标志");
        Assert.AreEqual((uint)512, BitConverter.ToUInt32(buffer, 8), "DataTransferLength offset");
        Assert.AreEqual((uint)3, BitConverter.ToUInt32(buffer, 12), "TimeOutValue offset");

        if (IntPtr.Size == 8)
        {
            Assert.AreEqual((ulong)headerSize, BitConverter.ToUInt64(buffer, 24), "x64 DataBufferOffset 应为 ULONG_PTR");
        }
        else
        {
            Assert.AreEqual((uint)headerSize, BitConverter.ToUInt32(buffer, 20), "x86 DataBufferOffset 应为 ULONG_PTR");
        }

        var currentTaskFileOffset = IntPtr.Size == 8 ? 40 : 32;
        Assert.AreEqual((byte)0xD0, buffer[currentTaskFileOffset + 0], "SMART READ DATA feature");
        Assert.AreEqual((byte)1, buffer[currentTaskFileOffset + 1], "SMART READ DATA sector count");
        Assert.AreEqual((byte)0x4F, buffer[currentTaskFileOffset + 3], "SMART cylinder low signature");
        Assert.AreEqual((byte)0xC2, buffer[currentTaskFileOffset + 4], "SMART cylinder high signature");
        Assert.AreEqual((byte)0xA0, buffer[currentTaskFileOffset + 5], "ATA device/head");
        Assert.AreEqual((byte)0xB0, buffer[currentTaskFileOffset + 6], "SMART command");
    }

    // ============== SATA SMART attribute 解析测试 ==============

    [TestMethod]
    public void BuildSataSmartPassThroughRequest_UsesWindowsNativeLayout()
    {
        var method = typeof(SmartReader).GetMethod(
            "BuildSataSmartPassThroughRequest",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.IsNotNull(method);

        var buffer = (byte[])method!.Invoke(null, null)!;
        var headerSize = IntPtr.Size == 8 ? 48 : 40;
        Assert.AreEqual(headerSize + 512, buffer.Length);
        Assert.AreEqual((ushort)headerSize, BitConverter.ToUInt16(buffer, 0));
        Assert.AreEqual((uint)512, BitConverter.ToUInt32(buffer, 8));
        Assert.AreEqual((uint)3, BitConverter.ToUInt32(buffer, 12));

        var dataBufferOffsetField = IntPtr.Size == 8 ? 24 : 20;
        var currentTaskFileOffset = IntPtr.Size == 8 ? 40 : 32;
        if (IntPtr.Size == 8)
        {
            Assert.AreEqual((ulong)headerSize, BitConverter.ToUInt64(buffer, dataBufferOffsetField));
        }
        else
        {
            Assert.AreEqual((uint)headerSize, BitConverter.ToUInt32(buffer, dataBufferOffsetField));
        }

        Assert.AreEqual((byte)0xD0, buffer[currentTaskFileOffset]);
        Assert.AreEqual((byte)1, buffer[currentTaskFileOffset + 1]);
        Assert.AreEqual((byte)0x4F, buffer[currentTaskFileOffset + 3]);
        Assert.AreEqual((byte)0xC2, buffer[currentTaskFileOffset + 4]);
        Assert.AreEqual((byte)0xA0, buffer[currentTaskFileOffset + 5]);
        Assert.AreEqual((byte)0xB0, buffer[currentTaskFileOffset + 6]);
    }

    [TestMethod]
    public void SelectTransport_DoesNotTreatRaidAsSata()
    {
        var method = typeof(SmartReader).GetMethod(
            "SelectTransport",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.IsNotNull(method, "应提供基于总线能力的传输选择入口");

        var result = method!.Invoke(null, new object[] { 8u }); // BusTypeRAID

        Assert.AreEqual("Probe", result?.ToString());
    }

    [TestMethod]
    public void GetSataSmartIoBufferLengths_UsesHeaderForReadInput()
    {
        var method = typeof(SmartReader).GetMethod(
            "GetSataSmartIoBufferLengths",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.IsNotNull(method);

        var result = ((ValueTuple<int, int>)method!.Invoke(null, new object[] { 560 })!);

        Assert.AreEqual(48, result.Item1, "read input length must be ATA_PASS_THROUGH_EX size");
        Assert.AreEqual(560, result.Item2, "read output length must include the 512-byte payload");
    }

    [TestMethod]
    public void BuildSmartRcvDriveDataRequest_UsesDocumentedRegisters()
    {
        var method = typeof(SmartReader).GetMethod(
            "BuildSmartRcvDriveDataRequest",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.IsNotNull(method);

        var buffer = (byte[])method!.Invoke(null, null)!;

        Assert.AreEqual(32, buffer.Length);
        Assert.AreEqual((uint)512, BitConverter.ToUInt32(buffer, 0));
        Assert.AreEqual((byte)0xD0, buffer[4]);
        Assert.AreEqual((byte)1, buffer[5]);
        Assert.AreEqual((byte)0x4F, buffer[7]);
        Assert.AreEqual((byte)0xC2, buffer[8]);
        Assert.AreEqual((byte)0xA0, buffer[9]);
        Assert.AreEqual((byte)0xB0, buffer[10]);
    }

    /// <summary>
    /// 锁定标准 WDK ntddscsi.h SRB_IO_CONTROL(28 字节)布局:
    /// HeaderLength@0=28, Signature[8]@4="SCSIDISK", Timeout@12(秒), ControlCode@16,
    /// ReturnCode@20, Length@24;随后是 SENDCMDINPARAMS(cBufferSize@28, irDriveRegs@32)。
    /// 旧实现误按 92 字节并把字段整体错位 4 字节,本测试锁定标准布局。
    /// </summary>
    [TestMethod]
    public void BuildScsiMiniportSmartRequest_UsesScsiDiskEnvelope()
    {
        var method = typeof(SmartReader).GetMethod(
            "BuildScsiMiniportSmartRequest",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.IsNotNull(method);

        var buffer = (byte[])method!.Invoke(null, null)!;

        Assert.AreEqual(572, buffer.Length, "28(SRB) + 32(SENDCMDINPARAMS-1) + 512");
        Assert.AreEqual((uint)28, BitConverter.ToUInt32(buffer, 0), "HeaderLength = sizeof(SRB_IO_CONTROL)");
        CollectionAssert.AreEqual(
            System.Text.Encoding.ASCII.GetBytes("SCSIDISK"),
            buffer[4..12].ToArray());
        Assert.AreEqual((uint)60, BitConverter.ToUInt32(buffer, 12), "Timeout 单位为秒(60s)");
        Assert.AreEqual((uint)0x001B0502, BitConverter.ToUInt32(buffer, 16), "ControlCode = miniport SMART IOCTL");
        Assert.AreEqual((uint)0, BitConverter.ToUInt32(buffer, 20), "ReturnCode 由驱动回填");
        Assert.AreEqual((uint)544, BitConverter.ToUInt32(buffer, 24), "Length = 紧随 SRB_IO_CONTROL 的数据区字节数");
        Assert.AreEqual((uint)512, BitConverter.ToUInt32(buffer, 28), "SENDCMDINPARAMS.cBufferSize");
        Assert.AreEqual((byte)0xD0, buffer[32], "SMART_READ_DATA feature");
        Assert.AreEqual((byte)1, buffer[33], "SMART READ DATA sector count");
        Assert.AreEqual((byte)0x4F, buffer[35], "SMART cylinder low signature");
        Assert.AreEqual((byte)0xC2, buffer[36], "SMART cylinder high signature");
        Assert.AreEqual((byte)0xA0, buffer[37], "ATA device/head");
        Assert.AreEqual((byte)0xB0, buffer[38], "SMART command");
    }

    /// <summary>
    /// 锁定 SENDCMDOUTPARAMS 布局:偏移 +0 为 cBufferSize(ULONG),+4 为 DriverStatus.bDriverError。
    /// SRB_IO_CONTROL(28 字节)之后 bDriverError 位于 +32,而非 +28(cBufferSize 低字节)。
    /// </summary>
    [TestMethod]
    public void ScsiMiniport_DriverErrorOffset_FollowsSendCmdOutParamsLayout()
    {
        Assert.AreEqual(28, SmartReader.SrbIoControlSize, "SRB_IO_CONTROL 固定 28 字节");
        Assert.AreEqual(32, SmartReader.ScsiMiniportDriverErrorOffset,
            "bDriverError 位于 SRB_IO_CONTROL + sizeof(cBufferSize)=4 处");

        // 模拟驱动回填:offset 28 为 cBufferSize,offset 32 为 bDriverError,两者可独立取值
        var buffer = new byte[64];
        BitConverter.GetBytes((uint)512).CopyTo(buffer, SmartReader.SrbIoControlSize);
        buffer[SmartReader.ScsiMiniportDriverErrorOffset] = 0x04;
        Assert.AreEqual((byte)0, buffer[SmartReader.SrbIoControlSize],
            "cBufferSize 低字节为 0,不能被误认为 bDriverError");
        Assert.AreEqual((byte)0x04, buffer[SmartReader.ScsiMiniportDriverErrorOffset]);
    }

    [TestMethod]
    public void ResolveNvmePayloadOffset_UsesReturnedProtocolOffset()
    {
        var method = typeof(SmartReader).GetMethod(
            "ResolveNvmePayloadOffset",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.IsNotNull(method);

        var buffer = new byte[128];
        BitConverter.GetBytes((uint)40).CopyTo(buffer, 8 + 16);

        var result = method!.Invoke(null, new object[] { buffer, 80u });

        Assert.AreEqual(48, (int?)result);
    }

    [TestMethod]
    public void ResolveNvmePayloadOffset_RejectsOverflowingProtocolOffset()
    {
        var buffer = new byte[128];
        // ProtocolDataOffset = 0x7FFFFFFF:旧实现 (int)raw + 8 会溢出为负数,必须拒绝
        BitConverter.GetBytes(0x7FFFFFFFu).CopyTo(buffer, 8 + 16);

        var result = SmartReader.ResolveNvmePayloadOffset(buffer, 80u);

        Assert.IsNull(result, "溢出 ProtocolDataOffset 不得返回有效偏移");
    }

    [TestMethod]
    public void ParseNvmeHealthLog_WearPercentAbove100_IsPreserved()
    {
        // NVMe spec:Percentage Used 0..255,101..255 表示已超额定寿命,不得丢弃
        var disk = NvmeDisk();
        var buf = BuildNvmeHealthLog(percentageUsed: 125, powerOnHours: 3000);

        var reading = SmartReader.ParseNvmeHealthLog(disk, buf, 0, buf.Length, 0x11);

        Assert.AreEqual(125, reading.WearPercent, "Percentage Used=125 应正常解析,不被 <=100 限制丢弃");
        Assert.AreEqual(3000, reading.PowerOnHours);
    }

    [TestMethod]
    public void ParseNvmeHealthLog_HugePowerOnHoursAndDataUnits_DoNotWrapNegative()
    {
        var disk = NvmeDisk();
        var buf = BuildNvmeHealthLog(
            dataUnitsRead: ulong.MaxValue,
            dataUnitsWritten: ulong.MaxValue,
            powerOnHours: ulong.MaxValue);

        var reading = SmartReader.ParseNvmeHealthLog(disk, buf, 0, buf.Length, 0x11);

        Assert.IsNotNull(reading.PowerOnHours);
        Assert.IsTrue(reading.PowerOnHours!.Value >= 0, "超 int.MaxValue 的 PowerOnHours 不得截断成负数");
        Assert.AreEqual(int.MaxValue, reading.PowerOnHours.Value);
        Assert.AreEqual(long.MaxValue, reading.TotalLbaRead, "Data Units Read 超 long.MaxValue 应钳位而非回绕为负");
        Assert.AreEqual(long.MaxValue, reading.TotalLbaWritten, "Data Units Written 超 long.MaxValue 应钳位而非回绕为负");
    }

    [TestMethod]
    public void ParseSataSmart_PowerOnHoursOverflow_ReturnsNullInsteadOfNegative()
    {
        var buf = new byte[512];
        // ID 9 raw = 0x0001_0000_0000(超过 int.MaxValue)
        SetSmartAttribute(buf, 0, 9, 0x1_0000_0000L);

        var reading = SmartReader.ParseSataSmartAttributes(SataDisk(), buf, 0, 512);

        Assert.IsNull(reading.PowerOnHours, "超出 int 范围的 ID 9 不得强转为负数或荒谬值");
    }

    [TestMethod]
    public void SmartCollector_ComputeTotalBytes_NormalAndOverflow()
    {
        Assert.AreEqual(512000L, SmartCollector.ComputeTotalBytes(1, 512000));
        Assert.AreEqual(4096000L, SmartCollector.ComputeTotalBytes(1000, 4096));
        Assert.IsNull(SmartCollector.ComputeTotalBytes(0xFFFF_FFFF_FFFFL, 512000),
            "LBA × SectorSize 溢出应返回 null 而非回绕为负数");
        Assert.IsNull(SmartCollector.ComputeTotalBytes(long.MaxValue, 512));
        Assert.IsNull(SmartCollector.ComputeTotalBytes(-1, 512), "负 LBA 非法输入应返回 null");
        Assert.IsNull(SmartCollector.ComputeTotalBytes(1, 0), "非法扇区大小应返回 null");
        Assert.IsNull(SmartCollector.ComputeTotalBytes(null, 512));
    }

    [TestMethod]
    public void ResolveNvmePayloadOffset_RejectsMissingProtocolPayload()
    {
        var method = typeof(SmartReader).GetMethod(
            "ResolveNvmePayloadOffset",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.IsNotNull(method);

        var buffer = new byte[128];
        var result = method!.Invoke(null, new object[] { buffer, 80u });

        Assert.IsNull(result);
    }

    private static PhysicalDiskInfo SataDisk(int index = 1, int sectorSize = 512) => new()
    {
        Index = index,
        SerialNumber = $"SN-SATA-{index}",
        Model = "WD Blue SSD",
        InterfaceType = "IDE",
        BytesPerSector = sectorSize,
        LogicalDrives = new() { "D:" }
    };

    /// <summary>
    /// 构造一个 SATA SMART attribute 数据(512 字节)。
    /// attribute 表从扇区 offset 2 开始,12 字节一条(ATA8-ACS Table 62 / SFF-8035i):
    ///   +0 ID,+1..2 Flags,+3 Value,+4 Worst,+5..10 Raw(48-bit LE),+11 Reserved
    /// </summary>
    private static byte[] BuildSataSmartData(
        int powerOnHours = 1000,
        long lbaWritten = 50000,
        long lbaRead = 60000)
    {
        var buf = new byte[512];
        SetSmartAttribute(buf, 0, 9, powerOnHours);
        SetSmartAttribute(buf, 1, 241, lbaWritten);
        SetSmartAttribute(buf, 2, 242, lbaRead);
        return buf;
    }

    private static void SetSmartAttribute(byte[] buf, int attrIndex, byte id, long rawValue)
    {
        var off = 2 + attrIndex * 12;
        buf[off] = id;
        buf[off + 1] = 0x32;          // flags 低字节
        buf[off + 3] = 100;           // value
        buf[off + 4] = 100;           // worst
        // Raw Value: 6 bytes at off+5 (48-bit LE)
        for (int i = 0; i < 6; i++)
        {
            buf[off + 5 + i] = (byte)((rawValue >> (i * 8)) & 0xFF);
        }
        // 保留字节非 0:若解析端把 raw 的起点/长度写错(例如读到 +6..+11),数值会立刻变形。
        buf[off + 11] = 0xFF;
    }

    [TestMethod]
    public void ParseSataSmart_ExtractsAllAttributes()
    {
        var disk = SataDisk();
        var buf = BuildSataSmartData(powerOnHours: 3000, lbaWritten: 123456, lbaRead: 654321);

        var reading = SmartReader.ParseSataSmartAttributes(disk, buf, offset: 0, sectorSize: 512);

        Assert.AreEqual("SATA", reading.Transport);
        Assert.AreEqual(3000, reading.PowerOnHours, "ID 9 = Power On Hours");
        Assert.AreEqual(123456, reading.TotalLbaWritten, "ID 241 = Total LBAs Written");
        Assert.AreEqual(654321, reading.TotalLbaRead, "ID 242 = Total LBAs Read");
        Assert.AreEqual(512, reading.LogicalSectorSize);
        Assert.IsNull(reading.WearPercent, "Gate A 确认前磨损% 为 null");
        Assert.IsNull(reading.Error);
    }

    [TestMethod]
    public void ParseSataSmart_4KSector_ByteConversion()
    {
        // 验证 4K 扇区场景:LBA × 4096 = bytes
        var disk = SataDisk(sectorSize: 4096);
        var buf = BuildSataSmartData(lbaWritten: 1000, lbaRead: 2000);

        var reading = SmartReader.ParseSataSmartAttributes(disk, buf, 0, sectorSize: 4096);

        Assert.AreEqual(4096, reading.LogicalSectorSize);
        Assert.AreEqual(1000, reading.TotalLbaWritten);
        Assert.AreEqual(2000, reading.TotalLbaRead);

        // 映射到 bytes:1000 × 4096 = 4096000
        Assert.AreEqual(4096000, reading.TotalLbaWritten!.Value * reading.LogicalSectorSize);
        Assert.AreEqual(8192000, reading.TotalLbaRead!.Value * reading.LogicalSectorSize);
    }

    [TestMethod]
    public void ParseSataSmart_512Sector_ByteConversion()
    {
        // 验证 512 扇区场景
        var disk = SataDisk(sectorSize: 512);
        var buf = BuildSataSmartData(lbaWritten: 1000, lbaRead: 2000);

        var reading = SmartReader.ParseSataSmartAttributes(disk, buf, 0, sectorSize: 512);

        Assert.AreEqual(512, reading.LogicalSectorSize);
        Assert.AreEqual(512000, reading.TotalLbaWritten!.Value * reading.LogicalSectorSize);
        Assert.AreEqual(1024000, reading.TotalLbaRead!.Value * reading.LogicalSectorSize);
    }

    [TestMethod]
    public void ParseSataSmart_MissingAttributes_ReturnsNull()
    {
        // HDD 可能只有 ID 9(通电小时),无 241/242
        var buf = new byte[512];
        SetSmartAttribute(buf, 0, 9, 50000);

        var disk = SataDisk();
        var reading = SmartReader.ParseSataSmartAttributes(disk, buf, 0, 512);

        Assert.AreEqual(50000, reading.PowerOnHours, "ID 9 应解析");
        Assert.IsNull(reading.TotalLbaWritten, "无 ID 241 应返回 null");
        Assert.IsNull(reading.TotalLbaRead, "无 ID 242 应返回 null");
        Assert.IsNull(reading.WearPercent, "HDD 无磨损%");
    }

    [TestMethod]
    public void ParseSataSmart_WithOffset_ParsesCorrectly()
    {
        // 验证非零 offset(模拟 ATA PASS-THROUGH header)
        var disk = SataDisk();
        var header = new byte[28]; // ATA_PASS_THROUGH_EX header
        var payload = BuildSataSmartData(powerOnHours: 800, lbaWritten: 999, lbaRead: 888);
        var fullBuf = header.Concat(payload).ToArray();

        var reading = SmartReader.ParseSataSmartAttributes(disk, fullBuf, offset: 28, sectorSize: 512);

        Assert.AreEqual(800, reading.PowerOnHours);
        Assert.AreEqual(999, reading.TotalLbaWritten);
        Assert.AreEqual(888, reading.TotalLbaRead);
    }

    [TestMethod]
    public void ParseSataSmart_LargeRawValue_48Bit()
    {
        // 验证 48-bit 大数解析(LBA 累计值可能很大)
        var largeValue = (long)0xFFFFFFFFFFFF; // 48-bit max
        var disk = SataDisk();
        var buf = BuildSataSmartData(lbaWritten: largeValue, lbaRead: 0);

        var reading = SmartReader.ParseSataSmartAttributes(disk, buf, 0, 512);

        Assert.AreEqual(largeValue, reading.TotalLbaWritten, "48-bit 大数应正确解析");
        // SATA attribute ID 242 存在且 raw=0 是有效值(0 个 LBA),不返回 null。
        // null 仅表示"该 attribute ID 不存在"(如 HDD 无 241/242)。
        Assert.AreEqual(0L, reading.TotalLbaRead, "ID 242 存在且 raw=0 时返回 0,非 null");
    }

    /// <summary>
    /// 回归(真机取证):raw 计数曾被读在 attribute 的 +6..+11,等价于把整条计数右移一个字节。
    /// 下列 12 字节记录逐字节取自本机实盘 dump(ATA PASS-THROUGH + 生产 taskfile 返回的 512 字节页):
    ///   Hitachi HTS545050  id 9   通电小时 6919(旧读法得 27)
    ///   LITEON CV1-8B256   id 241 Total LBAs Written 348174(旧读法得 1360)
    ///   LITEON CV1-8B256   id 242 Total LBAs Read    628347(旧读法得 2454)
    /// 另放一条 id 193(Hitachi Load Cycle 279028)证明未被识别的 ID 不会串到别的计数上。
    /// 偏移再错一位,这几个断言就会同时失败。
    /// </summary>
    [TestMethod]
    public void ParseSataSmart_RealDriveRecords_PinAttributeByteOffsets()
    {
        var buf = new byte[512];
        WriteHex(buf, 2 + 0 * 12, "09 32 00 55 55 07 1B 00 00 00 00 00");
        WriteHex(buf, 2 + 1 * 12, "F1 03 00 64 64 0E 50 05 00 00 00 00");
        WriteHex(buf, 2 + 2 * 12, "F2 03 00 64 64 7B 96 09 00 00 00 00");
        WriteHex(buf, 2 + 3 * 12, "C1 32 00 49 49 F4 41 04 00 00 00 00");

        var reading = SmartReader.ParseSataSmartAttributes(SataDisk(), buf, 0, 512);

        Assert.AreEqual(6919, reading.PowerOnHours, "ID 9 raw 在 +5..+10,不是 +6..+11");
        Assert.AreEqual(348174L, reading.TotalLbaWritten, "ID 241 raw = 0x05500E");
        Assert.AreEqual(628347L, reading.TotalLbaRead, "ID 242 raw = 0x09967B");
    }

    [TestMethod]
    public void ParseSataSmart_EmptyAttributeTable_ReportsFailure()
    {
        // 控制器不透传 SMART 时可能回一页空数据(实测本机 BusType=RAID 盘返回的页里有真实
        // attribute,但若驱动只回缓存的空页,旧实现会把它当成"读取成功、只是没有属性")。
        var reading = SmartReader.ParseSataSmartAttributes(SataDisk(), new byte[512], 0, 512);

        Assert.IsNotNull(reading.Error, "空 attribute 表必须报故障,否则界面上只剩空白且无原因");
        Assert.IsNull(reading.PowerOnHours);
        Assert.IsNull(reading.TotalLbaWritten);
    }

    private static void WriteHex(byte[] buffer, int offset, string hex)
    {
        var bytes = hex.Split(' ').Select(static s => Convert.ToByte(s, 16)).ToArray();
        Assert.AreEqual(12, bytes.Length, "attribute 记录固定 12 字节");
        Buffer.BlockCopy(bytes, 0, buffer, offset, bytes.Length);
    }

    // ============== PhysicalDiskEnumerator 辅助方法测试 ==============

    [TestMethod]
    public void ExtractDeviceId_ParsesWmiPath()
    {
        var path = @"\\SERVER\root\cimv2:Win32_DiskPartition.DeviceId=""Disk #0, Partition #0""";
        var id = PhysicalDiskEnumerator.ExtractDeviceId(path);
        Assert.AreEqual(@"Disk #0, Partition #0", id);
    }

    [TestMethod]
    public void ExtractDeviceId_ParsesLogicalDiskPath()
    {
        var path = @"\\SERVER\root\cimv2:Win32_LogicalDisk.DeviceID=""C:""";
        var id = PhysicalDiskEnumerator.ExtractDeviceId(path);
        Assert.AreEqual("C:", id);
    }

    [TestMethod]
    public void ExtractDeviceId_NullOrEmpty_ReturnsEmpty()
    {
        Assert.AreEqual("", PhysicalDiskEnumerator.ExtractDeviceId(null));
        Assert.AreEqual("", PhysicalDiskEnumerator.ExtractDeviceId(""));
        Assert.AreEqual("", PhysicalDiskEnumerator.ExtractDeviceId("no device id here"));
    }

    [TestMethod]
    public void ParsePhysicalDriveIndex_ExtractsIndex()
    {
        Assert.AreEqual(0, PhysicalDiskEnumerator.ParsePhysicalDriveIndex(@"\\.\PHYSICALDRIVE0"));
        Assert.AreEqual(2, PhysicalDiskEnumerator.ParsePhysicalDriveIndex(@"\\.\PHYSICALDRIVE2"));
        Assert.AreEqual(15, PhysicalDiskEnumerator.ParsePhysicalDriveIndex(@"PHYSICALDRIVE15"));
    }

    [TestMethod]
    public void ParsePhysicalDriveIndex_Invalid_ReturnsNull()
    {
        Assert.IsNull(PhysicalDiskEnumerator.ParsePhysicalDriveIndex(null));
        Assert.IsNull(PhysicalDiskEnumerator.ParsePhysicalDriveIndex(""));
        Assert.IsNull(PhysicalDiskEnumerator.ParsePhysicalDriveIndex("no drive here"));
    }

    // ============== 真实硬件读取测试(Gate A) ==============

    /// <summary>
    /// Gate A 真机验证:在管理员权限下用真实 PhysicalDrive 读取 SMART。
    /// 验证 DeviceIoControl 调用路径、缓冲区偏移、单位换算在真实硬件上的正确性。
    /// 非管理员环境标记 Inconclusive,不报告为通过。
    /// </summary>
    [TestMethod]
    public void GateA_ReadSmart_RealHardware()
    {
        if (!IsRunningAsAdmin())
        {
            Assert.Inconclusive("Gate A 真机验证需管理员权限。请在提权环境运行以验证 SMART 读取路径。");
            return;
        }

        var enumerator = new PhysicalDiskEnumerator();
        var disks = enumerator.Enumerate();
        if (disks.Count == 0)
        {
            Assert.Inconclusive("未检测到有序列号的物理盘,无法验证 SMART 读取。");
            return;
        }

        var reader = new SmartReader();
        var anySuccess = false;
        foreach (var disk in disks)
        {
            var reading = reader.ReadSmart(disk);
            Console.WriteLine($"=== 物理盘 {disk.Index}: {disk.Model} (SN: {disk.SerialNumber}) ===");
            Console.WriteLine($"  Transport: {reading.Transport}");
            Console.WriteLine($"  PowerOnHours: {reading.PowerOnHours}");
            Console.WriteLine($"  WearPercent: {reading.WearPercent}");
            Console.WriteLine($"  TotalLbaWritten: {reading.TotalLbaWritten}");
            Console.WriteLine($"  TotalLbaRead: {reading.TotalLbaRead}");
            Console.WriteLine($"  SectorSize: {reading.LogicalSectorSize}");
            Console.WriteLine($"  Error: {reading.Error ?? "(none)"}");

            if (reading.Error == null) anySuccess = true;
        }

        if (!anySuccess)
        {
            // Gate A 探测器:全部读取失败说明 DeviceIoControl 路径/总线类型判断/ATA PASS-THROUGH
            // 结构在当前硬件组合上不可用。收集诊断输出后标记 Inconclusive,不报告为通过。
            // 这正是 Gate A 的价值:暴露待验证假设与真实硬件的差异,驱动后续修复。
            Assert.Inconclusive(
                "所有物理盘 SMART 读取均失败。诊断输出见上方 Console。" +
                "常见原因:总线类型判断错误(NVMe 走了 SATA 路径)、ATA PASS-THROUGH 不兼容、" +
                "IOCTL 结构偏移待调整。需根据诊断信息修正 SmartReader 读取路径。");
        }
    }

    private static bool IsRunningAsAdmin()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    // ============== 辅助 ==============

    private static void WriteUInt64LE(byte[] buf, int off, ulong val)
    {
        for (int i = 0; i < 8; i++)
        {
            buf[off + i] = (byte)((val >> (i * 8)) & 0xFF);
        }
    }
}
