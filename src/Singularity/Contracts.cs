using System.Collections.Concurrent;
using System.Diagnostics;
using Singularity.Rendering;
using Vortice.Mathematics;

namespace Singularity;

// ---------------------------------------------------------------------------------------------------------------------
// HOW THE PIECES FIT. Read this before writing a module.
//
// OWNERSHIP
//   BlackHole/ (1A) replaces HoleModule, Objects/ (1B) replaces ObjectModule, Interface/ (1C) replaces InterfaceModule.
//   Program.cs constructs exactly those three classes with `new XModule(app)`; keep the names, namespaces and
//   constructors, and change anything else in your own folder. Nothing outside your folder should need an edit.
//   Any .hlsl file in your folder is embedded automatically; load it with gpu.PixelShader("File.hlsl", "Entry") etc.
//   File names must be unique in the project. `#include "Other.hlsl"` works between embedded files.
//
// SCENES
//   Every switched-on display has a Scene: its size, DPI, holes, cursor and time, and one layer from each module.
//   A MODULE exists once and holds what all displays share (shaders, brushes, a bake cache). A LAYER holds what belongs to one
//   display. Scenes come and go while running: displays are switched on and off, plugged in, removed.
//   Tools, settings and the GPU device are shared by all scenes.
//
// THREADS
//   Render thread  Owns the GPU, the scenes and ALL module and layer state. Every method runs here unless its comment says
//                  otherwise, so modules need no locks. It serves every display, so never block it: slow work (thumbnails,
//                  files) goes to the thread pool, which must not touch Gpu; put the finished pixels in a ConcurrentQueue,
//                  call scene.Wake(), and create the bitmap in Update or Draw.
//   Main thread    WinForms message loop: tray icon, flyout, window-event hooks, display list. StartMainThread and
//                  StopMainThread run here. Use app.PostToMain to get here from another thread.
//   Window thread  Owns the wallpaper windows. Its input queue is joined to Explorer's, so a hang would freeze the desktop.
//                  It only copies input into queues. No module code runs here.
//   Everything on App, SettingsStore and ToolState is safe from any thread unless marked "render thread".
//
// INPUT, on the render thread, before the scenes that are due
//   Pointer events go to the layers of the scene they happened on: interface first, then objects, then the background
//   (right-click there opens the desktop's own menu). A layer that returns true for a Down receives every event until that
//   button is released, wherever the pointer is; positions then lie outside the scene, even on another display. To move a
//   dragged object to that display, see Scene.HandOff. The "active tool" step belongs to the first two layers:
//     PlaceHoles          interface layer (drag, click to add, bin to remove)
//     Pen, Eraser, Hand   object layer; it must try pen and eraser before grabbing objects
//
// ONE FRAME of a scene
//   1. objects.Update, interface.Update.
//   2. If visible: hole.Draw, then one Direct2D BeginDraw/EndDraw around objects.DrawObjects, objects.DrawStrokes and
//      interface.Draw, then present.
//
// WHEN FRAMES HAPPEN, separately for each scene
//   Running      every tick of min(FPS setting, refresh rate of the display).
//   Paused       only after input, a settings/tool/hole change, Wake or RequestRedraw. Frame.Dt is 0 and Frame.Time stands
//                still. To animate while paused (toolbar fade), call scene.RequestRedraw() in every frame that needs a successor.
//   Not visible  nothing is drawn. Input and wakes still cause an Update, with Dt 0.
//
// COORDINATES AND SIZES
//   Any resolution, aspect ratio (portrait too), DPI and refresh rate must work, and all of them can change while running:
//   take them from Scene and never write a pixel size without multiplying it by DpiScale.
//   Physical pixels, origin at the top left of the scene, y down: pointer events, drops, Cursor, HoleView, WorkArea and
//   Direct2D (its DPI is fixed at 96, so 1 unit = 1 pixel). Scene.ToScreen/FromScreen convert to screen coordinates, which can be
//   negative.
//   Only the stored holes are relative (0..1 of width and height), so that they survive a change of resolution.
//   HoleList.Layout is the single place that decides how large a hole is; its height ratio is in BlackHole/HoleShape.cs.
//   The hole layer alone may render below full resolution: see Scene.RenderScale.
//
// COLOUR
//   Targets are 8-bit and hold sRGB-encoded values. The hole layer keeps its own HDR textures, does its own tone mapping and
//   writes encoded colour.
//
// CHECKING WITHOUT THE DESKTOP: see the option list in Program.cs (--shot, --windowed --displays 2, --set, --at).
// ---------------------------------------------------------------------------------------------------------------------

/// <summary>
/// The shared part of a module and the factory of its layers. GPU resources, here and in layers, are created in CreateResources
/// and disposed in ReleaseResources. Both can happen again after a lost device, so keep all other state on the CPU.
/// </summary>
public interface IModule<TLayer> where TLayer : ILayer
{
    /// <summary>Before CreateResources of any layer.</summary>
    void CreateResources(Gpu gpu);
    /// <summary>After ReleaseResources of every layer. Must cope with CreateResources having failed part way.</summary>
    void ReleaseResources();
    /// <summary>A display was switched on or connected. No GPU work here; the layer's CreateResources follows. scene's own layers are not set yet.</summary>
    TLayer CreateLayer(Scene scene);
}

public interface ILayer
{
    void CreateResources(Gpu gpu);
    /// <summary>Also the last call when the display is switched off or removed. Must cope with CreateResources having failed part way.</summary>
    void ReleaseResources();
    /// <summary>Size, DPI, work area or refresh rate of the scene changed; also once after every CreateResources. Rebuild size-dependent textures and layouts here. Width and Height are at least 1.</summary>
    void SurfaceChanged();
}

/// <summary>1A. Shares shaders, and a bake between scenes with equal render size and holes.</summary>
public interface IHoleModule : IModule<IHoleLayer>;

/// <summary>1A. The background of one display: holes, disks, glow and mouse wake.</summary>
public interface IHoleLayer : ILayer
{
    /// <summary>
    /// Fills gpu.Target completely; it is bound with a full viewport on entry, and any state may be left changed.
    /// The target is scene.RenderWidth x scene.RenderHeight: multiply the pixel positions in Frame and Scene by scene.RenderScale.
    /// If that is below full size, the finished picture is upsampled afterwards.
    /// Bake when frame.Holes or the size changes, at low resolution while scene.Holes.Dragging.
    /// Wake: use scene.Cursor and Settings.MouseEffect; none while paused (Dt 0) or while app.Tools.Active is Pen or Eraser.
    /// </summary>
    void Draw(Frame frame);
}

/// <summary>1B.</summary>
public interface IObjectModule : IModule<IObjectLayer>;

/// <summary>1B. Falling objects, pen strokes and dropped files of one display.</summary>
public interface IObjectLayer : ILayer
{
    /// <summary>Return true to consume. See INPUT above. False for the Up that ends a right press this layer consumed: it was a mere click, which opens the desktop's menu after all.</summary>
    bool OnPointer(in PointerEvent e);
    /// <summary>The paths are the user's real files: read only, never move, change or delete them. While app.IsShot, load thumbnails synchronously, as simulated time runs faster than real time.</summary>
    void OnDrop(FileDrop drop);
    /// <summary>Another scene's object layer called Scene.HandOff with this item, which is now yours, still held at <paramref name="pointer"/> (your coordinates). The rest of the drag arrives in OnPointer. Rescale it to this scene's DpiScale and assign the nearest hole.</summary>
    void Receive(object item, Vector2 pointer);
    /// <summary>Turn the current drawing into an object. Also do this yourself when app.Tools.Active changes to Hand.</summary>
    void ReleaseDrawing();
    /// <summary>Remove all objects and strokes.</summary>
    void ClearAll();
    /// <summary>Number of the last stroke that can be undone, and of the next one that can be redone; 0 if there is none. They count through all displays.</summary>
    long LastStroke { get; }
    long NextStroke { get; }
    void UndoStroke();
    void RedoStroke();
    /// <summary>For the toolbar, which dims commands that have nothing to act on.</summary>
    bool HasStrokes { get; }
    bool HasObjects { get; }
    /// <summary>Advance by frame.Dt, which is 0 while paused. Objects follow a hole by Hole.Id; if that id is gone, take the nearest one.</summary>
    void Update(Frame frame);
    /// <summary>Inside BeginDraw/EndDraw on gpu.D2D. Restore Transform and pop every layer or clip.</summary>
    void DrawObjects(Frame frame);
    /// <summary>As DrawObjects, on top of it.</summary>
    void DrawStrokes(Frame frame);
}

/// <summary>1C. Tray icon, flyout and visibility detection live here, on the main thread; the toolbars are the layers.</summary>
public interface IInterfaceModule : IModule<IInterfaceLayer>
{
    /// <summary>MAIN THREAD, once. Not called for --shot. Create the tray icon and hooks; call app.SetVisible per display when that changes (only if app.IsAttached).</summary>
    void StartMainThread();
    /// <summary>MAIN THREAD, once, at exit, while the render thread still runs.</summary>
    void StopMainThread();
}

/// <summary>1C. Toolbar, tooltips and hole placement of one display.</summary>
public interface IInterfaceLayer : ILayer
{
    /// <summary>Return true to consume, including moves over the toolbar. While Tools.Active is PlaceHoles, consume everything except right-clicks.</summary>
    bool OnPointer(in PointerEvent e);
    void Update(Frame frame);
    /// <summary>Topmost layer. Same rules as IObjectLayer.DrawObjects. Keep the toolbar inside scene.WorkArea.</summary>
    void Draw(Frame frame);
}

/// <summary>What one frame of one scene needs. Immutable; do not keep it.</summary>
public sealed record Frame
{
    public required Scene Scene { get; init; }
    /// <summary>Simulated seconds since the scene appeared. Stands still while paused or hidden.</summary>
    public required double Time { get; init; }
    /// <summary>Simulated seconds since the previous frame, at most 0.1. 0 while paused.</summary>
    public required float Dt { get; init; }
    /// <summary>Real seconds since the previous frame, at most 0.1. For interface animation, also while paused.</summary>
    public required float RealDt { get; init; }
    public required Settings Settings { get; init; }
    /// <summary>The scene's holes in pixels.</summary>
    public required IReadOnlyList<HoleView> Holes { get; init; }
    public bool Paused => Dt == 0;
}

// ----- Displays and scenes -------------------------------------------------------------------------------------------

/// <summary>A rectangle in screen coordinates. X and Y are negative for displays left of or above the primary one.</summary>
public readonly record struct ScreenRect(int X, int Y, int Width, int Height)
{
    public bool Contains(Vector2 p) => p.X >= X && p.Y >= Y && p.X < X + Width && p.Y < Y + Height;
}

/// <summary>A connected display, switched on or not (Settings.IsEnabled(Id)).</summary>
/// <param name="Id">Stable across restarts and renumbering; the key in settings.</param>
/// <param name="Name">For people, e.g. "DELL U3423WE".</param>
/// <param name="WorkArea">The part not covered by the taskbar, in pixels relative to Bounds. Everything if the taskbar hides itself.</param>
/// <param name="DpiScale">1 at 96 DPI, 1.5 at 144.</param>
public sealed record DisplayInfo(string Id, string Name, ScreenRect Bounds, Rect WorkArea, float DpiScale, double RefreshHz);

/// <summary>The window on one switched-on display. Hwnd is 0 while there is none (Explorer restarting, --shot).</summary>
public sealed record WallpaperWindow(DisplayInfo Display, nint Hwnd);

/// <summary>Everything local to one switched-on display. Render thread only, except Wake and RequestRedraw.</summary>
public sealed class Scene
{
    int _work = 1, _redraw;
    Vector2 _cursorStart, _cursorNow;
    bool _cursorInside;
    readonly List<Shock> _shocks = [];
    int _swallowed;

    internal Scene(App app, WallpaperWindow window)
    {
        (App, Window, Holes) = (app, window, new HoleList(this));
    }

    public App App { get; }
    public string Id => Display.Id;
    public DisplayInfo Display => Window.Display;
    internal WallpaperWindow Window { get; set; }

    public int Width => Display.Bounds.Width;
    public int Height => Display.Bounds.Height;
    public float DpiScale => Display.DpiScale;
    public Rect WorkArea => Display.WorkArea;
    public double RefreshHz => Display.RefreshHz;

    /// <summary>Hole layer only: its target size relative to Width x Height, equal in x and y up to rounding. 1 unless the display exceeds <see cref="PixelBudget"/>.</summary>
    public float RenderScale => MathF.Min(1, MathF.Sqrt(PixelBudget / Math.Max(1f, (float)Width * Height)));
    public int RenderWidth => Math.Max(1, (int)MathF.Round(Width * RenderScale));
    public int RenderHeight => Math.Max(1, (int)MathF.Round(Height * RenderScale));
    /// <summary>Above this many pixels the hole layer renders at reduced scale.</summary>
    public const float PixelBudget = 5_000_000;

    public HoleList Holes { get; }
    /// <summary>The waves that run outwards from holes that have just swallowed something.</summary>
    public IReadOnlyList<Shock> Shocks => _shocks;
    public Cursor Cursor { get; private set; }
    /// <summary>Being drawn, that is not covered or PauseWhenHidden is off.</summary>
    public bool Visible { get; internal set; }
    /// <summary>Set it in Update in every frame that wants another shape; it is Arrow again before each Update. The interface updates last, so it wins.</summary>
    public Pointer Pointer { get; set; }

    public IHoleLayer Hole { get; internal set; } = null!;
    public IObjectLayer Objects { get; internal set; } = null!;
    public IInterfaceLayer Interface { get; internal set; } = null!;

    public Vector2 ToScreen(Vector2 p) => p + new Vector2(Display.Bounds.X, Display.Bounds.Y);
    public Vector2 FromScreen(Vector2 p) => p - new Vector2(Display.Bounds.X, Display.Bounds.Y);

    /// <summary>
    /// For the object layer, during a drag it holds: gives an object to another display's object layer together with the rest of the drag.
    /// Find the target with app.SceneAt(scene.ToScreen(e.Position)); if it is not null and not this scene, remove the object
    /// from your own list first, then call this. It calls target.Objects.Receive before it returns.
    /// </summary>
    public void HandOff(Scene target, object item) => App.Router!.HandOff(this, target, item);

    /// <summary>State of this scene changed: runs a frame even while paused, and Update even while hidden. Any thread.</summary>
    public void Wake() { Interlocked.Exchange(ref _work, 1); App.Signal(); }
    /// <summary>Only the picture needs refreshing: runs one more frame if visible. Any thread.</summary>
    public void RequestRedraw() { Interlocked.Exchange(ref _redraw, 1); App.Signal(); }

    /// <summary>
    /// For the object layer: a hole at this place starts to swallow an object, which has to be gone when Age reaches 0, because the
    /// blast comes then. Objects that follow while the hole still breathes in share the wave. Null right after a blast: the object
    /// has to wait a moment, so that a pile of them makes the picture pulse and never flicker.
    /// </summary>
    /// <param name="strength">Around 1.</param>
    public Shock? Swallow(Vector2 center, float strength)
    {
        var last = _shocks.FindLast(s => s.Age < 0.4f && Vector2.Distance(s.Center, center) < 4);
        if (last is not null) return last.Age < 0 ? last : null;
        if (_shocks.Count >= Shock.Max) return null;
        _shocks.Add(new(center, strength, ++_swallowed));
        return _shocks[^1];
    }

    // Used by the frame loop and router only.
    internal void AdvanceShocks(float dt)
    {
        foreach (var shock in _shocks) shock.Age += dt * (shock.Age < 0 ? Shock.BreathSpeed : Shock.Speed);
        _shocks.RemoveAll(s => s.Age >= Shock.Life);
    }
    internal double Time { get; set; }
    internal bool Wants(bool animate) => Volatile.Read(ref _work) != 0 || Visible && (animate || Volatile.Read(ref _redraw) != 0);
    internal void ClearRequests() { Interlocked.Exchange(ref _work, 0); Interlocked.Exchange(ref _redraw, 0); }
    internal void MoveCursor(Vector2 position)
    {
        if (!_cursorInside) _cursorStart = position;
        (_cursorNow, _cursorInside) = (position, true);
    }
    internal void LeaveCursor() => _cursorInside = false;
    internal void AdvanceCursor(float seconds)
    {
        Cursor = new(_cursorNow, _cursorInside ? _cursorStart : _cursorNow, _cursorInside ? (_cursorNow - _cursorStart) / seconds : default, _cursorInside);
        _cursorStart = _cursorNow;
    }
}

/// <summary>See <see cref="Scene.Swallow"/>. Age is in simulated seconds times Speed.</summary>
public sealed class Shock(Vector2 center, float strength, int number)
{
    public const int Max = 10;
    /// <summary>How fast Age runs, before and after the blast. All times below are in seconds of Age.</summary>
    public const float BreathSpeed = 1.35f, Speed = 2.5f;
    /// <summary>Seconds in which the hole draws the gas in before the blast; Age is negative then.</summary>
    public const float Breath = 0.5f;
    /// <summary>Seconds until the gas has settled, long after the ring has left the display, and until the last strand it tore off is gone.</summary>
    public const float WaveLife = 1.85f, Life = 3.5f;
    public Vector2 Center => center;
    public float Strength => strength;
    /// <summary>Counts up, so that no two look alike.</summary>
    public int Number => number;
    public float Age { get; internal set; } = -Breath;
}

/// <summary>Where the pointer is on a scene. When Inside is false (over another window or display) Position is the last known one and Velocity is 0.</summary>
/// <param name="Previous">Position in the previous frame; equal to Position right after entering, so a wake never jumps across the screen.</param>
/// <param name="Velocity">Pixels per second, unsmoothed.</param>
public readonly record struct Cursor(Vector2 Position, Vector2 Previous, Vector2 Velocity, bool Inside);

/// <summary>Leave: the pointer left the scene; sent to both layers. Cancel: a press was interrupted, so end the drag without acting on it.</summary>
public enum PointerKind { Move, Down, Up, Leave, Cancel }
public enum PointerButton { None, Left, Right, Middle }
/// <param name="Timestamp">Stopwatch ticks when the event arrived, for throw speed: several events can share a frame. With --shot it follows simulated time.</param>
public readonly record struct PointerEvent(PointerKind Kind, PointerButton Button, Vector2 Position, long Timestamp);

/// <summary>Files or folders dropped from Explorer. Windows was already told this was a copy or a link, never a move.</summary>
public sealed record FileDrop(IReadOnlyList<string> Paths, Vector2 Position);

// ----- Holes ---------------------------------------------------------------------------------------------------------

/// <summary>A stored hole. X and Y are 0..1 of the scene's width and height. Id stays with a hole when it moves or when another one is removed.</summary>
public sealed record Hole(int Id, float X, float Y)
{
    const float Margin = 0.04f;
    public Hole Clamped() => this with { X = Math.Clamp(X, Margin, 1 - Margin), Y = Math.Clamp(Y, Margin, 1 - Margin) };
}

/// <summary>A hole in pixels.</summary>
/// <param name="Scale">1 for a single hole, less the more there are, see <see cref="HoleList.ScaleOf"/>. Already included in DiskRadius.</param>
/// <param name="DiskRadius">Half the visible width of the disk, the same scale in x and y. All other proportions follow from it and belong to the hole module.</param>
public readonly record struct HoleView(int Id, Vector2 Center, float Scale, float DiskRadius);

/// <summary>The holes of a scene, stored in Settings.DisplayHoles. Positions passed in are pixels. Render thread.</summary>
public sealed class HoleList(Scene scene)
{
    public const int Max = 12;
    /// <summary>Each of several holes is drawn at this fraction of the single size, whatever their distance: 0.55 for two, then so that their total area stays the same.</summary>
    public static float ScaleOf(int count) => count > 1 ? 0.55f * MathF.Sqrt(2f / count) : 1;
    /// <summary>A single hole may span this fraction of the width and of the height, whichever is reached first.</summary>
    const float Fill = 0.66f;

    bool _dragging;

    /// <summary>The size rule. Everything that needs the size of a hole gets it from here.</summary>
    public static IReadOnlyList<HoleView> Layout(IReadOnlyList<Hole> holes, int width, int height)
    {
        float scale = ScaleOf(holes.Count);
        float radius = Math.Min(Fill * width, Fill * height / BlackHole.HoleShape.HeightRatio) / 2 * scale;
        return [.. holes.Select(h => new HoleView(h.Id, new(h.X * width, h.Y * height), scale, radius))];
    }

    /// <summary>True while the interface layer drags a hole. Setting it to false requests the sharp bake.</summary>
    public bool Dragging { get => _dragging; set { _dragging = value; scene.Wake(); } }

    /// <summary>Adds a hole and returns its id, or -1 if there are already Max.</summary>
    public int Place(Vector2 position)
    {
        int id = -1;
        Change(holes =>
        {
            if (holes.Count >= Max) return holes;
            id = Enumerable.Range(0, Max).First(i => holes.All(h => h.Id != i));
            return [.. holes, At(id, position)];
        });
        return id;
    }

    public void Move(int id, Vector2 position) => Change(holes => [.. holes.Select(h => h.Id == id ? At(id, position) : h)]);
    /// <summary>Removes a hole. The last one always stays.</summary>
    public void Remove(int id) => Change(holes => holes.Count > 1 ? [.. holes.Where(h => h.Id != id)] : holes);
    /// <summary>Back to one centred hole.</summary>
    public void Reset() => Change(_ => Settings.DefaultHoles);

    void Change(Func<IReadOnlyList<Hole>, IReadOnlyList<Hole>> change) => scene.App.Settings.Update(s => s.WithHoles(scene.Id, change(s.HolesFor(scene.Id))));
    Hole At(int id, Vector2 p) => new Hole(id, p.X / scene.Width, p.Y / scene.Height).Clamped();
}

// ----- Tools and commands --------------------------------------------------------------------------------------------

public enum Tool { Hand, Pen, Eraser, PlaceHoles }

/// <summary>Set by the interface module, read by the object module. Shared by all displays, not saved between runs.</summary>
public sealed class ToolState(App app)
{
    /// <summary>White, red, orange, green, blue.</summary>
    public static readonly IReadOnlyList<Color4> Colors =
        [new(0.96f, 0.96f, 0.96f), new(0.94f, 0.27f, 0.23f), new(1f, 0.58f, 0.16f), new(0.30f, 0.80f, 0.40f), new(0.28f, 0.56f, 1f)];
    /// <summary>Stroke widths at 100% scaling; multiply by Scene.DpiScale. The eraser uses the same choice.</summary>
    public static readonly IReadOnlyList<float> Thicknesses = [3, 7, 14];

    volatile Tool _active;
    volatile int _color, _thickness = 1;

    public Tool Active { get => _active; set { _active = value; app.Wake(); Changed?.Invoke(); } }
    /// <summary>Active was set. Raised on the thread that did it.</summary>
    public event Action? Changed;
    /// <summary>Index into <see cref="Colors"/>.</summary>
    public int Color { get => _color; set { _color = Math.Clamp(value, 0, Colors.Count - 1); app.Wake(); } }
    /// <summary>Index into <see cref="Thicknesses"/>.</summary>
    public int Thickness { get => _thickness; set { _thickness = Math.Clamp(value, 0, Thicknesses.Count - 1); app.Wake(); } }
}

/// <summary>Goes to the object layers of all displays; Undo and Redo to the one whose stroke is next. Pause, quit and the hole commands are members of App and HoleList.</summary>
public enum Command { ReleaseDrawing, ClearAll, Undo, Redo }

/// <summary>Mouse pointer shape over the wallpaper.</summary>
public enum Pointer { Arrow, Hand, Cross, Move }

// ----- Frame rate ----------------------------------------------------------------------------------------------------

/// <summary>Only whole fractions of a display's refresh rate pace evenly: 240, 120, 80, 60, 48, 40... at 240 Hz.</summary>
public static class FrameRate
{
    public const int Min = 15;
    /// <summary>How many refreshes each frame stays on screen.</summary>
    public static int Divisor(int fps, double refreshHz) => Math.Clamp((int)Math.Round(refreshHz / fps), 1, Math.Max(1, (int)(refreshHz / Min)));
    /// <summary>The rate a display actually uses. The FPS slider ends at app.MaxRefreshHz and should show and store this for that rate, rounded.</summary>
    public static double Snap(int fps, double refreshHz) => refreshHz / Divisor(fps, refreshHz);
}

// ----- Shared state --------------------------------------------------------------------------------------------------

/// <summary>The one object every module receives. Any thread unless noted.</summary>
public sealed class App
{
    readonly AutoResetEvent _signal = new(false);
    readonly ConcurrentDictionary<string, bool> _covered = new();
    int _work;
    volatile bool _paused;
    volatile Pointer _pointer;
    volatile IReadOnlyList<DisplayInfo> _displays = [];
    volatile IReadOnlyList<WallpaperWindow> _windows = [];

    public App(SettingsStore settings, bool isAttached, bool isShot)
    {
        (Settings, IsAttached, IsShot, Tools) = (settings, isAttached, isShot, new ToolState(this));
        settings.Changed += _ => Wake();
    }

    public SettingsStore Settings { get; }
    public ToolState Tools { get; }
    /// <summary>True when running as the wallpaper, false for --windowed and --shot.</summary>
    public bool IsAttached { get; }
    public bool IsShot { get; }

    /// <summary>All connected displays, switched-off ones included, for the picker. Switch with Settings.Update(s => s.WithDisplay(id, on)).</summary>
    public IReadOnlyList<DisplayInfo> Displays => _displays;
    /// <summary>The list or a display in it changed. Raised on the main thread. Switching on and off raises Settings.Changed instead.</summary>
    public event Action? DisplaysChanged;
    /// <summary>Refresh rate of the fastest switched-on display.</summary>
    public double MaxRefreshHz => _displays.Where(d => Settings.Current.IsEnabled(d.Id)).Select(d => d.RefreshHz).DefaultIfEmpty(60).Max();

    /// <summary>The scenes of the switched-on displays. Render thread.</summary>
    public IReadOnlyList<Scene> Scenes { get; internal set; } = [];
    /// <summary>The scene at a screen position, or null. It may be covered by a window: see Scene.Visible. Render thread.</summary>
    public Scene? SceneAt(Vector2 screen) => Scenes.FirstOrDefault(s => s.Display.Bounds.Contains(screen));

    /// <summary>The user's pause button, for all displays. Not saved between runs. Separate from the automatic pause.</summary>
    public bool Paused { get => _paused; set { _paused = value; Wake(); } }
    /// <summary>Fed by the interface module with the plain fact for one display, whatever Settings.PauseWhenHidden says; the frame loop combines the two. Displays start as visible.</summary>
    public void SetVisible(string displayId, bool visible)
    {
        if (IsUncovered(displayId) == visible) return;
        _covered[displayId] = !visible;
        Wake();
    }

    /// <summary>Handled before the next frame, on the render thread, by the object layers of all displays.</summary>
    public void Post(Command command) { Commands.Enqueue(command); Wake(); }
    /// <summary>Runs an action on the main thread, later. Ignored for --shot.</summary>
    public void PostToMain(Action action) => MainContext?.Post(_ => action(), null);
    /// <summary>Restores the normal desktop and ends the program.</summary>
    public void Quit() => PostToMain(System.Windows.Forms.Application.ExitThread);
    /// <summary>Scene.Wake for all scenes.</summary>
    public void Wake() { Interlocked.Exchange(ref _work, 1); Signal(); }

    // Used by the frame loop, windows and start-up code only.
    internal SynchronizationContext? MainContext { get; set; }
    internal InputRouter? Router { get; set; }
    internal IReadOnlyList<WallpaperWindow> Windows { get => _windows; set { _windows = value; Wake(); } }
    internal Pointer PointerShape { get => _pointer; set => _pointer = value; }
    internal ConcurrentQueue<(string Display, PointerEvent Event)> Input { get; } = new();
    internal ConcurrentQueue<(string Display, FileDrop Drop)> Drops { get; } = new();
    internal ConcurrentQueue<Command> Commands { get; } = new();
    internal bool IsUncovered(string displayId) => !_covered.GetValueOrDefault(displayId);
    internal void SetDisplays(IReadOnlyList<DisplayInfo> displays)
    {
        if (displays.SequenceEqual(_displays)) return;
        _displays = displays;
        PostToMain(() => DisplaysChanged?.Invoke());
    }
    internal void SendPointer(string display, PointerKind kind, PointerButton button, Vector2 position, long? timestamp = null)
    {
        Input.Enqueue((display, new(kind, button, position, timestamp ?? Stopwatch.GetTimestamp())));
        Signal();
    }
    internal void SendDrop(string display, FileDrop drop) { Drops.Enqueue((display, drop)); Signal(); }
    internal void Signal() => _signal.Set();
    internal void WaitForSignal(int milliseconds) => _signal.WaitOne(milliseconds);
    internal bool TakeWork() => Interlocked.Exchange(ref _work, 0) != 0;
}

/// <summary>Appends to singularity.log beside the executable. Any thread.</summary>
public static class Log
{
    static readonly string FilePath = Path.Combine(AppContext.BaseDirectory, "singularity.log");
    static readonly Lock Gate = new();

    public static void Write(string message)
    {
        lock (Gate)
        {
            try
            {
                if (new FileInfo(FilePath) is { Exists: true, Length: > 1_000_000 }) File.Delete(FilePath);
                using var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                using var writer = new StreamWriter(stream);
                writer.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}] {message}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Logging must never stop the wallpaper.
        }
    }
}
