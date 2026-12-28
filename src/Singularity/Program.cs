using System.Globalization;
using Singularity.BlackHole;
using Singularity.Desktop;
using Singularity.Interface;
using Singularity.Objects;
using Singularity.Rendering;

namespace Singularity;

/// <summary>
/// Singularity.exe                              attach to the desktop, on every display that is switched on (one instance only)
///   --windowed [WxH] [--displays N]            N ordinary resizable windows of different shapes acting as displays "window-1", "window-2"...;
///                                              every second one claims 60 Hz, and --scale as its DPI scale
///   --shot FILE.png --time S [--size WxH]      render S simulated seconds offscreen, save the last frame, exit
/// With any mode:
///   --set Name=Value                           override a setting, repeatable; settings.json is then neither read nor written.
///                                              e.g. --set LightColor=#3366FF --set "Holes=[{\"Id\":0,\"X\":0.3,\"Y\":0.5},{\"Id\":1,\"X\":0.7,\"Y\":0.5}]"
///   --at "S VERB ..."                          scripted input at S seconds, repeatable; verbs in Script.cs
///   --present flip|dcomp|blt                   force a presentation path instead of trying them in order
///   --exit-after S                             quit by itself
/// For --shot also: --scale 1.5 (DPI scale) and --work-area X,Y,W,H (pixels; default the whole size).
/// --shot never touches settings.json either. A program without a console: use "Start-Process -Wait -PassThru" to get the exit
/// code; messages go to singularity.log beside the executable.
/// </summary>
static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        try { return Run(Options.Parse(args)); }
        catch (Exception e)
        {
            Log.Write(e is ArgumentException or FormatException ? $"Bad arguments: {e.Message}" : $"Fatal: {e}");
            return 1;
        }
    }

    static int Run(Options options)
    {
        bool attached = !options.Windowed && options.Shot is null;
        using var instance = new Mutex(false, @"Local\Singularity.Wallpaper");
        bool owned = false;
        if (attached)
        {
            try { owned = instance.WaitOne(0); }
            catch (AbandonedMutexException) { owned = true; } // The previous one crashed.
            if (!owned) { Log.Write("Already running"); return 0; }
        }

        var app = new App(new SettingsStore(options.Settings, options.Settings.Count == 0 && options.Shot is null), attached, options.Shot is not null);
        if (app.Settings.Current.RandomLightColor) app.Settings.Update(s => s.WithRandomLight());
        WindowHost? window = null;
        app.Router = new InputRouter(app) { BackgroundMenu = (scene, p) => { var screen = scene.ToScreen(p); app.PostToMain(() => window?.ShowDesktopMenu(screen)); } };
        var ui = new InterfaceModule(app);
        var loop = new FrameLoop(app, new HoleModule(app), new ObjectModule(app), ui, app.Router, options.Present, new Script(options.Script))
        {
            WindowReleased = hwnd => window?.Released(hwnd),
        };

        if (options.Shot is { } file)
        {
            var size = new ScreenRect(0, 0, options.Width, options.Height);
            loop.Shoot(new("shot", "shot", size, options.WorkArea ?? new(0, 0, size.Width, size.Height), options.Scale ?? 1, 60), file, options.Time);
            return 0;
        }

        Log.Write($"Start: {(attached ? "attached" : "windowed")}");
        // Set before anything else runs, so that Quit works from every thread from the start.
        app.MainContext = new System.Windows.Forms.WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(app.MainContext);
        System.Windows.Forms.Application.EnableVisualStyles();

        app.SetDisplays(attached ? DisplayCatalog.Read() : options.SimulatedDisplays(DisplayCatalog.Read()));
        window = new WindowHost(app, options.ParentClass);
        window.Start();
        var disabled = app.Settings.Current.DisabledDisplays;
        app.Settings.Changed += s => { if (Interlocked.Exchange(ref disabled, s.DisabledDisplays) != s.DisabledDisplays) window.Update(); };
        var listener = new BroadcastListener(() =>
        {
            // An empty list is a passing state while displays are being reconfigured; acting on it would drop every object.
            if (attached && DisplayCatalog.Read() is { Count: > 0 } displays) app.SetDisplays(displays);
            window.Update();
        });
        loop.Start();
        ui.StartMainThread();
        using var timer = new System.Windows.Forms.Timer();
        if (options.ExitAfter > 0)
        {
            timer.Interval = (int)(options.ExitAfter * 1000);
            timer.Tick += (_, _) => app.Quit();
            timer.Start();
        }

        System.Windows.Forms.Application.Run();

        ui.StopMainThread();
        loop.Stop(); // Before the windows, which its swap chains use.
        window.Close();
        listener.DestroyHandle();
        app.Settings.Flush();
        if (owned) instance.ReleaseMutex();
        Log.Write("Exit");
        return Environment.ExitCode;
    }

    sealed record Options
    {
        public bool Windowed { get; private set; }
        public int Displays { get; private set; } = 1;
        public string? Shot { get; private set; }
        public double Time { get; private set; } = 1;
        public int Width { get; private set; } = 960;
        public int Height { get; private set; } = 540;
        public float? Scale { get; private set; }
        public Vortice.Mathematics.Rect? WorkArea { get; private set; }
        public double ExitAfter { get; private set; }
        public PresentPath Present { get; private set; }
        /// <summary>For checks: attach to a stand-in for Explorer's desktop window. It needs a child of class SHELLDLL_DefView.</summary>
        public string ParentClass { get; private set; } = "Progman";
        public List<string> Settings { get; } = [];
        public List<string> Script { get; } = [];

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string name = args[i];
                string Next() => ++i < args.Length ? args[i] : throw new ArgumentException($"{name} needs a value");
                switch (name)
                {
                    case "--windowed":
                        o.Windowed = true;
                        if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) o.Resize(Next());
                        break;
                    case "--displays": o.Displays = Math.Clamp(int.Parse(Next()), 1, 8); break;
                    case "--shot": o.Shot = Next(); break;
                    case "--time": o.Time = Number(Next()); break;
                    case "--size": o.Resize(Next()); break;
                    case "--scale": o.Scale = (float)Number(Next()); break;
                    case "--work-area":
                        var n = Next().Split(',').Select(t => (float)Number(t)).ToArray();
                        o.WorkArea = n.Length == 4 ? new(n[0], n[1], n[2], n[3]) : throw new ArgumentException("--work-area needs X,Y,W,H");
                        break;
                    case "--set": o.Settings.Add(Next()); break;
                    case "--at": o.Script.Add(Next()); break;
                    case "--present": o.Present = Enum.Parse<PresentPath>(Next(), true); break;
                    case "--exit-after": o.ExitAfter = Number(Next()); break;
                    case "--parent-class": o.ParentClass = Next(); break;
                    default: throw new ArgumentException($"Unknown option {name}");
                }
            }
            return o;
        }

        /// <summary>Side by side on the primary display: the given size, then portrait, then a wide strip.</summary>
        public IReadOnlyList<DisplayInfo> SimulatedDisplays(IReadOnlyList<DisplayInfo> real)
        {
            var primary = real.FirstOrDefault(d => d.Bounds.Contains(default)) ?? new("", "", default, default, 1, 60);
            int x = 40;
            return [.. Enumerable.Range(0, Displays).Select(i =>
            {
                var (w, h) = (i % 3) switch { 0 => (Width, Height), 1 => (Height * 2 / 3, Height), _ => (Width, Height / 2) };
                var bounds = new ScreenRect(x, 80, w, h);
                x += w + 40;
                bool odd = i % 2 == 1;
                return new DisplayInfo($"window-{i + 1}", $"Window {i + 1}", bounds, new(0, 0, w, h), odd && Scale is { } s ? s : primary.DpiScale, odd ? 60 : primary.RefreshHz);
            })];
        }

        void Resize(string size)
        {
            var parts = size.Split('x', 'X');
            if (parts.Length != 2) throw new ArgumentException($"Expected WxH instead of {size}");
            (Width, Height) = (int.Parse(parts[0]), int.Parse(parts[1]));
            if (Width is < 1 or > 16384 || Height is < 1 or > 16384) throw new ArgumentException($"{size} is out of range");
        }

        static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);
    }
}
