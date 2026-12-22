using Singularity.Rendering;
using Vortice.Direct2D1;
using Vortice.Mathematics;

namespace Singularity.Interface;

/// <summary>Flat shapes in Direct2D, shared by the toolbars of all displays.</summary>
sealed class Painter : IDisposable
{
    public static readonly Color4 White = new(1, 1, 1), Black = new(0, 0, 0);

    readonly ID2D1SolidColorBrush _brush;
    readonly ID2D1StrokeStyle _round;
    readonly Dictionary<Vector2[][], ID2D1PathGeometry> _lines = [];

    public Painter(Gpu gpu)
    {
        Gpu = gpu;
        _brush = gpu.D2D.CreateSolidColorBrush(White);
        _round = gpu.D2DFactory.CreateStrokeStyle(new StrokeStyleProperties { StartCap = CapStyle.Round, EndCap = CapStyle.Round, LineJoin = LineJoin.Round });
    }

    public Gpu Gpu { get; }

    ID2D1SolidColorBrush Brush(Color4 color, float alpha) { _brush.Color = new(color.R, color.G, color.B, alpha); return _brush; }

    /// <summary>The translucent black plate behind icons and tooltips.</summary>
    public void Plate(Rect r, float radius, float line, float opacity, float darkness = 0.62f)
    {
        Fill(r, radius, Black, darkness * opacity);
        Outline(r, radius, line, White, 0.14f * opacity);
    }
    public void Fill(Rect r, float radius, Color4 color, float alpha) => Gpu.D2D.FillRoundedRectangle(Rounded(r, radius), Brush(color, alpha));
    public void Outline(Rect r, float radius, float width, Color4 color, float alpha) =>
        Gpu.D2D.DrawRoundedRectangle(Rounded(new(r.X + width / 2, r.Y + width / 2, r.Width - width, r.Height - width), radius - width / 2), Brush(color, alpha), width);
    public void Disc(Vector2 center, float radius, Color4 color, float alpha) => Gpu.D2D.FillEllipse(new Ellipse(center, radius, radius), Brush(color, alpha));
    public void Ring(Vector2 center, float radius, float width, Color4 color, float alpha) => Gpu.D2D.DrawEllipse(new Ellipse(center, radius, radius), Brush(color, alpha), width);
    public void Line(Vector2 a, Vector2 b, float width, float alpha) => Gpu.D2D.DrawLine(a, b, Brush(White, alpha), width, _round);
    /// <param name="origin">Top left of the layout box.</param>
    public void Text(Vortice.DirectWrite.IDWriteTextLayout layout, Vector2 origin, float alpha) => Gpu.D2D.DrawTextLayout(origin, layout, Brush(White, alpha));

    /// <summary>A line drawing from Icons.</summary>
    public void Lines(Vector2[][] lines, Vector2 center, float size, float width, float alpha)
    {
        if (!_lines.TryGetValue(lines, out var path))
        {
            path = _lines[lines] = Gpu.D2DFactory.CreatePathGeometry();
            using var sink = path.Open();
            foreach (var line in lines)
            {
                sink.BeginFigure(line[0], FigureBegin.Hollow);
                sink.AddLines(line[1..]);
                sink.EndFigure(line[0] == line[^1] ? FigureEnd.Closed : FigureEnd.Open);
            }
            sink.Close();
        }
        float s = size / Icons.Box;
        var before = Gpu.D2D.Transform;
        Gpu.D2D.Transform = Matrix3x2.CreateTranslation(new(-Icons.Box / 2)) * Matrix3x2.CreateScale(s) * Matrix3x2.CreateTranslation(center) * before;
        Gpu.D2D.DrawGeometry(path, Brush(White, alpha), width / s, _round);
        Gpu.D2D.Transform = before;
    }

    static RoundedRectangle Rounded(Rect r, float radius) => new() { Rect = r, RadiusX = radius, RadiusY = radius };

    public void Dispose()
    {
        foreach (var path in _lines.Values) path.Dispose();
        _round.Dispose(); _brush.Dispose();
    }
}
