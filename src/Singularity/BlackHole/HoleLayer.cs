using Singularity.Rendering;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Singularity.BlackHole;

/// <summary>Matches the cbuffer in HoleFrame.hlsl.</summary>
struct FrameConstants
{
    public Vector4 Region, Phase0, Phase1;
    public Vector3 Light; public float Power;
    public Vector2 Holes; public float Range, Aspect;
    public Vector4 Stroke;
    public Vector2 Stir; public float Decay, Blend;
    public float WakeSize;
}

/// <summary>The background of one display.</summary>
sealed class HoleLayer(App app, HoleModule module, Scene scene) : IHoleLayer
{
    /// <summary>A bake while a hole is dragged, and while the sharp one is not ready, has 1 / DraftDivisor of the resolution.</summary>
    const int DraftDivisor = 3;
    /// <summary>GPU milliseconds per frame for a sharp bake, so that the desktop stays smooth meanwhile.</summary>
    const double BakeBudget = 3;
    /// <summary>Seconds a copy of the gas pattern lives, and for how long it was already sheared when it starts.</summary>
    const double PatternLife = 16, PatternAge = 5;
    /// <summary>Seconds after the last movement when the wake is over, and how fast it fades.</summary>
    const float WakeLife = 1.5f, WakeFade = 0.33f;

    readonly List<Surface> _glow = [];
    readonly Surface?[] _wake = new Surface?[2];
    Surface? _disk;
    Bake? _sharp, _draft;
    GpuTimer? _bakeTimer, _frameTimer, _draftTimer;
    double _workCost, _bakeCost, _longestStep;
    int _bakeSteps;
    int _workPerFrame;
    float _wakeAge;
    readonly List<double> _frameCosts = [];

    public void CreateResources(Gpu gpu)
    {
        _bakeTimer = new(gpu);
        if (HoleDebug.Timing) (_frameTimer, _draftTimer) = (new(gpu), new(gpu));
        (_workPerFrame, _workCost, _wakeAge) = (40, 0, WakeLife);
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
        _disk?.Dispose(); _wake[0]?.Dispose(); _wake[1]?.Dispose();
        (_disk, _wake[0], _wake[1]) = (null, null, null);
    }

    public void SurfaceChanged()
    {
        ReleaseSurfaces();
        _wakeAge = WakeLife;
        // The glow: a quarter of the picture, and ever smaller copies that spread it further.
        for (int size = 4; size == 4 || Math.Min(scene.RenderWidth, scene.RenderHeight) / size >= 6; size *= 2)
        {
            _glow.Add(new(module.Gpu, Format.R11G11B10_Float, scene.RenderWidth / size, scene.RenderHeight / size, BindFlags.RenderTarget));
        }
    }

    public void Draw(Frame frame)
    {
        var context = module.Gpu.Context;
        var target = module.Gpu.Target;
        var bake = Prepare(frame);
        _frameTimer?.Begin();

        if (_disk is null || _disk.Width != bake.Region.Width || _disk.Height != bake.Region.Height)
        {
            _disk?.Dispose();
            _disk = new(module.Gpu, Format.R16G16B16A16_Float, bake.Region.Width, bake.Region.Height, BindFlags.RenderTarget);
        }
        var constants = Describe(frame, bake);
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
        Pass(_disk, wake ? module.DiskWake : module.Disk);

        context.OMSetRenderTargets(_glow[0].Target!);
        context.PSSetShaderResource(3, _disk.Source);
        Pass(_glow[0], module.First);
        for (int i = 1; i < _glow.Count; i++) Spread(i - 1, i, module.Down);
        context.OMSetBlendState(module.Add);
        for (int i = _glow.Count - 1; i > 0; i--) Spread(i, i - 1, module.Up);
        context.OMSetBlendState(null);

        context.OMSetRenderTargets(target);
        context.RSSetViewport(0, 0, scene.RenderWidth, scene.RenderHeight);
        context.PSSetShaderResource(4, bake.Sky.Source);
        context.PSSetShaderResource(5, _glow[0].Source);
        module.Gpu.DrawFullscreen(wake ? module.CompositeWake : module.Composite);
        context.PSUnsetShaderResources(0, 7); // They are drawn into again in the next frame.
        _frameTimer?.End(wake ? 1 : 0);
        if (_frameTimer is not null) Report(bake);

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
        var key = BakeKey.For(scene, frame.Holes, 1);
        bool dragging = scene.Holes.Dragging;
        if (_sharp is not null && (_sharp.Key != key || dragging)) { module.Return(_sharp); _sharp = null; }
        if (!dragging) 
        {
            if (_sharp is null) (_bakeCost, _longestStep, _bakeSteps) = (0, 0, 0);
            _sharp ??= module.Take(key);
            if (!_sharp.Done) Continue(_sharp);
            if (_sharp.Done) { _draft?.Dispose(); _draft = null; return _sharp; }
            scene.RequestRedraw(); // Also finish while paused.
        }

        var draftKey = BakeKey.For(scene, frame.Holes, DraftDivisor);
        if (_draft is null || _draft.Key.Width != draftKey.Width || _draft.Key.Height != draftKey.Height)
        {
            _draft?.Dispose();
            _draft = new(module.Gpu, module.BakeShader, draftKey, draft: true);
        }
        else if (_draft.Key != draftKey) _draft.Restart(draftKey);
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
            while (!bake.Done) { Timed(bake, 400); module.Gpu.Context.Flush(); }
            return;
        }
        ReadBakeTimer();
        if (_workCost > 0) _workPerFrame = (int)Math.Clamp(BakeBudget / _workCost, 1, _workPerFrame * 1.5 + 1);
        Timed(bake, _workPerFrame);
    }

    void Timed(Bake bake, int work)
    {
        _bakeTimer!.Begin();
        _bakeTimer.End(bake.Advance(work));
    }

    void ReadBakeTimer()
    {
        while (_bakeTimer!.TryRead(out double ms, out int work)) { _workCost = Math.Max(ms / work, _workCost * 0.9); // Quick to slow down, slow to speed up.
            _bakeCost += ms; _bakeSteps++; _longestStep = Math.Max(_longestStep, ms); }
    }

    // ----- Frame

    FrameConstants Describe(Frame frame, Bake bake)
    {
        // Time only enters as a phase, computed in double precision, so the picture is as good after a month as after a minute.
        double time = (frame.Time + HoleDebug.TimeOffset) / PatternLife;
        Vector4 Phase(double t)
        {
            double cycle = Math.Floor(t), phase = t - cycle;
            return new((float)(phase * PatternLife + PatternAge), (float)Math.Sin(Math.PI * phase), (float)(cycle * 0.6180339887 % 1), (float)(cycle * 0.7548776662 % 1));
        }
        var color = frame.Settings.LightColor.ToLinear();
        float strongest = MathF.Max(color.X, MathF.Max(color.Y, color.Z));
        return new()
        {
            Region = new((float)bake.Region.X / bake.Key.Width, (float)bake.Region.Y / bake.Key.Height, (float)bake.Region.Width / bake.Key.Width, (float)bake.Region.Height / bake.Key.Height),
            Phase0 = Phase(time), Phase1 = Phase(time + 1000.5),
            // A dark colour dims the light, but never so far that the hole is lost.
            Light = strongest > 0.001f ? color / strongest : Vector3.One, Power = 0.25f + 0.75f * MathF.Sqrt(strongest),
            Holes = bake.Key.Holes, Range = bake.Key.Range, Aspect = (float)scene.RenderWidth / scene.RenderHeight,
        };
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
        long shared = module.Gas.Bytes, own = _disk!.Bytes + _glow.Sum(g => g.Bytes) + _wake.Sum(w => w?.Bytes ?? 0);
        Log.Write($"Hole {scene.RenderWidth}x{scene.RenderHeight}: frame {_frameCosts[^1]:0.000} max, {_frameCosts[_frameCosts.Count / 2]:0.000} median, {_frameCosts[0]:0.000} min ms GPU; "
            + $"bake {_bakeCost:0.0} ms GPU in {_bakeSteps} steps of up to {_longestStep:0.0}; textures {(bake.Bytes + shared + own) / 1e6:0} MB (bake {bake.Bytes / 1e6:0}, disk and glow {own / 1e6:0}, gas {shared / 1e6:0})");
        _frameCosts.Clear();
    }
}
