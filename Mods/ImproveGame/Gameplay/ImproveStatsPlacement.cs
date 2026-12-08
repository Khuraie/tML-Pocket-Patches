using System.Collections.Generic;
using Terraria.UI;
namespace MobileJoystick;
public partial class MobileInventorySystem
{
    private static bool IsImproveStatsLayer(GameInterfaceLayer layer) => layer.Name == "ImproveGame: Player Stats";

    private static void RaiseStatsLayer(List<GameInterfaceLayer> layers)
    {
        int stats = layers.FindIndex(IsImproveStatsLayer);
        int bag = layers.FindIndex(l => l.Name == "Vanilla: Inventory");
        if (stats < 0 || bag < 0 || stats > bag) return;
        var layer = layers[stats]; layers.RemoveAt(stats); layers.Insert(bag, layer);
    }
}
