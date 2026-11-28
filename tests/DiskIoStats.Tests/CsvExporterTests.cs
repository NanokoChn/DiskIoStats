using DiskIoStats.Export;
using DiskIoStats.Models;
using DiskIoStats.Stats;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class CsvExporterTests
{
    [TestMethod]
    public void Append_WritesHeaderAndSample()
    {
        var directory = CreateTempDirectory();
        try
        {
            var sample = new DiskSample("C:", 100, 200, new DateTime(2026, 7, 4, 12, 0, 0));
            var aggregator = new StatsAggregator(sampleIntervalSeconds: 1);
            aggregator.AddSample(sample);
            var accumulator = aggregator.GetAccumulators()["C:"];

            using (var exporter = new CsvExporter(directory, flushInterval: 1, maxFileSizeBytes: 1024 * 1024, maxArchiveCount: 5))
            {
                exporter.Append(sample, accumulator);
            }

            var lines = File.ReadAllLines(Path.Combine(directory, CsvLogRollingPolicy.ActiveFileName));

            Assert.AreEqual(CsvExporter.HeaderLine, lines[0]);
            StringAssert.Contains(lines[1], "C:");
            StringAssert.Contains(lines[1], "100");
            StringAssert.Contains(lines[1], "200");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void RollingPolicy_RollsActiveFileAndPrunesArchives()
    {
        var directory = CreateTempDirectory();
        try
        {
            var active = Path.Combine(directory, CsvLogRollingPolicy.ActiveFileName);
            File.WriteAllText(active, new string('x', 20));

            var policy = new CsvLogRollingPolicy(directory, maxFileSizeBytes: 10, maxArchiveCount: 1);
            Assert.IsTrue(policy.ShouldRoll(active));

            policy.Roll(active);

            Assert.IsFalse(File.Exists(active));
            Assert.AreEqual(1, Directory.GetFiles(directory, "disk-io-*.csv").Length);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>
    /// P2-1:Open 失败时退避档应按 5->30->300 单步推进,不跳档。
    /// 旧实现 OpenWriter catch 同时做倍增和数组推进,实际连推两档(跳到 30/300)。
    /// 用反射读 _backoffIndex 验证:首次失败 0(5s)、第二次 1(30s)、第三次 2(300s 封顶)。
    /// 注意:退避窗口内 TryReopenWriterWithBackoff 会直接返回 false 不重试(生产正确行为)。
    /// 为快速验证多档推进,每次失败后把 _lastFailureTime 重置为很久以前以越过退避窗口。
    /// </summary>
    [TestMethod]
    public void OpenFailure_AdvancesBackoffThroughRealStepsWithoutSkipping()
    {
        var directory = CreateTempDirectory();
        try
        {
            // 让活动文件路径无法以文件打开:在目标位置创建一个同名目录,FileMode.Append 会抛 UnauthorizedAccessException
            var blockerDir = Path.Combine(directory, CsvLogRollingPolicy.ActiveFileName);
            Directory.CreateDirectory(blockerDir);

            var exporter = new CsvExporter(directory, flushInterval: 1, maxFileSizeBytes: 1024 * 1024, maxArchiveCount: 5);
            var backoffIndexField = typeof(CsvExporter).GetField("_backoffIndex",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var lastFailureTimeField = typeof(CsvExporter).GetField("_lastFailureTime",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

            // 初始:未失败,_backoffIndex == -1
            Assert.AreEqual(-1, backoffIndexField.GetValue(exporter));

            var accumulator = CreateAccumulator();

            // 第一次 Append 触发 OpenWriter 失败 -> _backoffIndex 进到 0(5s)
            exporter.Append(new DiskSample("C:", 1, 1, new DateTime(2026, 7, 4, 12, 0, 0)), accumulator);
            Assert.AreEqual(0, backoffIndexField.GetValue(exporter), "首次失败应进到档 0(5s),不应跳档");

            // 越过退避窗口,使下一次 Append 再次尝试 OpenWriter(而非直接返回 false)
            lastFailureTimeField.SetValue(exporter, DateTime.MinValue);

            // 第二次失败 -> 1(30s)
            exporter.Append(new DiskSample("C:", 1, 1, new DateTime(2026, 7, 4, 12, 0, 1)), accumulator);
            Assert.AreEqual(1, backoffIndexField.GetValue(exporter), "第二次失败应进到档 1(30s)");

            lastFailureTimeField.SetValue(exporter, DateTime.MinValue);

            // 第三次失败 -> 2(300s 封顶)
            exporter.Append(new DiskSample("C:", 1, 1, new DateTime(2026, 7, 4, 12, 0, 2)), accumulator);
            Assert.AreEqual(2, backoffIndexField.GetValue(exporter), "第三次失败应进到档 2(300s)");

            lastFailureTimeField.SetValue(exporter, DateTime.MinValue);

            // 第四次失败仍封顶在 2,不越界
            exporter.Append(new DiskSample("C:", 1, 1, new DateTime(2026, 7, 4, 12, 0, 3)), accumulator);
            Assert.AreEqual(2, backoffIndexField.GetValue(exporter), "超过最大档应封顶在 2(300s)");

            exporter.Dispose();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// P2-1:成功 Flush 后退避应重置为 -1(无退避),下次失败从 0 重新开始。
    /// </summary>
    [TestMethod]
    public void SuccessfulFlush_ResetsBackoff()
    {
        var directory = CreateTempDirectory();
        try
        {
            var blockerDir = Path.Combine(directory, CsvLogRollingPolicy.ActiveFileName);
            Directory.CreateDirectory(blockerDir);

            var exporter = new CsvExporter(directory, flushInterval: 1, maxFileSizeBytes: 1024 * 1024, maxArchiveCount: 5);
            var backoffIndexField = typeof(CsvExporter).GetField("_backoffIndex",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var lastFailureTimeField = typeof(CsvExporter).GetField("_lastFailureTime",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

            var accumulator = CreateAccumulator();

            // 制造失败进入退避
            exporter.Append(new DiskSample("C:", 1, 1, new DateTime(2026, 7, 4, 12, 0, 0)), accumulator);
            Assert.AreEqual(0, backoffIndexField.GetValue(exporter));

            // 移除阻塞:删除同名目录,使文件可正常打开
            Directory.Delete(blockerDir, recursive: true);
            // 越过退避窗口,使下一次 Append 真正尝试 OpenWriter 而非直接返回 false
            lastFailureTimeField.SetValue(exporter, DateTime.MinValue);

            // 成功 Append+Flush 应重置退避(_backoffIndex -> -1)
            exporter.Append(new DiskSample("C:", 100, 200, new DateTime(2026, 7, 4, 12, 0, 1)), accumulator);
            exporter.Flush();
            Assert.AreEqual(-1, backoffIndexField.GetValue(exporter), "成功 Flush 后退避应重置为 -1");

            exporter.Dispose();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// P1 复审:OpenWriter 成功后不应重置退避。若 WriteLine/Flush 持续失败,
    /// HandleWriterFailure 必须能从当前档继续推进 5->30->300,而非每次被 OpenWriter 重置回 -1 再卡在第一档。
    /// 本测试用一个"Flush 即抛"的 writer 注入 _writer(生产 HandleWriterFailure 路径),
    /// 反复调用生产 Flush() 验证 _backoffIndex 经历 0->1->2,封顶 2。
    /// </summary>
    [TestMethod]
    public void PersistentFlushFailure_AdvancesBackoff_5_30_300_EvenAfterOpenSuccess()
    {
        var directory = CreateTempDirectory();
        try
        {
            var exporter = new CsvExporter(directory, flushInterval: 1, maxFileSizeBytes: 1024 * 1024, maxArchiveCount: 5);
            var backoffIndexField = typeof(CsvExporter).GetField("_backoffIndex",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var writerField = typeof(CsvExporter).GetField("_writer",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

            // 初始未失败
            Assert.AreEqual(-1, backoffIndexField.GetValue(exporter));

            // 抑制向真实 AppData error.log 写测试噪音(HandleWriterFailure 首次会调 ErrorLogger.Log)
            typeof(CsvExporter).GetField("_writerIoErrorLogged",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(exporter, true);

            // 注入一个"Flush 即抛 IOException"的 writer,模拟 OpenWriter 成功但落盘持续失败。
            // 用一个指向已删除流的 StreamWriter,Flush 必然抛异常,走生产 HandleWriterFailure->AdvanceBackoff。
            var brokenWriter = new ThrowingStreamWriter();
            writerField.SetValue(exporter, brokenWriter);

            // 第一次 Flush 失败 -> 档 0(5s)
            exporter.Flush();
            Assert.AreEqual(0, backoffIndexField.GetValue(exporter), "首次 Flush 失败应进到档 0(5s)");
            // Flush 失败后 CloseWriter 把 _writer 置 null,需重新注入以继续触发失败
            writerField.SetValue(exporter, new ThrowingStreamWriter());

            // 第二次 Flush 失败 -> 档 1(30s)
            exporter.Flush();
            Assert.AreEqual(1, backoffIndexField.GetValue(exporter), "第二次 Flush 失败应进到档 1(30s)");
            writerField.SetValue(exporter, new ThrowingStreamWriter());

            // 第三次 Flush 失败 -> 档 2(300s 封顶)
            exporter.Flush();
            Assert.AreEqual(2, backoffIndexField.GetValue(exporter), "第三次 Flush 失败应进到档 2(300s)");
            writerField.SetValue(exporter, new ThrowingStreamWriter());

            // 第四次仍封顶 2
            exporter.Flush();
            Assert.AreEqual(2, backoffIndexField.GetValue(exporter), "超过最大档应封顶在 2(300s)");

            // 清理注入的 writer,避免 Dispose 再次抛
            writerField.SetValue(exporter, null);
            exporter.Dispose();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Flush() 与 WriteLine() 均抛 IOException 的 StreamWriter,用于模拟持续落盘失败。</summary>
    private sealed class ThrowingStreamWriter : StreamWriter
    {
        public ThrowingStreamWriter() : base(new MemoryStream()) { }
        public ThrowingStreamWriter(Stream stream) : base(stream) { }

        public override void Flush() => throw new IOException("模拟持续落盘失败");
        public override void WriteLine(string? value) => throw new IOException("模拟写入失败");
    }

    /// <summary>
    /// P2 复审回归防护:覆盖生产 OpenWriter -> Write/Flush 失败 -> 退避 -> 重开 -> 再失败 的真实链路。
    /// 旧缺陷(已修):OpenWriter 成功时立即把 _backoffIndex 重置为 -1,导致持续 Write/Flush 失败
    /// 每次被重置回起点,只能卡在第一档 5s,无法推进到 30/300。
    /// 纯注入测试(如 PersistentFlushFailure_... )不经 OpenWriter,无法捕获该回归。
    /// 本测试每轮:清 _writer 使 Append 走真实 TryReopenWriterWithBackoff->OpenWriter(真实打开成功),
    /// 若存在上述缺陷此处会把 _backoffIndex 重置为 -1;随后注入 ThrowingStreamWriter 使 WriteLine 失败,
    /// 走生产 HandleWriterFailure->AdvanceBackoff。若 OpenWriter 重置了退避,每轮只能到 0,测试失败。
    /// </summary>
    [TestMethod]
    public void ReopenChain_OpenSuccessDoesNotResetBackoff_AdvancesThroughRealSteps()
    {
        var directory = CreateTempDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(directory, CsvLogRollingPolicy.ActiveFileName),
                CsvExporter.HeaderLine + Environment.NewLine);
            var exporter = new CsvExporter(
                directory,
                flushInterval: 1,
                maxFileSizeBytes: 1024 * 1024,
                maxArchiveCount: 5,
                writerFactory: stream => new ThrowingStreamWriter(stream));
            var backoffIndexField = typeof(CsvExporter).GetField("_backoffIndex",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var lastFailureTimeField = typeof(CsvExporter).GetField("_lastFailureTime",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            // 抑制向真实 AppData error.log 写测试噪音(HandleWriterFailure 首次会调 ErrorLogger.Log)
            typeof(CsvExporter).GetField("_writerIoErrorLogged",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(exporter, true);

            Assert.AreEqual(-1, backoffIndexField.GetValue(exporter), "初始未失败");

            var accumulator = CreateAccumulator();

            // 每轮 Append 经过 TryReopenWriterWithBackoff -> OpenWriter；writer 工厂使紧随其后的
            // WriteLine 失败，再由 HandleWriterFailure 推进退避。
            // 期望 _backoffIndex 经历 0 -> 1 -> 2,封顶 2。
            for (var expectedIndex = 0; expectedIndex <= 2; expectedIndex++)
            {
                // 越过退避窗口，使公开 Append 真正执行重开。
                lastFailureTimeField.SetValue(exporter, DateTime.MinValue);
                exporter.Append(new DiskSample("C:", 1, 1, new DateTime(2026, 7, 4, 12, 0, expectedIndex)), accumulator);

                Assert.AreEqual(expectedIndex, backoffIndexField.GetValue(exporter),
                    $"第 {expectedIndex + 1} 轮(OpenWriter 成功后 WriteLine 失败)应使 _backoffIndex = {expectedIndex};" +
                    "若此处为 0,说明 OpenWriter 成功错误地重置了退避(已修复的 P1 缺陷回归)");
            }

            // 第四轮仍封顶 2
            lastFailureTimeField.SetValue(exporter, DateTime.MinValue);
            exporter.Append(new DiskSample("C:", 1, 1, new DateTime(2026, 7, 4, 12, 0, 59)), accumulator);
            Assert.AreEqual(2, backoffIndexField.GetValue(exporter), "超过最大档应封顶在 2(300s)");

            exporter.Dispose();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// P2 复审:覆盖 Append 的 Write 失败路径(_writer.WriteLine 抛异常 -> catch -> HandleWriterFailure)。
    /// 既有测试只覆盖 Flush 失败路径,WriteLine 失败路径未被覆盖。OpenWriter 真实打开成功后注入
    /// "WriteLine 即抛"的 writer,验证 HandleWriterFailure 被触发:_backoffIndex 推进、writer 关闭置 null。
    /// </summary>
    [TestMethod]
    public void Append_WriteLineFailure_ClosesWriterAndAdvancesBackoff()
    {
        var directory = CreateTempDirectory();
        try
        {
            var exporter = new CsvExporter(directory, flushInterval: 1, maxFileSizeBytes: 1024 * 1024, maxArchiveCount: 5);
            var backoffIndexField = typeof(CsvExporter).GetField("_backoffIndex",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var writerField = typeof(CsvExporter).GetField("_writer",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var hasPersistentFailureField = typeof(CsvExporter).GetField("_hasPersistentFailure",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            typeof(CsvExporter).GetField("_writerIoErrorLogged",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(exporter, true);

            Assert.AreEqual(-1, backoffIndexField.GetValue(exporter));

            // 生产 OpenWriter 真实打开文件成功
            var openWriter = typeof(CsvExporter).GetMethod("OpenWriter",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            openWriter.Invoke(exporter, null);
            Assert.IsNotNull(writerField.GetValue(exporter), "OpenWriter 应成功");

            // 注入 WriteLine 即抛的 writer,覆盖真实 writer。
            // 先 Dispose 原真实 writer,避免其 FileStream 句柄泄漏导致测试清理 Directory.Delete 失败。
            DisposeIfWriter(writerField.GetValue(exporter));
            writerField.SetValue(exporter, new ThrowingStreamWriter());

            var accumulator = CreateAccumulator();
            // Append:WriteLine 抛 -> catch -> HandleWriterFailure -> CloseWriter(置 null)+ AdvanceBackoff
            exporter.Append(new DiskSample("C:", 1, 1, new DateTime(2026, 7, 4, 12, 0, 0)), accumulator);

            Assert.AreEqual(0, backoffIndexField.GetValue(exporter), "Write 失败应推进退避到档 0(5s)");
            Assert.IsNull(writerField.GetValue(exporter), "Write 失败后 writer 应被 CloseWriter 置 null");
            Assert.AreEqual(true, hasPersistentFailureField.GetValue(exporter), "应标记持续故障");

            // 注入的 ThrowingStreamWriter 基于 MemoryStream 无文件句柄,置 null 后 Dispose 不会泄漏
            writerField.SetValue(exporter, null);
            exporter.Dispose();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// 释放反射取出的 _writer(若为 StreamWriter/IDisposable)。覆盖前必须释放原真实 writer,
    /// 否则其 FileStream 句柄泄漏导致测试 finally 的 Directory.Delete 因文件占用失败。
    /// </summary>
    private static void DisposeIfWriter(object? writer)
    {
        if (writer is IDisposable disposable)
        {
            try { disposable.Dispose(); } catch { /* 注入的故障 writer Dispose 可能抛,忽略 */ }
        }
    }

    private static DiskAccumulator CreateAccumulator()
    {
        var aggregator = new StatsAggregator(sampleIntervalSeconds: 1);
        aggregator.AddSample(new DiskSample("C:", 0, 0, new DateTime(2026, 7, 4, 12, 0, 0)));
        return aggregator.GetAccumulators()["C:"];
    }
}
