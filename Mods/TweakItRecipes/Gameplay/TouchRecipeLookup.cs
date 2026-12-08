using System;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.GameInput;
using Terraria.ModLoader;

namespace MobileJoystick;

internal sealed class TouchRecipeLookup : MobileSystem
{
	private ILHook lookupHook;

	public override void PostSetupContent()
	{
		if (!ModLoader.TryGetMod("TweakItRecipes", out var mod)) return;
		var player = mod.Code.GetType("TweakItRecipes.Features.Recipes.RecipesPlayer");
		var handler = player?.GetMethod(nameof(ModPlayer.ProcessTriggers), new[] { typeof(TriggersSet) });
		if (handler == null || handler.DeclaringType != player) return;
		try {
			lookupHook = new ILHook(handler, PatchLookup);
		}
		catch (Exception error) {
			MobileControlsSession.Logger.Warn("Could not enable touch item lookup for Tweak It - Recipes.", error);
		}
	}

	private static void PatchLookup(ILContext il)
	{
		var cursor = new ILCursor(il);
		if (!cursor.TryGotoNext(MoveType.After, i => i.MatchLdsfld<Main>(nameof(Main.HoverItem)))) {
			MobileControlsSession.Logger.Warn("Could not locate the hovered item in Tweak It - Recipes.");
			return;
		}
		cursor.EmitDelegate<Func<Item, Item>>(ResolveItem);
	}

	private static Item ResolveItem(Item hovered)
	{
		if (hovered is { IsAir: false } || MobileJoystickConfig.Instance?.EnableMobileControls != true) return hovered;
		if (!MobileTouchInput.UsingTouch && !MobileModKeybinds.IsHeld("TweakItRecipes/OpenRecipes")) return hovered;
		return Main.playerInventory ? MobileInventorySystem.TouchRecipeItem() ?? hovered : MobileJoystickInput.GetHeldItem() ?? hovered;
	}

	public override void Unload() => lookupHook?.Dispose();
}
