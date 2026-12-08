using System.Collections.Generic;
using Terraria.UI;

namespace MobileJoystick;

public partial class MobileInventorySystem
{
    private static bool IsFargoInventoryPanel(GameInterfaceLayer layer) =>
        layer.Name is "Fargos: Difficulty Selection Menu" or "Fargos: Soul Toggler" or "Fargos: Active Skill Menu";

    private static bool IsFargoInventoryButton(GameInterfaceLayer layer) => layer.Name == "Fargos: Soul Toggler Toggler";
}
