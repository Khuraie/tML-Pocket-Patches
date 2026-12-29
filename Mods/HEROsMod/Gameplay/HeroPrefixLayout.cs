using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameInput;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	private static HeroPrefixLayout heroPrefix;
	internal static bool HeroPrefixVisible => heroPrefix?.Visible == true;

	private static void LoadHeroPrefix(LegacyViewApi api, Type window)
	{
		if (api?.SetPosition == null || api.LocalPosition == null || window == null || !api.BaseView.IsAssignableFrom(window)) return;
		heroPrefix = new HeroPrefixLayout(api, window);
		heroPrefix.Bind();
	}

	// HERO opens a draggable UIKit window from its toolbar without entering
	// Terraria's NPC menu. Move the window itself so its list and slot move together.
	private sealed class HeroPrefixLayout(LegacyViewApi api, Type window)
	{
		private object panel;
		private Vector2 original, placed;
		private bool dragged;
		private int seen;

		internal bool Visible => panel != null && seen >= observedFrame - 1 && api.Visible(panel);
		internal void Bind() => InstallLegacyViewHooks(window, api.BaseView);

		internal void Place(object view)
		{
			if (view.GetType() != window || !api.Visible(view)) return;
			if (!Main.playerInventory || Main.gameMenu || MobileJoystickInput.UseNativeInterface || !MobileInventorySystem.Enabled) {
				Reset();
				return;
			}
			int width = PlayerInput.RealScreenWidth, height = PlayerInput.RealScreenHeight;
			float scale = Main.UIScale;
			if (width <= 0 || height <= 0 || !(scale > 0)) return;
			seen = observedFrame;
			var current = api.LocalPosition(view);
			if (panel != view) {
				Reset();
				panel = view;
				original = placed = current;
			}
			// Saved editor transforms take precedence. Respect subsequent native drags.
			if (legacyByView.TryGetValue(view, out var saved) && ExternalUiLayoutRegistry.Layout(saved.Id) != null) return;
			if (current != placed) dragged = true;
			if (dragged) return;
			var inventory = new MobileInventoryLayout(width, height);
			var target = inventory.ReforgeWindowPosition(new Vector2(api.Width(view), api.Height(view)), scale);
			var delta = target - (api.Position(view) - api.Origin(view));
			if (delta.LengthSquared() < .0001f) return;
			placed = current + delta;
			api.SetPosition(view, placed);
		}

		internal void Reset()
		{
			if (panel != null && !dragged && api.LocalPosition(panel) == placed) api.SetPosition(panel, original);
			panel = null;
			dragged = false;
		}
	}
}
