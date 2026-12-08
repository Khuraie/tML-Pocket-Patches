using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameInput;
using Terraria.UI;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	private static FieldInfo browserPanel, favoritesPanel, browserConfig, browserInterface;
	private static PropertyInfo browserPosition, browserSize, favoritesPosition;
	private static MethodInfo saveBrowserConfig;
	private static Type browserTextBox;
	private static UIElement subscribedBrowser;
	private static UIElement Panel(FieldInfo field) => field?.GetValue(RecipeBrowserRoot) as UIElement;

	private static void FindBrowserLayout(Assembly code)
	{
		Type ui = code.GetType("RecipeBrowser.RecipeBrowserUI"), config = code.GetType("RecipeBrowser.RecipeBrowserClientConfig");
		browserPanel = ui?.GetField("mainPanel", Flags);
		favoritesPanel = ui?.GetField("favoritePanel", Flags);
		browserInterface = ui?.GetField("userInterface", Flags);
		browserConfig = config?.GetField("Instance", Flags);
		browserPosition = config?.GetProperty("RecipeBrowserPosition", Flags);
		browserSize = config?.GetProperty("RecipeBrowserSize", Flags);
		favoritesPosition = config?.GetProperty("FavoritedRecipePanelPosition", Flags);
		saveBrowserConfig = config?.GetMethod("SaveConfig", Flags)
			?? typeof(Terraria.ModLoader.Config.ConfigManager).GetMethod("Save", Flags, null, new[] { typeof(Terraria.ModLoader.Config.ModConfig) }, null);
		browserTextBox = code.GetType("RecipeBrowser.NewUITextBox");
	}

	private static void RegisterBrowserLayout()
	{
		UIElement root = RecipeBrowserRoot;
		if (root == null) return;
		if (subscribedBrowser != root) {
			if (subscribedBrowser != null) subscribedBrowser.OnLeftClick -= BrowserClicked;
			root.OnLeftClick += BrowserClicked;
			subscribedBrowser = root;
		}
		if (browserConfig?.GetValue(null) == null || saveBrowserConfig == null) return;
		RegisterPanel("RecipeBrowser.MainPanel", "RecipeBrowserPanel", browserPanel, browserPosition);
		RegisterPanel("RecipeBrowser.Favorites", "RecipeBrowserFavorites", favoritesPanel, favoritesPosition);
	}

	private static void RegisterPanel(string id, string label, FieldInfo field, PropertyInfo position)
	{
		if (Panel(field) == null || position?.CanWrite != true) return;
		if (ExternalUiLayoutRegistry.Register(id, label,
			() => Panel(field)?.Parent == RecipeBrowserRoot && (!MobileMenuSystem.EditingInterfaceLayout || DrewRoot(RecipeBrowserRoot)), () => PanelBounds(Panel(field)),
			center => MovePanel(Panel(field), center), null, null, () => SavePanel(field, position), LockBrowserInput))
			ExternalUiLayoutRegistry.Find(id).BindScalableNativeElement(() => Panel(field));
	}

	private static void MovePanel(UIElement panel, Vector2 center)
	{
		if (panel == null) return;
		CalculatedStyle bounds = panel.GetOuterDimensions();
		Vector2 delta = center / Main.UIScale - new Vector2(bounds.X + bounds.Width * .5f, bounds.Y + bounds.Height * .5f);
		panel.Left.Set(panel.Left.Pixels + delta.X, panel.Left.Percent);
		panel.Top.Set(panel.Top.Pixels + delta.Y, panel.Top.Percent);
		panel.Recalculate();
	}

	private static void SavePanel(FieldInfo field, PropertyInfo position)
	{
		UIElement panel = Panel(field);
		object config = browserConfig?.GetValue(null);
		if (panel == null || config == null) return;
		position.SetValue(config, new Vector2(panel.Left.Pixels, panel.Top.Pixels));
		if (field == browserPanel && browserSize?.CanWrite == true) {
			CalculatedStyle bounds = panel.GetOuterDimensions();
			browserSize.SetValue(config, new Vector2(bounds.Width, bounds.Height));
		}
		if (saveBrowserConfig != null) {
			try { saveBrowserConfig.Invoke(null, saveBrowserConfig.GetParameters().Length == 1 ? new[] { config } : null); }
			catch (Exception ex) { MobileControlsSession.Logger.Warn("Could not save RecipeBrowser config", ex); }
		}
	}

	private static void LockBrowserInput(bool editing)
	{
		// Native dragging is performed during drawing, so clearing both latches
		// is required even while its normal UserInterface.Update is suspended.
		foreach (FieldInfo field in new[] { browserPanel, favoritesPanel }) {
			UIElement panel = Panel(field);
			panel?.GetType().GetField("dragging", Flags)?.SetValue(panel, false);
			panel?.GetType().GetField("resizeing", Flags)?.SetValue(panel, false);
		}
	}

	private static bool SuspendBrowserInput(UserInterface self) =>
		RecipeBrowserRoot is UIElement root && ReferenceEquals(browserInterface?.GetValue(root), self)
			&& (MobileMenuSystem.DrawingEditorScene || MobileInventorySystem.HasItemGesture);

	private static void BrowserClicked(UIMouseEvent evt, UIElement listeningElement)
	{
		for (UIElement element = evt.Target; element != null; element = element.Parent) {
			if (browserTextBox?.IsInstanceOfType(element) != true) continue;
			MobileTextInputSystem.FocusNativeField(PanelBounds(element));
			return;
		}
	}

	private static void UnloadBrowserLayout()
	{
		if (subscribedBrowser != null) subscribedBrowser.OnLeftClick -= BrowserClicked;
		subscribedBrowser = null;
		browserPanel = favoritesPanel = browserConfig = browserInterface = null;
		browserPosition = browserSize = favoritesPosition = null;
		saveBrowserConfig = null; browserTextBox = null;
	}
}
