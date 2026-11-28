using System.IO;
using System.Text.Json;
using DiskIoStats.Config;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

/// <summary>
/// P1 列配置有序模型迁移 + 应用采样周期 回归测试。
/// 覆盖:旧 11 布尔 -> 新有序列表迁移、默认顺序、UserConfigured 标记、显式配置不被覆盖。
/// </summary>
[TestClass]
public sealed class ColumnLayoutMigrationTests
{
    [TestMethod]
    public void CreateDefault_FromLegacyBooleans_BuildsOrderedLayoutWithAllKeys()
    {
        var legacy = new ProcessColumnSettings { ShowAppDrive = false, ShowPid = true };

        var layout = ProcessColumnLayout.CreateDefault(legacy);

        // 默认顺序含全部 12 个 Key
        Assert.AreEqual(ProcessColumnKeys.DefaultOrder.Length, layout.Entries.Count);
        // 顺序与 DefaultOrder 一致
        for (int i = 0; i < ProcessColumnKeys.DefaultOrder.Length; i++)
        {
            Assert.AreEqual(ProcessColumnKeys.DefaultOrder[i], layout.Entries[i].Key);
        }
        // 旧布尔显隐迁移:ShowAppDrive=false -> AppDrive 不可见
        var appDrive = layout.Entries.First(e => e.Key == ProcessColumnKeys.AppDrive);
        Assert.IsFalse(appDrive.Visible);
        // ShowPid=true -> Pid 可见
        var pid = layout.Entries.First(e => e.Key == ProcessColumnKeys.Pid);
        Assert.IsTrue(pid.Visible);
        // 实际盘列默认隐藏(高级模式启用时才前置显示)
        Assert.IsFalse(layout.Entries.First(e => e.Key == ProcessColumnKeys.ActualWriteDrive).Visible);
        Assert.IsFalse(layout.Entries.First(e => e.Key == ProcessColumnKeys.ActualReadDrive).Visible);
        // 固定列始终可见
        Assert.IsTrue(layout.Entries.First(e => e.Key == ProcessColumnKeys.App).Visible);
        Assert.IsTrue(layout.Entries.First(e => e.Key == ProcessColumnKeys.Instance).Visible);
        Assert.IsTrue(layout.Entries.First(e => e.Key == ProcessColumnKeys.Operation).Visible);
        // 默认均未由用户显式配置
        Assert.IsTrue(layout.Entries.All(e => !e.UserConfigured));
    }

    [TestMethod]
    public void ProcessListViewModel_ApplySettings_BuildsColumnConfigsFromLayout()
    {
        var settings = new AppSettings();
        // 模拟旧配置无 ProcessColumnLayout(SettingsStore.Load 会迁移)
        settings.ProcessColumnLayout = null;
        settings.ProcessColumns = new ProcessColumnSettings { ShowTotalSpeed = false };

        var vm = new ProcessListViewModel();
        vm.ApplySettings(settings);

        // ColumnConfigs 应从默认布局构建
        Assert.AreEqual(ProcessColumnKeys.DefaultOrder.Length, vm.ColumnConfigs.Count);
        // ShowTotalSpeed=false -> TotalSpeed 不可见
        var totalSpeed = vm.ColumnConfigs.First(c => c.Key == ProcessColumnKeys.TotalSpeed);
        Assert.IsFalse(totalSpeed.Visible);
    }

    /// <summary>
    /// WP6-P2: 新用户默认列必须严格匹配核验方案 WP6.5 的九列集合。
    /// 旧用户显隐由 CreateDefault(legacy) / Normalize(layout, legacy) 保留。
    /// </summary>
    [TestMethod]
    public void CreateDefault_NewSettings_UsesSpecifiedNineVisibleColumns()
    {
        var layout = ProcessColumnLayout.CreateDefault(legacy: null);

        var actual = layout.Entries.Where(e => e.Visible).Select(e => e.Key).ToArray();
        string[] expected =
        [
            ProcessColumnKeys.App,
            ProcessColumnKeys.ActualWriteDrive,
            ProcessColumnKeys.TotalSpeed,
            ProcessColumnKeys.WriteSpeed,
            ProcessColumnKeys.ReadSpeed,
            "LastHourWrite",
            "LastHourRead",
            ProcessColumnKeys.AppDrive,
            ProcessColumnKeys.Operation
        ];

        CollectionAssert.AreEquivalent(expected, actual,
            $"新用户默认列必须严格匹配 WP6.5。实际: {string.Join(", ", actual)}");
    }

    [TestMethod]
    public void Normalize_ExistingLayout_AddsLastHourColumnsUsingLegacyVisibility()
    {
        var existing = new ProcessColumnLayout
        {
            Entries =
            [
                new(ProcessColumnKeys.App, true, false),
                new(ProcessColumnKeys.Operation, true, false)
            ]
        };
        var legacy = new ProcessColumnSettings
        {
            ShowLastHourWrite = false,
            ShowLastHourRead = true
        };

        var normalize = typeof(ProcessColumnLayout).GetMethod(
            nameof(ProcessColumnLayout.Normalize),
            [typeof(ProcessColumnLayout), typeof(ProcessColumnSettings)]);
        Assert.IsNotNull(normalize, "已有布局补新列时必须接收旧显隐设置，避免覆盖用户偏好");
        var normalized = (ProcessColumnLayout)normalize.Invoke(null, [existing, legacy])!;

        Assert.IsFalse(normalized.Entries.First(e => e.Key == "LastHourWrite").Visible);
        Assert.IsTrue(normalized.Entries.First(e => e.Key == "LastHourRead").Visible);
    }

    [TestMethod]
    public void MoveColumnUp_ReordersAndMarksUserConfigured()
    {
        var settings = new AppSettings();
        var vm = new ProcessListViewModel();
        vm.ApplySettings(settings);

        // 找一个可移动列(非固定),如 TotalSpeed(默认在第 3 位,index 3)
        var totalSpeed = vm.ColumnConfigs.First(c => c.Key == ProcessColumnKeys.TotalSpeed);
        int originalIndex = vm.ColumnConfigs.IndexOf(totalSpeed);
        Assert.IsTrue(originalIndex > 0);

        vm.MoveColumnUpCommand.Execute(totalSpeed);

        int newIndex = vm.ColumnConfigs.IndexOf(totalSpeed);
        Assert.IsTrue(newIndex < originalIndex, "上移后索引应减小");
        Assert.IsTrue(totalSpeed.UserConfigured, "移动后应标记 UserConfigured");
    }

    [TestMethod]
    public void MoveColumnUp_FixedColumn_DoesNothing()
    {
        var settings = new AppSettings();
        var vm = new ProcessListViewModel();
        vm.ApplySettings(settings);

        var app = vm.ColumnConfigs.First(c => c.Key == ProcessColumnKeys.App);
        Assert.IsTrue(app.IsFixed);
        int originalIndex = vm.ColumnConfigs.IndexOf(app);

        vm.MoveColumnUpCommand.Execute(app);

        Assert.AreEqual(originalIndex, vm.ColumnConfigs.IndexOf(app), "固定列不应移动");
    }

    [TestMethod]
    public void ToggleColumnVisible_TogglesAndMarksUserConfigured()
    {
        var settings = new AppSettings();
        var vm = new ProcessListViewModel();
        vm.ApplySettings(settings);

        var pid = vm.ColumnConfigs.First(c => c.Key == ProcessColumnKeys.Pid);
        bool originalVisible = pid.Visible;

        vm.ToggleColumnVisibleCommand.Execute(pid);

        Assert.AreNotEqual(originalVisible, pid.Visible);
        Assert.IsTrue(pid.UserConfigured);
    }

    [TestMethod]
    public void ActualDriveVisibilityPreference_ReappliesWhileAttributionIsRunning()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var mainVm = new MainViewModel(historyBaseDirectory: directory);
            typeof(MainViewModel)
                .GetProperty(nameof(MainViewModel.IsActualDiskAttributionRunning))!
                .SetValue(mainVm, true);

            var settings = new AppSettings
            {
                ProcessColumnLayout = ProcessColumnLayout.CreateDefault(new ProcessColumnSettings())
            };
            var writeColumn = settings.ProcessColumnLayout.Entries
                .First(e => e.Key == ProcessColumnKeys.ActualWriteDrive);
            settings.ProcessColumnLayout.Entries[
                settings.ProcessColumnLayout.Entries.IndexOf(writeColumn)] = writeColumn with
            {
                Visible = true,
                UserConfigured = true
            };

            mainVm.ProcessList.ApplySettings(settings);
            Assert.IsTrue(mainVm.ProcessList.ShowActualWriteDriveColumn);

            var runtimeColumn = mainVm.ProcessList.ColumnConfigs
                .First(c => c.Key == ProcessColumnKeys.ActualWriteDrive);
            mainVm.ProcessList.ToggleColumnVisibleCommand.Execute(runtimeColumn);

            Assert.IsFalse(mainVm.ProcessList.ShowActualWriteDriveColumn);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void BuildLayoutFromConfigs_PreservesOrderAndVisibility()
    {
        var settings = new AppSettings();
        var vm = new ProcessListViewModel();
        vm.ApplySettings(settings);

        // 修改一个列的可见性
        var appDrive = vm.ColumnConfigs.First(c => c.Key == ProcessColumnKeys.AppDrive);
        appDrive.Visible = false;

        var layout = vm.BuildLayoutFromConfigs();

        Assert.AreEqual(vm.ColumnConfigs.Count, layout.Entries.Count);
        // 顺序一致
        for (int i = 0; i < vm.ColumnConfigs.Count; i++)
        {
            Assert.AreEqual(vm.ColumnConfigs[i].Key, layout.Entries[i].Key);
            Assert.AreEqual(vm.ColumnConfigs[i].Visible, layout.Entries[i].Visible);
        }
        // AppDrive 不可见已写入
        Assert.IsFalse(layout.Entries.First(e => e.Key == ProcessColumnKeys.AppDrive).Visible);
    }

    [TestMethod]
    public void Clone_PreservesProcessColumnLayout()
    {
        var settings = new AppSettings();
        settings.ProcessColumnLayout = ProcessColumnLayout.CreateDefault(new ProcessColumnSettings());
        settings.ProcessColumnLayout.Entries[0] = settings.ProcessColumnLayout.Entries[0] with { Visible = false };

        var clone = settings.Clone();

        Assert.IsNotNull(clone.ProcessColumnLayout);
        Assert.AreEqual(settings.ProcessColumnLayout.Entries.Count, clone.ProcessColumnLayout!.Entries.Count);
        Assert.IsFalse(clone.ProcessColumnLayout.Entries[0].Visible);
    }

    // ============ P1复审:Normalize 归一化 ============

    [TestMethod]
    public void Normalize_RemovesDuplicateKeys()
    {
        var layout = new ProcessColumnLayout
        {
            Entries = new List<ProcessColumnEntry>
            {
                new(ProcessColumnKeys.App, true, false),
                new(ProcessColumnKeys.App, true, false),  // 重复
                new(ProcessColumnKeys.TotalSpeed, true, false)
            }
        };

        var normalized = ProcessColumnLayout.Normalize(layout);

        Assert.AreEqual(1, normalized.Entries.Count(e => e.Key == ProcessColumnKeys.App), "重复 Key 应去重");
        Assert.AreEqual(ProcessColumnKeys.DefaultOrder.Length, normalized.Entries.Count, "应补齐到全部 Key");
    }

    [TestMethod]
    public void Normalize_IgnoresUnknownKeys()
    {
        var layout = new ProcessColumnLayout
        {
            Entries = new List<ProcessColumnEntry>
            {
                new(ProcessColumnKeys.App, true, false),
                new("UnknownColumn", true, false),  // 未知 Key
                new("AnotherBogus", false, true)
            }
        };

        var normalized = ProcessColumnLayout.Normalize(layout);

        Assert.IsFalse(normalized.Entries.Any(e => e.Key == "UnknownColumn" || e.Key == "AnotherBogus"), "未知 Key 应忽略");
        Assert.AreEqual(ProcessColumnKeys.DefaultOrder.Length, normalized.Entries.Count);
    }

    [TestMethod]
    public void Normalize_ForcesOnlyStructuralColumnsVisible()
    {
        // 固定列被错误持久化为隐藏
        var layout = new ProcessColumnLayout
        {
            Entries = new List<ProcessColumnEntry>
            {
                new(ProcessColumnKeys.App, false, true),       // 固定列被隐藏
                new(ProcessColumnKeys.Instance, false, true),  // 实例列允许用户隐藏
                new(ProcessColumnKeys.Operation, false, true)  // 固定列被隐藏
            }
        };

        var normalized = ProcessColumnLayout.Normalize(layout);

        Assert.IsTrue(normalized.Entries.First(e => e.Key == ProcessColumnKeys.App).Visible, "固定列应强制可见");
        Assert.IsFalse(normalized.Entries.First(e => e.Key == ProcessColumnKeys.Instance).Visible);
        Assert.IsTrue(normalized.Entries.First(e => e.Key == ProcessColumnKeys.Operation).Visible);
    }

    [TestMethod]
    public void Normalize_FillsMissingKeys()
    {
        // 仅含部分列(模拟旧版本配置缺新列)
        var layout = new ProcessColumnLayout
        {
            Entries = new List<ProcessColumnEntry>
            {
                new(ProcessColumnKeys.App, true, false),
                new(ProcessColumnKeys.Pid, true, true)
            }
        };

        var normalized = ProcessColumnLayout.Normalize(layout);

        Assert.AreEqual(ProcessColumnKeys.DefaultOrder.Length, normalized.Entries.Count, "应补齐所有缺失 Key");
        // 已有条目保留顺序在前
        Assert.AreEqual(ProcessColumnKeys.App, normalized.Entries[0].Key);
        Assert.AreEqual(ProcessColumnKeys.Pid, normalized.Entries[1].Key);
        // Pid 的 UserConfigured=true 保留
        Assert.IsTrue(normalized.Entries.First(e => e.Key == ProcessColumnKeys.Pid).UserConfigured);
    }

    [TestMethod]
    public void Normalize_PreservesUserOrderAndVisibility()
    {
        // 用户把 TotalSpeed 移到 App 之前并隐藏 Pid
        var layout = new ProcessColumnLayout
        {
            Entries = new List<ProcessColumnEntry>
            {
                new(ProcessColumnKeys.TotalSpeed, true, true),
                new(ProcessColumnKeys.App, true, false),
                new(ProcessColumnKeys.Pid, false, true)  // 用户主动隐藏
            }
        };

        var normalized = ProcessColumnLayout.Normalize(layout);

        // 用户顺序保留:TotalSpeed 在 App 之前
        int tsIdx = normalized.Entries.IndexOf(normalized.Entries.First(e => e.Key == ProcessColumnKeys.TotalSpeed));
        int appIdx = normalized.Entries.IndexOf(normalized.Entries.First(e => e.Key == ProcessColumnKeys.App));
        Assert.IsTrue(tsIdx < appIdx, "用户顺序应保留");
        // Pid 隐藏保留(非固定列,尊重用户配置)
        Assert.IsFalse(normalized.Entries.First(e => e.Key == ProcessColumnKeys.Pid).Visible);
    }

    [TestMethod]
    public void Normalize_NullEntriesCollection_UsesDefaultLayout()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("""
            { "ProcessColumnLayout": { "Entries": null } }
            """)!;

        SettingsStore.NormalizeProcessColumnLayout(settings);

        Assert.AreEqual(ProcessColumnKeys.DefaultOrder.Length, settings.ProcessColumnLayout!.Entries.Count);
    }

    [TestMethod]
    public void Normalize_NullEntry_IgnoresItAndPreservesValidEntries()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("""
            {
              "ProcessColumnLayout": {
                "Entries": [
                  null,
                  { "Key": "Pid", "Visible": false, "UserConfigured": true }
                ]
              }
            }
            """)!;

        SettingsStore.NormalizeProcessColumnLayout(settings);
        var normalized = settings.ProcessColumnLayout!;

        Assert.AreEqual(ProcessColumnKeys.DefaultOrder.Length, normalized.Entries.Count);
        Assert.IsFalse(normalized.Entries.First(e => e.Key == ProcessColumnKeys.Pid).Visible);
    }

    [TestMethod]
    public void SettingsStore_Load_NormalizesCorruptLayout()
    {
        // 模拟损坏的 settings.json:含重复/未知 Key + 固定列被隐藏
        var dir = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var settingsDir = Path.Combine(dir, "DiskIoStats");
            Directory.CreateDirectory(settingsDir);
            var json = """
{
  "ProcessColumnLayout": {
    "Entries": [
      { "Key": "App", "Visible": false, "UserConfigured": true },
      { "Key": "App", "Visible": true, "UserConfigured": false },
      { "Key": "BogusKey", "Visible": true, "UserConfigured": false },
      { "Key": "Pid", "Visible": true, "UserConfigured": false }
    ]
  }
}
""";
            // 重定向 APPDATA 到临时目录
            var origAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            Environment.SetEnvironmentVariable("APPDATA", dir);
            File.WriteAllText(Path.Combine(settingsDir, "settings.json"), json);
            try
            {
                var loaded = DiskIoStats.Config.SettingsStore.Load();
                var layout = loaded.ProcessColumnLayout!;
                Assert.IsNotNull(layout);
                Assert.IsFalse(layout.Entries.Any(e => e.Key == "BogusKey"), "未知 Key 应被忽略");
                Assert.AreEqual(1, layout.Entries.Count(e => e.Key == "App"), "重复应去重");
                Assert.IsTrue(layout.Entries.First(e => e.Key == "App").Visible, "固定列应强制可见");
                Assert.AreEqual(DiskIoStats.Config.ProcessColumnKeys.DefaultOrder.Length, layout.Entries.Count, "应补齐全部 Key");
            }
            finally
            {
                Environment.SetEnvironmentVariable("APPDATA", origAppData);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
