using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace MobileLauncher.Patches.FrameRate;

/// <summary>
/// RTSS / Special-K-style hybrid frame pacer: sleeps to an absolute monotonic deadline
/// minus an adaptive wake-overshoot margin via <c>clock_nanosleep(TIMER_ABSTIME)</c> on
/// Android/Linux, then finishes the final ~200-350 us with a low-power spin tail.
/// </summary>
internal sealed class FramePacer
{
    private const long NanosecondsPerSecond = 1_000_000_000L;
    private const long DefaultSleepMarginNs = 350_000L;
    private const long MinSleepMarginNs = 200_000L;
    private const long MaxSleepMarginNs = 1_500_000L;
    private const long FallbackSleepMarginNs = 2_000_000L;
    private const long FallbackYieldMarginNs = 400_000L;
    private const int ClockMonotonic = 1;
    private const int TimerAbstime = 1;
    private const int Eintr = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public nint Sec;
        public nint Nsec;
    }

    [DllImport("libc", EntryPoint = "clock_gettime")]
    private static extern int ClockGetTime(int clockId, out Timespec tp);

    [DllImport("libc", EntryPoint = "clock_nanosleep")]
    private static extern int ClockNanoSleep(int clockId, int flags, ref Timespec request, IntPtr remain);

    private static readonly bool NativeClockAvailable = ProbeNativeClock();
    private static readonly double StopwatchTickToNs = (double)NanosecondsPerSecond / Stopwatch.Frequency;

    private readonly long intervalNs;
    private readonly Func<long>? clockOverride;
    private readonly Func<long, bool>? sleepUntilOverride;
    private long deadlineNs;
    private long sleepMarginNs = DefaultSleepMarginNs;
    private bool nativeSleepDisabled;

    internal FramePacer(int framesPerSecond)
        : this(ComputeIntervalNs(framesPerSecond))
    {
    }

    internal FramePacer(long intervalNanoseconds, Func<long>? nowNsProvider = null, Func<long, bool>? sleepUntilNs = null)
    {
        intervalNs = Math.Max(1L, intervalNanoseconds);
        clockOverride = nowNsProvider;
        sleepUntilOverride = sleepUntilNs;
    }

    internal static bool IsNativeHighResTimerAvailable => NativeClockAvailable;

    internal long SleepMarginNs => sleepMarginNs;

    internal long NextDeadlineNs => deadlineNs;

    internal static long ComputeIntervalNs(int framesPerSecond)
    {
        int clamped = Math.Max(1, framesPerSecond);
        long interval = (long)Math.Ceiling((double)NanosecondsPerSecond / clamped);
        // Terraria's FrameSkipMode.Off accumulator compares against (double)(1f / 60f)
        // = 0.01666666753590107 s (16,666,667.536 ns). Keep 60 FPS cap >= 16,666,668 ns
        // so single-step frames never under-shoot the accumulator threshold.
        if (clamped == 60 && interval < 16_666_668L)
        {
            return 16_666_668L;
        }
        return interval;
    }

    internal void Reset()
    {
        deadlineNs = 0;
        sleepMarginNs = DefaultSleepMarginNs;
    }

    internal bool WaitForNextFrame(bool nativeFramePacingActive)
    {
        if (nativeFramePacingActive)
        {
            deadlineNs = 0;
            return false;
        }
        WaitForNextFrame();
        return true;
    }

    internal void WaitForNextFrame()
    {
        long now = NowNs();
        if (deadlineNs == 0 || now - deadlineNs >= intervalNs)
        {
            // First frame or >1 full frame behind (GC/loading spike): re-anchor cleanly
            // without triggering a rapid catch-up burst.
            deadlineNs = now + intervalNs;
            return;
        }

        if (now < deadlineNs)
        {
            WaitUntil(deadlineNs, ref now);
        }

        // Advance on the fixed cadence grid so minor lateness (<1 frame) stays phase-locked.
        deadlineNs += intervalNs;
        if (deadlineNs <= now)
        {
            deadlineNs = now + intervalNs;
        }
    }

    private void WaitUntil(long targetNs, ref long now)
    {
        bool canUseAbsoluteSleep = sleepUntilOverride != null || (NativeClockAvailable && !nativeSleepDisabled);
        if (canUseAbsoluteSleep)
        {
            long remaining = targetNs - now;
            if (remaining > sleepMarginNs)
            {
                long wakeTarget = targetNs - sleepMarginNs;
                bool slept = sleepUntilOverride != null
                    ? sleepUntilOverride(wakeTarget)
                    : TryNativeSleepUntil(wakeTarget);
                if (slept)
                {
                    now = NowNs();
                    UpdateSleepMargin(Math.Max(0L, now - wakeTarget));
                }
                else
                {
                    nativeSleepDisabled = true;
                }
            }
        }

        while (now < targetNs)
        {
            long remaining = targetNs - now;
            if (!canUseAbsoluteSleep || nativeSleepDisabled)
            {
                if (remaining >= FallbackSleepMarginNs)
                {
                    int sleepMs = (int)((remaining - 1_000_000L) / 1_000_000L);
                    Thread.Sleep(Math.Max(1, sleepMs));
                }
                else if (remaining >= FallbackYieldMarginNs)
                {
                    Thread.Yield();
                }
                else
                {
                    Thread.SpinWait(8);
                }
            }
            else if (remaining > MaxSleepMarginNs)
            {
                // Fallback if a sleep returned unusually early; re-sleep rather than long-spinning.
                if (!TryNativeSleepUntil(targetNs - sleepMarginNs))
                {
                    nativeSleepDisabled = true;
                }
            }
            else
            {
                Thread.SpinWait(8);
            }
            now = NowNs();
        }
    }

    private void UpdateSleepMargin(long overshootNs)
    {
        if (overshootNs > sleepMarginNs)
        {
            // Kernel woke past our target deadline; widen immediately so the next frame stays flat.
            sleepMarginNs = Math.Min(MaxSleepMarginNs, overshootNs + 150_000L);
            return;
        }

        long desiredMargin = Math.Clamp(overshootNs + (overshootNs >> 2) + 120_000L, MinSleepMarginNs, MaxSleepMarginNs);
        sleepMarginNs = (sleepMarginNs * 7L + desiredMargin) >> 3;
    }

    private long NowNs()
    {
        if (clockOverride != null)
        {
            return clockOverride();
        }
        if (NativeClockAvailable && ClockGetTime(ClockMonotonic, out Timespec ts) == 0)
        {
            return (long)ts.Sec * NanosecondsPerSecond + (long)ts.Nsec;
        }
        return (long)(Stopwatch.GetTimestamp() * StopwatchTickToNs);
    }

    private static bool TryNativeSleepUntil(long targetNs)
    {
        if (targetNs <= 0)
        {
            return true;
        }

        long sec = targetNs / NanosecondsPerSecond;
        long nsec = targetNs - sec * NanosecondsPerSecond;
        if (IntPtr.Size == 4 && sec > int.MaxValue)
        {
            return false;
        }

        var ts = new Timespec { Sec = (nint)sec, Nsec = (nint)nsec };
        try
        {
            int rc;
            do
            {
                rc = ClockNanoSleep(ClockMonotonic, TimerAbstime, ref ts, IntPtr.Zero);
            }
            while (rc == Eintr);
            return rc == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool ProbeNativeClock()
    {
        if (!OperatingSystem.IsAndroid() && !OperatingSystem.IsLinux())
        {
            return false;
        }
        try
        {
            return ClockGetTime(ClockMonotonic, out Timespec ts) == 0 &&
                   ts.Sec >= 0 &&
                   ts.Nsec >= 0 &&
                   ts.Nsec < NanosecondsPerSecond;
        }
        catch
        {
            return false;
        }
    }
}
