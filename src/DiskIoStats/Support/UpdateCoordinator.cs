using System.IO;
using System.Runtime.InteropServices;
using DiskIoStats.Config;
using DiskIoStats.Localization;

namespace DiskIoStats.Support;

/// <summary>启动/手动检查更新的可测编排。单飞 + 退出取消。</summary>
internal sealed class UpdateCoordinator : IDisposable
{
    internal const string TraceHostFileName = "DiskIoStats.TraceHost.exe";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<SupportClient?> _clientFactory;
    private readonly Action<string> _logStatus;
    private readonly Action<string, string>? _notifyUpdate;

    public UpdateCoordinator(
        Func<SupportClient?> clientFactory,
        Action<string> logStatus,
        Action<string, string>? notifyUpdate = null,
        Func<DateTimeOffset>? clock = null)
    {
        _clientFactory = clientFactory;
        _logStatus = logStatus;
        _notifyUpdate = notifyUpdate;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<LatestCheckOutcome> CheckAsync(
        bool automatic,
        bool startupCheckEnabled,
        int localBuild,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = SupportStateStore.Load();
            var now = _clock();
            if (automatic && UpdateCheckPolicy.ShouldSkipAutomatic(state, startupCheckEnabled, now))
            {
                return LatestCheckOutcome.Skipped();
            }

            using var client = _clientFactory();
            if (client is null)
            {
                return LatestCheckOutcome.Fail(L.Get("Common.NoOrigin"));
            }

            var outcome = await client.GetLatestAsync(AppVersionInfo.Channel, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ApplyLedger(state, outcome, automatic, localBuild, now);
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

    private void ApplyLedger(
        SupportState state,
        LatestCheckOutcome outcome,
        bool automatic,
        int localBuild,
        DateTimeOffset now)
    {
        if (outcome.Succeeded && outcome.Manifest is not null)
        {
            state.LastSuccessfulUpdateCheckUtc = UpdateCheckPolicy.FormatUtc(now);
            state.LastFailedUpdateCheckUtc = null;
            state.FailedUpdateStreak = 0;
            var remote = outcome.Manifest;
            if (remote.Build > localBuild)
            {
                var text = UpdateBalloonText.Format(AppVersionInfo.InformationalVersion, remote);
                if (automatic && remote.Build > state.LastNotifiedBuild)
                {
                    _logStatus(text);
                    _notifyUpdate?.Invoke(text, remote.DownloadUrl);
                    state.LastNotifiedBuild = remote.Build;
                }
            }

            SupportStateStore.Save(state);
            return;
        }

        state.FailedUpdateStreak++;
        state.LastFailedUpdateCheckUtc = UpdateCheckPolicy.FormatUtc(now);
        SupportStateStore.Save(state);
    }

    public static FeedbackEnvelope CreateEnvelope(AppSettings settings, string? traceHostPath)
    {
        var present = !string.IsNullOrWhiteSpace(traceHostPath) && File.Exists(traceHostPath);
        return new FeedbackEnvelope
        {
            InformationalVersion = AppVersionInfo.InformationalVersion,
            Build = AppVersionInfo.Build,
            Channel = AppVersionInfo.Channel,
            OsDescription = RuntimeInformation.OSDescription,
            OsArchitecture = RuntimeInformation.OSArchitecture.ToString(),
            TraceHostPresent = present,
            TraceHostFileVersion = AppVersionInfo.ReadTraceHostFileVersion(traceHostPath),
            InstallId = SupportStateStore.Load().InstallId,
            ActualDiskAttributionEnabled = settings.ActualDiskAttribution.Enabled,
            SmartEnabled = settings.Smart.Enabled
        };
    }

    public static string? FindTraceHostBesideEntry()
    {
        try
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath)
                      ?? AppContext.BaseDirectory
                      ?? ".";
            return Path.Combine(dir, TraceHostFileName);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose() => _gate.Dispose();
}
