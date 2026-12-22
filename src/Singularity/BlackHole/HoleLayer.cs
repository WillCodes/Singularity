using Singularity.Rendering;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Singularity.BlackHole;

/// <summary>Matches the cbuffer in HoleFrame.hlsl.</summary>
struct FrameConstants
{
    public Vector4 Region, Phase0, Phase1, Torn0, Torn1;
    public Vector3 Light; public float Power;
    public int PixelsX, PixelsY, PixelsWidth, PixelsHeight;
    public Vector4 Stroke;
    public Vector2 Stir; public float Decay, Blend;
    public float WakeSize, Aspect, Haze, GlowPower;
    public float Chaos, Wild, StrandTime; public int HoleCount;
    public Vector2 Drift; public int ShockCount; public float Unit;
    public Vector4 Tilt;
    public HoleArray Holes;
    public ShockArray Fronts, Powers, Bursts;
    public int BurstCount, Loose;

    [System.Runtime.CompilerServices.InlineArray(HoleList.Max)] public struct HoleArray { Vector4 _first; }
    [System.Runtime.CompilerServices.InlineArray(Shock.Max)] public struct ShockArray { Vector4 _first; }
}

/// <summary>The background of one display.</summary>
sealed class HoleLayer(App app, HoleModule module, Scene scene) : IHoleLayer
{
    /// <summary>A bake while a hole is dragged, and while the sharp one is not ready, has 1 / DraftDivisor of the resolution.</summary>
    static int DraftDivisor(Frame frame) => frame.Holes.Count > 2 ? 3 : 2;
    /// <summary>GPU milliseconds per frame for a sharp bake, so that the desktop stays smooth meanwhile.</summary>
    const double BakeBudget = 3;
    /// <summary>Seconds a copy of the gas pattern lives, and for how long it was already sheared when it starts. In time of the gas, which runs faster with DiskSpeed.</summary>
    const double PatternLife = 16, PatternAge = 5;
    /// <summary>Seconds after the last movement when the wake is over, and how fast it fades.</summary>
    const float WakeLife = 1.5f, WakeFade = 0.33f;

    readonly List<Surface> _glow = [];
    readonly Surface?[] _wake = new Surface?[2];
    Surface? _disk;
    Bake? _sharp, _draft;
    GpuTimer? _bakeTimer, _frameTimer, _draftTimer;
    double _bakeCost, _longestStep;
    int _bakeSteps;
    int _workPerFrame;
    float _wakeAge;
    readonly GasCopy[] _gas = [new(0, PatternLife, PatternAge), new(1000.5, PatternLife, PatternAge)];
    /// <summary>The turbulent gas is replaced sooner, before the orbits comb its threads into parallel lines.</summary>
    readonly GasCopy[] _torn = [new(0.25, TornLife, TornAge), new(1000.75, TornLife, TornAge)];
    const double TornLife = 11, TornAge = 1;
    /// <summary>Strands that have left the disk, over the whole picture. Exists while there are any.</summary>
    Surface? _loose;
    /// <summary>Time of the gas as a fraction of StrandPeriod, after which every strand is back where it was.</summary>
    double _strandTime = HoleDebug.TimeOffset / StrandPeriod % 1;
    const double StrandPeriod = 4096; // As in HoleStrand.hlsl.
    /// <summary>At full Chaos, per hole; and vertices of one.</summary>
    const int Strands = 240, BurstStrands = 110, StrandVertices = 2 * 29;
    readonly List<double> _frameCosts = [];

    public void CreateResources(Gpu gpu)
    {
        _bakeTimer = new(gpu);
        if (HoleDebug.Timing) (_frameTimer, _draftTimer) = (new(gpu), new(gpu));
        (_workPerFrame, _wakeAge) = (1000, WakeLife);
    }

    public void ReleaseResources()
    {
        module.Return(_sharp);
        _draft?.Dispose(); _bakeTimer?.Dispose(); _frameTimer?.Dispose(); _draftTimer?.Dispose();
        (_sharp, _draft, _bakeTimer, _frameTimer, _draftTimer) = (null, null, null, null, null);
        ReleaseSurfaces();
    }

    void ReleaseSurfaces()
    {
        foreach (var s in _glow) s.Dispose();
        _glow.Clear();
        _disk?.Dispose(); _loose?.Dispose(); _wake[0]?.Dispose(); _wake[1]?.Dispose();
        (_disk, _loose, _wake[0], _wake[1]) = (null, null, null, null);
    }

    public void SurfaceChanged()
    {
        ReleaseSurfaces();
        _wakeAge = WakeLife;
        // The glow: a quarter of the picture, and ever smaller copies that spread it further.
        for (int size = 4; size == 4 || Math.Min(scene.RenderWidth, scene.RenderHeight) / size >= 3; size *= 2)
        {
            _glow.Add(new(module.Gpu, Format.R16G16B16A16_Float, scene.RenderWidth / size, scene.RenderHeight / size, BindFlags.RenderTarget));
        }
    }

    public void Draw(Frame frame)
    {
        var context = module.Gpu.Context;
        var target = module.Gpu.Target;
        foreach (var copy in _gas) copy.Advance(frame.Dt, frame.Settings.DiskSpeed);
        foreach (var copy in _torn) copy.Advance(frame.Dt, frame.Settings.DiskSpeed);
        _strandTime = (_strandTime + frame.Dt * frame.Settings.DiskSpeed / StrandPeriod) % 1;
        var bake = Prepare(frame);
        _frameTimer?.Begin();

        if (_disk is null || _disk.Width != bake.Region.Width || _disk.Height != bake.Region.Height)
        {
            _disk?.Dispose();
            _disk = new(module.Gpu, Format.R16G16B16A16_Float, bake.Region.Width, bake.Region.Height, BindFlags.RenderTarget);
        }
        float haze = frame.Settings.Haze, unit = bake.Key.Scale * scene.RenderWidth / bake.Key.Width;
        var constants = Describe(frame, bake);
        constants.GlowPower = GlowWeight(0);
        bool wake = StirWake(frame, ref constants);
        module.Gpu.Update(module.Constants, constants);
        context.PSSetConstantBuffer(0, module.Constants);
        context.PSSetSamplers(0, module.Samplers);

        if (wake)
        {
            (_wake[0], _wake[1]) = (_wake[1], _wake[0]);
            context.PSSetShaderResource(3, _wake[1]!.Source);
            Pass(_wake[0]!, module.Wake);
            context.OMSetRenderTargets(_disk.Target!); // A texture cannot be read while it is still the target.
            context.PSSetShaderResource(6, _wake[0]!.Source);
        }

        context.PSSetShaderResource(0, bake.Position.Source);
        context.PSSetShaderResource(1, bake.Data.Source);
        context.PSSetShaderResource(2, module.Gas.Source);
        context.PSUnsetShaderResource(3);
        context.PSSetShaderResource(4, bake.Index.Source);
        context.PSSetShaderResource(8, module.Torn.Source);
        context.OMSetRenderTargets(_disk.Target!);
        context.ClearRenderTargetView(_disk.Target!, default);
        context.RSSetViewport(0, 0, _disk.Width, _disk.Height);
        context.IASetInputLayout(null);
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        context.VSSetShader(module.Tile);
        context.VSSetConstantBuffer(0, module.Constants);
        context.VSSetShaderResource(7, bake.List);
        context.PSSetShader(wake ? module.DiskWake : module.Disk);
        context.DrawInstanced(6, (uint)bake.Tiles, 0, 0);

        int strands = (int)MathF.Ceiling(Strands * constants.Wild) * constants.HoleCount;
        if (constants.Loose != 0)
        {
            _loose ??= new(module.Gpu, Format.R11G11B10_Float, scene.RenderWidth, scene.RenderHeight, BindFlags.RenderTarget);
            context.OMSetRenderTargets(_loose.Target!);
            context.ClearRenderTargetView(_loose.Target!, default);
            context.RSSetViewport(0, 0, _loose.Width, _loose.Height);
            context.RSSetState(module.BothSides);
            context.OMSetBlendState(module.Add, new Color4(1, 1, 1, 1));
            context.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
            context.VSSetShader(module.Strand);
            context.PSSetShader(module.StrandLight);
            if (strands > 0) context.DrawInstanced(StrandVertices, (uint)strands, 0, 0);
            if (constants.BurstCount > 0)
            {
                context.VSSetShader(module.Burst);
                context.DrawInstanced(StrandVertices, (uint)(BurstStrands * constants.BurstCount), 0, 0);
            }
            context.OMSetBlendState(null);
            context.RSSetState(null);
        }
        else { _loose?.Dispose(); _loose = null; }

        context.OMSetRenderTargets(_glow[0].Target!);
        context.PSSetShaderResource(3, _disk.Source);
        if (_loose is not null) context.PSSetShaderResource(9, _loose.Source);
        Pass(_glow[0], module.First);
        for (int i = 1; i < _glow.Count; i++) Spread(i - 1, i, module.Down);
        for (int i = _glow.Count - 1; i > 0; i--)
        {
            context.OMSetBlendState(module.Add, new Color4(GlowWeight(i) / GlowWeight(i - 1)));
            Spread(i, i - 1, module.Up);
        }
        context.OMSetBlendState(null);

        context.OMSetRenderTargets(target);
        context.RSSetViewport(0, 0, scene.RenderWidth, scene.RenderHeight);
        context.PSSetShaderResource(5, _glow[0].Source);
        module.Gpu.DrawFullscreen(wake ? module.CompositeWake : module.Composite);
        context.PSUnsetShaderResources(0, 10); // They are drawn into again in the next frame.
        _frameTimer?.End(wake ? 1 : 0);
        if (_frameTimer is not null) Report(bake);

        // How much of a level ends up in the picture. The haze takes most from those that spread the light by about the size of a
        // shadow, so it surrounds a small hole as it does a large one; the coarsest is for it alone.
        float GlowWeight(int level)
        {
            float octaves = MathF.Log2(4 * (1 << level) / unit / 2.5f);
            return (Math.Min(_glow[level].Width, _glow[level].Height) < 6 ? 0 : 0.125f) + haze * 1.6f * MathF.Exp(-octaves * octaves / (octaves < 0 ? 6 : 2));
        }
        void Spread(int from, int to, ID3D11PixelShader shader)
        {
            context.PSUnsetShaderResource(5);
            context.OMSetRenderTargets(_glow[to].Target!);
            context.PSSetShaderResource(5, _glow[from].Source);
            Pass(_glow[to], shader);
        }
        void Pass(Surface to, ID3D11PixelShader shader)
        {
            context.OMSetRenderTargets(to.Target!);
            context.RSSetViewport(0, 0, to.Width, to.Height);
            module.Gpu.DrawFullscreen(shader);
        }
    }

    // ----- Bake

    /// <summary>The bake to show now. A change shows a draft at once; the sharp one then grows a few tiles per frame and takes over when complete.</summary>
    Bake Prepare(Frame frame)
    {
        var key = new BakeKey(scene, frame.Holes, 1);
        bool dragging = scene.Holes.Dragging;
        if (_sharp is not null && (!_sharp.Key.Equals(key) || dragging)) { module.Return(_sharp); _sharp = null; }
        if (!dragging)
        {
            if (_sharp is null) (_bakeCost, _longestStep, _bakeSteps) = (0, 0, 0);
            _sharp ??= module.Take(key);
            if (!_sharp.Done) Continue(_sharp);
            if (_sharp.Done) { _draft?.Dispose(); _draft = null; return _sharp; }
            scene.RequestRedraw(); // Also finish while paused.
        }

        var draftKey = new BakeKey(scene, frame.Holes, DraftDivisor(frame));
        if (_draft is null || _draft.Key.Width != draftKey.Width || _draft.Key.Height != draftKey.Height)
        {
            _draft?.Dispose();
            _draft = new(module, draftKey, draft: true);
        }
        else if (!_draft.Key.Equals(draftKey)) _draft.Restart(draftKey);
        if (!_draft.Done)
        {
            _draftTimer?.Begin();
            _draft.Advance(int.MaxValue);
            _draftTimer?.End();
        }
        return _draft;
    }

    void Continue(Bake bake)
    {
        if (app.IsShot && !HoleDebug.LiveBake)
        {
            while (!bake.Done) { Timed(bake, 5000); module.Gpu.Context.Flush(); }
            return;
        }
        ReadBakeTimer();
        Timed(bake, _workPerFrame);
    }

    void Timed(Bake bake, int work)
    {
        _bakeTimer!.Begin();
        _bakeTimer.End(bake.Advance(work));
    }

    /// <summary>Adjusts the work per frame to the budget: at once if it took too long, a little if it was quick.</summary>
    void ReadBakeTimer()
    {
        while (_bakeTimer!.TryRead(out double ms, out int work))
        {
            if (ms > BakeBudget) _workPerFrame = Math.Max(1, Math.Min(_workPerFrame, (int)(_workPerFrame * BakeBudget / ms)));
            else if (ms < BakeBudget * 0.6 && work > _workPerFrame / 2) _workPerFrame = Math.Min(4500, _workPerFrame * 5 / 4 + 1);
            _bakeCost += ms;
            _bakeSteps++;
            _longestStep = Math.Max(_longestStep, ms);
        }
    }

    // ----- Frame

    /// <summary>
    /// One of the two copies of the gas pattern that replace each other. Everything only ever moves on by small amounts, so a
    /// new speed never makes the picture jump, and in double precision it is as good after a month as after a minute.
    /// </summary>
    sealed class GasCopy
    {
        readonly double _life, _age;
        double _cycle, _sheared;

        public GasCopy(double cycle, double life, double age)
        {
            (_life, _age) = (life, age);
            _cycle = cycle + HoleDebug.TimeOffset / life;
            _sheared = _cycle % 1 * life + age;
        }

        public void Advance(double seconds, double speed)
        {
            // Fast gas lives longer, or the copies would replace each other so quickly that it shows; not in proportion, because
            // it winds up into ever finer rings meanwhile.
            double before = Math.Floor(_cycle), life = _life * Math.Sqrt(speed);
            _sheared += seconds * speed;
            _cycle += seconds * speed / life;
            if (Math.Floor(_cycle) != before) _sheared = _cycle % 1 * life + _age; // It is invisible now.
        }

        public Vector4 Constants
        {
            get
            {
                double number = Math.Floor(_cycle);
                return new((float)_sheared, (float)Math.Sin(Math.PI * (_cycle - number)), (float)(number * 0.6180339887 % 1), (float)(number * 0.7548776662 % 1));
            }
        }
    }

    FrameConstants Describe(Frame frame, Bake bake)
    {
        var color = frame.Settings.LightColor.ToLinear();
        float strongest = MathF.Max(color.X, MathF.Max(color.Y, color.Z));
        var constants = new FrameConstants
        {
            Region = new((float)bake.Region.X / bake.Key.Width, (float)bake.Region.Y / bake.Key.Height, (float)bake.Region.Width / bake.Key.Width, (float)bake.Region.Height / bake.Key.Height),
            Phase0 = _gas[0].Constants, Phase1 = _gas[1].Constants, Torn0 = _torn[0].Constants, Torn1 = _torn[1].Constants,
            // A dark colour dims the light, but never so far that the hole is lost.
            Light = strongest > 0.001f ? color / strongest : Vector3.One, Power = 0.25f + 0.75f * MathF.Sqrt(strongest),
            PixelsX = bake.Region.X, PixelsY = bake.Region.Y, PixelsWidth = bake.Region.Width, PixelsHeight = bake.Region.Height,
            Aspect = (float)scene.RenderWidth / scene.RenderHeight, Haze = frame.Settings.Haze, Chaos = MathF.Min(1, frame.Settings.Chaos), Wild = Math.Clamp((frame.Settings.Chaos - 0.5f) / 1.5f, 0, 1), StrandTime = (float)_strandTime,
            Drift = new((float)(_strandTime * 61 % 1), (float)(_strandTime * 97 % 1)), // Whole numbers, so it starts again without a jump.
            HoleCount = bake.Key.Holes.Length, Unit = bake.Key.Scale / bake.Key.Height,
            Tilt = new(MathF.Cos(bake.Key.Roll), MathF.Sin(bake.Key.Roll), MathF.Cos(HoleShape.Elevation), MathF.Sin(HoleShape.Elevation)),
        };
        for (int i = 0; i < bake.Key.Holes.Length; i++)
        {
            var hole = bake.Key.Holes[i];
            constants.Holes[i] = new(hole.X / bake.Key.Height, hole.Y / bake.Key.Height, hole.Z, hole.W);
        }
        // A wave starts at the edge of the shadow and grows as if it came closer at a steady speed: ever faster, and past every edge
        // of the display before WaveLife. Radius and its inverse are in HoleFrame.hlsl as well.
        float shadow = 2.6f * frame.Holes[0].DiskRadius / HoleShape.OuterRadius / scene.Height;
        for (int i = scene.Shocks.Count - 1; i >= 0; i--) // The youngest first: the old ones have no wave any more, only strands.
        {
            var shock = scene.Shocks[i];
            int n = constants.BurstCount++;
            float age = MathF.Max(0, shock.Age), rise = MathF.Min(1, age / 0.05f), breath = MathF.Min(0, shock.Age) / Shock.Breath + 1;
            float ring = 1.45f * age; // Faster than all the rest, which stays long enough to be seen.
            bool gone = ring >= 1.85f; // Beyond the edges of any display.
            float radius = gone ? 0 : (0.95f + 3 * ring) / (1 - ring / 1.9f);
            constants.Fronts[n] = new(shock.Center / scene.Height, shadow * radius, shadow * (0.13f + 0.1f * radius));
            // The light gathers at the edge of the shadow, and then it bursts.
            float flash = shock.Age < 0 ? 0.3f * breath * breath : MathF.Max(0.3f, rise) * MathF.Exp(-age / 0.2f);
            constants.Powers[n] = new(gone ? 0 : shock.Strength * rise * (0.3f + 0.7f * MathF.Exp(-age / 0.7f)), shock.Strength * flash, shadow, shock.Number * 0.618034f % 1);
            constants.Bursts[n] = new(shock.Age, shock.Number, shock.Strength, MathF.Pow(shock.Strength, 0.45f) * MathF.Pow(MathF.Max(0, 1 - age / 1.8f), 0.8f));
            if (age < Shock.WaveLife) constants.ShockCount = n + 1;
        }
        constants.Loose = constants.Wild > 0 || constants.BurstCount > 0 ? 1 : 0;
        return constants;
    }

    /// <summary>Adds the pointer's movement to the wake. False when there is none, and then it costs nothing.</summary>
    bool StirWake(Frame frame, ref FrameConstants constants)
    {
        float effect = frame.Settings.MouseEffect;
        // Skipped while paused as well; a wake cut off by a pause is not resumed.
        if (effect == 0 || frame.Paused || app.Tools.Active is Tool.Pen or Tool.Eraser) { _wakeAge = WakeLife; return false; }
        var cursor = scene.Cursor;
        float speed = cursor.Velocity.Length() / scene.Height; // Picture heights per second.
        bool moving = cursor.Inside && speed > 0.01f;
        bool settled = _wakeAge >= WakeLife;
        if (settled && !moving) return false;
        if (settled)
        {
            int height = 160, width = Math.Clamp((int)(height * constants.Aspect), 16, 1024);
            for (int i = 0; i < 2; i++)
            {
                _wake[i] ??= new(module.Gpu, Format.R16G16B16A16_Float, width, height, BindFlags.RenderTarget);
                module.Gpu.Context.ClearRenderTargetView(_wake[i]!.Target!, default);
            }
        }
        _wakeAge = moving ? 0 : _wakeAge + frame.Dt;
        float strength = moving ? MathF.Pow(effect, 0.6f) * (1 - MathF.Exp(-speed / 0.7f)) : 0;
        constants.Stroke = new Vector4(cursor.Previous, cursor.Position.X, cursor.Position.Y) / scene.Height;
        constants.Stir = new Vector2(0.065f, 2.2f) * strength;
        constants.Decay = MathF.Exp(-frame.Dt / WakeFade);
        constants.Blend = moving ? 1 - MathF.Exp(-frame.Dt * 60) : 0;
        constants.WakeSize = 0.09f;
        return true;
    }

    // ----- Debug

    void Report(Bake bake)
    {
        while (_frameTimer!.TryRead(out double ms, out int wake))
        {
            if (wake == 0) _frameCosts.Add(ms);
            else Log.Write($"Hole {scene.Display.Name}: wake frame {ms:0.000} ms GPU");
        }
        while (_draftTimer!.TryRead(out double ms, out _)) Log.Write($"Hole {scene.Display.Name}: draft {ms:0.0} ms GPU");
        ReadBakeTimer();
        if (_frameCosts.Count < 60) return;
        _frameCosts.Sort();
        long shared = module.Gas.Bytes + module.Torn.Bytes, own = _disk!.Bytes + (_loose?.Bytes ?? 0) + _glow.Sum(g => g.Bytes) + _wake.Sum(w => w?.Bytes ?? 0);
        Log.Write($"Hole {scene.RenderWidth}x{scene.RenderHeight}: frame {_frameCosts[^1]:0.000} max, {_frameCosts[_frameCosts.Count / 2]:0.000} median, {_frameCosts[0]:0.000} min ms GPU; "
            + $"bake {_bakeCost:0.0} ms GPU in {_bakeSteps} steps of up to {_longestStep:0.0}; textures {(bake.Bytes + shared + own) / 1e6:0} MB (bake {bake.Bytes / 1e6:0}, disk and glow {own / 1e6:0}, gas {shared / 1e6:0})");
        _frameCosts.Clear();
    }
}
