using DiskIoStats.Config;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

/// <summary>
/// P1 应用详情弹窗文件滚动窗口 + P1 按钮状态机 回归测试。
/// 覆盖:路径规范化去重、30秒过期、100条上限、重置反馈、回顾倒计时。
/// </summary>
[TestClass]
public sealed class AppDetailAndButtonStateTests
{
    // ============ 文件滚动窗口 ============

    [TestMethod]
    public void AppendFileSnapshot_NormalizesAndDedupsByPath()
    {
        var vm = new AppDetailWindowViewModel();
        var now = new DateTime(2026, 7, 15, 12, 0, 0);

        // 同一文件的两种表示(\\?\ 前缀 + 大小写差异)应合并
        vm.AppendFileSnapshot(new[]
        {
            (@"\\?\C:\Users\test\file.txt", 100L, 200L),
            (@"c:\users\test\file.txt", 50L, 80L)
        }, now);

        Assert.AreEqual(1, vm.Files.Count, "同一路径两种表示应去重合并为 1 条");
        Assert.AreEqual(150L, vm.Files[0].ReadBytes, "读取量应累加");
        Assert.AreEqual(280L, vm.Files[0].WriteBytes, "写入量应累加");
    }

    [TestMethod]
    public void AppendFileSnapshot_NormalizesForwardSlashSeparator()
    {
        var vm = new AppDetailWindowViewModel();
        var now = new DateTime(2026, 7, 15, 12, 0, 0);

        vm.AppendFileSnapshot(new[]
        {
            (@"C:/data/log.txt", 100L, 0L),
            (@"C:\data\log.txt", 50L, 0L)
        }, now);

        Assert.AreEqual(1, vm.Files.Count, "正反斜杠应视为同一路径");
        Assert.AreEqual(150L, vm.Files[0].ReadBytes);
    }

    [TestMethod]
    public void AppendFileSnapshot_EvictsEntriesOlderThan30Seconds()
    {
        var vm = new AppDetailWindowViewModel();
        var t0 = new DateTime(2026, 7, 15, 12, 0, 0);

        // 35 秒前的文件(已超 30s 窗口)
        vm.AppendFileSnapshot(new[] { (@"C:\old.txt", 1000L, 0L) }, t0);
        // 当前时刻新文件
        vm.AppendFileSnapshot(new[] { (@"C:\new.txt", 100L, 0L) }, t0.AddSeconds(35));

        Assert.AreEqual(1, vm.Files.Count, "超 30s 的旧条目应被淘汰");
        Assert.AreEqual(@"C:\new.txt", vm.Files[0].DisplayPath);
    }

    [TestMethod]
    public void AppendFileSnapshot_CapsAt100Entries()
    {
        var vm = new AppDetailWindowViewModel();
        var now = new DateTime(2026, 7, 15, 12, 0, 0);

        // 插入 150 个不同文件(均小于 100 字节)
        var snapshot = Enumerable.Range(0, 150)
            .Select(i => ($@"C:\file{i:D3}.dat", (long)(i + 1), 0L))
            .ToList();
        vm.AppendFileSnapshot(snapshot, now);

        Assert.AreEqual(AppDetailWindowViewModel.MaxEntries, vm.Files.Count, "应限制在 100 条");
        // 按总 I/O 降序,前 100 个最大者保留(i=149..50)
        Assert.AreEqual(@"C:\file149.dat", vm.Files[0].DisplayPath, "最大 I/O 应排首位");
    }

    [TestMethod]
    public void AppendFileSnapshot_UpdatesLastSeenOnSubsequentSnapshot()
    {
        var vm = new AppDetailWindowViewModel();
        var t0 = new DateTime(2026, 7, 15, 12, 0, 0);
        var t1 = t0.AddSeconds(10);

        vm.AppendFileSnapshot(new[] { (@"C:\file.txt", 100L, 0L) }, t0);
        vm.AppendFileSnapshot(new[] { (@"C:\file.txt", 50L, 0L) }, t1);

        Assert.AreEqual(1, vm.Files.Count);
        Assert.AreEqual(150L, vm.Files[0].ReadBytes);
        Assert.AreEqual(t1, vm.Files[0].LastSeenAt, "最后访问时间应更新为最新");
    }

    [TestMethod]
    public void AppendFileSnapshot_SkipsEmptyFilePaths()
    {
        var vm = new AppDetailWindowViewModel();
        var now = new DateTime(2026, 7, 15, 12, 0, 0);

        vm.AppendFileSnapshot(new[] { ("", 100L, 0L), (@"C:\valid.txt", 50L, 0L) }, now);

        Assert.AreEqual(1, vm.Files.Count, "空路径应跳过");
    }

    [TestMethod]
    public void ClearWindow_RemovesAllEntries()
    {
        var vm = new AppDetailWindowViewModel();
        var now = new DateTime(2026, 7, 15, 12, 0, 0);
        vm.AppendFileSnapshot(new[] { (@"C:\file.txt", 100L, 0L) }, now);

        vm.ClearWindow();

        Assert.AreEqual(0, vm.Files.Count);
    }

    [TestMethod]
    public void PurgeExpired_RemovesStaleEntriesWithoutNewSnapshot()
    {
        // P2复审:停止采样后(无新快照),PurgeExpired 仍应淘汰超 30s 的条目
        var vm = new AppDetailWindowViewModel();
        var t0 = new DateTime(2026, 7, 15, 12, 0, 0);
        vm.AppendFileSnapshot(new[] { (@"C:\old.txt", 100L, 0L) }, t0);

        // 35 秒后调用 PurgeExpired(无新 AppendFileSnapshot)
        vm.PurgeExpired(t0.AddSeconds(35));

        Assert.AreEqual(0, vm.Files.Count, "无新快照时 PurgeExpired 也应淘汰超 30s 条目");
    }

    [TestMethod]
    public void PurgeExpired_KeepsFreshEntries()
    {
        var vm = new AppDetailWindowViewModel();
        var t0 = new DateTime(2026, 7, 15, 12, 0, 0);
        vm.AppendFileSnapshot(new[] { (@"C:\file.txt", 100L, 0L) }, t0);

        // 10 秒后(未超 30s)不应淘汰
        vm.PurgeExpired(t0.AddSeconds(10));

        Assert.AreEqual(1, vm.Files.Count, "未超 30s 的条目应保留");
    }

    [TestMethod]
    public void PurgeExpired_NoEntries_NoOp()
    {
        var vm = new AppDetailWindowViewModel();
        vm.PurgeExpired(DateTime.Now);  // 无条目,不应抛异常
        Assert.AreEqual(0, vm.Files.Count);
    }

    [TestMethod]
    public void SyncInstances_ReplacesInstanceList()
    {
        var vm = new AppDetailWindowViewModel();
        vm.SyncInstances(new[]
        {
            new ProcessInstanceInfo(100, "1 KB/s", "2 KB/s", "1m")
        });
        Assert.AreEqual(1, vm.Instances.Count);

        vm.SyncInstances(new[]
        {
            new ProcessInstanceInfo(200, "3 KB/s", "4 KB/s", "2m"),
            new ProcessInstanceInfo(300, "5 KB/s", "6 KB/s", "3m")
        });
        Assert.AreEqual(2, vm.Instances.Count);
        Assert.AreEqual(200, vm.Instances[0].Pid);
    }

    // ============ 列移动边界(跳过固定列) ============

    [TestMethod]
    public void MoveColumnDown_SkipsFixedColumnsWhenFindingSwapTarget()
    {
        var settings = new AppSettings();
        var vm = new ProcessListViewModel();
        vm.ApplySettings(settings);

        // ActualWriteDrive 默认在第 1 位(App 之后),下移应跳过固定列
        var col = vm.ColumnConfigs.First(c => c.Key == ProcessColumnKeys.ActualWriteDrive);
        int originalIndex = vm.ColumnConfigs.IndexOf(col);

        vm.MoveColumnDownCommand.Execute(col);

        int newIndex = vm.ColumnConfigs.IndexOf(col);
        Assert.IsTrue(newIndex > originalIndex, "下移后索引应增大");
        Assert.IsTrue(col.UserConfigured);
    }
}
