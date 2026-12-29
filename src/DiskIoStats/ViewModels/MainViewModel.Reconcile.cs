using DiskIoStats.Helpers;
using DiskIoStats.History;

namespace DiskIoStats.ViewModels;

/// <summary>
/// MainViewModel 的对账编排分部:SMART 设备计数 ↔ OS 统计的窗口判定落库与结论徽标刷新。
/// 这里全部是派生数据路径 —— 任何失败只记日志,绝不影响采集/监控主流程。
/// </summary>
public partial class MainViewModel
{
    /// <summary>
    /// 设备计数 ↔ OS 逻辑盘统计对账(M1:只有单位已知的 NVMe 参与偏差判定,其余盘只登记状态)。
    /// 枚举每个物理盘在 [from, to] 内的相邻快照对(以窗口**右端**快照时刻落在范围内为准),
    /// 判定交给 <see cref="HistoryViewModel.EvaluateReconciliationWindow"/>,结果幂等覆盖写回
    /// io_reconciliation。
    ///
    /// 这是派生数据:任何失败只记日志,绝不影响 SMART 游标推进与磨损告警闭环 ——
    /// 下一轮快照落库后会自然重算同一窗口(窗口键固定,重算即覆盖)。
    /// </summary>
    /// <param name="from">窗口右端下界(含)。</param>
    /// <param name="to">窗口右端上界(含)。</param>
    /// <returns>本次成功写入(或覆盖)的对账窗口行数;失败为 0。</returns>
    internal int ReconcileSmartWindows(DateTime from, DateTime to)
    {
        if (from > to) return 0;
        try
        {
            var rows = new List<History.ReconciliationRecord>();
            foreach (var serial in _historyStore.ListSmartSerials())
            {
                // 往前多取 2 天:窗口起点(前一条快照)允许落在 from 之前。
                var snapshots = _historyStore.QuerySmartSnapshots(serial, from.AddDays(-2), to);
                for (int i = 1; i < snapshots.Count; i++)
                {
                    var prev = snapshots[i - 1];
                    var cur = snapshots[i];
                    if (cur.CapturedAt < from || cur.CapturedAt > to) continue;
                    var drives = HistoryStore.ParseLogicalDrives(cur.LogicalDrives);
                    var os = _historyStore.QueryOsWindowSample(drives, prev.CapturedAt, cur.CapturedAt);
                    var outcome = HistoryViewModel.EvaluateReconciliationWindow(prev, cur, os);
                    // spec §4:拿不到窗口的场合(如相邻快照同一时刻)整窗跳过,不落 NotCollected 行;
                    // OsCoverageInsufficient 等"记录但不判定"的状态照常落库。
                    if (outcome.State != ReconcileState.NotCollected)
                    {
                        rows.Add(History.ReconciliationRecord.FromOutcome(prev, cur, drives, outcome));
                    }
                }
            }
            if (rows.Count == 0) return 0;
            if (!_historyStore.TryUpsertReconciliations(rows)) return 0;
            RefreshDeviceVerificationBadges();
            return rows.Count;
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "MainViewModel.ReconcileSmartWindows");
            return 0;
        }
    }

    /// <summary>
    /// 盘符 → 该盘要显示的校验文本与 ToolTip(启动 hydrate 一次,之后随对账轮同步维护)。
    /// 文本与 ToolTip 同键同生共死,用一个记录承载,不再维护两个平行字典。
    /// </summary>
    private readonly object _verificationGate = new();

    private readonly Dictionary<string, (string Text, string Info)> _verificationByDisk =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>对账结论的可信期:超过该年龄的窗口不再显示,避免旧结论长期挂在卡片上。</summary>
    private const int VerificationFreshnessHours = 24;

    /// <summary>启动补算的回看时长:覆盖"升级后第一次启动"和崩溃留下的空洞,又不至于启动即扫全库。</summary>
    internal static readonly TimeSpan StartupReconcileLookback = TimeSpan.FromHours(VerificationFreshnessHours);

    /// <summary>
    /// 把最近可信期内的对账结论映到磁盘卡片。同一盘取最新一条"能判定"的结论;
    /// 判定不了的窗口(未采集 / 覆盖不足 / 样本太小)不会抹掉上一条有效结论,
    /// 但 ToolTip 会带上结论窗口时间,避免旧结论被误读成新结论。
    /// 未启用 SMART 采集时一律清空:关功能要能回到默认界面。
    /// 属于派生信息:失败只记日志,不影响监控主流程。
    /// 卡片属性只能在 UI 线程改:后台补算路径进来时先转投 Dispatcher。
    /// </summary>
    internal void RefreshDeviceVerificationBadges()
    {
        var dispatcher = App.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(RefreshDeviceVerificationBadges);
            return;
        }

        try
        {
            // 关掉 SMART 采集后界面要回到"没启用过"的样子:库里 24 小时内的结论不再挂到卡片上。
            // 结论本身留在库里,重新启用 SMART 时立即恢复,不必等新采集。
            var rows = IsSmartEnabled
                ? _historyStore.QueryReconciliations(null, DateTime.Now.AddHours(-VerificationFreshnessHours))
                : new List<History.ReconciliationRecord>();
            var nextVerification = new Dictionary<string, (string Text, string Info)>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in LatestVerificationPerDisk(rows))
            {
                var row = pair.Value;
                var text = DiskViewModel.DescribeVerification(row.State, row.ReadRatio, row.WriteRatio);
                if (string.IsNullOrEmpty(text)) continue;
                nextVerification[pair.Key] = (
                    text,
                    DiskViewModel.DescribeVerificationInfo(row.State, row.WindowFrom, row.WindowTo));
            }
            lock (_verificationGate)
            {
                _verificationByDisk.Clear();
                foreach (var pair in nextVerification)
                {
                    _verificationByDisk[pair.Key] = pair.Value;
                }
            }
            var disksSnapshot = dispatcher is null ? Disks.ToArray() : (IReadOnlyList<DiskViewModel>)Disks;
            foreach (var disk in disksSnapshot)
            {
                (string Text, string Info) verification;
                bool found;
                lock (_verificationGate)
                {
                    found = _verificationByDisk.TryGetValue(disk.DiskId, out verification);
                }
                disk.DeviceVerificationText = found ? verification.Text : string.Empty;
                disk.DeviceVerificationInfo = found ? verification.Info : DiskViewModel.VerificationToolTipBase;
            }
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "MainViewModel.RefreshDeviceVerificationBadges");
        }
    }

    /// <summary>
    /// 盘符 → 该盘要显示的对账记录:能判定的结论优先(不可判定的窗口不得顶掉上一条有效结论),
    /// 同等可显示性时取窗口右端最新的那条。一条记录挂多个盘符(一个物理盘多个分区)时按盘分发;
    /// 盘符映射为空的记录直接丢弃 —— 那正是"OS 侧无法对照",不能挂到任何盘上。
    /// </summary>
    internal static Dictionary<string, History.ReconciliationRecord> LatestVerificationPerDisk(
        IEnumerable<History.ReconciliationRecord> rows)
    {
        var latest = new Dictionary<string, History.ReconciliationRecord>(StringComparer.OrdinalIgnoreCase);
        var displayable = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (rows is null) return latest;
        foreach (var row in rows)
        {
            var rowUsable = DiskViewModel.IsVerificationDisplayable(row.State);
            foreach (var diskId in HistoryStore.ParseLogicalDrives(row.DiskIds))
            {
                if (latest.TryGetValue(diskId, out var current))
                {
                    var wins = displayable[diskId] != rowUsable
                        ? rowUsable
                        : row.WindowTo > current.WindowTo;
                    if (!wins) continue;
                }
                latest[diskId] = row;
                displayable[diskId] = rowUsable;
            }
        }
        return latest;
    }
}
