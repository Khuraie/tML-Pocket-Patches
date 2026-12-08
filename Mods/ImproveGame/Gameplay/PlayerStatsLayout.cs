using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.GameInput;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

public partial class MobileInventorySystem
{
    private Hook statsUpdateHook;
    private PropertyInfo statsRoot, statsButton, statsWindow;
    internal const string StatsToggleId = "ImproveGame.PlayerStatsToggle";
    internal const string StatsWindowId = "ImproveGame.PlayerStatsWindow";
    private FieldInfo statsDragging, statsImageScale;
    private UIElement resizedToggle, previewWindow, previewRoot;
    private StyleDimension originalWidth, originalHeight;
    private float originalImageScale;
    private readonly ExternalUiElementScale windowScale = new();
    private readonly StatsAnchor buttonAnchor = new(), windowAnchor = new();

    private sealed class StatsAnchor
    {
        private UIElement current;
        private StyleDimension left, top;
        private float horizontal, vertical;
        public void Restore() {
            if (current == null) return;
            current.Left = left; current.Top = top;
            current.HAlign = horizontal; current.VAlign = vertical;
            if (current.Parent != null) current.Recalculate();
            current = null;
        }
        public void Set(UIElement element, Vector2 screen, float scale) {
            if (element?.Parent == null) { Restore(); return; }
            if (current != element) {
                Restore(); current = element; left = element.Left; top = element.Top;
                horizontal = element.HAlign; vertical = element.VAlign;
            }
            var pos = screen / scale - element.Parent.GetInnerDimensions().Position();
            if (element.HAlign == 0 && element.VAlign == 0 && element.Left.Percent == 0 && element.Top.Percent == 0 && element.Left.Pixels == pos.X && element.Top.Pixels == pos.Y) return;
            element.HAlign = element.VAlign = 0;
            element.Left.Set(pos.X, 0); element.Top.Set(pos.Y, 0); element.Recalculate();
        }
    }

    private void LoadStatsLayout() {
        if (Main.dedServ || !ModLoader.TryGetMod("ImproveGame", out var mod)) return;
        var type = mod.Code.GetType("ImproveGame.UI.PlayerStats.PlayerStatsGUI");
        statsRoot = type?.GetProperty("Instance"); statsButton = type?.GetProperty("ControllerSwitch"); statsWindow = type?.GetProperty("Window");
        var toggleType = mod.Code.GetType("ImproveGame.UI.PlayerStats.StatsToggle");
        statsDragging = toggleType?.GetField("Dragging", BindingFlags.NonPublic | BindingFlags.Instance);
        statsImageScale = toggleType?.GetField("ImageScale", BindingFlags.Public | BindingFlags.Instance);
        var update = mod.Code.GetType("ImproveGame.UIFramework.EventTriggerManager")?.GetMethod("UpdateUI", new[]{typeof(GameTime)});
        if (statsRoot == null || statsButton == null || statsWindow == null || update?.IsStatic != true) return;
        statsUpdateHook = new Hook(update, (Action<Action<GameTime>,GameTime>)((orig,time) => { PlaceStatsUI(); orig(time); PlaceStatsUI(); }));
        Register(StatsToggleId, "ImproveGamePlayerStatsToggle", statsButton, statsImageScale?.FieldType == typeof(float));
        Register(StatsWindowId, "ImproveGamePlayerStatsWindow", statsWindow, true);

        void Register(string id, string label, PropertyInfo member, bool scalable) {
            UIElement Element() => statsRoot.GetValue(null) is UIElement root && member.GetValue(root) is UIElement child && child.Parent == root ? child : null;
            if (ExternalUiLayoutRegistry.RegisterProfile(id, label,
                () => Element() is { } child && MobileExternalUiSystem.DrewRoot(child.Parent),
                () => MobileExternalUiSystem.PanelBounds(Element()), PlaceStatsUI, scalable))
                ExternalUiLayoutRegistry.Find(id).NativeElement = Element;
        }
    }
    internal static void UpdateStatsPreview() {
        var system = Instance;
        if (system.statsUpdateHook == null) return;
        if (!MobileMenuSystem.EditingMod("ImproveGame")) { system.CloseStatsPreview(); return; }
        if (system.statsRoot.GetValue(null) is not UIElement root || system.statsWindow.GetValue(root) is not UIElement window) return;
        if (system.previewRoot != root) system.CloseStatsPreview();
        if (window.Parent != null) return;
        // Only close windows that the editor itself opened.
        root.Append(window);
        system.previewWindow = window;
        system.previewRoot = root;
        window.Recalculate();
    }

    private void CloseStatsPreview() {
        if (previewRoot != null && previewWindow?.Parent == previewRoot) previewRoot.RemoveChild(previewWindow);
        previewRoot = previewWindow = null;
    }

    private void UnloadStatsLayout() {
        CloseStatsPreview();
        statsUpdateHook?.Dispose(); statsUpdateHook = null; windowAnchor.Restore(); buttonAnchor.Restore(); windowScale.Restore(); RestoreStatsToggleSize();
    }
    private void RestoreStatsToggleSize() {
        if (resizedToggle == null) return;
        resizedToggle.Width = originalWidth;
        resizedToggle.Height = originalHeight;
        statsImageScale.SetValue(resizedToggle, originalImageScale);
        resizedToggle.Recalculate();
        resizedToggle = null;
    }

    private void ScaleToggle(UIElement button, float factor) {
        if (resizedToggle != button || factor == 1f) RestoreStatsToggleSize();
        if (factor == 1f || statsImageScale?.FieldType != typeof(float)) return;
        if (resizedToggle == null) {
            resizedToggle = button;
            originalWidth = button.Width;
            originalHeight = button.Height;
            originalImageScale = (float)statsImageScale.GetValue(button);
        }
        if (button.Width.Pixels == originalWidth.Pixels * factor && button.Height.Pixels == originalHeight.Pixels * factor) return;
        statsImageScale.SetValue(button, originalImageScale * factor);
        button.Width.Set(originalWidth.Pixels * factor, originalWidth.Percent);
        button.Height.Set(originalHeight.Pixels * factor, originalHeight.Percent);
        button.Recalculate();
    }

    internal static void PlaceDrawnStats(UIElement root) {
        var system = Instance;
        if (system.statsUpdateHook != null && root.GetType() == system.statsRoot.DeclaringType) system.PlaceStatsUI();
    }

    private void PlaceStatsUI() {
        bool anchorInventory = Active || MobileMenuSystem.DrawingEditorInventory;
        bool mobile = !Main.gameMenu && MobileJoystickConfig.Instance?.EnableMobileControls == true;
        var toggleLayout = mobile ? ExternalUiLayoutRegistry.Layout(StatsToggleId) : null;
        var windowLayout = mobile ? ExternalUiLayoutRegistry.Layout(StatsWindowId) : null;
        if ((!anchorInventory && toggleLayout == null && windowLayout == null) || statsRoot.GetValue(null) is not UIElement root
            || statsButton.GetValue(root) is not UIElement button || button.Parent != root) {
            windowAnchor.Restore(); buttonAnchor.Restore(); windowScale.Restore(); RestoreStatsToggleSize(); return;
        }
        int width = PlayerInput.RealScreenWidth, height = PlayerInput.RealScreenHeight;
        if (width <= 0 || height <= 0) return;
        float scale = Math.Max(.01f, Main.UIScale);
        ScaleToggle(button, toggleLayout?.Scale ?? 1f);
        var inventory = new MobileInventoryLayout(width, height);
        var safe = inventory.SafeViewport;
        Vector2 buttonSize = new Vector2(button.Width.Pixels, button.Height.Pixels) * scale;
        Vector2 Position(MobileInterfaceRegionLayout entry, Vector2 size) => Vector2.Clamp(
            new Vector2(entry.CenterX * width, entry.CenterY * height) - size / 2f,
            Vector2.Zero, Vector2.Max(Vector2.Zero, new Vector2(width, height) - size));
        if (toggleLayout != null) buttonAnchor.Set(button, Position(toggleLayout, buttonSize), scale);
        else if (anchorInventory) {
            var ammo = inventory.CoinAmmo(57).Bounds;
            float x = Math.Clamp(ammo.Center.X - buttonSize.X / 2, safe.Left, Math.Max(safe.Left, safe.Right - buttonSize.X));
            float y = Math.Clamp(ammo.Bottom + Math.Max(2, ammo.Height / 7), safe.Top, Math.Max(safe.Top, safe.Bottom - buttonSize.Y));
            buttonAnchor.Set(button, new Vector2(x, y), scale);
        } else buttonAnchor.Restore();
        if ((anchorInventory || toggleLayout != null) && statsDragging?.GetValue(button) is true) statsDragging.SetValue(button, false);
        if (statsWindow.GetValue(root) is UIElement window && window.Parent == root && (windowLayout != null || anchorInventory)) {
            windowScale.Set(window, windowLayout?.Scale ?? 1f);
            var dimensions = window.GetDimensions();
            Vector2 size = new Vector2(dimensions.Width, dimensions.Height) * scale;
            var avoid = Rectangle.Union(MobileExternalUiSystem.PanelBounds(button), CoinAmmoUtilitySlot(inventory, 1));
            windowAnchor.Set(window, windowLayout != null ? Position(windowLayout, size) : InventoryPanelPosition(safe, avoid, size.X, size.Y, scale), scale);
        } else { windowAnchor.Restore(); windowScale.Restore(); }
    }
}
