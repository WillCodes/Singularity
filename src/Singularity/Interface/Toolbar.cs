using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace Singularity.Interface;

/// <summary>The toolbar of one display with its pop-outs and tooltips, and the handles of hole placement mode. Render thread.</summary>
sealed class Toolbar(App app, InterfaceModule module, Scene scene) : IInterfaceLayer
{
    enum Act { None, Hand, Pen, Eraser, Color, Thickness, Release, Holes, Clear, PickColor, PickThickness, Bin, Reset, Done }
    readonly record struct Item(Act Act, int Index = 0);
    readonly record struct Button(Item Item, Rect Rect);
    sealed record Panel(Rect Bounds, IReadOnlyList<Button> Buttons)
    {
        public static readonly Panel None = new(default, []);
    }
    /// <summary>A hole being dragged: the pointer keeps its distance to the centre. Start is where Cancel puts it back.</summary>
    sealed record Drag(int Id, Vector2 Offset, Vector2 Start);

    // Sizes at 100% scaling.
    const float Cell = 40, Pad = 5, GroupGap = 9, Margin = 10, IconSize = 20, IconLine = 1.5f, Corner = 10, HandleRadius = 26;
    const float Faint = 0.32f, NearDistance = 110, TipDelay = 0.5f;
    static readonly Act[][] Groups = [[Act.Hand, Act.Pen, Act.Eraser], [Act.Color, Act.Thickness], [Act.Release, Act.Holes, Act.Clear]];
    static readonly string[] ColorNames = ["White", "Red", "Orange", "Green", "Blue"], ThicknessNames = ["Thin", "Medium", "Thick"];

    /// <summary>Size of everything here: the DPI scale, or less on a short display.</summary>
    float _s = 1;
    Panel _bar = Panel.None, _pop = Panel.None, _pill = Panel.None;
    Act _open;
    readonly Dictionary<string, IDWriteTextLayout> _texts = [];
    IDWriteTextFormat? _iconFont, _tipFont;

    Vector2? _pointer;
    Item _hover, _pressed, _tip;
    float _hoverTime, _barFade = Faint, _popFade, _tipFade, _pillFade;
    Drag? _drag;

    bool Placing => app.Tools.Active == Tool.PlaceHoles;
    IReadOnlyList<HoleView> Holes => HoleList.Layout(app.Settings.Current.HolesFor(scene.Id), scene.Width, scene.Height);

    // ----- Resources and layout

    public void CreateResources(Rendering.Gpu gpu) { }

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
        LayoutBar();
        var dwrite = module.Painter!.Gpu.DWrite;
        _iconFont = dwrite.CreateTextFormat(Icons.FontName, IconSize * _s);
        _tipFont = dwrite.CreateTextFormat("Segoe UI", 12.5f * scene.DpiScale);
        _iconFont.TextAlignment = TextAlignment.Center;
        _iconFont.ParagraphAlignment = ParagraphAlignment.Center;
        _tipFont.WordWrapping = WordWrapping.NoWrap;
        LayoutPill();
        if (_open != Act.None) Open(_open);
    }

    /// <summary>One column. If the display is too short for that, it shrinks a little, then wraps into more columns.</summary>
    void LayoutBar()
    {
        var area = scene.WorkArea;
        float dpi = scene.DpiScale, room = area.Height - 2 * Margin * dpi;
        int count = Groups.Sum(g => g.Length), columns = 0;
        float fit;
        do
        {
            columns++;
            fit = Math.Min(room / Length(columns), area.Width / 2 / (columns * Cell + 2 * Pad));
        }
        while (fit < 0.8f * dpi && columns < count);
        _s = Math.Clamp(fit, 0.1f, dpi);

        float Length(int columns) => (count + columns - 1) / columns * Cell + 2 * Pad + (columns == 1 ? (Groups.Length - 1) * GroupGap : 0);
        float w = (columns * Cell + 2 * Pad) * _s, h = Length(columns) * _s;
        float x = MathF.Round(area.X + area.Width - Margin * dpi - w), y = MathF.Round(area.Y + (area.Height - h) / 2);
        var buttons = new List<Button>();
        float gaps = 0;
        foreach (var group in Groups)
        {
            foreach (var act in group)
            {
                int i = buttons.Count;
                buttons.Add(new(new(act), Square(x + (Pad + i % columns * Cell) * _s, y + (Pad + i / columns * Cell + gaps) * _s)));
            }
            if (columns == 1) gaps += GroupGap;
        }
        _bar = new(new(x, y, w, h), buttons);
    }

    /// <summary>Bin, reset and done, at the bottom or at the top: wherever no handle is in the way.</summary>
    void LayoutPill()
    {
        var area = scene.WorkArea;
        float w = (3 * Cell + 2 * Pad) * _s, h = (Cell + 2 * Pad) * _s, x = MathF.Round(area.X + (area.Width - w) / 2), gap = 3 * Margin * _s;
        var holes = Holes;
        var places = new[] { area.Y + area.Height - gap - h, area.Y + gap, area.Y + area.Height / 4 }.Select(y => new Rect(x, MathF.Round(y), w, h)).ToArray();
        var bounds = places.Where(p => holes.All(hole => Distance(p, hole.Center) > HandleRadius * _s)).DefaultIfEmpty(places[0]).First();
        _pill = Row(bounds, [new(Act.Bin), new(Act.Reset), new(Act.Done)]);
    }

    void Open(Act act)
    {
        _open = act;
        if (act == Act.None) return; // The old one stays for the fade.
        var items = act == Act.Color ? ToolState.Colors.Select((_, i) => new Item(Act.PickColor, i)) : ToolState.Thicknesses.Select((_, i) => new Item(Act.PickThickness, i));
        var row = items.ToArray();
        var area = scene.WorkArea;
        var button = _bar.Buttons.First(b => b.Item.Act == act).Rect;
        float w = (row.Length * Cell + 2 * Pad) * _s, h = (Cell + 2 * Pad) * _s;
        float y = Math.Clamp(button.Y + button.Height / 2 - h / 2, area.Y, Math.Max(area.Y, area.Y + area.Height - h));
        _pop = Row(new(_bar.Bounds.X - 6 * _s - w, MathF.Round(y), w, h), row);
    }

    Panel Row(Rect bounds, Item[] items) => new(bounds, [.. items.Select((item, i) => new Button(item, Square(bounds.X + (Pad + i * Cell) * _s, bounds.Y + Pad * _s)))]);
    Rect Square(float x, float y) => new(x, y, Cell * _s, Cell * _s);

    // ----- Input

    IEnumerable<Panel> Panels()
    {
        if (_open != Act.None) yield return _pop;
        yield return _bar;
        if (Placing) yield return _pill;
    }

    bool OverPanel(Vector2 p) => Panels().Any(panel => Contains(panel.Bounds, p));
    Item Hit(Vector2 p) => Panels().SelectMany(panel => panel.Buttons).FirstOrDefault(b => Contains(b.Rect, p)).Item;
    HoleView? HandleAt(Vector2 p) => Holes.Where(h => Vector2.Distance(h.Center, p) <= HandleRadius * _s * 1.2f).OrderBy(h => Vector2.Distance(h.Center, p)).Cast<HoleView?>().FirstOrDefault();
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
                (_pointer, _pressed) = (null, default);
                return false;
            case PointerKind.Move:
                _pointer = e.Position;
                if (_drag is { } d) scene.Holes.Move(d.Id, KeepClear(e.Position + d.Offset));
                break;
            case PointerKind.Down when _drag is null && _pressed == default:
                _pointer = e.Position;
                if (OverPanel(e.Position))
                {
                    if (left) _pressed = Hit(e.Position);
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
                else if (_pressed != default)
                {
                    var pressed = _pressed;
                    _pressed = default;
                    if (Hit(e.Position) == pressed) Do(pressed);
                    return true;
                }
                break;
        }
        return _drag is not null || _pressed != default || OverPanel(e.Position) || Placing && e.Button != PointerButton.Right;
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
            case Act.Pen: tools.Active = Tool.Pen; break;
            case Act.Eraser: tools.Active = Tool.Eraser; break;
            case Act.Color or Act.Thickness: if (open != item.Act) Open(item.Act); break;
            // Whoever picks a colour or a thickness wants to draw with it.
            case Act.PickColor: tools.Color = item.Index; tools.Active = Tool.Pen; break;
            case Act.PickThickness: tools.Thickness = item.Index; if (tools.Active != Tool.Eraser) tools.Active = Tool.Pen; break;
            case Act.Release: app.Post(Command.ReleaseDrawing); break;
            case Act.Clear: app.Post(Command.ClearAll); break;
            case Act.Holes when !Placing: (module.ToolBeforePlacement, tools.Active) = (tools.Active, Tool.PlaceHoles); break;
            case Act.Holes or Act.Done: tools.Active = module.ToolBeforePlacement; break;
            case Act.Reset: scene.Holes.Reset(); break;
        }
    }

    void Grab(Vector2 p)
    {
        if (HandleAt(p) is { } hole) _drag = new(hole.Id, hole.Center - p, hole.Center);
        else if (scene.Holes.Place(KeepClear(p)) is >= 0 and var id) _drag = new(id, default, KeepClear(p)); // A new hole can be dragged on at once.
        if (_drag is not null) scene.Holes.Dragging = true;
    }

    void EndDrag(bool putBack)
    {
        if (_drag is not { } d) return;
        _drag = null;
        if (putBack) scene.Holes.Move(d.Id, d.Start);
        scene.Holes.Dragging = false;
    }

    /// <summary>Under the toolbar a handle could not be grabbed again.</summary>
    Vector2 KeepClear(Vector2 p) => Distance(_bar.Bounds, p) < HandleRadius * _s ? p with { X = _bar.Bounds.X - HandleRadius * _s } : p;

    // ----- Frame

    public void Update(Frame frame)
    {
        if (!Placing) EndDrag(false); // Another display can change the tool.
        // The router keeps a Leave to itself during another layer's drag, so ask the cursor as well.
        var pointer = scene.Cursor.Inside || _drag is not null || _pressed != default ? _pointer : null;
        if (Placing && _drag is null) LayoutPill();

        var hover = pointer is { } at && _drag is null ? Hit(at) : default;
        if (hover != _hover)
        {
            _hoverTime = _tipFade > 0.3f && hover != default ? TipDelay : 0; // Moving along the icons shows the next tooltip at once.
            _hover = hover;
        }
        else if (hover != default) _hoverTime += frame.RealDt;
        bool showTip = hover != default && _hoverTime >= TipDelay && _pressed == default;
        if (showTip) _tip = hover;

        bool near = Placing || _open != Act.None || pointer is { } p && Distance(_bar.Bounds, p) < NearDistance * _s;
        // Every fade must run, hence | instead of ||.
        bool moving = Ease(ref _barFade, near ? 1 : Faint, frame.RealDt, near ? 12 : 4)
            | Ease(ref _popFade, _open != Act.None ? 1 : 0, frame.RealDt, 18)
            | Ease(ref _pillFade, Placing ? 1 : 0, frame.RealDt, 12)
            | Ease(ref _tipFade, showTip ? 1 : 0, frame.RealDt, 18)
            | hover != default && _pressed == default && _hoverTime is >= 0 and < TipDelay;
        if (moving) scene.RequestRedraw();

        if (_drag is not null) scene.Pointer = Pointer.Move;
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

    /// <summary>The last hole cannot be removed. The contracts do not tell whether there is anything to release or clear, so those stay as they are.</summary>
    /// <summary>Release and clear act on every display.</summary>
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
        Act.Pen => app.Tools.Active == Tool.Pen,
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
        Act.Hand => "Hand: drag and throw objects",
        Act.Pen => "Pen",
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
            foreach (var hole in frame.Holes)
            {
                bool held = _drag?.Id == hole.Id;
                DrawHandle(paint, hole.Center, held, Icons.Move, held && Active(new(Act.Bin)) ? 0.3f : _pillFade);
            }
            if (Placing && _drag is null && frame.Holes.Count < HoleList.Max && scene.Cursor.Inside && _pointer is { } p && !OverPanel(p) && HandleAt(p) is null)
                DrawHandle(paint, KeepClear(p), false, Icons.Add, 0.55f);
            DrawPanel(paint, _pill, _pillFade);
        }
        DrawPanel(paint, _bar, _barFade);
        if (_popFade > 0) DrawPanel(paint, _pop, _popFade);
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

    void DrawPanel(Painter paint, Panel panel, float opacity)
    {
        paint.Plate(panel.Bounds, Corner * _s, Math.Max(1, _s), opacity);
        foreach (var (item, rect) in panel.Buttons)
        {
            bool active = Active(item), enabled = Enabled(item), hover = item == _hover && enabled;
            float inset = 2 * _s;
            var inner = new Rect(rect.X + inset, rect.Y + inset, rect.Width - 2 * inset, rect.Height - 2 * inset);
            float fill = (active ? 0.20f : 0) + (hover ? item == _pressed ? 0.20f : 0.10f : 0);
            if (fill > 0) paint.Fill(inner, (Corner - 3) * _s, Painter.White, fill * opacity);
            if (active) paint.Outline(inner, (Corner - 3) * _s, 1.2f * _s, Painter.White, 0.65f * opacity);
            DrawIcon(paint, item, new(rect.X + rect.Width / 2, rect.Y + rect.Height / 2), opacity * (enabled ? 1 : 0.35f));
        }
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
                    Act.Hand => Icons.Hand, Act.Pen => Icons.Pen, Act.Eraser => Icons.Eraser, Act.Clear or Act.Bin => Icons.Bin, Act.Reset => Icons.Reset, _ => Icons.Done,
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

    /// <summary>Beside the bar and its pop-outs, above or below the placement buttons, always inside the work area.</summary>
    void DrawTip(Painter paint)
    {
        var panel = _tip.Act is Act.PickColor or Act.PickThickness ? _pop : _tip.Act >= Act.Bin ? _pill : _bar;
        if (panel.Buttons.FirstOrDefault(b => b.Item == _tip) is not { Item.Act: not Act.None } button) return;
        float s = scene.DpiScale, gap = 8 * s;
        var layout = TextLayout(Tip(_tip), _tipFont!, 0);
        var size = new Vector2(layout.Metrics.Width + 18 * s, layout.Metrics.Height + 10 * s);
        var area = scene.WorkArea;
        var middle = new Vector2(button.Rect.X + button.Rect.Width / 2, button.Rect.Y + button.Rect.Height / 2) - size / 2;
        float above = panel.Bounds.Y - gap - size.Y, below = panel.Bounds.Y + panel.Bounds.Height + gap;
        var at = panel == _bar ? new Vector2((_open != Act.None ? _pop.Bounds.X : panel.Bounds.X) - gap - size.X, middle.Y)
            : new Vector2(middle.X, above >= area.Y ? above : below);
        at = Vector2.Clamp(at, new(area.X, area.Y), Vector2.Max(new(area.X, area.Y), new(area.X + area.Width - size.X, area.Y + area.Height - size.Y)));
        at = new(MathF.Round(at.X), MathF.Round(at.Y));
        paint.Plate(new(at.X, at.Y, size.X, size.Y), 6 * s, Math.Max(1, s), _tipFade, 0.8f);
        paint.Text(layout, at + new Vector2(9, 5) * s, _tipFade);
    }

    IDWriteTextLayout TextLayout(string text, IDWriteTextFormat format, float box) =>
        _texts.TryGetValue(text, out var layout) ? layout : _texts[text] = module.Painter!.Gpu.DWrite.CreateTextLayout(text, format, box, box);

    static bool Contains(Rect r, Vector2 p) => p.X >= r.X && p.Y >= r.Y && p.X < r.X + r.Width && p.Y < r.Y + r.Height;
    static float Distance(Rect r, Vector2 p) => Vector2.Distance(p, Vector2.Clamp(p, new(r.X, r.Y), new(r.X + r.Width, r.Y + r.Height)));
}
