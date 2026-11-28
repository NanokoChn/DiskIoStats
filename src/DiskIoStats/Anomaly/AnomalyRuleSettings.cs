namespace DiskIoStats.Anomaly;

public sealed class AnomalyRuleSettings
{
    public bool Enabled { get; set; } = true;

    public long BurstWriteBytes { get; set; } = 3L * 1024 * 1024 * 1024;

    public long BurstReadBytes { get; set; } = 10L * 1024 * 1024 * 1024;

    public int BurstWindowMinutes { get; set; } = 10;

    public long SustainedHighWriteBytesPerSec { get; set; } = 20L * 1024 * 1024;

    public long SustainedHighReadBytesPerSec { get; set; } = 100L * 1024 * 1024;

    public int SustainedHighMinutes { get; set; } = 5;

    public long LowSustainedWriteBytesPerSec { get; set; } = 512L * 1024;

    public long LowSustainedReadBytesPerSec { get; set; } = 2L * 1024 * 1024;

    public int LowSustainedMinutes { get; set; } = 30;

    public long LowSustainedWriteMinimumBytes { get; set; } = 500L * 1024 * 1024;

    public long LowSustainedReadMinimumBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    public bool DefaultApplicationRulesEnabled { get; set; } = true;

    public long DefaultApplicationWriteBytesPerSecLimit { get; set; } = 5L * 1024 * 1024;

    public long DefaultApplicationReadBytesPerSecLimit { get; set; } = 20L * 1024 * 1024;

    public int DefaultApplicationSustainedMinutes { get; set; } = 10;

    public long DefaultApplicationLastHourWriteBytesLimit { get; set; } = 5L * 1024 * 1024 * 1024;

    public long DefaultApplicationLastHourReadBytesLimit { get; set; } = 10L * 1024 * 1024 * 1024;

    public string RetentionMode { get; set; } = "Days";

    public int RetentionDays { get; set; } = 30;

    public int RetentionCount { get; set; } = 1000;

    /// <summary>SustainedHigh 叠加分时 P95。默认关。</summary>
    public bool TimeSlotBaselineEnabled { get; set; }

    public int TimeSlotLookbackDays { get; set; } = 14;

    /// <summary>注意档：达到 SustainedHigh 的一半速度时只写状态条。默认关，不写 anomaly_events。</summary>
    public bool CautionThresholdEnabled { get; set; }

    public List<DiskAnomalyRuleSettings> DiskRules { get; set; } = new();

    public List<ApplicationAnomalyRuleSettings> ApplicationRules { get; set; } = new();

    public AnomalyRuleSettings Clone()
    {
        return new AnomalyRuleSettings
        {
            Enabled = Enabled,
            BurstWriteBytes = BurstWriteBytes,
            BurstReadBytes = BurstReadBytes,
            BurstWindowMinutes = BurstWindowMinutes,
            SustainedHighWriteBytesPerSec = SustainedHighWriteBytesPerSec,
            SustainedHighReadBytesPerSec = SustainedHighReadBytesPerSec,
            SustainedHighMinutes = SustainedHighMinutes,
            LowSustainedWriteBytesPerSec = LowSustainedWriteBytesPerSec,
            LowSustainedReadBytesPerSec = LowSustainedReadBytesPerSec,
            LowSustainedMinutes = LowSustainedMinutes,
            LowSustainedWriteMinimumBytes = LowSustainedWriteMinimumBytes,
            LowSustainedReadMinimumBytes = LowSustainedReadMinimumBytes,
            DefaultApplicationRulesEnabled = DefaultApplicationRulesEnabled,
            DefaultApplicationWriteBytesPerSecLimit = DefaultApplicationWriteBytesPerSecLimit,
            DefaultApplicationReadBytesPerSecLimit = DefaultApplicationReadBytesPerSecLimit,
            DefaultApplicationSustainedMinutes = DefaultApplicationSustainedMinutes,
            DefaultApplicationLastHourWriteBytesLimit = DefaultApplicationLastHourWriteBytesLimit,
            DefaultApplicationLastHourReadBytesLimit = DefaultApplicationLastHourReadBytesLimit,
            RetentionMode = RetentionMode,
            RetentionDays = RetentionDays,
            RetentionCount = RetentionCount,
            TimeSlotBaselineEnabled = TimeSlotBaselineEnabled,
            TimeSlotLookbackDays = TimeSlotLookbackDays,
            CautionThresholdEnabled = CautionThresholdEnabled,
            DiskRules = (DiskRules ?? new List<DiskAnomalyRuleSettings>())
                .Select(rule => rule.Clone())
                .ToList(),
            ApplicationRules = (ApplicationRules ?? new List<ApplicationAnomalyRuleSettings>())
                .Select(rule => rule.Clone())
                .ToList()
        };
    }
}

public sealed class DiskAnomalyRuleSettings
{
    public bool Enabled { get; set; } = true;

    public string DiskId { get; set; } = string.Empty;

    public long SustainedHighWriteBytesPerSec { get; set; } = 20L * 1024 * 1024;

    public long SustainedHighReadBytesPerSec { get; set; } = 100L * 1024 * 1024;

    public int SustainedHighMinutes { get; set; } = 5;

    public DiskAnomalyRuleSettings Clone()
    {
        return new DiskAnomalyRuleSettings
        {
            Enabled = Enabled,
            DiskId = DiskId,
            SustainedHighWriteBytesPerSec = SustainedHighWriteBytesPerSec,
            SustainedHighReadBytesPerSec = SustainedHighReadBytesPerSec,
            SustainedHighMinutes = SustainedHighMinutes
        };
    }
}

public sealed class ApplicationAnomalyRuleSettings
{
    public bool Enabled { get; set; } = true;

    public string ProcessName { get; set; } = string.Empty;

    public string? ExecutablePath { get; set; }

    public long WriteBytesPerSecLimit { get; set; } = 5L * 1024 * 1024;

    public long ReadBytesPerSecLimit { get; set; } = 20L * 1024 * 1024;

    public int SustainedMinutes { get; set; } = 10;

    public long LastHourWriteBytesLimit { get; set; } = 5L * 1024 * 1024 * 1024;

    public long LastHourReadBytesLimit { get; set; } = 10L * 1024 * 1024 * 1024;

    public ApplicationAnomalyRuleSettings Clone()
    {
        return new ApplicationAnomalyRuleSettings
        {
            Enabled = Enabled,
            ProcessName = ProcessName,
            ExecutablePath = ExecutablePath,
            WriteBytesPerSecLimit = WriteBytesPerSecLimit,
            ReadBytesPerSecLimit = ReadBytesPerSecLimit,
            SustainedMinutes = SustainedMinutes,
            LastHourWriteBytesLimit = LastHourWriteBytesLimit,
            LastHourReadBytesLimit = LastHourReadBytesLimit
        };
    }
}
