using System.Diagnostics;
using Singularity.Rendering;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Singularity.BlackHole;

/// <summary>Shaders, the gas texture and the bakes, which scenes of equal size with equal holes share. The pictures come from <see cref="HoleLayer"/>.</summary>
sealed class HoleModule(App app) : IHoleModule
{
    readonly List<Bake> _bakes = [];
    readonly List<IDisposable> _resources = [];
    Gpu? _gpu;

    public Gpu Gpu => _gpu!;
    /// <summary>For a single hole, up to four and up to twelve. They take a second or more to compile, so that happens in the background; using one waits for it.</summary>
    public Task<ID3D11ComputeShader>[] Bakes { get; private set; } = [];
    public ID3D11VertexShader Tile { get; private set; } = null!;
    public ID3D11PixelShader Disk { get; private set; } = null!;
    public ID3D11PixelShader DiskWake { get; private set; } = null!;
    public ID3D11PixelShader First { get; private set; } = null!;
    public ID3D11PixelShader Down { get; private set; } = null!;
    public ID3D11PixelShader Up { get; private set; } = null!;
    public ID3D11PixelShader Composite { get; private set; } = null!;
    public ID3D11PixelShader CompositeWake { get; private set; } = null!;
    public ID3D11PixelShader Wake { get; private set; } = null!;
    public ID3D11Buffer Constants { get; private set; } = null!;
    public ID3D11SamplerState[] Samplers { get; private set; } = [];
    /// <summary>Adds the source times the blend factor.</summary>
    public ID3D11BlendState Add { get; private set; } = null!;
    /// <summary>Strands that fly off.</summary>
    public ID3D11VertexShader Strand { get; private set; } = null!;
    /// <summary>The same, torn off by a shock wave.</summary>
    public ID3D11VertexShader Burst { get; private set; } = null!;
    public ID3D11PixelShader StrandLight { get; private set; } = null!;
    public ID3D11RasterizerState BothSides { get; private set; } = null!;
    public Surface Gas { get; private set; } = null!;
    public Surface Torn { get; private set; } = null!;

    public IHoleLayer CreateLayer(Scene scene) => new HoleLayer(app, this, scene);

    public void CreateResources(Gpu gpu)
    {
        _gpu = gpu;
        T Own<T>(T resource) where T : IDisposable { _resources.Add(resource); return resource; }
        ID3D11PixelShader Frame(string entry) => Own(gpu.PixelShader("HoleFrame.hlsl", entry));
        Bakes = [.. new[] { "HoleBake.hlsl", "HoleBakeFour.hlsl", "HoleBakeTwelve.hlsl" }.Select(file => Task.Run(() =>
        {
            long start = Stopwatch.GetTimestamp();
            var shader = gpu.ComputeShader(file, "CSBake");
            if (HoleDebug.Timing) Log.Write($"Hole: {file} compiled in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:0} ms");
            return shader;
        }))];
        Tile = Own(gpu.VertexShader("HoleFrame.hlsl", "VSTile"));
        (Disk, DiskWake, Composite, CompositeWake) = (Frame("PSDisk"), Frame("PSDiskWake"), Frame("PSComposite"), Frame("PSCompositeWake"));
        (First, Down, Up, Wake) = (Frame("PSFirst"), Frame("PSDown"), Frame("PSUp"), Frame("PSWake"));
        (Strand, Burst, StrandLight) = (Own(gpu.VertexShader("HoleStrand.hlsl", "VSStrand")), Own(gpu.VertexShader("HoleStrand.hlsl", "VSBurst")), Own(gpu.PixelShader("HoleStrand.hlsl", "PSStrand")));
        BothSides = Own(gpu.Device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid)));
        Constants = Own(gpu.ConstantBuffer<FrameConstants>());
        Add = Own(gpu.Device.CreateBlendState(new BlendDescription(Blend.BlendFactor, Blend.One)));
        ID3D11SamplerState Sampler(Filter filter, TextureAddressMode mode, uint anisotropy = 1) =>
            Own(gpu.Device.CreateSamplerState(new SamplerDescription(filter, mode, mode, mode, 0, anisotropy, ComparisonFunction.Never, new Color4(0, 0, 0, 0), 0, float.MaxValue)));
        Samplers = [Sampler(Filter.MinMagMipLinear, TextureAddressMode.Clamp), Sampler(Filter.Anisotropic, TextureAddressMode.Wrap, 6), Sampler(Filter.MinMagMipLinear, TextureAddressMode.Border)];

        Surface Noise(string entry)
        {
            var surface = Own(new Surface(gpu, Format.R8G8_UNorm, 2048, 1024, BindFlags.RenderTarget, mips: true));
            using var draw = gpu.PixelShader("HoleNoise.hlsl", entry);
            gpu.Context.OMSetRenderTargets(surface.Target!);
            gpu.Context.RSSetViewport(0, 0, surface.Width, surface.Height);
            gpu.DrawFullscreen(draw);
            gpu.Context.ClearState();
            gpu.Context.GenerateMips(surface.Source);
            return surface;
        }
        (Gas, Torn) = (Noise("PSNoise"), Noise("PSTorn"));
    }

    public void ReleaseResources()
    {
        foreach (var bake in _bakes) bake.Dispose(); // Empty already, unless a layer failed to give one back.
        foreach (var r in _resources) r.Dispose();
        foreach (var shader in Bakes) try { shader.Result.Dispose(); } catch (AggregateException) { } // It failed, as whoever used it knows.
        _bakes.Clear(); _resources.Clear(); Bakes = [];
        _gpu = null;
    }

    /// <summary>The bake for these holes, perhaps unfinished. Give it back with <see cref="Return"/>.</summary>
    public Bake Take(BakeKey key)
    {
        var bake = _bakes.Find(b => b.Key.Equals(key));
        if (bake is null) _bakes.Add(bake = new Bake(this, key, draft: false));
        bake.Users++;
        return bake;
    }

    public void Return(Bake? bake)
    {
        if (bake is null || --bake.Users > 0) return;
        _bakes.Remove(bake);
        bake.Dispose();
    }
}
