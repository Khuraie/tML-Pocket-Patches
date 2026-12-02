using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil.Cil;
using MonoMod.Cil;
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
internal static partial class ModCompatPerfPatch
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
    private delegate void LuminanceDrawPrimsOrig(RenderTarget2D renderTarget, ICollection pixelPrimitives, ICollection manualDrawActions);
    private delegate void LuminanceDrawPrimsHook(LuminanceDrawPrimsOrig orig, RenderTarget2D renderTarget, ICollection pixelPrimitives, ICollection manualDrawActions);
    private delegate void LuminanceDrawTargetScaledOrig(object managedTarget);
    private delegate void LuminanceDrawTargetScaledHook(LuminanceDrawTargetScaledOrig orig, object managedTarget);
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
    private static On_WorldGen.hook_UpdateWorld_OvergroundTile? _riftIceOvergroundDelegate;
    private static bool _riftIceHookAttached;

    private static readonly HashSet<RenderTarget2D> LuminanceActiveTargets = new();
    private static Func<object, RenderTarget2D?>? _luminanceManagedTargetGetter;
    private static int _calamityActivePixelLayers;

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
        TryInstallLuminancePixelationSkip(hooks, order);
        TryInstallCalamityPixelationSkip(hooks, order);
        InstallRenderTargetFastPaths(hooks, order);
        InstallRenderTargetV4FastPaths(hooks, order);
        InstallSystemFastPaths(hooks, order);
        InstallTileFastPaths(hooks, order);
        InstallV5FastPaths(hooks, order);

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
        if (_riftIceOvergroundDelegate is not null && !_riftIceHookAttached)
        {
            try
            {
                On_WorldGen.UpdateWorld_OvergroundTile += _riftIceOvergroundDelegate;
            }
            catch
            {
            }
        }

        _riftIceOvergroundDelegate = null;
        _riftIceHookAttached = false;
        _riftEclipseIceType = -1;
        _isRiftEclipseOngoing = null;
        _iceCanCoverWater = null;
        _iceCanFreezeAllWater = null;
        LuminanceActiveTargets.Clear();
        _luminanceManagedTargetGetter = null;
        _calamityActivePixelLayers = 0;
        ResetRenderTargetState();
        ResetRenderTargetV4State();
        ResetSystemState();
        ResetTileState();
        ResetV5State();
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

            // GlobalTileEventHandlers.RandomUpdateEvent already melts existing RiftEclipseIce tiles;
            // CreateIceWrapper on UpdateWorld_OvergroundTile is only needed to freeze water during Rift Eclipse.
            // Dynamically suspending it eliminates ~20,700 MonoMod SyncProxy invocations/sec when inactive.
            var overgroundDel = Delegate.CreateDelegate(
                typeof(On_WorldGen.hook_UpdateWorld_OvergroundTile),
                iceTile,
                wrapper,
                throwOnBindFailure: false) as On_WorldGen.hook_UpdateWorld_OvergroundTile;

            MethodInfo? updateWorldInner = typeof(WorldGen).GetMethod("UpdateWorld_Inner", AnyMember, null, Type.EmptyTypes, null);
            if (overgroundDel is not null && updateWorldInner is not null)
            {
                _riftIceOvergroundDelegate = overgroundDel;
                _riftIceHookAttached = true;

                if (!_iceCanCoverWater() && !_iceCanFreezeAllWater())
                {
                    On_WorldGen.UpdateWorld_OvergroundTile -= overgroundDel;
                    _riftIceHookAttached = false;
                }

                hooks.Add(new Hook(updateWorldInner, (VoidHook)OnWorldGenUpdateWorldInnerForRiftIce, order));
                Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: NoxusBoss.RiftEclipseIce dynamic detour suspend enabled (tileType={_riftEclipseIceType}).");
                return;
            }

            hooks.Add(new Hook(wrapper, (CreateIceWrapperHook)OnNoxusCreateIceWrapper, order));
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: NoxusBoss.RiftEclipseIce fast guard enabled (tileType={_riftEclipseIceType}).");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped NoxusBoss.RiftEclipseIce ({ex.Message}).");
        }
    }

    private static void OnWorldGenUpdateWorldInnerForRiftIce(VoidOrig orig)
    {
        if (_riftIceOvergroundDelegate is not null &&
            _iceCanCoverWater is not null &&
            _iceCanFreezeAllWater is not null)
        {
            bool shouldAttach = _iceCanCoverWater() || _iceCanFreezeAllWater();
            if (shouldAttach != _riftIceHookAttached)
            {
                if (shouldAttach)
                {
                    On_WorldGen.UpdateWorld_OvergroundTile += _riftIceOvergroundDelegate;
                    _riftIceHookAttached = true;
                }
                else
                {
                    On_WorldGen.UpdateWorld_OvergroundTile -= _riftIceOvergroundDelegate;
                    _riftIceHookAttached = false;
                }
            }
        }

        orig();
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

    private static void TryInstallLuminancePixelationSkip(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("Luminance", out Mod? luminance) || luminance?.Code is null)
            {
                return;
            }

            Type? pixType = luminance.Code.GetType("Luminance.Core.Graphics.PrimitivePixelationSystem");
            Type? mrtType = luminance.Code.GetType("Luminance.Core.Graphics.ManagedRenderTarget");
            if (pixType is null || mrtType is null)
            {
                return;
            }

            MethodInfo? drawPrims = pixType.GetMethod("DrawPrimsToRenderTarget", AnyMember);
            MethodInfo? drawScaled = pixType.GetMethod("DrawTargetScaled", AnyMember, null, new[] { mrtType }, null);
            FieldInfo? targetField = mrtType.GetField("target", AnyMember);
            if (drawPrims is null || drawScaled is null || targetField is null || targetField.FieldType != typeof(RenderTarget2D))
            {
                return;
            }

            ParameterInfo[] drawParams = drawPrims.GetParameters();
            if (drawParams.Length != 3 ||
                drawParams[0].ParameterType != typeof(RenderTarget2D) ||
                !typeof(ICollection).IsAssignableFrom(drawParams[1].ParameterType) ||
                !typeof(ICollection).IsAssignableFrom(drawParams[2].ParameterType))
            {
                return;
            }

            var getterMethod = new DynamicMethod(
                "ReadLuminanceManagedRenderTarget",
                typeof(RenderTarget2D),
                new[] { typeof(object) },
                mrtType,
                skipVisibility: true);
            ILGenerator il = getterMethod.GetILGenerator();
            il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
            il.Emit(System.Reflection.Emit.OpCodes.Castclass, mrtType);
            il.Emit(System.Reflection.Emit.OpCodes.Ldfld, targetField);
            il.Emit(System.Reflection.Emit.OpCodes.Ret);
            _luminanceManagedTargetGetter = (Func<object, RenderTarget2D?>)getterMethod.CreateDelegate(typeof(Func<object, RenderTarget2D?>));

            Hook drawHook = new(drawPrims, (LuminanceDrawPrimsHook)OnLuminanceDrawPrimsToRenderTarget, order);
            try
            {
                Hook blitHook = new(drawScaled, (LuminanceDrawTargetScaledHook)OnLuminanceDrawTargetScaled, order);
                hooks.Add(drawHook);
                hooks.Add(blitHook);
                Console.WriteLine("[MobilePerfSuite] ModCompatPerf: Luminance.PrimitivePixelationSystem empty RT skip enabled (4 layers).");
            }
            catch
            {
                drawHook.Dispose();
                throw;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped Luminance.PrimitivePixelationSystem ({ex.Message}).");
        }
    }

    private static void OnLuminanceDrawPrimsToRenderTarget(
        LuminanceDrawPrimsOrig orig,
        RenderTarget2D renderTarget,
        ICollection pixelPrimitives,
        ICollection manualDrawActions)
    {
        if ((pixelPrimitives is null || pixelPrimitives.Count == 0) &&
            (manualDrawActions is null || manualDrawActions.Count == 0))
        {
            if (renderTarget is not null)
            {
                LuminanceActiveTargets.Remove(renderTarget);
            }

            return;
        }

        if (renderTarget is not null)
        {
            LuminanceActiveTargets.Add(renderTarget);
        }

        orig(renderTarget, pixelPrimitives, manualDrawActions);
    }

    private static void OnLuminanceDrawTargetScaled(LuminanceDrawTargetScaledOrig orig, object managedTarget)
    {
        Func<object, RenderTarget2D?>? getter = _luminanceManagedTargetGetter;
        if (managedTarget is null || getter is null)
        {
            return;
        }

        RenderTarget2D? rt = getter(managedTarget);
        if (rt is null || !LuminanceActiveTargets.Contains(rt))
        {
            return;
        }

        orig(managedTarget);
    }

    private static void TryInstallCalamityPixelationSkip(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CalamityMod", out Mod? calamity) || calamity?.Code is null)
            {
                return;
            }

            Type? pixType = calamity.Code.GetType("CalamityMod.Graphics.Primitives.PrimitivePixelationSystem");
            if (pixType is null)
            {
                return;
            }

            MethodInfo? drawPrims = pixType.GetMethod("DrawPrimsToRenderTarget", AnyMember);
            MethodInfo? drawScaled = pixType.GetMethod("DrawTargetScaled", AnyMember);
            if (drawPrims is null || drawScaled is null)
            {
                return;
            }

            ParameterInfo[] drawParams = drawPrims.GetParameters();
            ParameterInfo[] blitParams = drawScaled.GetParameters();
            if (drawParams.Length != 3 ||
                drawParams[0].ParameterType != typeof(RenderTarget2D) ||
                !drawParams[1].ParameterType.IsEnum ||
                !typeof(ICollection).IsAssignableFrom(drawParams[2].ParameterType) ||
                blitParams.Length != 1 ||
                blitParams[0].ParameterType != drawParams[1].ParameterType)
            {
                return;
            }

            MethodInfo shouldDrawMethod = typeof(ModCompatPerfPatch).GetMethod(
                nameof(ShouldDrawCalamityPixelLayer),
                BindingFlags.Static | BindingFlags.NonPublic)!;
            MethodInfo shouldBlitMethod = typeof(ModCompatPerfPatch).GetMethod(
                nameof(ShouldBlitCalamityPixelLayer),
                BindingFlags.Static | BindingFlags.NonPublic)!;

            ILHook drawIl = new(drawPrims, ctx =>
            {
                var cursor = new ILCursor(ctx);
                ILLabel continueLabel = cursor.DefineLabel();
                cursor.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_1);
                cursor.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_2);
                cursor.Emit(Mono.Cecil.Cil.OpCodes.Call, shouldDrawMethod);
                cursor.Emit(Mono.Cecil.Cil.OpCodes.Brtrue_S, continueLabel);
                cursor.Emit(Mono.Cecil.Cil.OpCodes.Ret);
                cursor.MarkLabel(continueLabel);
            }, order);

            try
            {
                ILHook blitIl = new(drawScaled, ctx =>
                {
                    var cursor = new ILCursor(ctx);
                    ILLabel continueLabel = cursor.DefineLabel();
                    cursor.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0);
                    cursor.Emit(Mono.Cecil.Cil.OpCodes.Call, shouldBlitMethod);
                    cursor.Emit(Mono.Cecil.Cil.OpCodes.Brtrue_S, continueLabel);
                    cursor.Emit(Mono.Cecil.Cil.OpCodes.Ret);
                    cursor.MarkLabel(continueLabel);
                }, order);

                hooks.Add(drawIl);
                hooks.Add(blitIl);
                Console.WriteLine("[MobilePerfSuite] ModCompatPerf: CalamityMod.PrimitivePixelationSystem empty RT skip enabled (9 layers).");
            }
            catch
            {
                drawIl.Dispose();
                throw;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityMod.PrimitivePixelationSystem ({ex.Message}).");
        }
    }

    private static bool ShouldDrawCalamityPixelLayer(int layerMask, ICollection? pixelPrimitives)
    {
        if (pixelPrimitives is null || pixelPrimitives.Count == 0)
        {
            _calamityActivePixelLayers &= ~layerMask;
            return false;
        }

        _calamityActivePixelLayers |= layerMask;
        return true;
    }

    private static bool ShouldBlitCalamityPixelLayer(int drawLayerMask) =>
        (_calamityActivePixelLayers & drawLayerMask) != 0;

    private static Func<object, RenderTarget2D?>? EnsureLuminanceManagedTargetGetter(Mod? luminance = null)
    {
        if (_luminanceManagedTargetGetter is not null)
        {
            return _luminanceManagedTargetGetter;
        }

        if (luminance is null && !ModLoader.TryGetMod("Luminance", out luminance))
        {
            return null;
        }

        Type? mrtType = luminance?.Code?.GetType("Luminance.Core.Graphics.ManagedRenderTarget");
        FieldInfo? targetField = mrtType?.GetField("target", AnyMember);
        if (mrtType is null || targetField is null || targetField.FieldType != typeof(RenderTarget2D))
        {
            return null;
        }

        _luminanceManagedTargetGetter = CreateInstanceFieldGetter<RenderTarget2D?>(mrtType, targetField);
        return _luminanceManagedTargetGetter;
    }

    private static Func<T>? CreateStaticFieldGetter<T>(FieldInfo? field)
    {
        if (field is null || !field.IsStatic || !typeof(T).IsAssignableFrom(field.FieldType))
        {
            return null;
        }

        var dm = new DynamicMethod(
            $"ModCompat_GetStaticField_{field.DeclaringType?.Name}_{field.Name}",
            typeof(T),
            Type.EmptyTypes,
            field.DeclaringType ?? typeof(ModCompatPerfPatch),
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, field);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (Func<T>)dm.CreateDelegate(typeof(Func<T>));
    }

    private static Func<T>? CreateStaticPropertyGetter<T>(PropertyInfo? prop)
    {
        MethodInfo? getter = prop?.GetMethod;
        if (getter is null || !getter.IsStatic || !typeof(T).IsAssignableFrom(getter.ReturnType))
        {
            return null;
        }

        if (getter.ReturnType == typeof(T))
        {
            return (Func<T>)Delegate.CreateDelegate(typeof(Func<T>), getter);
        }

        var dm = new DynamicMethod(
            $"ModCompat_GetStaticProp_{prop!.DeclaringType?.Name}_{prop.Name}",
            typeof(T),
            Type.EmptyTypes,
            prop.DeclaringType ?? typeof(ModCompatPerfPatch),
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Call, getter);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (Func<T>)dm.CreateDelegate(typeof(Func<T>));
    }

    private static Func<object, T>? CreateInstanceFieldGetter<T>(Type owner, FieldInfo? field)
    {
        if (field is null || field.IsStatic || !typeof(T).IsAssignableFrom(field.FieldType))
        {
            return null;
        }

        var dm = new DynamicMethod(
            $"ModCompat_GetField_{owner.Name}_{field.Name}",
            typeof(T),
            new[] { typeof(object) },
            owner,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, owner);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, field);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (Func<object, T>)dm.CreateDelegate(typeof(Func<object, T>));
    }

    private static Func<object, T>? CreateInstancePropertyGetter<T>(Type owner, PropertyInfo? prop)
    {
        MethodInfo? getter = prop?.GetMethod;
        if (getter is null || getter.IsStatic || !typeof(T).IsAssignableFrom(getter.ReturnType))
        {
            return null;
        }

        var dm = new DynamicMethod(
            $"ModCompat_GetProp_{owner.Name}_{prop!.Name}",
            typeof(T),
            new[] { typeof(object) },
            owner,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, owner);
        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, getter);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (Func<object, T>)dm.CreateDelegate(typeof(Func<object, T>));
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
