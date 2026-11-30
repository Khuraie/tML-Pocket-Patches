using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using ReLogic.Content.Sources;
using ReLogic.Threading;
using Terraria;
using Terraria.Graphics.Renderers;
using Terraria.ID;
using Terraria.Initializers;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Eliminates big.LITTLE parallel barrier stalls, per-frame asset-lookup monitor contention,
/// and unnecessary off-screen purely-visual draw work:
/// <list type="number">
/// <item><see cref="PerfConfig.BigLittleParallelTuning"/>: caps <see cref="FastParallel.For"/>
/// worker slices to prime/performance core counts (with zero-allocation inline execution for
/// small ranges and pooled synchronization state) so the main thread stops stalling on slow
/// efficiency-core ThreadPool wakes in <c>ManualResetEventSlim.Wait</c>.</item>
/// <item><see cref="PerfConfig.AssetLookupCache"/>: replaces newly created
/// <see cref="AssetRepository"/> instances with <see cref="CachedAssetRepository"/>, providing
/// a lock-free read-through fast path for already-<see cref="AssetState.Loaded"/> assets across
/// all generic <c>Request&lt;T&gt;</c> instantiations without unsafe generic detours, cleanly
/// invalidated on <see cref="AssetRepository.SetSources"/>, disposal, and
/// <see cref="ModLoader.Unload"/>.</item>
/// <item><see cref="PerfConfig.OffscreenVisualDrawCulling"/>: strictly draw-only,
/// <see cref="IlConflictGuard"/>-guarded off-screen culling (<c>±400 px</c> padded viewport
/// margin) for dust, gore, world particles, and ordinary non-extended projectiles while
/// protecting boss lasers, beams, trails, and extended visuals.</item>
/// </list>
/// </summary>
public static class ParallelAndLockPatch
{
    internal const int MinItemsPerWorker = 48;
    internal const int MaxBigLittleWorkers = 3;
    internal const int DefaultVanillaProjFluff = 480;
    internal const int OffscreenVisualDrawMargin = 400;
    internal const float SpecialDustDrawMargin = 1050f;
    private const int DeadlockTimeoutMs = 10000;
    private const int MaxCachedAssetsPerRepo = 8192;

    private delegate void FastParallelForOrig(int fromInclusive, int toExclusive, ParallelForAction callback, object? context);
    private delegate void FastParallelForHook(FastParallelForOrig orig, int fromInclusive, int toExclusive, ParallelForAction callback, object? context);
    private delegate void ParticleDrawOrig(ParticleRenderer self, SpriteBatch spriteBatch);
    private delegate void ParticleDrawHook(ParticleDrawOrig orig, ParticleRenderer self, SpriteBatch spriteBatch);

    private static readonly object RepoRegistryLock = new();
    private static readonly List<WeakReference<CachedAssetRepository>> LiveRepositories = new();
    private static readonly List<IDisposable> AssetFactoryHooks = new();

    private static volatile bool _parallelTuningActive;
    private static volatile bool _assetCacheActive;
    private static ParallelBatch? _pooledBatch;

    /// <summary>
    /// Drop-in <see cref="AssetRepository"/> subclass with a lock-free read-through cache
    /// for already-<see cref="AssetState.Loaded"/> assets. Uses standard virtual generic dispatch
    /// so every <c>Request&lt;T&gt;</c> instantiation (<c>Texture2D</c>, <c>Effect</c>,
    /// <c>SoundEffect</c>, fonts, custom mod assets) works safely on CoreCLR shared generics.
    /// </summary>
    internal sealed class CachedAssetRepository : AssetRepository
    {
        private readonly ConcurrentDictionary<string, IAsset> _loadedCache = new(StringComparer.Ordinal);
        private volatile bool _cacheEnabled;
        private int _reloading;

        public CachedAssetRepository(AssetReaderCollection? readers, IEnumerable<IContentSource>? sources = null)
            : base(readers, sources)
        {
        }

        internal bool CacheEnabled
        {
            get => _cacheEnabled;
            set
            {
                if (!value)
                {
                    _cacheEnabled = false;
                    _loadedCache.Clear();
                }
                else
                {
                    _cacheEnabled = true;
                }
            }
        }

        internal int CachedEntryCount => _loadedCache.Count;

        internal long CacheHits;

        internal void ClearCache() => _loadedCache.Clear();

        public override Asset<T> Request<T>(string assetName, AssetRequestMode mode = AssetRequestMode.AsyncLoad)
        {
            if (_cacheEnabled &&
                Volatile.Read(ref _reloading) == 0 &&
                !IsDisposed &&
                !string.IsNullOrEmpty(assetName) &&
                _loadedCache.TryGetValue(assetName, out IAsset? cached) &&
                cached is Asset<T> typed &&
                typed.State == AssetState.Loaded &&
                !typed.IsDisposed)
            {
                CacheHits++;
                return typed;
            }

            Asset<T> asset = base.Request<T>(assetName, mode);
            if (_cacheEnabled &&
                Volatile.Read(ref _reloading) == 0 &&
                !IsDisposed &&
                !string.IsNullOrEmpty(assetName) &&
                asset.State == AssetState.Loaded &&
                !asset.IsDisposed &&
                (_loadedCache.Count < MaxCachedAssetsPerRepo || _loadedCache.ContainsKey(assetName)))
            {
                _loadedCache[assetName] = asset;
            }

            return asset;
        }

        public override void SetSources(IEnumerable<IContentSource> sources, AssetRequestMode mode = AssetRequestMode.ImmediateLoad)
        {
            Interlocked.Increment(ref _reloading);
            _loadedCache.Clear();
            try
            {
                base.SetSources(sources, mode);
            }
            finally
            {
                _loadedCache.Clear();
                Interlocked.Decrement(ref _reloading);
            }
        }

        protected override void Dispose(bool disposing)
        {
            _cacheEnabled = false;
            _loadedCache.Clear();
            base.Dispose(disposing);
        }
    }

    private sealed class ParallelBatch
    {
        private readonly SliceWorkItem[] _slices;
        private readonly ManualResetEventSlim _waitHandle = new(initialState: false, spinCount: 20);
        private int _remaining;
        private int _done;
        private ExceptionDispatchInfo? _workerException;

        public ParallelBatch(int maxWorkerSlices)
        {
            _slices = new SliceWorkItem[maxWorkerSlices];
            for (int i = 0; i < maxWorkerSlices; i++)
            {
                _slices[i] = new SliceWorkItem(this);
            }
        }

        public void Reset(int queuedCount)
        {
            _workerException = null;
            _remaining = queuedCount;
            Volatile.Write(ref _done, 0);
            _waitHandle.Reset();
        }

        public void QueueSlice(int slot, ParallelForAction callback, int start, int end, object? context)
        {
            SliceWorkItem slice = _slices[slot];
            slice.Prepare(callback, start, end, context);
            ThreadPool.UnsafeQueueUserWorkItem(slice, preferLocal: false);
        }

        public bool WaitForWorkers(int timeoutMs)
        {
            if (Volatile.Read(ref _done) != 0)
            {
                return true;
            }

            if (!_waitHandle.Wait(timeoutMs))
            {
                return false;
            }

            // Ensure the final worker has completed Set() and written _done before reuse.
            var spin = new SpinWait();
            while (Volatile.Read(ref _done) == 0)
            {
                spin.SpinOnce();
            }

            return true;
        }

        public int RemainingCount => Volatile.Read(ref _remaining);

        public ExceptionDispatchInfo? TakeWorkerException()
        {
            ExceptionDispatchInfo? captured = _workerException;
            _workerException = null;
            return captured;
        }

        public void ClearSliceReferences(int queuedCount)
        {
            for (int i = 0; i < queuedCount; i++)
            {
                _slices[i].Clear();
            }
        }

        private void OnSliceCompleted(ExceptionDispatchInfo? exception)
        {
            if (exception is not null)
            {
                Interlocked.CompareExchange(ref _workerException, exception, null);
            }

            if (Interlocked.Decrement(ref _remaining) == 0)
            {
                _waitHandle.Set();
                Volatile.Write(ref _done, 1);
            }
        }

        private sealed class SliceWorkItem : IThreadPoolWorkItem
        {
            private readonly ParallelBatch _owner;
            private ParallelForAction? _callback;
            private int _start;
            private int _end;
            private object? _context;

            public SliceWorkItem(ParallelBatch owner)
            {
                _owner = owner;
            }

            public void Prepare(ParallelForAction callback, int start, int end, object? context)
            {
                _callback = callback;
                _start = start;
                _end = end;
                _context = context;
            }

            public void Clear()
            {
                _callback = null;
                _context = null;
            }

            public void Execute()
            {
                ExceptionDispatchInfo? caught = null;
                try
                {
                    if (_start != _end)
                    {
                        _callback!(_start, _end, _context!);
                    }
                }
                catch (Exception ex)
                {
                    caught = ExceptionDispatchInfo.Capture(ex);
                }
                finally
                {
                    _owner.OnSliceCompleted(caught);
                }
            }
        }
    }

    /// <summary>
    /// Installs or removes the <see cref="CachedAssetRepository"/> factory ILHooks ahead of
    /// <see cref="AssetInitializer.CreateAssetServices"/> and <see cref="Mod.PrepareAssets"/>.
    /// Does nothing when <see cref="PerfConfig.AssetLookupCache"/> is disabled.
    /// </summary>
    internal static void SyncAssetRepositoryHooks(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (!config.AssetLookupCache)
        {
            ShutdownAssetRepositoryHooks();
            return;
        }

        lock (RepoRegistryLock)
        {
            _assetCacheActive = true;
            SetLiveRepositoriesCacheEnabledLocked(true);

            if (AssetFactoryHooks.Count > 0)
            {
                return;
            }

            var factoryOrder = new DetourConfig("app.com.tmlpocket.perf.assetcache.factory", priority: 920);
            int installed = 0;

            TryAddAssetFactoryHook(
                "AssetLookupCache.CreateAssetServices",
                PerfPatchManager.Method(typeof(AssetInitializer), nameof(AssetInitializer.CreateAssetServices), typeof(GameServiceContainer)),
                factoryOrder,
                ref installed);

            TryAddAssetFactoryHook(
                "AssetLookupCache.ModPrepareAssets",
                PerfPatchManager.Method(typeof(Mod), "PrepareAssets"),
                factoryOrder,
                ref installed);

            TryAddAssetFactoryHook(
                "AssetLookupCache.ModLoaderPrepareAssets",
                PerfPatchManager.Method(typeof(ModLoader), "PrepareAssets"),
                factoryOrder,
                ref installed);

            Console.WriteLine($"[MobilePerfAssetCache] Factory hooks ready (installed={installed}/3).");
        }
    }

    internal static void ShutdownAssetRepositoryHooks()
    {
        List<IDisposable> toDispose;
        lock (RepoRegistryLock)
        {
            _assetCacheActive = false;
            SetLiveRepositoriesCacheEnabledLocked(false);

            if (AssetFactoryHooks.Count == 0)
            {
                return;
            }

            toDispose = new List<IDisposable>(AssetFactoryHooks);
            AssetFactoryHooks.Clear();
        }

        for (int i = toDispose.Count - 1; i >= 0; i--)
        {
            toDispose[i].Dispose();
        }
    }

    internal static void InvalidateAllAssetCaches(bool keepEnabled = false)
    {
        lock (RepoRegistryLock)
        {
            _assetCacheActive = keepEnabled;
            for (int i = LiveRepositories.Count - 1; i >= 0; i--)
            {
                if (!LiveRepositories[i].TryGetTarget(out CachedAssetRepository? repo))
                {
                    LiveRepositories.RemoveAt(i);
                    continue;
                }

                if (keepEnabled)
                {
                    repo.ClearCache();
                    repo.CacheEnabled = true;
                }
                else
                {
                    repo.CacheEnabled = false;
                }
            }
        }
    }

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        bool needParallel = config.BigLittleParallelTuning;
        bool needAssetCache = config.AssetLookupCache;
        bool needVisualCull = config.OffscreenVisualDrawCulling;

        if (!needParallel && !needAssetCache && !needVisualCull)
        {
            _parallelTuningActive = false;
            InvalidateAllAssetCaches(keepEnabled: false);
            return created;
        }

        try
        {
            var hookOrder = new DetourConfig("app.com.tmlpocket.perf.parallellock", priority: 900);
            int visualHooks = 0;

            if (needParallel)
            {
                _parallelTuningActive = true;
                created.Add(new Hook(
                    PerfPatchManager.Method(
                        typeof(FastParallel),
                        nameof(FastParallel.For),
                        typeof(int), typeof(int), typeof(ParallelForAction), typeof(object)),
                    (FastParallelForHook)OnFastParallelFor,
                    hookOrder));
            }
            else
            {
                _parallelTuningActive = false;
            }

            if (needAssetCache)
            {
                SyncAssetRepositoryHooks(config);
            }
            else
            {
                InvalidateAllAssetCaches(keepEnabled: false);
            }

            if (needVisualCull)
            {
                GuardedHookResult drawProjResult = IlConflictGuard.TryInstallILHook(
                    "VisualDrawCull.DrawProj",
                    PerfPatchManager.Method(typeof(Main), nameof(Main.DrawProj), typeof(int)),
                    TryApplyDrawProjCull,
                    config: hookOrder);
                if (drawProjResult.Hook is not null)
                {
                    created.Add(drawProjResult.Hook);
                    visualHooks++;
                }

                GuardedHookResult drawDustResult = IlConflictGuard.TryInstallILHook(
                    "VisualDrawCull.DrawDust",
                    PerfPatchManager.Method(typeof(Main), "DrawDust"),
                    TryApplyDrawDustCull,
                    config: hookOrder);
                if (drawDustResult.Hook is not null)
                {
                    created.Add(drawDustResult.Hook);
                    visualHooks++;
                }

                if (!config.OffscreenGoreCulling)
                {
                    GuardedHookResult drawGoreResult = IlConflictGuard.TryInstallILHook(
                        "VisualDrawCull.DrawGore",
                        PerfPatchManager.Method(typeof(Main), "DrawGore"),
                        TryApplyDrawGoreVisualCull,
                        config: hookOrder);
                    if (drawGoreResult.Hook is not null)
                    {
                        created.Add(drawGoreResult.Hook);
                        visualHooks++;
                    }

                    GuardedHookResult drawGoreBehindResult = IlConflictGuard.TryInstallILHook(
                        "VisualDrawCull.DrawGoreBehind",
                        PerfPatchManager.Method(typeof(Main), "DrawGoreBehind"),
                        TryApplyDrawGoreVisualCull,
                        config: hookOrder);
                    if (drawGoreBehindResult.Hook is not null)
                    {
                        created.Add(drawGoreBehindResult.Hook);
                        visualHooks++;
                    }
                }

                if (!config.OffscreenDustCulling)
                {
                    created.Add(new Hook(
                        PerfPatchManager.Method(typeof(ParticleRenderer), nameof(ParticleRenderer.Draw), typeof(SpriteBatch)),
                        (ParticleDrawHook)OnParticleRendererDrawVisualCull,
                        hookOrder));
                    visualHooks++;
                }
            }

            created.Add(new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfParallelLock] Active: parallelTune={(needParallel ? "on" : "off")} " +
                $"(maxWorkers={ComputeTunedWorkerCount(203, Environment.ProcessorCount, false)}), " +
                $"assetCache={(needAssetCache ? "on" : "off")}, " +
                $"visualDrawCull={(needVisualCull ? $"on(hooks={visualHooks},margin={OffscreenVisualDrawMargin}px)" : "off")}.");
            return created;
        }
        catch
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }

            ResetModLifecycleState();
            throw;
        }
    }

    internal static void For(int fromInclusive, int toExclusive, ParallelForAction callback, object? context = null)
    {
        if (_parallelTuningActive)
        {
            ExecuteTunedParallelFor(fromInclusive, toExclusive, callback, context);
            return;
        }

        FastParallel.For(fromInclusive, toExclusive, callback, context);
    }

    internal static int ComputeTunedWorkerCount(int range, int processorCount, bool forceOnCallingThread)
    {
        if (forceOnCallingThread || range <= 0 || processorCount <= 2)
        {
            return 1;
        }

        int maxByCores = processorCount >= 6
            ? MaxBigLittleWorkers
            : processorCount >= 4 ? 2 : 1;

        int maxByWork = range / MinItemsPerWorker;
        if (maxByWork <= 1)
        {
            return 1;
        }

        return Math.Min(maxByCores, Math.Min(maxByWork, range));
    }

    internal static void ExecuteTunedParallelFor(
        int fromInclusive,
        int toExclusive,
        ParallelForAction callback,
        object? context = null,
        int? processorCountOverride = null)
    {
        int range = toExclusive - fromInclusive;
        if (range <= 0)
        {
            return;
        }

        int processorCount = processorCountOverride ?? Environment.ProcessorCount;
        int workerCount = ComputeTunedWorkerCount(range, processorCount, FastParallel.ForceTasksOnCallingThread);
        if (workerCount <= 1)
        {
            callback(fromInclusive, toExclusive, context!);
            return;
        }

        (long completedBefore, long pendingBefore) = (ThreadPool.CompletedWorkItemCount, ThreadPool.PendingWorkItemCount);
        int baseSize = range / workerCount;
        int remainder = range % workerCount;
        int queuedCount = workerCount - 1;

        ParallelBatch batch = Interlocked.Exchange(ref _pooledBatch, null) ?? new ParallelBatch(MaxBigLittleWorkers - 1);
        batch.Reset(queuedCount);

        int cursor = toExclusive;
        for (int s = workerCount - 1; s >= 1; s--)
        {
            int size = baseSize + (s < remainder ? 1 : 0);
            int start = cursor - size;
            int end = cursor;
            cursor = start;
            batch.QueueSlice(s - 1, callback, start, end, context);
        }

        ExceptionDispatchInfo? callerException = null;
        try
        {
            if (fromInclusive < cursor)
            {
                callback(fromInclusive, cursor, context!);
            }
        }
        catch (Exception ex)
        {
            callerException = ExceptionDispatchInfo.Capture(ex);
        }

        if (!batch.WaitForWorkers(DeadlockTimeoutMs))
        {
            // Abandon timed-out batch instead of pooling so late workers never corrupt future runs.
            (long completedAfter, long pendingAfter) = (ThreadPool.CompletedWorkItemCount, ThreadPool.PendingWorkItemCount);
            var deadlock = new Exception(
                $"Fatal Deadlock in FastParallelFor. Tasks Queued: {queuedCount}, Unfinished: {batch.RemainingCount}, Proc Count: {processorCount}\n\t" +
                $"ThreadPool Completed: {completedAfter} (+{completedAfter - completedBefore}), Pending: {pendingAfter} ({pendingAfter - pendingBefore:+0;-#})");
            deadlock.Data["dump"] = "normal";
            throw deadlock;
        }

        ExceptionDispatchInfo? workerException = batch.TakeWorkerException();
        batch.ClearSliceReferences(queuedCount);
        Interlocked.CompareExchange(ref _pooledBatch, batch, null);

        callerException?.Throw();
        workerException?.Throw();
    }

    internal static AssetRepository CreateCachedAssetRepository(
        AssetReaderCollection? readers,
        IEnumerable<IContentSource>? sources)
    {
        var repo = new CachedAssetRepository(readers, sources)
        {
            CacheEnabled = _assetCacheActive,
        };

        lock (RepoRegistryLock)
        {
            for (int i = LiveRepositories.Count - 1; i >= 0; i--)
            {
                if (!LiveRepositories[i].TryGetTarget(out _))
                {
                    LiveRepositories.RemoveAt(i);
                }
            }

            LiveRepositories.Add(new WeakReference<CachedAssetRepository>(repo));
        }

        return repo;
    }

    internal static bool TryApplyAssetRepositoryFactory(ILContext il)
    {
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.Before,
                i => i.OpCode == OpCodes.Newobj &&
                     i.Operand is MethodReference mr &&
                     mr.DeclaringType.FullName == typeof(AssetRepository).FullName &&
                     mr.Name == ".ctor" &&
                     mr.Parameters.Count == 2))
        {
            return false;
        }

        MethodInfo factory = PerfPatchManager.Method(
            typeof(ParallelAndLockPatch),
            nameof(CreateCachedAssetRepository),
            typeof(AssetReaderCollection),
            typeof(IEnumerable<IContentSource>));

        cursor.Next!.OpCode = OpCodes.Call;
        cursor.Next.Operand = il.Import(factory);
        return true;
    }

    internal static bool TryApplyDrawProjCull(ILContext il)
    {
        bool matched = IlConflictGuard.HasExpectedPattern(
            il,
            i => i.MatchLdsfld(typeof(ProjectileID.Sets), nameof(ProjectileID.Sets.DrawScreenCheckFluff)),
            i => i.MatchCall(typeof(Rectangle), nameof(Rectangle.Intersects)),
            i => i.MatchCall(typeof(Main), nameof(Main.DrawProjDirect)));
        if (!matched)
        {
            return false;
        }

        Instruction? lastInstruction = il.Instrs.Count > 0 ? il.Instrs[^1] : null;
        if (lastInstruction is null || lastInstruction.OpCode != OpCodes.Ret)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        ILLabel returnLabel = cursor.DefineLabel();
        returnLabel.Target = lastInstruction;

        cursor.Emit(OpCodes.Ldarg_1);
        cursor.Emit(OpCodes.Call, il.Import(PerfPatchManager.Method(typeof(ParallelAndLockPatch), nameof(ShouldDrawProjectile), typeof(int))));
        cursor.Emit(OpCodes.Brfalse, returnLabel);
        return true;
    }

    internal static bool TryApplyDrawDustCull(ILContext il)
    {
        int dustLocal = -1;
        ILLabel? continueLabel = null;

        bool matched = IlConflictGuard.HasExpectedPattern(
            il,
            i => i.MatchLdsfld(typeof(Main), nameof(Main.dust)),
            i => i.OpCode == OpCodes.Ldelem_Ref,
            i => i.MatchStloc(out dustLocal),
            i => i.MatchLdloc(dustLocal),
            i => i.MatchLdfld(typeof(Dust), nameof(Dust.active)),
            i => i.MatchBrfalse(out continueLabel));

        if (!matched || dustLocal < 0 || continueLabel is null)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.After,
                i => i.MatchLdloc(dustLocal),
                i => i.MatchLdfld(typeof(Dust), nameof(Dust.active)),
                i => i.MatchBrfalse(out _)))
        {
            return false;
        }

        cursor.MoveAfterLabels();
        cursor.Emit(OpCodes.Ldloc, dustLocal);
        cursor.Emit(OpCodes.Call, il.Import(PerfPatchManager.Method(typeof(ParallelAndLockPatch), nameof(ShouldDrawDust), typeof(Dust))));
        cursor.Emit(OpCodes.Brfalse, continueLabel);
        return true;
    }

    internal static bool TryApplyDrawGoreVisualCull(ILContext il)
    {
        int indexLocal = -1;
        ILLabel? continueLabel = null;

        bool matched = IlConflictGuard.HasExpectedPattern(
            il,
            i => i.MatchLdsfld(typeof(Main), nameof(Main.gore)),
            i => i.MatchLdloc(out indexLocal),
            i => i.OpCode == OpCodes.Ldelem_Ref,
            i => i.MatchLdfld(typeof(Gore), nameof(Gore.active)),
            i => i.MatchBrfalse(out continueLabel),
            i => i.MatchLdsfld(typeof(Main), nameof(Main.gore)),
            i => i.MatchLdloc(indexLocal),
            i => i.OpCode == OpCodes.Ldelem_Ref,
            i => i.MatchLdfld(typeof(Gore), nameof(Gore.type)),
            i => i.MatchLdcI4(0),
            i => i.MatchBle(out _));

        if (!matched || indexLocal < 0 || continueLabel is null)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.After,
                i => i.MatchLdfld(typeof(Gore), nameof(Gore.type)),
                i => i.MatchLdcI4(0),
                i => i.MatchBle(out _)))
        {
            return false;
        }

        cursor.MoveAfterLabels();
        cursor.Emit(OpCodes.Ldloc, indexLocal);
        cursor.Emit(OpCodes.Call, il.Import(PerfPatchManager.Method(typeof(ParallelAndLockPatch), nameof(ShouldDrawGoreVisual), typeof(int))));
        cursor.Emit(OpCodes.Brfalse, continueLabel);
        return true;
    }

    internal static bool IsProtectedExtendedVisualProjectile(
        Projectile proj,
        int vanillaFluff,
        int trailCacheLength,
        bool isOwnerHeldProj)
    {
        if (vanillaFluff > DefaultVanillaProjFluff || trailCacheLength > 0 || isOwnerHeldProj)
        {
            return true;
        }

        if (proj.minion || proj.sentry || proj.bobber)
        {
            return true;
        }

        if (proj.scale >= 2f || proj.width >= 96 || proj.height >= 96)
        {
            return true;
        }

        // Protect grapples, harpoons, flails, spears, drills, bobbers, held projectiles, prism beams, and yoyos.
        if (proj.aiStyle is 7 or 13 or 15 or 19 or 20 or 61 or 75 or 84 or 99)
        {
            return true;
        }

        Vector2[]? oldPos = proj.oldPos;
        if (oldPos is { Length: > 0 } && oldPos[0] != Vector2.Zero)
        {
            return true;
        }

        return false;
    }

    internal static int ComputeEffectiveProjectileDrawMargin(
        Projectile proj,
        int vanillaFluff,
        int trailCacheLength,
        bool isOwnerHeldProj)
    {
        if (IsProtectedExtendedVisualProjectile(proj, vanillaFluff, trailCacheLength, isOwnerHeldProj))
        {
            return Math.Max(vanillaFluff, DefaultVanillaProjFluff);
        }

        return Math.Min(Math.Max(vanillaFluff, 0), OffscreenVisualDrawMargin);
    }

    internal static bool ShouldDrawProjectile(int index)
    {
        Projectile[]? projectiles = Main.projectile;
        if (projectiles is null || (uint)index >= (uint)projectiles.Length)
        {
            return true;
        }

        Projectile? proj = projectiles[index];
        if (proj is null || !proj.active)
        {
            return false;
        }

        if (!ParticleBudgetPatch.TryGetViewport(out float vLeft, out float vTop, out float vWidth, out float vHeight))
        {
            return true;
        }

        int type = proj.type;
        int[]? fluffSet = ProjectileID.Sets.DrawScreenCheckFluff;
        int vanillaFluff = fluffSet is not null && (uint)type < (uint)fluffSet.Length
            ? fluffSet[type]
            : DefaultVanillaProjFluff;

        int[]? trailSet = ProjectileID.Sets.TrailCacheLength;
        int trailCacheLength = trailSet is not null && (uint)type < (uint)trailSet.Length
            ? trailSet[type]
            : 0;

        bool isOwnerHeld = false;
        Player[]? players = Main.player;
        if (players is not null && (uint)proj.owner < (uint)players.Length)
        {
            Player? owner = players[proj.owner];
            isOwnerHeld = owner is not null && owner.heldProj == proj.whoAmI;
        }

        int margin = ComputeEffectiveProjectileDrawMargin(proj, vanillaFluff, trailCacheLength, isOwnerHeld);
        return ParticleBudgetPatch.IsRectWithinPaddedBounds(
            proj.position.X,
            proj.position.Y,
            proj.width,
            proj.height,
            vLeft,
            vTop,
            vWidth,
            vHeight,
            margin);
    }

    internal static bool ShouldDrawDust(Dust? dust)
    {
        if (dust is null || !dust.active)
        {
            return false;
        }

        if (!ParticleBudgetPatch.TryGetViewport(out float vLeft, out float vTop, out float vWidth, out float vHeight))
        {
            return true;
        }

        int type = dust.type;
        float margin = (type >= 130 && type <= 134) ||
            (type >= 219 && type <= 223) ||
            type == 226 ||
            type == 278
            ? SpecialDustDrawMargin
            : OffscreenVisualDrawMargin;

        return ParticleBudgetPatch.IsPointWithinPaddedBounds(dust.position, vLeft, vTop, vWidth, vHeight, margin);
    }

    private static bool ShouldDrawGoreVisual(int index)
    {
        Gore[]? gores = Main.gore;
        if (gores is null || (uint)index >= (uint)gores.Length)
        {
            return true;
        }

        Gore? gore = gores[index];
        if (gore is null || !gore.active)
        {
            return false;
        }

        if (!ParticleBudgetPatch.TryGetViewport(out float vLeft, out float vTop, out float vWidth, out float vHeight))
        {
            return true;
        }

        return ParticleBudgetPatch.IsRectWithinPaddedBounds(
            gore.position.X,
            gore.position.Y,
            128,
            128,
            vLeft,
            vTop,
            vWidth,
            vHeight,
            OffscreenVisualDrawMargin);
    }

    private static void OnParticleRendererDrawVisualCull(ParticleDrawOrig orig, ParticleRenderer self, SpriteBatch spriteBatch)
    {
        if ((!ReferenceEquals(self, Main.ParticleSystem_World_BehindPlayers) &&
             !ReferenceEquals(self, Main.ParticleSystem_World_OverPlayers)) ||
            Main.gameMenu ||
            !ParticleBudgetPatch.TryGetViewport(out float vLeft, out float vTop, out float vWidth, out float vHeight))
        {
            orig(self, spriteBatch);
            return;
        }

        List<IParticle> particles = self.Particles;
        for (int i = 0; i < particles.Count; i++)
        {
            IParticle particle = particles[i];
            if (particle.ShouldBeRemovedFromRenderer)
            {
                continue;
            }

            if (particle is ABasicParticle basic &&
                !ParticleBudgetPatch.IsPointWithinPaddedBounds(
                    basic.LocalPosition,
                    vLeft,
                    vTop,
                    vWidth,
                    vHeight,
                    OffscreenVisualDrawMargin))
            {
                continue;
            }

            particle.Draw(ref self.Settings, spriteBatch);
        }
    }

    private static void OnFastParallelFor(
        FastParallelForOrig orig,
        int fromInclusive,
        int toExclusive,
        ParallelForAction callback,
        object? context)
    {
        if (!_parallelTuningActive)
        {
            orig(fromInclusive, toExclusive, callback, context);
            return;
        }

        ExecuteTunedParallelFor(fromInclusive, toExclusive, callback, context);
    }

    private static void TryAddAssetFactoryHook(
        string patchName,
        MethodInfo target,
        DetourConfig config,
        ref int installed)
    {
        GuardedHookResult result = IlConflictGuard.TryInstallILHook(
            patchName,
            target,
            TryApplyAssetRepositoryFactory,
            config: config);
        if (result.Hook is not null)
        {
            AssetFactoryHooks.Add(result.Hook);
            installed++;
        }
    }

    private static void SetLiveRepositoriesCacheEnabledLocked(bool enabled)
    {
        for (int i = LiveRepositories.Count - 1; i >= 0; i--)
        {
            if (!LiveRepositories[i].TryGetTarget(out CachedAssetRepository? repo))
            {
                LiveRepositories.RemoveAt(i);
                continue;
            }

            repo.CacheEnabled = enabled;
        }
    }

    private static void ResetModLifecycleState()
    {
        _parallelTuningActive = false;
        InvalidateAllAssetCaches(keepEnabled: false);
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetModLifecycleState();
    }
}
