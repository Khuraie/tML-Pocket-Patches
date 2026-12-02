using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria.DataStructures;
using Terraria.GameContent.Drawing;
using Terraria.Graphics;
using Terraria.ID;
using Terraria.ModLoader;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Eliminates redundant GPU state breaks and per-draw allocations in tile-draw hot paths:
/// defers <see cref="TileBatch.Begin(SpriteSortMode, BlendState, SamplerState, DepthStencilState, RasterizerState, Effect, Matrix)"/>
/// render-state application until <see cref="TileBatch.End"/> actually has queued sprites,
/// avoids <see cref="GraphicsDevice.GetVertexBuffers"/> array allocation inside
/// <see cref="TileBatch"/> flush loops, and skips empty <c>SpriteSortMode.Immediate</c> /
/// deferred batches in <see cref="TileDrawing"/> (all IL edits guarded by <see cref="IlConflictGuard"/>).
/// </summary>
public static class TileDrawBatchPatch
{
    private const BindingFlags AnyFlags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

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

    private delegate void TileBatchEndOrig(TileBatch self);
    private delegate void TileBatchEndHook(TileBatchEndOrig orig, TileBatch self);

    private delegate void TileDrawingNoArgOrig(TileDrawing self);
    private delegate void TileDrawingNoArgHook(TileDrawingNoArgOrig orig, TileDrawing self);

    private delegate void TileDrawingDrawCustomOrig(TileDrawing self, bool solidLayer);
    private delegate void TileDrawingDrawCustomHook(TileDrawingDrawCustomOrig orig, TileDrawing self, bool solidLayer);

    private sealed class PendingBeginState
    {
        public bool HasPending;
        public SpriteSortMode SortMode;
        public BlendState? BlendState;
        public SamplerState? SamplerState;
        public DepthStencilState? DepthStencilState;
        public RasterizerState? RasterizerState;
        public Effect? Effect;
        public Matrix TransformationMatrix;
    }

    private static ConditionalWeakTable<TileBatch, PendingBeginState> _pendingBegins = new();

    private static Action<TileBatch, SpriteSortMode>? _setTileBatchSortMode;
    private static Func<TileBatch, SpriteBatch>? _getTileBatchSpriteBatch;
    private static Func<TileBatch, GraphicsDevice>? _getTileBatchGraphicsDevice;
    private static Func<TileBatch, int>? _getTileBatchLastGroupIndex;
    private static Func<TileBatch, IList>? _getTileBatchGroups;
    private static Func<object, int>? _getBatchGroupSpriteCount;
    private static Func<SpriteBatch, VertexBuffer>? _getSpriteBatchVertexBuffer;

    private static Func<TileDrawing, Dictionary<Point, int>>? _getHatRackPositions;
    private static Func<TileDrawing, Dictionary<Point, int>>? _getDisplayDollPositions;
    private static Func<TileDrawing, int[]>? _getSpecialsCount;

    private static bool[] _tilePreDrawMask = Array.Empty<bool>();
    private static bool[] _tilePostDrawMask = Array.Empty<bool>();
    private static bool[] _tileDrawEffectsMask = Array.Empty<bool>();
    private static bool[] _wallPreDrawMask = Array.Empty<bool>();
    private static bool[] _wallPostDrawMask = Array.Empty<bool>();

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        if (!config.TileBatching)
        {
            ResetState();
            return created;
        }

        ResetState();

        try
        {
            var hookOrder = new DetourConfig("app.com.tmlpocket.perf.tilebatch", priority: 900);
            bool deferredTileBatch = false;
            int vbHooks = 0;
            int tileDrawingHooks = 0;

            if (TryEnsureTileBatchAccessors())
            {
                MethodInfo beginMethod = PerfPatchManager.Method(
                    typeof(TileBatch),
                    nameof(TileBatch.Begin),
                    typeof(SpriteSortMode),
                    typeof(BlendState),
                    typeof(SamplerState),
                    typeof(DepthStencilState),
                    typeof(RasterizerState),
                    typeof(Effect),
                    typeof(Matrix));

                created.Add(new Hook(beginMethod, (TileBatchBeginHook)OnTileBatchBegin, hookOrder));
                created.Add(new Hook(
                    PerfPatchManager.Method(typeof(TileBatch), nameof(TileBatch.End)),
                    (TileBatchEndHook)OnTileBatchEnd,
                    hookOrder));
                deferredTileBatch = true;

                if (_getSpriteBatchVertexBuffer is not null)
                {
                    GuardedHookResult drawBatchResult = IlConflictGuard.TryInstallILHook(
                        "TileBatch.DrawBatchVertexBuffer",
                        PerfPatchManager.Method(typeof(TileBatch), "DrawBatch"),
                        TryApplyZeroAllocVertexBufferLookup,
                        config: hookOrder);
                    if (drawBatchResult.Hook is not null)
                    {
                        created.Add(drawBatchResult.Hook);
                        vbHooks++;
                    }

                    GuardedHookResult sortedDrawBatchResult = IlConflictGuard.TryInstallILHook(
                        "TileBatch.SortedDrawBatchVertexBuffer",
                        PerfPatchManager.Method(typeof(TileBatch), "SortedDrawBatch"),
                        TryApplyZeroAllocVertexBufferLookup,
                        config: hookOrder);
                    if (sortedDrawBatchResult.Hook is not null)
                    {
                        created.Add(sortedDrawBatchResult.Hook);
                        vbHooks++;
                    }
                }
            }

            if (TryEnsureTileDrawingAccessors())
            {
                MethodInfo hatRacksMethod = PerfPatchManager.Method(typeof(TileDrawing), "DrawEntities_HatRacks");
                GuardedHookResult hatRackResult = IlConflictGuard.TryInstallILHook(
                    "TileDrawing.SkipEmptyHatRacks",
                    hatRacksMethod,
                    TryApplySkipEmptyHatRacks,
                    fallback: () => new Hook(hatRacksMethod, (TileDrawingNoArgHook)OnDrawEntitiesHatRacksFallback, hookOrder),
                    config: hookOrder);
                if (hatRackResult.Hook is not null)
                {
                    created.Add(hatRackResult.Hook);
                    tileDrawingHooks++;
                }

                MethodInfo displayDollsMethod = PerfPatchManager.Method(typeof(TileDrawing), "DrawEntities_DisplayDolls");
                GuardedHookResult displayDollResult = IlConflictGuard.TryInstallILHook(
                    "TileDrawing.SkipEmptyDisplayDolls",
                    displayDollsMethod,
                    TryApplySkipEmptyDisplayDolls,
                    fallback: () => new Hook(displayDollsMethod, (TileDrawingNoArgHook)OnDrawEntitiesDisplayDollsFallback, hookOrder),
                    config: hookOrder);
                if (displayDollResult.Hook is not null)
                {
                    created.Add(displayDollResult.Hook);
                    tileDrawingHooks++;
                }

                MethodInfo drawCustomMethod = PerfPatchManager.Method(typeof(TileDrawing), "DrawCustom", typeof(bool));
                GuardedHookResult drawCustomResult = IlConflictGuard.TryInstallILHook(
                    "TileDrawing.SkipEmptyDrawCustom",
                    drawCustomMethod,
                    TryApplySkipEmptyDrawCustom,
                    fallback: () => new Hook(drawCustomMethod, (TileDrawingDrawCustomHook)OnDrawCustomFallback, hookOrder),
                    config: hookOrder);
                if (drawCustomResult.Hook is not null)
                {
                    created.Add(drawCustomResult.Hook);
                    tileDrawingHooks++;
                }
            }

            int loaderMasks = InstallLoaderDrawHookBitmasks(created, hookOrder);

            created.Add(new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfTileBatch] Active: deferBegin={(deferredTileBatch ? "on" : "off")}, " +
                $"zeroAllocVb={vbHooks}/2, emptyPassGuards={tileDrawingHooks}/3, loaderBitmasks={loaderMasks}/5.");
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

    internal static bool HasQueuedSprites(TileBatch self)
    {
        if (_getTileBatchLastGroupIndex is null || _getTileBatchGroups is null || _getBatchGroupSpriteCount is null)
        {
            return true;
        }

        int lastGroupIndex = _getTileBatchLastGroupIndex(self);
        if (lastGroupIndex > 0)
        {
            return true;
        }

        IList? groups = _getTileBatchGroups(self);
        if (groups is null || groups.Count == 0)
        {
            return false;
        }

        object? firstGroup = groups[0];
        return firstGroup is not null && _getBatchGroupSpriteCount(firstGroup) > 0;
    }

    internal static VertexBuffer GetBoundVertexBuffer(TileBatch self)
    {
        if (_getTileBatchSpriteBatch is not null && _getSpriteBatchVertexBuffer is not null)
        {
            SpriteBatch? spriteBatch = _getTileBatchSpriteBatch(self);
            if (spriteBatch is not null)
            {
                VertexBuffer? vb = _getSpriteBatchVertexBuffer(spriteBatch);
                if (vb is not null)
                {
                    return vb;
                }
            }
        }

        GraphicsDevice device = _getTileBatchGraphicsDevice!(self);
        return device.GetVertexBuffers()[0].VertexBuffer;
    }

    internal static bool HasHatRacks(TileDrawing self)
    {
        Dictionary<Point, int>? map = _getHatRackPositions?.Invoke(self);
        return map is null || map.Count > 0;
    }

    internal static bool HasDisplayDolls(TileDrawing self)
    {
        Dictionary<Point, int>? map = _getDisplayDollPositions?.Invoke(self);
        return map is null || map.Count > 0;
    }

    internal static bool HasCustomSpecialDraws(TileDrawing self, bool solidLayer)
    {
        int[]? counts = _getSpecialsCount?.Invoke(self);
        int index = solidLayer ? 14 : 13;
        return counts is null || (uint)index >= (uint)counts.Length || counts[index] > 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasTilePreDraw(int type)
    {
        bool[] mask = _tilePreDrawMask;
        return (uint)type >= (uint)mask.Length || mask[type];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasTilePostDraw(int type)
    {
        bool[] mask = _tilePostDrawMask;
        return (uint)type >= (uint)mask.Length || mask[type];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasTileDrawEffects(int type)
    {
        bool[] mask = _tileDrawEffectsMask;
        return (uint)type >= (uint)mask.Length || mask[type];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasWallPreDraw(int type)
    {
        bool[] mask = _wallPreDrawMask;
        return (uint)type >= (uint)mask.Length || mask[type];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasWallPostDraw(int type)
    {
        bool[] mask = _wallPostDrawMask;
        return (uint)type >= (uint)mask.Length || mask[type];
    }

    private static int InstallLoaderDrawHookBitmasks(List<IDisposable> created, DetourConfig order)
    {
        int installed = 0;

        if (TryInstallTileLoaderBitmask(
                created,
                order,
                "TileLoader.PreDrawBitmask",
                nameof(TileLoader.PreDraw),
                new[] { typeof(int), typeof(int), typeof(int), typeof(SpriteBatch) },
                "HookPreDraw",
                nameof(ModTile.PreDraw),
                new[] { typeof(int), typeof(int), typeof(SpriteBatch) },
                nameof(HasTilePreDraw),
                returnsTrueOnSkip: true,
                ref _tilePreDrawMask))
        {
            installed++;
        }

        if (TryInstallTileLoaderBitmask(
                created,
                order,
                "TileLoader.PostDrawBitmask",
                nameof(TileLoader.PostDraw),
                new[] { typeof(int), typeof(int), typeof(int), typeof(SpriteBatch) },
                "HookPostDraw",
                nameof(ModTile.PostDraw),
                new[] { typeof(int), typeof(int), typeof(SpriteBatch) },
                nameof(HasTilePostDraw),
                returnsTrueOnSkip: false,
                ref _tilePostDrawMask))
        {
            installed++;
        }

        if (TryInstallTileLoaderBitmask(
                created,
                order,
                "TileLoader.DrawEffectsBitmask",
                nameof(TileLoader.DrawEffects),
                new[] { typeof(int), typeof(int), typeof(int), typeof(SpriteBatch), typeof(TileDrawInfo).MakeByRefType() },
                "HookDrawEffects",
                nameof(ModTile.DrawEffects),
                new[] { typeof(int), typeof(int), typeof(SpriteBatch), typeof(TileDrawInfo).MakeByRefType() },
                nameof(HasTileDrawEffects),
                returnsTrueOnSkip: false,
                ref _tileDrawEffectsMask))
        {
            installed++;
        }

        if (TryInstallWallLoaderBitmask(
                created,
                order,
                "WallLoader.PreDrawBitmask",
                nameof(WallLoader.PreDraw),
                "HookPreDraw",
                nameof(ModWall.PreDraw),
                nameof(HasWallPreDraw),
                returnsTrueOnSkip: true,
                ref _wallPreDrawMask))
        {
            installed++;
        }

        if (TryInstallWallLoaderBitmask(
                created,
                order,
                "WallLoader.PostDrawBitmask",
                nameof(WallLoader.PostDraw),
                "HookPostDraw",
                nameof(ModWall.PostDraw),
                nameof(HasWallPostDraw),
                returnsTrueOnSkip: false,
                ref _wallPostDrawMask))
        {
            installed++;
        }

        return installed;
    }

    private static bool TryInstallTileLoaderBitmask(
        List<IDisposable> created,
        DetourConfig order,
        string patchName,
        string loaderMethodName,
        Type[] loaderArgs,
        string globalHookFieldName,
        string modTileMethodName,
        Type[] modTileArgs,
        string predicateName,
        bool returnsTrueOnSkip,
        ref bool[] maskField)
    {
        try
        {
            FieldInfo? hookField = typeof(TileLoader).GetField(globalHookFieldName, BindingFlags.Static | BindingFlags.NonPublic);
            if (hookField?.GetValue(null) is not Delegate[] globalHooks || globalHooks.Length > 0)
            {
                return false;
            }

            int tileCount = TileLoader.TileCount;
            if (tileCount <= 0)
            {
                return false;
            }

            var mask = new bool[tileCount];
            for (int t = TileID.Count; t < tileCount; t++)
            {
                ModTile? modTile = TileLoader.GetTile(t);
                if (modTile is null)
                {
                    continue;
                }

                MethodInfo? impl = modTile.GetType().GetMethod(modTileMethodName, AnyFlags, null, modTileArgs, null);
                if (impl is not null && impl.DeclaringType != typeof(ModTile))
                {
                    mask[t] = true;
                }
            }

            MethodInfo? target = typeof(TileLoader).GetMethod(loaderMethodName, AnyFlags, null, loaderArgs, null);
            MethodInfo predicate = PerfPatchManager.Method(typeof(TileDrawBatchPatch), predicateName, typeof(int));

            maskField = mask;
            GuardedHookResult result = IlConflictGuard.TryInstallILHook(
                patchName,
                target,
                il => TryEmitTypeMaskGuardAtEntry(il, predicate, returnsTrueOnSkip),
                config: order);
            if (result.Hook is null)
            {
                maskField = Array.Empty<bool>();
                return false;
            }

            created.Add(result.Hook);
            return true;
        }
        catch (Exception ex)
        {
            maskField = Array.Empty<bool>();
            Console.WriteLine($"[MobilePerfTileBatch] Skipped {patchName} ({ex.Message}).");
            return false;
        }
    }

    private static bool TryInstallWallLoaderBitmask(
        List<IDisposable> created,
        DetourConfig order,
        string patchName,
        string loaderMethodName,
        string globalHookFieldName,
        string modWallMethodName,
        string predicateName,
        bool returnsTrueOnSkip,
        ref bool[] maskField)
    {
        try
        {
            FieldInfo? hookField = typeof(WallLoader).GetField(globalHookFieldName, BindingFlags.Static | BindingFlags.NonPublic);
            if (hookField?.GetValue(null) is not Delegate[] globalHooks || globalHooks.Length > 0)
            {
                return false;
            }

            int wallCount = WallLoader.WallCount;
            if (wallCount <= 0)
            {
                return false;
            }

            var mask = new bool[wallCount];
            Type[] modWallArgs = new[] { typeof(int), typeof(int), typeof(SpriteBatch) };
            for (int w = WallID.Count; w < wallCount; w++)
            {
                ModWall? modWall = WallLoader.GetWall(w);
                if (modWall is null)
                {
                    continue;
                }

                MethodInfo? impl = modWall.GetType().GetMethod(modWallMethodName, AnyFlags, null, modWallArgs, null);
                if (impl is not null && impl.DeclaringType != typeof(ModWall))
                {
                    mask[w] = true;
                }
            }

            MethodInfo? target = typeof(WallLoader).GetMethod(
                loaderMethodName,
                AnyFlags,
                null,
                new[] { typeof(int), typeof(int), typeof(int), typeof(SpriteBatch) },
                null);
            MethodInfo predicate = PerfPatchManager.Method(typeof(TileDrawBatchPatch), predicateName, typeof(int));

            maskField = mask;
            GuardedHookResult result = IlConflictGuard.TryInstallILHook(
                patchName,
                target,
                il => TryEmitTypeMaskGuardAtEntry(il, predicate, returnsTrueOnSkip),
                config: order);
            if (result.Hook is null)
            {
                maskField = Array.Empty<bool>();
                return false;
            }

            created.Add(result.Hook);
            return true;
        }
        catch (Exception ex)
        {
            maskField = Array.Empty<bool>();
            Console.WriteLine($"[MobilePerfTileBatch] Skipped {patchName} ({ex.Message}).");
            return false;
        }
    }

    private static bool TryEmitTypeMaskGuardAtEntry(ILContext il, MethodInfo predicate, bool returnsTrueOnSkip)
    {
        if (il.Instrs.Count == 0)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        ILLabel continueLabel = cursor.DefineLabel();
        cursor.Index = 0;
        cursor.MoveAfterLabels();
        // Arg 2 is `int type` on TileLoader.{PreDraw,PostDraw,DrawEffects} and WallLoader.{PreDraw,PostDraw}.
        cursor.Emit(CecilOpCodes.Ldarg_2);
        cursor.Emit(CecilOpCodes.Call, il.Import(predicate));
        cursor.Emit(CecilOpCodes.Brtrue_S, continueLabel);
        if (returnsTrueOnSkip)
        {
            cursor.Emit(CecilOpCodes.Ldc_I4_1);
        }

        cursor.Emit(CecilOpCodes.Ret);
        cursor.MarkLabel(continueLabel);
        return true;
    }

    internal static bool TryApplyZeroAllocVertexBufferLookup(ILContext il)
    {
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.Before,
                i => i.MatchLdarg(0),
                i => i.MatchLdfld(typeof(TileBatch), "_graphicsDevice"),
                i => i.MatchCallvirt(typeof(GraphicsDevice), nameof(GraphicsDevice.GetVertexBuffers)),
                i => i.MatchLdcI4(0),
                i => i.OpCode == CecilOpCodes.Ldelema,
                i => i.MatchCall(typeof(VertexBufferBinding), "get_VertexBuffer")))
        {
            return false;
        }

        // Keep the leading `ldarg.0` intact (preserving any incoming labels) and replace
        // the 5 subsequent instructions with a direct call to GetBoundVertexBuffer(TileBatch).
        cursor.Index++;
        cursor.Next!.OpCode = CecilOpCodes.Call;
        cursor.Next.Operand = il.Import(PerfPatchManager.Method(typeof(TileDrawBatchPatch), nameof(GetBoundVertexBuffer), typeof(TileBatch)));
        cursor.Index++;
        cursor.RemoveRange(4);
        return true;
    }

    internal static bool TryApplySkipEmptyHatRacks(ILContext il) =>
        TryEmitEmptyGuardAtEntry(
            il,
            PerfPatchManager.Method(typeof(TileDrawBatchPatch), nameof(HasHatRacks), typeof(TileDrawing)),
            passArg1: false);

    internal static bool TryApplySkipEmptyDisplayDolls(ILContext il) =>
        TryEmitEmptyGuardAtEntry(
            il,
            PerfPatchManager.Method(typeof(TileDrawBatchPatch), nameof(HasDisplayDolls), typeof(TileDrawing)),
            passArg1: false);

    internal static bool TryApplySkipEmptyDrawCustom(ILContext il) =>
        TryEmitEmptyGuardAtEntry(
            il,
            PerfPatchManager.Method(typeof(TileDrawBatchPatch), nameof(HasCustomSpecialDraws), typeof(TileDrawing), typeof(bool)),
            passArg1: true);

    private static bool TryEmitEmptyGuardAtEntry(ILContext il, MethodInfo predicate, bool passArg1)
    {
        if (il.Instrs.Count == 0)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        if (!IlConflictGuard.HasExpectedPattern(
                il,
                i => i.MatchCallvirt(typeof(SpriteBatch), nameof(SpriteBatch.Begin))))
        {
            return false;
        }

        ILLabel continueLabel = cursor.DefineLabel();
        cursor.Index = 0;
        cursor.MoveAfterLabels();
        cursor.Emit(CecilOpCodes.Ldarg_0);
        if (passArg1)
        {
            cursor.Emit(CecilOpCodes.Ldarg_1);
        }

        cursor.Emit(CecilOpCodes.Call, il.Import(predicate));
        cursor.Emit(CecilOpCodes.Brtrue, continueLabel);
        cursor.Emit(CecilOpCodes.Ret);
        cursor.MarkLabel(continueLabel);
        return true;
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
        if (sortMode != SpriteSortMode.Deferred && sortMode != SpriteSortMode.Texture)
        {
            throw new NotImplementedException("TileBatch only supports SpriteSortMode.Deferred and SpriteSortMode.Texture.");
        }

        _setTileBatchSortMode!(self, sortMode);

        PendingBeginState pending = _pendingBegins.GetOrCreateValue(self);
        pending.HasPending = true;
        pending.SortMode = sortMode;
        pending.BlendState = blendState;
        pending.SamplerState = samplerState;
        pending.DepthStencilState = depthStencilState;
        pending.RasterizerState = rasterizerState;
        pending.Effect = effect;
        pending.TransformationMatrix = transformationMatrix;
    }

    private static void OnTileBatchEnd(TileBatchEndOrig orig, TileBatch self)
    {
        bool hasSprites = HasQueuedSprites(self);
        if (!hasSprites)
        {
            if (_pendingBegins.TryGetValue(self, out PendingBeginState? skipped))
            {
                skipped.HasPending = false;
                skipped.Effect = null;
            }

            return;
        }

        if (_pendingBegins.TryGetValue(self, out PendingBeginState? pending) && pending.HasPending)
        {
            pending.HasPending = false;
            Effect? effect = pending.Effect;
            pending.Effect = null;

            SpriteBatch spriteBatch = _getTileBatchSpriteBatch!(self);
            spriteBatch.Begin(
                pending.SortMode,
                pending.BlendState,
                pending.SamplerState,
                pending.DepthStencilState,
                pending.RasterizerState,
                effect,
                pending.TransformationMatrix);
            spriteBatch.End();
        }

        orig(self);
    }

    private static void OnDrawEntitiesHatRacksFallback(TileDrawingNoArgOrig orig, TileDrawing self)
    {
        if (HasHatRacks(self))
        {
            orig(self);
        }
    }

    private static void OnDrawEntitiesDisplayDollsFallback(TileDrawingNoArgOrig orig, TileDrawing self)
    {
        if (HasDisplayDolls(self))
        {
            orig(self);
        }
    }

    private static void OnDrawCustomFallback(TileDrawingDrawCustomOrig orig, TileDrawing self, bool solidLayer)
    {
        if (HasCustomSpecialDraws(self, solidLayer))
        {
            orig(self, solidLayer);
        }
    }

    private static bool TryEnsureTileBatchAccessors()
    {
        if (_setTileBatchSortMode is not null &&
            _getTileBatchSpriteBatch is not null &&
            _getTileBatchGraphicsDevice is not null &&
            _getTileBatchLastGroupIndex is not null &&
            _getTileBatchGroups is not null &&
            _getBatchGroupSpriteCount is not null)
        {
            return true;
        }

        FieldInfo? sortModeField = typeof(TileBatch).GetField("_sortMode", AnyFlags);
        FieldInfo? spriteBatchField = typeof(TileBatch).GetField("_spriteBatch", AnyFlags);
        FieldInfo? graphicsDeviceField = typeof(TileBatch).GetField("_graphicsDevice", AnyFlags);
        FieldInfo? lastGroupField = typeof(TileBatch).GetField("_lastBatchDrawGroupIndex", AnyFlags);
        FieldInfo? groupsField = typeof(TileBatch).GetField("_batchDrawGroups", AnyFlags);
        Type? groupType = typeof(TileBatch).GetNestedType("BatchDrawGroup", AnyFlags);
        FieldInfo? spriteCountField = groupType?.GetField("SpriteCount", AnyFlags);

        if (sortModeField is null ||
            spriteBatchField is null ||
            graphicsDeviceField is null ||
            lastGroupField is null ||
            groupsField is null ||
            groupType is null ||
            spriteCountField is null)
        {
            return false;
        }

        _setTileBatchSortMode = CreateInstanceFieldSetter<TileBatch, SpriteSortMode>(sortModeField);
        _getTileBatchSpriteBatch = CreateInstanceFieldGetter<TileBatch, SpriteBatch>(spriteBatchField);
        _getTileBatchGraphicsDevice = CreateInstanceFieldGetter<TileBatch, GraphicsDevice>(graphicsDeviceField);
        _getTileBatchLastGroupIndex = CreateInstanceFieldGetter<TileBatch, int>(lastGroupField);
        _getTileBatchGroups = CreateInstanceFieldGetter<TileBatch, IList>(groupsField);
        _getBatchGroupSpriteCount = CreateBoxedObjectFieldGetter<int>(groupType, spriteCountField);

        FieldInfo? vbField = typeof(SpriteBatch).GetField("vertexBuffer", AnyFlags);
        if (vbField is not null && typeof(VertexBuffer).IsAssignableFrom(vbField.FieldType))
        {
            _getSpriteBatchVertexBuffer = CreateInstanceFieldGetter<SpriteBatch, VertexBuffer>(vbField);
        }

        return _setTileBatchSortMode is not null &&
            _getTileBatchSpriteBatch is not null &&
            _getTileBatchGraphicsDevice is not null &&
            _getTileBatchLastGroupIndex is not null &&
            _getTileBatchGroups is not null &&
            _getBatchGroupSpriteCount is not null;
    }

    private static bool TryEnsureTileDrawingAccessors()
    {
        if (_getHatRackPositions is not null &&
            _getDisplayDollPositions is not null &&
            _getSpecialsCount is not null)
        {
            return true;
        }

        FieldInfo? hatRackField = typeof(TileDrawing).GetField("_hatRackTileEntityPositions", AnyFlags);
        FieldInfo? displayDollField = typeof(TileDrawing).GetField("_displayDollTileEntityPositions", AnyFlags);
        FieldInfo? specialsCountField = typeof(TileDrawing).GetField("_specialsCount", AnyFlags);

        if (hatRackField is null || displayDollField is null || specialsCountField is null)
        {
            return false;
        }

        _getHatRackPositions = CreateInstanceFieldGetter<TileDrawing, Dictionary<Point, int>>(hatRackField);
        _getDisplayDollPositions = CreateInstanceFieldGetter<TileDrawing, Dictionary<Point, int>>(displayDollField);
        _getSpecialsCount = CreateInstanceFieldGetter<TileDrawing, int[]>(specialsCountField);
        return _getHatRackPositions is not null &&
            _getDisplayDollPositions is not null &&
            _getSpecialsCount is not null;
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

    private static Action<TOwner, TField>? CreateInstanceFieldSetter<TOwner, TField>(FieldInfo field)
    {
        try
        {
            var dm = new DynamicMethod(
                $"SetField_{typeof(TOwner).Name}_{field.Name}",
                typeof(void),
                new[] { typeof(TOwner), typeof(TField) },
                typeof(TOwner),
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(EmitOpCodes.Ldarg_0);
            il.Emit(EmitOpCodes.Ldarg_1);
            il.Emit(EmitOpCodes.Stfld, field);
            il.Emit(EmitOpCodes.Ret);
            return dm.CreateDelegate<Action<TOwner, TField>>();
        }
        catch
        {
            return null;
        }
    }

    private static Func<object, TField>? CreateBoxedObjectFieldGetter<TField>(Type ownerType, FieldInfo field)
    {
        try
        {
            var dm = new DynamicMethod(
                $"GetObjField_{ownerType.Name}_{field.Name}",
                typeof(TField),
                new[] { typeof(object) },
                ownerType,
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(EmitOpCodes.Ldarg_0);
            il.Emit(EmitOpCodes.Castclass, ownerType);
            il.Emit(EmitOpCodes.Ldfld, field);
            il.Emit(EmitOpCodes.Ret);
            return dm.CreateDelegate<Func<object, TField>>();
        }
        catch
        {
            return null;
        }
    }

    private static void ResetState()
    {
        _pendingBegins = new ConditionalWeakTable<TileBatch, PendingBeginState>();
        _tilePreDrawMask = Array.Empty<bool>();
        _tilePostDrawMask = Array.Empty<bool>();
        _tileDrawEffectsMask = Array.Empty<bool>();
        _wallPreDrawMask = Array.Empty<bool>();
        _wallPostDrawMask = Array.Empty<bool>();
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
