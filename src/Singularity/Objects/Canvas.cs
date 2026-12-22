using Singularity.Rendering;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using Area = System.Drawing.Rectangle;

namespace Singularity.Objects;

/// <summary>
/// The drawing in progress on one display. Strokes are rasterised on the CPU: only small areas change per frame, the pixels are
/// needed there anyway for the finished object, and a lost device costs nothing. Exists only while there is a drawing.
/// </summary>
sealed class Canvas(int width, int height)
{
    readonly uint[] _pixels = new uint[width * height]; // Premultiplied BGRA.
    /// <summary>How much the current stroke covers each pixel already, so that overlapping pieces of it don't add up to a hard edge.</summary>
    readonly byte[] _coverage = new byte[width * height];
    ID2D1Bitmap? _bitmap;
    Area _inked, _stroke, _changed;
    Vector2 _last, _middle;
    float _radius;
    uint _brush;

    // Undo: every stroke keeps the squares it touched as they were before. Undoing swaps them with the picture, after which they
    // hold what redoing needs.
    const int Side = 64, MostBytes = 64 << 20;
    sealed record Stroke(long Number, Dictionary<int, uint[]> Squares);
    readonly List<Stroke> _done = [], _undone = [];
    Dictionary<int, uint[]> _before = [];
    int _bytes;
    bool _touched, _forgotten;

    /// <summary>Number of the last stroke that can be undone, and of the next one that can be redone; 0 if there is none.</summary>
    public long Last => _done.Count > 0 ? _done[^1].Number : 0;
    public long Next => _undone.Count > 0 ? _undone[^1].Number : 0;
    /// <summary>Every stroke was undone.</summary>
    public bool IsBlank => _done.Count == 0 && !_forgotten && !Drawing;

    public int Width => width;
    public int Height => height;
    public bool Drawing { get; private set; }

    /// <param name="color">Null erases.</param>
    public void Begin(Vector2 p, float radius, Color4? color)
    {
        (_last, _middle, _radius, Drawing) = (p, p, radius, true);
        static uint Byte(float c) => (uint)MathF.Round(Math.Clamp(c, 0, 1) * 255);
        _brush = color is { } c ? 0xFF000000 | Byte(c.R) << 16 | Byte(c.G) << 8 | Byte(c.B) : 0;
        Line(p, p);
    }

    /// <summary>Curves from midpoint to midpoint, which rounds off the corners between mouse positions.</summary>
    public void MoveTo(Vector2 p)
    {
        if (!Drawing || Vector2.DistanceSquared(p, _last) < 0.5f) return;
        var end = (_last + p) / 2;
        int steps = Math.Clamp((int)(Vector2.Distance(_middle, end) / 4), 1, 64);
        var from = _middle;
        for (int i = 1; i <= steps; i++)
        {
            float t = (float)i / steps;
            var to = Vector2.Lerp(Vector2.Lerp(_middle, _last, t), Vector2.Lerp(_last, end, t), t);
            Line(from, to);
            from = to;
        }
        (_middle, _last) = (end, p);
    }

    /// <param name="number">Larger than that of any stroke before, on all displays.</param>
    public void End(long number)
    {
        if (!Drawing) return;
        Line(_middle, _last);
        Drawing = false;
        for (int y = _stroke.Top; y < _stroke.Bottom; y++) Array.Clear(_coverage, y * width + _stroke.X, _stroke.Width);
        _stroke = default;
        if (_touched)
        {
            foreach (var stroke in _undone) _bytes -= SizeOf(stroke);
            _undone.Clear();
            _done.Add(new(number, _before));
            _bytes += SizeOf(_done[^1]);
            while (_bytes > MostBytes && _done.Count > 1)
            {
                _bytes -= SizeOf(_done[0]);
                _done.RemoveAt(0);
                _forgotten = true;
            }
        }
        (_before, _touched) = ([], false);
    }

    static int SizeOf(Stroke stroke) => stroke.Squares.Count * Side * Side * 4;

    public void Undo() => Swap(_done, _undone);
    public void Redo() => Swap(_undone, _done);

    void Swap(List<Stroke> from, List<Stroke> to)
    {
        if (Drawing || from.Count == 0) return;
        var stroke = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add(stroke);
        foreach (var (index, pixels) in stroke.Squares)
        {
            var area = Square(index);
            for (int y = 0; y < area.Height; y++)
            {
                Span<uint> kept = pixels.AsSpan(y * Side, area.Width), shown = _pixels.AsSpan((area.Y + y) * width + area.X, area.Width);
                for (int x = 0; x < kept.Length; x++) (kept[x], shown[x]) = (shown[x], kept[x]);
            }
            _changed = Join(_changed, area);
            _inked = Join(_inked, area);
        }
    }

    int Columns => (width + Side - 1) / Side;
    Area Square(int index) => Area.Intersect(new(0, 0, width, height), new(index % Columns * Side, index / Columns * Side, Side, Side));

    void Keep(Area area)
    {
        for (int row = area.Top / Side; row <= (area.Bottom - 1) / Side; row++)
        {
            for (int column = area.Left / Side; column <= (area.Right - 1) / Side; column++)
            {
                int index = row * Columns + column;
                if (_before.ContainsKey(index)) continue;
                var (square, pixels) = (Square(index), new uint[Side * Side]);
                for (int y = 0; y < square.Height; y++) _pixels.AsSpan((square.Y + y) * width + square.X, square.Width).CopyTo(pixels.AsSpan(y * Side));
                _before[index] = pixels;
            }
        }
    }

    /// <summary>In short pieces, because each one visits its whole bounding box.</summary>
    void Line(Vector2 a, Vector2 b)
    {
        int pieces = Math.Clamp((int)(Vector2.Distance(a, b) / MathF.Max(16, 2 * _radius)) + 1, 1, 4096);
        for (int i = 0; i < pieces; i++) Piece(Vector2.Lerp(a, b, (float)i / pieces), Vector2.Lerp(a, b, (float)(i + 1) / pieces));
    }

    void Piece(Vector2 a, Vector2 b)
    {
        var low = Vector2.Min(a, b) - new Vector2(_radius + 1);
        var high = Vector2.Max(a, b) + new Vector2(_radius + 1);
        var area = Area.Intersect(new(0, 0, width, height), Area.FromLTRB((int)MathF.Floor(low.X), (int)MathF.Floor(low.Y), (int)MathF.Ceiling(high.X), (int)MathF.Ceiling(high.Y)));
        if (area.IsEmpty) return;
        Keep(area);
        var along = b - a;
        float scale = 1 / MathF.Max(1e-6f, along.LengthSquared());
        for (int y = area.Top; y < area.Bottom; y++)
        {
            for (int x = area.Left; x < area.Right; x++)
            {
                var p = new Vector2(x + 0.5f, y + 0.5f) - a;
                float distance = (p - along * Math.Clamp(Vector2.Dot(p, along) * scale, 0, 1)).Length();
                int now = (int)(Math.Clamp(_radius + 0.5f - distance, 0, 1) * 255), i = y * width + x, before = _coverage[i];
                if (now <= before) continue;
                _coverage[i] = (byte)now;
                uint mixed = Mix(_pixels[i], _brush, (uint)(((now - before) << 8) / (255 - before))); // Takes the total from 'before' to 'now'.
                _touched |= mixed != _pixels[i]; // Erasing where nothing is leaves nothing to undo.
                _pixels[i] = mixed;
            }
        }
        _inked = Join(_inked, area);
        _stroke = Join(_stroke, area);
        _changed = Join(_changed, area);
    }

    /// <param name="amount">0 to 256.</param>
    static uint Mix(uint from, uint to, uint amount)
    {
        const uint Mask = 0x00FF00FF, Round = 0x00800080;
        uint keep = 256 - amount;
        uint even = (from & Mask) * keep + (to & Mask) * amount + Round, odd = (from >> 8 & Mask) * keep + (to >> 8 & Mask) * amount + Round;
        return even >> 8 & Mask | odd & ~Mask;
    }

    static Area Join(Area a, Area b) => a.IsEmpty ? b : Area.Union(a, b);

    public void Draw(Gpu gpu)
    {
        if (_inked.IsEmpty) return;
        if (_bitmap is null) _bitmap = Sprite.Create(gpu, _pixels, width, height);
        else if (!_changed.IsEmpty) _bitmap.CopyFromMemory<uint>(_changed, _pixels.AsSpan(_changed.Y * width + _changed.X), (uint)width * 4).CheckError();
        _changed = default;
        var area = new Rect(_inked.X, _inked.Y, _inked.Width, _inked.Height);
        gpu.D2D.DrawBitmap(_bitmap, area, 1, BitmapInterpolationMode.NearestNeighbor, area);
    }

    public void ReleaseBitmap() { _bitmap?.Dispose(); _bitmap = null; }

    /// <summary>The visible part and where it is, or null if everything was erased.</summary>
    public (Sprite Sprite, Vector2 Center)? Cut()
    {
        var area = Thumbnails.Visible(_pixels, width, _inked);
        if (area.IsEmpty) return null;
        var (pixels, w, h) = Thumbnails.Crop(_pixels, width, area);
        return (new(pixels, w, h), new(area.X + w / 2f, area.Y + h / 2f));
    }
}
