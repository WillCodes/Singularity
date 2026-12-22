using Singularity.Rendering;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Singularity.BlackHole;

/// <summary>A texture with the views the passes need.</summary>
sealed class Surface : IDisposable
{
    public int Width { get; }
    public int Height { get; }
    public long Bytes { get; }
    public ID3D11ShaderResourceView Source { get; }
    public ID3D11RenderTargetView? Target { get; }
    public ID3D11UnorderedAccessView? Access { get; }

    /// <param name="slices">0 for a plain texture, otherwise an array.</param>
    public Surface(Gpu gpu, Format format, int width, int height, BindFlags use, int slices = 0, bool mips = false)
    {
        (Width, Height) = (Math.Max(1, width), Math.Max(1, height));
        Bytes = (long)Width * Height * Math.Max(1, slices) * (int)format.GetBitsPerPixel() / 8 * (mips ? 4 : 3) / 3;
        using var texture = gpu.Device.CreateTexture2D(new Texture2DDescription(format, (uint)Width, (uint)Height, (uint)Math.Max(1, slices), mips ? 0u : 1u,
            use | BindFlags.ShaderResource, miscFlags: mips ? ResourceOptionFlags.GenerateMips : ResourceOptionFlags.None));
        Source = gpu.Device.CreateShaderResourceView(texture);
        if (use.HasFlag(BindFlags.RenderTarget)) Target = gpu.Device.CreateRenderTargetView(texture);
        if (use.HasFlag(BindFlags.UnorderedAccess)) Access = gpu.Device.CreateUnorderedAccessView(texture);
    }

    public void Dispose() { Source.Dispose(); Target?.Dispose(); Access?.Dispose(); }
}

/// <summary>All a bake depends on. A and B are the holes in pixels of the bake, from left to right, and equal if there is only one.</summary>
readonly record struct BakeKey(int Width, int Height, Vector2 A, Vector2 B, float DiskRadius)
{
    public static BakeKey For(Scene scene, IReadOnlyList<HoleView> holes, int divisor)
    {
        float scale = scene.RenderScale / divisor;
        Vector2 a = holes[0].Center * scale, b = holes[^1].Center * scale;
        if (a.X > b.X || a.X == b.X && a.Y > b.Y) (a, b) = (b, a);
        return new((scene.RenderWidth + divisor - 1) / divisor, (scene.RenderHeight + divisor - 1) / divisor, a, b, holes[0].DiskRadius * scale);
    }

    /// <summary>Pixels per Schwarzschild radius.</summary>
    public float Scale => DiskRadius / HoleShape.OuterRadius;
    public float Gap => Vector2.Distance(A, B) / Scale;
    /// <summary>Both disks lie along the line joining the holes. Up is positive here.</summary>
    public float Roll => A == B ? 0 : MathF.Atan2(A.Y - B.Y, B.X - A.X);
    /// <summary>Hole positions along that line, from its middle, and the largest coordinate to store.</summary>
    public Vector2 Holes => new(-Gap / 2, Gap / 2);
    public float Range => HoleShape.Side + Gap / 2;

    /// <summary>The rectangle around the disks: X, Y, width, height.</summary>
    public (int X, int Y, int Width, int Height) Region()
    {
        Vector2 low = new(float.MaxValue), high = new(float.MinValue);
        var (sin, cos) = MathF.SinCos(Roll);
        float margin = A == B ? 0 : HoleShape.TwinMargin;
        foreach (var hole in (Vector2[])[A, B])
        {
            for (int i = 0; i < 4; i++)
            {
                float u = HoleShape.Side + margin, v = (i & 2) == 0 ? -HoleShape.Below - margin : HoleShape.Above + margin;
                if ((i & 1) == 0) u = -u;
                var p = hole + new Vector2(u * cos - v * sin, -(u * sin + v * cos)) * Scale;
                (low, high) = (Vector2.Min(low, p), Vector2.Max(high, p));
            }
        }
        int x = Math.Clamp((int)low.X, 0, Width - 1), y = Math.Clamp((int)low.Y, 0, Height - 1);
        return (x, y, Math.Clamp((int)high.X + 1, x + 1, Width) - x, Math.Clamp((int)high.Y + 1, y + 1, Height) - y);
    }
}

/// <summary>The traced light paths for one arrangement of holes; the packing is described in HoleBake.hlsl.</summary>
sealed class Bake : IDisposable
{
    const int TileSize = 64, GroupSize = 8;
    const int SharpSamples = 16, DraftSamples = 4;

    /// <summary>Matches the cbuffer in HoleBake.hlsl.</summary>
    struct Constants
    {
        public int RegionX, RegionY, RegionWidth, RegionHeight;
        public int TileX, TileY, Width, Height;
        public Vector2 Origin; public float Scale; public int Samples;
        public Vector4 Tilt;
        public Vector2 Holes; public float Range, StarSize;
        public float StarPower, Step;
    }

    readonly Gpu _gpu;
    readonly ID3D11ComputeShader _shader;
    readonly ID3D11Buffer _constants;
    readonly bool _draft;
    int _next;

    public BakeKey Key { get; private set; }
    /// <summary>The part of the picture that Position and Data cover.</summary>
    public (int X, int Y, int Width, int Height) Region { get; private set; }
    public Surface Position { get; }
    public Surface Data { get; }
    public Surface Sky { get; }
    public int Users { get; set; }
    public bool Done => _next >= Tiles;
    public int Tiles => Columns * ((Key.Height + TileSize - 1) / TileSize);
    int Columns => (Key.Width + TileSize - 1) / TileSize;
    public long Bytes => Position.Bytes + Data.Bytes + Sky.Bytes;

    /// <param name="draft">Few rays per pixel, and room for the disks anywhere, so that <see cref="Restart"/> can reuse the textures.</param>
    public Bake(Gpu gpu, ID3D11ComputeShader shader, BakeKey key, bool draft)
    {
        (_gpu, _shader, _draft, Key) = (gpu, shader, draft, key);
        Region = draft ? (0, 0, key.Width, key.Height) : key.Region();
        _constants = gpu.ConstantBuffer<Constants>();
        Position = new(gpu, Format.R16G16_UNorm, Region.Width, Region.Height, BindFlags.UnorderedAccess, 3);
        Data = new(gpu, Format.R8G8B8A8_UNorm, Region.Width, Region.Height, BindFlags.UnorderedAccess, 3);
        Sky = new(gpu, Format.R8G8B8A8_UNorm, key.Width, key.Height, BindFlags.UnorderedAccess);
    }

    /// <summary>Drafts only: same size, holes elsewhere.</summary>
    public void Restart(BakeKey key) => (Key, _next) = (key, 0);

    /// <summary>Traces tiles until about this much work is done, at least one, and returns the amount. The unit is one ray per pixel of a tile.</summary>
    public int Advance(int work)
    {
        int done = 0;
        var context = _gpu.Context;
        context.CSSetShader(_shader);
        context.CSSetConstantBuffer(0, _constants);
        context.CSSetUnorderedAccessViews(0, [Position.Access!, Data.Access!, Sky.Access!]);
        var (sinRoll, cosRoll) = MathF.SinCos(Key.Roll);
        var (sinUp, cosUp) = MathF.SinCos(HoleShape.Elevation);
        // Stars keep their size on every screen, but below about a pixel they would flicker, so there they get dimmer instead.
        float star = Key.Height / 1440f * 0.8f, drawn = Math.Max(0.75f, star);
        for (; !Done; _next++)
        {
            int next = Work(_next);
            if (done > 0 && done + next > work) break;
            done += next;
            _gpu.Update(_constants, new Constants
            {
                RegionX = Region.X, RegionY = Region.Y, RegionWidth = Region.Width, RegionHeight = Region.Height,
                TileX = _next % Columns * TileSize, TileY = _next / Columns * TileSize, Width = Key.Width, Height = Key.Height,
                Origin = (Key.A + Key.B) / 2, Scale = Key.Scale, Samples = _draft ? DraftSamples : SharpSamples,
                Tilt = new(cosRoll, sinRoll, cosUp, sinUp), Holes = Key.Holes, Range = Key.Range,
                StarSize = drawn, StarPower = star / drawn,
                Step = _draft ? 0.2f : 0.15f,
            });
            context.Dispatch(TileSize / GroupSize, TileSize / GroupSize, 1);
        }
        context.CSUnsetUnorderedAccessViews(0, 3);
        return done;
    }

    /// <summary>What a tile costs, roughly: few rays among the stars, more at the disks, and many long ones at the photon rings.</summary>
    int Work(int tile)
    {
        var center = new Vector2(tile % Columns + 0.5f, tile / Columns + 0.5f) * TileSize;
        float a = Vector2.Distance(center, Key.A), b = Vector2.Distance(center, Key.B), half = TileSize * 0.75f;
        bool ring = Math.Min(MathF.Abs(a - 2.7f * Key.Scale), MathF.Abs(b - 2.7f * Key.Scale)) < half;
        bool close = Math.Min(a, b) < (HoleShape.Side + 2) * Key.Scale + half;
        return ring ? 60 : close ? 20 : 6;
    }

    public void Dispose() { Position.Dispose(); Data.Dispose(); Sky.Dispose(); _constants.Dispose(); }
}
