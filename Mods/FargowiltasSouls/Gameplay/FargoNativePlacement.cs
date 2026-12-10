using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameInput;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

public partial class MobileInventorySystem
{
	// The toggler's fixed 658-unit panel can exceed a phone's logical screen height.
	// Keep the preset strip on screen by shortening the native scrolling list.
	private sealed class FargoVerticalFit
	{
		private UIElement element;
		private StyleDimension original;
		private bool adjustTop;

		public void Fit(UIElement target, float reduction, bool moveTop = false)
		{
			if (element != target) {
				Restore();
				element = target;
				original = moveTop ? target.Top : target.Height;
				adjustTop = moveTop;
			}
			float value = Math.Max(1, original.Pixels - reduction);
			if (adjustTop) element.Top.Set(value, original.Percent);
			else element.Height.Set(value, original.Percent);
		}

		public void Restore()
		{
			if (element == null) return;
			if (adjustTop) element.Top = original;
			else element.Height = original;
			element = null;
		}
	}

	// Store one snapshot per role. Fargo recreates children on activation/open.
	private sealed class FargoPlacement
	{
		public UIElement Element;
		public UserInterface Interface;
		private StyleDimension left, top;

		public void Move(UserInterface ui, UIElement element, Vector2 position)
		{
			if (Element != element) {
				Restore();
				Element = element;
				Interface = ui;
				left = element.Left;
				top = element.Top;
			}
			position -= element.Parent.GetInnerDimensions().Position();
			if (element.Left.Percent == 0 && element.Top.Percent == 0 && element.Left.Pixels == position.X && element.Top.Pixels == position.Y) return;
			element.Left.Set(position.X, 0);
			element.Top.Set(position.Y, 0);
			element.Recalculate(); // Includes IconHighlight, the wrench's actual click target.
		}

		public void Restore()
		{
			if (Element == null) return;
			Element.Left = left;
			Element.Top = top;
			if (Element.Parent != null) Element.Recalculate();
			Element = null;
			Interface = null;
		}

		public bool Hit(Vector2 point) => Element?.Parent is UIState state && Interface.CurrentState == state && Element.ContainsPoint(point);
	}

	private FieldInfo modeField, wrenchField, flashField, modeDragging, difficultyPanel, togglePanel, skillPanel, skillHandle, skillDragging;
	private readonly FargoPlacement modePlace = new(), wrenchPlace = new(), flashPlace = new(), difficultyPlace = new(), togglePlace = new(), skillPlace = new();
	private readonly FargoVerticalFit[] toggleFit = [new(), new(), new(), new(), new()];
	private FieldInfo[] toggleParts;
	private UIElement fittedPanel;
	private float fittedHeight;
	private bool fargoLayoutHooked;

	private void RestoreToggleSize()
	{
		foreach (var part in toggleFit) part.Restore();
		fittedPanel?.Recalculate();
		fittedPanel = null;
	}

	private void FitToggle(UIState state, UIElement panel, float availableHeight)
	{
		if (fittedPanel == panel && fittedHeight == availableHeight) return;
		RestoreToggleSize();
		float reduction = panel.Height.Pixels - Math.Max(128, availableHeight);
		if (reduction <= 0) return;
		var elements = new UIElement[toggleParts.Length];
		for (int i = 0; i < elements.Length; i++) {
			if (toggleParts[i]?.GetValue(state) is not UIElement part) return;
			elements[i] = part;
		}
		for (int i = 0; i < elements.Length; i++) toggleFit[i].Fit(elements[i], reduction, moveTop: i == elements.Length - 1);
		panel.Recalculate();
		fittedPanel = panel;
		fittedHeight = availableHeight;
	}

	private void LoadFargoLayout()
	{
		if (Main.dedServ || fargoLayoutHooked || !ModLoader.TryGetMod("FargowiltasSouls", out var mod)) return;
		const string ns = "FargowiltasSouls.Content.UI.";
		FieldInfo Element(string type, string field) {
			var member = mod.Code.GetType(ns + type)?.GetField(field, BindingFlags.Instance | BindingFlags.Public);
			return member != null && typeof(UIElement).IsAssignableFrom(member.FieldType) ? member : null;
		}
		modeField = Element("SoulTogglerButton", "OncomingMutant");
		static FieldInfo DragLatch(FieldInfo owner) {
			var field = owner?.FieldType.GetField("dragging", BindingFlags.Instance | BindingFlags.Public);
			return field?.FieldType == typeof(bool) && !field.IsInitOnly ? field : null;
		}
		modeDragging = DragLatch(modeField);
		skillHandle = Element("ActiveSkillMenu", "DragPanel");
		skillDragging = DragLatch(skillHandle);
		wrenchField = Element("SoulTogglerButton", "Icon");
		flashField = Element("SoulTogglerButton", "IconFlash");
		difficultyPanel = Element("DifficultySelectionMenu", "BackPanel");
		togglePanel = Element("SoulToggler", "BackPanel");
		toggleParts = [togglePanel, Element("SoulToggler", "InnerPanel"), Element("SoulToggler", "Scrollbar"),
			Element("SoulToggler", "ToggleList"), Element("SoulToggler", "PresetPanel")];
		skillPanel = Element("ActiveSkillMenu", "BackPanel");
		On_UserInterface.Update += UpdateFargoPlacement;
		On_UserInterface.Draw += DrawFargoPlacement;
		fargoLayoutHooked = true;
	}

	private void UnloadFargoLayout()
	{
		if (!fargoLayoutHooked) return;
		On_UserInterface.Update -= UpdateFargoPlacement;
		On_UserInterface.Draw -= DrawFargoPlacement;
		RestoreToggleSize(); toggleParts = null;
		modePlace.Restore(); wrenchPlace.Restore(); flashPlace.Restore();
		difficultyPlace.Restore(); togglePlace.Restore(); skillPlace.Restore();
		modeField = wrenchField = flashField = modeDragging = difficultyPanel = togglePanel = skillPanel = skillHandle = skillDragging = null;
		fargoLayoutHooked = false;
	}

	internal static bool FargoNativeHit(Vector2 screenPoint)
	{
		var system = Instance;
		if (system?.fargoLayoutHooked != true || !Active) return false;
		var point = screenPoint / Math.Max(.01f, MobileUiScale.EffectiveModScale);
		return system.modePlace.Hit(point) || system.wrenchPlace.Hit(point) || system.difficultyPlace.Hit(point)
			|| system.togglePlace.Hit(point) || system.skillPlace.Hit(point);
	}

	private void UpdateFargoPlacement(On_UserInterface.orig_Update orig, UserInterface ui, GameTime time)
	{
		bool placed = PlaceFargo(ui); // UserInterface dispatches clicks before calling UIState.Update.
		orig(ui, time);
		if (placed) PlaceFargo(ui); // The mode widget reapplies its config coordinates during Update.
	}

	private void DrawFargoPlacement(On_UserInterface.orig_Draw orig, UserInterface ui, SpriteBatch batch, GameTime time)
	{
		PlaceFargo(ui); // Covers opening between update and draw, or a changed resolution/UI scale.
		orig(ui, batch, time);
	}

	private bool PlaceFargo(UserInterface ui)
	{
		var state = ui.CurrentState;
		if (state == null) return false;
		var type = state.GetType();
		bool buttons = type == modeField?.DeclaringType || type == wrenchField?.DeclaringType;
		FieldInfo panelField = type == difficultyPanel?.DeclaringType ? difficultyPanel : type == togglePanel?.DeclaringType ? togglePanel
			: type == skillPanel?.DeclaringType ? skillPanel : null;
		if (!buttons && panelField == null) return false;
		var panelPlace = panelField == difficultyPanel ? difficultyPlace : panelField == togglePanel ? togglePlace : skillPlace;
		if (!Active) {
			if (buttons) { modePlace.Restore(); wrenchPlace.Restore(); flashPlace.Restore(); }
			else {
				if (panelField == togglePanel) RestoreToggleSize();
				panelPlace.Restore();
			}
			return false;
		}
		var inventory = new MobileInventoryLayout(PlayerInput.RealScreenWidth, PlayerInput.RealScreenHeight);
		float scale = Math.Max(.01f, Main.UIScale);
		if (buttons) {
			void Center(FieldInfo member, FargoPlacement place, int slot) {
				if (member?.GetValue(state) is not UIElement element || element.Parent != state) return;
				var cell = CoinAmmoUtilitySlot(inventory, slot);
				place.Move(ui, element, cell.Center.ToVector2() / scale - new Vector2(element.Width.Pixels, element.Height.Pixels) / 2f);
				// Fargo starts a config-saving drag on left-down. Its right-click difficulty handler is independent.
				if (member == modeField && modeDragging?.GetValue(element) is true) modeDragging.SetValue(element, false);
			}
			Center(modeField, modePlace, 0);
			Center(wrenchField, wrenchPlace, 1);
			Center(flashField, flashPlace, 1);
		} else if (panelField.GetValue(state) is UIElement panel && panel.Parent == state) {
			if (panelField == togglePanel) FitToggle(state, panel, inventory.SafeViewport.Height / scale);
			var row = Rectangle.Union(CoinAmmoUtilitySlot(inventory, 0), CoinAmmoUtilitySlot(inventory, 2));
			var position = InventoryPanelPosition(inventory.SafeViewport, row, panel.Width.Pixels * scale, panel.Height.Pixels * scale, scale);
			panelPlace.Move(ui, panel, position / scale);
			if (panelField == skillPanel && skillHandle?.GetValue(state) is UIElement handle && skillDragging?.GetValue(handle) is true)
				skillDragging.SetValue(handle, false);
		}
		return true;
	}
}
