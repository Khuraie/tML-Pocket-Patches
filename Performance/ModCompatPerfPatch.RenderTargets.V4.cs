using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

internal static partial class ModCompatPerfPatch
{
    private delegate void SpriteBatchGraphicsOrig(object self, SpriteBatch spriteBatch, GraphicsDevice graphicsDevice);
    private delegate void SpriteBatchGraphicsHook(SpriteBatchGraphicsOrig orig, object self, SpriteBatch spriteBatch, GraphicsDevice graphicsDevice);
    private delegate void SpriteBatchOnlyOrig(object self, SpriteBatch spriteBatch);
    private delegate void SpriteBatchOnlyHook(SpriteBatchOnlyOrig orig, object self, SpriteBatch spriteBatch);
    private delegate void CheckMonolithsOrig(On_Main.orig_CheckMonoliths orig);
    private delegate void CheckMonolithsHook(CheckMonolithsOrig orig, On_Main.orig_CheckMonoliths origVanilla);
    private delegate void DrawInfernoRingsOrig(object self, On_Main.orig_DrawInfernoRings orig, Main main);
    private delegate void DrawInfernoRingsHook(DrawInfernoRingsOrig orig, object self, On_Main.orig_DrawInfernoRings origVanilla, Main main);
    private delegate void DrawNpcsOverTilesOrig(object self, On_Main.orig_DoDraw_DrawNPCsOverTiles orig, Main main);
    private delegate void DrawNpcsOverTilesHook(DrawNpcsOverTilesOrig orig, object self, On_Main.orig_DoDraw_DrawNPCsOverTiles origVanilla, Main main);
    private delegate void DrawTilesSolidOrig(object self, On_Main.orig_DoDraw_Tiles_Solid orig, Main main);
    private delegate void DrawTilesSolidHook(DrawTilesSolidOrig orig, object self, On_Main.orig_DoDraw_Tiles_Solid origVanilla, Main main);
    private delegate void CheckMonolithsInstanceOrig(object self, On_Main.orig_CheckMonoliths orig);
    private delegate void CheckMonolithsInstanceHook(CheckMonolithsInstanceOrig orig, object self, On_Main.orig_CheckMonoliths origVanilla);
    private delegate bool BoolInstanceOrig(object self);
    private delegate bool BoolInstanceHook(BoolInstanceOrig orig, object self);
    private delegate void DrawerPrepareOrig(object self, GameTime gameTime);
    private delegate void DrawerPrepareHook(DrawerPrepareOrig orig, object self, GameTime gameTime);

    private delegate bool TryGetInfernumFloatDelegate(object infernumPlayer, string key, out float value);

    // Wave 2.5: CatalystMod.Graphics.NebulaManager / NebulaLayer
    private static Func<object, object?>? _catalystGetNebulaLayer;
    private static Func<object, ICollection?>? _catalystGetNebParticles;
    private static Func<object, ICollection?>? _catalystGetNebMaskedSprites;
    private static Type? _catalystParticlePlayerType;
    private static int _catalystParticlePlayerIndex = -1;
    private static Func<object, ICollection?>? _catalystGetFoamList;
    private static int _catalystNebulaSpearType = -1;
    private static int _catalystNovaBeamType = -1;
    private static bool _catalystNebulaWasActive = true;

    // Wave 2.6: InfernumMode.Core.ILEditingStuff.DrawCherishedSealocketHook
    private static Type? _infernumPlayerType;
    private static int _infernumPlayerIndex = -1;
    private static TryGetInfernumFloatDelegate? _infernumTryGetFloat;
    private static Type? _infernumCalShadowHexType;
    private static int _infernumCalShadowHexIndex = -1;
    private static Func<object, IDictionary?>? _infernumGetHexStatuses;
    private static Func<object, bool>? _infernumGetHexIsActive;
    private static Action<object>? _infernumDrawAllHexes;
    private static bool _sealocketWasActive = true;

    // Wave 2.7: InfernumMode.Common.Graphics.ScreenEffects.ShadowIllusionDrawSystem
    private static Func<Projectile, bool>? _infernumProjDrawsAsShadow;
    private static Action<bool>? _setShadowProjectilesExist;
    private static bool _shadowIllusionWasActive = true;

    // Wave 2.8a: CalamityMod.Backgrounds.SunkenSeaBurrowsBG
    private static Func<float>? _sunkenGetTransparency;
    private static Func<object?>? _calamityClientConfigInstance;
    private static Func<object, bool>? _calamityGetSunkenDistortion;
    private static ModBiome? _timelessShoresBiome;
    private static ModBiome? _gleamingBurrowsBiome;

    // Wave 2.8c-1: CalamityHunt Metaballs (CosmosMetaball, ShakerSludgeMetaball, DarkSludge)
    private static Type? _huntDefaultRendererType;
    private static Func<object, IList?>? _huntGetDeferredParticles;
    private static Func<object, IList?>? _huntGetImmediateParticles;
    private static Func<object?>? _huntGetCosmosParticles;
    private static Func<object?>? _huntGetShakerParticles;
    private static Func<object?>? _huntGetGlobalParticles;
    private static Type? _huntDarkSludgeChunkType;
    private static Func<object, int>? _huntGetChunkTime;
    private static int _huntStellarBlackHoleType = -1;
    private static int _huntDarkSludgeProjType = -1;
    private static bool _darkSludgeWasActive = true;

    // Wave 2.8c-2: InfernumMode DrawerManager + WaterScene
    private static IList? _infernumNpcDrawers;
    private static IList? _infernumSceneDrawers;
    private static Func<object, bool>? _npcDrawerShouldDraw;
    private static Func<object, int>? _npcDrawerNpcType;
    private static Func<object, bool>? _sceneDrawerShouldDraw;
    private static Func<bool>? _infernumCanUseCustomAIs;
    private static object? _waterSceneInstance;
    private static Func<bool>? _waterMetaballShouldRender;

    private static void InstallRenderTargetV4FastPaths(List<IDisposable> hooks, DetourConfig order)
    {
        TryInstallCatalystNebulaIdleSkip(hooks, order);
        TryInstallInfernumSealocketIdleSkip(hooks, order);
        TryInstallInfernumShadowIllusionIdleSkip(hooks, order);
        TryInstallSunkenSeaBurrowsIdleSkip(hooks, order);
        TryInstallCalamityHuntMetaballIdleSkips(hooks, order);
        TryInstallInfernumDrawerManagerIdleSkip(hooks, order);
    }

    private static void ResetRenderTargetV4State()
    {
        _catalystGetNebulaLayer = null;
        _catalystGetNebParticles = null;
        _catalystGetNebMaskedSprites = null;
        _catalystParticlePlayerType = null;
        _catalystParticlePlayerIndex = -1;
        _catalystGetFoamList = null;
        _catalystNebulaSpearType = -1;
        _catalystNovaBeamType = -1;
        _catalystNebulaWasActive = true;

        _infernumPlayerType = null;
        _infernumPlayerIndex = -1;
        _infernumTryGetFloat = null;
        _infernumCalShadowHexType = null;
        _infernumCalShadowHexIndex = -1;
        _infernumGetHexStatuses = null;
        _infernumGetHexIsActive = null;
        _infernumDrawAllHexes = null;
        _sealocketWasActive = true;

        _infernumProjDrawsAsShadow = null;
        _setShadowProjectilesExist = null;
        _shadowIllusionWasActive = true;

        _sunkenGetTransparency = null;
        _calamityClientConfigInstance = null;
        _calamityGetSunkenDistortion = null;
        _timelessShoresBiome = null;
        _gleamingBurrowsBiome = null;

        _huntDefaultRendererType = null;
        _huntGetDeferredParticles = null;
        _huntGetImmediateParticles = null;
        _huntGetCosmosParticles = null;
        _huntGetShakerParticles = null;
        _huntGetGlobalParticles = null;
        _huntDarkSludgeChunkType = null;
        _huntGetChunkTime = null;
        _huntStellarBlackHoleType = -1;
        _huntDarkSludgeProjType = -1;
        _darkSludgeWasActive = true;

        _infernumNpcDrawers = null;
        _infernumSceneDrawers = null;
        _npcDrawerShouldDraw = null;
        _npcDrawerNpcType = null;
        _sceneDrawerShouldDraw = null;
        _infernumCanUseCustomAIs = null;
        _waterSceneInstance = null;
        _waterMetaballShouldRender = null;
    }

    // ---- Shared ModPlayer lookup helper ------------------------------------------------------

    private static object? GetModPlayerFast(Player? player, Type? modPlayerType, int index)
    {
        if (player is null || modPlayerType is null || index < 0)
        {
            return null;
        }

        RefReadOnlyArray<ModPlayer> players = player.ModPlayers;
        if ((uint)index < (uint)players.Length && players[index].GetType() == modPlayerType)
        {
            return players[index];
        }

        return null;
    }

    private static bool HasActiveProjectileOfType(int projType)
    {
        if (projType < 0 || Main.projectile is null)
        {
            return false;
        }

        Projectile[] projectiles = Main.projectile;
        int limit = Math.Min(Main.maxProjectiles, projectiles.Length);
        for (int i = 0; i < limit; i++)
        {
            Projectile? p = projectiles[i];
            if (p is not null && p.active && p.type == projType)
            {
                return true;
            }
        }

        return false;
    }

    // ---- Wave 2.5: CatalystMod.Graphics.NebulaManager / NebulaLayer ------------------------

    private static void TryInstallCatalystNebulaIdleSkip(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CatalystMod", out Mod? catalyst) || catalyst?.Code is null)
            {
                return;
            }

            Type? mgrType = catalyst.Code.GetType("CatalystMod.Graphics.NebulaManager");
            Type? layerType = catalyst.Code.GetType("CatalystMod.Graphics.NebulaLayer");
            Type? particlePlayerType = catalyst.Code.GetType("CatalystMod.ParticlePlayer");
            if (mgrType is null || layerType is null || particlePlayerType is null)
            {
                return;
            }

            if (!catalyst.TryFind<ModPlayer>("ParticlePlayer", out ModPlayer? particlePlayer) || particlePlayer is null)
            {
                return;
            }

            MethodInfo? drawToTarget = mgrType.GetMethod("DrawToTarget", AnyMember, null, new[] { typeof(SpriteBatch), typeof(GraphicsDevice) }, null);
            MethodInfo? drawNebulaLayer = mgrType.GetMethod("DrawNebulaLayer", AnyMember, null, new[] { typeof(SpriteBatch) }, null);
            MethodInfo? drawLayer = layerType.GetMethod("DrawLayer", AnyMember, null, new[] { typeof(SpriteBatch) }, null);

            Func<object, object?>? getLayer = CreateInstancePropertyGetter<object?>(mgrType, mgrType.GetProperty("NebulaLayer", AnyMember));
            Func<object, ICollection?>? getParticles = CreateInstancePropertyGetter<ICollection?>(layerType, layerType.GetProperty("NebParticles", AnyMember));
            Func<object, ICollection?>? getSprites = CreateInstancePropertyGetter<ICollection?>(layerType, layerType.GetProperty("NebMaskedSprites", AnyMember));
            Func<object, ICollection?>? getFoam = CreateInstanceFieldGetter<ICollection?>(particlePlayerType, particlePlayerType.GetField("foamParticleList1", AnyMember));

            if (drawToTarget is null || drawNebulaLayer is null || drawLayer is null ||
                getLayer is null || getParticles is null || getSprites is null || getFoam is null)
            {
                return;
            }

            int spearType = catalyst.TryFind<ModProjectile>("NebulaSpear", out ModProjectile? spear) && spear is not null ? spear.Type : -1;
            int beamType = catalyst.TryFind<ModProjectile>("NovaBeam", out ModProjectile? beam) && beam is not null ? beam.Type : -1;

            _catalystGetNebulaLayer = getLayer;
            _catalystGetNebParticles = getParticles;
            _catalystGetNebMaskedSprites = getSprites;
            _catalystParticlePlayerType = particlePlayerType;
            _catalystParticlePlayerIndex = particlePlayer.Index;
            _catalystGetFoamList = getFoam;
            _catalystNebulaSpearType = spearType;
            _catalystNovaBeamType = beamType;
            _catalystNebulaWasActive = true;

            var h1 = new Hook(drawToTarget, (SpriteBatchGraphicsHook)OnCatalystDrawToTarget, order);
            var h2 = new Hook(drawNebulaLayer, (SpriteBatchOnlyHook)OnCatalystDrawNebulaLayer, order);
            var h3 = new Hook(drawLayer, (SpriteBatchOnlyHook)OnCatalystLayerDrawLayer, order);
            hooks.Add(h1);
            hooks.Add(h2);
            hooks.Add(h3);
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: CatalystMod.NebulaManager/NebulaLayer idle skip enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CatalystMod.NebulaManager ({ex.Message}).");
        }
    }

    private static bool HasCatalystNebulaContent(object manager)
    {
        object? layer = _catalystGetNebulaLayer?.Invoke(manager);
        if (layer is not null)
        {
            ICollection? particles = _catalystGetNebParticles?.Invoke(layer);
            ICollection? sprites = _catalystGetNebMaskedSprites?.Invoke(layer);
            if ((particles is not null && particles.Count > 0) ||
                (sprites is not null && sprites.Count > 0))
            {
                return true;
            }
        }

        if (_catalystGetFoamList is not null && _catalystParticlePlayerType is not null && Main.player is not null)
        {
            if (Main.netMode == 0)
            {
                object? pp = GetModPlayerFast(Main.LocalPlayer, _catalystParticlePlayerType, _catalystParticlePlayerIndex);
                if (pp is not null && (_catalystGetFoamList(pp)?.Count ?? 0) > 0)
                {
                    return true;
                }
            }
            else
            {
                Player[] players = Main.player;
                for (int i = 0; i < players.Length; i++)
                {
                    Player? p = players[i];
                    if (p is not null && p.active)
                    {
                        object? pp = GetModPlayerFast(p, _catalystParticlePlayerType, _catalystParticlePlayerIndex);
                        if (pp is not null && (_catalystGetFoamList(pp)?.Count ?? 0) > 0)
                        {
                            return true;
                        }
                    }
                }
            }
        }

        if ((_catalystNebulaSpearType >= 0 || _catalystNovaBeamType >= 0) && Main.projectile is not null)
        {
            Projectile[] projs = Main.projectile;
            int limit = Math.Min(Main.maxProjectiles, projs.Length);
            for (int i = 0; i < limit; i++)
            {
                Projectile? p = projs[i];
                if (p is not null && p.active && (p.type == _catalystNebulaSpearType || p.type == _catalystNovaBeamType))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void OnCatalystDrawToTarget(SpriteBatchGraphicsOrig orig, object self, SpriteBatch spriteBatch, GraphicsDevice graphicsDevice)
    {
        if (self is null)
        {
            return;
        }

        if (!HasCatalystNebulaContent(self))
        {
            if (_catalystNebulaWasActive)
            {
                _catalystNebulaWasActive = false;
                orig(self, spriteBatch, graphicsDevice);
            }

            return;
        }

        _catalystNebulaWasActive = true;
        orig(self, spriteBatch, graphicsDevice);
    }

    private static void OnCatalystDrawNebulaLayer(SpriteBatchOnlyOrig orig, object self, SpriteBatch spriteBatch)
    {
        if (!_catalystNebulaWasActive)
        {
            return;
        }

        orig(self, spriteBatch);
    }

    private static void OnCatalystLayerDrawLayer(SpriteBatchOnlyOrig orig, object self, SpriteBatch spriteBatch)
    {
        if (!_catalystNebulaWasActive)
        {
            return;
        }

        orig(self, spriteBatch);
    }

    // ---- Wave 2.6: InfernumMode.Core.ILEditingStuff.DrawCherishedSealocketHook --------------

    private static void TryInstallInfernumSealocketIdleSkip(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("InfernumMode", out Mod? infernum) || infernum?.Code is null)
            {
                return;
            }

            Type? hookType = infernum.Code.GetType("InfernumMode.Core.ILEditingStuff.DrawCherishedSealocketHook");
            Type? infernumPlayerType = infernum.Code.GetType("InfernumMode.Core.GlobalInstances.Players.InfernumPlayer");
            Type? shadowHexType = infernum.Code.GetType("InfernumMode.Core.GlobalInstances.Players.CalShadowHexesPlayer");
            Type? hexStatusType = shadowHexType?.GetNestedType("HexStatus", AnyMember);

            if (hookType is null || infernumPlayerType is null || shadowHexType is null || hexStatusType is null)
            {
                return;
            }

            if (!infernum.TryFind<ModPlayer>("InfernumPlayer", out ModPlayer? infPlayer) || infPlayer is null ||
                !infernum.TryFind<ModPlayer>("CalShadowHexesPlayer", out ModPlayer? hexPlayer) || hexPlayer is null)
            {
                return;
            }

            MethodInfo? prepareTarget = hookType.GetMethod("PrepareSealocketTarget", AnyMember, null, new[] { typeof(On_Main.orig_CheckMonoliths) }, null);
            MethodInfo? drawForcefields = hookType.GetMethod("DrawForcefields", AnyMember, null, new[] { typeof(On_Main.orig_DrawInfernoRings), typeof(Main) }, null);
            MethodInfo? drawAllHexes = shadowHexType.GetMethod("DrawAllHexes", AnyMember, null, Type.EmptyTypes, null);

            FieldInfo? playerFieldsField = infernumPlayerType.GetField("PlayerFields", AnyMember);
            FieldInfo? hexStatusesField = shadowHexType.GetField("HexStatuses", AnyMember);
            Func<object, bool>? hexIsActive = CreateInstancePropertyGetter<bool>(hexStatusType, hexStatusType.GetProperty("IsActive", AnyMember));
            TryGetInfernumFloatDelegate? tryGetFloat = BuildTryGetInfernumFloatDelegate(infernumPlayerType, playerFieldsField);

            if (prepareTarget is null || !prepareTarget.IsStatic ||
                drawForcefields is null || drawForcefields.IsStatic ||
                drawAllHexes is null || drawAllHexes.IsStatic ||
                hexStatusesField is null || hexIsActive is null || tryGetFloat is null)
            {
                return;
            }

            var drawAllHexesDm = new DynamicMethod(
                "ModCompat_DrawAllHexes",
                typeof(void),
                new[] { typeof(object) },
                shadowHexType,
                skipVisibility: true);
            ILGenerator il = drawAllHexesDm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, shadowHexType);
            il.Emit(OpCodes.Callvirt, drawAllHexes);
            il.Emit(OpCodes.Ret);

            _infernumPlayerType = infernumPlayerType;
            _infernumPlayerIndex = infPlayer.Index;
            _infernumTryGetFloat = tryGetFloat;
            _infernumCalShadowHexType = shadowHexType;
            _infernumCalShadowHexIndex = hexPlayer.Index;
            _infernumGetHexStatuses = CreateInstanceFieldGetter<IDictionary?>(shadowHexType, hexStatusesField);
            _infernumGetHexIsActive = hexIsActive;
            _infernumDrawAllHexes = (Action<object>)drawAllHexesDm.CreateDelegate(typeof(Action<object>));
            _sealocketWasActive = true;

            hooks.Add(new Hook(prepareTarget, (CheckMonolithsHook)OnInfernumPrepareSealocketTarget, order));
            hooks.Add(new Hook(drawForcefields, (DrawInfernoRingsHook)OnInfernumDrawForcefields, order));
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: InfernumMode.DrawCherishedSealocketHook idle skip enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped InfernumMode.DrawCherishedSealocketHook ({ex.Message}).");
        }
    }

    private static TryGetInfernumFloatDelegate? BuildTryGetInfernumFloatDelegate(Type infernumPlayerType, FieldInfo? playerFieldsField)
    {
        if (playerFieldsField is null)
        {
            return null;
        }

        Type dictType = playerFieldsField.FieldType;
        if (!dictType.IsGenericType || dictType.GetGenericArguments().Length != 2)
        {
            return null;
        }

        Type refObjType = dictType.GetGenericArguments()[1];
        MethodInfo? tryGetValue = dictType.GetMethod("TryGetValue", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(string), refObjType.MakeByRefType() }, null);
        FieldInfo? valueField = refObjType.GetField("value", AnyMember);
        if (tryGetValue is null || valueField is null)
        {
            return null;
        }

        var dm = new DynamicMethod(
            "ModCompat_InfernumTryGetFloat",
            typeof(bool),
            new[] { typeof(object), typeof(string), typeof(float).MakeByRefType() },
            infernumPlayerType,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        LocalBuilder refLocal = il.DeclareLocal(refObjType);
        LocalBuilder objLocal = il.DeclareLocal(typeof(object));
        Label fail = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, infernumPlayerType);
        il.Emit(OpCodes.Ldfld, playerFieldsField);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca_S, refLocal);
        il.Emit(OpCodes.Callvirt, tryGetValue);
        il.Emit(OpCodes.Brfalse_S, fail);

        il.Emit(OpCodes.Ldloc_S, refLocal);
        il.Emit(OpCodes.Brfalse_S, fail);

        il.Emit(OpCodes.Ldloc_S, refLocal);
        il.Emit(OpCodes.Ldfld, valueField);
        il.Emit(OpCodes.Isinst, typeof(float));
        il.Emit(OpCodes.Stloc_S, objLocal);
        il.Emit(OpCodes.Ldloc_S, objLocal);
        il.Emit(OpCodes.Brfalse_S, fail);

        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldloc_S, objLocal);
        il.Emit(OpCodes.Unbox_Any, typeof(float));
        il.Emit(OpCodes.Stind_R4);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(fail);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Stind_R4);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);

        return (TryGetInfernumFloatDelegate)dm.CreateDelegate(typeof(TryGetInfernumFloatDelegate));
    }

    private static bool AnyPlayerHasActiveForcefield()
    {
        TryGetInfernumFloatDelegate? tryGet = _infernumTryGetFloat;
        if (tryGet is null || _infernumPlayerType is null || Main.player is null)
        {
            return true;
        }

        Player[] players = Main.player;
        for (int i = 0; i < players.Length; i++)
        {
            Player? p = players[i];
            if (p is null || !p.active || p.outOfRange || p.dead || p.ghost)
            {
                continue;
            }

            object? infPlayer = GetModPlayerFast(p, _infernumPlayerType, _infernumPlayerIndex);
            if (infPlayer is null)
            {
                return true;
            }

            if (!tryGet(infPlayer, "SealocketForcefieldDissipationInterpolant", out float dissipation) || dissipation < 0.99f)
            {
                return true;
            }

            if (tryGet(infPlayer, "BrimstoneCrescentForcefieldStrengthInterpolant", out float brimstone) && brimstone > 0f)
            {
                return true;
            }
        }

        return false;
    }

    private static bool LocalPlayerHasActiveShadowHex(out object? hexPlayer)
    {
        hexPlayer = GetModPlayerFast(Main.LocalPlayer, _infernumCalShadowHexType, _infernumCalShadowHexIndex);
        if (hexPlayer is null || _infernumGetHexStatuses is null || _infernumGetHexIsActive is null)
        {
            return true;
        }

        IDictionary? statuses = _infernumGetHexStatuses(hexPlayer);
        if (statuses is null)
        {
            return false;
        }

        foreach (object? status in statuses.Values)
        {
            if (status is not null && _infernumGetHexIsActive(status))
            {
                return true;
            }
        }

        return false;
    }

    private static void OnInfernumPrepareSealocketTarget(CheckMonolithsOrig orig, On_Main.orig_CheckMonoliths origVanilla)
    {
        if (Main.gameMenu)
        {
            orig(origVanilla);
            return;
        }

        if (!AnyPlayerHasActiveForcefield())
        {
            if (_sealocketWasActive)
            {
                _sealocketWasActive = false;
                orig(origVanilla);
                return;
            }

            origVanilla();
            return;
        }

        _sealocketWasActive = true;
        orig(origVanilla);
    }

    private static void OnInfernumDrawForcefields(DrawInfernoRingsOrig orig, object self, On_Main.orig_DrawInfernoRings origVanilla, Main main)
    {
        if (!_sealocketWasActive)
        {
            if (LocalPlayerHasActiveShadowHex(out object? hexPlayer) && hexPlayer is not null)
            {
                _infernumDrawAllHexes?.Invoke(hexPlayer);
            }

            origVanilla(main);
            return;
        }

        orig(self, origVanilla, main);
    }

    // ---- Wave 2.7: InfernumMode.ShadowIllusionDrawSystem.PrepareShadowTargets ----------------

    private static void TryInstallInfernumShadowIllusionIdleSkip(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("InfernumMode", out Mod? infernum) || infernum?.Code is null)
            {
                return;
            }

            Type? sysType = infernum.Code.GetType("InfernumMode.Common.Graphics.ScreenEffects.ShadowIllusionDrawSystem");
            Type? globalProjType = infernum.Code.GetType("InfernumMode.Core.GlobalInstances.GlobalProjectileOverrides");
            if (sysType is null || globalProjType is null)
            {
                return;
            }

            MethodInfo? prepareTargets = sysType.GetMethod("PrepareShadowTargets", AnyMember, null, new[] { typeof(GameTime) }, null);
            MethodInfo? setExist = sysType.GetMethod("set_ShadowProjectilesExist", AnyMember, null, new[] { typeof(bool) }, null);
            FieldInfo? drawAsShadowField = globalProjType.GetField("DrawAsShadow", AnyMember);
            if (prepareTargets is null || !prepareTargets.IsStatic || setExist is null || !setExist.IsStatic || drawAsShadowField is null)
            {
                return;
            }

            MethodInfo? genericTryGet = null;
            foreach (MethodInfo m in typeof(Projectile).GetMethods(BindingFlags.Instance | BindingFlags.Public))
            {
                if (m.Name == nameof(Projectile.TryGetGlobalProjectile) &&
                    m.IsGenericMethodDefinition &&
                    m.GetParameters().Length == 1)
                {
                    genericTryGet = m;
                    break;
                }
            }

            if (genericTryGet is null)
            {
                return;
            }

            MethodInfo closedTryGet = genericTryGet.MakeGenericMethod(globalProjType);
            var dm = new DynamicMethod(
                "ModCompat_ProjDrawsAsShadow",
                typeof(bool),
                new[] { typeof(Projectile) },
                typeof(Projectile),
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            LocalBuilder globalLocal = il.DeclareLocal(globalProjType);
            Label falseLabel = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloca_S, globalLocal);
            il.Emit(OpCodes.Call, closedTryGet);
            il.Emit(OpCodes.Brfalse_S, falseLabel);
            il.Emit(OpCodes.Ldloc_S, globalLocal);
            il.Emit(OpCodes.Brfalse_S, falseLabel);
            il.Emit(OpCodes.Ldloc_S, globalLocal);
            il.Emit(OpCodes.Ldfld, drawAsShadowField);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(falseLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            _infernumProjDrawsAsShadow = (Func<Projectile, bool>)dm.CreateDelegate(typeof(Func<Projectile, bool>));
            _setShadowProjectilesExist = (Action<bool>)Delegate.CreateDelegate(typeof(Action<bool>), setExist);
            _shadowIllusionWasActive = true;

            hooks.Add(new Hook(prepareTargets, (GameTimeHook)OnInfernumPrepareShadowTargets, order));
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: InfernumMode.ShadowIllusionDrawSystem idle skip enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped InfernumMode.ShadowIllusionDrawSystem ({ex.Message}).");
        }
    }

    private static void OnInfernumPrepareShadowTargets(GameTimeOrig orig, GameTime time)
    {
        if (Main.gameMenu)
        {
            return;
        }

        Func<Projectile, bool>? drawsAsShadow = _infernumProjDrawsAsShadow;
        if (drawsAsShadow is not null && Main.projectile is not null)
        {
            bool any = false;
            Projectile[] projectiles = Main.projectile;
            int limit = Math.Min(Main.maxProjectiles, projectiles.Length);
            for (int i = 0; i < limit; i++)
            {
                Projectile? p = projectiles[i];
                if (p is not null && p.active && p.ModProjectile is not null && drawsAsShadow(p))
                {
                    any = true;
                    break;
                }
            }

            if (!any)
            {
                _setShadowProjectilesExist?.Invoke(false);
                if (_shadowIllusionWasActive)
                {
                    _shadowIllusionWasActive = false;
                    orig(time);
                }

                return;
            }
        }

        _shadowIllusionWasActive = true;
        orig(time);
    }

    // ---- Wave 2.8a: CalamityMod.Backgrounds.SunkenSeaBurrowsBG.DrawToTarget ---------------

    private static void TryInstallSunkenSeaBurrowsIdleSkip(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CalamityMod", out Mod? calamity) || calamity?.Code is null)
            {
                return;
            }

            Type? bgType = calamity.Code.GetType("CalamityMod.Backgrounds.SunkenSeaBurrowsBG");
            Type? cfgType = calamity.Code.GetType("CalamityMod.CalamityClientConfig");
            if (bgType is null || cfgType is null)
            {
                return;
            }

            MethodInfo? drawToTarget = bgType.GetMethod("DrawToTarget", AnyMember, null, Type.EmptyTypes, null);
            Func<float>? getTransparency = CreateStaticFieldGetter<float>(bgType.GetField("Transparency", AnyMember));
            Func<object?>? getCfg = CreateStaticPropertyGetter<object?>(cfgType.GetProperty("Instance", AnyMember))
                ?? CreateStaticFieldGetter<object?>(cfgType.GetField("Instance", AnyMember));
            Func<object, bool>? getDistortion = CreateInstancePropertyGetter<bool>(cfgType, cfgType.GetProperty("SunkenSeaBackgroundDistortion", AnyMember))
                ?? CreateInstanceFieldGetter<bool>(cfgType, cfgType.GetField("SunkenSeaBackgroundDistortion", AnyMember));

            if (drawToTarget is null || drawToTarget.IsStatic || getTransparency is null || getCfg is null || getDistortion is null)
            {
                return;
            }

            calamity.TryFind<ModBiome>("TimelessShoresBiome", out ModBiome? shoresBiome);
            calamity.TryFind<ModBiome>("GleamingBurrowsBiome", out ModBiome? burrowsBiome);

            _sunkenGetTransparency = getTransparency;
            _calamityClientConfigInstance = getCfg;
            _calamityGetSunkenDistortion = getDistortion;
            _timelessShoresBiome = shoresBiome;
            _gleamingBurrowsBiome = burrowsBiome;

            hooks.Add(new Hook(drawToTarget, (InstanceVoidHook)OnSunkenSeaBurrowsDrawToTarget, order));
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: CalamityMod.SunkenSeaBurrowsBG idle RT skip enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityMod.SunkenSeaBurrowsBG ({ex.Message}).");
        }
    }

    private static void OnSunkenSeaBurrowsDrawToTarget(InstanceVoidOrig orig, object self)
    {
        if (Main.gameMenu)
        {
            return;
        }

        object? cfg = _calamityClientConfigInstance?.Invoke();
        if (Main.WaveQuality > 0 || (cfg is not null && _calamityGetSunkenDistortion is not null && !_calamityGetSunkenDistortion(cfg)))
        {
            return;
        }

        bool onSurface = Main.screenPosition.Y + Main.screenHeight < (int)Main.worldSurface * 16f;
        Player? localPlayer = Main.LocalPlayer;
        bool inBiome = localPlayer is not null &&
            ((_timelessShoresBiome is not null && localPlayer.InModBiome(_timelessShoresBiome)) ||
             (_gleamingBurrowsBiome is not null && localPlayer.InModBiome(_gleamingBurrowsBiome)));

        if ((onSurface || !inBiome) && (_sunkenGetTransparency?.Invoke() ?? 1f) <= 0f)
        {
            return;
        }

        orig(self);
    }

    // ---- Wave 2.8c-1: CalamityHunt Metaballs (Cosmos, ShakerSludge, DarkSludge) ------------

    private static void TryInstallCalamityHuntMetaballIdleSkips(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CalamityHunt", out Mod? hunt) || hunt?.Code is null)
            {
                return;
            }

            Type? defaultRendererType = hunt.Code.GetType("CalamityHunt.Common.Systems.Particles.DefaultParticleRenderer");
            Type? cosmosType = hunt.Code.GetType("CalamityHunt.Common.Graphics.RenderTargets.CosmosMetaball");
            Type? shakerType = hunt.Code.GetType("CalamityHunt.Common.Graphics.RenderTargets.ShakerSludgeMetaball");
            Type? huntModType = hunt.Code.GetType("CalamityHunt.CalamityHunt");
            Type? chunkType = hunt.Code.GetType("CalamityHunt.Content.Particles.DarkSludgeChunk");
            if (defaultRendererType is null)
            {
                return;
            }

            Func<object, IList?>? getDeferred = CreateInstanceFieldGetter<IList?>(defaultRendererType, defaultRendererType.GetField("deferredParticles", AnyMember));
            Func<object, IList?>? getImmediate = CreateInstanceFieldGetter<IList?>(defaultRendererType, defaultRendererType.GetField("immediateParticles", AnyMember));
            if (getDeferred is null || getImmediate is null)
            {
                return;
            }

            _huntDefaultRendererType = defaultRendererType;
            _huntGetDeferredParticles = getDeferred;
            _huntGetImmediateParticles = getImmediate;

            int installed = 0;

            if (cosmosType is not null)
            {
                MethodInfo? drawTarget = cosmosType.GetMethod("DrawTarget", AnyMember, null, new[] { typeof(On_Main.orig_DoDraw_DrawNPCsOverTiles), typeof(Main) }, null);
                Func<object?>? getParticles = CreateStaticPropertyGetter<object?>(cosmosType.GetProperty("Particles", AnyMember));
                if (drawTarget is not null && getParticles is not null)
                {
                    _huntGetCosmosParticles = getParticles;
                    _huntStellarBlackHoleType = hunt.TryFind<ModProjectile>("StellarBlackHole", out ModProjectile? bh) && bh is not null ? bh.Type : -1;
                    hooks.Add(new Hook(drawTarget, (DrawNpcsOverTilesHook)OnHuntCosmosDrawTarget, order));
                    installed++;
                }
            }

            if (shakerType is not null)
            {
                MethodInfo? drawTarget = shakerType.GetMethod("DrawTarget", AnyMember, null, new[] { typeof(On_Main.orig_DoDraw_DrawNPCsOverTiles), typeof(Main) }, null);
                Func<object?>? getParticles = CreateStaticPropertyGetter<object?>(shakerType.GetProperty("Particles", AnyMember));
                if (drawTarget is not null && getParticles is not null)
                {
                    _huntGetShakerParticles = getParticles;
                    hooks.Add(new Hook(drawTarget, (DrawNpcsOverTilesHook)OnHuntShakerDrawTarget, order));
                    installed++;
                }
            }

            if (hunt.TryFind<ModProjectile>("DarkSludge", out ModProjectile? darkSludgeProj) && darkSludgeProj is not null &&
                huntModType is not null && chunkType is not null)
            {
                Type darkSludgeType = darkSludgeProj.GetType();
                MethodInfo? drawShapes = darkSludgeType.GetMethod("DrawShapes", AnyMember, null, new[] { typeof(On_Main.orig_CheckMonoliths) }, null);
                MethodInfo? drawSludge = darkSludgeType.GetMethod("DrawSludge", AnyMember, null, new[] { typeof(On_Main.orig_DoDraw_Tiles_Solid), typeof(Main) }, null);
                Func<object?>? getGlobalParticles = CreateStaticPropertyGetter<object?>(huntModType.GetProperty("Particles", AnyMember))
                    ?? CreateStaticFieldGetter<object?>(huntModType.GetField("Particles", AnyMember));
                Func<object, int>? getChunkTime = CreateInstanceFieldGetter<int>(chunkType, chunkType.GetField("time", AnyMember));

                if (drawShapes is not null && drawSludge is not null && getGlobalParticles is not null && getChunkTime is not null)
                {
                    _huntGetGlobalParticles = getGlobalParticles;
                    _huntDarkSludgeChunkType = chunkType;
                    _huntGetChunkTime = getChunkTime;
                    _huntDarkSludgeProjType = darkSludgeProj.Type;
                    _darkSludgeWasActive = true;

                    var hShapes = new Hook(drawShapes, (CheckMonolithsInstanceHook)OnHuntDarkSludgeDrawShapes, order);
                    try
                    {
                        var hSludge = new Hook(drawSludge, (DrawTilesSolidHook)OnHuntDarkSludgeDrawSludge, order);
                        hooks.Add(hShapes);
                        hooks.Add(hSludge);
                        installed++;
                    }
                    catch
                    {
                        hShapes.Dispose();
                        throw;
                    }
                }
            }

            if (installed > 0)
            {
                Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: CalamityHunt metaball idle skips enabled ({installed}/3 targets).");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityHunt metaballs ({ex.Message}).");
        }
    }

    private static bool HuntRendererHasParticles(object? renderer)
    {
        if (renderer is null)
        {
            return false;
        }

        if (_huntDefaultRendererType is null ||
            !_huntDefaultRendererType.IsInstanceOfType(renderer) ||
            _huntGetDeferredParticles is null ||
            _huntGetImmediateParticles is null)
        {
            return true;
        }

        IList? deferred = _huntGetDeferredParticles(renderer);
        IList? immediate = _huntGetImmediateParticles(renderer);
        return (deferred is not null && deferred.Count > 0) || (immediate is not null && immediate.Count > 0);
    }

    private static void OnHuntCosmosDrawTarget(DrawNpcsOverTilesOrig orig, object self, On_Main.orig_DoDraw_DrawNPCsOverTiles origVanilla, Main main)
    {
        if (!HuntRendererHasParticles(_huntGetCosmosParticles?.Invoke()) &&
            !HasActiveProjectileOfType(_huntStellarBlackHoleType))
        {
            origVanilla(main);
            return;
        }

        orig(self, origVanilla, main);
    }

    private static void OnHuntShakerDrawTarget(DrawNpcsOverTilesOrig orig, object self, On_Main.orig_DoDraw_DrawNPCsOverTiles origVanilla, Main main)
    {
        if (!HuntRendererHasParticles(_huntGetShakerParticles?.Invoke()))
        {
            origVanilla(main);
            return;
        }

        orig(self, origVanilla, main);
    }

    private static bool HasActiveDarkSludgeContent()
    {
        if (_huntDarkSludgeProjType >= 0 && Main.projectile is not null)
        {
            Projectile[] projectiles = Main.projectile;
            int limit = Math.Min(Main.maxProjectiles, projectiles.Length);
            for (int i = 0; i < limit; i++)
            {
                Projectile? p = projectiles[i];
                if (p is not null && p.active && p.type == _huntDarkSludgeProjType && p.ai[0] > 0f)
                {
                    return true;
                }
            }
        }

        object? renderer = _huntGetGlobalParticles?.Invoke();
        if (renderer is null ||
            _huntDefaultRendererType is null ||
            !_huntDefaultRendererType.IsInstanceOfType(renderer) ||
            _huntGetDeferredParticles is null ||
            _huntGetImmediateParticles is null ||
            _huntDarkSludgeChunkType is null ||
            _huntGetChunkTime is null)
        {
            return renderer is not null;
        }

        return ListHasActiveDarkSludgeChunk(_huntGetDeferredParticles(renderer)) ||
               ListHasActiveDarkSludgeChunk(_huntGetImmediateParticles(renderer));
    }

    private static bool ListHasActiveDarkSludgeChunk(IList? list)
    {
        if (list is null || _huntDarkSludgeChunkType is null || _huntGetChunkTime is null)
        {
            return false;
        }

        int count = list.Count;
        for (int i = 0; i < count; i++)
        {
            object? item = list[i];
            if (item is not null && _huntDarkSludgeChunkType.IsInstanceOfType(item) && _huntGetChunkTime(item) > 0)
            {
                return true;
            }
        }

        return false;
    }

    private static void OnHuntDarkSludgeDrawShapes(CheckMonolithsInstanceOrig orig, object self, On_Main.orig_CheckMonoliths origVanilla)
    {
        if (!HasActiveDarkSludgeContent())
        {
            _darkSludgeWasActive = false;
            origVanilla();
            return;
        }

        _darkSludgeWasActive = true;
        orig(self, origVanilla);
    }

    private static void OnHuntDarkSludgeDrawSludge(DrawTilesSolidOrig orig, object self, On_Main.orig_DoDraw_Tiles_Solid origVanilla, Main main)
    {
        if (!_darkSludgeWasActive)
        {
            origVanilla(main);
            return;
        }

        orig(self, origVanilla, main);
    }

    // ---- Wave 2.8c-2: InfernumMode DrawerManager + WaterScene Idle Skip --------------------

    private static void TryInstallInfernumDrawerManagerIdleSkip(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("InfernumMode", out Mod? infernum) || infernum?.Code is null)
            {
                return;
            }

            Type? mgrType = infernum.Code.GetType("InfernumMode.Common.Graphics.Drawers.DrawerManager");
            Type? baseNpcType = infernum.Code.GetType("InfernumMode.Common.Graphics.Drawers.NPCDrawers.BaseNPCDrawerSystem");
            Type? baseSceneType = infernum.Code.GetType("InfernumMode.Common.Graphics.Drawers.SceneDrawers.BaseSceneDrawSystem");
            Type? waterSceneType = infernum.Code.GetType("InfernumMode.Common.Graphics.Drawers.SceneDrawers.WaterScene");
            Type? waterMetaballType = infernum.Code.GetType("InfernumMode.Common.Graphics.Metaballs.WaterMetaball");
            Type? infModType = infernum.Code.GetType("InfernumMode.InfernumMode");

            if (mgrType is null || baseNpcType is null || baseSceneType is null ||
                waterSceneType is null || waterMetaballType is null || infModType is null)
            {
                return;
            }

            MethodInfo? prepareDrawers = mgrType.GetMethod("PrepareDrawerTargets", AnyMember, null, new[] { typeof(GameTime) }, null);
            var npcDrawers = mgrType.GetField("NPCDrawers", AnyMember)?.GetValue(null) as IList;
            var sceneDrawers = mgrType.GetField("SceneDrawers", AnyMember)?.GetValue(null) as IList;

            Func<object, bool>? npcShouldDraw = CreateInstancePropertyGetter<bool>(baseNpcType, baseNpcType.GetProperty("ShouldDrawThisFrame", AnyMember));
            Func<object, int>? npcAssocType = CreateInstancePropertyGetter<int>(baseNpcType, baseNpcType.GetProperty("AssosiatedNPCType", AnyMember));
            PropertyInfo? sceneShouldProp = baseSceneType.GetProperty("ShouldDrawThisFrame", AnyMember);
            MethodInfo? sceneShouldGetter = sceneShouldProp?.GetMethod;
            Func<object, bool>? sceneShouldDraw = CreateInstancePropertyGetter<bool>(baseSceneType, sceneShouldProp);
            Func<bool>? canUseCustomAIs = CreateStaticPropertyGetter<bool>(infModType.GetProperty("CanUseCustomAIs", AnyMember));

            object? waterScene = GetModTypeSingleton(waterSceneType);
            object? waterMetaball = GetModTypeSingleton(waterMetaballType);
            PropertyInfo? metaballRenderProp = waterMetaballType.GetProperty("ShouldRender", AnyMember);
            Func<object, bool>? metaballRenderGetter = CreateInstancePropertyGetter<bool>(waterMetaballType, metaballRenderProp);

            if (prepareDrawers is null || npcDrawers is null || sceneDrawers is null ||
                npcShouldDraw is null || npcAssocType is null || sceneShouldGetter is null ||
                sceneShouldDraw is null || canUseCustomAIs is null ||
                waterScene is null || waterMetaball is null || metaballRenderGetter is null)
            {
                return;
            }

            _infernumNpcDrawers = npcDrawers;
            _infernumSceneDrawers = sceneDrawers;
            _npcDrawerShouldDraw = npcShouldDraw;
            _npcDrawerNpcType = npcAssocType;
            _sceneDrawerShouldDraw = sceneShouldDraw;
            _infernumCanUseCustomAIs = canUseCustomAIs;
            _waterSceneInstance = waterScene;
            _waterMetaballShouldRender = () => metaballRenderGetter(waterMetaball);

            var waterHook = new Hook(sceneShouldGetter, (BoolInstanceHook)OnBaseSceneShouldDrawThisFrame, order);
            try
            {
                var mgrHook = new Hook(prepareDrawers, (DrawerPrepareHook)OnInfernumPrepareDrawerTargets, order);
                hooks.Add(waterHook);
                hooks.Add(mgrHook);
                Console.WriteLine("[MobilePerfSuite] ModCompatPerf: InfernumMode.DrawerManager + WaterScene idle RT skip enabled.");
            }
            catch
            {
                waterHook.Dispose();
                throw;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped InfernumMode.DrawerManager ({ex.Message}).");
        }
    }

    private static object? GetModTypeSingleton(Type modType)
    {
        MethodInfo? getInstance = typeof(ModContent).GetMethod(nameof(ModContent.GetInstance), BindingFlags.Public | BindingFlags.Static);
        return getInstance is not null && getInstance.IsGenericMethodDefinition
            ? getInstance.MakeGenericMethod(modType).Invoke(null, null)
            : null;
    }

    private static bool OnBaseSceneShouldDrawThisFrame(BoolInstanceOrig orig, object self)
    {
        if (ReferenceEquals(self, _waterSceneInstance) && _waterMetaballShouldRender is not null)
        {
            return _waterMetaballShouldRender();
        }

        return orig(self);
    }

    private static void OnInfernumPrepareDrawerTargets(DrawerPrepareOrig orig, object self, GameTime gameTime)
    {
        if (Main.gameMenu)
        {
            return;
        }

        IList? npcDrawers = _infernumNpcDrawers;
        IList? sceneDrawers = _infernumSceneDrawers;
        if (npcDrawers is not null && sceneDrawers is not null &&
            _npcDrawerShouldDraw is not null && _npcDrawerNpcType is not null &&
            _sceneDrawerShouldDraw is not null && _infernumCanUseCustomAIs is not null)
        {
            bool anyActive = false;
            bool customAis = _infernumCanUseCustomAIs();
            if (customAis)
            {
                for (int i = 0; i < npcDrawers.Count; i++)
                {
                    object? drawer = npcDrawers[i];
                    if (drawer is not null && _npcDrawerShouldDraw(drawer) && NPC.AnyNPCs(_npcDrawerNpcType(drawer)))
                    {
                        anyActive = true;
                        break;
                    }
                }
            }

            if (!anyActive)
            {
                for (int i = 0; i < sceneDrawers.Count; i++)
                {
                    object? drawer = sceneDrawers[i];
                    if (drawer is not null && _sceneDrawerShouldDraw(drawer))
                    {
                        anyActive = true;
                        break;
                    }
                }
            }

            if (!anyActive)
            {
                return;
            }
        }

        orig(self, gameTime);
    }
}
