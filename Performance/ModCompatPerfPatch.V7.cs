using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

internal static partial class ModCompatPerfPatch
{
    private delegate void GlobalNpcUpdateLifeRegenOrig(GlobalNPC self, NPC npc, ref int damage);
    private delegate void GlobalNpcUpdateLifeRegenHook(GlobalNpcUpdateLifeRegenOrig orig, GlobalNPC self, NPC npc, ref int damage);

    // V7.2a: NoxusBoss.ParadiseStaticLayerHandlers empty SpriteBatch flush skip
    private static IList? _noxusParadiseLayers;
    private static Func<object, int>? _noxusParadiseGetDepth;
    private static Func<object, ICollection?>? _noxusParadiseGetIntoQueue;
    private static Func<object, ICollection?>? _noxusParadiseGetIndepQueue;

    // V7.2b: NoxusBoss.AvatarOtherworldyThornRenderManager & AnnihilationSphere zero-alloc idle skips
    private static int _noxusOtherworldlyThornProjType = -1;
    private static Action<bool>? _noxusSetThornsRenderedLastFrame;
    private static int _noxusAnnihilationSphereProjType = -1;

    // V7.2c: NoxusBoss.AvatarRiftSuckVisualsManager idle rubble-churn skip
    private static int _noxusAvatarRiftNpcType = -1;
    private static Func<NPC?>? _noxusGetAvatarOfEmptinessMyself;
    private static Func<bool>? _noxusGetWasSuckedIntoPortal;
    private static Func<object?>? _noxusGetZoomInInterpolantRef;
    private static Func<object, float>? _noxusGetReferencedFloatValue;
    private static Func<IList?>? _noxusGetRubbleParticles;
    private static Func<IList?>? _noxusGetImpactParticles;

    // V7.3: CalamityGlobalNPC.UpdateLifeRegen zero-buff worm/clean-NPC fast-skip
    private static Func<int>? _calGetSulphurTiles;
    private static Func<object, bool>? _calNpcGetIrradiated;
    private static Func<object, int>? _calNpcGetSomaShredStacks;
    private static Func<object, float>? _calNpcGetLifeRegenManaBurn;
    private static Func<object, float>? _calNpcGetManaBurnPeak;
    private static Func<object, float>? _calNpcGetPlayerManaBurnIntensity;
    private static Func<object, int>? _calNpcGetGlaiveShredTimer;
    private static Func<object, int>? _calNpcGetBlazingStarShredTimer;

    // V7.4a: CalamityMod.Particles.GeneralParticleHandler empty-pass & LINQ elimination
    private const float CalamityParticleCullMargin = 480f;
    private static Func<object, int>? _calParticleGetDrawLayer;
    private static Func<object, Vector2>? _calParticleGetPosition;
    private static Func<object, bool>? _calParticleGetUseCustomDraw;
    private static Action<object>? _calDrawParticleInstance;
    private static Action<object, Effect>? _calParticlePrepareCustomShader;
    private static object? _calCustomShaderParticlesDict;
    private static Type? _calPlayerType;
    private static int _calPlayerIndex = -1;
    private static Func<object, bool>? _calPlayerGetTrippy;

    // V8.1a: NoxusBoss.Core.Data.DataManager.Read<T> typed cache (upstream caches Dictionary<string, object>,
    // so `value is Dictionary<string, T>` is always false and rebuilds+resizes a fresh Dictionary every call).
    private static readonly List<Action> DataManagerCacheResetters = new();

    private static void InstallV7FastPaths(List<IDisposable> hooks, DetourConfig order)
    {
        TryInstallNoxusParadiseStaticIdleSkip(hooks, order);
        TryInstallNoxusAvatarProjectileTargetIdleSkips(hooks, order);
        TryInstallNoxusAvatarRiftSuckIdleSkip(hooks, order);
        TryInstallCalamityUpdateLifeRegenZeroBuffFastSkip(hooks, order);
        TryInstallCalamityParticleDrawFastPath(hooks, order);
        TryInstallNoxusDataManagerReadCache(hooks, order);
        TryInstallLuminanceParticleManagerFastPath(hooks, order);
    }

    private static void ResetV7State()
    {
        _noxusParadiseLayers = null;
        _noxusParadiseGetDepth = null;
        _noxusParadiseGetIntoQueue = null;
        _noxusParadiseGetIndepQueue = null;

        _noxusOtherworldlyThornProjType = -1;
        _noxusSetThornsRenderedLastFrame = null;
        _noxusAnnihilationSphereProjType = -1;

        _noxusAvatarRiftNpcType = -1;
        _noxusGetAvatarOfEmptinessMyself = null;
        _noxusGetWasSuckedIntoPortal = null;
        _noxusGetZoomInInterpolantRef = null;
        _noxusGetReferencedFloatValue = null;
        _noxusGetRubbleParticles = null;
        _noxusGetImpactParticles = null;

        _calGetSulphurTiles = null;
        _calNpcGetIrradiated = null;
        _calNpcGetSomaShredStacks = null;
        _calNpcGetLifeRegenManaBurn = null;
        _calNpcGetManaBurnPeak = null;
        _calNpcGetPlayerManaBurnIntensity = null;
        _calNpcGetGlaiveShredTimer = null;
        _calNpcGetBlazingStarShredTimer = null;

        _calParticleGetDrawLayer = null;
        _calParticleGetPosition = null;
        _calParticleGetUseCustomDraw = null;
        _calDrawParticleInstance = null;
        _calParticlePrepareCustomShader = null;
        _calCustomShaderParticlesDict = null;
        _calPlayerType = null;
        _calPlayerIndex = -1;
        _calPlayerGetTrippy = null;

        for (int i = 0; i < DataManagerCacheResetters.Count; i++)
        {
            DataManagerCacheResetters[i]();
        }
        DataManagerCacheResetters.Clear();
    }

    private static bool HasActiveNpcOfType(int npcType)
    {
        if (npcType < 0 || Main.npc is null)
        {
            return false;
        }

        NPC[] npcs = Main.npc;
        int limit = Math.Min(Main.maxNPCs, npcs.Length);
        for (int i = 0; i < limit; i++)
        {
            NPC? n = npcs[i];
            if (n is not null && n.active && n.type == npcType)
            {
                return true;
            }
        }

        return false;
    }

    // ---- V7.2a: NoxusBoss.ParadiseStaticLayerHandlers empty SpriteBatch skip ----------------

    private static void TryInstallNoxusParadiseStaticIdleSkip(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("NoxusBoss", out Mod? noxus) || noxus?.Code is null)
            {
                return;
            }

            const string ns = "NoxusBoss.Content.NPCs.Bosses.Avatar.SpecificEffectManagers.ParadiseReclaimed";
            Type? handlersType = noxus.Code.GetType($"{ns}.ParadiseStaticLayerHandlers");
            Type? layerType = noxus.Code.GetType($"{ns}.ParadiseStaticLayer");
            if (handlersType is null || layerType is null)
            {
                return;
            }

            FieldInfo? layersField = handlersType.GetField("layers", AnyMember);
            MethodInfo? renderFront = handlersType.GetMethod("RenderFrontLayer", AnyMember, null, new[] { typeof(GameTime) }, null);
            MethodInfo? renderBack = handlersType.GetMethod(
                "RenderBackLayers",
                AnyMember,
                null,
                new[] { typeof(On_Main.orig_DrawProjectiles), typeof(Main) },
                null);

            if (layersField is null || !layersField.IsStatic || layersField.GetValue(null) is not IList layersList ||
                renderFront is null || !renderFront.IsStatic ||
                renderBack is null || !renderBack.IsStatic)
            {
                return;
            }

            Func<object, int>? getDepth = CreateInstanceFieldGetter<int>(layerType, layerType.GetField("Depth", AnyMember));
            Func<object, ICollection?>? getIntoQueue = CreateInstanceFieldGetter<ICollection?>(layerType, layerType.GetField("IntoTargetRenderQueue", AnyMember));
            Func<object, ICollection?>? getIndepQueue = CreateInstanceFieldGetter<ICollection?>(layerType, layerType.GetField("IndependentRenderQueue", AnyMember));
            if (getDepth is null || getIntoQueue is null || getIndepQueue is null)
            {
                return;
            }

            _noxusParadiseLayers = layersList;
            _noxusParadiseGetDepth = getDepth;
            _noxusParadiseGetIntoQueue = getIntoQueue;
            _noxusParadiseGetIndepQueue = getIndepQueue;

            hooks.Add(new Hook(renderFront, (GameTimeHook)OnNoxusParadiseRenderFrontLayer, order));
            hooks.Add(new Hook(renderBack, (CatalystDrawProjHook)OnNoxusParadiseRenderBackLayers, order));
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: NoxusBoss.ParadiseStaticLayerHandlers idle SpriteBatch skip enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped NoxusBoss.ParadiseStaticLayerHandlers ({ex.Message}).");
        }
    }

    private static bool HasQueuedParadiseLayer(bool frontLayer)
    {
        IList? layers = _noxusParadiseLayers;
        Func<object, int>? getDepth = _noxusParadiseGetDepth;
        Func<object, ICollection?>? getInto = _noxusParadiseGetIntoQueue;
        Func<object, ICollection?>? getIndep = _noxusParadiseGetIndepQueue;
        if (layers is null || getDepth is null || getInto is null || getIndep is null)
        {
            return true;
        }

        int count = layers.Count;
        if (count == 0 || (!frontLayer && count <= 1))
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            object? layer = layers[i];
            if (layer is null)
            {
                continue;
            }

            int depth = getDepth(layer);
            if (frontLayer ? depth != 0 : depth < 1)
            {
                continue;
            }

            ICollection? intoQ = getInto(layer);
            if (intoQ is not null && intoQ.Count > 0)
            {
                return true;
            }

            ICollection? indepQ = getIndep(layer);
            if (indepQ is not null && indepQ.Count > 0)
            {
                return true;
            }
        }

        return false;
    }

    private static void OnNoxusParadiseRenderFrontLayer(GameTimeOrig orig, GameTime time)
    {
        if (!HasQueuedParadiseLayer(frontLayer: true))
        {
            return;
        }

        orig(time);
    }

    private static void OnNoxusParadiseRenderBackLayers(CatalystDrawProjOrig origHook, On_Main.orig_DrawProjectiles origVanilla, Main self)
    {
        if (!HasQueuedParadiseLayer(frontLayer: false))
        {
            origVanilla(self);
            return;
        }

        origHook(origVanilla, self);
    }

    // ---- V7.2b: NoxusBoss.AvatarOtherworldyThornRenderManager & AnnihilationSphere ----------

    private static void TryInstallNoxusAvatarProjectileTargetIdleSkips(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("NoxusBoss", out Mod? noxus) || noxus?.Code is null)
            {
                return;
            }

            int installed = 0;

            if (noxus.TryFind<ModProjectile>("OtherworldlyThorn", out ModProjectile? thornProj) && thornProj is not null)
            {
                Type? thornMgrType = noxus.Code.GetType("NoxusBoss.Content.NPCs.Bosses.Avatar.SpecificEffectManagers.AvatarOtherworldyThornRenderManager");
                MethodInfo? prepareTarget = thornMgrType?.GetMethod("PrepareTarget", AnyMember, null, Type.EmptyTypes, null);
                MethodInfo? setRendered = thornMgrType?.GetProperty("ThornsWereRenderedLastFrame", AnyMember)?.SetMethod;
                if (prepareTarget is not null && !prepareTarget.IsStatic && setRendered is not null && setRendered.IsStatic)
                {
                    _noxusOtherworldlyThornProjType = thornProj.Type;
                    _noxusSetThornsRenderedLastFrame = (Action<bool>)Delegate.CreateDelegate(typeof(Action<bool>), setRendered);
                    hooks.Add(new Hook(prepareTarget, (InstanceVoidHook)OnNoxusThornPrepareTarget, order));
                    installed++;
                }
            }

            if (noxus.TryFind<ModProjectile>("AnnihilationSphere", out ModProjectile? sphereProj) && sphereProj is not null)
            {
                Type? sphereType = noxus.Code.GetType("NoxusBoss.Content.NPCs.Bosses.Avatar.Projectiles.AnnihilationSphere");
                MethodInfo? updateTarget = sphereType?.GetMethod("UpdateTarget", AnyMember, null, Type.EmptyTypes, null);
                if (updateTarget is not null && !updateTarget.IsStatic)
                {
                    _noxusAnnihilationSphereProjType = sphereProj.Type;
                    hooks.Add(new Hook(updateTarget, (InstanceVoidHook)OnNoxusAnnihilationSphereUpdateTarget, order));
                    installed++;
                }
            }

            if (installed > 0)
            {
                Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: NoxusBoss Avatar projectile RT idle skips enabled ({installed} targets).");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped NoxusBoss Avatar projectile RT idle skips ({ex.Message}).");
        }
    }

    private static void OnNoxusThornPrepareTarget(InstanceVoidOrig orig, object self)
    {
        if (!HasActiveProjectileOfType(_noxusOtherworldlyThornProjType))
        {
            _noxusSetThornsRenderedLastFrame?.Invoke(false);
            return;
        }

        orig(self);
    }

    private static void OnNoxusAnnihilationSphereUpdateTarget(InstanceVoidOrig orig, object self)
    {
        if (!HasActiveProjectileOfType(_noxusAnnihilationSphereProjType))
        {
            return;
        }

        orig(self);
    }

    // ---- V7.2c: NoxusBoss.AvatarRiftSuckVisualsManager idle rubble-churn skip ---------------

    private static void TryInstallNoxusAvatarRiftSuckIdleSkip(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("NoxusBoss", out Mod? noxus) || noxus?.Code is null)
            {
                return;
            }

            if (!noxus.TryFind<ModNPC>("AvatarRift", out ModNPC? avatarRiftNpc) || avatarRiftNpc is null)
            {
                return;
            }

            Type? mgrType = noxus.Code.GetType("NoxusBoss.Content.NPCs.Bosses.Avatar.SpecificEffectManagers.AvatarRiftSuckVisualsManager");
            Type? avatarType = noxus.Code.GetType("NoxusBoss.Content.NPCs.Bosses.Avatar.SecondPhaseForm.AvatarOfEmptiness");
            if (mgrType is null || avatarType is null)
            {
                return;
            }

            MethodInfo? drawPortal = mgrType.GetMethod("DrawPortalDimension", AnyMember, null, new[] { typeof(GameTime) }, null);
            Func<NPC?>? getMyself = CreateStaticMemberGetter<NPC?>(avatarType, "Myself");
            Func<bool>? getWasSucked = CreateStaticPropertyGetter<bool>(mgrType.GetProperty("WasSuckedIntoNoxusPortal", AnyMember));
            PropertyInfo? zoomProp = mgrType.GetProperty("ZoomInInterpolant", AnyMember);
            Func<object?>? getZoomRef = CreateStaticPropertyGetter<object?>(zoomProp);
            Func<object, float>? getZoomVal = zoomProp is not null
                ? CreateInstancePropertyGetter<float>(zoomProp.PropertyType, zoomProp.PropertyType.GetProperty("Value", AnyMember))
                : null;
            Func<IList?>? getRubble = CreateStaticPropertyGetter<IList?>(mgrType.GetProperty("RubbleParticles", AnyMember));
            Func<IList?>? getImpact = CreateStaticPropertyGetter<IList?>(mgrType.GetProperty("ImpactParticles", AnyMember));

            if (drawPortal is null || drawPortal.IsStatic ||
                getMyself is null || getWasSucked is null || getZoomRef is null || getZoomVal is null ||
                getRubble is null || getImpact is null)
            {
                return;
            }

            _noxusAvatarRiftNpcType = avatarRiftNpc.Type;
            _noxusGetAvatarOfEmptinessMyself = getMyself;
            _noxusGetWasSuckedIntoPortal = getWasSucked;
            _noxusGetZoomInInterpolantRef = getZoomRef;
            _noxusGetReferencedFloatValue = getZoomVal;
            _noxusGetRubbleParticles = getRubble;
            _noxusGetImpactParticles = getImpact;

            hooks.Add(new Hook(drawPortal, (DrawerPrepareHook)OnNoxusAvatarDrawPortalDimension, order));
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: NoxusBoss.AvatarRiftSuckVisualsManager idle rubble-churn skip enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped NoxusBoss.AvatarRiftSuckVisualsManager ({ex.Message}).");
        }
    }

    private static void OnNoxusAvatarDrawPortalDimension(DrawerPrepareOrig orig, object self, GameTime gameTime)
    {
        if (Main.gameMenu)
        {
            ClearListIfNonEmpty(_noxusGetRubbleParticles?.Invoke());
            ClearListIfNonEmpty(_noxusGetImpactParticles?.Invoke());
            return;
        }

        if (_noxusGetAvatarOfEmptinessMyself?.Invoke() is null &&
            !HasActiveNpcOfType(_noxusAvatarRiftNpcType))
        {
            bool sucked = _noxusGetWasSuckedIntoPortal?.Invoke() == true;
            if (!sucked)
            {
                object? zoomRef = _noxusGetZoomInInterpolantRef?.Invoke();
                float zoomVal = zoomRef is not null && _noxusGetReferencedFloatValue is not null
                    ? _noxusGetReferencedFloatValue(zoomRef)
                    : 0f;
                if (zoomVal <= 0f)
                {
                    ClearListIfNonEmpty(_noxusGetRubbleParticles?.Invoke());
                    ClearListIfNonEmpty(_noxusGetImpactParticles?.Invoke());
                    return;
                }
            }
        }

        orig(self, gameTime);
    }

    private static void ClearListIfNonEmpty(IList? list)
    {
        if (list is not null && list.Count > 0)
        {
            list.Clear();
        }
    }

    // ---- V7.3: CalamityGlobalNPC.UpdateLifeRegen zero-buff worm/clean-NPC fast-skip ---------

    private static void TryInstallCalamityUpdateLifeRegenZeroBuffFastSkip(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CalamityMod", out Mod? calamity) || calamity?.Code is null)
            {
                return;
            }

            Type? globalNpcType = calamity.Code.GetType("CalamityMod.NPCs.CalamityGlobalNPC");
            Type? biomeCounterType = calamity.Code.GetType("CalamityMod.Systems.BiomeTileCounterSystem");
            if (globalNpcType is null || biomeCounterType is null)
            {
                return;
            }

            MethodInfo? updateLifeRegen = globalNpcType.GetMethod(
                "UpdateLifeRegen",
                AnyMember,
                null,
                new[] { typeof(NPC), typeof(int).MakeByRefType() },
                null);
            FieldInfo? sulphurField = biomeCounterType.GetField("SulphurTiles", AnyMember);
            if (updateLifeRegen is null || sulphurField is null || !sulphurField.IsStatic)
            {
                return;
            }

            Func<int>? getSulphurTiles = CreateStaticFieldGetter<int>(sulphurField);
            Func<object, bool>? getIrradiated = CreateInstanceFieldGetter<bool>(globalNpcType, globalNpcType.GetField("irradiated", AnyMember));
            Func<object, int>? getSomaShred = CreateInstanceFieldGetter<int>(globalNpcType, globalNpcType.GetField("somaShredStacks", AnyMember));
            Func<object, float>? getManaBurn = CreateInstanceFieldGetter<float>(globalNpcType, globalNpcType.GetField("manaBurn", AnyMember));
            Func<object, float>? getManaBurnPeak = CreateInstanceFieldGetter<float>(globalNpcType, globalNpcType.GetField("manaBurnPeak", AnyMember));
            Func<object, float>? getPlayerManaBurn = CreateInstanceFieldGetter<float>(globalNpcType, globalNpcType.GetField("playerManaBurnIntensity", AnyMember));
            Func<object, int>? getGlaiveShred = CreateInstanceFieldGetter<int>(globalNpcType, globalNpcType.GetField("glaiveShredTimer", AnyMember));
            Func<object, int>? getBlazingShred = CreateInstanceFieldGetter<int>(globalNpcType, globalNpcType.GetField("blazingStarShredTimer", AnyMember));

            if (getSulphurTiles is null || getIrradiated is null || getSomaShred is null ||
                getManaBurn is null || getManaBurnPeak is null || getPlayerManaBurn is null ||
                getGlaiveShred is null || getBlazingShred is null)
            {
                return;
            }

            _calGetSulphurTiles = getSulphurTiles;
            _calNpcGetIrradiated = getIrradiated;
            _calNpcGetSomaShredStacks = getSomaShred;
            _calNpcGetLifeRegenManaBurn = getManaBurn;
            _calNpcGetManaBurnPeak = getManaBurnPeak;
            _calNpcGetPlayerManaBurnIntensity = getPlayerManaBurn;
            _calNpcGetGlaiveShredTimer = getGlaiveShred;
            _calNpcGetBlazingStarShredTimer = getBlazingShred;

            hooks.Add(new Hook(updateLifeRegen, (GlobalNpcUpdateLifeRegenHook)OnCalamityUpdateLifeRegenZeroBuffFastSkip, order));
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: CalamityGlobalNPC.UpdateLifeRegen zero-buff fast-skip enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityGlobalNPC.UpdateLifeRegen zero-buff fast-skip ({ex.Message}).");
        }
    }

    private static void OnCalamityUpdateLifeRegenZeroBuffFastSkip(
        GlobalNpcUpdateLifeRegenOrig orig,
        GlobalNPC self,
        NPC npc,
        ref int damage)
    {
        if (CanSkipCalamityUpdateLifeRegen(self, npc))
        {
            return;
        }

        orig(self, npc, ref damage);
    }

    private static bool CanSkipCalamityUpdateLifeRegen(GlobalNPC self, NPC npc)
    {
        int[]? buffTypes = npc.buffType;
        int[]? buffTimes = npc.buffTime;
        if (buffTypes is null || buffTimes is null || buffTypes.Length == 0 || buffTimes.Length == 0)
        {
            return false;
        }

        // Terraria compacts NPC buff arrays in DelBuff/AddBuff, so slot 0 empty implies zero active buffs.
        if (buffTypes[0] != 0 || buffTimes[0] > 0)
        {
            return false;
        }

        if (npc.venom || npc.oiled || npc.lifeRegen < 0)
        {
            return false;
        }

        // Preserve Sulphur Sea wet/rain buff application on non-boss enemies.
        if (!npc.boss && (npc.wet || Main.raining) && _calGetSulphurTiles is not null && _calGetSulphurTiles() > 30)
        {
            return false;
        }

        if (_calNpcGetIrradiated!(self) ||
            _calNpcGetSomaShredStacks!(self) > 0 ||
            _calNpcGetLifeRegenManaBurn!(self) > 0f ||
            _calNpcGetManaBurnPeak!(self) != 0f ||
            _calNpcGetPlayerManaBurnIntensity!(self) != 0f ||
            _calNpcGetGlaiveShredTimer!(self) > 0 ||
            _calNpcGetBlazingStarShredTimer!(self) > 0)
        {
            return false;
        }

        return true;
    }

    // ---- V7.4a: CalamityMod.Particles.GeneralParticleHandler zero-alloc draw fast path ------

    private static void TryInstallCalamityParticleDrawFastPath(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CalamityMod", out Mod? calamity) || calamity?.Code is null)
            {
                return;
            }

            Type? handlerType = calamity.Code.GetType("CalamityMod.Particles.GeneralParticleHandler");
            Type? particleType = calamity.Code.GetType("CalamityMod.Particles.Particle");
            Type? drawLayerType = calamity.Code.GetType("CalamityMod.Enums.GeneralDrawLayer");
            if (handlerType is null || particleType is null || drawLayerType is null ||
                !drawLayerType.IsEnum || Enum.GetUnderlyingType(drawLayerType) != typeof(int))
            {
                return;
            }

            Type dictType = typeof(Dictionary<,>).MakeGenericType(
                typeof(BlendState),
                typeof(List<>).MakeGenericType(particleType));

            MethodInfo? drawCollection = handlerType.GetMethod(
                "DrawParticleCollection",
                AnyMember,
                null,
                new[] { dictType, drawLayerType, typeof(bool) },
                null);
            MethodInfo? drawInstance = handlerType.GetMethod(
                "DrawParticleInstance",
                AnyMember,
                null,
                new[] { particleType },
                null);

            if (drawCollection is null || !drawCollection.IsStatic ||
                drawInstance is null || !drawInstance.IsStatic)
            {
                return;
            }

            Func<object, int>? getDrawLayer = CreateInstanceIntEnumFieldGetter(particleType, particleType.GetField("DrawLayer", AnyMember));
            Func<object, Vector2>? getPosition = CreateInstanceFieldGetter<Vector2>(particleType, particleType.GetField("Position", AnyMember));
            Func<object, bool>? getUseCustomDraw = CreateInstancePropertyGetter<bool>(particleType, particleType.GetProperty("UseCustomDraw", AnyMember));
            Action<object>? drawInstanceInvoker = CreateStaticObjectParamInvoker(handlerType, drawInstance, particleType);

            if (getDrawLayer is null || getPosition is null || getUseCustomDraw is null || drawInstanceInvoker is null)
            {
                return;
            }

            _calParticleGetDrawLayer = getDrawLayer;
            _calParticleGetPosition = getPosition;
            _calParticleGetUseCustomDraw = getUseCustomDraw;
            _calDrawParticleInstance = drawInstanceInvoker;

            // Optional: CalamityPlayer.trippy check so off-screen culling never drops mirrored trippy particles.
            Type? calPlayerType = calamity.Code.GetType("CalamityMod.CalPlayer.CalamityPlayer");
            if (calPlayerType is not null && calamity.TryFind<ModPlayer>("CalamityPlayer", out ModPlayer? calPlayerTemplate) && calPlayerTemplate is not null)
            {
                Func<object, bool>? getTrippy = CreateInstanceFieldGetter<bool>(calPlayerType, calPlayerType.GetField("trippy", AnyMember));
                if (getTrippy is not null)
                {
                    _calPlayerType = calPlayerType;
                    _calPlayerIndex = calPlayerTemplate.Index;
                    _calPlayerGetTrippy = getTrippy;
                }
            }

            MethodInfo genericCollectionHook = typeof(ModCompatPerfPatch)
                .GetMethod(nameof(OnCalamityDrawParticleCollection), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(particleType, drawLayerType);
            hooks.Add(new Hook(drawCollection, genericCollectionHook, order));

            // Also hook DrawParticlesWithShaders to skip empty SpriteBatch.Begin(Immediate)/End passes.
            MethodInfo? drawWithShaders = handlerType.GetMethod("DrawParticlesWithShaders", AnyMember, null, new[] { drawLayerType }, null);
            FieldInfo? customShaderField = handlerType.GetField("particlesToDraw_CustomShader", AnyMember);
            MethodInfo? prepareCustomShader = particleType.GetMethod("PrepareCustomShader", AnyMember, null, new[] { typeof(Effect) }, null);
            if (drawWithShaders is not null && drawWithShaders.IsStatic &&
                customShaderField is not null && customShaderField.IsStatic &&
                prepareCustomShader is not null && !prepareCustomShader.IsStatic)
            {
                object? shaderDict = customShaderField.GetValue(null);
                Action<object, Effect>? prepareInvoker = CreateInstanceEffectCall(particleType, prepareCustomShader);
                if (shaderDict is not null && prepareInvoker is not null)
                {
                    _calCustomShaderParticlesDict = shaderDict;
                    _calParticlePrepareCustomShader = prepareInvoker;
                    MethodInfo genericShaderHook = typeof(ModCompatPerfPatch)
                        .GetMethod(nameof(OnCalamityDrawParticlesWithShaders), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(particleType, drawLayerType);
                    hooks.Add(new Hook(drawWithShaders, genericShaderHook, order));
                }
            }

            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: CalamityMod.GeneralParticleHandler zero-alloc draw & empty-pass skip enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityMod.GeneralParticleHandler ({ex.Message}).");
        }
    }

    private static bool IsLocalPlayerCalamityTrippy()
    {
        if (_calPlayerGetTrippy is null || _calPlayerType is null || _calPlayerIndex < 0)
        {
            return true;
        }

        object? calPlayer = GetModPlayerFast(Main.LocalPlayer, _calPlayerType, _calPlayerIndex);
        return calPlayer is not null && _calPlayerGetTrippy(calPlayer);
    }

    private static void OnCalamityDrawParticleCollection<TParticle, TLayer>(
        Action<Dictionary<BlendState, List<TParticle>>, TLayer, bool> orig,
        Dictionary<BlendState, List<TParticle>> drawCollection,
        TLayer drawLayer,
        bool pixelated)
        where TParticle : class
        where TLayer : struct, Enum
    {
        if (drawCollection is null || drawCollection.Count == 0)
        {
            return;
        }

        Func<object, int>? getDrawLayer = _calParticleGetDrawLayer;
        Func<object, Vector2>? getPosition = _calParticleGetPosition;
        Func<object, bool>? getUseCustomDraw = _calParticleGetUseCustomDraw;
        Action<object>? drawParticleInstance = _calDrawParticleInstance;
        if (getDrawLayer is null || getPosition is null || getUseCustomDraw is null || drawParticleInstance is null)
        {
            orig(drawCollection, drawLayer, pixelated);
            return;
        }

        int targetLayer = Unsafe.As<TLayer, int>(ref drawLayer);

        if (pixelated)
        {
            foreach (KeyValuePair<BlendState, List<TParticle>> kvp in drawCollection)
            {
                List<TParticle>? list = kvp.Value;
                if (list is null || list.Count == 0)
                {
                    continue;
                }

                for (int i = 0; i < list.Count; i++)
                {
                    TParticle? p = list[i];
                    if (p is not null && getDrawLayer(p) == targetLayer)
                    {
                        orig(drawCollection, drawLayer, true);
                        return;
                    }
                }
            }

            return;
        }

        bool trippy = IsLocalPlayerCalamityTrippy();
        bool hasViewport = false;
        float minX = 0f;
        float maxX = 0f;
        float minY = 0f;
        float maxY = 0f;
        if (!trippy && ParticleBudgetPatch.TryGetViewport(out float vLeft, out float vTop, out float vWidth, out float vHeight))
        {
            hasViewport = true;
            minX = vLeft - CalamityParticleCullMargin;
            maxX = vLeft + vWidth + CalamityParticleCullMargin;
            minY = vTop - CalamityParticleCullMargin;
            maxY = vTop + vHeight + CalamityParticleCullMargin;
        }

        bool scissorInitialized = false;
        RasterizerState? rasterizer = null;

        foreach (KeyValuePair<BlendState, List<TParticle>> kvp in drawCollection)
        {
            List<TParticle>? list = kvp.Value;
            if (list is null || list.Count == 0)
            {
                continue;
            }

            int count = list.Count;
            int firstVisible = -1;
            for (int i = 0; i < count; i++)
            {
                TParticle? p = list[i];
                if (p is null || getDrawLayer(p) != targetLayer)
                {
                    continue;
                }

                if (hasViewport && !getUseCustomDraw(p))
                {
                    Vector2 pos = getPosition(p);
                    if (pos.X < minX || pos.X > maxX || pos.Y < minY || pos.Y > maxY)
                    {
                        continue;
                    }
                }

                firstVisible = i;
                break;
            }

            if (firstVisible < 0)
            {
                continue;
            }

            if (!scissorInitialized)
            {
                rasterizer = Main.Rasterizer;
                rasterizer.ScissorTestEnable = true;
                GraphicsDevice gd = Main.graphics.GraphicsDevice;
                gd.RasterizerState.ScissorTestEnable = true;
                gd.ScissorRectangle = new Rectangle(0, 0, Main.screenWidth, Main.screenHeight);
                scissorInitialized = true;
            }

            Main.spriteBatch.Begin(
                SpriteSortMode.Deferred,
                kvp.Key,
                SamplerState.LinearClamp,
                DepthStencilState.None,
                rasterizer!,
                null,
                Main.GameViewMatrix.TransformationMatrix);

            for (int i = firstVisible; i < count; i++)
            {
                TParticle? p = list[i];
                if (p is null || getDrawLayer(p) != targetLayer)
                {
                    continue;
                }

                if (hasViewport && !getUseCustomDraw(p))
                {
                    Vector2 pos = getPosition(p);
                    if (pos.X < minX || pos.X > maxX || pos.Y < minY || pos.Y > maxY)
                    {
                        continue;
                    }
                }

                drawParticleInstance(p);
            }

            Main.spriteBatch.End();
        }
    }

    private static void OnCalamityDrawParticlesWithShaders<TParticle, TLayer>(
        Action<TLayer> orig,
        TLayer drawLayer)
        where TParticle : class
        where TLayer : struct, Enum
    {
        if (_calCustomShaderParticlesDict is not Dictionary<Effect, Dictionary<BlendState, List<TParticle>>> customDict)
        {
            orig(drawLayer);
            return;
        }

        if (customDict.Count == 0)
        {
            return;
        }

        Func<object, int>? getDrawLayer = _calParticleGetDrawLayer;
        Action<object>? drawParticleInstance = _calDrawParticleInstance;
        Action<object, Effect>? prepareCustomShader = _calParticlePrepareCustomShader;
        if (getDrawLayer is null || drawParticleInstance is null || prepareCustomShader is null)
        {
            orig(drawLayer);
            return;
        }

        int targetLayer = Unsafe.As<TLayer, int>(ref drawLayer);

        foreach (KeyValuePair<Effect, Dictionary<BlendState, List<TParticle>>> effectEntry in customDict)
        {
            Dictionary<BlendState, List<TParticle>>? blendDict = effectEntry.Value;
            if (blendDict is null || blendDict.Count == 0)
            {
                continue;
            }

            Effect effect = effectEntry.Key;
            foreach (KeyValuePair<BlendState, List<TParticle>> blendEntry in blendDict)
            {
                List<TParticle>? list = blendEntry.Value;
                if (list is null || list.Count == 0)
                {
                    continue;
                }

                int count = list.Count;
                int firstIdx = -1;
                for (int i = 0; i < count; i++)
                {
                    TParticle? p = list[i];
                    if (p is not null && getDrawLayer(p) == targetLayer)
                    {
                        firstIdx = i;
                        break;
                    }
                }

                if (firstIdx < 0)
                {
                    continue;
                }

                Main.spriteBatch.Begin(
                    SpriteSortMode.Immediate,
                    blendEntry.Key,
                    SamplerState.LinearClamp,
                    DepthStencilState.None,
                    RasterizerState.CullNone,
                    effect,
                    Main.GameViewMatrix.TransformationMatrix);

                for (int i = firstIdx; i < count; i++)
                {
                    TParticle? p = list[i];
                    if (p is not null && getDrawLayer(p) == targetLayer)
                    {
                        prepareCustomShader(p, effect);
                        drawParticleInstance(p);
                    }
                }

                Main.spriteBatch.End();
            }
        }
    }

    private static Func<object, int>? CreateInstanceIntEnumFieldGetter(Type owner, FieldInfo? field)
    {
        if (field is null || field.IsStatic || !field.FieldType.IsEnum || Enum.GetUnderlyingType(field.FieldType) != typeof(int))
        {
            return null;
        }

        var dm = new DynamicMethod(
            $"ModCompat_GetEnumField_{owner.Name}_{field.Name}",
            typeof(int),
            new[] { typeof(object) },
            owner,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, owner);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, field);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (Func<object, int>)dm.CreateDelegate(typeof(Func<object, int>));
    }

    private static Action<object>? CreateStaticObjectParamInvoker(Type owner, MethodInfo method, Type paramType)
    {
        var dm = new DynamicMethod(
            $"ModCompat_CallStatic_{owner.Name}_{method.Name}",
            typeof(void),
            new[] { typeof(object) },
            owner,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, paramType);
        il.Emit(System.Reflection.Emit.OpCodes.Call, method);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (Action<object>)dm.CreateDelegate(typeof(Action<object>));
    }

    private static Action<object, Effect>? CreateInstanceEffectCall(Type owner, MethodInfo method)
    {
        var dm = new DynamicMethod(
            $"ModCompat_CallEffect_{owner.Name}_{method.Name}",
            typeof(void),
            new[] { typeof(object), typeof(Effect) },
            owner,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, owner);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, method);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (Action<object, Effect>)dm.CreateDelegate(typeof(Action<object, Effect>));
    }

    // ---- V8.1a: NoxusBoss boss GetAIFloat/GetAIInt cache ----------------------------------
    // Upstream DataManager.Read<DifficultyValue<float>> checks `value is Dictionary<string, T>`
    // against Dictionary<string, object> (always false), rebuilding and resizing a fresh Dictionary
    // on every call (~2000ms CPU + 49ms spikes during Avatar of Emptiness / Nameless Deity / Mars).
    // MonoMod rejects generic hooks on DataManager.Read<T>, so we hook the non-generic static
    // GetAIFloat/GetAIInt wrappers directly and key invalidation on the 4-bit difficulty mask.

    private delegate float BossGetAiFloatOrig(string name);
    private delegate float BossGetAiFloatHook(BossGetAiFloatOrig orig, string name);
    private delegate int BossGetAiIntOrig(string name);
    private delegate int BossGetAiIntHook(BossGetAiIntOrig orig, string name);

    private static void TryInstallNoxusDataManagerReadCache(List<IDisposable> hooks, DetourConfig order)
    {
        if (!ModLoader.TryGetMod("NoxusBoss", out Mod noxus) || noxus.Code is null)
        {
            return;
        }

        try
        {
            Type? dataManagerType = noxus.Code.GetType("NoxusBoss.Core.Data.DataManager", throwOnError: false);
            FieldInfo? cacheField = dataManagerType?.GetField("cache", AnyMember);
            var rawCache = cacheField is not null && cacheField.IsStatic ? cacheField.GetValue(null) as IDictionary : null;
            if (rawCache is null)
            {
                return;
            }

            Type? calVarsType = noxus.Code.GetType("NoxusBoss.Core.CrossCompatibility.Inbound.CommonCalamityVariables", throwOnError: false);
            Func<bool>? getRevengeance = CreateStaticBoolPropGetter(calVarsType?.GetProperty("RevengeanceModeActive", AnyMember));
            Func<bool>? getDeath = CreateStaticBoolPropGetter(calVarsType?.GetProperty("DeathModeActive", AnyMember));

            (string TypeName, string FileName)[] targets =
            {
                ("NoxusBoss.Content.NPCs.Bosses.Avatar.SecondPhaseForm.AvatarOfEmptiness", "AvatarOfEmptinessAIValues.json"),
                ("NoxusBoss.Content.NPCs.Bosses.NamelessDeity.NamelessDeityBoss", "NamelessDeityAIValues.json"),
                ("NoxusBoss.Content.NPCs.Bosses.Draedon.MarsBody", "MarsAIValues.json"),
            };

            int hookedBosses = 0;
            foreach ((string typeName, string fileName) in targets)
            {
                Type? bossType = noxus.Code.GetType(typeName, throwOnError: false);
                if (bossType is null)
                {
                    continue;
                }

                MethodInfo? getFloat = bossType.GetMethod("GetAIFloat", AnyMember, null, new[] { typeof(string) }, null);
                MethodInfo? getInt = bossType.GetMethod("GetAIInt", AnyMember, null, new[] { typeof(string) }, null);
                if (getFloat is null || !getFloat.IsStatic || getFloat.ReturnType != typeof(float))
                {
                    continue;
                }

                var floatCache = new Dictionary<string, float>(StringComparer.Ordinal);
                var intCache = new Dictionary<string, int>(StringComparer.Ordinal);
                int cachedDifficultyMask = -1;
                string capturedFile = fileName;

                DataManagerCacheResetters.Add(() =>
                {
                    floatCache.Clear();
                    intCache.Clear();
                    cachedDifficultyMask = -1;
                });

                int ComputeDifficultyMask()
                {
                    int mask = 0;
                    if (Main.expertMode) mask |= 1;
                    if (getRevengeance is not null && getRevengeance()) mask |= 2;
                    if (getDeath is not null && getDeath()) mask |= 4;
                    if (Main.zenithWorld) mask |= 8;
                    return mask;
                }

                hooks.Add(new Hook(getFloat, (BossGetAiFloatHook)((orig, name) =>
                {
                    int mask = ComputeDifficultyMask();
                    if (mask != cachedDifficultyMask)
                    {
                        floatCache.Clear();
                        intCache.Clear();
                        cachedDifficultyMask = mask;
                    }

                    if (name is not null && floatCache.TryGetValue(name, out float cached))
                    {
                        return cached;
                    }

                    float value = orig(name!);
                    // Only cache when upstream stored into static DataManager.cache (LocalDataManager live-reload off).
                    if (name is not null && rawCache.Contains(capturedFile))
                    {
                        floatCache[name] = value;
                    }

                    return value;
                }), order));

                if (getInt is not null && getInt.IsStatic && getInt.ReturnType == typeof(int))
                {
                    hooks.Add(new Hook(getInt, (BossGetAiIntHook)((orig, name) =>
                    {
                        int mask = ComputeDifficultyMask();
                        if (mask != cachedDifficultyMask)
                        {
                            floatCache.Clear();
                            intCache.Clear();
                            cachedDifficultyMask = mask;
                        }

                        if (name is not null && intCache.TryGetValue(name, out int cached))
                        {
                            return cached;
                        }

                        int value = orig(name!);
                        if (name is not null && rawCache.Contains(capturedFile))
                        {
                            intCache[name] = value;
                        }

                        return value;
                    }), order));
                }

                hookedBosses++;
            }

            if (hookedBosses > 0)
            {
                Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: NoxusBoss GetAIFloat/GetAIInt cache enabled ({hookedBosses}/3 bosses).");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: NoxusBoss GetAIFloat/GetAIInt cache skipped: {ex.Message}");
        }
    }

    private static Func<bool>? CreateStaticBoolPropGetter(PropertyInfo? prop)
    {
        MethodInfo? getter = prop?.GetMethod;
        if (getter is null || !getter.IsStatic || getter.ReturnType != typeof(bool))
        {
            return null;
        }

        return (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), getter);
    }

    // ---- V8.1b: Luminance.Core.Graphics.ParticleManager.PostUpdateDusts O(N) removal ------

    private static void TryInstallLuminanceParticleManagerFastPath(List<IDisposable> hooks, DetourConfig order)
    {
        if (!ModLoader.TryGetMod("Luminance", out Mod luminance) || luminance.Code is null)
        {
            return;
        }

        try
        {
            Type? pmType = luminance.Code.GetType("Luminance.Core.Graphics.ParticleManager", throwOnError: false);
            Type? particleType = luminance.Code.GetType("Luminance.Core.Graphics.Particle", throwOnError: false);
            if (pmType is null || particleType is null)
            {
                return;
            }

            FieldInfo? activeField = pmType.GetField("ActiveParticles", AnyMember);
            FieldInfo? drawDictField = pmType.GetField("DrawCollectionsByBlendState", AnyMember);
            MethodInfo? removeFromDrawList = pmType.GetMethod("RemoveFromDrawList", AnyMember, null, new[] { particleType }, null);
            MethodInfo? postUpdateDusts = pmType.GetMethod("PostUpdateDusts", AnyMember, null, Type.EmptyTypes, null);
            MethodInfo? updateMethod = particleType.GetMethod("Update", AnyMember, null, Type.EmptyTypes, null);
            FieldInfo? posField = particleType.GetField("Position", AnyMember);
            FieldInfo? velField = particleType.GetField("Velocity", AnyMember);
            FieldInfo? timeField = particleType.GetField("Time", AnyMember);
            FieldInfo? lifetimeField = particleType.GetField("Lifetime", AnyMember);
            PropertyInfo? manuallyDrawnProp = particleType.GetProperty("ManuallyDrawn", AnyMember);

            if (activeField is null || !activeField.IsStatic ||
                drawDictField is null || !drawDictField.IsStatic ||
                removeFromDrawList is null || !removeFromDrawList.IsStatic ||
                postUpdateDusts is null || postUpdateDusts.IsStatic ||
                updateMethod is null ||
                posField is null || posField.FieldType != typeof(Vector2) ||
                velField is null || velField.FieldType != typeof(Vector2) ||
                timeField is null || timeField.FieldType != typeof(int) ||
                lifetimeField is null || lifetimeField.FieldType != typeof(int) ||
                manuallyDrawnProp?.GetMethod is null)
            {
                return;
            }

            object? activeObj = activeField.GetValue(null);
            object? drawDictObj = drawDictField.GetValue(null);
            if (activeObj is null || drawDictObj is null)
            {
                return;
            }

            MethodInfo? installer = typeof(ModCompatPerfPatch).GetMethod(
                nameof(InstallLuminanceParticleManagerTyped),
                BindingFlags.Static | BindingFlags.NonPublic);
            if (installer is null)
            {
                return;
            }

            installer.MakeGenericMethod(particleType).Invoke(null, new object[]
            {
                postUpdateDusts,
                activeObj,
                drawDictObj,
                removeFromDrawList,
                updateMethod,
                posField,
                velField,
                timeField,
                lifetimeField,
                manuallyDrawnProp.GetMethod,
                hooks,
                order,
            });
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: Luminance.ParticleManager.PostUpdateDusts O(N) removal enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: Luminance.ParticleManager fast path skipped: {ex.Message}");
        }
    }

    private static void InstallLuminanceParticleManagerTyped<TParticle>(
        MethodInfo postUpdateDusts,
        object activeObj,
        object drawDictObj,
        MethodInfo removeFromDrawListMethod,
        MethodInfo updateMethod,
        FieldInfo posField,
        FieldInfo velField,
        FieldInfo timeField,
        FieldInfo lifetimeField,
        MethodInfo getManuallyDrawnMethod,
        List<IDisposable> hooks,
        DetourConfig order)
        where TParticle : class
    {
        var activeParticles = (List<TParticle>)activeObj;
        var drawCollections = (Dictionary<BlendState, List<TParticle>>)drawDictObj;

        // Emit strongly-typed step: p.Update(); p.Position += p.Velocity; p.Time++; return p.Time >= p.Lifetime;
        var stepDm = new DynamicMethod(
            "ModCompat_LuminanceParticleStep",
            typeof(void),
            new[] { typeof(TParticle) },
            typeof(TParticle),
            skipVisibility: true);
        ILGenerator il = stepDm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, updateMethod);
        // p.Position.X += p.Velocity.X; p.Position.Y += p.Velocity.Y;
        FieldInfo vecX = typeof(Vector2).GetField(nameof(Vector2.X))!;
        FieldInfo vecY = typeof(Vector2).GetField(nameof(Vector2.Y))!;
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldflda, posField);
        il.Emit(System.Reflection.Emit.OpCodes.Dup);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, vecX);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldflda, velField);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, vecX);
        il.Emit(System.Reflection.Emit.OpCodes.Add);
        il.Emit(System.Reflection.Emit.OpCodes.Stfld, vecX);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldflda, posField);
        il.Emit(System.Reflection.Emit.OpCodes.Dup);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, vecY);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldflda, velField);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, vecY);
        il.Emit(System.Reflection.Emit.OpCodes.Add);
        il.Emit(System.Reflection.Emit.OpCodes.Stfld, vecY);
        // p.Time++
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Dup);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, timeField);
        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_1);
        il.Emit(System.Reflection.Emit.OpCodes.Add);
        il.Emit(System.Reflection.Emit.OpCodes.Stfld, timeField);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        var stepParticle = (Action<TParticle>)stepDm.CreateDelegate(typeof(Action<TParticle>));

        // Emit: return p.Time >= p.Lifetime;
        var expiredDm = new DynamicMethod(
            "ModCompat_LuminanceParticleExpired",
            typeof(bool),
            new[] { typeof(TParticle) },
            typeof(TParticle),
            skipVisibility: true);
        ILGenerator eil = expiredDm.GetILGenerator();
        eil.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        eil.Emit(System.Reflection.Emit.OpCodes.Ldfld, timeField);
        eil.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        eil.Emit(System.Reflection.Emit.OpCodes.Ldfld, lifetimeField);
        eil.Emit(System.Reflection.Emit.OpCodes.Clt);
        eil.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_0);
        eil.Emit(System.Reflection.Emit.OpCodes.Ceq);
        eil.Emit(System.Reflection.Emit.OpCodes.Ret);
        var isExpired = (Func<TParticle, bool>)expiredDm.CreateDelegate(typeof(Func<TParticle, bool>));

        var getManuallyDrawn = (Func<TParticle, bool>)Delegate.CreateDelegate(typeof(Func<TParticle, bool>), getManuallyDrawnMethod);
        var removeFromDrawList = (Action<TParticle>)Delegate.CreateDelegate(typeof(Action<TParticle>), removeFromDrawListMethod);

        hooks.Add(new Hook(postUpdateDusts, (InstanceVoidHook)((orig, self) =>
        {
            int count = activeParticles.Count;
            if (count == 0)
            {
                return;
            }

            // Snapshot count matches vanilla FastParallel.For(0, count, ...) semantics even if Update() spawns particles.
            for (int i = 0; i < count; i++)
            {
                stepParticle(activeParticles[i]);
            }

            int total = activeParticles.Count;
            int write = 0;
            bool anyNonManualExpired = false;
            for (int i = 0; i < total; i++)
            {
                TParticle p = activeParticles[i];
                if (isExpired(p))
                {
                    if (getManuallyDrawn(p))
                    {
                        removeFromDrawList(p);
                    }
                    else
                    {
                        anyNonManualExpired = true;
                    }
                }
                else
                {
                    if (write != i)
                    {
                        activeParticles[write] = p;
                    }
                    write++;
                }
            }

            if (write < total)
            {
                activeParticles.RemoveRange(write, total - write);
            }

            if (anyNonManualExpired)
            {
                foreach (List<TParticle> drawList in drawCollections.Values)
                {
                    int dCount = drawList.Count;
                    if (dCount == 0)
                    {
                        continue;
                    }

                    int dWrite = 0;
                    for (int i = 0; i < dCount; i++)
                    {
                        TParticle p = drawList[i];
                        if (!isExpired(p))
                        {
                            if (dWrite != i)
                            {
                                drawList[dWrite] = p;
                            }
                            dWrite++;
                        }
                    }

                    if (dWrite < dCount)
                    {
                        drawList.RemoveRange(dWrite, dCount - dWrite);
                    }
                }
            }
        }), order));
    }
}
