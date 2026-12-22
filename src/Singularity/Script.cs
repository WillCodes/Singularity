using System.Diagnostics;
using System.Globalization;

namespace Singularity;

/// <summary>
/// Scripted input for checks (--at "SECONDS VERB ..."), sent through the same queues as the real thing. Seconds are simulated
/// with --shot and real otherwise. Positions are pixels of the chosen display, or percentages of its size, e.g. 50%; during a press
/// they may lie outside, on another display.
///   on DISPLAY                                    choose the display for what follows (default: the first)
///   move X Y | glide X Y SECONDS | down [left|right] | up [left|right] | drop X Y PATH
///   toolbar on | toolbar off | tool NAME | color N | thickness N | command NAME | pause | resume | enable DISPLAY | disable DISPLAY | hide DISPLAY | show DISPLAY
///   hole place X Y | hole move ID X Y | hole remove ID | hole reset | hole drag on|off (what the interface sets while a hole is held)
/// </summary>
sealed class Script
{
    readonly List<(double Time, string[] Words)> _steps;
    (double Start, double End, Vector2 From, Vector2 To)? _glide;
    string? _display;
    Vector2 _position;
    int _next;

    public Script(IEnumerable<string> lines) => _steps = [.. lines.Select(Parse).OrderBy(s => s.Time)]; // Stable: equal times keep their order.

    public bool IsPending => _next < _steps.Count || _glide is not null;

    static (double Time, string[] Words) Parse(string line)
    {
        const StringSplitOptions Clean = StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;
        var words = line.Split(' ', Clean);
        if (words.ElementAtOrDefault(1) == "drop") words = line.Split(' ', 5, Clean); // Paths may contain spaces.
        int expected = words.ElementAtOrDefault(1) switch
        {
            "glide" or "drop" => 5, "move" => 4, "down" or "up" => Math.Clamp(words.Length, 2, 3), "pause" or "resume" => 2,
            "on" or "toolbar" or "tool" or "color" or "thickness" or "command" or "enable" or "disable" or "hide" or "show" => 3, _ => -1,
        };
        if (words.ElementAtOrDefault(1) == "hole")
        {
            expected = words.ElementAtOrDefault(2) switch { "move" => 6, "place" => 5, "remove" or "drag" => 4, "reset" => 3, _ => -1 };
        }
        if (words.Length != expected) throw new ArgumentException($"--at \"{line}\" is not understood; see Script.cs for the verbs.");
        return (Number(words[0]), words[1..]);
    }

    public void Run(App app, double time)
    {
        if (!IsPending || app.Scenes.Count == 0) return;
        var scene = app.Scenes.FirstOrDefault(s => s.Id == _display) ?? app.Scenes[0];
        long? stamp = app.IsShot ? (long)(time * Stopwatch.Frequency) : null;
        if (_glide is { } g)
        {
            float t = (float)Math.Clamp((time - g.Start) / Math.Max(1e-6, g.End - g.Start), 0, 1);
            Send(PointerKind.Move, PointerButton.None, Vector2.Lerp(g.From, g.To, t));
            if (t == 1) _glide = null;
        }
        // A tolerance, because simulated time is a sum of steps.
        for (; _next < _steps.Count && _steps[_next].Time <= time + 1e-4; _next++)
        {
            var w = _steps[_next].Words;
            switch (w[0])
            {
                case "on": _display = w[1]; scene = app.Scenes.FirstOrDefault(s => s.Id == _display) ?? scene; break;
                case "move": Send(PointerKind.Move, PointerButton.None, Point(w)); break;
                case "glide": _glide = (time, time + Number(w[3]), _position, Point(w)); break;
                case "down": Send(PointerKind.Down, Button(w), _position); break;
                case "up": Send(PointerKind.Up, Button(w), _position); break;
                case "drop": app.SendDrop(scene.Id, new FileDrop([Path.GetFullPath(w[3])], Point(w))); break;
                case "tool": app.Tools.Active = Enum.Parse<Tool>(w[1], true); break;
                case "color": app.Tools.Color = (int)Number(w[1]); break;
                case "thickness": app.Tools.Thickness = (int)Number(w[1]); break;
                case "command": app.Post(Enum.Parse<Command>(w[1], true)); break;
                case "pause" or "resume": app.Paused = w[0] == "pause"; break;
                case "toolbar": app.Settings.Update(s => s with { ShowToolbar = w[1] == "on" }); break;
                case "enable" or "disable": app.Settings.Update(s => s.WithDisplay(w[1], w[0] == "enable")); break;
                case "hide" or "show": app.SetVisible(w[1], w[0] == "show"); break;
                case "hole": Hole(w[1..]); break;
            }
        }

        void Hole(string[] w)
        {
            switch (w[0])
            {
                case "place": scene.Holes.Place(Point(w)); break;
                case "move": scene.Holes.Move((int)Number(w[1]), Point(w[1..])); break;
                case "remove": scene.Holes.Remove((int)Number(w[1])); break;
                case "reset": scene.Holes.Reset(); break;
                case "drag": scene.Holes.Dragging = w[1] == "on"; break;
            }
        }
        void Send(PointerKind kind, PointerButton button, Vector2 position) => app.SendPointer(scene.Id, kind, button, _position = position, stamp);
        Vector2 Point(string[] w) => new(Coordinate(w[1], scene.Width), Coordinate(w[2], scene.Height));
    }

    static PointerButton Button(string[] w) => w.Length > 1 ? Enum.Parse<PointerButton>(w[1], true) : PointerButton.Left;
    static float Coordinate(string text, int size) => text.EndsWith('%') ? (float)Number(text[..^1]) / 100 * size : (float)Number(text);
    static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);
}
