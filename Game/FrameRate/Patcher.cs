using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MobileLauncher.Bootstrap.Platform;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria.Enums;
using Terraria.ModLoader;
using Main = Terraria.Main;

namespace MobileLauncher.Patches.FrameRate;

public static class Patcher
{
    internal const int UnlimitedNativeTargetFps = 240;
    internal const int MinCustomFrameCap = 30;
    internal const int MaxCustomFrameCap = 240;
    internal const int MaxFixedStepUpdatesPerDraw = 5;
    private const double OneSixtiethSeconds = 1.0 / 60.0;
    private const long DefaultFixedStepTicks = 166667L;

    internal static int ParseFrameCap(string? rawEnv, bool legacyHighFpsEnabled)
    {
        if (string.IsNullOrWhiteSpace(rawEnv))
        {
            return legacyHighFpsEnabled ? 120 : 60;
        }

        if (!int.TryParse(
            rawEnv.Trim(),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out int parsed))
        {
            return 60;
        }

        if (parsed <= 0)
        {
            return 0;
        }

        return Math.Clamp(parsed, MinCustomFrameCap, MaxCustomFrameCap);
    }

    internal static bool IsHighFpsCap(int frameCap) => frameCap == 0 || frameCap > 60;

    internal static bool IsSubSixtyCap(int frameCap) => frameCap > 0 && frameCap < 60;

    internal static FrameSkipMode ResolveForegroundFrameSkipMode(int frameCap) =>
        IsSubSixtyCap(frameCap) ? FrameSkipMode.On : FrameSkipMode.Off;

    internal static bool ShouldCapFixedStepCatchUp(
        int updatesSinceLastPresent,
        bool isFixedTimeStep = true,
        FrameSkipMode frameSkipMode = FrameSkipMode.On) =>
        isFixedTimeStep &&
        frameSkipMode == FrameSkipMode.On &&
        updatesSinceLastPresent >= MaxFixedStepUpdatesPerDraw;

    internal struct ThirtyFpsSpiralBreaker
    {
        private int _consecutiveLockedFrames;
        private int _cooldownFrames;

        internal void Reset()
        {
            _consecutiveLockedFrames = 0;
            _cooldownFrames = 0;
        }

        internal bool ObservePresent(int updatesInFrame, double frameMs, double presentMs)
        {
            if (_cooldownFrames > 0)
            {
                _cooldownFrames--;
                _consecutiveLockedFrames = 0;
                return false;
            }

            if (updatesInFrame >= 2 &&
                frameMs >= 30.0 &&
                frameMs <= 38.0 &&
                presentMs >= 4.0)
            {
                _consecutiveLockedFrames++;
                if (_consecutiveLockedFrames >= 6)
                {
                    _consecutiveLockedFrames = 0;
                    _cooldownFrames = 60;
                    return true;
                }
                return false;
            }

            _consecutiveLockedFrames = 0;
            return false;
        }
    }

    private delegate void TickOrig(Game game);
    private delegate void TickHook(TickOrig orig, Game game);
    private delegate void DoUpdateOrig(Main main, ref GameTime gameTime);
    private delegate void DoUpdateHook(DoUpdateOrig orig, Main main, ref GameTime gameTime);
    private delegate void PrepareOrig(GraphicsDeviceManager manager, object sender, PreparingDeviceSettingsEventArgs args);
    private delegate void PrepareHook(PrepareOrig orig, GraphicsDeviceManager manager, object sender, PreparingDeviceSettingsEventArgs args);
    private delegate void ResetOrig(GraphicsDevice device, PresentationParameters parameters, GraphicsAdapter adapter);
    private delegate void ResetHook(ResetOrig orig, GraphicsDevice device, PresentationParameters parameters, GraphicsAdapter adapter);
    private delegate void LoadOrig(CancellationToken token);
    private delegate void LoadHook(LoadOrig orig, CancellationToken token);
    private delegate bool UnloadOrig();
    private delegate bool UnloadHook(UnloadOrig orig);
    private static readonly List<IDisposable> hooks = new();
    private static FramePacer pacer = new(120);
    // Match FNA's 166,667-tick (16.6667 ms) fixed step so Game.Tick never re-enters Thread.Sleep(1).
    private static readonly FramePacer stockPacer = new(DefaultFixedStepTicks * 100L);
    private static ThirtyFpsSpiralBreaker spiralBreaker;
    private static int updatesSinceLastPresent;
    private static bool breakThirtyFpsLockNextUpdate;
    private static int foregroundFrameCap = 120;
    private static ILHook? timingHook;
    private static IAndroidBridge? bridge;
    private static int lastNativeTargetFps;
    private static bool runtimeVsyncSynced;
    private static int foregroundFramesSinceReady;
    internal static string? LastError { get; private set; }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "accumulatedElapsedTime")]
    private static extern ref TimeSpan GameAccumulatedElapsedTime(Game game);

    internal static bool ClearFixedStepCatchUpDebt(Game? game, bool preserveSubStepRemainder = false)
    {
        if (game == null || !game.IsFixedTimeStep)
        {
            return false;
        }

        ref TimeSpan accumulated = ref GameAccumulatedElapsedTime(game);
        if (accumulated <= TimeSpan.Zero)
        {
            return false;
        }

        if (!preserveSubStepRemainder)
        {
            accumulated = TimeSpan.Zero;
            return true;
        }

        long stepTicks = game.TargetElapsedTime.Ticks > 0L
            ? game.TargetElapsedTime.Ticks
            : DefaultFixedStepTicks;
        if (accumulated.Ticks < stepTicks)
        {
            return false;
        }

        accumulated = TimeSpan.FromTicks(accumulated.Ticks % stepTicks);
        return true;
    }

    internal static void AttachBridge(IAndroidBridge? androidBridge, int frameCap = 120)
    {
        bridge = androidBridge;
        foregroundFrameCap = frameCap;
        pacer = new FramePacer(frameCap > 0 ? frameCap : 120);
        stockPacer.Reset();
        spiralBreaker.Reset();
        updatesSinceLastPresent = 0;
        breakThirtyFpsLockNextUpdate = false;
        lastNativeTargetFps = 0;
        runtimeVsyncSynced = false;
        foregroundFramesSinceReady = 0;
    }

    internal static void InstallFixedStepCatchUpGuard(List<IDisposable> sessionHooks)
    {
        try
        {
            MethodInfo doUpdate = Method(typeof(Main), "DoUpdate", typeof(GameTime).MakeByRefType());
            sessionHooks.Add(new Hook(doUpdate, (DoUpdateHook)OnStockSixtyFpsDoUpdate,
                new DetourConfig("app.com.tmlpocket.framerate.spiralbreaker", priority: 1020)));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[TModLoaderFrameRatePatch] Fixed-step catch-up guard skipped: {ex.Message}");
        }
    }

    internal static void InstallStockSixtyFpsGuard(List<IDisposable> sessionHooks)
    {
        try
        {
            InstallFixedStepCatchUpGuard(sessionHooks);
            sessionHooks.Add(new Hook(
                Method(typeof(GraphicsDeviceManager), "OnPreparingDeviceSettings", typeof(object), typeof(PreparingDeviceSettingsEventArgs)),
                (PrepareHook)Prepare));
            string mode = IsSwappyEnabledByEnv() ? "swappy" : FramePacer.IsNativeHighResTimerAvailable ? "native-rtss" : "cpu-rtss";
            Console.WriteLine($"[TModLoaderFrameRatePatch] Stock 60 FPS pacing: mode={mode}, vsync={(WantPresentationVsync ? "on" : "off")}.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[TModLoaderFrameRatePatch] 60 FPS spiral-breaker hook skipped: {ex.Message}");
        }
    }

    private static void OnStockSixtyFpsDoUpdate(DoUpdateOrig orig, Main main, ref GameTime gameTime)
    {
        bool guardActive = (timingHook == null || IsSubSixtyCap(foregroundFrameCap)) && !Main.dedServ;
        if (guardActive)
        {
            // Only count fixed-timestep catch-up ticks (FrameSkipMode.On); under Subtle/Off,
            // spin-wait ticks return via SuppressDraw() before accumulating 1/60s and must never
            // zero Main.UpdateTimeAccumulator (causes a permanent 0 FPS livelock).
            bool effectiveFrameSkipOn = timingHook != null
                ? IsSubSixtyCap(foregroundFrameCap)
                : Main.FrameSkipMode == FrameSkipMode.On;
            bool fixedStepOn = main.IsFixedTimeStep && effectiveFrameSkipOn;
            if (fixedStepOn)
            {
                updatesSinceLastPresent++;
            }
            else
            {
                updatesSinceLastPresent = 0;
                breakThirtyFpsLockNextUpdate = false;
            }

            bool capCatchUp = fixedStepOn &&
                IsForeground &&
                !Main.gameMenu &&
                !Main.gamePaused &&
                !Performance.ModLoadFastPathPatch.IsLoadingOrSplash &&
                ShouldCapFixedStepCatchUp(updatesSinceLastPresent, main.IsFixedTimeStep, FrameSkipMode.On);
            if (fixedStepOn && (breakThirtyFpsLockNextUpdate || capCatchUp))
            {
                bool forceFullClear = breakThirtyFpsLockNextUpdate;
                breakThirtyFpsLockNextUpdate = false;
                bool clearedDebt = ClearFixedStepCatchUpDebt(main, preserveSubStepRemainder: !forceFullClear);
                if (forceFullClear || clearedDebt)
                {
                    if (gameTime != null && gameTime.ElapsedGameTime.TotalSeconds > OneSixtiethSeconds)
                    {
                        gameTime = new GameTime(gameTime.TotalGameTime, TimeSpan.FromSeconds(OneSixtiethSeconds), false);
                    }
                    if (Main.UpdateTimeAccumulator > 0.0)
                    {
                        Main.UpdateTimeAccumulator = 0.0;
                    }
                }
            }
        }
        orig(main, ref gameTime);
    }

    public static int Initialize(IntPtr arg, int sizeBytes)
    {
        if (hooks.Count > 0) return 0;
        try
        {
            // Run outside mod-owned content hooks. Remove our timing edit before
            // mods install audited IL, then apply it after their Load methods.
            var lifecycleOrder = new DetourConfig("com.app.ralaunch.tmodloader.framerate.lifecycle", priority: 1000);
            hooks.Add(new Hook(Method(typeof(ModContent), "Load", typeof(CancellationToken)), (LoadHook)LoadContent, lifecycleOrder));
            hooks.Add(new Hook(Method(typeof(ModLoader), "Unload"), (UnloadHook)UnloadContent, lifecycleOrder));
            hooks.Add(new Hook(Method(typeof(Game), "Tick"), (TickHook)Tick));
            hooks.Add(new Hook(Method(typeof(GraphicsDeviceManager), "OnPreparingDeviceSettings", typeof(object), typeof(PreparingDeviceSettingsEventArgs)), (PrepareHook)Prepare));
            hooks.Add(new Hook(Method(typeof(GraphicsDevice), "Reset", typeof(PresentationParameters), typeof(GraphicsAdapter)), (ResetHook)Reset));
            Console.WriteLine("[TModLoaderFrameRatePatch] Foreground render timing installs after mod content loading.");
            return 0;
        }
        catch (Exception ex)
        {
            Shutdown();
            Console.WriteLine($"[TModLoaderFrameRatePatch] Installation failed; all hooks rolled back: {ex}");
            return -1;
        }
    }

    private static MethodInfo Method(Type type, string name, params Type[] args) =>
        type.GetMethod(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            null, args, null) ?? throw new MissingMethodException(type.FullName, name);

    private static bool IsForeground => !Main.dedServ && Main.instance?.IsActive == true;

    internal static int ActiveTargetFps => IsForeground ? foregroundFrameCap : 60;

    internal static void PaceStockFrames(IAndroidBridge androidBridge, double frameMs = 0.0, double presentMs = 0.0)
    {
        int updates = updatesSinceLastPresent;
        updatesSinceLastPresent = 0;

        if (timingHook == null && foregroundFrameCap == 60 && IsForeground &&
            !Main.gameMenu && !Main.gamePaused && !Performance.ModLoadFastPathPatch.IsLoadingOrSplash)
        {
            if (spiralBreaker.ObservePresent(updates, frameMs, presentMs))
            {
                breakThirtyFpsLockNextUpdate = true;
                androidBridge.RequestFramePacingReset();
            }
        }
        else
        {
            spiralBreaker.Reset();
            breakThirtyFpsLockNextUpdate = false;
        }

        // Do not sleep on loading or splash frames so main-thread asset transfers stay unblocked.
        if (timingHook == null && IsForeground && !Performance.ModLoadFastPathPatch.IsLoadingOrSplash)
            stockPacer.WaitForNextFrame(androidBridge.IsFramePacingActive);
        else
            stockPacer.Reset();
    }

    internal static int ResolveNativeTargetFps(int requestedFps) =>
        requestedFps == 0 ? UnlimitedNativeTargetFps : requestedFps;

    internal static bool IsSwappyEnabledForDriver(
        string? swappyEnv,
        string? swappyVkEnv,
        string? forceDriverEnv)
    {
        if (string.Equals(swappyEnv, "0", StringComparison.Ordinal) ||
            string.Equals(swappyEnv, "false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(forceDriverEnv, "D3D11", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(forceDriverEnv, "Vulkan", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(forceDriverEnv, "SDLGPU", StringComparison.OrdinalIgnoreCase))
        {
            return !string.Equals(swappyVkEnv, "0", StringComparison.Ordinal) &&
                   !string.Equals(swappyVkEnv, "false", StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private static bool IsSwappyEnabledByEnv() =>
        IsSwappyEnabledForDriver(
            Environment.GetEnvironmentVariable("TML_PERF_SWAPPY"),
            Environment.GetEnvironmentVariable("TML_PERF_SWAPPY_VK"),
            Environment.GetEnvironmentVariable("FNA3D_FORCE_DRIVER"));

    internal static bool ShouldUseVsyncForPresentation(
        int frameCap,
        bool isFramePacingActive,
        bool swappyEnabledByEnv) =>
        frameCap != 0 && (isFramePacingActive || swappyEnabledByEnv);

    private static bool IsNativeFramePacingActive() => bridge?.IsFramePacingActive == true;
    private static bool UseNativePacing => foregroundFrameCap != 0 && IsNativeFramePacingActive();
    private static bool WantPresentationVsync =>
        runtimeVsyncSynced
            ? UseNativePacing
            : ShouldUseVsyncForPresentation(foregroundFrameCap, IsNativeFramePacingActive(), IsSwappyEnabledByEnv());

    internal static void ApplyPresentationInterval(PresentationParameters parameters)
    {
        parameters.PresentationInterval =
            WantPresentationVsync ? PresentInterval.One : PresentInterval.Immediate;
    }

    private static void SyncNativeTargetFps(int fps)
    {
        var currentBridge = bridge;
        if (currentBridge == null) return;
        int nativeTarget = ResolveNativeTargetFps(fps);
        if (lastNativeTargetFps == nativeTarget) return;
        lastNativeTargetFps = nativeTarget;
        currentBridge.SetTargetFrameRate(nativeTarget);
    }

    private static void LoadContent(LoadOrig orig, CancellationToken token)
    {
        RemoveTiming();
        LastError = null;
        orig(token);
        if (Main.dedServ) return;
        try
        {
            timingHook = new ILHook(Method(typeof(Main), "DoUpdate", typeof(GameTime).MakeByRefType()), UseNativeAccumulator);
            runtimeVsyncSynced = false;
            foregroundFramesSinceReady = 0;
            SyncNativeTargetFps(ActiveTargetFps);
            string cap = foregroundFrameCap == 0 ? "unlimited" : $"{foregroundFrameCap} FPS";
            string pacing = foregroundFrameCap == 0
                ? "uncapped"
                : UseNativePacing
                    ? "swappy"
                    : FramePacer.IsNativeHighResTimerAvailable ? "native-rtss" : "cpu-rtss";
            string simMode = IsSubSixtyCap(foregroundFrameCap) ? "fixed-step-60hz" : "60hz-accumulator";
            Console.WriteLine($"[TModLoaderFrameRatePatch] Ready: foreground render cap={cap}, native simulation={simMode}, pacing={pacing}; tML MVID={typeof(Main).Module.ModuleVersionId}.");
            Main.QueueMainThreadAction(() =>
            {
                if (timingHook == null || Main.graphics == null) return;
                bool wantVsync = WantPresentationVsync;
                PresentInterval desired = wantVsync ? PresentInterval.One : PresentInterval.Immediate;
                PresentInterval? current = Main.graphics.GraphicsDevice?.PresentationParameters.PresentationInterval;
                if (Main.graphics.SynchronizeWithVerticalRetrace == wantVsync && current == desired) return;
                Main.graphics.SynchronizeWithVerticalRetrace = wantVsync;
                Main.graphics.ApplyChanges();
            });
        }
        catch (Exception ex)
        {
            RemoveTiming();
            LastError = ex.Message;
            Console.WriteLine($"[TModLoaderFrameRatePatch] Timing disabled; installation rolled back: {ex}");
        }
    }

    private static bool UnloadContent(UnloadOrig orig)
    {
        RemoveTiming();
        return orig();
    }

    private static void RemoveTiming()
    {
        timingHook?.Dispose();
        timingHook = null;
        pacer.Reset();
        SyncNativeTargetFps(60);
    }

    private static void UseNativeAccumulator(ILContext il)
    {
        var reads = il.Body.Instructions.Where(instruction => instruction.OpCode == OpCodes.Ldsfld &&
            instruction.Operand is FieldReference field && field.DeclaringType.FullName == typeof(Main).FullName &&
            field.Name == nameof(Main.FrameSkipMode)).ToArray();
        int accumulatorSteps = il.Body.Instructions.Count(instruction => instruction.OpCode == OpCodes.Ldc_R8 &&
            instruction.Operand is double value && Math.Abs(value - 0.01666666753590107) < 1e-12);
        int suppressDrawCalls = il.Body.Instructions.Count(instruction => instruction.Operand is MethodReference method &&
            method.DeclaringType.FullName == typeof(Game).FullName && method.Name == nameof(Game.SuppressDraw));
        if (reads.Length != 5 || accumulatorSteps != 3 || suppressDrawCalls != 1)
            throw new NotSupportedException($"Unsupported DoUpdate timing layout: frameSkipReads={reads.Length}, accumulatorSteps={accumulatorSteps}, suppressDrawCalls={suppressDrawCalls}.");

        var replacement = il.Import(typeof(Patcher).GetMethod(nameof(ReadFrameSkip), BindingFlags.Static | BindingFlags.NonPublic)!);
        foreach (var read in reads)
        {
            // Both ldsfld and call occupy five bytes; preserve branch targets.
            read.OpCode = OpCodes.Call;
            read.Operand = replacement;
        }
    }

    private static FrameSkipMode ReadFrameSkip() =>
        IsForeground ? ResolveForegroundFrameSkipMode(foregroundFrameCap) : Main.FrameSkipMode;

    private static void Tick(TickOrig orig, Game game)
    {
        SyncNativeTargetFps(ActiveTargetFps);
        if (timingHook != null && game is Main && IsForeground)
        {
            if (!runtimeVsyncSynced && !Performance.ModLoadFastPathPatch.IsLoadingOrSplash)
            {
                if (++foregroundFramesSinceReady >= 2)
                {
                    runtimeVsyncSynced = true;
                    // If Swappy auto-bypassed at runtime (e.g. non-divisor cap on an OEM that ignored
                    // setFrameRate), switch PresentInterval to Immediate once so RTSS is the sole pacer.
                    if (foregroundFrameCap != 0 && !IsNativeFramePacingActive() && Main.graphics != null)
                    {
                        PresentInterval? current = Main.graphics.GraphicsDevice?.PresentationParameters.PresentationInterval;
                        if (current != PresentInterval.Immediate)
                        {
                            Main.graphics.SynchronizeWithVerticalRetrace = false;
                            Main.graphics.ApplyChanges();
                        }
                    }
                }
            }
            if (foregroundFrameCap != 0)
                pacer.WaitForNextFrame(IsNativeFramePacingActive());
            game.IsFixedTimeStep = IsSubSixtyCap(foregroundFrameCap);
        }
        else pacer.Reset();
        orig(game);
    }

    private static void Prepare(PrepareOrig orig, GraphicsDeviceManager manager, object sender, PreparingDeviceSettingsEventArgs args)
    {
        orig(manager, sender, args);
        if (!Main.dedServ)
            ApplyPresentationInterval(args.GraphicsDeviceInformation.PresentationParameters);
    }

    private static void Reset(ResetOrig orig, GraphicsDevice device, PresentationParameters parameters, GraphicsAdapter adapter)
    {
        if (!Main.dedServ)
            ApplyPresentationInterval(parameters);
        orig(device, parameters, adapter);
    }

    internal static void Shutdown()
    {
        RemoveTiming();
        foreach (var hook in hooks.AsEnumerable().Reverse()) hook.Dispose();
        hooks.Clear();
        pacer.Reset();
        stockPacer.Reset();
        spiralBreaker.Reset();
        updatesSinceLastPresent = 0;
        breakThirtyFpsLockNextUpdate = false;
        bridge = null;
        lastNativeTargetFps = 0;
        runtimeVsyncSynced = false;
        foregroundFramesSinceReady = 0;
    }
}
