using Terraria.ModLoader;

namespace MobileJoystick;

internal static partial class MobileWorldInteraction
{
	private static bool IsCalamityBatteryMachine(ushort tileType) => TileLoader.GetTile(tileType)?.FullName is
		"CalamityMod/ChargingStation" or "CalamityMod/PowerCellFactory";
}
