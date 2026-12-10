using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

public sealed partial class MobileCalamityUiSystem
{
	private sealed record BatteryMachine(Func<object, int> GetViewedId, Type EntityType, Func<object, Vector2> GetCenter, bool Factory);
	private sealed record MachineClick(BatteryMachine Machine, TileEntity Entity, bool Weapon, Item Source, int Amount, int Stack, int Type, int Prefix);
	private static BatteryMachine charger, factory;
	private static Asset<Texture2D> cellTexture, weaponTexture;
	private static MachineClick machineClick;
	private static int powerCellType;

	private void RegisterCharger(Mod calamity)
	{
		if (!calamity.TryFind<ModItem>("DraedonPowerCell", out var cell)) return;
		powerCellType = cell.Type;
		RegisterCodebreaker(calamity);
		const string art = "CalamityMod/UI/DraedonsArsenal/";
		if (!ModContent.RequestIfExists<Texture2D>(art + "PowerCellSlot_Empty", out cellTexture)
			|| !ModContent.RequestIfExists<Texture2D>(art + "ChargerWeaponSlot", out weaponTexture)) return;
		charger = RegisterBatteryMachine(calamity, "ChargingStation", "CurrentlyViewedChargerID", false);
		factory = RegisterBatteryMachine(calamity, "PowerCellFactory", "CurrentlyViewedFactoryID", true);
	}

	private BatteryMachine RegisterBatteryMachine(Mod mod, string name, string viewedId, bool output)
	{
		var entityType = mod.Code.GetType("CalamityMod.TileEntities.TE" + name);
		var center = entityType?.GetProperty("Center", Flags);
		var draw = mod.Code.GetType("CalamityMod.UI.DraedonsArsenal." + name + "UI")?.GetMethod("Draw", Flags, null, new[] { typeof(SpriteBatch) }, null);
		var getViewedId = MemberGetter<int>(calamityPlayerType, viewedId);
		var getCenter = MemberGetter<Vector2>(entityType, "Center");
		if (center?.PropertyType != typeof(Vector2) || draw?.IsStatic != true || draw.ReturnType != typeof(void)
			|| getViewedId == null || getCenter == null) return null;
		var machine = new BatteryMachine(getViewedId, entityType, getCenter, output);
		hooks.Add(new Hook(draw, (Action<Action<SpriteBatch>, SpriteBatch>)((orig, batch) => DrawMachine(orig, batch, machine))));
		return machine;
	}

	private static bool TryGetMachine(BatteryMachine machine, out TileEntity entity)
	{
		entity = null;
		if (machine == null || !MobileInventorySystem.Active || !Main.hasFocus || Main.mapFullscreen) return false;
		Player player = Main.LocalPlayer;
		if (player.dead || player.channel || player.chest != -1 || CalamityPlayer is not object calPlayer) return false;
		int id = machine.GetViewedId(calPlayer);
		return id >= 0 && TileEntity.ByID.TryGetValue(id, out entity) && machine.EntityType.IsInstanceOfType(entity)
			&& Vector2.DistanceSquared(player.Center, machine.GetCenter(entity)) <= 160f * 160f;
	}

	private static bool HitMachine(BatteryMachine machine, Vector2 pointer, out TileEntity entity, out bool weapon)
	{
		weapon = false;
		if (!TryGetMachine(machine, out entity) || MobileInventorySystem.HitsInventoryUi(pointer)
			|| MobileExternalUiSystem.BlocksInventory(pointer)) return false;
		Vector2 local = Vector2.Transform(pointer, Matrix.Invert(Main.GameViewMatrix.TransformationMatrix))
			+ Main.screenPosition - entity.Position.ToWorldCoordinates(0, 0);
		weapon = !machine.Factory && Inside(local - new Vector2(24f, -64f), weaponTexture);
		return weapon || Inside(local - (machine.Factory ? new Vector2(32f, -14f) : new Vector2(24f, -20f)), cellTexture);
	}

	private static bool Inside(Vector2 offset, Asset<Texture2D> texture)
	{
		Vector2 half = texture.Value.Size() * .35f; // native iconScale = .7
		return Math.Abs(offset.X) <= half.X && Math.Abs(offset.Y) <= half.Y;
	}

	internal static bool IsMachineSlot(Vector2 pointer) => HitMachine(charger, pointer, out _, out _) || HitMachine(factory, pointer, out _, out _) || TryGetCodebreakerSlot(pointer, out _, out _) || TryGetEnchantSlot(pointer);

	internal static bool TryUseMachineSlot(Vector2 pointer, Item source, int amount, bool sourceAllowed)
	{
		BatteryMachine machine = charger;
		if (!HitMachine(machine, pointer, out var entity, out bool weapon)) {
			machine = factory;
			if (!HitMachine(machine, pointer, out entity, out weapon)) {
				if (TryGetCodebreakerSlot(pointer, out var computer, out bool schematic))
					return UseCodebreakerSlot(computer, schematic, source, amount, sourceAllowed);
				return TryGetEnchantSlot(pointer) && UseEnchantSlot(source, amount, sourceAllowed);
			}
		}
		if (!sourceAllowed || source == null || MobileExternalUiSystem.BlocksInventory(pointer)) return true;
		if (!ReferenceEquals(Main.mouseItem, source) && (!Main.mouseItem.IsAir || source.IsAir || machine.Factory || !weapon && source.type != powerCellType)) return true;
		machineClick = new(machine, entity, weapon, source, amount, source.stack, source.type, source.prefix);
		return true;
	}

	private static void DrawMachine(Action<SpriteBatch> draw, SpriteBatch batch, BatteryMachine machine)
	{
		// A pending gesture belongs only to the next draw of this machine. Closing
		// or switching the viewed entity between input and draw cancels it.
		var click = machineClick?.Machine == machine ? machineClick : null;
		if (click != null) machineClick = null;
		if (!TryGetMachine(machine, out var entity)) { draw(batch); return; }
		bool left = Main.mouseLeft, release = Main.mouseLeftRelease;
		int x = Main.mouseX, y = Main.mouseY;
		try {
			// Ignore SDL's emulated mouse edge, which may belong to a second finger.
			Main.mouseLeft = Main.mouseLeftRelease = false;
			if (click == null || !ReferenceEquals(click.Entity, entity)) { draw(batch); return; }
			var source = click.Source;
			if (source.type != click.Type || source.stack != click.Stack || source.prefix != click.Prefix) { draw(batch); return; }
			// Calamity's native hitboxes start at tileOrigin.X - 1, independently of
			// the texture centers (+24 or +32). Aim at the native rectangle's center.
			Vector2 center = entity.Position.ToWorldCoordinates(0, 0) + new Vector2(17f, machine.Factory ? -14f : click.Weapon ? -64f : -20f);
			Vector2 delta = center - Main.MouseWorld;
			Vector2 zoom = Main.GameViewMatrix.Zoom;
			Main.mouseX += (int)Math.Round(delta.X * zoom.X);
			Main.mouseY += (int)Math.Round(delta.Y * zoom.Y * Main.LocalPlayer.gravDir);
			if (ReferenceEquals(source, Main.mouseItem)) {
				Main.mouseLeft = Main.mouseLeftRelease = true;
				draw(batch);
			} else {
				DrawDraggedMachineItem(draw, batch, click);
			}
		} finally {
			Main.mouseX = x; Main.mouseY = y;
			Main.mouseLeft = left; Main.mouseLeftRelease = release;
		}
	}

	private static void DrawDraggedMachineItem(Action<SpriteBatch> draw, SpriteBatch batch, MachineClick click)
	{
		Item[] inventory = Main.LocalPlayer.inventory;
		int index = Array.FindIndex(inventory, item => ReferenceEquals(item, click.Source));
		if (index < 0 || !Main.mouseItem.IsAir) { draw(batch); return; }
		Item previous = Main.mouseItem;
		bool partial = click.Amount > 0 && click.Amount < click.Source.stack;
		if (partial && click.Weapon) { draw(batch); return; }
		Main.mouseItem = partial ? ItemLoader.TransferWithLimit(click.Source, click.Amount) : click.Source;
		try {
			Main.mouseLeft = Main.mouseLeftRelease = true;
			draw(batch);
		} finally {
			if (partial) {
				if (!Main.mouseItem.IsAir) click.Source.stack += Main.mouseItem.stack;
			}
			else inventory[index] = Main.mouseItem;
			Main.mouseItem = previous;
		}
		Recipe.FindRecipes();
	}
}

public partial class MobileInventorySystem
{
	[DropTarget("CalamityMod", 10)]
	private bool TryDropInMachine(Vector2 point)
	{
		var source = dragSource.Value;
		return MobileCalamityUiSystem.TryUseMachineSlot(point, source.Item, dragAmount,
			!source.Locked && ReferenceEquals(source.Items, Main.LocalPlayer.inventory));
	}
}
