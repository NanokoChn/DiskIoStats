using DiskIoStats.Anomaly;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

/// <summary>
/// Task 2 回归:异常页 Tab 与筛选器只认稳定 ASCII Key,方向/状态/级别直接比对枚举,
/// 对象筛选走 <c>AnomalyConstants.IsApplicationEvent</c>,不再反查中文展示文案。
/// </summary>
[TestClass]
public sealed class AnomalyFilterKeyTests
{
    private static MainViewModel CreateViewModel()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return new MainViewModel(historyBaseDirectory: directory);
    }

    private static AnomalyEventItemViewModel Item(
        string id,
        AnomalyDirection direction = AnomalyDirection.Write,
        AnomalySeverity severity = AnomalySeverity.Warning,
        AnomalyStatus status = AnomalyStatus.Active,
        string diskId = "C:",
        AnomalyType type = AnomalyType.Burst)
        => new(new AnomalyEvent
        {
            Id = id,
            DiskId = diskId,
            Type = type,
            Direction = direction,
            Severity = severity,
            Status = status,
            StartedAt = DateTime.Now.AddMinutes(-5),
            PeakBytesPerSec = 100,
            RuleSummary = "test"
        });

    private static List<string> Ids(MainViewModel vm)
        => vm.FilteredAnomalyEvents.Select(e => e.Id).OrderBy(id => id, StringComparer.Ordinal).ToList();

    [TestMethod]
    public void Defaults_UseStableAsciiKeys()
    {
        using var vm = CreateViewModel();

        Assert.AreEqual(AnomalyTabKeys.Active, vm.SelectedAnomalyTab);
        Assert.AreEqual(AnomalyDiskFilterKeys.All, vm.AnomalyDiskFilter);
        Assert.AreEqual(AnomalyTimeFilterKeys.Last24Hours, vm.AnomalyTimeFilter);
        Assert.AreEqual(AnomalyObjectFilterKeys.All, vm.AnomalyObjectFilter);
        Assert.AreEqual(AnomalyDirectionFilterKeys.All, vm.AnomalyDirectionFilter);
        Assert.AreEqual(AnomalyStatusFilterKeys.All, vm.AnomalyStatusFilter);
        Assert.AreEqual(AnomalySeverityFilterKeys.All, vm.AnomalyTypeFilter);
    }

    [TestMethod]
    public void DirectionFilter_ComparesEnumNotDirectionText()
    {
        using var vm = CreateViewModel();
        vm.AnomalyEvents.Add(Item("read", AnomalyDirection.Read));
        vm.AnomalyEvents.Add(Item("write", AnomalyDirection.Write));

        vm.AnomalyDirectionFilter = AnomalyDirectionFilterKeys.Write;
        CollectionAssert.AreEqual(new[] { "write" }, Ids(vm));

        vm.AnomalyDirectionFilter = AnomalyDirectionFilterKeys.Read;
        CollectionAssert.AreEqual(new[] { "read" }, Ids(vm));

        vm.AnomalyDirectionFilter = AnomalyDirectionFilterKeys.All;
        CollectionAssert.AreEqual(new[] { "read", "write" }, Ids(vm));
    }

    [TestMethod]
    public void StatusFilter_ComparesEnumNotStatusText()
    {
        using var vm = CreateViewModel();
        vm.AnomalyEvents.Add(Item("active"));
        vm.AnomalyEvents.Add(Item("recovered", status: AnomalyStatus.Recovered));

        vm.SelectedAnomalyTab = AnomalyTabKeys.History;
        CollectionAssert.AreEqual(new[] { "recovered" }, Ids(vm));

        vm.AnomalyStatusFilter = AnomalyStatusFilterKeys.Recovered;
        CollectionAssert.AreEqual(new[] { "recovered" }, Ids(vm));

        vm.AnomalyStatusFilter = AnomalyStatusFilterKeys.Active;
        Assert.AreEqual(0, vm.FilteredAnomalyEvents.Count(), "历史页签下没有持续中事件");
    }

    [TestMethod]
    public void SeverityFilter_UsesStableKeys()
    {
        using var vm = CreateViewModel();
        vm.AnomalyEvents.Add(Item("critical", severity: AnomalySeverity.Critical));
        vm.AnomalyEvents.Add(Item("info", severity: AnomalySeverity.Info));

        vm.AnomalyTypeFilter = AnomalySeverityFilterKeys.Critical;
        CollectionAssert.AreEqual(new[] { "critical" }, Ids(vm));

        vm.AnomalyTypeFilter = AnomalySeverityFilterKeys.Info;
        CollectionAssert.AreEqual(new[] { "info" }, Ids(vm));
    }

    [TestMethod]
    public void ObjectFilter_UsesIsApplicationEventHelper()
    {
        using var vm = CreateViewModel();
        vm.AnomalyEvents.Add(Item("disk"));
        // 兼容旧数据:只写 DiskId="应用"、Type 不是 ApplicationLimit 的记录仍归类为应用事件
        vm.AnomalyEvents.Add(Item("legacy-app", diskId: AnomalyConstants.ApplicationDiskId, type: AnomalyType.Burst));
        vm.AnomalyEvents.Add(Item("typed-app", diskId: "D:", type: AnomalyType.ApplicationLimit));

        vm.AnomalyObjectFilter = AnomalyObjectFilterKeys.Disk;
        CollectionAssert.AreEqual(new[] { "disk" }, Ids(vm));

        vm.AnomalyObjectFilter = AnomalyObjectFilterKeys.Application;
        CollectionAssert.AreEqual(new[] { "legacy-app", "typed-app" }, Ids(vm));
    }

    [TestMethod]
    public void TabKeys_PartitionByStatus()
    {
        using var vm = CreateViewModel();
        vm.AnomalyEvents.Add(Item("active"));
        vm.AnomalyEvents.Add(Item("recovered", status: AnomalyStatus.Recovered));
        vm.AnomalyEvents.Add(Item("acknowledged", status: AnomalyStatus.Acknowledged));
        vm.AnomalyEvents.Add(Item("ignored", status: AnomalyStatus.Ignored));
        vm.AnomalyEvents.Add(Item("trusted", status: AnomalyStatus.Trusted));

        vm.SelectedAnomalyTab = AnomalyTabKeys.Active;
        CollectionAssert.AreEqual(new[] { "active" }, Ids(vm));

        vm.SelectedAnomalyTab = AnomalyTabKeys.History;
        CollectionAssert.AreEqual(new[] { "acknowledged", "recovered" }, Ids(vm));

        vm.SelectedAnomalyTab = AnomalyTabKeys.Ignored;
        CollectionAssert.AreEqual(new[] { "ignored", "trusted" }, Ids(vm));
    }

    /// <summary>应用级事件的 DiskId 字面值保持"应用",SQLite 存量数据不被破坏。</summary>
    [TestMethod]
    public void AnomalyConstants_KeepsPersistedApplicationDiskId()
    {
        Assert.AreEqual("应用", AnomalyConstants.ApplicationDiskId);

        Assert.IsTrue(AnomalyConstants.IsApplicationEvent(new AnomalyEvent
        {
            DiskId = "C:", Type = AnomalyType.ApplicationLimit
        }));
        Assert.IsTrue(AnomalyConstants.IsApplicationEvent(new AnomalyEvent
        {
            DiskId = AnomalyConstants.ApplicationDiskId, Type = AnomalyType.Burst
        }));
        Assert.IsFalse(AnomalyConstants.IsApplicationEvent(new AnomalyEvent
        {
            DiskId = "C:", Type = AnomalyType.Burst
        }));
    }

    /// <summary>筛选选项必须同时给出稳定 Key 与中文 Label,供 ComboBox 的 SelectedValue/DisplayMemberPath 绑定。</summary>
    [TestMethod]
    public void FilterOptions_ExposeAsciiKeysWithChineseLabels()
    {
        using var vm = CreateViewModel();

        AssertOption(vm.AnomalyDirectionFilterOptions, AnomalyDirectionFilterKeys.Write, "写入");
        AssertOption(vm.AnomalyStatusFilterOptions, AnomalyStatusFilterKeys.Acknowledged, "已确认");
        AssertOption(vm.AnomalyTypeFilterOptions, AnomalySeverityFilterKeys.Critical, "严重");
        AssertOption(vm.AnomalyObjectFilterOptions, AnomalyObjectFilterKeys.Application, "应用事件");
        AssertOption(vm.AnomalyTimeFilterOptions, AnomalyTimeFilterKeys.Last7Days, "最近7天");
        AssertOption(vm.AnomalyDiskFilterOptions, AnomalyDiskFilterKeys.All, "全部");

        foreach (var option in vm.AnomalyDirectionFilterOptions
                     .Concat(vm.AnomalyStatusFilterOptions)
                     .Concat(vm.AnomalyTypeFilterOptions)
                     .Concat(vm.AnomalyObjectFilterOptions)
                     .Concat(vm.AnomalyTimeFilterOptions))
        {
            Assert.IsTrue(option.Key.All(char.IsAscii), $"筛选 Key 必须是 ASCII: {option.Key}");
        }
    }

    private static void AssertOption(
        IEnumerable<Models.LocalizedOption> options, string expectedKey, string expectedLabel)
    {
        var option = options.SingleOrDefault(o => o.Key == expectedKey);
        Assert.IsNotNull(option, $"应包含 Key={expectedKey}");
        Assert.AreEqual(expectedLabel, option!.Label);
    }
}
