using System.Runtime.InteropServices;

namespace Singularity.Desktop;

/// <summary>Reads the connected displays from Windows.</summary>
static unsafe class DisplayCatalog
{
    public static IReadOnlyList<DisplayInfo> Read()
    {
        var targets = ReadTargets();
        var displays = new List<DisplayInfo>();
        EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = sizeof(MonitorInfo) };
            if (!GetMonitorInfoW(monitor, &info)) return true;
            string device = new(info.Device);
            var target = targets.GetValueOrDefault(device);
            float scale = GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 ? dpi / 96f : 1;
            var (m, w) = (info.Monitor, info.Work);
            displays.Add(new(target?.Id ?? device, target?.Name ?? device, new(m.Left, m.Top, m.Width, m.Height),
                new(w.Left - m.Left, w.Top - m.Top, w.Width, w.Height), scale, target?.Hz ?? 60));
            return true;
        }, 0);
        return displays;
    }

    sealed record Target(string Id, string Name, double Hz);

    /// <summary>
    /// The monitor behind each \\.\DISPLAYn name. Those names are renumbered when displays change, so the id is made of the EDID maker
    /// and product codes and the target number, which stay with a model on its connector. The monitor's device path would say
    /// the same, but Windows withholds it at times while the display is still in use. Mirrored displays share a name; the first one stands for them.
    /// </summary>
    static Dictionary<string, Target> ReadTargets()
    {
        var result = new Dictionary<string, Target>();
        for (int attempt = 0; attempt < 3; attempt++)
        {
            const uint ActiveOnly = 2;
            if (GetDisplayConfigBufferSizes(ActiveOnly, out uint pathCount, out uint modeCount) != 0) break;
            var paths = new DisplayPath[pathCount];
            var modes = new byte[modeCount * 64]; // DISPLAYCONFIG_MODE_INFO, not used.
            int error;
            fixed (DisplayPath* p = paths) fixed (byte* m = modes) error = QueryDisplayConfig(ActiveOnly, ref pathCount, p, ref modeCount, m, 0);
            if (error == 122) continue; // The displays changed between the two calls.
            if (error != 0) break;
            foreach (var path in paths.AsSpan(0, (int)pathCount))
            {
                var source = new SourceName { Header = new() { Type = 1, Size = sizeof(SourceName), Adapter = path.SourceAdapter, Id = path.SourceId } };
                var target = new TargetName { Header = new() { Type = 2, Size = sizeof(TargetName), Adapter = path.TargetAdapter, Id = path.TargetId } };
                if (DisplayConfigGetDeviceInfo(&source.Header) != 0 || DisplayConfigGetDeviceInfo(&target.Header) != 0) continue;
                string name = new(target.Name), id = $"{target.Maker:X4}{target.Product:X4}-{path.TargetId}";
                while (result.Values.Any(t => t.Id == id)) id += "+"; // Equal monitors at the same position of two graphics cards.
                double hz = path.HzDenominator == 0 ? 60 : (double)path.HzNumerator / path.HzDenominator;
                result.TryAdd(new(source.Name), new(id, name == "" ? "Built-in display" : name, hz > 1 ? hz : 60));
            }
            break;
        }
        return result;
    }

    delegate bool MonitorCallback(nint monitor, nint dc, nint rect, nint data);

    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public Native.Rect Monitor, Work; public uint Flags; public fixed char Device[32]; }
    /// <summary>DISPLAYCONFIG_PATH_INFO.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct DisplayPath
    {
        public long SourceAdapter; public uint SourceId, SourceMode, SourceFlags;
        public long TargetAdapter; public uint TargetId, TargetMode, Technology, Rotation, Scaling, HzNumerator, HzDenominator, ScanLine, Available, TargetFlags;
        public uint Flags;
    }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] struct InfoHeader { public int Type, Size; public long Adapter; public uint Id; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] struct SourceName { public InfoHeader Header; public fixed char Name[32]; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] struct TargetName { public InfoHeader Header; public uint Flags, Technology; public ushort Maker, Product; public uint Connector; public fixed char Name[64]; public fixed char DevicePath[128]; }

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);
    [DllImport("user32.dll")] static extern bool GetMonitorInfoW(nint monitor, MonitorInfo* info);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint pathCount, DisplayPath* paths, ref uint modeCount, byte* modes, nint topology);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(InfoHeader* info);
}
