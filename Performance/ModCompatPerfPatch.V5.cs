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
    private delegate void DoGSkyDrawOrig(object self, SpriteBatch spriteBatch, float minDepth, float maxDepth);
    private delegate void DoGSkyDrawHook(DoGSkyDrawOrig orig, object self, SpriteBatch spriteBatch, float minDepth, float maxDepth);
    private delegate bool SolynDrawOrig(object self);
    private delegate bool SolynDrawHook(SolynDrawOrig orig, object self);
    private delegate void CatalystDrawProjOrig(On_Main.orig_DrawProjectiles orig, Main self);
    private delegate void CatalystDrawProjHook(CatalystDrawProjOrig origHook, On_Main.orig_DrawProjectiles origVanilla, Main self);
    private delegate bool GlobalNpcPreDrawOrig(GlobalNPC self, NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor);
    private delegate bool GlobalNpcPreDrawHook(GlobalNpcPreDrawOrig orig, GlobalNPC self, NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor);

    // V5.1: HighFPSSupport InterpolationHooks.UpdateHook/DrawHook MotionInterpolation guard
    private static Func<bool>? _hfsMotionInterpolation;

    // V5.2: CalamityMod.Skies.DoGSky.Draw depth-range flush elimination
    private static Func<object?>? _dogGetClientConfig;
    private static Func<object, bool>? _dogGetFancyBg;
    private static Func<bool>? _dogGetBossRushActive;
    private static Func<Matrix>? _dogGetBgMatrix;
    private static Action<object, SpriteBatch>? _dogDrawWinds;
    private static Action<object, SpriteBatch>? _dogDrawFog;
    private static Action<object, SpriteBatch>? _dogDrawRiftAura;
    private static Action<object, SpriteBatch>? _dogDrawCracks;
    private static Action<object, SpriteBatch>? _dogDrawDistortionRift;

    // V5.3: NoxusBoss.SolynWorldDialogueManager empty SpriteBatch flush skip
    private static IList? _solynDialogueInstances;

    // V5.4: CatalystMod.CatalystDetours.Main_DrawProjectiles empty SpriteBatch flush skip
    private static int _catalystOrbitingRocksType = -1;
    private static Func<object?>? _catalystGetLegacyNebulaMgr;
    private static Func<Texture2D?>? _catalystGetTargetProj;
    private static Func<object, Texture2D?>? _catalystGetTmpTarget;

    // V6.5: CalamityGlobalNPC.PreDraw off-screen & zero-buff worm-segment fast skip
    private static Func<object, int>? _calNpcGetCaneInsanity;
    private static Func<object, bool>? _calNpcGetVulnHex;
    private static Func<object, bool>? _calNpcGetTrueVulnHex;
    private static Func<object, float>? _calNpcGetManaBurn;

    private static void InstallV5FastPaths(List<IDisposable> hooks, DetourConfig order)
    {
        TryInstallHighFpsInterpGuard(hooks, order);
        TryInstallDoGSkyDepthFlushSkip(hooks, order);
        TryInstallSolynDialogueIdleSkip(hooks, order);
        TryInstallCatalystDrawProjectilesIdleSkip(hooks, order);
        TryInstallCalamityGlobalNpcPreDrawFastSkip(hooks, order);
    }

    private static void ResetV5State()
    {
        _hfsMotionInterpolation = null;

        _dogGetClientConfig = null;
        _dogGetFancyBg = null;
        _dogGetBossRushActive = null;
        _dogGetBgMatrix = null;
        _dogDrawWinds = null;
        _dogDrawFog = null;
        _dogDrawRiftAura = null;
        _dogDrawCracks = null;
        _dogDrawDistortionRift = null;

        _solynDialogueInstances = null;

        _catalystOrbitingRocksType = -1;
        _catalystGetLegacyNebulaMgr = null;
        _catalystGetTargetProj = null;
        _catalystGetTmpTarget = null;

        _calNpcGetCaneInsanity = null;
        _calNpcGetVulnHex = null;
        _calNpcGetTrueVulnHex = null;
        _calNpcGetManaBurn = null;
    }

    // ---- V5.1: HighFPSSupport InterpolationHooks.UpdateHook/DrawHook guard ------------------

    private static void TryInstallHighFpsInterpGuard(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("HighFPSSupport", out Mod? hfs) || hfs?.Code is null)
            {
                return;
            }

            Type? cfgType = hfs.Code.GetType("HighFPSSupport.Config");
            Type? hooksType = hfs.Code.GetType("HighFPSSupport.Interpolation.InterpolationHooks");
            MethodInfo? motionGetter = cfgType?.GetMethod("get_MotionInterpolation", AnyMember, null, Type.EmptyTypes, null);
            Type? updateHookType = hooksType?.GetNestedType("UpdateHook", AnyMember);
            Type? drawHookType = hooksType?.GetNestedType("DrawHook", AnyMember);

            if (motionGetter is null || !motionGetter.IsStatic || updateHookType is null)
            {
                return;
            }

            MethodInfo? updPre = updateHookType.GetMethod("ExecutePreAction", AnyMember, null, Type.EmptyTypes, null);
            MethodInfo? updPost = updateHookType.GetMethod("ExecutePostAction", AnyMember, null, Type.EmptyTypes, null);
            if (updPre is null || updPost is null)
            {
                return;
            }

            _hfsMotionInterpolation = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), motionGetter);

            var group = new List<IDisposable>(4)
            {
                new Hook(updPre, (InstanceVoidHook)OnHighFpsInterpExecute, order),
                new Hook(updPost, (InstanceVoidHook)OnHighFpsInterpExecute, order),
            };

            MethodInfo? drawPre = drawHookType?.GetMethod("ExecutePreAction", AnyMember, null, Type.EmptyTypes, null);
            MethodInfo? drawPost = drawHookType?.GetMethod("ExecutePostAction", AnyMember, null, Type.EmptyTypes, null);
            if (drawPre is not null && drawPost is not null)
            {
                group.Add(new Hook(drawPre, (InstanceVoidHook)OnHighFpsInterpExecute, order));
                group.Add(new Hook(drawPost, (InstanceVoidHook)OnHighFpsInterpExecute, order));
            }

            hooks.AddRange(group);
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: HighFPSSupport InterpolationHooks MotionInterpolation guard enabled ({group.Count} hooks).");
        }
        catch (Exception ex)
        {
            _hfsMotionInterpolation = null;
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped HighFPSSupport InterpolationHooks guard ({ex.Message}).");
        }
    }

    private static void OnHighFpsInterpExecute(InstanceVoidOrig orig, object self)
    {
        if (_hfsMotionInterpolation is not null && !_hfsMotionInterpolation())
        {
            return;
        }

        orig(self);
    }

    // ---- V5.2: CalamityMod.Skies.DoGSky.Draw depth-range flush elimination ------------------

    private static void TryInstallDoGSkyDepthFlushSkip(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CalamityMod", out Mod? calamity) || calamity?.Code is null)
            {
                return;
            }

            Type? skyType = calamity.Code.GetType("CalamityMod.Skies.DoGSky");
            Type? cfgType = calamity.Code.GetType("CalamityMod.CalamityClientConfig");
            Type? bossRushType = calamity.Code.GetType("CalamityMod.Events.BossRushEvent");
            Type? calUtilsType = calamity.Code.GetType("CalamityMod.CalamityUtils");
            if (skyType is null || cfgType is null || bossRushType is null || calUtilsType is null)
            {
                return;
            }

            MethodInfo? drawMethod = skyType.GetMethod("Draw", AnyMember, null, new[] { typeof(SpriteBatch), typeof(float), typeof(float) }, null);
            Func<object?>? getCfg = CreateStaticMemberGetter<object?>(cfgType, "Instance");
            Func<object, bool>? getFancy = CreateInstanceBoolMemberGetter(cfgType, "FancyBackgroundVisuals");
            Func<bool>? getBossRush = CreateStaticBoolMemberGetter(bossRushType, "BossRushActive");
            MethodInfo? bgMatrixGetter = calUtilsType.GetMethod("get_BackgroundMatrix", AnyMember, null, Type.EmptyTypes, null);

            Action<object, SpriteBatch>? drawWinds = CreateInstanceSpriteBatchCall(skyType, "DrawDistortionWinds");
            Action<object, SpriteBatch>? drawFog = CreateInstanceSpriteBatchCall(skyType, "DrawRollingBackgroundFog");
            Action<object, SpriteBatch>? drawAura = CreateInstanceSpriteBatchCall(skyType, "DrawRiftAura");
            Action<object, SpriteBatch>? drawCracks = CreateInstanceSpriteBatchCall(skyType, "DrawRealityCracks");
            Action<object, SpriteBatch>? drawRift = CreateInstanceSpriteBatchCall(skyType, "DrawDistortionRift");

            if (drawMethod is null || getCfg is null || getFancy is null || getBossRush is null ||
                bgMatrixGetter is null || !bgMatrixGetter.IsStatic || bgMatrixGetter.ReturnType != typeof(Matrix) ||
                drawWinds is null || drawFog is null || drawAura is null || drawCracks is null || drawRift is null)
            {
                return;
            }

            _dogGetClientConfig = getCfg;
            _dogGetFancyBg = getFancy;
            _dogGetBossRushActive = getBossRush;
            _dogGetBgMatrix = (Func<Matrix>)Delegate.CreateDelegate(typeof(Func<Matrix>), bgMatrixGetter);
            _dogDrawWinds = drawWinds;
            _dogDrawFog = drawFog;
            _dogDrawRiftAura = drawAura;
            _dogDrawCracks = drawCracks;
            _dogDrawDistortionRift = drawRift;

            hooks.Add(new Hook(drawMethod, (DoGSkyDrawHook)OnDoGSkyDraw, order));
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: CalamityMod.DoGSky.Draw depth-range flush skip enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityMod.DoGSky.Draw ({ex.Message}).");
        }
    }

    private static void OnDoGSkyDraw(DoGSkyDrawOrig orig, object self, SpriteBatch spriteBatch, float minDepth, float maxDepth)
    {
        if (Main.gameMenu || _dogGetBossRushActive is null || _dogGetBossRushActive())
        {
            return;
        }

        object? cfg = _dogGetClientConfig?.Invoke();
        if (cfg is null || _dogGetFancyBg is null || !_dogGetFancyBg(cfg))
        {
            return;
        }

        bool drawWinds = minDepth >= float.MinValue && maxDepth <= 5f;
        bool drawFog = minDepth >= 3f && maxDepth <= 10f;
        bool drawRift = minDepth >= 6f && maxDepth <= float.MaxValue;
        if (!drawWinds && !drawFog && !drawRift)
        {
            return;
        }

        Matrix bgMatrix = _dogGetBgMatrix!();
        spriteBatch.End();

        if (drawWinds || drawFog)
        {
            spriteBatch.Begin(SpriteSortMode.Immediate, BlendState.AlphaBlend, SamplerState.PointWrap, DepthStencilState.None, Main.Rasterizer, null, bgMatrix);
            if (drawWinds)
            {
                _dogDrawWinds!(self, spriteBatch);
            }

            if (drawFog)
            {
                _dogDrawFog!(self, spriteBatch);
            }

            spriteBatch.End();
        }

        if (drawRift)
        {
            spriteBatch.Begin(SpriteSortMode.Immediate, BlendState.Additive, SamplerState.PointWrap, DepthStencilState.None, Main.Rasterizer, null, bgMatrix);
            _dogDrawRiftAura!(self, spriteBatch);
            _dogDrawCracks!(self, spriteBatch);
            spriteBatch.End();

            spriteBatch.Begin(SpriteSortMode.Immediate, BlendState.AlphaBlend, Main.DefaultSamplerState, DepthStencilState.None, Main.Rasterizer, null, bgMatrix);
            _dogDrawDistortionRift!(self, spriteBatch);
            spriteBatch.End();
        }

        spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Main.DefaultSamplerState, DepthStencilState.None, Main.Rasterizer, null, bgMatrix);
    }

    // ---- V5.3: NoxusBoss.SolynWorldDialogueManager empty SpriteBatch flush skip -------------

    private static void TryInstallSolynDialogueIdleSkip(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("NoxusBoss", out Mod? noxus) || noxus?.Code is null)
            {
                return;
            }

            Type? mgrType = noxus.Code.GetType("NoxusBoss.Content.NPCs.Bosses.Avatar.SpecificEffectManagers.SolynDialogue.SolynWorldDialogueManager");
            FieldInfo? listField = mgrType?.GetField("DialogueInstances", AnyMember);
            if (mgrType is null || listField is null || !listField.IsStatic || listField.GetValue(null) is not IList instances)
            {
                return;
            }

            Type? closureType = mgrType.GetNestedType("<>c", BindingFlags.NonPublic);
            MethodInfo? drawLambda = null;
            if (closureType is not null)
            {
                foreach (MethodInfo m in closureType.GetMethods(AnyMember))
                {
                    if (m.Name.Contains("ModifyInterfaceLayers", StringComparison.Ordinal) &&
                        m.ReturnType == typeof(bool) &&
                        m.GetParameters().Length == 0)
                    {
                        drawLambda = m;
                        break;
                    }
                }
            }

            if (drawLambda is null)
            {
                return;
            }

            _solynDialogueInstances = instances;
            hooks.Add(new Hook(drawLambda, (SolynDrawHook)OnSolynWorldDialogueDraw, order));
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: NoxusBoss.SolynWorldDialogueManager empty SpriteBatch skip enabled.");
        }
        catch (Exception ex)
        {
            _solynDialogueInstances = null;
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped NoxusBoss.SolynWorldDialogueManager ({ex.Message}).");
        }
    }

    private static bool OnSolynWorldDialogueDraw(SolynDrawOrig orig, object self)
    {
        IList? instances = _solynDialogueInstances;
        if (instances is not null && instances.Count == 0)
        {
            return true;
        }

        return orig(self);
    }

    // ---- V5.4: CatalystMod.CatalystDetours.Main_DrawProjectiles idle flush skip -------------

    private static void TryInstallCatalystDrawProjectilesIdleSkip(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CatalystMod", out Mod? catalyst) || catalyst?.Code is null)
            {
                return;
            }

            // Requires Wave 2.5 NebulaManager getters so we know with certainty when nebula layer is empty.
            if (_catalystGetNebulaLayer is null)
            {
                return;
            }

            Type? detoursType = catalyst.Code.GetType("CatalystMod.CatalystDetours");
            Type? modType = catalyst.Code.GetType("CatalystMod.CatalystMod");
            Type? nebulaMgrType = catalyst.Code.GetType("CatalystMod.Graphics.NebulaManager");
            if (detoursType is null || modType is null || nebulaMgrType is null)
            {
                return;
            }

            if (!catalyst.TryFind<ModProjectile>("IntergelacticMinionOrbitingRocks", out ModProjectile? rocks) || rocks is null)
            {
                return;
            }

            MethodInfo? drawProj = detoursType.GetMethod(
                "Main_DrawProjectiles",
                AnyMember,
                null,
                new[] { typeof(On_Main.orig_DrawProjectiles), typeof(Main) },
                null);
            Func<object?>? getMgr = CreateStaticMemberGetter<object?>(modType, "LegacyNebulaEffectsManager");
            Func<Texture2D?>? getTargetProj = CreateStaticMemberGetter<Texture2D?>(detoursType, "TargetProj");
            Func<object, Texture2D?>? getTmpTarget = CreateInstancePropertyOrFieldGetter<Texture2D?>(nebulaMgrType, "TmpTarget");

            if (drawProj is null || !drawProj.IsStatic || getMgr is null || getTargetProj is null || getTmpTarget is null)
            {
                return;
            }

            _catalystOrbitingRocksType = rocks.Type;
            _catalystGetLegacyNebulaMgr = getMgr;
            _catalystGetTargetProj = getTargetProj;
            _catalystGetTmpTarget = getTmpTarget;

            hooks.Add(new Hook(drawProj, (CatalystDrawProjHook)OnCatalystMainDrawProjectiles, order));
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: CatalystMod.CatalystDetours.Main_DrawProjectiles idle flush skip enabled (rocksType={_catalystOrbitingRocksType}).");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CatalystMod.Main_DrawProjectiles ({ex.Message}).");
        }
    }

    private static void OnCatalystMainDrawProjectiles(CatalystDrawProjOrig origHook, On_Main.orig_DrawProjectiles origVanilla, Main self)
    {
        if (HasActiveOrbitingRocks())
        {
            origHook(origVanilla, self);
            return;
        }

        object? mgr = _catalystGetLegacyNebulaMgr?.Invoke();
        Texture2D? targetProj = _catalystGetTargetProj?.Invoke();
        Texture2D? tmpTarget = mgr is not null ? _catalystGetTmpTarget?.Invoke(mgr) : null;
        if (mgr is null ||
            targetProj is null ||
            tmpTarget is null ||
            tmpTarget.Width != targetProj.Width ||
            tmpTarget.Height != targetProj.Height ||
            HasCatalystNebulaContent(mgr))
        {
            origHook(origVanilla, self);
            return;
        }

        origVanilla(self);
    }

    private static bool HasActiveOrbitingRocks()
    {
        int rocksType = _catalystOrbitingRocksType;
        if (rocksType < 0)
        {
            return true;
        }

        Projectile[]? projs = Main.projectile;
        if (projs is null)
        {
            return false;
        }

        int limit = Math.Min(Main.maxProjectiles, projs.Length);
        for (int i = 0; i < limit; i++)
        {
            Projectile? p = projs[i];
            if (p is not null && p.active && p.type == rocksType)
            {
                return true;
            }
        }

        return false;
    }

    // ---- V6.5: CalamityGlobalNPC.PreDraw zero-buff worm-segment & off-screen skip -----------

    private static void TryInstallCalamityGlobalNpcPreDrawFastSkip(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CalamityMod", out Mod? calamity) || calamity?.Code is null)
            {
                return;
            }

            Type? globalNpcType = calamity.Code.GetType("CalamityMod.NPCs.CalamityGlobalNPC");
            if (globalNpcType is null)
            {
                return;
            }

            MethodInfo? preDraw = globalNpcType.GetMethod(
                "PreDraw",
                AnyMember,
                null,
                new[] { typeof(NPC), typeof(SpriteBatch), typeof(Vector2), typeof(Color) },
                null);
            Func<object, int>? getCane = CreateInstanceIntMemberGetter(globalNpcType, "caneInsanityTimer");
            Func<object, bool>? getVuln = CreateInstanceBoolMemberGetter(globalNpcType, "vulnerabilityHex");
            Func<object, bool>? getTrueVuln = CreateInstanceBoolMemberGetter(globalNpcType, "trueVulnerabilityHex");
            Func<object, float>? getManaBurn = CreateInstanceFloatMemberGetter(globalNpcType, "manaBurn");

            if (preDraw is null || getCane is null || getVuln is null || getTrueVuln is null || getManaBurn is null)
            {
                return;
            }

            _calNpcGetCaneInsanity = getCane;
            _calNpcGetVulnHex = getVuln;
            _calNpcGetTrueVulnHex = getTrueVuln;
            _calNpcGetManaBurn = getManaBurn;

            hooks.Add(new Hook(preDraw, (GlobalNpcPreDrawHook)OnCalamityGlobalNpcPreDrawSkip, order));
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: CalamityGlobalNPC.PreDraw zero-buff worm-segment & off-screen skip enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityGlobalNPC.PreDraw skip ({ex.Message}).");
        }
    }

    private static bool OnCalamityGlobalNpcPreDrawSkip(
        GlobalNpcPreDrawOrig orig,
        GlobalNPC self,
        NPC npc,
        SpriteBatch spriteBatch,
        Vector2 screenPos,
        Color drawColor)
    {
        if (npc is not null &&
            !npc.IsABestiaryIconDummy &&
            !Main.zenithWorld &&
            _calNpcGetCaneInsanity is not null &&
            _calNpcGetVulnHex is not null &&
            _calNpcGetTrueVulnHex is not null &&
            _calNpcGetManaBurn is not null &&
            _calNpcGetCaneInsanity(self) <= 0 &&
            !_calNpcGetVulnHex(self) &&
            !_calNpcGetTrueVulnHex(self) &&
            _calNpcGetManaBurn(self) <= 0f)
        {
            // Skip debuff-icon scans on off-screen NPCs and on zero-buff worm body/tail segments (e.g. 99 DoG segments).
            float padX = (npc.width * 0.5f) + 96f;
            float padY = (npc.height * 0.5f) + 128f;
            Vector2 center = npc.Center;
            bool offScreen =
                center.X + padX < screenPos.X ||
                center.X - padX > screenPos.X + Main.screenWidth ||
                center.Y + padY < screenPos.Y ||
                center.Y - padY > screenPos.Y + Main.screenHeight;

            if (offScreen)
            {
                return true;
            }

            if (npc.realLife >= 0 && npc.realLife != npc.whoAmI &&
                npc.buffTime is { Length: > 0 } && npc.buffTime[0] <= 0)
            {
                return true;
            }
        }

        return orig(self, npc!, spriteBatch, screenPos, drawColor);
    }

    private static Func<object, int>? CreateInstanceIntMemberGetter(Type ownerType, string memberName)
    {
        FieldInfo? field = ownerType.GetField(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (field is not null && field.FieldType == typeof(int))
        {
            var dm = new DynamicMethod($"ModCompatV5_IIntF_{ownerType.Name}_{memberName}", typeof(int), new[] { typeof(object) }, ownerType, skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, ownerType);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<object, int>)dm.CreateDelegate(typeof(Func<object, int>));
        }

        return null;
    }

    private static Func<object, float>? CreateInstanceFloatMemberGetter(Type ownerType, string memberName)
    {
        FieldInfo? field = ownerType.GetField(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (field is not null && field.FieldType == typeof(float))
        {
            var dm = new DynamicMethod($"ModCompatV5_IFloatF_{ownerType.Name}_{memberName}", typeof(float), new[] { typeof(object) }, ownerType, skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, ownerType);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<object, float>)dm.CreateDelegate(typeof(Func<object, float>));
        }

        return null;
    }

    // ---- Shared DynamicMethod helpers for V5 ------------------------------------------------

    private static Action<object, SpriteBatch>? CreateInstanceSpriteBatchCall(Type ownerType, string methodName)
    {
        MethodInfo? method = ownerType.GetMethod(methodName, AnyMember, null, new[] { typeof(SpriteBatch) }, null);
        if (method is null || method.IsStatic || method.ReturnType != typeof(void))
        {
            return null;
        }

        var dm = new DynamicMethod(
            $"ModCompatV5_{ownerType.Name}_{methodName}",
            typeof(void),
            new[] { typeof(object), typeof(SpriteBatch) },
            ownerType,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, ownerType);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(method.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, method);
        il.Emit(OpCodes.Ret);
        return (Action<object, SpriteBatch>)dm.CreateDelegate(typeof(Action<object, SpriteBatch>));
    }

    private static Func<TResult>? CreateStaticMemberGetter<TResult>(Type ownerType, string memberName)
    {
        FieldInfo? field = ownerType.GetField(memberName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (field is not null && typeof(TResult).IsAssignableFrom(field.FieldType))
        {
            var dm = new DynamicMethod($"ModCompatV5_SGetF_{ownerType.Name}_{memberName}", typeof(TResult), Type.EmptyTypes, ownerType, skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<TResult>)dm.CreateDelegate(typeof(Func<TResult>));
        }

        PropertyInfo? prop = ownerType.GetProperty(memberName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        MethodInfo? getter = prop?.GetGetMethod(nonPublic: true);
        if (getter is not null && typeof(TResult).IsAssignableFrom(getter.ReturnType))
        {
            var dm = new DynamicMethod($"ModCompatV5_SGetP_{ownerType.Name}_{memberName}", typeof(TResult), Type.EmptyTypes, ownerType, skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Call, getter);
            il.Emit(OpCodes.Ret);
            return (Func<TResult>)dm.CreateDelegate(typeof(Func<TResult>));
        }

        return null;
    }

    private static Func<bool>? CreateStaticBoolMemberGetter(Type ownerType, string memberName)
    {
        FieldInfo? field = ownerType.GetField(memberName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (field is not null && field.FieldType == typeof(bool))
        {
            var dm = new DynamicMethod($"ModCompatV5_SBoolF_{ownerType.Name}_{memberName}", typeof(bool), Type.EmptyTypes, ownerType, skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<bool>)dm.CreateDelegate(typeof(Func<bool>));
        }

        PropertyInfo? prop = ownerType.GetProperty(memberName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        MethodInfo? getter = prop?.GetGetMethod(nonPublic: true);
        if (getter is not null && getter.ReturnType == typeof(bool))
        {
            return (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), getter);
        }

        return null;
    }

    private static Func<object, bool>? CreateInstanceBoolMemberGetter(Type ownerType, string memberName)
    {
        FieldInfo? field = ownerType.GetField(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (field is not null && field.FieldType == typeof(bool))
        {
            var dm = new DynamicMethod($"ModCompatV5_IBoolF_{ownerType.Name}_{memberName}", typeof(bool), new[] { typeof(object) }, ownerType, skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, ownerType);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<object, bool>)dm.CreateDelegate(typeof(Func<object, bool>));
        }

        PropertyInfo? prop = ownerType.GetProperty(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        MethodInfo? getter = prop?.GetGetMethod(nonPublic: true);
        if (getter is not null && getter.ReturnType == typeof(bool))
        {
            var dm = new DynamicMethod($"ModCompatV5_IBoolP_{ownerType.Name}_{memberName}", typeof(bool), new[] { typeof(object) }, ownerType, skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, ownerType);
            il.Emit(getter.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, getter);
            il.Emit(OpCodes.Ret);
            return (Func<object, bool>)dm.CreateDelegate(typeof(Func<object, bool>));
        }

        return null;
    }

    private static Func<object, TResult>? CreateInstancePropertyOrFieldGetter<TResult>(Type ownerType, string memberName)
    {
        FieldInfo? field = ownerType.GetField(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (field is not null && typeof(TResult).IsAssignableFrom(field.FieldType))
        {
            var dm = new DynamicMethod($"ModCompatV5_IGetF_{ownerType.Name}_{memberName}", typeof(TResult), new[] { typeof(object) }, ownerType, skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, ownerType);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<object, TResult>)dm.CreateDelegate(typeof(Func<object, TResult>));
        }

        PropertyInfo? prop = ownerType.GetProperty(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        MethodInfo? getter = prop?.GetGetMethod(nonPublic: true);
        if (getter is not null && typeof(TResult).IsAssignableFrom(getter.ReturnType))
        {
            var dm = new DynamicMethod($"ModCompatV5_IGetP_{ownerType.Name}_{memberName}", typeof(TResult), new[] { typeof(object) }, ownerType, skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, ownerType);
            il.Emit(getter.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, getter);
            il.Emit(OpCodes.Ret);
            return (Func<object, TResult>)dm.CreateDelegate(typeof(Func<object, TResult>));
        }

        return null;
    }
}
