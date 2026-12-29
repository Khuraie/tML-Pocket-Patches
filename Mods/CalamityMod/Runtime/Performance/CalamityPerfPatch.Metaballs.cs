using System.Collections;
using System.Reflection;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance;

internal static partial class CalamityPerfPatch
{
    // =========================================================================
    // 3. MetaballManager: skip empty per-layer SpriteBatch + zero-LINQ updates
    // =========================================================================

    private static int InstallMetaballManager(
        Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            Type? mgrType = asm.GetType("CalamityMod.Graphics.Metaballs.MetaballManager");
            Type? metaballType = asm.GetType("CalamityMod.Graphics.Metaballs.Metaball");
            Type? drawLayerType = asm.GetType("CalamityMod.Enums.GeneralDrawLayer");
            Type? leaseType = asm.GetType("CalamityMod.Utilities.Daybreak.Buffers.RenderTargetLease");
            if (mgrType is null || metaballType is null || drawLayerType is null)
            {
                return 0;
            }

            FieldInfo? listF = mgrType.GetField("metaballs", AnyFlags);
            PropertyInfo? anythingProp = metaballType.GetProperty("AnythingToDraw", AnyFlags);
            PropertyInfo? drawLayerProp = metaballType.GetProperty("DrawLayer", AnyFlags);
            PropertyInfo? ignoreFpsProp = metaballType.GetProperty("IgnoreFPS", AnyFlags);
            MethodInfo? updateM = metaballType.GetMethod("Update", AnyFlags, null, Type.EmptyTypes, null);
            if (listF?.GetValue(null) is not IList metaballs ||
                anythingProp?.GetGetMethod(true) is null ||
                drawLayerProp?.GetGetMethod(true) is null ||
                ignoreFpsProp?.GetGetMethod(true) is null ||
                updateM is null)
            {
                return 0;
            }

            _metaballsList = metaballs;
            _getMetaballAnythingToDraw = CompileInstanceBoolGetter(metaballType, anythingProp.GetGetMethod(true)!);
            _getMetaballDrawLayer = CompileInstanceIntGetter(metaballType, drawLayerProp.GetGetMethod(true)!);
            _getMetaballIgnoreFps = CompileInstanceBoolGetter(metaballType, ignoreFpsProp.GetGetMethod(true)!);
            _metaballUpdate = CompileInstanceVoidAction(metaballType, updateM);

            // 3a. DrawMetaballs(GeneralDrawLayer): skip Begin(Immediate)/End + LINQ when 0 active metaballs on layer.
            MethodInfo? drawMetaballsM = mgrType.GetMethod("DrawMetaballs", AnyFlags, null, new[] { drawLayerType }, null);
            if (drawMetaballsM is not null)
            {
                MethodInfo hasActive = typeof(CalamityPerfPatch).GetMethod(
                    nameof(HasActiveMetaballAtLayer), BindingFlags.Static | BindingFlags.NonPublic)!;
                GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                    "Calamity.MetaballManager.DrawMetaballsEmptySkip",
                    drawMetaballsM,
                    il =>
                    {
                        if (il.Instrs.Count == 0)
                        {
                            return false;
                        }

                        Mono.Cecil.Cil.Instruction originalFirst = il.Instrs[0];
                        var c = new ILCursor(il);
                        c.Emit(CecilOpCodes.Ldarg_0);
                        c.Emit(CecilOpCodes.Call, il.Import(hasActive));
                        c.Emit(CecilOpCodes.Brtrue, originalFirst);
                        c.Emit(CecilOpCodes.Ret);
                        return true;
                    },
                    config: order);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }

            // 3b. PostUpdateEverything: zero-LINQ loop.
            MethodInfo? postUpdateM = mgrType.GetMethod("PostUpdateEverything", AnyFlags, null, Type.EmptyTypes, null);
            if (postUpdateM is not null)
            {
                created.Add(new Hook(postUpdateM, (VoidInstanceHook)OnMetaballPostUpdate, order));
                count++;
            }

            // 3c. PrepareMetaballTargets: zero-LINQ idle fast-exit.
            MethodInfo? prepTargetsM = mgrType.GetMethod("PrepareMetaballTargets", AnyFlags, null, Type.EmptyTypes, null);
            if (prepTargetsM is not null)
            {
                created.Add(new Hook(prepTargetsM, (VoidInstanceHook)OnPrepareMetaballTargets, order));
                count++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfCalamity] metaballs skipped: {ex.Message}");
        }

        return count;
    }

    private static bool HasActiveMetaballAtLayer(int drawLayer)
    {
        IList? list = _metaballsList;
        Func<object, bool>? getAnything = _getMetaballAnythingToDraw;
        Func<object, int>? getLayer = _getMetaballDrawLayer;
        if (list is null || getAnything is null || getLayer is null)
        {
            return true;
        }

        int count = list.Count;
        for (int i = 0; i < count; i++)
        {
            object? m = list[i];
            if (m is not null && getLayer(m) == drawLayer && getAnything(m))
            {
                return true;
            }
        }

        return false;
    }

    private static void OnMetaballPostUpdate(Action<object> orig, object self)
    {
        IList? list = _metaballsList;
        Func<object, bool>? getAnything = _getMetaballAnythingToDraw;
        Func<object, bool>? getIgnoreFps = _getMetaballIgnoreFps;
        Action<object>? update = _metaballUpdate;
        if (list is null || getAnything is null || getIgnoreFps is null || update is null)
        {
            orig(self);
            return;
        }

        int count = list.Count;
        for (int i = 0; i < count; i++)
        {
            object? m = list[i];
            if (m is not null && getAnything(m) && getIgnoreFps(m))
            {
                update(m);
            }
        }
    }

    private static void OnPrepareMetaballTargets(Action<object> orig, object self)
    {
        IList? list = _metaballsList;
        Func<object, bool>? getAnything = _getMetaballAnythingToDraw;
        if (list is null || getAnything is null)
        {
            orig(self);
            return;
        }

        int count = list.Count;
        bool anyActive = false;
        for (int i = 0; i < count; i++)
        {
            object? m = list[i];
            if (m is not null && getAnything(m))
            {
                anyActive = true;
                break;
            }
        }

        if (!anyActive)
        {
            PerfFixes.ModPackFixesCalamity.MaintainIdleMetaballTargets();
            return;
        }

        // Delegate actual active drawing to Calamity's original so any custom LayerTarget scopes stay 100% identical.
        orig(self);
    }
}
