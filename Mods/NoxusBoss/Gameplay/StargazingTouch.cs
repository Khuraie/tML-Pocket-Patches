using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input.Touch;
using Terraria;
using Terraria.ModLoader;
using Terraria.GameInput;
using System.Reflection;
using MonoMod.RuntimeDetour;

namespace MobileJoystick;

internal sealed class StargazingTouch : MobileSystem
{
	private static Func<bool> isActive;
	private static readonly float panMultiplier = Math.Clamp(MobileLauncher.Patches.BuiltinPatchSettings.Integer("touch-noxusboss", "panPercent", 100), 25, 300) / 100f;
	private static Func<Vector2> getOffset;
	private static Action<Vector2> setOffset;
	private static Hook movementHook;
	private static int stickFinger = -1;
	internal static MobileControlStick MoveStick { get; private set; }
	internal static Vector2 Movement { get; private set; }
	internal static bool ShowMoveSticks => movementHook != null && Active && !MobileJoystickInput.ControlsHidden;
	private static int finger = -1;
	private static Vector2 origin, last;
	private static bool dragging, releaseTap;

	internal static bool SceneActive => isActive != null && !Main.gameMenu && Main.hasFocus && isActive();

	internal static bool Active => getOffset != null && setOffset != null
		&& MobileJoystickConfig.Instance is { EnableMobileControls: true, EnableTouchInput: true } && SceneActive;

	public override void PostSetupContent()
	{
		if (!ModLoader.TryGetMod("NoxusBoss", out var mod)) return;
		var scene = mod.Code.GetType("NoxusBoss.Core.World.GameScenes.Stargazing.StargazingScene");
		if (scene == null) return;
		const BindingFlags sceneProperties = BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy;
		var active = scene.GetProperty("IsActive", sceneProperties);
		if (active?.PropertyType != typeof(bool) || active.GetMethod?.IsStatic != true) return;
		isActive = active.GetMethod.CreateDelegate<Func<bool>>();

		var offset = scene.GetProperty("ViewOffset", sceneProperties);
		if (offset?.PropertyType != typeof(Vector2) || offset.GetMethod?.IsStatic != true || offset.SetMethod?.IsStatic != true) return;
		getOffset = offset.GetMethod.CreateDelegate<Func<Vector2>>();
		setOffset = offset.SetMethod.CreateDelegate<Action<Vector2>>();
		var movement = scene.GetMethod("HandleInputMovement", BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
		if (movement?.ReturnType != typeof(void)) return;
		try { movementHook = new Hook(movement, (Action<Action>)ReadTelescopeMovement); }
		catch (Exception error) { MobileControlsSession.Logger.Warn("Could not bind Solyn telescope movement", error); }
	}

	private static void ReadTelescopeMovement(Action original)
	{
		Vector2 move = Movement;
		if (move == Vector2.Zero || !Active) { original(); return; }
		var input = PlayerInput.Triggers.Current;
		var saved = (input.Left, input.Right, input.Up, input.Down);
		try {
			input.Left |= move.X < -.2f;
			input.Right |= move.X > .2f;
			input.Up |= move.Y < -.2f;
			input.Down |= move.Y > .2f;
			original();
		}
		finally { (input.Left, input.Right, input.Up, input.Down) = saved; }
	}

	internal static (Vector2 Position, bool Pressed)? Sample()
	{
		if (!Active) {
			Reset();
			return null;
		}
		var display = new Vector2(Math.Max(1, TouchPanel.DisplayWidth), Math.Max(1, TouchPanel.DisplayHeight));
		var viewport = Main.instance.GraphicsDevice.Viewport;
		var touches = MobileTouchInput.GetState();
		UpdateMoveStick(touches);
		return ReadGesture(touches, Math.Max(4f, Math.Min(display.X, display.Y) * .008f),
			new Vector2(viewport.Width, viewport.Height) / display);
	}

	// The scene disables ordinary gameplay controls. Capture only a move stick,
	// leaving a second finger free to pan the view or select an object.
	private static void UpdateMoveStick(TouchCollection touches)
	{
		Movement = Vector2.Zero;
		if (ShowMoveSticks) {
			var config = MobileJoystickConfig.Instance;
			foreach (var touch in touches) {
				if (touch.Id == finger || touch.State == TouchLocationState.Released) continue;
				var position = MobileJoystickInput.ScaleTouchPosition(touch.Position);
				if (stickFinger < 0 && touch.State == TouchLocationState.Pressed) {
					var layout = MobileJoystickLayout.CreateControlsLayout(config, PlayerInput.RealScreenWidth, PlayerInput.RealScreenHeight);
					foreach (var stick in layout.Sticks) {
						if (stick.Role != MobileJoystickRole.Move || stick.Radius <= 0 ||
							Vector2.DistanceSquared(stick.Center, position) > stick.Radius * stick.Radius) continue;
						MoveStick = stick;
						stickFinger = touch.Id;
						break;
					}
				}
				if (touch.Id != stickFinger) continue;
				var direction = (position - MoveStick.Center) / MoveStick.Radius;
				float length = direction.Length();
				if (length >= config.JoystickDeadzone) Movement = direction / Math.Max(1f, length);
				return;
			}
		}
		stickFinger = -1;
		MoveStick = default;
	}

	private static (Vector2 Position, bool Pressed)? ReadGesture(TouchCollection touches, float slop, Vector2 scale)
	{
		// The scene selects on mouse-up. Send a tap as two samples at its target,
		// and keep the button released throughout a pan.
		(Vector2, bool)? result = releaseTap ? (last, false) : null;
		releaseTap = false;
		// A cancelled or replaced contact may disappear without a release sample.
		if (finger >= 0) {
			bool ownerPresent = false;
			foreach (var touch in touches) {
				if (touch.Id != finger) continue;
				ownerPresent = true;
				break;
			}
			if (!ownerPresent) finger = -1;
		}
		foreach (var touch in touches) {
			if (touch.Id == stickFinger) continue;
			if (finger < 0 && touch.State == TouchLocationState.Pressed) {
				finger = touch.Id;
				origin = last = touch.Position;
				dragging = false;
			}
			if (touch.Id != finger) continue;
			dragging |= Vector2.DistanceSquared(origin, touch.Position) >= slop * slop;
			if (dragging && touch.Position != last) {
				// NoxusBoss draws selectable objects at ViewOffset * 1.5 and
				// clamps ViewOffset in its own camera update before drawing.
				setOffset(getOffset() + (touch.Position - last) * scale * panMultiplier / 1.5f);
				last = touch.Position;
			}
			if (touch.State == TouchLocationState.Released) {
				finger = -1;
				last = touch.Position;
				releaseTap = !dragging;
				return (last, releaseTap);
			}
			return result ?? (touch.Position, false);
		}
		finger = -1;
		return result ?? (touches.Count > 0 ? (last, false) : null);
	}

	private static void Reset()
	{
		stickFinger = finger = -1;
		Movement = Vector2.Zero;
		MoveStick = default;
		dragging = releaseTap = false;
	}

	public override void OnWorldUnload() => Reset();
	public override void Unload()
	{
		movementHook?.Dispose();
		movementHook = null;
		isActive = null;
		getOffset = null;
		setOffset = null;
		Reset();
	}
}
