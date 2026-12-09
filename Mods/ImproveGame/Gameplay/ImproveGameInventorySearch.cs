using System.Reflection;
using Terraria;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	private static void RegisterItemSearch(Assembly assembly)
	{
		var panel = assembly.GetType("ImproveGame.UI.ItemSearcher.ItemSearcherGUI");
		var field = assembly.GetType("ImproveGame.UIFramework.SUIElements.SUIEditableText");
		var bar = assembly.GetType("ImproveGame.UIFramework.SUIElements.SUISearchBar");
		var setText = bar?.GetMethod("SetText", [typeof(string)]);
		if (panel == null || field == null || setText == null) return;
		itemSearchTargets[panel] = new(field, bar, (parent, item) => setText.Invoke(parent, [Lang.GetItemNameValue(item.type)]));
	}
}
