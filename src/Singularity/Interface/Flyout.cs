using System.Drawing;
using System.Windows.Forms;
using Singularity.Desktop;
using static Singularity.Interface.Win32;

namespace Singularity.Interface;

/// <summary>The settings window beside the tray: icons only, no text but tooltips. Built anew each time it opens. Main thread.</summary>
sealed class Flyout : Form
{
    // Units at 100% scaling.
    const float Wide = 300, Inset = 10, Button = 40, Row = 38, Wheel = 168, Tiles = 92, Gap = 8, Distance = 12;
    const float Darkest = 0.1f;

    readonly App _app;
    readonly IconButton _pause, _rotation, _hidden, _startUp, _color, _quit, _reset;
    readonly Slider _fps, _lifespan, _mouse, _brightness;
    readonly ColorWheel _wheel;
    readonly List<(DisplayInfo Display, DisplayTile Tile)> _tiles = [];
    readonly List<float> _dividers = [];
    readonly TipWindow _tip = new();
    readonly System.Windows.Forms.Timer _tipDelay = new() { Interval = 450 };
    FlatControl? _hovered;
    StartUp.State _startState = StartUp.Read();
    Hsv _light;
    bool _colorOpen, _closing;
    float _u = 1, _dpi = 1;
    Point _origin;
    Rectangle _area;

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
        Opacity = 0.94;
        DoubleBuffered = true;

        Settings S() => app.Settings.Current;
        void Set(Func<Settings, Settings> change) => app.Settings.Update(change);
        static Action<Graphics, RectangleF, Color> Glyph(string glyph) => (g, r, c) => Icons.Draw(g, glyph, r, c);

        _pause = new("Pause", (g, r, c) => Icons.Draw(g, app.Paused ? Icons.Play : Icons.Pause, r, c), () => { app.Paused = !app.Paused; StateChanged?.Invoke(); }, () => app.Paused, () => app.Paused ? "Resume" : "Pause");
        _rotation = Switch("Object rotation", Glyph(Icons.Rotate), () => S().ObjectRotation, on => Set(s => s with { ObjectRotation = on }));
        _hidden = Switch("Pause when the desktop is not visible", Glyph(Icons.Hidden), () => S().PauseWhenHidden, on => Set(s => s with { PauseWhenHidden = on }));
        _startUp = new("Start with Windows", (g, r, c) => Icons.Draw(g, Icons.StartUp, r, c, 1.5f * _u), ToggleStartUp, () => _startState == StartUp.State.On, () => _startState switch
        {
            StartUp.State.On => "Start with Windows: on",
            StartUp.State.Off => "Start with Windows: off",
            _ => "Start with Windows: switched off in Task Manager",
        });
        _color = new("Light colour", DrawSwatch, () => { _colorOpen = !_colorOpen; Arrange(); }, () => _colorOpen);
        _quit = new("Quit", Glyph(Icons.Quit), Quit);

        _fps = new("Frame rate", Glyph(Icons.Speed), () => Even(FpsSteps().Length), () => FpsPosition(), i => Set(s => s with { Fps = FpsSteps()[i] }), () => $"{(int)Math.Round(FrameRate.Snap(S().Fps, app.MaxRefreshHz))} FPS");
        _lifespan = new("Object lifespan", Glyph(Icons.Lifespan), () => LifespanStops, () => LifespanPosition(S().LifespanSeconds), i => Set(s => s with { LifespanSeconds = Lifespans[i] }), () => Duration(S().LifespanSeconds));
        _mouse = new("Mouse effect", Glyph(Icons.Mouse), () => Even(21), () => S().MouseEffect, i => Set(s => s with { MouseEffect = i / 20f }), () => S().MouseEffect == 0 ? "off" : $"{S().MouseEffect * 100:0}%");

        _wheel = new(() => _light, SetLight);
        _brightness = new("Brightness", Glyph(Icons.Brightness), () => Even(46), () => (_light.V - Darkest) / (1 - Darkest), i => SetLight(_light with { V = Darkest + (1 - Darkest) * i / 45 }), () => $"{_light.V * 100:0}%", DrawBrightness);
        _reset = new("Default light colour", Glyph(Icons.Reset), () => { _light = Hsv.From(Settings.DefaultLightColor); Set(s => s with { LightColor = Settings.DefaultLightColor }); });

        Controls.AddRange([_pause, _rotation, _hidden, _startUp, _color, _quit, _fps, _lifespan, _mouse]);
        foreach (var display in app.Displays)
        {
            var tile = new DisplayTile(display.Name, () => Set(s => s.WithDisplay(display.Id, !s.IsEnabled(display.Id))), () => S().IsEnabled(display.Id));
            _tiles.Add((display, tile));
            Controls.Add(tile);
        }
        Controls.AddRange([_wheel, _reset, _brightness]);
        for (int i = 0; i < Controls.Count; i++) Controls[i].TabIndex = i;

        _tipDelay.Tick += (_, _) => { _tipDelay.Stop(); if (_hovered is { } c) ShowTip(c); };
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

    /// <summary>The rates that pace evenly on the fastest display, slowest first.</summary>
    int[] FpsSteps()
    {
        double max = _app.MaxRefreshHz;
        return [.. Enumerable.Range(1, FrameRate.Divisor(1, max)).Reverse().Select(n => (int)Math.Round(max / n))];
    }
    float FpsPosition()
    {
        int count = FpsSteps().Length;
        return count == 1 ? 0 : (count - FrameRate.Divisor(_app.Settings.Current.Fps, _app.MaxRefreshHz)) / (count - 1f);
    }

    static readonly int[] Lifespans = [10, 12, 15, 20, 25, 30, 35, 40, 50, 60, 75, 90, 105, 120, 150, 180, 210, 240, 300, 360, 420, 480, 540, 600, 720, 840, 900, 1080, 1200, 1500, 1800];
    static readonly float[] LifespanStops = [.. Lifespans.Select(s => LifespanPosition(s))];
    static float LifespanPosition(float seconds) => MathF.Log(seconds / 10) / MathF.Log(180);
    static string Duration(float seconds)
    {
        int s = (int)MathF.Round(seconds);
        return s < 60 ? $"{s} s" : s % 60 == 0 ? $"{s / 60} min" : $"{s / 60} min {s % 60} s";
    }

    // ----- Opening and layout

    /// <param name="at">The click on the tray icon, in screen coordinates.</param>
    public void Open(Point at)
    {
        var displays = DisplayCatalog.Read();
        var p = new Vector2(at.X, at.Y);
        if ((displays.FirstOrDefault(d => d.Bounds.Contains(p)) ?? displays.FirstOrDefault()) is not { } display) return;
        var (b, w) = (display.Bounds, display.WorkArea);
        Place(at, new(b.X + (int)w.X, b.Y + (int)w.Y, (int)w.Width, (int)w.Height), display.DpiScale);
        Show();
        Activate();
    }

    void Place(Point origin, Rectangle area, float dpi)
    {
        (_origin, _area, _dpi) = (origin, area, dpi);
        CreateHandle();
        RoundCorners(Handle, 2);
        Arrange();
    }

    float Units() => Inset + Button + Gap + (_colorOpen ? Wheel + Row + 2 * Gap : 0) + 3 * Row + 2 * Gap + Tiles + Inset;

    void Arrange()
    {
        HideTip();
        float margin = Distance * _dpi;
        _u = Math.Min(_dpi, Math.Min((_area.Height - 2 * margin) / Units(), (_area.Width - 2 * margin) / Wide));
        SuspendLayout();
        _dividers.Clear();
        float y = Inset, x = Inset;
        foreach (var button in new[] { _pause, _rotation, _hidden, _startUp, _color }) { Put(button, x, y, Button, Button); x += Button + 4; }
        Put(_quit, Wide - Inset - Button, y, Button, Button);
        y += Button + Gap;
        foreach (var control in new Control[] { _wheel, _brightness, _reset }) control.Visible = _colorOpen;
        if (_colorOpen)
        {
            _dividers.Add(y - Gap / 2);
            Put(_wheel, (Wide - Wheel) / 2, y + Gap / 2, Wheel, Wheel);
            Put(_reset, Wide - Inset - Button, y + Gap / 2, Button, Button);
            y += Wheel + Gap;
            Put(_brightness, Inset, y, Wide - 2 * Inset, Row);
            y += Row + Gap;
        }
        _dividers.Add(y - Gap / 2);
        foreach (var slider in new[] { _fps, _lifespan, _mouse }) { Put(slider, Inset, y, Wide - 2 * Inset, Row); y += Row; }
        _dividers.Add(y + Gap / 2);
        PutTiles(y + Gap);
        ResumeLayout();

        // Centred on the click and pushed into the work area, which puts it beside the taskbar on whichever edge that is.
        var size = new Size((int)MathF.Round(Wide * _u), (int)MathF.Round(Units() * _u));
        int m = (int)margin;
        SetBounds(Math.Clamp(_origin.X - size.Width / 2, _area.X + m, Math.Max(_area.X + m, _area.Right - m - size.Width)),
            Math.Clamp(_origin.Y - size.Height / 2, _area.Y + m, Math.Max(_area.Y + m, _area.Bottom - m - size.Height)), size.Width, size.Height);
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

    // ----- Behaviour

    protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= (int)WS_EX_TOOLWINDOW; return p; } }
    /// <summary>The layout already used the DPI of the display it opens on.</summary>
    protected override void OnDpiChanged(DpiChangedEventArgs e) => e.Cancel = true;
    protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); if (!_closing) Close(); }
    protected override void OnFormClosing(FormClosingEventArgs e) { _closing = true; base.OnFormClosing(e); } // Closing takes the focus away, too.
    protected override bool ProcessDialogKey(Keys key)
    {
        if (key == Keys.Escape) { Close(); return true; }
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
        _tip.Show(this, control.Tip(), anchor, _area, _dpi);
    }
    void HideTip() { _tipDelay.Stop(); _tip.Hide(); }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _app.DisplaysChanged -= Close;
            _tipDelay.Dispose();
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
        foreach (float dpi in new[] { 1f, 1.5f, 2f })
        {
            foreach (bool color in new[] { false, true })
            {
                using var flyout = new Flyout(app) { _colorOpen = color, KeyboardUsed = color };
                flyout.Place(new(-20000, -20000), new(-22000, -22000, 1920, 1440), dpi);
                flyout.Visible = true;
                using var image = new Bitmap(flyout.Width, flyout.Height);
                flyout.DrawToBitmap(image, new(default, flyout.Size));
                image.Save(Path.Combine(folder, $"flyout-{dpi:0.0}{(color ? "-colour" : "")}.png"));
                flyout.ShowTip(flyout._lifespan);
                using var tip = new Bitmap(flyout._tip.Width, flyout._tip.Height);
                flyout._tip.DrawToBitmap(tip, new(default, tip.Size));
                tip.Save(Path.Combine(folder, $"tip-{dpi:0.0}.png"));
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

    protected override bool ShowWithoutActivation => _area.X < -20000;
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
