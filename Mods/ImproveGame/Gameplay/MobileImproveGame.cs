using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.GameInput;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	private static ILHook burstMenuHook;
	private delegate void AdjustMenuCenter(ref int x, ref int y);
	private static Type fisherType;
	private static FieldInfo fisherPanel;
	private static Func<bool> masterHintVisible;
	private static Action<bool> setMasterHintVisible;

	private static void FindImproveGameLayout()
	{
		if (!ModLoader.TryGetMod("ImproveGame", out var mod)) return;
		MobileModKeybinds.HoldableRadialKeys.Add(ImproveGameKeybinds.MasterControl);
		var assembly = mod.Code;
		var open = assembly.GetType("ImproveGame.UI.BurstGUI")?.GetMethod("Open", Flags, Type.EmptyTypes);
		if (open != null) {
			try { burstMenuHook = new ILHook(open, PatchBurstMenuCenter); }
			catch (Exception error) { MobileControlsSession.Logger.Warn("Could not center the ImproveGame wand menu on the touch cursor.", error); }
		}
		fisherType = assembly.GetType("ImproveGame.UI.Autofisher.AutofisherGUI");
		fisherPanel = fisherType?.GetField("basePanel", Flags);
		RegisterBagStorage(fisherType, assembly.GetType("ImproveGame.UIFramework.UIElements.ModItemSlot"), wholeBagStack: true, returnOverflow: false);
		RegisterBagStorage(assembly.GetType("ImproveGame.UI.BigBagGUI"), assembly.GetType("ImproveGame.UIFramework.SUIElements.BigBagItemSlot"), wholeBagStack: false, returnOverflow: true);
		RegisterItemSearch(assembly);
		var hint = assembly.GetType("ImproveGame.UI.MasterControl.PopupPanel")?.GetProperty("Visible", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
		if (hint?.PropertyType == typeof(bool) && hint.GetMethod != null && hint.SetMethod != null) {
			masterHintVisible = hint.GetMethod.CreateDelegate<Func<bool>>();
			setMasterHintVisible = hint.SetMethod.CreateDelegate<Action<bool>>();
		}
	}

	private static void PatchBurstMenuCenter(ILContext il)
	{
		var cursor = new ILCursor(il);
		int x = -1, y = -1;
		if (!cursor.TryGotoNext(MoveType.After, i => i.MatchLdloca(out x), i => i.MatchLdloca(out y),
			i => i.OpCode == OpCodes.Call && i.Operand is MethodReference { Name: "TransformToUIPosition" } method
				&& method.Parameters.Count == 2 && method.Parameters[0].ParameterType.FullName == "System.Int32&"
				&& method.Parameters[1].ParameterType.FullName == "System.Int32&")) {
			MobileControlsSession.Logger.Warn("Could not locate the ImproveGame wand menu center.");
			return;
		}
		cursor.Emit(OpCodes.Ldloca, il.Body.Variables[x]);
		cursor.Emit(OpCodes.Ldloca, il.Body.Variables[y]);
		cursor.EmitDelegate<AdjustMenuCenter>(CenterBurstMenu);
	}

	private static void CenterBurstMenu(ref int x, ref int y)
	{
		if (!MobileJoystickInput.EnabledThisFrame || !MobileTouchInput.UsingTouch || PlayerInput.UsingGamepad) return;
		Vector2? screen = MobileJoystickInput.AimOnlyWorld && !MobileJoystickInput.InteractDragging ? MobileJoystickInput.AimOnlyCursor
			: MobileJoystickInput.ShowTouchCrosshair ? MobileJoystickInput.TouchCrosshairPosition : MobileJoystickInput.DrawnCursor;
		if (screen is not { } center) return;
		// The HUD cursor is already in screen pixels. Only the mod layer scale applies here.
		float scale = MobileUiScale.ModLayerScale;
		x = (int)MathF.Round(center.X / scale);
		y = (int)MathF.Round(center.Y / scale);
	}

	private static void DismissBoundMasterControlHint()
	{
		if (masterHintVisible == null || Main.gameMenu || !masterHintVisible()) return;
		if (ImproveGameKeybinds.HasTouchMasterControl(MobileJoystickLayout.GetCustomPreset(MobileJoystickConfig.Instance)))
			setMasterHintVisible(false);
	}

	private static void PlaceFisherBelowBag(UIElement root)
	{
		if (root.GetType() != fisherType || fisherPanel?.GetValue(root) is not UIElement panel) return;
		float offset = 0;
		if (MobileInventorySystem.Active) {
			var layout = new MobileInventoryLayout(PlayerInput.RealScreenWidth, PlayerInput.RealScreenHeight);
			float gap = 4 * layout.Scale;
			float bagBottom = layout.PlacedBounds(MobileInterfaceRegion.InventoryItems).Bottom;
			float top = panel.Top.Pixels;
			float maxTop = (layout.SafeViewport.Bottom - gap) / Main.UIScale - panel.Height.Pixels;
			offset = Math.Max(0, Math.Min((bagBottom + gap) / Main.UIScale, maxTop) - top);
		}
		if (root.Top.Pixels == offset) return;
		root.Top.Pixels = offset;
		root.Recalculate();
	}

	private static void UnloadImproveGame()
	{
		burstMenuHook?.Dispose();
		burstMenuHook = null;
		MobileModKeybinds.HoldableRadialKeys.Remove(ImproveGameKeybinds.MasterControl);
		masterHintVisible = null;
		setMasterHintVisible = null;
		fisherPanel = null;
		fisherType = null;
	}
}
