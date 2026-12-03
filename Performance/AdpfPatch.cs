using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using Microsoft.Xna.Framework;
using MobileLauncher.Bootstrap.Platform;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Reports per-frame CPU work duration to Android ADPF (APerformanceHint),
/// signals GameManager loading states during mod load and world gen/load,
/// and exposes normalized thermal pressure to managed performance patches.
/// </summary>
public static class AdpfPatch
{
    private const int ReportCadenceFrames = 8;
    private const int MinSpikeReportGapFrames = 4;
    private const long SpikeThresholdNanos = 14_000_000L;
    private const string ThermalPressureKey = "MobileLauncher.ThermalPressure";

    private delegate void DoUpdateOrig(Main main, ref GameTime gameTime);
    private delegate void DoUpdateHook(DoUpdateOrig orig, Main main, ref GameTime gameTime);
    private delegate void DoDrawOrig(Main main, GameTime gameTime);
    private delegate void DoDrawHook(DoDrawOrig orig, Main main, GameTime gameTime);
    private delegate void LoadOrig(CancellationToken token);
    private delegate void LoadHook(LoadOrig orig, CancellationToken token);
    private delegate void ThreadCallbackOrig(object threadContext);
    private delegate void ThreadCallbackHook(ThreadCallbackOrig orig, object threadContext);

    private static readonly List<IDisposable> Hooks = new();
    private static readonly object SyncLock = new();
    private static IAndroidBridge? _bridge;
    private static bool _frameTimingEnabled;
    private static long _frameWorkStartTimestamp;
    private static int _loadingDepth;
    private static int _framesSinceReport;
    private static long _smoothedWorkNanos;

    public static AndroidThermalPressure CurrentThermalPressure =>
        _bridge?.GetThermalPressure() ?? AndroidThermalPressure.Normal;

    public static float CurrentThermalHeadroom =>
        _bridge?.GetThermalHeadroom() ?? float.NaN;

    internal static int Initialize(IAndroidBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        lock (SyncLock)
        {
            if (Hooks.Count > 0)
            {
                return 0;
            }
        }

        bool frameTimingEnabled = !IsDisabledByEnv("TML_PERF_ADPF");
        try
        {
            var createdHooks = new List<IDisposable>
            {
                new Hook(Method(typeof(ModContent), "Load", typeof(CancellationToken)), (LoadHook)OnModContentLoad),
                new Hook(Method(typeof(WorldGen), "worldGenCallback", typeof(object)), (ThreadCallbackHook)OnWorldGenCallback),
                new Hook(Method(typeof(WorldGen), "playWorldCallBack", typeof(object)), (ThreadCallbackHook)OnPlayWorldCallback),
            };

            if (frameTimingEnabled)
            {
                createdHooks.Add(new Hook(Method(typeof(Main), "DoUpdate", typeof(GameTime).MakeByRefType()), (DoUpdateHook)OnMainDoUpdate));
                createdHooks.Add(new Hook(Method(typeof(Main), "DoDraw", typeof(GameTime)), (DoDrawHook)OnMainDoDraw));
            }

            lock (SyncLock)
            {
                _bridge = bridge;
                _frameTimingEnabled = frameTimingEnabled;
                _framesSinceReport = 0;
                _smoothedWorkNanos = 0;
                _frameWorkStartTimestamp = 0;
                _loadingDepth = 0;
                Hooks.AddRange(createdHooks);
            }

            AppContext.SetData(ThermalPressureKey, (Func<int>)(() => (int)CurrentThermalPressure));
            Console.WriteLine($"[MobilePerfADPF] Ready: frameTiming={(frameTimingEnabled ? "on" : "off")}, gameState=on, thermal=on.");
            return 0;
        }
        catch (Exception ex)
        {
            Shutdown();
            Console.WriteLine($"[MobilePerfADPF] Initialization failed; rolled back: {ex}");
            return -1;
        }
    }

    internal static void Shutdown()
    {
        List<IDisposable> toDispose;
        IAndroidBridge? bridge;
        lock (SyncLock)
        {
            bridge = _bridge;
            _bridge = null;
            _frameTimingEnabled = false;
            _framesSinceReport = 0;
            _smoothedWorkNanos = 0;
            _frameWorkStartTimestamp = 0;
            _loadingDepth = 0;
            toDispose = Hooks.AsEnumerable().Reverse().ToList();
            Hooks.Clear();
        }

        AppContext.SetData(ThermalPressureKey, null);
        bridge?.SetGameState(isLoading: false, AndroidGameStateMode.GameplayInterruptible);
        foreach (IDisposable hook in toDispose)
        {
            hook.Dispose();
        }
    }

    internal static void OnBeforePresent(IAndroidBridge bridge)
    {
        if (!_frameTimingEnabled)
        {
            return;
        }

        long start = _frameWorkStartTimestamp;
        _frameWorkStartTimestamp = 0;
        if (start == 0 || Main.dedServ || Main.instance?.IsActive != true)
        {
            return;
        }

        long elapsedTicks = Stopwatch.GetTimestamp() - start;
        if (elapsedTicks <= 0)
        {
            return;
        }

        long actualNanos = (long)((double)elapsedTicks * 1_000_000_000.0 / Stopwatch.Frequency);
        long smoothedNanos = UpdateSmoothedWorkNanos(_smoothedWorkNanos, actualNanos);
        _smoothedWorkNanos = smoothedNanos;

        // Report every 8th frame (smoothed EMA), or early after at least 4 frames on a sustained spike
        // (>=85% of budget, capped at 14 ms), capping synchronous Binder IPC frequency during heavy fights.
        int targetFps = FrameRate.Patcher.ActiveTargetFps;
        long targetNanos = (1_000_000_000L + targetFps / 2) / targetFps;
        long spikeThresholdNanos = Math.Min(SpikeThresholdNanos, targetNanos * 85 / 100);
        int frames = ++_framesSinceReport;
        if (frames < MinSpikeReportGapFrames || (frames < ReportCadenceFrames && smoothedNanos < spikeThresholdNanos))
        {
            return;
        }

        bridge.ReportFrameWorkDuration(targetNanos, smoothedNanos);
        _framesSinceReport = 0;
    }

    internal static long UpdateSmoothedWorkNanos(long currentEma, long sampleNanos)
    {
        if (currentEma <= 0)
        {
            return sampleNanos;
        }

        // Fast ramp-up (3/8) on real load increases; gentle decay (1/8) so clocks settle smoothly without heat bouncing.
        return sampleNanos > currentEma
            ? currentEma + ((sampleNanos - currentEma) * 3) / 8
            : currentEma - ((currentEma - sampleNanos) / 8);
    }

    private static MethodInfo Method(Type type, string name, params Type[] args) =>
        type.GetMethod(
            name,
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            args,
            null)
        ?? throw new MissingMethodException(type.FullName, name);

    private static void OnMainDoUpdate(DoUpdateOrig orig, Main main, ref GameTime gameTime)
    {
        if (!Main.dedServ)
        {
            if (main.IsActive)
            {
                if (_frameWorkStartTimestamp == 0)
                {
                    _frameWorkStartTimestamp = Stopwatch.GetTimestamp();
                }
            }
            else
            {
                _frameWorkStartTimestamp = 0;
            }
        }

        orig(main, ref gameTime);
    }

    private static void OnMainDoDraw(DoDrawOrig orig, Main main, GameTime gameTime)
    {
        if (!Main.dedServ && main.IsActive && _frameWorkStartTimestamp == 0)
        {
            _frameWorkStartTimestamp = Stopwatch.GetTimestamp();
        }

        orig(main, gameTime);
    }

    private static void OnModContentLoad(LoadOrig orig, CancellationToken token)
    {
        EnterLoading();
        try
        {
            orig(token);
        }
        finally
        {
            ExitLoading();
        }
    }

    private static void OnWorldGenCallback(ThreadCallbackOrig orig, object threadContext)
    {
        EnterLoading();
        try
        {
            orig(threadContext);
        }
        finally
        {
            ExitLoading();
        }
    }

    private static void OnPlayWorldCallback(ThreadCallbackOrig orig, object threadContext)
    {
        EnterLoading();
        try
        {
            orig(threadContext);
        }
        finally
        {
            ExitLoading();
        }
    }

    private static void EnterLoading()
    {
        if (Interlocked.Increment(ref _loadingDepth) == 1)
        {
            _bridge?.SetGameState(isLoading: true, AndroidGameStateMode.GameplayInterruptible);
        }
    }

    private static void ExitLoading()
    {
        int remaining = Interlocked.Decrement(ref _loadingDepth);
        if (remaining <= 0)
        {
            if (remaining < 0)
            {
                Interlocked.Exchange(ref _loadingDepth, 0);
            }
            _bridge?.SetGameState(isLoading: false, AndroidGameStateMode.GameplayInterruptible);
        }
    }

    private static bool IsDisabledByEnv(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.Equals(value, "0", StringComparison.Ordinal) ||
            string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
    }
}
