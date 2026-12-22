using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Singularity.Interface;

/// <summary>The look shared by everything in the flyout.</summary>
static class Look
{
    public static readonly Color Ink = Color.FromArgb(10, 10, 12);
    public static Color White(float alpha) => Color.FromArgb((int)(255 * alpha), Color.White);

    public static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(2 * radius, Math.Min(r.Width, r.Height));
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
    public static void Fill(Graphics g, RectangleF r, float radius, Color color) { using var path = Rounded(r, radius); using var brush = new SolidBrush(color); g.FillPath(brush, path); }
    public static void Outline(Graphics g, RectangleF r, float radius, Color color, float width)
    {
        r.Inflate(-width / 2, -width / 2);
        using var path = Rounded(r, radius); using var pen = new Pen(color, width); g.DrawPath(pen, path);
    }
    public static void Disc(Graphics g, PointF c, float radius, Color color) { using var brush = new SolidBrush(color); g.FillEllipse(brush, c.X - radius, c.Y - radius, 2 * radius, 2 * radius); }
    public static void Ring(Graphics g, PointF c, float radius, Color color, float width) { using var pen = new Pen(color, width); g.DrawEllipse(pen, c.X - radius, c.Y - radius, 2 * radius, 2 * radius); }
}

/// <summary>A custom-drawn control: hover, press, focus ring, tooltip text and accessibility. The flyout redraws all of them after every change.</summary>
abstract class FlatControl : Control
{
    /// <summary>Pixels per unit, set by the flyout's layout.</summary>
    public float U = 1;
    public bool Hot, Held;
    readonly Func<string> _tip;

    protected FlatControl(string name, AccessibleRole role, Func<string>? tip = null)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable, true);
        SetStyle(ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, false);
        (_tip, AccessibleName, AccessibleRole, BackColor, TabStop, Cursor) = (tip ?? (() => name), name, role, Look.Ink, true, Cursors.Default); // Or it would inherit a resize pointer.
    }

    Flyout? Owner => FindForm() as Flyout;
    public string Tip() => _tip();
    /// <summary>What the tooltip points at, in the control's coordinates.</summary>
    public virtual Rectangle TipAnchor() => ClientRectangle;
    /// <summary>False where a press should move the whole flyout instead.</summary>
    protected virtual bool Reacts(Point p) => true;
    protected virtual AccessibleStates States() => AccessibleStates.None;
    protected virtual string? ValueText() => null;
    protected virtual void Activate() { }
    protected abstract void Render(Graphics g);

    /// <summary>After the user changed something here.</summary>
    protected void Changed()
    {
        AccessibilityNotifyClients(ValueText() is null ? AccessibleEvents.StateChange : AccessibleEvents.ValueChange, -1);
        Owner?.OnControlChanged(this);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        Render(g);
        if (Focused && Owner is { KeyboardUsed: true }) Look.Outline(g, ClientRectangle, 8 * U, Color.White, Math.Max(1, 1.6f * U));
    }

    protected override void OnMouseEnter(EventArgs e) { Hot = true; Owner?.Hover(this); Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { Hot = false; Owner?.Unhover(this); Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        if (!Reacts(e.Location)) { Owner?.Press(PointToScreen(e.Location), e.Clicks > 1); return; }
        Owner?.OnMouseUsed();
        Focus();
        Held = true;
        Invalidate();
    }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); if (e.Button == MouseButtons.Left) { Held = false; Invalidate(); } }
    protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); if (!Capture) { Held = false; Invalidate(); } }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); Owner?.OnFocusMoved(this); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override AccessibleObject CreateAccessibilityInstance() => new Accessible(this);

    sealed class Accessible(FlatControl owner) : ControlAccessibleObject(owner)
    {
        public override AccessibleStates State => base.State | owner.States();
        public override string? Value { get => owner.ValueText(); set { } }
        public override string? DefaultAction => owner.ValueText() is null ? "Press" : null;
        public override void DoDefaultAction() => owner.Activate();
    }
}

/// <summary>An icon that does something, or switches something if <paramref name="isOn"/> is given.</summary>
class IconButton(string name, Action<Graphics, RectangleF, Color> icon, Action click, Func<bool>? isOn = null, Func<string>? tip = null)
    : FlatControl(name, isOn is null ? AccessibleRole.PushButton : AccessibleRole.CheckButton, tip)
{
    protected bool On => isOn?.Invoke() == true;
    protected override AccessibleStates States() => On ? AccessibleStates.Checked : AccessibleStates.None;
    protected override void Activate() { click(); if (!IsDisposed) Changed(); }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        bool hit = Held && ClientRectangle.Contains(e.Location);
        base.OnMouseUp(e);
        if (hit) Activate();
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode is not (Keys.Space or Keys.Enter)) return;
        e.Handled = true;
        Activate();
    }

    protected override void Render(Graphics g)
    {
        RectangleF inner = ClientRectangle;
        inner.Inflate(-2 * U, -2 * U);
        float fill = (On ? 0.20f : 0) + (Held ? 0.20f : Hot ? 0.10f : 0);
        if (fill > 0) Look.Fill(g, inner, 7 * U, Look.White(fill));
        if (On) Look.Outline(g, inner, 7 * U, Look.White(0.65f), 1.2f * U);
        float size = 20 * U;
        icon(g, new((Width - size) / 2, (Height - size) / 2, size, size), Color.White);
    }
}

/// <summary>One display in the picker: filled when it is on, struck through when it is off.</summary>
sealed class DisplayTile(string name, Action click, Func<bool> isOn) : IconButton(name, (_, _, _) => { }, click, isOn, () => $"{name}: {(isOn() ? "on" : "off")}")
{
    protected override void Render(Graphics g)
    {
        RectangleF r = ClientRectangle;
        r.Inflate(-2.5f * U, -2.5f * U);
        float alpha = On ? 1 : 0.4f;
        Look.Fill(g, r, 4 * U, Look.White((On ? 0.16f : 0) + (Held ? 0.20f : Hot ? 0.10f : 0)));
        Look.Outline(g, r, 4 * U, Look.White(alpha), 1.5f * U);
        if (On) return;
        using var pen = new Pen(Look.White(alpha), 1.5f * U);
        g.DrawLine(pen, r.X + 5 * U, r.Bottom - 5 * U, r.Right - 5 * U, r.Y + 5 * U);
    }
}

/// <summary>An icon and a line with a handle that rests on given stops (0 to 1, rising).</summary>
/// <param name="position">The present value as 0 to 1; it may lie between stops.</param>
/// <param name="track">Draws another track than the plain line.</param>
sealed class Slider(string name, Action<Graphics, RectangleF, Color> icon, Func<float[]> stops, Func<float> position, Action<int> choose, Func<string> value, Action<Graphics, RectangleF>? track = null)
    : FlatControl(name, AccessibleRole.Slider, () => $"{name}: {value()}")
{
    protected override string ValueText() => value();
    float Left0 => 42 * U;
    float Length => Width - Left0 - 14 * U;
    float HandleX => Left0 + Math.Clamp(position(), 0, 1) * Length;

    public override Rectangle TipAnchor() => new((int)HandleX, 0, 1, Height);

    protected override bool Reacts(Point p) => p.X > Left0 - 10 * U;

    static int Nearest(float[] stops, float t) => Enumerable.Range(0, stops.Length).MinBy(i => MathF.Abs(stops[i] - t));
    void Choose(int index) { choose(index); Changed(); }
    void DragTo(int x) => Choose(Nearest(stops(), (x - Left0) / Length));

    void Step(int steps)
    {
        var all = stops();
        float now = position();
        int last = all.Length - 1, i = Nearest(all, now);
        // A value between two stops moves to the neighbour in that direction first.
        if (steps > 0 && all[i] > now + 1e-4f) steps--;
        if (steps < 0 && all[i] < now - 1e-4f) steps++;
        Choose(Math.Clamp(i + steps, 0, last));
    }

    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (Held) DragTo(e.X); }
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (Held) DragTo(e.X); }
    protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); if (e.Delta != 0) Step(Math.Sign(e.Delta)); }
    protected override bool IsInputKey(Keys key) => key is Keys.Left or Keys.Right or Keys.Up or Keys.Down || base.IsInputKey(key);
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        int steps = e.KeyCode switch { Keys.Left or Keys.Down => -1, Keys.Right or Keys.Up => 1, Keys.PageDown => -4, Keys.PageUp => 4, Keys.Home => -10000, Keys.End => 10000, _ => 0 };
        if (steps == 0) return;
        e.Handled = true;
        Step(steps);
    }

    protected override void Render(Graphics g)
    {
        float size = 20 * U, y = Height / 2f, x = HandleX;
        icon(g, new(10 * U, y - size / 2, size, size), Look.White(0.9f));
        var line = new RectangleF(Left0, y - 1.25f * U, Length, 2.5f * U);
        if (track is not null)
        {
            line.Inflate(0, 1.75f * U);
            track(g, line);
        }
        else
        {
            Look.Fill(g, line, line.Height / 2, Look.White(0.25f));
            if (x - Left0 > line.Height) Look.Fill(g, line with { Width = x - Left0 }, line.Height / 2, Color.White);
        }
        float r = (Held || Hot ? 7.5f : 6.5f) * U;
        Look.Disc(g, new(x, y), r, Held ? Color.White : Look.Ink);
        Look.Ring(g, new(x, y), r, Color.White, 1.8f * U);
    }
}

/// <summary>Hue around, saturation outward. Brightness is a slider of its own.</summary>
sealed class ColorWheel(Func<Hsv> get, Action<Hsv> set) : FlatControl("Light colour", AccessibleRole.Slider, () => "Light colour: hue around, saturation outward")
{
    Bitmap? _wheel;

    protected override string ValueText() => get() is var c ? $"hue {c.H * 360:0} degrees, saturation {c.S * 100:0} percent" : "";
    float Radius => Width / 2f - 8 * U;
    protected override bool Reacts(Point p) => MathF.Sqrt(MathF.Pow(p.X - Width / 2f, 2) + MathF.Pow(p.Y - Height / 2f, 2)) < Radius + 8 * U;

    void DragTo(Point p)
    {
        float x = p.X - Width / 2f, y = p.Y - Height / 2f;
        float hue = MathF.Atan2(-y, x) / MathF.Tau;
        Set(get() with { H = hue < 0 ? hue + 1 : hue, S = Math.Min(1, MathF.Sqrt(x * x + y * y) / Radius) });
    }
    void Set(Hsv color) { set(color); Changed(); }

    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (Held) DragTo(e.Location); }
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (Held) DragTo(e.Location); }
    protected override bool IsInputKey(Keys key) => key is Keys.Left or Keys.Right or Keys.Up or Keys.Down || base.IsInputKey(key);
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var c = get();
        Hsv? next = e.KeyCode switch
        {
            Keys.Left => c with { H = (c.H + 1 / 72f) % 1 }, Keys.Right => c with { H = (c.H + 71 / 72f) % 1 },
            Keys.Up => c with { S = Math.Min(1, c.S + 0.04f) }, Keys.Down => c with { S = Math.Max(0, c.S - 0.04f) }, _ => null,
        };
        if (next is null) return;
        e.Handled = true;
        Set(next.Value);
    }

    protected override void Render(Graphics g)
    {
        if (_wheel is null || _wheel.Width != Width) { _wheel?.Dispose(); _wheel = Disk(Width, Radius); }
        g.DrawImageUnscaled(_wheel, 0, 0);
        var c = get();
        var center = new PointF(Width / 2f, Height / 2f);
        var at = new PointF(center.X + MathF.Cos(c.H * MathF.Tau) * c.S * Radius, center.Y - MathF.Sin(c.H * MathF.Tau) * c.S * Radius);
        Look.Ring(g, center, Radius + U, Look.White(Hot || Held ? 0.6f : 0.3f), 1.2f * U);
        var rgb = new Hsv(c.H, c.S, 1).ToRgb();
        Look.Disc(g, at, 7 * U, Color.FromArgb((int)(rgb.R * 255), (int)(rgb.G * 255), (int)(rgb.B * 255)));
        Look.Ring(g, at, 7 * U, Color.White, 2 * U);
        Look.Ring(g, at, 8.4f * U, Look.Ink, U);
    }

    static Bitmap Disk(int size, float radius)
    {
        var bitmap = new Bitmap(size, size);
        var pixels = new int[size * size];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = x + 0.5f - size / 2f, dy = y + 0.5f - size / 2f, d = MathF.Sqrt(dx * dx + dy * dy);
                float alpha = Math.Clamp(radius - d + 0.5f, 0, 1), hue = MathF.Atan2(-dy, dx) / MathF.Tau;
                if (alpha == 0) continue;
                var c = new Hsv(hue < 0 ? hue + 1 : hue, Math.Min(1, d / radius), 1).ToRgb();
                pixels[y * size + x] = Color.FromArgb((int)(alpha * 255), (int)(c.R * 255), (int)(c.G * 255), (int)(c.B * 255)).ToArgb();
            }
        }
        var data = bitmap.LockBits(new(0, 0, size, size), System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
        bitmap.UnlockBits(data);
        return bitmap;
    }

    protected override void Dispose(bool disposing) { if (disposing) _wheel?.Dispose(); base.Dispose(disposing); }
}

/// <summary>Hue, saturation and value, 0 to 1 each.</summary>
readonly record struct Hsv(float H, float S, float V)
{
    public Rgb ToRgb()
    {
        var (h, s, v) = (H * 6, S, V);
        float Channel(float n) { float k = (n + h) % 6; return v - v * s * Math.Clamp(Math.Min(k, 4 - k), 0, 1); }
        return new(Channel(5), Channel(3), Channel(1));
    }

    public static Hsv From(Rgb c)
    {
        float max = Math.Max(c.R, Math.Max(c.G, c.B)), range = max - Math.Min(c.R, Math.Min(c.G, c.B));
        if (range <= 0) return new(0, 0, max);
        float h = max == c.R ? (c.G - c.B) / range : max == c.G ? 2 + (c.B - c.R) / range : 4 + (c.R - c.G) / range;
        return new((h + 6) % 6 / 6, range / max, max);
    }
}
