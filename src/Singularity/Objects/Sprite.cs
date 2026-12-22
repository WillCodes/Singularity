using Singularity.Rendering;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DXGI;

namespace Singularity.Objects;

/// <summary>
/// A picture in premultiplied BGRA. The pixels stay in memory, so its bitmap can be made again after a lost device. Smaller
/// copies are made when needed, because objects shrink to nothing and plain filtering would flicker.
/// </summary>
sealed class Sprite(uint[] pixels, int width, int height) : IDisposable
{
    ID2D1Bitmap? _bitmap;
    Sprite? _half;

    public int Width => width;
    public int Height => height;

    /// <summary>The smallest copy that is still at least as wide as <paramref name="shownWidth"/> pixels.</summary>
    public Sprite For(float shownWidth) => shownWidth > width * 0.5f || width < 4 || height < 4 ? this : (_half ??= Halve()).For(shownWidth);

    public ID2D1Bitmap Bitmap(Gpu gpu) => _bitmap ??= Create(gpu, pixels, width, height);

    public static unsafe ID2D1Bitmap Create(Gpu gpu, uint[] pixels, int width, int height)
    {
        fixed (uint* p = pixels)
            return gpu.D2D.CreateBitmap(new(width, height), (nint)p, (uint)width * 4, new BitmapProperties(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96));
    }

    /// <summary>Releases GPU memory only; the sprite stays usable.</summary>
    public void Dispose()
    {
        _bitmap?.Dispose();
        _bitmap = null;
        _half?.Dispose();
    }

    /// <summary>Gives up the copies larger than needed for this width.</summary>
    public Sprite Trim(float shownWidth)
    {
        var kept = For(shownWidth);
        if (kept == this) return this;
        _bitmap?.Dispose();
        _bitmap = null;
        return _half!.Trim(shownWidth);
    }

    Sprite Halve()
    {
        int w = (width + 1) / 2, h = (height + 1) / 2;
        var result = new uint[w * h];
        for (int y = 0; y < h; y++)
        {
            int row = 2 * y * width, below = Math.Min(2 * y + 1, height - 1) * width;
            for (int x = 0; x < w; x++)
            {
                int left = 2 * x, right = Math.Min(left + 1, width - 1);
                uint a = pixels[row + left], b = pixels[row + right], c = pixels[below + left], d = pixels[below + right];
                // Two channels at a time, each with room for the sum of four bytes.
                const uint Mask = 0x00FF00FF, Round = 0x00020002;
                uint even = (a & Mask) + (b & Mask) + (c & Mask) + (d & Mask) + Round;
                uint odd = (a >> 8 & Mask) + (b >> 8 & Mask) + (c >> 8 & Mask) + (d >> 8 & Mask) + Round;
                result[y * w + x] = even >> 2 & Mask | (odd >> 2 & Mask) << 8;
            }
        }
        return new(result, w, h);
    }
}
