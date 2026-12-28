using Singularity.Rendering;
using Vortice.Direct2D1;
using Vortice.Mathematics;

namespace Singularity.Objects;

/// <summary>Falling objects, dropped files and pen drawings. All state is in the layers.</summary>
sealed class ObjectModule(App app) : IObjectModule
{
    public void CreateResources(Gpu gpu) { }
    public void ReleaseResources() { }
    public IObjectLayer CreateLayer(Scene scene) => new ObjectLayer(app, scene);
}

sealed class ObjectLayer(App app, Scene scene) : IObjectLayer
{
    const int MaxObjects = 64;
    /// <summary>At 100% scaling: pixels per second, pixels, and the eraser's width relative to the pen's.</summary>
    const float MaxSpeed = 3500, PlaceholderSize = 72, EraserFactor = 3;
    const float MaxSpin = 9, FadeSeconds = 0.25f;

    readonly List<Item> _items = []; // The last one is on top.
    readonly Collisions _collisions = new();
    /// <summary>Follow the real holes with a slight delay, so that objects glide when one is moved or reset. Empty while there are no objects.</summary>
    readonly List<(int Id, Vector2 Center)> _holes = [];
    Canvas? _canvas;
    /// <summary>Counts the strokes of all displays, which share one order of undoing. Render thread.</summary>
    static long _strokes;
    Grab? _grab;
    Vector2 _pointer;
    (float Width, float Height, float Dpi) _surface;
    Gpu? _gpu;
    ID2D1SolidColorBrush? _fill, _outline;

    // ----- Resources

    public void CreateResources(Gpu gpu)
    {
        _gpu = gpu;
        _fill = gpu.D2D.CreateSolidColorBrush(new Color4(0.55f, 0.57f, 0.60f, 0.35f));
        _outline = gpu.D2D.CreateSolidColorBrush(new Color4(0.9f, 0.9f, 0.9f, 0.7f));
    }

    public void ReleaseResources()
    {
        foreach (var item in _items) item.Sprite?.Dispose();
        _canvas?.ReleaseBitmap();
        _fill?.Dispose(); _outline?.Dispose();
        (_gpu, _fill, _outline) = (null, null, null);
    }

    public void SurfaceChanged()
    {
        var (old, now) = (_surface, (Width: (float)scene.Width, Height: (float)scene.Height, Dpi: scene.DpiScale));
        _surface = now;
        if (old == now || old.Width == 0) return;
        _holes.Clear();
        SyncHoles(null, 0);
        var ratio = new Vector2(now.Width / old.Width, now.Height / old.Height);
        foreach (var item in _items) // Same progress and angle; only the offset is in pixels.
        {
            (item.Offset, item.Velocity) = (item.Offset * ratio, item.Velocity * ratio);
            Follow(item);
        }
        // Strokes are tied to pixels, so a new resolution turns them into an object.
        if (_canvas is not null && (old.Width, old.Height) != (now.Width, now.Height)) Release(ratio);
    }

    // ----- Input

    public bool OnPointer(in PointerEvent e)
    {
        CheckTool();
        var tool = app.Tools.Active;
        if (e is { Kind: PointerKind.Down, Button: PointerButton.Left })
        {
            if (tool is Tool.Pen or Tool.Eraser) { BeginStroke(e.Position, tool == Tool.Eraser); return true; }
            return _grab is not null || tool == Tool.Hand && BeginDrag(e);
        }
        if (_canvas is { Drawing: true } canvas)
        {
            if (e.Kind is PointerKind.Move or PointerKind.Up) canvas.MoveTo(e.Position);
            if (Ends(e, PointerButton.Left)) canvas.End(++_strokes);
            return true;
        }
        if (e is { Kind: PointerKind.Down, Button: PointerButton.Right })
        {
            if (_grab is null && !(tool == Tool.Hand && BeginDrag(e))) return false;
            _grab!.BeginTurn(e.Position);
            return true;
        }
        if (_grab is not { } grab) return false;
        bool ends = Ends(e, grab.Button);
        if (grab.Pivot is not null && !ends)
        {
            if (e.Kind == PointerKind.Move) grab.Turn(e.Position, scene.DpiScale);
            else if (e is { Kind: PointerKind.Up, Button: PointerButton.Right }) // The left button still holds it, so it follows the pointer again, from where it is.
            {
                (grab.Slip, grab.Pivot, _pointer) = (HeldPosition(grab) - (e.Position - grab.Grip * Scale(grab.Item)), null, e.Position);
            }
        }
        else if (e.Kind == PointerKind.Move)
        {
            _pointer = e.Position;
            grab.Track(scene.ToScreen(e.Position), e.Timestamp);
            FollowPointer(grab);
        }
        else if (ends)
        {
            if (e.Kind == PointerKind.Up) _pointer = e.Position;
            var item = grab.Item;
            Place(item, HeldPosition(grab));
            item.Held = false;
            // Paused objects stand still; a throw must not wait for the end of the pause. Turning is no throw.
            item.Velocity = e.Kind == PointerKind.Up && !app.Paused && grab.Pivot is null ? Limit(grab.ThrowVelocity(scene.ToScreen(e.Position), e.Timestamp)) : default;
            _grab = null;
            return grab.Button == PointerButton.Left || grab.Turned;
        }
        return true;
    }

    static bool Ends(in PointerEvent e, PointerButton button) => e.Kind == PointerKind.Cancel || e.Kind == PointerKind.Up && e.Button == button;

    bool BeginDrag(in PointerEvent e)
    {
        if (TopmostAt(e.Position) is not { } item) return false;
        _items.Remove(item);
        _items.Add(item);
        var grip = (e.Position - item.Position) / Scale(item);
        float reach = item.Size.Length() / 2; // A tiny object can be caught beside its edge, which would be far off once it grows.
        _grab = new(item, grip.Length() > reach ? grip * (reach / grip.Length()) : grip, e.Button);
        _pointer = e.Position;
        _grab.Track(scene.ToScreen(e.Position), e.Timestamp);
        (item.Held, item.Velocity) = (true, default);
        return true;
    }

    /// <summary>To the display the pointer is on. After a turn the object can still be on its way there; then it changes over where it crosses the border.</summary>
    void FollowPointer(Grab grab)
    {
        var target = app.SceneAt(scene.ToScreen(_pointer));
        if (target is null || target == scene) return;
        if (grab.Slip != default) target = app.SceneAt(scene.ToScreen(_pointer - grab.Grip * Scale(grab.Item) + grab.Slip));
        if (target is null || target == scene) return;
        _items.Remove(grab.Item);
        _grab = null;
        scene.HandOff(target, grab);
    }

    public void Receive(object item, Vector2 pointer)
    {
        SyncHoles(null, 0);
        (_grab, _pointer) = ((Grab)item, pointer);
        var received = _grab.Item;
        MakeRoom();
        _items.Add(received);
        Place(received, HeldPosition(_grab));
        received.Prepare(scene.DpiScale, app.Settings.Current.ObjectRotation);
    }

    public void OnDrop(FileDrop drop)
    {
        SyncHoles(null, 0);
        float dpi = scene.DpiScale;
        var margin = Vector2.Min(new(PlaceholderSize * dpi / 2), new Vector2(scene.Width, scene.Height) / 2);
        int count = Math.Min(drop.Paths.Count, MaxObjects);
        for (int i = 0; i < count; i++)
        {
            // Several files fan out in a sunflower pattern; collisions then sort out what still overlaps.
            var (sin, cos) = MathF.SinCos(i * 2.4f);
            var p = drop.Position + new Vector2(cos, sin) * (PlaceholderSize * 0.75f * dpi * MathF.Sqrt(i));
            var item = new Item { HoleId = 0, Size = new(PlaceholderSize) };
            Add(item, Vector2.Clamp(p, margin, new Vector2(scene.Width, scene.Height) - margin), 0.04);
            if (!app.Paused) item.Shown *= 0.6f; // Pops up.
            Thumbnails.Load(app, item, drop.Paths[i], dpi, app.IsShot);
        }
    }

    public void ClearAll()
    {
        _canvas?.ReleaseBitmap();
        (_canvas, _grab) = (null, null);
        foreach (var item in _items) (item.Dying, item.Held) = (true, false);
    }

    // ----- Drawing

    void BeginStroke(Vector2 p, bool erase)
    {
        float width = ToolState.Thicknesses[app.Tools.Thickness] * scene.DpiScale;
        if (erase) _canvas?.Begin(p, width * EraserFactor / 2, null);
        else (_canvas ??= new(scene.Width, scene.Height)).Begin(p, width / 2, ToolState.Colors[app.Tools.Color]);
    }

    void CheckTool() { if (_canvas is not null && app.Tools.Active == Tool.Hand) ReleaseDrawing(); }

    public bool HasStrokes => _canvas is { IsBlank: false };
    public long LastStroke => _canvas?.Last ?? 0;
    public long NextStroke => _canvas?.Next ?? 0;
    public void UndoStroke() => _canvas?.Undo();
    public void RedoStroke() => _canvas?.Redo();
    public bool HasObjects => _items.Count > 0;

    public void ReleaseDrawing() => Release(Vector2.One);

    void Release(Vector2 ratio)
    {
        if (_canvas is not { } canvas) return;
        _canvas = null;
        canvas.End(++_strokes);
        canvas.ReleaseBitmap();
        if (canvas.Cut() is not var (sprite, center)) return;

        SyncHoles(null, 0);
        float dpi = scene.DpiScale, side = MathF.Min(scene.Width, scene.Height);
        float zoom = MathF.Min(1, side * MathF.Min(0.36f / sprite.Height, 0.55f / sprite.Width)); // Large drawings shrink to about a third of the screen.
        var item = new Item { HoleId = 0, Size = new Vector2(sprite.Width, sprite.Height) / dpi, Sprite = sprite, ZoomTarget = zoom };
        // People draw around the hole. Without a minimum such a drawing would be gone at once, the more so the larger it is.
        var hole = Nearest(center * ratio).Center;
        float axis = Orbit.For(hole, item.FullRadius(dpi), scene.Width, scene.Height).MeanAxis;
        Add(item, center * ratio, Math.Clamp(item.FullRadius(dpi) / axis, 0.15f, 0.5f));
        item.Zoom = 1 / item.Shown; // Appears exactly as drawn, wherever it is.
    }

    // ----- Placement

    void Add(Item item, Vector2 position, double least)
    {
        MakeRoom();
        _items.Add(item);
        Place(item, position, least);
        item.Shown = Orbit.SizeAt(item.S);
        item.Prepare(scene.DpiScale, app.Settings.Current.ObjectRotation);
    }

    void MakeRoom()
    {
        int alive = 0;
        Item? innermost = null;
        foreach (var item in _items)
        {
            if (item.Dying) continue;
            alive++;
            if (!item.Held && (innermost is null || item.S < innermost.S)) innermost = item;
        }
        if (alive >= MaxObjects && innermost is not null) innermost.Dying = true;
    }

    /// <summary>Puts an object on the path through this position around the nearest hole. What the path can't reach, such as a corner, becomes offset.</summary>
    void Place(Item item, Vector2 position, double least = 0)
    {
        item.HoleId = Nearest(position).Id;
        var orbit = OrbitOf(item);
        (double s, item.Angle) = orbit.Locate(position);
        item.S = Math.Clamp(s, least, 1);
        item.Path = orbit.At(item.S, item.Angle);
        (item.Offset, item.PathVelocity) = (position - item.Path, default);
    }

    /// <summary>Recomputes the path position after the hole or the screen changed.</summary>
    void Follow(Item item) => item.Path = OrbitOf(item).At(item.S, item.Angle);

    Orbit OrbitOf(Item item)
    {
        var center = _holes[0].Center;
        foreach (var hole in _holes) if (hole.Id == item.HoleId) center = hole.Center;
        return Orbit.For(center, item.FullRadius(scene.DpiScale), scene.Width, scene.Height);
    }

    (int Id, Vector2 Center) Nearest(Vector2 p)
    {
        var best = _holes[0];
        foreach (var hole in _holes) if (Vector2.DistanceSquared(p, hole.Center) < Vector2.DistanceSquared(p, best.Center)) best = hole;
        return best;
    }

    /// <summary>Takes over added, moved and removed holes. Returns false while a moved one is still being followed.</summary>
    /// <param name="holes">Null between frames: reads the settings, and only if nothing is known yet.</param>
    bool SyncHoles(IReadOnlyList<HoleView>? holes, float dt)
    {
        if (holes is null && _holes.Count > 0) return true;
        holes ??= HoleList.Layout(app.Settings.Current.HolesFor(scene.Id), scene.Width, scene.Height);
        bool settled = true, removed = false;
        foreach (var hole in holes)
        {
            int i = _holes.FindIndex(h => h.Id == hole.Id);
            if (i < 0) { _holes.Add((hole.Id, hole.Center)); continue; }
            var gap = hole.Center - _holes[i].Center;
            bool close = gap.LengthSquared() < 0.25f;
            _holes[i] = (hole.Id, close ? hole.Center : _holes[i].Center + gap * Ease(10, dt));
            settled &= close;
        }
        for (int i = _holes.Count - 1; i >= 0; i--)
        {
            bool known = false;
            foreach (var hole in holes) known |= hole.Id == _holes[i].Id;
            if (known) continue;
            _holes.RemoveAt(i);
            removed = true;
        }
        if (removed) foreach (var item in _items) if (!_holes.Exists(h => h.Id == item.HoleId)) Place(item, item.Position);
        return settled;
    }

    Item? TopmostAt(Vector2 p)
    {
        for (int i = _items.Count - 1; i >= 0; i--) if (!_items[i].Dying && _items[i].End is null && _items[i].Contains(p, 5 * scene.DpiScale)) return _items[i];
        return null;
    }

    float Scale(Item item) => MathF.Max(0.01f, item.Shown * item.Zoom * scene.DpiScale);
    /// <summary>Never outside the screen: the pointer can be, where no other display is.</summary>
    Vector2 HeldPosition(Grab grab) => Vector2.Clamp(grab.Pivot ?? _pointer - grab.Grip * Scale(grab.Item) + grab.Slip, default, new(scene.Width, scene.Height));
    Vector2 Limit(Vector2 velocity)
    {
        float most = MaxSpeed * scene.DpiScale, speed = velocity.Length();
        return speed > most ? velocity * (most / speed) : velocity;
    }
    static float Ease(float rate, float dt) => 1 - MathF.Exp(-rate * dt);

    // ----- Simulation

    public void Update(Frame frame)
    {
        CheckTool();
        if (_grab is { Pivot: null } grab) FollowPointer(grab); // Also while the pointer rests.
        if (_items.Count > 0) Simulate(frame);
        if (_items.Count == 0) _holes.Clear();
        if (app.Tools.Active is Tool.Pen or Tool.Eraser) scene.Pointer = Pointer.Cross;
        else if (_grab is not null) scene.Pointer = Pointer.Move;
        else if (app.Tools.Active == Tool.Hand && scene.Cursor.Inside && TopmostAt(scene.Cursor.Position) is not null) scene.Pointer = Pointer.Hand;
    }

    void Simulate(Frame frame)
    {
        float dpi = scene.DpiScale, dt = frame.Dt;
        bool settled = SyncHoles(frame.Holes, frame.RealDt), rotate = frame.Settings.ObjectRotation;
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            var item = _items[i];
            if (item.Dying && (item.Opacity -= frame.RealDt / FadeSeconds) <= 0)
            {
                item.Sprite?.Dispose();
                _items.RemoveAt(i);
                continue;
            }
            settled &= !item.Dying;
            Follow(item);
            if (item.Arrived is { } loaded)
            {
                var position = item.Position;
                (item.Arrived, item.Sprite, item.Size) = (null, loaded.Sprite, loaded.Size);
                Follow(item);
                item.Offset = position - item.Path; // The new size moves the path a little, not the object.
            }
            if (item.Zoom != item.ZoomTarget)
            {
                item.Zoom += (item.ZoomTarget - item.Zoom) * Ease(1.6f, dt);
                if (MathF.Abs(item.Zoom - item.ZoomTarget) < 0.004f)
                {
                    item.Zoom = item.ZoomTarget;
                    item.Sprite = item.Sprite?.Trim(item.Size.X * dpi * item.Zoom);
                }
            }
        }

        // The held object sweeps from where it was to the pointer, however far that is, so it can't pass through others.
        Vector2 from = default, to = default;
        if (_grab is { } grab)
        {
            if (grab.Pivot is null && grab.Slip != default)
            {
                grab.Slip = grab.Slip.LengthSquared() < 0.25f ? default : grab.Slip * (1 - Ease(10, frame.RealDt));
                settled = false;
            }
            (from, to) = (grab.Item.Position, HeldPosition(grab));
            grab.Item.Velocity = dt > 0 ? Limit((to - from) / dt) : default;
            grab.Item.PathVelocity = default;
        }
        int steps = dt > 0 ? Math.Clamp((int)MathF.Ceiling(MathF.Max(dt * 120 - 0.01f, Vector2.Distance(from, to) / (24 * dpi))), 1, 32) : 0;
        for (int i = 1; i <= steps; i++) Step(dt / steps, frame.Settings, _grab?.Item, Vector2.Lerp(from, to, (float)i / steps));
        if (_grab is not null) Place(_grab.Item, to);

        foreach (var item in _items)
        {
            if (item.End is not null) continue; // See Fall.
            float target = Orbit.SizeAt(item.S), gap = target - item.Shown;
            item.Shown += gap * Ease(12, item.Held ? frame.RealDt : dt);
            if (item.Held && MathF.Abs(gap) > 0.01f) settled = false;
            item.Zoom = MathF.Min(item.Zoom, MathF.Max(item.ZoomTarget, 1 / item.Shown)); // A drawing dragged outward right away must not balloon.
            item.Prepare(dpi, rotate);
        }
        if (frame.Paused && !settled) scene.RequestRedraw();
    }

    void Step(float dt, Settings settings, Item? held, Vector2 heldAt)
    {
        float dpi = scene.DpiScale, width = scene.Width, height = scene.Height, lifespan = settings.LifespanSeconds;
        foreach (var item in _items)
        {
            float idle = item.Held ? 0 : item.IdleSpin;
            item.Spin = Math.Clamp(idle + (item.Spin - idle) * MathF.Exp(-(item.Held ? 6 : 0.35f) * dt), -MaxSpin, MaxSpin);
            if (settings.ObjectRotation) item.Rotation = MathF.IEEERemainder(item.Rotation + item.Spin * dt, MathF.Tau);
            else (item.Rotation, item.Spin) = (item.Rest + MathF.IEEERemainder(item.Rotation - item.Rest, MathF.Tau) * MathF.Exp(-6 * dt), 0);

            if (item == held) { item.Offset = heldAt - item.Path; }
            else
            {
                var orbit = OrbitOf(item);
                item.Angle = MathF.IEEERemainder(item.Angle - orbit.AngularSpeed(item.S, item.Angle, lifespan) * dt, MathF.Tau); // Anticlockwise on screen, like the gas of the disk.
                if (item.End is null)
                {
                    float end = EndOf(item, lifespan);
                    item.S = Math.Max(0, item.S - dt * (1 - end) / lifespan); // From the edge of the screen to there in one lifespan.
                    if (!item.Dying && item.S <= end) Swallow(item);
                }
                if (item.End is not null) Fall(item, dt);
                var path = orbit.At(item.S, item.Angle);
                (item.PathVelocity, item.Path) = ((path - item.Path) / dt, path);

                // An overdamped spring back to the path. It stiffens towards the end, so that every object really ends in its hole.
                float rate = Math.Clamp(18 / MathF.Max(0.1f, (float)item.S * lifespan), 1, 12);
                item.Velocity = Limit((item.Velocity - item.Offset * (0.15f * rate * rate * dt)) * MathF.Exp(-1.5f * rate * dt));
                item.Offset += item.Velocity * dt;
                item.Offset = Vector2.Clamp(item.Position, default, new(width, height)) - path;
            }
            item.Prepare(dpi, settings.ObjectRotation);
        }
        _collisions.Resolve(_items, width, height, dpi, dt);
    }

    /// <summary>
    /// The progress at which the hole takes an object. At 0 it would be too late: an object shrinks to nothing long before, and
    /// the blast would come out of nowhere. So it falls in from here, while it can still be seen.
    /// </summary>
    static float EndOf(Item item, float lifespan)
    {
        float full = MathF.Max(item.Size.X, item.Size.Y) * item.ZoomTarget;
        return MathF.Max(Orbit.WhenSize(MathF.Min(30 / full, 0.4f)), Shock.Breath / Shock.BreathSpeed / lifespan);
    }

    void Swallow(Item item)
    {
        var center = _holes[0].Center;
        foreach (var hole in _holes) if (hole.Id == item.HoleId) center = hole.Center;
        item.End = scene.Swallow(center, Math.Clamp(0.75f + 2 * item.FullRadius(scene.DpiScale) / MathF.Min(scene.Width, scene.Height), 0.75f, 1.25f));
        if (item.End is not null) item.Fall = (item.End.Age, item.S, item.Shown);
    }

    /// <summary>Slowly at first, then all at once, in step with the wave.</summary>
    static void Fall(Item item, float dt)
    {
        float t = Math.Clamp(1 - item.End!.Age / item.Fall.Age, 0, 1), left = 1 - t * t * t;
        (item.S, item.Shown) = (item.Fall.S * left, item.Fall.Shown * left);
        (item.Offset, item.Velocity) = (item.Offset * MathF.Exp(-14 * dt), default);
        if (t == 1) (item.Dying, item.Opacity) = (true, 0);
    }

    // ----- Picture

    public void DrawObjects(Frame frame)
    {
        if (_items.Count == 0) return;
        var d2d = _gpu!.D2D;
        foreach (var item in _items)
        {
            var size = item.Size * Scale(item);
            if (size.X < 0.5f && size.Y < 0.5f) continue;
            d2d.Transform = Matrix3x2.CreateRotation(item.Rotation) * Matrix3x2.CreateTranslation(item.Position);
            var box = new Rect(-size.X / 2, -size.Y / 2, size.X, size.Y);
            float opacity = Math.Clamp(item.Opacity, 0, 1);
            if (item.Sprite is { } sprite)
            {
                d2d.DrawBitmap(sprite.For(size.X).Bitmap(_gpu), box, opacity, BitmapInterpolationMode.Linear, null);
                continue;
            }
            (_fill!.Opacity, _outline!.Opacity) = (opacity, opacity);
            var shape = new RoundedRectangle { Rect = box, RadiusX = size.X * 0.12f, RadiusY = size.X * 0.12f };
            d2d.FillRoundedRectangle(shape, _fill);
            d2d.DrawRoundedRectangle(shape, _outline, MathF.Max(1, size.X * 0.02f));
        }
        d2d.Transform = Matrix3x2.Identity;
    }

    public void DrawStrokes(Frame frame)
    {
        _canvas?.Draw(_gpu!);
        if (app.Tools.Active != Tool.Eraser || !scene.Cursor.Inside) return;
        float radius = ToolState.Thicknesses[app.Tools.Thickness] * scene.DpiScale * EraserFactor / 2;
        _outline!.Opacity = 1;
        _gpu!.D2D.DrawEllipse(new(scene.Cursor.Position, radius, radius), _outline, scene.DpiScale);
    }
}
