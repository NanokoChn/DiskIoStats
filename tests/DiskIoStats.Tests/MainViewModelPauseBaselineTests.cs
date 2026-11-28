using DiskIoStats.Collector;
using DiskIoStats.Config;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class MainViewModelPauseBaselineTests
{
    [TestMethod]
    public void Start_DiscardsProcessRateBaseline()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });
            var collector = new RecordingProcessCollector();
            viewModel.AttachProcessCollector(collector);
            viewModel.Pause();

            viewModel.Start();

            Assert.AreEqual(1, collector.DiscardCalls,
                "恢复监控应丢弃进程差分基线,避免把暂停期间 I/O 计入恢复后首样本");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void OnPowerResume_DiscardsProcessRateBaseline()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });
            var collector = new RecordingProcessCollector();
            viewModel.AttachProcessCollector(collector);

            viewModel.OnPowerResume();

            Assert.AreEqual(1, collector.DiscardCalls,
                "电源恢复应丢弃进程差分基线,避免把睡眠期间 I/O 计入恢复后首样本");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private sealed class RecordingProcessCollector : IProcessIoCollector
    {
        public int DiscardCalls { get; private set; }
        public IReadOnlyList<ProcessIoSample> GetSamples() => Array.Empty<ProcessIoSample>();
        public void DiscardRateBaseline() => DiscardCalls++;
        public void Dispose() { }
    }
}
