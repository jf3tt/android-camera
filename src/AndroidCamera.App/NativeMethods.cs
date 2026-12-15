using System.Runtime.InteropServices;

namespace AndroidCamera.App;

internal static partial class NativeMethods
{
    public const uint MB_OK = 0, MB_ICONERROR = 0x10, MB_ICONINFORMATION = 0x40;
    public const int SW_HIDE = 0, SW_SHOW = 5, SW_RESTORE = 9;

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int MessageBox(nint hWnd, string text, string caption, uint type);

    [LibraryImport("user32.dll", EntryPoint = "FindWindowW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint FindWindow(string? className, string? windowName);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ShowWindow(nint hWnd, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetForegroundWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    public static partial uint GetDpiForWindow(nint hWnd);

    public static void Alert(string text, uint icon) => MessageBox(0, text, AndroidCamera.Core.Messages.AppTitle, icon | MB_OK);
}
