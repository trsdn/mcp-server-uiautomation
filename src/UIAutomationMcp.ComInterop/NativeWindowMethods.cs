using System.Runtime.InteropServices;

namespace UIAutomationMcp.ComInterop;

internal static partial class NativeWindowMethods
{
    [LibraryImport("user32.dll", EntryPoint = "IsWindow")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindow(nint window);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    internal static bool TryGetProcessId(long handle, out uint processId)
    {
        processId = 0;
        var window = new nint(handle);
        return IsWindow(window) && GetWindowThreadProcessId(window, out processId) != 0 && processId != 0;
    }
}
