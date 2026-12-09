using MobileLauncher.Patches;
using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Audio;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

public partial class MobileInventorySystem
{
	private const int TrashPageSize = 6;
	private readonly List<Hook> trashHooks = new();
	private PropertyInfo trashConfig, trashInstance, recentTrash, blockedTrash;
	private FieldInfo trashEnabled;
	private MethodInfo addBlocked, addRecent, removeTrash;
	private bool trashOpen, trashDropConsumed;
	private int trashPage;
	private readonly Item emptyTrash = new();

	internal void LoadImproveInventory()
	{
		LoadStatsLayout();
		if (!BuiltinPatchSettings.Flag("touch-improvegame", "mobileTrash")) return;
		if (!ModLoader.TryGetMod("ImproveGame", out var mod)) return;
		const string ns = "ImproveGame.UI.AutoTrash.";
		var type = mod.Code.GetType(ns + "AutoTrashPlayer");
		var config = mod.Code.GetType("ImproveGame.Common.Configs.UIConfigs");
		trashConfig = config?.GetProperty("Instance");
		trashEnabled = config?.GetField("QoLAutoTrash");
		trashInstance = type?.GetProperty("Instance");
		recentTrash = type?.GetProperty("RecentlyThrownAwayItems");
		blockedTrash = type?.GetProperty("ThrowAwayItems");
		addBlocked = type?.GetMethod("EnterThrowAwayItems", [typeof(Item)]);
		addRecent = type?.GetMethod("EnterRecentlyThrownAwayItems", [typeof(Item)]);
		removeTrash = type?.GetMethod("RemoveItem", [typeof(Item)]);
		var strip = mod.Code.GetType(ns + "InventoryTrashGUI")?.GetProperty("Enabled")?.GetMethod;
		var list = mod.Code.GetType(ns + "GarbageListGUI")?.GetProperty("Enabled")?.GetMethod;
		if (strip == null || list == null || trashEnabled?.FieldType != typeof(bool) || trashConfig == null
			|| trashInstance == null || recentTrash?.PropertyType != typeof(List<Item>) || blockedTrash?.PropertyType != typeof(List<Item>)
			|| addBlocked == null || addRecent == null || removeTrash == null) return;
		try {
			// RuntimeDetour's original-call delegate must match the concrete
			// receiver, which comes from the optional mod's assembly.
			var filter = typeof(MobileInventorySystem).GetMethod(nameof(FilterTrashWidget), BindingFlags.NonPublic | BindingFlags.Instance);
			foreach (var getter in new[] { strip, list }) {
				Type root = getter.DeclaringType;
				Type original = typeof(Func<,>).MakeGenericType(root, typeof(bool));
				Type handler = typeof(Func<,,>).MakeGenericType(original, root, typeof(bool));
				trashHooks.Add(new Hook(getter, filter.MakeGenericMethod(root).CreateDelegate(handler, this)));
			}
		} catch (Exception error) {
			UnloadTrashHooks();
			MobileControlsSession.Logger.Warn("ImproveGame AutoTrash adapter unavailable", error);
		}
	}

	private bool FilterTrashWidget<TWidget>(Func<TWidget, bool> original, TWidget root)
		=> original(root) && !(Active && TrashPlayer != null);

	internal void UnloadImproveInventory()
	{
		UnloadStatsLayout();
		UnloadTrashHooks();
	}

	private void UnloadTrashHooks()
	{
		foreach (var hook in trashHooks) hook.Dispose();
		trashHooks.Clear();
	}

	private ModPlayer TrashPlayer => trashHooks.Count == 2 && trashConfig.GetValue(null) is object config
		&& trashEnabled.GetValue(config) is true && trashInstance.GetValue(null) is ModPlayer player
		&& player.Player == Main.LocalPlayer ? player : null;

	private Rectangle TrashCell(int i)
	{
		Rectangle ammo = layout.CoinAmmo(54), safe = layout.SafeViewport;
		int gap = Math.Max(1, (int)MathF.Round(ammo.Width * (2f / 44f)));
		int pitch = ammo.Width + gap;
		int width = pitch + ammo.Width;
		int left = ammo.Right + gap;
		if (left + width > safe.Right) left = layout.CoinAmmo(50).Bounds.Left - gap - width;
		left = Math.Clamp(left, safe.Left, Math.Max(safe.Left, safe.Right - width));
		Rectangle row = layout.CoinAmmo(54 + i / 2);
		return new Rectangle(left + i % 2 * pitch, row.Center.Y - ammo.Height / 2, ammo.Width, ammo.Height);
	}
	private Rectangle TrashTitle
	{
		get {
			Rectangle title = layout.CoinAmmoLabel(true);
			Rectangle first = TrashCell(0);
			return new Rectangle(first.Left, first.Top - title.Height, TrashCell(1).Right - first.Left, title.Height);
		}
	}
	private Rectangle TrashPanelBounds => Rectangle.Union(TrashTitle, TrashCell(7));
	private bool TrashPanelVisible => trashOpen && leftPage == 0 && TrashPlayer != null;

	private void DrawTrashButton()
	{
		if (TrashPlayer == null) { trashOpen = false; return; }
		var button = TrashCell(0);
		button.Y = Math.Clamp(layout.LeftAction(8).Bounds.Center.Y - button.Height / 2,
			layout.SafeViewport.Top, Math.Max(layout.SafeViewport.Top, layout.SafeViewport.Bottom - button.Height));
		RecordHitArea(button);
		InventoryButtonSurface(button, trashOpen ? "ToolSelected" : "Tool", Color.White * .86f);
		Text(T("AutoTrashButton"), button, .75f);
		Tooltip(button, T("AutoTrash"));
		if (!Click(button)) return;
		bool open = !trashOpen;
		CancelInventoryGesture();
		trashOpen = open;
		trashPage = 0;
	}

	private void DrawTrashPanel(bool fresh)
	{
		if (!TrashPanelVisible || inventoryToolsOpen) return;
		RecordHitArea(TrashPanelBounds);
		var player = TrashPlayer;
		var recent = (List<Item>)recentTrash.GetValue(player);
		var blocked = (List<Item>)blockedTrash.GetValue(player);
		int last = Math.Max(1, (blocked.Count + TrashPageSize - 1) / TrashPageSize);
		trashPage = Math.Clamp(trashPage, 0, last);
		// Earlier controls were masked under this row. Only give this panel the
		// press if it actually starts here, never the press that opened it.
		if (fresh && TrashPanelBounds.Contains(pointer.ToPoint()) && !trashDropConsumed) used = false;
		if (trashDropConsumed) used = true;
		var items = trashPage == 0 ? recent : blocked;
		int start = Math.Max(0, trashPage - 1) * TrashPageSize;
		Text(trashPage == 0 ? T("AutoTrashRecent") : $"{T("AutoTrashRules")} {trashPage}/{last}", TrashTitle, .72f);
		for (int i = 0; i < TrashPageSize; i++) {
			var bounds = TrashCell(i);
			var item = start + i < items.Count ? items[start + i] : emptyTrash;
			DrawPhoneSlot(item, ItemSlot.Context.TrashItem, i, bounds);
			if (!item.IsAir) Tooltip(bounds, item.Name);
			if (!Click(bounds) || Main.LocalPlayer.ItemAnimationActive) continue;
			if (!Main.mouseItem.IsAir) {
				if (trashPage == 0 && !Main.mouseItem.favorited) StoreTrash(player, Main.mouseItem);
			} else if (!item.IsAir) {
				// Rules can outlive the six recoverable stacks. Only a real recent
				// entry can be returned, including its stack, prefix and mod data.
				Item recovered = recent.Find(entry => entry.type == item.type)?.Clone();
				removeTrash.Invoke(player, [item]);
				if (recovered != null) Main.mouseItem = recovered;
				Recipe.FindRecipes();
			}
		}
		if (TextButton(TrashCell(6), "<")) trashPage = trashPage == 0 ? last : trashPage - 1;
		if (TextButton(TrashCell(7), ">")) trashPage = trashPage == last ? 0 : trashPage + 1;
	}

	private void StoreTrash(ModPlayer player, Item item)
	{
		addBlocked.Invoke(player, [item]);
		addRecent.Invoke(player, [item]);
		item.TurnToAir();
		SoundEngine.PlaySound(SoundID.Grab);
		Recipe.FindRecipes();
	}

	[DropTarget("ImproveGame", 60, clearSplit: false)]
	private bool TryTrashDrop(Vector2 position)
	{
		Point point = position.ToPoint();
		if (!TrashPanelVisible || inventoryToolsOpen || !TrashPanelBounds.Contains(point) || MobileExternalUiSystem.BlocksInventory(position)) return false;
		var source = dragSource.Value;
		trashDropConsumed = true;
		if (trashPage != 0 || source.Locked || !ReferenceEquals(source.Items, Main.LocalPlayer.inventory) || source.Index >= 58
			|| source.Item.IsAir || source.Item.favorited || !Main.mouseItem.IsAir || Main.LocalPlayer.ItemAnimationActive) return true;
		for (int i = 0; i < TrashPageSize; i++) {
			if (!TrashCell(i).Contains(point)) continue;
			var item = dragAmount > 0 ? ItemLoader.TransferWithLimit(source.Item, dragAmount) : source.Item;
			StoreTrash(TrashPlayer, item);
			splitSource = null;
			break;
		}
		return true;
	}

	private void DrawTrashDropPreview()
	{
		if (!TrashPanelVisible || inventoryToolsOpen || trashPage != 0 || dragSource.Value.Item.favorited
			|| MobileExternalUiSystem.BlocksInventory(pointer)) return;
		for (int i = 0; i < TrashPageSize; i++) {
			var bounds = TrashCell(i);
			if (bounds.Contains(pointer.ToPoint())) Border(bounds, Color.OrangeRed);
		}
	}
}

internal sealed class ImproveInventoryIntegration : MobileSystem
{
	public override void PostSetupContent() => MobileControlsSession.Get<MobileInventorySystem>().LoadImproveInventory();
	public override void Unload() => MobileControlsSession.Get<MobileInventorySystem>().UnloadImproveInventory();
}
