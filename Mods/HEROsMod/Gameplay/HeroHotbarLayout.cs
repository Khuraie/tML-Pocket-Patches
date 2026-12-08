using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.GameInput;
using Terraria.ModLoader;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	// Same profile key as the original legacy view adapter.
	private const string HeroHotbarId = "HEROsMod.Legacy/masterView/GameScreen/ServiceHotbar/ServiceHotbar";
	private static readonly List<ILHook> heroHotbarHooks = new();
	private static Type heroServiceBar, heroSubBar;
	private static Func<object> getHeroServiceBar;
	private static Func<object, float> heroBarWidth, heroBarHeight, heroShownY, heroSubShownY;
	private static Func<object, object> heroChild, heroArrow;
	private static Func<object, bool> heroBarVisible;
	private static Func<object, Vector2> heroBarPosition;
	private static int heroBarSeen = -1;

	private static void LoadHeroHotbar(Mod hero)
	{
		var view = hero.Code.GetType("HEROsMod.UIKit.UIView");
		heroServiceBar = hero.Code.GetType("HEROsMod.HEROsModServices.ServiceHotbar");
		heroSubBar = hero.Code.GetType("HEROsMod.UIKit.UIComponents.UIHotbar");
		try {
			var getter = hero.Code.GetType("HEROsMod.HEROsMod")?.GetProperty("ServiceHotbar", Flags)?.GetMethod;
			getHeroServiceBar = getter?.CreateDelegate<Func<object>>();
			heroBarWidth = CompilePropertyGetter<float>(view?.GetProperty("Width"));
			heroBarHeight = CompilePropertyGetter<float>(view?.GetProperty("Height"));
			heroBarPosition = CompilePropertyGetter<Vector2>(view?.GetProperty("DrawPosition"));
			heroBarVisible = CompilePropertyGetter<bool>(view?.GetProperty("Visible"));
			heroShownY = CompilePropertyGetter<float>(heroServiceBar?.GetProperty("_shownYPosition", Flags));
			heroSubShownY = CompilePropertyGetter<float>(heroSubBar?.GetProperty("shownPosition", Flags));
			heroChild = CompileFieldGetter<object>(heroServiceBar?.GetField("HotBarChild", Flags));
			heroArrow = CompileFieldGetter<object>(heroServiceBar?.GetField("collapseArrow", Flags));
			if (getHeroServiceBar == null || heroBarWidth == null || heroBarHeight == null || heroBarPosition == null
				|| heroBarVisible == null || heroShownY == null || heroSubShownY == null || heroChild == null || heroArrow == null) throw new MissingMemberException("HERO hotbar geometry");

			// Patch the callers: the small UIKit anchor getters may already be inlined.
			heroHotbarHooks.Add(new ILHook(heroServiceBar.GetMethod("Update", Flags), il =>
				ShiftHeroAnchorCalls(il, heroServiceBar, "get__shownYPosition")));
			heroHotbarHooks.Add(new ILHook(heroSubBar.GetMethod("DoSlideMovement", Flags), il => {
				ShiftHeroAnchorCalls(il, heroSubBar, "get_shownPosition");
				ShiftHeroAnchorCalls(il, heroSubBar, "get_hiddenPosition");
			}));
			// The scissor rectangle uses shownPosition for its top and the service
			// bar's current Position.Y for its bottom, before HERO applies UIScale.
			heroHotbarHooks.Add(new ILHook(heroSubBar.GetMethod("Draw", Flags), il =>
				ShiftHeroAnchorCalls(il, heroSubBar, "get_shownPosition")));
			heroHotbarHooks.Add(new ILHook(view.GetMethod("CenterXAxisToParentCenter", Flags), il => {
				var cursor = new ILCursor(il);
				if (!cursor.TryGotoNext(MoveType.After, i => IsHeroCall(i, view, "GetParentCenter")))
					throw new MissingMethodException("HERO parent center");
				cursor.Emit(OpCodes.Ldarg_0);
				cursor.EmitDelegate<Func<Vector2, object, Vector2>>((center, bar) => {
					if (IsHeroHotbar(bar)) center.X += HeroBarOffset().X;
					return center;
				});
			}));

			ExternalUiLayoutRegistry.RegisterProfile(HeroHotbarId, "ModUI", () => heroBarSeen == observedFrame,
				HeroBarBounds, () => { }, canScale: true, displayName: "ServiceHotbar");
		}
		catch (Exception error) {
			UnloadHeroHotbar();
			MobileControlsSession.Logger.Warn("Could not bind HERO's toolbar layout", error);
		}
	}

	private static bool IsHeroCall(Instruction instruction, Type owner, string method) =>
		instruction.Operand is MethodReference call && call.DeclaringType.FullName == owner.FullName && call.Name == method;

	private static void ShiftHeroAnchorCalls(ILContext il, Type owner, string getter)
	{
		var cursor = new ILCursor(il);
		bool found = false;
		while (cursor.TryGotoNext(MoveType.After, i => IsHeroCall(i, owner, getter))) {
			cursor.EmitDelegate<Func<float, float>>(y => y + HeroBarOffset().Y);
			found = true;
		}
		if (!found) throw new MissingMethodException(owner.FullName, getter);
	}

	private static bool IsHeroHotbar(object view) => heroServiceBar?.IsInstanceOfType(view) == true || heroSubBar?.IsInstanceOfType(view) == true;

	private static Vector2 HeroBarOffset()
	{
		if (MobileJoystickConfig.Instance?.EnableMobileControls != true || ExternalUiLayoutRegistry.Layout(HeroHotbarId) is not { } layout
			|| getHeroServiceBar() is not { } bar || Main.UIScale <= 0f) return Vector2.Zero;
		var screen = new Vector2(PlayerInput.RealScreenWidth, PlayerInput.RealScreenHeight) / Main.UIScale;
		if (screen.X <= 0 || screen.Y <= 0) return Vector2.Zero;
		var half = new Vector2(heroBarWidth(bar), heroBarHeight(bar)) / 2f;
		float scale = Math.Clamp(layout.Scale, .5f, 2f);
		var scaledHalf = half * scale;
		float shown = heroShownY(bar);
		float above = heroArrow(bar) is { } arrow ? heroBarHeight(arrow) : 0f;
		float halfWidth = half.X;
		if (heroChild(bar) is { } child && heroBarVisible(child)) {
			above += Math.Max(0f, shown - heroSubShownY(child));
			halfWidth = Math.Max(halfWidth, heroBarWidth(child) / 2f);
		}
		float marginX = Math.Min(halfWidth * scale, screen.X / 2f);
		float bottom = screen.Y - Math.Min(scaledHalf.Y, screen.Y / 2f);
		var minimum = new Vector2(marginX, Math.Min(scaledHalf.Y + above * scale, bottom));
		var maximum = new Vector2(screen.X - marginX, bottom);
		var center = Vector2.Clamp(new Vector2(layout.CenterX, layout.CenterY) * screen, minimum, maximum);
		// Scale about the service bar's top-center so its closed body still
		// disappears below screenHeight, leaving the arrow accessible above it.
		return center - new Vector2(Main.screenWidth / 2f, shown + scaledHalf.Y);
	}

	private static bool TryGetHeroBarScale(object view, out Vector2 pivot, out float scale)
	{
		pivot = Vector2.Zero;
		scale = 1f;
		if (!IsHeroHotbar(view) || MobileJoystickConfig.Instance?.EnableMobileControls != true
			|| ExternalUiLayoutRegistry.Layout(HeroHotbarId) is not { } layout || getHeroServiceBar() is not { } bar) return false;
		scale = Math.Clamp(layout.Scale, .5f, 2f);
		if (scale == 1f) return false;
		pivot = heroBarPosition(bar);
		return true;
	}

	private static Rectangle HeroBarBounds()
	{
		if (getHeroServiceBar?.Invoke() is not { } bar) return Rectangle.Empty;
		TryGetHeroBarScale(bar, out _, out float scale);
		Vector2 top = heroBarPosition(bar);
		float width = heroBarWidth(bar) * scale;
		return ScreenBounds(top.X - width / 2f, top.Y, width, heroBarHeight(bar) * scale, Main.UIScale);
	}

	private static void UnloadHeroHotbar()
	{
		foreach (var hook in heroHotbarHooks) hook.Dispose();
		heroHotbarHooks.Clear();
		ExternalUiLayoutRegistry.Remove(HeroHotbarId);
		heroServiceBar = heroSubBar = null;
		getHeroServiceBar = null;
		heroBarWidth = heroBarHeight = heroShownY = heroSubShownY = null;
		heroChild = heroArrow = null;
		heroBarVisible = null;
		heroBarPosition = null;
		heroBarSeen = -1;
	}
}
