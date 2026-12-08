using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameInput;
using Terraria.UI;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	private static Type fisherType, fisherSlotType;
	private static FieldInfo masterPinned, masterOpened;
	private static FieldInfo fisherPanel;
	private static Func<bool> masterHintVisible;
	private static Action<bool> setMasterHintVisible;

	private static void LoadImproveGame(Assembly assembly)
	{
		LoadImproveTouch(assembly);
		fisherType = assembly.GetType("ImproveGame.UI.Autofisher.AutofisherGUI");
		fisherPanel = fisherType?.GetField("basePanel", Flags);
		fisherSlotType = assembly.GetType("ImproveGame.UIFramework.UIElements.ModItemSlot");
		var master = assembly.GetType("ImproveGame.UI.MasterControl.MasterControlGUI");
		masterPinned = master?.GetField("Pinned", BindingFlags.Public | BindingFlags.Static);
		masterOpened = master?.GetField("Opened", BindingFlags.Public | BindingFlags.Static);
		var hint = assembly.GetType("ImproveGame.UI.MasterControl.PopupPanel")?.GetProperty("Visible", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
		if (hint?.PropertyType == typeof(bool) && hint.GetMethod != null && hint.SetMethod != null) {
			masterHintVisible = hint.GetMethod.CreateDelegate<Func<bool>>();
			setMasterHintVisible = hint.SetMethod.CreateDelegate<Action<bool>>();
		}
	}

	private static void DismissBoundMasterControlHint()
	{
		if (masterHintVisible == null || Main.gameMenu || !masterHintVisible()) return;
		if (ImproveGameKeybinds.HasTouchMasterControl(MobileJoystickLayout.GetCustomPreset(MobileJoystickConfig.Instance)))
			setMasterHintVisible(false);
	}

	internal static void PinTouchMasterControl()
	{
		if (masterPinned?.FieldType != typeof(bool) || masterOpened?.FieldType != typeof(bool) || (bool)masterPinned.GetValue(null)) return;
		// ImproveGame toggles Opened itself in ProcessTriggers, after our input pass.
		masterOpened.SetValue(null, false);
		masterPinned.SetValue(null, true);
	}

	internal static bool FisherOpen => fisherType != null && (drawingImprovePanels.Exists(IsFisher) || visibleImprovePanels.Exists(IsFisher));
	private static bool IsFisher((UIElement Root, float Scale, string Name) panel) => panel.Root.GetType() == fisherType;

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

	internal static UIElement FisherSlotAt(Vector2 position, out Vector2 uiPosition)
	{
		uiPosition = default;
		if (fisherSlotType == null) return null;
		var panel = drawingImprovePanels.Find(IsFisher);
		if (panel.Root == null) panel = visibleImprovePanels.Find(IsFisher);
		if (panel.Root == null) return null;
		uiPosition = position / panel.Scale;
		for (var element = panel.Root.GetElementAt(uiPosition); element != null; element = element.Parent)
			if (element.GetType() == fisherSlotType) return element;
		return null;
	}

	internal static UIElement FisherSlotAt(Vector2 position) => FisherSlotAt(position, out _);

	private static void UnloadImproveGame()
	{
		improveTouchHook?.Dispose();
		improveTouchHook = null;
		ResetImproveTouchPointer();
		masterHintVisible = null;
		setMasterHintVisible = null;
		masterPinned = masterOpened = null;
		fisherPanel = null;
		fisherType = fisherSlotType = null;
	}
}
