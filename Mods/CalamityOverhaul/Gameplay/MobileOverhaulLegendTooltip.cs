using System;
using Microsoft.Xna.Framework;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileJoystick;

// CWR draws the whole legend card in PreDrawTooltip, including rows absent from tML's line list.
internal sealed class MobileOverhaulLegendTooltip : MobileSystem
{
	private ILHook hook;
	internal static MobileInventorySystem View;
	private delegate void PlacePanel(ref Rectangle panel, ref int x, ref int y);

	private static float ContentWidth(float native) => View?.LegendContentWidth ?? native;

	private static void PlaceCard(ref Rectangle card, ref int x, ref int y)
	{
		if (View == null) return;
		View.PlaceLegendTooltip(ref card);
		x = card.X;
		y = card.Y;
	}

	private static bool UseDesktopBackground(bool opaque) => opaque && View == null;

	public override void PostAddRecipes()
	{
		if (!ModLoader.TryGetMod("CalamityOverhaul", out var mod)) return;
		var draw = mod.Code.GetType("CalamityOverhaul.Content.LegendWeapon.LegendTooltipPanel")?.GetMethod("Draw");
		if (draw == null) return;
		try {
			hook = new ILHook(draw, il => {
				var cursor = new ILCursor(il);
				// All rows, the two-column layout and the custom SHPC section use this same width.
				cursor.GotoNext(MoveType.After, i => i.MatchCall(typeof(MathHelper), "Clamp"));
				cursor.Emit(OpCodes.Call, ((Func<float, float>)ContentWidth).Method);

				// Read the measured rectangle and the two locals CWR later uses as its text origin.
				int panel = -1, x = -1, y = -1;
				cursor.GotoNext(i => i.MatchLdsfld<Main>("SettingsEnabled_OpaqueBoxBehindTooltips"));
				if (!cursor.Prev.MatchCall<Rectangle>(".ctor")) throw new InvalidOperationException("Missing legend panel rectangle");
				cursor.GotoPrev(i => i.MatchLdloca(out panel), i => i.MatchLdloc(out x), i => i.MatchLdloc(out y));
				cursor.GotoNext(i => i.MatchLdsfld<Main>("SettingsEnabled_OpaqueBoxBehindTooltips"));
				cursor.Emit(OpCodes.Ldloca, il.Body.Variables[panel]);
				cursor.Emit(OpCodes.Ldloca, il.Body.Variables[x]);
				cursor.Emit(OpCodes.Ldloca, il.Body.Variables[y]);
				cursor.Emit(OpCodes.Call, ((PlacePanel)PlaceCard).Method);
				// Only the desktop tooltip needs to cover a separate opaque vanilla background.
				cursor.Index++;
				cursor.Emit(OpCodes.Call, ((Func<bool, bool>)UseDesktopBackground).Method);
			});
		} catch (Exception error) {
			MobileControlsSession.Logger.Warn("Could not bind Calamity Overhaul legend tooltip layout", error);
		}
	}

	public override void Unload()
	{
		hook?.Dispose();
		hook = null;
		View = null;
	}
}

public partial class MobileInventorySystem
{
	private float legendHeight;

	// CWR reserves 14 logical units on each side of its measured content column.
	internal float LegendContentWidth => Math.Max(13f, MathF.Floor(recipeDetailsBounds.Width / Main.UIScale) - 28f);

	internal void PlaceLegendTooltip(ref Rectangle card)
	{
		float scale = Main.UIScale;
		Rectangle panel = recipeDetailsBounds;
		legendHeight = card.Height * scale;
		int materialRows = (recipeDetailMaterials.Count + cachedDetailMaterialsPerRow - 1) / cachedDetailMaterialsPerRow;
		recipeDetailsMaxScroll = Math.Max(0, legendHeight + materialRows * 36 * layout.Scale - panel.Height);
		recipeDetailsScroll = Math.Clamp(recipeDetailsScroll, 0, recipeDetailsMaxScroll);
		card.Width = Math.Max(1, (int)MathF.Floor(panel.Width / scale));
		card.X = (int)MathF.Round(panel.X / scale);
		card.Y = (int)MathF.Round((panel.Y - recipeDetailsScroll) / scale);
	}
}
