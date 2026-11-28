using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace DiskIoStats.Helpers;

/// <summary>
/// WP5:Windows 标题栏沉浸式暗色助手。
/// 通过 dwmapi!DwmSetWindowAttribute 把指定 HWND 的非客户区切换为系统暗色标题栏。
/// 仅 Windows:handle 未创建(handle == IntPtr.Zero)时跳过;所有异常/不支持必须安全降级,
/// 不能阻断窗口打开。失败通过返回值 false 显式表达,调用方可决定是否重试或提示。
/// WP5 设计要点:
///   1) 优先 DWMWA_USE_IMMERSIVE_DARK_MODE = 20(Windows 11 22H2 引入);
///   2) 失败时回退到 DWMWA_USE_IMMERSIVE_DARK_MODE = 19(Windows 10 1903 早期版本);
///   3) 不 Dispose/不破坏 HWND,不引入新依赖,不改自绘标题栏;
///   4) 提供 <see cref="DwmSetWindowAttributeInvoker"/> 委托 seam,允许单测注入假实现。
/// </summary>
public static class ImmersiveDarkModeHelper
{
    /// <summary>Windows 11 22H2+ 推荐的 DWMWINDOWATTRIBUTE 枚举值。</summary>
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE_V2 = 20;

    /// <summary>Windows 10 1903 早期版本使用的 DWMWINDOWATTRIBUTE 枚举值。</summary>
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE_V1 = 19;

    /// <summary>
    /// 可注入的 P/Invoke 委托,签名与 dwmapi!DwmSetWindowAttribute 一致。
    /// 单测可以替换为可控返回值的 stub,无需实际窗口句柄。
    /// </summary>
    public delegate int DwmSetWindowAttributeDelegate(IntPtr hwnd, int attribute, ref int pvAttribute, int cbAttribute);

    /// <summary>默认的真实 P/Invoke 实现,供生产代码与单测共享 seam。</summary>
    public static DwmSetWindowAttributeDelegate RealDwmSetWindowAttribute { get; } = DwmSetWindowAttribute;

    /// <summary>
    /// 进程内可被单测替换的 seam。默认指向真实 P/Invoke;
    /// 测试可在 <c>Arrange</c> 阶段赋值,测试结束恢复。
    /// </summary>
    public static DwmSetWindowAttributeDelegate DwmSetWindowAttributeInvoker { get; set; } = RealDwmSetWindowAttribute;

    /// <summary>
    /// 对指定窗口应用暗色标题栏(light=false 则恢复为系统亮色)。
    /// handle 未创建或 DWM 调用失败时安全降级,返回 false;不抛异常。
    /// </summary>
    /// <param name="window">目标 WPF 窗口;若为 null,立即返回 false。</param>
    /// <param name="dark">true=应用暗色标题栏;false=关闭暗色标题栏。</param>
    /// <returns>true=成功;false=失败或跳过(handle 未就绪 / 不支持的 OS / DWM 失败)。</returns>
    public static bool Apply(Window? window, bool dark)
    {
        if (window is null)
        {
            return false;
        }

        var hwnd = GetHandleSafe(window);
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        return ApplyToHandle(hwnd, dark, DwmSetWindowAttributeInvoker);
    }

    /// <summary>
    /// 对已知的 HWND 句柄应用暗色标题栏。供窗口 SourceInitialized 时调用。
    /// 失败安全降级:任何异常都返回 false,绝不抛出。
    /// </summary>
    public static bool ApplyToHandle(IntPtr hwnd, bool dark)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }
        return ApplyToHandle(hwnd, dark, DwmSetWindowAttributeInvoker);
    }

    /// <summary>
    /// 内部纯函数版本:接受 DWM 委托,便于单测注入并断言 20→19 fallback 顺序。
    /// 不会捕获调用方异常(异常由调用方/委托自行处理),失败返回 false。
    /// </summary>
    internal static bool ApplyToHandle(IntPtr hwnd, bool dark, DwmSetWindowAttributeDelegate invoker)
    {
        if (hwnd == IntPtr.Zero || invoker is null)
        {
            return false;
        }

        // BOOL(DWORD) 用 int 传递:0=禁用,1=启用。
        var value = dark ? 1 : 0;

        // 优先尝试 20(Windows 11 22H2+);失败则回退到 19(Windows 10 早期版本)。
        int hr = SafeInvoke(invoker, hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_V2, value);
        if (hr == 0)
        {
            return true;
        }

        hr = SafeInvoke(invoker, hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_V1, value);
        return hr == 0;
    }

    /// <summary>把任何 P/Invoke 异常映射为失败码,避免阻断主流程。</summary>
    private static int SafeInvoke(DwmSetWindowAttributeDelegate invoker, IntPtr hwnd, int attribute, int value)
    {
        try
        {
            return invoker(hwnd, attribute, ref value, sizeof(int));
        }
        catch (DllNotFoundException)
        {
            return -1;
        }
        catch (EntryPointNotFoundException)
        {
            return -1;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    /// <summary>尝试安全地拿到当前窗口的 HWND;窗口未初始化时返回 IntPtr.Zero。</summary>
    private static IntPtr GetHandleSafe(Window window)
    {
        try
        {
            // PresentationSource.FromVisual 需要 window 已加载到可视化树;失败时返回 null。
            var source = PresentationSource.FromVisual(window) as HwndSource;
            if (source is not null)
            {
                return source.Handle;
            }

            // 未初始化场景:不要在窗口未 Show 前访问 Handle 属性,直接当作 handle 未就绪。
            if (!window.IsLoaded)
            {
                return IntPtr.Zero;
            }

            // 已经 Show 但 FromVisual 拿不到(罕见):尝试 new HwndSource 走一遍。
            return new WindowInteropHelper(window).Handle;
        }
        catch (Exception)
        {
            return IntPtr.Zero;
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int pvAttribute, int cbAttribute);
}
