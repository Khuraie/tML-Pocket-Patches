using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Threading;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

internal static class GcTuningPatch
{
    private delegate void DoUpdateOrig(Main main, ref GameTime gameTime);
    private delegate void DoUpdateHook(DoUpdateOrig orig, Main main, ref GameTime gameTime);
    private delegate void LoadOrig(CancellationToken token);
    private delegate void LoadHook(LoadOrig orig, CancellationToken token);
    private delegate bool UnloadOrig();
    private delegate bool UnloadHook(UnloadOrig orig);
    private delegate void FinishPlayWorldOrig();
    private delegate void SaveAndQuitOrig(object threadContext);
    private delegate void CheckDeadOrig(NPC npc);
    private delegate void CheckDeadHook(CheckDeadOrig orig, NPC npc);

    private const long MinForcedBoundaryIntervalMs = 1000;
    private const long MinSoftBoundaryIntervalMs = 5000;

    private static readonly List<IDisposable> Hooks = new();
    private static readonly object SyncLock = new();
    private static volatile bool _inActiveGameplay;
    private static bool _latencyModeSupported = true;
    private static long _lastCollectTickMs;

    internal static bool IsInitialized
    {
        get
        {
            lock (SyncLock)
            {
                return Hooks.Count > 0;
            }
        }
    }

    public static int Initialize()
    {
        lock (SyncLock)
        {
            if (Hooks.Count > 0)
            {
                return 0;
            }
        }

        try
        {
            var lifecycleOrder = new DetourConfig("app.com.tmlpocket.perf.gc.lifecycle", priority: 900);
            var createdHooks = new List<IDisposable>
            {
                new Hook(Method(typeof(ModContent), "Load", typeof(CancellationToken)), (LoadHook)OnModContentLoad, lifecycleOrder),
                new Hook(Method(typeof(ModLoader), "Unload"), (UnloadHook)OnModLoaderUnload, lifecycleOrder),
                new Hook(Method(typeof(Main), "DoUpdate", typeof(GameTime).MakeByRefType()), (DoUpdateHook)OnMainDoUpdate),
                new Hook(Method(typeof(WorldGen), "FinishPlayWorld"), (Action<FinishPlayWorldOrig>)OnFinishPlayWorld),
                new Hook(Method(typeof(WorldGen), "SaveAndQuitCallBack", typeof(object)), (Action<SaveAndQuitOrig, object>)OnSaveAndQuit),
                new Hook(Method(typeof(NPC), "checkDead"), (CheckDeadHook)OnNpcCheckDead),
            };

            lock (SyncLock)
            {
                Hooks.AddRange(createdHooks);
                _inActiveGameplay = false;
                _latencyModeSupported = !GCSettings.IsServerGC;
                _lastCollectTickMs = 0;
            }

            Console.WriteLine(
                $"[MobilePerfGC] Ready: serverGC={GCSettings.IsServerGC}, initialLatency={GCSettings.LatencyMode}, sustainedLowLatencySupported={_latencyModeSupported}.");
            return 0;
        }
        catch (Exception ex)
        {
            Shutdown();
            Console.WriteLine($"[MobilePerfGC] Initialization failed; rolled back: {ex}");
            return -1;
        }
    }

    internal static void Shutdown()
    {
        List<IDisposable> toDispose;
        lock (SyncLock)
        {
            RestoreInteractiveLocked("shutdown");
            toDispose = Hooks.AsEnumerable().Reverse().ToList();
            Hooks.Clear();
            _inActiveGameplay = false;
        }

        foreach (IDisposable hook in toDispose)
        {
            hook.Dispose();
        }
    }

    private static MethodInfo Method(Type type, string name, params Type[] args) =>
        type.GetMethod(
            name,
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            args,
            null)
        ?? throw new MissingMethodException(type.FullName, name);

    private static void OnModContentLoad(LoadOrig orig, CancellationToken token)
    {
        RestoreInteractive("mod-load");
        orig(token);
        if (!Main.dedServ)
        {
            RequestSafeBoundaryCollect("mod-load", force: true, compact: true);
        }
    }

    private static bool OnModLoaderUnload(UnloadOrig orig)
    {
        RestoreInteractive("mod-unload");
        bool result = orig();
        if (!Main.dedServ)
        {
            RequestSafeBoundaryCollect("mod-unload", force: true, compact: true);
        }
        return result;
    }

    private static void OnMainDoUpdate(DoUpdateOrig orig, Main main, ref GameTime gameTime)
    {
        orig(main, ref gameTime);
        if (Main.dedServ)
        {
            return;
        }

        bool activeGameplay = !Main.gameMenu && !Main.gamePaused;
        if (activeGameplay == _inActiveGameplay)
        {
            return;
        }

        bool shouldCollect = false;
        bool forceCollect = false;
        string? collectReason = null;

        lock (SyncLock)
        {
            if (activeGameplay != _inActiveGameplay)
            {
                _inActiveGameplay = activeGameplay;
                if (activeGameplay)
                {
                    EnterSustainedLowLatencyLocked();
                }
                else
                {
                    RestoreInteractiveLocked(Main.gameMenu ? "menu-transition" : "pause-transition");
                    shouldCollect = true;
                    forceCollect = Main.gameMenu;
                    collectReason = Main.gameMenu ? "menu-transition" : "pause-transition";
                }
            }
        }

        if (shouldCollect && collectReason is not null)
        {
            RequestSafeBoundaryCollect(collectReason, forceCollect);
        }
    }

    private static void OnFinishPlayWorld(FinishPlayWorldOrig orig)
    {
        orig();
        if (!Main.dedServ)
        {
            RequestSafeBoundaryCollect("world-load", force: true);
        }
    }

    private static void OnSaveAndQuit(SaveAndQuitOrig orig, object threadContext)
    {
        RestoreInteractive("world-exit");
        orig(threadContext);
        if (!Main.dedServ)
        {
            RequestSafeBoundaryCollect("world-exit", force: true, compact: true);
        }
    }

    private static void OnNpcCheckDead(CheckDeadOrig orig, NPC npc)
    {
        bool wasActiveBoss = !Main.dedServ && npc.boss && npc.active;
        orig(npc);
        if (wasActiveBoss && !npc.active)
        {
            RequestSafeBoundaryCollect("boss-death", force: false);
        }
    }

    private static void EnterSustainedLowLatencyLocked()
    {
        if (!_latencyModeSupported || GCSettings.LatencyMode == GCLatencyMode.SustainedLowLatency)
        {
            return;
        }

        try
        {
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        }
        catch (InvalidOperationException ex)
        {
            _latencyModeSupported = false;
            Console.WriteLine($"[MobilePerfGC] SustainedLowLatency unsupported in current GC mode; disabled: {ex.Message}");
        }
    }

    private static void RestoreInteractive(string reason)
    {
        lock (SyncLock)
        {
            _inActiveGameplay = false;
            RestoreInteractiveLocked(reason);
        }
    }

    private static void RestoreInteractiveLocked(string reason)
    {
        if (!_latencyModeSupported || GCSettings.LatencyMode == GCLatencyMode.Interactive)
        {
            return;
        }

        try
        {
            GCSettings.LatencyMode = GCLatencyMode.Interactive;
        }
        catch (InvalidOperationException ex)
        {
            _latencyModeSupported = false;
            Console.WriteLine($"[MobilePerfGC] Failed to restore Interactive latency mode ({reason}): {ex.Message}");
        }
    }

    private static void RequestSafeBoundaryCollect(string reason, bool force, bool compact = false)
    {
        long now = Environment.TickCount64;
        long minInterval = force ? MinForcedBoundaryIntervalMs : MinSoftBoundaryIntervalMs;

        lock (SyncLock)
        {
            if (_lastCollectTickMs != 0 && now - _lastCollectTickMs < minInterval)
            {
                return;
            }
            _lastCollectTickMs = now;
        }

        if (compact)
        {
            // Loading-screen boundaries can safely pay a blocking LOH compaction to reclaim mod RSS.
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Optimized, blocking: true);
            Console.WriteLine($"[MobilePerfGC] Triggered blocking compacting Gen2+LOH collect ({reason}); latency={GCSettings.LatencyMode}.");
            return;
        }

        GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        Console.WriteLine($"[MobilePerfGC] Triggered non-blocking Gen2 optimized collect ({reason}); latency={GCSettings.LatencyMode}.");
    }
}
