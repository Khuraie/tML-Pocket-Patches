using System.Collections;
using System.Reflection;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;

namespace MobileLauncher.Patches.Performance;

internal static partial class LuminancePerfPatch
{
    // =========================================================================
    // 9. InternalBalancingManager.ApplyFromProjectile empty-rules fast exit
    // =========================================================================

    private static bool TryInstallBalancingFastExit(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? bmType = asm.GetType("Luminance.Core.Balancing.InternalBalancingManager");
            if (bmType is null)
            {
                return false;
            }

            MethodInfo? applyFromProj = bmType.GetMethod(
                "ApplyFromProjectile",
                AnyFlags,
                null,
                new[] { typeof(NPC), typeof(NPC.HitModifiers).MakeByRefType(), typeof(Projectile) },
                null);
            MethodInfo? populate = bmType.GetMethod("PopulateArrayIfRequired", AnyFlags, null, new[] { typeof(int) }, null);
            FieldInfo? tableField = bmType.GetField("npcHitRulesTable", AnyFlags);
            if (applyFromProj is null || populate is null || tableField is null)
            {
                return false;
            }

            _getNpcHitRulesTable = EmitStaticFieldGetter<Array?>(tableField);
            _populateNpcHitRules = (Action<int>)Delegate.CreateDelegate(typeof(Action<int>), populate);
            created.Add(new Hook(applyFromProj, (ApplyFromProjHook)OnApplyFromProjectile, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] balance skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnApplyFromProjectile(ApplyFromProjOrig orig, NPC npc, ref NPC.HitModifiers modifiers, Projectile proj)
    {
        Array? table = _getNpcHitRulesTable?.Invoke();
        if (table is not null && npc is not null && (uint)npc.type < (uint)table.Length)
        {
            object? entry = table.GetValue(npc.type);
            if (entry is null)
            {
                _populateNpcHitRules!(npc.type);
                entry = table.GetValue(npc.type);
            }

            if (entry is IList rules && rules.Count == 0)
            {
                return;
            }
        }

        orig(npc!, ref modifiers, proj);
    }

    // =========================================================================
    // 10. BlockerSystem.UpdateUI copy-paste bug fix (BlockUI -> BlockInputs)
    // =========================================================================

    private static bool TryInstallBlockerSystemFix(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? bsType = asm.GetType("Luminance.Core.Graphics.BlockerSystem");
            Type? condType = bsType?.GetNestedType("BlockCondition", AnyFlags);
            if (bsType is null || condType is null)
            {
                return false;
            }

            MethodInfo? updateUi = bsType.GetMethod("UpdateUI", AnyFlags, null, new[] { typeof(GameTime) }, null);
            FieldInfo? fConds = bsType.GetField("blockerConditions", AnyFlags);
            MethodInfo? setAnything = bsType.GetProperty("AnythingWasBlockedLastFrame", AnyFlags)?.GetSetMethod(true);
            MethodInfo? getInputs = condType.GetProperty("BlockInputs", AnyFlags)?.GetGetMethod(true);
            MethodInfo? getUi = condType.GetProperty("BlockUI", AnyFlags)?.GetGetMethod(true);
            MethodInfo? getInEffect = condType.GetProperty("BlockIsInEffect", AnyFlags)?.GetGetMethod(true);

            if (updateUi is null || fConds is null || setAnything is null ||
                getInputs is null || getUi is null || getInEffect is null)
            {
                return false;
            }

            _blockerConditions = fConds.GetValue(null) as IList;
            if (_blockerConditions is null)
            {
                return false;
            }

            _setAnythingWasBlocked = (Action<bool>)Delegate.CreateDelegate(typeof(Action<bool>), setAnything);
            _getBlockInputs = EmitInstanceMethodFunc<bool>(condType, getInputs);
            _getBlockUi = EmitInstanceMethodFunc<bool>(condType, getUi);
            _getBlockIsInEffect = EmitInstanceMethodFunc<Func<bool>?>(condType, getInEffect);

            created.Add(new Hook(updateUi, (UpdateUiHook)OnBlockerUpdateUi, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] blocker skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnBlockerUpdateUi(Action<object, GameTime> orig, object self, GameTime gameTime)
    {
        _setAnythingWasBlocked!(false);
        IList? conds = _blockerConditions;
        if (conds is null || conds.Count == 0)
        {
            return;
        }

        int origCount = conds.Count;
        int write = 0;
        bool anyHideUi = false;
        bool anyBlockInput = false;

        for (int i = 0; i < origCount; i++)
        {
            object c = conds[i]!;
            bool bIn = _getBlockInputs!(c);
            bool bUi = _getBlockUi!(c);
            bool active = (bIn || bUi) && (_getBlockIsInEffect!(c)?.Invoke() ?? false);
            if (active)
            {
                if (bIn)
                {
                    Main.blockInput = true;
                    anyBlockInput = true;
                }

                if (bUi)
                {
                    Main.hideUI = true;
                    anyHideUi = true;
                }

                _setAnythingWasBlocked(true);
                if (write != i) conds[write] = c;
                write++;
            }
        }

        if (write < origCount)
        {
            for (int i = origCount - 1; i >= write; i--)
            {
                conds.RemoveAt(i);
            }

            // Fixes Luminance bug where blockInput checked b.BlockUI instead of b.BlockInputs.
            Main.hideUI = anyHideUi;
            Main.blockInput = anyBlockInput;
        }
    }
}
