using System.Runtime.InteropServices;
using Rect = Singularity.Desktop.Native.Rect;

namespace Singularity.Interface;

/// <summary>The Win32 calls used by the interface.</summary>
static unsafe class Win32
{
    public delegate void WinEventProc(nint hook, uint kind, nint hwnd, int obj, int child, uint thread, uint time);
    public delegate bool EnumProc(nint hwnd, nint data);

    [StructLayout(LayoutKind.Sequential, Pack = 4)] public struct PowerSetting { public Guid Setting; public int Length; public int Value; }

    public const uint WM_THEMECHANGED = 0x31A, WM_SETTINGCHANGE = 0x1A, WM_DPICHANGED = 0x2E0, WM_POWERBROADCAST = 0x218, WM_WTSSESSION_CHANGE = 0x2B1;
    public const int PBT_POWERSETTINGCHANGE = 0x8013, WTS_SESSION_LOCK = 7, WTS_SESSION_UNLOCK = 8;
    public const int GWL_EXSTYLE = -20;
    public const uint WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_TOPMOST = 8, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
    public const uint LWA_COLORKEY = 1, LWA_ALPHA = 2;
    public const uint GA_ROOT = 2, GW_HWNDPREV = 3, SWP_NOSIZE = 1, SWP_NOMOVE = 2;
    public const nint HWND_TOPMOST = -1;
    public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9, DWMWA_CLOAKED = 14, DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int RGN_OR = 2, RGN_DIFF = 4, NULLREGION = 1;

    const string User = "user32.dll", Gdi = "gdi32.dll", Dwm = "dwmapi.dll";
    [DllImport(User)] public static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventProc proc, uint process, uint thread, uint flags);
    [DllImport(User)] public static extern bool UnhookWinEvent(nint hook);
    [DllImport(User)] public static extern bool EnumWindows(EnumProc proc, nint data);
    [DllImport(User)] public static extern bool IsWindowVisible(nint hwnd);
    [DllImport(User)] public static extern bool IsIconic(nint hwnd);
    [DllImport(User)] public static extern nint GetWindowLongPtrW(nint hwnd, int index);
    [DllImport(User)] public static extern bool GetLayeredWindowAttributes(nint hwnd, out uint key, out byte alpha, out uint flags);
    [DllImport(User)] public static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport(User)] public static extern int GetWindowRgnBox(nint hwnd, out Rect rect);
    [DllImport(User)] public static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport(User)] public static extern nint GetForegroundWindow();
    [DllImport(User)] public static extern bool GetCursorPos(out System.Drawing.Point position);
    [DllImport(User)] public static extern nint WindowFromPoint(System.Drawing.Point position);
    [DllImport(User)] public static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport(User)] public static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport(User)] public static extern nint GetDesktopWindow();
    [DllImport(User, CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint hwnd, char* name, int length);
    [DllImport(User)] public static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport(User)] public static extern bool DestroyIcon(nint icon);
    [DllImport(User)] public static extern nint RegisterPowerSettingNotification(nint hwnd, in Guid setting, uint flags);
    [DllImport(User)] public static extern bool UnregisterPowerSettingNotification(nint handle);
    [DllImport("wtsapi32.dll")] public static extern bool WTSRegisterSessionNotification(nint hwnd, uint flags);
    [DllImport("wtsapi32.dll")] public static extern bool WTSUnRegisterSessionNotification(nint hwnd);
    [DllImport(Dwm)] public static extern int DwmGetWindowAttribute(nint hwnd, int attribute, void* value, int size);
    [DllImport(Dwm)] public static extern int DwmSetWindowAttribute(nint hwnd, int attribute, in int value, int size);
    [DllImport(Gdi)] public static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport(Gdi)] public static extern bool SetRectRgn(nint region, int left, int top, int right, int bottom);
    [DllImport(Gdi)] public static extern int CombineRgn(nint result, nint a, nint b, int mode);
    [DllImport(Gdi)] public static extern int GetRgnBox(nint region, out Rect rect);
    [DllImport(Gdi)] public static extern bool DeleteObject(nint handle);

    public static string ClassName(nint hwnd)
    {
        char* name = stackalloc char[256];
        return new(name, 0, GetClassNameW(hwnd, name, 256));
    }

    public static bool IsOurs(nint hwnd) => hwnd != 0 && GetWindowThreadProcessId(hwnd, out uint process) != 0 && process == Environment.ProcessId;
    /// <summary>Explorer's window with the desktop icons.</summary>
    public static bool IsDesktop(nint hwnd) => ClassName(hwnd) is "Progman" || ClassName(hwnd) is "WorkerW" && Desktop.Native.FindWindowExW(hwnd, 0, "SHELLDLL_DefView", null) != 0;

    /// <summary>Rounded by the compositor, so with clean edges. 2 = normal, 3 = small.</summary>
    public static void RoundCorners(nint hwnd, int size) => DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, size, sizeof(int));
}
