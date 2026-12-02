using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

internal static partial class ModCompatPerfPatch
{
    private delegate bool SceneEffectActiveOrig(ModSceneEffect self, Player player);
    private delegate bool SceneEffectActiveHook(SceneEffectActiveOrig orig, ModSceneEffect self, Player player);
    private delegate void UpdateUiOrig(ModSystem self, GameTime gameTime);
    private delegate void UpdateUiHook(UpdateUiOrig orig, ModSystem self, GameTime gameTime);
    private delegate void ModSystemVoidOrig(ModSystem self);
    private delegate void ModSystemVoidHook(ModSystemVoidOrig orig, ModSystem self);

    // C.2: CalamityGlobalNPC.ResetEffects
    private static uint _calamityLastBossResetTick = uint.MaxValue;

    // C.5: InfernumModeMusic.ExoMechMusicHandler
    private static int _draedonNpcType = -1;
    private static Func<bool>? _exoSkyActive;
    private static Func<bool>? _exoBossRushActive;
    private static Func<int, bool>? _exoCanPlayMusic;
    private static bool _exoHasInfernum;
    private static Func<float>? _exoDraedonThemeTimer;
    private static Func<object?>? _exoMusicConfigInstance;
    private static Func<object, bool>? _exoConfigCatastrophic;
    private static Func<object, bool>? _exoConfigZenith;
    private static Func<object, bool>? _exoConfigTheirFabricator;

    // C.6: InfernumMode.TileLightingSystem
    private static int _lumenylCrystalsTileType = -1;

    // C.7: InfernumMode.TipsManager
    private static Func<NPC?>? _getInfernumCurrentlyFoughtBoss;
    private static int _tipsLastBossWhoAmI = -2;
    private static int _tipsLastBossType = -2;

    // C.11: CalamityGlobalNPC.PreDraw reused debuff list
    private static readonly List<Texture2D> ReusableCalamityDebuffList = new(16);

    // C.12: CalamityMod.WorldMiscUpdateSystem.HandleTileGrowth
    private static Func<bool>? _calamityAreThereAnyDamnBosses;

    // Wave 3.12c: CalamityGlobalNPC.UpdateLifeRegen zero-alloc water debuff check
    private static Func<object?[]?>? _getCalamityDebuffDataset;
    private static Func<object, float>? _getDebuffWaterScaling;

    private static void InstallSystemFastPaths(List<IDisposable> hooks, DetourConfig order)
    {
        TryInstallCalamityGlobalNpcResetEffectsGuard(hooks, order);
        TryInstallExoMechMusicHandlerFastPath(hooks, order);
        TryInstallInfernumTileLightingFastPath(hooks, order);
        TryInstallInfernumTipsManagerFastPath(hooks, order);
        TryInstallCalamityGlobalNpcPreDrawAndPreAiFastPaths(hooks, order);
        TryInstallCalamityUpdateLifeRegenFastPath(hooks, order);
        TryInstallCalamityWorldMiscTileGrowthThrottle(hooks, order);
    }

    private static void ResetSystemState()
    {
        _calamityLastBossResetTick = uint.MaxValue;

        _draedonNpcType = -1;
        _exoSkyActive = null;
        _exoBossRushActive = null;
        _exoCanPlayMusic = null;
        _exoHasInfernum = false;
        _exoDraedonThemeTimer = null;
        _exoMusicConfigInstance = null;
        _exoConfigCatastrophic = null;
        _exoConfigZenith = null;
        _exoConfigTheirFabricator = null;

        _lumenylCrystalsTileType = -1;

        _getInfernumCurrentlyFoughtBoss = null;
        _tipsLastBossWhoAmI = -2;
        _tipsLastBossType = -2;

        ReusableCalamityDebuffList.Clear();
        _calamityAreThereAnyDamnBosses = null;
        _getCalamityDebuffDataset = null;
        _getDebuffWaterScaling = null;
    }

    // ---- C.2: CalamityMod.NPCs.CalamityGlobalNPC.ResetEffects -----------------------------

    private static void TryInstallCalamityGlobalNpcResetEffectsGuard(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CalamityMod", out Mod? calamity) || calamity?.Code is null)
            {
                return;
            }

            Type? globalNpcType = calamity.Code.GetType("CalamityMod.NPCs.CalamityGlobalNPC");
            MethodInfo? resetEffects = globalNpcType?.GetMethod("ResetEffects", AnyMember, null, new[] { typeof(NPC) }, null);
            if (globalNpcType is null || resetEffects is null)
            {
                return;
            }

            MethodInfo shouldRunMethod = typeof(ModCompatPerfPatch).GetMethod(
                nameof(ShouldRunCalamityStaticBossReset),
                BindingFlags.Static | BindingFlags.NonPublic)!;

            ILHook ilHook = new(resetEffects, ctx =>
            {
                var cursor = new ILCursor(ctx);
                if (!cursor.TryGotoNext(
                        MoveType.Before,
                        i => i.OpCode == OpCodes.Ldsfld &&
                            i.Operand is FieldReference f &&
                            f.Name == "bobbitWormBottom" &&
                            f.DeclaringType.FullName == "CalamityMod.NPCs.CalamityGlobalNPC"))
                {
                    throw new InvalidOperationException("bobbitWormBottom loop not found");
                }

                if (!cursor.TryGotoNext(
                        MoveType.Before,
                        i => i.MatchLdarg(0),
                        i => i.MatchLdcI4(0),
                        i => i.OpCode == OpCodes.Stfld &&
                            i.Operand is FieldReference f &&
                            f.Name == "CurrentlyEnraged" &&
                            f.DeclaringType.FullName == "CalamityMod.NPCs.CalamityGlobalNPC"))
                {
                    throw new InvalidOperationException("CurrentlyEnraged assignment not found");
                }

                ILLabel skipStaticResets = cursor.DefineLabel();
                cursor.MarkLabel(skipStaticResets);

                cursor.Index = 0;
                cursor.Emit(OpCodes.Call, shouldRunMethod);
                cursor.Emit(OpCodes.Brfalse, skipStaticResets);
            }, order);

            hooks.Add(ilHook);
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: CalamityMod.CalamityGlobalNPC.ResetEffects once-per-tick static boss reset guard enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityMod.CalamityGlobalNPC.ResetEffects ({ex.Message}).");
        }
    }

    private static bool ShouldRunCalamityStaticBossReset()
    {
        uint tick = Main.GameUpdateCount;
        if (_calamityLastBossResetTick == tick)
        {
            return false;
        }

        _calamityLastBossResetTick = tick;
        return true;
    }

    // ---- C.5: InfernumModeMusic.MusicOverrides.ExoMechMusicHandler.IsSceneEffectActive -----

    private static void TryInstallExoMechMusicHandlerFastPath(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("InfernumModeMusic", out Mod? infernumMusic) || infernumMusic?.Code is null ||
                !ModLoader.TryGetMod("CalamityMod", out Mod? calamity) || calamity?.Code is null)
            {
                return;
            }

            if (!calamity.TryFind<ModNPC>("Draedon", out ModNPC? draedon) || draedon is null)
            {
                return;
            }

            Type? handlerType = infernumMusic.Code.GetType("InfernumModeMusic.MusicOverrides.ExoMechMusicHandler");
            Type? modType = infernumMusic.Code.GetType("InfernumModeMusic.InfernumModeMusic");
            Type? configType = infernumMusic.Code.GetType("InfernumModeMusic.InfernumMusicConfig");
            Type? skyType = calamity.Code.GetType("CalamityMod.Skies.ExoMechsSky");
            Type? bossRushType = calamity.Code.GetType("CalamityMod.Events.BossRushEvent");

            MethodInfo? isActive = handlerType?.GetMethod("IsSceneEffectActive", AnyMember, null, new[] { typeof(Player) }, null);
            MethodInfo? canPlayMusic = modType?.GetMethod("CanPlayMusic", AnyMember, null, new[] { typeof(int) }, null);
            Func<bool>? skyActive = CreateStaticPropertyGetter<bool>(skyType?.GetProperty("CanSkyBeActive", AnyMember));
            FieldInfo? bossRushField = bossRushType?.GetField("BossRushActive", AnyMember);
            Func<bool>? bossRushActive = bossRushField is not null ? CreateStaticFieldGetter<bool>(bossRushField) : null;
            Func<object?>? cfgInstance = CreateStaticPropertyGetter<object?>(configType?.GetProperty("Instance", AnyMember));

            if (isActive is null || canPlayMusic is null || !canPlayMusic.IsStatic ||
                skyActive is null || bossRushActive is null || cfgInstance is null || configType is null)
            {
                return;
            }

            Func<object, bool>? cfgCatastrophic = CreateInstancePropertyGetter<bool>(configType, configType.GetProperty("PlayCatastrophicFabrications", AnyMember));
            Func<object, bool>? cfgZenith = CreateInstancePropertyGetter<bool>(configType, configType.GetProperty("PlayZenithFabrications", AnyMember));
            Func<object, bool>? cfgFabricator = CreateInstancePropertyGetter<bool>(configType, configType.GetProperty("PlayTheirFabricator", AnyMember));
            if (cfgCatastrophic is null || cfgZenith is null || cfgFabricator is null)
            {
                return;
            }

            bool hasInfernum = ModLoader.TryGetMod("InfernumMode", out Mod? infernum) && infernum?.Code is not null;
            Func<float>? draedonThemeTimer = hasInfernum
                ? CreateStaticPropertyGetter<float>(infernum!.Code.GetType("InfernumMode.InfernumMode")?.GetProperty("DraedonThemeTimer", AnyMember))
                : null;

            _draedonNpcType = draedon.Type;
            _exoSkyActive = skyActive;
            _exoBossRushActive = bossRushActive;
            _exoCanPlayMusic = (Func<int, bool>)Delegate.CreateDelegate(typeof(Func<int, bool>), canPlayMusic);
            _exoHasInfernum = hasInfernum;
            _exoDraedonThemeTimer = draedonThemeTimer;
            _exoMusicConfigInstance = cfgInstance;
            _exoConfigCatastrophic = cfgCatastrophic;
            _exoConfigZenith = cfgZenith;
            _exoConfigTheirFabricator = cfgFabricator;

            hooks.Add(new Hook(isActive, (SceneEffectActiveHook)OnExoMechIsSceneEffectActive, order));
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: InfernumModeMusic.ExoMechMusicHandler cached fast path enabled (draedonType={_draedonNpcType}).");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped InfernumModeMusic.ExoMechMusicHandler ({ex.Message}).");
        }
    }

    private static bool OnExoMechIsSceneEffectActive(SceneEffectActiveOrig orig, ModSceneEffect self, Player player)
    {
        if (_exoBossRushActive is null || _exoSkyActive is null || _exoCanPlayMusic is null ||
            _exoMusicConfigInstance is null || _exoConfigCatastrophic is null ||
            _exoConfigZenith is null || _exoConfigTheirFabricator is null || _draedonNpcType < 0)
        {
            return orig(self, player);
        }

        if (_exoBossRushActive())
        {
            return false;
        }

        object? config = _exoMusicConfigInstance();
        if (config is null ||
            (!_exoConfigCatastrophic(config) && !_exoConfigZenith(config) && !_exoConfigTheirFabricator(config)))
        {
            return false;
        }

        if (_exoSkyActive())
        {
            return true;
        }

        if (NPC.AnyNPCs(_draedonNpcType))
        {
            return _exoCanPlayMusic(_draedonNpcType);
        }

        // Preserve Infernum's DraedonThemeTimer intro/outro playback while avoiding Infernum.Call when idle.
        if (_exoDraedonThemeTimer is not null)
        {
            return _exoDraedonThemeTimer() > 0f && _exoCanPlayMusic(_draedonNpcType);
        }

        return _exoHasInfernum && _exoCanPlayMusic(_draedonNpcType);
    }

    // ---- C.6: InfernumMode.Core.GlobalInstances.Systems.TileLightingSystem.UpdateUI -------

    private static void TryInstallInfernumTileLightingFastPath(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("InfernumMode", out Mod? infernum) || infernum?.Code is null ||
                !ModLoader.TryGetMod("CalamityMod", out Mod? calamity) || calamity is null)
            {
                return;
            }

            if (!calamity.TryFind<ModTile>("LumenylCrystals", out ModTile? crystals) || crystals is null)
            {
                return;
            }

            Type? sysType = infernum.Code.GetType("InfernumMode.Core.GlobalInstances.Systems.TileLightingSystem");
            MethodInfo? updateUi = sysType?.GetMethod("UpdateUI", AnyMember, null, new[] { typeof(GameTime) }, null);
            if (updateUi is null || updateUi.IsStatic)
            {
                return;
            }

            _lumenylCrystalsTileType = crystals.Type;
            hooks.Add(new Hook(updateUi, (UpdateUiHook)OnInfernumTileLightingUpdateUi, order));
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: InfernumMode.TileLightingSystem.UpdateUI SceneMetrics guard enabled (tileType={_lumenylCrystalsTileType}).");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped InfernumMode.TileLightingSystem ({ex.Message}).");
        }
    }

    private static void OnInfernumTileLightingUpdateUi(UpdateUiOrig orig, ModSystem self, GameTime gameTime)
    {
        if (Main.netMode == 2 || Main.gameMenu ||
            (_lumenylCrystalsTileType >= 0 && Main.SceneMetrics.GetTileCount((ushort)_lumenylCrystalsTileType) == 0))
        {
            return;
        }

        orig(self, gameTime);
    }

    // ---- C.7: InfernumMode.Core.GlobalInstances.Systems.TipsManager.PostUpdateEverything --

    private static void TryInstallInfernumTipsManagerFastPath(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("InfernumMode", out Mod? infernum) || infernum?.Code is null)
            {
                return;
            }

            Type? tipsType = infernum.Code.GetType("InfernumMode.Core.GlobalInstances.Systems.TipsManager");
            Type? utilsType = infernum.Code.GetType("InfernumMode.Utilities");
            MethodInfo? postUpdate = tipsType?.GetMethod("PostUpdateEverything", AnyMember, null, Type.EmptyTypes, null);
            Func<NPC?>? getBoss = CreateStaticPropertyGetter<NPC?>(utilsType?.GetProperty("CurrentlyFoughtBoss", AnyMember));
            if (postUpdate is null || postUpdate.IsStatic || getBoss is null)
            {
                return;
            }

            _getInfernumCurrentlyFoughtBoss = getBoss;
            _tipsLastBossWhoAmI = -2;
            _tipsLastBossType = -2;
            hooks.Add(new Hook(postUpdate, (ModSystemVoidHook)OnInfernumTipsPostUpdate, order));
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: InfernumMode.TipsManager.PostUpdateEverything boss-change/cadence throttle enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped InfernumMode.TipsManager ({ex.Message}).");
        }
    }

    private static void OnInfernumTipsPostUpdate(ModSystemVoidOrig orig, ModSystem self)
    {
        if (Main.LocalPlayer is null || Main.LocalPlayer.dead || _getInfernumCurrentlyFoughtBoss is null)
        {
            orig(self);
            return;
        }

        NPC? boss = _getInfernumCurrentlyFoughtBoss();
        int whoAmI = boss?.whoAmI ?? -1;
        int type = boss?.type ?? -1;
        if (whoAmI != _tipsLastBossWhoAmI || type != _tipsLastBossType || (whoAmI >= 0 && (Main.GameUpdateCount & 15) == 7))
        {
            _tipsLastBossWhoAmI = whoAmI;
            _tipsLastBossType = type;
            orig(self);
        }
    }

    // ---- C.11: Tier 2 CalamityGlobalNPC.PreDraw & PreAI ------------------------------------

    private static void TryInstallCalamityGlobalNpcPreDrawAndPreAiFastPaths(List<IDisposable> hooks, DetourConfig order)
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

            // PreDraw: pool debuff Texture2D list + replace Enumerable.Count with List.get_Count
            MethodInfo? preDraw = globalNpcType.GetMethod(
                "PreDraw",
                AnyMember,
                null,
                new[] { typeof(NPC), typeof(SpriteBatch), typeof(Vector2), typeof(Color) },
                null);
            if (preDraw is not null)
            {
                try
                {
                    FieldInfo? debuffListField = globalNpcType.GetField("moddedDebuffTextureList", AnyMember);
                    MethodInfo? listCountGetter = debuffListField?.FieldType.GetMethod("get_Count", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
                    MethodInfo getReusableListMethod = typeof(ModCompatPerfPatch).GetMethod(
                        nameof(GetReusableCalamityDebuffList),
                        BindingFlags.Static | BindingFlags.NonPublic)!;

                    if (debuffListField is not null && listCountGetter is not null)
                    {
                        ILHook preDrawIl = new(preDraw, ctx =>
                        {
                            var cursor = new ILCursor(ctx);
                            if (!cursor.TryGotoNext(
                                    MoveType.Before,
                                    i => i.OpCode == OpCodes.Newobj &&
                                        i.Operand is MethodReference m &&
                                        m.Name == ".ctor" &&
                                        m.DeclaringType.FullName.Contains("System.Collections.Generic.List`1<") &&
                                        m.DeclaringType.FullName.Contains("Texture2D"),
                                    i => i.OpCode == OpCodes.Stloc_S || i.OpCode == OpCodes.Stloc,
                                    i => i.MatchLdcI4(0)))
                            {
                                throw new InvalidOperationException("debuff Texture2D list ctor not found");
                            }

                            Instruction ctorInstr = cursor.Next!;
                            ctorInstr.OpCode = OpCodes.Call;
                            ctorInstr.Operand = ctx.Import(getReusableListMethod);

                            if (!cursor.TryGotoNext(
                                    MoveType.Before,
                                    i => i.OpCode == OpCodes.Ldsfld &&
                                        i.Operand is FieldReference f &&
                                        f.Name == "moddedDebuffTextureList",
                                    i => i.OpCode == OpCodes.Call &&
                                        i.Operand is MethodReference m &&
                                        m.Name == nameof(Enumerable.Count) &&
                                        m.DeclaringType.FullName == "System.Linq.Enumerable"))
                            {
                                throw new InvalidOperationException("Enumerable.Count(moddedDebuffTextureList) not found");
                            }

                            cursor.Index++;
                            cursor.Next!.OpCode = OpCodes.Callvirt;
                            cursor.Next.Operand = ctx.Import(listCountGetter);
                        }, order);

                        hooks.Add(preDrawIl);
                        Console.WriteLine("[MobilePerfSuite] ModCompatPerf: CalamityGlobalNPC.PreDraw pooled debuff list + O(1) Count enabled.");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityGlobalNPC.PreDraw ({ex.Message}).");
                }
            }

            // PreAI: replace 256-slot dashImmunityTime loop with singleplayer O(1) Main.myPlayer update
            MethodInfo? preAi = globalNpcType.GetMethod("PreAI", AnyMember, null, new[] { typeof(NPC) }, null);
            if (preAi is not null)
            {
                try
                {
                    FieldInfo? dashField = globalNpcType.GetField("dashImmunityTime", AnyMember);
                    MethodInfo tickMethod = typeof(ModCompatPerfPatch).GetMethod(
                        nameof(TickCalamityDashImmunity),
                        BindingFlags.Static | BindingFlags.NonPublic)!;

                    if (dashField is not null)
                    {
                        ILHook preAiIl = new(preAi, ctx =>
                        {
                            var cursor = new ILCursor(ctx);
                            int idxLocal = -1;
                            ILLabel? condLabel = null;
                            ILLabel? bodyLabel = null;
                            if (!cursor.TryGotoNext(
                                    MoveType.Before,
                                    i => i.MatchLdcI4(0),
                                    i => i.MatchStloc(out idxLocal),
                                    i => i.MatchBr(out condLabel),
                                    i => i.MatchLdarg(0),
                                    i => i.OpCode == OpCodes.Ldfld &&
                                        i.Operand is FieldReference f &&
                                        f.Name == "dashImmunityTime"))
                            {
                                throw new InvalidOperationException("dashImmunityTime loop start not found");
                            }

                            int startIndex = cursor.Index;
                            if (!cursor.TryGotoNext(
                                    MoveType.After,
                                    i => i.MatchLdloc(idxLocal),
                                    i => i.MatchLdcI4(256),
                                    i => i.MatchBlt(out bodyLabel)))
                            {
                                throw new InvalidOperationException("dashImmunityTime loop end not found");
                            }

                            int endIndex = cursor.Index;

                            // Overwrite the first instruction (ldc.i4.0) in-place so branches targeting loop start stay valid.
                            cursor.Index = startIndex;
                            cursor.Next!.OpCode = OpCodes.Ldarg_0;
                            cursor.Next.Operand = null;
                            cursor.Index++;
                            cursor.RemoveRange(endIndex - cursor.Index);
                            cursor.Emit(OpCodes.Ldfld, ctx.Import(dashField));
                            cursor.Emit(OpCodes.Call, ctx.Import(tickMethod));
                        }, order);

                        hooks.Add(preAiIl);
                        Console.WriteLine("[MobilePerfSuite] ModCompatPerf: CalamityGlobalNPC.PreAI O(1) singleplayer dashImmunityTime fast path enabled.");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityGlobalNPC.PreAI ({ex.Message}).");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityGlobalNPC PreDraw/PreAI ({ex.Message}).");
        }
    }

    private static List<Texture2D> GetReusableCalamityDebuffList()
    {
        ReusableCalamityDebuffList.Clear();
        return ReusableCalamityDebuffList;
    }

    private static void TickCalamityDashImmunity(int[]? timers)
    {
        if (timers is null)
        {
            return;
        }

        if (Main.netMode == 0)
        {
            int idx = Main.myPlayer;
            if ((uint)idx < (uint)timers.Length && timers[idx] > 0)
            {
                timers[idx]--;
            }

            return;
        }

        for (int i = 0; i < timers.Length; i++)
        {
            if (timers[i] > 0)
            {
                timers[i]--;
            }
        }
    }

    // ---- C.12: Tier 2 CalamityMod.Systems.WorldMiscUpdateSystem.HandleTileGrowth ----------

    private static void TryInstallCalamityWorldMiscTileGrowthThrottle(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CalamityMod", out Mod? calamity) || calamity?.Code is null)
            {
                return;
            }

            Type? miscType = calamity.Code.GetType("CalamityMod.Systems.WorldMiscUpdateSystem");
            Type? calPlayerType = calamity.Code.GetType("CalamityMod.CalPlayer.CalamityPlayer");
            MethodInfo? handleGrowth = miscType?.GetMethod("HandleTileGrowth", AnyMember, null, Type.EmptyTypes, null);
            FieldInfo? bossesField = calPlayerType?.GetField("areThereAnyDamnBosses", AnyMember);
            if (handleGrowth is null || !handleGrowth.IsStatic)
            {
                return;
            }

            _calamityAreThereAnyDamnBosses = bossesField is not null ? CreateStaticFieldGetter<bool>(bossesField) : null;
            hooks.Add(new Hook(handleGrowth, (VoidHook)OnCalamityHandleTileGrowth, order));
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: CalamityMod.WorldMiscUpdateSystem.HandleTileGrowth boss-fight throttle enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityMod.WorldMiscUpdateSystem.HandleTileGrowth ({ex.Message}).");
        }
    }

    private static void OnCalamityHandleTileGrowth(VoidOrig orig)
    {
        bool bossActive = Main.CurrentFrameFlags.AnyActiveBossNPC || (_calamityAreThereAnyDamnBosses?.Invoke() == true);
        if (bossActive && (Main.GameUpdateCount & 7) != 5)
        {
            return;
        }

        orig();
    }

    // ---- Wave 3.12c: CalamityGlobalNPC.UpdateLifeRegen zero-alloc Enumerable.Any ------------

    private static void TryInstallCalamityUpdateLifeRegenFastPath(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CalamityMod", out Mod? calamity) || calamity?.Code is null)
            {
                return;
            }

            Type? globalNpcType = calamity.Code.GetType("CalamityMod.NPCs.CalamityGlobalNPC");
            Type? buffSetsType = calamity.Code.GetType("CalamityMod.Systems.Collections.CalamityBuffSets");
            Type? debuffDataType = calamity.Code.GetType("CalamityMod.DataStructures.DebuffData");
            MethodInfo? updateLifeRegen = globalNpcType?.GetMethod(
                "UpdateLifeRegen",
                AnyMember,
                null,
                new[] { typeof(NPC), typeof(int).MakeByRefType() },
                null);
            FieldInfo? datasetField = buffSetsType?.GetField("DebuffDataset", AnyMember);
            FieldInfo? waterScalingField = debuffDataType?.GetField("WaterDebuffScaling", AnyMember);

            if (updateLifeRegen is null || datasetField is null || !datasetField.IsStatic ||
                waterScalingField is null || waterScalingField.FieldType != typeof(float))
            {
                return;
            }

            Func<object?[]?>? getDataset = CreateStaticFieldGetter<object?[]?>(datasetField);
            Func<object, float>? getWaterScaling = CreateInstanceFieldGetter<float>(debuffDataType!, waterScalingField);
            if (getDataset is null || getWaterScaling is null)
            {
                return;
            }

            MethodInfo helperMethod = typeof(ModCompatPerfPatch).GetMethod(
                nameof(HasCalamityWaterDebuff),
                BindingFlags.Static | BindingFlags.NonPublic)!;

            _getCalamityDebuffDataset = getDataset;
            _getDebuffWaterScaling = getWaterScaling;

            GuardedHookResult ilResult = IlConflictGuard.TryInstallILHook(
                "ModCompat.CalamityUpdateLifeRegen",
                updateLifeRegen,
                ctx =>
                {
                    var cursor = new ILCursor(ctx);
                    int replaced = 0;
                    while (cursor.TryGotoNext(
                               MoveType.Before,
                               i => i.OpCode == OpCodes.Call &&
                                    i.Operand is MethodReference mr &&
                                    mr.DeclaringType.FullName == "System.Linq.Enumerable" &&
                                    mr.Name == nameof(Enumerable.Any) &&
                                    mr.Parameters.Count == 2))
                    {
                        cursor.Next!.Operand = ctx.Import(helperMethod);
                        cursor.Index++;
                        replaced++;
                    }

                    return replaced == 1;
                },
                config: order);

            if (ilResult.Hook is null)
            {
                _getCalamityDebuffDataset = null;
                _getDebuffWaterScaling = null;
                return;
            }

            hooks.Add(ilResult.Hook);
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: CalamityGlobalNPC.UpdateLifeRegen zero-alloc water-debuff check enabled.");
        }
        catch (Exception ex)
        {
            _getCalamityDebuffDataset = null;
            _getDebuffWaterScaling = null;
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityGlobalNPC.UpdateLifeRegen ({ex.Message}).");
        }
    }

    private static bool HasCalamityWaterDebuff(int[]? buffTypes, Func<int, bool>? fallback)
    {
        if (buffTypes is null)
        {
            return false;
        }

        object?[]? dataset = _getCalamityDebuffDataset?.Invoke();
        Func<object, float>? getScaling = _getDebuffWaterScaling;
        if (dataset is null || getScaling is null)
        {
            if (fallback is null)
            {
                return false;
            }

            for (int i = 0; i < buffTypes.Length; i++)
            {
                if (fallback(buffTypes[i]))
                {
                    return true;
                }
            }

            return false;
        }

        int datasetLen = dataset.Length;
        for (int i = 0; i < buffTypes.Length; i++)
        {
            int buffId = buffTypes[i];
            if ((uint)buffId >= (uint)datasetLen)
            {
                continue;
            }

            object? entry = dataset[buffId];
            if (entry is not null && getScaling(entry) > 0f)
            {
                return true;
            }
        }

        return false;
    }
}
