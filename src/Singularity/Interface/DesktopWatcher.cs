using System.Diagnostics;
using System.Text;
using Singularity.Desktop;
using static Singularity.Interface.Win32;
using Rect = Singularity.Desktop.Native.Rect;

namespace Singularity.Interface;

/// <summary>
/// Works out for every display whether any part of its desktop shows between the windows, and tells app.SetVisible. Driven by window
/// events, with a rare check in case one was missed. When in doubt a window does not count as covering: drawing an unseen wallpaper only
/// costs power, freezing a visible one is a fault. Main thread.
/// </summary>
sealed class DesktopWatcher : IDisposable
{
    const int Settle = 50, Spacing = 300, Fallback = 5000; // Milliseconds.
    const uint Foreground = 3, MoveSizeEnd = 0xB, MinimizeStart = 0x16, MinimizeEnd = 0x17, Destroyed = 0x8001, Reordered = 0x8004, Moved = 0x800B, Cloaked = 0x8017, Uncloaked = 0x8018;
    /// <summary>Gaps up to this width (at 100% scaling) beside a window count as covered: rounded corners, shadows, tiling gaps.</summary>
    const float Tolerance = 12;

    readonly App _app;
    readonly WinEventProc _proc; // Kept so that the delegate outlives the hooks.
    readonly EnumProc _visit;
    readonly List<nint> _hooks = [];
    readonly System.Windows.Forms.Timer _timer = new(), _pause = new() { Interval = Spacing }, _fallback = new() { Interval = Fallback };
    readonly nint _desktop = GetDesktopWindow();
    readonly List<(nint Hwnd, Rect Bounds)> _covering = [];
    nint _movedHook;
    (nint Window, Rect Bounds) _front;
    long _last;
    bool _away, _again;

    // For the log only.
    readonly long _started = Stopwatch.GetTimestamp();
    int _events, _evaluations;
    long _spent;
    string _verdict = "";

    public DesktopWatcher(App app)
    {
        (_app, _proc, _visit) = (app, OnEvent, Visit);
        foreach (var (min, max) in new[] { (Foreground, Foreground), (MoveSizeEnd, MoveSizeEnd), (MinimizeStart, MinimizeEnd), (Destroyed, Reordered), (Cloaked, Uncloaked) }) _hooks.Add(Hook(min, max, 0));
        _pause.Tick += (_, _) => ListenForMoves();
        ListenForMoves();
        _timer.Tick += (_, _) => OnTimer();
        _fallback.Tick += (_, _) => Evaluate();
        _fallback.Start();
        Evaluate();
    }

    public void Dispose()
    {
        StopListening();
        foreach (nint hook in _hooks) UnhookWinEvent(hook);
        _timer.Dispose();
        _pause.Dispose();
        _fallback.Dispose();
        double seconds = Stopwatch.GetElapsedTime(_started).TotalSeconds, spent = Stopwatch.GetElapsedTime(0, _spent).TotalMilliseconds;
        Log.Write($"Visibility: {_events} window events, {_evaluations} evaluations, {spent:0.0} ms in {seconds:0} s");
    }

    /// <summary>Something else changed, such as the displays.</summary>
    public void Request()
    {
        _again = true; // Animations end after their event, so look once more afterwards.
        if (_timer.Enabled) return;
        _timer.Interval = Math.Max(Settle, Spacing - (int)Math.Min(Spacing, Stopwatch.GetElapsedTime(_last).TotalMilliseconds));
        _timer.Start();
    }

    /// <summary>The session is locked or the displays are off.</summary>
    public void SetAway(bool away) { _away = away; Evaluate(); }

    // ----- Events

    /// <summary>Delivered through this thread's message queue; our own windows are left out.</summary>
    nint Hook(uint min, uint max, uint process) => SetWinEventHook(min, max, 0, _proc, process, 0, 2);

    /// <summary>
    /// Every move of the mouse pointer is a "moved" event too, a thousand a second with some mice. So listen to the foreground program alone,
    /// and after each event look away for a moment, then compare its window with what it was. Other programs hardly move windows; the
    /// rare check covers them.
    /// </summary>
    void ListenForMoves()
    {
        _pause.Stop();
        StopListening();
        nint window = GetForegroundWindow();
        GetWindowThreadProcessId(window, out uint process);
        if (process != 0) _movedHook = Hook(Moved, Moved, process);
        GetWindowRect(window, out var bounds);
        if (!(window, bounds).Equals(_front)) { _front = (window, bounds); Request(); }
    }

    void StopListening()
    {
        if (_movedHook != 0) UnhookWinEvent(_movedHook);
        _movedHook = 0;
    }

    void OnEvent(nint hook, uint kind, nint hwnd, int obj, int child, uint thread, uint time)
    {
        _events++;
        if (kind == Foreground) ListenForMoves();
        if (kind == Moved) { StopListening(); _pause.Start(); }
        // The order of top-level windows is reported for their parent, everything else for the window itself.
        if (kind == Reordered ? hwnd == _desktop : obj == 0 && child == 0 && hwnd != 0 && (kind == Destroyed || Native.GetAncestor(hwnd, GA_ROOT) == hwnd)) Request();
    }

    void OnTimer()
    {
        _timer.Stop();
        bool again = _again;
        Evaluate();
        _again = false;
        if (!again) return;
        _timer.Interval = Spacing;
        _timer.Start();
    }

    // ----- Verdict

    void Evaluate()
    {
        long start = Stopwatch.GetTimestamp();
        var displays = _app.IsAttached ? _app.Displays : DisplayCatalog.Read();
        if (!_away)
        {
            _covering.Clear();
            EnumWindows(_visit, 0);
        }
        StringBuilder? log = _app.IsAttached ? null : new();
        foreach (var display in displays)
        {
            var open = _away ? default : Uncovered(display);
            bool visible = open is { Width: > 0, Height: > 0 };
            if (_app.IsAttached) _app.SetVisible(display.Id, visible);
            log?.Append($"{display.Name} {display.Bounds.Width}x{display.Bounds.Height}: {(visible ? $"visible within {Text(open)}" : _away ? "away" : "covered")}. ");
        }
        _last = Stopwatch.GetTimestamp();
        _spent += _last - start;
        _evaluations++;
        if (log is null) return;
        foreach (var (hwnd, bounds) in _covering) log.Append($"\n    {ClassName(hwnd)} {Text(bounds)}");
        if (log.ToString() is var verdict && verdict != _verdict) Log.Write($"Visibility: {_verdict = verdict}");

        static string Text(Rect r) => $"{r.Left},{r.Top} {r.Width}x{r.Height}";
    }

    /// <summary>The bounding box of what shows of the desktop inside the work area; empty if nothing does.</summary>
    Rect Uncovered(DisplayInfo display)
    {
        var (b, w) = (display.Bounds, display.WorkArea);
        int left = b.X + (int)w.X, top = b.Y + (int)w.Y, slack = (int)MathF.Ceiling(Tolerance * display.DpiScale);
        nint open = CreateRectRgn(left, top, left + (int)w.Width, top + (int)w.Height), window = CreateRectRgn(0, 0, 0, 0);
        foreach (var (_, r) in _covering)
        {
            SetRectRgn(window, r.Left - slack, r.Top - slack, r.Right + slack, r.Bottom + slack);
            if (CombineRgn(open, open, window, RGN_DIFF) == NULLREGION) break;
        }
        GetRgnBox(open, out var box);
        DeleteObject(open);
        DeleteObject(window);
        return box;
    }

    /// <summary>From the topmost window down to the desktop; collects those that hide what is below them. The cheap questions come first.</summary>
    unsafe bool Visit(nint hwnd, nint data)
    {
        if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
        uint style = (uint)GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
        if ((style & WS_EX_LAYERED) != 0)
        {
            if ((style & WS_EX_TRANSPARENT) != 0) return true;
            // Fails for windows with transparency per pixel, whose content cannot be known.
            if (!GetLayeredWindowAttributes(hwnd, out _, out byte alpha, out uint flags) || (flags & LWA_COLORKEY) != 0 || (flags & LWA_ALPHA) != 0 && alpha < 255) return true;
        }
        int cloaked = 0;
        if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, &cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
        GetWindowThreadProcessId(hwnd, out uint process);
        if (process == Environment.ProcessId) return true;

        Rect r;
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, &r, sizeof(Rect)) != 0 && !GetWindowRect(hwnd, out r)) return true;
        if (r.Width <= 0 || r.Height <= 0) return true;
        switch (ClassName(hwnd))
        {
            // With Win+D Windows may raise the desktop instead of minimising the windows. Nothing below it can hide it.
            case "Progman": return false;
            case "WorkerW": return Native.FindWindowExW(hwnd, 0, "SHELLDLL_DefView", null) == 0;
            case "Shell_TrayWnd" or "Shell_SecondaryTrayWnd": return true;
        }
        // Some programs cut their window to a shape. A box is fine, anything else is in doubt.
        int region = GetWindowRgnBox(hwnd, out var shape);
        if (region is NULLREGION or 3) return true;
        if (region == 2 && GetWindowRect(hwnd, out var full))
        {
            r = new() { Left = Math.Max(r.Left, full.Left + shape.Left), Top = Math.Max(r.Top, full.Top + shape.Top), Right = Math.Min(r.Right, full.Left + shape.Right), Bottom = Math.Min(r.Bottom, full.Top + shape.Bottom) };
            if (r.Width <= 0 || r.Height <= 0) return true;
        }
        _covering.Add((hwnd, r));
        return true;
    }
}
