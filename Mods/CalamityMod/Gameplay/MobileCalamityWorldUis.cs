using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input.Touch;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using Terraria;
using Terraria.GameInput;
using Terraria.ModLoader;

namespace MobileJoystick;

public sealed partial class MobileCalamityUiSystem
{
	private static bool worldUisSubscribed;
	private static uint exoSelectionDrawTick;
	private static Vector2? pendingExoClick;
	private static int exoTouchFinger = int.MinValue;

	private static Func<object> getActivePopupGui;
	private static Type draedonsLogGuiType;
	private static FieldInfo popupActiveField, popupFadeField, logHoverField;
	private static Asset<Texture2D> logPageTexture, logArrowTexture;
	private static Vector2? pendingLogTap;
	private static int logTouchFinger = int.MinValue;

	private void RegisterWorldUis(Mod calamity)
	{
		Type exoUi = calamity.Code.GetType("CalamityMod.UI.DraedonSummoning.ExoMechSelectionUI");
		if (exoUi?.GetMethod("Draw", Flags, null, Type.EmptyTypes, null) is { IsStatic: true } exoDraw && exoDraw.ReturnType == typeof(void)) {
			hooks.Add(new Hook(exoDraw, (Action<Action>)DrawExoMechSelection));
		}

		Type popupMgr = calamity.Code.GetType("CalamityMod.UI.PopupGUIManager");
		Type popupBase = calamity.Code.GetType("CalamityMod.UI.PopupGUI");
		draedonsLogGuiType = calamity.Code.GetType("CalamityMod.UI.DraedonLogs.DraedonsLogGUI");
		if (popupMgr?.GetMethod("UpdateAndDraw", Flags, null, new[] { typeof(SpriteBatch) }, null) is { IsStatic: true } popupDraw
			&& popupDraw.ReturnType == typeof(void)
			&& popupMgr.GetProperty("GetActiveGUI", Flags)?.GetMethod is { IsStatic: true } getActive
			&& popupBase != null && draedonsLogGuiType != null) {
			popupActiveField = popupBase.GetField("Active", Flags);
			popupFadeField = popupBase.GetField("FadeTime", Flags);
			logHoverField = draedonsLogGuiType.GetField("HoveringOverBook", Flags);
			if (popupActiveField?.FieldType == typeof(bool) && popupFadeField?.FieldType == typeof(int) && logHoverField?.FieldType == typeof(bool)) {
				ModContent.RequestIfExists<Texture2D>("CalamityMod/UI/DraedonLogs/DraedonsLogPage", out logPageTexture);
				ModContent.RequestIfExists<Texture2D>("CalamityMod/UI/DraedonLogs/DraedonsLogArrow", out logArrowTexture);
				getActivePopupGui = () => getActive.Invoke(null, null);
				hooks.Add(new Hook(popupDraw, (Action<Action<SpriteBatch>, SpriteBatch>)DrawPopupGui));
			}
		}

		if (!worldUisSubscribed) {
			MobileJoystickInput.ReadModContacts += HandleCalamityModContacts;
			MobileJoystickInput.InputReset += ResetWorldUis;
			worldUisSubscribed = true;
		}
	}

	private static void ResetWorldUis()
	{
		pendingExoClick = null;
		exoTouchFinger = int.MinValue;
		pendingLogTap = null;
		logTouchFinger = int.MinValue;
	}

	private static void UnloadWorldUis()
	{
		if (worldUisSubscribed) {
			MobileJoystickInput.ReadModContacts -= HandleCalamityModContacts;
			MobileJoystickInput.InputReset -= ResetWorldUis;
			worldUisSubscribed = false;
		}
		ResetWorldUis();
		exoSelectionDrawTick = 0;
		getActivePopupGui = null;
		draedonsLogGuiType = null;
		popupActiveField = popupFadeField = logHoverField = null;
		logPageTexture = logArrowTexture = null;
	}

	private static void HandleCalamityModContacts(List<MobileTouchContact> contacts)
	{
		if (MobileJoystickConfig.Instance?.EnableMobileControls != true || Main.gameMenu || !Main.hasFocus || Main.mapFullscreen) {
			ResetWorldUis();
			ResetCodebreakerScroll();
			return;
		}
		if (ReadCodebreakerScroll(contacts)) MobileJoystickInput.ConsumeModTouch();
		if (ReadDraedonLogContacts(contacts)) { MobileJoystickInput.ConsumeModTouch(); return; }
		if (ReadExoMechContacts(contacts)) MobileJoystickInput.ConsumeModTouch();
	}

	private static bool TryHitExoIcon(Vector2 point, out Vector2 iconCenter)
	{
		Vector2 basePos = Main.LocalPlayer.Top + Vector2.UnitY * 105f - Main.screenPosition;
		float radius = MathF.Max(42f, 44f * Main.UIScale);
		float radiusSq = radius * radius;
		Vector2[] centers = {
			basePos + new Vector2(-78f, -124f),
			basePos + new Vector2(0f, -140f),
			basePos + new Vector2(78f, -124f)
		};
		for (int i = 0; i < centers.Length; i++) {
			if (Vector2.DistanceSquared(point, centers[i]) <= radiusSq) {
				iconCenter = centers[i];
				return true;
			}
		}
		iconCenter = default;
		return false;
	}

	private static bool ReadExoMechContacts(List<MobileTouchContact> contacts)
	{
		if (Main.playerInventory || MobileChatSystem.IsOpen || Main.GameUpdateCount - exoSelectionDrawTick > 2) {
			pendingExoClick = null;
			exoTouchFinger = int.MinValue;
			return false;
		}
		if (exoTouchFinger != int.MinValue) {
			int idx = contacts.FindIndex(c => c.Id == exoTouchFinger);
			if (idx >= 0) {
				if (contacts[idx].IsReleased) exoTouchFinger = int.MinValue;
				contacts.RemoveAt(idx);
				return true;
			}
			exoTouchFinger = int.MinValue;
		}
		for (int i = 0; i < contacts.Count; i++) {
			var touch = contacts[i];
			if (touch.Id < 0 || MobileJoystickInput.ButtonOwnsContact(touch.Id) || touch.State != TouchLocationState.Pressed) continue;
			if (!TryHitExoIcon(touch.Position, out Vector2 center)) continue;
			exoTouchFinger = touch.Id;
			pendingExoClick = center;
			contacts.RemoveAt(i);
			return true;
		}
		return false;
	}

	private static void DrawExoMechSelection(Action orig)
	{
		exoSelectionDrawTick = Main.GameUpdateCount;
		Vector2? click = pendingExoClick;
		pendingExoClick = null;
		if (!click.HasValue || Main.playerInventory || !Main.hasFocus) {
			orig();
			return;
		}
		int x = Main.mouseX, y = Main.mouseY;
		bool left = Main.mouseLeft, release = Main.mouseLeftRelease;
		try {
			Main.mouseX = (int)MathF.Round(click.Value.X);
			Main.mouseY = (int)MathF.Round(click.Value.Y);
			Main.mouseLeft = Main.mouseLeftRelease = true;
			orig();
		}
		finally {
			Main.mouseX = x; Main.mouseY = y;
			Main.mouseLeft = left; Main.mouseLeftRelease = release;
		}
	}

	private static object GetActiveDraedonLog()
	{
		if (getActivePopupGui == null || draedonsLogGuiType == null) return null;
		object gui = getActivePopupGui();
		if (gui == null || !draedonsLogGuiType.IsInstanceOfType(gui)) return null;
		return (bool)popupActiveField.GetValue(gui) && (int)popupFadeField.GetValue(gui) >= 30 ? gui : null;
	}

	private static bool ReadDraedonLogContacts(List<MobileTouchContact> contacts)
	{
		if (GetActiveDraedonLog() == null) {
			pendingLogTap = null;
			logTouchFinger = int.MinValue;
			return false;
		}
		if (logTouchFinger != int.MinValue) {
			int idx = contacts.FindIndex(c => c.Id == logTouchFinger);
			if (idx >= 0) {
				if (contacts[idx].IsReleased) logTouchFinger = int.MinValue;
				contacts.RemoveAt(idx);
				return true;
			}
			logTouchFinger = int.MinValue;
		}
		for (int i = 0; i < contacts.Count; i++) {
			var touch = contacts[i];
			if (touch.Id < 0 || MobileJoystickInput.ButtonOwnsContact(touch.Id) || touch.State != TouchLocationState.Pressed) continue;
			logTouchFinger = touch.Id;
			pendingLogTap = touch.Position;
			contacts.RemoveAt(i);
			return true;
		}
		return false;
	}

	private static void DrawPopupGui(Action<SpriteBatch> orig, SpriteBatch batch)
	{
		Vector2? tap = pendingLogTap;
		pendingLogTap = null;
		object log = GetActiveDraedonLog();
		if (log == null) {
			orig(batch);
			return;
		}
		if (!tap.HasValue) {
			if (!MobileTouchInput.UsingTouch) { orig(batch); return; }
			bool prevLeft = Main.mouseLeft, prevRelease = Main.mouseLeftRelease;
			try { Main.mouseLeft = Main.mouseLeftRelease = false; orig(batch); }
			finally { Main.mouseLeft = prevLeft; Main.mouseLeftRelease = prevRelease; }
			return;
		}
		if (logPageTexture?.Value is not Texture2D pageTex) {
			orig(batch);
			return;
		}

		// Compute book & arrow areas matching DraedonsLogGUI.Draw (InterfaceScaleType.None).
		float screenW = Main.screenWidth, screenH = Main.screenHeight;
		float xRes = screenW / 2560f, yRes = screenH / 1440f;
		Vector2 scale = new Vector2(screenW, screenH) / pageTex.Size();
		scale.Y *= 1.5f;
		scale *= 0.25f;
		float yPageTop = screenH * 0.25f;
		int halfW = (int)(pageTex.Width * scale.X);
		Rectangle bookRect = new((int)(screenW * 0.5f) - halfW, (int)yPageTop, halfW * 2, (int)(pageTex.Height * scale.Y));

		Vector2 target = tap.Value;
		bool insideBook = bookRect.Contains(target.ToPoint());
		if (logArrowTexture?.Value is Texture2D arrowTex) {
			float yBottom = yPageTop + 506f * yRes;
			Rectangle leftArrow = new((int)(screenW * 0.5f - 80f), (int)yBottom,
				Math.Max(1, (int)(arrowTex.Width * xRes * 0.6f)), Math.Max(1, (int)(arrowTex.Height * yRes * 0.6f)));
			Rectangle rightArrow = new((int)(screenW * 0.5f + 40f), (int)yBottom,
				Math.Max(1, (int)(arrowTex.Width * xRes)), Math.Max(1, (int)(arrowTex.Height * yRes)));
			Rectangle leftPad = leftArrow; leftPad.Inflate(24, 24);
			Rectangle rightPad = rightArrow; rightPad.Inflate(24, 24);
			if (leftPad.Contains(target.ToPoint())) { target = leftArrow.Center.ToVector2(); insideBook = true; }
			else if (rightPad.Contains(target.ToPoint())) { target = rightArrow.Center.ToVector2(); insideBook = true; }
		}

		int x = Main.mouseX, y = Main.mouseY;
		bool left = Main.mouseLeft, release = Main.mouseLeftRelease;
		try {
			// Set HoveringOverBook before Update() runs so an inside/arrow tap never closes the log.
			logHoverField.SetValue(log, insideBook);
			Main.mouseX = (int)MathF.Round(target.X);
			Main.mouseY = (int)MathF.Round(target.Y);
			Main.mouseLeft = Main.mouseLeftRelease = true;
			orig(batch);
		}
		finally {
			Main.mouseX = x; Main.mouseY = y;
			Main.mouseLeft = left; Main.mouseLeftRelease = release;
		}
	}
}
