using System.Drawing;
using Singularity.Desktop;
using static Singularity.Interface.Win32;

namespace Singularity.Interface;

/// <summary>Where the taskbars are, for the flyout. Main thread.</summary>
static class Taskbar
{
    public static bool Is(string className) => className is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";

    /// <summary>The taskbar of a display where it is while shown, also if it hides itself at the moment, when the work area knows nothing of it. Null if there is none.</summary>
    public static Rectangle? On(Rectangle display, IReadOnlyList<Rectangle> displays) => Shown(Windows(), display, displays);

    static List<Rectangle> Windows()
    {
        var found = new List<Rectangle>();
        EnumWindows((hwnd, _) =>
        {
            if (Is(ClassName(hwnd)) && IsWindowVisible(hwnd) && GetWindowRect(hwnd, out var r) && r is { Width: > 0, Height: > 0 }) found.Add(new(r.Left, r.Top, r.Width, r.Height));
            return true;
        }, 0);
        return found;
    }

    /// <summary>
    /// A hidden taskbar has slid off its display except for a line of about two pixels, and may then lie mostly on the neighbouring display.
    /// So a taskbar belongs to the display it overlaps least; a visible one overlaps only its own.
    /// </summary>
    public static Rectangle? Shown(IEnumerable<Rectangle> taskbars, Rectangle display, IReadOnlyList<Rectangle> displays)
    {
        foreach (var bar in taskbars)
        {
            var owner = displays.Where(d => d.IntersectsWith(bar)).OrderBy(d => Rectangle.Intersect(d, bar) is var i ? (long)i.Width * i.Height : 0).FirstOrDefault();
            if (owner != display) continue;
            bool flat = bar.Width >= bar.Height;
            int near = flat ? bar.Top + bar.Bottom - display.Top - display.Bottom : bar.Left + bar.Right - display.Left - display.Right; // Which half it is in.
            return flat ? bar with { Y = near < 0 ? display.Top : display.Bottom - bar.Height } : bar with { X = near < 0 ? display.Left : display.Right - bar.Width };
        }
        return null;
    }

    /// <summary>Beside the taskbar on whichever edge it is, at a small distance and level with the click; without a taskbar near the click.</summary>
    public static Rectangle Beside(Rectangle? taskbar, Rectangle display, Rectangle workArea, Size size, Point click, int gap)
    {
        var free = Rectangle.Intersect(display, workArea);
        int x = click.X - size.Width / 2, y = click.Y - size.Height / 2;
        if (taskbar is { } bar)
        {
            var (left, top, right, bottom) = (free.Left, free.Top, free.Right, free.Bottom);
            if (bar.Width >= bar.Height)
            {
                if (bar.Top <= display.Top) y = top = Math.Max(top, bar.Bottom);
                else y = bottom = Math.Min(bottom, bar.Top);
            }
            else if (bar.Left <= display.Left) x = left = Math.Max(left, bar.Right);
            else x = right = Math.Min(right, bar.Left);
            free = Rectangle.FromLTRB(left, top, right, bottom);
        }
        free.Inflate(-gap, -gap);
        return new(Into(free, new(x, y), size), size);
    }

    /// <summary>The position nearest to the wish that keeps the rectangle inside the area.</summary>
    public static Point Into(Rectangle area, Point wish, Size size) =>
        new(Math.Clamp(wish.X, area.Left, Math.Max(area.Left, area.Right - size.Width)), Math.Clamp(wish.Y, area.Top, Math.Max(area.Top, area.Bottom - size.Height)));
}
