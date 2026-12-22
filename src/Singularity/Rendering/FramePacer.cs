using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Singularity.Rendering;

/// <summary>Sleeps until the next frame is due, without busy waiting. Render thread only.</summary>
sealed class FramePacer : IDisposable
{
    readonly WaitHandle _timer = new TimerHandle();

    /// <summary>
    /// When the frame after the one due at <paramref name="previous"/> is due, in Stopwatch ticks. Frames are whole numbers of refreshes
    /// of their display apart, and sit just after a refresh so that timer jitter cannot push a frame across the next one. SyncInterval is
    /// not used because it stops at 4.
    /// </summary>
    public static long Next(long previous, int fps, double refreshHz)
    {
        long now = Stopwatch.GetTimestamp();
        double refresh = Stopwatch.Frequency / refreshHz;
        double due = previous + FrameRate.Divisor(fps, refreshHz) * refresh;
        if (due < now) due = now; // Late, or first frame after a sleep: start again from here instead of catching up.

        // The compositor reports one clock. It keeps ticks from drifting against displays that run at that rate; others use their nominal rate.
        var timing = new TimingInfo { Size = (uint)Marshal.SizeOf<TimingInfo>() };
        if (DwmGetCompositionTimingInfo(0, ref timing) == 0 && timing.RefreshPeriod > 0 && Math.Abs(timing.RefreshPeriod / refresh - 1) < 0.02)
        {
            double phase = timing.VBlank + timing.RefreshPeriod * 0.2;
            due = phase + Math.Round((due - phase) / timing.RefreshPeriod) * timing.RefreshPeriod;
        }
        return (long)due;
    }

    public void WaitUntil(long due)
    {
        long wait = (long)((due - Stopwatch.GetTimestamp()) * (double)TimeSpan.TicksPerSecond / Stopwatch.Frequency); // In 100 ns.
        if (wait > 0 && SetWaitableTimer(_timer.SafeWaitHandle, -wait /* negative: relative */, 0, 0, 0, false)) _timer.WaitOne();
    }
    public void Dispose() => _timer.Dispose();

    sealed class TimerHandle : WaitHandle
    {
        public TimerHandle()
        {
            const uint HighResolution = 2, AllAccess = 0x1F0003;
            SafeWaitHandle = CreateWaitableTimerExW(0, 0, HighResolution, AllAccess);
            if (SafeWaitHandle.IsInvalid) throw new System.ComponentModel.Win32Exception();
        }
    }

    /// <summary>The start of DWM_TIMING_INFO; the rest is unused.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = 292)]
    struct TimingInfo
    {
        public uint Size, RateNumerator, RateDenominator;
        public ulong RefreshPeriod;
        public uint ComposeNumerator, ComposeDenominator;
        public ulong VBlank;
    }

    [DllImport("dwmapi.dll")] static extern int DwmGetCompositionTimingInfo(nint hwnd, ref TimingInfo info);
    [DllImport("kernel32.dll", SetLastError = true)] static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetWaitableTimer(SafeWaitHandle timer, in long due, int period, nint routine, nint argument, bool resume);
}
