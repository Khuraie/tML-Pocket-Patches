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
	private static FieldInfo recipeBrowserInstance;
	private static PropertyInfo browserVisible;
	private static UIElement RecipeBrowserRoot => recipeBrowserInstance?.GetValue(null) as UIElement;
	internal static bool HasVisibleBrowser => RecipeBrowserRoot is UIElement root && browserVisible?.GetValue(root) is true;

	private static void LoadRecipeBrowser()
	{
		if (!ModLoader.TryGetMod("RecipeBrowser", out Mod browser)) return;
		recipeBrowserInstance = browser.Code.GetType("RecipeBrowser.RecipeBrowserUI")?.GetField("instance", Flags);
		browserVisible = browser.Code.GetType("RecipeBrowser.RecipeBrowserUI")?.GetProperty("ShowRecipeBrowser", Flags);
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

	private static void UnloadRecipeBrowser() {
		queryTriggers?.Dispose(); queryTriggers = null;
		UnloadBrowserLayout();
		recipeBrowserInstance = null;
		browserVisible = null;
	}
}
