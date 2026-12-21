using System.Windows.Controls;
using System.Threading;
using DiskIoStats.Config;
using DiskIoStats.Stats;
using DiskIoStats.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DiskIoStats.Tests;

[TestClass]
public class ProcessListViewHeaderTests
{
    private static void RunOnStaThread(Action action)
    {
        var thread = new Thread(() => action());
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    /// <summary>P0-5 回归:Header 是含 Tag 的 GridViewColumnHeader 时,用稳定列 Key 解析表头而非 ToString。</summary>
    [TestMethod]
    public void GetOriginalHeader_ResolvesStableColumnKeyFromTag()
    {
        RunOnStaThread(() =>
        {
            var col = new GridViewColumn();
            col.Header = new GridViewColumnHeader { Content = "应用", Tag = ProcessColumnKeys.App };

            Assert.AreEqual("应用", ProcessListView.GetOriginalHeader(col));
        });
    }

    /// <summary>
    /// P0-5 回归:Header 被排序箭头替换为 StackPanel 后,仍能由稳定列 Key 还原表头。
    /// 关键场景:GridViewColumnHeader.Content 被换成 StackPanel,Tag 保留 ASCII 列 Key。
    /// </summary>
    [TestMethod]
    public void GetOriginalHeader_ResolvesStableKeyWhenContentIsStackPanel()
    {
        RunOnStaThread(() =>
        {
            var col = new GridViewColumn();
            // 模拟 UpdateColumnHeaderArrows:Header 是 GridViewColumnHeader,Content 被换成 StackPanel,Tag 保留列 Key
            col.Header = new GridViewColumnHeader { Content = new StackPanel(), Tag = ProcessColumnKeys.App };

            var result = ProcessListView.GetOriginalHeader(col);
            Assert.AreEqual("应用", result);
            Assert.AreNotEqual("System.Windows.Controls.StackPanel", result);
        });
    }

    /// <summary>P0-5 回归:纯 string Header(未改造的兼容路径)仍能取到。</summary>
    [TestMethod]
    public void GetOriginalHeader_ReadsStringHeader()
    {
        // GridViewColumn is not a UI element, so no STA needed!
        var col = new GridViewColumn { Header = "总速度" };
        Assert.AreEqual("总速度", ProcessListView.GetOriginalHeader(col));
    }

    /// <summary>速度列表头随口径解析,Tag 保持稳定 Key 不随文案变化。</summary>
    [TestMethod]
    public void GetOriginalHeader_FollowsRankingFocusForSpeedColumns()
    {
        RunOnStaThread(() =>
        {
            var col = new GridViewColumn
            {
                Header = new GridViewColumnHeader { Content = "总速度", Tag = ProcessColumnKeys.TotalSpeed }
            };

            Assert.AreEqual("总速度", ProcessListView.GetOriginalHeader(col));
            Assert.AreEqual("本次合计", ProcessListView.GetOriginalHeader(col, RankingFocusMode.SinceStart));
            Assert.AreEqual("近1h合计", ProcessListView.GetOriginalHeader(col, RankingFocusMode.LastHour));
        });
    }

    /// <summary>Tag 只承载稳定 ASCII 列 Key,与展示 Content 解耦。</summary>
    [TestMethod]
    public void GetColumnKey_ReadsStableAsciiTagOnly()
    {
        RunOnStaThread(() =>
        {
            var col = new GridViewColumn
            {
                Header = new GridViewColumnHeader { Content = "ETW写卷", Tag = ProcessColumnKeys.ActualWriteDrive }
            };

            Assert.AreEqual(ProcessColumnKeys.ActualWriteDrive, ProcessListView.GetColumnKey(col));
            Assert.IsNull(ProcessListView.GetColumnKey(new GridViewColumn { Header = "总速度" }),
                "纯 string Header 无稳定列 Key");
        });
    }
}
