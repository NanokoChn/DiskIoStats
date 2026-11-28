using System.Globalization;
using System.Windows;
using System.Windows.Data;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Converters;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DiskIoStats.Tests;

[TestClass]
public class UiRemediationConverterTests
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    [TestMethod]
    public void AttributionConfidenceTextConverter_UsesUserFacingLabels()
    {
        var converter = new AttributionConfidenceTextConverter();

        Assert.AreEqual("高置信", converter.Convert(AttributionConfidence.High, typeof(string), null!, Culture));
        Assert.AreEqual("低置信", converter.Convert(AttributionConfidence.Low, typeof(string), null!, Culture));
        Assert.AreEqual(string.Empty, converter.Convert(null!, typeof(string), null!, Culture));
    }

    [TestMethod]
    public void StringEqualsToBoolConverter_ConvertsSelectedValueToCheckedState()
    {
        var converter = new StringEqualsToBoolConverter();

        Assert.AreEqual(true, converter.Convert("卡片视图", typeof(bool), "卡片视图", Culture));
        Assert.AreEqual(false, converter.Convert("卡片视图", typeof(bool), "紧凑视图", Culture));
    }

    [TestMethod]
    public void StringEqualsToBoolConverter_ConvertsCheckedStateBackToParameter()
    {
        var converter = new StringEqualsToBoolConverter();

        Assert.AreEqual("历史事件", converter.ConvertBack(true, typeof(string), "历史事件", Culture));
        Assert.AreSame(Binding.DoNothing, converter.ConvertBack(false, typeof(string), "历史事件", Culture));
    }
}
