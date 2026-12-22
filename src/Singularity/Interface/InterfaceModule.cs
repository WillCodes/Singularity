using Singularity.Rendering;

namespace Singularity.Interface;

/// <summary>Connects the parts of the interface: tray icon, flyout and visibility detection on the main thread, one toolbar per scene on the render thread.</summary>
sealed class InterfaceModule(App app) : IInterfaceModule
{
    /// <summary>Set to a folder, together with --windowed, to have the flyout drawn to PNG files there and the visibility verdicts logged.</summary>
    static readonly string? CheckFolder = Environment.GetEnvironmentVariable("SINGULARITY_CHECK_UI");

    Tray? _tray;
    DesktopWatcher? _watcher;
    SystemListener? _listener;
    UndoKeys? _keys;

    // ----- Main thread

    public void StartMainThread()
    {
        _tray = new Tray(app);
        if (app.IsAttached || CheckFolder is not null) _watcher = new DesktopWatcher(app);
        _listener = new SystemListener { ThemeChanged = _tray.Refresh, AwayChanged = away => _watcher?.SetAway(away) };
        _keys = new UndoKeys(app);
        app.DisplaysChanged += OnDisplaysChanged;
        if (CheckFolder is not null) app.PostToMain(() => Flyout.SaveImages(app, CheckFolder));
    }

    public void StopMainThread()
    {
        app.DisplaysChanged -= OnDisplaysChanged;
        _keys?.Dispose();
        _listener?.Dispose();
        _watcher?.Dispose();
        _tray?.Dispose();
    }

    void OnDisplaysChanged()
    {
        _tray?.Refresh();
        _watcher?.Request();
    }

    // ----- Render thread

    /// <summary>What to return to when hole placement ends. Tools are shared by all displays, so this is too.</summary>
    public Tool ToolBeforePlacement { get; set; }
    public Painter? Painter { get; private set; }

    public void CreateResources(Gpu gpu) => Painter = new Painter(gpu);
    public void ReleaseResources() { Painter?.Dispose(); Painter = null; }
    public IInterfaceLayer CreateLayer(Scene scene) => new Toolbar(app, this, scene);
}
