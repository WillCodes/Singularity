using System.Windows.Forms;
using static Singularity.Interface.Win32;

namespace Singularity.Interface;

/// <summary>
/// Ctrl+Z and Ctrl+Y while drawing. The wallpaper never has the keyboard focus, so they are hotkeys of the whole system, but only
/// while the pen or eraser is chosen and the pointer is over the wallpaper or the desktop is the active window; any other program
/// keeps its own undo. They stay ours even when nothing is left to undo: Explorer would otherwise take back the last change to
/// the user's files. Main thread.
/// </summary>
sealed class UndoKeys : NativeWindow, IDisposable
{
    const uint WM_HOTKEY = 0x312, MOD_CONTROL = 2;
    const int Undo = 1, Redo = 2;

    readonly App _app;
    /// <summary>Runs only while a drawing tool is chosen.</summary>
    readonly System.Windows.Forms.Timer _look = new() { Interval = 100 };
    bool _held, _refused;

    public UndoKeys(App app)
    {
        _app = app;
        CreateHandle(new CreateParams { Caption = "Singularity undo keys", Style = unchecked((int)Desktop.Native.WS_POPUP) });
        _look.Tick += (_, _) => Look();
        app.Tools.Changed += OnTool;
    }

    void OnTool() => _app.PostToMain(Look);

    void Look()
    {
        if (Handle == 0) return;
        bool drawing = _app.Tools.Active is Tool.Pen or Tool.Eraser;
        if (_look.Enabled != drawing) _look.Enabled = drawing;
        bool wanted = drawing && (GetCursorPos(out var at) && IsOurs(WindowFromPoint(at)) || GetForegroundWindow() is var front && (IsOurs(front) || IsDesktop(front)));
        if (wanted == _held) return;
        _held = wanted;
        if (!wanted) { Release(); return; }
        bool both = RegisterHotKey(Handle, Undo, MOD_CONTROL, 'Z') & RegisterHotKey(Handle, Redo, MOD_CONTROL, 'Y');
        if (!both && !_refused) Log.Write("Undo keys: another program has reserved Ctrl+Z or Ctrl+Y");
        _refused = !both;
    }

    void Release() { UnregisterHotKey(Handle, Undo); UnregisterHotKey(Handle, Redo); }

    static bool IsOurs(nint window) => window != 0 && GetWindowThreadProcessId(window, out uint process) != 0 && process == Environment.ProcessId;
    static bool IsDesktop(nint window) => ClassName(window) is "Progman" || ClassName(window) is "WorkerW" && Desktop.Native.FindWindowExW(window, 0, "SHELLDLL_DefView", null) != 0;

    protected override void WndProc(ref Message m)
    {
        if ((uint)m.Msg == WM_HOTKEY) _app.Post(m.WParam == Undo ? Command.Undo : Command.Redo);
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        _app.Tools.Changed -= OnTool;
        _look.Dispose();
        Release();
        DestroyHandle();
    }
}
