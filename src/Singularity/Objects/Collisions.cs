using System.Runtime.InteropServices;

namespace Singularity.Objects;

/// <summary>
/// Rotated boxes against each other and the screen edges, by sequential impulses. Speeds include the motion along the path, but
/// only the offset from it is changed. Overlaps are pushed apart at a limited speed, so nothing jumps.
/// </summary>
sealed class Collisions
{
    const float Restitution = 0.45f, Friction = 0.35f;
    const int Iterations = 6;

    struct Contact
    {
        public Item A, B;
        /// <summary>From A to B.</summary>
        public Vector2 Normal, ArmA, ArmB;
        public float Depth, NormalMass, TangentMass, Bounce, NormalImpulse, TangentImpulse;
    }

    /// <summary>B of a contact with a screen edge. No mass values means immovable.</summary>
    static readonly Item Edge = new() { HoleId = -1, Size = default };
    readonly List<Contact> _contacts = [];

    /// <param name="scale">Pixels per unit at 100% scaling, for the few speeds and lengths in here.</param>
    public void Resolve(List<Item> items, float width, float height, float scale, float dt)
    {
        _contacts.Clear();
        for (int i = 0; i < items.Count; i++)
        {
            var a = items[i];
            if (!a.Solid) continue;
            if (!a.Held) Edges(a, width, height, scale);
            for (int j = i + 1; j < items.Count; j++) if (items[j].Solid) Boxes(a, items[j], scale);
        }
        var contacts = CollectionsMarshal.AsSpan(_contacts);
        for (int n = 0; n < Iterations; n++) foreach (ref var c in contacts) Solve(ref c);

        float limit = 500 * scale * dt;
        foreach (ref var c in contacts)
        {
            float sum = c.A.InverseMass + c.B.InverseMass;
            if (sum == 0) continue;
            var push = c.Normal * (Math.Clamp((c.Depth - 0.5f * scale) * 0.15f, 0, limit) / sum);
            c.A.Offset -= push * c.A.InverseMass;
            c.B.Offset += push * c.B.InverseMass;
        }
    }

    static void Solve(ref Contact c)
    {
        var tangent = new Vector2(-c.Normal.Y, c.Normal.X);
        float normal = MathF.Max(0, c.NormalImpulse + (c.Bounce - Vector2.Dot(Relative(c), c.Normal)) * c.NormalMass);
        Apply(ref c, c.Normal * (normal - c.NormalImpulse));
        c.NormalImpulse = normal;
        float most = Friction * normal;
        float along = Math.Clamp(c.TangentImpulse - Vector2.Dot(Relative(c), tangent) * c.TangentMass, -most, most);
        Apply(ref c, tangent * (along - c.TangentImpulse));
        c.TangentImpulse = along;
    }

    static void Apply(ref Contact c, Vector2 impulse)
    {
        c.A.Velocity -= impulse * c.A.InverseMass;
        c.A.Spin -= Cross(c.ArmA, impulse) * c.A.InverseInertia;
        c.B.Velocity += impulse * c.B.InverseMass;
        c.B.Spin += Cross(c.ArmB, impulse) * c.B.InverseInertia;
    }

    static Vector2 Relative(in Contact c) => c.B.TotalVelocity + Turn(c.ArmB, c.B.Spin) - c.A.TotalVelocity - Turn(c.ArmA, c.A.Spin);
    static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;
    static Vector2 Turn(Vector2 arm, float spin) => new(-arm.Y * spin, arm.X * spin);

    void Add(Item a, Item b, Vector2 point, Vector2 normal, float depth, float scale)
    {
        var c = new Contact { A = a, B = b, Normal = normal, Depth = depth, ArmA = point - a.Position, ArmB = b == Edge ? default : point - b.Position };
        float Mass(Vector2 direction)
        {
            float ra = Cross(c.ArmA, direction), rb = Cross(c.ArmB, direction);
            float sum = a.InverseMass + b.InverseMass + ra * ra * a.InverseInertia + rb * rb * b.InverseInertia;
            return sum > 0 ? 1 / sum : 0;
        }
        (c.NormalMass, c.TangentMass) = (Mass(normal), Mass(new(-normal.Y, normal.X)));
        float approach = -Vector2.Dot(Relative(c), normal);
        if (approach > 40 * scale) c.Bounce = Restitution * approach; // Slow contacts would buzz if they bounced.
        _contacts.Add(c);
    }

    void Edges(Item a, float width, float height, float scale)
    {
        var p = a.Position;
        float reach = a.Half.Length();
        if (p.X > reach && p.Y > reach && p.X < width - reach && p.Y < height - reach) return;
        for (int i = 0; i < 4; i++)
        {
            var corner = p + a.AxisX * (i is 0 or 3 ? a.Half.X : -a.Half.X) + a.AxisY * (i < 2 ? a.Half.Y : -a.Half.Y);
            if (corner.X < 0) Add(a, Edge, corner, new(-1, 0), -corner.X, scale);
            else if (corner.X > width) Add(a, Edge, corner, new(1, 0), corner.X - width, scale);
            if (corner.Y < 0) Add(a, Edge, corner, new(0, -1), -corner.Y, scale);
            else if (corner.Y > height) Add(a, Edge, corner, new(0, 1), corner.Y - height, scale);
        }
    }

    /// <summary>Separating axes, then the touching edge of one box clipped against the face of the other.</summary>
    void Boxes(Item a, Item b, float scale)
    {
        var d = b.Position - a.Position;
        float reach = a.Half.Length() + b.Half.Length();
        if (d.LengthSquared() > reach * reach) return;

        float best = float.MaxValue;
        var normal = Vector2.Zero;
        bool faceOfB = false;
        for (int i = 0; i < 4; i++)
        {
            var axis = i switch { 0 => a.AxisX, 1 => a.AxisY, 2 => b.AxisX, _ => b.AxisY };
            float distance = Vector2.Dot(d, axis), overlap = Extent(a, axis) + Extent(b, axis) - MathF.Abs(distance);
            if (overlap <= 0) return;
            if (overlap >= best * (i > 1 && !faceOfB ? 0.95f : 1)) continue; // Prefers A's faces, so that a tie doesn't alternate.
            (best, normal, faceOfB) = (overlap, distance < 0 ? -axis : axis, i > 1);
        }

        var (face, other, outward) = faceOfB ? (b, a, -normal) : (a, b, normal);
        // The edge of the other box that looks most towards the face.
        float x = Vector2.Dot(outward, other.AxisX), y = Vector2.Dot(outward, other.AxisY);
        bool alongY = MathF.Abs(x) > MathF.Abs(y);
        var middle = other.Position - (alongY ? other.AxisX * (MathF.Sign(x) * other.Half.X) : other.AxisY * (MathF.Sign(y) * other.Half.Y));
        var half = alongY ? other.AxisY * other.Half.Y : other.AxisX * other.Half.X;

        var side = new Vector2(-outward.Y, outward.X);
        float width = Extent(face, side), start = Vector2.Dot(middle - face.Position, side), slope = Vector2.Dot(half, side), from = -1, to = 1;
        if (MathF.Abs(slope) > 1e-4f)
        {
            float t0 = (-width - start) / slope, t1 = (width - start) / slope;
            (from, to) = (MathF.Max(from, MathF.Min(t0, t1)), MathF.Min(to, MathF.Max(t0, t1)));
        }
        if (from > to) return;
        for (int i = 0; i < 2; i++)
        {
            var point = middle + half * (i == 0 ? from : to);
            float depth = Extent(face, outward) - Vector2.Dot(point - face.Position, outward);
            if (depth > 0) Add(a, b, point + outward * (depth / 2), normal, depth, scale);
        }
    }

    static float Extent(Item item, Vector2 axis) => item.Half.X * MathF.Abs(Vector2.Dot(item.AxisX, axis)) + item.Half.Y * MathF.Abs(Vector2.Dot(item.AxisY, axis));
}
