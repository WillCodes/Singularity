using System.Drawing;
using System.Windows.Forms;
using Singularity.Desktop;
using static Singularity.Interface.Win32;

namespace Singularity.Interface;

/// <summary>
/// The settings window beside the tray: icons only, no text but tooltips. Dragging an empty area moves it, dragging an edge or corner
/// scales it, double-clicking an empty area puts it back. Built anew each time it opens. Main thread.
/// </summary>
sealed class Flyout : Form
{
    // Units at 100% scaling.
    const float Wide = 340, Inset = 10, Button = 40, Row = 38, Wheel = 168, Tiles = 92, Gap = 8, Distance = 10, Border = 7, Threshold = 4;
    const float Darkest = 0.1f, Smallest = 0.7f, Largest = 2;

    readonly App _app;
    readonly IconButton _pause, _rotation, _hidden, _toolbar, _startUp, _color, _quit, _reset, _random;
    readonly Slider _fps, _lifespan, _mouse, _diskSpeed, _haze, _chaos, _brightness;
    readonly ColorWheel _wheel;
    readonly List<(DisplayInfo Display, DisplayTile Tile)> _tiles = [];
    readonly List<float> _dividers = [];
    readonly TipWindow _tip = new();
    readonly System.Windows.Forms.Timer _tipDelay = new() { Interval = 450 }, _raise = new() { Interval = 250 };
    FlatControl? _hovered;
    StartUp.State _startState = StartUp.Read();
    Hsv _light;
    bool _colorOpen, _closing, _offScreen;

    /// <summary>Pixels per unit: the DPI scale times the user's scale, or less if the display is too small for that.</summary>
    float _u = 1;
    float _scale = 1;
    (float U, bool ColorOpen) _arranged;
    IReadOnlyList<DisplayInfo> _displays = [];
    DisplayInfo _display = null!;
    Point _click;
    /// <summary>Where the user put it; null for the place beside the taskbar.</summary>
    Anchor? _at;
    /// <summary>A press that moves the flyout, or scales it if it began at an edge (-1 left or top, 1 right or bottom). Hold is the pressed point in units.</summary>
    sealed record Drag(Point Start, Rectangle Bounds, float U, PointF Hold, int EdgeX, int EdgeY);
    Drag? _drag;
    bool _dragged;

    /// <summary>The focus ring appears once the keyboard is used, and goes with the next click.</summary>
    public bool KeyboardUsed;
    /// <summary>The tray icon follows the pause button.</summary>
    public Action? StateChanged;

    public Flyout(App app)
    {
        _app = app;
        _light = Hsv.From(app.Settings.Current.LightColor);
        (FormBorderStyle, ShowInTaskbar, StartPosition, AutoScaleMode, TopMost, BackColor, KeyPreview, Text) =
            (FormBorderStyle.None, false, FormStartPosition.Manual, AutoScaleMode.None, true, Look.Ink, true, "Singularity");
        Opacity = 0.97;
        AccessibleDescription = "Ctrl with the arrow keys moves this window, Shift with the arrow keys resizes it, Ctrl+Home puts it back.";
        DoubleBuffered = true;

        Settings S() => app.Settings.Current;
        void Set(Func<Settings, Settings> change) => app.Settings.Update(change);
        static Action<Graphics, RectangleF, Color> Glyph(string glyph) => (g, r, c) => Icons.Draw(g, glyph, r, c);

        Action<Graphics, RectangleF, Color> Lines(Vector2[][] lines) => (g, r, c) => Icons.Draw(g, lines, r, c, 1.5f * _u);

        _pause = new("Pause", (g, r, c) => Icons.Draw(g, app.Paused ? Icons.Play : Icons.Pause, r, c), () => { app.Paused = !app.Paused; StateChanged?.Invoke(); }, () => app.Paused, () => app.Paused ? "Resume" : "Pause");
        _rotation = Switch("Object rotation", Glyph(Icons.Rotate), () => S().ObjectRotation, on => Set(s => s with { ObjectRotation = on }));
        _hidden = Switch("Pause when the desktop is not visible", Glyph(Icons.Hidden), () => S().PauseWhenHidden, on => Set(s => s with { PauseWhenHidden = on }));
        _toolbar = Switch("Show toolbar", Lines(Icons.Toolbar), () => S().ShowToolbar, on =>
        {
            if (!on) app.Tools.Active = Tool.Hand; // Nothing else could end drawing or hole placement.
            Set(s => s with { ShowToolbar = on });
        });
        _startUp = new("Start with Windows", Lines(Icons.StartUp), ToggleStartUp, () => _startState == StartUp.State.On, () => _startState switch
        {
            StartUp.State.On => "Start with Windows: on",
            StartUp.State.Off => "Start with Windows: off",
            _ => "Start with Windows: switched off in Task Manager",
        });
        _color = new("Light colour", DrawSwatch, () => { _colorOpen = !_colorOpen; Arrange(); }, () => _colorOpen);
        _quit = new("Quit", Glyph(Icons.Quit), Quit);

        _fps = new("Frame rate", Glyph(Icons.Speed), () => [.. Divisors().Select(FpsPosition)], () => FpsPosition(FrameRate.Divisor(S().Fps, app.MaxRefreshHz)),
            i => Set(s => s with { Fps = (int)Math.Round(app.MaxRefreshHz / Divisors()[i]) }), () => $"{FrameRate.Snap(S().Fps, app.MaxRefreshHz):0} FPS");
        _lifespan = new("Object lifespan", Glyph(Icons.Lifespan), () => LifespanStops, () => LifespanPosition(S().LifespanSeconds), i => Set(s => s with { LifespanSeconds = Lifespans[i] }), () => Duration(S().LifespanSeconds));
        _mouse = new("Mouse effect", Glyph(Icons.Mouse), () => Even(21), () => S().MouseEffect, i => Set(s => s with { MouseEffect = i / 20f }), () => S().MouseEffect == 0 ? "off" : $"{S().MouseEffect * 100:0}%");
        _diskSpeed = new("Disk speed", Lines(Icons.DiskSpeed), () => Even(29), () => (S().DiskSpeed - 1) / 7, i => Set(s => s with { DiskSpeed = 1 + i / 4f }), () => $"{S().DiskSpeed:0.##}x");
        _haze = new("Haze", Lines(Icons.Haze), () => Even(21), () => S().Haze, i => Set(s => s with { Haze = i / 20f }), () => S().Haze == 0 ? "off" : $"{S().Haze * 100:0}%");
        _chaos = new("Chaos", Lines(Icons.Chaos), () => Even(41), () => S().Chaos / 2, i => Set(s => s with { Chaos = i / 20f }), () => S().Chaos == 0 ? "off" : $"{S().Chaos * 100:0}%");

        _wheel = new(() => _light, SetLight);
        _brightness = new("Brightness", Glyph(Icons.Brightness), () => Even(46), () => (_light.V - Darkest) / (1 - Darkest), i => SetLight(_light with { V = Darkest + (1 - Darkest) * i / 45 }), () => $"{_light.V * 100:0}%", DrawBrightness);
        _reset = new("Default light colour", Glyph(Icons.Reset), () => { _light = Hsv.From(Settings.DefaultLightColor); Set(s => s with { LightColor = Settings.DefaultLightColor }); });
        _random = Switch("Random light colour at every start", Glyph(Icons.Shuffle), () => S().RandomLightColor, on => Set(s => s with { RandomLightColor = on }));

        Controls.AddRange([_pause, _rotation, _hidden, _toolbar, _color, _startUp, _quit, _fps, _lifespan, _mouse, _diskSpeed, _haze, _chaos]);
        foreach (var display in app.Displays)
        {
            var tile = new DisplayTile(display.Name, () => Set(s => s.WithDisplay(display.Id, !s.IsEnabled(display.Id))), () => S().IsEnabled(display.Id));
            _tiles.Add((display, tile));
            Controls.Add(tile);
        }
        Controls.AddRange([_wheel, _reset, _random, _brightness]);
        for (int i = 0; i < Controls.Count; i++) Controls[i].TabIndex = i;

        _tipDelay.Tick += (_, _) => { _tipDelay.Stop(); if (_hovered is { } c) ShowTip(c); };
        _raise.Tick += (_, _) => StayOnTop();
        app.DisplaysChanged += Close;

        static IconButton Switch(string name, Action<Graphics, RectangleF, Color> icon, Func<bool> get, Action<bool> set) => new(name, icon, () => set(!get()), get, () => $"{name}: {(get() ? "on" : "off")}");
    }

    // ----- Values

    void Quit() { Close(); _app.Quit(); }

    void ToggleStartUp()
    {
        bool on = _startState == StartUp.State.Off;
        StartUp.Write(on);
        _app.Settings.Update(s => s with { StartWithWindows = on });
        _startState = StartUp.Read();
    }

    void SetLight(Hsv light)
    {
        _light = light; // Kept, because a grey or dark RGB value has lost its hue.
        _app.Settings.Update(s => s with { LightColor = light.ToRgb() });
    }

    static float[] Even(int count) => [.. Enumerable.Range(0, count).Select(i => count == 1 ? 0 : i / (count - 1f))];

    /// <summary>The rates that pace evenly are whole fractions of the fastest display's; largest divisor, so slowest rate, first.</summary>
    int[] Divisors() => [.. Enumerable.Range(1, FrameRate.Divisor(1, _app.MaxRefreshHz)).Reverse()];
    /// <summary>Spaced by the logarithm of the rate, so that halving it is the same distance everywhere. Evenly spaced stops would squeeze the highest rates into the last few pixels.</summary>
    float FpsPosition(int divisor) => FrameRate.Divisor(1, _app.MaxRefreshHz) is > 1 and var slowest ? 1 - MathF.Log(divisor) / MathF.Log(slowest) : 0;

    static readonly int[] Lifespans = [10, 12, 15, 20, 25, 30, 35, 40, 50, 60, 75, 90, 105, 120, 150, 180, 210, 240, 300, 360, 420, 480, 540, 600, 720, 840, 900, 1080, 1200, 1500, 1800, 2100, 2400, 2700, 3000, 3600];
    static readonly float[] LifespanStops = [.. Lifespans.Select(s => LifespanPosition(s))];
    static float LifespanPosition(float seconds) => MathF.Log(seconds / 10) / MathF.Log(360);
    static string Duration(float seconds)
    {
        int s = (int)MathF.Round(seconds);
        return s < 60 ? $"{s} s" : s % 60 == 0 ? $"{s / 60} min" : $"{s / 60} min {s % 60} s";
    }

    // ----- Opening and layout

    /// <param name="click">On the tray icon, in screen coordinates.</param>
    public void Open(Point click)
    {
        var displays = DisplayCatalog.Read();
        if (displays.Count == 0) return;
        Place(displays, click, _app.Settings.Current.FlyoutPlace, _app.Settings.Current.FlyoutScale);
        Show();
        Activate();
        StayOnTop();
        _raise.Start();
    }

    void Place(IReadOnlyList<DisplayInfo> displays, Point click, FlyoutPlace? place, float scale)
    {
        (_displays, _click, _scale) = (displays, click, scale);
        var saved = place is null ? null : displays.FirstOrDefault(d => d.Id == place.DisplayId);
        (_display, _at) = (saved ?? DisplayAt(click), saved is null ? null : place!.At);
        CreateHandle();
        RoundCorners(Handle, 2);
        Arrange();
    }

    static Rectangle Area(DisplayInfo d) => new(d.Bounds.X, d.Bounds.Y, d.Bounds.Width, d.Bounds.Height);
    static Rectangle WorkArea(DisplayInfo d) => new(d.Bounds.X + (int)d.WorkArea.X, d.Bounds.Y + (int)d.WorkArea.Y, (int)d.WorkArea.Width, (int)d.WorkArea.Height);
    /// <summary>The display at a point, or the nearest one.</summary>
    DisplayInfo DisplayAt(Point p) => _displays.MinBy(d => Taskbar.Into(Area(d), p, new(1, 1)) is var q ? Math.Abs(q.X - p.X) + Math.Abs(q.Y - p.Y) : 0)!;

    const float ColorUnits = Wheel + Row + 2 * Gap;
    float Units() => Inset + Button + Gap + (_colorOpen ? ColorUnits : 0) + 6 * Row + 2 * Gap + Tiles + Inset;
    Size Measure(float u) => new((int)MathF.Round(Wide * u), (int)MathF.Round(Units() * u));

    /// <summary>Applies the place, the scale and the colour section to the window and its content.</summary>
    void Arrange()
    {
        HideTip();
        var area = Area(_display);
        var bar = Taskbar.On(area, [.. _displays.Select(Area)]);
        int gap = (int)(Distance * _display.DpiScale);
        var room = _at is null ? Rectangle.Inflate(WorkArea(_display), -gap, -gap).Size : area.Size;
        if (_at is null && bar is { } b)
        {
            if (b.Width >= b.Height) room.Height = Math.Min(room.Height, area.Height - b.Height - 2 * gap);
            else room.Width = Math.Min(room.Width, area.Width - b.Width - 2 * gap);
        }
        float u = Math.Min(_display.DpiScale * _scale, Math.Min(room.Height / Units(), room.Width / Wide));
        var size = Measure(u);
        Bounds = _at is { } at ? new(Corner(at, area, size, u), size) : Taskbar.Beside(bar, area, WorkArea(_display), size, _click, gap);
        if ((u, _colorOpen) == _arranged) return; // Only moved.
        _arranged = (_u = u, _colorOpen);
        ArrangeContent();
    }

    /// <summary>
    /// The place counts without the colour section, which opens away from the nearer edge: upwards in the lower half of the display,
    /// where it would otherwise push the flyout over the taskbar.
    /// </summary>
    Point Corner(Anchor at, Rectangle area, Size size, float u)
    {
        int extra = Extra(u);
        float y = at.Y * (area.Height - size.Height + extra);
        if (InLowerHalf(y, area, size.Height - extra)) y -= extra;
        return Taskbar.Into(area, new(area.X + (int)MathF.Round(at.X * (area.Width - size.Width)), area.Y + (int)MathF.Round(y)), size);
    }
    int Extra(float u) => _colorOpen ? (int)MathF.Round(ColorUnits * u) : 0;
    static bool InLowerHalf(float y, Rectangle area, int height) => y + height / 2f > area.Height / 2f;

    void ArrangeContent()
    {
        SuspendLayout();
        _dividers.Clear();
        float y = Inset, x = Inset;
        foreach (var button in new[] { _pause, _rotation, _hidden, _toolbar, _color }) { Put(button, x, y, Button, Button); x += Button + 4; }
        Put(_startUp, Wide - Inset - 2 * Button - 4, y, Button, Button);
        Put(_quit, Wide - Inset - Button, y, Button, Button);
        y += Button + Gap;
        foreach (var control in new Control[] { _wheel, _brightness, _reset, _random }) control.Visible = _colorOpen;
        if (_colorOpen)
        {
            _dividers.Add(y - Gap / 2);
            Put(_wheel, (Wide - Wheel) / 2, y + Gap / 2, Wheel, Wheel);
            Put(_reset, Wide - Inset - Button, y + Gap / 2, Button, Button);
            Put(_random, Wide - Inset - Button, y + Gap / 2 + Button + 4, Button, Button);
            y += Wheel + Gap;
            Put(_brightness, Inset, y, Wide - 2 * Inset, Row);
            y += Row + Gap;
        }
        _dividers.Add(y - Gap / 2);
        foreach (var slider in new[] { _fps, _lifespan, _mouse, _diskSpeed, _haze, _chaos }) { Put(slider, Inset, y, Wide - 2 * Inset, Row); y += Row; }
        _dividers.Add(y + Gap / 2);
        PutTiles(y + Gap);
        ResumeLayout();
        Invalidate(true);
    }

    void Put(FlatControl control, float x, float y, float width, float height)
    {
        control.U = _u;
        control.SetBounds((int)MathF.Round(x * _u), (int)MathF.Round(y * _u), (int)MathF.Round(width * _u), (int)MathF.Round(height * _u));
    }

    /// <summary>The displays in their real arrangement, as large as fits.</summary>
    void PutTiles(float y)
    {
        if (_tiles.Count == 0) return;
        float left = _tiles.Min(t => t.Display.Bounds.X), top = _tiles.Min(t => t.Display.Bounds.Y);
        float width = _tiles.Max(t => t.Display.Bounds.X + t.Display.Bounds.Width) - left, height = _tiles.Max(t => t.Display.Bounds.Y + t.Display.Bounds.Height) - top;
        float scale = Math.Min((Wide - 4 * Inset) / width, (Tiles - Gap) / height), x0 = (Wide - width * scale) / 2, y0 = y + (Tiles - height * scale) / 2;
        foreach (var (display, tile) in _tiles)
        {
            var b = display.Bounds;
            Put(tile, x0 + (b.X - left) * scale, y0 + (b.Y - top) * scale, b.Width * scale, b.Height * scale);
        }
    }

    // ----- Moving and resizing

    /// <summary>The edge or corner at a point of the window: -1 left or top, 1 right or bottom, 0 neither. Corners reach a little further.</summary>
    (int X, int Y) EdgeAt(Point p)
    {
        float border = Border * _u;
        int x = Side(p.X, Width, border), y = Side(p.Y, Height, border);
        if (x != 0 && y == 0) y = Side(p.Y, Height, 2.5f * border);
        else if (y != 0 && x == 0) x = Side(p.X, Width, 2.5f * border);
        return (x, y);
        static int Side(int at, int length, float border) => at < border ? -1 : at >= length - border ? 1 : 0;
    }

    /// <summary>The left button went down where there is nothing to click: on the window itself or on an empty part of a control.</summary>
    public void Press(Point screen, bool again)
    {
        OnMouseUsed();
        if (again) { PutBack(); return; }
        var (x, y) = EdgeAt(new(screen.X - Left, screen.Y - Top));
        _drag = new(screen, Bounds, _u, new((screen.X - Left) / _u, (screen.Y - Top) / _u), x, y);
        _dragged = false;
        Capture = true;
    }

    void DragTo(Point screen)
    {
        if (_drag is not { } d) return;
        int dx = screen.X - d.Start.X, dy = screen.Y - d.Start.Y;
        if (!_dragged && Math.Max(Math.Abs(dx), Math.Abs(dy)) < Threshold * _display.DpiScale) return;
        _dragged = true;
        if (d.EdgeX != 0 || d.EdgeY != 0)
        {
            float byWidth = 1 + d.EdgeX * dx / (float)d.Bounds.Width, byHeight = 1 + d.EdgeY * dy / (float)d.Bounds.Height;
            ScaleTo(d.Bounds, d.U * (d.EdgeX == 0 ? byHeight : d.EdgeY == 0 ? byWidth : Math.Max(byWidth, byHeight)), d.EdgeX, d.EdgeY);
            return;
        }
        _display = DisplayAt(screen);
        float u = Fit(_display.DpiScale * _scale); // Another display can have another scale; the pointer keeps its place in the window.
        MoveTo(new((int)MathF.Round(screen.X - d.Hold.X * u), (int)MathF.Round(screen.Y - d.Hold.Y * u)), Measure(u));
    }

    void EndDrag()
    {
        if (_drag is null) return;
        _drag = null;
        if (_dragged) Remember();
    }

    float Fit(float u) => Math.Min(u, Math.Min(_display.Bounds.Height / Units(), _display.Bounds.Width / Wide));

    void MoveTo(Point corner, Size size)
    {
        var area = Area(_display);
        corner = Taskbar.Into(area, corner, size);
        int extra = Extra(size.Width / Wide), y = corner.Y - area.Y, closed = size.Height - extra;
        if (InLowerHalf(y + extra, area, closed)) y += extra; // The reverse of Corner.
        _at = new(Share(corner.X - area.X, area.Width - size.Width), Share(y, area.Height - closed));
        Arrange();
        static float Share(int part, int all) => all > 0 ? Math.Clamp(part / (float)all, 0, 1) : 0;
    }

    /// <summary>Scales everything. The side opposite the dragged one stays; in a direction that is not dragged it grows into the room there is.</summary>
    void ScaleTo(Rectangle from, float u, int edgeX, int edgeY)
    {
        var area = Area(_display);
        _scale = Math.Clamp(Fit(u) / _display.DpiScale, Smallest, Largest);
        var size = Measure(Fit(_display.DpiScale * _scale));
        MoveTo(new(from.X + (int)MathF.Round((from.Width - size.Width) * Still(edgeX, from.X - area.X, area.Width - from.Width)),
            from.Y + (int)MathF.Round((from.Height - size.Height) * Still(edgeY, from.Y - area.Y, area.Height - from.Height))), size);
        static float Still(int edge, int before, int room) => edge < 0 ? 1 : edge > 0 || room <= 0 ? 0 : before / (float)room;
    }

    void PutBack()
    {
        (_drag, _at, _scale, _display) = (null, null, 1, DisplayAt(_click));
        Arrange();
        _app.Settings.Update(s => s with { FlyoutPlace = null, FlyoutScale = 1 });
    }

    void Remember() => _app.Settings.Update(s => s with { FlyoutPlace = _at is { } at ? new(_display.Id, at) : null, FlyoutScale = _scale });

    /// <summary>Ctrl moves, Shift resizes.</summary>
    bool MoveByKey(Keys key)
    {
        const int Step = 16;
        if (key == (Keys.Control | Keys.Home)) { PutBack(); return true; }
        var (x, y) = (key & Keys.KeyCode) switch { Keys.Left => (-1, 0), Keys.Right => (1, 0), Keys.Up => (0, -1), Keys.Down => (0, 1), _ => (0, 0) };
        if ((x, y) == (0, 0)) return false;
        int step = (int)MathF.Round(Step * _display.DpiScale);
        switch (key & Keys.Modifiers)
        {
            case Keys.Control: MoveTo(new(Left + x * step, Top + y * step), Size); break;
            case Keys.Shift: ScaleTo(Bounds, _u + (x - y) * 0.05f * _display.DpiScale, 0, 0); break;
            default: return false;
        }
        Remember();
        return true;
    }

    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) Press(PointToScreen(e.Location), e.Clicks > 1); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); if (e.Button == MouseButtons.Left) EndDrag(); }
    protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); if (!Capture) EndDrag(); }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag is not null) { DragTo(PointToScreen(e.Location)); return; }
        var (x, y) = EdgeAt(e.Location);
        Cursor = (x * y, x, y) switch { (1, _, _) => Cursors.SizeNWSE, (-1, _, _) => Cursors.SizeNESW, (_, not 0, _) => Cursors.SizeWE, (_, _, not 0) => Cursors.SizeNS, _ => Cursors.Default };
    }

    /// <summary>A taskbar that slides in puts itself in front.</summary>
    void StayOnTop()
    {
        for (nint above = Native.GetWindow(Handle, GW_HWNDPREV); above != 0; above = Native.GetWindow(above, GW_HWNDPREV))
        {
            if (!Taskbar.Is(ClassName(above))) continue;
            Native.SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | Native.SWP_NOACTIVATE);
            return;
        }
    }

    // ----- Behaviour

    protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= (int)WS_EX_TOOLWINDOW; return p; } }
    /// <summary>The layout already used the DPI of the display it opens on.</summary>
    protected override void OnDpiChanged(DpiChangedEventArgs e) => e.Cancel = true;
    protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); if (!_closing) Close(); }
    protected override void OnFormClosing(FormClosingEventArgs e) { _closing = true; base.OnFormClosing(e); } // Closing takes the focus away, too.
    protected override bool ProcessDialogKey(Keys key)
    {
        if (key == Keys.Escape) { Close(); return true; }
        if (MoveByKey(key)) return true;
        if (!KeyboardUsed && (key & Keys.KeyCode) is Keys.Tab or Keys.Left or Keys.Right or Keys.Up or Keys.Down)
        {
            KeyboardUsed = true;
            Invalidate(true);
        }
        return base.ProcessDialogKey(key);
    }

    public void OnMouseUsed() { if (KeyboardUsed) { KeyboardUsed = false; Invalidate(true); } }
    public void OnControlChanged(FlatControl control)
    {
        Invalidate(true); // Values depend on each other: the fastest display sets the end of the frame rate slider.
        if (control == _hovered && _tip.Visible || control is Slider) ShowTip(control);
    }
    public void OnFocusMoved(FlatControl control) { if (KeyboardUsed) ShowTip(control); }
    public void Hover(FlatControl control)
    {
        _hovered = control;
        if (_tip.Visible) ShowTip(control); else _tipDelay.Start();
    }
    public void Unhover(FlatControl control)
    {
        if (_hovered != control) return;
        _hovered = null;
        HideTip();
    }

    void ShowTip(FlatControl control)
    {
        if (!Visible || !control.Visible) return;
        var anchor = control.RectangleToScreen(control.TipAnchor());
        _tip.Show(this, control.Tip(), anchor, Area(_display), _display.DpiScale);
    }
    void HideTip() { _tipDelay.Stop(); _tip.Hide(); }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _app.DisplaysChanged -= Close;
            _tipDelay.Dispose();
            _raise.Dispose();
            _tip.Dispose();
        }
        base.Dispose(disposing);
    }

    // ----- Drawing

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Look.Ink);
        using var pen = new Pen(Look.White(0.12f), Math.Max(1, MathF.Round(_u)));
        foreach (float y in _dividers) e.Graphics.DrawLine(pen, 2 * Inset * _u, MathF.Round(y * _u), Width - 2 * Inset * _u, MathF.Round(y * _u));
    }

    void DrawSwatch(Graphics g, RectangleF r, Color c)
    {
        var center = new PointF(r.X + r.Width / 2, r.Y + r.Height / 2);
        Look.Disc(g, center, 8 * _u, ToColor(_light));
        Look.Ring(g, center, 8 * _u, c, 1.5f * _u);
    }

    void DrawBrightness(Graphics g, RectangleF r)
    {
        using var path = Look.Rounded(r, r.Height / 2);
        using var brush = new System.Drawing.Drawing2D.LinearGradientBrush(RectangleF.Inflate(r, 1, 1), ToColor(_light with { V = Darkest }), ToColor(_light with { V = 1 }), 0f);
        g.FillPath(brush, path);
        Look.Outline(g, r, r.Height / 2, Look.White(0.3f), Math.Max(1, 0.8f * _u));
    }

    static Color ToColor(Hsv c) => c.ToRgb() is var rgb ? Color.FromArgb((int)(rgb.R * 255), (int)(rgb.G * 255), (int)(rgb.B * 255)) : default;

    // ----- Checking

    /// <summary>Draws the flyout and its tooltip to PNG files. It is shown for that, but far outside every display and without taking the focus.</summary>
    public static void SaveImages(App app, string folder)
    {
        Directory.CreateDirectory(folder);
        foreach (var (dpi, scale) in new[] { (1, 0.7f), (1f, 1f), (1, 1.6f), (2, 1) })
        {
            foreach (bool color in new[] { false, true })
            {
                using var flyout = new Flyout(app) { _colorOpen = color, KeyboardUsed = color, _offScreen = true };
                flyout.Place([new("check", "check", new(-22000, -22000, 1920, 1440), new(0, 0, 1920, 1440), dpi, 60)], new(-20000, -20000), null, scale);
                flyout.Visible = true;
                string name = $"{dpi:0}x{scale:0.0}";
                using var image = new Bitmap(flyout.Width, flyout.Height);
                flyout.DrawToBitmap(image, new(default, flyout.Size));
                image.Save(Path.Combine(folder, $"flyout-{name}{(color ? "-colour" : "")}.png"));
                flyout.ShowTip(flyout._diskSpeed);
                using var tip = new Bitmap(flyout._tip.Width, flyout._tip.Height);
                flyout._tip.DrawToBitmap(tip, new(default, tip.Size));
                tip.Save(Path.Combine(folder, $"tip-{name}.png"));
            }
        }
        foreach (int size in new[] { 16, 20, 24, 32, 40 })
            foreach (bool light in new[] { false, true })
                foreach (bool paused in new[] { false, true })
                {
                    using var icon = Tray.Render(size, paused, light);
                    icon.Save(Path.Combine(folder, $"tray-{size}{(light ? "-light" : "")}{(paused ? "-paused" : "")}.png"));
                }
        Log.Write($"Interface images saved to {folder}");
    }

    protected override bool ShowWithoutActivation => _offScreen;
}

/// <summary>The flyout's tooltip. Clicks pass through it.</summary>
sealed class TipWindow : Form
{
    string _text = "";
    float _u = 1;

    public TipWindow()
    {
        (FormBorderStyle, ShowInTaskbar, StartPosition, AutoScaleMode, BackColor) = (FormBorderStyle.None, false, FormStartPosition.Manual, AutoScaleMode.None, Color.FromArgb(28, 28, 31));
        DoubleBuffered = true;
        Opacity = 0.97;
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= (int)(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOPMOST); return p; } }
    protected override void OnDpiChanged(DpiChangedEventArgs e) => e.Cancel = true;

    Font TextFont() => new("Segoe UI", 12.5f * _u, GraphicsUnit.Pixel);

    /// <summary>Above the anchor, or below it where there is no room.</summary>
    public void Show(Form owner, string text, Rectangle anchor, Rectangle area, float dpi)
    {
        (_text, _u) = (text, dpi);
        Size size;
        using (var font = TextFont()) size = TextRenderer.MeasureText(text, font, Size.Empty, TextFormatFlags.NoPadding) + new Size((int)(18 * dpi), (int)(10 * dpi));
        int gap = (int)(4 * dpi), y = anchor.Y - gap - size.Height;
        SetBounds(Math.Clamp(anchor.X + (anchor.Width - size.Width) / 2, area.X, Math.Max(area.X, area.Right - size.Width)), y < area.Y ? anchor.Bottom + gap : y, size.Width, size.Height);
        if (!Visible)
        {
            RoundCorners(Handle, 3);
            Show(owner);
        }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        using var font = TextFont();
        TextRenderer.DrawText(e.Graphics, _text, font, ClientRectangle, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }
}
