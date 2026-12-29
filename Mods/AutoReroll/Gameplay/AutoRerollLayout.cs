using Terraria.ModLoader;

namespace MobileJoystick;

internal sealed class AutoRerollLayout : MobileSystem
{
    public override void PostSetupContent()
    {
        if (!ModLoader.TryGetMod("AutoReroll", out var mod)) return;
        MobileControlsSession.Get<MobileInventorySystem>().RegisterReforgePanel(
            mod.Code.GetType("GadgetBox.GadgetUI.ReforgeMachineUI"),
            mod.Code.GetType("GadgetBox.GadgetUI.UIReforgePanel"));
    }
}
