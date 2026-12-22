using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace Singularity.Desktop;

/// <summary>The Win32 calls used by the wallpaper windows.</summary>
static class Native
{
    public delegate nint WndProc(nint hwnd, uint message, nint w, nint l);

    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; public readonly int Width => Right - Left; public readonly int Height => Bottom - Top; }
    [StructLayout(LayoutKind.Sequential)] public struct Msg { public nint Hwnd; public uint Message; public nint W, L; public uint Time; public Point Point; }
    [StructLayout(LayoutKind.Sequential)] public struct TrackMouse { public int Size; public uint Flags; public nint Hwnd; public uint HoverTime; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WindowClass { public int Size; public uint Style; public nint Proc; public int ClassExtra, WindowExtra; public nint Instance, Icon, Cursor, Background; public string? Menu; public string Name; public nint SmallIcon; }

    public const uint
        WM_DESTROY = 0x02, WM_MOVE = 0x03, WM_SIZE = 0x05, WM_PAINT = 0x0F, WM_CLOSE = 0x10, WM_ERASEBKGND = 0x14, WM_SETTINGCHANGE = 0x1A, WM_SETCURSOR = 0x20,
        WM_MOUSEACTIVATE = 0x21, WM_CONTEXTMENU = 0x7B, WM_DISPLAYCHANGE = 0x7E, WM_NCDESTROY = 0x82, WM_TIMER = 0x113,
        WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202, WM_RBUTTONDOWN = 0x204, WM_RBUTTONUP = 0x205, WM_MBUTTONDOWN = 0x207, WM_MBUTTONUP = 0x208,
        WM_CAPTURECHANGED = 0x215, WM_MOUSELEAVE = 0x2A3, WM_DPICHANGED = 0x2E0, WM_APP = 0x8000;
    public const uint
        WS_CHILD = 0x40000000, WS_POPUP = 0x80000000, WS_CLIPSIBLINGS = 0x04000000, WS_OVERLAPPEDWINDOW = 0x00CF0000,
        WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
    public const int GWL_STYLE = -16, HTCLIENT = 1, MA_NOACTIVATE = 3, SW_HIDE = 0, SW_SHOWNOACTIVATE = 4;
    public const uint SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20, SWP_SHOWWINDOW = 0x40;
    public const uint GW_CHILD = 5, GA_PARENT = 1, LWA_ALPHA = 2, TME_LEAVE = 2;
    public const nint HWND_MESSAGE = -3;

    const string User = "user32.dll";
    [DllImport(User, CharSet = CharSet.Unicode, SetLastError = true)] public static extern ushort RegisterClassExW(in WindowClass c);
    [DllImport(User, CharSet = CharSet.Unicode, SetLastError = true)] public static extern nint CreateWindowExW(uint exStyle, string className, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport(User)] public static extern nint DefWindowProcW(nint hwnd, uint message, nint w, nint l);
    [DllImport(User)] public static extern bool DestroyWindow(nint hwnd);
    [DllImport(User)] public static extern bool IsWindow(nint hwnd);
    [DllImport(User)] public static extern int GetMessageW(out Msg msg, nint hwnd, uint min, uint max);
    [DllImport(User)] public static extern nint DispatchMessageW(in Msg msg);
    [DllImport(User)] public static extern bool TranslateMessage(in Msg msg);
    [DllImport(User)] public static extern bool PostMessageW(nint hwnd, uint message, nint w, nint l);
    [DllImport(User)] public static extern void PostQuitMessage(int code);
    [DllImport(User)] public static extern nint SendMessageTimeoutW(nint hwnd, uint message, nint w, nint l, uint flags, uint timeout, out nint result);
    [DllImport(User, CharSet = CharSet.Unicode)] public static extern uint RegisterWindowMessageW(string name);
    [DllImport(User, CharSet = CharSet.Unicode)] public static extern nint FindWindowW(string className, string? title);
    [DllImport(User, CharSet = CharSet.Unicode)] public static extern nint FindWindowExW(nint parent, nint after, string className, string? title);
    [DllImport(User, SetLastError = true)] public static extern nint SetParent(nint child, nint parent);
    [DllImport(User)] public static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport(User)] public static extern nint GetWindow(nint hwnd, uint command);
    [DllImport(User, CharSet = CharSet.Unicode)] public static extern nint GetPropW(nint hwnd, string name);
    [DllImport(User, SetLastError = true)] public static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);
    [DllImport(User, SetLastError = true)] public static extern bool SetLayeredWindowAttributes(nint hwnd, uint key, byte alpha, uint flags);
    [DllImport(User, SetLastError = true)] public static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport(User)] public static extern bool ShowWindow(nint hwnd, int command);
    [DllImport(User)] public static extern bool SetForegroundWindow(nint hwnd);
    [DllImport(User)] public static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport(User)] public static extern bool ClientToScreen(nint hwnd, ref Point point);
    [DllImport(User)] public static extern bool ScreenToClient(nint hwnd, ref Point point);
    [DllImport(User)] public static extern bool AdjustWindowRectExForDpi(ref Rect rect, uint style, bool menu, uint exStyle, uint dpi);
    [DllImport(User)] public static extern uint GetDpiForWindow(nint hwnd);
    [DllImport(User)] public static extern bool ValidateRect(nint hwnd, nint rect);
    [DllImport(User)] public static extern bool RedrawWindow(nint hwnd, nint rect, nint region, uint flags);
    [DllImport(User)] public static extern nint SetCapture(nint hwnd);
    [DllImport(User)] public static extern bool ReleaseCapture();
    [DllImport(User)] public static extern bool TrackMouseEvent(ref TrackMouse track);
    [DllImport(User)] public static extern nint LoadCursorW(nint instance, nint id);
    [DllImport(User)] public static extern nint SetCursor(nint cursor);
    [DllImport(User)] public static extern nint SetTimer(nint hwnd, nint id, uint milliseconds, nint proc);
    [DllImport(User)] public static extern bool KillTimer(nint hwnd, nint id);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern nint GetModuleHandleW(string? name);

    [DllImport("ole32.dll")] public static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll")] public static extern void OleUninitialize();
    [DllImport("ole32.dll")] public static extern int RegisterDragDrop(nint hwnd, [MarshalAs(UnmanagedType.Interface)] IDropTarget target);
    [DllImport("ole32.dll")] public static extern int RevokeDragDrop(nint hwnd);
    [DllImport("ole32.dll")] public static extern void ReleaseStgMedium(ref STGMEDIUM medium);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern unsafe uint DragQueryFileW(nint drop, uint index, char* file, uint length);
}

[ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IDropTarget
{
    [PreserveSig] int DragEnter(IDataObject data, uint keys, Native.Point point, ref uint effect);
    [PreserveSig] int DragOver(uint keys, Native.Point point, ref uint effect);
    [PreserveSig] int DragLeave();
    [PreserveSig] int Drop(IDataObject data, uint keys, Native.Point point, ref uint effect);
}
