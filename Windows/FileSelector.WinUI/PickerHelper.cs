using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace FileSelector.WinUI;

/// <summary>
/// 系统「选择文件夹 / 选择文件」对话框（Win32 IFileOpenDialog）。
/// WinAppSDK 1.7 未提供带窗口句柄的 Picker 构造，非打包应用直接调用 Shell 对话框；
/// 对话框以控件所在窗口为所有者，保证模态于宿主。
/// </summary>
internal static class PickerHelper
{
    public static Task<IReadOnlyList<string>> PickFoldersAsync(UIElement element)
    {
        nint owner = GetOwner(element);
        return RunSta(() => Pick(owner, folders: true, []));
    }

    /// <param name="extensions">应用支持的扩展名；为空时不过滤。</param>
    public static Task<IReadOnlyList<string>> PickFilesAsync(UIElement element, IReadOnlyList<string> extensions)
    {
        nint owner = GetOwner(element);
        return RunSta(() => Pick(owner, folders: false, extensions));
    }

    /// <summary>
    /// IFileOpenDialog 必须在初始化了 COM 的 STA 线程上使用；
    /// 线程池线程默认 MTA 且未 CoInitialize，直接 Show 会抛 CO_E_NOTINITIALIZED 并让宿主崩溃。
    /// </summary>
    private static Task<IReadOnlyList<string>> RunSta(Func<IReadOnlyList<string>> work)
    {
        var completion = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                int hr = CoInitializeEx(0, COINIT_APARTMENTTHREADED);
                bool needsUninit = hr is 0 or 1;
                try
                {
                    completion.TrySetResult(work());
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
                finally
                {
                    if (needsUninit)
                    {
                        CoUninitialize();
                    }
                }
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "FileSelector.Picker",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private const int COINIT_APARTMENTTHREADED = 0x2;

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    private static nint GetOwner(UIElement element) =>
        Microsoft.UI.Win32Interop.GetWindowFromWindowId(element.XamlRoot.ContentIslandEnvironment.AppWindowId);

    private static IReadOnlyList<string> Pick(nint owner, bool folders, IReadOnlyList<string> extensions)
    {
        var dialog = (IFileOpenDialog)new FileOpenDialogRCW();
        try
        {
            dialog.GetOptions(out uint options);
            options |= FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_NOCHANGEDIR | FOS_ALLOWMULTISELECT;
            if (folders)
            {
                options |= FOS_PICKFOLDERS;
            }

            dialog.SetOptions(options);
            if (!folders)
            {
                ComDlgFilter[] filters = FilterFor(extensions);
                dialog.SetFileTypes((uint)filters.Length, filters);
            }

            // 用户取消时 Show 返回 ERROR_CANCELLED(0x800704C7)，
            // COM 互操作会把它作为 COMException 抛出，按「未选择」处理。
            try
            {
                dialog.Show(owner);
            }
            catch (COMException ex) when ((uint)ex.ErrorCode == ERROR_CANCELLED)
            {
                return [];
            }

            dialog.GetResults(out IShellItemArray items);
            if (items is null)
            {
                return [];
            }

            var paths = new List<string>();
            items.GetCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                items.GetItemAt(i, out IShellItem item);
                if (item is not null && TryGetPath(item, out string? path) && path is not null)
                {
                    paths.Add(path);
                }
            }

            Marshal.ReleaseComObject(items);
            return paths;
        }
        finally
        {
            Marshal.ReleaseComObject(dialog);
        }
    }

    private static bool TryGetPath(IShellItem item, out string? path)
    {
        item.GetDisplayName(SIGDN_FILESYSPATH, out nint ptr);
        try
        {
            path = ptr == 0 ? null : Marshal.PtrToStringUni(ptr);
            return path is not null;
        }
        finally
        {
            Marshal.FreeCoTaskMem(ptr);
        }
    }

    /// <summary>把扩展名清单折叠成过滤器：“支持的文件 (*.jpg;*.png)” + “所有文件 (*.*)”。</summary>
    private static ComDlgFilter[] FilterFor(IReadOnlyList<string> extensions)
    {
        var patterns = extensions.Select(NormalizeOne).Where(p => p.Length > 1).Select(p => "*" + p).Distinct().ToList();
        if (patterns.Count == 0)
        {
            return [new ComDlgFilter("所有文件 (*.*)", "*.*")];
        }

        return
        [
            new ComDlgFilter("支持的文件 (" + string.Join(";", patterns) + ")", string.Join(";", patterns)),
            new ComDlgFilter("所有文件 (*.*)", "*.*"),
        ];
    }

    private static string NormalizeOne(string extension) => extension.Trim().TrimStart('.').ToLowerInvariant();

    // ---------------- COM 互操作（IFileDialog / IFileOpenDialog / IShellItem / IShellItemArray） ----------------

    private const uint FOS_NOCHANGEDIR = 0x8;
    private const uint FOS_PICKFOLDERS = 0x20;
    private const uint FOS_FORCEFILESYSTEM = 0x40;
    private const uint FOS_PATHMUSTEXIST = 0x800;
    private const uint FOS_ALLOWMULTISELECT = 0x200;
    private const uint SIGDN_FILESYSPATH = 0x80058000;

    private const uint S_OK = 0;
    private const uint ERROR_CANCELLED = 0x800704C7;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ComDlgFilter(string name, string spec)
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string Name = name;
        [MarshalAs(UnmanagedType.LPWStr)] public string Spec = spec;
    }

    [ComImport]
    [Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    [ClassInterface(ClassInterfaceType.None)]
    private class FileOpenDialogRCW;
    /// <summary>IFileDialog（按 vtable 顺序声明前缀，之后由 IFileOpenDialog 继承）。</summary>
    [ComImport]
    [Guid("42F45639-AF38-4FD4-BE91-FFD38F8B8F7B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        void Show(nint parent);
        void SetFileTypes(uint count, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] ComDlgFilter[] filters);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(nint sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder(IShellItem folder);
        void SetFolder(IShellItem folder);
        void GetFolder(out IShellItem folder);
        void GetCurrentSelection(out IShellItem item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName(out nint name);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void GetResult(out IShellItem item);
        void AddPlace(IShellItem place, uint alignment);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
        void Close(nint result);
        void SetClientGuid(ref Guid guid);
        void ClearClientData();
        void SetFilter(nint filter);
    }

    /// <summary>IFileOpenDialog = IFileDialog + 多选结果。</summary>
    [ComImport]
    [Guid("D57C7288-D4AD-4768-BE02-9D969532D960")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        void Show(nint parent);
        void SetFileTypes(uint count, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] ComDlgFilter[] filters);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(nint sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder(IShellItem folder);
        void SetFolder(IShellItem folder);
        void GetFolder(out IShellItem folder);
        void GetCurrentSelection(out IShellItem item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName(out nint name);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void GetResult(out IShellItem item);
        void AddPlace(IShellItem place, uint alignment);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
        void Close(nint result);
        void SetClientGuid(ref Guid guid);
        void ClearClientData();
        void SetFilter(nint filter);
        void GetResults(out IShellItemArray items);
        void GetSelectedItems(out IShellItemArray items);
    }

    [ComImport]
    [Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(nint pbc, ref Guid bhid, ref Guid riid, out nint ppv);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint sigdnName, out nint ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport]
    [Guid("B63EA76D-1F85-456F-A19C-48159EFA858B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        void BindToHandler(nint pbc, ref Guid rbhid, ref Guid riid, out nint ppvOut);
        void GetPropertyStore(uint flags, ref Guid riid, out nint ppv);
        void GetPropertyDescriptionList(ref Guid keyType, ref Guid riid, out nint ppv);
        void GetAttributes(uint flags, uint mask, out uint attributes);
        void GetCount(out uint count);
        void GetItemAt(uint index, out IShellItem item);
        void EnumItems(out nint enumerator);
    }
}
