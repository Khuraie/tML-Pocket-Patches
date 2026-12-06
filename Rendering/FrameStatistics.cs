using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MobileLauncher.Patches.Performance;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics.Effects;

namespace MobileLauncher.Patches.Rendering;

/// <summary>Measures completed swaps, including frames skipped by the simulation.</summary>
internal static class FrameStatistics
{
    private const string SampleKey = "MobileLauncher.FrameStatistics";
    private const double LogIntervalSeconds = 10.0;

    private delegate void DoUpdateOrig(Main main, ref GameTime gameTime);
    private delegate void DoUpdateHook(DoUpdateOrig orig, Main main, ref GameTime gameTime);
    private delegate void DoDrawOrig(Main main, GameTime gameTime);
    private delegate void DoDrawHook(DoDrawOrig orig, Main main, GameTime gameTime);
    private delegate void DoLightTilesOrig(Main main);
    private delegate void DoLightTilesHook(DoLightTilesOrig orig, Main main);
    private delegate void DrawNoArgOrig(Main main);
    private delegate void DrawNoArgHook(DrawNoArgOrig orig, Main main);
    private delegate void EndCaptureOrig(FilterManager manager, RenderTarget2D finalTexture, RenderTarget2D screenTarget1, RenderTarget2D screenTarget2, Color clearColor);
    private delegate void EndCaptureHook(EndCaptureOrig orig, FilterManager manager, RenderTarget2D finalTexture, RenderTarget2D screenTarget1, RenderTarget2D screenTarget2, Color clearColor);

    private static readonly double[] frameTimes = new double[1024];
    private static long started;
    private static long previousPresent;
    private static long lastLogged;
    private static int frames;
    private static int sampleCount;
    private static int lastGc0;
    private static int lastGc1;
    private static int lastGc2;
    private static int phaseFrames;
    private static long updateTicks;
    private static long drawTotalTicks;
    private static long lightTicks;
    private static long fxTicks;
    private static long presentTicks;
    private static long rtBuildTicks;
    private static (double Fps, double MeanMs, double LowFps, double P95Ms, double WorstMs) sample;

    internal static void InstallPhaseHooks(List<IDisposable> hooks)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var order = new DetourConfig("app.com.tmlpocket.perf.framestats", priority: 1000);
        try
        {
            MethodInfo? doUpdate = typeof(Main).GetMethod("DoUpdate", flags, null, new[] { typeof(GameTime).MakeByRefType() }, null);
            if (doUpdate != null)
            {
                hooks.Add(new Hook(doUpdate, (DoUpdateHook)((orig, main, ref gameTime) =>
                {
                    long start = Stopwatch.GetTimestamp();
                    try { orig(main, ref gameTime); }
                    finally { updateTicks += Stopwatch.GetTimestamp() - start; }
                }), order));
            }

            MethodInfo? doDraw = typeof(Main).GetMethod("DoDraw", flags, null, new[] { typeof(GameTime) }, null);
            if (doDraw != null)
            {
                hooks.Add(new Hook(doDraw, (DoDrawHook)((orig, main, gameTime) =>
                {
                    long start = Stopwatch.GetTimestamp();
                    try { orig(main, gameTime); }
                    finally { drawTotalTicks += Stopwatch.GetTimestamp() - start; }
                }), order));
            }

            MethodInfo? doLightTiles = typeof(Main).GetMethod("DoLightTiles", flags, null, Type.EmptyTypes, null);
            if (doLightTiles != null)
            {
                hooks.Add(new Hook(doLightTiles, (DoLightTilesHook)((orig, main) =>
                {
                    long start = Stopwatch.GetTimestamp();
                    try { orig(main); }
                    finally { lightTicks += Stopwatch.GetTimestamp() - start; }
                }), order));
            }

            foreach (string rtMethod in new[] { "RenderTiles", "RenderTiles2", "RenderWalls", "RenderBackground", "RenderWater" })
            {
                MethodInfo? m = typeof(Main).GetMethod(rtMethod, flags, null, Type.EmptyTypes, null);
                if (m != null)
                {
                    hooks.Add(new Hook(m, (DrawNoArgHook)((orig, main) =>
                    {
                        long start = Stopwatch.GetTimestamp();
                        try { orig(main); }
                        finally { rtBuildTicks += Stopwatch.GetTimestamp() - start; }
                    }), order));
                }
            }

            MethodInfo? endCapture = typeof(FilterManager).GetMethod(
                "EndCapture",
                flags,
                null,
                new[] { typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(Color) },
                null);
            if (endCapture != null)
            {
                hooks.Add(new Hook(endCapture, (EndCaptureHook)((orig, manager, finalTex, target1, target2, clearColor) =>
                {
                    long start = Stopwatch.GetTimestamp();
                    try { orig(manager, finalTex, target1, target2, clearColor); }
                    finally { fxTicks += Stopwatch.GetTimestamp() - start; }
                }), order));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfStats] Phase timing hook setup incomplete: {ex.Message}");
        }
    }

    internal static void Publish() => AppContext.SetData(SampleKey,
        (Func<(double, double, double, double, double)>)(() => sample));

    internal static void Unpublish()
    {
        AppContext.SetData(SampleKey, null);
        started = previousPresent = lastLogged = 0;
        frames = sampleCount = 0;
        lastGc0 = lastGc1 = lastGc2 = 0;
        ResetPhaseWindow();
        sample = default;
    }

    internal static void AfterPresent(Action<int> reportFrameRate, long presentElapsedTicks = 0)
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
            ResetPhaseWindow();
            sample = default;
            return;
        }
        frameTimes[sampleCount++ % frameTimes.Length] = Stopwatch.GetElapsedTime(previousPresent, now).TotalMilliseconds;
        previousPresent = now;
        frames++;
        phaseFrames++;
        presentTicks += presentElapsedTicks;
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

            double invFrameMs = phaseFrames > 0 ? 1000.0 / (Stopwatch.Frequency * (double)phaseFrames) : 0.0;
            double updMs = updateTicks * invFrameMs;
            double lightMs = lightTicks * invFrameMs;
            double fxMs = fxTicks * invFrameMs;
            double drawExclMs = Math.Max(0.0, (drawTotalTicks - lightTicks - fxTicks) * invFrameMs);
            double presMs = presentTicks * invFrameMs;
            double rtBuildMs = rtBuildTicks * invFrameMs;
            ResetPhaseWindow();

            string state = Main.gameMenu ? "menu" : (Main.gamePaused ? "paused" : "world");
            long heapMiB = GC.GetTotalMemory(false) / (1024L * 1024L);
            float headroom = AdpfPatch.CurrentThermalHeadroom;
            string headroomText = float.IsFinite(headroom)
                ? headroom.ToString("0.00", CultureInfo.InvariantCulture)
                : "n/a";
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"[MobilePerfStats] state={state} fps={sample.Fps:0.0} avg={sample.MeanMs:0.0}ms p95={sample.P95Ms:0.0}ms 1%low={sample.LowFps:0.0} max={sample.WorstMs:0.0}ms | phases upd={updMs:0.0} light={lightMs:0.0} draw={drawExclMs:0.0}(rt={rtBuildMs:0.0}) fx={fxMs:0.0} pres={presMs:0.0}ms | heap={heapMiB}MiB gc=+{d0}/+{d1}/+{d2} | thermal={AdpfPatch.CurrentThermalPressure}({headroomText}) | dustCap={Main.maxDustToDraw}"));
        }
    }

    private static void ResetPhaseWindow()
    {
        phaseFrames = 0;
        updateTicks = 0;
        drawTotalTicks = 0;
        lightTicks = 0;
        fxTicks = 0;
        presentTicks = 0;
        rtBuildTicks = 0;
    }
}
