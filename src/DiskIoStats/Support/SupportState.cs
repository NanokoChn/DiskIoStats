namespace DiskIoStats.Support;

/// <summary>与 settings.json 隔离的联网账本,避免设置保存覆盖检查时间/安装标识。</summary>
internal sealed class SupportState
{
    public string InstallId { get; set; } = "";
    public string? LastSuccessfulUpdateCheckUtc { get; set; }
    public string? LastFailedUpdateCheckUtc { get; set; }
    public int FailedUpdateStreak { get; set; }
    public int LastNotifiedBuild { get; set; }
    public string? LastFeedbackSubmitUtc { get; set; }
    public string? LastGitHubUpdateCheckUtc { get; set; }
    public string? LastGitHubFailedUpdateCheckUtc { get; set; }
    public int GitHubFailedUpdateStreak { get; set; }
    public string? LastGitHubNotifiedTag { get; set; }

    public SupportState Clone()
    {
        return new SupportState
        {
            InstallId = InstallId,
            LastSuccessfulUpdateCheckUtc = LastSuccessfulUpdateCheckUtc,
            LastFailedUpdateCheckUtc = LastFailedUpdateCheckUtc,
            FailedUpdateStreak = FailedUpdateStreak,
            LastNotifiedBuild = LastNotifiedBuild,
            LastFeedbackSubmitUtc = LastFeedbackSubmitUtc,
            LastGitHubUpdateCheckUtc = LastGitHubUpdateCheckUtc,
            LastGitHubFailedUpdateCheckUtc = LastGitHubFailedUpdateCheckUtc,
            GitHubFailedUpdateStreak = GitHubFailedUpdateStreak,
            LastGitHubNotifiedTag = LastGitHubNotifiedTag
        };
    }
}
