namespace DiskIoStats.Config;

/// <summary>
/// 只读 SMART 佐证配置。
/// 文档要求:"默认完全关闭,缺失 JSON 字段保持关闭以兼容旧配置"。
/// 旧 settings.json 无此字段时,System.Text.Json 反序列化取属性初始化器默认值,向后兼容。
/// </summary>
public sealed class SmartSettings
{
    /// <summary>
    /// 是否启用只读 SMART 采集。默认 false,确保默认行为不拉起 TraceHost、不影响现有监控。
    /// 启用需要管理员权限(TraceHost 提权进程);可与 ETW 高级定位独立开启,
    /// 仅 SMART 启用时 TraceHost 仅运行 SmartCollector,不创建 ETW 会话。
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// SSD 磨损%告警阈值。默认 80。
    /// 磨损%(NVMe Percentage Used / SATA Media Wearout Indicator)≥ 此值触发告警。
    /// 仅 SSD 有效,HDD 无磨损概念不告警。
    /// </summary>
    public int WearThresholdPercent { get; set; } = 80;

    /// <summary>
    /// SSD 磨损%高危阈值(升级告警等级)。默认 95。
    /// 磨损% ≥ 此值时告警升级为 Critical。
    /// 必须 > WearThresholdPercent,NormalizeSmart 校验。
    /// </summary>
    public int WearCriticalPercent { get; set; } = 95;

    /// <summary>
    /// SMART 轮询间隔(秒)。默认 3600(1 小时)。
    /// 磨损/通电小时本征变化单位是小时,每小时查一次零浪费。
    /// 白名单 {1800, 3600, 7200, 21600}(30min/1h/2h/6h),非法值回退 3600。
    /// 注意:此值独立于 ETW 的 ProcessSampleIntervalSeconds。
    /// </summary>
    public int PollIntervalSeconds { get; set; } = 3600;

    public SmartSettings Clone() => new()
    {
        Enabled = Enabled,
        WearThresholdPercent = WearThresholdPercent,
        WearCriticalPercent = WearCriticalPercent,
        PollIntervalSeconds = PollIntervalSeconds
    };
}
