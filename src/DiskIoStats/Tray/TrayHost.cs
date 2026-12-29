using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;
using DiskIoStats.Support;
using DiskIoStats.Views;
using Hardcodet.Wpf.TaskbarNotification;

namespace DiskIoStats.Tray;

/// <summary>
/// 托盘宿主。持有 TaskbarIcon 实例与主窗口引用,提供:
/// - 关闭主窗口时隐藏到托盘(由 MainWindow.OnClosing 拦截)
/// - 托盘右键菜单:显示主窗口 / 暂停·继续监控(文本切换)/ 退出
/// - 双击托盘图标显示主窗口
/// 退出菜单调用 MainWindow.ForceExit 绕过关闭拦截,真正终止应用。
/// </summary>
public sealed class TrayHost : IDisposable
{
    private readonly MainWindow _mainWindow;
    private readonly ViewModels.MainViewModel _viewModel;
    private readonly TaskbarIcon _trayIcon;
    private readonly MenuItem _togglePauseItem;
    private readonly MenuItem _topWriterItem;
    private bool _isPaused;
    private bool _disposed;

    private readonly BalloonClickRouter _balloon = new();

    public TrayHost(MainWindow mainWindow, ViewModels.MainViewModel viewModel)
    {
        _mainWindow = mainWindow;
        _viewModel = viewModel;

        _trayIcon = new TaskbarIcon
        {
            ToolTipText = L.Get("App.Title"),
            // 从嵌入资源加载自定义应用图标,替代系统默认图标。
            // 加载失败时回退 SystemIcons.Application,避免图标问题阻断启动。
            Icon = LoadApplicationIcon()
        };
        _trayIcon.TrayMouseDoubleClick += (_, _) => ShowMainWindow();
        // BH-011:点击托盘气泡 → 打开主窗口并跳到异常事件页(SMART 告警则进历史 SMART)。
        _trayIcon.TrayBalloonTipClicked += OnTrayBalloonTipClicked;
        _viewModel.AnomalyNotificationRequested += OnAnomalyNotificationRequested;
        _viewModel.SmartAlertRequested += OnSmartAlertRequested;
        _viewModel.PausedStateChanged += OnPausedStateChanged;
        _viewModel.TrayStatusTextChanged += OnTrayStatusTextChanged;

        _topWriterItem = new MenuItem { Header = TrayTopWriterText.Format(false, null, 0), IsEnabled = false };

        var showItem = new MenuItem { Header = L.Get("Tray.Menu.ShowMainWindow") };
        showItem.Click += (_, _) => ShowMainWindow();

        _togglePauseItem = new MenuItem { Header = L.Get("Tray.Menu.Pause") };
        _togglePauseItem.Click += OnTogglePauseClick;

        var exitItem = new MenuItem { Header = L.Get("Tray.Menu.Exit") };
        exitItem.Click += (_, _) => ExitApplication();

        var menu = new ContextMenu();
        menu.Items.Add(_topWriterItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(showItem);
        menu.Items.Add(_togglePauseItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(exitItem);
        _trayIcon.ContextMenu = menu;
    }

    /// <summary>
    /// 切换暂停/继续:仅调用 ViewModel 命令,状态同步由 OnPausedStateChanged 回调统一处理,
    /// 避免主窗口按钮与托盘菜单状态不一致。
    /// </summary>
    private void OnTogglePauseClick(object sender, RoutedEventArgs e)
    {
        if (_isPaused)
        {
            _viewModel.StartCommand.Execute(null);
        }
        else
        {
            _viewModel.PauseCommand.Execute(null);
        }
    }

    /// <summary>
    /// ViewModel 暂停/恢复状态变更回调:同步托盘菜单文本与内部标志。
    /// 无论暂停来自托盘菜单还是主窗口按钮,都通过此回调统一更新。
    /// </summary>
    private void OnPausedStateChanged(object? sender, bool isPaused)
    {
        _isPaused = isPaused;
        _togglePauseItem.Header = isPaused ? L.Get("Tray.Menu.Resume") : L.Get("Tray.Menu.Pause");
        ApplyTrayStatus();
    }

    private void OnTrayStatusTextChanged(object? sender, EventArgs e) => ApplyTrayStatus();

    private void ApplyTrayStatus()
    {
        var text = _viewModel.TrayStatusText;
        _trayIcon.ToolTipText = text;
        _topWriterItem.Header = text;
    }

    /// <summary>
    /// 显示并激活主窗口(从托盘恢复或被二次启动激活时调用)。
    /// </summary>
    public void ShowMainWindow()
    {
        _mainWindow.ShowFromTray();
    }

    /// <summary>
    /// 真正退出:设 ForceExit 标志绕过关闭拦截,Close 触发正常关闭与资源释放。
    /// </summary>
    private void ExitApplication()
    {
        _mainWindow.ForceExit();
    }

    private void OnAnomalyNotificationRequested(object? sender, string message)
    {
        // 渠道开关:用户在设置页关闭托盘气泡时不弹出
        if (!_viewModel.NotifyByTrayBalloon)
        {
            return;
        }
        try
        {
            _balloon.SetAnomaly();
            _trayIcon.ShowBalloonTip(L.Get("Tray.Balloon.AnomalyTitle"), message, BalloonIcon.Warning);
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "TrayHost.OnAnomalyNotificationRequested");
        }
    }

    /// <summary>
    /// SMART 磨损告警通知:复用 BalloonTip 出口与 NotifyByTrayBalloon 渠道开关。
    /// 防御性再次检查渠道开关(发布端已检查,此处兜底);气泡 API 异常只记 error.log,不得抛出——
    /// 正常告警不写 error.log,只有实际通知 API 失败才记录。
    /// </summary>
    private void OnSmartAlertRequested(object? sender, string message)
    {
        if (!_viewModel.NotifyByTrayBalloon)
        {
            return;
        }
        try
        {
            _balloon.SetSmart();
            _trayIcon.ShowBalloonTip(L.Get("Tray.Balloon.SmartTitle"), message, BalloonIcon.Warning);
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "TrayHost.OnSmartAlertRequested");
        }
    }

    private void OnTrayBalloonTipClicked(object sender, RoutedEventArgs e)
    {
        var (nav, updateUrl) = _balloon.Consume();
        try
        {
            ShowMainWindow();
            switch (nav)
            {
                case BalloonNavigationKind.AnomalyEvents:
                    _mainWindow.NavigateToLiveAnomaly();
                    break;
                case BalloonNavigationKind.SmartHistory:
                    _mainWindow.NavigateToSmartHistory();
                    break;
                case BalloonNavigationKind.Update:
                    if (string.IsNullOrWhiteSpace(updateUrl) || !SupportUrlOpener.TryOpen(updateUrl))
                    {
                        _viewModel.ShowTransientNotice(L.Get("Tray.Notice.CannotOpenDownloadPage"), TimeSpan.FromSeconds(6));
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "TrayHost.OnTrayBalloonTipClicked");
        }
    }

    /// <summary>有新版本时的托盘提示。不走异常通知冷却。后一次气泡覆盖前一次点击槽位。</summary>
    public void ShowUpdateAvailable(string message, string downloadUrl)
    {
        if (!_viewModel.NotifyByTrayBalloon)
        {
            return;
        }

        try
        {
            _balloon.SetUpdate(downloadUrl);
            _trayIcon.ShowBalloonTip(L.Get("App.ProductName"), message, BalloonIcon.Info);
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "TrayHost.ShowUpdateAvailable");
        }
    }

    /// <summary>
    /// WP4:首次关闭到托盘的非阻塞一次性提示——通过托盘气泡告知用户窗口已最小化。
    /// 返回 true 表示气泡已成功发送(或无异常抛出);false 表示发生异常。
    /// 异常被 catch 并记录到 error.log,调用方据此决定是否回退窗口内提示。
    /// </summary>
    public bool ShowCloseToTrayHint()
    {
        try
        {
            _balloon.SetNone();
            _trayIcon.ShowBalloonTip(
                L.Get("App.ProductName"),
                L.Get("Tray.Balloon.CloseToTrayHint"),
                BalloonIcon.Info);
            return true;
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "TrayHost.ShowCloseToTrayHint");
            return false;
        }
    }

    /// <summary>
    /// 从嵌入资源(pack URI)加载应用图标。失败时回退系统默认图标的独占副本(Clone),
    /// 确保 Dispose 只释放 TrayHost 自己拥有的 Icon,不影响共享 SystemIcons。
    /// </summary>
    private static Icon LoadApplicationIcon()
    {
        try
        {
            var resourceInfo = Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/app.ico"));
            if (resourceInfo is null)
            {
                return CreateOwnedFallbackIcon();
            }

            using var stream = resourceInfo.Stream;
            return new Icon(stream);
        }
        catch
        {
            return CreateOwnedFallbackIcon();
        }
    }

    /// <summary>
    /// 创建独占的系统图标副本。Clone 返回新 HICON,Dispose 不影响共享 SystemIcons.Application。
    /// 提取为 internal 以便测试验证所有权语义。
    /// </summary>
    internal static Icon CreateOwnedFallbackIcon()
    {
        return (Icon)SystemIcons.Application.Clone();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _viewModel.AnomalyNotificationRequested -= OnAnomalyNotificationRequested;
        _viewModel.SmartAlertRequested -= OnSmartAlertRequested;
        _viewModel.PausedStateChanged -= OnPausedStateChanged;
        _viewModel.TrayStatusTextChanged -= OnTrayStatusTextChanged;
        _trayIcon.TrayBalloonTipClicked -= OnTrayBalloonTipClicked;
        // 显式释放托盘图标关联的 Icon 资源(HICON),避免等待 GC 终结器
        _trayIcon.Icon?.Dispose();
        _trayIcon.Dispose();
        _disposed = true;
    }
}
