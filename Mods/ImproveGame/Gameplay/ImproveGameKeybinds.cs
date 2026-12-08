using System.Linq;
using Terraria.GameInput;

namespace MobileJoystick;

internal static class ImproveGameKeybinds
{
    private const string MasterControl = "ImproveGame/MasterControl";

    internal static bool HasTouchMasterControl(MobileCustomPreset preset)
    {
        if (preset?.Controls == null) return false;
        foreach (var control in preset.Controls) {
            var launcher = control.Launcher;
            if (launcher != null) {
                if (!launcher.Flag("isVisible", true)) continue;
                if (launcher.Type == "button" && HasMasterTrigger(launcher.String("keycode"), -1)) return true;
                if (launcher.Type == "radialmenu" && launcher.Data["sectors"] is Newtonsoft.Json.Linq.JArray sectors) {
                    int count = (int)launcher.Number("sectorCount", 8);
                    for (int i = 0; i < sectors.Count && i < count; i++)
                        if (HasMasterTrigger((string)sectors[i]?["keycode"], i)) return true;
                }
            } else if (control.Kind == MobileCustomControlKind.Button) {
                if (control.Action == MobileControlAction.ModKeybind && HasMasterKey(control.ModKeybind, -1)) return true;
            } else if (control.Kind == MobileCustomControlKind.RadialMenu && control.RadialActions != null && control.RadialModKeybinds != null) {
                for (int i = 0; i < 4 && i < control.RadialActions.Count && i < control.RadialModKeybinds.Count; i++)
                    if (control.RadialActions[i] == MobileControlAction.ModKeybind && HasMasterKey(control.RadialModKeybinds[i], i)) return true;
            }
            bool HasMasterKey(string primary, int slot) => primary == MasterControl || control.AdditionalKeys(slot)?.Contains(MasterControl) == true;
            bool HasMasterTrigger(string code, int slot) => MobileModKeybinds.IsModTrigger(code) && HasMasterKey(code[8..], slot);
        }
        return false;
    }

    // Slot order matches the four directions in the radial editor.
    private static readonly string[] improveGameRadial = {
        "ImproveGame/MasterControl", "ImproveGame/HugeInventory",
        "ImproveGame/BuffTracker", "ImproveGame/QuickShimmerGUI"
    };

    internal static bool CanApplyImproveGameRadial(MobileCustomControl control) =>
        control.Kind == MobileCustomControlKind.RadialMenu &&
        control.RadialActions.All(action => action == MobileControlAction.Unbound) &&
        improveGameRadial.All(PlayerInput.Triggers.Current.KeyStatus.ContainsKey);

    internal static void ApplyImproveGameRadial(MobileCustomControl control)
    {
        control.RadialActions = Enumerable.Repeat(MobileControlAction.ModKeybind, improveGameRadial.Length).ToList();
        control.RadialModKeybinds = improveGameRadial.ToList();
        control.RadialAdditionalModKeybinds = null;
    }

    internal static void OnTouchPress(string binding)
    {
        if (binding == "ImproveGame/MasterControl") MobileExternalUiSystem.PinTouchMasterControl();
    }
}
