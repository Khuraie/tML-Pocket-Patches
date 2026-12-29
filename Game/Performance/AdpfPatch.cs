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
    private const int ReportCadenceFrames = 4;
    private const long SpikeThresholdNanos = 14_000_000L;
    private const string ThermalPressureKey = "MobileLauncher.ThermalPressure";
    private const float GovernorCoolThreshold = 0.88f;
    private const float GovernorWarmThreshold = 0.94f;
    private const float GovernorHotThreshold = 0.98f;
    private const float GovernorFrameStressHeadroom = 0.90f;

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
    private static bool _gameStateEnabled;
    private static long _frameWorkStartTimestamp;
    private static int _loadingDepth;
    private static int _modLoadingDepth;
    private static int _framesSinceReport;
    private static long _windowMaxNanos;
    private static long _smoothedFrameNanos;
    private static int _governorState; // 0 = Cool, 1 = Warm, 2 = Hot
    private static bool _ignoreHeadroomGovernor;

    internal static bool IsLoading =>
        Volatile.Read(ref _loadingDepth) > 0 || Volatile.Read(ref _modLoadingDepth) > 0;

    internal static bool ShouldIgnoreHeadroomGovernor(string? performanceProfile) =>
        string.Equals(performanceProfile, "ultra", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(performanceProfile, "max", StringComparison.OrdinalIgnoreCase);

    internal static int ResolveAdpfTargetFps(int activeTargetFps, bool preferMaxThroughput = false)
    {
        // Keep uncapped and >120 Hz ADPF work targets anchored at <=120 Hz (8.33 ms): reporting
        // 144-240 Hz (4.17-6.94 ms) on 9 ms mid-range mobile frames creates a constant >2x PowerHAL
        // error that elevates SoC thermal headroom (+0.03-0.04) and accelerates hardware thermal clamping.
        _ = preferMaxThroughput;
        if (activeTargetFps <= 0)
        {
            return 120;
        }
        return Math.Min(activeTargetFps, 120);
    }

    internal static long ResolveSpikeThresholdNanos(int activeTargetFps, long budgetNanos)
    {
        _ = activeTargetFps;
        return Math.Min(SpikeThresholdNanos, budgetNanos * 85 / 100);
    }

    public static AndroidThermalPressure CurrentThermalPressure =>
        _bridge?.GetThermalPressure() ?? AndroidThermalPressure.Normal;

    public static float CurrentThermalHeadroom =>
        _bridge?.GetThermalHeadroom() ?? float.NaN;

    /// <summary>
    /// Hysteresis thermal &amp; frame-budget governor state: 0 = Cool (&lt;0.88), 1 = Warm (&gt;=0.94), 2 = Hot (&gt;=0.98).
    /// </summary>
    public static int GovernorState => Volatile.Read(ref _governorState);

    public static AndroidThermalPressure EffectiveThermalPressure =>
        GovernorState switch
        {
            2 => AndroidThermalPressure.Throttling,
            1 => AndroidThermalPressure.Warm,
            _ => CurrentThermalPressure,
        };

    internal static float LastSmoothedFrameMs =>
        (float)(Volatile.Read(ref _smoothedFrameNanos) / 1_000_000.0);

    internal static int StepThermalGovernor(
        int currentState,
        float headroom,
        AndroidThermalPressure fallbackPressure,
        bool frameOverBudget,
        bool ignoreHeadroom = false)
    {
        if (ignoreHeadroom || float.IsNaN(headroom) || headroom < 0f)
        {
            return fallbackPressure switch
            {
                AndroidThermalPressure.Throttling => 2,
                AndroidThermalPressure.Warm => 1,
                _ => 0,
            };
        }

        if (headroom >= GovernorHotThreshold)
        {
            return 2;
        }

        if (headroom >= GovernorWarmThreshold || (frameOverBudget && headroom >= GovernorFrameStressHeadroom))
        {
            return currentState >= 2 ? 2 : 1;
        }

        if (headroom < GovernorCoolThreshold)
        {
            return 0;
        }

        // Hysteresis band [0.88, 0.94): hold Warm/Hot until cooled below 0.88 (drop Hot -> Warm below 0.94).
        return currentState >= 2 ? 1 : currentState;
    }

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

        bool adpfEnabled = !IsDisabledByEnv("TML_PERF_ADPF");
        var createdHooks = new List<IDisposable>();
        try
        {
            createdHooks.Add(new Hook(Method(typeof(ModLoader), "Load", typeof(CancellationToken)), (LoadHook)OnModLoaderLoad));
            // Always install lightweight DoUpdate/DoDraw frame-work timers so DRS and the graduated
            // thermal governor keep working even when Android ADPF PowerHAL hints are toggled off.
            createdHooks.Add(new Hook(Method(typeof(Main), "DoUpdate", typeof(GameTime).MakeByRefType()), (DoUpdateHook)OnMainDoUpdate));
            createdHooks.Add(new Hook(Method(typeof(Main), "DoDraw", typeof(GameTime)), (DoDrawHook)OnMainDoDraw));
            if (adpfEnabled)
            {
                createdHooks.Add(new Hook(Method(typeof(ModContent), "Load", typeof(CancellationToken)), (LoadHook)OnModContentLoad));
                createdHooks.Add(new Hook(Method(typeof(WorldGen), "worldGenCallback", typeof(object)), (ThreadCallbackHook)OnWorldGenCallback));
                createdHooks.Add(new Hook(Method(typeof(WorldGen), "playWorldCallBack", typeof(object)), (ThreadCallbackHook)OnPlayWorldCallback));
            }

            lock (SyncLock)
            {
                _bridge = bridge;
                _frameTimingEnabled = adpfEnabled;
                _gameStateEnabled = adpfEnabled;
                _ignoreHeadroomGovernor = ShouldIgnoreHeadroomGovernor(
                    Environment.GetEnvironmentVariable("TML_PERFORMANCE_PROFILE"));
                _framesSinceReport = 0;
                _windowMaxNanos = 0;
                _frameWorkStartTimestamp = 0;
                _loadingDepth = 0;
                Hooks.AddRange(createdHooks);
                createdHooks.Clear();
            }

            AppContext.SetData(ThermalPressureKey, (Func<int>)(() => (int)CurrentThermalPressure));
            Console.WriteLine($"[MobilePerfADPF] Ready: frameTiming={(adpfEnabled ? "on" : "off")}, gameState={(adpfEnabled ? "on" : "off")}, thermal=on.");
            return 0;
        }
        catch (Exception ex)
        {
            for (int i = createdHooks.Count - 1; i >= 0; i--)
            {
                createdHooks[i].Dispose();
            }

            Shutdown();
            Console.WriteLine($"[MobilePerfADPF] Initialization failed; rolled back: {ex}");
            return -1;
        }
    }

    internal static void Shutdown()
    {
        List<IDisposable> toDispose;
        IAndroidBridge? bridge;
        bool notifyGameState;
        lock (SyncLock)
        {
            bridge = _bridge;
            notifyGameState = _gameStateEnabled;
            _bridge = null;
            _frameTimingEnabled = false;
            _gameStateEnabled = false;
            _framesSinceReport = 0;
            _windowMaxNanos = 0;
            _frameWorkStartTimestamp = 0;
            _loadingDepth = 0;
            _modLoadingDepth = 0;
            toDispose = Hooks.AsEnumerable().Reverse().ToList();
            Hooks.Clear();
        }

        AppContext.SetData(ThermalPressureKey, null);
        if (notifyGameState)
        {
            bridge?.SetGameState(isLoading: false, AndroidGameStateMode.GameplayInterruptible);
        }
        foreach (IDisposable hook in toDispose)
        {
            hook.Dispose();
        }
    }

    internal static void OnBeforePresent(IAndroidBridge bridge)
    {
        long start = _frameWorkStartTimestamp;
        _frameWorkStartTimestamp = 0;
        if (start == 0 || Main.dedServ || Main.instance?.IsActive != true)
        {
            return;
        }

        // During loading/splash, main-thread UI frames are tiny while background workers run JIT/IO;
        // reporting ~1 ms durations to PowerHAL downclocks CPU cores during mod load.
        if (Volatile.Read(ref _loadingDepth) > 0 || ModLoadFastPathPatch.IsLoadingOrSplash)
        {
            _framesSinceReport = 0;
            return;
        }

        long elapsedTicks = Stopwatch.GetTimestamp() - start;
        if (elapsedTicks <= 0)
        {
            return;
        }

        long actualNanos = (long)((double)elapsedTicks * 1_000_000_000.0 / Stopwatch.Frequency);
        if (actualNanos > _windowMaxNanos)
        {
            _windowMaxNanos = actualNanos;
        }

        // Report every 4th frame (window peak) or immediately when >=85% of budget (capped at 14 ms);
        // on uncapped sessions (~9 ms frames vs 7.08 ms threshold) this sends per-frame hints like 0.2.1.50
        // so ADPF PowerHAL maintains steady CPU clocks without decaying between 4-frame windows.
        int activeTargetFps = FrameRate.Patcher.ActiveTargetFps;
        int budgetFps = activeTargetFps <= 0 ? 120 : Math.Min(activeTargetFps, 120);
        long budgetNanos = (1_000_000_000L + budgetFps / 2) / budgetFps;
        int hintFps = ResolveAdpfTargetFps(activeTargetFps, _ignoreHeadroomGovernor);
        long hintTargetNanos = (1_000_000_000L + hintFps / 2) / hintFps;
        long smoothed = UpdateSmoothedWorkNanos(Volatile.Read(ref _smoothedFrameNanos), actualNanos);
        Volatile.Write(ref _smoothedFrameNanos, smoothed);

        long spikeThresholdNanos = ResolveSpikeThresholdNanos(activeTargetFps, budgetNanos);
        if (++_framesSinceReport < ReportCadenceFrames && _windowMaxNanos < spikeThresholdNanos)
        {
            return;
        }

        bool frameOverBudget = smoothed > (budgetNanos * 135L) / 100L;
        int prevGov = Volatile.Read(ref _governorState);
        int nextGov = StepThermalGovernor(
            prevGov,
            bridge.GetThermalHeadroom(),
            bridge.GetThermalPressure(),
            frameOverBudget,
            _ignoreHeadroomGovernor);
        if (nextGov != prevGov)
        {
            Volatile.Write(ref _governorState, nextGov);
            string label = nextGov == 2 ? "Hot" : nextGov == 1 ? "Warm" : "Cool";
            Console.WriteLine($"[MobilePerfADPF] Thermal governor -> {label} (headroom={bridge.GetThermalHeadroom():F2}, emaMs={smoothed / 1_000_000.0:F1}).");
        }

        if (_frameTimingEnabled)
        {
            bridge.ReportFrameWorkDuration(hintTargetNanos, _windowMaxNanos);
        }
        _framesSinceReport = 0;
        _windowMaxNanos = 0;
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
                // Preserve the start of multi-update catch-up bursts so skipped-draw CPU work is still counted.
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

    internal static (bool IsLoading, AndroidGameStateMode Mode) ResolveGameStateAfterModLoadExit(int remainingLoadingDepth) =>
        (remainingLoadingDepth > 0, AndroidGameStateMode.GameplayInterruptible);

    internal static void NotifyModLoadExit(IAndroidBridge? bridge, int remainingLoadingDepth)
    {
        if (bridge is null)
        {
            return;
        }

        // Explicitly clear Content/modLoading before restoring GameplayInterruptible so
        // AndroidBridge.modLoading never stays latched true across gameplay.
        bridge.SetGameState(isLoading: false, AndroidGameStateMode.Content);
        var (isLoading, mode) = ResolveGameStateAfterModLoadExit(remainingLoadingDepth);
        bridge.SetGameState(isLoading, mode);
    }

    private static void OnModLoaderLoad(LoadOrig orig, CancellationToken token)
    {
        // Cancellation can recursively load just the built-in mod before the outer call returns.
        if (Interlocked.Increment(ref _modLoadingDepth) == 1)
            _bridge?.SetGameState(true, AndroidGameStateMode.Content);
        try
        {
            orig(token);
        }
        finally
        {
            if (Interlocked.Decrement(ref _modLoadingDepth) == 0)
            {
                NotifyModLoadExit(_bridge, Volatile.Read(ref _loadingDepth));
            }
        }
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
        if (Interlocked.Increment(ref _loadingDepth) == 1 && Volatile.Read(ref _modLoadingDepth) == 0)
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
            if (Volatile.Read(ref _modLoadingDepth) == 0)
            {
                _bridge?.SetGameState(isLoading: false, AndroidGameStateMode.GameplayInterruptible);
            }
        }
    }

    private static bool IsDisabledByEnv(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.Equals(value, "0", StringComparison.Ordinal) ||
            string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
    }
}
