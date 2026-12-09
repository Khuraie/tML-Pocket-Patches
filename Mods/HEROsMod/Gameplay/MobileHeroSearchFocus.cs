using System;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
    private static Hook heroTextboxClick, heroTextboxDraw;
    private static Func<object, bool> heroFocused;
    private static System.Reflection.FieldInfo heroEnter;
    private static System.Reflection.MethodInfo heroUnfocus;
    private static object heroClickedField;

    private static void LoadHeroSearchFocus(Mod hero)
    {
        var box = hero.Code.GetType("HEROsMod.UIKit.UITextbox");
        var click = box?.GetMethod("UITextbox_onLeftClick", Flags, null, new[] { typeof(object), typeof(EventArgs) }, null);
        var draw = box?.GetMethod("Draw", Flags, null, new[] { typeof(SpriteBatch) }, null);
        heroFocused = CompilePropertyGetter<bool>(box?.GetProperty("HadFocus"));
        heroEnter = box?.GetField("OnEnterPress", Flags);
        heroUnfocus = box?.GetMethod("Unfocus", Flags, null, Type.EmptyTypes, null);
        if (click == null || draw == null || heroFocused == null || heroUnfocus == null || heroEnter?.FieldType != typeof(EventHandler)) return;
        heroTextboxClick = new Hook(click, (Action<Action<object, object, EventArgs>, object, object, EventArgs>)HeroTextboxClicked);
        heroTextboxDraw = new Hook(draw, (Action<Action<object, SpriteBatch>, object, SpriteBatch>)DrawHeroTextbox);
    }

    private static void HeroTextboxClicked(Action<object, object, EventArgs> orig, object box, object sender, EventArgs args)
    {
        orig(box, sender, args);
        if (!Main.gameMenu && !MobileMenuSystem.DrawingEditorScene && MobileTextInputSystem.AutoInput && heroFocused(box)) {
            heroClickedField = box;
            MobileTextInputSystem.FocusNativeField(default);
        }
    }

    private static void DrawHeroTextbox(Action<object, SpriteBatch> orig, object box, SpriteBatch batch)
    {
        bool editing = ReferenceEquals(box, heroClickedField) && heroFocused(box) && MobileTextInputSystem.AutoInput;
        orig(box, batch);
        if (!editing || !heroFocused(box) || !(Main.inputTextEnter || Main.inputTextEscape)) return;
        heroClickedField = null;
        // HERO has already applied GetInputText and notified KeyPressed. It calls
        // OnEnterPress itself for a physical edge, but misses queued IME Enter.
        if (Main.inputTextEnter && !(Main.keyState.IsKeyDown(Keys.Enter) && !Main.oldInputText.IsKeyDown(Keys.Enter)))
            (heroEnter.GetValue(box) as EventHandler)?.Invoke(box, EventArgs.Empty);
        heroUnfocus.Invoke(box, null);
    }

    private static void UnbindHeroSearch()
    {
        heroTextboxDraw?.Dispose();
        heroTextboxClick?.Dispose();
        heroTextboxDraw = heroTextboxClick = null;
        heroClickedField = null;
        heroFocused = null;
        heroEnter = null;
        heroUnfocus = null;
    }
}
