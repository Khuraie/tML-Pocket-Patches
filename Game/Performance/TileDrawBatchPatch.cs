using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent.Drawing;
using Terraria.Graphics;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.WorldBuilding;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Eliminates per-draw allocations, redundant dynamic-buffer stalls, and empty draw passes in
/// tile/wall/scene hot paths: avoids <see cref="GraphicsDevice.GetVertexBuffers"/> array allocation
/// inside <see cref="TileBatch"/> flush loops, upgrades <see cref="TileBatch"/> sorted buffer uploads
/// to <see cref="SetDataOptions.Discard"/>, skips empty <c>SpriteSortMode.Immediate</c> / deferred
/// passes in <see cref="TileDrawing"/>, guards <see cref="SceneMetrics"/> music-box dictionary probes,
/// and bypasses unhooked tile/wall loader callbacks (all IL edits guarded by
/// <see cref="IlConflictGuard"/>).
/// </summary>
public static class TileDrawBatchPatch
{
    private const BindingFlags AnyFlags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void TileDrawingNoArgOrig(TileDrawing self);
    private delegate void TileDrawingNoArgHook(TileDrawingNoArgOrig orig, TileDrawing self);

    private delegate void TileDrawingDrawCustomOrig(TileDrawing self, bool solidLayer);
    private delegate void TileDrawingDrawCustomHook(TileDrawingDrawCustomOrig orig, TileDrawing self, bool solidLayer);

    private delegate void ScanAndExportOrig(SceneMetrics self, SceneMetricsScanSettings settings);
    private delegate void ScanAndExportHook(ScanAndExportOrig orig, SceneMetrics self, SceneMetricsScanSettings settings);

    private static Func<TileBatch, GraphicsDevice>? _getTileBatchGraphicsDevice;
    private static Func<GraphicsDevice, VertexBufferBinding[]?>? _getDeviceVertexBufferBindings;
    private static Func<GraphicsDevice, int>? _getDeviceVertexBufferCount;

    private static Func<TileDrawing, Dictionary<Point, int>>? _getHatRackPositions;
    private static Func<TileDrawing, Dictionary<Point, int>>? _getDisplayDollPositions;
    private static Func<TileDrawing, int[]>? _getSpecialsCount;

    private static bool[] _tilePreDrawMask = Array.Empty<bool>();
    private static bool[] _tilePostDrawMask = Array.Empty<bool>();
    private static bool[] _tileDrawEffectsMask = Array.Empty<bool>();
    private static bool[] _tileModifyLightMask = Array.Empty<bool>();
    private static bool[] _tileNearbyEffectsMask = Array.Empty<bool>();
    private static bool[] _wallPreDrawMask = Array.Empty<bool>();
    private static bool[] _wallPostDrawMask = Array.Empty<bool>();
    private static bool[] _wallModifyLightMask = Array.Empty<bool>();
    private static bool[] _modMusicBoxMask = Array.Empty<bool>();
    private static Dictionary<int, Dictionary<int, int>>? _tileToMusic;
    private static bool _hasModMusicBoxes;
    private static bool _hasGlobalTilePreDraw;
    private static bool _hasGlobalTilePostDraw;
    private static bool _hasGlobalTileDrawEffects;
    private static bool _hasGlobalTileNearbyEffects = true;
    private static bool _hasGlobalWallPreDraw;
    private static bool _hasGlobalWallPostDraw;

    // ---- A2: SceneMetrics fast scan + safe 4-scan stationary cache ----
    private const byte SceneFlagBiomeSpecial = 1 << 0;
    private const byte SceneFlagVisualSpecial = 1 << 1;
    private const byte SceneFlagNearbyEffects = 1 << 2;
    private const byte SceneFlagDesertSand = 1 << 3;
    private const byte SceneFlagOreFinder = 1 << 4;
    private const int SceneMetricsStationaryMaxHits = 4;
    private const int SceneMetricsMaxCachedBiomeCoords = 512;
    private const int SceneMetricsMaxCachedVisualCoords = 256;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_tileCounts")]
    private static extern ref int[] SceneMetricsTileCountsRef(SceneMetrics self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_liquidCounts")]
    private static extern ref int[] SceneMetricsLiquidCountsRef(SceneMetrics self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_oreFinderTileLocations")]
    private static extern ref List<Point> SceneMetricsOreFinderListRef(SceneMetrics self);

    private static Action<SceneMetrics>? _sceneExportTileCountsToMain;
    private static Action<SceneMetrics>? _sceneUpdateOreFinderData;
    private static byte[] _sceneSpecialMask = Array.Empty<byte>();
    private static SceneMetrics? _smCachedInstance;
    private static bool _smCacheValid;
    private static bool _smCachedHasBiome;
    private static Rectangle _smCachedBiomeRect;
    private static bool _smCachedHasVisual;
    private static Rectangle _smCachedVisualRect;
    private static bool _smCachedScanOre;
    private static int _smCachedTileEpoch;
    private static int _smCacheHits;
    private static int[] _smTileCountsSnapshot = Array.Empty<int>();
    private static int[] _smLiquidCountsSnapshot = Array.Empty<int>();
    private static readonly List<Point> _smBiomeLiveCoords = new(64);
    private static readonly List<Point> _smVisualLiveCoords = new(32);
    private static readonly List<Point> _smOreLocationsSnapshot = new(128);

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
            int vbHooks = 0;
            int discardHooks = 0;
            int tileDrawingHooks = 0;

            if (TryEnsureTileBatchAccessors())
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

            GuardedHookResult sortedVbDiscardResult = IlConflictGuard.TryInstallILHook(
                "TileBatch.SortedDrawBatchDiscard",
                PerfPatchManager.Method(typeof(TileBatch), "SortedDrawBatch"),
                TryApplySortedVertexBufferDiscard,
                config: hookOrder);
            if (sortedVbDiscardResult.Hook is not null)
            {
                created.Add(sortedVbDiscardResult.Hook);
                discardHooks++;
            }

            GuardedHookResult sortedIbDiscardResult = IlConflictGuard.TryInstallILHook(
                "TileBatch.SortAndApplyIndexDataDiscard",
                typeof(TileBatch).GetMethod("SortAndApplyIndexData", AnyFlags),
                TryApplySortedIndexBufferDiscard,
                config: hookOrder);
            if (sortedIbDiscardResult.Hook is not null)
            {
                created.Add(sortedIbDiscardResult.Hook);
                discardHooks++;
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
            string sceneMetricsMode = SceneMetricsFastPathPatch.IsActive
                ? "off(native-rust)"
                : TryInstallSceneMetricsFastOrMusicGuard(created, hookOrder);
            bool solidTileBatchGuard = TryInstallSolidTileBatchSkip(created);

            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfTileBatch] Active: zeroAllocVb={vbHooks}/2, sortedDiscard={discardHooks}/2, " +
                $"emptyPassGuards={tileDrawingHooks}/3, loaderBitmasks={loaderMasks}/8, " +
                $"sceneMetrics={sceneMetricsMode}, solidTileBatchGuard={(solidTileBatchGuard ? "on" : "off")}.");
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

    internal static VertexBuffer GetBoundVertexBuffer(TileBatch self)
    {
        // Read slot 0 from GraphicsDevice directly so a mid-batch SpriteBatch/mod VB switch
        // is never overridden with tileBatch._spriteBatch.vertexBuffer.
        GraphicsDevice device = _getTileBatchGraphicsDevice!(self);
        if (_getDeviceVertexBufferBindings is not null && _getDeviceVertexBufferCount is not null)
        {
            VertexBufferBinding[]? bindings = _getDeviceVertexBufferBindings(device);
            if (bindings is not null && _getDeviceVertexBufferCount(device) > 0 && bindings.Length > 0)
            {
                return bindings[0].VertexBuffer;
            }
        }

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MayHaveWallPreDraw(int type) => _hasGlobalWallPreDraw || HasWallPreDraw(type);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MayHaveWallPostDraw(int type) => _hasGlobalWallPostDraw || HasWallPostDraw(type);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MayHaveTileDrawEffects(int type) => _hasGlobalTileDrawEffects || HasTileDrawEffects(type);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MayHaveTileDrawHooks(int type) =>
        _hasGlobalTilePreDraw || _hasGlobalTilePostDraw || _hasGlobalTileDrawEffects ||
        HasTilePreDraw(type) || HasTilePostDraw(type) || HasTileDrawEffects(type);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasTileModifyLight(int type)
    {
        bool[] mask = _tileModifyLightMask;
        return (uint)type >= (uint)mask.Length || mask[type];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasWallModifyLight(int type)
    {
        bool[] mask = _wallModifyLightMask;
        return (uint)type >= (uint)mask.Length || mask[type];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasTileNearbyEffects(int type)
    {
        bool[] mask = _tileNearbyEffectsMask;
        return (uint)type >= (uint)mask.Length || mask[type];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsPotentialModMusicBox(Tile tile)
    {
        if (!_hasModMusicBoxes || tile.TileFrameX != 36)
        {
            return false;
        }

        bool[] mask = _modMusicBoxMask;
        ushort type = tile.TileType;
        return (uint)type < (uint)mask.Length && mask[type];
    }

    internal static void SetVertexDataDiscard(
        VertexBuffer buffer,
        VertexPositionColorTexture[] data,
        int startIndex,
        int elementCount)
    {
        if (buffer is DynamicVertexBuffer dynamicBuffer)
        {
            dynamicBuffer.SetData(data, startIndex, elementCount, SetDataOptions.Discard);
        }
        else
        {
            buffer.SetData(data, startIndex, elementCount);
        }
    }

    internal static void SetVertexDataDiscard4Arg(
        VertexBuffer buffer,
        VertexPositionColorTexture[] data,
        int startIndex,
        int elementCount,
        SetDataOptions options)
    {
        if (buffer is DynamicVertexBuffer dynamicBuffer)
        {
            dynamicBuffer.SetData(
                data,
                startIndex,
                elementCount,
                options == SetDataOptions.None ? SetDataOptions.Discard : options);
        }
        else
        {
            buffer.SetData(data, startIndex, elementCount, options);
        }
    }

    internal static void SetIndexDataDiscard(
        IndexBuffer buffer,
        short[] data,
        int startIndex,
        int elementCount)
    {
        if (buffer is DynamicIndexBuffer dynamicBuffer)
        {
            dynamicBuffer.SetData(data, startIndex, elementCount, SetDataOptions.Discard);
        }
        else
        {
            buffer.SetData(data, startIndex, elementCount);
        }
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
                ref _tilePreDrawMask,
                out _hasGlobalTilePreDraw))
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
                ref _tilePostDrawMask,
                out _hasGlobalTilePostDraw))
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
                ref _tileDrawEffectsMask,
                out _hasGlobalTileDrawEffects))
        {
            installed++;
        }

        if (TryInstallWallLoaderBitmask(
                created,
                order,
                "WallLoader.PreDrawBitmask",
                nameof(WallLoader.PreDraw),
                new[] { typeof(int), typeof(int), typeof(int), typeof(SpriteBatch) },
                "HookPreDraw",
                nameof(ModWall.PreDraw),
                new[] { typeof(int), typeof(int), typeof(SpriteBatch) },
                nameof(HasWallPreDraw),
                returnsTrueOnSkip: true,
                ref _wallPreDrawMask,
                out _hasGlobalWallPreDraw))
        {
            installed++;
        }

        if (TryInstallWallLoaderBitmask(
                created,
                order,
                "WallLoader.PostDrawBitmask",
                nameof(WallLoader.PostDraw),
                new[] { typeof(int), typeof(int), typeof(int), typeof(SpriteBatch) },
                "HookPostDraw",
                nameof(ModWall.PostDraw),
                new[] { typeof(int), typeof(int), typeof(SpriteBatch) },
                nameof(HasWallPostDraw),
                returnsTrueOnSkip: false,
                ref _wallPostDrawMask,
                out _hasGlobalWallPostDraw))
        {
            installed++;
        }

        if (TryInstallTileLoaderBitmask(
                created,
                order,
                "TileLoader.ModifyLightBitmask",
                nameof(TileLoader.ModifyLight),
                new[] { typeof(int), typeof(int), typeof(int), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(), typeof(float).MakeByRefType() },
                "HookModifyLight",
                nameof(ModBlockType.ModifyLight),
                new[] { typeof(int), typeof(int), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(), typeof(float).MakeByRefType() },
                nameof(HasTileModifyLight),
                returnsTrueOnSkip: false,
                ref _tileModifyLightMask,
                out _,
                guardBeforeGetEntryOnGlobals: true))
        {
            installed++;
        }

        if (TryInstallWallLoaderBitmask(
                created,
                order,
                "WallLoader.ModifyLightBitmask",
                nameof(WallLoader.ModifyLight),
                new[] { typeof(int), typeof(int), typeof(int), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(), typeof(float).MakeByRefType() },
                "HookModifyLight",
                nameof(ModBlockType.ModifyLight),
                new[] { typeof(int), typeof(int), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(), typeof(float).MakeByRefType() },
                nameof(HasWallModifyLight),
                returnsTrueOnSkip: false,
                ref _wallModifyLightMask,
                out _))
        {
            installed++;
        }

        if (TryInstallTileLoaderBitmask(
                created,
                order,
                "TileLoader.NearbyEffectsBitmask",
                nameof(TileLoader.NearbyEffects),
                new[] { typeof(int), typeof(int), typeof(int), typeof(bool) },
                "HookNearbyEffects",
                nameof(ModTile.NearbyEffects),
                new[] { typeof(int), typeof(int), typeof(bool) },
                nameof(HasTileNearbyEffects),
                returnsTrueOnSkip: false,
                ref _tileNearbyEffectsMask,
                out _hasGlobalTileNearbyEffects))
        {
            installed++;
        }

        return installed;
    }

    [ThreadStatic]
    private static bool _solidTileBatchBegun;

    private static bool IsSafeSolidTileBatchDetour(string source) =>
        source.StartsWith("FargowiltasSouls:FargowiltasSouls.Common.Graphics.Layering.DrawAtLayerSystem.", StringComparison.Ordinal) ||
        source.StartsWith("FargowiltasSouls:FargowiltasSouls.Common.Graphics.Metaballs.MetaballSystem.", StringComparison.Ordinal);

    private static bool TryInstallSolidTileBatchSkip(List<IDisposable> created)
    {
        try
        {
            MethodInfo? target = typeof(Main).GetMethod("DoDraw_Tiles_Solid", AnyFlags, null, Type.EmptyTypes, null);
            if (target is null)
            {
                return false;
            }

            IlInspectionResult inspection = IlConflictGuard.Inspect(target);
            if (inspection.HasExternalILHooks)
            {
                return false;
            }
            foreach (string src in inspection.ExternalDetourSources)
            {
                if (!IsSafeSolidTileBatchDetour(src))
                {
                    return false;
                }
            }

            GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                "Main.DoDrawTilesSolidEmptyTileBatchSkip",
                target,
                TryApplySkipEmptySolidTileBatch,
                skipIfExternalILHook: true);
            if (res.Hook is not null)
            {
                created.Add(res.Hook);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfTileBatch] Skipped DoDraw_Tiles_Solid empty TileBatch guard ({ex.Message}).");
            return false;
        }
    }

    internal static bool TryApplySkipEmptySolidTileBatch(ILContext il)
    {
        MethodReference beginHelper = il.Import(PerfPatchManager.Method(
            typeof(TileDrawBatchPatch),
            nameof(BeginSolidTileBatchIfNeeded),
            typeof(TileBatch),
            typeof(RasterizerState),
            typeof(Matrix)));
        MethodReference endHelper = il.Import(PerfPatchManager.Method(
            typeof(TileDrawBatchPatch),
            nameof(EndSolidTileBatchIfNeeded),
            typeof(TileBatch)));

        int beginReplaced = 0;
        int endReplaced = 0;
        for (int i = 0; i < il.Instrs.Count; i++)
        {
            Mono.Cecil.Cil.Instruction ins = il.Instrs[i];
            if (ins.OpCode == CecilOpCodes.Callvirt &&
                ins.Operand is MethodReference mr &&
                mr.DeclaringType.FullName == typeof(TileBatch).FullName)
            {
                if (mr.Name == "Begin" && mr.Parameters.Count == 2 && beginReplaced == 0)
                {
                    ins.OpCode = CecilOpCodes.Call;
                    ins.Operand = beginHelper;
                    beginReplaced++;
                }
                else if (mr.Name == "End" && mr.Parameters.Count == 0 && endReplaced == 0)
                {
                    ins.OpCode = CecilOpCodes.Call;
                    ins.Operand = endHelper;
                    endReplaced++;
                }
            }
        }

        return beginReplaced == 1 && endReplaced == 1;
    }

    private static void BeginSolidTileBatchIfNeeded(TileBatch batch, RasterizerState rasterizer, Matrix transform)
    {
        if (Main.drawToScreen)
        {
            _solidTileBatchBegun = true;
            batch.Begin(rasterizer, transform);
            return;
        }

        _solidTileBatchBegun = false;
    }

    private static void EndSolidTileBatchIfNeeded(TileBatch batch)
    {
        if (_solidTileBatchBegun)
        {
            _solidTileBatchBegun = false;
            batch.End();
        }
    }

    private static string TryInstallSceneMetricsFastOrMusicGuard(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            FieldInfo? musicField = typeof(MusicLoader).GetField("tileToMusic", AnyFlags);
            if (musicField?.GetValue(null) is not Dictionary<int, Dictionary<int, int>> tileToMusic)
            {
                return "off";
            }

            _tileToMusic = tileToMusic;

            int maxTileType = Math.Max(TileLoader.TileCount, TileID.Count);
            bool hasEntries = false;
            foreach (int tileType in tileToMusic.Keys)
            {
                if (tileType >= 0)
                {
                    hasEntries = true;
                    if (tileType + 1 > maxTileType)
                    {
                        maxTileType = tileType + 1;
                    }
                }
            }

            bool[] mask = hasEntries ? new bool[maxTileType] : Array.Empty<bool>();
            if (hasEntries)
            {
                foreach (int tileType in tileToMusic.Keys)
                {
                    if ((uint)tileType < (uint)mask.Length)
                    {
                        mask[tileType] = true;
                    }
                }
            }

            _modMusicBoxMask = mask;
            _hasModMusicBoxes = hasEntries;

            MethodInfo? scanMethod = typeof(SceneMetrics).GetMethod(
                nameof(SceneMetrics.ScanAndExportToMain),
                AnyFlags,
                null,
                new[] { typeof(SceneMetricsScanSettings) },
                null);
            if (scanMethod is null)
            {
                return "off";
            }

            IlInspectionResult scanInspect = IlConflictGuard.Inspect(scanMethod);
            if (!scanInspect.HasExternalDetours && !scanInspect.HasExternalILHooks &&
                TryInstallSceneMetricsFastScan(created, order, scanMethod))
            {
                return _hasGlobalTileNearbyEffects ? "fast-no-cache" : "fast+cache";
            }

            GuardedHookResult result = IlConflictGuard.TryInstallILHook(
                "SceneMetrics.ModMusicBoxGuard",
                scanMethod,
                TryApplySceneMetricsMusicGuard,
                config: order);
            if (result.Hook is null)
            {
                _modMusicBoxMask = Array.Empty<bool>();
                _hasModMusicBoxes = false;
                return "off";
            }

            created.Add(result.Hook);
            return "music-il";
        }
        catch (Exception ex)
        {
            _modMusicBoxMask = Array.Empty<bool>();
            _hasModMusicBoxes = false;
            Console.WriteLine($"[MobilePerfTileBatch] Skipped SceneMetrics fast/guard ({ex.Message}).");
            return "off";
        }
    }

    private static bool TryInstallSceneMetricsFastScan(
        List<IDisposable> created, DetourConfig order, MethodInfo scanMethod)
    {
        try
        {
            Type smType = typeof(SceneMetrics);
            MethodInfo? exportCounts = smType.GetMethod("ExportTileCountsToMain", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? updateOre = smType.GetMethod("UpdateOreFinderData", AnyFlags, null, Type.EmptyTypes, null);
            if (exportCounts is null || updateOre is null ||
                smType.GetField("_tileCounts", AnyFlags)?.FieldType != typeof(int[]) ||
                smType.GetField("_liquidCounts", AnyFlags)?.FieldType != typeof(int[]) ||
                smType.GetField("_oreFinderTileLocations", AnyFlags)?.FieldType != typeof(List<Point>))
            {
                return false;
            }

            int tileCount = TileLoader.TileCount;
            if (tileCount <= 0)
            {
                return false;
            }

            byte[] mask = new byte[tileCount];
            int[] biomeSpecialIds = { 42, 49, 91, 215, 372, 405, 506, 646 };
            for (int i = 0; i < biomeSpecialIds.Length; i++)
            {
                int id = biomeSpecialIds[i];
                if ((uint)id < (uint)mask.Length) mask[id] |= SceneFlagBiomeSpecial;
            }

            int[] visualSpecialIds = { 139, 207, 410, 480, 509, 657, 658 };
            for (int i = 0; i < visualSpecialIds.Length; i++)
            {
                int id = visualSpecialIds[i];
                if ((uint)id < (uint)mask.Length) mask[id] |= SceneFlagVisualSpecial;
            }

            bool[] clocks = TileID.Sets.Clock;
            bool[] desertSand = TileID.Sets.isDesertBiomeSand;
            short[] orePriority = Main.tileOreFinderPriority;
            bool[] modMusic = _modMusicBoxMask;
            for (int t = 0; t < tileCount; t++)
            {
                if ((uint)t < (uint)clocks.Length && clocks[t]) mask[t] |= SceneFlagVisualSpecial;
                if (_hasModMusicBoxes && (uint)t < (uint)modMusic.Length && modMusic[t]) mask[t] |= SceneFlagVisualSpecial;
                if (HasTileNearbyEffects(t)) mask[t] |= SceneFlagNearbyEffects;
                if ((uint)t < (uint)desertSand.Length && desertSand[t]) mask[t] |= SceneFlagDesertSand;
                if ((uint)t < (uint)orePriority.Length && orePriority[t] != 0) mask[t] |= SceneFlagOreFinder;
            }

            _sceneExportTileCountsToMain = (Action<SceneMetrics>)Delegate.CreateDelegate(typeof(Action<SceneMetrics>), exportCounts);
            _sceneUpdateOreFinderData = (Action<SceneMetrics>)Delegate.CreateDelegate(typeof(Action<SceneMetrics>), updateOre);
            _sceneSpecialMask = mask;
            created.Add(new Hook(scanMethod, (ScanAndExportHook)OnScanAndExportToMain, order));
            return true;
        }
        catch (Exception ex)
        {
            _sceneExportTileCountsToMain = null;
            _sceneUpdateOreFinderData = null;
            _sceneSpecialMask = Array.Empty<byte>();
            Console.WriteLine($"[MobilePerfTileBatch] SceneMetrics fast scan skipped ({ex.Message}).");
            return false;
        }
    }

    private static void EvaluateBiomeSpecialTile(
        SceneMetrics self,
        Tile tile,
        ushort type,
        ref int waterCandles,
        ref int peaceCandles,
        ref int shadowCandles)
    {
        switch (type)
        {
            case 215:
                if (tile.TileFrameY < 36) self.HasCampfire = true;
                break;
            case 49:
                if (tile.TileFrameX < 18) waterCandles++;
                break;
            case 372:
                if (tile.TileFrameX < 18) peaceCandles++;
                break;
            case 646:
                if (tile.TileFrameX < 18) shadowCandles++;
                break;
            case 405:
                if (tile.TileFrameX < 54) self.HasCampfire = true;
                break;
            case 506:
                if (tile.TileFrameX < 72) self.HasCatBast = true;
                break;
            case 42:
                if (tile.TileFrameY >= 324 && tile.TileFrameY <= 358) self.HasHeartLantern = true;
                if (tile.TileFrameY >= 252 && tile.TileFrameY <= 286) self.HasStarInBottle = true;
                break;
            case 91:
                if (tile.TileFrameX >= 396 || tile.TileFrameY >= 54)
                {
                    int bannerId = tile.TileFrameX / 18 - 21;
                    for (int fy = tile.TileFrameY; fy >= 54; fy -= 54)
                    {
                        bannerId += 111;
                    }
                    int bannerItem = Item.BannerToItem(bannerId);
                    if (ItemID.Sets.BannerStrength.IndexInRange(bannerItem) &&
                        ItemID.Sets.BannerStrength[bannerItem].Enabled)
                    {
                        self.NPCBannerBuff[bannerId] = true;
                        self.hasBanner = true;
                    }
                }
                break;
        }
    }

    private static void EvaluateVisualSpecialTile(SceneMetrics self, Tile tile, ushort type)
    {
        if ((uint)type < (uint)TileID.Sets.Clock.Length && TileID.Sets.Clock[type])
        {
            self.HasClock = true;
        }

        switch (type)
        {
            case 139:
                if (tile.TileFrameX >= 36) self.ActiveMusicBox = tile.TileFrameY / 36;
                break;
            case 207:
                if (tile.TileFrameY >= 72)
                {
                    self.ActiveFountainColor = (tile.TileFrameX / 36) switch
                    {
                        0 => 0,
                        1 => 12,
                        2 => 3,
                        3 => 5,
                        4 => 2,
                        5 => 10,
                        6 => 4,
                        7 => 9,
                        8 => 8,
                        9 => 6,
                        _ => -1,
                    };
                }
                break;
            case 410:
                if (tile.TileFrameY >= 56) self.ActiveMonolithType = tile.TileFrameX / 36;
                break;
            case 509:
                if (tile.TileFrameY >= 56) self.ActiveMonolithType = 4;
                break;
            case 480:
                if (tile.TileFrameY >= 54) self.BloodMoonMonolith = true;
                break;
            case 657:
                if (tile.TileFrameY >= 54) self.EchoMonolith = true;
                break;
            case 658:
                self.ShimmerMonolithState = tile.TileFrameY / 54;
                break;
        }

        if (_hasModMusicBoxes && tile.TileFrameX == 36 &&
            (uint)type < (uint)_modMusicBoxMask.Length && _modMusicBoxMask[type] &&
            _tileToMusic is not null &&
            _tileToMusic.TryGetValue(type, out Dictionary<int, int>? byFrameY) &&
            byFrameY.TryGetValue(tile.TileFrameY, out int musicId))
        {
            self.ActiveMusicBox = musicId;
        }
    }

    private static void OnScanAndExportToMain(ScanAndExportOrig orig, SceneMetrics self, SceneMetricsScanSettings settings)
    {
        if (Main.dedServ || self is null || _sceneExportTileCountsToMain is null || _sceneUpdateOreFinderData is null)
        {
            orig(self!, settings);
            return;
        }

        int[] tileCounts = SceneMetricsTileCountsRef(self);
        int[] liquidCounts = SceneMetricsLiquidCountsRef(self);
        List<Point> oreLocations = SceneMetricsOreFinderListRef(self);
        byte[] specialMask = _sceneSpecialMask;
        if (tileCounts is null || liquidCounts is null || oreLocations is null || specialMask.Length < tileCounts.Length)
        {
            orig(self, settings);
            return;
        }

        bool hasBiome = settings.BiomeScanCenterPositionInWorld.HasValue;
        Rectangle biomeRect = default;
        if (hasBiome)
        {
            Point center = settings.BiomeScanCenterPositionInWorld!.Value.ToTileCoordinates();
            biomeRect = WorldUtils.ClampToWorld(new Rectangle(
                center.X - Main.buffScanAreaWidth / 2,
                center.Y - Main.buffScanAreaHeight / 2,
                Main.buffScanAreaWidth,
                Main.buffScanAreaHeight));
        }

        bool hasVisual = settings.VisualScanArea.HasValue;
        Rectangle visualRect = hasVisual ? WorldUtils.ClampToWorld(settings.VisualScanArea!.Value) : default;

        bool canUseCache = !_hasGlobalTileNearbyEffects && Liquid.numLiquid == 0 && RenderTargetCachePatch.IsRoundRobinManaged;
        int tileEpoch = RenderTargetCachePatch.WorldTileMutationEpoch;
        Tilemap tiles = Main.tile;

        // Stationary 4-scan cache: reuse tile/liquid counts while live-replaying the 0-20 cached
        // special & ModTile.NearbyEffects coordinates directly from Main.tile for 0-frame toggle latency.
        if (canUseCache &&
            _smCacheValid &&
            _smCacheHits < SceneMetricsStationaryMaxHits &&
            ReferenceEquals(self, _smCachedInstance) &&
            _smCachedHasBiome == hasBiome &&
            _smCachedBiomeRect == biomeRect &&
            _smCachedHasVisual == hasVisual &&
            _smCachedVisualRect == visualRect &&
            _smCachedScanOre == settings.ScanOreFinderData &&
            _smCachedTileEpoch == tileEpoch &&
            _smTileCountsSnapshot.Length == tileCounts.Length &&
            _smLiquidCountsSnapshot.Length == liquidCounts.Length)
        {
            _smCacheHits++;
            self.Reset();
            int waterCandles = 0, peaceCandles = 0, shadowCandles = 0;
            if (settings.ScanOreFinderData)
            {
                oreLocations.Clear();
                for (int i = 0; i < _smOreLocationsSnapshot.Count; i++)
                {
                    oreLocations.Add(_smOreLocationsSnapshot[i]);
                }
            }

            SystemLoader.ResetNearbyTileEffects();
            Array.Copy(_smTileCountsSnapshot, tileCounts, tileCounts.Length);
            Array.Copy(_smLiquidCountsSnapshot, liquidCounts, liquidCounts.Length);

            for (int i = 0; i < _smBiomeLiveCoords.Count; i++)
            {
                Point p = _smBiomeLiveCoords[i];
                Tile t = tiles[p.X, p.Y];
                if (!t.HasTile) continue;
                ushort type = t.TileType;
                byte flags = (uint)type < (uint)specialMask.Length ? specialMask[type] : (byte)(SceneFlagBiomeSpecial | SceneFlagNearbyEffects);
                if ((flags & SceneFlagBiomeSpecial) != 0)
                {
                    EvaluateBiomeSpecialTile(self, t, type, ref waterCandles, ref peaceCandles, ref shadowCandles);
                }
                if ((flags & SceneFlagNearbyEffects) != 0)
                {
                    TileLoader.NearbyEffects(p.X, p.Y, type, closer: false);
                }
            }

            for (int i = 0; i < _smVisualLiveCoords.Count; i++)
            {
                Point p = _smVisualLiveCoords[i];
                Tile t = tiles[p.X, p.Y];
                if (!t.HasTile) continue;
                ushort type = t.TileType;
                byte flags = (uint)type < (uint)specialMask.Length ? specialMask[type] : (byte)(SceneFlagVisualSpecial | SceneFlagNearbyEffects);
                if ((flags & SceneFlagVisualSpecial) != 0)
                {
                    EvaluateVisualSpecialTile(self, t, type);
                }
                if ((flags & SceneFlagNearbyEffects) != 0)
                {
                    TileLoader.NearbyEffects(p.X, p.Y, type, closer: true);
                }
            }

            self.WaterCandleCount = waterCandles;
            self.PeaceCandleCount = peaceCandles;
            self.ShadowCandleCount = shadowCandles;
            _sceneExportTileCountsToMain(self);
            self.CanPlayCreditsRoll = self.ActiveMusicBox == 85;
            if (settings.ScanOreFinderData)
            {
                _sceneUpdateOreFinderData(self);
            }
            SystemLoader.TileCountsAvailable(tileCounts);
            return;
        }

        // Full fast scan (no redundant tileRectangle.Contains checks; single byte-mask dispatch per tile).
        self.Reset();
        int numWater = 0, numPeace = 0, numShadow = 0;
        bool scanOre = settings.ScanOreFinderData;
        if (scanOre)
        {
            oreLocations.Clear();
        }
        SystemLoader.ResetNearbyTileEffects();

        bool recordCache = canUseCache;
        if (recordCache)
        {
            _smBiomeLiveCoords.Clear();
            _smVisualLiveCoords.Clear();
        }

        bool hasGlobalNearby = _hasGlobalTileNearbyEffects;
        if (hasBiome)
        {
            int left = biomeRect.Left, right = biomeRect.Right;
            int top = biomeRect.Top, bottom = biomeRect.Bottom;
            for (int i = left; i < right; i++)
            {
                for (int j = top; j < bottom; j++)
                {
                    Tile tile = tiles[i, j];
                    if (!tile.HasTile)
                    {
                        if (tile.LiquidAmount > 0)
                        {
                            liquidCounts[tile.LiquidType]++;
                        }
                        continue;
                    }

                    ushort type = tile.TileType;
                    byte flags = (uint)type < (uint)specialMask.Length ? specialMask[type] : (byte)0xFF;
                    if (flags == 0 && !hasGlobalNearby)
                    {
                        tileCounts[type]++;
                        continue;
                    }

                    if ((flags & SceneFlagDesertSand) == 0 || !WorldGen.oceanDepths(i, j))
                    {
                        tileCounts[type]++;
                    }

                    bool isSpecial = (flags & SceneFlagBiomeSpecial) != 0;
                    if (isSpecial)
                    {
                        EvaluateBiomeSpecialTile(self, tile, type, ref numWater, ref numPeace, ref numShadow);
                    }

                    if (scanOre && (flags & SceneFlagOreFinder) != 0)
                    {
                        oreLocations.Add(new Point(i, j));
                    }

                    bool isNearby = hasGlobalNearby || (flags & SceneFlagNearbyEffects) != 0;
                    if (isNearby)
                    {
                        TileLoader.NearbyEffects(i, j, type, closer: false);
                    }

                    if (recordCache && (isSpecial || (flags & SceneFlagNearbyEffects) != 0))
                    {
                        if (_smBiomeLiveCoords.Count < SceneMetricsMaxCachedBiomeCoords)
                        {
                            _smBiomeLiveCoords.Add(new Point(i, j));
                        }
                        else
                        {
                            recordCache = false;
                            _smBiomeLiveCoords.Clear();
                            _smVisualLiveCoords.Clear();
                        }
                    }
                }
            }
        }

        if (hasVisual)
        {
            int left = visualRect.Left, right = visualRect.Right;
            int top = visualRect.Top, bottom = visualRect.Bottom;
            for (int k = left; k < right; k++)
            {
                for (int l = top; l < bottom; l++)
                {
                    Tile tile2 = tiles[k, l];
                    if (!tile2.HasTile)
                    {
                        continue;
                    }

                    ushort type = tile2.TileType;
                    byte flags = (uint)type < (uint)specialMask.Length ? specialMask[type] : (byte)0xFF;
                    if ((flags & (SceneFlagVisualSpecial | SceneFlagNearbyEffects)) == 0 && !hasGlobalNearby)
                    {
                        continue;
                    }

                    bool isVisual = (flags & SceneFlagVisualSpecial) != 0;
                    if (isVisual)
                    {
                        EvaluateVisualSpecialTile(self, tile2, type);
                    }

                    bool isNearby = hasGlobalNearby || (flags & SceneFlagNearbyEffects) != 0;
                    if (isNearby)
                    {
                        TileLoader.NearbyEffects(k, l, type, closer: true);
                    }

                    if (recordCache && (isVisual || (flags & SceneFlagNearbyEffects) != 0))
                    {
                        if (_smVisualLiveCoords.Count < SceneMetricsMaxCachedVisualCoords)
                        {
                            _smVisualLiveCoords.Add(new Point(k, l));
                        }
                        else
                        {
                            recordCache = false;
                            _smBiomeLiveCoords.Clear();
                            _smVisualLiveCoords.Clear();
                        }
                    }
                }
            }
        }

        if (recordCache)
        {
            if (_smTileCountsSnapshot.Length != tileCounts.Length)
            {
                _smTileCountsSnapshot = new int[tileCounts.Length];
            }
            if (_smLiquidCountsSnapshot.Length != liquidCounts.Length)
            {
                _smLiquidCountsSnapshot = new int[liquidCounts.Length];
            }
            Array.Copy(tileCounts, _smTileCountsSnapshot, tileCounts.Length);
            Array.Copy(liquidCounts, _smLiquidCountsSnapshot, liquidCounts.Length);
            _smOreLocationsSnapshot.Clear();
            if (scanOre)
            {
                for (int i = 0; i < oreLocations.Count; i++) _smOreLocationsSnapshot.Add(oreLocations[i]);
            }
            _smCachedInstance = self;
            _smCachedHasBiome = hasBiome;
            _smCachedBiomeRect = biomeRect;
            _smCachedHasVisual = hasVisual;
            _smCachedVisualRect = visualRect;
            _smCachedScanOre = scanOre;
            _smCachedTileEpoch = tileEpoch;
            _smCacheHits = 0;
            _smCacheValid = true;
        }
        else
        {
            _smCacheValid = false;
        }

        self.WaterCandleCount = numWater;
        self.PeaceCandleCount = numPeace;
        self.ShadowCandleCount = numShadow;
        _sceneExportTileCountsToMain(self);
        self.CanPlayCreditsRoll = self.ActiveMusicBox == 85;
        if (scanOre)
        {
            _sceneUpdateOreFinderData(self);
        }
        SystemLoader.TileCountsAvailable(tileCounts);
    }

    internal static void OnWorldUnload()
    {
        _smCacheValid = false;
        _smCachedInstance = null;
        _smCacheHits = 0;
        _smBiomeLiveCoords.Clear();
        _smVisualLiveCoords.Clear();
        _smOreLocationsSnapshot.Clear();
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
        ref bool[] maskField,
        out bool hasGlobalHooksOut,
        bool guardBeforeGetEntryOnGlobals = false)
    {
        hasGlobalHooksOut = true;
        try
        {
            FieldInfo? hookField = typeof(TileLoader).GetField(globalHookFieldName, BindingFlags.Static | BindingFlags.NonPublic);
            if (hookField?.GetValue(null) is not Delegate[] globalHooks)
            {
                return false;
            }

            bool hasGlobalHooks = globalHooks.Length > 0;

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
                // PreDraw/PostDraw are declared on ModBlockType, so compare against GetBaseDefinition().
                if (impl is not null && impl.DeclaringType != impl.GetBaseDefinition().DeclaringType)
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
                il => hasGlobalHooks
                    ? TryEmitTypeMaskGuardWithGlobals(il, predicate, returnsTrueOnSkip, typeof(TileLoader), nameof(TileLoader.GetTile), globalHookFieldName, guardBeforeGetEntryOnGlobals)
                    : TryEmitTypeMaskGuardAtEntry(il, predicate, returnsTrueOnSkip),
                config: order);
            if (result.Hook is null)
            {
                maskField = Array.Empty<bool>();
                hasGlobalHooksOut = true;
                return false;
            }

            hasGlobalHooksOut = hasGlobalHooks;
            created.Add(result.Hook);
            return true;
        }
        catch (Exception ex)
        {
            maskField = Array.Empty<bool>();
            hasGlobalHooksOut = true;
            Console.WriteLine($"[MobilePerfTileBatch] Skipped {patchName} ({ex.Message}).");
            return false;
        }
    }

    private static bool TryInstallWallLoaderBitmask(
        List<IDisposable> created,
        DetourConfig order,
        string patchName,
        string loaderMethodName,
        Type[] loaderArgs,
        string globalHookFieldName,
        string modWallMethodName,
        Type[] modWallArgs,
        string predicateName,
        bool returnsTrueOnSkip,
        ref bool[] maskField,
        out bool hasGlobalHooksOut)
    {
        hasGlobalHooksOut = true;
        try
        {
            FieldInfo? hookField = typeof(WallLoader).GetField(globalHookFieldName, BindingFlags.Static | BindingFlags.NonPublic);
            if (hookField?.GetValue(null) is not Delegate[] globalHooks)
            {
                return false;
            }

            bool hasGlobalHooks = globalHooks.Length > 0;

            int wallCount = WallLoader.WallCount;
            if (wallCount <= 0)
            {
                return false;
            }

            var mask = new bool[wallCount];
            for (int w = WallID.Count; w < wallCount; w++)
            {
                ModWall? modWall = WallLoader.GetWall(w);
                if (modWall is null)
                {
                    continue;
                }

                MethodInfo? impl = modWall.GetType().GetMethod(modWallMethodName, AnyFlags, null, modWallArgs, null);
                if (impl is not null && impl.DeclaringType != impl.GetBaseDefinition().DeclaringType)
                {
                    mask[w] = true;
                }
            }

            MethodInfo? target = typeof(WallLoader).GetMethod(
                loaderMethodName,
                AnyFlags,
                null,
                loaderArgs,
                null);
            MethodInfo predicate = PerfPatchManager.Method(typeof(TileDrawBatchPatch), predicateName, typeof(int));

            maskField = mask;
            GuardedHookResult result = IlConflictGuard.TryInstallILHook(
                patchName,
                target,
                il => hasGlobalHooks
                    ? TryEmitTypeMaskGuardWithGlobals(il, predicate, returnsTrueOnSkip, typeof(WallLoader), nameof(WallLoader.GetWall), globalHookFieldName)
                    : TryEmitTypeMaskGuardAtEntry(il, predicate, returnsTrueOnSkip),
                config: order);
            if (result.Hook is null)
            {
                maskField = Array.Empty<bool>();
                hasGlobalHooksOut = true;
                return false;
            }

            hasGlobalHooksOut = hasGlobalHooks;
            created.Add(result.Hook);
            return true;
        }
        catch (Exception ex)
        {
            maskField = Array.Empty<bool>();
            hasGlobalHooksOut = true;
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

    internal static bool TryEmitTypeMaskGuardWithGlobals(
        ILContext il,
        MethodInfo predicate,
        bool returnsTrueOnSkip,
        Type loaderType,
        string getEntryMethodName,
        string globalHookFieldName,
        bool guardBeforeGetEntry = false)
    {
        if (il.Instrs.Count == 0)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        if (returnsTrueOnSkip)
        {
            // PreDraw runs Global hooks first, then calls GetTile/GetWall(type). Guard right before GetTile/GetWall.
            if (!cursor.TryGotoNext(
                    MoveType.Before,
                    i => i.MatchLdarg(2),
                    i => i.MatchCall(loaderType, getEntryMethodName)))
            {
                return false;
            }

            ILLabel continueLabel = cursor.DefineLabel();
            cursor.MoveAfterLabels();
            cursor.Emit(CecilOpCodes.Ldarg_2);
            cursor.Emit(CecilOpCodes.Call, il.Import(predicate));
            cursor.Emit(CecilOpCodes.Brtrue_S, continueLabel);
            cursor.Emit(CecilOpCodes.Ldc_I4_1);
            cursor.Emit(CecilOpCodes.Ret);
            cursor.MarkLabel(continueLabel);
            return true;
        }

        // PostDraw/DrawEffects/ModifyLight calls GetTile/GetWall(type) first, then loops ldsfld Hook*.
        // Skip only the ModTile/ModWall lookup when predicate(type) is false, jumping to the global loop.
        if (!cursor.TryGotoNext(
                MoveType.Before,
                i => i.MatchLdsfld(loaderType, globalHookFieldName)))
        {
            return false;
        }

        ILLabel globalLoopLabel = cursor.DefineLabel();
        cursor.MarkLabel(globalLoopLabel);

        cursor.Index = 0;
        if (guardBeforeGetEntry)
        {
            // Preserve leading early-return guards (e.g., Main.tileLighted[type] in TileLoader.ModifyLight).
            if (!cursor.TryGotoNext(
                    MoveType.Before,
                    i => i.MatchLdarg(2),
                    i => i.MatchCall(loaderType, getEntryMethodName)))
            {
                return false;
            }
        }

        cursor.MoveAfterLabels();
        cursor.Emit(CecilOpCodes.Ldarg_2);
        cursor.Emit(CecilOpCodes.Call, il.Import(predicate));
        cursor.Emit(CecilOpCodes.Brfalse_S, globalLoopLabel);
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

    internal static bool TryApplySortedVertexBufferDiscard(ILContext il) =>
        TryReplaceBufferSetData(
            il,
            expectedTypeName: typeof(VertexBuffer).FullName!,
            altTypeName: typeof(DynamicVertexBuffer).FullName!,
            expectedArgCount: 4,
            replacement: PerfPatchManager.Method(
                typeof(TileDrawBatchPatch),
                nameof(SetVertexDataDiscard4Arg),
                typeof(VertexBuffer),
                typeof(VertexPositionColorTexture[]),
                typeof(int),
                typeof(int),
                typeof(SetDataOptions))) ||
        TryReplaceBufferSetData(
            il,
            expectedTypeName: typeof(VertexBuffer).FullName!,
            altTypeName: typeof(DynamicVertexBuffer).FullName!,
            expectedArgCount: 3,
            replacement: PerfPatchManager.Method(
                typeof(TileDrawBatchPatch),
                nameof(SetVertexDataDiscard),
                typeof(VertexBuffer),
                typeof(VertexPositionColorTexture[]),
                typeof(int),
                typeof(int)));

    internal static bool TryApplySortedIndexBufferDiscard(ILContext il) =>
        TryReplaceBufferSetData(
            il,
            expectedTypeName: typeof(IndexBuffer).FullName!,
            altTypeName: typeof(DynamicIndexBuffer).FullName!,
            expectedArgCount: 3,
            replacement: PerfPatchManager.Method(
                typeof(TileDrawBatchPatch),
                nameof(SetIndexDataDiscard),
                typeof(IndexBuffer),
                typeof(short[]),
                typeof(int),
                typeof(int)));

    private static bool TryReplaceBufferSetData(
        ILContext il,
        string expectedTypeName,
        string altTypeName,
        int expectedArgCount,
        MethodInfo replacement)
    {
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.Before,
                instr => instr.OpCode == CecilOpCodes.Callvirt &&
                    instr.Operand is MethodReference mr &&
                    string.Equals(mr.Name, "SetData", StringComparison.Ordinal) &&
                    mr.Parameters.Count == expectedArgCount &&
                    mr.DeclaringType is not null &&
                    (string.Equals(mr.DeclaringType.FullName, expectedTypeName, StringComparison.Ordinal) ||
                     string.Equals(mr.DeclaringType.FullName, altTypeName, StringComparison.Ordinal))))
        {
            return false;
        }

        cursor.Next!.OpCode = CecilOpCodes.Call;
        cursor.Next.Operand = il.Import(replacement);
        return true;
    }

    internal static bool TryApplySceneMetricsMusicGuard(ILContext il)
    {
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.Before,
                i => i.MatchLdsfld(typeof(MusicLoader), "tileToMusic")))
        {
            return false;
        }

        int ldsfldIdx = cursor.Index;
        if (ldsfldIdx + 3 >= il.Instrs.Count)
        {
            return false;
        }

        Mono.Cecil.Cil.Instruction nextInstr = il.Instrs[ldsfldIdx + 1];
        if ((nextInstr.OpCode != CecilOpCodes.Ldloca && nextInstr.OpCode != CecilOpCodes.Ldloca_S) ||
            nextInstr.Operand is not Mono.Cecil.Cil.VariableDefinition tileVar ||
            !string.Equals(tileVar.VariableType.FullName, typeof(Tile).FullName, StringComparison.Ordinal))
        {
            return false;
        }

        // Locate the ContainsKey(...) + brfalse sequence immediately following ldsfld tileToMusic.
        int scanEnd = Math.Min(ldsfldIdx + 8, il.Instrs.Count - 1);
        Mono.Cecil.Cil.Instruction? branchInstr = null;
        for (int k = ldsfldIdx + 2; k < scanEnd; k++)
        {
            Mono.Cecil.Cil.Instruction cur = il.Instrs[k];
            if (cur.OpCode == CecilOpCodes.Callvirt &&
                cur.Operand is MethodReference mr &&
                string.Equals(mr.Name, "ContainsKey", StringComparison.Ordinal))
            {
                Mono.Cecil.Cil.Instruction maybeBranch = il.Instrs[k + 1];
                if (maybeBranch.OpCode == CecilOpCodes.Brfalse || maybeBranch.OpCode == CecilOpCodes.Brfalse_S)
                {
                    branchInstr = maybeBranch;
                    break;
                }
            }
        }

        if (branchInstr is null)
        {
            return false;
        }

        ILLabel skipLabel;
        if (branchInstr.Operand is ILLabel existingLabel)
        {
            skipLabel = existingLabel;
        }
        else if (branchInstr.Operand is Mono.Cecil.Cil.Instruction targetInstr)
        {
            var targetCursor = new ILCursor(il);
            targetCursor.Goto(targetInstr);
            skipLabel = targetCursor.MarkLabel();
        }
        else
        {
            return false;
        }

        // Mutate the ldsfld instruction in place so every incoming switch break label lands
        // on our fast guard before touching MusicLoader.tileToMusic.
        cursor.Index = ldsfldIdx;
        if (cursor.Next?.Operand is not FieldReference ldsfldField)
        {
            return false;
        }

        cursor.Next.OpCode = CecilOpCodes.Ldloc;
        cursor.Next.Operand = tileVar;
        cursor.Index++;
        cursor.Emit(
            CecilOpCodes.Call,
            il.Import(PerfPatchManager.Method(typeof(TileDrawBatchPatch), nameof(IsPotentialModMusicBox), typeof(Tile))));
        cursor.Emit(CecilOpCodes.Brfalse, skipLabel);
        cursor.Emit(CecilOpCodes.Ldsfld, ldsfldField);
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
        if (_getTileBatchGraphicsDevice is not null &&
            _getDeviceVertexBufferBindings is not null &&
            _getDeviceVertexBufferCount is not null)
        {
            return true;
        }

        FieldInfo? graphicsDeviceField = typeof(TileBatch).GetField("_graphicsDevice", AnyFlags);
        FieldInfo? bindingsField = typeof(GraphicsDevice).GetField("vertexBufferBindings", AnyFlags);
        FieldInfo? countField = typeof(GraphicsDevice).GetField("vertexBufferCount", AnyFlags);

        if (graphicsDeviceField is null ||
            bindingsField is null ||
            bindingsField.FieldType != typeof(VertexBufferBinding[]) ||
            countField is null ||
            countField.FieldType != typeof(int))
        {
            return false;
        }

        _getTileBatchGraphicsDevice = HotLoopPoolingPatch.CreateInstanceFieldGetter<TileBatch, GraphicsDevice>(graphicsDeviceField);
        _getDeviceVertexBufferBindings = HotLoopPoolingPatch.CreateInstanceFieldGetter<GraphicsDevice, VertexBufferBinding[]?>(bindingsField);
        _getDeviceVertexBufferCount = HotLoopPoolingPatch.CreateInstanceFieldGetter<GraphicsDevice, int>(countField);

        return _getTileBatchGraphicsDevice is not null &&
            _getDeviceVertexBufferBindings is not null &&
            _getDeviceVertexBufferCount is not null;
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

        _getHatRackPositions = HotLoopPoolingPatch.CreateInstanceFieldGetter<TileDrawing, Dictionary<Point, int>>(hatRackField);
        _getDisplayDollPositions = HotLoopPoolingPatch.CreateInstanceFieldGetter<TileDrawing, Dictionary<Point, int>>(displayDollField);
        _getSpecialsCount = HotLoopPoolingPatch.CreateInstanceFieldGetter<TileDrawing, int[]>(specialsCountField);
        return _getHatRackPositions is not null &&
            _getDisplayDollPositions is not null &&
            _getSpecialsCount is not null;
    }

    private static void ResetState()
    {
        _tilePreDrawMask = Array.Empty<bool>();
        _tilePostDrawMask = Array.Empty<bool>();
        _tileDrawEffectsMask = Array.Empty<bool>();
        _tileModifyLightMask = Array.Empty<bool>();
        _tileNearbyEffectsMask = Array.Empty<bool>();
        _wallPreDrawMask = Array.Empty<bool>();
        _wallPostDrawMask = Array.Empty<bool>();
        _wallModifyLightMask = Array.Empty<bool>();
        _modMusicBoxMask = Array.Empty<bool>();
        _tileToMusic = null;
        _hasModMusicBoxes = false;
        _hasGlobalTilePreDraw = false;
        _hasGlobalTilePostDraw = false;
        _hasGlobalTileDrawEffects = false;
        _hasGlobalTileNearbyEffects = true;
        _hasGlobalWallPreDraw = false;
        _hasGlobalWallPostDraw = false;
        _sceneExportTileCountsToMain = null;
        _sceneUpdateOreFinderData = null;
        _sceneSpecialMask = Array.Empty<byte>();
        _smTileCountsSnapshot = Array.Empty<int>();
        _smLiquidCountsSnapshot = Array.Empty<int>();
        OnWorldUnload();
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
