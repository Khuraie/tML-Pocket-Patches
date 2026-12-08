using MobileLauncher.Patches;
using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria.ModLoader;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	private static Hook cheatSheetClipHook;
	private static Rectangle ClipCheatSheet(Func<SpriteBatch, Rectangle, Rectangle> next, SpriteBatch batch, Rectangle bounds)
		=> LegacyUiTransform.IntersectClip(batch, next(batch, bounds));

	private static Func<object, Vector2> CheatSheetShownPosition(Type type, LegacyViewApi api)
	{
		for (Type owner = type; owner != null && owner != api.BaseView; owner = owner.BaseType) {
			var field = owner.GetField("shownPosition", Flags | BindingFlags.DeclaredOnly);
			if (field?.FieldType == typeof(Vector2)) return CompileFieldGetter<Vector2>(field);
			var property = owner.GetProperty("shownPosition", Flags | BindingFlags.DeclaredOnly);
			if (property?.PropertyType == typeof(float) && CompilePropertyGetter<float>(property) is { } shownY)
				return view => new Vector2(api.LocalPosition(view).X, shownY(view));
		}
		return null;
	}

	private static void RegisterCheatSheetViews()
	{
		if (ModLoader.TryGetMod("CheatSheet", out Mod cheat)) {
			var clip = cheat.GetType().GetMethod("GetClippingRectangle", Flags, null, [typeof(SpriteBatch), typeof(Rectangle)], null);
			if (BuiltinPatchSettings.Flag("touch-cheatsheet", "scrollClip") && clip?.IsStatic == true && clip.ReturnType == typeof(Rectangle)) {
				try { cheatSheetClipHook = new Hook(clip, (Func<Func<SpriteBatch, Rectangle, Rectangle>, SpriteBatch, Rectangle, Rectangle>)ClipCheatSheet); }
				catch (Exception error) { MobileControlsSession.Logger.Warn("Could not bind CheatSheet's nested scroll clip", error); }
			}
			Type view = cheat.Code.GetType("CheatSheet.UI.UIView");
			var roots = new List<FieldInfo>();
			if (view != null) foreach (FieldInfo field in cheat.GetType().GetFields(Flags))
				if (!field.IsStatic && view.IsAssignableFrom(field.FieldType)) roots.Add(field);
			RegisterLegacyView(cheat, "CheatSheet.UI.UIView", "CheatSheet: All Cheat Sheet", () => {
				var result = new List<(string, object)>();
				foreach (FieldInfo field in roots) if (field.GetValue(cheat) is object root) result.Add((field.Name, root));
				Type config = cheat.Code.GetType("CheatSheet.Menus.ConfigurationTool");
				if (config?.GetField("configurationWindow", Flags)?.GetValue(null) is object window) result.Add(("configurationWindow", window));
				return result;
			}, shownPosition: CheatSheetShownPosition);
		}
	}
}
