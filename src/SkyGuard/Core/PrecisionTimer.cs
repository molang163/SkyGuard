using System.Diagnostics;
using SkyGuard.Native;

namespace SkyGuard.Core;

/// <summary>
/// Sub-millisecond scheduling for the PWM loop.
///
/// Windows' default timer resolution quantises sleeps to ~15.6 ms, which is larger than the entire
/// PWM period we want. Measured on Windows 11 26100: <c>Sleep(4)</c> averages 15.54 ms at default
/// resolution but 4.59 ms (±0.7) once <c>timeBeginPeriod(1)</c> is in effect. Since Windows 10 2004
/// the request is process-scoped, so raising our own resolution does not perturb the game.
///
/// Even at 1 ms resolution a bare sleep overshoots, so the last stretch is spun on the
/// high-resolution counter. That costs one busy core for under a millisecond per cycle.
/// </summary>
internal static class PrecisionTimer
{
    private const double SpinThresholdSeconds = 0.0015;

    private static readonly object Gate = new();
    private static int _refCount;

    public static readonly double TicksToSeconds = 1.0 / Stopwatch.Frequency;

    /// <summary>Raises process timer resolution to 1 ms. Reference counted; pair with <see cref="Release"/>.</summary>
    public static void Acquire()
    {
        lock (Gate)
        {
            if (_refCount++ == 0)
                NativeMethods.TimeBeginPeriod(1);
        }
    }

    public static void Release()
    {
        lock (Gate)
        {
            if (_refCount == 0) return;
            if (--_refCount == 0)
                NativeMethods.TimeEndPeriod(1);
        }
    }

    /// <summary>Drops the resolution request regardless of depth. Only for shutdown paths.</summary>
    public static void ForceRelease()
    {
        lock (Gate)
        {
            while (_refCount > 0)
            {
                NativeMethods.TimeEndPeriod(1);
                _refCount--;
            }
        }
    }

    public static double Now(Stopwatch sw) => sw.ElapsedTicks * TicksToSeconds;

    /// <summary>
    /// Blocks until <paramref name="deadlineSeconds"/> on <paramref name="sw"/>'s clock.
    /// Returns early if <paramref name="abort"/> is signalled.
    /// </summary>
    public static void SleepUntil(Stopwatch sw, double deadlineSeconds, WaitHandle? abort = null)
    {
        while (true)
        {
            double remaining = deadlineSeconds - Now(sw);
            if (remaining <= 0) return;

            if (remaining > SpinThresholdSeconds)
            {
                int ms = (int)((remaining - 0.001) * 1000.0);
                if (ms > 0)
                {
                    if (abort != null)
                    {
                        if (abort.WaitOne(ms)) return;
                    }
                    else
                    {
                        Thread.Sleep(ms);
                    }
                    continue;
                }
            }

            // Final approach: spin. Thread.SpinWait keeps us off the scheduler without pegging
            // the core as hard as a bare empty loop would.
            Thread.SpinWait(40);
        }
    }
}
