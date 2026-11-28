using DiskIoStats.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DiskIoStats.Tests;

[TestClass]
public class FormatHelperTests
{
    [DataRow(0L, "0")]
    [DataRow(999L, "999")]
    [DataRow(1000L, "1.0K")]
    [DataRow(1500L, "1.5K")]
    [DataRow(10_000L, "10.0K")]
    [DataRow(10_000_000L, "10.0M")]
    [DataRow(1_500_000_000L, "1.5G")]
    [DataTestMethod]
    public void FormatBytesCompact_ScalesCorrectly(long bytes, string expected)
    {
        Assert.AreEqual(expected, FormatHelper.FormatBytesCompact(bytes));
    }
}
