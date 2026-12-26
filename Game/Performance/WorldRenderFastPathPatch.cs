using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.GameContent.Drawing;
using Terraria.GameContent.Liquid;
using Terraria.Graphics;
using Terraria.Graphics.Light;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.Utilities;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Eliminates world-layer CPU &amp; vertex bloat across cavern, underground, and surface scenes:
/// <list type="bullet">
/// <item><c>#18 Main.DrawBackground / OldDrawBackground</c>: collapses 9-slice/4-slice underground
/// background quads into single 16x16 quads (4x–9x fewer background vertices and lighting calls).</item>
/// <item><c>#21 TileDrawing.DrawLiquidBehindTiles</c>: switches
/// <c>DrawLiquidBehindTiles</c> to column-major with dry-viewport &amp; air-tile pre-culling.</item>
/// <item><c>#22 Main.DrawBlack</c>: column-major vertical run-length batching matching
/// <c>Main.tile[x, y]</c> memory layout + short-circuiting <c>HasFullWater</c> on dark/dry/walled tiles.</item>
/// <item><c>#23 WallDrawing.DrawWalls</c>: fast-inlined <c>FullTile</c> checking center tile before
/// cross-column neighbors, <c>IsLoaded</c>-gated <c>LoadWall</c>, hoisted outline texture/blend,
/// and bitmask-guarded <c>WallLoader</c> hooks.</item>
/// <item><c>#31 TileDrawing.PostDrawTiles</c>: skips empty <c>SpriteBatch.Begin/End</c> passes when
/// no special swaying tiles are queued in the viewport.</item>
/// </list>
/// </summary>
internal static class WorldRenderFastPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void DrawLiquidBehindOrig(TileDrawing self, int waterStyleOverride);
    private delegate void DrawLiquidBehindHook(DrawLiquidBehindOrig orig, TileDrawing self, int waterStyleOverride);

    private delegate void PostDrawTilesOrig(TileDrawing self, bool solidLayer, bool forRenderTargets, bool intoRenderTargets);
    private delegate void PostDrawTilesHook(PostDrawTilesOrig orig, TileDrawing self, bool solidLayer, bool forRenderTargets, bool intoRenderTargets);

    private delegate void DrawBlackOrig(Main self, bool force);
    private delegate void DrawBlackHook(DrawBlackOrig orig, Main self, bool force);

    private delegate void DrawWallsOrig(WallDrawing self);
    private delegate void DrawWallsHook(DrawWallsOrig orig, WallDrawing self);

    private delegate void DrawSlicedBlockOrig(TileDrawing self, Vector2 normalTilePosition, int tileX, int tileY, TileDrawInfo drawData);
    private delegate void DrawSlicedBlockHook(DrawSlicedBlockOrig orig, TileDrawing self, Vector2 normalTilePosition, int tileX, int tileY, TileDrawInfo drawData);

    private delegate void DrawVineStripOrig(TileDrawing self, Vector2 screenPosition, Vector2 offSet, int x, int startY);
    private delegate void DrawVineStripHook(DrawVineStripOrig orig, TileDrawing self, Vector2 screenPosition, Vector2 offSet, int x, int startY);

    private delegate void PopulateWallVariantDelegate(int i, int j, ref int frameXOffset, ref int frameYOffset);

    private delegate void DrawBackgroundOrig(Main self);
    private delegate void DrawBackgroundHook(DrawBackgroundOrig orig, Main self);

    private delegate void LoadBackgroundOrig(Main self, int i);
    private delegate void LoadBackgroundHook(LoadBackgroundOrig orig, Main self, int i);

    private delegate void GetScreenDrawAreaDelegate(
        TileDrawing self, Vector2 screenPosition, Vector2 offSet,
        out int firstTileX, out int lastTileX, out int firstTileY, out int lastTileY);

    private delegate void DrawTileLiquidBehindDelegate(
        TileDrawing self, bool solidLayer, bool inFrontOfPlayers, int waterStyleOverride,
        Vector2 screenPosition, Vector2 screenOffset, int tileX, int tileY, Tile tileCache);

    private delegate Texture2D WallGetTileDrawTextureDelegate(WallDrawing self, Tile tile, int tileX, int tileY);

    // ---- TileDrawing accessors ----
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_specialsCount")]
    private static extern ref int[]? TileDrawingSpecialsCountRef(TileDrawing self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_hatRackTileEntityPositions")]
    private static extern ref Dictionary<Point, int>? TileDrawingHatRacksRef(TileDrawing self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_displayDollTileEntityPositions")]
    private static extern ref Dictionary<Point, int>? TileDrawingDisplayDollsRef(TileDrawing self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_localPlayer")]
    private static extern ref Player? TileDrawingLocalPlayerRef(TileDrawing self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_highQualityLightingRequirement")]
    private static extern ref Color TileDrawingHighQualLightRef(TileDrawing self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_mediumQualityLightingRequirement")]
    private static extern ref Color TileDrawingMedQualLightRef(TileDrawing self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_isActiveAndNotPaused")]
    private static extern ref bool TileDrawingIsActiveRef(TileDrawing self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_rand")]
    private static extern ref UnifiedRandom TileDrawingRandRef(TileDrawing self);

    private static GetScreenDrawAreaDelegate? _getScreenDrawArea;
    private static DrawTileLiquidBehindDelegate? _drawTileLiquidBehind;

    // ---- DrawBlack external-hook coexistence ----
    private static bool _drawBlackNeedsSunkenSeaGuard;
    private static bool _drawBlackNeedsInnoVaultGuard;
    private static ModBiome? _sunkenSeaBiome;

    // ---- S1-B DrawSingleTile pitch-black skippable mask ----
    private static bool[] _plainDarkSkippableTile = Array.Empty<bool>();

    // ---- S3 animated-wall tracking & A3 Calamity MultiVariantModWall handlers ----
    private static bool _canTrustAnimatedWallTracking;
    private static bool _lastWallsHadAnimated = true;
    private static bool[] _animatedWallMask = Array.Empty<bool>();
    private static bool _hasMultiVariantWalls;
    private static PopulateWallVariantDelegate?[] _multiVariantWallHandlers = Array.Empty<PopulateWallVariantDelegate?>();
    internal static bool CanTrustAnimatedWallTracking => _canTrustAnimatedWallTracking;
    internal static bool LastWallsHadAnimated => _lastWallsHadAnimated;

    private static readonly int[] Slice9X = { 0, 4, 12, 0, 4, 12, 0, 4, 12 };
    private static readonly int[] Slice9Y = { 0, 0, 0, 4, 4, 4, 12, 12, 12 };
    private static readonly int[] Slice9W = { 4, 8, 4, 4, 8, 4, 4, 8, 4 };
    private static readonly int[] Slice9H = { 4, 4, 4, 8, 8, 8, 4, 4, 4 };
    private static readonly int[] Slice4X = { 0, 8, 0, 8 };
    private static readonly int[] Slice4Y = { 0, 0, 8, 8 };

    // ---- WallDrawing accessors ----
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_tileArray")]
    private static extern ref Tilemap WallDrawingTileArrayRef(WallDrawing self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_shouldShowInvisibleWalls")]
    private static extern ref bool WallDrawingShowInvisibleRef(WallDrawing self);
    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "_glowPaintColors")]
    private static extern ref VertexColors WallDrawingGlowPaintRef(WallDrawing? self);

    private static WallGetTileDrawTextureDelegate? _wallGetTileDrawTexture;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        ResetState();
        var guardOrder = new DetourConfig("app.com.tmlpocket.perf.worldrender.bgguard", priority: 902);
        int bgDivZeroGuards = TryInstallBackgroundDivZeroGuard(created, guardOrder);
        if (!config.TileBatching && !config.HotLoopPooling)
        {
            if (created.Count > 0)
            {
                created.Insert(0, new StateResetDisposable());
                Console.WriteLine($"[MobilePerfWorldRender] Active: bgDivZeroGuard={bgDivZeroGuards}/3.");
            }
            return created;
        }

        var order = new DetourConfig("app.com.tmlpocket.perf.worldrender", priority: 901);

        int bgSliceHooks = InstallBackgroundSliceCollapse(created, order);
        bool dirtBgCullOk = TryInstallDirtBackgroundCull(created);
        bool liquidBehindOk = TryInstallDrawLiquidBehindTiles(created, order);
        string drawBlackMode = TryInstallDrawBlack(created, order);
        string drawWallsMode = TryInstallDrawWalls(created, order);
        bool slicedCollapseOk = TryInstallSlicedBlockCollapse(created, order);
        bool darkTileSkipOk = TryInstallDarkSingleTileSkip(created);
        int vineFastHooks = TryInstallVineStripFastPaths(created, order);
        bool postDrawOk = TryInstallPostDrawTilesSkip(created, order);

        if (created.Count > 0)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfWorldRender] Active: bgDivZeroGuard={bgDivZeroGuards}/3, " +
                $"bgSingleQuad={bgSliceHooks}/2, " +
                $"dirtBgCull={(dirtBgCullOk ? "on" : "off")}, " +
                $"liquidBehindColMajor={(liquidBehindOk ? "on" : "off")}, " +
                $"drawBlackColMajor={drawBlackMode}, " +
                $"drawWallsFast={drawWallsMode}, " +
                $"slicedCollapse={(slicedCollapseOk ? "on" : "off")}, " +
                $"darkTileSkip={(darkTileSkipOk ? "on" : "off")}, " +
                $"vineFast={vineFastHooks}/2, " +
                $"postDrawEmptySkip={(postDrawOk ? "on" : "off")}.");
        }

        return created;
    }

    // =========================================================================
    // #20: Guard Main.DrawBackground() against DivideByZeroException
    // =========================================================================

    private static int TryInstallBackgroundDivZeroGuard(List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            MethodInfo? loadBg = typeof(Main).GetMethod("LoadBackground", AnyFlags, null, new[] { typeof(int) }, null);
            if (loadBg is not null)
            {
                created.Add(new Hook(loadBg, (LoadBackgroundHook)OnLoadBackground, order));
                count++;
            }

            MethodInfo? drawBg = typeof(Main).GetMethod("DrawBackground", AnyFlags, null, Type.EmptyTypes, null);
            if (drawBg is not null)
            {
                created.Add(new Hook(drawBg, (DrawBackgroundHook)OnDrawBackground, order));
                count++;
            }

            MethodInfo? oldDrawBg = typeof(Main).GetMethod("OldDrawBackground", AnyFlags, null, Type.EmptyTypes, null);
            if (oldDrawBg is not null)
            {
                created.Add(new Hook(oldDrawBg, (DrawBackgroundHook)OnDrawBackground, order));
                count++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWorldRender] bgDivZeroGuard skipped: {ex.Message}");
        }

        return count;
    }

    internal static void ApplyLoadedBackgroundDimensions(
        int slot,
        int textureWidth,
        int textureHeight,
        int[]? backgroundWidth,
        int[]? backgroundHeight)
    {
        if (slot < 0)
        {
            return;
        }

        int width = textureWidth;
        int height = textureHeight;
        switch (slot)
        {
            case 219:
            case 220:
            case 221:
            case 235:
            case 271:
            case 272:
            case 273:
            case 281:
                width /= 2;
                height /= 2;
                break;
        }

        if (backgroundWidth is not null && slot < backgroundWidth.Length && backgroundWidth[slot] <= 0 && width > 0)
        {
            backgroundWidth[slot] = width;
        }

        if (backgroundHeight is not null && slot < backgroundHeight.Length && backgroundHeight[slot] <= 0 && height > 0)
        {
            backgroundHeight[slot] = height;
        }
    }

    private static void EnsureBackgroundSlotReady(Main self, int slot, bool requestIfNotLoaded)
    {
        Asset<Texture2D>?[]? backgrounds = TextureAssets.Background;
        if (backgrounds is null || (uint)slot >= (uint)backgrounds.Length)
        {
            return;
        }

        Asset<Texture2D>? asset = backgrounds[slot];
        if (asset is null)
        {
            return;
        }

        if (requestIfNotLoaded && asset.State == AssetState.NotLoaded)
        {
            if (Main.Assets is not null && !string.IsNullOrEmpty(asset.Name))
            {
                Main.Assets.Request<Texture2D>(asset.Name, AssetRequestMode.ImmediateLoad);
            }
            else
            {
                self.LoadBackground(slot);
            }
        }
        else if (asset.State == AssetState.Loading)
        {
            asset.Wait?.Invoke();
        }

        if (asset.IsLoaded && asset.Value is { } tex)
        {
            ApplyLoadedBackgroundDimensions(slot, tex.Width, tex.Height, Main.backgroundWidth, Main.backgroundHeight);
        }
    }

    private static void OnLoadBackground(LoadBackgroundOrig orig, Main self, int i)
    {
        orig(self, i);
        if (i < 0)
        {
            return;
        }

        int[]? bh = Main.backgroundHeight;
        int[]? bw = Main.backgroundWidth;
        Asset<Texture2D>?[]? bgs = TextureAssets.Background;
        if (bgs is null || (uint)i >= (uint)bgs.Length)
        {
            return;
        }

        Asset<Texture2D>? asset = bgs[i];
        bool needsDims = (bh is not null && i < bh.Length && bh[i] <= 0) ||
                         (bw is not null && i < bw.Length && bw[i] <= 0);
        if (asset is not null && (needsDims || asset.State == AssetState.Loading))
        {
            EnsureBackgroundSlotReady(self, i, requestIfNotLoaded: false);
        }
    }

    private static bool _bgDirtCullAllowed;
    private static int _bgDirtMinY;
    private static int _bgDirtMaxY;
    private static int _bgDirtMaxX;
    private static bool _bgDirtShowInvisibleWalls;
    private static bool _bgDirtHasParallax;

    private static void OnDrawBackground(DrawBackgroundOrig orig, Main self)
    {
        int[]? bh = Main.backgroundHeight;
        Asset<Texture2D>?[]? bgs = TextureAssets.Background;
        if (bh is null || bh.Length <= 2 || bh[2] <= 0 ||
            bgs is null || bgs.Length <= 2 || bgs[2] is null || !bgs[2].IsLoaded)
        {
            EnsureBackgroundSlotReady(self, 2, requestIfNotLoaded: true);
            bh = Main.backgroundHeight;
            if (bh is not null && bh.Length > 2 && bh[2] <= 0)
            {
                // Vanilla Background_2 is 160x96; prevent DivideByZeroException if asset load failed.
                bh[2] = 96;
            }
        }

        // Hoist subworld/scenario/zoom/visibility checks once per DrawBackground() instead of per dirt tile.
        bool inSubworldOrScenario = RenderTargetCachePatch.IsInsideSubworldOrUnknown() ||
            (InnoVaultPerfInspector.CanInspectScenarios && InnoVaultPerfInspector.IsScenarioEnvironmentActive());
        Vector2 zoom = Main.GameViewMatrix?.Zoom ?? Vector2.One;
        int minY = (int)Main.worldSurface + 3;
        int maxY = ComputeDirtBgMaxCullY(Main.maxTilesY, Main.screenHeight, Main.offScreenRange);
        _bgDirtCullAllowed =
            !Main.drawToScreen &&
            Main.shimmerAlpha == 0f &&
            !Main.remixWorld &&
            !inSubworldOrScenario &&
            zoom.X >= 1f &&
            zoom.Y >= 1f &&
            maxY > minY + 1;
        if (_bgDirtCullAllowed)
        {
            _bgDirtMinY = minY;
            _bgDirtMaxY = maxY;
            _bgDirtMaxX = Main.maxTilesX - 2;
            _bgDirtShowInvisibleWalls = Main.ShouldShowInvisibleWalls();
            _bgDirtHasParallax = Main.caveParallax != 0f;
        }

        try
        {
            orig(self);
        }
        finally
        {
            _bgDirtCullAllowed = false;
        }
    }

    // =========================================================================
    // #18: Collapse 9-slice & 4-slice underground background tiles to 1 quad
    // =========================================================================

    private static int InstallBackgroundSliceCollapse(List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            var endOfChainOrder = new DetourConfig("app.com.tmlpocket.perf.worldrender.bg.end", priority: null);
            MethodInfo? drawBg = typeof(Main).GetMethod("DrawBackground", AnyFlags, null, Type.EmptyTypes, null);
            if (drawBg is not null)
            {
                GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                    "Main.DrawBackgroundSingleQuad",
                    drawBg,
                    TryPatchBackgroundSliceThresholds,
                    skipIfExternalILHook: false,
                    config: endOfChainOrder);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }

            MethodInfo? oldDrawBg = typeof(Main).GetMethod("OldDrawBackground", AnyFlags, null, Type.EmptyTypes, null);
            if (oldDrawBg is not null)
            {
                GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                    "Main.OldDrawBackgroundSingleQuad",
                    oldDrawBg,
                    TryPatchBackgroundSliceThresholds,
                    skipIfExternalILHook: false,
                    config: endOfChainOrder);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWorldRender] bgSingleQuad skipped: {ex.Message}");
        }

        return count;
    }

    private static bool TryPatchBackgroundSliceThresholds(ILContext il)
    {
        // Both DrawBackground and OldDrawBackground compute near the top:
        //   int num4 = (int)(255f * (1f - gfxQuality) + 140f * gfxQuality);  // 9-slice threshold
        //   int num5 = (int)(200f * (1f - gfxQuality) + 40f * gfxQuality);   // 4-slice threshold
        // Raising those thresholds to 256 bypasses the 9-quad and 4-quad CPU slice loops so every
        // underground/cavern/underworld background tile renders as 1 quad (matching Low quality's
        // single-quad path while preserving High quality everywhere else).
        int patched = 0;
        int scanLimit = Math.Min(il.Instrs.Count, 140);
        for (int i = 0; i + 4 < scanLimit; i++)
        {
            Instruction ins = il.Instrs[i];
            if (ins.OpCode == CecilOpCodes.Ldc_R4 && ins.Operand is float f)
            {
                if (f == 255f || f == 140f || f == 200f || f == 40f)
                {
                    // Verify gfxQuality is loaded within the next 6 instructions so we never touch unrelated constants.
                    bool nearGfxQuality = false;
                    int end = Math.Min(scanLimit, i + 7);
                    for (int k = i + 1; k < end; k++)
                    {
                        if (il.Instrs[k].OpCode == CecilOpCodes.Ldsfld &&
                            il.Instrs[k].Operand is FieldReference fr &&
                            fr.Name == "gfxQuality")
                        {
                            nearGfxQuality = true;
                            break;
                        }
                    }

                    if (nearGfxQuality)
                    {
                        ins.Operand = 256f;
                        patched++;
                    }
                }
            }
        }

        return patched >= 4;
    }

    // =========================================================================
    // S2: Main.DrawBackground underground dirt-layer dark & wall-occlusion cull
    // =========================================================================

    private static bool TryInstallDirtBackgroundCull(List<IDisposable> created)
    {
        try
        {
            MethodInfo? drawBg = typeof(Main).GetMethod("DrawBackground", AnyFlags, null, Type.EmptyTypes, null);
            if (drawBg is null)
            {
                return false;
            }

            var endOfChainOrder = new DetourConfig("app.com.tmlpocket.perf.worldrender.dirtbg.end", priority: null);
            GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                "Main.DrawBackgroundDirtCull",
                drawBg,
                TryPatchDrawBackgroundDirtCull,
                skipIfExternalILHook: false,
                config: endOfChainOrder);
            if (res.Hook is not null)
            {
                created.Add(res.Hook);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWorldRender] dirtBgCull skipped: {ex.Message}");
            return false;
        }
    }

    internal static bool TryPatchDrawBackgroundDirtCull(ILContext il)
    {
        MethodInfo? skipMethod = typeof(WorldRenderFastPathPatch).GetMethod(
            nameof(ShouldSkipDirtBgTile), AnyFlags, null, new[] { typeof(int), typeof(int), typeof(Color) }, null);
        if (skipMethod is null)
        {
            return false;
        }

        // Uniquely matches the primary dirt-layer (array[1]) loop in Main.DrawBackground:
        //   Color color4 = Lighting.GetColor(num25, num26);
        //   if (!WorldGen.InWorld(num25, num26, 0)) continue;
        var c = new ILCursor(il);
        int xLocal = -1;
        int yLocal = -1;
        int colorLocal = -1;
        ILLabel? continueLabel = null;

        if (!c.TryGotoNext(
                MoveType.After,
                i => i.MatchLdloc(out xLocal),
                i => i.MatchLdloc(out yLocal),
                i => i.MatchCall(typeof(Lighting), nameof(Lighting.GetColor)) &&
                     i.Operand is MethodReference mr && mr.Parameters.Count == 2 &&
                     mr.Parameters[0].ParameterType.MetadataType == MetadataType.Int32 &&
                     mr.Parameters[1].ParameterType.MetadataType == MetadataType.Int32,
                i => i.MatchStloc(out colorLocal),
                i => i.MatchLdloc(xLocal),
                i => i.MatchLdloc(yLocal),
                i => i.MatchLdcI4(0),
                i => i.MatchCall(typeof(WorldGen), nameof(WorldGen.InWorld)),
                i => i.MatchBrfalse(out continueLabel)))
        {
            return false;
        }

        if (xLocal < 0 || yLocal < 0 || colorLocal < 0 || continueLabel is null)
        {
            return false;
        }

        c.MoveAfterLabels();
        c.Emit(CecilOpCodes.Ldloc, xLocal);
        c.Emit(CecilOpCodes.Ldloc, yLocal);
        c.Emit(CecilOpCodes.Ldloc, colorLocal);
        c.Emit(CecilOpCodes.Call, il.Import(skipMethod));
        c.Emit(CecilOpCodes.Brtrue, continueLabel);
        return true;
    }

    internal static int ComputeDirtBgMaxCullY(int maxTilesY, int screenHeight, int offScreenRange)
    {
        // Vanilla DrawBackgroundBlackFill stops at world Y = maxTilesY*16 - 2880 - screenHeight.
        // Subtract offScreenRange + 2 tiles so backgroundTarget panning never exposes an unfilled underworld seam.
        int bottomMarginTiles = 180 + (Math.Max(0, screenHeight) + Math.Max(0, offScreenRange) + 15) / 16 + 2;
        return maxTilesY - bottomMarginTiles;
    }

    internal static bool CanCullDirtBgCoord(
        bool drawToScreen,
        float shimmerAlpha,
        bool remixWorld,
        bool inSubworldOrScenario,
        float zoomX,
        float zoomY,
        int x,
        int y,
        double worldSurface,
        int maxTilesX,
        int maxTilesY,
        int screenHeight = 720,
        int offScreenRange = 192)
    {
        // DrawBackgroundBlackFill only fills [0..screenWidth, value..value2] under GameViewMatrix,
        // so zoomed-out cameras (< 1x) or rows near its bottom cutoff must not cull.
        if (drawToScreen || shimmerAlpha != 0f || remixWorld || inSubworldOrScenario ||
            zoomX < 1f || zoomY < 1f)
        {
            return false;
        }

        // Stay strictly below DrawBackgroundBlackFill's worldSurface + 2 seam and inside 1-tile parallax border.
        return y > (int)worldSurface + 3 &&
            x > 1 && x < maxTilesX - 2 &&
            y < ComputeDirtBgMaxCullY(maxTilesY, screenHeight, offScreenRange);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool WallLightAtFast(Tilemap tiles, bool[] wallLight, int x, int y, bool showInvisibleWalls)
    {
        Tile t = tiles[x, y];
        ushort w = t.WallType;
        if ((uint)w < (uint)wallLight.Length && wallLight[w])
        {
            return true;
        }

        return !showInvisibleWalls && t.IsWallInvisible;
    }

    internal static bool ShouldSkipDirtBgTile(int x, int y, Color color)
    {
        if (!_bgDirtCullAllowed ||
            y <= _bgDirtMinY ||
            y >= _bgDirtMaxY ||
            x <= 1 ||
            x >= _bgDirtMaxX)
        {
            return false;
        }

        // Pitch-black tile below surface black-fill: invisible (matches cavern layer).
        if ((color.PackedValue & 0x00FFFFFFu) == 0u)
        {
            return true;
        }

        // Occluded by opaque non-light-transmitting walls (matches cavern layer's !ShouldDrawBackgroundTileAt).
        Tilemap tiles = Main.tile;
        bool[] wallLight = Main.wallLight;
        bool showInv = _bgDirtShowInvisibleWalls;
        if (WallLightAtFast(tiles, wallLight, x, y, showInv))
        {
            return false;
        }

        if (_bgDirtHasParallax &&
            (WallLightAtFast(tiles, wallLight, x - 1, y, showInv) ||
             WallLightAtFast(tiles, wallLight, x + 1, y, showInv)))
        {
            return false;
        }

        return true;
    }

    // =========================================================================
    // #21b: Column-major DrawLiquidBehindTiles + dry-viewport & air pre-cull
    // =========================================================================

    private static bool TryInstallDrawLiquidBehindTiles(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? target = typeof(TileDrawing).GetMethod(
                nameof(TileDrawing.DrawLiquidBehindTiles), AnyFlags, null, new[] { typeof(int) }, null);
            MethodInfo? getArea = typeof(TileDrawing).GetMethod(
                "GetScreenDrawArea",
                AnyFlags,
                null,
                new[]
                {
                    typeof(Vector2), typeof(Vector2),
                    typeof(int).MakeByRefType(), typeof(int).MakeByRefType(),
                    typeof(int).MakeByRefType(), typeof(int).MakeByRefType(),
                },
                null);
            MethodInfo? drawOne = typeof(TileDrawing).GetMethod(
                "DrawTile_LiquidBehindTile",
                AnyFlags,
                null,
                new[]
                {
                    typeof(bool), typeof(bool), typeof(int),
                    typeof(Vector2), typeof(Vector2), typeof(int), typeof(int), typeof(Tile),
                },
                null);
            if (target is null || getArea is null || drawOne is null || HasExternalHooks(target))
            {
                return false;
            }

            _getScreenDrawArea = (GetScreenDrawAreaDelegate)Delegate.CreateDelegate(typeof(GetScreenDrawAreaDelegate), getArea);
            _drawTileLiquidBehind = (DrawTileLiquidBehindDelegate)Delegate.CreateDelegate(typeof(DrawTileLiquidBehindDelegate), drawOne);
            created.Add(new Hook(target, (DrawLiquidBehindHook)OnDrawLiquidBehindTiles, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWorldRender] liquidBehindColMajor skipped: {ex.Message}");
            return false;
        }
    }

    internal static void ClampTileDrawRange(
        ref int xStart,
        ref int xEnd,
        ref int yStart,
        ref int yEnd,
        int maxTilesX,
        int maxTilesY,
        int border)
    {
        int minBoundX = Math.Max(0, border);
        int maxBoundX = Math.Max(minBoundX, maxTilesX - border);
        int minBoundY = Math.Max(0, border);
        int maxBoundY = Math.Max(minBoundY, maxTilesY - border);
        if (xStart < minBoundX) xStart = minBoundX;
        if (xEnd > maxBoundX) xEnd = maxBoundX;
        if (yStart < minBoundY) yStart = minBoundY;
        if (yEnd > maxBoundY) yEnd = maxBoundY;
    }

    internal static bool BlocksLiquidBehind(bool solidTop, bool blocksWater, SlopeType slope, bool halfBlock) =>
        solidTop || (blocksWater && slope == SlopeType.Solid && !halfBlock);

    private static void OnDrawLiquidBehindTiles(DrawLiquidBehindOrig orig, TileDrawing self, int waterStyleOverride)
    {
        if (!Main.drawToScreen && RenderTargetCachePatch.IsWaterCleanEmpty)
        {
            return;
        }

        Vector2 unscaledPosition = Main.Camera.UnscaledPosition;
        Vector2 offset = Main.drawToScreen ? Vector2.Zero : new Vector2(Main.offScreenRange, Main.offScreenRange);
        _getScreenDrawArea!(
            self,
            unscaledPosition,
            offset + (unscaledPosition - Main.Camera.ScaledPosition),
            out int firstTileX, out int lastTileX, out int firstTileY, out int lastTileY);

        Tilemap tilemap = Main.tile;
        bool[] solidTop = Main.tileSolidTop;
        bool[] blocksWater = TileID.Sets.BlocksWaterDrawingBehindSelf;
        int xStart = firstTileX - 2;
        int xEnd = lastTileX + 2;
        int yStart = firstTileY;
        int yEnd = lastTileY + 4;
        ClampTileDrawRange(ref xStart, ref xEnd, ref yStart, ref yEnd,
            Math.Min(Main.maxTilesX, tilemap.Width), Math.Min(Main.maxTilesY, tilemap.Height), border: 0);

        // Column-major traversal matching Main.tile[x, y] layout; skip inactive/solidTop/blocking tiles
        // before calling DrawTile_LiquidBehindTile (which otherwise fetches 4 neighbor tiles first).
        for (int x = xStart; x < xEnd; x++)
        {
            for (int y = yStart; y < yEnd; y++)
            {
                Tile tile = tilemap[x, y];
                if (!tile.HasTile || tile.IsActuated)
                {
                    continue;
                }

                ushort type = tile.TileType;
                if (BlocksLiquidBehind(solidTop[type], blocksWater[type], tile.Slope, tile.IsHalfBlock))
                {
                    continue;
                }

                _drawTileLiquidBehind!(self, false, false, waterStyleOverride, unscaledPosition, offset, x, y, tile);
            }
        }
    }

    // =========================================================================
    // #22: Column-major Main.DrawBlack + HasFullWater gating
    // =========================================================================

    private static string TryInstallDrawBlack(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? drawBlack = typeof(Main).GetMethod("DrawBlack", AnyFlags, null, new[] { typeof(bool) }, null);
            MethodInfo? fastDrawBlack = typeof(WorldRenderFastPathPatch).GetMethod(
                nameof(TryFastDrawBlack), AnyFlags, null, new[] { typeof(Main), typeof(bool) }, null);
            if (drawBlack is null || fastDrawBlack is null)
            {
                return "off";
            }

            _drawBlackNeedsSunkenSeaGuard = false;
            _drawBlackNeedsInnoVaultGuard = false;
            _sunkenSeaBiome = null;

            IlInspectionResult info = IlConflictGuard.Inspect(drawBlack);
            bool allowColMajor = true;
            foreach (string src in info.ExternalILHookSources)
            {
                if (src == "CalamityMod:CalamityMod.BiomeManagers.SunkenSeaBiome.ChangeBlackThreshold")
                {
                    _drawBlackNeedsSunkenSeaGuard = true;
                }
                else if (src.StartsWith(InnoVaultPerfInspector.DrawBlackTakeoverPrefix, StringComparison.Ordinal) &&
                         InnoVaultPerfInspector.CanInspectScenarios)
                {
                    _drawBlackNeedsInnoVaultGuard = true;
                }
                else
                {
                    allowColMajor = false;
                    break;
                }
            }

            if (allowColMajor && _drawBlackNeedsSunkenSeaGuard)
            {
                if (ModLoader.TryGetMod("CalamityMod", out Mod? calMod) && calMod.Code is not null)
                {
                    Type? sunkenType = calMod.Code.GetType("CalamityMod.BiomeManagers.SunkenSeaBiome", false);
                    if (sunkenType is not null && ModContent.TryFind(calMod.Name, sunkenType.Name, out ModBiome biome))
                    {
                        _sunkenSeaBiome = biome;
                    }
                }
                if (_sunkenSeaBiome is null)
                {
                    allowColMajor = false;
                }
            }

            var endOfChainOrder = new DetourConfig("app.com.tmlpocket.perf.worldrender.black.end", priority: null);
            if (allowColMajor)
            {
                // EndOfChain ILHook keeps every external On_Main.DrawBlack detour
                // (e.g. SunkenSeaBiome.ForceDrawBlack, CalamityOverhaul.SubworldDrawBlackFix)
                // outermost and falls through to vanilla+mod IL in Sunken Sea or InnoVault scenarios.
                GuardedHookResult fastRes = IlConflictGuard.TryInstallFastPathILHook(
                    "Main.DrawBlackColMajor",
                    drawBlack,
                    fastDrawBlack,
                    config: endOfChainOrder,
                    skipIfExternalILHook: false);
                if (fastRes.Hook is not null)
                {
                    created.Add(fastRes.Hook);
                    return "on";
                }
            }

            // Unrecognized ILHooks on DrawBlack: preserve mod ILHooks untouched while
            // short-circuiting LiquidRenderer.HasFullWater on dry viewports.
            GuardedHookResult ilRes = IlConflictGuard.TryInstallILHook(
                "Main.DrawBlackWaterGuard",
                drawBlack,
                TryPatchDrawBlackWaterGuard,
                skipIfExternalILHook: false,
                config: endOfChainOrder);
            if (ilRes.Hook is not null)
            {
                created.Add(ilRes.Hook);
                return "il-water";
            }

            return "off";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWorldRender] drawBlackColMajor skipped: {ex.Message}");
            return "off";
        }
    }

    private static bool TryPatchDrawBlackWaterGuard(ILContext il)
    {
        MethodInfo? replacement = typeof(WorldRenderFastPathPatch).GetMethod(
            nameof(HasFullWaterFast), BindingFlags.Static | BindingFlags.NonPublic);
        if (replacement is null)
        {
            return false;
        }

        int replaced = 0;
        for (int i = 0; i < il.Instrs.Count; i++)
        {
            Instruction ins = il.Instrs[i];
            if ((ins.OpCode == CecilOpCodes.Callvirt || ins.OpCode == CecilOpCodes.Call) &&
                ins.Operand is MethodReference mr &&
                mr.Name == "HasFullWater" &&
                mr.DeclaringType.FullName == "Terraria.GameContent.Liquid.LiquidRenderer" &&
                mr.Parameters.Count == 2)
            {
                ins.OpCode = CecilOpCodes.Call;
                ins.Operand = il.Import(replacement);
                replaced++;
            }
        }

        return replaced > 0;
    }

    private static bool HasFullWaterFast(LiquidRenderer renderer, int x, int y)
    {
        if (!Main.drawToScreen && RenderTargetCachePatch.IsWaterCleanEmpty)
        {
            return false;
        }

        return renderer.HasFullWater(x, y);
    }

    private static bool TryFastDrawBlack(Main self, bool force)
    {
        if (_drawBlackNeedsInnoVaultGuard && InnoVaultPerfInspector.IsScenarioEnvironmentActive())
        {
            return false;
        }

        if (_drawBlackNeedsSunkenSeaGuard && Main.BackgroundEnabled &&
            _sunkenSeaBiome is not null && Main.LocalPlayer?.InModBiome(_sunkenSeaBiome) == true)
        {
            return false;
        }

        if (Main.shimmerAlpha == 1f)
        {
            return true;
        }

        bool drawToScreen = Main.drawToScreen;
        Vector2 screenPosition = Main.screenPosition;
        Vector2 offset = drawToScreen ? Vector2.Zero : new Vector2(Main.offScreenRange, Main.offScreenRange);
        Color tileColor = Main.tileColor;
        int avg = (tileColor.R + tileColor.G + tileColor.B) / 3;
        float baseThreshold = (float)((double)avg * 0.4) / 255f;
        if (Lighting.Mode == LightMode.Retro)
        {
            baseThreshold = Math.Max(0f, (float)(tileColor.R - 55) / 255f);
        }
        else if (Lighting.Mode == LightMode.Trippy)
        {
            baseThreshold = Math.Max(0f, (float)(avg - 55) / 255f);
        }

        Point overdraw = Main.GetScreenOverdrawOffset();
        int padX = -Main.offScreenRange / 16 + overdraw.X;
        int padY = -Main.offScreenRange / 16 + overdraw.Y;
        int minX = (int)((screenPosition.X - offset.X) / 16f - 1f) + padX;
        int maxX = (int)((screenPosition.X + Main.screenWidth + offset.X) / 16f) + 2 - padX;
        int minY = (int)((screenPosition.Y - offset.Y) / 16f - 1f) + padY;
        int maxY = (int)((screenPosition.Y + Main.screenHeight + offset.Y) / 16f) + 5 - padY;

        int maxTilesX = Main.maxTilesX;
        int maxTilesY = Main.maxTilesY;
        if (minX < 0) minX = padX;
        if (maxX > maxTilesX) maxX = maxTilesX - padX;
        if (minY < 0) minY = padY;
        if (maxY > maxTilesY) maxY = maxTilesY - padY;

        double worldSurface = Main.worldSurface;
        int underworldLayer = Main.UnderworldLayer;
        if (!force)
        {
            if (minY < maxTilesY / 2)
            {
                int surfCap = (int)worldSurface + 1;
                if (maxY > surfCap) maxY = surfCap;
                if (minY > surfCap) minY = surfCap;
            }
            else
            {
                if (maxY < underworldLayer) maxY = underworldLayer;
                if (minY < underworldLayer) minY = underworldLayer;
            }
        }

        if (minX >= maxX || minY >= maxY)
        {
            return true;
        }

        // Preserve vanilla InWorld bailout check before iterating.
        if (!WorldGen.InWorld(minX, minY) || !WorldGen.InWorld(maxX - 1, maxY - 1))
        {
            return false;
        }

        bool edgeActive = LiquidEdgeRenderer.Active;
        bool showInvisible = Main.ShouldShowInvisibleWalls();
        bool checkWater = !(!drawToScreen && RenderTargetCachePatch.IsWaterCleanEmpty);
        LiquidRenderer? liquidRenderer = checkWater ? LiquidRenderer.Instance : null;
        Tilemap tilemap = Main.tile;
        bool[] blockLight = Main.tileBlockLight;
        bool[] wallTransparent = WallID.Sets.Transparent;
        Texture2D blackTex = TextureAssets.BlackTile.Value;
        SpriteBatch sb = Main.spriteBatch;
        Vector2 originShift = offset - screenPosition;

        // Column-major traversal matching Main.tile[x, y] and Lighting grid layout; emits vertical strips.
        for (int x = minX; x < maxX; x++)
        {
            int y = minY;
            while (y < maxY)
            {
                int runStart = y;
                for (; y < maxY; y++)
                {
                    bool inUnderworld = y >= underworldLayer;
                    float threshold = inUnderworld ? 0.2f : baseThreshold;
                    Tile testTile = tilemap[x, y];
                    float brightness = (float)Math.Floor(Lighting.Brightness(x, y) * 255f) / 255f;

                    if (brightness > threshold)
                    {
                        break;
                    }

                    // Reordered: skip HasFullWater when brightness < 1/51 (99% of dark tiles) or viewport is dry.
                    if (edgeActive && liquidRenderer is not null && brightness >= 1f / 51f)
                    {
                        if ((((testTile.Slope != SlopeType.Solid || testTile.IsHalfBlock) && brightness >= 1f / 51f) ||
                             brightness > 1f / 51f) &&
                            liquidRenderer.HasFullWater(x, y))
                        {
                            break;
                        }
                    }

                    byte liquid = testTile.LiquidAmount;
                    bool darkEnough = (!inUnderworld && liquid < 250) || WorldGen.SolidTile(testTile) || (liquid >= 200 && brightness == 0f);
                    if (!darkEnough)
                    {
                        break;
                    }

                    bool solidOpaque = testTile.HasTile && blockLight[testTile.TileType] && (!testTile.IsTileInvisible | showInvisible);
                    bool wallOpaque = !wallTransparent[testTile.WallType] && (!testTile.IsWallInvisible | showInvisible);
                    if (!solidOpaque && !wallOpaque)
                    {
                        break;
                    }

                    if (!drawToScreen && liquidRenderer is not null &&
                        testTile.WallType == 0 && !testTile.IsHalfBlock && (double)y > worldSurface &&
                        liquidRenderer.HasFullWater(x, y))
                    {
                        break;
                    }
                }

                int runLen = y - runStart;
                if (runLen > 0)
                {
                    sb.Draw(
                        blackTex,
                        new Vector2(x << 4, runStart << 4) + originShift,
                        new Rectangle(0, 0, 16, runLen << 4),
                        Color.Black);
                }

                y++;
            }
        }

        return true;
    }

    // =========================================================================
    // #23: WallDrawing.DrawWalls fast path
    // =========================================================================

    private static string TryInstallDrawWalls(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type wdType = typeof(WallDrawing);
            MethodInfo? drawWalls = wdType.GetMethod(nameof(WallDrawing.DrawWalls), AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? getTex = wdType.GetMethod(
                "GetTileDrawTexture", AnyFlags, null, new[] { typeof(Tile), typeof(int), typeof(int) }, null);
            const BindingFlags InstNonPublic = BindingFlags.Instance | BindingFlags.NonPublic;
            const BindingFlags StatNonPublic = BindingFlags.Static | BindingFlags.NonPublic;
            if (drawWalls is null || getTex is null ||
                wdType.GetField("_tileArray", InstNonPublic)?.FieldType != typeof(Tilemap) ||
                wdType.GetField("_shouldShowInvisibleWalls", InstNonPublic)?.FieldType != typeof(bool) ||
                wdType.GetField("_glowPaintColors", StatNonPublic)?.FieldType != typeof(VertexColors))
            {
                return "off";
            }

            IlInspectionResult wallInfo = IlConflictGuard.Inspect(drawWalls);
            bool allowFastWalls = !wallInfo.HasExternalDetours;
            bool needsMultiVariant = false;
            if (allowFastWalls && wallInfo.HasExternalILHooks)
            {
                foreach (string src in wallInfo.ExternalILHookSources)
                {
                    if (src == "CalamityMod:CalamityMod.Systems.MultiVariantWallDrawingSystem.DrawingFrameOffsetForWallSupport")
                    {
                        needsMultiVariant = true;
                    }
                    else
                    {
                        allowFastWalls = false;
                        break;
                    }
                }
            }

            if (allowFastWalls && needsMultiVariant && !TryBindCalamityMultiVariantWalls())
            {
                allowFastWalls = false;
            }

            if (allowFastWalls)
            {
                _animatedWallMask = BuildAnimatedWallMask();
                _canTrustAnimatedWallTracking = true;
                _lastWallsHadAnimated = false;
                _wallGetTileDrawTexture = (WallGetTileDrawTextureDelegate)Delegate.CreateDelegate(
                    typeof(WallGetTileDrawTextureDelegate), getTex);
                created.Add(new Hook(drawWalls, (DrawWallsHook)OnDrawWalls, order));
                return needsMultiVariant ? "on(calamity)" : "on";
            }

            // Unrecognized external DrawWalls hooks: preserve mod ILHooks
            // while fast-inlining FullTile occlusion (center tile before cross-column neighbors) and
            // IsLoaded-gated LoadWall inside the vanilla loop.
            _canTrustAnimatedWallTracking = false;
            _lastWallsHadAnimated = true;
            var endOfChainOrder = new DetourConfig("app.com.tmlpocket.perf.worldrender.walls.end", priority: null);
            GuardedHookResult ilRes = IlConflictGuard.TryInstallILHook(
                "WallDrawing.DrawWallsInnerFast",
                drawWalls,
                TryPatchDrawWallsInnerFast,
                skipIfExternalILHook: false,
                config: endOfChainOrder);
            if (ilRes.Hook is not null)
            {
                created.Add(ilRes.Hook);
                return "il-inner";
            }

            return "off";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWorldRender] drawWallsFast skipped: {ex.Message}");
            return "off";
        }
    }

    private static bool TryPatchDrawWallsInnerFast(ILContext il)
    {
        MethodInfo? fullTileFast = typeof(WorldRenderFastPathPatch).GetMethod(
            nameof(FullTileFast), BindingFlags.Static | BindingFlags.NonPublic);
        MethodInfo? loadWallFast = typeof(WorldRenderFastPathPatch).GetMethod(
            nameof(LoadWallIfNeeded), BindingFlags.Static | BindingFlags.NonPublic);
        if (fullTileFast is null || loadWallFast is null)
        {
            return false;
        }

        int replaced = 0;
        for (int i = 0; i < il.Instrs.Count; i++)
        {
            Instruction ins = il.Instrs[i];
            if ((ins.OpCode == CecilOpCodes.Call || ins.OpCode == CecilOpCodes.Callvirt) &&
                ins.Operand is MethodReference mr)
            {
                if (mr.Name == "FullTile" &&
                    mr.DeclaringType.FullName == "Terraria.GameContent.Drawing.WallDrawing" &&
                    mr.Parameters.Count == 2)
                {
                    ins.OpCode = CecilOpCodes.Call;
                    ins.Operand = il.Import(fullTileFast);
                    replaced++;
                }
                else if (mr.Name == "LoadWall" &&
                    mr.DeclaringType.FullName == "Terraria.Main" &&
                    mr.Parameters.Count == 1)
                {
                    ins.OpCode = CecilOpCodes.Call;
                    ins.Operand = il.Import(loadWallFast);
                    replaced++;
                }
            }
        }

        return replaced > 0;
    }

    private static bool FullTileFast(WallDrawing self, int x, int y)
    {
        Tilemap tileArray = WallDrawingTileArrayRef(self);
        if (x <= 0 || y < 0 || x >= tileArray.Width - 1 || y >= tileArray.Height)
        {
            return false;
        }
        Tile tile = tileArray[x, y];
        return IsFullOccludingTileFast(
            tileArray,
            tile,
            x,
            y,
            WallDrawingShowInvisibleRef(self),
            Main.tileSolid,
            Main.tileSolidTop,
            Main.tileLargeFrames,
            TileID.Sets.DrawsWalls);
    }

    private static void LoadWallIfNeeded(Main main, int wall)
    {
        var wallAssets = TextureAssets.Wall;
        if ((uint)wall < (uint)wallAssets.Length && !wallAssets[wall].IsLoaded)
        {
            main.LoadWall(wall);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFullOccludingTileFast(
        Tilemap tileArray, Tile tile, int x, int y,
        bool showInvisibleWalls, bool[] tileSolid, bool[] tileSolidTop,
        byte[] tileLargeFrames, bool[] drawsWalls)
    {
        // Fast reject: air, actuated, sloped, and half blocks never fully occlude the wall behind them.
        if (!tile.HasTile || tile.IsActuated || tile.BlockType != BlockType.Solid)
        {
            return false;
        }

        ushort type = tile.TileType;
        if (!tileSolid[type] || tileSolidTop[type])
        {
            return false;
        }

        if (type < drawsWalls.Length && drawsWalls[type])
        {
            return false;
        }

        if (tile.IsTileInvisible && !showInvisibleWalls)
        {
            return false;
        }

        int frameX = tile.TileFrameX;
        int frameY = tile.TileFrameY;
        bool frameOccludes;
        if (tileLargeFrames[type] > 0)
        {
            frameOccludes = (frameY == 18 || frameY == 108) &&
                ((frameX >= 18 && frameX <= 54) || (frameX >= 108 && frameX <= 144));
        }
        else if (frameY == 18)
        {
            frameOccludes = (frameX >= 18 && frameX <= 54) || (frameX >= 108 && frameX <= 144);
        }
        else if (frameY >= 90 && frameY <= 196)
        {
            frameOccludes = frameX <= 70 || (frameX >= 144 && frameX <= 232);
        }
        else
        {
            frameOccludes = false;
        }

        if (!frameOccludes)
        {
            return false;
        }

        return tileArray[x - 1, y].BlockType == BlockType.Solid && tileArray[x + 1, y].BlockType == BlockType.Solid;
    }

    private static bool TryBindCalamityMultiVariantWalls()
    {
        _hasMultiVariantWalls = false;
        _multiVariantWallHandlers = Array.Empty<PopulateWallVariantDelegate?>();
        if (!ModLoader.TryGetMod("CalamityMod", out Mod? calMod) || calMod.Code is null)
        {
            return false;
        }

        Type? mvType = calMod.Code.GetType("CalamityMod.Walls.MultiVariantModWall", false);
        MethodInfo? populateBase = mvType?.GetMethod(
            "PopulateWallVariant",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new[] { typeof(int), typeof(int), typeof(int).MakeByRefType(), typeof(int).MakeByRefType() },
            null);
        if (mvType is null || populateBase is null)
        {
            return false;
        }

        int wallCount = WallLoader.WallCount;
        if (wallCount <= 0)
        {
            return false;
        }

        var handlers = new PopulateWallVariantDelegate?[wallCount];
        bool any = false;
        for (int w = WallID.Count; w < wallCount; w++)
        {
            ModWall? modWall = WallLoader.GetWall(w);
            if (modWall is null || !mvType.IsInstanceOfType(modWall))
            {
                continue;
            }

            MethodInfo? impl = modWall.GetType().GetMethod(
                "PopulateWallVariant",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(int), typeof(int), typeof(int).MakeByRefType(), typeof(int).MakeByRefType() },
                null);
            if (impl is not null)
            {
                handlers[w] = (PopulateWallVariantDelegate)Delegate.CreateDelegate(
                    typeof(PopulateWallVariantDelegate), modWall, impl);
                any = true;
            }
        }

        _multiVariantWallHandlers = handlers;
        _hasMultiVariantWalls = any;
        return true;
    }

    private static readonly int[] VanillaAnimatedWallIds =
    {
        44, 136, 137, 144, 168, 169, 172, 225, 226, 227, 242, 243, 346
    };

    private static bool[] BuildAnimatedWallMask()
    {
        int wallCount = Math.Max(WallLoader.WallCount, WallID.Count);
        bool[] mask = new bool[wallCount];
        for (int i = 0; i < VanillaAnimatedWallIds.Length; i++)
        {
            int id = VanillaAnimatedWallIds[i];
            if ((uint)id < (uint)mask.Length) mask[id] = true;
        }

        MethodInfo? animateBase = typeof(ModWall).GetMethod(
            nameof(ModWall.AnimateWall), BindingFlags.Instance | BindingFlags.Public);
        for (int w = 0; w < wallCount; w++)
        {
            if (TileDrawBatchPatch.MayHaveWallPreDraw(w) || TileDrawBatchPatch.MayHaveWallPostDraw(w))
            {
                mask[w] = true;
                continue;
            }

            if (w >= WallID.Count)
            {
                ModWall? mw = WallLoader.GetWall(w);
                if (mw is not null && OverridesBaseMethod(mw.GetType(), animateBase))
                {
                    mask[w] = true;
                }
            }
        }

        return mask;
    }

    private static void OnDrawWalls(DrawWallsOrig orig, WallDrawing self)
    {
        float gfxQuality = Main.gfxQuality;
        int offScreenRange = Main.offScreenRange;
        bool drawToScreen = Main.drawToScreen;
        Vector2 screenPosition = Main.screenPosition;
        int screenPosX = (int)screenPosition.X;
        int screenPosY = (int)screenPosition.Y;
        int screenWidth = Main.screenWidth;
        int screenHeight = Main.screenHeight;
        int maxTilesX = Main.maxTilesX;
        int maxTilesY = Main.maxTilesY;
        int[] wallBlend = Main.wallBlend;
        SpriteBatch spriteBatch = Main.spriteBatch;
        TileBatch tileBatch = Main.tileBatch;
        Tilemap tileArray = Main.tile;
        WallDrawingTileArrayRef(self) = tileArray;

        int outlineBase = (int)(120f * (1f - gfxQuality) + 40f * gfxQuality);
        int outlineR = (int)(outlineBase * 0.4f);
        int outlineG = (int)(outlineBase * 0.35f);
        int outlineB = (int)(outlineBase * 0.3f);

        Vector2 offset = drawToScreen ? Vector2.Zero : new Vector2(offScreenRange, offScreenRange);
        int firstX = (int)((screenPosition.X - offset.X) / 16f - 1f);
        int lastX = (int)((screenPosition.X + screenWidth + offset.X) / 16f) + 2;
        int firstY = (int)((screenPosition.Y - offset.Y) / 16f - 1f);
        int lastY = (int)((screenPosition.Y + screenHeight + offset.Y) / 16f) + 5;
        int padX = offScreenRange / 16;
        int padY = offScreenRange / 16;
        if (firstX - padX < 4) firstX = padX + 4;
        if (lastX + padX > maxTilesX - 4) lastX = maxTilesX - padX - 4;
        if (firstY - padY < 4) firstY = padY + 4;
        if (lastY + padY > maxTilesY - 4) lastY = maxTilesY - padY - 4;

        Point overdraw = Main.GetScreenOverdrawOffset();
        int xStart = firstX - padX + overdraw.X;
        int xEnd = lastX + padX - overdraw.X;
        int yStart = firstY - padY + overdraw.Y;
        int yEnd = lastY + padY - overdraw.Y;
        // Clamp after applying overdraw so zoom-out mods (negative overdraw) cannot index tileArray[x±1, y] OOB.
        ClampTileDrawRange(ref xStart, ref xEnd, ref yStart, ref yEnd,
            Math.Min(maxTilesX, tileArray.Width), Math.Min(maxTilesY, tileArray.Height), border: 1);

        bool showInvisibleWalls = WallDrawingShowInvisibleRef(self);
        VertexColors glowPaintColors = WallDrawingGlowPaintRef(null);
        bool notRetro = Lighting.NotRetro;
        bool[] wallLight = Main.wallLight;
        byte[] wallFrame = Main.wallFrame;
        byte[] wallFrameCounter = Main.wallFrameCounter;
        bool[] tileSolid = Main.tileSolid;
        bool[] tileSolidTop = Main.tileSolidTop;
        byte[] tileLargeFrames = Main.tileLargeFrames;
        bool[] drawsWalls = TileID.Sets.DrawsWalls;
        bool[] animWallMask = _animatedWallMask;
        bool hasMultiVariant = _hasMultiVariantWalls;
        PopulateWallVariantDelegate?[] multiHandlers = _multiVariantWallHandlers;
        var wallAssets = TextureAssets.Wall;
        Texture2D wallOutlineTex = TextureAssets.WallOutline.Value;
        int underworldLayer = Main.UnderworldLayer;
        VertexColors vertices = default;
        Rectangle srcRect = new Rectangle(0, 0, 32, 32);
        Rectangle outlineLeft = new Rectangle(0, 0, 2, 16);
        Rectangle outlineRight = new Rectangle(14, 0, 2, 16);
        Rectangle outlineTop = new Rectangle(0, 0, 16, 2);
        Rectangle outlineBottom = new Rectangle(0, 14, 16, 2);

        // Hoist direct LightMap array lookup once per DrawWalls pass to avoid repeated
        // Lighting.GetColor + Lighting.GetCornerColors calls per wall tile.
        Vector3[] lightColors = Array.Empty<Vector3>();
        int lightAreaX = 0, lightAreaY = 0, lightAreaW = 0, lightAreaH = 0, lightMapH = 0;
        bool directLight = !Main.gameMenu &&
            LightingFastColorPatch.IsDirectLightGridSafe &&
            LightingFastColorPatch.TryGetActiveLightGrid(
                out lightColors, out lightAreaX, out lightAreaY,
                out lightAreaW, out lightAreaH, out lightMapH);
        float centerLightScale = Lighting.GlobalBrightness * 255f;
        float cornerLightFactor = Lighting.GlobalBrightness * 63.75f;
        bool canDirectCorners = directLight && lightAreaW >= 3 && lightAreaH >= 3;
        bool sawAnimatedWall = false;

        for (int x = xStart; x < xEnd; x++)
        {
            float drawBaseX = (x << 4) - screenPosX + offset.X;
            int ldx = x - lightAreaX;
            bool colInLight = directLight && (uint)ldx < (uint)lightAreaW;
            bool colInCornerLight = canDirectCorners && (uint)(ldx - 1) < (uint)(lightAreaW - 2);
            int colBaseIdx = ldx * lightMapH;

            for (int y = yStart; y < yEnd; y++)
            {
                Tile tile = tileArray[x, y];
                ushort wall = tile.WallType;
                if (wall == 0 ||
                    IsFullOccludingTileFast(tileArray, tile, x, y, showInvisibleWalls, tileSolid, tileSolidTop, tileLargeFrames, drawsWalls) ||
                    ((wall == 318 || tile.IsWallInvisible) && !showInvisibleWalls))
                {
                    continue;
                }

                bool drawWall = !TileDrawBatchPatch.MayHaveWallPreDraw(wall) || WallLoader.PreDraw(x, y, wall, spriteBatch);
                if (drawWall)
                {
                    Color color;
                    int ldy = y - lightAreaY;
                    bool cellInLight = colInLight && (uint)ldy < (uint)lightAreaH;
                    if (wall == 318 || tile.IsWallFullbright)
                    {
                        color = Color.White;
                    }
                    else if (directLight)
                    {
                        if (cellInLight)
                        {
                            ref Vector3 c = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(lightColors), colBaseIdx + ldy);
                            color = default;
                            color.PackedValue = LightingFastColorPatch.PackColor(
                                c.X * centerLightScale, c.Y * centerLightScale, c.Z * centerLightScale);
                        }
                        else
                        {
                            color = new Color(0, 0, 0, 255);
                        }
                    }
                    else
                    {
                        color = Lighting.GetColor(x, y);
                    }

                    if ((color.PackedValue & 0x00FFFFFFu) == 0u && y < underworldLayer)
                    {
                        continue;
                    }

                    if (!sawAnimatedWall && ((uint)wall >= (uint)animWallMask.Length || animWallMask[wall]))
                    {
                        sawAnimatedWall = true;
                    }

                    if (!wallAssets[wall].IsLoaded)
                    {
                        Main.instance.LoadWall(wall);
                    }

                    srcRect.X = tile.WallFrameX;
                    if ((uint)(wall - 242) <= 1u)
                    {
                        int anim = (wallFrameCounter[wall] + x * 11 + y * 27) % 160;
                        srcRect.Y = tile.WallFrameY + 180 * (anim / 20);
                    }
                    else
                    {
                        srcRect.Y = tile.WallFrameY + wallFrame[wall] * 180;
                    }

                    if (hasMultiVariant && (uint)wall < (uint)multiHandlers.Length)
                    {
                        PopulateWallVariantDelegate? populate = multiHandlers[wall];
                        if (populate is not null)
                        {
                            int fxOff = 0;
                            int fyOff = 0;
                            populate(x, y, ref fxOff, ref fyOff);
                            srcRect.X += fxOff;
                            srcRect.Y += fyOff;
                        }
                    }

                    float drawBaseY = (y << 4) - screenPosY + offset.Y;
                    Texture2D tex = _wallGetTileDrawTexture!(self, tile, x, y);

                    if (notRetro && !wallLight[wall] && wall != 241 && (wall < 88 || wall > 93) && !WorldGen.SolidTile(tile))
                    {
                        if (wall == 346 || wall == 44)
                        {
                            Color disco = new Color((byte)Main.DiscoR, (byte)Main.DiscoG, (byte)Main.DiscoB);
                            vertices.TopLeftColor = disco;
                            vertices.TopRightColor = disco;
                            vertices.BottomLeftColor = disco;
                            vertices.BottomRightColor = disco;
                        }
                        else if (tile.IsWallFullbright)
                        {
                            vertices = glowPaintColors;
                        }
                        else
                        {
                            if (colInCornerLight && (uint)(ldy - 1) < (uint)(lightAreaH - 2))
                            {
                                int mid = colBaseIdx + ldy;
                                ref Vector3 baseRef = ref MemoryMarshal.GetArrayDataReference(lightColors);
                                ref Vector3 cMid = ref Unsafe.Add(ref baseRef, mid);
                                ref Vector3 cUp = ref Unsafe.Add(ref cMid, -1);
                                ref Vector3 cDown = ref Unsafe.Add(ref cMid, 1);
                                ref Vector3 cLeft = ref Unsafe.Add(ref baseRef, mid - lightMapH);
                                ref Vector3 cTL = ref Unsafe.Add(ref cLeft, -1);
                                ref Vector3 cBL = ref Unsafe.Add(ref cLeft, 1);
                                ref Vector3 cRight = ref Unsafe.Add(ref baseRef, mid + lightMapH);
                                ref Vector3 cTR = ref Unsafe.Add(ref cRight, -1);
                                ref Vector3 cBR = ref Unsafe.Add(ref cRight, 1);

                                float lmX = cLeft.X + cMid.X, lmY = cLeft.Y + cMid.Y, lmZ = cLeft.Z + cMid.Z;
                                float rmX = cRight.X + cMid.X, rmY = cRight.Y + cMid.Y, rmZ = cRight.Z + cMid.Z;
                                vertices = default;
                                vertices.TopLeftColor.PackedValue = LightingFastColorPatch.PackColor(
                                    (cUp.X + cTL.X + lmX) * cornerLightFactor,
                                    (cUp.Y + cTL.Y + lmY) * cornerLightFactor,
                                    (cUp.Z + cTL.Z + lmZ) * cornerLightFactor);
                                vertices.TopRightColor.PackedValue = LightingFastColorPatch.PackColor(
                                    (cUp.X + cTR.X + rmX) * cornerLightFactor,
                                    (cUp.Y + cTR.Y + rmY) * cornerLightFactor,
                                    (cUp.Z + cTR.Z + rmZ) * cornerLightFactor);
                                vertices.BottomLeftColor.PackedValue = LightingFastColorPatch.PackColor(
                                    (cDown.X + cBL.X + lmX) * cornerLightFactor,
                                    (cDown.Y + cBL.Y + lmY) * cornerLightFactor,
                                    (cDown.Z + cBL.Z + lmZ) * cornerLightFactor);
                                vertices.BottomRightColor.PackedValue = LightingFastColorPatch.PackColor(
                                    (cDown.X + cBR.X + rmX) * cornerLightFactor,
                                    (cDown.Y + cBR.Y + rmY) * cornerLightFactor,
                                    (cDown.Z + cBR.Z + rmZ) * cornerLightFactor);
                            }
                            else
                            {
                                Lighting.GetCornerColors(x, y, out vertices);
                            }

                            if ((uint)(wall - 341) <= 4u)
                            {
                                vertices.TopLeftColor = Color.Lerp(vertices.TopLeftColor, Color.White, 0.5f);
                                vertices.TopRightColor = Color.Lerp(vertices.TopRightColor, Color.White, 0.5f);
                                vertices.BottomLeftColor = Color.Lerp(vertices.BottomLeftColor, Color.White, 0.5f);
                                vertices.BottomRightColor = Color.Lerp(vertices.BottomRightColor, Color.White, 0.5f);
                            }
                        }

                        tileBatch.Draw(tex, new Vector2(drawBaseX - 8f, drawBaseY - 8f), srcRect, vertices, Vector2.Zero, 1f, SpriteEffects.None);
                    }
                    else
                    {
                        Color drawColor = color;
                        if (wall == 44 || wall == 346)
                        {
                            drawColor = new Color(Main.DiscoR, Main.DiscoG, Main.DiscoB);
                        }
                        if ((uint)(wall - 341) <= 4u)
                        {
                            drawColor = Color.Lerp(drawColor, Color.White, 0.5f);
                        }

                        spriteBatch.Draw(tex, new Vector2(drawBaseX - 8f, drawBaseY - 8f), srcRect, drawColor, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                    }

                    if (color.R > outlineR || color.G > outlineG || color.B > outlineB)
                    {
                        int blendHere = wallBlend[wall];
                        ushort wLeft = tileArray[x - 1, y].WallType;
                        if (wLeft > 0 && wallBlend[wLeft] != blendHere)
                        {
                            spriteBatch.Draw(wallOutlineTex, new Vector2(drawBaseX, drawBaseY), outlineLeft, color, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                        }

                        ushort wRight = tileArray[x + 1, y].WallType;
                        if (wRight > 0 && wallBlend[wRight] != blendHere)
                        {
                            spriteBatch.Draw(wallOutlineTex, new Vector2(drawBaseX + 14f, drawBaseY), outlineRight, color, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                        }

                        ushort wTop = tileArray[x, y - 1].WallType;
                        if (wTop > 0 && wallBlend[wTop] != blendHere)
                        {
                            spriteBatch.Draw(wallOutlineTex, new Vector2(drawBaseX, drawBaseY), outlineTop, color, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                        }

                        ushort wBottom = tileArray[x, y + 1].WallType;
                        if (wBottom > 0 && wallBlend[wBottom] != blendHere)
                        {
                            spriteBatch.Draw(wallOutlineTex, new Vector2(drawBaseX, drawBaseY + 14f), outlineBottom, color, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                        }
                    }
                }

                if (TileDrawBatchPatch.MayHaveWallPostDraw(wall))
                {
                    WallLoader.PostDraw(x, y, wall, spriteBatch);
                }
            }
        }

        _lastWallsHadAnimated = sawAnimatedWall;
        Main.instance.DrawTileCracks(2, Main.LocalPlayer.hitReplace);
        Main.instance.DrawTileCracks(2, Main.LocalPlayer.hitTile);
    }

    // =========================================================================
    // S1-A: DrawSingleTile_SlicedBlock uniform / fullbright / saturated collapse
    // =========================================================================

    private static bool TryInstallSlicedBlockCollapse(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type td = typeof(TileDrawing);
            MethodInfo? slicedBlock = td.GetMethod(
                "DrawSingleTile_SlicedBlock",
                AnyFlags,
                null,
                new[] { typeof(Vector2), typeof(int), typeof(int), typeof(TileDrawInfo) },
                null);
            if (slicedBlock is null ||
                td.GetField("_highQualityLightingRequirement", AnyFlags)?.FieldType != typeof(Color) ||
                td.GetField("_mediumQualityLightingRequirement", AnyFlags)?.FieldType != typeof(Color) ||
                HasExternalHooks(slicedBlock))
            {
                return false;
            }

            created.Add(new Hook(slicedBlock, (DrawSlicedBlockHook)OnDrawSingleTileSlicedBlock, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWorldRender] slicedCollapse skipped: {ex.Message}");
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldTileShineFast(ushort type, short frameX)
    {
        if ((Main.shimmerAlpha > 0f && Main.tileSolid[type]) || type == 165)
        {
            return true;
        }

        if (!Main.tileShine2[type])
        {
            return false;
        }

        return type switch
        {
            467 or 468 => frameX >= 144 && frameX < 178,
            21 or 441 => frameX >= 36 && frameX < 178,
            _ => true,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint PackSliceLight(Vector3 light)
    {
        int r = (int)(light.X * 255f);
        int g = (int)(light.Y * 255f);
        int b = (int)(light.Z * 255f);
        if (r > 255) r = 255;
        else if (r < 0) r = 0;
        if (g > 255) g = 255;
        else if (g < 0) g = 0;
        if (b > 255) b = 255;
        else if (b < 0) b = 0;
        return (uint)(r | (g << 8) | (b << 16) | -16777216);
    }

    internal static uint ComputeFullbrightSlicePacked(
        Vector3 baseLight,
        Vector3 tint,
        bool hasTint,
        bool isInactive,
        bool shouldShine,
        Tile tileCache,
        ushort tileType)
    {
        // Vanilla fullbrightBlock() averages _glowPaintColorSlices[i] (1,1,1) with tileLight,
        // then applies GetFinalLight (tint, actColor / shine).
        Vector3 light = new Vector3(
            (1f + baseLight.X) * 0.5f,
            (1f + baseLight.Y) * 0.5f,
            (1f + baseLight.Z) * 0.5f);
        if (hasTint) light *= tint;
        if (isInactive) light *= 0.4f;
        else if (shouldShine) Main.shine(ref light, tileType);
        return PackSliceLight(light);
    }

    internal static bool TryPackUniformSlices(
        ReadOnlySpan<Vector3> slices,
        Vector3 baseLight,
        Vector3 tint,
        bool hasTint,
        bool isInactive,
        bool shouldShine,
        Tile tileCache,
        ushort tileType,
        Span<uint> outPacked,
        out uint uniformPacked)
    {
        uint first = 0u;
        bool allSame = true;
        for (int i = 0; i < slices.Length; i++)
        {
            Vector3 s = slices[i];
            Vector3 light = new Vector3(
                (s.X + baseLight.X) * 0.5f,
                (s.Y + baseLight.Y) * 0.5f,
                (s.Z + baseLight.Z) * 0.5f);
            if (hasTint) light *= tint;
            if (isInactive) light *= 0.4f;
            else if (shouldShine) Main.shine(ref light, tileType);
            uint packed = PackSliceLight(light);
            outPacked[i] = packed;
            if (i == 0) first = packed;
            else if (packed != first) allSame = false;
        }

        uniformPacked = first;
        return allSame;
    }

    [SkipLocalsInit]
    private static void OnDrawSingleTileSlicedBlock(
        DrawSlicedBlockOrig orig,
        TileDrawing self,
        Vector2 normalTilePosition,
        int tileX,
        int tileY,
        TileDrawInfo drawData)
    {
        Color tileLightColor = drawData.tileLight;
        Color highReq = TileDrawingHighQualLightRef(self);
        bool use9Slice = tileLightColor.R > highReq.R || tileLightColor.G > highReq.G || tileLightColor.B > highReq.B;
        bool use4Slice = false;
        if (!use9Slice)
        {
            Color medReq = TileDrawingMedQualLightRef(self);
            use4Slice = tileLightColor.R > medReq.R || tileLightColor.G > medReq.G || tileLightColor.B > medReq.B;
        }

        SpriteBatch sb = Main.spriteBatch;
        int baseSrcX = drawData.tileFrameX + drawData.addFrX;
        int baseSrcY = drawData.tileFrameY + drawData.addFrY;

        if (!use9Slice && !use4Slice)
        {
            sb.Draw(
                drawData.drawTexture,
                normalTilePosition,
                new Rectangle(baseSrcX, baseSrcY, drawData.tileWidth, drawData.tileHeight),
                drawData.finalColor,
                0f,
                Vector2.Zero,
                1f,
                drawData.tileSpriteEffect,
                0f);
            return;
        }

        Tile tileCache = drawData.tileCache;
        bool canCollapseSingleQuad = drawData.tileSpriteEffect == SpriteEffects.None;
        if (!canCollapseSingleQuad && !tileCache.IsTileFullbright)
        {
            orig(self, normalTilePosition, tileX, tileY, drawData);
            return;
        }

        const float Inv255 = 1f / 255f;
        ushort typeCache = drawData.typeCache;
        Vector3 baseLight = new Vector3(tileLightColor.R * Inv255, tileLightColor.G * Inv255, tileLightColor.B * Inv255);
        Color colorTint = drawData.colorTint;
        bool hasTint = (colorTint.PackedValue & 0x00FFFFFFu) != 0x00FFFFFFu;
        Vector3 tint = hasTint
            ? new Vector3(colorTint.R * Inv255, colorTint.G * Inv255, colorTint.B * Inv255)
            : Vector3.One;
        bool isInactive = tileCache.IsActuated;
        bool shouldShine = !isInactive && ShouldTileShineFast(typeCache, tileCache.TileFrameX);

        if (tileCache.IsTileFullbright)
        {
            Color fullColor = default;
            fullColor.PackedValue = ComputeFullbrightSlicePacked(
                baseLight, tint, hasTint, isInactive, shouldShine, tileCache, typeCache);
            if (canCollapseSingleQuad)
            {
                sb.Draw(
                    drawData.drawTexture,
                    normalTilePosition,
                    new Rectangle(baseSrcX, baseSrcY, 16, 16),
                    fullColor,
                    0f,
                    Vector2.Zero,
                    1f,
                    SpriteEffects.None,
                    0f);
                return;
            }

            if (use9Slice)
            {
                for (int i = 0; i < 9; i++)
                {
                    int sx = Slice9X[i];
                    int sy = Slice9Y[i];
                    sb.Draw(
                        drawData.drawTexture,
                        new Vector2(normalTilePosition.X + sx, normalTilePosition.Y + sy),
                        new Rectangle(baseSrcX + sx, baseSrcY + sy, Slice9W[i], Slice9H[i]),
                        fullColor,
                        0f,
                        Vector2.Zero,
                        1f,
                        drawData.tileSpriteEffect,
                        0f);
                }
            }
            else
            {
                for (int i = 0; i < 4; i++)
                {
                    int sx = Slice4X[i];
                    int sy = Slice4Y[i];
                    sb.Draw(
                        drawData.drawTexture,
                        new Vector2(normalTilePosition.X + sx, normalTilePosition.Y + sy),
                        new Rectangle(baseSrcX + sx, baseSrcY + sy, 8, 8),
                        fullColor,
                        0f,
                        Vector2.Zero,
                        1f,
                        drawData.tileSpriteEffect,
                        0f);
                }
            }
            return;
        }

        Vector3[] slices = drawData.colorSlices;
        int sliceCount;
        if (use9Slice)
        {
            Lighting.GetColor9Slice(tileX, tileY, ref slices);
            sliceCount = 9;
        }
        else
        {
            Lighting.GetColor4Slice(tileX, tileY, ref slices);
            sliceCount = 4;
        }

        Span<uint> packed = stackalloc uint[9];
        bool allUniform = TryPackUniformSlices(
            slices.AsSpan(0, sliceCount),
            baseLight,
            tint,
            hasTint,
            isInactive,
            shouldShine,
            tileCache,
            typeCache,
            packed,
            out uint uniformPacked);
        if (allUniform && canCollapseSingleQuad)
        {
            Color uniformColor = default;
            uniformColor.PackedValue = uniformPacked;
            sb.Draw(
                drawData.drawTexture,
                normalTilePosition,
                new Rectangle(baseSrcX, baseSrcY, 16, 16),
                uniformColor,
                0f,
                Vector2.Zero,
                1f,
                SpriteEffects.None,
                0f);
            return;
        }

        Color sliceColor = default;
        if (sliceCount == 9)
        {
            for (int i = 0; i < 9; i++)
            {
                int sx = Slice9X[i];
                int sy = Slice9Y[i];
                sliceColor.PackedValue = packed[i];
                sb.Draw(
                    drawData.drawTexture,
                    new Vector2(normalTilePosition.X + sx, normalTilePosition.Y + sy),
                    new Rectangle(baseSrcX + sx, baseSrcY + sy, Slice9W[i], Slice9H[i]),
                    sliceColor,
                    0f,
                    Vector2.Zero,
                    1f,
                    drawData.tileSpriteEffect,
                    0f);
            }
        }
        else
        {
            for (int i = 0; i < 4; i++)
            {
                int sx = Slice4X[i];
                int sy = Slice4Y[i];
                sliceColor.PackedValue = packed[i];
                sb.Draw(
                    drawData.drawTexture,
                    new Vector2(normalTilePosition.X + sx, normalTilePosition.Y + sy),
                    new Rectangle(baseSrcX + sx, baseSrcY + sy, 8, 8),
                    sliceColor,
                    0f,
                    Vector2.Zero,
                    1f,
                    drawData.tileSpriteEffect,
                    0f);
            }
        }
    }

    // =========================================================================
    // S1-B: DrawSingleTile pitch-black entry fast-skip
    // =========================================================================

    private static readonly int[] NonDarkSkippableVanillaTileIds =
    {
        // DrawSingleTile special checks
        72, 518,
        // DrawTiles_GetLightOverride
        19, 61, 83, 541, 631,
        // CacheSpecialDraws_Part1 (pre-skipDraw) & Part2
        237, 378, 395, 412, 470, 471, 475, 520, 620,
        // DrawTiles_EmitParticles
        4, 17, 22, 23, 24, 25, 26, 31, 32, 34, 37, 42, 49, 58, 71, 76, 77,
        93, 98, 100, 112, 133, 139, 165, 192, 215, 238, 244, 372, 384, 405,
        406, 452, 463, 497, 565, 592, 646, 666, 684,
    };

    private static bool TryInstallDarkSingleTileSkip(List<IDisposable> created)
    {
        try
        {
            Type td = typeof(TileDrawing);
            MethodInfo? drawSingleTile = td.GetMethod(
                "DrawSingleTile",
                AnyFlags,
                null,
                new[]
                {
                    typeof(TileDrawInfo), typeof(bool), typeof(int),
                    typeof(Vector2), typeof(Vector2), typeof(int), typeof(int)
                },
                null);
            MethodInfo? emitParticles = td.GetMethod("DrawTiles_EmitParticles", AnyFlags);
            MethodInfo? lightOverride = td.GetMethod("DrawTiles_GetLightOverride", AnyFlags);
            if (drawSingleTile is null ||
                td.GetField("_localPlayer", AnyFlags)?.FieldType != typeof(Player) ||
                HasExternalHooks(drawSingleTile) ||
                (emitParticles is not null && HasExternalHooks(emitParticles)) ||
                (lightOverride is not null && HasExternalHooks(lightOverride)))
            {
                return false;
            }

            if (!TryBuildPlainDarkSkippableTileMask(out bool[] mask))
            {
                return false;
            }

            _plainDarkSkippableTile = mask;
            var endOrder = new DetourConfig("app.com.tmlpocket.perf.worldrender.darktile.end", priority: null);
            GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                "TileDrawing.DrawSingleTileDarkSkip",
                drawSingleTile,
                TryPatchDarkSingleTileSkip,
                config: endOrder);
            if (res.Hook is not null)
            {
                created.Add(res.Hook);
                return true;
            }

            _plainDarkSkippableTile = Array.Empty<bool>();
            return false;
        }
        catch (Exception ex)
        {
            _plainDarkSkippableTile = Array.Empty<bool>();
            Console.WriteLine($"[MobilePerfWorldRender] darkTileSkip skipped: {ex.Message}");
            return false;
        }
    }

    internal static bool TryPatchDarkSingleTileSkip(ILContext il)
    {
        MethodInfo? skipHelper = typeof(WorldRenderFastPathPatch).GetMethod(
            nameof(ShouldFastSkipDarkSingleTile), AnyFlags, null, new[] { typeof(TileDrawing), typeof(TileDrawInfo) }, null);
        if (skipHelper is null)
        {
            return false;
        }

        // Inject immediately after `drawData.tileLight = Lighting.GetColor(tileX, tileY);` so lit tiles
        // never pay duplicate Main.tile or Lighting.GetColor lookups.
        var c = new ILCursor(il);
        if (!c.TryGotoNext(
                MoveType.After,
                i => i.MatchCall(typeof(Lighting), nameof(Lighting.GetColor)),
                i => i.MatchStfld(typeof(TileDrawInfo), nameof(TileDrawInfo.tileLight))))
        {
            return false;
        }

        ILLabel proceed = c.DefineLabel();
        c.Emit(CecilOpCodes.Ldarg_0);
        c.Emit(CecilOpCodes.Ldarg_1);
        c.Emit(CecilOpCodes.Call, il.Import(skipHelper));
        c.Emit(CecilOpCodes.Brfalse, proceed);
        c.Emit(CecilOpCodes.Ret);
        c.MarkLabel(proceed);
        return true;
    }

    private static bool TryBuildPlainDarkSkippableTileMask(out bool[] mask)
    {
        mask = Array.Empty<bool>();
        int count = TileLoader.TileCount;
        if (count <= 0)
        {
            return false;
        }

        // If any GlobalTile overrides EmitParticles or DrawEffects, no tile can safely bypass them.
        FieldInfo? hookEmitField = typeof(TileLoader).GetField("HookEmitParticles", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (hookEmitField?.GetValue(null) is not Array hookEmit || hookEmit.Length > 0)
        {
            return false;
        }

        bool[] result = new bool[count];
        bool[] hasOutlines = TileID.Sets.HasOutlines;
        bool[] basicChest = TileID.Sets.BasicChest;
        Array.Fill(result, true);

        for (int i = 0; i < NonDarkSkippableVanillaTileIds.Length; i++)
        {
            int id = NonDarkSkippableVanillaTileIds[i];
            if ((uint)id < (uint)result.Length) result[id] = false;
        }

        MethodInfo? modEmitBase = typeof(ModTile).GetMethod(
            nameof(ModTile.EmitParticles), BindingFlags.Instance | BindingFlags.Public);
        MethodInfo? modDrawPosBase = typeof(ModTile).GetMethod(
            nameof(ModTile.SetDrawPositions), BindingFlags.Instance | BindingFlags.Public);

        for (int t = 0; t < count; t++)
        {
            if (!result[t]) continue;
            if (((uint)t < (uint)hasOutlines.Length && hasOutlines[t]) ||
                ((uint)t < (uint)basicChest.Length && basicChest[t]) ||
                TileDrawBatchPatch.MayHaveTileDrawEffects(t))
            {
                result[t] = false;
                continue;
            }

            if (t >= TileID.Count)
            {
                ModTile? mt = TileLoader.GetTile(t);
                if (mt is null)
                {
                    result[t] = false;
                    continue;
                }

                Type mtType = mt.GetType();
                if (OverridesBaseMethod(mtType, modEmitBase) ||
                    OverridesBaseMethod(mtType, modDrawPosBase))
                {
                    result[t] = false;
                }
            }
        }

        mask = result;
        return true;
    }

    private static bool OverridesBaseMethod(Type derived, MethodInfo? baseMethod)
    {
        if (baseMethod is null) return true;
        try
        {
            ParameterInfo[] ps = baseMethod.GetParameters();
            Type[] types = new Type[ps.Length];
            for (int i = 0; i < ps.Length; i++) types[i] = ps[i].ParameterType;
            MethodInfo? m = derived.GetMethod(baseMethod.Name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, types, null);
            return m is null || m.DeclaringType != baseMethod.DeclaringType;
        }
        catch
        {
            return true;
        }
    }

    private static bool ShouldFastSkipDarkSingleTile(TileDrawing self, TileDrawInfo drawData)
    {
        // Fast reject for lit tiles (1 integer check; reuses already-fetched drawData.tileLight/tileCache).
        if ((drawData.tileLight.PackedValue & 0x00FFFFFFu) != 0u)
        {
            return false;
        }

        ushort type = drawData.typeCache;
        bool[] mask = _plainDarkSkippableTile;
        if ((uint)type >= (uint)mask.Length || !mask[type])
        {
            return false;
        }

        Tile tile = drawData.tileCache;
        if (tile.IsTileFullbright || tile.WallType == 318 || tile.IsWallFullbright)
        {
            return false;
        }

        Player? local = TileDrawingLocalPlayerRef(self);
        return local is not null && !local.dangerSense && !local.findTreasure && !local.biomeSight;
    }

    // =========================================================================
    // C1: DrawVineStrip & DrawRisingVineStrip dark skip + zero-angle trig skip
    // =========================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsNonGlowingVanillaVine(ushort type) =>
        type == 52 || type == 62 || type == 115 || type == 205 || type == 382;

    private static int TryInstallVineStripFastPaths(List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            Type td = typeof(TileDrawing);
            if (td.GetField("_localPlayer", AnyFlags)?.FieldType != typeof(Player) ||
                td.GetField("_isActiveAndNotPaused", AnyFlags)?.FieldType != typeof(bool) ||
                td.GetField("_rand", AnyFlags)?.FieldType != typeof(UnifiedRandom))
            {
                return 0;
            }

            Type[] vineArgs = { typeof(Vector2), typeof(Vector2), typeof(int), typeof(int) };
            MethodInfo? drawVine = td.GetMethod("DrawVineStrip", AnyFlags, null, vineArgs, null);
            if (drawVine is not null && !HasExternalHooks(drawVine))
            {
                created.Add(new Hook(drawVine, (DrawVineStripHook)OnDrawVineStrip, order));
                count++;
            }

            MethodInfo? drawRising = td.GetMethod("DrawRisingVineStrip", AnyFlags, null, vineArgs, null);
            if (drawRising is not null && !HasExternalHooks(drawRising))
            {
                created.Add(new Hook(drawRising, (DrawVineStripHook)OnDrawRisingVineStrip, order));
                count++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWorldRender] vineFast skipped: {ex.Message}");
        }

        return count;
    }

    private static void OnDrawVineStrip(
        DrawVineStripOrig orig, TileDrawing self, Vector2 screenPosition, Vector2 offSet, int x, int startY)
    {
        int swayCount = 0;
        Vector2 vector = new Vector2(x * 16 + 8, startY * 16 - 2);
        float amount = MathHelper.Lerp(0.2f, 1f, Math.Abs(Main.WindForVisuals) / 1.2f);
        float swayStep = -0.08f * amount;
        float windCycle = self.GetWindCycle(x, startY, self._vineWindCounter);
        float pushAccum = 0f;
        float prevPush = 0f;

        Player? localPlayer = TileDrawingLocalPlayerRef(self);
        bool biomeSight = localPlayer is not null && localPlayer.biomeSight;
        bool isActive = TileDrawingIsActiveRef(self);
        UnifiedRandom rand = TileDrawingRandRef(self);
        bool remixWorld = Main.remixWorld;
        double worldSurface = Main.worldSurface;
        bool[] allowsWind = WallID.Sets.AllowsWind;
        bool[] vineThreads = TileID.Sets.VineThreads;
        Tilemap tilemap = Main.tile;
        SpriteBatch sb = Main.spriteBatch;
        var tileAssets = TextureAssets.Tile;
        Vector2 screenShift = new Vector2(-(int)screenPosition.X, -(int)screenPosition.Y) + offSet;
        int limitY = Main.maxTilesY - 10;

        for (int i = startY; i < limitY; i++)
        {
            Tile tile = tilemap[x, i];
            ushort type = tile.TileType;
            if (!tile.HasTile || !vineThreads[type])
            {
                break;
            }

            if (swayCount >= 5) swayStep += 0.0075f * amount;
            if (swayCount >= 2) swayStep += 0.0025f;

            if (remixWorld)
            {
                if (allowsWind[tile.WallType] && (double)i > worldSurface) swayCount++;
            }
            else if (allowsWind[tile.WallType] && (double)i < worldSurface)
            {
                swayCount++;
            }

            float windGridPush = self.GetWindGridPush(x, i, 20, 0.01f);
            pushAccum = (windGridPush != 0f || prevPush == 0f) ? (pushAccum - windGridPush) : (pushAccum * -0.78f);
            prevPush = windGridPush;

            float angle = (float)swayCount * swayStep * windCycle + pushAccum;
            Color color = Lighting.GetColor(x, i);
            bool fullbright = tile.IsTileFullbright;

            // Pitch-black non-glowing vanilla vine: skip texture lookup and SpriteBatch.Draw while advancing vector identically.
            if (!fullbright && !biomeSight && (color.PackedValue & 0x00FFFFFFu) == 0u &&
                IsNonGlowingVanillaVine(type) && (uint)type < (uint)tileAssets.Length && tileAssets[type].IsLoaded)
            {
                if (angle == 0f)
                {
                    vector.Y += 16f;
                }
                else
                {
                    vector += (angle + (float)(Math.PI * 0.5)).ToRotationVector2() * 16f;
                }
                continue;
            }

            short tileFrameX = tile.TileFrameX;
            short tileFrameY = tile.TileFrameY;
            self.GetTileDrawData(
                x, i, tile, type, ref tileFrameX, ref tileFrameY,
                out int tileWidth, out int tileHeight, out int tileTop, out int halfBrickHeight,
                out int addFrX, out int addFrY, out SpriteEffects tileSpriteEffect,
                out Texture2D glowTexture, out Rectangle glowSourceRect, out Color glowColor);

            if (fullbright)
            {
                color = Color.White;
            }

            if (biomeSight)
            {
                Color sightColor = Color.White;
                if (Main.IsTileBiomeSightable(x, i, ref sightColor))
                {
                    if (color.R < sightColor.R) color.R = sightColor.R;
                    if (color.G < sightColor.G) color.G = sightColor.G;
                    if (color.B < sightColor.B) color.B = sightColor.B;
                    if (isActive && rand.Next(480) == 0)
                    {
                        int dIdx = Dust.NewDust(new Vector2(x * 16, i * 16), 16, 16, 267, 0f, 0f, 150, sightColor, 0.3f);
                        Main.dust[dIdx].noGravity = true;
                        Main.dust[dIdx].fadeIn = 1f;
                        Main.dust[dIdx].velocity *= 0.1f;
                        Main.dust[dIdx].noLightEmittence = true;
                    }
                }
            }

            Texture2D? tileDrawTexture = self.GetTileDrawTexture(tile, x, i);
            if (tileDrawTexture is null)
            {
                break;
            }

            if (TileDrawing.IsVisible(tile))
            {
                Vector2 position = screenShift + vector;
                Vector2 origin = new Vector2(tileWidth / 2, halfBrickHeight - tileTop);
                sb.Draw(
                    tileDrawTexture, position,
                    new Rectangle(tileFrameX + addFrX, tileFrameY + addFrY, tileWidth, tileHeight - halfBrickHeight),
                    color, angle, origin, 1f, tileSpriteEffect, 0f);
                if (glowTexture is not null)
                {
                    sb.Draw(glowTexture, position, glowSourceRect, glowColor, angle, origin, 1f, tileSpriteEffect, 0f);
                }
            }

            if (angle == 0f)
            {
                vector.Y += 16f;
            }
            else
            {
                vector += (angle + (float)(Math.PI * 0.5)).ToRotationVector2() * 16f;
            }
        }
    }

    private static void OnDrawRisingVineStrip(
        DrawVineStripOrig orig, TileDrawing self, Vector2 screenPosition, Vector2 offSet, int x, int startY)
    {
        int swayCount = 0;
        Vector2 vector = new Vector2(x * 16 + 8, startY * 16 + 18);
        float amount = MathHelper.Lerp(0.2f, 1f, Math.Abs(Main.WindForVisuals) / 1.2f);
        float swayStep = -0.08f * amount;
        float windCycle = self.GetWindCycle(x, startY, self._vineWindCounter);
        float pushAccum = 0f;
        float prevPush = 0f;

        double worldSurface = Main.worldSurface;
        bool[] allowsWind = WallID.Sets.AllowsWind;
        bool[] reverseVineThreads = TileID.Sets.ReverseVineThreads;
        Tilemap tilemap = Main.tile;
        SpriteBatch sb = Main.spriteBatch;
        var tileAssets = TextureAssets.Tile;
        Vector2 screenShift = new Vector2(-(int)screenPosition.X, -(int)screenPosition.Y) + offSet;

        for (int y = startY; y > 10; y--)
        {
            Tile tile = tilemap[x, y];
            ushort type = tile.TileType;
            if (!tile.HasTile || !reverseVineThreads[type])
            {
                break;
            }

            if (swayCount >= 5) swayStep += 0.0075f * amount;
            if (swayCount >= 2) swayStep += 0.0025f;

            if (allowsWind[tile.WallType] && (double)y < worldSurface)
            {
                swayCount++;
            }

            float windGridPush = self.GetWindGridPush(x, y, 40, -0.004f);
            pushAccum = (windGridPush != 0f || prevPush == 0f) ? (pushAccum - windGridPush) : (pushAccum * -0.78f);
            prevPush = windGridPush;

            float angle = (float)swayCount * (-swayStep) * windCycle + pushAccum;
            Color color = Lighting.GetColor(x, y);

            // Vanilla DrawRisingVineStrip never draws glowTexture or checks fullbright/biomeSight.
            if ((color.PackedValue & 0x00FFFFFFu) == 0u &&
                type < TileID.Count && (uint)type < (uint)tileAssets.Length && tileAssets[type].IsLoaded)
            {
                if (angle == 0f)
                {
                    vector.Y -= 16f;
                }
                else
                {
                    vector += (angle - (float)(Math.PI * 0.5)).ToRotationVector2() * 16f;
                }
                continue;
            }

            short tileFrameX = tile.TileFrameX;
            short tileFrameY = tile.TileFrameY;
            self.GetTileDrawData(
                x, y, tile, type, ref tileFrameX, ref tileFrameY,
                out int tileWidth, out int tileHeight, out int tileTop, out int halfBrickHeight,
                out int addFrX, out int addFrY, out SpriteEffects tileSpriteEffect,
                out _, out _, out _);

            Texture2D? tileDrawTexture = self.GetTileDrawTexture(tile, x, y);
            if (tileDrawTexture is null)
            {
                break;
            }

            if (TileDrawing.IsVisible(tile))
            {
                sb.Draw(
                    tileDrawTexture, screenShift + vector,
                    new Rectangle(tileFrameX + addFrX, tileFrameY + addFrY, tileWidth, tileHeight - halfBrickHeight),
                    color, angle, new Vector2(tileWidth / 2, halfBrickHeight - tileTop + tileHeight), 1f, tileSpriteEffect, 0f);
            }

            if (angle == 0f)
            {
                vector.Y -= 16f;
            }
            else
            {
                vector += (angle - (float)(Math.PI * 0.5)).ToRotationVector2() * 16f;
            }
        }
    }

    // =========================================================================
    // #31: Skip empty TileDrawing.PostDrawTiles SpriteBatch Begin/End passes
    // =========================================================================

    private static bool TryInstallPostDrawTilesSkip(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type td = typeof(TileDrawing);
            MethodInfo? postDraw = td.GetMethod(
                nameof(TileDrawing.PostDrawTiles),
                AnyFlags,
                null,
                new[] { typeof(bool), typeof(bool), typeof(bool) },
                null);
            if (postDraw is null ||
                td.GetField("_specialsCount", AnyFlags) is null ||
                td.GetField("_hatRackTileEntityPositions", AnyFlags) is null ||
                td.GetField("_displayDollTileEntityPositions", AnyFlags) is null)
            {
                return false;
            }

            MethodInfo skipHelper = typeof(WorldRenderFastPathPatch).GetMethod(
                nameof(ShouldSkipPostDrawTiles), BindingFlags.Static | BindingFlags.NonPublic)!;
            GuardedHookResult res = IlConflictGuard.TryInstallFastPathILHook(
                "TileDrawing.PostDrawTilesEmptySkip", postDraw, skipHelper, order);
            if (res.Hook is not null)
            {
                created.Add(res.Hook);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfWorldRender] postDrawEmptySkip skipped: {ex.Message}");
            return false;
        }
    }

    private static bool ShouldSkipPostDrawTiles(
        TileDrawing self, bool solidLayer, bool forRenderTargets, bool intoRenderTargets)
    {
        if (intoRenderTargets)
        {
            return true;
        }

        int[]? counts = TileDrawingSpecialsCountRef(self);
        if (counts is not null && counts.Length >= 15)
        {
            if (!solidLayer)
            {
                // All non-solid TileCounterType buckets drawn inside PostDrawTiles (0, 3..13).
                int total =
                    counts[0] + counts[3] + counts[4] + counts[5] + counts[6] +
                    counts[7] + counts[8] + counts[9] + counts[10] + counts[11] +
                    counts[12] + counts[13];
                if (total == 0)
                {
                    return true;
                }
            }
            else
            {
                Dictionary<Point, int>? hats = TileDrawingHatRacksRef(self);
                Dictionary<Point, int>? dolls = TileDrawingDisplayDollsRef(self);
                if (counts[14] == 0 &&
                    (hats is null || hats.Count == 0) &&
                    (dolls is null || dolls.Count == 0))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasExternalHooks(MethodInfo method)
    {
        IlInspectionResult info = IlConflictGuard.Inspect(method);
        return info.HasExternalDetours || info.HasExternalILHooks;
    }

    private static void ResetState()
    {
        _bgDirtCullAllowed = false;
        _getScreenDrawArea = null;
        _drawTileLiquidBehind = null;
        _wallGetTileDrawTexture = null;
        _drawBlackNeedsSunkenSeaGuard = false;
        _drawBlackNeedsInnoVaultGuard = false;
        _sunkenSeaBiome = null;
        _plainDarkSkippableTile = Array.Empty<bool>();
        _canTrustAnimatedWallTracking = false;
        _lastWallsHadAnimated = true;
        _animatedWallMask = Array.Empty<bool>();
        _hasMultiVariantWalls = false;
        _multiVariantWallHandlers = Array.Empty<PopulateWallVariantDelegate?>();
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
