using System.Windows.Controls;
using System.Threading;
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

    /// <summary>P0-5 回归:Header 是含 Tag 的 GridViewColumnHeader 时,取 Tag 而非 ToString。</summary>
    [TestMethod]
    public void GetOriginalHeader_ReadsTagFromGridViewColumnHeader()
    {
        RunOnStaThread(() =>
        {
            var col = new GridViewColumn();
            col.Header = new GridViewColumnHeader { Content = "应用", Tag = "应用" };

            Assert.AreEqual("应用", ProcessListView.GetOriginalHeader(col));
        });
    }

    /// <summary>P0-5 回归:Header 被排序箭头替换为 StackPanel 后,若原 Tag 仍在则取 Tag。
    /// 关键场景:GridViewColumnHeader.Content 被换成 StackPanel,但 Tag 保留原始名。</summary>
    [TestMethod]
    public void GetOriginalHeader_ReadsTagWhenContentIsStackPanel()
    {
        RunOnStaThread(() =>
        {
            var col = new GridViewColumn();
            // 模拟 UpdateColumnHeaderArrows:Header 是 GridViewColumnHeader,Content 被换成 StackPanel,Tag 保留
            col.Header = new GridViewColumnHeader { Content = new StackPanel(), Tag = "应用" };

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
}
