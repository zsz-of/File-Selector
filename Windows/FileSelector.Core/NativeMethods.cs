using System.Reflection;
using System.Runtime.InteropServices;

namespace FileSelector.Core;

/// <summary>
/// 唯一允许包含 DllImport 的文件。原生库解析顺序：应用目录 runtimes\win-x64\native → 应用目录。
/// </summary>
internal static class NativeMethods
{
    private const string LibraryName = "file_selector_core";
    private const string LibraryFileName = LibraryName + ".dll";

    static NativeMethods()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeMethods).Assembly, Resolve);
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibraryName, StringComparison.OrdinalIgnoreCase))
        {
            return IntPtr.Zero;
        }

        string baseDirectory = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDirectory, "runtimes", "win-x64", "native", LibraryFileName),
            Path.Combine(baseDirectory, LibraryFileName),
        ];
        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return NativeLibrary.Load(candidate);
            }
        }

        return IntPtr.Zero;
    }

    [DllImport(LibraryName)]
    internal static extern uint fs_core_abi_version();

    [DllImport(LibraryName)]
    private static extern IntPtr fs_core_create(IntPtr optionsJson, out IntPtr errorOut);

    [DllImport(LibraryName)]
    private static extern void fs_core_destroy(IntPtr handle);

    [DllImport(LibraryName)]
    private static extern IntPtr fs_core_call(IntPtr handle, IntPtr requestJson);

    [DllImport(LibraryName)]
    private static extern IntPtr fs_core_poll(IntPtr handle, uint timeoutMs);

    [DllImport(LibraryName)]
    private static extern void fs_core_wake(IntPtr handle);

    [DllImport(LibraryName)]
    private static extern void fs_core_string_free(IntPtr text);

    internal static uint AbiVersion() => fs_core_abi_version();

    internal static IntPtr Create(string? optionsJson, out string? error)
    {
        IntPtr options = ToUtf8(optionsJson);
        try
        {
            IntPtr handle = fs_core_create(options, out IntPtr errorPointer);
            error = TakeString(errorPointer);
            return handle;
        }
        finally
        {
            Marshal.FreeCoTaskMem(options);
        }
    }

    internal static void Destroy(IntPtr handle) => fs_core_destroy(handle);

    internal static string Call(IntPtr handle, string requestJson)
    {
        IntPtr request = ToUtf8(requestJson);
        try
        {
            return TakeString(fs_core_call(handle, request)) ?? "{}";
        }
        finally
        {
            Marshal.FreeCoTaskMem(request);
        }
    }

    internal static string Poll(IntPtr handle, uint timeoutMs) => TakeString(fs_core_poll(handle, timeoutMs)) ?? "{\"events\":[]}";

    internal static void Wake(IntPtr handle) => fs_core_wake(handle);

    private static IntPtr ToUtf8(string? text) => text is null ? IntPtr.Zero : Marshal.StringToCoTaskMemUTF8(text);

    /// <summary>把内核分配的 UTF-8 字符串复制为托管字符串并立即释放。</summary>
    private static string? TakeString(IntPtr pointer)
    {
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUTF8(pointer);
        }
        finally
        {
            fs_core_string_free(pointer);
        }
    }
}
