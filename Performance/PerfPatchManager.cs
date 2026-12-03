using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using MobileLauncher.Bootstrap.Platform;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Coordinates modular Layer 2 performance patches configured via <c>userdata/PerfConfig.json</c>,
/// following tModLoader's <see cref="ModContent.Load"/> and <see cref="ModLoader.Unload"/> lifecycle.
/// </summary>
public static class PerfPatchManager
{
    private delegate void LoadOrig(CancellationToken token);
    private delegate void LoadHook(LoadOrig orig, CancellationToken token);
    private delegate bool UnloadOrig();
    private delegate bool UnloadHook(UnloadOrig orig);

    private static readonly List<IDisposable> LifecycleHooks = new();
    private static readonly List<IDisposable> ModHooks = new();
    private static readonly object SyncLock = new();

    private static IAndroidBridge? _bridge;
    private static string? _configPathOverride;
    private static bool _suiteEnabled;
    private static bool _gcTuningOwnedBySuite;
    private static PerfConfig _currentConfig = PerfConfig.CreateDefault();

    public static PerfConfig CurrentConfig
    {
        get
        {
            lock (SyncLock)
            {
                return _currentConfig;
            }
        }
    }

    public static bool IsSuiteActive
    {
        get
        {
            lock (SyncLock)
            {
                return _suiteEnabled;
            }
        }
    }

    public static int Initialize(IAndroidBridge bridge, bool suiteEnabled, string? configPathOverride = null)
    {
        ArgumentNullException.ThrowIfNull(bridge);

        lock (SyncLock)
        {
            if (LifecycleHooks.Count > 0)
            {
                return 0;
            }
        }

        string configPath = configPathOverride ?? PerfConfig.ResolveConfigPath(bridge);

        if (!suiteEnabled)
        {
            lock (SyncLock)
            {
                _bridge = bridge;
                _configPathOverride = configPathOverride;
                _suiteEnabled = false;
                _currentConfig = PerfConfig.CreateDefault();
            }

            Console.WriteLine($"[MobilePerfSuite] Disabled (enable 'mobile-perf' or TML_PERF_SUITE=1); config={configPath}.");
            return 0;
        }

        PerfConfig config = PerfConfig.LoadOrCreate(configPath, useRecommendedPreset: true);

        try
        {
            var lifecycleOrder = new DetourConfig("app.com.tmlpocket.perf.suite.lifecycle", priority: 950);
            var created = new List<IDisposable>
            {
                new Hook(Method(typeof(ModContent), "Load", typeof(CancellationToken)), (LoadHook)OnModContentLoad, lifecycleOrder),
                new Hook(Method(typeof(ModLoader), "Unload"), (UnloadHook)OnModLoaderUnload, lifecycleOrder),
            };

            lock (SyncLock)
            {
                _bridge = bridge;
                _configPathOverride = configPathOverride;
                _suiteEnabled = true;
                _currentConfig = config;
                LifecycleHooks.AddRange(created);
            }

            SyncGcTuning(config);
            ParallelAndLockPatch.SyncAssetRepositoryHooks(config);
            Console.WriteLine($"[MobilePerfSuite] Ready: config={configPath}; {config.ToSummary()}.");
            return 0;
        }
        catch (Exception ex)
        {
            Shutdown();
            Console.WriteLine($"[MobilePerfSuite] Initialization failed; rolled back: {ex}");
            return -1;
        }
    }

    public static void Shutdown()
    {
        ClearModHooks();

        bool shutdownGc;
        List<IDisposable> toDispose;
        lock (SyncLock)
        {
            shutdownGc = _gcTuningOwnedBySuite;
            _gcTuningOwnedBySuite = false;
            _suiteEnabled = false;
            _bridge = null;
            _configPathOverride = null;
            _currentConfig = PerfConfig.CreateDefault();
            toDispose = LifecycleHooks.AsEnumerable().Reverse().ToList();
            LifecycleHooks.Clear();
        }

        if (shutdownGc)
        {
            GcTuningPatch.Shutdown();
        }

        ParallelAndLockPatch.ShutdownAssetRepositoryHooks();

        foreach (IDisposable hook in toDispose)
        {
            hook.Dispose();
        }
    }

    private static void OnModContentLoad(LoadOrig orig, CancellationToken token)
    {
        ClearModHooks();

        if (!Main.dedServ)
        {
            IAndroidBridge? preBridge = null;
            string? preOverridePath = null;
            bool preEnabled;
            lock (SyncLock)
            {
                preEnabled = _suiteEnabled;
                preBridge = _bridge;
                preOverridePath = _configPathOverride;
            }

            if (preEnabled)
            {
                string preConfigPath = preOverridePath ?? PerfConfig.ResolveConfigPath(preBridge, Main.SavePath);
                PerfConfig preConfig = PerfConfig.LoadOrCreate(preConfigPath, useRecommendedPreset: true);
                ParallelAndLockPatch.SyncAssetRepositoryHooks(preConfig);
            }
        }

        orig(token);

        if (Main.dedServ)
        {
            return;
        }

        IAndroidBridge? bridge;
        string? overridePath;
        lock (SyncLock)
        {
            if (!_suiteEnabled)
            {
                return;
            }

            bridge = _bridge;
            overridePath = _configPathOverride;
        }

        string configPath = overridePath ?? PerfConfig.ResolveConfigPath(bridge, Main.SavePath);
        PerfConfig config = PerfConfig.LoadOrCreate(configPath, useRecommendedPreset: true);
        lock (SyncLock)
        {
            _currentConfig = config;
        }

        SyncGcTuning(config);
        InstallModLifecyclePatches(config);
        Console.WriteLine($"[MobilePerfSuite] ModContent.Load synced: {config.ToSummary()}.");
    }

    private static bool OnModLoaderUnload(UnloadOrig orig)
    {
        ClearModHooks();
        return orig();
    }

    private static void SyncGcTuning(PerfConfig config)
    {
        if (config.GcSustainedLowLatency)
        {
            if (!GcTuningPatch.IsInitialized && GcTuningPatch.Initialize() == 0)
            {
                lock (SyncLock)
                {
                    _gcTuningOwnedBySuite = true;
                }
            }
        }
        else
        {
            bool shouldShutdown;
            lock (SyncLock)
            {
                shouldShutdown = _gcTuningOwnedBySuite;
                _gcTuningOwnedBySuite = false;
            }

            if (shouldShutdown)
            {
                GcTuningPatch.Shutdown();
            }
        }
    }

    private static void InstallModLifecyclePatches(PerfConfig config)
    {
        foreach (IDisposable hook in ParticleBudgetPatch.Install(config, () => AdpfPatch.CurrentThermalPressure))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in LightingBudgetPatch.Install(config, () => AdpfPatch.CurrentThermalPressure))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in HotLoopPoolingPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        // SDL_GPU render passes may restart between batches. TileBatch's empty flush
        // binds the buffers and effect used by the following raw world draw.
        if (string.Equals(Environment.GetEnvironmentVariable("FNA3D_FORCE_DRIVER"), "Vulkan", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("[MobilePerfSuite] Vulkan uses native TileBatch and SpriteBatch state setup.");
        }
        else
        {
            foreach (IDisposable hook in TileDrawBatchPatch.Install(config))
            {
                RegisterModHook(hook);
            }
            foreach (IDisposable hook in SpriteBatchFastPathPatch.Install(config))
            {
                RegisterModHook(hook);
            }
        }

        foreach (IDisposable hook in ParallelAndLockPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in ModCompatPerfPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in EngineFastPathPatch.Install(config))
        {
            RegisterModHook(hook);
        }

        foreach (IDisposable hook in AsyncAudioDecodePatch.Install(config))
        {
            RegisterModHook(hook);
        }
    }

    internal static void RegisterModHook(IDisposable hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        lock (SyncLock)
        {
            ModHooks.Add(hook);
        }
    }

    private static void ClearModHooks()
    {
        List<IDisposable> toDispose;
        lock (SyncLock)
        {
            if (ModHooks.Count == 0)
            {
                return;
            }

            toDispose = ModHooks.AsEnumerable().Reverse().ToList();
            ModHooks.Clear();
        }

        foreach (IDisposable hook in toDispose)
        {
            hook.Dispose();
        }
    }

    internal static MethodInfo Method(Type type, string name, params Type[] args) =>
        type.GetMethod(
            name,
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            args,
            null)
        ?? throw new MissingMethodException(type.FullName, name);
}
