using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using Terraria;
using Terraria.Audio;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.Graphics.Shaders;
using Terraria.GameContent.Drawing;
using Terraria.Graphics.Effects;
using Terraria.ID;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Eliminates per-tick simulation, shader, multiplayer compression, and underground background overhead:
/// <list type="bullet">
/// <item><c>#33 Item.CombineWithNearbyItems</c>: throttles O(N^2) combine scans to 1/8 ticks for
/// stationary resting dropped items while keeping newly spawned/moving items instant.</item>
/// <item><c>#43 ArmorShaderData / ScreenShaderData</c>: caches <see cref="EffectParameter"/> slots per
/// <see cref="Effect"/>, eliminates <c>Enum.HasFlag</c> boxing and <c>"uImageSize" + i</c> string
/// allocations, and uses <see cref="SamplerState.LinearClamp"/> instead of mobile <c>AnisotropicClamp</c>.</item>
/// <item><c>#44 Chest.UpdateChestFrames</c>: uses a stack bitset for open slots and skips idle chest writes.</item>
/// <item><c>#48 NetMessage.CompressTileBlock</c>: uses .NET native zlib-ng <see cref="DeflateStream"/>
/// at <see cref="CompressionLevel.Fastest"/> instead of managed Ionic.Zlib.</item>
/// <item><c>#55 PressurePlateHelper.UpdatePlayerPosition</c>: skips stationary players and performs a
/// zero-allocation tile pre-scan so the 2x <c>List&lt;Point&gt;</c> allocations only run when near
/// an actual pressure plate.</item>
/// <item><c>#58 Main.DrawSurfaceBG</c>: early-exits when deep underground (non-remix, non-Martian).</item>
/// </list>
/// </summary>
internal static class SimulationAndWorldFastPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void CombineNearbyOrig(Item self, int myItemIndex);
    private delegate void CombineNearbyHook(CombineNearbyOrig orig, Item self, int myItemIndex);

    private delegate void VoidOrig();
    private delegate void VoidHook(VoidOrig orig);

    private delegate void CompressTileBlockOrig(int xStart, int yStart, short width, short height, Stream stream);
    private delegate void CompressTileBlockHook(CompressTileBlockOrig orig, int xStart, int yStart, short width, short height, Stream stream);

    private delegate void PressurePlateOrig(Player player);
    private delegate void PressurePlateHook(PressurePlateOrig orig, Player player);

    private delegate void FindWaterfallsOrig(WaterfallManager self, bool forced);
    private delegate void FindWaterfallsHook(FindWaterfallsOrig orig, WaterfallManager self, bool forced);

    private delegate void PreparePaintOrig(TileDrawing self);
    private delegate void PreparePaintHook(PreparePaintOrig orig, TileDrawing self);

    private delegate void GetScreenDrawAreaDelegate(
        TileDrawing self, Vector2 screenPosition, Vector2 offSet,
        out int firstTileX, out int lastTileX, out int firstTileY, out int lastTileY);

    // ---- #43 ArmorShaderData & ScreenShaderData parameter caches ----
    private sealed class ArmorParamCache
    {
        public readonly EffectParameter? UColor;
        public readonly EffectParameter? USaturation;
        public readonly EffectParameter? USecondaryColor;
        public readonly EffectParameter? UTime;
        public readonly EffectParameter? UOpacity;
        public readonly EffectParameter? UTargetPosition;
        public readonly EffectParameter? USourceRect;
        public readonly EffectParameter? ULegacyArmorSourceRect;
        public readonly EffectParameter? UWorldPosition;
        public readonly EffectParameter? UImageSize0;
        public readonly EffectParameter? ULegacyArmorSheetSize;
        public readonly EffectParameter? URotation;
        public readonly EffectParameter? UDirection;
        public readonly EffectParameter? UImageSize1;

        public ArmorParamCache(Effect effect)
        {
            EffectParameterCollection p = effect.Parameters;
            UColor = p["uColor"];
            USaturation = p["uSaturation"];
            USecondaryColor = p["uSecondaryColor"];
            UTime = p["uTime"];
            UOpacity = p["uOpacity"];
            UTargetPosition = p["uTargetPosition"];
            USourceRect = p["uSourceRect"];
            ULegacyArmorSourceRect = p["uLegacyArmorSourceRect"];
            UWorldPosition = p["uWorldPosition"];
            UImageSize0 = p["uImageSize0"];
            ULegacyArmorSheetSize = p["uLegacyArmorSheetSize"];
            URotation = p["uRotation"];
            UDirection = p["uDirection"];
            UImageSize1 = p["uImageSize1"];
        }
    }

    private sealed class ScreenParamCache
    {
        public readonly EffectParameter? UColor;
        public readonly EffectParameter? UOpacity;
        public readonly EffectParameter? USecondaryColor;
        public readonly EffectParameter? UTime;
        public readonly EffectParameter? UScreenResolution;
        public readonly EffectParameter? UScreenPosition;
        public readonly EffectParameter? UTargetPosition;
        public readonly EffectParameter? UImageOffset;
        public readonly EffectParameter? UIntensity;
        public readonly EffectParameter? UProgress;
        public readonly EffectParameter? UDirection;
        public readonly EffectParameter? UZoom;
        public readonly EffectParameter?[] UImageSize = new EffectParameter?[3];

        public ScreenParamCache(Effect effect)
        {
            EffectParameterCollection p = effect.Parameters;
            UColor = p["uColor"];
            UOpacity = p["uOpacity"];
            USecondaryColor = p["uSecondaryColor"];
            UTime = p["uTime"];
            UScreenResolution = p["uScreenResolution"];
            UScreenPosition = p["uScreenPosition"];
            UTargetPosition = p["uTargetPosition"];
            UImageOffset = p["uImageOffset"];
            UIntensity = p["uIntensity"];
            UProgress = p["uProgress"];
            UDirection = p["uDirection"];
            UZoom = p["uZoom"];
            UImageSize[0] = p["uImageSize1"];
            UImageSize[1] = p["uImageSize2"];
            UImageSize[2] = p["uImageSize3"];
        }
    }

    private static readonly ConditionalWeakTable<Effect, ArmorParamCache> ArmorParamCaches = new();
    private static readonly ConditionalWeakTable<Effect, ScreenParamCache> ScreenParamCaches = new();

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uColor")]
    private static extern ref Vector3 ArmorColorRef(ArmorShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uSecondaryColor")]
    private static extern ref Vector3 ArmorSecondaryColorRef(ArmorShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uSaturation")]
    private static extern ref float ArmorSaturationRef(ArmorShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uOpacity")]
    private static extern ref float ArmorOpacityRef(ArmorShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uImage")]
    private static extern ref Asset<Texture2D>? ArmorImageRef(ArmorShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uTargetPosition")]
    private static extern ref Vector2 ArmorTargetPosRef(ArmorShaderData s);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uColor")]
    private static extern ref Vector3 ScreenColorRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uSecondaryColor")]
    private static extern ref Vector3 ScreenSecondaryColorRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uIntensity")]
    private static extern ref float ScreenIntensityRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uTargetPosition")]
    private static extern ref Vector2 ScreenTargetPosRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uDirection")]
    private static extern ref Vector2 ScreenDirectionRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uProgress")]
    private static extern ref float ScreenProgressRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uImageOffset")]
    private static extern ref Vector2 ScreenImageOffsetRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uAssetImages")]
    private static extern ref Asset<Texture2D>?[] ScreenAssetImagesRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uCustomImages")]
    private static extern ref Texture2D?[] ScreenCustomImagesRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_samplerStates")]
    private static extern ref SamplerState?[] ScreenSamplerStatesRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_imageScales")]
    private static extern ref Vector2[] ScreenImageScalesRef(ScreenShaderData s);

    // Non-virtual call to ShaderData.Apply() so ScreenShaderData.Apply doesn't infinitely recurse.
    private static Action<ShaderData>? _baseShaderDataApply;

    // ---- #44 Chest.UpdateChestFrames active tracker ----
    private const int MaxChests = 8000;
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "eatingAnimationTime")]
    private static extern ref int ChestEatingTimeRef(Chest chest);

    // ---- #55 PressurePlateHelper accessor ----
    private static Vector2[]? _platePlayerLastPos;

    // ---- B1: FindWaterfalls & PreparePaintForTilesOnScreen epoch caches ----
    private const int WaterfallCacheMaxHits = 10;
    private const int PaintCacheMaxHits = 20;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "findWaterfallCount")]
    private static extern ref int WaterfallFindCountRef(WaterfallManager self);

    private static bool _wfCacheValid;
    private static int _wfMinX;
    private static int _wfMaxX;
    private static int _wfMinY;
    private static int _wfMaxY;
    private static int _wfQualityMax;
    private static int _wfTileEpoch;
    private static int _wfCacheHits;

    private static GetScreenDrawAreaDelegate? _paintGetScreenDrawArea;
    private static bool _paintCacheValid;
    private static int _paintFirstX;
    private static int _paintLastX;
    private static int _paintFirstY;
    private static int _paintLastY;
    private static int _paintTileEpoch;
    private static bool _paintDrawToScreen;
    private static int _paintCacheHits;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        ResetState();

        var order = new DetourConfig("app.com.tmlpocket.perf.simworld", priority: 896);

        bool itemCombineOk = TryInstallItemCombineThrottle(created, order);
        int shaderParamHooks = InstallShaderParamCaches(created, order);
        bool chestOk = TryInstallChestActiveTracking(created, order);
        bool netCompressOk = TryInstallFastTileCompress(created, order);
        bool plateOk = TryInstallPressurePlateFast(created, order);
        bool surfBgOk = TryInstallUndergroundSurfaceBgSkip(created, order);
        bool waterfallCacheOk = TryInstallFindWaterfallsCache(created, order);
        bool paintCacheOk = TryInstallPreparePaintCache(created, order);
        bool checkRoomFastOk = TryInstallCheckRoomVisitedFast(created);

        if (created.Count > 0)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfSimWorld] Active: itemCombine={(itemCombineOk ? "on" : "off")}, " +
                $"shaderParamCache={shaderParamHooks}/2, " +
                $"chestActive={(chestOk ? "on" : "off")}, " +
                $"fastTileCompress={(netCompressOk ? "on" : "off")}, " +
                $"pressurePlateFast={(plateOk ? "on" : "off")}, " +
                $"surfaceBgUgSkip={(surfBgOk ? "on" : "off")}, " +
                $"waterfallCache={(waterfallCacheOk ? "on" : "off")}, " +
                $"paintCache={(paintCacheOk ? "on" : "off")}, " +
                $"checkRoomO1={(checkRoomFastOk ? "on" : "off")}.");
        }

        return created;
    }

    // =========================================================================
    // #33: Item.CombineWithNearbyItems resting-item throttle
    // =========================================================================

    private static bool TryInstallItemCombineThrottle(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? combine = typeof(Item).GetMethod(
                "CombineWithNearbyItems", AnyFlags, null, new[] { typeof(int) }, null);
            if (combine is null || HasExternalHooks(combine))
            {
                return false;
            }

            created.Add(new Hook(combine, (CombineNearbyHook)OnCombineWithNearbyItems, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSimWorld] itemCombine skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnCombineWithNearbyItems(CombineNearbyOrig orig, Item self, int myItemIndex)
    {
        if (self.velocity.X == 0f && self.velocity.Y == 0f &&
            ((myItemIndex + (int)Main.GameUpdateCount) & 7) != 0)
        {
            return;
        }

        orig(self, myItemIndex);
    }

    // =========================================================================
    // #43: ArmorShaderData & ScreenShaderData parameter caches + LinearClamp
    // =========================================================================

    private static int InstallShaderParamCaches(List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            MethodInfo? baseApply = typeof(ShaderData).GetMethod(
                nameof(ShaderData.Apply), AnyFlags, null, Type.EmptyTypes, null);
            if (baseApply is null)
            {
                return 0;
            }

            // Emit non-virtual Call to ShaderData.Apply so ScreenShaderData.Apply calls base cleanly.
            var dm = new System.Reflection.Emit.DynamicMethod(
                "SimWorld_BaseShaderDataApply",
                typeof(void),
                new[] { typeof(ShaderData) },
                typeof(ShaderData),
                skipVisibility: true);
            System.Reflection.Emit.ILGenerator il = dm.GetILGenerator();
            il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
            il.Emit(System.Reflection.Emit.OpCodes.Call, baseApply);
            il.Emit(System.Reflection.Emit.OpCodes.Ret);
            _baseShaderDataApply = (Action<ShaderData>)dm.CreateDelegate(typeof(Action<ShaderData>));

            Type armorType = typeof(ArmorShaderData);
            MethodInfo? armorApply = armorType.GetMethod(
                nameof(ArmorShaderData.Apply), AnyFlags, null, new[] { typeof(Entity), typeof(DrawData?) }, null);
            MethodInfo? armorFast = typeof(SimulationAndWorldFastPathPatch).GetMethod(
                nameof(TryFastArmorShaderApply), AnyFlags, null, new[] { typeof(ArmorShaderData), typeof(Entity), typeof(DrawData?) }, null);
            if (armorApply is not null && armorFast is not null &&
                armorType.GetField("_uColor", AnyFlags) is not null &&
                armorType.GetField("_uSecondaryColor", AnyFlags) is not null &&
                armorType.GetField("_uSaturation", AnyFlags) is not null &&
                armorType.GetField("_uOpacity", AnyFlags) is not null &&
                armorType.GetField("_uImage", AnyFlags) is not null &&
                armorType.GetField("_uTargetPosition", AnyFlags) is not null)
            {
                GuardedHookResult res = IlConflictGuard.TryInstallFastPathILHook(
                    "SimWorld.ArmorShaderApplyFast", armorApply, armorFast, config: order);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }

            Type screenType = typeof(ScreenShaderData);
            MethodInfo? screenApply = screenType.GetMethod(
                nameof(ScreenShaderData.Apply), AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? screenFast = typeof(SimulationAndWorldFastPathPatch).GetMethod(
                nameof(TryFastScreenShaderApply), AnyFlags, null, new[] { typeof(ScreenShaderData) }, null);
            if (screenApply is not null && screenFast is not null &&
                screenType.GetField("_uColor", AnyFlags) is not null &&
                screenType.GetField("_uSecondaryColor", AnyFlags) is not null &&
                screenType.GetField("_uIntensity", AnyFlags) is not null &&
                screenType.GetField("_uTargetPosition", AnyFlags) is not null &&
                screenType.GetField("_uDirection", AnyFlags) is not null &&
                screenType.GetField("_uProgress", AnyFlags) is not null &&
                screenType.GetField("_uImageOffset", AnyFlags) is not null &&
                screenType.GetField("_uAssetImages", AnyFlags) is not null &&
                screenType.GetField("_uCustomImages", AnyFlags) is not null &&
                screenType.GetField("_samplerStates", AnyFlags) is not null &&
                screenType.GetField("_imageScales", AnyFlags) is not null)
            {
                GuardedHookResult res = IlConflictGuard.TryInstallFastPathILHook(
                    "SimWorld.ScreenShaderApplyFast", screenApply, screenFast, config: order);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSimWorld] shaderParamCache skipped: {ex.Message}");
        }

        return count;
    }

    private static bool TryFastArmorShaderApply(ArmorShaderData self, Entity? entity, DrawData? drawData)
    {
        Effect? shader = self.Shader;
        if (shader is null)
        {
            return false;
        }

        ArmorParamCache p = ArmorParamCaches.GetValue(shader, static e => new ArmorParamCache(e));
        p.UColor?.SetValue(ArmorColorRef(self));
        p.USaturation?.SetValue(ArmorSaturationRef(self));
        p.USecondaryColor?.SetValue(ArmorSecondaryColorRef(self));
        p.UTime?.SetValue(Main.GlobalTimeWrappedHourly);
        p.UOpacity?.SetValue(ArmorOpacityRef(self));
        p.UTargetPosition?.SetValue(ArmorTargetPosRef(self));

        if (drawData.HasValue)
        {
            DrawData value = drawData.Value;
            Vector4 src = value.sourceRect.HasValue
                ? new Vector4(value.sourceRect.Value.X, value.sourceRect.Value.Y, value.sourceRect.Value.Width, value.sourceRect.Value.Height)
                : new Vector4(0f, 0f, value.texture.Width, value.texture.Height);
            p.USourceRect?.SetValue(src);
            p.ULegacyArmorSourceRect?.SetValue(src);
            p.UWorldPosition?.SetValue(Main.screenPosition + value.position);
            Vector2 texSize = new Vector2(value.texture.Width, value.texture.Height);
            p.UImageSize0?.SetValue(texSize);
            p.ULegacyArmorSheetSize?.SetValue(texSize);
            bool flipH = (value.effect & SpriteEffects.FlipHorizontally) != 0;
            p.URotation?.SetValue(flipH ? -value.rotation : value.rotation);
            p.UDirection?.SetValue(flipH ? -1 : 1);
        }
        else
        {
            Vector4 src = new Vector4(0f, 0f, 4f, 4f);
            p.USourceRect?.SetValue(src);
            p.ULegacyArmorSourceRect?.SetValue(src);
            p.URotation?.SetValue(0f);
        }

        Asset<Texture2D>? img = ArmorImageRef(self);
        if (img is not null)
        {
            Main.graphics.GraphicsDevice.Textures[1] = img.Value;
            p.UImageSize1?.SetValue(new Vector2(img.Width(), img.Height()));
        }

        if (entity is not null)
        {
            p.UDirection?.SetValue((float)entity.direction);
            if (entity is Player player)
            {
                Rectangle bf = player.bodyFrame;
                p.ULegacyArmorSourceRect?.SetValue(new Vector4(bf.X, bf.Y, bf.Width, bf.Height));
                p.ULegacyArmorSheetSize?.SetValue(new Vector2(40f, 1120f));
            }
        }

        self.Apply();
        return true;
    }

    private static bool TryFastScreenShaderApply(ScreenShaderData self)
    {
        Effect? shader = self.Shader;
        if (shader is null || _baseShaderDataApply is null)
        {
            return false;
        }

        ScreenParamCache p = ScreenParamCaches.GetValue(shader, static e => new ScreenParamCache(e));
        Vector2 zoom = Main.GameViewMatrix.Zoom;
        Vector2 offScreen = new Vector2(Main.offScreenRange, Main.offScreenRange);
        Vector2 screenSize = new Vector2(Main.screenWidth, Main.screenHeight);
        Vector2 screenRes = screenSize / zoom;
        Vector2 screenPos = Main.screenPosition + screenSize * 0.5f * (Vector2.One - Vector2.One / zoom);

        p.UColor?.SetValue(ScreenColorRef(self));
        p.UOpacity?.SetValue(self.CombinedOpacity);
        p.USecondaryColor?.SetValue(ScreenSecondaryColorRef(self));
        p.UTime?.SetValue(Main.GlobalTimeWrappedHourly);
        p.UScreenResolution?.SetValue(screenRes);
        p.UScreenPosition?.SetValue(screenPos - offScreen);
        p.UTargetPosition?.SetValue(ScreenTargetPosRef(self) - offScreen);
        p.UImageOffset?.SetValue(ScreenImageOffsetRef(self));
        p.UIntensity?.SetValue(ScreenIntensityRef(self));
        p.UProgress?.SetValue(ScreenProgressRef(self));
        p.UDirection?.SetValue(ScreenDirectionRef(self));
        p.UZoom?.SetValue(zoom);

        Asset<Texture2D>?[] assetImages = ScreenAssetImagesRef(self);
        Texture2D?[] customImages = ScreenCustomImagesRef(self);
        SamplerState?[] samplers = ScreenSamplerStatesRef(self);
        Vector2[] scales = ScreenImageScalesRef(self);
        GraphicsDevice gd = Main.graphics.GraphicsDevice;

        int imgLen = Math.Min(assetImages.Length, 3);
        for (int i = 0; i < imgLen; i++)
        {
            Texture2D? tex = customImages[i];
            Asset<Texture2D>? asset = assetImages[i];
            if (asset is not null && asset.IsLoaded)
            {
                tex = asset.Value;
            }

            if (tex is not null)
            {
                gd.Textures[i + 1] = tex;
                int w = tex.Width;
                int h = tex.Height;
                SamplerState? customSampler = samplers[i];
                if (customSampler is not null)
                {
                    gd.SamplerStates[i + 1] = customSampler;
                }
                else if (Utils.IsPowerOfTwo(w) && Utils.IsPowerOfTwo(h))
                {
                    gd.SamplerStates[i + 1] = SamplerState.LinearWrap;
                }
                else
                {
                    gd.SamplerStates[i + 1] = SamplerState.LinearClamp;
                }

                p.UImageSize[i]?.SetValue(new Vector2(w, h) * scales[i]);
            }
        }

        _baseShaderDataApply(self);
        return true;
    }

    // =========================================================================
    // #44: Active-chest tracking for Chest.UpdateChestFrames
    // =========================================================================

    private static bool TryInstallChestActiveTracking(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type chestType = typeof(Chest);
            MethodInfo? updateFrames = chestType.GetMethod(
                nameof(Chest.UpdateChestFrames), AnyFlags, null, Type.EmptyTypes, null);
            if (updateFrames is null || HasExternalHooks(updateFrames) ||
                chestType.GetField("eatingAnimationTime", AnyFlags) is null)
            {
                return false;
            }

            created.Add(new Hook(updateFrames, (VoidHook)OnUpdateChestFrames, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSimWorld] chestActive skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnUpdateChestFrames(VoidOrig orig)
    {
        if (Main.chest is not { } chests) return;

        Span<uint> open = stackalloc uint[(MaxChests + 31) / 32];
        open.Clear();
        int playerCount = Main.netMode == 0 ? 1 : 255;
        for (int i = 0; i < playerCount; i++)
        {
            Player p = Main.player[Main.netMode == 0 ? Main.myPlayer : i];
            if (p is { active: true } && (uint)p.chest < MaxChests)
                open[p.chest >> 5] |= 1u << (p.chest & 31);
        }
        UpdateChestFrames(chests, open);
    }

    internal static void UpdateChestFrames(Chest[] chests, ReadOnlySpan<uint> open)
    {
        // Mods can replace a slot or edit its frame without going through OpenChest
        // or AskForChestToEatItem. Skip idle objects, never cache their identities.
        int limit = Math.Min(chests.Length, MaxChests);
        for (int idx = 0; idx < limit; idx++)
        {
            Chest? chest = chests[idx];
            if (chest is null) continue;
            bool inUse = (open[idx >> 5] & (1u << (idx & 31))) != 0;
            ref int eatTime = ref ChestEatingTimeRef(chest);
            if (!inUse && chest.frameCounter == 0 && chest.frame == 0 && eatTime <= 0) continue;

            if (inUse) chest.frameCounter++;
            else chest.frameCounter--;

            if (eatTime == 9 && chest.frame == 1)
            {
                SoundEngine.PlaySound(SoundID.Grab, new Vector2(chest.x * 16 + 16, chest.y * 16 + 16));
            }
            if (eatTime > 0) eatTime--;
            if (chest.frameCounter < eatTime) chest.frameCounter = eatTime;
            if (chest.frameCounter < 0) chest.frameCounter = 0;
            if (chest.frameCounter > 10) chest.frameCounter = 10;

            if (chest.frameCounter == 0) chest.frame = 0;
            else if (chest.frameCounter == 10) chest.frame = 2;
            else chest.frame = 1;
        }
    }

    // =========================================================================
    // #48: Native zlib-ng DeflateStream for NetMessage.CompressTileBlock
    // =========================================================================

    private static bool TryInstallFastTileCompress(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? compress = typeof(NetMessage).GetMethod(
                nameof(NetMessage.CompressTileBlock),
                AnyFlags,
                null,
                new[] { typeof(int), typeof(int), typeof(short), typeof(short), typeof(Stream) },
                null);
            if (compress is null || HasExternalHooks(compress))
            {
                return false;
            }

            created.Add(new Hook(compress, (CompressTileBlockHook)OnCompressTileBlock, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSimWorld] fastTileCompress skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnCompressTileBlock(
        CompressTileBlockOrig orig, int xStart, int yStart, short width, short height, Stream stream)
    {
        using var deflate = new DeflateStream(stream, CompressionLevel.Fastest, leaveOpen: true);
        using var writer = new BinaryWriter(deflate, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write(xStart);
        writer.Write(yStart);
        writer.Write(width);
        writer.Write(height);
        NetMessage.CompressTileBlock_Inner(writer, xStart, yStart, width, height);
    }

    // =========================================================================
    // #55: Zero-alloc PressurePlateHelper.UpdatePlayerPosition fast path
    // =========================================================================

    private static bool TryInstallPressurePlateFast(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            FieldInfo? lastPosField = typeof(PressurePlateHelper).GetField("PlayerLastPosition", AnyFlags);
            MethodInfo? updatePos = typeof(PressurePlateHelper).GetMethod(
                nameof(PressurePlateHelper.UpdatePlayerPosition), AnyFlags, null, new[] { typeof(Player) }, null);
            if (lastPosField?.GetValue(null) is not Vector2[] lastPosArr ||
                updatePos is null || HasExternalHooks(updatePos))
            {
                return false;
            }

            _platePlayerLastPos = lastPosArr;
            created.Add(new Hook(updatePos, (PressurePlateHook)OnUpdatePressurePlatePosition, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSimWorld] pressurePlateFast skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnUpdatePressurePlatePosition(PressurePlateOrig orig, Player player)
    {
        Vector2[]? lastPosArr = _platePlayerLastPos;
        if (lastPosArr is null || player is null)
        {
            orig(player!);
            return;
        }

        int who = player.whoAmI;
        if ((uint)who >= (uint)lastPosArr.Length)
        {
            orig(player);
            return;
        }

        Vector2 lastPos = lastPosArr[who];
        Vector2 curPos = player.position;
        if (lastPos == curPos)
        {
            return;
        }

        if (!HasPressurePlateInBox(lastPos, player.width, player.height) &&
            !HasPressurePlateInBox(curPos, player.width, player.height))
        {
            lastPosArr[who] = curPos;
            return;
        }

        orig(player);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasPressurePlateInBox(Vector2 pos, int width, int height)
    {
        int minX = Math.Max(0, (int)((pos.X + 1f) / 16f));
        int maxX = Math.Min(Main.maxTilesX - 1, (int)((pos.X + width - 1f) / 16f));
        int minY = Math.Max(0, (int)((pos.Y + 1f) / 16f));
        int maxY = Math.Min(Main.maxTilesY - 1, (int)((pos.Y + height - 1f) / 16f));
        Tilemap tilemap = Main.tile;
        int[] plates = TileID.Sets.PressurePlate;

        for (int x = minX; x <= maxX; x++)
        {
            for (int y = minY; y <= maxY; y++)
            {
                Tile t = tilemap[x, y];
                if (t.HasTile && plates[t.TileType] == -3)
                {
                    return true;
                }
            }
        }

        return false;
    }

    // =========================================================================
    // #58: Main.DrawSurfaceBG deep-underground early exit
    // =========================================================================

    private static bool TryInstallUndergroundSurfaceBgSkip(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? drawSurfaceBg = typeof(Main).GetMethod("DrawSurfaceBG", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? trySkip = typeof(SimulationAndWorldFastPathPatch).GetMethod(
                nameof(TrySkipDrawSurfaceBG), AnyFlags, null, new[] { typeof(Main) }, null);
            if (drawSurfaceBg is null || trySkip is null || HasExternalHooks(drawSurfaceBg))
            {
                return false;
            }

            GuardedHookResult res = IlConflictGuard.TryInstallFastPathILHook(
                "SimWorld.DrawSurfaceBgSkip", drawSurfaceBg, trySkip, config: order);
            if (res.Hook is null)
            {
                return false;
            }

            created.Add(res.Hook);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSimWorld] surfaceBgUgSkip skipped: {ex.Message}");
            return false;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeSkies")]
    private static extern ref LinkedList<CustomSky> ActiveSkies(SkyManager manager);

    internal static bool CanSkipSurfaceSky(float topY, double worldSurface, int activeSkies) =>
        activeSkies == 0 && topY > worldSurface * 16.0 + 400.0;

    internal static bool CanSkipSurfaceSky(
        float topY,
        float bottomY,
        double worldSurface,
        int maxTilesY,
        float zoomY,
        int activeSkies)
    {
        if (activeSkies != 0 || worldSurface <= 0.0)
        {
            return false;
        }

        // Shallow underground cutoff when not zoomed out and safely above the underworld backdrop band.
        if (zoomY >= 1f && (maxTilesY <= 0 || bottomY < (maxTilesY - 190) * 16.0))
        {
            return topY > (worldSurface + 2.0) * 16.0 + 32.0;
        }

        return topY > worldSurface * 16.0 + 400.0;
    }

    private static bool TrySkipDrawSurfaceBG(Main self)
    {
        if (Main.gameMenu ||
            Main.remixWorld ||
            WorldGen.remixWorldGen ||
            Main.invasionType == 4 ||
            Main.shimmerAlpha != 0f ||
            Main.worldSurface <= 0.0)
        {
            return false;
        }

        float topY = Main.screenPosition.Y;
        float viewH = Main.screenHeight;
        if (Main.Camera is not null && Main.Camera.ScaledSize.Y > 0f)
        {
            if (Main.Camera.ScaledPosition.Y < topY)
            {
                topY = Main.Camera.ScaledPosition.Y;
            }
            if (Main.Camera.ScaledSize.Y > viewH)
            {
                viewH = Main.Camera.ScaledSize.Y;
            }
        }

        float zoomY = Main.GameViewMatrix?.Zoom.Y ?? 1f;
        int activeSkies = SkyManager.Instance is { } manager ? ActiveSkies(manager).Count : 0;
        return CanSkipSurfaceSky(topY, topY + viewH, Main.worldSurface, Main.maxTilesY, zoomY, activeSkies);
    }

    // =========================================================================
    // B1: WaterfallManager.FindWaterfalls & TileDrawing.PreparePaintForTilesOnScreen caches
    // =========================================================================

    private static bool TryInstallFindWaterfallsCache(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type wf = typeof(WaterfallManager);
            MethodInfo? find = wf.GetMethod(nameof(WaterfallManager.FindWaterfalls), AnyFlags, null, new[] { typeof(bool) }, null);
            if (find is null ||
                wf.GetField("findWaterfallCount", AnyFlags)?.FieldType != typeof(int) ||
                HasExternalHooks(find))
            {
                return false;
            }

            created.Add(new Hook(find, (FindWaterfallsHook)OnFindWaterfalls, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSimWorld] waterfallCache skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnFindWaterfalls(FindWaterfallsOrig orig, WaterfallManager self, bool forced)
    {
        if (forced || Main.gameMenu || Main.dedServ || Main.netMode == 1 || !RenderTargetCachePatch.IsRoundRobinManaged)
        {
            _wfCacheValid = false;
            orig(self, forced);
            return;
        }

        ref int count = ref WaterfallFindCountRef(self);
        if (count < 29)
        {
            orig(self, false);
            return;
        }

        if (Liquid.numLiquid != 0)
        {
            _wfCacheValid = false;
            orig(self, false);
            return;
        }

        int dist = (int)(75f * Main.gfxQuality) + 25;
        int qualityMax = (int)((float)self.maxWaterfallCount * Main.gfxQuality);
        int minX = Math.Max(0, (int)(Main.screenPosition.X / 16f - 1f) - dist);
        int maxX = Math.Min(Main.maxTilesX, (int)((Main.screenPosition.X + Main.screenWidth) / 16f) + 2 + dist);
        int minY = Math.Max(0, (int)(Main.screenPosition.Y / 16f - 1f) - dist);
        int maxY = Math.Min(Main.maxTilesY, (int)((Main.screenPosition.Y + Main.screenHeight) / 16f) + 2 + 20);
        int epoch = RenderTargetCachePatch.WorldTileMutationEpoch;

        if (_wfCacheValid &&
            _wfCacheHits < WaterfallCacheMaxHits &&
            _wfMinX == minX && _wfMaxX == maxX &&
            _wfMinY == minY && _wfMaxY == maxY &&
            _wfQualityMax == qualityMax &&
            _wfTileEpoch == epoch)
        {
            count = 0;
            _wfCacheHits++;
            return;
        }

        orig(self, false);
        _wfMinX = minX;
        _wfMaxX = maxX;
        _wfMinY = minY;
        _wfMaxY = maxY;
        _wfQualityMax = qualityMax;
        _wfTileEpoch = epoch;
        _wfCacheHits = 0;
        _wfCacheValid = true;
    }

    private static bool TryInstallPreparePaintCache(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type td = typeof(TileDrawing);
            MethodInfo? prepare = td.GetMethod(nameof(TileDrawing.PreparePaintForTilesOnScreen), AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? getArea = td.GetMethod(
                "GetScreenDrawArea",
                AnyFlags,
                null,
                new[]
                {
                    typeof(Vector2), typeof(Vector2),
                    typeof(int).MakeByRefType(), typeof(int).MakeByRefType(),
                    typeof(int).MakeByRefType(), typeof(int).MakeByRefType()
                },
                null);
            if (prepare is null || getArea is null || HasExternalHooks(prepare))
            {
                return false;
            }

            _paintGetScreenDrawArea = (GetScreenDrawAreaDelegate)Delegate.CreateDelegate(
                typeof(GetScreenDrawAreaDelegate), getArea);
            created.Add(new Hook(prepare, (PreparePaintHook)OnPreparePaintForTilesOnScreen, order));
            return true;
        }
        catch (Exception ex)
        {
            _paintGetScreenDrawArea = null;
            Console.WriteLine($"[MobilePerfSimWorld] paintCache skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnPreparePaintForTilesOnScreen(PreparePaintOrig orig, TileDrawing self)
    {
        // Vanilla PreparePaintForTilesOnScreen exits immediately on non-% 6 ticks; gate before
        // calling orig so we never cache viewport bounds from a tick where vanilla skipped work.
        if (Main.GameUpdateCount % 6u != 0u)
        {
            return;
        }

        if (Main.gameMenu || Main.dedServ || Main.Camera is null ||
            Main.LocalPlayer is null || Main.LocalPlayer.itemAnimation != 0 ||
            _paintGetScreenDrawArea is null || !RenderTargetCachePatch.IsRoundRobinManaged)
        {
            _paintCacheValid = false;
            orig(self);
            return;
        }

        Vector2 unscaledPos = Main.Camera.UnscaledPosition;
        Vector2 offSet = (Main.drawToScreen ? Vector2.Zero : new Vector2(Main.offScreenRange, Main.offScreenRange)) +
            (unscaledPos - Main.Camera.ScaledPosition);
        _paintGetScreenDrawArea(self, unscaledPos, offSet, out int firstX, out int lastX, out int firstY, out int lastY);
        int epoch = RenderTargetCachePatch.WorldTileMutationEpoch;
        bool drawToScreen = Main.drawToScreen;

        if (_paintCacheValid &&
            _paintCacheHits < PaintCacheMaxHits &&
            _paintFirstX == firstX && _paintLastX == lastX &&
            _paintFirstY == firstY && _paintLastY == lastY &&
            _paintTileEpoch == epoch &&
            _paintDrawToScreen == drawToScreen)
        {
            _paintCacheHits++;
            return;
        }

        orig(self);
        _paintFirstX = firstX;
        _paintLastX = lastX;
        _paintFirstY = firstY;
        _paintLastY = lastY;
        _paintTileEpoch = epoch;
        _paintDrawToScreen = drawToScreen;
        _paintCacheHits = 0;
        _paintCacheValid = true;
    }

    // =========================================================================
    // B4: WorldGen.CheckRoom O(N^2) -> O(1) generation-stamped visited lookup
    // =========================================================================

    private sealed class RoomVisitedTable
    {
        public long[] Keys = Array.Empty<long>();
        public uint[] Stamps = Array.Empty<uint>();
        public uint Generation;
        public int TrackedRoomTiles = -1;
        public int LastX;
        public int LastY;

        public void Reset()
        {
            TrackedRoomTiles = -1;
            Generation = 0;
            LastX = 0;
            LastY = 0;
            if (Stamps.Length > 0)
            {
                Array.Clear(Stamps);
            }
        }

        private void AdvanceGeneration()
        {
            Generation++;
            if (Generation == 0u)
            {
                Array.Clear(Stamps);
                Generation = 1u;
            }
        }

        private void EnsureCapacity(int requiredEntries)
        {
            int target = 2048;
            long minCap = Math.Max(2048L, (long)requiredEntries * 2L);
            while (target < minCap && target < (1 << 26))
            {
                target <<= 1;
            }

            if (Keys.Length < target)
            {
                Keys = new long[target];
                Stamps = new uint[target];
                Generation = 1u;
                TrackedRoomTiles = -1;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long PackKey(int x, int y) => ((long)x << 32) | (uint)y;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int HashSlot(long key, int mask)
        {
            ulong h = (ulong)key;
            h ^= h >> 33;
            h *= 0xff51afd7ed558ccdUL;
            h ^= h >> 33;
            return (int)h & mask;
        }

        private void InsertUnique(long key)
        {
            int mask = Keys.Length - 1;
            int slot = HashSlot(key, mask);
            uint gen = Generation;
            while (Stamps[slot] == gen)
            {
                if (Keys[slot] == key)
                {
                    return;
                }
                slot = (slot + 1) & mask;
            }
            Stamps[slot] = gen;
            Keys[slot] = key;
        }

        public bool TryMarkVisited(int x, int y, int numRoomTiles, int maxRoomTiles, int[] roomX, int[] roomY)
        {
            int required = Math.Max(maxRoomTiles, numRoomTiles + 1);
            EnsureCapacity(required);

            if (numRoomTiles <= 0)
            {
                AdvanceGeneration();
                long k = PackKey(x, y);
                InsertUnique(k);
                TrackedRoomTiles = 1;
                LastX = x;
                LastY = y;
                return false;
            }

            bool lastMatches = numRoomTiles <= roomX.Length &&
                numRoomTiles <= roomY.Length &&
                roomX[numRoomTiles - 1] == LastX &&
                roomY[numRoomTiles - 1] == LastY;
            if (TrackedRoomTiles != numRoomTiles || !lastMatches)
            {
                AdvanceGeneration();
                int count = Math.Min(numRoomTiles, Math.Min(roomX.Length, roomY.Length));
                for (int i = 0; i < count; i++)
                {
                    InsertUnique(PackKey(roomX[i], roomY[i]));
                }
                TrackedRoomTiles = numRoomTiles;
                if (count > 0)
                {
                    LastX = roomX[count - 1];
                    LastY = roomY[count - 1];
                }
            }

            long key = PackKey(x, y);
            int mask = Keys.Length - 1;
            int slot = HashSlot(key, mask);
            uint gen = Generation;
            while (Stamps[slot] == gen)
            {
                if (Keys[slot] == key)
                {
                    return true;
                }
                slot = (slot + 1) & mask;
            }

            Stamps[slot] = gen;
            Keys[slot] = key;
            TrackedRoomTiles = numRoomTiles + 1;
            LastX = x;
            LastY = y;
            return false;
        }
    }

    [ThreadStatic]
    private static RoomVisitedTable? _roomVisitedTable;

    internal static bool TryMarkRoomTileVisited(int x, int y, int numRoomTiles, int maxRoomTiles, int[] roomX, int[] roomY)
    {
        RoomVisitedTable table = _roomVisitedTable ??= new RoomVisitedTable();
        return table.TryMarkVisited(x, y, numRoomTiles, maxRoomTiles, roomX, roomY);
    }

    internal static void ResetRoomVisitedTableForTest() => _roomVisitedTable?.Reset();

    private static bool TryMarkWorldGenRoomTileVisited(int x, int y)
    {
        int[]? rx = WorldGen.roomX;
        int[]? ry = WorldGen.roomY;
        if (rx is null || ry is null)
        {
            return false;
        }

        return TryMarkRoomTileVisited(x, y, WorldGen.numRoomTiles, WorldGen.maxRoomTiles, rx, ry);
    }

    private static bool TryInstallCheckRoomVisitedFast(List<IDisposable> created)
    {
        try
        {
            MethodInfo? checkRoom = typeof(WorldGen).GetMethod(
                nameof(WorldGen.CheckRoom),
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(int), typeof(int) },
                null);
            if (checkRoom is null)
            {
                return false;
            }

            var endOrder = new DetourConfig("app.com.tmlpocket.perf.simworld.checkroom.end", priority: null);
            GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                "WorldGen.CheckRoomVisitedO1",
                checkRoom,
                TryPatchCheckRoomVisitedLookup,
                config: endOrder);
            if (res.Hook is not null)
            {
                created.Add(res.Hook);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSimWorld] checkRoomO1 skipped: {ex.Message}");
            return false;
        }
    }

    internal static bool TryPatchCheckRoomVisitedLookup(ILContext il)
    {
        MethodInfo? markVisited = typeof(SimulationAndWorldFastPathPatch).GetMethod(
            nameof(TryMarkWorldGenRoomTileVisited),
            AnyFlags,
            null,
            new[] { typeof(int), typeof(int) },
            null);
        if (markVisited is null)
        {
            return false;
        }

        // Match the linear visited loop in WorldGen.CheckRoom:
        //   for (int i = 0; i < numRoomTiles; i++) { if (roomX[i] == x && roomY[i] == y) return; }
        // followed immediately by:
        //   roomX[numRoomTiles] = x;
        var loopStart = new ILCursor(il);
        int idxLocal = -1;
        if (!loopStart.TryGotoNext(
                MoveType.Before,
                i => i.MatchLdcI4(0),
                i => i.MatchStloc(out idxLocal),
                i => i.MatchBr(out _),
                i => i.MatchLdsfld(typeof(WorldGen), nameof(WorldGen.roomX)),
                i => i.MatchLdloc(idxLocal),
                i => i.OpCode == CecilOpCodes.Ldelem_I4,
                i => i.MatchLdarg(0),
                i => i.MatchBneUn(out _),
                i => i.MatchLdsfld(typeof(WorldGen), nameof(WorldGen.roomY))))
        {
            return false;
        }

        var afterLoop = loopStart.Clone();
        if (!afterLoop.TryGotoNext(
                MoveType.Before,
                i => i.MatchLdsfld(typeof(WorldGen), nameof(WorldGen.roomX)),
                i => i.MatchLdsfld(typeof(WorldGen), nameof(WorldGen.numRoomTiles)),
                i => i.MatchLdarg(0),
                i => i.OpCode == CecilOpCodes.Stelem_I4))
        {
            return false;
        }

        // Guard against external mods injecting calls/checks between the visited loop and roomX[numRoomTiles] = x.
        if (afterLoop.Index <= loopStart.Index || afterLoop.Index - loopStart.Index > 36)
        {
            return false;
        }
        for (int k = loopStart.Index; k < afterLoop.Index; k++)
        {
            Mono.Cecil.Cil.OpCode op = il.Instrs[k].OpCode;
            if (op == CecilOpCodes.Call || op == CecilOpCodes.Callvirt || op == CecilOpCodes.Calli)
            {
                return false;
            }
        }

        ILLabel proceedToStore = afterLoop.MarkLabel();
        loopStart.MoveAfterLabels();
        loopStart.Emit(CecilOpCodes.Ldarg_0);
        loopStart.Emit(CecilOpCodes.Ldarg_1);
        loopStart.Emit(CecilOpCodes.Call, il.Import(markVisited));
        loopStart.Emit(CecilOpCodes.Brfalse, proceedToStore);
        loopStart.Emit(CecilOpCodes.Ret);
        return true;
    }

    // ---- Helpers & cleanup ------------------------------------------------------------------

    private static bool HasExternalHooks(MethodInfo method)
    {
        IlInspectionResult info = IlConflictGuard.Inspect(method);
        return info.HasExternalDetours || info.HasExternalILHooks;
    }

    internal static void OnWorldUnload() => ResetTransientState();

    private static void ResetTransientState()
    {
        _platePlayerLastPos = null;
        _wfCacheValid = false;
        _wfCacheHits = 0;
        _paintCacheValid = false;
        _paintCacheHits = 0;
        _roomVisitedTable?.Reset();
    }

    private static void ResetState()
    {
        ResetTransientState();
        _paintGetScreenDrawArea = null;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
