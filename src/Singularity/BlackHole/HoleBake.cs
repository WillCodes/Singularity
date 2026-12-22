using System.Runtime.CompilerServices;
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

/// <summary>All a bake depends on, in pixels of the bake.</summary>
sealed class BakeKey : IEquatable<BakeKey>
{
    public int Width { get; }
    public int Height { get; }
    /// <summary>Pixels per Schwarzschild radius.</summary>
    public float Scale { get; }
    /// <summary>Of all disks. Up is positive here.</summary>
    public float Roll { get; }
    /// <summary>Centre x and y, size (see HoleShape.MergeStart), Id.</summary>
    public Vector4[] Holes { get; }

    public BakeKey(Scene scene, IReadOnlyList<HoleView> holes, int divisor)
    {
        float scale = scene.RenderScale / divisor;
        (Width, Height) = ((scene.RenderWidth + divisor - 1) / divisor, (scene.RenderHeight + divisor - 1) / divisor);
        Scale = holes[0].DiskRadius * scale / HoleShape.OuterRadius;
        Vector2[] centers = [.. holes.Select(h => h.Center * scale)];
        Roll = RollOf(centers, Scale);
        Holes = [.. centers.Select((c, i) => new Vector4(c, centers.Take(i).Select(o => Size(Vector2.Distance(c, o) / Scale)).DefaultIfEmpty(1).Min(), holes[i].Id & 15)).Where(h => h.Z > 0.05f)];
    }

    /// <summary>
    /// The disks follow the main axis of the arrangement: a line of holes gets 0.5 sin(2 angle), which is nearly the angle while it
    /// slopes gently and returns to 0 when it stands upright; the rounder the arrangement, the less. In terms of the variances
    /// that is simply xy / (xx + yy). The addition fades it out for holes on top of each other, which have no direction.
    /// </summary>
    static float RollOf(Vector2[] centers, float scale)
    {
        var middle = centers.Aggregate((a, b) => a + b) / centers.Length;
        float mixed = centers.Average(c => (c.X - middle.X) * (middle.Y - c.Y)), all = centers.Average(c => Vector2.DistanceSquared(c, middle));
        return mixed / (all + 2 * scale * scale);
    }

    static float Size(float distance)
    {
        float t = Math.Clamp((distance - HoleShape.MergeStart) / (HoleShape.MergeEnd - HoleShape.MergeStart), 0, 1);
        return t * t * (3 - 2 * t);
    }

    public bool Equals(BakeKey? o) => o is not null && Width == o.Width && Height == o.Height && Scale == o.Scale && Roll == o.Roll && Holes.AsSpan().SequenceEqual(o.Holes);
    public override bool Equals(object? o) => Equals(o as BakeKey);
    public override int GetHashCode() => HashCode.Combine(Width, Height, Scale, Roll, Holes[0]);
}

/// <summary>
/// The traced light paths for one arrangement of holes; the packing is described in HoleBake.hlsl. Only the tiles of the picture
/// that can show a disk exist, packed row by row into textures of TilesPerRow tiles.
/// </summary>
sealed class Bake : IDisposable
{
    public const int TileSize = 32;
    const int TilesPerRow = 64, GroupsPerTile = 16;
    const int SharpSamples = 16, DraftSamples = 8;
    /// <summary>For the sharp bake: groups of 8x8 pixels per dispatch, bytes per pixel in between (Sum in HoleBake.hlsl), and per shader the most rays of a pixel in one dispatch and in all.</summary>
    const int BatchSize = 256, SumBytes = 352;
    static readonly int[] RaysPerDispatch = [40, 20, 8], MostRays = [80, 80, 48];

    [InlineArray(HoleList.Max)]
    struct HoleArray { Vector4 _first; }

    /// <summary>Matches the cbuffer in HoleBake.hlsl.</summary>
    struct Constants
    {
        public int Width, Height; public Vector2 Origin;
        public Vector4 Tilt;
        public float Scale, Step; public int Samples, Slices;
        public HoleArray Holes;
        public int Start, FirstRay, LastRay;
    }

    /// <summary>Matches BakeTile in HoleGas.hlsl; Shader and Cost, of 8x8 pixels and only roughly, are for the CPU.</summary>
    readonly record struct Tile(int X, int Y, ulong Near, int Shader, int Cost);

    static readonly int[] PlainCost = [4, 8, 24], RingCost = [20, 40, 60];

    readonly Gpu _gpu;
    readonly HoleModule _module;
    readonly ID3D11Buffer _constants, _list;
    readonly bool _draft;
    readonly int _capacity, _slices;
    Tile[] _tiles = [];
    /// <summary>The next group of 8x8 pixels, counted through all tiles, the number of groups that are under way from there, and their next ray.</summary>
    int _next, _batch, _ray;
    ID3D11Buffer? _sums;
    ID3D11UnorderedAccessView? _sumsAccess;

    public BakeKey Key { get; private set; }
    /// <summary>The rectangle of the picture around all tiles.</summary>
    public (int X, int Y, int Width, int Height) Region { get; private set; }
    public Surface Position { get; }
    public Surface Data { get; }
    public Surface Index { get; }
    /// <summary>The corner of every tile in the picture, for the vertex shader.</summary>
    public ID3D11ShaderResourceView List { get; }
    public int Tiles => _tiles.Length;
    public int Users { get; set; }
    public bool Done => _next >= _tiles.Length * GroupsPerTile;
    public long Bytes => Position.Bytes + Data.Bytes + Index.Bytes;

    /// <param name="draft">Few rays per pixel, and room for any arrangement, so that <see cref="Restart"/> can reuse the textures.</param>
    public Bake(HoleModule module, BakeKey key, bool draft)
    {
        (_module, _gpu, _draft, Key) = (module, module.Gpu, draft, key);
        Restart(key);
        int columns = (key.Width + TileSize - 1) / TileSize, all = columns * ((key.Height + TileSize - 1) / TileSize);
        _capacity = draft ? all : _tiles.Length;
        _slices = draft || key.Holes.Length > 1 ? 4 : 3;
        int width = Math.Min(_capacity, TilesPerRow) * TileSize, height = (_capacity + TilesPerRow - 1) / TilesPerRow * TileSize;
        _constants = _gpu.ConstantBuffer<Constants>();
        _list = _gpu.Device.CreateBuffer(new BufferDescription((uint)(_capacity * Unsafe.SizeOf<Tile>()), BindFlags.ShaderResource, miscFlags: ResourceOptionFlags.BufferStructured, structureByteStride: (uint)Unsafe.SizeOf<Tile>()));
        List = _gpu.Device.CreateShaderResourceView(_list);
        Position = new(_gpu, Format.R16G16_UNorm, width, height, BindFlags.UnorderedAccess, _slices);
        Data = new(_gpu, Format.R8G8B8A8_UNorm, width, height, BindFlags.UnorderedAccess, _slices);
        Index = new(_gpu, Format.R32_UInt, width, height, BindFlags.UnorderedAccess);
    }

    /// <summary>From outside for drafts only: same size, holes elsewhere.</summary>
    public void Restart(BakeKey key)
    {
        (Key, _next, _batch, _ray) = (key, 0, 0, 0);
        List<Tile> tiles = [];
        for (int y = 0; y < key.Height; y += TileSize)
        {
            for (int x = 0; x < key.Width; x += TileSize) if (Shows(new(x + TileSize / 2, y + TileSize / 2))) tiles.Add(Describe(x, y));
        }
        _tiles = [.. tiles.OrderByDescending(t => t.Cost).ThenBy(t => t.Shader)]; // One dispatch can take many alike. The dearest first, so that measured times err on the safe side.
        int left = tiles.Min(t => t.X), top = tiles.Min(t => t.Y);
        Region = (left, top, Math.Min(tiles.Max(t => t.X) + TileSize, key.Width) - left, Math.Min(tiles.Max(t => t.Y) + TileSize, key.Height) - top);
    }

    /// <summary>Whether the tile around this point touches the picture of a disk.</summary>
    bool Shows(Vector2 center)
    {
        var (sin, cos) = MathF.SinCos(Key.Roll);
        float half = TileSize / 2f * (MathF.Abs(sin) + cos) / Key.Scale, margin = half + (Key.Holes.Length > 1 ? HoleShape.GroupMargin : 0);
        foreach (var h in Key.Holes)
        {
            var d = (center - new Vector2(h.X, h.Y)) / Key.Scale;
            float u = d.X * cos - d.Y * sin, v = -d.X * sin - d.Y * cos;
            if (MathF.Abs(u) < HoleShape.Side * h.Z + margin && v > -HoleShape.Below * h.Z - margin && v < HoleShape.Above * h.Z + margin) return true;
        }
        return false;
    }

    /// <summary>
    /// Finds the holes that matter to the light of a tile. The fifth nearest and further ones count only if their disk or pull
    /// reaches here; then everything is computed.
    /// </summary>
    Tile Describe(int x, int y)
    {
        var center = new Vector2(x + TileSize / 2, y + TileSize / 2);
        float half = TileSize * 0.71f / Key.Scale;
        (int Index, float Away)[] near = [.. Key.Holes.Select((h, i) => (i, Vector2.Distance(center, new(h.X, h.Y)) / Key.Scale / h.Z)).OrderBy(h => h.Item2)];
        bool ring = near.Any(h => MathF.Abs(h.Away - 2.7f) < half / Key.Holes[h.Index].Z);
        int shader = near.Length == 1 ? 0 : near.Length <= 4 || near[4].Away - half > MathF.Max(30, 3.4f * (near[0].Away + half)) ? 1 : 2;
        ulong packed = 0;
        for (int i = 0; i < HoleList.Max; i++) packed |= (ulong)(i < near.Length ? near[i].Index : near.Length) << 4 * i; // The place after the last is unused.
        return new(x, y, packed, shader, (ring ? RingCost : PlainCost)[shader]);
    }

    /// <summary>Traces groups of pixels until about this much work is done, at least one, and returns how much of it was new pixels: for the rest, further rays of pixels under way, the estimate is too high. The unit is that of Tile.Cost.</summary>
    public int Advance(int work)
    {
        var context = _gpu.Context;
        if (_next == 0 && _ray == 0)
        {
            var list = new Tile[_capacity]; // The whole buffer has to be written.
            _tiles.CopyTo(list, 0);
            context.UpdateSubresource(list, _list);
            if (!_draft)
            {
                _sums = _gpu.Device.CreateBuffer(new BufferDescription(BatchSize * 64 * SumBytes, BindFlags.UnorderedAccess, miscFlags: ResourceOptionFlags.BufferStructured, structureByteStride: SumBytes));
                _sumsAccess = _gpu.Device.CreateUnorderedAccessView(_sums);
            }
        }
        context.CSSetConstantBuffer(0, _constants);
        context.CSSetShaderResource(0, List);
        context.CSSetUnorderedAccessViews(0, [Position.Access!, Data.Access!, Index.Access!, _sumsAccess!]);
        var (sinRoll, cosRoll) = MathF.SinCos(Key.Roll);
        var (sinUp, cosUp) = MathF.SinCos(HoleShape.Elevation);
        var origin = new Vector2(Key.Holes.Average(h => h.X), Key.Holes.Average(h => h.Y));
        var constants = new Constants
        {
            Width = Key.Width, Height = Key.Height, Origin = origin, Scale = Key.Scale, Step = !_draft ? 0.15f : Key.Holes.Length > 4 ? 0.27f : 0.2f,
            Tilt = new(cosRoll, sinRoll, cosUp, sinUp), Samples = _draft ? DraftSamples : SharpSamples, Slices = _slices,
        };
        for (int i = 0; i < HoleList.Max; i++)
        {
            constants.Holes[i] = i < Key.Holes.Length && Key.Holes[i] is var h ? new((h.X - origin.X) / Key.Scale, (origin.Y - h.Y) / Key.Scale, h.Z, h.W) : new(1e4f, 1e4f, 0, 0);
        }

        int done = 0, started = 0;
        while (!Done)
        {
            // One dispatch for all that is alike: the GPU does not overlap dispatches, and small ones would leave it idle.
            var tile = _tiles[_next / GroupsPerTile];
            if (_ray == 0)
            {
                int end = _next / GroupsPerTile + 1;
                while (end < _tiles.Length && _tiles[end].Shader == tile.Shader && _tiles[end].Cost == tile.Cost) end++;
                _batch = Math.Min(end * GroupsPerTile - _next, _draft ? 65535 : Math.Clamp(work / tile.Cost, 1, BatchSize));
            }
            int cost = _batch * tile.Cost, rays = RaysPerDispatch[tile.Shader];
            if (_ray >= SharpSamples && tile.Cost == PlainCost[tile.Shader]) cost /= 4; // Few pixels need more rays there.
            if (done > 0 && done + cost > work) break;
            bool last = _draft || _ray + rays >= MostRays[tile.Shader];
            (constants.Start, constants.FirstRay, constants.LastRay) = (_next, _ray, last ? 0 : _ray + rays);
            _gpu.Update(_constants, constants);
            context.CSSetShader(_module.Bakes[tile.Shader].GetAwaiter().GetResult());
            context.Dispatch((uint)_batch, 1, 1);
            done += cost;
            if (_ray == 0) started += cost;
            (_next, _ray) = last ? (_next + _batch, 0) : (_next, _ray + rays);
        }
        if (Done) ReleaseSums();
        context.CSUnsetUnorderedAccessViews(0, 4);
        context.CSUnsetShaderResource(0);
        return started;
    }

    void ReleaseSums() { _sumsAccess?.Dispose(); _sums?.Dispose(); (_sumsAccess, _sums) = (null, null); }

    public void Dispose() { Position.Dispose(); Data.Dispose(); Index.Dispose(); List.Dispose(); _list.Dispose(); _constants.Dispose(); ReleaseSums(); }
}
