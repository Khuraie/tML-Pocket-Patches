using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.Drawing;
using Terraria.ID;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Eliminates the three performance bottlenecks in <see cref="TilePaintSystemV2"/> and lazy paint
/// preparation without changing any rendered pixels:
/// <list type="number">
/// <item>Bypasses <see cref="RenderTarget2D"/> duplication and identity Pass 0 GPU blits for unpainted
/// (<c>paintColor == 0</c>) tiles, walls, tree tops, and tree branches while preserving blooming herbs
/// and modded <see cref="PlantLoader"/> / <see cref="ModTree"/> / <see cref="ModPalmTree"/> textures.</item>
/// <item>Uses zero-boxing <see cref="IEquatable{T}"/> shadow caches for painted (<c>paintColor != 0</c>)
/// lookups so <c>TileVariationkey</c>, <c>WallVariationKey</c>, and <c>TreeFoliageVariantKey</c>
/// (which omit <c>IEquatable&lt;T&gt;</c> in vanilla/tML) no longer box on the managed heap per drawn tile.</item>
/// <item>Iterates <see cref="TileDrawing.PrepareForAreaDrawing"/> in column-major order with paint-first
/// checks when <c>prepareLazily</c> is true, avoiding cache misses and wasted tree-biome lookups on
/// unpainted tiles.</item>
/// </list>
/// </summary>
internal static class TilePaintFastPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate Texture2D? TryGetTileOrig(TilePaintSystemV2 self, int tileType, int tileStyle, int paintColor);
    private delegate Texture2D? TryGetTileHook(TryGetTileOrig orig, TilePaintSystemV2 self, int tileType, int tileStyle, int paintColor);

    private delegate Texture2D? TryGetWallOrig(TilePaintSystemV2 self, int wallType, int paintColor);
    private delegate Texture2D? TryGetWallHook(TryGetWallOrig orig, TilePaintSystemV2 self, int wallType, int paintColor);

    private delegate Texture2D? TryGetTreeFoliageOrig(TilePaintSystemV2 self, int treeTopIndex, int treeTopStyle, int paintColor);
    private delegate Texture2D? TryGetTreeFoliageHook(TryGetTreeFoliageOrig orig, TilePaintSystemV2 self, int treeTopIndex, int treeTopStyle, int paintColor);

    private delegate void ResetOrig(TilePaintSystemV2 self);
    private delegate void ResetHook(ResetOrig orig, TilePaintSystemV2 self);

    private delegate void PrepareForAreaDrawingOrig(TileDrawing self, int firstTileX, int lastTileX, int firstTileY, int lastTileY, bool prepareLazily);
    private delegate void PrepareForAreaDrawingHook(PrepareForAreaDrawingOrig orig, TileDrawing self, int firstTileX, int lastTileX, int firstTileY, int lastTileY, bool prepareLazily);

    private readonly struct FastTileKey : IEquatable<FastTileKey>
    {
        public readonly int Type;
        public readonly int Style;
        public readonly int Paint;

        public FastTileKey(int type, int style, int paint)
        {
            Type = type;
            Style = style;
            Paint = paint;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(FastTileKey other) =>
            Type == other.Type && Style == other.Style && Paint == other.Paint;

        public override bool Equals(object? obj) => obj is FastTileKey other && Equals(other);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int GetHashCode() => (((Type * 397) ^ Style) * 397) ^ Paint;
    }

    private readonly struct FastWallKey : IEquatable<FastWallKey>
    {
        public readonly int Type;
        public readonly int Paint;

        public FastWallKey(int type, int paint)
        {
            Type = type;
            Paint = paint;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(FastWallKey other) => Type == other.Type && Paint == other.Paint;

        public override bool Equals(object? obj) => obj is FastWallKey other && Equals(other);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int GetHashCode() => (Type * 397) ^ Paint;
    }

    private static readonly Dictionary<FastTileKey, TilePaintSystemV2.TileRenderTargetHolder> PaintedTiles = new();
    private static readonly Dictionary<FastWallKey, TilePaintSystemV2.WallRenderTargetHolder> PaintedWalls = new();
    private static readonly Dictionary<FastTileKey, TilePaintSystemV2.TreeTopRenderTargetHolder> PaintedTreeTops = new();
    private static readonly Dictionary<FastTileKey, TilePaintSystemV2.TreeBranchTargetHolder> PaintedTreeBranches = new();

    private static TilePaintSystemV2? _cachedOwner;
    private static Dictionary<int, int>? _plantStyleLimits;
    private static ulong[] _prepareTileSeenBits = Array.Empty<ulong>();
    private static ulong[] _prepareWallSeenBits = Array.Empty<ulong>();
    private static ulong[] _preparePaintedBuf = Array.Empty<ulong>();
    private static bool _hasPaintDictAccessors;
    private static bool _hasPrepareAreaAccessors;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_tilesRenders")]
    private static extern ref Dictionary<TilePaintSystemV2.TileVariationkey, TilePaintSystemV2.TileRenderTargetHolder> TilesRendersRef(TilePaintSystemV2 system);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_wallsRenders")]
    private static extern ref Dictionary<TilePaintSystemV2.WallVariationKey, TilePaintSystemV2.WallRenderTargetHolder> WallsRendersRef(TilePaintSystemV2 system);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_treeTopRenders")]
    private static extern ref Dictionary<TilePaintSystemV2.TreeFoliageVariantKey, TilePaintSystemV2.TreeTopRenderTargetHolder> TreeTopRendersRef(TilePaintSystemV2 system);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_treeBranchRenders")]
    private static extern ref Dictionary<TilePaintSystemV2.TreeFoliageVariantKey, TilePaintSystemV2.TreeBranchTargetHolder> TreeBranchRendersRef(TilePaintSystemV2 system);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_paintSystem")]
    private static extern ref TilePaintSystemV2 TileDrawingPaintSystemRef(TileDrawing drawing);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GetTreeBiome")]
    private static extern int CallGetTreeBiome(TileDrawing unused, int tileX, int tileY, int tileFrameX, int tileFrameY);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetPalmTreeBiome")]
    private static extern int CallGetPalmTreeBiome(TileDrawing drawing, int tileX, int tileY);

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        if (!config.TileBatching && !config.HotLoopPooling)
        {
            ResetState();
            return created;
        }

        ResetState();

        try
        {
            FieldInfo? plantLimitsField = typeof(PlantLoader).GetField("plantIdToStyleLimit", AnyFlags);
            _plantStyleLimits = plantLimitsField?.GetValue(null) as Dictionary<int, int>;
            _hasPaintDictAccessors = TryVerifyPaintDictLayout();
            _hasPrepareAreaAccessors = TryVerifyPrepareAreaLayout();

            var hookOrder = new DetourConfig("app.com.tmlpocket.perf.tilepaint", priority: 900);
            int paintHooks = 0;
            bool prepareHook = false;

            if (TryInstallHook(
                    created,
                    typeof(TilePaintSystemV2).GetMethod(nameof(TilePaintSystemV2.TryGetTileAndRequestIfNotReady), AnyFlags, null, new[] { typeof(int), typeof(int), typeof(int) }, null),
                    (TryGetTileHook)OnTryGetTile,
                    hookOrder))
            {
                paintHooks++;
            }

            if (TryInstallHook(
                    created,
                    typeof(TilePaintSystemV2).GetMethod(nameof(TilePaintSystemV2.TryGetWallAndRequestIfNotReady), AnyFlags, null, new[] { typeof(int), typeof(int) }, null),
                    (TryGetWallHook)OnTryGetWall,
                    hookOrder))
            {
                paintHooks++;
            }

            if (TryInstallHook(
                    created,
                    typeof(TilePaintSystemV2).GetMethod(nameof(TilePaintSystemV2.TryGetTreeTopAndRequestIfNotReady), AnyFlags, null, new[] { typeof(int), typeof(int), typeof(int) }, null),
                    (TryGetTreeFoliageHook)OnTryGetTreeTop,
                    hookOrder))
            {
                paintHooks++;
            }

            if (TryInstallHook(
                    created,
                    typeof(TilePaintSystemV2).GetMethod(nameof(TilePaintSystemV2.TryGetTreeBranchAndRequestIfNotReady), AnyFlags, null, new[] { typeof(int), typeof(int), typeof(int) }, null),
                    (TryGetTreeFoliageHook)OnTryGetTreeBranch,
                    hookOrder))
            {
                paintHooks++;
            }

            if (paintHooks > 0)
            {
                MethodInfo? resetMethod = typeof(TilePaintSystemV2).GetMethod(nameof(TilePaintSystemV2.Reset), AnyFlags, null, Type.EmptyTypes, null);
                if (resetMethod is not null)
                {
                    created.Add(new Hook(resetMethod, (ResetHook)OnReset, hookOrder));
                }
            }

            if (_hasPrepareAreaAccessors && TryInstallHook(
                    created,
                    typeof(TileDrawing).GetMethod(nameof(TileDrawing.PrepareForAreaDrawing), AnyFlags, null, new[] { typeof(int), typeof(int), typeof(int), typeof(int), typeof(bool) }, null),
                    (PrepareForAreaDrawingHook)OnPrepareForAreaDrawing,
                    hookOrder))
            {
                prepareHook = true;
            }

            if (created.Count > 0)
            {
                created.Insert(0, new StateResetDisposable());
                Console.WriteLine(
                    $"[MobilePerfTilePaint] Active: paintHooks={paintHooks}/4, " +
                    $"shadowCache={(_hasPaintDictAccessors ? "on" : "off")}, " +
                    $"columnMajorPrepare={(prepareHook ? "on" : "off")}.");
            }
            else
            {
                ResetState();
            }

            return created;
        }
        catch (Exception ex)
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }

            ResetState();
            Console.WriteLine($"[MobilePerfTilePaint] Skipped ({ex.Message}).");
            return Array.Empty<IDisposable>();
        }
    }

    private static bool TryInstallHook(List<IDisposable> created, MethodInfo? target, Delegate hookDelegate, DetourConfig config)
    {
        if (target is null)
        {
            return false;
        }

        IlInspectionResult inspection = IlConflictGuard.Inspect(target);
        if (inspection.HasExternalILHooks || inspection.HasExternalDetours)
        {
            return false;
        }

        created.Add(new Hook(target, hookDelegate, config));
        return true;
    }

    private static bool TryVerifyPaintDictLayout()
    {
        FieldInfo? tilesField = typeof(TilePaintSystemV2).GetField("_tilesRenders", AnyFlags);
        FieldInfo? wallsField = typeof(TilePaintSystemV2).GetField("_wallsRenders", AnyFlags);
        FieldInfo? topsField = typeof(TilePaintSystemV2).GetField("_treeTopRenders", AnyFlags);
        FieldInfo? branchesField = typeof(TilePaintSystemV2).GetField("_treeBranchRenders", AnyFlags);

        return tilesField?.FieldType == typeof(Dictionary<TilePaintSystemV2.TileVariationkey, TilePaintSystemV2.TileRenderTargetHolder>) &&
            wallsField?.FieldType == typeof(Dictionary<TilePaintSystemV2.WallVariationKey, TilePaintSystemV2.WallRenderTargetHolder>) &&
            topsField?.FieldType == typeof(Dictionary<TilePaintSystemV2.TreeFoliageVariantKey, TilePaintSystemV2.TreeTopRenderTargetHolder>) &&
            branchesField?.FieldType == typeof(Dictionary<TilePaintSystemV2.TreeFoliageVariantKey, TilePaintSystemV2.TreeBranchTargetHolder>);
    }

    private static bool TryVerifyPrepareAreaLayout()
    {
        FieldInfo? paintSystemField = typeof(TileDrawing).GetField("_paintSystem", AnyFlags);
        MethodInfo? treeBiomeMethod = typeof(TileDrawing).GetMethod("GetTreeBiome", AnyFlags, null, new[] { typeof(int), typeof(int), typeof(int), typeof(int) }, null);
        MethodInfo? palmBiomeMethod = typeof(TileDrawing).GetMethod("GetPalmTreeBiome", AnyFlags, null, new[] { typeof(int), typeof(int) }, null);

        return paintSystemField?.FieldType == typeof(TilePaintSystemV2) &&
            treeBiomeMethod is not null && treeBiomeMethod.IsStatic && treeBiomeMethod.ReturnType == typeof(int) &&
            palmBiomeMethod is not null && !palmBiomeMethod.IsStatic && palmBiomeMethod.ReturnType == typeof(int);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnsureOwner(TilePaintSystemV2 self)
    {
        if (!ReferenceEquals(_cachedOwner, self))
        {
            ClearShadowCaches();
            _cachedOwner = self;
        }
    }

    private static void OnReset(ResetOrig orig, TilePaintSystemV2 self)
    {
        if (ReferenceEquals(_cachedOwner, self))
        {
            ClearShadowCaches();
        }

        orig(self);
    }

    private static Texture2D? OnTryGetTile(TryGetTileOrig orig, TilePaintSystemV2 self, int tileType, int tileStyle, int paintColor)
    {
        if (paintColor == 0)
        {
            Asset<Texture2D>? asset = null;
            if (tileStyle != 0)
            {
                Dictionary<int, int>? limits = _plantStyleLimits;
                if (limits is not null && limits.TryGetValue(tileType, out int limit))
                {
                    int absStyle = tileStyle == int.MinValue ? int.MaxValue : Math.Abs(tileStyle);
                    if (limit <= absStyle)
                    {
                        asset = PlantLoader.GetTexture(tileType, absStyle - limit);
                    }
                }
            }

            if (asset is null)
            {
                Asset<Texture2D>[] tileAssets = TextureAssets.Tile;
                if ((uint)tileType < (uint)tileAssets.Length)
                {
                    asset = tileAssets[tileType];
                    if (asset is not null && !asset.IsLoaded)
                    {
                        Main.instance?.LoadTiles(tileType);
                    }
                }
            }

            if (asset is not null)
            {
                if (!asset.IsLoaded)
                {
                    asset.Wait?.Invoke();
                }

                if (asset.IsLoaded)
                {
                    return asset.Value;
                }
            }

            return orig(self, tileType, tileStyle, paintColor);
        }

        if (!_hasPaintDictAccessors)
        {
            return orig(self, tileType, tileStyle, paintColor);
        }

        EnsureOwner(self);
        var fastKey = new FastTileKey(tileType, tileStyle, paintColor);
        if (PaintedTiles.TryGetValue(fastKey, out TilePaintSystemV2.TileRenderTargetHolder? cachedHolder))
        {
            if (cachedHolder.IsReady)
            {
                return cachedHolder.Target;
            }

            return orig(self, tileType, tileStyle, paintColor);
        }

        Texture2D? result = orig(self, tileType, tileStyle, paintColor);
        if (result is not null)
        {
            var vanillaKey = new TilePaintSystemV2.TileVariationkey
            {
                TileType = tileType,
                TileStyle = tileStyle,
                PaintColor = paintColor,
            };
            Dictionary<TilePaintSystemV2.TileVariationkey, TilePaintSystemV2.TileRenderTargetHolder>? renders = TilesRendersRef(self);
            if (renders is not null && renders.TryGetValue(vanillaKey, out TilePaintSystemV2.TileRenderTargetHolder? holder) && holder is not null)
            {
                PaintedTiles[fastKey] = holder;
            }
        }

        return result;
    }

    private static Texture2D? OnTryGetWall(TryGetWallOrig orig, TilePaintSystemV2 self, int wallType, int paintColor)
    {
        if (paintColor == 0)
        {
            Asset<Texture2D>[] wallAssets = TextureAssets.Wall;
            if ((uint)wallType < (uint)wallAssets.Length)
            {
                Asset<Texture2D>? asset = wallAssets[wallType];
                if (asset is not null)
                {
                    if (!asset.IsLoaded)
                    {
                        Main.instance?.LoadWall(wallType);
                        asset.Wait?.Invoke();
                    }

                    if (asset.IsLoaded)
                    {
                        return asset.Value;
                    }
                }
            }

            return orig(self, wallType, paintColor);
        }

        if (!_hasPaintDictAccessors)
        {
            return orig(self, wallType, paintColor);
        }

        EnsureOwner(self);
        var fastKey = new FastWallKey(wallType, paintColor);
        if (PaintedWalls.TryGetValue(fastKey, out TilePaintSystemV2.WallRenderTargetHolder? cachedHolder))
        {
            if (cachedHolder.IsReady)
            {
                return cachedHolder.Target;
            }

            return orig(self, wallType, paintColor);
        }

        Texture2D? result = orig(self, wallType, paintColor);
        if (result is not null)
        {
            var vanillaKey = new TilePaintSystemV2.WallVariationKey
            {
                WallType = wallType,
                PaintColor = paintColor,
            };
            Dictionary<TilePaintSystemV2.WallVariationKey, TilePaintSystemV2.WallRenderTargetHolder>? renders = WallsRendersRef(self);
            if (renders is not null && renders.TryGetValue(vanillaKey, out TilePaintSystemV2.WallRenderTargetHolder? holder) && holder is not null)
            {
                PaintedWalls[fastKey] = holder;
            }
        }

        return result;
    }

    private static Texture2D? OnTryGetTreeTop(TryGetTreeFoliageOrig orig, TilePaintSystemV2 self, int treeTopIndex, int treeTopStyle, int paintColor)
    {
        if (paintColor == 0)
        {
            Texture2D? direct = TryResolveUnpaintedTreeFoliage(treeTopIndex, isBranch: false);
            return direct ?? orig(self, treeTopIndex, treeTopStyle, paintColor);
        }

        if (!_hasPaintDictAccessors)
        {
            return orig(self, treeTopIndex, treeTopStyle, paintColor);
        }

        EnsureOwner(self);
        var fastKey = new FastTileKey(treeTopIndex, treeTopStyle, paintColor);
        if (PaintedTreeTops.TryGetValue(fastKey, out TilePaintSystemV2.TreeTopRenderTargetHolder? cachedHolder))
        {
            if (cachedHolder.IsReady)
            {
                return cachedHolder.Target;
            }

            return orig(self, treeTopIndex, treeTopStyle, paintColor);
        }

        Texture2D? result = orig(self, treeTopIndex, treeTopStyle, paintColor);
        if (result is not null)
        {
            var vanillaKey = new TilePaintSystemV2.TreeFoliageVariantKey
            {
                TextureIndex = treeTopIndex,
                TextureStyle = treeTopStyle,
                PaintColor = paintColor,
            };
            Dictionary<TilePaintSystemV2.TreeFoliageVariantKey, TilePaintSystemV2.TreeTopRenderTargetHolder>? renders = TreeTopRendersRef(self);
            if (renders is not null && renders.TryGetValue(vanillaKey, out TilePaintSystemV2.TreeTopRenderTargetHolder? holder) && holder is not null)
            {
                PaintedTreeTops[fastKey] = holder;
            }
        }

        return result;
    }

    private static Texture2D? OnTryGetTreeBranch(TryGetTreeFoliageOrig orig, TilePaintSystemV2 self, int treeTopIndex, int treeTopStyle, int paintColor)
    {
        if (paintColor == 0)
        {
            Texture2D? direct = TryResolveUnpaintedTreeFoliage(treeTopIndex, isBranch: true);
            return direct ?? orig(self, treeTopIndex, treeTopStyle, paintColor);
        }

        if (!_hasPaintDictAccessors)
        {
            return orig(self, treeTopIndex, treeTopStyle, paintColor);
        }

        EnsureOwner(self);
        var fastKey = new FastTileKey(treeTopIndex, treeTopStyle, paintColor);
        if (PaintedTreeBranches.TryGetValue(fastKey, out TilePaintSystemV2.TreeBranchTargetHolder? cachedHolder))
        {
            if (cachedHolder.IsReady)
            {
                return cachedHolder.Target;
            }

            return orig(self, treeTopIndex, treeTopStyle, paintColor);
        }

        Texture2D? result = orig(self, treeTopIndex, treeTopStyle, paintColor);
        if (result is not null)
        {
            var vanillaKey = new TilePaintSystemV2.TreeFoliageVariantKey
            {
                TextureIndex = treeTopIndex,
                TextureStyle = treeTopStyle,
                PaintColor = paintColor,
            };
            Dictionary<TilePaintSystemV2.TreeFoliageVariantKey, TilePaintSystemV2.TreeBranchTargetHolder>? renders = TreeBranchRendersRef(self);
            if (renders is not null && renders.TryGetValue(vanillaKey, out TilePaintSystemV2.TreeBranchTargetHolder? holder) && holder is not null)
            {
                PaintedTreeBranches[fastKey] = holder;
            }
        }

        return result;
    }

    private static Texture2D? TryResolveUnpaintedTreeFoliage(int textureIndex, bool isBranch)
    {
        Asset<Texture2D>? asset;
        if (textureIndex >= ModTree.VanillaTopTextureCount)
        {
            int lookup = textureIndex - ModTree.VanillaTopTextureCount;
            ModTree? tree = PlantLoader.Get<ModTree>(TileID.Trees, lookup);
            asset = isBranch ? tree?.GetBranchTextures() : tree?.GetTopTextures();
        }
        else if (textureIndex < 0 && textureIndex > int.MinValue)
        {
            int lookup = -textureIndex;
            if ((lookup & 1) == 0)
            {
                asset = PlantLoader.Get<ModPalmTree>(TileID.PalmTree, lookup >> 1)?.GetTopTextures();
            }
            else
            {
                asset = PlantLoader.Get<ModPalmTree>(TileID.PalmTree, (lookup - 1) >> 1)?.GetOasisTopTextures();
            }
        }
        else
        {
            Asset<Texture2D>[] vanillaArr = isBranch ? TextureAssets.TreeBranch : TextureAssets.TreeTop;
            asset = (uint)textureIndex < (uint)vanillaArr.Length ? vanillaArr[textureIndex] : null;
        }

        if (asset is null)
        {
            Asset<Texture2D>[] fallbackArr = isBranch ? TextureAssets.TreeBranch : TextureAssets.TreeTop;
            asset = fallbackArr.Length > 0 ? fallbackArr[0] : null;
        }

        if (asset is null)
        {
            return null;
        }

        if (!asset.IsLoaded)
        {
            asset.Wait?.Invoke();
        }

        return asset.IsLoaded ? asset.Value : null;
    }

    private static void OnPrepareForAreaDrawing(
        PrepareForAreaDrawingOrig orig,
        TileDrawing self,
        int firstTileX,
        int lastTileX,
        int firstTileY,
        int lastTileY,
        bool prepareLazily)
    {
        if (!prepareLazily || !_hasPrepareAreaAccessors)
        {
            orig(self, firstTileX, lastTileX, firstTileY, lastTileY, prepareLazily);
            return;
        }

        TilePaintSystemV2? paintSystem = TileDrawingPaintSystemRef(self);
        Main? main = Main.instance;
        if (paintSystem is null || main is null)
        {
            orig(self, firstTileX, lastTileX, firstTileY, lastTileY, prepareLazily);
            return;
        }

        Tilemap tiles = Main.tile;
        int maxW = Math.Min(Main.maxTilesX, tiles.Width);
        int maxH = Math.Min(Main.maxTilesY, tiles.Height);
        if (maxW <= 0 || maxH <= 0)
        {
            return;
        }

        int startX = Math.Max(0, firstTileX - 2);
        int endX = Math.Min(maxW, lastTileX + 2);
        int startY = Math.Max(0, firstTileY);
        int endY = Math.Min(maxH, lastTileY + 4);
        if (startX >= endX || startY >= endY)
        {
            return;
        }

        Asset<Texture2D>[] tileAssets = TextureAssets.Tile;
        Asset<Texture2D>[] wallAssets = TextureAssets.Wall;
        TilePaintSystemV2.TileVariationkey tileKey = default;
        TilePaintSystemV2.WallVariationKey wallKey = default;

        // ABI v3 Rust NEON fast path: scans pinned TileData<T> at 4 tiles/iter, marks unique seen
        // tile/wall types in a compact bitset, and returns only painted tile/wall entries.
        if (NativeRenderKernels.IsTileDataV3Available &&
            tileAssets.Length > 0 &&
            wallAssets.Length > 0 &&
            endX <= 65536 &&
            endY <= 65536 &&
            NativeRenderKernels.TryGetTileDataPointers(tiles.Width, tiles.Height, out NativeRenderKernels.TileDataPointers td))
        {
            int tileWords = (tileAssets.Length + 63) >> 6;
            int wallWords = (wallAssets.Length + 63) >> 6;
            if (_prepareTileSeenBits.Length < tileWords)
            {
                _prepareTileSeenBits = new ulong[tileWords];
            }
            if (_prepareWallSeenBits.Length < wallWords)
            {
                _prepareWallSeenBits = new ulong[wallWords];
            }
            if (_preparePaintedBuf.Length < 1024)
            {
                _preparePaintedBuf = new ulong[1024];
            }

            int paintedCount = RunNativePrepareAreaScan(
                td,
                tiles.Height,
                startX,
                endX,
                startY,
                endY,
                tileAssets.Length,
                wallAssets.Length);
            if (paintedCount < 0)
            {
                int needed = Math.Max((endX - startX) * (endY - startY) * 2, 4096);
                if (_preparePaintedBuf.Length < needed)
                {
                    _preparePaintedBuf = new ulong[needed];
                    paintedCount = RunNativePrepareAreaScan(
                        td,
                        tiles.Height,
                        startX,
                        endX,
                        startY,
                        endY,
                        tileAssets.Length,
                        wallAssets.Length);
                }
            }

            if (paintedCount >= 0)
            {
                for (int w = 0; w < tileWords; w++)
                {
                    ulong bits = _prepareTileSeenBits[w];
                    while (bits != 0)
                    {
                        int bit = (int)ulong.TrailingZeroCount(bits);
                        int tileType = (w << 6) + bit;
                        if ((uint)tileType < (uint)tileAssets.Length && tileAssets[tileType] is { IsLoaded: false })
                        {
                            main.LoadTiles(tileType);
                        }
                        bits &= bits - 1;
                    }
                }

                for (int w = 0; w < wallWords; w++)
                {
                    ulong bits = _prepareWallSeenBits[w];
                    while (bits != 0)
                    {
                        int bit = (int)ulong.TrailingZeroCount(bits);
                        int wallType = (w << 6) + bit;
                        if ((uint)wallType < (uint)wallAssets.Length && wallAssets[wallType] is { IsLoaded: false })
                        {
                            main.LoadWall(wallType);
                        }
                        bits &= bits - 1;
                    }
                }

                ulong[] paintedBuf = _preparePaintedBuf;
                for (int i = 0; i < paintedCount; i++)
                {
                    ulong entry = paintedBuf[i];
                    int id = (int)((entry >> 32) & 0xFFFFu);
                    byte paint = (byte)((entry >> 48) & 0xFFu);
                    if ((entry >> 63) == 0)
                    {
                        int tileStyle = 0;
                        if (id == TileID.Trees)
                        {
                            int px = (int)(entry & 0xFFFFu);
                            int py = (int)((entry >> 16) & 0xFFFFu);
                            Tile t = tiles[px, py];
                            tileStyle = CallGetTreeBiome(null!, px, py, t.TileFrameX, t.TileFrameY);
                        }
                        else if (id == TileID.PalmTree)
                        {
                            int px = (int)(entry & 0xFFFFu);
                            int py = (int)((entry >> 16) & 0xFFFFu);
                            tileStyle = CallGetPalmTreeBiome(self, px, py);
                        }

                        tileKey.TileType = id;
                        tileKey.TileStyle = tileStyle;
                        tileKey.PaintColor = paint;
                        paintSystem.RequestTile(ref tileKey);
                    }
                    else
                    {
                        wallKey.WallType = id;
                        wallKey.PaintColor = paint;
                        paintSystem.RequestWall(ref wallKey);
                    }
                }

                return;
            }
        }

        // Column-major traversal matches Main.tile[x, y] memory layout, and checking paint color
        // before GetTreeBiome/GetPalmTreeBiome skips redundant biome queries on unpainted trees.
        for (int x = startX; x < endX; x++)
        {
            for (int y = startY; y < endY; y++)
            {
                Tile tile = tiles[x, y];
                if (tile.HasTile)
                {
                    ushort tileType = tile.TileType;
                    if ((uint)tileType < (uint)tileAssets.Length && tileAssets[tileType] is { IsLoaded: false })
                    {
                        main.LoadTiles(tileType);
                    }

                    byte tilePaint = tile.TileColor;
                    if (tilePaint != 0)
                    {
                        int tileStyle = tileType switch
                        {
                            TileID.Trees => CallGetTreeBiome(null!, x, y, tile.TileFrameX, tile.TileFrameY),
                            TileID.PalmTree => CallGetPalmTreeBiome(self, x, y),
                            _ => 0,
                        };
                        tileKey.TileType = tileType;
                        tileKey.TileStyle = tileStyle;
                        tileKey.PaintColor = tilePaint;
                        paintSystem.RequestTile(ref tileKey);
                    }
                }

                ushort wallType = tile.WallType;
                if (wallType != 0)
                {
                    if ((uint)wallType < (uint)wallAssets.Length && wallAssets[wallType] is { IsLoaded: false })
                    {
                        main.LoadWall(wallType);
                    }

                    byte wallPaint = tile.WallColor;
                    if (wallPaint != 0)
                    {
                        wallKey.WallType = wallType;
                        wallKey.PaintColor = wallPaint;
                        paintSystem.RequestWall(ref wallKey);
                    }
                }
            }
        }
    }

    private static void ClearShadowCaches()
    {
        PaintedTiles.Clear();
        PaintedWalls.Clear();
        PaintedTreeTops.Clear();
        PaintedTreeBranches.Clear();
    }

    private static unsafe int RunNativePrepareAreaScan(
        NativeRenderKernels.TileDataPointers td,
        int tileStrideY,
        int startX,
        int endX,
        int startY,
        int endY,
        int maxTileType,
        int maxWallType)
    {
        fixed (ulong* pTileBits = _prepareTileSeenBits)
        fixed (ulong* pWallBits = _prepareWallSeenBits)
        fixed (ulong* pPainted = _preparePaintedBuf)
        {
            var scanParams = new NativeRenderKernels.PrepareAreaParams
            {
                TileStates = td.TileStates,
                TileTypes = td.TileTypes,
                WallTypes = td.WallTypes,
                TileStrideY = tileStrideY,
                StartX = startX,
                EndX = endX,
                StartY = startY,
                EndY = endY,
                MaxTileType = maxTileType,
                MaxWallType = maxWallType,
                OutTileSeenBits = pTileBits,
                OutWallSeenBits = pWallBits,
            };

            return NativeRenderKernels.ScanPrepareArea(&scanParams, pPainted, _preparePaintedBuf.Length);
        }
    }

    private static void ResetState()
    {
        ClearShadowCaches();
        _cachedOwner = null;
        _plantStyleLimits = null;
        _prepareTileSeenBits = Array.Empty<ulong>();
        _prepareWallSeenBits = Array.Empty<ulong>();
        _preparePaintedBuf = Array.Empty<ulong>();
        _hasPaintDictAccessors = false;
        _hasPrepareAreaAccessors = false;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
