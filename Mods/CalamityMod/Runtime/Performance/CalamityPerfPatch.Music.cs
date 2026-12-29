using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

internal static partial class CalamityPerfPatch
{
    internal static IDisposable? InstallMusicEventWait()
    {
        if (Terraria.Main.dedServ || !ModLoader.TryGetMod("CalamityMod", out var mod) || mod?.Code is null)
            return null;
        return TryInstallMusicEventWait(mod.Code);
    }

    internal static IDisposable? TryInstallMusicEventWait(Assembly assembly)
    {
        try
        {
            var system = assembly.GetType("CalamityMod.Systems.MusicEventSystem");
            var watcher = system?.GetMethod("WatchMusicEvent", AnyFlags, null, Type.EmptyTypes, null);
            if (watcher is not { IsStatic: true } || watcher.ReturnType != typeof(void)) return null;

            var result = IlConflictGuard.TryInstallILHook("Calamity.MusicEventSystem.WatchMusicEvent",
                watcher, TryPaceMusicEvent);
            if (result.Hook != null)
                Console.WriteLine("[MobilePerfCalamity] Music event focus polling limited to one check per 16 ms.");
            return result.Hook;
        }
        catch (Exception error)
        {
            Console.WriteLine($"[MobilePerfCalamity] Music event patch skipped: {error.Message}");
            return null;
        }
    }

    internal static bool TryPaceMusicEvent(ILContext il)
    {
        // Only the dedicated interlude watcher polls focus in a tight loop. Leave the game
        // thread's PostUpdateTime, track selection and pause compensation unchanged.
        if (il.Instrs.Any(i => i.Operand is MethodReference m && m.DeclaringType.FullName == "System.Threading.Thread"))
            return false;
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(MoveType.Before,
                i => i.OpCode == OpCodes.Call && i.Operand is MethodReference { Name: "get_CurrentEvent" },
                i => i.OpCode.Code is Code.Brtrue or Code.Brtrue_S,
                i => i.OpCode == OpCodes.Ldnull,
                i => i.OpCode == OpCodes.Call && i.Operand is MethodReference { Name: "set_EventTrackerThread" }))
            return false;
        var condition = cursor.Next!;
        if (condition.Next.Operand is not ILLabel { Target: { } body } ||
            !body.MatchLdsfld(typeof(Terraria.Main), nameof(Terraria.Main.instance)) ||
            !body.Next.MatchCallvirt(typeof(Microsoft.Xna.Framework.Game), "get_IsActive") ||
            il.Instrs.IndexOf(body) >= cursor.Index) return false;

        // All paths, including the skip branches in the pause logic, recheck the event after sleeping.
        cursor.Goto(condition, MoveType.AfterLabel);
        cursor.Emit(OpCodes.Ldc_I4, 16);
        cursor.Emit(OpCodes.Call, il.Import(typeof(Thread).GetMethod(nameof(Thread.Sleep), [typeof(int)])!));
        return true;
    }
}
