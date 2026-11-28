using System.ComponentModel;
using DiskIoStats.Anomaly;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class AnomalyEventItemViewModelTests
{
    [TestMethod]
    public void UpdateFrom_RaisesNotificationsForDerivedSuspectProperties()
    {
        var vm = new AnomalyEventItemViewModel(CreateEvent());
        var notified = new List<string>();
        ((INotifyPropertyChanged)vm).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                notified.Add(e.PropertyName);
            }
        };

        vm.UpdateFrom(CreateEvent(
            new AnomalySuspect("second", "2", null, "30 B/s", "40 B/s", 30, 40),
            new AnomalySuspect("third", "3", null, "50 B/s", "60 B/s", 50, 60),
            new AnomalySuspect("fourth", "4", null, "70 B/s", "80 B/s", 70, 80),
            new AnomalySuspect("fifth", "5", null, "90 B/s", "100 B/s", 90, 100)));

        Assert.IsTrue(vm.HasAdditionalSuspects);
        Assert.AreEqual(3, vm.AdditionalSuspectCount);
        Assert.IsTrue(vm.HasSuspectedProcesses);
        Assert.AreEqual("second", vm.SuspectedProcesses[0].ProcessName);
        StringAssert.Contains(vm.SuspectedProcessesToolTipText, "second");
        StringAssert.Contains(vm.SuspectedProcessesToolTipText, "fourth");

        CollectionAssert.Contains(notified, nameof(AnomalyEventItemViewModel.HasAdditionalSuspects));
        CollectionAssert.Contains(notified, nameof(AnomalyEventItemViewModel.HasSuspectedProcesses));
        CollectionAssert.Contains(notified, nameof(AnomalyEventItemViewModel.SuspectedProcesses));
        CollectionAssert.Contains(notified, nameof(AnomalyEventItemViewModel.SuspectedProcessesToolTipText));
    }

    private static AnomalyEvent CreateEvent(params AnomalySuspect[] suspects) => new()
    {
        Id = "anomaly-1",
        DiskId = "C:",
        Type = AnomalyType.Burst,
        Direction = AnomalyDirection.Write,
        Severity = AnomalySeverity.Warning,
        Status = AnomalyStatus.Active,
        StartedAt = new DateTime(2026, 8, 7, 10, 0, 0),
        PeakBytesPerSec = 100,
        TotalReadBytes = 200,
        TotalWriteBytes = 300,
        RuleSummary = "test",
        SuspectedProcesses = suspects.ToList()
    };
}
