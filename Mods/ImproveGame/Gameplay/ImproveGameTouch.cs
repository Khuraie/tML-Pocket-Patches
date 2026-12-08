using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input.Touch;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.GameInput;
using Terraria.UI;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
    private static Hook improveTouchHook;
    private static int improveFinger = -1;
    private static Vector2 improvePointer;
    private static bool dismissMasterOnRelease, waitForImproveMouseUp;
    private static void ResetImproveTouchPointer()
    {
        improveFinger = -1;
        dismissMasterOnRelease = waitForImproveMouseUp = false;
    }

    private static void LoadImproveTouch(Assembly assembly)
    {
        var manager = assembly.GetType("ImproveGame.UIFramework.EventTriggerManager");
        var update = manager?.GetMethod("UpdateUI", new[] { typeof(GameTime) });
        if (update?.IsStatic != true || update.ReturnType != typeof(void)) return;
        var master = assembly.GetType("ImproveGame.UI.MasterControl.MasterControlGUI");
        var availableFunctions = CompilePropertyGetter<UIElement>(master?.GetProperty("AvailableFunctions"));
        var component = assembly.GetType("ImproveGame.UI.MasterControl.Components.GenericMCFComponent");
        var function = CompilePropertyGetter<object>(component?.GetProperty("MasterControlFunction"));
        UIElement FindPressedButton() {
            if (component == null || function == null || availableFunctions == null
                || masterPinned?.GetValue(null) is not true || masterOpened?.GetValue(null) is not true) return null;
            var button = FindAvailableMasterButton(drawingImprovePanels, master, availableFunctions, component)
                ?? FindAvailableMasterButton(visibleImprovePanels, master, availableFunctions, component);
            return button != null && function(button) != null ? button : null;
        }
        var focus = manager.GetProperty("FocusUIElement");
        var setFocus = focus?.PropertyType == typeof(UIElement) && focus.SetMethod?.IsStatic == true
            ? focus.SetMethod.CreateDelegate<Action<UIElement>>() : null;
        UIElement.MouseEvent onFunctionDown = (evt, element) => {
            // CanSetFocusTarget uses last tick's hover. A touch can land directly on a
            // tile and open a lower-priority window before its trigger examines this down.
            setFocus?.Invoke(evt.Target);
            dismissMasterOnRelease = true;
        };
        dismissMasterOnRelease = waitForImproveMouseUp = false;
        Func<UIElement> getButton = FindPressedButton;
        improveTouchHook = new Hook(update, (Action<Action<GameTime>, GameTime>)((next, time) =>
            UpdateImproveTouch(next, time, getButton, onFunctionDown)));
    }

    private static void UpdateImproveTouch(Action<GameTime> next, GameTime time, Func<UIElement> getButton,
        UIElement.MouseEvent onFunctionDown)
    {
        if (!Main.hasFocus || Main.gameMenu || Main.mapFullscreen || Main.ingameOptionsWindow || Main.inFancyUI
            || MobileChatSystem.IsOpen || MobileTrackpad.Enabled || PlayerInput.UsingGamepad || MobileTouchInput.UsingKeyboardMouse
            || MobileJoystickConfig.Instance is not { EnableMobileControls: true, EnableTouchInput: true }) {
            ResetImproveTouchPointer();
            next(time);
            return;
        }

        bool wasDown = improveFinger >= 0;
        bool hasTouch = TryReadImprovePointer(out bool down);
        if (!hasTouch && (!waitForImproveMouseUp || !MobileTouchInput.UsingTouch || !Main.mouseLeft)) {
            waitForImproveMouseUp = false;
            next(time);
            return;
        }

        UIElement button = null;
        if (hasTouch && down && !wasDown) {
            dismissMasterOnRelease = false;
            button = getButton();
        }

        // GenericMCFComponent invokes the function and then raises UIElement.OnLeftMouseDown.
        // Observe actual dispatch so an obscured tile cannot dismiss the master control.
        int x = Main.mouseX, y = Main.mouseY;
        bool left = Main.mouseLeft;
        try {
            if (button != null) button.OnLeftMouseDown += onFunctionDown;
            if (hasTouch) {
                Main.mouseX = (int)improvePointer.X;
                Main.mouseY = (int)improvePointer.Y;
            }
            Main.mouseLeft = hasTouch && down;
            next(time);
        }
        finally {
            if (button != null) button.OnLeftMouseDown -= onFunctionDown;
            Main.mouseX = x;
            Main.mouseY = y;
            Main.mouseLeft = left;
        }

        if (hasTouch && !down) {
            // The touch-opened master has priority over the window its tile just opened.
            // Let the mod finish the matching Up/Click before hiding that overlay.
            if (dismissMasterOnRelease && masterPinned?.GetValue(null) is true) masterOpened.SetValue(null, false);
            dismissMasterOnRelease = false;
            waitForImproveMouseUp = true;
        }
    }

    private static UIElement FindAvailableMasterButton(List<(UIElement Root, float Scale, string Name)> panels,
        Type master, Func<object, UIElement> availableFunctions, Type component)
    {
        foreach (var (root, _, _) in panels) {
            if (root.GetType() != master || availableFunctions(root) is not UIElement available) continue;
            // Only selectable tiles in the available list participate. The pin, title,
            // scrollbar and unavailable list keep their own behavior.
            UIElement button = null;
            for (var hit = root.GetElementAt(improvePointer); hit != null; hit = hit.Parent) {
                if (hit == available) return button;
                if (component.IsInstanceOfType(hit)) button = hit;
            }
        }
        return null;
    }

    private static bool TryReadImprovePointer(out bool down)
    {
        down = false;
        if (improveFinger < 0 && drawingImprovePanels.Count == 0 && visibleImprovePanels.Count == 0) return false;
        var touches = MobileTouchInput.GetState();
        foreach (var touch in touches) {
            var point = MobileJoystickInput.ScaleTouchPosition(touch.Position);
            if (improveFinger < 0) {
                if (touch.State != TouchLocationState.Pressed || MobileInventorySystem.OwnsContact(touch.Id)
                    || MobileJoystickInput.ContactBelongsToControl(new MobileTouchContact(touch.Id, point, touch.State))
                    || !(HitsImprovePanel(drawingImprovePanels, point) || HitsImprovePanel(visibleImprovePanels, point))) continue;
                improveFinger = touch.Id;
            }
            if (touch.Id != improveFinger) continue;
            improvePointer = point / Main.UIScale;
            down = touch.State is TouchLocationState.Pressed or TouchLocationState.Moved;
            if (!down) improveFinger = -1;
            return true;
        }
        if (improveFinger < 0) return false;
        // A cancelled contact may disappear without a Released sample. Release off-panel.
        improvePointer = new Vector2(-1, -1);
        improveFinger = -1;
        return true;
    }
}
