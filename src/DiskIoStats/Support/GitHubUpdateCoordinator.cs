using DiskIoStats.Localization;

namespace DiskIoStats.Support;

/// <summary>
/// GitHub Releases 直连检查更新的单飞编排。账本字段与 Origin 账本完全独立,
/// 冷却/退避复用 <see cref="UpdateCheckPolicy"/>。
/// </summary>
internal sealed class GitHubUpdateCoordinator : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<GitHubUpdateClient?> _clientFactory;
    private readonly Action<string> _logStatus;
    private readonly Action<string, GitHubReleaseInfo>? _notifyUpdate;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string> _currentVersionProvider;
    private readonly Func<string> _channelProvider;

    public GitHubUpdateCoordinator(
        Func<GitHubUpdateClient?> clientFactory,
        Action<string> logStatus,
        Action<string, GitHubReleaseInfo>? notifyUpdate = null,
        Func<DateTimeOffset>? clock = null,
        Func<string>? currentVersionProvider = null,
        Func<string>? channelProvider = null)
    {
        _clientFactory = clientFactory;
        _logStatus = logStatus;
        _notifyUpdate = notifyUpdate;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _currentVersionProvider = currentVersionProvider ?? (() => AppVersionInfo.InformationalVersion);
        _channelProvider = channelProvider ?? (() => AppVersionInfo.Channel);
    }

    public async Task<GitHubCheckOutcome> CheckAsync(
        bool automatic,
        bool startupCheckEnabled,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = SupportStateStore.Load();
            var now = _clock();
            if (automatic
                && UpdateCheckPolicy.ShouldSkipAutomatic(
                    state.LastGitHubUpdateCheckUtc,
                    state.LastGitHubFailedUpdateCheckUtc,
                    state.GitHubFailedUpdateStreak,
                    startupCheckEnabled,
                    now))
            {
                return new GitHubCheckOutcome(
                    false,
                    false,
                    null,
                    "skipped",
                    L.Get("Support.GitHub.Skipped"),
                    WasSkipped: true);
            }

            GitHubCheckOutcome outcome;
            using var client = _clientFactory();
            if (client is null)
            {
                outcome = new GitHubCheckOutcome(
                    false,
                    false,
                    null,
                    "network",
                    L.Get("Support.GitHub.CheckFailed"));
            }
            else
            {
                outcome = await client
                    .CheckLatestAsync(_currentVersionProvider(), _channelProvider(), cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            ApplyLedger(state, outcome, automatic, now);
            return outcome;
        }
        finally
        {
            // M-16:仅成功 WaitAsync 后才走到这里;关窗期 Dispose 可能已释放信号量,
            // 忽略 ObjectDisposedException,避免向错误日志写入无意义堆栈
            try
            {
                _gate.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public static string FormatBalloonText(string currentVersion, GitHubReleaseInfo release)
    {
        var current = TrimV(currentVersion);
        var core = L.Format("Support.GitHub.BalloonCore", current, release.DisplayVersion);
        var preview = GitHubReleaseParser.ExtractLocalizedNotesPreview(release.Body, L.IsEnglish);
        return string.IsNullOrWhiteSpace(preview) ? core : $"{core} · {preview}";
    }

    private void ApplyLedger(
        SupportState state,
        GitHubCheckOutcome outcome,
        bool automatic,
        DateTimeOffset now)
    {
        if (outcome.Succeeded)
        {
            state.LastGitHubUpdateCheckUtc = UpdateCheckPolicy.FormatUtc(now);
            state.LastGitHubFailedUpdateCheckUtc = null;
            state.GitHubFailedUpdateStreak = 0;

            if (outcome.HasUpdate && outcome.Release is not null)
            {
                var release = outcome.Release;
                if (automatic && !string.Equals(state.LastGitHubNotifiedTag, release.TagName, StringComparison.Ordinal))
                {
                    var text = FormatBalloonText(_currentVersionProvider(), release);
                    _logStatus(text);
                    _notifyUpdate?.Invoke(text, release);
                    state.LastGitHubNotifiedTag = release.TagName;
                }
            }

            SupportStateStore.Save(state);
            return;
        }

        state.GitHubFailedUpdateStreak++;
        state.LastGitHubFailedUpdateCheckUtc = UpdateCheckPolicy.FormatUtc(now);
        SupportStateStore.Save(state);
    }

    private static string TrimV(string version)
    {
        var trimmed = (version ?? string.Empty).Trim();
        return trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? trimmed[1..] : trimmed;
    }

    public void Dispose() => _gate.Dispose();
}