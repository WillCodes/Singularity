using Singularity.Rendering;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace Singularity.Objects;

/// <summary>Phase 0 stub, to be replaced by 1B: writes the name of every dropped file where it was dropped, and logs it. Names can be dragged, also to another display.</summary>
sealed class ObjectModule(App app) : IObjectModule
{
    public void CreateResources(Gpu gpu) { }
    public void ReleaseResources() { }
    public IObjectLayer CreateLayer(Scene scene) => new Layer(app, scene);

    sealed class Item(string name, Vector2 position)
    {
        public readonly string Name = name;
        public Vector2 Position = position;
        /// <summary>As last drawn, for hit tests.</summary>
        public Rect Box;
    }

    sealed class Layer(App app, Scene scene) : IObjectLayer
    {
        readonly List<Item> _items = [];
        Item? _held;
        Vector2 _grip;
        Gpu? _gpu;
        IDWriteTextFormat? _font;
        ID2D1SolidColorBrush? _text, _back;

        public void CreateResources(Gpu gpu)
        {
            _gpu = gpu;
            _text = gpu.D2D.CreateSolidColorBrush(new Color4(1, 1, 1));
            _back = gpu.D2D.CreateSolidColorBrush(new Color4(0, 0, 0, 0.6f));
        }

        public void ReleaseResources()
        {
            _font?.Dispose(); _text?.Dispose(); _back?.Dispose();
            (_gpu, _font, _text, _back) = (null, null, null, null);
        }

        public void SurfaceChanged()
        {
            _font?.Dispose();
            _font = _gpu!.DWrite.CreateTextFormat("Segoe UI", 20 * scene.DpiScale);
            _font.WordWrapping = WordWrapping.NoWrap;
        }

        public bool OnPointer(in PointerEvent e)
        {
            var p = e.Position;
            if (e is { Kind: PointerKind.Down, Button: PointerButton.Left })
            {
                _held = _items.FindLast(i => p.X >= i.Box.X && p.Y >= i.Box.Y && p.X < i.Box.X + i.Box.Width && p.Y < i.Box.Y + i.Box.Height);
                if (_held is null) return false;
                _grip = p - _held.Position;
                return true;
            }
            if (_held is null) return false;
            if (e.Kind == PointerKind.Move)
            {
                _held.Position = p - _grip;
                if (app.SceneAt(scene.ToScreen(p)) is { } target && target != scene)
                {
                    var item = _held;
                    _items.Remove(item);
                    _held = null;
                    Log.Write($"'{item.Name}' goes from {scene.Display.Name} to {target.Display.Name}");
                    scene.HandOff(target, item);
                }
            }
            else if (e.Kind is PointerKind.Up or PointerKind.Cancel)
            {
                Log.Write($"'{_held.Name}' released on {scene.Display.Name} at {_held.Position} ({e.Kind})");
                _held = null;
            }
            return true;
        }

        public void Receive(object item, Vector2 pointer)
        {
            _held = (Item)item;
            _held.Position = pointer;
            _grip = default;
            _items.Add(_held);
        }

        public void OnDrop(FileDrop drop)
        {
            float line = 0;
            foreach (string path in drop.Paths)
            {
                Log.Write($"{scene.Display.Name}: dropped at {drop.Position}: {path}");
                _items.Add(new(System.IO.Path.GetFileName(path), drop.Position + new Vector2(0, line++ * 40 * scene.DpiScale)));
            }
        }

        public void ReleaseDrawing() { }
        public void ClearAll() { _items.Clear(); _held = null; }

        public void Update(Frame frame) { if (_held is not null) scene.Pointer = Pointer.Move; }

        public void DrawObjects(Frame frame)
        {
            float s = scene.DpiScale;
            foreach (var item in _items)
            {
                using var layout = _gpu!.DWrite.CreateTextLayout(item.Name, _font!, scene.Width, 100 * s);
                item.Box = new(item.Position.X - 8 * s, item.Position.Y - 4 * s, layout.Metrics.Width + 16 * s, layout.Metrics.Height + 8 * s);
                _gpu.D2D.FillRectangle(item.Box, _back!);
                _gpu.D2D.DrawTextLayout(item.Position, layout, _text!);
            }
        }

        public void DrawStrokes(Frame frame) { }
    }
}
