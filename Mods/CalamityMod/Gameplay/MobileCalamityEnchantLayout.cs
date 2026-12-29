using System;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using Terraria;
using Terraria.ModLoader;

namespace MobileJoystick;

public sealed partial class MobileCalamityUiSystem
{
	private static Func<Vector2, bool> enchantPanelHit;

	internal static bool HitsEnchantPanel(Vector2 point) => enchantPanelHit != null && Main.playerInventory && !Main.gameMenu && !Main.hideUI
		&& !Main.mapFullscreen && !Main.ingameOptionsWindow && !MobileMenuSystem.DrawingEditorScene
		&& MobileJoystickConfig.Instance?.EnableMobileControls == true && enchantPanelHit(point);

	private void RegisterEnchantLayout(Mod calamity)
	{
		Type ui = calamity.Code.GetType("CalamityMod.UI.CalamitasEnchants.CalamitasEnchantUI");
		FieldInfo viewing = ui?.GetField("CurrentlyViewing", Flags);
		MethodInfo origin = ui?.GetProperty("ReforgeUITopLeft", Flags)?.GetMethod;
		MethodInfo inRange = ui?.GetMethod("InRangeOfNPC", Flags, null, Type.EmptyTypes, null);
		MethodInfo blockMouse = ui?.GetMethod("DisableMouseWhenOverUI", Flags, null, new[] { typeof(Texture2D), typeof(Vector2) }, null);
		MethodInfo draw = ui?.GetMethod("Draw", Flags, null, new[] { typeof(SpriteBatch) }, null);
		if (viewing?.IsStatic != true || viewing.FieldType != typeof(bool) || origin?.IsStatic != true || origin.ReturnType != typeof(Vector2)
			|| inRange?.IsStatic != true || inRange.ReturnType != typeof(bool) || blockMouse?.IsStatic != true || blockMouse.ReturnType != typeof(void)
			|| draw?.IsStatic != true || draw.ReturnType != typeof(void)) return;

		const string art = "CalamityMod/UI/CalamitasEnchantments/CalamitasCurse";
		if (!ModContent.RequestIfExists<Texture2D>(art + "Background", out var background)
			|| !ModContent.RequestIfExists<Texture2D>(art + "ItemSlot", out var slot)
			|| !ModContent.RequestIfExists<Texture2D>(art + "UI_Button", out var button)) return;

		var nativeOrigin = origin.CreateDelegate<Func<Vector2>>();
		var currentlyViewing = Expression.Lambda<Func<bool>>(Expression.Field(null, viewing)).Compile();
		var npcInRange = inRange.CreateDelegate<Func<bool>>();
		Rectangle DefaultBounds() {
			Point topLeft = nativeOrigin().ToPoint();
			Texture2D texture = background.Value;
			return new Rectangle(topLeft.X, topLeft.Y, Math.Max(1, (int)MathF.Round(texture.Width * Main.UIScale)),
				Math.Max(1, (int)MathF.Round(texture.Height * Main.UIScale)));
		}
		void Preview(SpriteBatch batch, Rectangle bounds) {
			float scale = bounds.Width / (float)background.Value.Width;
			Vector2 topLeft = bounds.Location.ToVector2();
			void Paint(Asset<Texture2D> asset, Vector2 offset) => batch.Draw(asset.Value, topLeft + offset * scale,
				null, Color.White, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
			Paint(background, Vector2.Zero);
			Paint(slot, new Vector2(30f, 50f));
			Paint(button, new Vector2(84f, 60f));
		}

		var getBounds = RegisterPanelLayout("CalamityMod.Enchant", "CalamityEnchant", DefaultBounds, Preview);
		if (getBounds == null) return;
		enchantPanelHit = point => {
			if (!currentlyViewing()) return false;
			Player player = Main.LocalPlayer;
			return player.chest == -1 && player.sign == -1 && player.talkNPC != -1 && !Main.InGuideCraftMenu
				&& npcInRange() && Utils.CenteredRectangle(point, new Vector2(2f)).Intersects(getBounds());
		};

		Rectangle placement = Rectangle.Empty;
		float pixelsPerTexel = 0f;
		// This is an unscaled layer. Calamity explicitly multiplies by UIScale in its
		// draw helpers; use the panel's scale only at those call sites. Tooltip and
		// item/enchantment callbacks continue to see Terraria's normal UI scale.
		void PatchDrawCoordinates(ILContext il) {
			var cursor = new ILCursor(il);
			while (cursor.TryGotoNext(MoveType.After, i => i.Operand is MethodReference call
				&& (call.Name == "get_UIScale" && call.DeclaringType.FullName == typeof(Main).FullName
					|| call.Name == origin.Name && call.DeclaringType.FullName == ui.FullName))) {
				if (((MethodReference)cursor.Prev.Operand).Name == origin.Name)
					cursor.EmitDelegate<Func<Vector2, Vector2>>(native => placement.IsEmpty ? native : placement.Location.ToVector2());
				else cursor.EmitDelegate<Func<float, float>>(native => placement.IsEmpty ? native : pixelsPerTexel);
			}
		}
		foreach (string name in new[] { "Draw", "DrawEnchantmentCost", "DrawEnchantmentDescription", "DrawIcon", "AttemptToDrawItemInIcon", "DrawEnchantmentName" }) {
			if (ui.GetMethod(name, Flags) is { IsStatic: true } method) hooks.Add(new ILHook(method, PatchDrawCoordinates));
		}
		hooks.Add(new Hook(blockMouse, (Action<Action<Texture2D, Vector2>, Texture2D, Vector2>)((next, texture, scale) => {
			if (placement.IsEmpty) { next(texture, scale); return; }
			// Calamity uses texture.Width on both axes here, including pixels below the panel.
			if (Utils.CenteredRectangle(Main.MouseScreen, new Vector2(2f)).Intersects(placement)) {
				Main.LocalPlayer.mouseInterface = true;
				Main.blockMouse = true;
			}
		})));
		hooks.Add(new Hook(draw, (Action<Action<SpriteBatch>, SpriteBatch>)((next, batch) => {
			MobileSpriteLayerLayout.PreferElementAdapter();
			if (MobileMenuSystem.DrawingEditorScene) return;
			if (MobileJoystickConfig.Instance?.EnableMobileControls != true || !currentlyViewing()) { next(batch); return; }
			placement = getBounds();
			try {
				pixelsPerTexel = placement.Width / (float)background.Value.Width;
				next(batch);
			}
			finally { placement = Rectangle.Empty; }
		})));
	}
}
