using MobileLauncher.Patches;
using System;
using System.Reflection;
using Terraria.ModLoader;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	private static void RegisterHEROsModViews()
	{
		if (ModLoader.TryGetMod("HEROsMod", out Mod hero)) {
			if (BuiltinPatchSettings.Flag("touch-herosmod", "searchKeyboard")) LoadHeroSearchFocus(hero);
			LoadHeroHotbar(hero);
			Type master = hero.Code.GetType("HEROsMod.UIKit.MasterView");
			FieldInfo root = master?.GetField("masterView", Flags);
			var api = RegisterLegacyView(hero, "HEROsMod.UIKit.UIView", "HerosMod: UI", () => new[] { ("masterView", root?.GetValue(null)) }, containerRoot: "masterView");
			LoadHeroPrefix(api, hero.Code.GetType("HEROsMod.HEROsModServices.PrefixWindow"));
		}
	}
}
