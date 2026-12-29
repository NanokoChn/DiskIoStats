using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiskIoStats.TraceHost.Smart;

/// <summary>
/// SMART 只读读取器:通过 DeviceIoControl P/Invoke 读取 NVMe Health Log / SATA SMART 属性。
///
/// **Gate A 依赖**:真实硬件读取路径(NVMe IOCTL 结构、SATA ATA PASS-THROUGH、单位换算倍率)
/// 必须在 Phase 0 Gate A 真机验证后定型。以下实现中的 P/Invoke 结构和解析逻辑基于
/// Windows SDK / NVMe spec 的待验证假设,Gate A 验证后可能需调整。
///
/// 设计要点:
/// - 解析方法为 internal static,供单元测试用 fake 缓冲区验证(无需真实硬件)。
/// - 读取失败返回带 Error 的 reading,不抛异常。
/// - 缺属性返回 null(分层降级)。
/// </summary>
public sealed class SmartReader
{
    // ============== P/Invoke 常量与结构 ==============

    private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
    private const uint IOCTL_ATA_PASS_THROUGH = 0x0004D02C;
    private const uint SMART_RCV_DRIVE_DATA = 0x0007C088;
    private const uint IOCTL_SCSI_MINIPORT = 0x0004D008;
    private const uint IOCTL_SCSI_MINIPORT_READ_SMART_ATTRIBS = 0x001B0502;

    /// <summary>
    /// SRB_IO_CONTROL(标准 WDK ntddscsi.h 定义,总大小 28 字节):
    ///   HeaderLength  @ 0  (ULONG,= 28)
    ///   Signature[8]  @ 4  ("SCSIDISK")
    ///   Timeout       @ 12 (ULONG,单位:秒)
    ///   ControlCode   @ 16 (IOCTL_SCSI_MINIPORT_READ_SMART_ATTRIBS)
    ///   ReturnCode    @ 20 (驱动回填)
    ///   Length        @ 24 (紧随 SRB_IO_CONTROL 之后的数据区字节数)
    /// 旧实现误按 92 字节布局构造且字段整体错位 4 字节,任何实现该 IOCTL 的适配器都不会接受。
    /// 本机(Intel RST,3 块盘 BusType=RAID)对 IOCTL_SCSI_MINIPORT 直接返回
    /// 1306 ERROR_INVALID_FUNCTION,故本路径只按官方头定义修正,未能端到端实机验证。
    /// </summary>
    internal const int SrbIoControlSize = 28;
    // SENDCMDOUTPARAMS 紧随 SRB_IO_CONTROL:+0 为 cBufferSize(4 字节),+4 为 DriverStatus.bDriverError
    internal const int ScsiMiniportDriverErrorOffset = SrbIoControlSize + 4;
    private const uint MiniportTimeoutSeconds = 60;

    // STORAGE_PROPERTY_ID 枚举(Windows SDK winioctl.h)
    // 微软文档证实:49=StorageAdapterProtocolSpecificProperty(适配器),50=StorageDeviceProtocolSpecificProperty(设备)
    private const uint StorageDeviceProperty = 0;
    private const uint StorageAdapterProperty = 1;
    private const uint StorageAdapterProtocolSpecificProperty = 49; // 0x31,适配器/控制器级协议属性
    private const uint StorageDeviceProtocolSpecificProperty = 50; // 0x32,设备级协议属性

    // STORAGE_PROTOCOL_TYPE 枚举
    private const uint ProtocolTypeNvme = 3;
    private const uint ProtocolTypeAta = 2;
    private const uint BusTypeAta = 0x03;
    private const uint BusTypeRaid = 0x08;
    private const uint BusTypeSata = 0x0B;
    private const uint BusTypeNvme = 0x11;

    // STORAGE_PROTOCOL_NVME_DATA_TYPE 枚举(微软文档证实:Unknown=0, Identify=1, LogPage=2, Feature=3, LogPageEx=4, FeatureEx=5)
    private const uint NvmeDataTypeLogPage = 2;

    // NVMe Health Log Page ID
    private const byte NVME_HEALTH_LOG_PAGE = 0x02;

    // ============== 公共读取入口 ==============

    /// <summary>
    /// 读取指定物理盘的 SMART 属性。失败返回带 Error 的 reading,不抛异常。
    /// </summary>
    public SmartDiskReading ReadSmart(PhysicalDiskInfo disk)
    {
        try
        {
            using var handle = OpenPhysicalDrive(disk.Index);
            if (handle.IsInvalid)
            {
                // 不只是"没提权":盘被其他驱动独占时同样是 access denied,带上错误码才能区分。
                var openError = Marshal.GetLastWin32Error();
                return ErrorReading(
                    disk,
                    $"无法打开 PhysicalDrive{disk.Index}(Win32 error={openError},需管理员权限且盘未被独占)");
            }

            // 1. 查询总线类型判断 NVMe / SATA
            var busType = QueryBusType(handle);
            var transport = SelectTransport(busType);

            if (transport == "NVMe")
            {
                return ReadNvmeSmart(disk, handle, busType);
            }
            if (transport == "SATA")
            {
                return ReadSataWithFallback(disk, handle);
            }

            // RAID/SCSI/Unknown 不能假定是 SATA：先探测 NVMe 协议查询，
            // 再探测修正后的 ATA pass-through，并保留两条失败原因。
            return ProbeSmartTransports(disk, handle, busType);
        }
        catch (Exception ex)
        {
            return ErrorReading(disk, ex.Message);
        }
    }

    // ============== NVMe 读取 ==============

    /// <summary>
    /// NVMe SMART 读取:通过 StorageDeviceProtocolSpecificProperty(50) 请求 Health Log Page (0x02),
    /// 失败时回退到 StorageAdapterProtocolSpecificProperty(49) 重试(见 <see cref="ReadNvmeSmart"/> 注释)。
    ///
    /// **Gate A 待验证**:
    /// - PropertyId=50 (StorageDeviceProtocolSpecificProperty) / 49 (StorageAdapterProtocolSpecificProperty)
    ///   在目标 Windows 版本可用性(两级别已互为 fallback,1306 控制器的兼容问题由 Adapter 级兜底)
    /// - 返回缓冲区中 protocol-specific data header 的实际偏移
    /// - Health Log Page 有效载荷起始偏移
    /// - Data Units 的字节单位倍率(NVMe spec 定义为千个 512 字节块,但需实机确认)
    ///
    /// 结构布局(微软 SDK winioctl.h / WDK ntddstor.h 官方定义):
    /// STORAGE_PROPERTY_QUERY: PropertyId(4) + QueryType(4) = 8 bytes
    /// STORAGE_PROTOCOL_SPECIFIC_DATA(位于 STORAGE_PROPERTY_QUERY 的 AdditionalParameters,共 10 字段 = 40 bytes):
    ///   ProtocolType(4) + DataType(4) + ProtocolDataRequestValue(4) +
    ///   ProtocolDataRequestSubValue(4) + ProtocolDataOffset(4) + ProtocolDataLength(4) +
    ///   FixedProtocolReturnData(4) + ProtocolDataRequestSubValue2/3/4(12)
    /// ProtocolDataOffset 指明从 STORAGE_PROTOCOL_SPECIFIC_DATA 起始到数据载荷的偏移,典型值 = sizeof(结构) = 40。
    /// </summary>
    internal static string SelectTransport(uint busType)
    {
        return busType switch
        {
            BusTypeNvme => "NVMe",
            BusTypeAta or BusTypeSata => "SATA",
            BusTypeRaid => "Probe",
            _ => "Probe"
        };
    }

    private SmartDiskReading ProbeSmartTransports(
        PhysicalDiskInfo disk,
        SafeFileHandle handle,
        uint busType)
    {
        var nvme = ReadNvmeSmart(disk, handle, busType);
        if (nvme.Error is null)
        {
            return nvme;
        }

        var ata = ReadSataWithFallback(disk, handle);
        if (ata.Error is null)
        {
            return ata;
        }

        return ErrorReading(
            disk,
            $"SMART probe failed (BusType={busType}): NVMe={nvme.Error}; ATA={ata.Error}");
    }

    internal static int? ResolveNvmePayloadOffset(byte[] outputBuffer, uint bytesReturned)
    {
        const int descriptorHeaderSize = 8;
        const int protocolSpecificDataSize = 40;
        const int protocolDataOffsetField = descriptorHeaderSize + 16;

        if (bytesReturned < descriptorHeaderSize + protocolSpecificDataSize ||
            outputBuffer.Length < descriptorHeaderSize + protocolSpecificDataSize)
        {
            return null;
        }

        var protocolDataOffset = ReadUInt32LE(outputBuffer, protocolDataOffsetField);
        if (protocolDataOffset < protocolSpecificDataSize)
        {
            return null;
        }

        // 全程 ulong 计算,防止恶意/损坏的 ProtocolDataOffset(如 0x7FFFFFFF)导致 int 溢出为负。
        var payloadOffset = (ulong)descriptorHeaderSize + protocolDataOffset;
        var usableLength = Math.Min(bytesReturned, (uint)outputBuffer.Length);
        if (payloadOffset > usableLength || payloadOffset > int.MaxValue)
        {
            return null;
        }

        return (int)payloadOffset;
    }

    /// <summary>
    /// NVMe SMART 读取:通过 StorageDeviceProtocolSpecificProperty(50) 请求 Health Log Page (0x02);
    /// 失败时用 StorageAdapterProtocolSpecificProperty(49) 重试一次(Device→Adapter 双级别 fallback)。
    ///
    /// **双级别 fallback 原因**:部分存储控制器/驱动对设备级(50)协议属性查询返回
    /// error=1306 (ERROR_REVISION_MISMATCH),但对适配器/控制器级(49)可正常返回同一 Health Log。
    /// 权威参考:CrystalDiskInfo 用 PhysicalDrive 句柄 + Adapter 级(49)查询可正常工作,
    /// smartmontools/systeminformer 用 Device 级(50),两者都有效——驱动实现有差异,
    /// 因此两个级别各试一次是标准做法。输出布局两级别一致(8 字节头 + PSD 40 字节 + payload)。
    ///
    /// 两级都失败时返回合并错误,保留两条失败原因(含 DeviceIoControl error 码)便于真机诊断。
    /// </summary>
    private SmartDiskReading ReadNvmeSmart(PhysicalDiskInfo disk, SafeFileHandle handle, uint busType)
    {
        var devReading = QueryNvmeHealthLog(disk, handle, busType, StorageDeviceProtocolSpecificProperty);
        if (devReading.Error is null)
        {
            return devReading;
        }

        var adpReading = QueryNvmeHealthLog(disk, handle, busType, StorageAdapterProtocolSpecificProperty);
        if (adpReading.Error is null)
        {
            return adpReading;
        }

        return ErrorReading(
            disk,
            $"NVMe Health Log 读取失败: Device={devReading.Error}; Adapter={adpReading.Error}");
    }

    /// <summary>
    /// 以指定属性级别(50=Device / 49=Adapter)通过 IOCTL_STORAGE_QUERY_PROPERTY 查询 NVMe Health Log Page (0x02)。
    /// 请求/响应布局与解析逻辑与属性级别无关,由 <paramref name="propertyId"/> 区分。
    /// </summary>
    private SmartDiskReading QueryNvmeHealthLog(
        PhysicalDiskInfo disk, SafeFileHandle handle, uint busType, uint propertyId)
    {
        // STORAGE_PROTOCOL_SPECIFIC_DATA 布局(10 字段 = 40 bytes,WDK ntddstor.h 官方定义)
        const int ProtocolSpecificDataSize = 40;
        const int HealthLogDataSize = 512;
        // in buffer = STORAGE_PROPERTY_QUERY + STORAGE_PROTOCOL_SPECIFIC_DATA + Health Log 数据区。
        // 注意:STORAGE_PROPERTY_QUERY 的 C sizeof = 12(AdditionalParameters[1] 后有 3 字节对齐 padding),
        // 但驱动按 AdditionalParameters 字段偏移(8)定位 PSD,故 PSD 仍从 offset 8 开始(与
        // systeminformer/smartmontools/CrystalDiskInfo 一致)。
        // METHOD_BUFFERED 单缓冲下,驱动会校验请求结构能否容纳 ProtocolDataLength 声明的数据区,
        // 因此 in buffer 必须 = 8 + 40 + 512 = 560(systeminformer/smartmontools/nvme-cli 均此布局)。
        // 旧实现仅 8+40=48 字节,在部分存储驱动上返回 error=1306(ERROR_REVISION_MISMATCH)。
        var querySize = 8 + ProtocolSpecificDataSize + HealthLogDataSize; // 560
        var queryBuffer = new byte[querySize];

        // STORAGE_PROPERTY_QUERY: PropertyId(4) + QueryType(4)
        WriteUInt32(queryBuffer, 0, propertyId);
        WriteUInt32(queryBuffer, 4, 0); // QueryType = PropertyStandardQuery

        // STORAGE_PROTOCOL_SPECIFIC_DATA 起始 offset = 8(AdditionalParameters 字段,驱动解析位置)
        const int PsdOffset = 8;
        //   ProtocolType(4)
        WriteUInt32(queryBuffer, PsdOffset + 0, ProtocolTypeNvme);
        //   DataType(4): LogPage
        WriteUInt32(queryBuffer, PsdOffset + 4, NvmeDataTypeLogPage);
        //   ProtocolDataRequestValue(4): NVMe Log Page ID
        WriteUInt32(queryBuffer, PsdOffset + 8, NVME_HEALTH_LOG_PAGE);
        //   ProtocolDataRequestSubValue(4): 0(可选,Log Page 不需要)
        WriteUInt32(queryBuffer, PsdOffset + 12, 0);
        //   ProtocolDataOffset(4): 数据载荷从 ProtocolSpecificData 起始的偏移 = sizeof(结构)
        WriteUInt32(queryBuffer, PsdOffset + 16, ProtocolSpecificDataSize);
        //   ProtocolDataLength(4): 请求的 Health Log Page 最大 512 字节
        WriteUInt32(queryBuffer, PsdOffset + 20, 512);
        //   FixedProtocolDataLength(4) + ProtocolDataDescriptor(4) + ProtocolSpecificData(4) + ProtocolSubData[4](16) = 0

        // 输出缓冲区:STORAGE_DEVICE_PROTOCOL_SPECIFIC_DATA_DESCRIPTOR
        //   STORAGE_DESCRIPTOR_HEADER(8: Version + Size) + STORAGE_PROTOCOL_SPECIFIC_DATA(40) + 数据载荷
        var outputBuffer = new byte[4096];
        var bytesReturned = 0u;

        var ok = DeviceIoControl(
            handle, IOCTL_STORAGE_QUERY_PROPERTY,
            queryBuffer, queryBuffer.Length,
            outputBuffer, outputBuffer.Length,
            out bytesReturned, IntPtr.Zero);

        if (!ok)
        {
            var err = Marshal.GetLastWin32Error();
            return ErrorReading(disk, $"NVMe Health Log 读取失败(DeviceIoControl error={err})");
        }

        // **Gate A 待验证偏移**:输出布局为 STORAGE_DESCRIPTOR_HEADER(8) + STORAGE_PROTOCOL_SPECIFIC_DATA(40),
        // 之后才是 Health Log Page 有效载荷。ProtocolDataOffset 字段(输出中 offset 8+16=24)应指向
        // 从 ProtocolSpecificData 起始到数据载荷的偏移。
        // 首选:直接从输出缓冲区读取 ProtocolDataOffset 确定实际 payload 起始。
        var resolvedPayloadOffset = ResolveNvmePayloadOffset(outputBuffer, bytesReturned);
        if (!resolvedPayloadOffset.HasValue)
        {
            return ErrorReading(disk, "NVMe Health Log 协议数据偏移无效");
        }

        var payloadOffset = resolvedPayloadOffset.Value;

        if (bytesReturned < payloadOffset + 64) // Health Log 至少需要前 64 字节
        {
            return ErrorReading(disk, "NVMe Health Log 返回数据过短");
        }

        return ParseNvmeHealthLog(disk, outputBuffer, payloadOffset, (int)bytesReturned - payloadOffset, busType);
    }

    /// <summary>
    /// 解析 NVMe Health Log Page(Identify Controller log page 0x02)。
    ///
    /// NVMe spec Health Log Page 布局(相对 payload offset):
    ///   byte 0:    Critical Warning
    ///   byte 1-2:  Temperature (Kelvin)
    ///   byte 3:    Available Spare
    ///   byte 4:    Available Spare Threshold
    ///   byte 5:    Percentage Used
    ///   byte 6-9:  Endurance Group Critical Warning Summary
    ///   byte 32-47: Data Units Read (128-bit little-endian, units of 512 bytes)
    ///   byte 48-63: Data Units Written (128-bit little-endian, units of 512 bytes)
    ///   byte 64-79: Host Read Commands
    ///   byte 80-95: Host Write Commands
    ///   byte 96-111: Controller Busy Time
    ///   byte 112-127: Power Cycles
    ///   byte 128-135: Power On Hours
    ///   byte 176-183: Unsafe Shutdowns
    ///
    /// **Gate A 待验证**:偏移和 128 位计数解析规则需用真实 NVMe 盘确认。
    /// </summary>
    internal static SmartDiskReading ParseNvmeHealthLog(
        PhysicalDiskInfo disk, byte[] buffer, int offset, int length, uint busType)
    {
        if (length < 136) // 至少需要到 Power On Hours
        {
            return ErrorReading(disk, "NVMe Health Log 有效载荷过短(<136 bytes)");
        }

        int? powerOnHours = null;
        int? wearPercent = null;
        long? dataUnitsRead = null;
        long? dataUnitsWritten = null;

        // Percentage Used (byte 5):NVMe spec 定义为 0..255,101..255 表示已超额定寿命(磨损 >100%)
        wearPercent = buffer[offset + 5];

        // Power On Hours (byte 128-135):64-bit little-endian
        // 超出 int.MaxValue 时钳位,避免无检查强转成负数
        var powerOnHoursRaw = ReadUInt64LE(buffer, offset + 128);
        powerOnHours = powerOnHoursRaw > int.MaxValue ? int.MaxValue : (int)powerOnHoursRaw;

        // Data Units Read (byte 32-47):128-bit LE,取低 64 位
        // Data Units Written (byte 48-63):128-bit LE,取低 64 位
        // NVMe spec:Data Units 单位为"千个 512 字节块"(bytes = units × 512000)。
        // **Gate A 待验证**:用已知写入量交叉确认此倍率。
        if (length >= 64)
        {
            var dur = ReadUInt64LE(buffer, offset + 32);
            if (dur > 0) dataUnitsRead = dur > long.MaxValue ? long.MaxValue : (long)dur;

            var duw = ReadUInt64LE(buffer, offset + 48);
            if (duw > 0) dataUnitsWritten = duw > long.MaxValue ? long.MaxValue : (long)duw;
        }

        // 采集 DTO 统一用 TotalLbaWritten/Read + LogicalSectorSize 表达:
        // NVMe Data Units 存入 TotalLba*,LogicalSectorSize = 512000(千个 512 字节块 × 1000),
        // 映射到 IPC 时 TotalLba × SectorSize = bytes,公式与 SATA 统一。
        // Gate A 验证后若倍率不同,只需改此常量。
        const int NvmeDataUnitSectorSize = 512000;
        return new SmartDiskReading
        {
            PhysicalIndex = disk.Index,
            SerialNumber = disk.SerialNumber,
            Model = disk.Model,
            InterfaceType = disk.InterfaceType,
            LogicalDrives = disk.LogicalDrives,
            PowerOnHours = powerOnHours,
            WearPercent = wearPercent,
            TotalLbaWritten = dataUnitsWritten,
            TotalLbaRead = dataUnitsRead,
            LogicalSectorSize = NvmeDataUnitSectorSize,
            Transport = "NVMe",
            Error = null
        };
    }

    // ============== SATA 读取 ==============

    /// <summary>
    /// SATA SMART 读取:通过 ATA PASS-THROUGH 获取 512 字节 SMART attribute 数据。
    ///
    /// **Gate A 待验证**:
    /// - ATA PASS-THROUGH 结构在目标主板/控制器上的兼容性
    /// - 磨损% 对应的 attribute ID(177/231/233 厂商差异)
    /// - 逻辑扇区大小(512 或 4096)
    /// </summary>
    private SmartDiskReading ReadSataWithFallback(PhysicalDiskInfo disk, SafeFileHandle handle)
    {
        var ata = ReadSataSmart(disk, handle);
        if (ata.Error is null)
        {
            return ata;
        }

        var legacy = ReadLegacySmart(disk, handle);
        if (legacy.Error is null)
        {
            return legacy;
        }

        var miniport = ReadScsiMiniportSmart(disk, handle);
        if (miniport.Error is null)
        {
            return miniport;
        }

        return ErrorReading(
            disk,
            $"SATA SMART paths failed: ATA={ata.Error}; SMART_RCV={legacy.Error}; SCSI_MINIPORT={miniport.Error}");
    }

    private SmartDiskReading ReadLegacySmart(PhysicalDiskInfo disk, SafeFileHandle handle)
    {
        var inputBuffer = BuildSmartRcvDriveDataRequest();
        var outputBuffer = new byte[16 + 512]; // sizeof(SENDCMDOUTPARAMS) - 1 + 512
        var bytesReturned = 0u;

        var ok = DeviceIoControl(
            handle,
            SMART_RCV_DRIVE_DATA,
            inputBuffer,
            inputBuffer.Length,
            outputBuffer,
            outputBuffer.Length,
            out bytesReturned,
            IntPtr.Zero);

        if (!ok)
        {
            var err = Marshal.GetLastWin32Error();
            return ErrorReading(disk, $"SMART_RCV_DRIVE_DATA 读取失败(DeviceIoControl error={err})");
        }

        if (bytesReturned < outputBuffer.Length)
        {
            return ErrorReading(disk, $"SMART_RCV_DRIVE_DATA 返回数据过短({bytesReturned})");
        }

        var driverError = outputBuffer[4];
        var ideError = outputBuffer[5];
        if (driverError != 0)
        {
            return ErrorReading(
                disk,
                $"SMART_RCV_DRIVE_DATA 驱动拒绝(DriverError=0x{driverError:X2}, IDEError=0x{ideError:X2})");
        }

        return ParseSataSmartAttributes(disk, outputBuffer, 16, disk.BytesPerSector);
    }

    private SmartDiskReading ReadScsiMiniportSmart(PhysicalDiskInfo disk, SafeFileHandle handle)
    {
        var buffer = BuildScsiMiniportSmartRequest();
        var bytesReturned = 0u;

        var ok = DeviceIoControl(
            handle,
            IOCTL_SCSI_MINIPORT,
            buffer,
            buffer.Length,
            buffer,
            buffer.Length,
            out bytesReturned,
            IntPtr.Zero);

        if (!ok)
        {
            var err = Marshal.GetLastWin32Error();
            return ErrorReading(disk, $"SCSI_MINIPORT SMART 读取失败(DeviceIoControl error={err})");
        }

        var returnCode = ReadUInt32LE(buffer, 20);
        if (returnCode != 0)
        {
            return ErrorReading(disk, $"SCSI_MINIPORT SMART 驱动返回错误(0x{returnCode:X8})");
        }

        // SENDCMDOUTPARAMS(ntddscsi.h)紧跟 SRB_IO_CONTROL:
        // 偏移 +0 为 SENDCMDOUTPARAMS.cBufferSize(4 字节),+4 为 DriverStatus.bDriverError(与 ReadLegacySmart 对齐)。
        // 不能读 buffer[SrbIoControlSize](那是 SENDCMDOUTPARAMS.cBufferSize 的低字节)。
        var driverError = buffer[ScsiMiniportDriverErrorOffset];
        if (driverError != 0)
        {
            return ErrorReading(
                disk,
                $"SCSI_MINIPORT SMART 驱动拒绝(DriverError=0x{driverError:X2})");
        }

        const int payloadOffset = SrbIoControlSize + 16; // SRB_IO_CONTROL + (sizeof(SENDCMDOUTPARAMS) - 1)
        if (buffer.Length < payloadOffset + 512)
        {
            return ErrorReading(disk, $"SCSI_MINIPORT SMART 返回缓冲区过短({buffer.Length})");
        }

        if (bytesReturned < payloadOffset + 512)
        {
            return ErrorReading(disk, $"SCSI_MINIPORT SMART 返回数据过短({bytesReturned})");
        }

        return ParseSataSmartAttributes(disk, buffer, payloadOffset, disk.BytesPerSector);
    }

    internal static byte[] BuildSmartRcvDriveDataRequest()
    {
        var buffer = new byte[32]; // sizeof(SENDCMDINPARAMS) - 1
        WriteUInt32(buffer, 0, 512);
        WriteSmartTaskFile(buffer, 4);
        return buffer;
    }

    internal static byte[] BuildScsiMiniportSmartRequest()
    {
        const int sendCmdInputSizeWithoutBuffer = 32;
        const int dataLength = 512;
        var buffer = new byte[SrbIoControlSize + sendCmdInputSizeWithoutBuffer + dataLength];

        // SRB_IO_CONTROL(ntddscsi.h,28 字节)标准字段布局:
        // HeaderLength@0=28, Signature[8]@4="SCSIDISK", Timeout@12(秒), ControlCode@16, ReturnCode@20, Length@24
        WriteUInt32(buffer, 0, SrbIoControlSize);
        System.Text.Encoding.ASCII.GetBytes("SCSIDISK").CopyTo(buffer, 4);
        WriteUInt32(buffer, 12, MiniportTimeoutSeconds);
        WriteUInt32(buffer, 16, IOCTL_SCSI_MINIPORT_READ_SMART_ATTRIBS);
        WriteUInt32(buffer, 20, 0); // ReturnCode,由驱动回填
        WriteUInt32(buffer, 24, (uint)(sendCmdInputSizeWithoutBuffer + dataLength));

        // 紧随 SRB_IO_CONTROL 之后: SENDCMDINPARAMS(cBufferSize @ 28, irDriveRegs @ 32)
        WriteUInt32(buffer, SrbIoControlSize, dataLength);
        WriteSmartTaskFile(buffer, SrbIoControlSize + 4);
        return buffer;
    }

    private static void WriteSmartTaskFile(byte[] buffer, int offset)
    {
        buffer[offset + 0] = 0xD0; // SMART_READ_DATA feature
        buffer[offset + 1] = 1;
        buffer[offset + 3] = 0x4F;
        buffer[offset + 4] = 0xC2;
        buffer[offset + 5] = 0xA0;
        buffer[offset + 6] = 0xB0;
    }

    private SmartDiskReading ReadSataSmart(PhysicalDiskInfo disk, SafeFileHandle handle)
    {
        // ATA PASS-THROUGH 请求 SMART READ DATA (command 0xB0, feature 0xD0)
        // ATA_PASS_THROUGH_EX native size is x64=48 bytes, x86=40 bytes.
        // 旧实现按 28 bytes 构造,会把 x64 的 ULONG_PTR/CurrentTaskFile 写到错误偏移,
        // 典型结果是 DeviceIoControl error=1306(revision levels incompatible)。
        var inputBuffer = BuildSataSmartPassThroughRequest();
        var inputSize = inputBuffer.Length;

        var ioLengths = GetSataSmartIoBufferLengths(inputSize);
        var outputBuffer = new byte[ioLengths.OutputLength];
        var bytesReturned = 0u;

        var ok = DeviceIoControl(
            handle, IOCTL_ATA_PASS_THROUGH,
            inputBuffer, ioLengths.InputLength,
            outputBuffer, ioLengths.OutputLength,
            out bytesReturned, IntPtr.Zero);

        if (!ok)
        {
            var err = Marshal.GetLastWin32Error();
            return ErrorReading(disk, $"SATA SMART 读取失败(DeviceIoControl error={err})");
        }

        // SMART 数据从 ATA_PASS_THROUGH_EX 原生 header 之后开始。
        var smartDataOffset = ioLengths.InputLength;
        if (bytesReturned < smartDataOffset + 512)
        {
            return ErrorReading(disk, "SATA SMART 返回数据过短");
        }

        var currentTaskFileOffset = IntPtr.Size == 8 ? 40 : 32;
        var ataError = outputBuffer[currentTaskFileOffset + 0];
        var ataStatus = outputBuffer[currentTaskFileOffset + 6];
        if ((ataStatus & 0x01) != 0)
        {
            return ErrorReading(
                disk,
                $"SATA SMART ATA 命令失败(Status=0x{ataStatus:X2}, Error=0x{ataError:X2})");
        }

        return ParseSataSmartAttributes(disk, outputBuffer, smartDataOffset, disk.BytesPerSector);
    }

    internal static (int InputLength, int OutputLength) GetSataSmartIoBufferLengths(int requestLength)
    {
        const int smartDataLength = 512;
        if (requestLength < smartDataLength)
        {
            throw new ArgumentOutOfRangeException(nameof(requestLength));
        }

        return (requestLength - smartDataLength, requestLength);
    }

    /// <summary>
    /// 构造 x86/x64 都符合 Windows SDK ATA_PASS_THROUGH_EX 布局的 SMART READ DATA 请求。
    /// ATA_PASS_THROUGH_EX 的 DataBufferOffset 是 ULONG_PTR,因此不能固定按 4 字节/28 字节布局。
    /// </summary>
    internal static byte[] BuildSataSmartPassThroughRequest()
    {
        const int smartDataLength = 512;
        var headerSize = IntPtr.Size == 8 ? 48 : 40;
        var buffer = new byte[headerSize + smartDataLength];

        // ATA_PASS_THROUGH_EX fixed fields:
        // Length, AtaFlags, PathId/TargetId/Lun/Reserved, DataTransferLength, TimeOutValue.
        WriteUInt16(buffer, 0, (ushort)headerSize);
        WriteUInt16(buffer, 2, 0x03); // ATA_FLAGS_DRDY_REQUIRED | ATA_FLAGS_DATA_IN
        WriteUInt32(buffer, 8, smartDataLength);
        WriteUInt32(buffer, 12, 3);

        // DataBufferOffset is ULONG_PTR at offset 24 on x64 and 20 on x86.
        var dataBufferOffsetField = IntPtr.Size == 8 ? 24 : 20;
        if (IntPtr.Size == 8)
        {
            WriteUInt64(buffer, dataBufferOffsetField, (ulong)headerSize);
        }
        else
        {
            WriteUInt32(buffer, dataBufferOffsetField, (uint)headerSize);
        }

        // CurrentTaskFile follows PreviousTaskFile. Registers:
        // Features, SectorCount, SectorNumber, CylinderLow, CylinderHigh, Device, Command, Reserved.
        var currentTaskFileOffset = IntPtr.Size == 8 ? 40 : 32;
        buffer[currentTaskFileOffset + 0] = 0xD0; // SMART_READ_DATA feature
        buffer[currentTaskFileOffset + 1] = 1;    // one 512-byte sector
        buffer[currentTaskFileOffset + 3] = 0x4F; // SMART cylinder low signature
        buffer[currentTaskFileOffset + 4] = 0xC2; // SMART cylinder high signature
        buffer[currentTaskFileOffset + 5] = 0xA0; // ATA device/head, master
        buffer[currentTaskFileOffset + 6] = 0xB0; // SMART command

        return buffer;
    }

    /// <summary>
    /// 解析 SATA SMART attribute 数据(512 字节扇区)。
    ///
    /// attribute 记录 12 字节一条,从扇区 offset 2 起连续排布(实测本机两块 SATA 盘,
    /// 记录起点依次为 2/14/26/38...):
    ///   +0:    Attribute ID
    ///   +1..2: Flags (16-bit 小端)
    ///   +3:    Value(当前归一化值)
    ///   +4:    Worst(最差归一化值)
    ///   +5..10:Raw Value(48-bit 小端)
    ///   +11:   Reserved
    ///
    /// raw 曾在 +6 读取,相当于把每个计数整体右移一个字节:实测
    /// Hitachi HTS545050 通电小时 6920 → 27、Load Cycle 279028 → 1089,均恰好为 1/256。
    /// 取证记录见 docs/etw/GateA实验报告/SMARTGateA_2026-08-09.md。
    ///
    /// 关键 attribute ID:
    ///   9:   Power-On Hours (通电小时)
    ///   241: Total LBAs Written (累计写入 LBA 数)
    ///   242: Total LBAs Read (累计读取 LBA 数)
    ///   177: Wear Leveling Count (部分厂商磨损%)
    ///   231: Life Left (部分厂商)
    ///   233: Media Wearout Indicator (部分厂商磨损%)
    ///
    /// **Gate A 待验证**:磨损% ID 因厂商而异,方向(递增/递减)也需验证。
    /// </summary>
    internal static SmartDiskReading ParseSataSmartAttributes(
        PhysicalDiskInfo disk, byte[] buffer, int offset, int sectorSize)
    {
        int? powerOnHours = null;
        long? totalLbaWritten = null;
        long? totalLbaRead = null;
        int? wearPercent = null;
        var parsedIds = new List<int>();

        // 30 个 attribute,每个 12 字节,从 offset+2 开始
        for (int i = 0; i < 30; i++)
        {
            var attrOffset = offset + 2 + i * 12;
            if (attrOffset + 12 > buffer.Length) break;

            var attrId = buffer[attrOffset];
            if (attrId == 0) continue; // 空 attribute

            // Raw Value: 6 bytes at offset+5 (48-bit little-endian),offset+11 是保留字节
            var rawValue = ReadUInt48LE(buffer, attrOffset + 5);
            parsedIds.Add(attrId);

            switch (attrId)
            {
                case 9: // Power-On Hours
                    // 不猜测厂商私有高字节标志格式:超出 int 范围时返回 null,避免强转成负数或荒谬值
                    powerOnHours = rawValue <= int.MaxValue ? (int)rawValue : null;
                    break;
                case 241: // Total LBAs Written
                    totalLbaWritten = (long)rawValue;
                    break;
                case 242: // Total LBAs Read
                    totalLbaRead = (long)rawValue;
                    break;
                // 磨损% ID(Gate A 确认前为 null):以下为候选,Phase 1 暂不启用
                // case 177: // Wear Leveling Count
                // case 231: // Life Left
                // case 233: // Media Wearout Indicator
                //     wearPercent = (int)rawValue;
                //     break;
            }
        }

        // 采集器只校验 ATA ERR 位,RAID/IRST 控制器会用自己缓存的页回应(实测 DRQ 未置位仍有数据),
        // 因此"命令成功"不等于"拿到 attribute 表"。一个 slot 都没解析出来时必须报故障,
        // 不能返回"成功且全 null",否则上层界面显示空白却看不到任何原因。
        if (parsedIds.Count == 0)
        {
            return ErrorReading(disk, "SATA SMART 返回的 attribute 表为空(控制器未透传 SMART 数据)");
        }

        // 采集 DTO 统一用 TotalLbaWritten/Read + LogicalSectorSize 表达:
        // SATA 的 LBA 计数存入 TotalLba*,LogicalSectorSize 来自 WMI BytesPerSector,
        // 映射到 IPC 时 TotalLba × SectorSize = bytes,公式与 NVMe 统一。
        // 注意:241/242 的单位由厂商自定义(Intel 为 32 MiB、SandForce/Apple 为 GiB、ATP 为 NAND 扇区),
        // ×512 只对按 512 字节 LBA 计数的盘成立;对账层(#3)不得把 SATA 侧当作精确真值。
        return new SmartDiskReading
        {
            PhysicalIndex = disk.Index,
            SerialNumber = disk.SerialNumber,
            Model = disk.Model,
            InterfaceType = disk.InterfaceType,
            LogicalDrives = disk.LogicalDrives,
            PowerOnHours = powerOnHours,
            WearPercent = wearPercent, // Gate A 确认前为 null
            TotalLbaWritten = totalLbaWritten,
            TotalLbaRead = totalLbaRead,
            LogicalSectorSize = sectorSize,
            Transport = "SATA",
            Error = null
        };
    }

    // ============== 辅助方法 ==============

    private static SmartDiskReading ErrorReading(PhysicalDiskInfo disk, string error)
    {
        return new SmartDiskReading
        {
            PhysicalIndex = disk.Index,
            SerialNumber = disk.SerialNumber,
            Model = disk.Model,
            InterfaceType = disk.InterfaceType,
            LogicalDrives = disk.LogicalDrives,
            PowerOnHours = null,
            WearPercent = null,
            TotalLbaWritten = null,
            TotalLbaRead = null,
            LogicalSectorSize = disk.BytesPerSector,
            Transport = "Unknown",
            Error = error
        };
    }

    /// <summary>
    /// 查询总线类型。返回 STORAGE_BUS_TYPE 枚举值(BusTypeNvme=17=0x11)。
    ///
    /// STORAGE_DEVICE_DESCRIPTOR 布局(winioctl.h):
    ///   offset 0:  Version (DWORD)
    ///   offset 4:  Size (DWORD)
    ///   offset 8:  DeviceType (BYTE)
    ///   offset 9:  DeviceTypeModifier (BYTE)
    ///   offset 10: RemovableMedia (BOOLEAN)
    ///   offset 11: CommandQueueing (BOOLEAN)
    ///   offset 12: VendorIdOffset (DWORD)
    ///   offset 16: ProductIdOffset (DWORD)
    ///   offset 20: ProductRevisionOffset (DWORD)
    ///   offset 24: SerialNumberOffset (DWORD)
    ///   offset 28: BusType (STORAGE_BUS_TYPE enum, DWORD)
    ///   offset 32: RawPropertiesLength (DWORD)
    ///   offset 36: RawDeviceProperties (variable)
    /// </summary>
    private uint QueryBusType(SafeFileHandle handle)
    {
        // STORAGE_PROPERTY_QUERY 的 C sizeof = 12(AdditionalParameters[1] 后 3 字节对齐 padding);
        // WDK 要求 IOCTL_STORAGE_QUERY_PROPERTY 的 InputBufferLength >= sizeof(STORAGE_PROPERTY_QUERY),
        // 仅 8 字节(PropertyId+QueryType)在部分驱动上返回 error=1306(ERROR_REVISION_MISMATCH)。
        var queryBuffer = new byte[12];
        WriteUInt32(queryBuffer, 0, StorageDeviceProperty);
        WriteUInt32(queryBuffer, 4, 0);

        var outputBuffer = new byte[4096];
        var bytesReturned = 0u;

        var ok = DeviceIoControl(
            handle, IOCTL_STORAGE_QUERY_PROPERTY,
            queryBuffer, queryBuffer.Length,
            outputBuffer, outputBuffer.Length,
            out bytesReturned, IntPtr.Zero);

        // BusType 是 DWORD 在 offset 28,至少需要 32 字节
        if (!ok || bytesReturned < 32) return 0;

        return ReadUInt32LE(outputBuffer, 28);
    }

    private static SafeFileHandle OpenPhysicalDrive(int index)
    {
        var path = $@"\\.\PhysicalDrive{index}";
        var handle = CreateFileW(
            path,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);
        return new SafeFileHandle(handle, ownsHandle: true);
    }

    // ============== 小端读写辅助 ==============

    internal static ushort ReadUInt16LE(byte[] buf, int off)
    {
        return (ushort)(buf[off] | (buf[off + 1] << 8));
    }

    internal static uint ReadUInt32LE(byte[] buf, int off)
    {
        return (uint)(buf[off] | (buf[off + 1] << 8) | (buf[off + 2] << 16) | (buf[off + 3] << 24));
    }

    internal static ulong ReadUInt48LE(byte[] buf, int off)
    {
        ulong v = 0;
        for (int i = 0; i < 6; i++) v |= (ulong)buf[off + i] << (i * 8);
        return v;
    }

    internal static ulong ReadUInt64LE(byte[] buf, int off)
    {
        ulong v = 0;
        for (int i = 0; i < 8; i++) v |= (ulong)buf[off + i] << (i * 8);
        return v;
    }

    private static void WriteUInt16(byte[] buf, int off, ushort val)
    {
        buf[off] = (byte)(val & 0xFF);
        buf[off + 1] = (byte)((val >> 8) & 0xFF);
    }

    private static void WriteUInt32(byte[] buf, int off, uint val)
    {
        buf[off] = (byte)(val & 0xFF);
        buf[off + 1] = (byte)((val >> 8) & 0xFF);
        buf[off + 2] = (byte)((val >> 16) & 0xFF);
        buf[off + 3] = (byte)((val >> 24) & 0xFF);
    }

    private static void WriteUInt64(byte[] buf, int off, ulong val)
    {
        for (var i = 0; i < 8; i++)
        {
            buf[off + i] = (byte)(val >> (i * 8));
        }
    }

    // ============== P/Invoke 声明 ==============

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        byte[]? lpInBuffer, int nInBufferSize,
        byte[] lpOutBuffer, int nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);
}
