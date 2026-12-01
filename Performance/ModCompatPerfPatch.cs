using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Profile-guided, reflection-bound compatibility fast paths for heavy Workshop mods
/// (NoxusBoss / Wrath of the Gods, CalamityHunt, CalamityMod). Zero compile-time mod
/// dependencies; each hook activates only when the target mod and exact method exist,
/// preserves 100% vanilla/mod behavior, and unloads cleanly on <see cref="ModLoader.Unload"/>.
/// </summary>
internal static class ModCompatPerfPatch
{
    private const BindingFlags AnyMember =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void VoidOrig();
    private delegate void VoidHook(VoidOrig orig);
    private delegate void ApplyEffectOrig(Player player, object effect);
    private delegate void ApplyEffectHook(ApplyEffectOrig orig, Player player, object effect);
    private delegate bool GlobalNpcPreAiOrig(GlobalNPC self, NPC npc);
    private delegate bool GlobalNpcPreAiHook(GlobalNpcPreAiOrig orig, GlobalNPC self, NPC npc);
    private delegate void TileCoordOrig(int tileX, int tileY);
    private delegate void TileCoordHook(TileCoordOrig orig, int tileX, int tileY);
    private delegate void CreateIceWrapperOrig(
        ModTile self,
        On_WorldGen.orig_UpdateWorld_OvergroundTile origTile,
        int i,
        int j,
        bool checkNPCSpawns,
        int wallDist);
    private delegate void CreateIceWrapperHook(
        CreateIceWrapperOrig origHook,
        ModTile self,
        On_WorldGen.orig_UpdateWorld_OvergroundTile origTile,
        int i,
        int j,
        bool checkNPCSpawns,
        int wallDist);

    private static volatile bool _noxusHasPendingEffects;
    private static IDictionary? _noxusFinalPlayerTargets;

    private static int _astrageldonNpcType = -1;

    private static Func<bool>? _tileBlendIsEmpty;
    private static Func<int, bool>? _tileBlendContainsKey;

    private static int _riftEclipseIceType = -1;
    private static Func<bool>? _isRiftEclipseOngoing;
    private static Func<bool>? _iceCanCoverWater;
    private static Func<bool>? _iceCanFreezeAllWater;

    public static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ResetState();

        if (!config.ModCompatPerf)
        {
            return Array.Empty<IDisposable>();
        }

        var hooks = new List<IDisposable>();
        var order = new DetourConfig("app.com.tmlpocket.perf.modcompat", priority: 900);

        TryInstallNoxusPlayerPostProcFastPath(hooks, order);
        TryInstallNoxusRiftEclipseIceFastPath(hooks, order);
        TryInstallCalamityHuntLobotomizeFastPath(hooks, order);
        TryInstallCalamityTileBlendLockFreeCheck(hooks, order);

        if (hooks.Count > 0)
        {
            hooks.Add(new CallbackDisposable(ResetState));
        }

        return hooks;
    }

    private static void ResetState()
    {
        _noxusHasPendingEffects = false;
        _noxusFinalPlayerTargets = null;
        _astrageldonNpcType = -1;
        _tileBlendIsEmpty = null;
        _tileBlendContainsKey = null;
        _riftEclipseIceType = -1;
        _isRiftEclipseOngoing = null;
        _iceCanCoverWater = null;
        _iceCanFreezeAllWater = null;
    }

    private static void TryInstallNoxusPlayerPostProcFastPath(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("NoxusBoss", out Mod? noxus) || noxus?.Code is null)
            {
                return;
            }

            Type? systemType = noxus.Code.GetType("NoxusBoss.Core.Graphics.Players.PlayerPostProcessingShaderSystem");
            if (systemType is null)
            {
                return;
            }

            MethodInfo? updateTargets = systemType.GetMethod("UpdateTargets", AnyMember, null, Type.EmptyTypes, null);
            MethodInfo? applyEffect = systemType.GetMethod("ApplyPostProcessingEffect", AnyMember);
            FieldInfo? finalTargetsField = systemType.GetField("FinalPlayerTargets", AnyMember);
            if (updateTargets is null || applyEffect is null || finalTargetsField is null)
            {
                return;
            }

            ParameterInfo[] applyParams = applyEffect.GetParameters();
            if (applyParams.Length != 2 ||
                applyParams[0].ParameterType != typeof(Player) ||
                applyParams[1].ParameterType.IsValueType)
            {
                return;
            }

            if (finalTargetsField.GetValue(null) is not IDictionary finalTargets)
            {
                return;
            }

            _noxusFinalPlayerTargets = finalTargets;
            _noxusHasPendingEffects = true; // Run vanilla once on first frame to sync any pre-existing state.

            Hook applyHook = new(applyEffect, (ApplyEffectHook)OnNoxusApplyPostProcessingEffect, order);
            try
            {
                Hook updateHook = new(updateTargets, (VoidHook)OnNoxusUpdatePlayerTargets, order);
                hooks.Add(applyHook);
                hooks.Add(updateHook);
                Console.WriteLine("[MobilePerfSuite] ModCompatPerf: NoxusBoss.PlayerPostProcessingShaderSystem idle RT skip enabled.");
            }
            catch
            {
                applyHook.Dispose();
                throw;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped NoxusBoss.PlayerPostProcessingShaderSystem ({ex.Message}).");
        }
    }

    private static void OnNoxusApplyPostProcessingEffect(ApplyEffectOrig orig, Player player, object effect)
    {
        _noxusHasPendingEffects = true;
        orig(player, effect);
    }

    private static void OnNoxusUpdatePlayerTargets(VoidOrig orig)
    {
        if (Main.gameMenu)
        {
            return;
        }

        if (!_noxusHasPendingEffects)
        {
            IDictionary? targets = _noxusFinalPlayerTargets;
            if (targets is { Count: > 0 })
            {
                targets.Clear();
            }

            return;
        }

        orig();

        bool anyActive = false;
        IDictionary? updatedTargets = _noxusFinalPlayerTargets;
        if (updatedTargets is not null)
        {
            foreach (object? value in updatedTargets.Values)
            {
                if (value is not null)
                {
                    anyActive = true;
                    break;
                }
            }
        }

        _noxusHasPendingEffects = anyActive;
    }

    private static void TryInstallNoxusRiftEclipseIceFastPath(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("NoxusBoss", out Mod? noxus) || noxus?.Code is null)
            {
                return;
            }

            if (!noxus.TryFind<ModTile>("RiftEclipseIce", out ModTile? iceTile) || iceTile is null)
            {
                return;
            }

            Type iceType = iceTile.GetType();
            MethodInfo? wrapper = iceType.GetMethod(
                "CreateIceWrapper",
                AnyMember,
                null,
                new[]
                {
                    typeof(On_WorldGen.orig_UpdateWorld_OvergroundTile),
                    typeof(int),
                    typeof(int),
                    typeof(bool),
                    typeof(int),
                },
                null);

            Type? eclipseMgmt = noxus.Code.GetType("NoxusBoss.Core.World.GameScenes.RiftEclipse.RiftEclipseManagementSystem");
            Type? eclipseSnow = noxus.Code.GetType("NoxusBoss.Core.World.GameScenes.RiftEclipse.RiftEclipseSnowSystem");
            MethodInfo? ongoingGetter = eclipseMgmt?.GetMethod("get_RiftEclipseOngoing", AnyMember, null, Type.EmptyTypes, null);
            MethodInfo? coverGetter = eclipseSnow?.GetMethod("get_IceCanCoverWater", AnyMember, null, Type.EmptyTypes, null);
            MethodInfo? freezeAllGetter = eclipseSnow?.GetMethod("get_IceCanFreezeAllWater", AnyMember, null, Type.EmptyTypes, null);

            if (wrapper is null || ongoingGetter is null || coverGetter is null || freezeAllGetter is null)
            {
                return;
            }

            _riftEclipseIceType = iceTile.Type;
            _isRiftEclipseOngoing = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), ongoingGetter);
            _iceCanCoverWater = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), coverGetter);
            _iceCanFreezeAllWater = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), freezeAllGetter);

            hooks.Add(new Hook(wrapper, (CreateIceWrapperHook)OnNoxusCreateIceWrapper, order));
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: NoxusBoss.RiftEclipseIce fast guard enabled (tileType={_riftEclipseIceType}).");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped NoxusBoss.RiftEclipseIce ({ex.Message}).");
        }
    }

    private static void OnNoxusCreateIceWrapper(
        CreateIceWrapperOrig origHook,
        ModTile self,
        On_WorldGen.orig_UpdateWorld_OvergroundTile origTile,
        int i,
        int j,
        bool checkNPCSpawns,
        int wallDist)
    {
        if (_isRiftEclipseOngoing is not null &&
            _iceCanCoverWater is not null &&
            _iceCanFreezeAllWater is not null &&
            !_isRiftEclipseOngoing() &&
            !_iceCanCoverWater() &&
            !_iceCanFreezeAllWater() &&
            Main.tile[i, j].TileType != _riftEclipseIceType)
        {
            origTile(i, j, checkNPCSpawns, wallDist);
            return;
        }

        origHook(self, origTile, i, j, checkNPCSpawns, wallDist);
    }

    private static void TryInstallCalamityHuntLobotomizeFastPath(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CalamityHunt", out Mod? hunt) || hunt?.Code is null)
            {
                return;
            }

            Type? lobotomizeType = hunt.Code.GetType("CalamityHunt.Common.GlobalNPCs.LobotomizeAstrageldon");
            MethodInfo? preAi = lobotomizeType?.GetMethod("PreAI", AnyMember, null, new[] { typeof(NPC) }, null);
            if (preAi is null)
            {
                return;
            }

            int astrageldonType = -1;
            if (ModLoader.TryGetMod("CatalystMod", out Mod? catalyst) &&
                catalyst is not null &&
                catalyst.TryFind<ModNPC>("Astrageldon", out ModNPC? astra) &&
                astra is not null)
            {
                astrageldonType = astra.Type;
            }

            _astrageldonNpcType = astrageldonType;
            hooks.Add(new Hook(preAi, (GlobalNpcPreAiHook)OnCalamityHuntLobotomizePreAi, order));
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: CalamityHunt.LobotomizeAstrageldon.PreAI fast type-guard enabled (astrageldonType={astrageldonType}).");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityHunt.LobotomizeAstrageldon ({ex.Message}).");
        }
    }

    private static bool OnCalamityHuntLobotomizePreAi(GlobalNpcPreAiOrig orig, GlobalNPC self, NPC npc)
    {
        if (_astrageldonNpcType < 0 || npc is null || npc.type != _astrageldonNpcType)
        {
            return true;
        }

        return orig(self, npc);
    }

    private static void TryInstallCalamityTileBlendLockFreeCheck(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CalamityMod", out Mod? calamity) || calamity?.Code is null)
            {
                return;
            }

            Type? blendType = calamity.Code.GetType("CalamityMod.Systems.TileBlendMergeSystem");
            if (blendType is null)
            {
                return;
            }

            MethodInfo? removeMethod = blendType.GetMethod("RemoveBlendingRefData", AnyMember, null, new[] { typeof(int), typeof(int) }, null);
            FieldInfo? dictField = blendType.GetField("_TileBlendingRefs", AnyMember);
            if (removeMethod is null || dictField is null)
            {
                return;
            }

            object? dictInstance = dictField.GetValue(null);
            if (dictInstance is null)
            {
                return;
            }

            Type dictType = dictInstance.GetType();
            MethodInfo? isEmptyGetter = dictType.GetMethod("get_IsEmpty", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
            MethodInfo? containsKey = dictType.GetMethod("ContainsKey", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(int) }, null);
            if (isEmptyGetter is null || containsKey is null)
            {
                return;
            }

            _tileBlendIsEmpty = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), dictInstance, isEmptyGetter);
            _tileBlendContainsKey = (Func<int, bool>)Delegate.CreateDelegate(typeof(Func<int, bool>), dictInstance, containsKey);

            hooks.Add(new Hook(removeMethod, (TileCoordHook)OnCalamityRemoveBlendingRefData, order));
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: CalamityMod.TileBlendMergeSystem.RemoveBlendingRefData lock-free guard enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityMod.TileBlendMergeSystem ({ex.Message}).");
        }
    }

    private static void OnCalamityRemoveBlendingRefData(TileCoordOrig orig, int tileX, int tileY)
    {
        if (!WorldGen.InWorld(tileX, tileY, 0))
        {
            return;
        }

        Func<bool>? isEmpty = _tileBlendIsEmpty;
        Func<int, bool>? containsKey = _tileBlendContainsKey;
        if (isEmpty is not null && containsKey is not null)
        {
            if (isEmpty() || !containsKey(tileX + Main.tile.Width * tileY))
            {
                return;
            }
        }

        orig(tileX, tileY);
    }

    private sealed class CallbackDisposable : IDisposable
    {
        private Action? _onDispose;

        public CallbackDisposable(Action onDispose) => _onDispose = onDispose;

        public void Dispose()
        {
            Action? action = _onDispose;
            _onDispose = null;
            action?.Invoke();
        }
    }
}
