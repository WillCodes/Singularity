namespace Singularity.Rendering;

/// <summary>Takes queued input to the layers, in the order given in Contracts.cs, and keeps track of the pointer. Render thread only.</summary>
sealed class InputRouter(App app)
{
    /// <summary>Who receives the rest of a press. Source is the scene whose window holds the mouse; Scene can become another one in a hand-off.</summary>
    sealed record Capture(Scene Source, Scene Scene, bool ByInterface, PointerButton Button);
    Capture? _capture;
    Scene? _backgroundPress;
    Vector2 _screen;

    /// <summary>Right-click that no layer wanted. Called on the render thread.</summary>
    public Action<Scene, Vector2>? BackgroundMenu { get; init; }

    public void Run()
    {
        while (app.Input.TryDequeue(out var item)) if (Find(item.Display) is { } scene) Route(scene, item.Event);
        while (app.Drops.TryDequeue(out var item))
        {
            if (Find(item.Display) is not { } scene) continue;
            scene.Objects.OnDrop(item.Drop);
            scene.Wake();
        }
        while (app.Commands.TryDequeue(out var command))
        {
            if (command is Command.Undo or Command.Redo) { Step(command); continue; }
            foreach (var scene in app.Scenes)
            {
                if (command == Command.ClearAll) scene.Objects.ClearAll();
                else scene.Objects.ReleaseDrawing();
                scene.Wake();
            }
        }
    }

    /// <summary>Displays share one order of strokes. A new stroke on any of them makes redoing impossible, as everywhere.</summary>
    void Step(Command command)
    {
        long last = app.Scenes.Select(s => s.Objects.LastStroke).DefaultIfEmpty().Max();
        if (command == Command.Undo)
        {
            if (last > 0) Change(app.Scenes.First(s => s.Objects.LastStroke == last), o => o.UndoStroke());
        }
        else if (app.Scenes.Where(s => s.Objects.NextStroke > last).MinBy(s => s.Objects.NextStroke) is { } next) Change(next, o => o.RedoStroke());

        static void Change(Scene scene, Action<IObjectLayer> change) { change(scene.Objects); scene.Wake(); }
    }

    Scene? Find(string display) => app.Scenes.FirstOrDefault(s => s.Id == display);

    void Route(Scene scene, PointerEvent e)
    {
        scene.Wake();
        TrackCursor(scene, e);

        if (_capture is { } c)
        {
            if (c.Source != scene) return; // Another window cannot report during a capture, except for a stray Leave.
            if (e.Kind == PointerKind.Leave) return;
            bool used = Deliver(c, e with { Position = c.Scene.FromScreen(_screen) });
            if (e.Kind != PointerKind.Cancel && !(e.Kind == PointerKind.Up && e.Button == c.Button)) return;
            _capture = null;
            if (!used && !c.ByInterface && e is { Kind: PointerKind.Up, Button: PointerButton.Right }) BackgroundMenu?.Invoke(scene, e.Position);
            return;
        }
        if (e.Kind is PointerKind.Leave or PointerKind.Cancel)
        {
            _backgroundPress = null;
            scene.Interface.OnPointer(e);
            scene.Objects.OnPointer(e);
            return;
        }

        bool byInterface = scene.Interface.OnPointer(e);
        bool consumed = byInterface || scene.Objects.OnPointer(e);
        if (e.Kind == PointerKind.Down)
        {
            if (consumed) _capture = new(scene, scene, byInterface, e.Button);
            _backgroundPress = !consumed && e.Button == PointerButton.Right ? scene : null;
        }
        else if (e.Kind == PointerKind.Up && e.Button == PointerButton.Right)
        {
            if (!consumed && _backgroundPress == scene) BackgroundMenu?.Invoke(scene, e.Position);
            _backgroundPress = null;
        }
    }

    void TrackCursor(Scene scene, PointerEvent e)
    {
        if (e.Kind == PointerKind.Leave) { scene.LeaveCursor(); return; }
        if (e.Kind == PointerKind.Cancel) return;
        _screen = scene.ToScreen(e.Position);
        // During a press the window that holds the mouse also reports positions on other displays. The bounds check is only needed then.
        bool held = _capture is not null;
        foreach (var other in app.Scenes)
        {
            if (held ? other.Display.Bounds.Contains(_screen) : other == scene) { other.MoveCursor(other.FromScreen(_screen)); if (other != scene) other.Wake(); }
            else other.LeaveCursor();
        }
    }

    static bool Deliver(Capture c, PointerEvent e)
    {
        c.Scene.Wake();
        return c.ByInterface ? c.Scene.Interface.OnPointer(e) : c.Scene.Objects.OnPointer(e);
    }

    public void HandOff(Scene from, Scene target, object item)
    {
        if (_capture is { ByInterface: false } c && c.Scene == from) _capture = c with { Scene = target };
        target.Objects.Receive(item, target.FromScreen(_screen));
        from.Wake();
        target.Wake();
    }

    /// <summary>A scene is about to go.</summary>
    public void Forget(Scene scene)
    {
        if (_backgroundPress == scene) _backgroundPress = null;
        if (_capture is not { } c || c.Source != scene && c.Scene != scene) return;
        _capture = null;
        // The holder may be a surviving scene whose source window is going away.
        Deliver(c, new(PointerKind.Cancel, PointerButton.None, c.Scene.FromScreen(_screen), System.Diagnostics.Stopwatch.GetTimestamp()));
    }
}
