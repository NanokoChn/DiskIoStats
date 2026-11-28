using DiskIoStats.Config;

namespace DiskIoStats.Tests;

/// <summary>
/// SettingsStore 测试隔离 seam 的回归测试。
/// 没有隔离时,任何调用 SettingsStore.Save() 的测试都会把真实
/// %AppData%\DiskIoStats\settings.json 覆盖成默认值,静默改坏用户的应用配置。
/// </summary>
[TestClass]
public sealed class SettingsStoreIsolationTests
{
    private static string RealSettingsDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DiskIoStats");

    [TestMethod]
    public void AssemblyInitialize_RedirectsSettingsStoreAwayFromUserProfile()
    {
        // 该断言是"防漏"守卫:一旦 HistoryStoreTests.AssemblyInit 的重定向被删掉,
        // 后续所有测试都会重新写真实配置目录,这里先失败。
        Assert.AreEqual(
            Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", "settings"),
            Path.GetDirectoryName(SettingsStore.CurrentSettingsDir),
            "测试运行期间 SettingsStore 必须指向临时目录,否则会污染用户真实配置");
    }

    [TestMethod]
    public void AssemblyInitialize_SuppressesRealAutoStartRegistryWrites()
    {
        // MainViewModel 保存默认设置时会调用 AutoStartManager.SetEnabled(false);
        // 若隔离失效,测试会静默删除当前用户真实的 Run\DiskIoStats 项。
        Assert.IsTrue(AutoStartManager.SuppressRegistrationForTesting,
            "测试运行期间必须禁用真实开机自启注册表写入");
    }

    [TestMethod]
    public void DirectoryOverride_RoutesSaveAndLoadThroughOverride()
    {
        var previous = SettingsStore.DirectoryOverride;
        var dir = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", "settings", Guid.NewGuid().ToString("N"));
        try
        {
            SettingsStore.DirectoryOverride = dir;
            Assert.AreEqual(dir, SettingsStore.CurrentSettingsDir);

            var settings = new AppSettings { SampleIntervalSeconds = 30, Theme = "Dark" };
            Assert.IsTrue(SettingsStore.Save(settings));

            var file = Path.Combine(dir, "settings.json");
            Assert.IsTrue(File.Exists(file), "Save 应写入覆盖目录");
            Assert.AreEqual(30, SettingsStore.Load().SampleIntervalSeconds);
            Assert.AreEqual("Dark", SettingsStore.Load().Theme);
        }
        finally
        {
            SettingsStore.DirectoryOverride = previous;
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* 忽略 */ }
        }
    }

    [TestMethod]
    public void DirectoryOverride_Null_RestoresUserProfileDir()
    {
        var previous = SettingsStore.DirectoryOverride;
        try
        {
            SettingsStore.DirectoryOverride = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", "throwaway");

            // 读取后立即还原再断言:置 null 期间 CurrentSettingsDir 指向真实 %AppData%,
            // 窗口里任何后台 Save() 都会覆盖用户配置(正是本文件要防的故障),故不留窗口。
            string effective;
            SettingsStore.DirectoryOverride = null;
            effective = SettingsStore.CurrentSettingsDir;
            SettingsStore.DirectoryOverride = previous;

            Assert.AreEqual(RealSettingsDir, effective);
        }
        finally
        {
            SettingsStore.DirectoryOverride = previous;
        }
    }
}
