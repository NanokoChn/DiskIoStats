using DiskIoStats.Localization;

namespace DiskIoStats.Stats;

/// <summary>近 1 小时偏高采样占比。纯内存，重启重建，不落库、不补通知。</summary>
public sealed class AnomalyRateWindow
{
    private readonly Queue<(DateTime At, bool High)> _bits = new();
    private readonly TimeSpan _window;

    public AnomalyRateWindow(TimeSpan? window = null)
    {
        _window = window ?? TimeSpan.FromHours(1);
    }

    public void Add(DateTime at, bool high)
    {
        _bits.Enqueue((at, high));
        Trim(at);
    }

    public double Rate(DateTime now)
    {
        Trim(now);
        if (_bits.Count == 0)
        {
            return 0;
        }

        return (double)_bits.Count(b => b.High) / _bits.Count;
    }

    public string FormatStatus(DateTime now)
    {
        var pct = (int)Math.Round(Rate(now) * 100);
        return L.Format("Status.AnomalyRateWindow", pct);
    }

    private void Trim(DateTime now)
    {
        var cutoff = now - _window;
        while (_bits.Count > 0 && _bits.Peek().At < cutoff)
        {
            _bits.Dequeue();
        }
    }
}
