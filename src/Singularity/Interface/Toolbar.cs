using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace Singularity.Interface;

/// <summary>The toolbar of one display with its pop-outs and tooltips, and the handles of hole placement mode. Render thread.</summary>
sealed class Toolbar(App app, InterfaceModule module, Scene scene) : IInterfaceLayer
{
    enum Act { None, Grip, Hand, Draw, Holes, Clear, Eraser, Color, Thickness, Release, PickColor, PickThickness, Bin, Reset, Done }
    readonly record struct Item(Act Act, int Index = 0);
    readonly record struct Button(Item Item, Rect Rect);
    sealed record Panel(Rect Bounds, IReadOnlyList<Button> Buttons)
    {
        public static readonly Panel None = new(default, []);
    }
    /// <summary>A hole being dragged: the pointer keeps its distance to the centre. Start is where Cancel puts it back.</summary>
    sealed record Drag(int Id, Vector2 Offset, Vector2 Start);

    // Sizes at 100% scaling.
    const float Cell = 40, Pad = 5, GripWidth = 13, RowHeight = Cell + 2 * Pad, Gap = 6, Margin = 10, IconSize = 20, IconLine = 1.5f, Corner = 10, HandleRadius = 26;
    const float Faint = 0.4f, NearDistance = 110, TipDelay = 0.5f, DragThreshold = 5, Slide = 8;
    static readonly Item[] BarItems = [new(Act.Hand), new(Act.Draw), new(Act.Holes), new(Act.Clear)], DrawItems = [new(Act.Eraser), new(Act.Color), new(Act.Thickness), new(Act.Release)];
    static readonly float ColumnHeight = DrawItems.Length * Cell + 2 * Pad;
    static readonly string[] ColorNames = ["White", "Red", "Orange", "Green", "Blue"], ThicknessNames = ["Thin", "Medium", "Thick"];

    /// <summary>Size of everything here: the DPI scale, or less on a small display.</summary>
    float _s = 1;
    /// <summary>From the inside out: the bar, the column of the pen, and the row for colour or thickness beside it. The pill belongs to placement mode.</summary>
    Panel _bar = Panel.None, _draw = Panel.None, _pop = Panel.None, _pill = Panel.None;
    /// <summary>The column opens above the bar instead of below it, and the row to the left of the column instead of to the right.</summary>
    bool _up, _left;
    /// <summary>Which pop-out is open.</summary>
    Act _open;
    readonly Dictionary<string, IDWriteTextLayout> _texts = [];
    IDWriteTextFormat? _iconFont, _tipFont;

    Vector2? _pointer;
    Item _hover, _pressed, _tip;
    float _hoverTime, _barFade = Faint, _drawFade, _popFade, _tipFade, _pillFade;
    Drag? _drag;
    /// <summary>A press on the bar, relative to its corner. It moves the bar once it has travelled a little.</summary>
    Vector2? _grab;
    Vector2 _grabStart;
    bool _moving;

    bool Shown => app.Settings.Current.ShowToolbar;
    bool Placing => app.Tools.Active == Tool.PlaceHoles;
    bool Drawing => app.Tools.Active is Tool.Pen or Tool.Eraser;
    IReadOnlyList<HoleView> Holes => HoleList.Layout(app.Settings.Current.HolesFor(scene.Id), scene.Width, scene.Height);

    // ----- Resources and layout

    public void CreateResources(Rendering.Gpu gpu) => _barFade = Shown ? Faint : 0;

    public void ReleaseResources()
    {
        EndDrag(false);
        ReleaseTexts();
    }

    void ReleaseTexts()
    {
        foreach (var text in _texts.Values) text.Dispose();
        _texts.Clear();
        _iconFont?.Dispose(); _tipFont?.Dispose();
        (_iconFont, _tipFont) = (null, null);
    }

    public void SurfaceChanged()
    {
        ReleaseTexts();
        EndMove(false);
        var area = scene.WorkArea;
        float dpi = scene.DpiScale, widest = (ToolState.Colors.Count + 1) * Cell + 2 * Pad;
        // In the middle of the display there must be room for the column on one side, and beside that for the longest row.
        _s = Math.Clamp(Math.Min((area.Width - 2 * Margin * dpi) / (2 * (widest + Gap) + RowHeight), (area.Height - 2 * Margin * dpi) / (2 * (ColumnHeight + Gap) + RowHeight)), 0.1f, dpi);
        LayoutBars(app.Settings.Current.ToolbarPlaceFor(scene.Id));
        var dwrite = module.Painter!.Gpu.DWrite;
        _iconFont = dwrite.CreateTextFormat(Icons.FontName, IconSize * _s);
        _tipFont = dwrite.CreateTextFormat("Segoe UI", 12.5f * scene.DpiScale);
        _iconFont.TextAlignment = TextAlignment.Center;
        _iconFont.ParagraphAlignment = ParagraphAlignment.Center;
        _tipFont.WordWrapping = WordWrapping.NoWrap;
        _pill = Panel.None;
        LayoutPill();
    }

    void LayoutBars(Anchor at)
    {
        at = at.Clamped();
        float w = (GripWidth + BarItems.Length * Cell + 2 * Pad) * _s, h = RowHeight * _s;
        var (from, room) = BarRoom(w, h);
        var bar = new Rect(MathF.Round(from.X + at.X * room.X), MathF.Round(from.Y + at.Y * room.Y), w, h);
        var buttons = Row(bar with { X = bar.X + GripWidth * _s }, BarItems).Buttons;
        _bar = new(bar, [new(new(Act.Grip), new(bar.X, bar.Y, (GripWidth + Pad) * _s, h)), .. buttons]);

        var area = scene.WorkArea;
        float above = bar.Y - area.Y, below = area.Y + area.Height - bar.Y - h;
        bool up = below < (ColumnHeight + Gap + Margin) * _s && above > below;
        if (up != _up) (_up, _drawFade, _popFade) = (up, 0, 0); // Opens again on the other side.
        var pen = _bar.Buttons.First(b => b.Item.Act == Act.Draw).Rect;
        float width = RowHeight * _s, height = ColumnHeight * _s;
        (from, room) = BarRoom(width, height);
        float x = MathF.Round(Math.Clamp(pen.X + (pen.Width - width) / 2, from.X, from.X + room.X)), y = up ? bar.Y - Gap * _s - height : bar.Y + h + Gap * _s;
        _draw = new(new(x, y, width, height), [.. DrawItems.Select((item, i) => new Button(item, Square(x + Pad * _s, y + (Pad + i * Cell) * _s)))]);
        Open(_open);
    }

    /// <summary>Where the corner of the bar can be: the first position and how far it can go from there.</summary>
    (Vector2 From, Vector2 Room) BarRoom(float width, float height)
    {
        var area = scene.WorkArea;
        float m = Margin * scene.DpiScale;
        return (new(area.X + m, area.Y + m), Vector2.Max(Vector2.Zero, new(area.Width - 2 * m - width, area.Height - 2 * m - height)));
    }

    void Open(Act act)
    {
        _open = act;
        if (act == Act.None) return; // The old one stays for the fade.
        Item[] items = act == Act.Color ? [.. ToolState.Colors.Select((_, i) => new Item(Act.PickColor, i))] : [.. ToolState.Thicknesses.Select((_, i) => new Item(Act.PickThickness, i))];
        // Beside the button that opens it: to the right if there is room, otherwise to the left.
        var button = _draw.Buttons.First(b => b.Item.Act == act).Rect;
        var area = scene.WorkArea;
        float w = (items.Length * Cell + 2 * Pad) * _s, right = _draw.Bounds.X + _draw.Bounds.Width + Gap * _s;
        _left = right + w > area.X + area.Width - Margin * _s;
        _pop = Row(new(MathF.Round(_left ? _draw.Bounds.X - Gap * _s - w : right), button.Y - Pad * _s, w, RowHeight * _s), items);
    }

    /// <summary>Bin, reset and done. They stay where they are until a handle or the bar gets in the way, then take the free place nearest to the bottom middle.</summary>
    void LayoutPill()
    {
        const int Steps = 12;
        var area = scene.WorkArea;
        float w = (3 * Cell + 2 * Pad) * _s, h = RowHeight * _s, m = 3 * Margin * _s;
        var holes = Holes;
        if (_pill != Panel.None && Free(_pill.Bounds)) return;
        var room = Vector2.Max(Vector2.Zero, new(area.Width - 2 * m - w, area.Height - 2 * m - h));
        var places = from ix in Enumerable.Range(0, Steps + 1)
                     from iy in Enumerable.Range(0, Steps + 1)
                     let at = new Vector2(ix, iy) / Steps
                     orderby Vector2.DistanceSquared(at * room, new Vector2(0.5f, 1) * room)
                     select new Rect(MathF.Round(area.X + m + at.X * room.X), MathF.Round(area.Y + m + at.Y * room.Y), w, h);
        var all = places.ToList();
        var bounds = all.Where(Free).Concat(all.Where(p => !Overlap(p, _bar.Bounds))).Append(all[0]).First();
        _pill = Row(bounds, [new(Act.Bin), new(Act.Reset), new(Act.Done)]);

        bool Free(Rect p) => !Overlap(p, Grown(_bar.Bounds, Gap * _s)) && holes.All(hole => Distance(p, hole.Center) > (HandleRadius + 4) * _s);
    }

    Panel Row(Rect bounds, Item[] items) => new(bounds, [.. items.Select((item, i) => new Button(item, Square(bounds.X + (Pad + i * Cell) * _s, bounds.Y + Pad * _s)))]);
    Rect Square(float x, float y) => new(x, y, Cell * _s, Cell * _s);

    // ----- Input

    IEnumerable<Panel> Panels()
    {
        if (Shown && Drawing && _open != Act.None) yield return _pop;
        if (Shown && Drawing) yield return _draw;
        if (Shown) yield return _bar;
        if (Placing) yield return _pill;
    }

    bool OverPanel(Vector2 p) => Panels().Any(panel => Contains(panel.Bounds, p));
    Item Hit(Vector2 p) => Panels().SelectMany(panel => panel.Buttons).FirstOrDefault(b => Contains(b.Rect, p)).Item;
    /// <summary>The nearest handle; of two at the same place the one drawn on top.</summary>
    HoleView? HandleAt(Vector2 p) => Holes.Reverse().Where(h => Vector2.Distance(h.Center, p) <= HandleRadius * _s * 1.2f).OrderBy(h => Vector2.Distance(h.Center, p)).Cast<HoleView?>().FirstOrDefault();
    bool OverBin(Vector2 p) => Holes.Count > 1 && Distance(_pill.Buttons[0].Rect, p) < 8 * _s;

    public bool OnPointer(in PointerEvent e)
    {
        bool left = e.Button == PointerButton.Left;
        switch (e.Kind)
        {
            case PointerKind.Leave:
                _pointer = null;
                return false;
            case PointerKind.Cancel:
                EndDrag(true);
                EndMove(false);
                (_pointer, _pressed) = (null, default);
                return false;
            case PointerKind.Move:
                _pointer = e.Position;
                if (_drag is { } d) scene.Holes.Move(d.Id, e.Position + d.Offset);
                if (_grab is { } grab) MoveBar(e.Position, grab);
                break;
            case PointerKind.Down when _drag is null && _grab is null && _pressed == default:
                _pointer = e.Position;
                if (OverPanel(e.Position))
                {
                    if (!left) return true;
                    _pressed = Hit(e.Position);
                    if (Contains(_bar.Bounds, e.Position)) (_grab, _grabStart) = (e.Position - new Vector2(_bar.Bounds.X, _bar.Bounds.Y), e.Position);
                    return true;
                }
                Open(Act.None);
                if (Placing && left) Grab(e.Position);
                return Placing && e.Button != PointerButton.Right;
            case PointerKind.Up when left:
                _pointer = e.Position;
                if (_drag is { } held)
                {
                    bool remove = OverBin(e.Position);
                    EndDrag(false);
                    if (remove) scene.Holes.Remove(held.Id);
                }
                else if (_moving)
                {
                    EndMove(true);
                    return true;
                }
                else if (_pressed != default || _grab is not null)
                {
                    _grab = null;
                    var pressed = _pressed;
                    _pressed = default;
                    if (Hit(e.Position) == pressed) Do(pressed);
                    return true;
                }
                break;
        }
        return _drag is not null || _grab is not null || _pressed != default || OverPanel(e.Position) || Placing && e.Button != PointerButton.Right;
    }

    void Do(Item item)
    {
        _hoverTime = float.NegativeInfinity; // No tooltip for what was just clicked.
        var open = _open;
        Open(Act.None);
        var tools = app.Tools;
        switch (item.Act)
        {
            case Act.Hand: tools.Active = Tool.Hand; break;
            case Act.Draw: tools.Active = Tool.Pen; break;
            case Act.Eraser: tools.Active = tools.Active == Tool.Eraser ? Tool.Pen : Tool.Eraser; break;
            case Act.Color or Act.Thickness: if (open != item.Act) Open(item.Act); break;
            case Act.PickColor: tools.Color = item.Index; tools.Active = Tool.Pen; break;
            case Act.PickThickness: tools.Thickness = item.Index; break; // The eraser has one, too.
            case Act.Release: app.Post(Command.ReleaseDrawing); break;
            case Act.Clear: app.Post(Command.ClearAll); break;
            case Act.Holes when !Placing: (module.ToolBeforePlacement, tools.Active) = (tools.Active, Tool.PlaceHoles); break;
            case Act.Holes or Act.Done: tools.Active = module.ToolBeforePlacement; break;
            case Act.Reset: scene.Holes.Reset(); break;
        }
    }

    void MoveBar(Vector2 p, Vector2 grab)
    {
        if (!_moving && Vector2.Distance(p, _grabStart) < DragThreshold * scene.DpiScale) return;
        (_moving, _pressed) = (true, default);
        LayoutBars(PlaceOf(p - grab));
    }

    void EndMove(bool keep)
    {
        bool moved = _moving;
        (_grab, _moving) = (null, false);
        if (!moved) return;
        if (keep) app.Settings.Update(s => s.WithToolbarPlace(scene.Id, PlaceOf(new(_bar.Bounds.X, _bar.Bounds.Y))));
        else LayoutBars(app.Settings.Current.ToolbarPlaceFor(scene.Id));
    }

    Anchor PlaceOf(Vector2 corner)
    {
        var (from, room) = BarRoom(_bar.Bounds.Width, _bar.Bounds.Height);
        var at = (corner - from) / Vector2.Max(room, Vector2.One);
        return new Anchor(at.X, at.Y).Clamped();
    }

    void Grab(Vector2 p)
    {
        if (HandleAt(p) is { } hole) _drag = new(hole.Id, hole.Center - p, hole.Center);
        else
        {
            var spot = FreeSpot(p, -1);
            if (scene.Holes.Place(spot) is >= 0 and var id) _drag = new(id, spot - p, spot); // A new hole can be dragged on at once.
        }
        if (_drag is not null) scene.Holes.Dragging = true;
    }

    void EndDrag(bool putBack)
    {
        if (_drag is not { } d) return;
        _drag = null;
        if (putBack) scene.Holes.Move(d.Id, d.Start);
        else if (Holes.FirstOrDefault(h => h.Id == d.Id) is { DiskRadius: > 0 } hole && FreeSpot(hole.Center, d.Id) is var spot && spot != hole.Center) scene.Holes.Move(d.Id, spot);
        scene.Holes.Dragging = false;
    }

    /// <summary>The nearest place where the handle of a hole touches no other handle and no bar, so that it can be grabbed again.</summary>
    Vector2 FreeSpot(Vector2 wish, int id)
    {
        float r = HandleRadius * _s, apart = 2 * r + 4 * _s;
        var others = Holes.Where(h => h.Id != id).ToList();
        var area = scene.WorkArea;
        // HoleList keeps holes off the edges of the display; stay inside its limits, or it would push a hole back onto another one.
        Vector2 size = new(scene.Width, scene.Height), low = Limit(0), high = Limit(1);
        low = Vector2.Max(low, new(area.X + r, area.Y + r));
        high = Vector2.Max(low, Vector2.Min(high, new(area.X + area.Width - r, area.Y + area.Height - r)));
        for (float d = 0; d < size.Length(); d += r / 6)
        {
            int count = d == 0 ? 1 : 72;
            for (int i = 0; i < count; i++)
            {
                var p = wish + d * new Vector2(MathF.Cos(i * MathF.Tau / count), MathF.Sin(i * MathF.Tau / count));
                if (d == 0) p = Vector2.Clamp(p, low, high);
                else if (p != Vector2.Clamp(p, low, high)) continue;
                if (others.All(h => Vector2.Distance(h.Center, p) >= apart) && Distance(_bar.Bounds, p) > r && Distance(_pill.Bounds, p) > r) return p;
            }
        }
        return wish;

        Vector2 Limit(float end) { var h = new Hole(0, end, end).Clamped(); return new Vector2(h.X, h.Y) * size; }
    }

    // ----- Frame

    public void Update(Frame frame)
    {
        if (!Placing) EndDrag(false); // Another display can change the tool.
        if (!Shown && _grab is not null) { EndMove(false); _pressed = default; }
        // The router keeps a Leave to itself during another layer's drag, so ask the cursor as well.
        var pointer = scene.Cursor.Inside || _drag is not null || _grab is not null || _pressed != default ? _pointer : null;
        if (!Drawing) _open = Act.None;
        if (Placing && _drag is null) LayoutPill();

        var hover = pointer is { } at && _drag is null && !_moving ? Hit(at) : default;
        if (hover != _hover)
        {
            _hoverTime = _tipFade > 0.3f && hover != default ? TipDelay : 0; // Moving along the icons shows the next tooltip at once.
            _hover = hover;
        }
        else if (hover != default) _hoverTime += frame.RealDt;
        bool showTip = hover != default && _hoverTime >= TipDelay && _pressed == default;
        if (showTip) _tip = hover;

        bool near = Placing || _moving || _open != Act.None || pointer is { } p && Panels().Any(panel => Distance(panel.Bounds, p) < NearDistance * _s);
        // Every fade must run, hence | instead of ||.
        bool moving = Ease(ref _barFade, !Shown ? 0 : near ? 1 : Faint, frame.RealDt, near || !Shown ? 12 : 4)
            | Ease(ref _drawFade, Drawing ? 1 : 0, frame.RealDt, 16)
            | Ease(ref _popFade, _open != Act.None ? 1 : 0, frame.RealDt, 18)
            | Ease(ref _pillFade, Placing ? 1 : 0, frame.RealDt, 12)
            | Ease(ref _tipFade, showTip ? 1 : 0, frame.RealDt, 18)
            | hover != default && _pressed == default && _hoverTime is >= 0 and < TipDelay;
        if (moving) scene.RequestRedraw();

        if (_drag is not null || _moving || hover.Act == Act.Grip) scene.Pointer = Pointer.Move;
        else if (pointer is not { } q) { }
        else if (hover != default) scene.Pointer = Enabled(hover) ? Pointer.Hand : Pointer.Arrow;
        else if (OverPanel(q)) scene.Pointer = Pointer.Arrow;
        else if (Placing) scene.Pointer = HandleAt(q) is not null ? Pointer.Move : Holes.Count < HoleList.Max ? Pointer.Cross : Pointer.Arrow;
    }

    static bool Ease(ref float value, float target, float dt, float speed)
    {
        value += (target - value) * (1 - MathF.Exp(-speed * dt));
        if (MathF.Abs(value - target) < 0.01f) value = target;
        return value != target;
    }

    /// <summary>The last hole cannot be removed. Release and clear act on every display.</summary>
    bool Enabled(Item item) => item.Act switch
    {
        Act.Bin => Holes.Count > 1,
        Act.Release => AnyLayer(o => o.HasStrokes),
        Act.Clear => AnyLayer(o => o.HasStrokes || o.HasObjects),
        _ => true,
    };

    bool AnyLayer(Func<IObjectLayer, bool> test)
    {
        foreach (var scene in app.Scenes) if (test(scene.Objects)) return true;
        return false;
    }

    bool Active(Item item) => item.Act switch
    {
        Act.Hand => app.Tools.Active == Tool.Hand,
        Act.Draw => Drawing,
        Act.Eraser => app.Tools.Active == Tool.Eraser,
        Act.Holes => Placing,
        Act.Color or Act.Thickness => _open == item.Act,
        Act.PickColor => app.Tools.Color == item.Index,
        Act.PickThickness => app.Tools.Thickness == item.Index,
        Act.Bin => _drag is not null && _pointer is { } p && OverBin(p),
        _ => false,
    };

    static string Tip(Item item) => item.Act switch
    {
        Act.Grip => "Drag to move the toolbar",
        Act.Hand => "Drag and throw objects, turn them with the right button",
        Act.Draw => "Draw (Ctrl+Z undoes, Ctrl+Y redoes)",
        Act.Eraser => "Eraser",
        Act.Color => "Pen colour",
        Act.Thickness => "Thickness",
        Act.Release => "Release drawing",
        Act.Holes => "Place black holes",
        Act.Clear => "Clear all",
        Act.PickColor => ColorNames[item.Index],
        Act.PickThickness => ThicknessNames[item.Index],
        Act.Bin => "Drop a black hole here to remove it",
        Act.Reset => "Back to one centred black hole",
        _ => "Done",
    };

    // ----- Drawing

    public void Draw(Frame frame)
    {
        var paint = module.Painter!;
        if (_pillFade > 0)
        {
            foreach (var hole in frame.Holes.OrderBy(h => h.Id == _drag?.Id)) // The held one on top.
            {
                bool held = _drag?.Id == hole.Id;
                DrawHandle(paint, hole.Center, held, Icons.Move, held && Active(new(Act.Bin)) ? 0.3f : _pillFade);
            }
            if (Placing && _drag is null && !_moving && frame.Holes.Count < HoleList.Max && scene.Cursor.Inside && _pointer is { } p && !OverPanel(p) && HandleAt(p) is null)
                DrawHandle(paint, FreeSpot(p, -1), false, Icons.Add, 0.55f);
            DrawPanel(paint, _pill, _pillFade);
        }
        // Each part slides out from under the one before.
        if (_popFade > 0) DrawPanel(paint, _pop, _popFade * _drawFade, new Vector2(_left ? Slide : -Slide, 0) * (1 - _popFade));
        if (_drawFade > 0) DrawPanel(paint, _draw, _drawFade * _barFade, new Vector2(0, _up ? Slide : -Slide) * (1 - _drawFade));
        if (_barFade > 0) DrawPanel(paint, _bar, _barFade);
        if (_tipFade > 0) DrawTip(paint);
    }

    /// <summary>The dark ring under the white one keeps it visible on the bright disk.</summary>
    void DrawHandle(Painter paint, Vector2 center, bool held, string icon, float opacity)
    {
        float r = HandleRadius * _s;
        paint.Disc(center, r, Painter.Black, (held ? 0.65f : 0.45f) * opacity);
        paint.Ring(center, r, 5 * _s, Painter.Black, 0.45f * opacity);
        paint.Ring(center, r, (held ? 2.6f : 1.8f) * _s, Painter.White, opacity);
        DrawGlyph(paint, icon, center, opacity);
    }

    void DrawPanel(Painter paint, Panel panel, float opacity, Vector2 shift = default)
    {
        var d2d = paint.Gpu.D2D;
        var before = d2d.Transform;
        d2d.Transform = Matrix3x2.CreateTranslation(shift * _s) * before;
        paint.Plate(panel.Bounds, Corner * _s, Math.Max(1, _s), opacity);
        foreach (var (item, rect) in panel.Buttons)
        {
            if (item.Act == Act.Grip) { DrawGrip(paint, rect, opacity * (_moving || item == _hover ? 0.9f : 0.4f)); continue; }
            bool active = Active(item), enabled = Enabled(item), hover = item == _hover && enabled;
            float inset = 2 * _s;
            var inner = new Rect(rect.X + inset, rect.Y + inset, rect.Width - 2 * inset, rect.Height - 2 * inset);
            float fill = (active ? 0.20f : 0) + (hover ? item == _pressed ? 0.20f : 0.10f : 0);
            if (fill > 0) paint.Fill(inner, (Corner - 3) * _s, Painter.White, fill * opacity);
            if (active) paint.Outline(inner, (Corner - 3) * _s, 1.2f * _s, Painter.White, 0.65f * opacity);
            DrawIcon(paint, item, new(rect.X + rect.Width / 2, rect.Y + rect.Height / 2), opacity * (enabled ? 1 : 0.35f));
        }
        d2d.Transform = before;
    }

    void DrawGrip(Painter paint, Rect r, float alpha)
    {
        for (int i = 0; i < 6; i++) paint.Disc(new(r.X + r.Width / 2 + (i % 2 * 5 - 1.5f) * _s, r.Y + r.Height / 2 + (i / 2 - 1) * 5.5f * _s), 1.15f * _s, Painter.White, alpha);
    }

    void DrawIcon(Painter paint, Item item, Vector2 c, float alpha)
    {
        switch (item.Act)
        {
            case Act.Color or Act.PickColor:
                paint.Disc(c, 8 * _s, ToolState.Colors[item.Act == Act.Color ? app.Tools.Color : item.Index], alpha);
                paint.Ring(c, 8 * _s, IconLine * _s, Painter.White, alpha);
                break;
            case Act.Thickness: // The chosen one of three lines stands out.
                for (int i = 0; i < 3; i++) Dash(new(c.X, c.Y + (i * 6.5f - 7) * _s), 17, 1.4f + i * 1.7f, i == app.Tools.Thickness ? 1 : 0.45f);
                break;
            case Act.PickThickness: Dash(c, 24, ToolState.Thicknesses[item.Index], 1); break;
            case Act.Release: paint.Lines(Icons.Release, c, IconSize * _s, IconLine * _s, alpha); break;
            case Act.Holes: paint.Lines(Icons.Hole, c, (IconSize + 2) * _s, IconLine * _s, alpha); break;
            default:
                DrawGlyph(paint, item.Act switch
                {
                    Act.Hand => Icons.Hand, Act.Draw => Icons.Pen, Act.Eraser => Icons.Eraser, Act.Clear or Act.Bin => Icons.Bin, Act.Reset => Icons.Reset, _ => Icons.Done,
                }, c, alpha);
                break;
        }

        void Dash(Vector2 center, float length, float width, float strength)
        {
            var half = new Vector2((length - width) / 2 * _s, 0);
            paint.Line(center - half, center + half, width * _s, alpha * strength);
        }
    }

    void DrawGlyph(Painter paint, string glyph, Vector2 center, float alpha)
    {
        float box = 2 * IconSize * _s;
        paint.Text(TextLayout(glyph, _iconFont!, box), center - new Vector2(box / 2), alpha);
    }

    /// <summary>Above or below its row, or beside its column, beyond every open bar and always inside the work area.</summary>
    void DrawTip(Painter paint)
    {
        var open = Panels().ToList();
        if (open.Find(p => p.Buttons.Any(b => b.Item == _tip)) is not { } panel) return;
        var button = panel.Buttons.First(b => b.Item == _tip).Rect;
        float s = scene.DpiScale, gap = 7 * s;
        var layout = TextLayout(Tip(_tip), _tipFont!, 0);
        var size = new Vector2(layout.Metrics.Width + 18 * s, layout.Metrics.Height + 10 * s);
        var area = scene.WorkArea;
        float x = Math.Clamp(button.X + (button.Width - size.X) / 2, area.X, Math.Max(area.X, area.X + area.Width - size.X));
        float above = Beyond(true), below = Beyond(false);
        if (panel == _draw)
        {
            float y = MathF.Round(button.Y + (button.Height - size.Y) / 2), right = _draw.Bounds.X + _draw.Bounds.Width + gap, left = _draw.Bounds.X - gap - size.X;
            bool Fits(float x) => x >= area.X && x + size.X <= area.X + area.Width && !open.Any(p => Overlap(p.Bounds, new(x, y, size.X, size.Y)));
            Show(new(MathF.Round(Fits(right) || !Fits(left) ? right : left), y));
            return;
        }
        // The nearer side, unless it leaves the display.
        bool up = above >= area.Y && (below + size.Y > area.Y + area.Height || panel.Bounds.Y - above <= below - panel.Bounds.Y);
        Show(new(MathF.Round(x), MathF.Round(up ? above : below)));

        float Beyond(bool up)
        {
            var from = panel.Bounds;
            while (true)
            {
                float y = up ? from.Y - gap - size.Y : from.Y + from.Height + gap;
                if (open.Find(p => Overlap(p.Bounds, new(x, y, size.X, size.Y))) is not { } next) return y;
                from = next.Bounds;
            }
        }
        void Show(Vector2 at)
        {
            paint.Plate(new(at.X, at.Y, size.X, size.Y), 6 * s, Math.Max(1, s), _tipFade, 0.8f);
            paint.Text(layout, at + new Vector2(9, 5) * s, _tipFade);
        }
    }

    IDWriteTextLayout TextLayout(string text, IDWriteTextFormat format, float box) =>
        _texts.TryGetValue(text, out var layout) ? layout : _texts[text] = module.Painter!.Gpu.DWrite.CreateTextLayout(text, format, box, box);

    static Rect Grown(Rect r, float by) => new(r.X - by, r.Y - by, r.Width + 2 * by, r.Height + 2 * by);
    static bool Overlap(Rect a, Rect b) => a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;
    static bool Contains(Rect r, Vector2 p) => p.X >= r.X && p.Y >= r.Y && p.X < r.X + r.Width && p.Y < r.Y + r.Height;
    static float Distance(Rect r, Vector2 p) => Vector2.Distance(p, Vector2.Clamp(p, new(r.X, r.Y), new(r.X + r.Width, r.Y + r.Height)));
}
