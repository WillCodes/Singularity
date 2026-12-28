using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Singularity;

/// <summary>
/// One immutable snapshot of every persisted setting. Read it with <c>app.Settings.Current</c> (or <c>frame.Settings</c>
/// on the render thread, which stays the same for the whole frame) and change it with
/// <c>app.Settings.Update(s => s with { Fps = 30 })</c>.
/// </summary>
public sealed record Settings
{
    public static readonly Rgb DefaultLightColor = new(1f, 0.60f, 0.24f);
    public static readonly IReadOnlyList<Hole> DefaultHoles = [new Hole(0, 0.5f, 0.5f)];

    /// <summary>What the user asked for. The frame loop rounds it to a whole fraction of the refresh rate (<see cref="FrameRate"/>).</summary>
    public int Fps { get; init; } = 60;
    public bool ObjectRotation { get; init; } = true;
    /// <summary>Seconds of visible, unpaused time from the screen edge to the centre. 10 to 1800.</summary>
    public float LifespanSeconds { get; init; } = 600;
    /// <summary>Tint of everything the holes light up. Never needs a new bake.</summary>
    public Rgb LightColor { get; init; } = DefaultLightColor;
    /// <summary>Every start replaces LightColor with another one, see <see cref="WithRandomLight"/>.</summary>
    public bool RandomLightColor { get; init; }
    /// <summary>0 = off, 1 = strong.</summary>
    public float MouseEffect { get; init; } = 0.35f;
    /// <summary>How fast the gas turns: 1 (16 s per turn at the inner edge) to 8.</summary>
    public float DiskSpeed { get; init; } = 1;
    /// <summary>0 = crisp disk with a faint glow, 1 = wide bright haze.</summary>
    public float Haze { get; init; }
    /// <summary>0 = the gas flows in smooth bands, 1 = it is torn into turbulent threads and embers, 2 = strands of it also tear off and fly into space.</summary>
    public float Chaos { get; init; }
    public bool PauseWhenHidden { get; init; } = true;
    /// <summary>Only the wish. The interface module applies it to Windows.</summary>
    public bool StartWithWindows { get; init; }
    /// <summary>Stable ids (DisplayInfo.Id) of displays the user switched off. Only these are stored, so a new display starts on.</summary>
    public IReadOnlyList<string> DisabledDisplays { get; init; } = [];
    /// <summary>Holes of a display that has no entry in <see cref="DisplayHoles"/>. Never changed by the program; useful with --set.</summary>
    public IReadOnlyList<Hole> Holes { get; init; } = DefaultHoles;
    /// <summary>1 to HoleList.Max holes per display id. Change them through <see cref="HoleList"/>.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<Hole>> DisplayHoles { get; init; } = new Dictionary<string, IReadOnlyList<Hole>>();

    /// <summary>Of every display. Without it only the drag tool can be used.</summary>
    public bool ShowToolbar { get; init; } = true;
    /// <summary>Where the user dragged the toolbar, per display id.</summary>
    public IReadOnlyDictionary<string, Anchor> ToolbarPlaces { get; init; } = new Dictionary<string, Anchor>();
    /// <summary>Where the user dragged the flyout; null until then, which puts it beside the tray icon.</summary>
    public FlyoutPlace? FlyoutPlace { get; init; }
    /// <summary>Size of the flyout chosen by the user, on top of the DPI scale. 0.7 to 2.</summary>
    public float FlyoutScale { get; init; } = 1;

    public bool IsEnabled(string displayId) => !DisabledDisplays.Contains(displayId);
    public Settings WithDisplay(string displayId, bool enabled) => enabled == IsEnabled(displayId) ? this
        : this with { DisabledDisplays = enabled ? [.. DisabledDisplays.Where(id => id != displayId)] : [.. DisabledDisplays, displayId] };

    public IReadOnlyList<Hole> HolesFor(string displayId) => DisplayHoles.GetValueOrDefault(displayId) ?? Holes;
    public Settings WithHoles(string displayId, IReadOnlyList<Hole> holes) =>
        this with { DisplayHoles = new Dictionary<string, IReadOnlyList<Hole>>(DisplayHoles) { [displayId] = holes } };

    /// <summary>A strong colour whose hue is always clearly different from the last one. The brightness is the user's and stays.</summary>
    public Settings WithRandomLight()
    {
        var last = Interface.Hsv.From(LightColor);
        return this with { LightColor = new Interface.Hsv((last.H + 0.15f + 0.7f * Random.Shared.NextSingle()) % 1, 0.65f + 0.25f * Random.Shared.NextSingle(), last.V).ToRgb() };
    }

    public Anchor ToolbarPlaceFor(string displayId) => ToolbarPlaces.TryGetValue(displayId, out var place) ? place : Anchor.TopRight;
    public Settings WithToolbarPlace(string displayId, Anchor place) =>
        this with { ToolbarPlaces = new Dictionary<string, Anchor>(ToolbarPlaces) { [displayId] = place.Clamped() } };

    /// <summary>Forces values from a hand-edited file, --set or a slider into their valid ranges.</summary>
    public Settings Normalised() => this with
    {
        Fps = Math.Clamp(Fps, FrameRate.Min, 1000),
        LifespanSeconds = Math.Clamp(LifespanSeconds, 10, 3600),
        MouseEffect = Math.Clamp(MouseEffect, 0, 1),
        DiskSpeed = Math.Clamp(DiskSpeed, 1, 8),
        Haze = Math.Clamp(Haze, 0, 1),
        Chaos = Math.Clamp(Chaos, 0, 2),
        FlyoutScale = Math.Clamp(FlyoutScale, 0.7f, 2),
        FlyoutPlace = FlyoutPlace is { DisplayId: not null } f ? f with { At = f.At.Clamped() } : null,
        ToolbarPlaces = ToolbarPlaces ?? new Dictionary<string, Anchor>(),
        DisabledDisplays = DisabledDisplays ?? [],
        Holes = Valid(Holes),
        // Unchanged values keep their reference, because that is how records compare them.
        DisplayHoles = DisplayHoles is not null && DisplayHoles.Values.All(h => ReferenceEquals(h, Valid(h))) ? DisplayHoles
            : (DisplayHoles ?? new Dictionary<string, IReadOnlyList<Hole>>()).ToDictionary(p => p.Key, p => Valid(p.Value)),
    };

    static IReadOnlyList<Hole> Valid(IReadOnlyList<Hole>? holes)
    {
        if (holes is { Count: > 0 and <= HoleList.Max } && holes.All(h => h is not null && h == h.Clamped()) && holes.DistinctBy(h => h.Id).Count() == holes.Count) return holes;
        List<Hole> repaired = [.. (holes ?? []).Where(h => h is not null).Take(HoleList.Max).Select((h, i) => h.Clamped() with { Id = i })];
        return repaired.Count > 0 ? repaired : DefaultHoles;
    }
}

/// <summary>A position within the room something has to move: 0 = at the left or top edge of the area, 1 = at the right or bottom edge. Survives any change of size.</summary>
public readonly record struct Anchor(float X, float Y)
{
    public static readonly Anchor TopRight = new(1, 0);
    public Anchor Clamped() => new(Math.Clamp(X, 0, 1), Math.Clamp(Y, 0, 1));
}
public sealed record FlyoutPlace(string DisplayId, Anchor At);

/// <summary>An sRGB colour, 0 to 1 per channel. "#RRGGBB" in JSON and in --set.</summary>
[JsonConverter(typeof(RgbConverter))]
public readonly record struct Rgb(float R, float G, float B)
{
    /// <summary>For lighting maths in shaders.</summary>
    public Vector3 ToLinear() => new(Linear(R), Linear(G), Linear(B));
    static float Linear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);

    public override string ToString() => $"#{Byte(R):X2}{Byte(G):X2}{Byte(B):X2}";
    static byte Byte(float c) => (byte)MathF.Round(Math.Clamp(c, 0, 1) * 255);

    public static Rgb Parse(string text)
    {
        uint v = Convert.ToUInt32(text.TrimStart('#'), 16);
        return new((v >> 16 & 255) / 255f, (v >> 8 & 255) / 255f, (v & 255) / 255f);
    }

    sealed class RgbConverter : JsonConverter<Rgb>
    {
        public override Rgb Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            try { return Parse(reader.GetString() ?? ""); }
            catch (Exception e) when (e is FormatException or ArgumentException or OverflowException or InvalidOperationException) { throw new JsonException("Expected a colour as \"#RRGGBB\".", e); }
        }
        public override void Write(Utf8JsonWriter writer, Rgb value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
    }
}

/// <summary>Holds the current settings and saves them to settings.json beside the executable. Every member may be used from any thread.</summary>
public sealed class SettingsStore
{
    static readonly string FilePath = Path.Combine(AppContext.BaseDirectory, "settings.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    readonly Lock _gate = new();
    readonly System.Threading.Timer? _save;
    volatile Settings _current;

    /// <param name="overrides">"Name=Value" pairs from --set.</param>
    /// <param name="persist">False keeps everything in memory: the file is neither read nor written.</param>
    public SettingsStore(IReadOnlyList<string> overrides, bool persist)
    {
        _current = Apply(persist ? Load() : new Settings(), overrides).Normalised();
        if (persist) _save = new(_ => Save());
    }

    public Settings Current => _current;

    /// <summary>Raised after a change, on the thread that made it. Keep handlers short. The render thread needs none: it reads frame.Settings.</summary>
    public event Action<Settings>? Changed;

    public void Update(Func<Settings, Settings> change)
    {
        Settings next;
        lock (_gate)
        {
            next = change(_current).Normalised();
            if (next == _current) return;
            _current = next;
            _save?.Change(500, Timeout.Infinite); // Restarted by every change, so dragging a slider writes once.
        }
        Changed?.Invoke(next);
    }

    /// <summary>Writes now. Called once at exit.</summary>
    public void Flush() { if (_save is not null) Save(); }

    void Save()
    {
        lock (_gate)
        {
            try
            {
                File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(_current, Json));
                File.Move(FilePath + ".tmp", FilePath, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write($"Settings not saved: {e.Message}"); }
        }
    }

    static Settings Load()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json) ?? new() : new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Write($"Settings not read, using defaults: {e.Message}");
            return new();
        }
    }

    static Settings Apply(Settings settings, IReadOnlyList<string> overrides)
    {
        if (overrides.Count == 0) return settings;
        var node = JsonSerializer.SerializeToNode(settings, Json)!.AsObject();
        foreach (string pair in overrides)
        {
            int eq = pair.IndexOf('=');
            string? name = eq < 0 ? null : node.Select(p => p.Key).FirstOrDefault(k => k.Equals(pair[..eq], StringComparison.OrdinalIgnoreCase));
            if (name is null) throw new ArgumentException($"--set {pair}: expected Name=Value with one of {string.Join(", ", node.Select(p => p.Key))}");
            string value = pair[(eq + 1)..];
            try { node[name] = JsonNode.Parse(value.ToLowerInvariant() is "true" or "false" ? value.ToLowerInvariant() : value); }
            catch (JsonException) { node[name] = value; } // Bare text such as #3366FF.
        }
        try { return node.Deserialize<Settings>(Json)!; }
        catch (JsonException e) { throw new ArgumentException($"--set: {e.Message}", e); }
    }
}
