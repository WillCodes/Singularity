using System.Windows.Forms;
using Singularity.Rendering;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace Singularity.Interface;

/// <summary>Phase 0 stub, to be replaced by 1C: a status line inside the work area, and a plain tray menu so that the program can be paused and ended.</summary>
sealed class InterfaceModule(App app) : IInterfaceModule
{
    NotifyIcon? _tray;

    public void StartMainThread()
    {
        var menu = new ContextMenuStrip();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            foreach (var display in app.Displays)
            {
                bool on = app.Settings.Current.IsEnabled(display.Id);
                menu.Items.Add(new ToolStripMenuItem(display.Name, null, (_, _) => app.Settings.Update(s => s.WithDisplay(display.Id, !on))) { Checked = on });
            }
            menu.Items.Add(new ToolStripMenuItem("Pause", null, (_, _) => app.Paused = !app.Paused) { Checked = app.Paused });
            menu.Items.Add("Quit", null, (_, _) => app.Quit());
        };
        menu.Items.Add("Quit"); // An empty menu does not open; the handler fills it.
        _tray = new NotifyIcon { Icon = System.Drawing.SystemIcons.Application, Text = "Singularity", ContextMenuStrip = menu, Visible = true };
    }

    public void StopMainThread() => _tray?.Dispose();

    public void CreateResources(Gpu gpu) { }
    public void ReleaseResources() { }
    public IInterfaceLayer CreateLayer(Scene scene) => new Layer(scene);

    sealed class Layer(Scene scene) : IInterfaceLayer
    {
        Gpu? _gpu;
        IDWriteTextFormat? _font;
        ID2D1SolidColorBrush? _brush;

        public void CreateResources(Gpu gpu)
        {
            _gpu = gpu;
            _brush = gpu.D2D.CreateSolidColorBrush(new Color4(1, 1, 1, 0.7f));
        }

        public void ReleaseResources()
        {
            _font?.Dispose(); _brush?.Dispose();
            (_gpu, _font, _brush) = (null, null, null);
        }

        public void SurfaceChanged()
        {
            _font?.Dispose();
            _font = _gpu!.DWrite.CreateTextFormat("Segoe UI", 14 * scene.DpiScale);
            _font.TextAlignment = Vortice.DirectWrite.TextAlignment.Trailing;
        }

        public bool OnPointer(in PointerEvent e) => false;
        public void Update(Frame frame) { }

        public void Draw(Frame frame)
        {
            var area = scene.WorkArea;
            float margin = 12 * scene.DpiScale;
            string status = $"Singularity test pattern\n{scene.Display.Name}  {scene.Width}x{scene.Height}\nscale {scene.DpiScale:0.##}  {scene.RefreshHz:0} Hz\n{frame.Time:0.0} s{(frame.Paused ? "  paused" : "")}";
            _gpu!.D2D.DrawText(status, _font!, new Rect(area.X + margin, area.Y + margin, Math.Max(0, area.Width - 2 * margin), 200 * scene.DpiScale), _brush!);
        }
    }
}
