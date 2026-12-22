namespace DiskIoStats.Support;

/// <summary>启动静默检查的跳过与失败退避。手动检查不走此策略。</summary>
internal static class UpdateCheckPolicy
{
    public static readonly TimeSpan SuccessCooldown = TimeSpan.FromHours(24);
    public static readonly TimeSpan FutureClockSkew = TimeSpan.FromHours(1);
    public static readonly TimeSpan FeedbackCooldown = TimeSpan.FromMinutes(10);

    public static TimeSpan FailureBackoff(int failedStreak)
    {
        return failedStreak switch
        {
            <= 0 => TimeSpan.Zero,
            1 => TimeSpan.FromHours(1),
            2 => TimeSpan.FromHours(4),
            3 => TimeSpan.FromHours(12),
            _ => TimeSpan.FromHours(24)
        };
    }

    public static bool IsUnusableTimestamp(string? iso, DateTimeOffset now, out DateTimeOffset parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(iso)
            || !DateTimeOffset.TryParse(iso, out parsed))
        {
            return true;
        }

        return parsed - now > FutureClockSkew;
    }

    public static bool ShouldSkipAutomatic(SupportState state, bool checkEnabled, DateTimeOffset now)
    {
        return ShouldSkipAutomatic(
            state.LastSuccessfulUpdateCheckUtc,
            state.LastFailedUpdateCheckUtc,
            state.FailedUpdateStreak,
            checkEnabled,
            now);
    }

    public static bool ShouldSkipAutomatic(
        string? lastSuccessUtc,
        string? lastFailedUtc,
        int failedStreak,
        bool checkEnabled,
        DateTimeOffset now)
    {
        if (!checkEnabled)
        {
            return true;
        }

        if (!IsUnusableTimestamp(lastSuccessUtc, now, out var success)
            && now - success < SuccessCooldown)
        {
            return true;
        }

        if (failedStreak > 0
            && !IsUnusableTimestamp(lastFailedUtc, now, out var failed)
            && now - failed < FailureBackoff(failedStreak))
        {
            return true;
        }

        return false;
    }

    public static bool IsFeedbackCoolingDown(SupportState state, DateTimeOffset now)
    {
        if (IsUnusableTimestamp(state.LastFeedbackSubmitUtc, now, out var last))
        {
            return false;
        }

        return now - last < FeedbackCooldown;
    }

    public static string FormatUtc(DateTimeOffset value) =>
        DateTimeOffset.FromUnixTimeSeconds(value.ToUnixTimeSeconds()).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
}
