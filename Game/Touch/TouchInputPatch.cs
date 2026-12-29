using System;
using System.Reflection;
using MobileLauncher.Bootstrap.Compatibility;
using MonoMod.RuntimeDetour;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameInput;

namespace MobileLauncher.Patches.Touch;

/// <summary>
/// Publishes the SDL gesture sample as a single game mouse, alongside the
/// independent Android hardware mouse and Terraria's controller navigation.
/// </summary>
internal static class TouchInputPatch
{
    private delegate void OnIsMouseVisibleChangedOrig(bool visible);
    private delegate void OnIsMouseVisibleChangedHook(OnIsMouseVisibleChangedOrig orig, bool visible);
    private delegate MouseState MouseGetStateOrig();
    private delegate MouseState MouseGetStateHook(MouseGetStateOrig orig);
    private delegate void DrawCursorOrig(Vector2 bonus, bool smart);
    private delegate void DrawCursorHook(DrawCursorOrig orig, Vector2 bonus, bool smart);
    private delegate void DrawCursorSingleOrig(SpriteBatch sb, Color color, float rot, float scale, Vector2 manualPosition, int cursorSlot, int specialMode);
    private delegate void DrawCursorSingleHook(DrawCursorSingleOrig orig, SpriteBatch sb, Color color, float rot, float scale, Vector2 manualPosition, int cursorSlot, int specialMode);

    private static Vector2 _lastPosition;
    private static bool _touchPressed;
    private static bool _touchInputActive;
    private static bool _menuPressHeld, _menuPressConsumed;
    private static int _menuPressMode;
    private static Terraria.UI.UIState? _menuPressState;
    private static HardwareMouse? _hardwareMouse;
    private static long _mouseInputCalls, _nextError;
    private static bool _lastDiagnosticPressed;
    private static bool _lastFinalPressed;
    private static long _pressedSamples, _releasedSamples, _finalPressedSamples;
    private static bool _nativeCursorHidden;
    private static long _nextAppContextRefreshMs;
    private static Func<bool>? _pointerDeviceActive;
    private static Func<bool, (bool UseHardware, (Vector2 Position, bool Pressed)? Touch)>? _cachedSdlInput;
    private static Func<Vector2?>? _cachedTouchRightClick;
    private static bool _touchRightDown;
    public static void Apply(List<IDisposable> hooks, Assembly tModLoaderAssembly)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var platform = typeof(Mouse).Assembly.GetType("Microsoft.Xna.Framework.SDL2_FNAPlatform", true)!;
        hooks.Add(new Hook(platform.GetMethod("OnIsMouseVisibleChanged", flags)!,
            (OnIsMouseVisibleChangedHook)OnIsMouseVisibleChangedHookImpl));
        hooks.Add(new Hook(typeof(PlayerInput).GetMethod("MouseInput", flags)!,
            (Action<Action>)PlayerInputMouseInputHook));
        var getState = typeof(Mouse).GetMethod("GetState", flags, null, Type.EmptyTypes, null)!;
        hooks.Add(new Hook(getState, (MouseGetStateHook)MouseGetStateHookImpl));
        foreach (var type in new[] { typeof(Main), typeof(Terraria.Utils) })
        {
            foreach (var method in type.GetMethods(flags).Where(method =>
                method.Name is "DrawCursor" or "DrawCursorSingle" or "DrawInterface_36_Cursor"))
            {
                hooks.Add(CreateCursorVisibilityHook(method));
            }
        }
        ResetTouchState();
        _nextAppContextRefreshMs = 0;
        Patcher.Log("SDL3 finger input active. Gesture and hardware mouse bridge installed.");
    }

    private static IDisposable CreateCursorVisibilityHook(MethodInfo method)
    {
        ParameterInfo[] parameters = method.GetParameters();
        if (parameters.Length == 0 && method.ReturnType == typeof(void))
        {
            return new Hook(method, (Action<Action>)DrawCursorNoArgHook);
        }

        if (parameters.Length == 2 &&
            parameters[0].ParameterType == typeof(Vector2) &&
            parameters[1].ParameterType == typeof(bool) &&
            method.ReturnType == typeof(void))
        {
            return new Hook(method, (DrawCursorHook)DrawCursorMainHook);
        }

        if (parameters.Length == 7 &&
            parameters[0].ParameterType == typeof(SpriteBatch) &&
            parameters[1].ParameterType == typeof(Color) &&
            parameters[2].ParameterType == typeof(float) &&
            parameters[3].ParameterType == typeof(float) &&
            parameters[4].ParameterType == typeof(Vector2) &&
            parameters[5].ParameterType == typeof(int) &&
            parameters[6].ParameterType == typeof(int) &&
            method.ReturnType == typeof(void))
        {
            return new Hook(method, (DrawCursorSingleHook)DrawCursorSingleHookImpl);
        }

        return new RuntimeMethodHook(method, (_, next) =>
            UsesPointerDevice() ? next() : null);
    }

    private static void RefreshAppContextCacheIfNeeded()
    {
        long now = Environment.TickCount64;
        if (now < _nextAppContextRefreshMs)
        {
            return;
        }
        _nextAppContextRefreshMs = now + 250;
        _pointerDeviceActive = AppContext.GetData("MobileLauncher.PointerDeviceActive") as Func<bool>;
        _cachedSdlInput = AppContext.GetData("MobileLauncher.SdlPointerInput") as Func<bool, (bool UseHardware, (Vector2 Position, bool Pressed)? Touch)>;
        _cachedTouchRightClick = AppContext.GetData("MobileLauncher.TouchRightClick") as Func<Vector2?>;
    }

    private static bool UsesPointerDevice()
    {
        if (PlayerInput.UsingGamepad || _hardwareMouse.HasValue)
        {
            return true;
        }

        RefreshAppContextCacheIfNeeded();
        return _pointerDeviceActive?.Invoke() == true;
    }

    private static void OnIsMouseVisibleChangedHookImpl(OnIsMouseVisibleChangedOrig orig, bool visible) =>
        HideNativeCursorPrefix();

    private static MouseState MouseGetStateHookImpl(MouseGetStateOrig orig)
    {
        var state = orig();
        MouseGetStatePostfix(ref state);
        return state;
    }

    private static void DrawCursorNoArgHook(Action orig)
    {
        if (UsesPointerDevice()) orig();
    }

    private static void DrawCursorMainHook(DrawCursorOrig orig, Vector2 bonus, bool smart)
    {
        if (UsesPointerDevice()) orig(bonus, smart);
    }

    private static void DrawCursorSingleHookImpl(
        DrawCursorSingleOrig orig,
        SpriteBatch sb,
        Color color,
        float rot,
        float scale,
        Vector2 manualPosition,
        int cursorSlot,
        int specialMode)
    {
        if (UsesPointerDevice()) orig(sb, color, rot, scale, manualPosition, cursorSlot, specialMode);
    }

    private static void PlayerInputMouseInputHook(Action original)
    {
        _mouseInputCalls++;
        if (_mouseInputCalls == 1) Patcher.Log("Terraria input hook running.");
        try
        {
            if (!_nativeCursorHidden) HideNativeCursorPrefix();
            RefreshAppContextCacheIfNeeded();
            var hardware = HardwareMouse.Read();
            bool requested = Main.hasFocus && hardware.WantsPointer(PlayerInput.UsingGamepad);
            var (useHardware, pointer) = _cachedSdlInput?.Invoke(requested) ?? (requested, null);
            var rightClick = _cachedTouchRightClick?.Invoke();
            if (useHardware)
            {
                ResetTouchState();
                _hardwareMouse = hardware;
            }
            else
            {
                _hardwareMouse = null;
                _touchRightDown = rightClick.HasValue;
                if (rightClick is Vector2 screen) pointer = (screen, false);
                ApplyTouchToPlayerInput(pointer);
                TraceTouch();
                return;
            }
        }
        catch (Exception ex)
        {
            ResetTouchState();
            PlayerInput.MouseKeys.Clear();
            PlayerInput.MouseInfoOld = PlayerInput.MouseInfo;
            PlayerInput.MouseInfo = default;
            ReportError("Touch adapter failed; mouse fallback is disabled", ex);
            return;
        }

        // Keep the game's own button bindings, side buttons, wheel and input-mode logic.
        // Exceptions from the original game or another hook must propagate normally.
        original();
    }

    private static void TraceTouch()
    {
        if (_touchPressed) _pressedSamples++; else _releasedSamples++;
        bool edge = _touchPressed != _lastDiagnosticPressed;
        _lastDiagnosticPressed = _touchPressed;
        if (Patcher.ShouldTrace("adapter"))
        {
            Patcher.TraceMessage("adapter",
                $"calls={_mouseInputCalls}, pressSamples={_pressedSamples}, releaseSamples={_releasedSamples}, " +
                $"active={_touchInputActive}, pressed={_touchPressed}, touch={_lastPosition}, " +
                $"rawScale={PlayerInput.RawMouseScale}, mouse={PlayerInput.MouseInfo.X},{PlayerInput.MouseInfo.Y}, " +
                $"keys=[{string.Join(",", PlayerInput.MouseKeys)}], gameActive={Main.instance?.IsActive}, " +
                $"menu={Main.gameMenu}/{Main.menuMode}, screen={Main.screenWidth}x{Main.screenHeight}", edge);
        }
    }

    public static void FinalInputDiagnosticPostfix()
    {
        bool pressed = Main.mouseLeft;
        if (pressed) _finalPressedSamples++;
        bool edge = pressed != _lastFinalPressed;
        _lastFinalPressed = pressed;
        if (Patcher.ShouldTrace("terraria-input"))
        {
            Patcher.TraceMessage(
                "terraria-input",
                $"left={Main.mouseLeft}, leftRelease={Main.mouseLeftRelease}, " +
                $"triggerLeft={PlayerInput.Triggers.Current.MouseLeft}, pressedSamples={_finalPressedSamples}, " +
                $"mouse={Main.mouseX},{Main.mouseY}, inputMode={PlayerInput.CurrentInputMode}, " +
                $"gameActive={Main.instance?.IsActive}, menu={Main.gameMenu}/{Main.menuMode}",
                edge);
        }
    }

    public static void MouseGetStatePostfix(ref MouseState __result)
    {
        if (_hardwareMouse is { } hardware)
        {
            __result = hardware.Snapshot(__result, PlayerInput.RealScreenWidth, PlayerInput.RealScreenHeight, PlayerInput.RawMouseScale);
            return;
        }
        if (PlayerInput.UsingGamepad && !_touchInputActive) return;

        var scale = PlayerInput.RawMouseScale;
        __result = TouchSnapshot(HardwareMouse.RawCoordinate(_lastPosition.X, scale.X),
            HardwareMouse.RawCoordinate(_lastPosition.Y, scale.Y), __result.ScrollWheelValue,
            _touchPressed && !MenuPressConsumed(), _touchRightDown);
    }

    internal static MouseState TouchSnapshot(int x, int y, int wheel, bool pressed, bool rightDown) =>
        new(x, y, wheel, pressed && !rightDown ? ButtonState.Pressed : ButtonState.Released,
            ButtonState.Released, rightDown ? ButtonState.Pressed : ButtonState.Released,
            ButtonState.Released, ButtonState.Released);

    public static bool HideGameCursorPrefix()
    {
        SDL2.SDL.SDL_ShowCursor(0);
        return false;
    }

    public static bool SkipGameCursorLayer()
    {
        return false;
    }

    public static bool SkipDirectCursorTextureDraw()
    {
        return false;
    }

    public static bool HideNativeCursorPrefix()
    {
        SDL2.SDL.SDL_ShowCursor(0);
        _nativeCursorHidden = true;
        return false;
    }

    private static bool MenuPressConsumed()
    {
        // A held press belongs to the menu that received its DOWN. Widgets may
        // poll Mouse.GetState again after switching UIState in the same frame.
        if (!_menuPressHeld || _menuPressConsumed) return _menuPressConsumed;
        var state = Main.gameMenu && Main.menuMode == 888 ? Main.MenuUI?.CurrentState : null;
        bool fromHub = _menuPressState is Terraria.GameContent.UI.States.UIWorkshopHub;
        bool toHub = state is Terraria.GameContent.UI.States.UIWorkshopHub;
        if ((fromHub || toHub) && (!Main.hasFocus || Main.menuMode != _menuPressMode
            || !ReferenceEquals(state, _menuPressState)))
            _menuPressConsumed = true;
        return _menuPressConsumed;
    }

    private static void ApplyTouchToPlayerInput((Vector2 Position, bool Pressed)? pointer)
    {
        _touchInputActive = pointer.HasValue;
        _touchPressed = pointer?.Pressed == true;
        if (pointer.HasValue) _lastPosition = pointer.Value.Position;
        if (!_touchPressed)
        {
            _menuPressHeld = _menuPressConsumed = false;
            _menuPressState = null;
        }
        else if (!_menuPressHeld && Main.gameMenu)
        {
            _menuPressHeld = true;
            _menuPressMode = Main.menuMode;
            _menuPressState = Main.menuMode == 888 ? Main.MenuUI?.CurrentState : null;
        }

        int wheel = Mouse.GetState().ScrollWheelValue;
        PlayerInput.ScrollWheelValue += wheel;
        PlayerInput.MouseInfoOld = PlayerInput.MouseInfo;
        PlayerInput.MouseKeys.Clear();
        PlayerInput.Triggers.Current.UsedMovementKey = false;
        if (!pointer.HasValue && PlayerInput.UsingGamepad) return;

        var mouse = TouchSnapshot((int)_lastPosition.X, (int)_lastPosition.Y, wheel,
            _touchPressed && !MenuPressConsumed(), _touchRightDown);
        PlayerInput.MouseInfo = mouse;
        bool changed = mouse != PlayerInput.MouseInfoOld;
        if (changed || pointer.HasValue)
        {
            PlayerInput.MouseX = mouse.X;
            PlayerInput.MouseY = mouse.Y;
        }
        if (changed)
        {
            if (!PlayerInput.PreventFirstMousePositionGrab) PlayerInput.SettingsForUI.SetCursorMode(CursorMode.Mouse);
            PlayerInput.PreventFirstMousePositionGrab = false;
        }
        if (Main.instance?.IsActive == true)
        {
            if (mouse.LeftButton == ButtonState.Pressed) PlayerInput.MouseKeys.Add("Mouse1");
            if (mouse.RightButton == ButtonState.Pressed) PlayerInput.MouseKeys.Add("Mouse2");
        }
        if (changed || mouse.LeftButton == ButtonState.Pressed || mouse.RightButton == ButtonState.Pressed)
            PlayerInput.CurrentInputMode = InputMode.Mouse;
    }

    private static void ResetTouchState()
    {
        _lastPosition = default;
        _hardwareMouse = null;
        _touchRightDown = false;
        _menuPressHeld = _menuPressConsumed = false;
        _menuPressState = null;
        _touchPressed = false;
        _touchInputActive = false;
    }

    internal static void ReportHeartbeat()
    {
        // Read counters only. SDL polling and game state must stay on the game thread.
        Patcher.Log($"Heartbeat: tick={Environment.TickCount64}, " +
            $"mouseInputCalls={System.Threading.Volatile.Read(ref _mouseInputCalls)}, " +
            $"pressSamples={System.Threading.Volatile.Read(ref _pressedSamples)}, " +
            $"releaseSamples={System.Threading.Volatile.Read(ref _releasedSamples)}, " +
            $"finalPressedSamples={System.Threading.Volatile.Read(ref _finalPressedSamples)}.");
    }

    private static void ReportError(string message, Exception error)
    {
        long now = Environment.TickCount64;
        if (now < _nextError) return;
        _nextError = now + 5000;
        Patcher.Log($"{message}: {error}");
    }
}
