using System.Collections;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;

namespace MobileLauncher.Patches.Performance;

internal static partial class LuminancePerfPatch
{
    // =========================================================================
    // 5. ParticleManager & Particle fast paths + leaks/eviction fixes
    // =========================================================================

    private static int TryInstallParticleManagerFastPaths(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            Type? pmType = asm.GetType("Luminance.Core.Graphics.ParticleManager");
            Type? partType = asm.GetType("Luminance.Core.Graphics.Particle");
            Type? manualIface = asm.GetType("Luminance.Core.Graphics.IManualParticleRenderer");
            Type? cfgType = asm.GetType("Luminance.Core.Config");
            if (pmType is null || partType is null || manualIface is null)
            {
                return 0;
            }

            _activeParticles = pmType.GetField("ActiveParticles", AnyFlags)?.GetValue(null) as IList;
            _drawCollectionsByBlend = pmType.GetField("DrawCollectionsByBlendState", AnyFlags)?.GetValue(null) as IDictionary;
            _manualDrawCollections = pmType.GetField("ManualDrawCollections", AnyFlags)?.GetValue(null) as IDictionary;
            _manualRenderers = pmType.GetField("ManualRenderers", AnyFlags)?.GetValue(null) as IDictionary;
            if (_activeParticles is null || _drawCollectionsByBlend is null || _manualRenderers is null)
            {
                return 0;
            }

            _stepAndCheckParticleDead = EmitStepAndCheckParticleDead(partType);
            _isParticleDead = EmitIsParticleDead(partType);
            MethodInfo? manualGetter = partType.GetProperty("ManuallyDrawn", AnyFlags)?.GetGetMethod(true);
            MethodInfo? drawMethod = partType.GetMethod("Draw", AnyFlags, null, new[] { typeof(SpriteBatch) }, null);
            MethodInfo? killMethod = partType.GetMethod("Kill", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? removeMethod = manualIface.GetMethod("RemoveParticle", AnyFlags);
            MethodInfo? renderMethod = manualIface.GetMethod("RenderParticles", AnyFlags);
            if (_stepAndCheckParticleDead is null || _isParticleDead is null || manualGetter is null ||
                drawMethod is null || killMethod is null || removeMethod is null || renderMethod is null)
            {
                return 0;
            }

            _getParticleManuallyDrawn = EmitInstanceMethodFunc<bool>(partType, manualGetter);
            _drawParticle = EmitInterfaceSpriteBatchCall(partType, drawMethod);
            _particleKill = EmitInstanceVoidCall(partType, killMethod);
            _manualRendererRemove = EmitInterfaceObjectArgCall(manualIface, removeMethod, partType);
            _manualRendererRender = EmitInstanceVoidCall(manualIface, renderMethod);

            MethodInfo? postUpdate = pmType.GetMethod("PostUpdateDusts", AnyFlags);
            if (postUpdate is not null)
            {
                created.Add(new Hook(postUpdate, (VoidInstanceHook)OnParticlePostUpdateDusts, order));
                count++;
            }

            MethodInfo? drawParticles = pmType.GetMethod("DrawParticles", AnyFlags);
            if (drawParticles is not null)
            {
                created.Add(new Hook(drawParticles, (DrawParticlesHook)OnDrawParticles, order));
                count++;
            }

            MethodInfo? onWorldUnload = pmType.GetMethod("OnWorldUnload", AnyFlags);
            if (onWorldUnload is not null)
            {
                created.Add(new Hook(onWorldUnload, (VoidInstanceHook)OnParticleWorldUnload, order));
                count++;
            }

            MethodInfo? spawnMethod = partType.GetMethod("Spawn", AnyFlags, null, Type.EmptyTypes, null);
            if (spawnMethod is not null && cfgType is not null)
            {
                MethodInfo? maxGetter = cfgType.GetProperty("MaxParticles", AnyFlags)?.GetGetMethod(true);
                if (maxGetter is not null)
                {
                    _getMaxParticlesConfig = EmitGetMaxParticlesConfig(cfgType, maxGetter);
                    if (_getMaxParticlesConfig is not null)
                    {
                        created.Add(new Hook(spawnMethod, (ParticleSpawnHook)OnParticleSpawn, order));
                        count++;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] particles skipped: {ex.Message}");
        }

        return count;
    }

    private static void OnParticlePostUpdateDusts(Action<object> orig, object self)
    {
        lock (ParticleSyncLock)
        {
            OnParticlePostUpdateDustsCore(orig, self);
        }
    }

    private static void OnParticlePostUpdateDustsCore(Action<object> orig, object self)
    {
        IList? active = _activeParticles;
        if (active is null || active.Count == 0)
        {
            return;
        }

        Func<object, bool> stepAndCheck = _stepAndCheckParticleDead!;
        Func<object, bool> getManual = _getParticleManuallyDrawn!;
        IDictionary? manualRenderers = _manualRenderers;
        Action<object, object>? removeManual = _manualRendererRemove;

        int n = active.Count;
        int write = 0;
        bool anyNonManualDead = false;
        for (int i = 0; i < n && i < active.Count; i++)
        {
            object p = active[i]!;
            int countBefore = active.Count;
            bool dead = stepAndCheck(p);
            if (active.Count < countBefore)
            {
                // A particle's Update() shrank or cleared ActiveParticles directly; re-sync bounds safely.
                n = Math.Min(n, active.Count);
                if (write > active.Count)
                {
                    write = active.Count;
                }

                if (i >= n)
                {
                    break;
                }
            }

            if (dead)
            {
                if (getManual(p))
                {
                    object? renderer = manualRenderers?[p.GetType()];
                    if (renderer is not null)
                    {
                        removeManual!(renderer, p);
                    }
                }
                else
                {
                    anyNonManualDead = true;
                }
            }
            else if (write < active.Count)
            {
                if (write != i) active[write] = p;
                write++;
            }
        }

        int tailEnd = Math.Min(n, active.Count);
        if (write < tailEnd)
        {
            for (int i = tailEnd - 1; i >= write; i--)
            {
                active.RemoveAt(i);
            }
        }

        if (anyNonManualDead && _drawCollectionsByBlend is not null)
        {
            Func<object, bool> isDead = _isParticleDead!;
            Action<IDictionary, Func<object, bool>>? typed = GetTypedBlendParticleCompactor(_drawCollectionsByBlend.GetType());
            if (typed is not null)
            {
                typed(_drawCollectionsByBlend, isDead);
            }
            else
            {
                foreach (DictionaryEntry entry in _drawCollectionsByBlend)
                {
                    CompactLuminanceParticleList(entry.Value as IList, isDead);
                }
            }
        }

        _particleEvictHint = 0;
    }

    private static void OnDrawParticles(
        Action<object, On_Main.orig_DrawDust, Main> orig,
        object self,
        On_Main.orig_DrawDust drawOrig,
        Main main)
    {
        drawOrig(main);

        SpriteBatch sb = Main.spriteBatch;
        IDictionary? byBlend = _drawCollectionsByBlend;
        ParticleDrawSnapshot.Clear();
        ManualRendererSnapshot.Clear();
        lock (ParticleSyncLock)
        {
            if (byBlend is not null)
            {
                try
                {
                    Action<IDictionary, List<(object Key, IList List)>, List<ArrayList>>? typed = GetTypedBlendParticleSnapshotter(byBlend.GetType());
                    if (typed is not null)
                    {
                        typed(byBlend, ParticleDrawSnapshot, ParticleBuffers);
                    }
                    else
                    {
                        foreach (DictionaryEntry entry in byBlend)
                        {
                            if (entry.Key is not null && entry.Value is IList list && list.Count > 0)
                            {
                                int slot = ParticleDrawSnapshot.Count;
                                if (slot == ParticleBuffers.Count) ParticleBuffers.Add(new ArrayList(list.Count));
                                CopyParticleBucket(list, ParticleBuffers[slot]);
                                ParticleDrawSnapshot.Add((entry.Key, ParticleBuffers[slot]));
                            }
                        }
                    }
                }
                catch (InvalidOperationException)
                {
                    ParticleDrawSnapshot.Clear();
                }
            }

            if (_manualRenderers is not null)
            {
                Action<IDictionary, List<object>>? typed = GetTypedDictValueCollector(_manualRenderers.GetType());
                if (typed is not null)
                {
                    typed(_manualRenderers, ManualRendererSnapshot);
                }
                else
                {
                    foreach (DictionaryEntry entry in _manualRenderers)
                    {
                        if (entry.Value is not null) ManualRendererSnapshot.Add(entry.Value);
                    }
                }
            }
        }

        if (ParticleDrawSnapshot.Count > 0)
        {
            Action<object, SpriteBatch> drawP = _drawParticle!;
            Matrix transform = Main.GameViewMatrix.TransformationMatrix;
            for (int snapshotIndex = 0; snapshotIndex < ParticleDrawSnapshot.Count; snapshotIndex++)
            {
                (object key, IList list) = ParticleDrawSnapshot[snapshotIndex];

                sb.Begin(
                    SpriteSortMode.Deferred,
                    (BlendState)key,
                    Main.DefaultSamplerState,
                    DepthStencilState.None,
                    Main.Rasterizer,
                    null,
                    transform);
                try
                {
                    int count = list.Count;
                    for (int i = 0; i < count; i++)
                    {
                        drawP(list[i]!, sb);
                    }
                }
                finally
                {
                    sb.End();
                }
            }
        }

        // Manual renderers read their own mutable Particles lists directly.
        lock (ParticleSyncLock)
        {
            Action<object> renderManual = _manualRendererRender!;
            for (int i = 0; i < ManualRendererSnapshot.Count; i++)
            {
                renderManual(ManualRendererSnapshot[i]);
            }
        }

        // Only begin an Immediate SpriteBatch when at least one non-manual metaball actually wants to render.
        IList? metaballs = _metaballTypesList;
        if (metaballs is not null && metaballs.Count > 0 && _getMetaballShouldRender is not null &&
            _getMetaballDrawnManually is not null && _metaballRenderLayerWithShader is not null)
        {
            bool anyAutoMetaball = false;
            int mCount = metaballs.Count;
            for (int i = 0; i < mCount; i++)
            {
                object? m = metaballs[i];
                if (m is not null && _getMetaballShouldRender(m) && !_getMetaballDrawnManually(m))
                {
                    anyAutoMetaball = true;
                    break;
                }
            }

            if (anyAutoMetaball)
            {
                sb.Begin(
                    SpriteSortMode.Immediate,
                    BlendState.AlphaBlend,
                    Main.DefaultSamplerState,
                    DepthStencilState.None,
                    Main.Rasterizer,
                    null,
                    Main.GameViewMatrix.TransformationMatrix);
                try
                {
                    for (int i = 0; i < mCount; i++)
                    {
                        object? m = metaballs[i];
                        if (m is not null && _getMetaballShouldRender(m) && !_getMetaballDrawnManually(m))
                        {
                            _metaballRenderLayerWithShader(m);
                        }
                    }
                }
                finally
                {
                    sb.End();
                }
            }
        }
    }

    private static void OnParticleWorldUnload(Action<object> orig, object self)
    {
        lock (ParticleSyncLock)
        {
            orig(self);
            if (_manualDrawCollections is not null)
            {
                foreach (DictionaryEntry entry in _manualDrawCollections)
                {
                    (entry.Value as IList)?.Clear();
                }
            }

            if (_manualRenderers is not null)
            {
                foreach (DictionaryEntry entry in _manualRenderers)
                {
                    if (entry.Value is null) continue;
                    FieldInfo? particlesField = entry.Value.GetType().GetField("Particles", AnyFlags);
                    (particlesField?.GetValue(entry.Value) as IList)?.Clear();
                }
            }

            _particleEvictHint = 0;
        }
    }

    private static object OnParticleSpawn(Func<object, object> orig, object self)
    {
        lock (ParticleSyncLock)
        {
            return OnParticleSpawnCore(orig, self);
        }
    }

    private static object OnParticleSpawnCore(Func<object, object> orig, object self)
    {
        if (Main.dedServ)
        {
            return self;
        }

        IList? active = _activeParticles;
        int maxP = _getMaxParticlesConfig!();
        if (active is not null && active.Count > maxP)
        {
            int count = active.Count;
            // Only intervene when ActiveParticles[0] is already dead (so Luminance's
            // ActiveParticles.First().Kill() would be a wasted no-op instead of evicting
            // the next live oldest particle). When index 0 is still live, let orig(self)
            // kill it once without double-killing.
            if (count > 0 && _isParticleDead!(active[0]!))
            {
                int start = _particleEvictHint;
                if ((uint)start >= (uint)count) start = 1;
                bool evicted = false;
                for (int i = start; i < count; i++)
                {
                    object p = active[i]!;
                    if (!_isParticleDead!(p))
                    {
                        _particleKill!(p);
                        _particleEvictHint = i + 1;
                        evicted = true;
                        break;
                    }
                }

                if (!evicted)
                {
                    for (int i = 1; i < start; i++)
                    {
                        object p = active[i]!;
                        if (!_isParticleDead!(p))
                        {
                            _particleKill!(p);
                            _particleEvictHint = i + 1;
                            break;
                        }
                    }
                }
            }
            else
            {
                _particleEvictHint = 1;
            }
        }

        return orig(self);
    }

    private static void CompactLuminanceParticleList(IList? list, Func<object, bool> isDead)
    {
        if (list is null || list.Count == 0)
        {
            return;
        }

        int ln = list.Count;
        int lw = 0;
        for (int i = 0; i < ln; i++)
        {
            object p = list[i]!;
            if (!isDead(p))
            {
                if (lw != i) list[lw] = p;
                lw++;
            }
        }

        for (int i = ln - 1; i >= lw; i--)
        {
            list.RemoveAt(i);
        }
    }

    private static Action<IDictionary, Func<object, bool>>? GetTypedBlendParticleCompactor(Type dictType)
    {
        if (TypedBlendParticleCompactors.TryGetValue(dictType, out var cached)) return cached;
        Action<IDictionary, Func<object, bool>>? built = null;
        if (dictType.IsGenericType && dictType.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            Type[] args = dictType.GetGenericArguments();
            if (typeof(IList).IsAssignableFrom(args[1]))
            {
                MethodInfo m = typeof(LuminancePerfPatch)
                    .GetMethod(nameof(CompactBlendParticlesTyped), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(args[0], args[1]);
                built = (Action<IDictionary, Func<object, bool>>)Delegate.CreateDelegate(
                    typeof(Action<IDictionary, Func<object, bool>>), m);
            }
        }
        TypedBlendParticleCompactors[dictType] = built;
        return built;
    }

    private static void CompactBlendParticlesTyped<TKey, TValue>(IDictionary raw, Func<object, bool> isDead)
        where TKey : notnull
        where TValue : IList?
    {
        var dict = (Dictionary<TKey, TValue>)raw;
        foreach (KeyValuePair<TKey, TValue> kv in dict)
        {
            CompactLuminanceParticleList(kv.Value, isDead);
        }
    }

    private static Action<IDictionary, List<(object Key, IList List)>, List<ArrayList>>? GetTypedBlendParticleSnapshotter(Type dictType)
    {
        if (TypedBlendParticleSnapshotters.TryGetValue(dictType, out var cached)) return cached;
        Action<IDictionary, List<(object Key, IList List)>, List<ArrayList>>? built = null;
        if (dictType.IsGenericType && dictType.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            Type[] args = dictType.GetGenericArguments();
            if (typeof(IList).IsAssignableFrom(args[1]))
            {
                MethodInfo m = typeof(LuminancePerfPatch)
                    .GetMethod(nameof(SnapshotBlendParticlesTyped), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(args[0], args[1]);
                built = (Action<IDictionary, List<(object Key, IList List)>, List<ArrayList>>)Delegate.CreateDelegate(
                    typeof(Action<IDictionary, List<(object Key, IList List)>, List<ArrayList>>), m);
            }
        }
        TypedBlendParticleSnapshotters[dictType] = built;
        return built;
    }

    private static void SnapshotBlendParticlesTyped<TKey, TValue>(
        IDictionary raw, List<(object Key, IList List)> dst, List<ArrayList> buffers)
        where TKey : notnull
        where TValue : IList?
    {
        var dict = (Dictionary<TKey, TValue>)raw;
        foreach (KeyValuePair<TKey, TValue> kv in dict)
        {
            if (kv.Key is not null && kv.Value is IList list && list.Count > 0)
            {
                int slot = dst.Count;
                if (slot == buffers.Count) buffers.Add(new ArrayList(list.Count));
                CopyParticleBucket(list, buffers[slot]);
                dst.Add((kv.Key, buffers[slot]));
            }
        }
    }

    private static Action<IDictionary, List<object>>? GetTypedDictValueCollector(Type dictType)
    {
        if (TypedDictValueCollectors.TryGetValue(dictType, out var cached)) return cached;
        Action<IDictionary, List<object>>? built = null;
        if (dictType.IsGenericType && dictType.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            Type[] args = dictType.GetGenericArguments();
            MethodInfo m = typeof(LuminancePerfPatch)
                .GetMethod(nameof(CollectDictValuesTyped), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(args[0], args[1]);
            built = (Action<IDictionary, List<object>>)Delegate.CreateDelegate(
                typeof(Action<IDictionary, List<object>>), m);
        }
        TypedDictValueCollectors[dictType] = built;
        return built;
    }

    private static void CollectDictValuesTyped<TKey, TValue>(IDictionary raw, List<object> dst)
        where TKey : notnull
    {
        var dict = (Dictionary<TKey, TValue>)raw;
        foreach (KeyValuePair<TKey, TValue> kv in dict)
        {
            if (kv.Value is object value)
            {
                dst.Add(value);
            }
        }
    }
}
