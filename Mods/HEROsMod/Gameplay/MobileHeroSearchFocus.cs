using System;
using System.Collections;
using System.Reflection;
using System.Runtime.InteropServices;
using Terraria;
using Terraria.ModLoader;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
    private static FieldInfo heroRoot, heroChildren, heroSearch;
    private static PropertyInfo heroFocused;
    private static EventInfo heroClick;
    private static object heroField;
    private static uint heroRetry;
    private static int heroFocusChecksRemaining;

    private static void LoadHeroSearchFocus(Mod hero)
    {
        var view = hero.Code.GetType("HEROsMod.UIKit.UIView");
        var box = hero.Code.GetType("HEROsMod.UIKit.UITextbox");
        heroRoot = hero.Code.GetType("HEROsMod.UIKit.MasterView")?.GetField("masterView", Flags);
        heroChildren = view?.GetField("children");
        heroSearch = hero.Code.GetType("HEROsMod.UIKit.UIComponents.ItemBrowser")?.GetField("SearchBox");
        heroFocused = box?.GetProperty("HadFocus");
        heroClick = view?.GetEvent("onLeftClick");
        if (heroChildren == null || heroSearch == null || heroFocused?.PropertyType != typeof(bool) || heroClick?.EventHandlerType != typeof(EventHandler)) heroRoot = null;
    }

    private static void UpdateHeroSearchFocus()
    {
        if (heroRoot == null) return;
        if (Main.gameMenu) {
            SetHeroSearchField(null);
            heroRetry = 0;
            return;
        }

        // Check the current field before acting on a queued click, even between discovery passes.
        if (heroRetry++ % 15 == 0 || heroFocusChecksRemaining > 0)
            SetHeroSearchField(FindHeroSearch(heroRoot.GetValue(null)));

        if (heroFocusChecksRemaining == 0) return;
        if (!CanRequestHeroKeyboard()) {
            heroFocusChecksRemaining = 0;
            return;
        }
        heroFocusChecksRemaining--;
        if (heroFocused.GetValue(heroField) is not true) return;
        heroFocusChecksRemaining = 0;
        MobileTextInputSystem.FocusNativeField(default);
    }

    private static void SetHeroSearchField(object field)
    {
        if (ReferenceEquals(field, heroField)) return;
        heroFocusChecksRemaining = 0;
        if (heroField != null) heroClick.RemoveEventHandler(heroField, (EventHandler)HeroSearchClicked);
        heroField = field;
        if (field == null) return;
        heroClick.AddEventHandler(field, (EventHandler)HeroSearchClicked);
        MobileControlsSession.Logger.Info("HERO item search click handler attached");
    }

    private static bool CanRequestHeroKeyboard() => !Main.gameMenu && Main.hasFocus
        && MobileTextInputSystem.AutoImeEnabled && MobileJoystickConfig.Instance?.EnableMobileControls == true;

    private static object FindHeroSearch(object view)
    {
        if (view == null) return null;
        if (heroSearch.DeclaringType.IsInstanceOfType(view)) return heroSearch.GetValue(view);
        if (heroChildren.GetValue(view) is IEnumerable children)
            foreach (var child in children) if (FindHeroSearch(child) is object field) return field;
        return null;
    }

    private static void HeroSearchClicked(object sender, EventArgs args)
    {
        if (heroField != null && ReferenceEquals(sender, heroField) && CanRequestHeroKeyboard())
            heroFocusChecksRemaining = 3;
    }

    private static void UnbindHeroSearch()
    {
        SetHeroSearchField(null);
        heroRoot = heroChildren = heroSearch = null;
        heroClick = null;
        heroFocused = null;
        heroRetry = 0;
    }
}
