using System.Collections;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance;

internal static partial class CalamityPerfPatch
{
    // =========================================================================
    // 2. GeneralParticleHandler: shader bugfix, Rasterizer isolation, O(N) Update
    // =========================================================================

    private static int InstallGeneralParticleHandler(
        Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            Type? handlerType = asm.GetType("CalamityMod.Particles.GeneralParticleHandler");
            Type? particleType = asm.GetType("CalamityMod.Particles.Particle");
            Type? drawLayerType = asm.GetType("CalamityMod.Enums.GeneralDrawLayer");
            Type? pixelMgrType = asm.GetType("CalamityMod.Systems.Graphic.PixelationSystem.PixelationManager");
            if (handlerType is null || particleType is null || drawLayerType is null)
            {
                return 0;
            }

            FieldInfo? activeF = handlerType.GetField("activeParticles", AnyFlags);
            FieldInfo? killF = handlerType.GetField("particlesToKill", AnyFlags);
            FieldInfo? spawnF = handlerType.GetField("particlesToSpawnNextFrame", AnyFlags);
            FieldInfo? spawnPixF = handlerType.GetField("particlesToSpawnNextFrame_Pixelated", AnyFlags);
            FieldInfo? drawF = handlerType.GetField("particlesToDraw", AnyFlags);
            FieldInfo? drawPixF = handlerType.GetField("particlesToDraw_Pixelated", AnyFlags);
            FieldInfo? drawShaderF = handlerType.GetField("particlesToDraw_CustomShader", AnyFlags);
            MethodInfo? drawInstM = handlerType.GetMethod("DrawParticleInstance", AnyFlags, null, new[] { particleType }, null);
            MethodInfo? prepShaderM = particleType.GetMethod("PrepareCustomShader", AnyFlags, null, new[] { typeof(Effect) }, null);
            FieldInfo? drawLayerF = particleType.GetField("DrawLayer", AnyFlags);

            if (activeF is null || killF is null || spawnF is null || spawnPixF is null ||
                drawF is null || drawPixF is null || drawShaderF is null ||
                drawInstM is null || prepShaderM is null || drawLayerF is null)
            {
                return 0;
            }

            _getActiveParticles = CompileStaticRefGetter<IList>(activeF);
            _getParticlesToKill = CompileStaticRefGetter<IList>(killF);
            _getSpawnNextFrame = CompileStaticRefGetter<IDictionary>(spawnF);
            _getSpawnNextFramePixelated = CompileStaticRefGetter<IDictionary>(spawnPixF);
            _getParticlesToDraw = CompileStaticRefGetter<IDictionary>(drawF);
            _getParticlesToDrawPixelated = CompileStaticRefGetter<IDictionary>(drawPixF);
            _getParticlesToDrawCustomShader = CompileStaticRefGetter<IDictionary>(drawShaderF);
            _drawParticleInstance = CompileStaticObjectAction(drawInstM, particleType);
            _prepareCustomShader = CompileInstanceObjectArgAction(particleType, prepShaderM, typeof(Effect));
            _getParticleDrawLayer = CompileInstanceIntFieldGetter(particleType, drawLayerF);

            // 2a. DrawParticleCollection (ILHook replacement: avoids enum boxing + isolates RasterizerState + skips empty layers)
            MethodInfo? drawCollectionM = handlerType.GetMethod("DrawParticleCollection", AnyFlags);
            MethodInfo? addPixelatedM = pixelMgrType?.GetMethod(
                "AddPixelatedDrawer",
                AnyFlags,
                null,
                new[] { typeof(Action<Matrix>), drawLayerType, typeof(BlendState) },
                null);
            if (drawCollectionM is not null && addPixelatedM is not null)
            {
                _addPixelatedDrawer = CompileAddPixelatedDrawer(addPixelatedM, drawLayerType);
                MethodInfo replacement = typeof(CalamityPerfPatch).GetMethod(
                    nameof(DrawParticleCollectionFast), BindingFlags.Static | BindingFlags.NonPublic)!;
                GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                    "Calamity.GeneralParticleHandler.DrawParticleCollectionFast",
                    drawCollectionM,
                    il =>
                    {
                        if (il.Instrs.Count == 0)
                        {
                            return false;
                        }

                        var c = new ILCursor(il);
                        c.Emit(CecilOpCodes.Ldarg_0);
                        c.Emit(CecilOpCodes.Ldarg_1);
                        c.Emit(CecilOpCodes.Ldarg_2);
                        c.Emit(CecilOpCodes.Call, il.Import(replacement));
                        c.Emit(CecilOpCodes.Ret);
                        return true;
                    },
                    config: order);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }

            // 2b. DrawParticlesWithShaders (fixes `if (Count == 0) return;` VFX bug + skips empty SpriteBatch passes)
            MethodInfo? drawShadersM = handlerType.GetMethod("DrawParticlesWithShaders", AnyFlags, null, new[] { drawLayerType }, null);
            if (drawShadersM is not null)
            {
                MethodInfo replacement = typeof(CalamityPerfPatch).GetMethod(
                    nameof(DrawParticlesWithShadersFast), BindingFlags.Static | BindingFlags.NonPublic)!;
                GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                    "Calamity.GeneralParticleHandler.DrawParticlesWithShadersFast",
                    drawShadersM,
                    il =>
                    {
                        if (il.Instrs.Count == 0)
                        {
                            return false;
                        }

                        var c = new ILCursor(il);
                        c.Emit(CecilOpCodes.Ldarg_0);
                        c.Emit(CecilOpCodes.Call, il.Import(replacement));
                        c.Emit(CecilOpCodes.Ret);
                        return true;
                    },
                    config: order);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }

            // 2c. Update (O(N) compaction instead of O(N^2) RemoveAll + particlesToKill.Contains + List.Remove)
            MethodInfo? updateM = handlerType.GetMethod("Update", AnyFlags, null, Type.EmptyTypes, null);
            Type nullableLayerType = typeof(Nullable<>).MakeGenericType(drawLayerType);
            MethodInfo? spawnM = handlerType.GetMethod(
                "SpawnParticle", AnyFlags, null, new[] { particleType, typeof(bool), nullableLayerType }, null);
            MethodInfo? stepDead = CompileStepAndCheckParticleDeadMethod(particleType);
            if (updateM is not null && spawnM is not null && stepDead is not null)
            {
                _spawnParticle = CompileSpawnParticle(spawnM, particleType, drawLayerType);
                _stepAndCheckParticleDead = (Func<object, bool>)stepDead.CreateDelegate(typeof(Func<object, bool>));
                created.Add(new Hook(updateM, (VoidStaticHook)OnParticleHandlerUpdate, order));
                count++;
            }

            // 2d. Synchronize OnWorldUnload (runs on a TP worker during Save & Exit) with main-thread particle draws/updates.
            MethodInfo? worldUnloadM = handlerType.GetMethod("OnWorldUnload", AnyFlags, null, Type.EmptyTypes, null);
            if (worldUnloadM is not null)
            {
                created.Add(new Hook(worldUnloadM, (VoidInstanceHook)OnParticleHandlerWorldUnload, order));
                count++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfCalamity] particles skipped: {ex.Message}");
        }

        return count;
    }

    private static void OnParticleHandlerWorldUnload(Action<object> orig, object self)
    {
        lock (ParticleSyncLock)
        {
            orig(self);
        }
    }

    internal static void RunWithParticleSyncLock(Action action)
    {
        lock (ParticleSyncLock)
        {
            action();
        }
    }

    internal static bool TrySnapshotBlendLists(IDictionary drawCollection, List<(BlendState Blend, IList List)> dst)
    {
        dst.Clear();
        lock (ParticleSyncLock)
        {
            if (drawCollection.Count == 0)
            {
                return false;
            }

            try
            {
                Action<IDictionary, List<(BlendState Blend, IList List)>>? typed = GetTypedBlendSnapshotter(drawCollection.GetType());
                if (typed is not null)
                {
                    typed(drawCollection, dst);
                }
                else
                {
                    IDictionaryEnumerator enumerator = drawCollection.GetEnumerator();
                    while (enumerator.MoveNext())
                    {
                        if (enumerator.Key is BlendState blend && enumerator.Value is IList list && list.Count > 0)
                        {
                            dst.Add((blend, list));
                        }
                    }
                }
            }
            catch (InvalidOperationException)
            {
                // Concurrent Clear() on a background thread (e.g. world unload) invalidated the enumerator.
                dst.Clear();
                return false;
            }
        }

        return dst.Count > 0;
    }

    internal static bool TrySnapshotShaderLists(IDictionary shaderMap, List<(Effect Effect, BlendState Blend, IList List)> dst)
    {
        dst.Clear();
        lock (ParticleSyncLock)
        {
            if (shaderMap.Count == 0)
            {
                return false;
            }

            try
            {
                Action<IDictionary, List<(Effect Effect, BlendState Blend, IList List)>>? typed = GetTypedShaderSnapshotter(shaderMap.GetType());
                if (typed is not null)
                {
                    typed(shaderMap, dst);
                }
                else
                {
                    IDictionaryEnumerator shaderEnum = shaderMap.GetEnumerator();
                    while (shaderEnum.MoveNext())
                    {
                        if (shaderEnum.Key is not Effect effect || shaderEnum.Value is not IDictionary blendMap || blendMap.Count == 0)
                        {
                            continue;
                        }

                        IDictionaryEnumerator blendEnum = blendMap.GetEnumerator();
                        while (blendEnum.MoveNext())
                        {
                            if (blendEnum.Key is BlendState blend && blendEnum.Value is IList list && list.Count > 0)
                            {
                                dst.Add((effect, blend, list));
                            }
                        }
                    }
                }
            }
            catch (InvalidOperationException)
            {
                dst.Clear();
                return false;
            }
        }

        return dst.Count > 0;
    }

    private static Action<IDictionary, List<(BlendState Blend, IList List)>>? GetTypedBlendSnapshotter(Type dictType)
    {
        if (TypedBlendSnapshotters.TryGetValue(dictType, out var cached))
        {
            return cached;
        }

        Action<IDictionary, List<(BlendState Blend, IList List)>>? built = null;
        if (dictType.IsGenericType && dictType.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            Type[] args = dictType.GetGenericArguments();
            if (typeof(BlendState).IsAssignableFrom(args[0]) && typeof(IList).IsAssignableFrom(args[1]))
            {
                MethodInfo m = typeof(CalamityPerfPatch)
                    .GetMethod(nameof(SnapshotBlendDictTyped), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(args[0], args[1]);
                built = (Action<IDictionary, List<(BlendState Blend, IList List)>>)Delegate.CreateDelegate(
                    typeof(Action<IDictionary, List<(BlendState Blend, IList List)>>), m);
            }
        }

        TypedBlendSnapshotters[dictType] = built;
        return built;
    }

    private static void SnapshotBlendDictTyped<TKey, TValue>(IDictionary raw, List<(BlendState Blend, IList List)> dst)
        where TKey : BlendState
        where TValue : IList
    {
        var dict = (Dictionary<TKey, TValue>)raw;
        foreach (KeyValuePair<TKey, TValue> kv in dict)
        {
            if (kv.Key is not null && kv.Value is not null && kv.Value.Count > 0)
            {
                dst.Add((kv.Key, kv.Value));
            }
        }
    }

    private static Action<IDictionary, List<(Effect Effect, BlendState Blend, IList List)>>? GetTypedShaderSnapshotter(Type dictType)
    {
        if (TypedShaderSnapshotters.TryGetValue(dictType, out var cached))
        {
            return cached;
        }

        Action<IDictionary, List<(Effect Effect, BlendState Blend, IList List)>>? built = null;
        if (dictType.IsGenericType && dictType.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            Type[] outerArgs = dictType.GetGenericArguments();
            if (typeof(Effect).IsAssignableFrom(outerArgs[0]) &&
                outerArgs[1].IsGenericType &&
                outerArgs[1].GetGenericTypeDefinition() == typeof(Dictionary<,>))
            {
                Type[] innerArgs = outerArgs[1].GetGenericArguments();
                if (typeof(BlendState).IsAssignableFrom(innerArgs[0]) && typeof(IList).IsAssignableFrom(innerArgs[1]))
                {
                    MethodInfo m = typeof(CalamityPerfPatch)
                        .GetMethod(nameof(SnapshotShaderDictTyped), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(outerArgs[0], innerArgs[0], innerArgs[1]);
                    built = (Action<IDictionary, List<(Effect Effect, BlendState Blend, IList List)>>)Delegate.CreateDelegate(
                        typeof(Action<IDictionary, List<(Effect Effect, BlendState Blend, IList List)>>), m);
                }
            }
        }

        TypedShaderSnapshotters[dictType] = built;
        return built;
    }

    private static void SnapshotShaderDictTyped<TEffect, TBlend, TList>(IDictionary raw, List<(Effect Effect, BlendState Blend, IList List)> dst)
        where TEffect : Effect
        where TBlend : BlendState
        where TList : IList
    {
        var outer = (Dictionary<TEffect, Dictionary<TBlend, TList>>)raw;
        foreach (KeyValuePair<TEffect, Dictionary<TBlend, TList>> shaderKv in outer)
        {
            if (shaderKv.Key is null || shaderKv.Value is null || shaderKv.Value.Count == 0)
            {
                continue;
            }

            foreach (KeyValuePair<TBlend, TList> blendKv in shaderKv.Value)
            {
                if (blendKv.Key is not null && blendKv.Value is not null && blendKv.Value.Count > 0)
                {
                    dst.Add((shaderKv.Key, blendKv.Key, blendKv.Value));
                }
            }
        }
    }

    private static void DrawParticleCollectionFast(IDictionary? drawCollection, int drawLayer, bool pixelated)
    {
        if (drawCollection is null)
        {
            return;
        }

        Func<object, int>? getLayer = _getParticleDrawLayer;
        Action<object>? drawInst = _drawParticleInstance;
        if (getLayer is null || drawInst is null)
        {
            return;
        }

        bool usingSharedScratch = !_drawBlendScratchInUse;
        List<(BlendState Blend, IList List)> snapshot = usingSharedScratch ? DrawBlendScratch : new List<(BlendState, IList)>(4);
        if (usingSharedScratch)
        {
            _drawBlendScratchInUse = true;
        }

        try
        {
            if (!TrySnapshotBlendLists(drawCollection, snapshot))
            {
                return;
            }

            bool scissorPrepared = false;
            RasterizerState? isolatedRaster = null;

            for (int entryIdx = 0; entryIdx < snapshot.Count; entryIdx++)
            {
                (BlendState blend, IList list) = snapshot[entryIdx];
                int listCount = list.Count;
                int firstMatch = 0;
                object? firstParticle = null;
                for (int i = 0; i < listCount && i < list.Count; i++)
                {
                    object? p = list[i];
                    if (p is not null && getLayer(p) == drawLayer)
                    {
                        firstMatch = i;
                        firstParticle = p;
                        break;
                    }
                }

                if (firstParticle is null)
                {
                    continue;
                }

                if (pixelated)
                {
                    Action<Action<Matrix>, int, BlendState?>? addDrawer = _addPixelatedDrawer;
                    if (addDrawer is null)
                    {
                        continue;
                    }

                    IList capturedList = list;
                    int capturedLayer = drawLayer;
                    addDrawer(_ =>
                    {
                        int n = capturedList.Count;
                        for (int i = 0; i < n && i < capturedList.Count; i++)
                        {
                            object? p = capturedList[i];
                            if (p is not null && getLayer(p) == capturedLayer)
                            {
                                drawInst(p);
                            }
                        }
                    }, drawLayer, blend);
                    continue;
                }

                if (!scissorPrepared)
                {
                    scissorPrepared = true;
                    isolatedRaster = Main.Rasterizer.CullMode == CullMode.CullClockwiseFace
                        ? IsolatedCullClockwiseScreen
                        : IsolatedCullCounterClockwiseScreen;
                    Main.graphics.GraphicsDevice.ScissorRectangle = Main.graphics.GraphicsDevice.Viewport.Bounds;
                }

                Main.spriteBatch.Begin(
                    SpriteSortMode.Deferred,
                    blend,
                    SamplerState.LinearClamp,
                    DepthStencilState.None,
                    isolatedRaster,
                    null,
                    Main.GameViewMatrix.TransformationMatrix);
                try
                {
                    // Reuse the search only for this batch. A deferred pixelated drawer must rescan.
                    if (firstMatch > 0 && (list.Count != listCount || !ReferenceEquals(list[firstMatch], firstParticle)))
                    {
                        firstMatch = 0;
                    }
                    for (int i = firstMatch; i < listCount && i < list.Count; i++)
                    {
                        object? p = list[i];
                        if (p is not null && getLayer(p) == drawLayer)
                        {
                            drawInst(p);
                        }
                    }
                }
                finally
                {
                    Main.spriteBatch.End();
                }
            }
        }
        finally
        {
            snapshot.Clear();
            if (usingSharedScratch)
            {
                _drawBlendScratchInUse = false;
            }
        }
    }

    private static void DrawParticlesWithShadersFast(int drawLayer)
    {
        IDictionary? shaderMap = _getParticlesToDrawCustomShader?.Invoke();
        if (shaderMap is null)
        {
            return;
        }

        Func<object, int>? getLayer = _getParticleDrawLayer;
        Action<object, Effect>? prepShader = _prepareCustomShader;
        Action<object>? drawInst = _drawParticleInstance;
        if (getLayer is null || prepShader is null || drawInst is null)
        {
            return;
        }

        bool usingSharedScratch = !_drawShaderScratchInUse;
        List<(Effect Effect, BlendState Blend, IList List)> snapshot = usingSharedScratch ? DrawShaderScratch : new List<(Effect, BlendState, IList)>(8);
        if (usingSharedScratch)
        {
            _drawShaderScratchInUse = true;
        }

        try
        {
            if (!TrySnapshotShaderLists(shaderMap, snapshot))
            {
                return;
            }

            for (int entryIdx = 0; entryIdx < snapshot.Count; entryIdx++)
            {
                (Effect effect, BlendState blend, IList list) = snapshot[entryIdx];
                int listCount = list.Count;
                int firstMatch = -1;
                for (int i = 0; i < listCount && i < list.Count; i++)
                {
                    object? p = list[i];
                    if (p is not null && getLayer(p) == drawLayer)
                    {
                        firstMatch = i;
                        break;
                    }
                }

                if (firstMatch < 0)
                {
                    continue;
                }

                Main.spriteBatch.Begin(
                    SpriteSortMode.Immediate,
                    blend,
                    SamplerState.LinearClamp,
                    DepthStencilState.None,
                    RasterizerState.CullNone,
                    effect,
                    Main.GameViewMatrix.TransformationMatrix);
                try
                {
                    for (int i = firstMatch; i < listCount && i < list.Count; i++)
                    {
                        object? p = list[i];
                        if (p is not null && getLayer(p) == drawLayer)
                        {
                            prepShader(p, effect);
                            drawInst(p);
                        }
                    }
                }
                finally
                {
                    Main.spriteBatch.End();
                }
            }
        }
        finally
        {
            snapshot.Clear();
            if (usingSharedScratch)
            {
                _drawShaderScratchInUse = false;
            }
        }
    }

    private static void OnParticleHandlerUpdate(Action orig)
    {
        if (Main.dedServ)
        {
            return;
        }

        lock (ParticleSyncLock)
        {
            IList? active = _getActiveParticles?.Invoke();
            IList? toKill = _getParticlesToKill?.Invoke();
            Action<object, bool, int>? spawn = _spawnParticle;
            Func<object, bool>? stepDead = _stepAndCheckParticleDead;
            if (active is null || toKill is null || spawn is null || stepDead is null)
            {
                orig();
                return;
            }

            DrainSpawnQueue(_getSpawnNextFrame?.Invoke(), pixelated: false, spawn);
            DrainSpawnQueue(_getSpawnNextFramePixelated?.Invoke(), pixelated: true, spawn);

            int count = active.Count;
            if (count == 0)
            {
                if (toKill.Count > 0)
                {
                    toKill.Clear();
                }

                return;
            }

            // Note: particle.Update() may enqueue into particlesToKill, so collect kill set after update loop.
            bool anyDeadByLifetime = false;
            DeadParticlesSet.Clear();
            try
            {
                for (int i = 0; i < count && i < active.Count; i++)
                {
                    object? p = active[i];
                    if (p is null)
                    {
                        anyDeadByLifetime = true;
                        continue;
                    }

                    if (stepDead(p))
                    {
                        DeadParticlesSet.Add(p);
                        anyDeadByLifetime = true;
                    }
                }

                int killCount = toKill.Count;
                bool hasKills = killCount > 0;
                if (hasKills)
                {
                    for (int i = 0; i < killCount && i < toKill.Count; i++)
                    {
                        object? kp = toKill[i];
                        if (kp is not null)
                        {
                            DeadParticlesSet.Add(kp);
                        }
                    }
                }

                if (anyDeadByLifetime || hasKills)
                {
                    // O(N) compaction of activeParticles (may have grown if Update spawned particles).
                    int totalNow = active.Count;
                    int write = 0;
                    for (int i = 0; i < totalNow; i++)
                    {
                        object? p = active[i];
                        if (p is null || DeadParticlesSet.Contains(p))
                        {
                            continue;
                        }

                        if (write != i)
                        {
                            active[write] = p;
                        }

                        write++;
                    }

                    for (int i = totalNow - 1; i >= write; i--)
                    {
                        active.RemoveAt(i);
                    }

                    if (DeadParticlesSet.Count > 0)
                    {
                        CompactBlendDict(_getParticlesToDraw?.Invoke(), DeadParticlesSet);
                        CompactBlendDict(_getParticlesToDrawPixelated?.Invoke(), DeadParticlesSet);
                        IDictionary? shaderDict = _getParticlesToDrawCustomShader?.Invoke();
                        if (shaderDict is not null && shaderDict.Count > 0)
                        {
                            CompactShaderDict(shaderDict, DeadParticlesSet);
                        }
                    }
                }
            }
            finally
            {
                DeadParticlesSet.Clear();
            }

            if (toKill.Count > 0)
            {
                toKill.Clear();
            }
        }
    }

    private static void DrainSpawnQueue(IDictionary? queueDict, bool pixelated, Action<object, bool, int> spawn)
    {
        if (queueDict is null || queueDict.Count == 0)
        {
            return;
        }

        IDictionaryEnumerator e = queueDict.GetEnumerator();
        while (e.MoveNext())
        {
            if (e.Value is not ICollection col || col.Count == 0)
            {
                continue;
            }

            int layerVal = Convert.ToInt32(e.Key);
            // Queue<Particle> does not implement non-generic Dequeue; copy to scratch then Clear.
            try
            {
                foreach (object? item in col)
                {
                    if (item is not null)
                    {
                        DeadCollectionCleanupScratch.Add(item);
                    }
                }

                Action<object>? clearQueue = GetOrCompileQueueClear(col.GetType());
                clearQueue?.Invoke(col);

                for (int i = 0; i < DeadCollectionCleanupScratch.Count; i++)
                {
                    spawn(DeadCollectionCleanupScratch[i], pixelated, layerVal);
                }
            }
            finally
            {
                DeadCollectionCleanupScratch.Clear();
            }
        }
    }

    private static void CompactShaderDict(IDictionary shaderDict, HashSet<object> deadSet)
    {
        Action<IDictionary, HashSet<object>>? typed = GetTypedShaderCompactor(shaderDict.GetType());
        if (typed is not null)
        {
            typed(shaderDict, deadSet);
            return;
        }

        IDictionaryEnumerator e = shaderDict.GetEnumerator();
        while (e.MoveNext())
        {
            CompactBlendDict(e.Value as IDictionary, deadSet);
        }
    }

    private static Action<IDictionary, HashSet<object>>? GetTypedShaderCompactor(Type dictType)
    {
        if (TypedShaderCompactors.TryGetValue(dictType, out var cached))
        {
            return cached;
        }

        Action<IDictionary, HashSet<object>>? built = null;
        if (dictType.IsGenericType && dictType.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            Type[] args = dictType.GetGenericArguments();
            if (typeof(IDictionary).IsAssignableFrom(args[1]))
            {
                MethodInfo m = typeof(CalamityPerfPatch)
                    .GetMethod(nameof(CompactShaderDictTyped), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(args[0], args[1]);
                built = (Action<IDictionary, HashSet<object>>)Delegate.CreateDelegate(
                    typeof(Action<IDictionary, HashSet<object>>), m);
            }
        }

        TypedShaderCompactors[dictType] = built;
        return built;
    }

    private static void CompactShaderDictTyped<TKey, TValue>(IDictionary raw, HashSet<object> deadSet)
        where TKey : notnull
        where TValue : IDictionary?
    {
        var dict = (Dictionary<TKey, TValue>)raw;
        foreach (KeyValuePair<TKey, TValue> kv in dict)
        {
            CompactBlendDict(kv.Value, deadSet);
        }
    }

    private static void CompactBlendDict(IDictionary? dict, HashSet<object> deadSet)
    {
        if (dict is null || dict.Count == 0)
        {
            return;
        }

        Action<IDictionary, HashSet<object>>? typed = GetTypedBlendCompactor(dict.GetType());
        if (typed is not null)
        {
            typed(dict, deadSet);
            return;
        }

        IDictionaryEnumerator e = dict.GetEnumerator();
        while (e.MoveNext())
        {
            CompactParticleList(e.Value as IList, deadSet);
        }
    }

    private static Action<IDictionary, HashSet<object>>? GetTypedBlendCompactor(Type dictType)
    {
        if (TypedBlendCompactors.TryGetValue(dictType, out var cached))
        {
            return cached;
        }

        Action<IDictionary, HashSet<object>>? built = null;
        if (dictType.IsGenericType && dictType.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            Type[] args = dictType.GetGenericArguments();
            if (typeof(IList).IsAssignableFrom(args[1]))
            {
                MethodInfo m = typeof(CalamityPerfPatch)
                    .GetMethod(nameof(CompactBlendDictTyped), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(args[0], args[1]);
                built = (Action<IDictionary, HashSet<object>>)Delegate.CreateDelegate(
                    typeof(Action<IDictionary, HashSet<object>>), m);
            }
        }

        TypedBlendCompactors[dictType] = built;
        return built;
    }

    private static void CompactBlendDictTyped<TKey, TValue>(IDictionary raw, HashSet<object> deadSet)
        where TKey : notnull
        where TValue : IList?
    {
        var dict = (Dictionary<TKey, TValue>)raw;
        foreach (KeyValuePair<TKey, TValue> kv in dict)
        {
            CompactParticleList(kv.Value, deadSet);
        }
    }

    private static void CompactParticleList(IList? list, HashSet<object> deadSet)
    {
        if (list is null || list.Count == 0)
        {
            return;
        }

        int count = list.Count;
        int write = 0;
        for (int i = 0; i < count; i++)
        {
            object? p = list[i];
            if (p is null || deadSet.Contains(p))
            {
                continue;
            }

            if (write != i)
            {
                list[write] = p;
            }

            write++;
        }

        for (int i = count - 1; i >= write; i--)
        {
            list.RemoveAt(i);
        }
    }
}
