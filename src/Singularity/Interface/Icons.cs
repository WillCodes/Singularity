using System.Drawing;
using System.Drawing.Drawing2D;

namespace Singularity.Interface;

/// <summary>Outlined glyphs of Segoe Fluent Icons, and line drawings for what the font lacks. Toolbar (Direct2D), flyout and tray (GDI+) share them.</summary>
static class Icons
{
    public const string FontName = "Segoe Fluent Icons";
    public const string
        Hand = "\uE815", Pen = "\uE70F", Eraser = "\uE75C", Bin = "\uE74D", Reset = "\uE777", Shuffle = "\uE8B1", Done = "\uE73E", Add = "\uE710", Move = "\uE7C2",
        Play = "\uE768", Pause = "\uE769", Speed = "\uEC4A", Rotate = "\uE7AD", Lifespan = "\uE916", Mouse = "\uE962", Hidden = "\uED1A", Quit = "\uF3B1", Brightness = "\uE706";

    /// <summary>Line drawings fill a square of this size. Each is a list of open or closed (first point = last point) polylines.</summary>
    public const float Box = 20;
    /// <summary>A black hole seen from the side: its shadow, the tilted disk in front, and the bent light of the disk's far side above.</summary>
    public static readonly Vector2[][] Hole =
        [Tilted(0, 1, new(3.7f), _ => true), Tilted(-0.25f, 0.75f, new(9.8f, 2.3f), p => p.Y >= 0 || p.Length() > Halo), Tilted(0.545f, 0.955f, new(Halo), _ => true)];
    const float Halo = 6.8f;
    /// <summary>A pen stroke that starts to fall.</summary>
    public static readonly Vector2[][] Release =
    [
        [.. Enumerable.Range(0, 25).Select(i => new Vector2(1.5f + 17f * i / 24, 4.4f - 2.8f * MathF.Sin(MathF.Tau * i / 24)))],
        [new(10, 9), new(10, 19)], [new(5.8f, 14.8f), new(10, 19), new(14.2f, 14.8f)],
    ];
    /// <summary>A display that starts by itself.</summary>
    public static readonly Vector2[][] StartUp =
        [[new(2, 3), new(18, 3), new(18, 14.5f), new(2, 14.5f), new(2, 3)], [new(6.5f, 17.8f), new(13.5f, 17.8f)], [new(8.2f, 6), new(12.4f, 8.75f), new(8.2f, 11.5f), new(8.2f, 6)]];

    /// <summary>A bar with three buttons.</summary>
    public static readonly Vector2[][] Toolbar =
        [[new(1.5f, 6), new(18.5f, 6), new(18.5f, 14), new(1.5f, 14), new(1.5f, 6)], [new(5.4f, 10), new(5.6f, 10)], [new(9.9f, 10), new(10.1f, 10)], [new(14.4f, 10), new(14.6f, 10)]];
    /// <summary>Gas on its way around a hole, seen from above.</summary>
    public static readonly Vector2[][] DiskSpeed = [Tilted(0, 1, new(2.6f), _ => true), .. Enumerable.Range(0, 3).Select(i => Arm(i / 3f))];
    /// <summary>A light behind drifting mist.</summary>
    public static readonly Vector2[][] Haze =
    [
        [.. Enumerable.Range(0, 33).Select(i => MathF.PI * i / 32).Select(a => new Vector2(10 - 5 * MathF.Cos(a), 9.2f - 5 * MathF.Sin(a)))],
        Wave(1, 19, 12), Wave(3.5f, 16.5f, 15.2f), Wave(6.5f, 13.5f, 18.2f),
    ];

    /// <summary>Bent light in broken lines.</summary>
    public static readonly Vector2[][] Chaos = [Bow(9, 0.5f, 0.78f), Bow(9, 0.88f, 1), Bow(6, 0.5f, 0.6f), Bow(6, 0.72f, 1), Bow(3, 0.5f, 0.86f)];

    /// <summary>Part of an arch around the lower middle, in turns; 0.5 to 1 goes from left to right.</summary>
    static Vector2[] Bow(float radius, float from, float to) => [.. Enumerable.Range(0, 25).Select(i => MathF.Tau * float.Lerp(from, to, i / 24f))
        .Select(a => new Vector2(10 + radius * MathF.Cos(a), 14.5f + radius * MathF.Sin(a)))];
    /// <summary>Spirals outward over four tenths of a turn.</summary>
    static Vector2[] Arm(float turn) => [.. Enumerable.Range(0, 25).Select(i => i / 24f)
        .Select(t => new Vector2(10, 10) + float.Lerp(5.2f, 9.4f, t) * new Vector2(MathF.Cos((turn + 0.4f * t) * MathF.Tau), MathF.Sin((turn + 0.4f * t) * MathF.Tau)))];
    static Vector2[] Wave(float from, float to, float y) => [.. Enumerable.Range(0, 37).Select(i => float.Lerp(from, to, i / 36f)).Select(x => new Vector2(x, y + 0.9f * MathF.Sin((x - 10) * MathF.Tau / 9)))];

    /// <summary>Part of an ellipse around the middle, in turns; 0 to 0.5 is the lower half.</summary>
    static Vector2[] Tilted(float from, float to, Vector2 radius, Func<Vector2, bool> shown)
    {
        var tilt = Matrix3x2.CreateRotation(-0.3f);
        return [.. Enumerable.Range(0, 97).Select(i => MathF.Tau * float.Lerp(from, to, i / 96f)).Select(a => new Vector2(MathF.Cos(a), MathF.Sin(a)) * radius).Where(shown)
            .Select(p => new Vector2(10, 10) + Vector2.Transform(p, tilt))];
    }

    // ----- GDI+

    public static void Draw(Graphics g, Vector2[][] lines, RectangleF box, Color color, float width)
    {
        float s = box.Width / Box;
        using var pen = new Pen(color, width) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        foreach (var line in lines) g.DrawLines(pen, [.. line.Select(p => new PointF(box.X + p.X * s, box.Y + p.Y * s))]);
    }

    public static void Draw(Graphics g, string glyph, RectangleF box, Color color)
    {
        using var font = new Font(FontName, box.Width, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(color);
        using var format = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        box.Inflate(box.Width, box.Width);
        g.DrawString(glyph, font, brush, box, format);
    }
}
