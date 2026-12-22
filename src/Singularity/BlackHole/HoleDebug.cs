using System.Globalization;

namespace Singularity.BlackHole;

/// <summary>Switches for checks, set as environment variables. All off by default.</summary>
static class HoleDebug
{
    /// <summary>SINGULARITY_GPU_TIMING=1: GPU time of the frame, the bake time and the memory of the textures go to singularity.log.</summary>
    public static readonly bool Timing = Read("GPU_TIMING") != 0;
    /// <summary>SINGULARITY_TIME_OFFSET=seconds: shows the disk as it is after running that long.</summary>
    public static readonly double TimeOffset = Read("TIME_OFFSET");
    /// <summary>SINGULARITY_LIVE_BAKE=1: --shot bakes over many frames too, as the wallpaper does, instead of all at once.</summary>
    public static readonly bool LiveBake = Read("LIVE_BAKE") != 0;

    static double Read(string name) => double.TryParse(Environment.GetEnvironmentVariable("SINGULARITY_" + name), CultureInfo.InvariantCulture, out double value) ? value : 0;
}
