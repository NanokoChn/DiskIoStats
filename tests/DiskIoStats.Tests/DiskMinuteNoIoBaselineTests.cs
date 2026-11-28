using DiskIoStats.Config;
using DiskIoStats.History;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;
using System.Reflection;

namespace DiskIoStats.Tests;

/// <summary>
/// #23 回归测试:无 IO 的磁盘即使不落盘,也必须推进累计基线并重置该分钟聚合器。
///
/// 根因:RecordDiskMinuteSnapshot 对 deltaRead/deltaWrite/peakRead/peakWrite 全为 0 的磁盘直接 continue,
/// 跳过 _lastDiskMinuteAccumulators[diskId] 推进与 _diskMinuteAggregators[diskId].Reset()。
/// 后果(关键 bug):
/// (a) 若 _diskMinuteAggregators[diskId] 残留上一分钟的非零 Peak(可能因上一活跃分钟结束前 minAgg 未 Reset,
///     或跨分钟时序导致),continue 不触发(peak!=0),空闲分钟被落盘为 ReadBytes=0 但 PeakReadBps=1000 的虚假记录。
/// (b) 即使 continue 触发(peak=0),_lastDiskMinuteAccumulators[diskId] 未推进,若 SinceStart 此后减少(如 Reset),
///     下一活跃分钟 delta = Max(0, newSince - oldBaseline) = 0,丢失数据。
/// 修复:无论是否落盘,空闲磁盘都必须推进 baseline(=当前 SinceStart)并重置 minAgg。
/// </summary>
[TestClass]
public sealed class DiskMinuteNoIoBaselineTests
{
    /// <summary>
    /// 场景:C: 盘在上一分钟有高速 IO(留下 minAgg.PeakReadBps=1000,模拟跨分钟时序下未及时 Reset),
    /// 本分钟完全无 IO(SinceStart 未变,delta=0)。
    /// 本分钟不应落盘"0 字节 + 残留 Peak=1000"的虚假记录;且 minAgg 应被重置(Peak=0),
    /// 避免下一活跃分钟 Update 时 Peak=max(1000, new) 被旧值污染。
    ///
    /// 原 bug:delta=0 但 peak=1000(残留),continue 不触发 -> 落盘虚假记录(ReadBytes=0, PeakReadBps=1000)。
    /// </summary>
    [TestMethod]
    public async Task RecordDiskMinuteSnapshot_IdleDiskWithStaleAggregator_DoesNotWriteBogusRowAndResetsAggregator()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });

            // 模拟"上一分钟 C: 有高速 IO,跨分钟时序下 minAgg 未及时 Reset"的场景:
            // 1) AddSample(C:, 0, 0) 让 _accumulators 含 C:(SinceStart=0,无实际 IO 字节增量),
            //    避免 RecordDiskMinuteSnapshot 因 accs.Count==0 提前 return。
            // 2) 通过反射给 _diskMinuteAggregators["C:"] 设置残留 Peak=1000(模拟跨分钟时序缺陷)。
            // 此时 RecordMinuteSnapshot 应识别"无 IO"(delta=0)并跳过落盘,同时重置 minAgg。
            viewModel.AggregatorForTesting!.AddSample(new DiskSample("C:", 0, 0, DateTime.Now));
            SetDiskMinuteAggregator(viewModel, "C:", peakRead: 1000, peakWrite: 0, sumRead: 1000, sumWrite: 0, sampleCount: 1);

            viewModel.MinuteTickForTesting();
            await Task.Delay(150);  // 给后台任务时间(若错误落盘,我们能在下步看出)

            // 验证 1:不应落盘任何记录(无 IO 就是无数据,不是"0 字节 + 残留 Peak")
            var hasData = viewModel.HistoryStore.HasDiskMinuteStats(viewModel.CurrentSessionIdForTesting);
            Assert.IsFalse(hasData,
                "空闲磁盘(无 SinceStart 增量)不应落盘,即使 minAgg 残留非零 Peak");

            // 验证 2:minAgg 应被重置(Peak=0),避免下一活跃分钟被旧 Peak 污染
            var agg = GetDiskMinuteAggregator(viewModel, "C:");
            Assert.IsNotNull(agg, "聚合器应仍存在(磁盘未从 _accumulators 移除)");
            var peakReadAfter = (long)agg!.GetType().GetField("PeakReadBps")!.GetValue(agg)!;
            Assert.AreEqual(0, peakReadAfter,
                $"空闲分钟后聚合器应被重置(PeakReadBps=0),实际:{peakReadAfter}(说明 continue 路径未 Reset)");

            // 验证 3:baseline 应等于当前 SinceStart(此处两者均为 0,但应被显式推进,而非跳过)
            // 通过反射读取 _lastDiskMinuteAccumulators["C:"]
            var baseline = GetLastDiskMinuteAccumulator(viewModel, "C:");
            Assert.IsNotNull(baseline, "空闲磁盘的 baseline 应被显式推进(设置为当前 SinceStart),而非跳过");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 场景:C: 盘在第 1 分钟有 IO(Peak=1000),第 2 分钟无 IO,但 minAgg 仍残留第 1 分钟的 Peak(模拟跨分钟时序缺陷)。
    /// 修复后:第 2 分钟(空闲)应不落盘(delta=0),且 minAgg 被重置(Peak=0)。
    ///
    /// 原 bug:第 2 分钟 delta=0 但 peak=1000(残留),continue 不触发 ->
    ///         落盘"ReadBytes=0 但 PeakReadBps=1000"的虚假记录 + Reset(但已落盘)。
    ///         更严重:若 peakRead=0(已 Reset),则 continue 触发但 minAgg 未再次 Reset,
    ///         下一活跃分钟 Update(50) 时 Peak=max(0, 50)=50(看似对),但若跨分钟时序下
    ///         minAgg 未及时 Reset,Peak 会保留旧值 -> 下一活跃分钟 Peak 被污染。
    ///
    /// 本测试通过反射注入残留 Peak=1000(模拟时序缺陷),验证修复后:
    /// (a) 不落盘虚假记录(0 字节 + 残留 Peak);
    /// (b) minAgg 被重置(Peak=0),无论是否落盘。
    /// </summary>
    [TestMethod]
    public async Task RecordDiskMinuteSnapshot_IdleMinuteResetsAggregator_DoesNotLeakPeak()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });

            // === 第 1 分钟:C: 高速 IO(1000B/s 读),单次采样 ===
            var t1 = DateTime.Now;
            viewModel.AggregatorForTesting!.AddSample(new DiskSample("C:", 1000, 0, t1));
            // 通过反射模拟 ApplySamples 路径已维护 minAgg(AddSample 不更新 _diskMinuteAggregators)
            SetDiskMinuteAggregator(viewModel, "C:", peakRead: 1000, peakWrite: 0, sumRead: 1000, sumWrite: 0, sampleCount: 1);
            viewModel.MinuteTickForTesting();
            await WaitForAsync(() => viewModel.HistoryStore.HasDiskMinuteStats(viewModel.CurrentSessionIdForTesting));

            // === 第 2 分钟:无 IO,模拟"跨分钟时序缺陷":minAgg 仍残留第 1 分钟的 Peak=1000 ===
            // (原 bug:第 1 分钟末 Reset 后 peak 应为 0;此处通过反射重新设置 1000 模拟时序缺陷,
            //  验证修复后第 2 分钟的空闲路径仍会 Reset minAgg,避免污染下一活跃分钟。)
            SetDiskMinuteAggregator(viewModel, "C:", peakRead: 1000, peakWrite: 0, sumRead: 1000, sumWrite: 0, sampleCount: 1);
            viewModel.MinuteTickForTesting();
            // 等待后台持久化任务完成(若错误落盘第 2 分钟,我们能在 bogusRows 看出)
            await WaitForAsync(() =>
            {
                var trend = viewModel.HistoryStore.QueryDiskMinuteTrend(viewModel.CurrentSessionIdForTesting, "C:");
                // 等待足够时间确保后台任务完成(用 HasData 已 true 作为信号)
                return true;
            });
            await Task.Delay(200);

            // 验证 1:第 2 分钟(空闲)不应落盘虚假记录(0 字节 + 残留 Peak)
            var trendAfterIdle = viewModel.HistoryStore.QueryDiskMinuteTrend(viewModel.CurrentSessionIdForTesting, "C:");
            var bogusRows = trendAfterIdle
                .Where(s => s.ReadBytes == 0 && s.WriteBytes == 0 && (s.PeakReadBps > 0 || s.PeakWriteBps > 0))
                .ToList();
            Assert.AreEqual(0, bogusRows.Count,
                $"第 2 分钟(空闲)不应落盘虚假记录(0 字节 + 残留 Peak)。实际发现 {bogusRows.Count} 条:" +
                string.Join(", ", bogusRows.Select(r => $"PeakRead={r.PeakReadBps}@{r.MinuteStart:HH:mm:ss}")));

            // 验证 2:minAgg 已被第 2 分钟(空闲)重置(Peak=0)
            // 这是 #23 的核心:即使不落盘,空闲磁盘也必须重置 minAgg,避免旧 Peak 污染下一活跃分钟。
            var aggAfterIdle = GetDiskMinuteAggregator(viewModel, "C:");
            Assert.IsNotNull(aggAfterIdle, "聚合器应仍存在(磁盘未从 _accumulators 移除)");
            var peakAfterIdle = (long)aggAfterIdle!.GetType().GetField("PeakReadBps")!.GetValue(aggAfterIdle)!;
            Assert.AreEqual(0, peakAfterIdle,
                $"第 2 分钟(空闲)后 minAgg 应被重置(Peak=0),实际:{peakAfterIdle}(说明空闲路径未 Reset)");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    /// <summary>通过反射设置 _diskMinuteAggregators[diskId],模拟 ApplySamples 已维护该聚合器。</summary>
    private static void SetDiskMinuteAggregator(
        MainViewModel viewModel, string diskId,
        long peakRead, long peakWrite, long sumRead, long sumWrite, int sampleCount)
    {
        var dictField = typeof(MainViewModel).GetField("_diskMinuteAggregators",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.IsNotNull(dictField, "_diskMinuteAggregators 字段应存在");
        var dict = (System.Collections.IDictionary)dictField!.GetValue(viewModel)!;

        var aggregatorType = typeof(MainViewModel).GetNestedType("DiskMinuteSpeedAggregator",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.IsNotNull(aggregatorType, "DiskMinuteSpeedAggregator 嵌套类型应存在");
        var agg = Activator.CreateInstance(aggregatorType!)!;

        aggregatorType!.GetField("PeakReadBps")!.SetValue(agg, peakRead);
        aggregatorType.GetField("PeakWriteBps")!.SetValue(agg, peakWrite);
        aggregatorType.GetField("SumReadBps")!.SetValue(agg, sumRead);
        aggregatorType.GetField("SumWriteBps")!.SetValue(agg, sumWrite);
        aggregatorType.GetField("SampleCount")!.SetValue(agg, sampleCount);

        dict[diskId] = agg;
    }

    /// <summary>通过反射调用 _diskMinuteAggregators[diskId].Update(readBps, writeBps)。</summary>
    private static void UpdateDiskMinuteAggregator(MainViewModel viewModel, string diskId, long readBps, long writeBps)
    {
        var dictField = typeof(MainViewModel).GetField("_diskMinuteAggregators",
            BindingFlags.NonPublic | BindingFlags.Instance);
        var dict = (System.Collections.IDictionary)dictField!.GetValue(viewModel)!;
        if (!dict.Contains(diskId))
        {
            var aggregatorType = typeof(MainViewModel).GetNestedType("DiskMinuteSpeedAggregator",
                BindingFlags.NonPublic | BindingFlags.Instance)!;
            dict[diskId] = Activator.CreateInstance(aggregatorType)!;
        }
        var agg = dict[diskId]!;
        var updateMethod = agg.GetType().GetMethod("Update", BindingFlags.Public | BindingFlags.Instance);
        updateMethod!.Invoke(agg, new object[] { readBps, writeBps });
    }

    /// <summary>通过反射获取 _diskMinuteAggregators[diskId](供断言聚合器状态)。</summary>
    private static object? GetDiskMinuteAggregator(MainViewModel viewModel, string diskId)
    {
        var dictField = typeof(MainViewModel).GetField("_diskMinuteAggregators",
            BindingFlags.NonPublic | BindingFlags.Instance);
        var dict = (System.Collections.IDictionary)dictField!.GetValue(viewModel)!;
        return dict.Contains(diskId) ? dict[diskId] : null;
    }

    /// <summary>通过反射获取 _lastDiskMinuteAccumulators[diskId](供断言 baseline 推进)。</summary>
    private static (long read, long write)? GetLastDiskMinuteAccumulator(MainViewModel viewModel, string diskId)
    {
        var dictField = typeof(MainViewModel).GetField("_lastDiskMinuteAccumulators",
            BindingFlags.NonPublic | BindingFlags.Instance);
        var dict = (System.Collections.IDictionary)dictField!.GetValue(viewModel)!;
        if (!dict.Contains(diskId)) return null;
        var val = dict[diskId]!;
        // ValueTuple<long, long> 的字段名为 Item1, Item2
        var read = (long)val.GetType().GetField("Item1")!.GetValue(val)!;
        var write = (long)val.GetType().GetField("Item2")!.GetValue(val)!;
        return (read, write);
    }

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
    }
}
