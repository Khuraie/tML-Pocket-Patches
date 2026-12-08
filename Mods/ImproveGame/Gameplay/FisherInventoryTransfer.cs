using Microsoft.Xna.Framework;
using Terraria;
using Terraria.UI;

namespace MobileJoystick;

public partial class MobileInventorySystem
{
	private bool TryTransferToFisher(Vector2 dropPosition)
	{
		var held = dragSource.Value;
		if (dragging && MobileExternalUiSystem.FisherOpen && !held.Locked && held.Context == ItemSlot.Context.InventoryItem
			&& ReferenceEquals(held.Items, Main.LocalPlayer.inventory) && dragAmount == 0 && Main.mouseItem.IsAir
			&& Main.LocalPlayer.ItemTimeIsZero && Main.LocalPlayer.itemAnimation == 0) {
			var destination = MobileExternalUiSystem.FisherSlotAt(dropPosition, out var uiPosition);
			if (destination != null) {
				TransferToFisher(held, destination, uiPosition);
				dragSource = null;
				dragging = false;
				CloseRecipeDetails();
				return true;
			}
		}
		return false;
	}

	private void TransferToFisher(InventoryGestureSlot source, UIElement destination, Vector2 uiPosition)
	{
		int previousOverride = Main.cursorOverride;
		try {
			Main.cursorOverride = 0;
			NativeTouchClick(() => ItemSlot.LeftClick(source.Items, source.Context, source.Index));
			if (destination == null || Main.mouseItem.IsAir) return;
			try {
				// The mod owns slot restrictions, stacking, tile updates and multiplayer sync.
				destination.LeftMouseDown(new UIMouseEvent(destination, uiPosition));
			} finally {
				if (!Main.mouseItem.IsAir && source.Item.IsAir)
					NativeTouchClick(() => ItemSlot.LeftClick(source.Items, source.Context, source.Index));
			}
		} finally {
			Main.cursorOverride = previousOverride;
		}
	}
}
