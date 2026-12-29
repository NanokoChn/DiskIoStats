using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using DiskIoStats.Config;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;
using DiskIoStats.Tray;
using DiskIoStats.Views;
using Microsoft.Win32;
using SQLitePCL;

namespace DiskIoStats;

/// <summary>
/// 应用入口。负责:单实例运行(Mutex + NamedPipe 激活)、全局异常捕获、
/// 主题(浅色/暗色,跟随系统)、托盘初始化。主窗口由 OnStartup 手动创建。
/// </summary>
public partial class App : Application
{
    // H-6: 单实例 Mutex 收敛为 Local\ 会话作用域。
    // 与每用户桌面托盘、当前用户 SID 的激活管道 DACL 一致;Global\ 跨会话生效,
    // 多用户/RDS 环境下第二用户 new Mutex 会抛 UnauthorizedAccessException(且此前在
    // 全局异常处理器注册前触发导致未捕获崩溃)。
    private const string MutexName = @"Local\DiskIoStats-SingleInstance";
    // NamedPipe 名固定,用于二次启动实例通知已运行实例激活主窗口
    private const string PipeName = "DiskIoStats-ActivatePipe";
    // 二次启动连接已运行实例的超时(毫秒),超时则认为已运行实例无响应,直接退出避免多开
    private const int PipeConnectTimeoutMs = 3000;

    private Mutex? _mutex;
    private bool _ownsMutex;
    private TrayHost? _trayHost;
    private CancellationTokenSource? _pipeCts;
    private MainWindow? _mainWindow;
    // 防重入:F7 异常处理器弹窗期间再次触发 DispatcherUnhandledException 时不再叠加弹窗
    private static int _showingUnhandledDialog;

    /// <summary>i18n(Task 3):用户确认"立即重启"后置位,OnExit 完成全部清理后再拉起新实例。</summary>
    private bool _restartRequested;

    /// <summary>i18n(Task 3):测试 seam,替换"拉起新实例"的实现(默认 Process.Start)。</summary>
    internal static Func<string?, bool>? RestartLauncherForTesting;

    /// <summary>WP4:供 MainWindow 获取 TrayHost 引用,用于首次关闭到托盘的非阻塞气泡提示。</summary>
    internal TrayHost? GetTrayHost() => _trayHost;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 初始化 SQLitePCL native provider(Microsoft.Data.Sqlite 需配套 bundle)。
        // 必须在首次创建 SqliteConnection 之前调用一次,否则 Open() 抛 SetProvider 异常。
        Batteries_V2.Init();

        // 单实例检测:首次获锁成功才继续,否则通知已运行实例激活主窗口并退出当前进程
        try
        {
            _mutex = new Mutex(initiallyOwned: true, name: MutexName, out bool createdNew);
            _ownsMutex = createdNew;
            if (!createdNew)
            {
                NotifyRunningInstanceAndExit();
                return;
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            // H-6: Local\ 会话级 Mutex 正常不应因权限失败;若仍被受限会话/安全策略拒绝,
            // 此时尚未注册全局异常处理器,记录日志并安全退出,避免未捕获崩溃。
            // 构造失败时 _mutex 未被赋值,无需额外释放;OnExit 仍会幂等清理。
            ErrorLogger.Log(ex, "App.OnStartup.SingleInstanceMutex");
            _ownsMutex = false;
            Shutdown();
            return;
        }

        // 全局异常注册必须在创建窗口之前,确保构造期异常也能被捕获
        RegisterGlobalExceptionHandlers();

        // WP9.7:首次启动引导前临时切换为 OnExplicitShutdown。WPF 默认 ShutdownMode=OnLastWindowClose,
        // 若先弹出引导对话框再关闭,此刻应用内无任何窗口,会触发应用提前关闭,导致主窗口不再创建。
        // 改为显式关闭模式,等主窗口 Show 之后再恢复 OnLastWindowClose。
        var previousShutdownMode = ShutdownMode;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // 应用主题(读取配置,默认跟随系统):在创建 MainWindow 之前替换资源字典,
        // 使窗口加载时 DynamicResource 即解析到正确主题,避免主题切换闪烁
        var settings = SettingsStore.Load();
        // i18n(Task 1):先解析并加载语言包,再应用主题与创建窗口,
        // 使窗口加载时 {DynamicResource AppFontFamily} 已解析到当前语言的根字体族。
        L.Initialize(settings.Language, CultureInfo.CurrentUICulture);
        ApplyLanguageFont();
        App.ApplyTheme(settings.Theme);

        // WP9.7:首次启动引导。OnboardingCompleted 缺失(旧配置)或为 false 时弹出一次性引导对话框
        // (产品定位 + 程序盘/实际目标盘术语 + 阈值档位选择)。完成后落盘,使 MainWindow 构造时
        // 第二次 Load 拿到已应用预设的配置。
        // D7 修正:引导在窗口创建前完成、不传 Owner——WPF 不允许以"未 Show 的 Window"作为 Owner
        // (InvalidOperationException),此前尝试以未显示的主窗口为 Owner 导致引导窗从未弹出、
        // OnboardingCompleted 无法落盘(每次启动静默失败)。居中由 OnboardingWindow 的
        // WindowStartupLocation=CenterScreen 保证,无 Owner 时同样正确。
        // Save 失败不阻断:OnboardingCompleted 未落盘,下次启动重新引导(可接受)。
        if (!settings.OnboardingCompleted)
        {
            try
            {
                var result = DiskIoStats.Views.OnboardingWindow.ShowOnboarding();
                if (result.AppliedPreset is not null)
                {
                    // Apply 就地覆盖全局阈值+默认应用规则,保留用户 DiskRules/ApplicationRules/Retention
                    settings.AnomalyRules = DiskIoStats.Config.ThresholdPresets.Apply(
                        result.AppliedPreset.Value, settings.AnomalyRules ?? new DiskIoStats.Anomaly.AnomalyRuleSettings());
                    DiskIoStats.Config.ThresholdPresets.ApplyCaution(result.AppliedPreset.Value, settings);
                }
                settings.OnboardingCompleted = true;
                SettingsStore.Save(settings);
            }
            catch (Exception ex)
            {
                // B4:引导异常不阻断启动:主流程继续用未落盘的 settings(OnboardingCompleted 仍 false,下次重试)。
                // 记日志使反复引导的原因可诊断(此前静默吞掉无法排查)。
                ErrorLogger.Log(ex, "App.OnStartup.Onboarding");
            }
        }

        // 手动创建主窗口(替代 StartupUri),便于注入托盘与管道激活。
        // 引导完成后创建,MainWindow 构造时第二次 Load 已拿到应用预设的配置。
        try
        {
            _mainWindow = new MainWindow();
            MainWindow = _mainWindow;
            _mainWindow.Show();
        }
        catch (Exception ex)
        {
            // B5:窗口构造失败(配置损坏/主题资源异常等)不能残留"无窗口无托盘"的僵尸进程——
            // 此时 ShutdownMode=OnExplicitShutdown 不会自动退出,且全局 Mutex 仍被持有,
            // 二次启动会被单实例检测拒绝。记录日志后显式退出,由 OnExit 释放 Mutex。
            ErrorLogger.Log(ex, "App.OnStartup.MainWindow");
            Shutdown();
            return;
        }
        finally
        {
            // B5:无论成功失败都恢复原始关闭模式(默认 OnLastWindowClose),避免残留显式关闭模式
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                ShutdownMode = previousShutdownMode;
            }
        }

        // 托盘初始化:持有主窗口与 ViewModel 引用,用于菜单文本切换与显示/退出
        _trayHost = new TrayHost(_mainWindow, _mainWindow.ViewModel);

        // NamedPipe 服务端:异步监听二次启动实例的激活请求
        StartPipeServer();

        // M-09:订阅系统电源事件,睡眠恢复后清空采样基线,避免 Δt 乘入睡眠时长导致累计暴涨。
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    /// <summary>
    /// 系统电源模式变化处理(M-09):Resume 时通知 ViewModel 清空采样时间基线,
    /// 使下一样本的 Δt 仅覆盖恢复后区间,不计入睡眠期间。
    /// </summary>
    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            // BUG6 修复:Dispatcher 关闭期间 Invoke 会抛异常,用 BeginInvoke 非阻塞 + try/catch 保护
            try
            {
                Dispatcher.BeginInvoke(() => _mainWindow?.ViewModel.OnPowerResume());
            }
            catch (InvalidOperationException) { /* Dispatcher 已关闭,忽略 */ }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // M-09:取消电源事件订阅
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        // 顺序:停管道 -> 释放托盘图标 -> 释放并 Dispose Mutex(仅持有者释放锁,句柄始终释放)
        _pipeCts?.Cancel();
        _pipeCts?.Dispose();
        _trayHost?.Dispose();
        if (_ownsMutex)
        {
            try { _mutex?.ReleaseMutex(); } catch { /* 未持有则忽略 */ }
        }
        // i18n(Task 3):释放句柄,确保紧接着拉起的新实例能通过单实例检测(旧进程尚未完全退出也不受影响)
        _mutex?.Dispose();
        _mutex = null;
        base.OnExit(e);

        // i18n(Task 3):全部清理完成后再拉起新实例(仅用户确认"立即重启"时置位)
        if (_restartRequested)
        {
            LaunchRestartInstance(Environment.ProcessPath);
        }
    }

    /// <summary>
    /// i18n(Task 3):用户确认"立即重启"后调用。置位重启标志并走正常关闭流程
    /// (MainWindow.ForceExit → 会话结束与尾段分钟落盘 → OnClosed 清理 → OnExit),
    /// 真正的拉起放在 OnExit 末尾,确保 Mutex 已释放并 Dispose。
    /// </summary>
    internal static void RequestRestart()
    {
        if (Current is not App app || app._restartRequested)
        {
            return;
        }

        app._restartRequested = true;
        app._mainWindow?.ForceExit();

        // ForceExit 走正常关闭流程;若仍有其他窗口导致未自动退出,显式 Shutdown 兜底,
        // 避免重启退化成"只退出不启动"(OnExit 不执行则新实例不会被拉起)。
        if (!app.Dispatcher.HasShutdownStarted && !app.Dispatcher.HasShutdownFinished)
        {
            app.Shutdown();
        }
    }

    /// <summary>
    /// 更新器启动成功后安全退出当前进程:先拉起独立更新脚本,成功才关闭主窗口走正常清理流程;
    /// 启动失败(或抛异常)不退出应用,返回 false 供调用方恢复 UI。
    /// </summary>
    internal static bool RequestExitForUpdate(Func<bool> launchUpdater, Action? exitActionForTesting = null)
    {
        if (launchUpdater is null)
        {
            return false;
        }

        bool launched;
        try
        {
            launched = launchUpdater();
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "App.RequestExitForUpdate.LaunchUpdater");
            return false;
        }

        if (!launched)
        {
            return false;
        }

        if (Current is not App app)
        {
            if (exitActionForTesting is null)
            {
                return false;
            }

            exitActionForTesting();
            return true;
        }

        // 更新器会自行拉起新版本,禁止 OnExit 再重复拉起旧 exe
        app._restartRequested = false;

        if (exitActionForTesting is not null)
        {
            exitActionForTesting();
            return true;
        }

        app._mainWindow?.ForceExit();
        if (!app.Dispatcher.HasShutdownStarted && !app.Dispatcher.HasShutdownFinished)
        {
            app.Shutdown();
        }

        return true;
    }

    /// <summary>i18n(Task 3):拉起新实例。失败只记日志不崩溃(用户仍可手动重新启动)。</summary>
    private static bool LaunchRestartInstance(string? exePath)
    {
        var launcher = RestartLauncherForTesting;
        if (launcher is not null)
        {
            return launcher(exePath);
        }

        if (string.IsNullOrWhiteSpace(exePath))
        {
            ErrorLogger.Log(
                new InvalidOperationException("Environment.ProcessPath 为空,无法自动重启。"),
                "App.OnExit.Restart");
            return false;
        }

        try
        {
            // UseShellExecute 兼容 .NET 8 single-file exe(Environment.ProcessPath 即 exe 自身)。
            Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "App.OnExit.Restart");
            return false;
        }
    }

    /// <summary>
    /// 注册全局异常处理器:Dispatcher 线程异常(可恢复)、AppDomain 末捕获异常(致命)、
    /// Task 末观察异常。全部写入 error.log,Dispatcher 异常弹框提示并设 Handled 优雅恢复。
    /// </summary>
    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            ErrorLogger.Log(args.Exception, "Dispatcher");
            // F7:同一时刻只允许一个未处理异常弹窗,避免嵌套异常导致弹窗风暴
            if (Interlocked.CompareExchange(ref _showingUnhandledDialog, 1, 0) == 0)
            {
                try
                {
                    MessageBox.Show(
                        L.Format("App.UnhandledException.Message", args.Exception.Message),
                        L.Get("App.Title"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
                finally
                {
                    Interlocked.Exchange(ref _showingUnhandledDialog, 0);
                }
            }

            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                ErrorLogger.Log(ex, "AppDomain");
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            ErrorLogger.Log(args.Exception, "TaskScheduler");
            args.SetObserved();
        };
    }

    /// <summary>
    /// WP5:当前已解析的暗色状态(用于标题栏 DWM 调用)。线程安全由 WPF 单线程模型保证。
    /// ApplyTheme 后立即更新,TryApplyTheme 失败回滚时同步恢复。
    /// </summary>
    private static bool s_resolvedIsDark;

    /// <summary>主题资源字典替换完成后通知自绘控件重新解析 Brush。</summary>
    internal static event EventHandler? ThemeChanged;

    /// <summary>WP5:测试 seam,允许注入(解析)主题。默认使用生产实现。</summary>
    internal static Func<string, string> ThemeResolver { get; set; } = ResolveThemeDefault;

    private static string ResolveThemeDefault(string theme)
    {
        return theme switch
        {
            "Light" => "Light",
            "Dark" => "Dark",
            _ => IsSystemDark() ? "Dark" : "Light"
        };
    }

    /// <summary>
    /// 应用主题:Light/Dark 直接使用;System(默认值或未知值)读取注册表
    /// AppsUseLightTheme 决定。替换 App.Resources.MergedDictionaries 中的主题字典,
    /// DynamicResource 引用自动刷新到新主题。
    /// WP4:提升为 public static,供 SettingsWindow 保存后即时切换主题。
    /// WP5:同步刷新已打开窗口的非客户区标题栏(immersive dark mode),
    /// 并保存当前 resolved dark 状态,供新窗口按当前主题应用。
    /// </summary>
    public static void ApplyTheme(string theme)
    {
        var resolved = ThemeResolver(theme);
        s_resolvedIsDark = string.Equals(resolved, "Dark", StringComparison.OrdinalIgnoreCase);

        var source = new Uri($"pack://application:,,,/Themes/{resolved}.xaml");
        var icons = new Uri("pack://application:,,,/Themes/Icons.xaml");
        var controls = new Uri("pack://application:,,,/Themes/Controls.xaml");
        var sharedStyles = new Uri("pack://application:,,,/Themes/SharedStyles.xaml");
        var app = (App)Current;
        app.Resources.MergedDictionaries.Clear();
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = source });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = icons });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = controls });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = sharedStyles });
        ThemeChanged?.Invoke(null, EventArgs.Empty);

        // 资源替换后,把已打开窗口的非客户区(标题栏)同步切换到新主题。
        // 必须在 Resources 替换完成后调用,确保 s_resolvedIsDark 与视觉一致。
        ApplyTitleBarThemeToAllWindows();

        // i18n(Task 1):主题字典整体替换后重新写入根字体族,
        // 确保语言字体不随主题切换丢失(即便 MergedDictionaries 被清空重建)。
        ApplyLanguageFont();
    }

    /// <summary>
    /// i18n(Task 1):把当前语言的根字体族写入应用资源。
    /// 直接写入 app.Resources 优先于 SharedStyles.xaml 的默认值,且不受 ApplyTheme 清空
    /// MergedDictionaries 影响;此处仍在 OnStartup 与 ApplyTheme 末尾各调用一次作为兜底。
    /// </summary>
    internal static void ApplyLanguageFont()
    {
        App? app;
        try
        {
            app = Current as App;
        }
        catch
        {
            // App.Current 在关闭阶段可能抛异常或返回 null,此时无需再写字体资源。
            return;
        }

        if (app is null)
        {
            return;
        }

        try
        {
            app.Resources["AppFontFamily"] = new FontFamily(L.RootFontFamilyName);
        }
        catch (Exception ex)
        {
            // 字体资源写入失败不应阻断启动/主题切换:窗口退回到 SharedStyles 的默认字体族。
            Helpers.ErrorLogger.Log(ex, "App.ApplyLanguageFont");
        }
    }

    /// <summary>
    /// WP4:运行时切换主题,含失败回滚。
    /// 先保存旧主题资源快照,尝试应用新主题;若加载失败(文件缺失/XML 损坏),
    /// 回滚到旧主题并返回 false。原始异常记录到 ErrorLogger,返回固定安全失败。
    /// WP5:回滚时同时恢复已打开窗口的标题栏主题,避免资源已回滚但标题栏仍是新主题。
    /// </summary>
    public static bool TryApplyTheme(string newTheme)
    {
        App? app;
        try
        {
            app = Current as App;
            if (app is null)
            {
                return false;
            }
        }
        catch
        {
            // App.Current 在关闭阶段可能抛异常或返回 null
            Helpers.ErrorLogger.Log(new InvalidOperationException("App.Current unavailable in TryApplyTheme"), "App.TryApplyTheme");
            return false;
        }

        // 保存当前 MergedDictionaries 快照用于回滚(浅拷贝引用,仅回滚集合本身)
        List<ResourceDictionary> backup;
        try
        {
            backup = app.Resources.MergedDictionaries.ToList();
        }
        catch (Exception ex)
        {
            Helpers.ErrorLogger.Log(ex, "App.TryApplyTheme.backup");
            return false;
        }

        // WP5:同时保存旧 resolved dark 状态,失败回滚时把标题栏也恢复到旧状态。
        var previousResolvedIsDark = s_resolvedIsDark;

        try
        {
            ApplyTheme(newTheme);
            return true;
        }
        catch (Exception ex)
        {
            // 记录原始异常到 error.log,不暴露 ex.Message 给调用方
            Helpers.ErrorLogger.Log(ex, "App.TryApplyTheme");
            // 回滚:恢复旧资源字典集合
            try
            {
                app.Resources.MergedDictionaries.Clear();
                foreach (var dict in backup)
                {
                    app.Resources.MergedDictionaries.Add(dict);
                }
            }
            catch { /* 回滚本身失败:最坏情况是资源字典为空,不崩溃 */ }

            // 资源回滚后,把 resolved 状态和标题栏也恢复到旧主题,
            // 避免出现"资源是旧主题,标题栏却是新主题"的不一致。
            s_resolvedIsDark = previousResolvedIsDark;
            ApplyTitleBarThemeToAllWindows();
            return false;
        }
    }

    /// <summary>
    /// WP5:对当前 Application 已打开的所有窗口应用当前已解析的标题栏主题。
    /// handle 未就绪的窗口(<c>IsLoaded=false</c> 或 <c>SourceInitialized</c> 未触发)由其
    /// 自身构造函数里的 <see cref="WireTitleBarThemeOnSourceInitialized"/> 在 handle 创建后补上。
    /// </summary>
    internal static void ApplyTitleBarThemeToAllWindows()
    {
        var app = Current as App;
        if (app is null)
        {
            return;
        }

        foreach (Window window in app.Windows)
        {
            try
            {
                Helpers.ImmersiveDarkModeHelper.Apply(window, s_resolvedIsDark);
            }
            catch (Exception ex)
            {
                // 单窗口失败不影响其他窗口
                Helpers.ErrorLogger.Log(ex, "App.ApplyTitleBarThemeToAllWindows");
            }
        }
    }

    /// <summary>
    /// WP5:对单个新创建的窗口在 <c>SourceInitialized</c> 时注册一次性的标题栏主题应用。
    /// 内部统一 P/Invoke 与回滚,所有 4 个 Window 共享此注册入口。
    /// </summary>
    internal static void WireTitleBarThemeOnSourceInitialized(Window window)
    {
        if (window is null)
        {
            return;
        }

        void OnSourceInitialized(object? sender, EventArgs e)
        {
            // 一次性订阅,避免反复触发(虽然 SourceInitialized 只触发一次,但显式 -= 更稳)
            window.SourceInitialized -= OnSourceInitialized;
            try
            {
                Helpers.ImmersiveDarkModeHelper.Apply(window, s_resolvedIsDark);
            }
            catch (Exception ex)
            {
                Helpers.ErrorLogger.Log(ex, "App.WireTitleBarThemeOnSourceInitialized");
            }
        }

        window.SourceInitialized += OnSourceInitialized;

        // 已 Show/已加载的场景:SourceInitialized 可能已触发过,这里补一次,失败时回退到下一帧重试。
        if (window.IsLoaded)
        {
            OnSourceInitialized(window, EventArgs.Empty);
        }
        else
        {
            window.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!window.IsLoaded) return;
                OnSourceInitialized(window, EventArgs.Empty);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    /// <summary>WP5:供单测查询当前已解析的标题栏暗色状态。</summary>
    internal static bool ResolvedIsDark => s_resolvedIsDark;

    /// <summary>
    /// 读取注册表判断系统是否为暗色模式。读取失败按浅色处理(更保守)。
    /// 路径:HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize\AppsUseLightTheme
    /// </summary>
    private static bool IsSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value)
            {
                return value == 0;
            }
        }
        catch
        {
            // 注册表读取失败(权限/精简系统)回落到浅色
        }
        return false;
    }

    /// <summary>
    /// S3:创建带显式 DACL 的激活管道服务端流。与 TraceHost IpcServer 同款防护:
    /// 仅 Allow 当前用户 SID ReadWrite(同用户进程可连接),并显式 Deny 远程登录会话(NETWORK SID),
    /// 避免其他用户/远程进程可触发已运行实例"显示主窗口"。此前的默认 DACL
    /// 允许本地 SYSTEM/Admin 及同用户进程,存在同用户任意进程可连接的暴露面。
    /// </summary>
    private NamedPipeServerStream CreateActivationPipeStream()
    {
        var currentSid = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("无法获取当前用户 SID");

        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            currentSid,
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));
        // 与 TraceHost IpcServer 一致:显式拒绝远程登录会话(NETWORK SID)访问激活管道
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));

        return NamedPipeServerStreamAcl.Create(
            pipeName: PipeName,
            direction: PipeDirection.In,
            maxNumberOfServerInstances: 1,
            transmissionMode: PipeTransmissionMode.Byte,
            options: PipeOptions.Asynchronous,
            inBufferSize: 4096,
            outBufferSize: 4096,
            pipeSecurity: security);
    }

    /// <summary>
    /// 已运行实例:启动后台循环监听 NamedPipe 连接,收到 "ACTIVATE" 后切回 UI 线程显示主窗口。
    /// 单实例场景下激活频率极低(用户手动二次启动),用单连接循环即可。
    /// </summary>
    private void StartPipeServer()
    {
        _pipeCts = new CancellationTokenSource();
        var token = _pipeCts.Token;

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    // S3:显式 DACL 管道(仅当前用户可连接)
                    await using var server = CreateActivationPipeStream();
                    await server.WaitForConnectionAsync(token);

                    // H-6: 单连接读超时 1 秒 + 固定 64 字节载荷上限,
                    // 防止异常/恶意同用户进程占死 maxNumberOfServerInstances=1 或造成无界内存增长。
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    readCts.CancelAfter(TimeSpan.FromSeconds(1));

                    var buffer = new byte[64];
                    var readCount = 0;
                    while (readCount < buffer.Length)
                    {
                        var read = await server.ReadAsync(buffer.AsMemory(readCount, buffer.Length - readCount), readCts.Token);
                        if (read <= 0) break;
                        readCount += read;
                        // 收到 '\n' 即视为消息结束(对端 WriteLine 可能已关闭或尚未关闭)
                        if (Array.IndexOf(buffer, (byte)'\n', 0, readCount) >= 0) break;
                    }

                    var message = Encoding.UTF8.GetString(buffer, 0, readCount).TrimEnd('\r', '\n');
                    if (message == "ACTIVATE")
                    {
                        // 切回 UI 线程显示主窗口;用 BeginInvoke 异步投递避免关窗竞态阻塞,
                        // Dispatcher 已关闭时忽略(InvalidOperationException)。
                        try
                        {
                            _ = Dispatcher.BeginInvoke(() => _trayHost?.ShowMainWindow());
                        }
                        catch (InvalidOperationException) { /* Dispatcher 已关闭,忽略 */ }
                    }
                }
                catch (OperationCanceledException)
                {
                    if (token.IsCancellationRequested) break;
                    // 仅单连接读超时(linked token 触发):放弃本次连接,继续监听下一次
                }
                catch
                {
                    // 单次连接异常不中断监听循环,继续等待下一次
                }
            }
        }, token);
    }

    /// <summary>
    /// 二次启动实例:连上已运行实例的管道发送 "ACTIVATE",然后退出当前进程。
    /// 连接失败/超时也直接退出(避免多开)。不显示 MessageBox,避免打扰用户。
    /// </summary>
    private void NotifyRunningInstanceAndExit()
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".", PipeName, PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            client.Connect(PipeConnectTimeoutMs);
            using var writer = new StreamWriter(client);
            writer.WriteLine("ACTIVATE");
            writer.Flush();
        }
        catch
        {
            // 已运行实例无响应,仍退出避免多开
        }
        Shutdown();
    }
}
