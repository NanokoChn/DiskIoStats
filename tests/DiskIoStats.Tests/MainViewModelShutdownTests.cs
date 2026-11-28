using DiskIoStats.Collector;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class MainViewModelShutdownTests
{
    [TestMethod]
    public async Task Dispose_WaitsForInFlightProcessSamplingBeforeDisposingCollector()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var collector = new BlockingProcessCollector();
        var viewModel = new MainViewModel(historyBaseDirectory: directory);
        try
        {
            viewModel.AttachProcessCollector(collector);
            var refreshTask = viewModel.RefreshProcessesAsync();
            Assert.IsTrue(collector.SamplingStarted.Wait(TimeSpan.FromSeconds(2)));

            var disposeTask = Task.Run(viewModel.Dispose);
            await Task.Delay(50);
            Assert.IsFalse(collector.IsDisposed, "在途采样结束前不应释放采集器");

            collector.AllowSamplingToFinish.Set();
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(2));
            await refreshTask.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.IsTrue(collector.IsDisposed);
        }
        finally
        {
            collector.AllowSamplingToFinish.Set();
            viewModel.Dispose();
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private sealed class BlockingProcessCollector : IProcessIoCollector
    {
        public ManualResetEventSlim SamplingStarted { get; } = new();
        public ManualResetEventSlim AllowSamplingToFinish { get; } = new();
        public bool IsDisposed { get; private set; }

        public IReadOnlyList<ProcessIoSample> GetSamples()
        {
            SamplingStarted.Set();
            AllowSamplingToFinish.Wait(TimeSpan.FromSeconds(5));
            return Array.Empty<ProcessIoSample>();
        }

        public void Dispose()
        {
            IsDisposed = true;
        }
    }
}
