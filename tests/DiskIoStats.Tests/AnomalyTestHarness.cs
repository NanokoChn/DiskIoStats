using System;
using System.Collections.Generic;
using System.IO;
using DiskIoStats.Anomaly;
using DiskIoStats.Config;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

    /// <summary>
    /// Helper class for constructing MainViewModel and invoking UpdateAnomalies for testing.
    /// </summary>
    public static class AnomalyTestHarness
    {
        /// <summary>
        /// Creates a MainViewModel with an active anomaly event.
        /// </summary>
        /// <param name="initialFilteredCount">Outputs the initial count of filtered anomalies.</param>
        /// <returns>Configured MainViewModel instance.</returns>
        public static MainViewModel CreateMainViewModelWithActiveAnomaly(out int initialFilteredCount)
        {
            return CreateMainViewModelWithAnomalyOnDisk("C:", out initialFilteredCount);
        }

        /// <summary>
        /// Creates a MainViewModel with an active anomaly event on the specified disk.
        /// </summary>
        /// <param name="diskId">Disk ID to create the anomaly on.</param>
        /// <param name="initialFilteredCount">Outputs the initial count of filtered anomalies.</param>
        /// <returns>Configured MainViewModel instance.</returns>
        public static MainViewModel CreateMainViewModelWithAnomalyOnDisk(string diskId, out int initialFilteredCount)
        {
            // Create a temporary directory for the HistoryStore
            var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);

            var viewModel = new MainViewModel(historyBaseDirectory: directory);

            // Enable anomaly detection with BurstWrite rules
            var settings = new AppSettings
            {
                AnomalyRules = new AnomalyRuleSettings
                {
                    Enabled = true,
                    BurstWriteBytes = 100,
                    BurstReadBytes = long.MaxValue,
                    BurstWindowMinutes = 10,
                    SustainedHighWriteBytesPerSec = long.MaxValue,
                    SustainedHighReadBytesPerSec = long.MaxValue,
                    LowSustainedWriteBytesPerSec = long.MaxValue
                }
            };
            viewModel.ApplySettings(settings);

            // Trigger first anomaly creation
            var now = DateTime.Now;
            var samples = new[] { new DiskSample(diskId, 0, 120, now) };
            viewModel.UpdateAnomalies(samples);

            initialFilteredCount = viewModel.FilteredAnomalyEvents?.Count() ?? 0;

            return viewModel;
        }

    /// <summary>
    /// Feeds stable samples (no change) to trigger UpdateAnomalies early return.
    /// </summary>
    /// <param name="viewModel">MainViewModel instance.</param>
    public static void FeedStableSamples(MainViewModel viewModel)
    {
        var now = DateTime.Now;
        var samples = new[] { new DiskSample("C:", 0, 0, now) };
        viewModel.UpdateAnomalies(samples);
    }
}
