using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	internal static UIElement BigBagSlotAt(Vector2 position, out Vector2 uiPosition)
	{
		uiPosition = default;
		// Layers still to draw sit above those already drawn. Use their last known order.
		for (int pass = 0; pass < 2; pass++) {
			var panels = pass == 0 ? visibleImprovePanels : drawingImprovePanels;
			for (int i = panels.Count - 1; i >= 0; i--) {
				var panel = panels[i];
				if (pass == 0 && DrewRoot(panel.Root) || improveEnabled?.Invoke(panel.Root) != true
					|| improveNotSelectable?.Invoke(panel.Root) != false) continue;
				uiPosition = position / panel.Scale;
				var hit = panel.Root.GetElementAt(uiPosition);
				if (hit == null || hit == panel.Root || IsViewportContainer(hit, panel.Root, panel.Scale)) continue;
				if (panel.Root.GetType().FullName == "ImproveGame.UI.BigBagGUI"
					&& hit.GetType().FullName == "ImproveGame.UIFramework.SUIElements.BigBagItemSlot") return hit;
				return null;
			}
		}
		return null;
	}
}

public partial class MobileInventorySystem
{
	[DropTarget("ImproveGame", 20)]
	private bool TryTransferToBigBag(Vector2 dropPosition)
	{
		var slot = MobileExternalUiSystem.BigBagSlotAt(dropPosition, out var uiPosition);
		if (slot == null) return false;
		var source = dragSource.Value;
		if (source.Locked || !ReferenceEquals(source.Items, Main.LocalPlayer.inventory)
			|| !ReferenceEquals(source.Item, dragItem) || source.Item.IsAir || source.Item.stack != dragStack
			|| source.Item.type != dragType || source.Item.prefix != dragPrefix || !Main.mouseItem.IsAir
			|| !Main.LocalPlayer.ItemTimeIsZero || Main.LocalPlayer.itemAnimation != 0) return true;

		int oldOverride = Main.cursorOverride;
		try {
			Main.cursorOverride = 0;
			if (dragAmount > 0 && dragAmount < source.Item.stack)
				Main.mouseItem = ItemLoader.TransferWithLimit(source.Item, dragAmount);
			else
				NativeTouchClick(() => ItemSlot.LeftClick(source.Items, source.Context, source.Index));
			if (Main.mouseItem.IsAir) return true;
			var evt = new UIMouseEvent(slot, uiPosition);
			try {
				// Runs the mod's slot interaction and its OnLeftMouseDown multiplayer sync.
				slot.LeftMouseDown(evt);
			} finally {
				slot.LeftMouseUp(evt);
			}
		} finally {
			Main.cursorOverride = 0;
			try {
				// Return overflow or the swapped item to the source when it fits. A split
				// can leave an incompatible item for the rest of the inventory or cursor.
				if (!Main.mouseItem.IsAir && source.Accepts(Main.mouseItem)
					&& (source.Item.IsAir || source.Item.type == Main.mouseItem.type && source.Item.prefix == Main.mouseItem.prefix
						&& ItemLoader.CanStack(source.Item, Main.mouseItem)))
					NativeTouchClick(() => ItemSlot.LeftClick(source.Items, source.Context, source.Index));
				if (!Main.mouseItem.IsAir)
					Main.mouseItem = Main.LocalPlayer.GetItem(Main.myPlayer, Main.mouseItem, GetItemSettings.InventoryUIToInventorySettingsShowAsNew);
			} finally {
				Main.cursorOverride = oldOverride;
			}
		}
		Recipe.FindRecipes();
		return true;
	}
}
