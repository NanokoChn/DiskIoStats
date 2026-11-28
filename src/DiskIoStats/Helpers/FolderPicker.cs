using System.IO;
using System.Runtime.InteropServices;

namespace DiskIoStats.Helpers;

/// <summary>
/// 文件夹选择器(R-22)。用 Windows Vista+ 内置 IFileDialog COM 互操作实现,
/// 不引入 WinForms 或第三方 NuGet 包(WPF 无内置文件夹选择器)。
/// 失败(如旧系统/COM 不可用)返回 null,调用方保持原 TextBox 值不变。
/// </summary>
public static class FolderPicker
{
    // CLSID of FileOpenDialog
    private static readonly Guid ClsidFileOpenDialog = new("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
    private static readonly Guid IidIFileDialog = new("42f85136-db7e-439c-85f1-e4075d135fc8");
    private static readonly Guid IidIShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    private const uint FOS_PICKFOLDERS = 0x00000020;
    private const uint FOS_FORCEFILESYSTEM = 0x00000040;
    private const uint FOS_NOCHANGEDIR = 0x00000008;

    /// <summary>
    /// 弹出文件夹选择对话框。返回所选目录完整路径;用户取消或失败时返回 null。
    /// initialDirectory 非空且存在时作为初始定位目录。
    /// ownerHandle 为调用窗口句柄(传入可使对话框相对父窗口模态、焦点正常);IntPtr.Zero 则无父窗口。
    /// </summary>
    public static string? PickFolder(string? initialDirectory = null, string? title = null, IntPtr ownerHandle = default)
    {
        IFileDialog? dialog = null;
        IShellItem? folderItem = null;
        IShellItem? resultItem = null;
        try
        {
            dialog = (IFileDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidFileOpenDialog)!)!;
            dialog.GetOptions(out uint options);
            dialog.SetOptions(options | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_NOCHANGEDIR);

            if (!string.IsNullOrWhiteSpace(title))
            {
                dialog.SetTitle(title);
            }

            if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
            {
                var iidShellItem = IidIShellItem;
                if (SHCreateItemFromParsingName(initialDirectory, IntPtr.Zero, ref iidShellItem,
                        out var shellItemObj) == 0
                    && shellItemObj is IShellItem shellItem)
                {
                    folderItem = shellItem;
                    dialog.SetFolder(shellItem);
                }
            }

            // S_OK == 0;非零表示用户取消或错误。传入 ownerHandle 使对话框相对父窗口模态、焦点正常。
            if (dialog.Show(ownerHandle) != 0)
            {
                return null;
            }

            dialog.GetResult(out resultItem);
            if (resultItem is null)
            {
                return null;
            }
            resultItem.GetDisplayName(SIGDN.FILESYSPATH, out var path);
            return path;
        }
        catch
        {
            // COM 不可用或异常时降级:返回 null,调用方保持原值
            return null;
        }
        finally
        {
            // P2 复审:完整释放所有 COM 对象(dialog + 初始目录 shellItem + 结果 shellItem),
            // 避免反复打开累积 COM 引用。
            ReleaseCom(folderItem);
            ReleaseCom(resultItem);
            ReleaseCom(dialog);
        }
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.ReleaseComObject(obj); } catch { /* 释放失败忽略,不阻断 */ }
        }
    }

    // ===== COM 互操作定义(最小集)=====

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, [In] ref Guid bhid, [In] ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName([In] SIGDN sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
        void GetAttributes([In] uint sfgaoMask, out uint psfgaoAttribs);
        void Compare([In, MarshalAs(UnmanagedType.Interface)] IShellItem psi, [In] uint hint, out int piOrder);
    }

    [ComImport]
    [Guid("42f85136-db7e-439c-85f1-e4075d135fc8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] uint Show(IntPtr ownerHandle);
        void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
        void SetFileTypeIndex(uint iFileType);
        void GetFileTypeIndex(out uint piFileType);
        void Advise(IntPtr pfde, out uint pdwCookie);
        void Unadvise(uint dwCookie);
        void SetOptions(uint fos);
        void GetOptions(out uint fos);
        void SetDefaultFolder(IShellItem psi);
        void SetFolder(IShellItem psi);
        void GetFolder(out IShellItem ppsi);
        void GetCurrentSelection(out IShellItem ppsi);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        void GetResult(out IShellItem ppsi);
        void AddPlace(IShellItem psi, uint fdap);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        void Close(uint hr);
        void SetClientGuid([In] ref Guid guid);
        void ClearClientData();
        void SetFilter(IntPtr pFilter);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        [In] ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out object ppv);

    private enum SIGDN : uint
    {
        FILESYSPATH = 0x80058000,
    }
}
