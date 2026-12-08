using Microsoft.Xna.Framework;
using Terraria;
using Terraria.UI;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	// Resolve only against panels observed by the ImproveGame draw hook. The root
	// and its children already know their current position after a layout change.
	private static UIElement ImproveSearchBar(Vector2 point, out float scale)
	{
		scale = 1f;
		for (int pass = 0; pass < 2; pass++) {
			var panels = pass == 0 ? drawingImprovePanels : visibleImprovePanels;
			for (int i = panels.Count - 1; i >= 0; i--) {
				var panel = panels[i];
				if (panel.Root.GetType().FullName != "ImproveGame.UI.ItemSearcher.ItemSearcherGUI"
					|| improveEnabled?.Invoke(panel.Root) != true || improveNotSelectable?.Invoke(panel.Root) != false) continue;
				for (UIElement hit = panel.Root.GetElementAt(point / panel.Scale); hit != null; hit = hit.Parent) {
					if (hit.GetType().FullName != "ImproveGame.UIFramework.SUIElements.SUIEditableText"
						|| hit.Parent?.GetType().FullName != "ImproveGame.UIFramework.SUIElements.SUISearchBar") continue;
					scale = panel.Scale;
					return hit;
				}
			}
		}
		return null;
	}

	internal static Rectangle ImproveSearchBounds(Vector2 point)
	{
		var field = ImproveSearchBar(point, out float scale);
		if (field == null) return Rectangle.Empty;
		var bounds = field.GetDimensions();
		return ScreenBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height, scale);
	}

	internal static bool TryImproveSearch(Vector2 point, Item item)
	{
		var field = ImproveSearchBar(point, out _);
		if (field == null) return false;
		// SetText runs the mod's own length limit and search-change event. Only a
		// localized base name crosses this boundary, including for a split drag.
		field.Parent.GetType().GetMethod("SetText", [typeof(string)])?.Invoke(field.Parent, [Lang.GetItemNameValue(item.type)]);
		Main.LocalPlayer.mouseInterface = true;
		return true;
	}
}

public partial class MobileInventorySystem
{
	[DropTarget("ImproveGame", 40, clearSplit: false)]
	private bool TryDropOnSearch(Vector2 point) => MobileExternalUiSystem.TryImproveSearch(point, dragSource.Value.Item);
}
