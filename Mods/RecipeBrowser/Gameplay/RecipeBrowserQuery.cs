using MobileLauncher.Patches;
using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

// Recipe Browser's query slot is a ghost reference, not a destination container.
public sealed partial class MobileExternalUiSystem
{
	private static FieldInfo recipeBrowserInstance, craftUiInstance;
	private static Type querySlotType, craftQuerySlotType;
	private static MethodInfo replaceQuery, craftSetItem;
	private static PropertyInfo browserVisible;
	private static UIElement RecipeBrowserRoot => recipeBrowserInstance?.GetValue(null) as UIElement;
	internal static bool HasVisibleBrowser => RecipeBrowserRoot is UIElement root && browserVisible?.GetValue(root) is true;

	private static void LoadRecipeBrowser()
	{
		if (!ModLoader.TryGetMod("RecipeBrowser", out Mod browser)) return;
		recipeBrowserInstance = browser.Code.GetType("RecipeBrowser.RecipeBrowserUI")?.GetField("instance", Flags);
		browserVisible = browser.Code.GetType("RecipeBrowser.RecipeBrowserUI")?.GetProperty("ShowRecipeBrowser", Flags);
		querySlotType = browser.Code.GetType("RecipeBrowser.UIElements.UIQueryItemSlot");
		craftQuerySlotType = browser.Code.GetType("RecipeBrowser.UIElements.UICraftQueryItemSlot");
		replaceQuery = querySlotType?.GetMethod("ReplaceWithFake", Flags, null, new[] { typeof(int) }, null)
			?? querySlotType?.GetMethod("ReplaceWithFake", Flags);
		var craftUiType = browser.Code.GetType("RecipeBrowser.CraftUI");
		craftUiInstance = craftUiType?.GetField("instance", Flags);
		craftSetItem = craftUiType?.GetMethod("SetItem", Flags, null, new[] { typeof(int) }, null);
		FindBrowserLayout(browser.Code);
		var player = browser.Code.GetType("RecipeBrowser.RecipeBrowserPlayer");
		var triggers = player?.GetMethod(nameof(ModPlayer.ProcessTriggers), new[] { typeof(Terraria.GameInput.TriggersSet) });
		if (triggers != null && triggers.DeclaringType == player) {
			try { queryTriggers = new MonoMod.RuntimeDetour.Hook(triggers, (QueryTriggersHook)ProcessBrowserTriggers); }
			catch (Exception ex) { MobileControlsSession.Logger.Warn("Could not enable RecipeBrowser touch selection", ex); }
		}
	}

	private static MonoMod.RuntimeDetour.Hook queryTriggers;
	private delegate void QueryTriggersOrig(ModPlayer player, Terraria.GameInput.TriggersSet triggers);
	private delegate void QueryTriggersHook(QueryTriggersOrig orig, ModPlayer player, Terraria.GameInput.TriggersSet triggers);

	private static void ProcessBrowserTriggers(QueryTriggersOrig orig, ModPlayer player, Terraria.GameInput.TriggersSet triggers)
	{
		const string query = "RecipeBrowser/QueryHoveredItem";
		if (!Terraria.GameInput.PlayerInput.Triggers.JustPressed.KeyStatus.TryGetValue(query, out bool pressed) || !pressed ||
			(!MobileTouchInput.UsingTouch && !MobileModKeybinds.IsHeld(query)) || MobileInventorySystem.HighlightedQueryItem is not { IsAir: false } selected) {
			orig(player, triggers);
			return;
		}
		var hovered = Main.HoverItem;
		try {
			Main.HoverItem = selected;
			orig(player, triggers);
		}
		finally { Main.HoverItem = hovered; }
	}

	internal static bool QueryHighlightedRecipe()
	{
		if (MobileInventorySystem.HighlightedQueryItem is not { IsAir: false } item ||
			!ModLoader.TryGetMod("RecipeBrowser", out var browser)) return false;
		var uiType = browser.Code.GetType("RecipeBrowser.RecipeBrowserUI");
		var catalogType = browser.Code.GetType("RecipeBrowser.RecipeCatalogueUI");
		var root = uiType?.GetField("instance", Flags)?.GetValue(null);
		var catalog = catalogType?.GetField("instance", Flags)?.GetValue(null);
		if (root == null || catalog == null) return false;
		var slot = catalogType.GetField("queryItem", Flags)?.GetValue(catalog);
		var tabs = uiType.GetField("tabController", Flags)?.GetValue(root);
		var selectPanel = tabs?.GetType().GetMethod("SetPanel", Flags, null, new[] { typeof(int) }, null);
		var setItem = slot?.GetType().GetMethod("ReplaceWithFake", Flags, null, new[] { typeof(int) }, null);
		var visible = uiType.GetProperty("ShowRecipeBrowser", Flags);
		if (setItem == null || selectPanel == null || visible?.CanWrite != true) return false;
		try {
			selectPanel.Invoke(tabs, new object[] { 0 });
			setItem.Invoke(slot, new object[] { item.type });
			visible.SetValue(root, true);
			return true;
		} catch (Exception error) {
			MobileControlsSession.Logger.Warn("RecipeBrowser selected-item query failed", error);
			return false;
		}
	}

	private static UIElement BrowserElement(Vector2 point)
	{
		UIElement root = RecipeBrowserRoot;
		if (root == null || browserVisible?.GetValue(root) is not true) return null;
		float scale = MobileUiScale.EffectiveModScale;
		UIElement element = root.GetElementAt(point / scale);
		return element == null || element == root || IsViewportContainer(element, root, scale) ? null : element;
	}

	internal static Rectangle QueryDropBounds(Vector2 point) => PanelBounds(FindQueryDropTarget(point));

	internal static bool TryQueryItem(Vector2 point, Item item)
	{
		if (item == null || item.IsAir) return false;
		UIElement target = FindQueryDropTarget(point);
		if (target == null) return false;
		// CraftUI leaves OnItemChanged unsubscribed to avoid recursion, so dropping onto
		// UICraftQueryItemSlot must go through CraftUI.SetItem to rebuild the craft tree.
		if (craftQuerySlotType?.IsInstanceOfType(target) == true && craftSetItem != null
			&& craftUiInstance?.GetValue(null) is { } craftUi) {
			craftSetItem.Invoke(craftUi, new object[] { item.type });
		} else {
			// The browser returns any previous real item and updates its own recipe
			// filters/history. The dragged stack stays in its original inventory slot.
			replaceQuery.Invoke(target, new object[] { item.type });
		}
		Main.LocalPlayer.mouseInterface = true;
		return true;
	}

	private static UIElement FindQueryDropTarget(Vector2 screenPoint)
	{
		UIElement root = RecipeBrowserRoot;
		if (root == null || browserVisible?.GetValue(root) is not true || querySlotType == null || replaceQuery == null) return null;
		Vector2 point = screenPoint / MobileUiScale.EffectiveModScale;
		UIElement hovered = root.GetElementAt(point);
		UIElement target = QuerySlotAncestor(hovered);
		if (target != null) return target;

		int radius = BuiltinPatchSettings.Integer("touch-recipebrowser", "queryRadius", 16);
		float distanceSquared = radius * radius;
		FindNearbyQuerySlot(hovered ?? root, root, point, ref target, ref distanceSquared);
		return target;
	}

	private static UIElement QuerySlotAncestor(UIElement element)
	{
		while (element != null && !querySlotType.IsInstanceOfType(element)) element = element.Parent;
		return element;
	}

	private static void FindNearbyQuerySlot(UIElement parent, UIElement root, Vector2 point, ref UIElement target, ref float distanceSquared)
	{
		foreach (UIElement child in parent.Children) {
			if (child.IgnoresMouseInteraction) continue;
			CalculatedStyle bounds = child.GetDimensions();
			if (bounds.Width <= 1 || bounds.Height <= 1) continue;
			Vector2 topLeft = bounds.Position(), bottomRight = topLeft + new Vector2(bounds.Width, bounds.Height);
			Vector2 nearest = Vector2.Clamp(point, topLeft, bottomRight);
			float distance = Vector2.DistanceSquared(point, nearest);
			if (distance > distanceSquared) continue;
			if (!querySlotType.IsInstanceOfType(child)) {
				FindNearbyQuerySlot(child, root, point, ref target, ref distanceSquared);
				continue;
			}
			Vector2 inset = new(.5f);
			Vector2 inside = Vector2.Clamp(point, topLeft + inset, bottomRight - inset);
			if (QuerySlotAncestor(root.GetElementAt(inside)) != child) continue;
			target = child;
			distanceSquared = distance;
		}
	}

	private static void UnloadRecipeBrowser() {
		queryTriggers?.Dispose(); queryTriggers = null;
		UnloadBrowserLayout();
		recipeBrowserInstance = null; craftUiInstance = null; querySlotType = null; craftQuerySlotType = null;
		replaceQuery = null; craftSetItem = null; browserVisible = null;
	}
}

public partial class MobileInventorySystem
{
	[DropTarget("RecipeBrowser", 50, clearSplit: false)]
	private bool TryDropOnRecipeQuery(Vector2 point) => MobileExternalUiSystem.TryQueryItem(point, dragSource.Value.Item);
}
