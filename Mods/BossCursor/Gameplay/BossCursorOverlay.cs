using MobileLauncher.Patches;
using Terraria.UI;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	// The cursor arrows cover the viewport but do not accept touch input.
	private static bool IsBossCursorOverlay(UIState state) => BuiltinPatchSettings.Flag("touch-bosscursor", "passThrough") && state?.GetType().FullName == "BossCursor.UI.UiCursor";
}
