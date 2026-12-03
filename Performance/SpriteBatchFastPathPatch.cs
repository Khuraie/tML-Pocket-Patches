using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Media;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Eliminates engine-wide <see cref="SpriteBatch"/> empty-flush and redundant
/// <see cref="Effect"/> application overhead:
/// <list type="number">
/// <item>Returns early from <see cref="SpriteBatch.FlushBatch"/> before <c>PrepRenderState</c>
/// when <c>numSprites == 0</c> and <c>sortMode != SpriteSortMode.Immediate</c>, while preserving
/// <see cref="TileBatch"/>'s state-prep empty flush.</item>
/// <item>Elides redundant <c>spriteMatrixTransform</c> rewrites and <c>spriteEffectPass.Apply()</c>
/// calls in <c>SpriteBatch.PrepRenderState</c> when the exact same <c>spriteEffect</c>, pass 0,
/// viewport dimensions, and <c>transformMatrix</c> are already active on the
/// <see cref="GraphicsDevice"/>.</item>
/// <item>Elides repeated single-pass plain <see cref="Effect"/> re-applications across consecutive
/// texture runs inside a single deferred/sorted <c>FlushBatch</c> loop.</item>
/// </list>
/// All IL edits are guarded by <see cref="IlConflictGuard"/> with safe fallback / vanilla
/// degradation when external mod hooks are present.
/// </summary>
public static class SpriteBatchFastPathPatch
{
    private const BindingFlags AnyFlags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void FlushBatchOrig(SpriteBatch self);
    private delegate void FlushBatchHook(FlushBatchOrig orig, SpriteBatch self);

    private delegate void InternalApplyEffectOrig(Effect self, uint pass);
    private delegate void InternalApplyEffectHook(InternalApplyEffectOrig orig, Effect self, uint pass);

    private delegate void SetCurrentTechniqueOrig(Effect self, EffectTechnique value);
    private delegate void SetCurrentTechniqueHook(SetCurrentTechniqueOrig orig, Effect self, EffectTechnique value);

    private delegate void EffectDisposeOrig(Effect self, bool disposing);
    private delegate void EffectDisposeHook(EffectDisposeOrig orig, Effect self, bool disposing);

    private delegate void SpriteBatchDisposeOrig(SpriteBatch self, bool disposing);
    private delegate void SpriteBatchDisposeHook(SpriteBatchDisposeOrig orig, SpriteBatch self, bool disposing);

    private delegate void VideoPlayerStateOrig(VideoPlayer self);
    private delegate void VideoPlayerStateHook(VideoPlayerStateOrig orig, VideoPlayer self);

    private delegate void TileBatchBeginOrig(
        TileBatch self,
        SpriteSortMode sortMode,
        BlendState? blendState,
        SamplerState? samplerState,
        DepthStencilState? depthStencilState,
        RasterizerState? rasterizerState,
        Effect? effect,
        Matrix transformationMatrix);

    private delegate void TileBatchBeginHook(
        TileBatchBeginOrig orig,
        TileBatch self,
        SpriteSortMode sortMode,
        BlendState? blendState,
        SamplerState? samplerState,
        DepthStencilState? depthStencilState,
        RasterizerState? rasterizerState,
        Effect? effect,
        Matrix transformationMatrix);

    private sealed class SpriteEffectCacheEntry
    {
        public bool HasMatrix;
        public int ViewportWidth;
        public int ViewportHeight;
        public Matrix TransformMatrix;
    }

    private static readonly object ExemptSentinel = new();

    private static Func<SpriteBatch, int>? _getNumSprites;
    private static Func<SpriteBatch, SpriteSortMode>? _getSortMode;
    private static Func<SpriteBatch, Effect?>? _getSpriteEffect;
    private static Func<SpriteBatch, Effect?>? _getCustomEffect;
    private static Func<SpriteBatch, Matrix>? _getTransformMatrix;
    private static Func<TileBatch, SpriteBatch?>? _getTileBatchSpriteBatch;
    private static Func<EffectTechnique, IntPtr>? _getTechniquePointer;

    private static SpriteBatch? _mainTileBatchSpriteBatch;
    private static bool _hasExtraTileBatchSpriteBatches;
    private static ConditionalWeakTable<SpriteBatch, object> _extraTileBatchSpriteBatches = new();

    private static SpriteBatch? _cachedPrimarySpriteBatch;
    private static SpriteEffectCacheEntry? _cachedPrimaryEntry;
    private static ConditionalWeakTable<SpriteBatch, SpriteEffectCacheEntry> _spriteEffectCaches = new();

    private static GraphicsDevice? _lastAppliedDevice;
    private static Effect? _lastAppliedEffect;
    private static IntPtr _lastAppliedTechniquePtr;
    private static uint _lastAppliedPass;

    internal static long EmptyFlushesSkippedCount;
    internal static long PrepEffectAppliesSkippedCount;
    internal static long CustomEffectAppliesSkippedCount;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        if (!config.SpriteBatchFastPath)
        {
            ResetState();
            return created;
        }

        ResetState();

        try
        {
            if (!TryEnsureAccessors())
            {
                Console.WriteLine("[MobilePerfSpriteBatch] Skipping: expected FNA SpriteBatch/Effect fields were not found.");
                return created;
            }

            CaptureMainTileBatchSpriteBatch();

            var hookOrder = new DetourConfig("app.com.tmlpocket.perf.spritebatch", priority: 900);
            var tileBatchMarkOrder = new DetourConfig("app.com.tmlpocket.perf.spritebatch.tilebatch", priority: 910);

            // Track TileBatch._spriteBatch instances (even mod-created ones) so TileBatch's
            // intentional empty SpriteBatch.Begin()/End() render-state prep is never skipped.
            MethodInfo tileBatchBegin = PerfPatchManager.Method(
                typeof(TileBatch),
                nameof(TileBatch.Begin),
                typeof(SpriteSortMode),
                typeof(BlendState),
                typeof(SamplerState),
                typeof(DepthStencilState),
                typeof(RasterizerState),
                typeof(Effect),
                typeof(Matrix));
            created.Add(new Hook(tileBatchBegin, (TileBatchBeginHook)OnTileBatchBegin, tileBatchMarkOrder));

            // 1. Empty SpriteBatch.FlushBatch() elimination (ILHook with safe On_ fallback).
            MethodInfo flushBatchMethod = PerfPatchManager.Method(typeof(SpriteBatch), "FlushBatch");
            GuardedHookResult flushResult = IlConflictGuard.TryInstallILHook(
                "SpriteBatch.SkipEmptyFlushBatch",
                flushBatchMethod,
                TryApplyEmptyFlushGuard,
                fallback: () => new Hook(flushBatchMethod, (FlushBatchHook)OnFlushBatchFallback, hookOrder),
                config: hookOrder);
            if (flushResult.Hook is not null)
            {
                created.Add(flushResult.Hook);
            }

            string emptyFlushMode = flushResult.InstalledILHook
                ? "il"
                : flushResult.InstalledFallback ? "fallback" : "off";

            // 2 & 3. Redundant Effect.Apply() elision in PrepRenderState and DrawPrimitives.
            // Only install when no external mod has detoured EffectPass.Apply or Effect.INTERNAL_applyEffect.
            MethodInfo effectPassApply = PerfPatchManager.Method(typeof(EffectPass), nameof(EffectPass.Apply));
            MethodInfo internalApplyEffect = PerfPatchManager.Method(typeof(Effect), "INTERNAL_applyEffect", typeof(uint));
            IlInspectionResult passInspection = IlConflictGuard.Inspect(effectPassApply);
            IlInspectionResult internalApplyInspection = IlConflictGuard.Inspect(internalApplyEffect);

            bool canTrackEffectState =
                !passInspection.HasExternalDetours &&
                !passInspection.HasExternalILHooks &&
                !internalApplyInspection.HasExternalDetours &&
                !internalApplyInspection.HasExternalILHooks;

            bool prepApplyInstalled = false;
            bool customEffectInstalled = false;

            if (canTrackEffectState)
            {
                MethodInfo prepRenderStateMethod = PerfPatchManager.Method(typeof(SpriteBatch), "PrepRenderState");
                GuardedHookResult prepResult = IlConflictGuard.TryInstallILHook(
                    "SpriteBatch.SkipRedundantPrepEffectApply",
                    prepRenderStateMethod,
                    TryApplyPrepRenderStateFastPath,
                    config: hookOrder);
                if (prepResult.Hook is not null)
                {
                    created.Add(prepResult.Hook);
                    prepApplyInstalled = true;
                }

                MethodInfo drawPrimitivesMethod = PerfPatchManager.Method(
                    typeof(SpriteBatch),
                    "DrawPrimitives",
                    typeof(Texture),
                    typeof(int),
                    typeof(int));
                GuardedHookResult drawPrimitivesResult = IlConflictGuard.TryInstallILHook(
                    "SpriteBatch.SkipRedundantCustomEffectApply",
                    drawPrimitivesMethod,
                    TryApplyDrawPrimitivesCustomEffectFastPath,
                    config: hookOrder);
                if (drawPrimitivesResult.Hook is not null)
                {
                    created.Add(drawPrimitivesResult.Hook);
                    customEffectInstalled = true;
                }

                if (prepApplyInstalled || customEffectInstalled)
                {
                    created.Add(new Hook(internalApplyEffect, (InternalApplyEffectHook)OnInternalApplyEffect, hookOrder));
                    created.Add(new Hook(
                        PerfPatchManager.Method(typeof(Effect), "set_CurrentTechnique", typeof(EffectTechnique)),
                        (SetCurrentTechniqueHook)OnSetCurrentTechnique,
                        hookOrder));
                    created.Add(new Hook(
                        PerfPatchManager.Method(typeof(Effect), "Dispose", typeof(bool)),
                        (EffectDisposeHook)OnEffectDispose,
                        hookOrder));
                    created.Add(new Hook(
                        PerfPatchManager.Method(typeof(SpriteBatch), "Dispose", typeof(bool)),
                        (SpriteBatchDisposeHook)OnSpriteBatchDispose,
                        hookOrder));

                    TryHookVideoPlayerState(created, "GL_pushState", hookOrder);
                    TryHookVideoPlayerState(created, "GL_popState", hookOrder);
                    AppContext.SetData("MobileLauncher.InvalidateSpriteBatchCache", (Action)InvalidateActiveEffectCache);
                }
            }
            else
            {
                Console.WriteLine(
                    "[MobilePerfSpriteBatch] External EffectPass.Apply/INTERNAL_applyEffect hook detected; " +
                    "keeping empty-flush fast path only.");
            }

            created.Add(new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfSpriteBatch] Active: emptyFlush={emptyFlushMode}, " +
                $"prepApplyFast={(prepApplyInstalled ? "on" : "off")}, " +
                $"customEffectFast={(customEffectInstalled ? "on" : "off")}.");
            return created;
        }
        catch
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }

            ResetState();
            throw;
        }
    }

    internal static void MarkTileBatchSpriteBatch(SpriteBatch? spriteBatch)
    {
        if (spriteBatch is null || ReferenceEquals(spriteBatch, _mainTileBatchSpriteBatch))
        {
            return;
        }

        if (_mainTileBatchSpriteBatch is null)
        {
            _mainTileBatchSpriteBatch = spriteBatch;
            return;
        }

        _extraTileBatchSpriteBatches.TryAdd(spriteBatch, ExemptSentinel);
        _hasExtraTileBatchSpriteBatches = true;
    }

    internal static bool RequiresEmptyFlushPrep(SpriteBatch self)
    {
        if (_getSortMode is not null && _getSortMode(self) == SpriteSortMode.Immediate)
        {
            return true;
        }

        if (ReferenceEquals(self, _mainTileBatchSpriteBatch))
        {
            return true;
        }

        if (_hasExtraTileBatchSpriteBatches && _extraTileBatchSpriteBatches.TryGetValue(self, out _))
        {
            return true;
        }

        EmptyFlushesSkippedCount++;
        return false;
    }

    internal static bool TrySkipUnchangedSpriteEffectApply(SpriteBatch self)
    {
        Effect? spriteEffect = _getSpriteEffect?.Invoke(self);
        if (spriteEffect is null)
        {
            return false;
        }

        GraphicsDevice device = self.GraphicsDevice;
        Viewport viewport = device.Viewport;
        if (viewport.Width <= 0 || viewport.Height <= 0)
        {
            InvalidateActiveEffectIfSame(spriteEffect);
            return false;
        }

        Matrix transform = _getTransformMatrix!(self);
        SpriteEffectCacheEntry cache = GetOrCreateCacheEntry(self);

        bool matrixUnchanged = cache.HasMatrix &&
            cache.ViewportWidth == viewport.Width &&
            cache.ViewportHeight == viewport.Height &&
            MatrixBitEqual(in cache.TransformMatrix, in transform);

        if (matrixUnchanged &&
            ReferenceEquals(_lastAppliedEffect, spriteEffect) &&
            ReferenceEquals(_lastAppliedDevice, device) &&
            _lastAppliedPass == 0)
        {
            PrepEffectAppliesSkippedCount++;
            return true;
        }

        // Clear active tracking until spriteEffectPass.Apply() -> OnInternalApplyEffect completes.
        InvalidateActiveEffectIfSame(spriteEffect);
        cache.HasMatrix = true;
        cache.ViewportWidth = viewport.Width;
        cache.ViewportHeight = viewport.Height;
        cache.TransformMatrix = transform;
        return false;
    }

    internal static bool CanSkipCustomEffectApplyInFlush(SpriteBatch self)
    {
        // Only elide inside a deferred/sorted FlushBatch loop where no caller code runs
        // between consecutive texture runs; never skip in Immediate mode.
        if (_getSortMode!(self) == SpriteSortMode.Immediate)
        {
            return false;
        }

        Effect? customEffect = _getCustomEffect!(self);
        if (customEffect is null || customEffect.GetType() != typeof(Effect))
        {
            return false;
        }

        if (!ReferenceEquals(_lastAppliedEffect, customEffect) ||
            !ReferenceEquals(_lastAppliedDevice, self.GraphicsDevice) ||
            _lastAppliedPass != 0)
        {
            return false;
        }

        EffectTechnique? technique = customEffect.CurrentTechnique;
        if (technique is null ||
            _getTechniquePointer!(technique) != _lastAppliedTechniquePtr ||
            technique.Passes.Count != 1)
        {
            return false;
        }

        if (ReferenceEquals(customEffect, _getSpriteEffect!(self)))
        {
            return false;
        }

        CustomEffectAppliesSkippedCount++;
        return true;
    }

    internal static bool TryApplyEmptyFlushGuard(ILContext il)
    {
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.Before,
                i => i.MatchLdarg(0),
                i => i.MatchCall(typeof(SpriteBatch), "PrepRenderState"),
                i => i.MatchLdarg(0),
                i => i.MatchLdfld(typeof(SpriteBatch), "numSprites"),
                i => i.MatchBrtrue(out _),
                i => i.MatchRet()))
        {
            return false;
        }

        if (cursor.Index != 0)
        {
            return false;
        }

        FieldInfo? numSpritesField = typeof(SpriteBatch).GetField("numSprites", AnyFlags);
        if (numSpritesField is null)
        {
            return false;
        }

        ILLabel prepLabel = cursor.DefineLabel();
        cursor.MoveAfterLabels();
        cursor.Emit(CecilOpCodes.Ldarg_0);
        cursor.Emit(CecilOpCodes.Ldfld, il.Import(numSpritesField));
        cursor.Emit(CecilOpCodes.Brtrue_S, prepLabel);
        cursor.Emit(CecilOpCodes.Ldarg_0);
        cursor.Emit(
            CecilOpCodes.Call,
            il.Import(PerfPatchManager.Method(typeof(SpriteBatchFastPathPatch), nameof(RequiresEmptyFlushPrep), typeof(SpriteBatch))));
        cursor.Emit(CecilOpCodes.Brtrue_S, prepLabel);
        cursor.Emit(CecilOpCodes.Ret);
        cursor.MarkLabel(prepLabel);
        return true;
    }

    internal static bool TryApplyPrepRenderStateFastPath(ILContext il)
    {
        // Confirm PrepRenderState still ends with `this.spriteEffectPass.Apply(); ret;`.
        var tailCursor = new ILCursor(il);
        if (!tailCursor.TryGotoNext(
                MoveType.After,
                i => i.MatchLdarg(0),
                i => i.MatchLdfld(typeof(SpriteBatch), "spriteEffectPass"),
                i => i.MatchCallvirt(typeof(EffectPass), nameof(EffectPass.Apply)),
                i => i.MatchRet()) ||
            tailCursor.Next is not null)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.After,
                i => i.MatchLdarg(0),
                i => i.MatchLdfld(typeof(SpriteBatch), "indexBuffer"),
                i => i.MatchCallvirt(typeof(GraphicsDevice), "set_Indices")))
        {
            return false;
        }

        // Verify Viewport fetch immediately follows set_Indices.
        var verifyCursor = new ILCursor(cursor);
        if (!verifyCursor.TryGotoNext(
                MoveType.Before,
                i => i.MatchLdarg(0),
                i => i.MatchCall(typeof(GraphicsResource), "get_GraphicsDevice"),
                i => i.MatchCallvirt(typeof(GraphicsDevice), "get_Viewport")) ||
            verifyCursor.Index != cursor.Index)
        {
            return false;
        }

        ILLabel continueLabel = cursor.DefineLabel();
        cursor.MoveAfterLabels();
        cursor.Emit(CecilOpCodes.Ldarg_0);
        cursor.Emit(
            CecilOpCodes.Call,
            il.Import(PerfPatchManager.Method(typeof(SpriteBatchFastPathPatch), nameof(TrySkipUnchangedSpriteEffectApply), typeof(SpriteBatch))));
        cursor.Emit(CecilOpCodes.Brfalse_S, continueLabel);
        cursor.Emit(CecilOpCodes.Ret);
        cursor.MarkLabel(continueLabel);
        return true;
    }

    internal static bool TryApplyDrawPrimitivesCustomEffectFastPath(ILContext il)
    {
        ILLabel? defaultDrawLabel = null;
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.After,
                i => i.MatchLdarg(0),
                i => i.MatchLdfld(typeof(SpriteBatch), "customEffect"),
                i => i.MatchBrfalse(out defaultDrawLabel)))
        {
            return false;
        }

        if (defaultDrawLabel is null)
        {
            return false;
        }

        // Verify the customEffect branch immediately reads customEffect.CurrentTechnique.Passes.
        var verifyCursor = new ILCursor(cursor);
        if (!verifyCursor.TryGotoNext(
                MoveType.Before,
                i => i.MatchLdarg(0),
                i => i.MatchLdfld(typeof(SpriteBatch), "customEffect"),
                i => i.MatchCallvirt(typeof(Effect), "get_CurrentTechnique")) ||
            verifyCursor.Index != cursor.Index)
        {
            return false;
        }

        cursor.MoveAfterLabels();
        cursor.Emit(CecilOpCodes.Ldarg_0);
        cursor.Emit(
            CecilOpCodes.Call,
            il.Import(PerfPatchManager.Method(typeof(SpriteBatchFastPathPatch), nameof(CanSkipCustomEffectApplyInFlush), typeof(SpriteBatch))));
        cursor.Emit(CecilOpCodes.Brtrue, defaultDrawLabel);
        return true;
    }

    private static void OnFlushBatchFallback(FlushBatchOrig orig, SpriteBatch self)
    {
        if (_getNumSprites!(self) == 0 && !RequiresEmptyFlushPrep(self))
        {
            return;
        }

        orig(self);
    }

    private static void OnTileBatchBegin(
        TileBatchBeginOrig orig,
        TileBatch self,
        SpriteSortMode sortMode,
        BlendState? blendState,
        SamplerState? samplerState,
        DepthStencilState? depthStencilState,
        RasterizerState? rasterizerState,
        Effect? effect,
        Matrix transformationMatrix)
    {
        SpriteBatch? sb = _getTileBatchSpriteBatch?.Invoke(self);
        if (sb is not null)
        {
            MarkTileBatchSpriteBatch(sb);
        }

        orig(self, sortMode, blendState, samplerState, depthStencilState, rasterizerState, effect, transformationMatrix);
    }

    private static void OnInternalApplyEffect(InternalApplyEffectOrig orig, Effect self, uint pass)
    {
        // Clear first so an exception inside orig never leaves stale state marked active.
        _lastAppliedEffect = null;
        orig(self, pass);

        EffectTechnique? technique = self.CurrentTechnique;
        _lastAppliedDevice = self.GraphicsDevice;
        _lastAppliedEffect = self;
        _lastAppliedTechniquePtr = technique is not null && _getTechniquePointer is not null
            ? _getTechniquePointer(technique)
            : IntPtr.Zero;
        _lastAppliedPass = pass;
    }

    private static void OnSetCurrentTechnique(SetCurrentTechniqueOrig orig, Effect self, EffectTechnique value)
    {
        InvalidateActiveEffectIfSame(self);
        orig(self, value);
    }

    private static void OnEffectDispose(EffectDisposeOrig orig, Effect self, bool disposing)
    {
        InvalidateActiveEffectIfSame(self);
        orig(self, disposing);
    }

    private static void OnSpriteBatchDispose(SpriteBatchDisposeOrig orig, SpriteBatch self, bool disposing)
    {
        if (ReferenceEquals(self, _cachedPrimarySpriteBatch))
        {
            _cachedPrimarySpriteBatch = null;
            _cachedPrimaryEntry = null;
        }

        _spriteEffectCaches.Remove(self);

        if (ReferenceEquals(self, _mainTileBatchSpriteBatch))
        {
            _mainTileBatchSpriteBatch = null;
        }

        _extraTileBatchSpriteBatches.Remove(self);

        Effect? spriteEffect = _getSpriteEffect?.Invoke(self);
        if (spriteEffect is not null)
        {
            InvalidateActiveEffectIfSame(spriteEffect);
        }

        orig(self, disposing);
    }

    private static void OnVideoPlayerState(VideoPlayerStateOrig orig, VideoPlayer self)
    {
        ClearActiveEffectTracking();
        orig(self);
    }

    private static void TryHookVideoPlayerState(List<IDisposable> created, string methodName, DetourConfig hookOrder)
    {
        MethodInfo? method = typeof(VideoPlayer).GetMethod(methodName, AnyFlags, null, Type.EmptyTypes, null);
        if (method is not null)
        {
            created.Add(new Hook(method, (VideoPlayerStateHook)OnVideoPlayerState, hookOrder));
        }
    }

    private static SpriteEffectCacheEntry GetOrCreateCacheEntry(SpriteBatch self)
    {
        if (ReferenceEquals(self, _cachedPrimarySpriteBatch) && _cachedPrimaryEntry is not null)
        {
            return _cachedPrimaryEntry;
        }

        SpriteEffectCacheEntry entry = _spriteEffectCaches.GetOrCreateValue(self);
        if (_cachedPrimarySpriteBatch is null)
        {
            _cachedPrimarySpriteBatch = self;
            _cachedPrimaryEntry = entry;
        }

        return entry;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatrixBitEqual(in Matrix a, in Matrix b)
    {
        ReadOnlySpan<ulong> left = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<Matrix, ulong>(ref Unsafe.AsRef(in a)), 8);
        ReadOnlySpan<ulong> right = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<Matrix, ulong>(ref Unsafe.AsRef(in b)), 8);
        return left[0] == right[0] &&
            left[1] == right[1] &&
            left[2] == right[2] &&
            left[3] == right[3] &&
            left[4] == right[4] &&
            left[5] == right[5] &&
            left[6] == right[6] &&
            left[7] == right[7];
    }

    private static void CaptureMainTileBatchSpriteBatch()
    {
        try
        {
            TileBatch? mainTileBatch = Main.tileBatch;
            if (mainTileBatch is not null && _getTileBatchSpriteBatch is not null)
            {
                MarkTileBatchSpriteBatch(_getTileBatchSpriteBatch(mainTileBatch));
            }
        }
        catch
        {
            // Ignore in headless/unit environments where Main.tileBatch is not initialized.
        }
    }

    private static void InvalidateActiveEffectIfSame(Effect effect)
    {
        if (ReferenceEquals(_lastAppliedEffect, effect))
        {
            ClearActiveEffectTracking();
        }
    }

    private static void ClearActiveEffectTracking()
    {
        _lastAppliedDevice = null;
        _lastAppliedEffect = null;
        _lastAppliedTechniquePtr = IntPtr.Zero;
        _lastAppliedPass = 0;
    }

    private static bool TryEnsureAccessors()
    {
        if (_getNumSprites is not null &&
            _getSortMode is not null &&
            _getSpriteEffect is not null &&
            _getCustomEffect is not null &&
            _getTransformMatrix is not null &&
            _getTileBatchSpriteBatch is not null &&
            _getTechniquePointer is not null)
        {
            return true;
        }

        FieldInfo? numSpritesField = typeof(SpriteBatch).GetField("numSprites", AnyFlags);
        FieldInfo? sortModeField = typeof(SpriteBatch).GetField("sortMode", AnyFlags);
        FieldInfo? spriteEffectField = typeof(SpriteBatch).GetField("spriteEffect", AnyFlags);
        FieldInfo? customEffectField = typeof(SpriteBatch).GetField("customEffect", AnyFlags);
        FieldInfo? transformMatrixField = typeof(SpriteBatch).GetField("transformMatrix", AnyFlags);
        FieldInfo? tileBatchSpriteBatchField = typeof(TileBatch).GetField("_spriteBatch", AnyFlags);
        MethodInfo? techniquePtrGetter = typeof(EffectTechnique).GetMethod("get_TechniquePointer", AnyFlags, null, Type.EmptyTypes, null);

        if (numSpritesField is null ||
            sortModeField is null ||
            spriteEffectField is null ||
            customEffectField is null ||
            transformMatrixField is null ||
            tileBatchSpriteBatchField is null ||
            techniquePtrGetter is null)
        {
            return false;
        }

        _getNumSprites = CreateInstanceFieldGetter<SpriteBatch, int>(numSpritesField);
        _getSortMode = CreateInstanceFieldGetter<SpriteBatch, SpriteSortMode>(sortModeField);
        _getSpriteEffect = CreateInstanceFieldGetter<SpriteBatch, Effect?>(spriteEffectField);
        _getCustomEffect = CreateInstanceFieldGetter<SpriteBatch, Effect?>(customEffectField);
        _getTransformMatrix = CreateInstanceFieldGetter<SpriteBatch, Matrix>(transformMatrixField);
        _getTileBatchSpriteBatch = CreateInstanceFieldGetter<TileBatch, SpriteBatch?>(tileBatchSpriteBatchField);
        _getTechniquePointer = CreateInstanceGetterDelegate<EffectTechnique, IntPtr>(techniquePtrGetter);

        return _getNumSprites is not null &&
            _getSortMode is not null &&
            _getSpriteEffect is not null &&
            _getCustomEffect is not null &&
            _getTransformMatrix is not null &&
            _getTileBatchSpriteBatch is not null &&
            _getTechniquePointer is not null;
    }

    private static Func<TOwner, TField>? CreateInstanceFieldGetter<TOwner, TField>(FieldInfo field)
    {
        try
        {
            var dm = new DynamicMethod(
                $"GetField_{typeof(TOwner).Name}_{field.Name}",
                typeof(TField),
                new[] { typeof(TOwner) },
                typeof(TOwner),
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(EmitOpCodes.Ldarg_0);
            il.Emit(EmitOpCodes.Ldfld, field);
            il.Emit(EmitOpCodes.Ret);
            return dm.CreateDelegate<Func<TOwner, TField>>();
        }
        catch
        {
            return null;
        }
    }

    private static Func<TOwner, TResult>? CreateInstanceGetterDelegate<TOwner, TResult>(MethodInfo getter)
    {
        try
        {
            return (Func<TOwner, TResult>)Delegate.CreateDelegate(typeof(Func<TOwner, TResult>), getter);
        }
        catch
        {
            return null;
        }
    }

    internal static void InvalidateActiveEffectCache()
    {
        ClearActiveEffectTracking();
        if (_cachedPrimaryEntry is not null)
        {
            _cachedPrimaryEntry.HasMatrix = false;
        }

        _spriteEffectCaches = new ConditionalWeakTable<SpriteBatch, SpriteEffectCacheEntry>();
    }

    internal static void ResetState()
    {
        AppContext.SetData("MobileLauncher.InvalidateSpriteBatchCache", null);
        _mainTileBatchSpriteBatch = null;
        _hasExtraTileBatchSpriteBatches = false;
        _extraTileBatchSpriteBatches = new ConditionalWeakTable<SpriteBatch, object>();
        _cachedPrimarySpriteBatch = null;
        _cachedPrimaryEntry = null;
        _spriteEffectCaches = new ConditionalWeakTable<SpriteBatch, SpriteEffectCacheEntry>();
        ClearActiveEffectTracking();
        EmptyFlushesSkippedCount = 0;
        PrepEffectAppliesSkippedCount = 0;
        CustomEffectAppliesSkippedCount = 0;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
