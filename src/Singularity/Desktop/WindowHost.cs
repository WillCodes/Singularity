using System.ComponentModel;
using System.Runtime.InteropServices;
using static Singularity.Desktop.Native;

namespace Singularity.Desktop;

/// <summary>
/// Owns one window per switched-on display on a thread of its own: children of Explorer's desktop window, or ordinary windows acting as
/// displays with --windowed. Attaching joins this thread's input queue to Explorer's, so a hang here would freeze the desktop: the
/// thread only copies messages into queues and never waits for another thread.
/// </summary>
sealed class WindowHost(App app, string parentClass)
{
    const uint Refresh = WM_APP + 1, Destroy = WM_APP + 2, Stop = WM_APP + 3;
    const string ClassName = "SingularityWallpaper";

    sealed class HostWindow
    {
        public required DisplayInfo Display;
        public nint Hwnd;
        public DropTarget? Drop;
        public bool Tracking;
        public int Buttons;
        public Vector2 Position;
    }

    readonly ManualResetEventSlim _ready = new();
    /// <summary>One per switched-on display, by display id. Hwnd is 0 while Explorer is away.</summary>
    readonly Dictionary<string, HostWindow> _active = [];
    /// <summary>Every existing window, also those of displays just switched off, which live until the renderer lets go of them.</summary>
    readonly Dictionary<nint, HostWindow> _alive = [];
    readonly nint _instance = GetModuleHandleW(null);
    WndProc? _proc; // Kept so that the delegate outlives the window class.
    Thread? _thread;
    volatile nint _control;
    bool _stopping, _waiting;

    // ----- Any thread

    public void Start()
    {
        _thread = new Thread(Run) { Name = "Window", IsBackground = true };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait();
    }

    /// <summary>Displays, their switches or Explorer changed: bring the windows into line with app.Displays and the settings.</summary>
    public void Update() => PostMessageW(_control, Refresh, 0, 0);

    /// <summary>The renderer no longer uses this window.</summary>
    public void Released(nint hwnd) => PostMessageW(_control, Destroy, hwnd, 0);

    /// <summary>Removes all windows. The renderer must have stopped.</summary>
    public void Close()
    {
        var windows = app.Windows;
        PostMessageW(_control, Stop, 0, 0);
        _thread?.Join(5000);
        if (!app.IsAttached) return;
        nint parent = FindWindowW(parentClass, null);
        RedrawWindow(parent, 0, 0, 0x85); // Invalidate, erase, all children: Explorer repaints what was covered.
        bool answers = SendMessageTimeoutW(parent, 0, 0, 0, 2, 1000, out _) != 0;
        Log.Write($"Detached: windows gone {windows.All(w => !IsWindow(w.Hwnd))}, desktop responds {answers}");
    }

    /// <summary>Opens the desktop's own menu, as if the click had landed on it. Main thread, so that a slow Explorer stalls neither input nor drawing.</summary>
    public void ShowDesktopMenu(Vector2 screen)
    {
        if (!app.IsAttached) { Log.Write("Right-click on the background (opens the desktop menu in attached mode)"); return; }
        nint parent = FindWindowW(parentClass, null);
        nint view = FindWindowExW(parent, 0, "SHELLDLL_DefView", null);
        SetForegroundWindow(parent); // Otherwise the menu would not close on a click elsewhere.
        PostMessageW(view, WM_CONTEXTMENU, view, (int)screen.Y << 16 | (int)screen.X & 0xFFFF);
    }

    /// <summary>
    /// The wallpaper windows can't become active, so a press on them would leave the notification panel and other pop-ups open, which
    /// close when the desktop comes to the front. A hidden window of our own in front does not close them. Main thread, for the same reason.
    /// </summary>
    void ActivateDesktop()
    {
        nint front = Interface.Win32.GetForegroundWindow();
        if (Interface.Win32.IsDesktop(front) || Interface.Win32.IsOurs(front)) return; // The flyout stays open while the user tries things out.
        SetForegroundWindow(FindWindowW(parentClass, null));
    }

    // ----- Window thread

    void Run()
    {
        try
        {
            OleInitialize(0);
            _proc = Proc;
            var windowClass = new WindowClass { Size = Marshal.SizeOf<WindowClass>(), Proc = Marshal.GetFunctionPointerForDelegate(_proc), Instance = _instance, Name = ClassName };
            if (RegisterClassExW(windowClass) == 0) throw new Win32Exception();
            _control = CreateWindowExW(0, ClassName, "", 0, 0, 0, 0, 0, HWND_MESSAGE, 0, _instance, 0);
            Sync();
        }
        catch (Exception e) { Log.Write($"Window thread: {e}"); }
        finally { _ready.Set(); }

        while (GetMessageW(out var msg, 0, 0, 0) > 0) { TranslateMessage(msg); DispatchMessageW(msg); }
        OleUninitialize();
    }

    void Sync()
    {
        var settings = app.Settings.Current;
        var wanted = app.Displays.Where(d => settings.IsEnabled(d.Id)).ToList();
        foreach (string id in _active.Keys.Except(wanted.Select(d => d.Id)).ToList())
        {
            // Hidden now; destroyed when the renderer calls Released, so that it never presents to a dead window.
            ShowWindow(_active[id].Hwnd, SW_HIDE);
            _active.Remove(id);
        }
        foreach (var display in wanted)
        {
            if (_active.TryGetValue(display.Id, out var window)) { if (app.IsAttached) window.Display = display; }
            else _active[display.Id] = window = new() { Display = display };
            if (!app.IsAttached && window.Hwnd == 0) CreateOrdinary(window);
        }
        if (app.IsAttached) AttachAll();
        Publish();
    }

    void AttachAll()
    {
        nint parent = FindWindowW(parentClass, null);
        bool ready = parent != 0 && FindWindowExW(parent, 0, "SHELLDLL_DefView", null) != 0;
        if (!ready && !_waiting) Log.Write($"Waiting for {parentClass}");
        if (ready) foreach (var window in _active.Values) ready &= Attach(window, parent);
        _waiting = !ready;
        if (ready) KillTimer(_control, 1); else SetTimer(_control, 1, 500, 0);
    }

    bool Attach(HostWindow window, nint parent)
    {
        if (window.Hwnd != 0 && GetAncestor(window.Hwnd, GA_PARENT) != parent) window.Hwnd = 0; // A new desktop; the renderer releases the old window.
        bool created = window.Hwnd == 0;
        if (created)
        {
            // Created hidden and unowned, then turned into a child of Explorer's window. That one has no surface of its own to draw on, so its children must be layered.
            nint hwnd = CreateWindowExW(WS_EX_LAYERED | WS_EX_NOACTIVATE, ClassName, "Singularity", WS_POPUP, 0, 0, 1, 1, 0, 0, _instance, 0);
            if (hwnd == 0) { Log.Write($"Window not created: {new Win32Exception().Message}"); return false; }
            SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);
            SetWindowLongPtrW(hwnd, GWL_STYLE, unchecked((nint)(WS_CHILD | WS_CLIPSIBLINGS)));
            if (SetParent(hwnd, parent) == 0)
            {
                Log.Write($"SetParent failed: {new Win32Exception().Message}");
                DestroyWindow(hwnd);
                return false;
            }
            Adopt(window, hwnd);
        }
        // The desktop window spans all displays, so its origin is the top left of the virtual screen, not of the primary display.
        var bounds = window.Display.Bounds;
        var corner = new Point { X = bounds.X, Y = bounds.Y };
        ScreenToClient(parent, ref corner);
        SetWindowPos(window.Hwnd, 0 /* top */, corner.X, corner.Y, bounds.Width, bounds.Height, SWP_NOACTIVATE | SWP_FRAMECHANGED | SWP_SHOWWINDOW);
        if (created) Log.Write($"{window.Display.Name}: attached window 0x{window.Hwnd:X} at {corner.X},{corner.Y}; child of {parentClass} {GetAncestor(window.Hwnd, GA_PARENT) == parent}, topmost child {GetWindow(parent, GW_CHILD) == window.Hwnd}, drop target {GetPropW(window.Hwnd, "OleDropTargetInterface") != 0}");
        return true;
    }

    void CreateOrdinary(HostWindow window)
    {
        var bounds = window.Display.Bounds;
        var rect = new Rect { Left = bounds.X, Top = bounds.Y, Right = bounds.X + bounds.Width, Bottom = bounds.Y + bounds.Height };
        AdjustWindowRectExForDpi(ref rect, WS_OVERLAPPEDWINDOW, false, 0, 96);
        nint hwnd = CreateWindowExW(0, ClassName, $"Singularity - {window.Display.Name}", WS_OVERLAPPEDWINDOW, rect.Left, rect.Top, rect.Width, rect.Height, 0, 0, _instance, 0);
        if (hwnd == 0) throw new Win32Exception();
        Adopt(window, hwnd);
        ShowWindow(hwnd, SW_SHOWNOACTIVATE); // Checks run while the user works, so it must not take the focus.
        Log.Write($"{window.Display.Name}: window 0x{hwnd:X}, drop target {GetPropW(hwnd, "OleDropTargetInterface") != 0}");
    }

    void Adopt(HostWindow window, nint hwnd)
    {
        window.Hwnd = hwnd;
        _alive[hwnd] = window;
        window.Drop = new DropTarget(app, window.Display.Id, hwnd);
        int result = RegisterDragDrop(hwnd, window.Drop);
        if (result != 0) Log.Write($"RegisterDragDrop failed: 0x{result:X8}");
    }

    /// <summary>Tells the other threads about the windows as they are now.</summary>
    void Publish()
    {
        var windows = _active.Values.Select(w => new WallpaperWindow(w.Display, w.Hwnd)).ToList();
        if (!windows.SequenceEqual(app.Windows)) app.Windows = windows;
    }

    /// <summary>An ordinary window is its own display, so its bounds follow the window.</summary>
    void Measure(HostWindow window)
    {
        GetClientRect(window.Hwnd, out var client);
        var corner = new Point();
        ClientToScreen(window.Hwnd, ref corner);
        window.Display = window.Display with { Bounds = new(corner.X, corner.Y, client.Width, client.Height), WorkArea = new(0, 0, client.Width, client.Height) };
        if (client is { Width: > 0, Height: > 0 }) app.SetDisplays([.. app.Displays.Select(d => d.Id == window.Display.Id ? window.Display : d)]);
        if (_active.GetValueOrDefault(window.Display.Id) == window) Publish();
    }

    nint Proc(nint hwnd, uint message, nint w, nint l)
    {
        try
        {
            if (hwnd == _control && _control != 0)
            {
                switch (message)
                {
                    case Refresh or WM_TIMER: Sync(); return 0;
                    case Destroy: if (_alive.ContainsKey(w)) DestroyWindow(w); return 0;
                    case Stop:
                        _stopping = true;
                        foreach (nint window in _alive.Keys.ToList()) DestroyWindow(window);
                        DestroyWindow(_control);
                        PostQuitMessage(0);
                        return 0;
                }
            }
            else if (_alive.TryGetValue(hwnd, out var window) && Handle(window, hwnd, message, w, l) is { } result) return result;
        }
        catch (Exception e) { Log.Write($"Window message 0x{message:X}: {e}"); } // Must not travel through native frames.
        return DefWindowProcW(hwnd, message, w, l);
    }

    nint? Handle(HostWindow window, nint hwnd, uint message, nint w, nint l)
    {
        switch (message)
        {
            case WM_MOUSEMOVE:
                if (!window.Tracking)
                {
                    var track = new TrackMouse { Size = Marshal.SizeOf<TrackMouse>(), Flags = TME_LEAVE, Hwnd = hwnd };
                    window.Tracking = TrackMouseEvent(ref track);
                }
                Send(window, PointerKind.Move, PointerButton.None, l);
                return 0;
            case WM_LBUTTONDOWN: return Press(window, hwnd, PointerButton.Left, l);
            case WM_RBUTTONDOWN: return Press(window, hwnd, PointerButton.Right, l);
            case WM_MBUTTONDOWN: return Press(window, hwnd, PointerButton.Middle, l);
            case WM_LBUTTONUP: return Release(window, PointerButton.Left, l);
            case WM_RBUTTONUP: return Release(window, PointerButton.Right, l);
            case WM_MBUTTONUP: return Release(window, PointerButton.Middle, l);
            case WM_CAPTURECHANGED: // Our own release clears Buttons first, so this is someone else taking over.
                if (window.Buttons != 0) app.SendPointer(window.Display.Id, PointerKind.Cancel, PointerButton.None, window.Position);
                window.Buttons = 0;
                return 0;
            case WM_MOUSELEAVE:
                window.Tracking = false;
                app.SendPointer(window.Display.Id, PointerKind.Leave, PointerButton.None, window.Position);
                return 0;
            case WM_SETCURSOR when (l & 0xFFFF) == HTCLIENT:
                SetCursor(LoadCursorW(0, app.PointerShape switch { Pointer.Hand => 32649, Pointer.Cross => 32515, Pointer.Move => 32646, _ => 32512 }));
                return 1;
            case WM_MOUSEACTIVATE when app.IsAttached: return MA_NOACTIVATE;
            case WM_ERASEBKGND: return 1;
            case WM_PAINT: ValidateRect(hwnd, 0); return 0;
            case WM_SIZE or WM_MOVE when !app.IsAttached: Measure(window); return 0;
            case WM_DPICHANGED when !app.IsAttached:
                window.Display = window.Display with { DpiScale = (w & 0xFFFF) / 96f };
                var r = Marshal.PtrToStructure<Rect>(l);
                SetWindowPos(hwnd, 0, r.Left, r.Top, r.Width, r.Height, SWP_NOZORDER | SWP_NOACTIVATE);
                Measure(window);
                return 0;
            case WM_CLOSE: app.Quit(); return 0;
            case WM_DESTROY:
                RevokeDragDrop(hwnd);
                return 0;
            case WM_NCDESTROY:
                _alive.Remove(hwnd);
                if (window.Hwnd != hwnd) return null;
                (window.Hwnd, window.Tracking, window.Buttons) = (0, false, 0);
                if (_stopping || _active.GetValueOrDefault(window.Display.Id) != window) return null;
                // Explorer went away and took the window along. TaskbarCreated usually announces its return; the timer covers the rest.
                Log.Write($"{window.Display.Name}: window was destroyed from outside");
                Publish();
                SetTimer(_control, 1, 500, 0);
                return null;
        }
        return null;
    }

    nint Press(HostWindow window, nint hwnd, PointerButton button, nint l)
    {
        if (window.Buttons == 0)
        {
            SetCapture(hwnd);
            if (app.IsAttached) app.PostToMain(ActivateDesktop);
        }
        window.Buttons |= 1 << (int)button;
        Send(window, PointerKind.Down, button, l);
        return 0;
    }

    nint Release(HostWindow window, PointerButton button, nint l)
    {
        Send(window, PointerKind.Up, button, l);
        window.Buttons &= ~(1 << (int)button);
        if (window.Buttons == 0) ReleaseCapture();
        return 0;
    }

    void Send(HostWindow window, PointerKind kind, PointerButton button, nint l)
    {
        window.Position = new((short)(l & 0xFFFF), (short)(l >> 16 & 0xFFFF)); // Signed: negative during a press outside the window.
        app.SendPointer(window.Display.Id, kind, button, window.Position);
    }
}

/// <summary>
/// A hidden top-level window on the main thread. Broadcasts reach only top-level windows, and this one, unlike the
/// wallpaper windows, survives an Explorer restart.
/// </summary>
sealed class BroadcastListener : System.Windows.Forms.NativeWindow
{
    readonly uint _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    readonly Action _changed;

    public BroadcastListener(Action changed)
    {
        _changed = changed;
        CreateHandle(new System.Windows.Forms.CreateParams { Caption = "Singularity broadcasts", Style = unchecked((int)WS_POPUP) });
    }

    protected override void WndProc(ref System.Windows.Forms.Message m)
    {
        // Display changes cover connecting, removing, rearranging and new modes; setting changes include the work area.
        if ((uint)m.Msg == _taskbarCreated) { Log.Write("TaskbarCreated"); _changed(); }
        else if ((uint)m.Msg is WM_DISPLAYCHANGE or WM_SETTINGCHANGE or WM_DPICHANGED) _changed();
        base.WndProc(ref m);
    }
}
