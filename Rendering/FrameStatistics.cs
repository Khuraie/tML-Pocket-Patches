using System.Diagnostics;
using System.Globalization;
using MobileLauncher.Patches.Performance;
using Terraria;

namespace MobileLauncher.Patches.Rendering;

/// <summary>Measures completed swaps, including frames skipped by the simulation.</summary>
internal static class FrameStatistics
{
    private const string SampleKey = "MobileLauncher.FrameStatistics";
    private const double LogIntervalSeconds = 10.0;
    private static readonly double[] frameTimes = new double[1024];
    private static long started;
    private static long previousPresent;
    private static long lastLogged;
    private static int frames;
    private static int sampleCount;
    private static int lastGc0;
    private static int lastGc1;
    private static int lastGc2;
    private static (double Fps, double MeanMs, double LowFps, double P95Ms, double WorstMs) sample;

    internal static void Publish() => AppContext.SetData(SampleKey,
        (Func<(double, double, double, double, double)>)(() => sample));

    internal static void Unpublish()
    {
        AppContext.SetData(SampleKey, null);
        started = previousPresent = lastLogged = 0;
        frames = sampleCount = 0;
        lastGc0 = lastGc1 = lastGc2 = 0;
        sample = default;
    }

    internal static void AfterPresent(Action<int> reportFrameRate)
    {
        long now = Stopwatch.GetTimestamp();
        if (previousPresent == 0 || now - previousPresent >= Stopwatch.Frequency * 2)
        {
            // Start a fresh window after startup or a suspended render loop.
            started = previousPresent = lastLogged = now;
            frames = sampleCount = 0;
            lastGc0 = GC.CollectionCount(0);
            lastGc1 = GC.CollectionCount(1);
            lastGc2 = GC.CollectionCount(2);
            sample = default;
            return;
        }
        frameTimes[sampleCount++ % frameTimes.Length] = Stopwatch.GetElapsedTime(previousPresent, now).TotalMilliseconds;
        previousPresent = now;
        frames++;
        double elapsed = Stopwatch.GetElapsedTime(started, now).TotalSeconds;
        if (elapsed < 1) return;

        int count = Math.Min(sampleCount, frameTimes.Length);
        Array.Sort(frameTimes, 0, count);
        int slowFrames = (count + 99) / 100;
        double slowTotal = 0;
        for (int i = count - slowFrames; i < count; i++) slowTotal += frameTimes[i];
        sample = (frames / elapsed, elapsed * 1000 / frames,
            slowTotal > 0 ? 1000 * slowFrames / slowTotal : 0,
            frameTimes[(int)Math.Ceiling(count * .95) - 1], frameTimes[count - 1]);
        started = now;
        frames = sampleCount = 0;
        reportFrameRate((int)Math.Round(sample.Fps));

        if (Stopwatch.GetElapsedTime(lastLogged, now).TotalSeconds >= LogIntervalSeconds)
        {
            lastLogged = now;
            int gc0 = GC.CollectionCount(0);
            int gc1 = GC.CollectionCount(1);
            int gc2 = GC.CollectionCount(2);
            int d0 = gc0 - lastGc0;
            int d1 = gc1 - lastGc1;
            int d2 = gc2 - lastGc2;
            lastGc0 = gc0;
            lastGc1 = gc1;
            lastGc2 = gc2;

            string state = Main.gameMenu ? "menu" : (Main.gamePaused ? "paused" : "world");
            long heapMiB = GC.GetTotalMemory(false) / (1024L * 1024L);
            float headroom = AdpfPatch.CurrentThermalHeadroom;
            string headroomText = float.IsFinite(headroom)
                ? headroom.ToString("0.00", CultureInfo.InvariantCulture)
                : "n/a";
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"[MobilePerfStats] state={state} fps={sample.Fps:0.0} avg={sample.MeanMs:0.1}ms p95={sample.P95Ms:0.1}ms 1%low={sample.LowFps:0.0} max={sample.WorstMs:0.1}ms | heap={heapMiB}MiB gc=+{d0}/+{d1}/+{d2} | thermal={AdpfPatch.CurrentThermalPressure}({headroomText}) | dustCap={Main.maxDustToDraw}"));
        }
    }
}
