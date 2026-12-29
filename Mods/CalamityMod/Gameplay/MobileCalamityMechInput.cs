using Terraria;
using Terraria.ModLoader;

namespace MobileJoystick;

public sealed class MobileCalamityMechInput : MobileSystem
{
	private static int mechType;

	private static bool HasActiveMech() => mechType > 0 && Main.LocalPlayer.ownedProjectileCounts[mechType] > 0;

	public override void PostSetupContent()
	{
		if (Main.dedServ || !ModContent.TryFind("CalamityMod", "GiantIbanRobotOfDoom", out ModProjectile mech)) return;
		mechType = mech.Type;
		MobileWorldInteraction.InteractOnPressOnly.Add(HasActiveMech);
	}

	public override void Unload()
	{
		MobileWorldInteraction.InteractOnPressOnly.Remove(HasActiveMech);
		mechType = 0;
	}
}
