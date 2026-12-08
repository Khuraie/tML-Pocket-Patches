using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input.Touch;
using Terraria;
using Terraria.GameInput;
using Terraria.ModLoader;

namespace MobileJoystick;

internal static partial class MobileWorldInteraction
{
	private static bool IsCalamityBatteryMachine(ushort tileType) => TileLoader.GetTile(tileType)?.FullName is
		"CalamityMod/ChargingStation" or "CalamityMod/PowerCellFactory";

	private static int machineFinger = NoContact;
	private static bool machinePressHandled;
	private static bool trackpadDown;
	private const int MachineTrackpadId = int.MaxValue;
	private static bool TryTouchBatteryMachine(Player player, Point tile)
	{
		if (!WorldGen.InWorld(tile.X, tile.Y, 10)) return false;
		Tile block = Main.tile[tile.X, tile.Y];
		if (!block.HasTile || !IsCalamityBatteryMachine(block.TileType)) return false;
		if (!player.dead && !player.CCed && !player.noBuilding && player.IsInTileInteractionRange(tile.X, tile.Y, Terraria.DataStructures.TileReachCheckSettings.Simple)) {
			TileLoader.RightClick(tile.X, tile.Y);
			if (Main.playerInventory) MobileInventorySystem.OpenedFromControl();
		}
		player.controlUseTile = player.controlUseItem = false;
		player.releaseUseTile = Main.mouseRightRelease = false;
		SuppressLeftTrigger();
		return true;
	}

	// Poll after inventory and control ownership are established, before gameplay may pause.
	private static bool UpdateBatteryMachinePress()
	{
		bool held = false;
		Vector2 pointer = default;
		bool padPressed = MobileTrackpad.Enabled && MobileTrackpad.ReadPointer(ref pointer);
		bool padStart = padPressed && !trackpadDown;
		trackpadDown = padPressed;
		if (MobileJoystickInput.AimStickHeld) return false;
		if (MobileTrackpad.Enabled) {
			if (padStart && Accept(pointer)) { machineFinger = MachineTrackpadId; return true; }
			held = machineFinger == MachineTrackpadId && padPressed;
		}
		else foreach (var contact in MobileJoystickInput.ActiveContacts) {
			if (contact.Id == machineFinger) { held = !contact.IsReleased; continue; }
			if (contact.State != TouchLocationState.Pressed || MobileJoystickInput.ContactBelongsToControl(contact)) continue;
			if (!Accept(contact.Position)) continue;
			machineFinger = contact.Id;
			return true;
		}
		if (held) return true;
		bool releasing = machineFinger != NoContact;
		machineFinger = NoContact;
		return releasing;

		bool Accept(Vector2 p) {
			if (p.X < 0 || p.Y < 0 || p.X >= PlayerInput.RealScreenWidth || p.Y >= PlayerInput.RealScreenHeight
				|| MobileInventorySystem.BlocksControl(p) || MobileNativeInventorySlots.Contains(p)
				|| MobileExternalUiSystem.BlocksInventory(p) || MobileChatSystem.BlocksControl(p)
				|| MobileCalamityUiSystem.IsMachineSlot(p) || MobileInventorySystem.HasItemGesture) return false;
			if (MobileMinimapSystem.TouchBounds().Contains(p.ToPoint())) return false;
			if (!TryTouchBatteryMachine(Main.LocalPlayer, ToWorld(p).ToTileCoordinates())) return false;
			MobileInventorySystem.ConsumeMachineWorldUse();
			return true;
		}
	}
}
