using System;
using System.Collections.Generic;
using MobileLauncher.Patches;
using Terraria;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	private const string MagicBaseStorageStateName = "MagicStorage.UI.States.BaseStorageUI";
	private const string MagicStorageStateName = "MagicStorage.UI.States.StorageUIState";
	private const string MagicCraftingStateName = "MagicStorage.UI.States.CraftingUIState";
	private const string MagicStorageSearchBarName = "MagicStorage.UI.Input.NewUISearchBar";

	private static Type magicBaseStorageUiType;
	private static readonly HashSet<UIState> magicSearchRoots = new();

	private static bool IsMagicStorageState(UIState state) => state != null && (magicBaseStorageUiType != null
		? magicBaseStorageUiType.IsInstanceOfType(state)
		: state.GetType().FullName is MagicStorageStateName or MagicCraftingStateName);

	private static void ObserveMagicSearch(UIState state)
	{
		if (IsMagicStorageState(state) && magicSearchRoots.Add(state)) state.OnLeftClick += MagicSearchClicked;
	}

	private static void ClearMagicSearch()
	{
		foreach (var root in magicSearchRoots) root.OnLeftClick -= MagicSearchClicked;
		magicSearchRoots.Clear();
	}

	private static void MagicSearchClicked(UIMouseEvent evt, UIElement root)
	{
		if (Main.gameMenu || Main.mapFullscreen || MobileMenuSystem.DrawingEditorScene) return;
		for (UIElement element = evt.Target; element != null && element != root; element = element.Parent) {
			if (element.GetType().FullName != MagicStorageSearchBarName) continue;
			MobileTextInputSystem.FocusNativeField(PanelBounds(element));
			return;
		}
	}

	private static void LoadMagicStorageSearch()
	{
		if (!ModLoader.TryGetMod("MagicStorage", out var mod) || !BuiltinPatchSettings.Flag("touch-magicstorage", "searchKeyboard")) return;
		magicBaseStorageUiType = mod.Code.GetType(MagicBaseStorageStateName);
		InterfaceDrawn += ObserveMagicSearch;
		InterfacesCleared += ClearMagicSearch;
	}

	private static void UnloadMagicStorage()
	{
		InterfaceDrawn -= ObserveMagicSearch;
		InterfacesCleared -= ClearMagicSearch;
		ClearMagicSearch();
		magicBaseStorageUiType = null;
	}
}

public partial class MobileInventorySystem
{
	// StorageAccess and portable access anchor a tile entity, but Magic Storage
	// draws its own panel in a layer above the inventory.
	private static bool RequiresNativeTileInventory()
	{
		var anchor = Main.LocalPlayer.tileEntityAnchor;
		if (!anchor.InUse) return false;
		var entity = anchor.GetTileEntity();
		if (entity is ModTileEntity modded && modded.Mod.Name == "MagicStorage") return false;
		return DisplayInventory.Read(entity).Owner == null
			|| !WorldGen.InWorld(entity.Position.X, entity.Position.Y)
			|| !entity.IsTileValidForEntity(entity.Position.X, entity.Position.Y);
	}
}
