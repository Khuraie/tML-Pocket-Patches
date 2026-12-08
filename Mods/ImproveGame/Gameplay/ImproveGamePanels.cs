using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	private static List<(UIElement Root, float Scale, string Name)> visibleImprovePanels = new(), drawingImprovePanels = new();
	private static Type improvePanelType;
	private static Func<object, bool> improveEnabled, improveNotSelectable;

	private static void FindImproveGamePanels()
	{
		if (ModLoader.TryGetMod("ImproveGame", out Mod improve)) {
			LoadImproveGame(improve.Code);
			improvePanelType = improve.Code.GetType("ImproveGame.UIFramework.BaseViews.BaseBody");
			improveEnabled = CompilePropertyGetter<bool>(improvePanelType?.GetProperty("Enabled"));
			improveNotSelectable = CompilePropertyGetter<bool>(improvePanelType?.GetProperty("IsNotSelectable"));
		}
	}

	private static void UnloadImproveGamePanels()
	{
		improvePanelType = null;
		improveEnabled = improveNotSelectable = null;
		UnloadImproveGame();
	}

	private static void PlaceFisherPanel(UIElement element)
	{
		if (fisherType != null && element.GetType() == fisherType) PlaceFisherBelowBag(element);
	}

	private static void RecordImprovePanel(UIElement element)
	{
		if (improvePanelType?.IsInstanceOfType(element) == true)
			drawingImprovePanels.Add((element, Main.UIScale, drawingUiLayer));
	}

	private static void CollectImproveBounds(List<ExternalUiBounds> result, Rectangle screen)
	{
		foreach (var (root, scale, name) in drawingImprovePanels)
			if (improveEnabled?.Invoke(root) == true && improveNotSelectable?.Invoke(root) == false)
				CollectTerrariaChildren(result, root, name, scale, screen, "ImproveGame");
	}

	private static bool HitsImprovePanel(List<(UIElement Root, float Scale, string Name)> panels, Vector2 point)
	{
		foreach (var (panel, scale, _) in panels) {
			if (improveEnabled?.Invoke(panel) != true || improveNotSelectable?.Invoke(panel) != false) continue;
			UIElement hit = panel.GetElementAt(point / scale);
			// ImproveGame's focus predicate reads its mouse-hover state. An
			// independent touch must be hit-tested using its own coordinates.
			if (hit != null && hit != panel && !IsViewportContainer(hit, panel, scale)) return true;
		}
		return false;
	}
}
