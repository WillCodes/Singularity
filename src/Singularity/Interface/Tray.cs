using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Microsoft.Win32;
using static Singularity.Interface.Win32;

namespace Singularity.Interface;

/// <summary>The tray icon: left click pauses, right click opens the flyout. Main thread.</summary>
sealed class Tray : IDisposable
{
    readonly App _app;
    readonly NotifyIcon _notify = new();
    Flyout? _flyout;
    (bool Paused, bool Light, int Size) _shown;
    long _closed;

    public Tray(App app)
    {
        _app = app;
        _notify.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) { app.Paused = !app.Paused; Refresh(); }
            else if (e.Button == MouseButtons.Right) Open();
        };
        Refresh();
        _notify.Visible = true;
    }

    /// <summary>Draws the icon again if its state, the taskbar's theme or its DPI changed.</summary>
    public void Refresh()
    {
        uint dpi = Desktop.Native.GetDpiForWindow(Desktop.Native.FindWindowW("Shell_TrayWnd", null));
        var now = (_app.Paused, LightTaskbar(), GetSystemMetricsForDpi(49, dpi == 0 ? 96 : dpi)); // SM_CXSMICON
        if (now == _shown) return;
        _shown = now;
        var old = _notify.Icon;
        using (var bitmap = Render(now.Item3, now.Item1, now.Item2))
        {
            nint handle = bitmap.GetHicon(); // An Icon made from a handle never frees it; its clone owns a copy.
            using (var borrowed = Icon.FromHandle(handle)) _notify.Icon = (Icon)borrowed.Clone();
            DestroyIcon(handle);
            _notify.Text = _app.Paused ? "Singularity: paused" : "Singularity: running";
            old?.Dispose();
        }
    }

    void Open()
    {
        // The click that opens it again already closed it by taking the focus away.
        if (Environment.TickCount64 - _closed < 300) return;
        _flyout?.Dispose();
        _flyout = new Flyout(_app) { StateChanged = Refresh };
        _flyout.FormClosed += (_, _) => _closed = Environment.TickCount64;
        _flyout.Open(System.Windows.Forms.Cursor.Position);
    }

    static bool LightTaskbar()
    {
        try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) is 1; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    /// <summary>A hole with its tilted disk. Paused: the disk steps back behind two bars.</summary>
    public static Bitmap Render(int size, bool paused, bool light)
    {
        var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        var color = light ? Color.FromArgb(28, 28, 28) : Color.White;
        var box = new RectangleF(0, 0, size, size);
        float line = Math.Max(1.25f, size / 14f);
        Icons.Draw(g, Icons.Hole, box, paused ? Color.FromArgb(120, color) : color, line);
        if (!paused) return bitmap;

        // Whole pixels keep the bars sharp at 16 pixels.
        int bar = Math.Max(2, (int)MathF.Round(size * 0.13f)), gap = Math.Max(2, (int)MathF.Round(size * 0.13f)), height = (int)MathF.Round(size * 0.5f), left = size - 2 * bar - gap, top = size - height;
        g.CompositingMode = CompositingMode.SourceCopy;
        g.SmoothingMode = SmoothingMode.None;
        g.FillRectangle(Brushes.Transparent, left - gap / 2f - 0.5f, top - gap / 2f - 0.5f, size, size);
        using var brush = new SolidBrush(color);
        g.FillRectangle(brush, left, top, bar, height);
        g.FillRectangle(brush, left + bar + gap, top, bar, height);
        return bitmap;
    }

    public void Dispose()
    {
        _flyout?.Dispose();
        _notify.Visible = false;
        var icon = _notify.Icon;
        _notify.Dispose();
        icon?.Dispose();
    }
}
