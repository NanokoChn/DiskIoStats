namespace DiskIoStats.TraceHost;

/// <summary>
/// TraceHost 命令行参数(ADR §六:WPF 启动 TraceHost 时传入)。
///
/// 标准启动命令:
/// <code>DiskIoStats.TraceHost.exe --parent-pid &lt;WpfPid&gt; --pipe-name &lt;裸管道名&gt; --nonce &lt;guid&gt; [--stop-event &lt;事件名&gt;] [--snapshot-interval 5] [--retention-seconds 300] [--top-per-drive 20]</code>
///
/// WP-E 阶段:--pipe-name 和 --nonce 可选(WP-F 实现 IPC 时必需);--parent-pid 必需(孤儿退出检测)。
/// </summary>
public sealed class TraceHostOptions
{
    /// <summary>父 WPF 进程 PID。TraceHost 轮询此 PID,父进程退出时 TraceHost 自动退出。</summary>
    public int ParentPid { get; init; }

    /// <summary>命名管道裸名(WP-F 使用,不带 \\.\pipe\ 前缀)。格式:DiskIoStats-TraceHost-{WpfPid}-{随机 Guid}</summary>
    public string? PipeName { get; init; }

    /// <summary>会话 nonce(WP-F 使用)。WPF 启动时生成的 Guid,用于管道握手校验。</summary>
    public string? Nonce { get; init; }

    /// <summary>
    /// H-4:跨完整性级别优雅停止事件名(可选)。Launcher 预先创建本地命名事件,
    /// TraceHost 打开后等待置位以主动优雅退出(Medium IL 无法 Kill High IL 进程)。
    /// 不传保持 null,降级为父 PID 轮询。
    /// </summary>
    public string? StopEventName { get; init; }

    /// <summary>快照生成间隔(秒)。默认 5s,复用 ProcessSampleIntervalSeconds 语义。</summary>
    public int SnapshotIntervalSeconds { get; init; } = 5;

    /// <summary>FileKey→盘符映射 TTL(秒)。默认 300(文档 §8.1:不再使用 60 秒短值)。</summary>
    public int RetentionSeconds { get; init; } = 300;

    /// <summary>每盘 Top-N 进程数。默认 20。</summary>
    public int TopProcessesPerDrive { get; init; } = 20;

    /// <summary>
    /// 是否启用 ETW 归因采集。默认 true(向后兼容)。
    /// SMART-only 模式时设为 false,TraceHost 仅运行 SmartCollector + IPC,不创建 ETW 会话。
    /// </summary>
    public bool EtwEnabled { get; init; } = true;

    /// <summary>
    /// 是否启用 SMART 只读采集。默认 false。
    /// 启用时 TraceHost 按 SmartIntervalSeconds 周期读取物理盘 SMART 属性。
    /// 可与 EtwEnabled 独立组合(仅 SMART / 仅 ETW / 两者都开)。
    /// </summary>
    public bool SmartEnabled { get; init; }

    /// <summary>
    /// SMART 轮询间隔(秒)。默认 3600(1 小时)。
    /// 独立于 SnapshotIntervalSeconds(ETW 快照频率)。
    /// </summary>
    public int SmartIntervalSeconds { get; init; } = 3600;

    /// <summary>解析命令行参数。失败时抛出 ArgumentException 并给出可用 Usage。</summary>
    public static TraceHostOptions Parse(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"无法识别的参数: {a}");
            }
            var key = a[2..];
            if (i + 1 >= args.Length)
            {
                throw new ArgumentException($"参数 --{key} 缺少值");
            }
            options[key] = args[++i];
        }

        if (!options.TryGetValue("parent-pid", out var pidStr) || !int.TryParse(pidStr, out var pid) || pid <= 0)
        {
            throw new ArgumentException("--parent-pid <正整数> 是必需参数(父 WPF 进程 PID)");
        }

        var snapshotInterval = 5;
        if (options.TryGetValue("snapshot-interval", out var siStr) &&
            (!int.TryParse(siStr, out var si) || si < 1))
        {
            throw new ArgumentException("--snapshot-interval 必须是 >= 1 的整数");
        }
        else if (options.ContainsKey("snapshot-interval"))
        {
            snapshotInterval = int.Parse(options["snapshot-interval"]);
        }

        var retention = 300;
        if (options.TryGetValue("retention-seconds", out var rStr) &&
            (!int.TryParse(rStr, out var r) || r < 0))
        {
            throw new ArgumentException("--retention-seconds 必须是 >= 0 的整数");
        }
        else if (options.ContainsKey("retention-seconds"))
        {
            retention = int.Parse(options["retention-seconds"]);
        }

        var topN = 20;
        if (options.TryGetValue("top-per-drive", out var tStr) &&
            (!int.TryParse(tStr, out var t) || t < 1))
        {
            throw new ArgumentException("--top-per-drive 必须是 >= 1 的整数");
        }
        else if (options.ContainsKey("top-per-drive"))
        {
            topN = int.Parse(options["top-per-drive"]);
        }

        // ETW/SMART 双模式参数(全部值参数 --etw-enabled true,不用无值 flag)
        // 解析一致:两者都只认 "true"(大小写不敏感),其他值视为 false。
        var etwEnabled = true; // 默认 true(不传参数时保持向后兼容)
        if (options.TryGetValue("etw-enabled", out var eeStr))
        {
            etwEnabled = string.Equals(eeStr, "true", StringComparison.OrdinalIgnoreCase);
        }

        var smartEnabled = false;
        if (options.TryGetValue("smart-enabled", out var seStr))
        {
            smartEnabled = string.Equals(seStr, "true", StringComparison.OrdinalIgnoreCase);
        }

        var smartInterval = 3600;
        if (options.TryGetValue("smart-interval", out var si2Str) &&
            (!int.TryParse(si2Str, out var si2) || si2 < 60))
        {
            throw new ArgumentException("--smart-interval 必须是 >= 60 的整数");
        }
        else if (options.ContainsKey("smart-interval"))
        {
            smartInterval = int.Parse(options["smart-interval"]);
        }

        return new TraceHostOptions
        {
            ParentPid = pid,
            PipeName = options.GetValueOrDefault("pipe-name"),
            Nonce = options.GetValueOrDefault("nonce"),
            StopEventName = options.GetValueOrDefault("stop-event"),
            SnapshotIntervalSeconds = snapshotInterval,
            RetentionSeconds = retention,
            TopProcessesPerDrive = topN,
            EtwEnabled = etwEnabled,
            SmartEnabled = smartEnabled,
            SmartIntervalSeconds = smartInterval
        };
    }

    /// <summary>返回 Usage 文本(参数错误时显示)。</summary>
    public static string GetUsage() =>
        """
        DiskIoStats.TraceHost — 按需 UAC 提权的 ETW 归因宿主(方案 A)

        Usage:
          DiskIoStats.TraceHost.exe --parent-pid <WpfPid> [options]

        必需参数:
          --parent-pid <int>          父 WPF 进程 PID(孤儿退出检测)

        可选参数:
          --pipe-name <string>        命名管道裸名(不带 \\.\pipe\ 前缀)
          --nonce <guid>              会话 nonce(WP-F 管道握手校验)
          --stop-event <string>       跨完整性级别优雅停止事件名(可选)
          --snapshot-interval <int>   快照生成间隔秒数(默认 5)
          --retention-seconds <int>   映射 TTL 秒数(默认 300)
          --top-per-drive <int>       每盘 Top-N 进程数(默认 20)
          --etw-enabled <bool>        是否启用 ETW 归因(默认 true)
          --smart-enabled <bool>      是否启用 SMART 只读采集(默认 false)
          --smart-interval <int>      SMART 轮询间隔秒数(默认 3600)
        """;
}
