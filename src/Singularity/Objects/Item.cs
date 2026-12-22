namespace Singularity.Objects;

/// <summary>One falling object. Its position is always the path plus an offset, which knocks and throws change and which fades out.</summary>
sealed class Item
{
    public required int HoleId;
    /// <summary>At 100% scaling and full size, so it needs no change when the DPI does.</summary>
    public required Vector2 Size;
    /// <summary>Null shows the placeholder.</summary>
    public Sprite? Sprite;
    /// <summary>Set once by a thumbnail thread, taken over in Update by whichever layer has the object by then.</summary>
    public volatile Loaded? Arrived;

    // Path
    public double S;
    public float Angle;
    public Vector2 Path, PathVelocity;
    // Deviation from it
    public Vector2 Offset, Velocity;
    public float Rotation, Spin;
    /// <summary>Radians per second to which Spin returns: a turn in 20 to 45 seconds, either way.</summary>
    public readonly float IdleSpin = (Random.Shared.Next(2) * 2 - 1) * (0.14f + 0.17f * Random.Shared.NextSingle());

    // Size: Shown follows the progress, Zoom is a second factor for drawings, which first appear at the size they were drawn.
    public float Shown = 1, Zoom = 1, ZoomTarget = 1;

    /// <summary>The wave that ends this object: it falls into the hole while the gas is drawn in, and is gone when the blast comes.</summary>
    public Shock? End;
    /// <summary>When that began: Age of the wave, progress and size.</summary>
    public (float Age, double S, float Shown) Fall;

    public bool Held;
    /// <summary>Consumed, cleared or displaced: fading out, no longer solid. Volatile because a queued thumbnail is skipped then.</summary>
    public volatile bool Dying;
    public float Opacity = 1;

    // Refreshed by Prepare, for collisions and drawing.
    public Vector2 Half, AxisX;
    public float InverseMass, InverseInertia;
    public bool Solid;

    public Vector2 Position => Path + Offset;
    public Vector2 AxisY => new(-AxisX.Y, AxisX.X);
    public Vector2 TotalVelocity => PathVelocity + Velocity;
    /// <summary>Half diagonal in pixels, at full size.</summary>
    public float FullRadius(float dpi) => Size.Length() * dpi * ZoomTarget / 2;

    public void Prepare(float dpi, bool canRotate)
    {
        Half = Size * (dpi * Shown * Zoom / 2);
        AxisX = new(MathF.Cos(Rotation), MathF.Sin(Rotation));
        Solid = !Dying && End is null && Shown > 0.3f && MathF.Max(Half.X, Half.Y) > 5 * dpi;
        // Thin strokes get some thickness, or they would weigh nothing and be passed through.
        var h = Solid ? Vector2.Max(Half, new(3 * dpi)) : Half;
        if (Solid) Half = h;
        float mass = MathF.Max(1, 4 * h.X * h.Y);
        InverseMass = Held ? 0 : 1 / mass;
        InverseInertia = Held || !canRotate ? 0 : 3 / (mass * h.LengthSquared());
    }

    public bool Contains(Vector2 p, float margin)
    {
        var d = p - Position;
        return MathF.Abs(Vector2.Dot(d, AxisX)) <= Half.X + margin && MathF.Abs(Vector2.Dot(d, AxisY)) <= Half.Y + margin;
    }
}

/// <summary>A drag. It travels with the object to another display, so the throw speed survives the crossing.</summary>
sealed class Grab(Item item, Vector2 grip)
{
    public readonly Item Item = item;
    /// <summary>From the object's centre to the pointer, divided by the object's scale at that moment.</summary>
    public readonly Vector2 Grip = grip;
    /// <summary>In screen coordinates.</summary>
    readonly Queue<(Vector2 Position, long Time)> _track = new();
    static readonly long Window = System.Diagnostics.Stopwatch.Frequency * 80 / 1000;

    public void Track(Vector2 screen, long time)
    {
        _track.Enqueue((screen, time));
        while (time - _track.Peek().Time > Window) _track.Dequeue();
    }

    /// <summary>Pixels per second over the last moments. 0 if the pointer rested before the release.</summary>
    public Vector2 ThrowVelocity(Vector2 screen, long time)
    {
        Track(screen, time);
        var (position, start) = _track.Peek();
        float seconds = (float)(time - start) / System.Diagnostics.Stopwatch.Frequency;
        return (screen - position) / MathF.Max(seconds, 0.01f);
    }
}
