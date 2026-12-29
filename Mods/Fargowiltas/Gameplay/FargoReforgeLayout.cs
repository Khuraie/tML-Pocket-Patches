using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameInput;
using Terraria.UI;

namespace MobileJoystick;

public partial class MobileInventorySystem
{
	private FieldInfo fargoReforgePanel, fargoReforgeSlot;
	private readonly FargoPlacement reforgePlace = new(), reforgeSlotPlace = new();

	private void BindFargoReforge(Assembly mutant)
	{
		RestoreFargoReforge();
		fargoReforgePanel = fargoReforgeSlot = null;
		var state = mutant?.GetType("Fargowiltas.Common.Systems.AutoReforgeUI");
		if (state == null || !typeof(UIState).IsAssignableFrom(state)) return;
		const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
		var panel = state.GetField("BackPanel", flags);
		var slot = state.GetField("ItemSlotPanel", flags);
		if (panel == null || slot == null || !typeof(UIElement).IsAssignableFrom(panel.FieldType)
			|| !typeof(UIElement).IsAssignableFrom(slot.FieldType)) return;
		fargoReforgePanel = panel;
		fargoReforgeSlot = slot;
	}

	// Fargo intercepts the NPC button before Terraria sets InReforgeMenu.
	private bool FargoReforgeVisible => reforgePlace.Element?.Parent is UIState state
		&& reforgePlace.Interface.CurrentState == state && reforgeSlotPlace.Element?.Parent == state;

	private void RestoreFargoReforge()
	{
		reforgePlace.Restore();
		reforgeSlotPlace.Restore();
	}

	private bool PlaceFargoReforge(UserInterface ui, UIState state)
	{
		if (!Active || fargoReforgePanel.GetValue(state) is not UIElement panel || panel.Parent != state
			|| fargoReforgeSlot.GetValue(state) is not UIElement slot || slot.Parent != state) {
			RestoreFargoReforge();
			return false;
		}
		var inventory = new MobileInventoryLayout(PlayerInput.RealScreenWidth, PlayerInput.RealScreenHeight);
		float scale = Math.Max(.01f, Main.UIScale);
		var size = panel.GetOuterDimensions();
		// The savings text starts 70 UI units above the panel. The item slot is
		// a sibling of the panel, while the hammer and prefix list are its children.
		var position = inventory.ReforgeWindowPosition(new Vector2(size.Width, size.Height + 70), scale);
		position.Y += 70;
		reforgePlace.Move(ui, panel, position);
		reforgeSlotPlace.Move(ui, slot, position + new Vector2(6));
		return true;
	}
}
