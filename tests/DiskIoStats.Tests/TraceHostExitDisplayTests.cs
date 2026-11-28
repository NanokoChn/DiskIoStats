using System.Diagnostics;
using System.Reflection;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Config;
using DiskIoStats.Ipc;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

/// <summary>
/// F-16 回归测试:TraceHost 崩溃退出后,"实际读写盘"列不得冻结旧值。
///
/// 根因:崩溃检测原本依赖 ipcClient.IsConnected,而命名管道断开的感知滞后一拍
/// (IsConnected 在下一次 I/O 失败前仍返回 true),期间列值冻结且无过期标记;
/// 且即使检测到退出,旧实现也刻意保留 _lastWriteDriveByApp/_lastReadDriveByApp。
///
/// 修复:RefreshActualDiskAttributionAsync 入口按宿主进程存活(HostProcess 已启动且已退出)
/// 直接判定崩溃,统一走 ClearActualDriveAttributionDisplay——隐藏列、行值重置 "—"、
/// 清空快照缓存与文件级归因面板。
/// </summary>
[TestClass]
public sealed class TraceHostExitDisplayTests
{
    /// <summary>
    /// 场景:归因运行中(行值已归因到 D:/C:),TraceHost 崩溃但 IPC 客户端仍报告 IsConnected=true
    /// (管道断开感知滞后)。下一次刷新必须立即识别宿主退出:状态文本提示重新启用、
    /// 停止运行态、行值重置为 "—"、快照缓存清空。
    /// </summary>
    [TestMethod]
    public async Task Refresh_HostCrashedWhilePipeStillReportsConnected_ClearsActualDriveDisplay()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });

            var row = new ProcessItemViewModel("TestApp.exe", 123, "0 B/s", "0 B/s", "0 B/s");
            viewModel.ProcessList.Processes.Add(row);

            var hostId = Guid.NewGuid();
            var now = DateTime.UtcNow;
            var fakeClient = new FakeIpcClient
            {
                IsConnectedValue = true,
                GetSnapshotsResult = new[]
                {
                    new SnapshotRecord(
                        hostId, 1, now.AddSeconds(-5), now, now,
                        new[]
                        {
                            new ProcessDiskIoSample(123, "TestApp.exe", @"D:\Apps\TestApp.exe",
                                "D:", ReadBytes: 0, WriteBytes: 4096, now,
                                AttributionConfidence.High, ProcessDiskIoSample.EmptyTopFiles),
                            new ProcessDiskIoSample(123, "TestApp.exe", @"D:\Apps\TestApp.exe",
                                "C:", ReadBytes: 8192, WriteBytes: 0, now,
                                AttributionConfidence.High, ProcessDiskIoSample.EmptyTopFiles),
                        },
                        new EtwAttributionStatus { State = EtwAttributionState.Running }),
                },
                GetSnapshotsLastError = null,
                GetStatusResult = null,
            };
            viewModel.SetIpcClientForTesting(fakeClient, hostRunning: true);

            // 第一步:正常刷新,行值被归因(前置条件)
            await viewModel.RefreshActualDiskAttributionAsync();
            Assert.AreEqual("D:", row.ActualWriteDriveText, "前置条件:写入盘应已归因");
            Assert.AreEqual("C:", row.ActualReadDriveText, "前置条件:读取盘应已归因");
            Assert.IsTrue(viewModel.ActualDriveSamples.Count > 0, "前置条件:快照缓存应有样本");
            viewModel.IsActualDiskAttributionRunning = true;

            // 第二步:模拟 TraceHost 崩溃——宿主进程"已启动后退出",
            // 但 FakeIpcClient.IsConnected 仍为 true(管道断开感知滞后的真实场景)
            AttachExitedHostProcess(viewModel);

            // 后续快照请求本应失败,这里即使替身仍能返回数据,也必须先被崩溃检测拦截
            await viewModel.RefreshActualDiskAttributionAsync();

            StringAssert.Contains(viewModel.ActualDiskAttributionStatusText, "TraceHost 已退出",
                $"崩溃后状态文本应提示重新启用,实际:'{viewModel.ActualDiskAttributionStatusText}'");
            Assert.IsFalse(viewModel.IsActualDiskAttributionRunning, "崩溃后运行态应为停止");
            Assert.IsFalse(viewModel.ProcessList.ShowActualWriteDriveColumn, "崩溃后实际写入盘列应隐藏");
            Assert.IsFalse(viewModel.ProcessList.ShowActualReadDriveColumn, "崩溃后实际读取盘列应隐藏");
            Assert.AreEqual("—", row.ActualWriteDriveText, "崩溃后写入盘行值应重置为 —(F-16:不冻结旧值)");
            Assert.AreEqual("—", row.ActualReadDriveText, "崩溃后读取盘行值应重置为 —(F-16:不冻结旧值)");
            Assert.AreEqual(0, viewModel.ActualDriveSamples.Count, "崩溃后快照缓存应清空(文件级归因已过期)");
            Assert.AreEqual(0, viewModel.SelectedProcessActualFiles.Count, "崩溃后文件级归因面板应清空");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 场景:宿主从未启动(HostProcess=null,如测试注入的伪启动器/启动失败前)。
    /// 崩溃检测不得误判"从未启动"为"已退出",正常刷新路径应照常工作。
    /// (守护既有 SetIpcClientForTesting 测试路径不被 F-16 检测破坏。)
    /// </summary>
    [TestMethod]
    public async Task Refresh_HostNeverStarted_CrashDetectionDoesNotTrigger()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: directory);
            viewModel.ApplySettings(new AppSettings { CsvExportEnabled = false });

            var row = new ProcessItemViewModel("TestApp.exe", 123, "0 B/s", "0 B/s", "0 B/s");
            viewModel.ProcessList.Processes.Add(row);

            var now = DateTime.UtcNow;
            var fakeClient = new FakeIpcClient
            {
                IsConnectedValue = true,
                GetSnapshotsResult = new[]
                {
                    new SnapshotRecord(
                        Guid.NewGuid(), 1, now.AddSeconds(-5), now, now,
                        new[]
                        {
                            new ProcessDiskIoSample(123, "TestApp.exe", @"D:\Apps\TestApp.exe",
                                "D:", ReadBytes: 0, WriteBytes: 4096, now,
                                AttributionConfidence.High, ProcessDiskIoSample.EmptyTopFiles),
                        },
                        new EtwAttributionStatus { State = EtwAttributionState.Running }),
                },
                GetStatusResult = null,
            };
            // hostRunning:true 注入的伪启动器 HostProcess=null(从未 Start)
            viewModel.SetIpcClientForTesting(fakeClient, hostRunning: true);

            await viewModel.RefreshActualDiskAttributionAsync();

            Assert.AreEqual("D:", row.ActualWriteDriveText,
                "宿主从未启动(HostProcess=null)时崩溃检测不应触发,正常归因路径应照常更新行值");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 反射把一个"已退出"的真实进程挂到 MainViewModel._launcher.HostProcess 上,
    /// 模拟"TraceHost 已启动后崩溃退出"(HostProcess != null 且 HasExited)。
    /// TraceHostLauncher.HostProcess 为 private set,生产代码只在 Start() 中赋值,
    /// 不为测试增加生产 seam,故此处用反射。
    /// </summary>
    private static void AttachExitedHostProcess(MainViewModel viewModel)
    {
        var launcherField = typeof(MainViewModel).GetField("_launcher",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("MainViewModel._launcher 字段未找到");
        var launcher = launcherField.GetValue(viewModel)
            ?? throw new InvalidOperationException("_launcher 为 null,需先 SetIpcClientForTesting(hostRunning: true)");

        var exited = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c exit 0",
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("无法启动用于模拟退出的进程");
        Assert.IsTrue(exited.WaitForExit(10_000), "模拟进程未在超时内退出");

        var hostProcessProp = launcher.GetType().GetProperty(nameof(TraceHostLauncher.HostProcess))
            ?? throw new InvalidOperationException("TraceHostLauncher.HostProcess 属性未找到");
        hostProcessProp.SetValue(launcher, exited);
    }
}
