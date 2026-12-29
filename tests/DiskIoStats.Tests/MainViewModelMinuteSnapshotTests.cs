using DiskIoStats.Collector;
using DiskIoStats.Config;
using DiskIoStats.History;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;
using DiskIoStats.Views;
using Microsoft.Data.Sqlite;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Threading;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class MainViewModelMinuteSnapshotTests
{
    [TestMethod]
    public async Task Reset_PersistsPartialMinuteBeforeClearingProcessAccumulators()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });
            var now = DateTime.Now;

            viewModel.ProcessList.UpdateProcesses(new[]
            {
                new ProcessIoSample("worker", 10, @"C:\Tools\worker.exe", 100, 200, 10, 20, now)
            });
            viewModel.MinuteTickForTesting();
            await WaitForTotalsAsync(viewModel.HistoryStore, now, expectedRead: 100, expectedWrite: 200);

            viewModel.ProcessList.UpdateProcesses(new[]
            {
                new ProcessIoSample("worker", 10, @"C:\Tools\worker.exe", 40, 60, 4, 6, now.AddSeconds(5))
            });
            viewModel.Reset();

            await WaitForTotalsAsync(viewModel.HistoryStore, now, expectedRead: 140, expectedWrite: 260);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private static async Task WaitForTotalsAsync(
        HistoryStore store,
        DateTime timestamp,
        long expectedRead,
        long expectedWrite)
    {
        var timeout = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < timeout)
        {
            var points = store.QueryTrend(new HistoryTrendQuery
            {
                AppName = "worker",
                From = timestamp.Date,
                To = timestamp.Date.AddDays(1).AddTicks(-1)
            });
            if (points.Sum(point => point.ReadBytes) == expectedRead
                && points.Sum(point => point.WriteBytes) == expectedWrite)
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.Fail($"未在超时前观察到预期分钟累计：read={expectedRead}, write={expectedWrite}");
    }

    [TestMethod]
    public async Task RecordMinuteSnapshot_UsesPerTickPeakAndAverage()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });
            var now = DateTime.Now;
            var collector = new SequenceProcessCollector(
                new[]
                {
                    new ProcessIoSample("worker", 10, @"C:\Tools\worker.exe", 100, 200, 10, 20, now)
                },
                new[]
                {
                    // ProcessIoSample.ReadBytes 是"本 tick 增量"(生产链由 ProcessIoRateTracker 差分得到),
                    // 第二次 200/300 与第一次 100/200 相加才是累计 300/500。
                    new ProcessIoSample("worker", 10, @"C:\Tools\worker.exe", 200, 300, 30, 50, now.AddSeconds(2))
                });
            viewModel.AttachProcessCollector(collector);

            await viewModel.RefreshProcessesAsync();
            await viewModel.RefreshProcessesAsync();
            viewModel.MinuteTickForTesting();

            await WaitForTotalsAsync(viewModel.HistoryStore, now, expectedRead: 300, expectedWrite: 500);

            var row = QuerySingleMinuteRow(directory, "worker");
            Assert.AreEqual(30, row.peakRead, "峰值应为分钟内采样峰值,而非分钟 tick 瞬时值");
            Assert.AreEqual(50, row.peakWrite, "峰值应为分钟内采样峰值,而非分钟 tick 瞬时值");
            Assert.AreEqual(20, row.avgRead, "均值应为分钟内采样均值");
            Assert.AreEqual(35, row.avgWrite, "均值应为分钟内采样均值");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task ProcessCollectionDisabledThenReenabled_DoesNotLoseFirstSegment()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });
            var now = DateTime.Now;

            viewModel.ProcessList.UpdateProcesses(new[]
            {
                new ProcessIoSample("worker", 10, @"C:\Tools\worker.exe", 100, 200, 10, 20, now)
            });
            viewModel.MinuteTickForTesting();
            await WaitForTotalsAsync(viewModel.HistoryStore, now, expectedRead: 100, expectedWrite: 200);

            // 关闭进程采集:ProcessList 清空累计器;分钟基线必须同步清空。
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = false });
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = true });

            viewModel.ProcessList.UpdateProcesses(new[]
            {
                new ProcessIoSample("worker", 10, @"C:\Tools\worker.exe", 50, 80, 5, 8, now.AddSeconds(5))
            });
            viewModel.MinuteTickForTesting();

            // 若旧基线(100/200)残留,第二段增量会被夹成 0,总和停在 100/200。
            await WaitForTotalsAsync(viewModel.HistoryStore, now, expectedRead: 150, expectedWrite: 280);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task ProcessCollectionToggle_DiscardsRawTrackerBaseline_DisabledBytesNotCounted()
    {
        // 回归(审查 P1-3):停用期间累计的字节不能被重开后的首次差分计入。
        // 这里用真实 ProcessIoRateTracker + 可控累计计数器,覆盖生产差分路径。
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });
            var now = DateTime.Now;
            var collector = new TrackerProcessCollector();
            viewModel.AttachProcessCollector(collector);

            collector.Set(10, 20, now);
            await viewModel.RefreshProcessesAsync(); // 首帧只建基线

            collector.Set(110, 220, now.AddSeconds(5));
            await viewModel.RefreshProcessesAsync(); // 采样 100/200
            viewModel.MinuteTickForTesting();
            await WaitForTotalsAsync(viewModel.HistoryStore, now, expectedRead: 100, expectedWrite: 200);

            // 关闭采集,停用期间累计 60/60;重开后首帧必须只重建基线。
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = false });
            collector.Set(170, 280, now.AddSeconds(10));
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = true });
            await viewModel.RefreshProcessesAsync();
            viewModel.MinuteTickForTesting();

            collector.Set(190, 310, now.AddSeconds(15));
            await viewModel.RefreshProcessesAsync(); // 只应计入 20/30
            viewModel.MinuteTickForTesting();

            await WaitForTotalsAsync(viewModel.HistoryStore, now, expectedRead: 120, expectedWrite: 230);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private sealed class TrackerProcessCollector : IProcessIoCollector
    {
        private readonly ProcessIoRateTracker _tracker = new();
        private static readonly DateTime ProcessStart = new(2026, 1, 1, 0, 0, 0);
        private ulong _read;
        private ulong _write;
        private DateTime _timestamp = DateTime.Now;

        public void Set(ulong read, ulong write, DateTime timestamp)
        {
            _read = read;
            _write = write;
            _timestamp = timestamp;
        }

        public IReadOnlyList<ProcessIoSample> GetSamples()
            => _tracker.Update(new[]
            {
                new ProcessIoCounterSnapshot(
                    10, "worker", @"C:\Tools\worker.exe", _read, _write, _timestamp, ProcessStart)
            });

        public void DiscardRateBaseline() => _tracker.Reset();

        public void Dispose() => _tracker.Reset();
    }

    private static (long peakRead, long peakWrite, long avgRead, long avgWrite) QuerySingleMinuteRow(
        string directory, string appName)
    {
        using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "history.db")}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT peak_read_bps, peak_write_bps, avg_read_bps, avg_write_bps
            FROM app_minute_stats WHERE app_name = @app LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@app", appName);
        using var reader = cmd.ExecuteReader();
        Assert.IsTrue(reader.Read(), "应存在 app_minute 行");
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
    }

    private sealed class SequenceProcessCollector : IProcessIoCollector
    {
        private readonly Queue<IReadOnlyList<ProcessIoSample>> _batches;

        public SequenceProcessCollector(params IReadOnlyList<ProcessIoSample>[] batches)
        {
            _batches = new Queue<IReadOnlyList<ProcessIoSample>>(batches);
        }

        public IReadOnlyList<ProcessIoSample> GetSamples()
            => _batches.Count > 0 ? _batches.Dequeue() : Array.Empty<ProcessIoSample>();

        public void Dispose() { }
    }

    [TestMethod]
    public async Task RecordMinuteSnapshot_ProcessCollectionDisabled_StillPersistsDiskMinuteStats()
    {
        // P1-2(第四轮复审):关闭进程采集后,按盘分钟落盘应继续产生记录。
        // 磁盘统计独立于进程采集,RecordMinuteSnapshot 在 ProcessCollectionEnabled 检查前调用 RecordDiskMinuteSnapshot。
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings
            {
                CsvExportEnabled = false,
                ProcessCollectionEnabled = false
            });

            // 注入磁盘采样数据(绕过真实磁盘采集):C: 读 100B/s,写 200B/s
            var now = DateTime.Now;
            viewModel.AggregatorForTesting!.AddSample(new DiskSample("C:", 100, 200, now));

            // 即使 ProcessCollectionEnabled=false,RecordMinuteSnapshot 仍应记录磁盘分钟统计
            viewModel.MinuteTickForTesting();

            var sid = viewModel.CurrentSessionIdForTesting;
            var timeout = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < timeout)
            {
                var summaries = viewModel.HistoryStore.QueryDiskSessionSummaries(sid);
                if (summaries.Count > 0)
                {
                    var c = summaries.First(s => s.DiskId == "C:");
                    Assert.IsTrue(c.TotalRead > 0, "关闭进程采集后,按盘分钟读取统计仍应落盘");
                    Assert.IsTrue(c.TotalWrite > 0, "关闭进程采集后,按盘分钟写入统计仍应落盘");
                    return;
                }
                await Task.Delay(20);
            }
            Assert.Fail("关闭进程采集后,disk_minute_stats 仍应有按盘记录");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task RecordDiskMinuteSnapshot_WriteFailure_RetriesSameDeltaNextTick()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = false });
            var now = DateTime.Now;
            viewModel.AggregatorForTesting!.AddSample(new DiskSample("C:", 100, 200, now));
            viewModel.HistoryStore.FailMinuteWrites = true;

            viewModel.MinuteTickForTesting();
            await Task.Delay(80);
            Assert.AreEqual(0, viewModel.HistoryStore.QueryDiskSessionSummaries(viewModel.CurrentSessionIdForTesting).Count,
                "写失败时不应落盘");

            viewModel.HistoryStore.FailMinuteWrites = false;
            viewModel.MinuteTickForTesting();

            var timeout = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < timeout)
            {
                var summaries = viewModel.HistoryStore.QueryDiskSessionSummaries(viewModel.CurrentSessionIdForTesting);
                if (summaries.Count > 0 && summaries[0].TotalRead > 0)
                {
                    return;
                }
                await Task.Delay(20);
            }
            Assert.Fail("写失败后下一分钟应能用未推进的基线重试同一批次");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task RecordDiskMinuteSnapshot_OverlappingTicksWhilePersistBlocked_DoesNotDoubleCount()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        MainViewModel? viewModel = null;
        ManualResetEventSlim? gateAcquired = null;
        ManualResetEventSlim? releaseGate = null;
        Task? gateThread = null;
        try
        {
            viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = false });
            var now = DateTime.Now;
            viewModel.AggregatorForTesting!.AddSample(new DiskSample("C:", 100, 200, now));
            var sid = viewModel.CurrentSessionIdForTesting;

            var gate = viewModel.HistoryStore.SyncGate;
            gateAcquired = new ManualResetEventSlim(false);
            releaseGate = new ManualResetEventSlim(false);
            gateThread = Task.Run(() =>
            {
                lock (gate)
                {
                    gateAcquired.Set();
                    releaseGate.Wait();
                }
            });
            Assert.IsTrue(gateAcquired.Wait(TimeSpan.FromSeconds(2)));

            // 两次 tick 都取 6 秒窗口:标签落在同一分钟,才能压住 ON CONFLICT 累加这条路径
            viewModel.MinuteTickForTesting(6);
            viewModel.MinuteTickForTesting(6);

            releaseGate.Set();
            await gateThread;

            var timeout = DateTime.UtcNow.AddSeconds(2);
            List<DiskSessionSummary>? summaries = null;
            while (DateTime.UtcNow < timeout)
            {
                summaries = viewModel.HistoryStore.QueryDiskSessionSummaries(sid);
                if (summaries.Any(s => s.DiskId == "C:" && s.TotalRead > 0))
                {
                    break;
                }
                await Task.Delay(20);
            }

            Assert.IsNotNull(summaries);
            var total = summaries!.First(s => s.DiskId == "C:").TotalRead;
            Assert.AreEqual(100, total, "同一累计被连续快照两次时不得 ON CONFLICT 加倍");
        }
        finally
        {
            releaseGate?.Set();
            if (gateThread is not null) await gateThread;
            gateAcquired?.Dispose();
            releaseGate?.Dispose();
            viewModel?.Dispose();
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task Reset_DuringBlockedDiskMinutePersist_DoesNotRestoreStaleBaseline()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        MainViewModel? viewModel = null;
        ManualResetEventSlim? gateAcquired = null;
        ManualResetEventSlim? releaseGate = null;
        Task? gateThread = null;
        try
        {
            viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = false });
            var t0 = DateTime.Now;
            viewModel.AggregatorForTesting!.AddSample(new DiskSample("C:", 100, 200, t0));

            var gate = viewModel.HistoryStore.SyncGate;
            gateAcquired = new ManualResetEventSlim(false);
            releaseGate = new ManualResetEventSlim(false);
            gateThread = Task.Run(() =>
            {
                lock (gate)
                {
                    gateAcquired.Set();
                    releaseGate.Wait();
                }
            });
            Assert.IsTrue(gateAcquired.Wait(TimeSpan.FromSeconds(2)));

            viewModel.MinuteTickForTesting();
            viewModel.Reset();

            releaseGate.Set();
            await gateThread;
            gateThread = null;
            await Task.Delay(50);

            var baseline = GetDiskMinuteBaseline(viewModel, "C:");
            Assert.IsTrue(baseline is null or { read: 0, write: 0 },
                $"Reset 后在途 persist 不得把重置前 SinceStart 写回基线, actual={baseline}");
        }
        finally
        {
            releaseGate?.Set();
            if (gateThread is not null) await gateThread;
            gateAcquired?.Dispose();
            releaseGate?.Dispose();
            viewModel?.Dispose();
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task Dispose_DrainsPendingDiskMinutePersist_BeforeClosing()
    {
        // P1-3(第四轮复审):Dispose 必须等待已排队的磁盘分钟持久化任务完成(drain),再写尾段、关闭连接。
        // 若 drain 失败(如旧实现用 _cts.Cancel 取消任务),RecordDiskMinuteSnapshot 已推进 baseline 并重置聚合器,
        // FlushDiskMinuteStatsSync 算出 delta=0,排队中的分钟批次永久丢失。
        // 本测试用 HistoryStore.SyncGate 阻塞写入,制造"写入已排队但未执行"时序,验证 drain 行为。
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        MainViewModel? viewModel = null;
        ManualResetEventSlim? gateAcquired = null;
        ManualResetEventSlim? releaseGate = null;
        Task? gateThread = null;
        try
        {
            viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });
            var store = viewModel.HistoryStore;
            var sid = viewModel.CurrentSessionIdForTesting;

            // 注入磁盘数据:C: 读 100B/s,写 200B/s
            var now = DateTime.Now;
            viewModel.AggregatorForTesting!.AddSample(new DiskSample("C:", 100, 200, now));

            // 持有 HistoryStore 锁,阻塞所有写入任务
            var gate = store.SyncGate;
            gateAcquired = new ManualResetEventSlim(initialState: false);
            releaseGate = new ManualResetEventSlim(initialState: false);
            gateThread = Task.Run(() =>
            {
                lock (gate)
                {
                    gateAcquired.Set();
                    releaseGate.Wait();
                }
            });

            Assert.IsTrue(gateAcquired.Wait(TimeSpan.FromSeconds(2)),
                "测试辅助线程应在超时前获取 HistoryStore 锁");

            // 排队写入任务 W1:会阻塞在 HistoryStore._gate(UpsertDiskMinuteStats 内部 lock)
            viewModel.MinuteTickForTesting();

            // Dispose 会 drain W1(等待锁);在另一线程执行避免阻塞测试线程
            var disposeTask = Task.Run(() => viewModel!.Dispose());

            // 确保 Dispose 已进入 drain(等待 W1)
            await Task.Delay(150);
            Assert.IsFalse(disposeTask.IsCompleted,
                "Dispose 应在 drain 中等待 W1 完成,而非提前关闭丢失数据");

            // 释放锁:W1 完成 → drain 完成 → FlushSync 写尾段 → Dispose 返回
            releaseGate.Set();
            await disposeTask;
            await gateThread;

            // viewModel 已 Dispose(_historyStore 连接已关闭),用新 store 查询同一数据库
            using var store2 = new HistoryStore(directory);
            var summaries = store2.QueryDiskSessionSummaries(sid);
            Assert.IsTrue(summaries.Count > 0, "Dispose 后应落盘按盘分钟统计(排队批次未被取消)");
            var c = summaries.First(s => s.DiskId == "C:");
            Assert.IsTrue(c.TotalRead > 0, "排队中的分钟批次应在 Dispose drain 后落盘");
        }
        finally
        {
            releaseGate?.Set();
            if (gateThread is not null) await gateThread;
            gateAcquired?.Dispose();
            releaseGate?.Dispose();
            viewModel?.Dispose();
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private static (long read, long write)? GetDiskMinuteBaseline(MainViewModel viewModel, string diskId)
    {
        var field = typeof(MainViewModel).GetField("_lastDiskMinuteAccumulators",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.IsNotNull(field);
        var dict = (Dictionary<string, (long read, long write)>)field!.GetValue(viewModel)!;
        return dict.TryGetValue(diskId, out var value) ? value : null;
    }

    // ===== 分钟桶行标签:标签由字节窗口自身推导(取窗口中点),既不用时钟也不用游标起点 =====

    [TestMethod]
    public void ResolveRowMinuteStart_AlignedWindow_UsesThatMinute()
    {
        // tick 落在边界后:窗口 [22:37:00, 22:38:00.1) 覆盖的正是自然分钟 22:37。
        Assert.AreEqual(new DateTime(2026, 9, 20, 22, 37, 0),
            MainViewModel.ResolveRowMinuteStart(new DateTime(2026, 9, 20, 22, 37, 0),
                new DateTime(2026, 9, 20, 22, 38, 0, 100)));
    }

    [TestMethod]
    public void ResolveRowMinuteStart_EarlyTickPhase_LabelsMinuteHoldingMostBytes()
    {
        // 回归(任务 #6):DispatcherTimer 实测每分钟比边界提前约 0.4 s,窗口起点因此落在上一分钟内。
        // [22:37:59.6, 22:38:59.7) 含 0.4 s 的 22:37 与 59.7 s 的 22:38 → 标签必须是 22:38。
        // 旧的 floor(窗口起点) 会给 22:37,再靠"标签严格递增"兜底就变成整条时间轴前移且永不回正。
        Assert.AreEqual(new DateTime(2026, 9, 20, 22, 38, 0),
            MainViewModel.ResolveRowMinuteStart(new DateTime(2026, 9, 20, 22, 37, 59, 600),
                new DateTime(2026, 9, 20, 22, 38, 59, 700)));
    }

    [TestMethod]
    public void ResolveRowMinuteStart_LateTickPhase_StillLabelsSameMinute()
    {
        // 相位向后摆时标签应与提前时对称:同一分钟的两个邻近时刻给出同一标签。
        Assert.AreEqual(new DateTime(2026, 9, 20, 22, 38, 0),
            MainViewModel.ResolveRowMinuteStart(new DateTime(2026, 9, 20, 22, 38, 0, 400),
                new DateTime(2026, 9, 20, 22, 39, 0, 500)));
    }

    [TestMethod]
    public void ResolveRowMinuteStart_MidMinuteForcedFlush_KeepsCurrentMinute()
    {
        // 暂停 / Reset 的尾段落盘发生在分钟中间:字节都来自本分钟,标签必须是本分钟。
        // 若误用"当前分钟减一",尾段字节会灌进上一分钟已闭合的行
        // (upsert 累加语义 → 上一分钟虚高、本分钟丢数据)。
        Assert.AreEqual(new DateTime(2026, 9, 20, 12, 10, 0),
            MainViewModel.ResolveRowMinuteStart(new DateTime(2026, 9, 20, 12, 10, 30),
                new DateTime(2026, 9, 20, 12, 10, 45)));
    }

    [TestMethod]
    public void ResolveRowMinuteStart_LongWindowFromMissedTick_TakesCentralMinute()
    {
        // UI 线程被饿死使一次窗口跨 3 分钟:标签取中点分钟,行内 sample_count 明显偏大即可识别。
        // 这里宁可让一行覆盖多分钟,也不允许标签跑到写入时刻之前(旧兜底的真实失效方式)。
        Assert.AreEqual(new DateTime(2026, 9, 20, 22, 38, 0),
            MainViewModel.ResolveRowMinuteStart(new DateTime(2026, 9, 20, 22, 37, 0),
                new DateTime(2026, 9, 20, 22, 40, 0)));
    }

    [TestMethod]
    public void MinuteWindowCursorSeededOnLaunchAndOnResume()
    {
        // 回归:分钟窗口游标必须在"采样开始的那一瞬间"起算 —— 启动走构造函数,
        // 暂停恢复 / 电源恢复走 Start()/OnPowerResume(),三处都要与 DiscardIntervalBaseline 成对。
        // 沿用旧游标(或留空)会让恢复后/会话第一个 tick 把字节记进另一分钟,
        // upsert 是累加语义 → 早已闭合的那一行虚高、当前行丢数据。
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            vm.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = false });

            // 启动路径不经过 Start():采样随定时器直接开始,所以构造时就得起算窗口游标,
            // 否则会话第一行会把"启动→第一个分钟边界"的字节记到边界所在的那一分钟。
            var atLaunch = ReadMinuteWindowCursor(vm);
            Assert.IsTrue(atLaunch.HasValue, "构造完成即应有窗口游标");
            Assert.IsTrue((DateTime.Now - atLaunch!.Value).TotalSeconds < 30, "游标应为会话起点时刻");

            var stale = DateTime.Now.AddMinutes(-10);

            SetMinuteWindowCursor(vm, stale);
            vm.Start();
            var afterStart = ReadMinuteWindowCursor(vm);
            Assert.IsTrue(afterStart.HasValue, "Start() 应把窗口游标重置为恢复瞬间");
            Assert.IsTrue(afterStart > stale, "游标不得沿用暂停前的旧值");
            Assert.IsTrue((DateTime.Now - afterStart!.Value).TotalSeconds < 30, "游标应为恢复瞬间");

            SetMinuteWindowCursor(vm, stale);
            vm.OnPowerResume();
            var afterResume = ReadMinuteWindowCursor(vm);
            Assert.IsTrue(afterResume.HasValue, "OnPowerResume() 应把窗口游标重置为唤醒瞬间");
            Assert.IsTrue(afterResume > stale, "游标不得沿用睡眠前的旧值");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private static DateTime? ReadMinuteWindowCursor(MainViewModel viewModel)
    {
        var field = typeof(MainViewModel).GetField("_lastMinuteSnapshotAt", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.IsNotNull(field, "分钟窗口游标字段被重命名,请同步修改 Start/OnPowerResume 的重置逻辑与本测试");
        return (DateTime?)field.GetValue(viewModel);
    }

    private static void SetMinuteWindowCursor(MainViewModel viewModel, DateTime value)
    {
        var field = typeof(MainViewModel).GetField("_lastMinuteSnapshotAt", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.IsNotNull(field);
        field.SetValue(viewModel, value);
    }

    [TestMethod]
    public void RecordMinuteSnapshot_WindowShorterThanThreshold_KeepsCursorUntouched()
    {
        // 回归(任务 #6):边界前早触发的 tick 会让定时器在最小间隔 250 ms 后补一发。
        // 补出来的亚秒级窗口不得落盘(伪分钟行 sample_count=1、峰值虚高),
        // 也不得推进游标或消费标签 —— 字节要并入下一窗口。
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            vm.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = false });

            var anchor = new DateTime(2026, 9, 20, 22, 37, 59, 600);
            SetMinuteWindowCursor(vm, anchor);

            vm.RecordMinuteSnapshot(force: false, now: anchor.AddMilliseconds(450));

            Assert.AreEqual(anchor, ReadMinuteWindowCursor(vm), "短窗口不落盘时游标必须停在原处,让字节并入下一窗口");

            // force 路径(暂停 / Reset / 关闭尾段)没有"下一次",必须把短窗口写出去。
            vm.RecordMinuteSnapshot(force: true, now: anchor.AddMilliseconds(900));
            Assert.AreEqual(anchor.AddMilliseconds(900), ReadMinuteWindowCursor(vm), "force 落盘应推进游标");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void TimeUntilNextMinuteBoundary_NeverSkipsABoundary()
    {
        // 回归(任务 #6 B 部分):旧实现在"距边界不足 2 秒"时顺延整整一分钟,直接吃掉一次边界触发,
        // 使相邻两次 tick 的标签相同、两分钟数据并进一行。
        Assert.AreEqual(TimeSpan.FromSeconds(59.7),
            MainWindow.TimeUntilNextMinuteBoundary(new DateTime(2026, 9, 20, 22, 37, 0, 300)),
            "刚过边界 → 等下一分钟边界");
        Assert.AreEqual(TimeSpan.FromMilliseconds(600),
            MainWindow.TimeUntilNextMinuteBoundary(new DateTime(2026, 9, 20, 22, 37, 59, 400)),
            "边界前 0.6 秒 → 就地等 0.6 秒,不得跳到下一分钟");
        Assert.AreEqual(TimeSpan.FromMilliseconds(250),
            MainWindow.TimeUntilNextMinuteBoundary(new DateTime(2026, 9, 20, 22, 37, 59, 990)),
            "紧贴边界 → 只夹到最小间隔,避免 Interval≈0 连发");
    }

    [TestMethod]
    public async Task RecordMinuteSnapshot_DriftingTickPhase_WritesOneRowPerNaturalMinute()
    {
        // 行为级回归(任务 #6):用固定 tick 时刻复刻实测相位 —— 每分钟比边界提前约 0.4 s,
        // 中间掺入一次"边界前早触发 + 250 ms 后补一发"。要求:
        // 1) 每个自然分钟恰好一行,且每行的字节属于标签那一分钟;
        // 2) 补出来的亚秒级窗口不产生行、不消费标签,字节并入下一行;
        // 3) 标签永不领先写入时刻所在的分钟(旧的严格递增兜底会累积前移,活体实测 +4 分钟)。
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            vm.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = false });

            // P2R-H5:锚点必须落在分钟保留期内(默认 90 天),避免 Date.Today 推进到硬编码日期之后
            // 被 PurgeOldData(90) 清掉导致行数断言随日历过期失败;保留 22:37 相位以维持原断言语义。
            var anchor = DateTime.Today.AddDays(-1).AddHours(22).AddMinutes(37);
            SetMinuteWindowCursor(vm, anchor);

            // (tick 时刻, 该窗口写入字节)
            var ticks = new (DateTime At, long Bytes, bool ExpectWrite)[]
            {
                (anchor.AddSeconds(59.6), 1_000_000, true),   // 窗口 22:37:00→22:37:59.6 = 分钟 22:37
                (anchor.AddMinutes(1).AddSeconds(59.2), 2_000_000, true),   // → 分钟 22:38
                (anchor.AddMinutes(2).AddSeconds(59.6), 3_000_000, true),   // → 分钟 22:39
                (anchor.AddMinutes(3).AddMilliseconds(100), 0, false),      // 早触发后补的一发:延后
                (anchor.AddMinutes(3).AddSeconds(59.6), 4_000_000, true),   // → 分钟 22:40(含上一发)
                (anchor.AddMinutes(4).AddSeconds(59.2), 5_000_000, true),   // → 分钟 22:41
            };

            var dbPath = Path.Combine(directory, "history.db");
            foreach (var (at, bytes, _) in ticks)
            {
                if (bytes > 0)
                {
                    vm.AggregatorForTesting!.AddSample(new DiskSample("C:", 1_000, 2_000, at)
                    {
                        IntervalReadBytes = 0,
                        IntervalWriteBytes = bytes
                    });
                }
                vm.RecordMinuteSnapshot(force: false, now: at);
            }

            var expectedLabels = Enumerable.Range(0, 5)
                .Select(i => anchor.AddMinutes(i).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture))
                .ToArray();
            List<(string Minute, long Read, long Write, int Samples)> rows = new();
            var timeout = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < timeout)
            {
                rows = ReadDiskMinuteRows(dbPath);
                if (rows.Count == expectedLabels.Length && rows.Sum(r => r.Write) == 15_000_000) break;
                await Task.Delay(20);
            }

            Assert.AreEqual(expectedLabels.Length, rows.Count,
                $"每分钟恰好一行,早触发补出的亚秒级窗口不得成行: {string.Join(",", rows.Select(r => r.Minute))} | writes={string.Join(",", rows.Select(r => r.Write))} | warn={vm.HistoryStore.LastWriteWarning}");
            CollectionAssert.AreEquivalent(expectedLabels, rows.Select(r => r.Minute).ToArray(),
                "行标签必须逐分钟连续,既不合并也不前移");
            Assert.AreEqual(15_000_000L, rows.Sum(r => r.Write), "全部字节都要落库");
            Assert.AreEqual(1_000_000L, rows.Single(r => r.Minute.EndsWith("22:37:00")).Write);
            Assert.AreEqual(2_000_000L, rows.Single(r => r.Minute.EndsWith("22:38:00")).Write);
            Assert.AreEqual(3_000_000L, rows.Single(r => r.Minute.EndsWith("22:39:00")).Write);
            Assert.AreEqual(4_000_000L, rows.Single(r => r.Minute.EndsWith("22:40:00")).Write,
                "延后的窗口要并入下一行,所以 22:40 行等于第四笔字节");
            Assert.AreEqual(5_000_000L, rows.Single(r => r.Minute.EndsWith("22:41:00")).Write);
            Assert.IsTrue(rows.All(r => r.Write > 0), "不得出现 0 字节行或 sample_count=1 的伪行");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private static List<(string Minute, long Read, long Write, int Samples)> ReadDiskMinuteRows(string dbPath)
    {
        var result = new List<(string, long, long, int)>();
        using var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT minute_start, read_bytes, write_bytes, sample_count FROM disk_minute_stats";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt32(3)));
        }
        return result;
    }

    [TestMethod]
    public void ApplySamples_EmptyRound_KeepsDiskAccumulators()
    {
        // 回归(审查 P0):采集器丢弃差分基线后,恢复首轮产不出区间。
        // 若该轮整个盘符从 samples 中消失,PurgeStaleDisks 会把它当"磁盘已移除",
        // 连"本次启动/近1小时/当天"三档累计一起清空,而"当天"没有任何再水化路径。
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            vm.ApplySettings(new AppSettings { CsvExportEnabled = false });
            vm.AttachCollector(new FixedSamplesCollector(new[]
            {
                new DiskSample("C:", 1_000, 2_000, DateTime.Now)
                {
                    IntervalReadBytes = 5_000_000,
                    IntervalWriteBytes = 9_000_000
                }
            }));
            vm.Refresh();

            var acc = vm.AggregatorForTesting!.GetAccumulators()["C:"];
            Assert.AreEqual(5_000_000, acc.SinceStartReadBytes);
            Assert.AreEqual(9_000_000, acc.SinceStartWriteBytes);
            Assert.AreEqual(9_000_000, acc.TodayWriteBytes);

            vm.AttachCollector(new FixedSamplesCollector(Array.Empty<DiskSample>()));
            vm.Refresh();

            Assert.IsTrue(vm.AggregatorForTesting!.GetAccumulators().ContainsKey("C:"),
                "空样本轮不得清空磁盘累计");
            Assert.IsTrue(vm.Disks.Any(d => d.DiskId == "C:"), "空样本轮不得移除磁盘卡片");
            var after = vm.AggregatorForTesting!.GetAccumulators()["C:"];
            Assert.AreEqual(9_000_000, after.TodayWriteBytes, "当天累计必须在空样本轮后保留");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* 忽略 */ }
        }
    }

    private sealed class FixedSamplesCollector : IDiskIoCollector
    {
        private readonly IReadOnlyList<DiskSample> _samples;

        public FixedSamplesCollector(IReadOnlyList<DiskSample> samples) => _samples = samples;

        public IReadOnlyList<DiskSample> GetSamples() => _samples;

        public void Dispose() { }
    }

    [TestMethod]
    public void Dispose_PersistsTailAppMinuteStats()
    {
        // H-15:Dispose 关闭路径必须同步补写最后一段 app_minute_stats 尾段。
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var now = DateTime.Now;
            var viewModel = new MainViewModel(historyBaseDirectory: directory);
            try
            {
                viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });
                viewModel.ProcessList.UpdateProcesses(new[]
                {
                    new ProcessIoSample("worker", 10, @"C:\Tools\worker.exe", 100, 200, 10, 20, now)
                });

                // 未经过任何分钟 tick 直接关闭:尾段应用增量应同步落盘。
                viewModel.Dispose();
            }
            finally
            {
                viewModel.Dispose();
            }

            using var store = new HistoryStore(directory);
            var points = store.QueryTrend(new HistoryTrendQuery
            {
                AppName = "worker",
                From = now.Date,
                To = now.Date.AddDays(1).AddTicks(-1)
            });
            Assert.AreEqual(100L, points.Sum(point => point.ReadBytes), "Dispose 应补写尾段应用读取字节");
            Assert.AreEqual(200L, points.Sum(point => point.WriteBytes), "Dispose 应补写尾段应用写入字节");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void PauseThenDispose_PersistsTailAppMinuteStats()
    {
        // H-15:暂停后再关闭,仍应通过 Dispose 的同步尾段刷盘提交最后一段应用分钟增量。
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var now = DateTime.Now;
            var viewModel = new MainViewModel(historyBaseDirectory: directory);
            try
            {
                viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });
                viewModel.ProcessList.UpdateProcesses(new[]
                {
                    new ProcessIoSample("worker", 10, @"C:\Tools\worker.exe", 150, 250, 15, 25, now)
                });

                viewModel.Pause();
                viewModel.Dispose();
            }
            finally
            {
                viewModel.Dispose();
            }

            using var store = new HistoryStore(directory);
            var points = store.QueryTrend(new HistoryTrendQuery
            {
                AppName = "worker",
                From = now.Date,
                To = now.Date.AddDays(1).AddTicks(-1)
            });
            Assert.AreEqual(150L, points.Sum(point => point.ReadBytes), "Pause+Dispose 应补写尾段应用读取字节");
            Assert.AreEqual(250L, points.Sum(point => point.WriteBytes), "Pause+Dispose 应补写尾段应用写入字节");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task RecordMinuteSnapshot_AllZeroIdleAppRow_IsNotPersisted()
    {
        // H-14:应用仍保留但本分钟无新增字节且无活动速度(全 0 空闲行)时不得写入 app_minute_stats。
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });
            var now = DateTime.Now;

            viewModel.ProcessList.UpdateProcesses(new[]
            {
                new ProcessIoSample("worker", 10, @"C:\Tools\worker.exe", 100, 200, 10, 20, now)
            });
            viewModel.MinuteTickForTesting();
            await WaitForTotalsAsync(viewModel.HistoryStore, now, expectedRead: 100, expectedWrite: 200);

            // 下一分钟同一应用仍在采样但速率为 0、无新增字节:全 0 空闲分钟行应被跳过。
            viewModel.ProcessList.UpdateProcesses(new[]
            {
                new ProcessIoSample("worker", 10, @"C:\Tools\worker.exe", 0, 0, 0, 0, now.AddSeconds(5))
            });
            viewModel.MinuteTickForTesting();
            await viewModel.WaitForPendingWritesForTesting().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(1L, CountAppMinuteRows(directory, "worker"),
                "全 0 空闲应用分钟行不得写入 app_minute_stats");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void RecordDiskMinuteSnapshot_ResetsMinuteAggregatorSynchronouslyBeforeReturning()
    {
        // H-13:RecordDiskMinuteSnapshot 必须在 UI 线程调用返回前同步重置 minAgg,
        // 不得把 Reset 留给后台持久化任务(否则与下一秒采样并发撕裂字段)。
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            vm.ApplySettings(new AppSettings { CsvExportEnabled = false });
            var now = DateTime.Now;
            vm.AttachCollector(new FixedSamplesCollector(new[]
            {
                new DiskSample("C:", 1_000, 2_000, now)
                {
                    IntervalReadBytes = 5_000_000,
                    IntervalWriteBytes = 9_000_000
                }
            }));
            vm.Refresh();

            var before = GetDiskMinuteAggregatorState(vm, "C:");
            Assert.IsTrue(before.HasValue, "采样后应存在按盘分钟速度聚合器");
            Assert.IsTrue(before!.Value.sampleCount > 0 && before.Value.peakRead > 0,
                "采样后聚合器应累积峰值与样本数");

            vm.MinuteTickForTesting();

            // 调用返回即检查:此时后台写盘可能尚未完成,但 minAgg 必须已在调用线程同步归零。
            var after = GetDiskMinuteAggregatorState(vm, "C:");
            Assert.IsTrue(after.HasValue);
            Assert.AreEqual(0L, after!.Value.peakRead, "minAgg 峰值应在 UI 返回前同步重置");
            Assert.AreEqual(0L, after.Value.peakWrite, "minAgg 峰值应在 UI 返回前同步重置");
            Assert.AreEqual(0, after.Value.sampleCount, "minAgg 样本数应在 UI 返回前同步重置");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task RecordDiskMinuteSnapshot_WriteFailure_MergesPeakAndSampleCountBackIntoAggregator()
    {
        // R-M10:写失败后 minAgg 已在 UI 线程同步 Reset,必须从失败快照回并峰值/均值/样本数;
        // 下一 tick 无新样本时仍应按原峰值与样本数重试落盘。
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            vm.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = false });
            var now = DateTime.Now;
            vm.AttachCollector(new FixedSamplesCollector(new[]
            {
                new DiskSample("C:", 1_000, 2_000, now)
                {
                    IntervalReadBytes = 5_000_000,
                    IntervalWriteBytes = 9_000_000
                }
            }));
            vm.Refresh();

            var before = GetDiskMinuteAggregatorState(vm, "C:");
            Assert.IsTrue(before.HasValue);
            Assert.IsTrue(before!.Value.peakRead == 1_000 && before.Value.peakWrite == 2_000
                          && before.Value.sampleCount == 1,
                $"前置条件:采样后 minAgg 应为 peak=1000/2000,sampleCount=1, actual={before}");

            vm.HistoryStore.FailMinuteWrites = true;
            vm.MinuteTickForTesting();
            await vm.WaitForPendingWritesForTesting().WaitAsync(TimeSpan.FromSeconds(5));

            var afterFailure = GetDiskMinuteAggregatorState(vm, "C:");
            Assert.IsTrue(afterFailure.HasValue);
            Assert.AreEqual(1_000L, afterFailure!.Value.peakRead, "写失败回滚应回并读峰值");
            Assert.AreEqual(2_000L, afterFailure.Value.peakWrite, "写失败回滚应回并写峰值");
            Assert.AreEqual(1, afterFailure.Value.sampleCount, "写失败回滚应回并样本数");

            var baselineAfterFailure = GetDiskMinuteBaseline(vm, "C:");
            Assert.IsTrue(baselineAfterFailure is null or { read: 0, write: 0 },
                $"写失败后基线应回退到写入前值, actual={baselineAfterFailure}");

            // 无新样本重试:应使用回并后的峰值/样本数写出完整行。
            vm.HistoryStore.FailMinuteWrites = false;
            vm.MinuteTickForTesting();
            await vm.WaitForPendingWritesForTesting().WaitAsync(TimeSpan.FromSeconds(5));

            var rows = ReadDiskMinuteRows(Path.Combine(directory, "history.db"));
            Assert.AreEqual(1, rows.Count, "重试后应写入一行磁盘分钟记录");
            Assert.AreEqual(5_000_000L, rows[0].Read, "重试应使用未推进的基线写入同一批增量");
            Assert.AreEqual(1, rows[0].Samples, "重试行应保留失败批次的样本数");
            var (peakRead, peakWrite) = QueryDiskMinutePeaks(Path.Combine(directory, "history.db"));
            Assert.AreEqual(1_000L, peakRead, "重试行应保留失败批次的读峰值");
            Assert.AreEqual(2_000L, peakWrite, "重试行应保留失败批次的写峰值");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task RecordDiskMinuteSnapshot_OutOfOrderWriteFailure_DoesNotRollbackNewerBaseline()
    {
        // R-H4:第 1 分钟写入挂起期间,第 2 分钟 tick 已把基线推进到 250/500;
        // 第 1 分钟随后写失败时不得无条件把基线覆写回第 1 分钟旧值,否则下一 tick 会重复计入前段增量。
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        MainViewModel? viewModel = null;
        ManualResetEventSlim? firstWriteEntered = null;
        ManualResetEventSlim? releaseFirstWrite = null;
        try
        {
            viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false, ProcessCollectionEnabled = false });
            var t0 = DateTime.Now;
            viewModel.AggregatorForTesting!.AddSample(new DiskSample("C:", 100, 200, t0)
            {
                IntervalReadBytes = 100,
                IntervalWriteBytes = 200
            });

            var store = viewModel.HistoryStore;
            firstWriteEntered = new ManualResetEventSlim(false);
            releaseFirstWrite = new ManualResetEventSlim(false);
            var callCount = 0;
            store.BeforeHistoryStoreLockForTesting = () =>
            {
                // 仅拦截第 1 次按盘分钟写入(W1),忽略并发初始化查询等其他 store 访问。
                if (!Environment.StackTrace.Contains("UpsertDiskMinuteStats", StringComparison.Ordinal))
                {
                    return;
                }
                if (Interlocked.Increment(ref callCount) != 1)
                {
                    return;
                }
                firstWriteEntered.Set();
                releaseFirstWrite.Wait(TimeSpan.FromSeconds(5));
                // 第 2 分钟已成功提交后,关闭连接令第 1 分钟写入失败。
                store.Dispose();
            };

            // 第 1 分钟 tick:排队 W1;W1 在 store hook 处挂起。
            viewModel.MinuteTickForTesting();
            Assert.IsTrue(firstWriteEntered.Wait(TimeSpan.FromSeconds(2)),
                "第 1 分钟持久化任务应进入 store hook");

            // 第 2 分钟 tick:推进基线到 250/500 并排队 W2(W2 不被 hook 阻塞)。
            viewModel.AggregatorForTesting.AddSample(new DiskSample("C:", 250, 500, t0.AddSeconds(60))
            {
                IntervalReadBytes = 150,
                IntervalWriteBytes = 300
            });
            viewModel.MinuteTickForTesting();

            var sid = viewModel.CurrentSessionIdForTesting;
            var timeout = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < timeout)
            {
                var summaries = store.QueryDiskSessionSummaries(sid);
                if (summaries.Any(s => s.DiskId == "C:" && s.TotalRead == 150))
                {
                    break;
                }
                await Task.Delay(10);
            }
            var finalSummaries = store.QueryDiskSessionSummaries(sid);
            Assert.IsTrue(finalSummaries.Any(s => s.DiskId == "C:" && s.TotalRead == 150),
                $"第 2 分钟批次应已成功提交, sid={sid}, callCount={Volatile.Read(ref callCount)}, actual=[{string.Join(", ", finalSummaries.Select(s => $"{s.DiskId}:{s.TotalRead}/{s.TotalWrite}"))}]");

            releaseFirstWrite.Set();
            await viewModel.WaitForPendingWritesForTesting().WaitAsync(TimeSpan.FromSeconds(5));

            var baseline = GetDiskMinuteBaseline(viewModel, "C:");
            Assert.IsTrue(baseline is { read: 250, write: 500 },
                $"第 1 分钟乱序失败不得把已推进到第 2 分钟的基线覆写回旧值, actual={baseline}");
        }
        finally
        {
            releaseFirstWrite?.Set();
            firstWriteEntered?.Dispose();
            releaseFirstWrite?.Dispose();
            viewModel?.Dispose();
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task RecordMinuteSnapshot_EmptySnapshot_CleansResidualAppState()
    {
        // R-M11:最后一个应用被淘汰(snapshot.Count == 0)时不得提前返回跳过残留清理,
        // _lastMinuteAccumulators/_appMinuteSpeedAggregators 必须清空,避免同名应用重现时基线/峰值污染。
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });
            var now = DateTime.Now;
            viewModel.AttachProcessCollector(new SequenceProcessCollector(new[]
            {
                new ProcessIoSample("worker", 10, @"C:\Tools\worker.exe", 100, 200, 10, 20, now)
            }));
            await viewModel.RefreshProcessesAsync();
            viewModel.MinuteTickForTesting();
            await viewModel.WaitForPendingWritesForTesting().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.IsTrue(CountDictionaryEntries(viewModel, "_lastMinuteAccumulators") > 0,
                "前置条件:首轮 tick 后应有应用分钟基线");
            Assert.IsTrue(CountDictionaryEntries(viewModel, "_appMinuteSpeedAggregators") > 0,
                "前置条件:首轮 tick 后应有应用分钟速度聚合器");

            // 模拟应用被淘汰:清空 ProcessList 累计器,使 GetAccumulatorSnapshot 返回空集合。
            viewModel.ProcessList.SetDisabled();
            viewModel.MinuteTickForTesting();
            await viewModel.WaitForPendingWritesForTesting().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(0, CountDictionaryEntries(viewModel, "_lastMinuteAccumulators"),
                "snapshot 为空时仍应清理残留应用分钟基线");
            Assert.AreEqual(0, CountDictionaryEntries(viewModel, "_appMinuteSpeedAggregators"),
                "snapshot 为空时仍应清理残留应用分钟速度聚合器");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private static int CountDictionaryEntries(MainViewModel viewModel, string fieldName)
    {
        var field = typeof(MainViewModel).GetField(fieldName,
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.IsNotNull(field);
        return ((System.Collections.ICollection)field!.GetValue(viewModel)!).Count;
    }

    private static (long peakRead, long peakWrite) QueryDiskMinutePeaks(string dbPath)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT peak_read_bps, peak_write_bps FROM disk_minute_stats LIMIT 1";
        using var reader = cmd.ExecuteReader();
        Assert.IsTrue(reader.Read(), "应存在 disk_minute 行");
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static long CountAppMinuteRows(string directory, string appName)
    {
        using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "history.db")};Mode=ReadOnly");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM app_minute_stats WHERE app_name = @app";
        cmd.Parameters.AddWithValue("@app", appName);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static (long peakRead, long peakWrite, int sampleCount)? GetDiskMinuteAggregatorState(
        MainViewModel viewModel, string diskId)
    {
        var field = typeof(MainViewModel).GetField("_diskMinuteAggregators",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.IsNotNull(field);
        var dict = (System.Collections.IDictionary)field!.GetValue(viewModel)!;
        if (!dict.Contains(diskId))
        {
            return null;
        }
        var agg = dict[diskId]!;
        var aggType = agg.GetType();
        var peakRead = (long)aggType.GetField("PeakReadBps")!.GetValue(agg)!;
        var peakWrite = (long)aggType.GetField("PeakWriteBps")!.GetValue(agg)!;
        var sampleCount = (int)aggType.GetField("SampleCount")!.GetValue(agg)!;
        return (peakRead, peakWrite, sampleCount);
    }
}
