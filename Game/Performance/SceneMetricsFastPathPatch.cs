using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.WorldBuilding;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Accelerates <see cref="SceneMetrics.ScanAndExportToMain"/> using the ABI v3 Rust NEON
/// <c>tml_perf_scene_metrics_scan</c> kernel over tModLoader's pinned <c>TileData&lt;T&gt;</c>
/// buffers. Both the biome/buff tile scan (~21k tiles) and visual/music/monolith scan (~15k tiles)
/// run in a single native P/Invoke that directly accumulates <c>_tileCounts</c>,
/// <c>_liquidCounts</c>, candles, and campfire/bast/lantern/star-in-bottle flags while emitting
/// only the tiny list of banners, ore-finder tiles, modded <c>NearbyEffects</c> tiles, and
/// visual special tiles back to C#.
/// Guarded by <see cref="IlConflictGuard"/> so any external mod detour/IL hook takes precedence.
/// </summary>
internal static class SceneMetricsFastPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void ScanAndExportOrig(SceneMetrics self, SceneMetricsScanSettings settings);
    private delegate void ScanAndExportHook(ScanAndExportOrig orig, SceneMetrics self, SceneMetricsScanSettings settings);

    private static readonly int[] VanillaVisualSpecialTiles = { 139, 207, 410, 480, 509, 657, 658 };

    private static byte[] _biomeNearbyMask = Array.Empty<byte>();
    private static byte[] _visualInterestMask = Array.Empty<byte>();
    private static Dictionary<int, Dictionary<int, int>>? _tileToMusic;
    private static bool _hasGlobalNearby;

    private static uint[] _bannersBuf = Array.Empty<uint>();
    private static uint[] _oresBuf = Array.Empty<uint>();
    private static uint[] _biomeNearbyBuf = Array.Empty<uint>();
    private static uint[] _visualEventsBuf = Array.Empty<uint>();

    internal static bool IsActive { get; private set; }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Reset")]
    private static extern void CallReset(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ExportTileCountsToMain")]
    private static extern void CallExportTileCountsToMain(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "UpdateOreFinderData")]
    private static extern void CallUpdateOreFinderData(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_tileCounts")]
    private static extern ref int[] TileCountsRef(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_liquidCounts")]
    private static extern ref int[] LiquidCountsRef(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_oreFinderTileLocations")]
    private static extern ref List<Point> OreFinderLocationsRef(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<HasCampfire>k__BackingField")]
    private static extern ref bool HasCampfireRef(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<HasCatBast>k__BackingField")]
    private static extern ref bool HasCatBastRef(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<HasHeartLantern>k__BackingField")]
    private static extern ref bool HasHeartLanternRef(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<HasStarInBottle>k__BackingField")]
    private static extern ref bool HasStarInBottleRef(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<HasClock>k__BackingField")]
    private static extern ref bool HasClockRef(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<ActiveMusicBox>k__BackingField")]
    private static extern ref int ActiveMusicBoxRef(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<ActiveFountainColor>k__BackingField")]
    private static extern ref int ActiveFountainColorRef(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<ActiveMonolithType>k__BackingField")]
    private static extern ref int ActiveMonolithTypeRef(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<BloodMoonMonolith>k__BackingField")]
    private static extern ref bool BloodMoonMonolithRef(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<EchoMonolith>k__BackingField")]
    private static extern ref bool EchoMonolithRef(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<ShimmerMonolithState>k__BackingField")]
    private static extern ref int ShimmerMonolithStateRef(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<WaterCandleCount>k__BackingField")]
    private static extern ref int WaterCandleCountRef(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<PeaceCandleCount>k__BackingField")]
    private static extern ref int PeaceCandleCountRef(SceneMetrics metrics);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<ShadowCandleCount>k__BackingField")]
    private static extern ref int ShadowCandleCountRef(SceneMetrics metrics);

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        ResetState();

        if (!config.HotLoopPooling || !NativeRenderKernels.IsTileDataV3Available)
        {
            return created;
        }

        try
        {
            MethodInfo? scanMethod = typeof(SceneMetrics).GetMethod(
                nameof(SceneMetrics.ScanAndExportToMain),
                AnyFlags,
                null,
                new[] { typeof(SceneMetricsScanSettings) },
                null);
            MethodInfo? oceanDepths = typeof(WorldGen).GetMethod(
                nameof(WorldGen.oceanDepths),
                AnyFlags,
                null,
                new[] { typeof(int), typeof(int) },
                null);

            if (scanMethod is null ||
                oceanDepths is null ||
                !IsUnhooked(scanMethod) ||
                !IsUnhooked(oceanDepths) ||
                !VerifyExpectedMembers())
            {
                return created;
            }

            BuildTileMasks();

            var order = new DetourConfig("app.com.tmlpocket.perf.scenemetrics", priority: 895);
            created.Add(new StateResetDisposable());
            created.Add(new Hook(scanMethod, (ScanAndExportHook)OnScanAndExportToMain, order));
            IsActive = true;

            Console.WriteLine(
                $"[MobilePerfSceneMetrics] Active: rust-neon (globalNearby={(_hasGlobalNearby ? "yes" : "no")}, " +
                $"modMusicBoxes={(_tileToMusic?.Count ?? 0)}).");
            return created;
        }
        catch (Exception ex)
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }

            ResetState();
            Console.WriteLine($"[MobilePerfSceneMetrics] Skipped ({ex.Message}).");
            return Array.Empty<IDisposable>();
        }
    }

    private static bool VerifyExpectedMembers()
    {
        Type sm = typeof(SceneMetrics);
        return sm.GetMethod("Reset", AnyFlags, null, Type.EmptyTypes, null) is not null &&
               sm.GetMethod("ExportTileCountsToMain", AnyFlags, null, Type.EmptyTypes, null) is not null &&
               sm.GetMethod("UpdateOreFinderData", AnyFlags, null, Type.EmptyTypes, null) is not null &&
               sm.GetField("_tileCounts", AnyFlags)?.FieldType == typeof(int[]) &&
               sm.GetField("_liquidCounts", AnyFlags)?.FieldType == typeof(int[]) &&
               sm.GetField("_oreFinderTileLocations", AnyFlags)?.FieldType == typeof(List<Point>) &&
               sm.GetField("<HasCampfire>k__BackingField", AnyFlags)?.FieldType == typeof(bool) &&
               sm.GetField("<HasCatBast>k__BackingField", AnyFlags)?.FieldType == typeof(bool) &&
               sm.GetField("<HasHeartLantern>k__BackingField", AnyFlags)?.FieldType == typeof(bool) &&
               sm.GetField("<HasStarInBottle>k__BackingField", AnyFlags)?.FieldType == typeof(bool) &&
               sm.GetField("<HasClock>k__BackingField", AnyFlags)?.FieldType == typeof(bool) &&
               sm.GetField("<ActiveMusicBox>k__BackingField", AnyFlags)?.FieldType == typeof(int) &&
               sm.GetField("<ActiveFountainColor>k__BackingField", AnyFlags)?.FieldType == typeof(int) &&
               sm.GetField("<ActiveMonolithType>k__BackingField", AnyFlags)?.FieldType == typeof(int) &&
               sm.GetField("<BloodMoonMonolith>k__BackingField", AnyFlags)?.FieldType == typeof(bool) &&
               sm.GetField("<EchoMonolith>k__BackingField", AnyFlags)?.FieldType == typeof(bool) &&
               sm.GetField("<ShimmerMonolithState>k__BackingField", AnyFlags)?.FieldType == typeof(int) &&
               sm.GetField("<WaterCandleCount>k__BackingField", AnyFlags)?.FieldType == typeof(int) &&
               sm.GetField("<PeaceCandleCount>k__BackingField", AnyFlags)?.FieldType == typeof(int) &&
               sm.GetField("<ShadowCandleCount>k__BackingField", AnyFlags)?.FieldType == typeof(int);
    }

    private static void BuildTileMasks()
    {
        FieldInfo? nearbyField = typeof(TileLoader).GetField("HookNearbyEffects", BindingFlags.Static | BindingFlags.NonPublic);
        _hasGlobalNearby = nearbyField?.GetValue(null) is not Delegate[] globalHooks || globalHooks.Length > 0;

        int tileCount = Math.Max(TileLoader.TileCount, TileID.Count);
        int maskLen = Math.Max(tileCount, 700);
        var biomeNearby = new byte[maskLen];
        var visualInterest = new byte[maskLen];

        Type[] nearbyArgs = { typeof(int), typeof(int), typeof(bool) };
        for (int t = TileID.Count; t < tileCount; t++)
        {
            ModTile? modTile = TileLoader.GetTile(t);
            if (modTile is null)
            {
                continue;
            }

            MethodInfo? impl = modTile.GetType().GetMethod(nameof(ModTile.NearbyEffects), AnyFlags, null, nearbyArgs, null);
            if (impl is not null && impl.DeclaringType != impl.GetBaseDefinition().DeclaringType)
            {
                biomeNearby[t] = 1;
                visualInterest[t] = 1;
            }
        }

        bool[]? clockSet = TileID.Sets.Clock;
        if (clockSet is not null)
        {
            int limit = Math.Min(clockSet.Length, maskLen);
            for (int t = 0; t < limit; t++)
            {
                if (clockSet[t])
                {
                    visualInterest[t] = 1;
                }
            }
        }

        for (int i = 0; i < VanillaVisualSpecialTiles.Length; i++)
        {
            int id = VanillaVisualSpecialTiles[i];
            if ((uint)id < (uint)visualInterest.Length)
            {
                visualInterest[id] = 1;
            }
        }

        FieldInfo? tileToMusicField = typeof(MusicLoader).GetField("tileToMusic", BindingFlags.Static | BindingFlags.NonPublic);
        if (tileToMusicField?.GetValue(null) is Dictionary<int, Dictionary<int, int>> tileToMusic)
        {
            _tileToMusic = tileToMusic;
            foreach (int tileType in tileToMusic.Keys)
            {
                if ((uint)tileType < (uint)visualInterest.Length)
                {
                    visualInterest[tileType] = 1;
                }
            }
        }
        else
        {
            _tileToMusic = null;
        }

        _biomeNearbyMask = biomeNearby;
        _visualInterestMask = visualInterest;
    }

    private static bool IsUnhooked(MethodInfo method)
    {
        IlInspectionResult inspection = IlConflictGuard.Inspect(method);
        return !inspection.HasExternalILHooks && !inspection.HasExternalDetours;
    }

    private static void OnScanAndExportToMain(ScanAndExportOrig orig, SceneMetrics self, SceneMetricsScanSettings settings)
    {
        if (self is null)
        {
            orig(self!, settings);
            return;
        }

        int[]? tileCounts = TileCountsRef(self);
        int[]? liquidCounts = LiquidCountsRef(self);
        List<Point>? oreLocations = OreFinderLocationsRef(self);
        bool[]? isDesertSand = TileID.Sets.isDesertBiomeSand;
        short[]? orePriority = Main.tileOreFinderPriority;
        Tilemap tiles = Main.tile;

        if (tileCounts is null ||
            liquidCounts is null ||
            oreLocations is null ||
            isDesertSand is null ||
            tileCounts.Length <= 0 ||
            liquidCounts.Length <= 0 ||
            tiles.Width <= 0 ||
            tiles.Height <= 0 ||
            !NativeRenderKernels.TryGetTileDataPointers(tiles.Width, tiles.Height, out NativeRenderKernels.TileDataPointers td))
        {
            orig(self, settings);
            return;
        }

        Rectangle biomeRect = default;
        bool hasBiome = settings.BiomeScanCenterPositionInWorld.HasValue;
        if (hasBiome)
        {
            Point center = settings.BiomeScanCenterPositionInWorld!.Value.ToTileCoordinates();
            biomeRect = WorldUtils.ClampToWorld(new Rectangle(
                center.X - Main.buffScanAreaWidth / 2,
                center.Y - Main.buffScanAreaHeight / 2,
                Main.buffScanAreaWidth,
                Main.buffScanAreaHeight));
            if (biomeRect.Left < 0 || biomeRect.Top < 0 ||
                biomeRect.Right > tiles.Width || biomeRect.Bottom > tiles.Height ||
                biomeRect.Right > 65536 || biomeRect.Bottom > 65536)
            {
                orig(self, settings);
                return;
            }
        }

        Rectangle visualRect = default;
        bool hasVisual = settings.VisualScanArea.HasValue;
        if (hasVisual)
        {
            visualRect = WorldUtils.ClampToWorld(settings.VisualScanArea!.Value);
            if (visualRect.Left < 0 || visualRect.Top < 0 ||
                visualRect.Right > tiles.Width || visualRect.Bottom > tiles.Height ||
                visualRect.Right > 65536 || visualRect.Bottom > 65536)
            {
                orig(self, settings);
                return;
            }
        }

        int biomeCells = hasBiome && biomeRect.Width > 0 && biomeRect.Height > 0
            ? biomeRect.Width * biomeRect.Height
            : 0;
        int visualCells = hasVisual && visualRect.Width > 0 && visualRect.Height > 0
            ? visualRect.Width * visualRect.Height
            : 0;

        uint[] bannersBuf = EnsureBuffer(ref _bannersBuf, 512);
        uint[] oresBuf = EnsureBuffer(ref _oresBuf, settings.ScanOreFinderData ? 4096 : 16);
        uint[] biomeNearbyBuf = EnsureBuffer(ref _biomeNearbyBuf, _hasGlobalNearby ? Math.Max(biomeCells, 256) : 2048);
        uint[] visualEventsBuf = EnsureBuffer(ref _visualEventsBuf, _hasGlobalNearby ? Math.Max(visualCells, 256) : 2048);

        CallReset(self);
        if (settings.ScanOreFinderData)
        {
            oreLocations.Clear();
        }
        SystemLoader.ResetNearbyTileEffects();

        uint flags = 0u;
        if (settings.ScanOreFinderData && orePriority is not null)
        {
            flags |= NativeRenderKernels.SceneScanFlagOreFinder;
        }
        if (_hasGlobalNearby)
        {
            flags |= NativeRenderKernels.SceneScanFlagGlobalNearby;
        }

        NativeRenderKernels.SceneMetricsScanResult result;
        int rc;
        unsafe
        {
            fixed (bool* pDesert = isDesertSand)
            fixed (short* pOre = orePriority)
            fixed (byte* pBiomeNearbyMask = _biomeNearbyMask)
            fixed (byte* pVisualMask = _visualInterestMask)
            fixed (int* pTileCounts = tileCounts)
            fixed (int* pLiquidCounts = liquidCounts)
            fixed (uint* pBanners = bannersBuf)
            fixed (uint* pOres = oresBuf)
            fixed (uint* pBiomeNearby = biomeNearbyBuf)
            fixed (uint* pVisualEvents = visualEventsBuf)
            {
                var scanParams = new NativeRenderKernels.SceneMetricsScanParams
                {
                    TileStates = td.TileStates,
                    TileTypes = td.TileTypes,
                    Liquids = td.Liquids,
                    IsDesertSand = (byte*)pDesert,
                    OrePriority = pOre,
                    BiomeNearbyMask = pBiomeNearbyMask,
                    VisualInterestMask = pVisualMask,
                    OutTileCounts = pTileCounts,
                    OutLiquidCounts = pLiquidCounts,
                    OceanLevelF64 = WorldGen.oceanLevel,
                    TileStrideY = tiles.Height,
                    MaxTilesX = Main.maxTilesX,
                    BeachDistance = WorldGen.beachDistance,
                    IsDesertSandLen = isDesertSand.Length,
                    OrePriorityLen = orePriority?.Length ?? 0,
                    BiomeNearbyMaskLen = _biomeNearbyMask.Length,
                    VisualInterestMaskLen = _visualInterestMask.Length,
                    OutTileCountsLen = tileCounts.Length,
                    OutLiquidCountsLen = liquidCounts.Length,
                    BiomeX0 = hasBiome ? biomeRect.Left : 0,
                    BiomeX1 = hasBiome ? biomeRect.Right : 0,
                    BiomeY0 = hasBiome ? biomeRect.Top : 0,
                    BiomeY1 = hasBiome ? biomeRect.Bottom : 0,
                    VisualX0 = hasVisual ? visualRect.Left : 0,
                    VisualX1 = hasVisual ? visualRect.Right : 0,
                    VisualY0 = hasVisual ? visualRect.Top : 0,
                    VisualY1 = hasVisual ? visualRect.Bottom : 0,
                    Flags = flags,
                };

                rc = NativeRenderKernels.SceneMetricsScan(
                    &scanParams,
                    pBanners,
                    bannersBuf.Length,
                    pOres,
                    oresBuf.Length,
                    pBiomeNearby,
                    biomeNearbyBuf.Length,
                    pVisualEvents,
                    visualEventsBuf.Length,
                    &result);
            }
        }

        if (rc != 0)
        {
            // Overflow on an extreme tile-density area: fall back cleanly to orig (which resets state first).
            orig(self, settings);
            return;
        }

        if ((result.StatusFlags & NativeRenderKernels.SceneStatusCampfire) != 0u)
        {
            HasCampfireRef(self) = true;
        }
        if ((result.StatusFlags & NativeRenderKernels.SceneStatusCatBast) != 0u)
        {
            HasCatBastRef(self) = true;
        }
        if ((result.StatusFlags & NativeRenderKernels.SceneStatusHeartLantern) != 0u)
        {
            HasHeartLanternRef(self) = true;
        }
        if ((result.StatusFlags & NativeRenderKernels.SceneStatusStarInBottle) != 0u)
        {
            HasStarInBottleRef(self) = true;
        }

        // Process banners emitted from Loop 1.
        int bannerCount = result.BannerCount;
        if (bannerCount > 0)
        {
            ItemID.BannerEffect[] bannerStrength = ItemID.Sets.BannerStrength;
            bool[] npcBannerBuff = self.NPCBannerBuff;
            for (int i = 0; i < bannerCount; i++)
            {
                uint packed = bannersBuf[i];
                int bx = (int)(packed & 0xFFFFu);
                int by = (int)(packed >> 16);
                Tile tile = tiles[bx, by];
                int bannerId = tile.TileFrameX / 18 - 21;
                int frameY = tile.TileFrameY;
                while (frameY >= 54)
                {
                    bannerId += 90;
                    bannerId += 21;
                    frameY -= 54;
                }

                int itemType = Item.BannerToItem(bannerId);
                if ((uint)itemType < (uint)bannerStrength.Length &&
                    bannerStrength[itemType].Enabled &&
                    (uint)bannerId < (uint)npcBannerBuff.Length)
                {
                    npcBannerBuff[bannerId] = true;
                    self.hasBanner = true;
                }
            }
        }

        // Append ore-finder coordinates emitted from Loop 1.
        int oreCount = result.OreCount;
        if (oreCount > 0)
        {
            if (oreLocations.Capacity < oreCount)
            {
                oreLocations.Capacity = oreCount;
            }
            for (int i = 0; i < oreCount; i++)
            {
                uint packed = oresBuf[i];
                oreLocations.Add(new Point((int)(packed & 0xFFFFu), (int)(packed >> 16)));
            }
        }

        // Invoke TileLoader.NearbyEffects(x, y, type, closer: false) for Loop 1.
        int biomeNearbyCount = result.BiomeNearbyCount;
        for (int i = 0; i < biomeNearbyCount; i++)
        {
            uint packed = biomeNearbyBuf[i];
            int nx = (int)(packed & 0xFFFFu);
            int ny = (int)(packed >> 16);
            TileLoader.NearbyEffects(nx, ny, tiles[nx, ny].TileType, closer: false);
        }

        // Process visual-area special tiles & NearbyEffects(..., closer: true) in exact column-major order.
        int visualCount = result.VisualEventCount;
        if (visualCount > 0)
        {
            bool[]? clockSet = TileID.Sets.Clock;
            Dictionary<int, Dictionary<int, int>>? tileToMusic = _tileToMusic;
            for (int i = 0; i < visualCount; i++)
            {
                uint packed = visualEventsBuf[i];
                int vx = (int)(packed & 0xFFFFu);
                int vy = (int)(packed >> 16);
                Tile tile = tiles[vx, vy];
                ushort ttype = tile.TileType;

                if (clockSet is not null && (uint)ttype < (uint)clockSet.Length && clockSet[ttype])
                {
                    HasClockRef(self) = true;
                }

                switch (ttype)
                {
                    case 139:
                        if (tile.TileFrameX >= 36)
                        {
                            ActiveMusicBoxRef(self) = tile.TileFrameY / 36;
                        }
                        break;
                    case 207:
                        if (tile.TileFrameY >= 72)
                        {
                            ActiveFountainColorRef(self) = (tile.TileFrameX / 36) switch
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
                        if (tile.TileFrameY >= 56)
                        {
                            ActiveMonolithTypeRef(self) = tile.TileFrameX / 36;
                        }
                        break;
                    case 509:
                        if (tile.TileFrameY >= 56)
                        {
                            ActiveMonolithTypeRef(self) = 4;
                        }
                        break;
                    case 480:
                        if (tile.TileFrameY >= 54)
                        {
                            BloodMoonMonolithRef(self) = true;
                        }
                        break;
                    case 657:
                        if (tile.TileFrameY >= 54)
                        {
                            EchoMonolithRef(self) = true;
                        }
                        break;
                    case 658:
                        ShimmerMonolithStateRef(self) = tile.TileFrameY / 54;
                        break;
                }

                if (tileToMusic is not null &&
                    tileToMusic.TryGetValue(ttype, out Dictionary<int, int>? frameMap) &&
                    tile.TileFrameX == 36 &&
                    frameMap.TryGetValue(tile.TileFrameY, out int musicId))
                {
                    ActiveMusicBoxRef(self) = musicId;
                }

                TileLoader.NearbyEffects(vx, vy, ttype, closer: true);
            }
        }

        WaterCandleCountRef(self) = result.WaterCandleCount;
        PeaceCandleCountRef(self) = result.PeaceCandleCount;
        ShadowCandleCountRef(self) = result.ShadowCandleCount;

        CallExportTileCountsToMain(self);
        self.CanPlayCreditsRoll = self.ActiveMusicBox == 85;
        if (settings.ScanOreFinderData)
        {
            CallUpdateOreFinderData(self);
        }

        SystemLoader.TileCountsAvailable(tileCounts);
    }

    private static uint[] EnsureBuffer(ref uint[] buffer, int minSize)
    {
        if (buffer.Length < minSize)
        {
            buffer = new uint[minSize];
        }
        return buffer;
    }

    private static void ResetState()
    {
        IsActive = false;
        _biomeNearbyMask = Array.Empty<byte>();
        _visualInterestMask = Array.Empty<byte>();
        _tileToMusic = null;
        _hasGlobalNearby = false;
        _bannersBuf = Array.Empty<uint>();
        _oresBuf = Array.Empty<uint>();
        _biomeNearbyBuf = Array.Empty<uint>();
        _visualEventsBuf = Array.Empty<uint>();
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
