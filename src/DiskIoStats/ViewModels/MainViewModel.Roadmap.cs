using DiskIoStats.Config;
using DiskIoStats.Helpers;
using DiskIoStats.Stats;

namespace DiskIoStats.ViewModels;

public partial class MainViewModel
{
    private DateTime _lastBaselineRefresh = DateTime.MinValue;

    private void RefreshRankingSignals()
    {
        ProcessList.ApplyRuleHits(_anomalyDetector.ActiveRuleHits);
        var next = TrayTopWriterText.Format(
            IsPaused,
            ProcessList.TopWriteProcessName,
            ProcessList.TopWriteBytesPerSec);
        if (next == TrayStatusText)
        {
            return;
        }

        TrayStatusText = next;
        TrayStatusTextChanged?.Invoke(this, EventArgs.Empty);
    }

    private void PersistRankingFocusIfChanged()
    {
        var focus = RankingFocusMode.Normalize(ProcessList.RankingFocus);
        if (string.Equals(_settings.RankingFocus, focus, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _settings.RankingFocus = focus;
        try
        {
            SettingsStore.Save(_settings);
        }
        catch
        {
            // 焦点偏好落盘失败不阻断排行刷新
        }
    }

    private void ApplyTimeSlotBaselineSetting()
    {
        var rules = _settings.AnomalyRules;
        if (rules?.TimeSlotBaselineEnabled != true)
        {
            _anomalyDetector.SetTimeSlotBaseline(null);
            return;
        }

        _anomalyDetector.SetTimeSlotBaseline(_timeSlotBaseline);
        var now = DateTime.Now;
        if (_lastBaselineRefresh != DateTime.MinValue && (now - _lastBaselineRefresh).TotalMinutes < 60)
        {
            return;
        }

        _lastBaselineRefresh = now;
        var lookback = TimeSlotBaseline.ClampLookbackDays(
            rules.TimeSlotLookbackDays,
            _settings.MinuteRetentionDays);
        var to = now;
        var from = to.AddDays(-lookback);
        _ = RunTrackedBackground(() =>
        {
            try
            {
                var samples = _historyStore.QueryTimeSlotSamples(from, to);
                _timeSlotBaseline.Replace(samples);
            }
            catch
            {
                // 基线查询失败时保持上一份缓存或冷启动回退
            }
        });
    }
}
