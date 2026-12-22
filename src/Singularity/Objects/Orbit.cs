namespace Singularity.Objects;

/// <summary>
/// The guided path of one object around its hole: progress s (1 at the edge, 0 at the centre) along four quarter ellipses that
/// share their end points and tangents. Each semi-axis reaches the screen edge on its side, less the size of the object.
/// </summary>
readonly record struct Orbit(Vector2 Center, float Left, float Top, float Right, float Bottom)
{
    const float MaxAngularSpeed = 1.8f, ShrinkBelow = 0.36f;

    /// <param name="radius">Half diagonal of the object, so that it stays on screen even at s = 1.</param>
    public static Orbit For(Vector2 center, float radius, float width, float height)
    {
        // A hole close to an edge leaves no room for the object there; the path then still has to go around it.
        float Axis(float room) => MathF.Max(1, MathF.Max(room - radius, room * 0.35f));
        return new(center, Axis(center.X), Axis(center.Y), Axis(width - center.X), Axis(height - center.Y));
    }

    public float MeanAxis => (Left + Top + Right + Bottom) / 4;
    Vector2 Axes(Vector2 d) => new(d.X < 0 ? Left : Right, d.Y < 0 ? Top : Bottom);

    public Vector2 At(double s, float angle)
    {
        var d = Direction(angle);
        return Center + (float)s * d * Axes(d);
    }

    /// <summary>The inverse of <see cref="At"/>. s exceeds 1 in the corners of the screen.</summary>
    public (double S, float Angle) Locate(Vector2 p)
    {
        var d = p - Center;
        d /= Axes(d);
        return (d.Length(), d == default ? 0 : MathF.Atan2(d.Y, d.X));
    }

    /// <summary>
    /// How fast the angle changes. A shorter lifespan orbits faster, so that a spiral stays visible. The speed in pixels is set
    /// first, because the pixels per radian differ between the quarters and would make it jump where they meet.
    /// </summary>
    public float AngularSpeed(double s, float angle, float lifespan)
    {
        float period = 220 * MathF.Sqrt(lifespan / 600);
        float speed = MathF.Min(MathF.Tau / period * (float)Math.Pow(Math.Max(s, 1e-3), -1.5), MaxAngularSpeed) * MeanAxis;
        var d = Direction(angle);
        return speed / MathF.Max((new Vector2(-d.Y, d.X) * Axes(d)).Length(), MeanAxis / 4);
    }

    /// <summary>Full size until about the last third, then down to nothing.</summary>
    public static float SizeAt(double s)
    {
        float t = Math.Clamp((float)s / ShrinkBelow, 0, 1);
        return t * (2 - t);
    }

    /// <summary>The inverse of <see cref="SizeAt"/>.</summary>
    public static float WhenSize(float size) => ShrinkBelow * (1 - MathF.Sqrt(1 - Math.Clamp(size, 0, 1)));

    static Vector2 Direction(float angle) => new(MathF.Cos(angle), MathF.Sin(angle));
}
