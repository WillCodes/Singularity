using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Singularity.Objects;

/// <param name="Size">On screen at 100% scaling.</param>
sealed record Loaded(Sprite Sprite, Vector2 Size);

/// <summary>
/// Asks the Windows shell for the picture of a file: its thumbnail, else its icon. Read only: nothing is opened for writing, moved
/// or launched. Shell extensions want a single-threaded apartment and can be slow, hence a few threads of our own.
/// </summary>
static class Thumbnails
{
    const int MaxThreads = 3;
    const float ThumbnailSize = 112, IconSize = 76;

    static readonly BlockingCollection<Action> Jobs = [];
    static int _threads;

    /// <summary>Sets item.Arrived later and wakes the scenes. The item keeps its placeholder if the file has no picture.</summary>
    /// <param name="wait">For --shot, whose time runs faster than real time.</param>
    public static void Load(App app, Item item, string path, float dpi, bool wait)
    {
        var done = wait ? new ManualResetEventSlim() : null;
        if (Volatile.Read(ref _threads) < MaxThreads && Interlocked.Increment(ref _threads) <= MaxThreads)
        {
            var thread = new Thread(() => { foreach (var job in Jobs.GetConsumingEnumerable()) job(); }) { Name = "Thumbnails", IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        Jobs.Add(() =>
        {
            try
            {
                if (item.Dying) return;
                item.Arrived = Read(path, dpi);
                app.Wake();
            }
            catch (Exception e) { Log.Write($"No picture for a dropped file: {e.Message}"); }
            finally { done?.Set(); }
        });
        done?.Wait(20_000);
    }

    static Loaded Read(string path, float dpi)
    {
        Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, 0, typeof(IShellItemImageFactory).GUID, out var factory));
        nint bitmap = 0;
        try
        {
            int side = Math.Clamp((int)MathF.Ceiling(ThumbnailSize * dpi), 256, 1024);
            bool icon = Get(BiggerSizeOk | ThumbnailOnly) < 0;
            if (icon) Marshal.ThrowExceptionForHR(Get(BiggerSizeOk | IconOnly));
            return ToSprite(bitmap, icon ? IconSize : ThumbnailSize, dpi, icon);

            int Get(uint flags)
            {
                int result = factory.GetImage(new() { Width = side, Height = side }, flags, out bitmap);
                for (int i = 0; i < 20 && result == Pending; i++) { Thread.Sleep(150); result = factory.GetImage(new() { Width = side, Height = side }, flags, out bitmap); }
                return result;
            }
        }
        finally
        {
            if (bitmap != 0) DeleteObject(bitmap);
            Marshal.ReleaseComObject(factory);
        }
    }

    static Loaded ToSprite(nint bitmap, float longest, float dpi, bool crop)
    {
        if (GetObjectW(bitmap, Marshal.SizeOf<BitmapInfo>(), out var info) == 0 || info.Width < 1 || info.Height < 1) throw new InvalidOperationException("Empty picture.");
        int width = info.Width, height = info.Height;
        var pixels = new uint[width * height];
        var header = new BitmapHeader { Size = Marshal.SizeOf<BitmapHeader>(), Width = width, Height = -height, Planes = 1, Bits = 32 }; // Negative: top row first.
        nint dc = CreateCompatibleDC(0);
        int rows = GetDIBits(dc, bitmap, 0, (uint)height, pixels, ref header, 0);
        DeleteDC(dc);
        if (rows == 0) throw new InvalidOperationException("Pixels not readable.");
        Premultiply(pixels);
        if (crop) (pixels, width, height) = Crop(pixels, width, new(0, 0, width, height));

        // Small pictures are enlarged to twice their size at most.
        float scale = MathF.Min(longest, MathF.Max(24, Math.Max(width, height) * 2 / dpi)) / Math.Max(width, height);
        var size = Vector2.Max(new Vector2(width, height) * scale, new(3));
        // Video frames can come far larger than asked for. Enough is kept for a display with a higher DPI.
        return new(new Sprite(pixels, width, height).Trim(size.X * MathF.Max(dpi, 2)), size);
    }

    /// <summary>The shell doesn't say which kind of alpha it returns. None at all means opaque; a channel above alpha can only be a straight one.</summary>
    static void Premultiply(uint[] pixels)
    {
        bool anyAlpha = false, straight = false;
        foreach (uint p in pixels)
        {
            uint a = p >> 24;
            anyAlpha |= a != 0;
            straight |= (p & 255) > a || (p >> 8 & 255) > a || (p >> 16 & 255) > a;
        }
        if (!anyAlpha) for (int i = 0; i < pixels.Length; i++) pixels[i] |= 0xFF000000;
        else if (straight)
        {
            for (int i = 0; i < pixels.Length; i++)
            {
                uint p = pixels[i], a = p >> 24;
                pixels[i] = a << 24 | ((p >> 16 & 255) * a + 127) / 255 << 16 | ((p >> 8 & 255) * a + 127) / 255 << 8 | ((p & 255) * a + 127) / 255;
            }
        }
    }

    /// <summary>Cuts away transparent borders inside <paramref name="area"/>: small icons come centred on a large empty canvas. Width 0 if nothing is visible.</summary>
    public static (uint[] Pixels, int Width, int Height) Crop(uint[] pixels, int stride, System.Drawing.Rectangle area)
    {
        area = Visible(pixels, stride, area);
        var result = new uint[area.Width * area.Height];
        for (int y = 0; y < area.Height; y++) pixels.AsSpan((area.Y + y) * stride + area.X, area.Width).CopyTo(result.AsSpan(y * area.Width));
        return area.IsEmpty ? throw new InvalidOperationException("Transparent picture.") : (result, area.Width, area.Height);
    }

    public static System.Drawing.Rectangle Visible(uint[] pixels, int stride, System.Drawing.Rectangle area)
    {
        const uint Faint = 8u << 24;
        int left = area.Right, right = area.Left - 1, top = area.Bottom, bottom = area.Top - 1;
        for (int y = area.Top; y < area.Bottom; y++)
        {
            var row = pixels.AsSpan(y * stride + area.X, area.Width);
            int first = row.IndexOfAnyInRange(Faint, uint.MaxValue);
            if (first < 0) continue;
            (left, right) = (Math.Min(left, area.X + first), Math.Max(right, area.X + row.LastIndexOfAnyInRange(Faint, uint.MaxValue)));
            (top, bottom) = (Math.Min(top, y), y);
        }
        return right < left ? default : new(left, top, right - left + 1, bottom - top + 1);
    }

    // ----- Windows

    const uint BiggerSizeOk = 1, IconOnly = 4, ThumbnailOnly = 8;
    const int Pending = unchecked((int)0x8000000A);

    [StructLayout(LayoutKind.Sequential)] struct Extent { public int Width, Height; }
    [StructLayout(LayoutKind.Sequential)] struct BitmapInfo { public int Type, Width, Height, Stride; public short Planes, Bits; public nint Pixels; }
    [StructLayout(LayoutKind.Sequential)] struct BitmapHeader { public int Size, Width, Height; public short Planes, Bits; public int Compression, ImageSize, X, Y, Used, Important; }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory { [PreserveSig] int GetImage(Extent size, uint flags, out nint bitmap); }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHCreateItemFromParsingName(string path, nint context, in Guid id, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);
    [DllImport("gdi32.dll")] static extern int GetObjectW(nint handle, int size, out BitmapInfo info);
    [DllImport("gdi32.dll")] static extern int GetDIBits(nint dc, nint bitmap, uint start, uint lines, [Out] uint[] pixels, ref BitmapHeader header, uint usage);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint handle);
}
