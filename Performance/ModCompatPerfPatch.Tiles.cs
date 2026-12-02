using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent.Drawing;
using Terraria.ID;
using Terraria.Map;
using Terraria.ModLoader;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance;

internal static partial class ModCompatPerfPatch
{
    private delegate void SetBoolOrig(bool value);
    private delegate void SetBoolHook(SetBoolOrig orig, bool value);
    private delegate void TileDrawingDrawOrig(TileDrawing self, bool solidLayer, bool forRenderTargets, bool intoRenderTargets, int waterStyleOverride);
    private delegate void TileDrawingDrawHook(TileDrawingDrawOrig orig, TileDrawing self, bool solidLayer, bool forRenderTargets, bool intoRenderTargets, int waterStyleOverride);

    // Wave 1.1: NoxusBoss.TileDisablingSystem dynamic detour suspend
    private static readonly object TileDisableLock = new();
    private static On_Framing.hook_GetTileSafely_int_int? _noxusGetTileSafely;
    private static On_WorldGen.hook_SolidOrSlopedTile_Tile? _noxusSolidOrSlopedTile;
    private static On_MapHelper.hook_CreateMapTile? _noxusCreateMapTile;
    private static volatile bool _noxusTileHooksAttached;
    private static volatile bool _noxusTileUnloading;

    // Wave 1.2b: SceneMetrics.ScanAndExportToMain -> TileLoader.NearbyEffects fast filter
    private static bool[] _tileNeedsNearbyEffects = Array.Empty<bool>();
    private static Func<ICollection?>? _getStarblessedProjections;

    // Wave 1.2c: CalamityHunt.GoozmaBoulderTile dynamic DrawSingleTile suspend
    private static int _goozmaBoulderType = -1;
    private static On_TileDrawing.hook_DrawSingleTile? _goozmaDrawDelegate;
    private static bool _goozmaHookAttached;

    private static void InstallTileFastPaths(List<IDisposable> hooks, DetourConfig order)
    {
        TryInstallNoxusTileDisablingSuspend(hooks, order);
        TryInstallSceneMetricsNearbyEffectsFastFilter(hooks, order);
        TryInstallGoozmaBoulderDrawSuspend(hooks, order);
    }

    private static void ResetTileState()
    {
        lock (TileDisableLock)
        {
            _noxusTileUnloading = true;
            _noxusTileHooksAttached = false;
            _noxusGetTileSafely = null;
            _noxusSolidOrSlopedTile = null;
            _noxusCreateMapTile = null;
        }

        _tileNeedsNearbyEffects = Array.Empty<bool>();
        _getStarblessedProjections = null;

        _goozmaBoulderType = -1;
        _goozmaDrawDelegate = null;
        _goozmaHookAttached = false;
    }

    // ---- Wave 1.1: NoxusBoss.Core.World.TileDisabling.TileDisablingSystem ----------------

    private static void TryInstallNoxusTileDisablingSuspend(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("NoxusBoss", out Mod? noxus) || noxus?.Code is null)
            {
                return;
            }

            Type? sysType = noxus.Code.GetType("NoxusBoss.Core.World.TileDisabling.TileDisablingSystem");
            if (sysType is null)
            {
                return;
            }

            MethodInfo? getUninteractable = sysType.GetMethod("get_TilesAreUninteractable", AnyMember, null, Type.EmptyTypes, null);
            MethodInfo? setUninteractable = sysType.GetMethod("set_TilesAreUninteractable", AnyMember, null, new[] { typeof(bool) }, null);
            MethodInfo? getTileMethod = sysType.GetMethod("GetTileSafely_ReturnDefaultTile", AnyMember, null, new[] { typeof(On_Framing.orig_GetTileSafely_int_int), typeof(int), typeof(int) }, null);
            MethodInfo? solidMethod = sysType.GetMethod("DisableSlopeCollision_NonCollisionMethodModsLikeCalamityProbablyShouldNotBeUsingToModifyPlayerVelocityWhat", AnyMember, null, new[] { typeof(On_WorldGen.orig_SolidOrSlopedTile_Tile), typeof(Tile) }, null);
            MethodInfo? mapMethod = sysType.GetMethod("TheHorrorsOfTheDreadedAstralChestBugsStrikeAgainIHerebyRescindMyConsentToAllowThemToArise", AnyMember, null, new[] { typeof(On_MapHelper.orig_CreateMapTile), typeof(int), typeof(int), typeof(byte) }, null);

            if (getUninteractable is null || setUninteractable is null || !getUninteractable.IsStatic || !setUninteractable.IsStatic ||
                getTileMethod is null || solidMethod is null || mapMethod is null)
            {
                return;
            }

            Type? cacheType = sysType.GetNestedType("<>O", BindingFlags.NonPublic);
            On_Framing.hook_GetTileSafely_int_int? getTileDel = ResolveStaticHookDelegate<On_Framing.hook_GetTileSafely_int_int>(cacheType, getTileMethod);
            On_WorldGen.hook_SolidOrSlopedTile_Tile? solidDel = ResolveStaticHookDelegate<On_WorldGen.hook_SolidOrSlopedTile_Tile>(cacheType, solidMethod);
            On_MapHelper.hook_CreateMapTile? mapDel = ResolveStaticHookDelegate<On_MapHelper.hook_CreateMapTile>(cacheType, mapMethod);
            if (getTileDel is null || solidDel is null || mapDel is null)
            {
                return;
            }

            var isUninteractable = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), getUninteractable);

            lock (TileDisableLock)
            {
                _noxusTileUnloading = false;
                _noxusGetTileSafely = getTileDel;
                _noxusSolidOrSlopedTile = solidDel;
                _noxusCreateMapTile = mapDel;
                _noxusTileHooksAttached = true;
            }

            Hook setterHook = new(setUninteractable, (SetBoolHook)OnNoxusSetTilesAreUninteractable, order);
            hooks.Add(setterHook);

            if (!isUninteractable())
            {
                lock (TileDisableLock)
                {
                    if (_noxusTileHooksAttached)
                    {
                        DetachNoxusHotTileHooksLocked();
                    }
                }
            }

            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: NoxusBoss.TileDisablingSystem dynamic detour suspend enabled (3 hot hooks).");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped NoxusBoss.TileDisablingSystem ({ex.Message}).");
        }
    }

    private static TDelegate? ResolveStaticHookDelegate<TDelegate>(Type? compilerCacheType, MethodInfo targetMethod)
        where TDelegate : Delegate
    {
        if (compilerCacheType is not null)
        {
            foreach (FieldInfo field in compilerCacheType.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (field.FieldType == typeof(TDelegate) &&
                    field.GetValue(null) is TDelegate existing &&
                    existing.Method == targetMethod)
                {
                    return existing;
                }
            }
        }

        return Delegate.CreateDelegate(typeof(TDelegate), targetMethod, throwOnBindFailure: false) as TDelegate;
    }

    private static void AttachNoxusHotTileHooksLocked()
    {
        if (_noxusGetTileSafely is not null)
        {
            On_Framing.GetTileSafely_int_int += _noxusGetTileSafely;
        }

        if (_noxusSolidOrSlopedTile is not null)
        {
            On_WorldGen.SolidOrSlopedTile_Tile += _noxusSolidOrSlopedTile;
        }

        if (_noxusCreateMapTile is not null)
        {
            On_MapHelper.CreateMapTile += _noxusCreateMapTile;
        }

        _noxusTileHooksAttached = true;
    }

    private static void DetachNoxusHotTileHooksLocked()
    {
        if (_noxusGetTileSafely is not null)
        {
            On_Framing.GetTileSafely_int_int -= _noxusGetTileSafely;
        }

        if (_noxusSolidOrSlopedTile is not null)
        {
            On_WorldGen.SolidOrSlopedTile_Tile -= _noxusSolidOrSlopedTile;
        }

        if (_noxusCreateMapTile is not null)
        {
            On_MapHelper.CreateMapTile -= _noxusCreateMapTile;
        }

        _noxusTileHooksAttached = false;
    }

    private static void OnNoxusSetTilesAreUninteractable(SetBoolOrig orig, bool value)
    {
        if (value)
        {
            if (!_noxusTileHooksAttached && !_noxusTileUnloading)
            {
                lock (TileDisableLock)
                {
                    if (!_noxusTileUnloading && !_noxusTileHooksAttached)
                    {
                        AttachNoxusHotTileHooksLocked();
                    }
                }
            }

            orig(true);
            return;
        }

        orig(false);

        if (_noxusTileHooksAttached && !_noxusTileUnloading)
        {
            lock (TileDisableLock)
            {
                if (!_noxusTileUnloading && _noxusTileHooksAttached)
                {
                    DetachNoxusHotTileHooksLocked();
                }
            }
        }
    }

    // ---- Wave 1.2b: SceneMetrics.ScanAndExportToMain -> TileLoader.NearbyEffects ----------

    private static void TryInstallSceneMetricsNearbyEffectsFastFilter(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            MethodInfo? nearbyEffects = typeof(TileLoader).GetMethod(
                nameof(TileLoader.NearbyEffects),
                AnyMember,
                null,
                new[] { typeof(int), typeof(int), typeof(int), typeof(bool) },
                null);
            MethodInfo? scanMethod = typeof(SceneMetrics).GetMethod(
                nameof(SceneMetrics.ScanAndExportToMain),
                AnyMember,
                null,
                new[] { typeof(SceneMetricsScanSettings) },
                null);
            if (nearbyEffects is null || scanMethod is null)
            {
                return;
            }

            IlInspectionResult nearbyInspection = IlConflictGuard.Inspect(nearbyEffects);
            if (nearbyInspection.HasExternalILHooks)
            {
                Console.WriteLine("[MobilePerfSuite] ModCompatPerf: skipped SceneMetrics NearbyEffects filter (external ILHook on TileLoader.NearbyEffects).");
                return;
            }

            foreach (string detourSource in nearbyInspection.ExternalDetourSources)
            {
                if (!detourSource.Contains("MagicStorage.Edits.NearbyEffectsBlockingDuringPylonScanningDetour", StringComparison.Ordinal) &&
                    !detourSource.Contains("SerousCommonLib.API.Edits.NearbyEffectsBlocking", StringComparison.Ordinal))
                {
                    Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped SceneMetrics NearbyEffects filter (unknown detour '{detourSource}').");
                    return;
                }
            }

            int tileCount = TileLoader.TileCount;
            if (tileCount <= 0)
            {
                return;
            }

            var mask = new bool[tileCount];
            for (int t = TileID.Count; t < tileCount; t++)
            {
                ModTile? modTile = TileLoader.GetTile(t);
                if (modTile is null)
                {
                    continue;
                }

                MethodInfo? impl = modTile.GetType().GetMethod(
                    nameof(ModTile.NearbyEffects),
                    AnyMember,
                    null,
                    new[] { typeof(int), typeof(int), typeof(bool) },
                    null);
                if (impl is not null && impl.DeclaringType != typeof(ModTile))
                {
                    mask[t] = true;
                }
            }

            FieldInfo? hookNearbyField = typeof(TileLoader).GetField("HookNearbyEffects", AnyMember);
            if (hookNearbyField?.GetValue(null) is not Delegate[] globalHooks)
            {
                return;
            }

            Func<ICollection?>? starblessedGetter = null;
            for (int i = 0; i < globalHooks.Length; i++)
            {
                Delegate del = globalHooks[i];
                Type? targetType = del.Target?.GetType() ?? del.Method.DeclaringType;
                string fullName = targetType?.FullName ?? string.Empty;

                if (fullName == "InfernumMode.Core.GlobalInstances.InfernumGlobalTile")
                {
                    // Verified in InfernumGlobalTile.NearbyEffects: only inspects type == 85 (Tombstones).
                    if (TileID.Tombstones < mask.Length)
                    {
                        mask[TileID.Tombstones] = true;
                    }

                    continue;
                }

                if (fullName == "NoxusBoss.Core.GlobalInstances.GlobalTileEventHandlers" && targetType is not null)
                {
                    FieldInfo? eventField = targetType.GetField("NearbyEffectsEvent", AnyMember);
                    var eventDelegate = eventField?.GetValue(null) as Delegate;
                    if (eventDelegate is not null)
                    {
                        foreach (Delegate sub in eventDelegate.GetInvocationList())
                        {
                            Type? subType = sub.Target?.GetType() ?? sub.Method.DeclaringType;
                            string subFullName = subType?.FullName ?? string.Empty;

                            if (subFullName == "NoxusBoss.Core.World.Subworlds.EternalGardenUpdateSystem" &&
                                sub.Method.Name == "MakeTombsGo1984InGarden")
                            {
                                if (TileID.Tombstones < mask.Length)
                                {
                                    mask[TileID.Tombstones] = true;
                                }
                            }
                            else if (subFullName == "NoxusBoss.Core.Graphics.StarblessedPlatforms.StarblessedPlatformProjectionSystem" &&
                                     sub.Method.Name == "DisableTilePlacementDuringProjection" &&
                                     subType is not null)
                            {
                                Func<ICollection?>? projGetter = CreateStaticFieldGetter<ICollection?>(subType.GetField("Projections", AnyMember));
                                if (projGetter is null)
                                {
                                    Console.WriteLine("[MobilePerfSuite] ModCompatPerf: skipped SceneMetrics NearbyEffects filter (missing StarblessedPlatformProjectionSystem.Projections).");
                                    return;
                                }

                                starblessedGetter = projGetter;
                            }
                            else if (subFullName.StartsWith("NoxusBoss.Content.Items.SolynBooksSystem", StringComparison.Ordinal) &&
                                     ModLoader.TryGetMod("NoxusBoss", out Mod? noxus) &&
                                     noxus?.Code is not null)
                            {
                                Type? solynType = noxus.Code.GetType("NoxusBoss.Content.Items.SolynBooksSystem");
                                int g1 = ReadStaticIntField(solynType, "steamGeyser1Type");
                                int g2 = ReadStaticIntField(solynType, "steamGeyser2Type");
                                int g3 = ReadStaticIntField(solynType, "steamGeyser3Type");
                                if (g1 <= 0 || g2 <= 0 || g3 <= 0 || g1 >= mask.Length || g2 >= mask.Length || g3 >= mask.Length)
                                {
                                    Console.WriteLine("[MobilePerfSuite] ModCompatPerf: skipped SceneMetrics NearbyEffects filter (invalid SolynBooksSystem geyser types).");
                                    return;
                                }

                                mask[g1] = true;
                                mask[g2] = true;
                                mask[g3] = true;
                            }
                            else
                            {
                                Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped SceneMetrics NearbyEffects filter (unknown NoxusBoss subscriber '{subFullName}.{sub.Method.Name}').");
                                return;
                            }
                        }
                    }

                    continue;
                }

                Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped SceneMetrics NearbyEffects filter (unknown GlobalTile '{fullName}').");
                return;
            }

            _tileNeedsNearbyEffects = mask;
            _getStarblessedProjections = starblessedGetter;

            MethodInfo fastHelper = typeof(ModCompatPerfPatch).GetMethod(
                nameof(FastSceneMetricsNearbyEffects),
                BindingFlags.Static | BindingFlags.NonPublic)!;

            GuardedHookResult ilResult = IlConflictGuard.TryInstallILHook(
                "ModCompat.SceneMetricsNearbyEffects",
                scanMethod,
                ctx =>
                {
                    var cursor = new ILCursor(ctx);
                    int replaced = 0;
                    while (cursor.TryGotoNext(
                               MoveType.Before,
                               instr => instr.OpCode == CecilOpCodes.Call &&
                                        instr.Operand is MethodReference mr &&
                                        mr.DeclaringType.FullName == typeof(TileLoader).FullName &&
                                        mr.Name == nameof(TileLoader.NearbyEffects)))
                    {
                        cursor.Next!.Operand = ctx.Import(fastHelper);
                        cursor.Index++;
                        replaced++;
                    }

                    return replaced == 2;
                },
                config: order);

            if (ilResult.Hook is null)
            {
                _tileNeedsNearbyEffects = Array.Empty<bool>();
                _getStarblessedProjections = null;
                return;
            }

            hooks.Add(ilResult.Hook);

            int activeTypes = 0;
            for (int i = 0; i < mask.Length; i++)
            {
                if (mask[i])
                {
                    activeTypes++;
                }
            }

            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: SceneMetrics TileLoader.NearbyEffects fast filter enabled (activeTiles={activeTypes}/{tileCount}).");
        }
        catch (Exception ex)
        {
            _tileNeedsNearbyEffects = Array.Empty<bool>();
            _getStarblessedProjections = null;
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped SceneMetrics NearbyEffects filter ({ex.Message}).");
        }
    }

    private static int ReadStaticIntField(Type? type, string fieldName)
    {
        FieldInfo? field = type?.GetField(fieldName, AnyMember);
        return field is not null && field.IsStatic && field.FieldType == typeof(int) && field.GetValue(null) is int v ? v : -1;
    }

    private static void FastSceneMetricsNearbyEffects(int i, int j, int type, bool closer)
    {
        bool[] mask = _tileNeedsNearbyEffects;
        if ((uint)type < (uint)mask.Length && !mask[type])
        {
            ICollection? projections = _getStarblessedProjections?.Invoke();
            if (projections is null || projections.Count == 0)
            {
                return;
            }
        }

        TileLoader.NearbyEffects(i, j, type, closer);
    }

    // ---- Wave 1.2c: CalamityHunt.Content.Tiles.GoozmaBoulderTile dynamic suspend ----------

    private static void TryInstallGoozmaBoulderDrawSuspend(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CalamityHunt", out Mod? hunt) || hunt is null)
            {
                return;
            }

            if (!hunt.TryFind<ModTile>("GoozmaBoulderTile", out ModTile? boulderTile) || boulderTile is null)
            {
                return;
            }

            MethodInfo? handler = boulderTile.GetType().GetMethod(
                "GoozmaBoulderDrawIgnoreHammering",
                AnyMember,
                null,
                new[]
                {
                    typeof(On_TileDrawing.orig_DrawSingleTile),
                    typeof(TileDrawing),
                    typeof(TileDrawInfo),
                    typeof(bool),
                    typeof(int),
                    typeof(Vector2),
                    typeof(Vector2),
                    typeof(int),
                    typeof(int),
                },
                null);
            MethodInfo? tileDrawingDraw = typeof(TileDrawing).GetMethod(
                nameof(TileDrawing.Draw),
                AnyMember,
                null,
                new[] { typeof(bool), typeof(bool), typeof(bool), typeof(int) },
                null);
            if (handler is null || tileDrawingDraw is null)
            {
                return;
            }

            var del = Delegate.CreateDelegate(
                typeof(On_TileDrawing.hook_DrawSingleTile),
                boulderTile,
                handler,
                throwOnBindFailure: false) as On_TileDrawing.hook_DrawSingleTile;
            if (del is null)
            {
                return;
            }

            _goozmaBoulderType = boulderTile.Type;
            _goozmaDrawDelegate = del;

            On_TileDrawing.DrawSingleTile -= del;
            _goozmaHookAttached = false;

            hooks.Add(new Hook(tileDrawingDraw, (TileDrawingDrawHook)OnTileDrawingDrawGoozmaGuard, order));
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: CalamityHunt.GoozmaBoulderTile dynamic DrawSingleTile suspend enabled (tileType={_goozmaBoulderType}).");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityHunt.GoozmaBoulderTile ({ex.Message}).");
        }
    }

    private static void OnTileDrawingDrawGoozmaGuard(
        TileDrawingDrawOrig orig,
        TileDrawing self,
        bool solidLayer,
        bool forRenderTargets,
        bool intoRenderTargets,
        int waterStyleOverride)
    {
        On_TileDrawing.hook_DrawSingleTile? del = _goozmaDrawDelegate;
        int tileType = _goozmaBoulderType;
        if (del is not null && tileType >= 0 && Main.SceneMetrics is not null)
        {
            bool needed = Main.SceneMetrics.GetTileCount((ushort)tileType) > 0;
            if (needed != _goozmaHookAttached)
            {
                if (needed)
                {
                    On_TileDrawing.DrawSingleTile += del;
                }
                else
                {
                    On_TileDrawing.DrawSingleTile -= del;
                }

                _goozmaHookAttached = needed;
            }
        }

        orig(self, solidLayer, forRenderTargets, intoRenderTargets, waterStyleOverride);
    }
}
