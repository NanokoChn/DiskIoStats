namespace DiskIoStats.Support;

internal enum BalloonNavigationKind
{
    None,
    AnomalyEvents,
    SmartHistory,
    Update
}

/// <summary>托盘气泡点击路由。后一次气泡覆盖前一次槽位。</summary>
internal sealed class BalloonClickRouter
{
    public BalloonNavigationKind Pending { get; private set; } = BalloonNavigationKind.None;
    public string? UpdateUrl { get; private set; }

    public void SetAnomaly()
    {
        Pending = BalloonNavigationKind.AnomalyEvents;
        UpdateUrl = null;
    }

    public void SetSmart()
    {
        Pending = BalloonNavigationKind.SmartHistory;
        UpdateUrl = null;
    }

    public void SetUpdate(string downloadUrl)
    {
        Pending = BalloonNavigationKind.Update;
        UpdateUrl = downloadUrl;
    }

    public void SetNone()
    {
        Pending = BalloonNavigationKind.None;
        UpdateUrl = null;
    }

    public (BalloonNavigationKind Kind, string? UpdateUrl) Consume()
    {
        var kind = Pending;
        var url = UpdateUrl;
        SetNone();
        return (kind, url);
    }
}
