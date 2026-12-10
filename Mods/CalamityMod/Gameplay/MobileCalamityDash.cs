using System;
using System.Reflection;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileJoystick;

public sealed partial class MobileCalamityUiSystem
{
	internal const string DashKey = "CalamityMod/DashDoubleTapOverride";

	// Checked only on a touch press. Calamity routes both its own dash and vanilla dash equipment
	// through its keybind. With neither equipped, leave other mods' input paths available.
	internal static bool OwnsTouchDash(Player player) => player.dashType > 0
		|| MobileDashInput.HasEquippedDash(CalamityPlayer, "HasCustomDash");

	// Insert the touch edge at Calamity's manual-dash decision. The original method
	// then selects the horizontal direction, resets its timer and starts the shield dash.
	private void RegisterHorizontalDash(Assembly assembly)
	{
		Type direction = assembly.GetType("CalamityMod.Enums.DashDirection");
		if (direction?.IsEnum != true) return;
		var handler = calamityPlayerType?.GetMethod("HandleHorizontalDash", Flags, null, [direction.MakeByRefType(), typeof(bool)], null);
		if (handler?.ReturnType != typeof(bool) || handler.IsStatic) return;
		try {
			hooks.Add(new ILHook(handler, AddHorizontalTouchPress));
		} catch (Exception error) {
			MobileControlsSession.Logger.Warn("Could not enable Calamity's horizontal touch dash.", error);
		}
	}

	private static void AddHorizontalTouchPress(ILContext il)
	{
		var cursor = new ILCursor(il);
		// The native expression is hasKeyboardBinding && (DashHotkey.JustPressed | forceDash).
		cursor.GotoNext(MoveType.After, i => i.MatchCallOrCallvirt<ModKeybind>("get_JustPressed"),
			i => i.MatchLdarg(2), i => i.MatchOr());
		if (cursor.Next?.Operand is not ILLabel merge || cursor.Next.OpCode.FlowControl != FlowControl.Branch)
			throw new InvalidOperationException("Unrecognized Calamity manual dash decision.");
		cursor.Goto(merge.Target, MoveType.Before).MoveAfterLabels();
		cursor.EmitDelegate<Func<bool>>(() => MobileModKeybinds.WasTouchPressed(DashKey));
		cursor.Emit(OpCodes.Or);
	}

	private void RegisterOmnidirectionalDash(Assembly assembly)
	{
		Type direction = assembly.GetType("CalamityMod.Enums.DashDirection");
		if (direction?.IsEnum != true || Enum.GetUnderlyingType(direction) != typeof(int)) return;
		var handler = calamityPlayerType?.GetMethod("HandleOmnidirectionalDash", Flags, null, [direction.MakeByRefType()], null);
		var timer = calamityPlayerType?.GetField("dashTimeMod", Flags);
		if (handler?.ReturnType != typeof(bool) || handler.IsStatic || timer?.FieldType != typeof(int) || timer.IsStatic) return;
		try {
			string[] names = ["UpLeft", "Up", "UpRight", "Left", "Directionless", "Right", "DownLeft", "Down", "DownRight"];
			int[] directions = Array.ConvertAll(names, name => (int)Enum.Parse(direction, name));
			hooks.Add(new ILHook(handler, il => {
				var cursor = new ILCursor(il);
				var original = cursor.Next;
				cursor.EmitDelegate<Func<bool>>(() => MobileModKeybinds.WasTouchPressed(DashKey));
				cursor.Emit(OpCodes.Brfalse, original);
				cursor.Emit(OpCodes.Ldarg_1);
				cursor.Emit(OpCodes.Ldarg_0);
				cursor.EmitDelegate<Func<ModPlayer, int>>(owner => directions[TouchDashDirection(owner.Player)]);
				cursor.Emit(OpCodes.Stind_I4);
				cursor.Emit(OpCodes.Ldarg_0);
				cursor.Emit(OpCodes.Ldc_I4_0);
				cursor.Emit(OpCodes.Stfld, timer);
				cursor.Emit(OpCodes.Ldc_I4_1);
				cursor.Emit(OpCodes.Ret);
			}));
		} catch (Exception error) {
			MobileControlsSession.Logger.Warn("Could not enable Calamity's eight-way touch dash.", error);
		}
	}

	private void RegisterGodSlayerDash(Assembly assembly)
	{
		Type direction = assembly.GetType("CalamityMod.Enums.DashDirection");
		if (direction?.IsEnum != true) return;
		var handler = calamityPlayerType?.GetMethod("HandleGodSlayerDash", Flags, null, [direction.MakeByRefType()], null);
		var timer = calamityPlayerType?.GetField("dashTimeMod", Flags);
		if (handler?.ReturnType != typeof(bool) || handler.IsStatic || timer?.FieldType != typeof(int) || timer.IsStatic) return;
		try {
			hooks.Add(new ILHook(handler, il => {
				var cursor = new ILCursor(il);
				var skip = cursor.DefineLabel();
				cursor.EmitDelegate<Func<bool>>(() => MobileModKeybinds.WasTouchPressed(DashKey));
				cursor.Emit(OpCodes.Brfalse, skip);
				cursor.Emit(OpCodes.Ldarg_0);
				cursor.Emit(OpCodes.Ldc_I4_1);
				cursor.Emit(OpCodes.Stfld, timer);
				cursor.MarkLabel(skip);
			}));
		} catch (Exception error) {
			MobileControlsSession.Logger.Warn("Could not enable Calamity's God Slayer touch dash.", error);
		}
	}

	private static int TouchDashDirection(Player player)
	{
		int x = (player.controlRight ? 1 : 0) - (player.controlLeft ? 1 : 0);
		int y = (player.controlDown ? 1 : 0) - (player.controlUp ? 1 : 0);
		if (x == 0 && y == 0) x = Math.Abs(player.velocity.X) > .01f ? Math.Sign(player.velocity.X) : player.direction;
		if (y > 0 && x != 0) player.maxFallSpeed = 50f; // Same allowance as Calamity's diagonal downward taps.
		return (y + 1) * 3 + x + 1;
	}
}
