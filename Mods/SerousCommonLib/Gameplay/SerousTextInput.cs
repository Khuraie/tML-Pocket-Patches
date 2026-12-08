using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria.ModLoader;

namespace MobileJoystick;

internal sealed class SerousTextInput : MobileSystem
{
	private ILHook inputHook;
	private delegate bool ReadCharacter(Queue<char> queue, out char character, StringBuilder text, ref int cursor);

	public override void PostSetupContent()
	{
		if (!ModLoader.TryGetMod("SerousCommonLib", out var mod)) return;
		var ime = mod.Code.GetType("SerousCommonLib.API.Input.RawTextIME");
		var controller = mod.Code.GetType("SerousCommonLib.API.Input.ITextInputController");
		if (ime == null || controller == null) return;
		var handle = ime.GetMethod("Handle", BindingFlags.Public | BindingFlags.Static, null,
			new[] { typeof(StringBuilder), typeof(int).MakeByRefType(), controller }, null);
		if (handle == null) return;
		try {
			inputHook = new ILHook(handle, PatchInput);
		}
		catch (Exception error) {
			MobileControlsSession.Logger.Warn("Could not enable SerousCommonLib soft keyboard deletion.", error);
		}
	}

	private static void PatchInput(ILContext il)
	{
		var cursor = new ILCursor(il);
		if (!cursor.TryGotoNext(i => i.MatchCallvirt(typeof(Queue<char>), "TryDequeue"))) {
			MobileControlsSession.Logger.Warn("Could not locate the SerousCommonLib text input queue.");
			return;
		}
		cursor.Remove();
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.EmitDelegate<ReadCharacter>(ReadSoftBackspace);
	}

	// This queue is read only on the library's text-input path. Held hardware
	// backspace, shortcuts, cursor movement and character filtering stay upstream.
	private static bool ReadSoftBackspace(Queue<char> queue, out char character, StringBuilder text, ref int cursor)
	{
		while (queue.TryDequeue(out character)) {
			if (character != '\b') return true;
			if (cursor == 0) continue;
			// SDLInputConnection emits one backspace per removed Unicode code point.
			int start = cursor - 1;
			if (start > 0 && char.IsSurrogatePair(text[start - 1], text[start])) start--;
			text.Remove(start, cursor - start);
			cursor = start;
		}
		return false;
	}

	public override void Unload() => inputHook?.Dispose();
}
