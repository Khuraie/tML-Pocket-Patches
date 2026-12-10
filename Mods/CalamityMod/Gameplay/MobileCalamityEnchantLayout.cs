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
	private sealed record EnchantSlotApi(Func<bool> Viewing, Func<bool> InRange, Func<Rectangle> Bounds,
		Asset<Texture2D> Background, Asset<Texture2D> Slot, Action InteractWithItemSlot);
	private static Func<Vector2, bool> enchantPanelHit;
	private static EnchantSlotApi enchantSlotApi;
	private static bool consumedEnchantClick;

	internal static bool HitsEnchantPanel(Vector2 point) => enchantPanelHit != null && Main.playerInventory && !Main.gameMenu && !Main.hideUI
		&& !Main.mapFullscreen && !Main.ingameOptionsWindow && !MobileMenuSystem.DrawingEditorScene
		&& MobileJoystickConfig.Instance?.EnableMobileControls == true && enchantPanelHit(point);

	private static bool TryGetEnchantSlot(Vector2 pointer)
	{
		var api = enchantSlotApi;
		if (api == null || !MobileInventorySystem.Active || !Main.hasFocus || Main.mapFullscreen || !api.Viewing()) return false;
		Player player = Main.LocalPlayer;
		if (player.chest != -1 || player.sign != -1 || player.talkNPC == -1 || Main.InGuideCraftMenu || !api.InRange()) return false;
		Rectangle bounds = api.Bounds();
		if (bounds.IsEmpty) return false;
		float scale = bounds.Width / (float)api.Background.Value.Width;
		Vector2 topLeft = bounds.Location.ToVector2() + new Vector2(30f, 50f) * scale;
		Vector2 size = api.Slot.Value.Size() * scale;
		return new Rectangle((int)topLeft.X, (int)topLeft.Y, (int)MathF.Ceiling(size.X), (int)MathF.Ceiling(size.Y)).Contains(pointer.ToPoint());
	}

	private static bool UseEnchantSlot(Item source, int amount, bool sourceAllowed)
	{
		consumedEnchantClick = true;
		var api = enchantSlotApi;
		if (api == null || !sourceAllowed || source == null) return true;
		Item cursor = Main.mouseItem;
		bool fromBag = !ReferenceEquals(cursor, source);
		Item[] inventory = Main.LocalPlayer.inventory;
		int index = fromBag ? Array.FindIndex(inventory, item => ReferenceEquals(item, source)) : -1;
		if (fromBag && (index < 0 || !cursor.IsAir || source.IsAir)) return true;
		bool split = amount > 0 && amount < source.stack;
		bool left = Main.mouseLeft, release = Main.mouseLeftRelease;
		try {
			Main.mouseItem = split ? ItemLoader.TransferWithLimit(source, amount) : source;
			Main.mouseLeft = Main.mouseLeftRelease = true;
			api.InteractWithItemSlot();
		}
		finally {
			Main.mouseLeft = left;
			Main.mouseLeftRelease = release;
			if (split) {
				if (!Main.mouseItem.IsAir) {
					if (Main.mouseItem.type == source.type && Main.mouseItem.prefix == source.prefix) source.stack += Main.mouseItem.stack;
					else cursor = Main.mouseItem;
				}
			}
			else if (fromBag) inventory[index] = Main.mouseItem;
			if (split || fromBag) Main.mouseItem = cursor;
		}
		Recipe.FindRecipes();
		return true;
	}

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
		if (ui.GetMethod("InteractWithItemSlot", Flags, null, Type.EmptyTypes, null) is { IsStatic: true } interactSlot && interactSlot.ReturnType == typeof(void))
			enchantSlotApi = new(currentlyViewing, npcInRange, getBounds, background, slot, interactSlot.CreateDelegate<Action>());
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
			bool consumed = consumedEnchantClick;
			consumedEnchantClick = false;
			MobileSpriteLayerLayout.PreferElementAdapter();
			if (MobileMenuSystem.DrawingEditorScene) return;
			if (MobileJoystickConfig.Instance?.EnableMobileControls != true || !currentlyViewing()) { next(batch); return; }
			placement = getBounds();
			bool left = Main.mouseLeft;
			try {
				pixelsPerTexel = placement.Width / (float)background.Value.Width;
				if (consumed || MobileInventorySystem.HasItemGesture) Main.mouseLeft = false;
				next(batch);
			}
			finally { placement = Rectangle.Empty; Main.mouseLeft = left; }
		})));
	}
}
