using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace Singularity.Desktop;

/// <summary>
/// Receives files dragged from Explorer. Window thread. It reads the paths, queues them and returns at once.
/// The reported effect is COPY or LINK, never MOVE: after a "move" the source would delete the user's file.
/// </summary>
[ComVisible(true)]
sealed class DropTarget(App app, string display, nint hwnd) : IDropTarget
{
    const uint EffectNone = 0, EffectCopy = 1, EffectLink = 4;
    bool _hasFiles;

    static FORMATETC Files => new() { cfFormat = 15 /* CF_HDROP */, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL };

    public int DragEnter(IDataObject data, uint keys, Native.Point point, ref uint effect)
    {
        var format = Files;
        _hasFiles = data.QueryGetData(ref format) == 0;
        effect = Choose(effect);
        Release(data);
        return 0;
    }

    public int DragOver(uint keys, Native.Point point, ref uint effect) { effect = Choose(effect); return 0; }

    public int DragLeave() => 0;

    public int Drop(IDataObject data, uint keys, Native.Point point, ref uint effect)
    {
        effect = Choose(effect);
        try
        {
            if (effect == EffectNone) return 0;
            var paths = ReadPaths(data);
            Native.ScreenToClient(hwnd, ref point);
            if (paths.Count > 0) app.SendDrop(display, new FileDrop(paths, new(point.X, point.Y)));
            else effect = EffectNone;
        }
        catch (Exception e) // An exception must not travel into the source program.
        {
            Log.Write($"Drop failed: {e.Message}");
            effect = EffectNone;
        }
        finally { Release(data); }
        return 0;
    }

    /// <param name="allowed">What the source permits, as OLE passes it in.</param>
    uint Choose(uint allowed) => !_hasFiles ? EffectNone : (allowed & EffectCopy) != 0 ? EffectCopy : allowed & EffectLink;

    static unsafe List<string> ReadPaths(IDataObject data)
    {
        var format = Files;
        data.GetData(ref format, out var medium);
        try
        {
            var paths = new List<string>();
            uint count = Native.DragQueryFileW(medium.unionmember, uint.MaxValue, null, 0);
            for (uint i = 0; i < count; i++)
            {
                var buffer = new char[Native.DragQueryFileW(medium.unionmember, i, null, 0) + 1];
                fixed (char* p = buffer) Native.DragQueryFileW(medium.unionmember, i, p, (uint)buffer.Length);
                paths.Add(new string(buffer, 0, buffer.Length - 1));
            }
            return paths;
        }
        finally { Native.ReleaseStgMedium(ref medium); }
    }

    static void Release(IDataObject data) { if (Marshal.IsComObject(data)) Marshal.ReleaseComObject(data); }
}
