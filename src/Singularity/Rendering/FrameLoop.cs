using System.Diagnostics;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Singularity.Rendering;

/// <summary>Keeps one scene per wallpaper window, runs each at its own rate, draws and presents. See the top of Contracts.cs for the order.</summary>
sealed class FrameLoop(App app, IHoleModule holes, IObjectModule objects, IInterfaceModule ui, InputRouter router, PresentPath path, Script script)
{
    const float MaxStep = 0.1f;

    /// <summary>The loop no longer uses this window. Called on the render thread.</summary>
    public Action<nint>? WindowReleased { get; init; }

    /// <summary>A scene and what the loop needs to run it.</summary>
    sealed class Runner(Scene scene)
    {
        public readonly Scene Scene = scene;
        public readonly Stats Stats = new();
        public SwapChain? Chain;
        public DisplayInfo? Announced;
        public long Due, Last;
        public bool Slept = true;
    }

    readonly List<Runner> _runners = [];
    IReadOnlyList<WallpaperWindow> _windows = [];
    Thread? _thread;
    volatile bool _quit;
    Gpu? _gpu;

    // ----- Live mode

    public void Start()
    {
        _thread = new Thread(Run) { Name = "Render", IsBackground = true };
        _thread.Start();
    }

    public void Stop()
    {
        _quit = true;
        app.Signal();
        _thread?.Join();
    }

    void Run()
    {
        using var pacer = new FramePacer();
        long start = Stopwatch.GetTimestamp();
        int failures = 0;
        while (!_quit)
        {
            try
            {
                if (_gpu is null) CreateGpu();
                Prepare(start);
                Runner? next = null;
                foreach (var r in _runners)
                {
                    if (!Wants(r)) r.Slept = true;
                    else if (next is null || r.Due < next.Due) next = r;
                }
                if (next is null)
                {
                    app.WaitForSignal(script.IsPending ? 20 : Timeout.Infinite);
                    continue;
                }

                pacer.WaitUntil(next.Due);
                if (_quit) break;
                Prepare(start);
                long now = Stopwatch.GetTimestamp();
                long soon = now + Stopwatch.Frequency / 5000; // Displays due within 0.2 ms run together.
                foreach (var r in _runners) if (r.Due <= soon && Wants(r)) Tick(r, now);
                failures = 0;
            }
            catch (SharpGenException e)
            {
                // A lost device, or a window that vanished with Explorer. Both are cured by building everything again.
                Log.Write($"Graphics error, rebuilding: {e.Message}");
                ReleaseGpu();
                if (++failures == 10) { Log.Write("Giving up."); Environment.ExitCode = 1; app.Quit(); break; }
                Thread.Sleep(300);
                app.Wake();
            }
            catch (Exception e)
            {
                Log.Write($"Fatal: {e}");
                Environment.ExitCode = 1;
                app.Quit();
                break;
            }
        }
        foreach (var r in _runners) r.Stats.Write(r.Scene);
        ReleaseGpu();
    }

    /// <summary>Everything that arrived from other threads.</summary>
    void Prepare(long start)
    {
        // The flag first: a change made after this line raises it again.
        bool work = app.TakeWork();
        SyncScenes();
        var settings = app.Settings.Current;
        foreach (var r in _runners)
        {
            var window = r.Scene.Window;
            r.Scene.Visible = window is { Hwnd: not 0, Display.Bounds: { Width: > 0, Height: > 0 } } && (app.IsUncovered(r.Scene.Id) || !settings.PauseWhenHidden);
            if (work) r.Scene.Wake();
        }
        script.Run(app, Stopwatch.GetElapsedTime(start).TotalSeconds);
        router.Run();
    }

    bool Wants(Runner r) => r.Scene.Wants(!app.Paused);

    void Tick(Runner r, long now)
    {
        var scene = r.Scene;
        var settings = app.Settings.Current;
        // After a sleep the elapsed time is meaningless, so the first frame counts as one ordinary tick.
        float real = r.Slept ? (float)(1 / FrameRate.Snap(settings.Fps, scene.RefreshHz)) : MathF.Min(MaxStep, (float)Stopwatch.GetElapsedTime(r.Last, now).TotalSeconds);
        if (!r.Slept) r.Stats.Interval(now - r.Last);
        (r.Last, r.Slept) = (now, false);
        scene.ClearRequests();

        if (scene.Visible)
        {
            if (r.Chain is null) r.Chain = SwapChain.Create(_gpu!, scene, path);
            else r.Chain.Resize(scene);
        }
        Step(r, scene.Visible && !app.Paused ? real : 0, real, scene.Visible ? r.Chain!.Target : null);
        if (scene.Visible)
        {
            var result = r.Chain!.Present();
            r.Stats.Present(result);
            if (result == Vortice.DXGI.ResultCode.WasStillDrawing) scene.RequestRedraw();
            else result.CheckError();
        }
        r.Due = FramePacer.Next(r.Due, settings.Fps, scene.RefreshHz);
    }

    // ----- Scenes and devices

    void SyncScenes()
    {
        var windows = app.Windows;
        if (ReferenceEquals(windows, _windows)) return;
        _windows = windows;
        for (int i = _runners.Count - 1; i >= 0; i--)
        {
            var r = _runners[i];
            if (windows.Any(w => w.Display.Id == r.Scene.Id)) continue;
            router.Forget(r.Scene);
            _runners.RemoveAt(i);
            app.Scenes = [.. _runners.Select(x => x.Scene)];
            Release(r);
            WindowReleased?.Invoke(r.Scene.Window.Hwnd);
            r.Stats.Write(r.Scene);
            Log.Write($"{r.Scene.Display.Name}: scene removed");
        }
        foreach (var window in windows)
        {
            if (_runners.Find(r => r.Scene.Id == window.Display.Id) is { } known) 
            {
                nint old = known.Scene.Window.Hwnd;
                known.Scene.Window = window;
                if (old == window.Hwnd) continue;
                known.Chain?.Dispose();
                known.Chain = null;
                WindowReleased?.Invoke(old);
                continue;
            }
            CreateLayers(AddScene(window));
        }
    }

    Runner AddScene(WallpaperWindow window)
    {
        var scene = new Scene(app, window);
        (scene.Hole, scene.Objects, scene.Interface) = (holes.CreateLayer(scene), objects.CreateLayer(scene), ui.CreateLayer(scene));
        var runner = new Runner(scene);
        _runners.Add(runner);
        app.Scenes = [.. _runners.Select(x => x.Scene)];
        Log.Write($"{window.Display.Name}: scene added, {scene.Width}x{scene.Height}, scale {scene.DpiScale:0.##}, {scene.RefreshHz:0.##} Hz, hole layer {scene.RenderWidth}x{scene.RenderHeight}, id {scene.Id}");
        return runner;
    }

    void CreateGpu()
    {
        _gpu = new Gpu();
        holes.CreateResources(_gpu);
        objects.CreateResources(_gpu);
        ui.CreateResources(_gpu);
        foreach (var r in _runners) CreateLayers(r);
    }

    void CreateLayers(Runner r)
    {
        r.Scene.Hole.CreateResources(_gpu!);
        r.Scene.Objects.CreateResources(_gpu!);
        r.Scene.Interface.CreateResources(_gpu!);
        r.Announced = null;
        Announce(r);
    }

    /// <summary>Tells the layers about a new size, DPI, work area or refresh rate. A move alone does not concern them.</summary>
    static void Announce(Runner r)
    {
        var now = r.Scene.Display with { Bounds = r.Scene.Display.Bounds with { X = 0, Y = 0 } };
        if (now == r.Announced || r.Scene.Width < 1 || r.Scene.Height < 1) return;
        r.Announced = now;
        r.Scene.Hole.SurfaceChanged();
        r.Scene.Objects.SurfaceChanged();
        r.Scene.Interface.SurfaceChanged();
    }

    static void Release(Runner r)
    {
        r.Scene.Hole.ReleaseResources();
        r.Scene.Objects.ReleaseResources();
        r.Scene.Interface.ReleaseResources();
        r.Chain?.Dispose();
        r.Chain = null;
    }

    void ReleaseGpu()
    {
        if (_gpu is null) return;
        foreach (var r in _runners) Release(r);
        holes.ReleaseResources();
        objects.ReleaseResources();
        ui.ReleaseResources();
        _gpu.Dispose();
        _gpu = null;
    }

    // ----- One frame, shared by both modes

    void Step(Runner r, float dt, float real, SceneTarget? target)
    {
        var scene = r.Scene;
        if (scene.Width < 1 || scene.Height < 1) return;
        Announce(r);
        scene.AdvanceCursor(real);
        scene.Time += dt;
        scene.AdvanceShocks(dt);
        var settings = app.Settings.Current;
        var frame = new Frame
        {
            Scene = scene, Time = scene.Time, Dt = dt, RealDt = real, Settings = settings,
            Holes = HoleList.Layout(settings.HolesFor(scene.Id), scene.Width, scene.Height),
        };
        scene.Pointer = Pointer.Arrow;
        scene.Objects.Update(frame);
        scene.Interface.Update(frame);
        if (scene.Cursor.Inside) app.PointerShape = scene.Pointer;
        if (target is not null) _gpu!.Draw(target, frame);
    }

    // ----- --shot

    /// <summary>Renders from time 0 to <paramref name="seconds"/> in fixed steps of one frame at Settings.Fps, then saves the last frame. Runs on the calling thread.</summary>
    public void Shoot(DisplayInfo display, string file, double seconds)
    {
        var r = AddScene(new(display, 0));
        r.Scene.Visible = true;
        try
        {
            CreateGpu();
            var description = new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)r.Scene.Width, (uint)r.Scene.Height, 1, 1, BindFlags.RenderTarget);
            using var texture = _gpu!.Device.CreateTexture2D(description);
            using (var target = new SceneTarget(_gpu, texture, r.Scene))
            {
                float dt = 1f / app.Settings.Current.Fps;
                int frames = Math.Max(1, (int)Math.Round(seconds / dt));
                for (int i = 0; i < frames; i++)
                {
                    script.Run(app, r.Scene.Time);
                    router.Run();
                    Step(r, app.Paused ? 0 : dt, dt, target);
                    _gpu.Context.Flush(); // No Present does this here.
                }
            }

            description.BindFlags = BindFlags.None;
            description.Usage = ResourceUsage.Staging;
            description.CPUAccessFlags = CpuAccessFlags.Read;
            using var copy = _gpu.Device.CreateTexture2D(description);
            _gpu.Context.CopyResource(copy, texture);
            var map = _gpu.Context.Map(copy, 0, MapMode.Read);
            using (var bitmap = new System.Drawing.Bitmap(r.Scene.Width, r.Scene.Height, (int)map.RowPitch, System.Drawing.Imaging.PixelFormat.Format32bppRgb, map.DataPointer))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
                bitmap.Save(file, System.Drawing.Imaging.ImageFormat.Png);
            }
            _gpu.Context.Unmap(copy, 0);
            Log.Write($"Shot saved: {file}");
        }
        finally { ReleaseGpu(); }
    }

    /// <summary>Written to the log when a scene ends: what presenting and pacing did.</summary>
    sealed class Stats
    {
        int _presented, _skipped, _other, _intervals;
        long _total, _longest;

        public void Interval(long ticks) { _intervals++; _total += ticks; _longest = Math.Max(_longest, ticks); }
        public void Present(Result result)
        {
            if (result.Code == 0) _presented++;
            else if (result == Vortice.DXGI.ResultCode.WasStillDrawing) _skipped++;
            else _other++;
        }
        public void Write(Scene scene)
        {
            static double Ms(double ticks) => ticks * 1000 / Stopwatch.Frequency;
            Log.Write($"{scene.Display.Name}: {_presented} frames presented, {_skipped} skipped, {_other} with another status; interval {Ms((double)_total / Math.Max(1, _intervals)):0.00} ms average, {Ms(_longest):0.00} ms longest");
        }
    }
}
