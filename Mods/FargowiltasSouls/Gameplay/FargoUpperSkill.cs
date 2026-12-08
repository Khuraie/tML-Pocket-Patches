using MobileLauncher.Patches;
using System;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ModLoader;

namespace MobileJoystick;

public partial class MobileInventorySystem
{
    private Action upperSkill;
    private Texture2D upperIcon;

    internal void LoadFargoInventory()
    {
        if (BuiltinPatchSettings.Flag("touch-fargowiltassouls", "skillButton")) LoadUpperSkill();
        LoadFargoLayout();
    }

    internal void UnloadFargoInventory()
    {
        upperSkill = null;
        upperIcon = null;
        UnloadFargoLayout();
    }

    private void LoadUpperSkill()
    {
        if (Main.dedServ || !ModLoader.TryGetMod("FargowiltasSouls", out var mod)) return;
        var menu = mod.Code.GetType("FargowiltasSouls.Content.UI.ActiveSkillMenu");
        var manager = mod.Code.GetType("FargowiltasSouls.Content.UI.FargoUIManager");
        var method = manager?.GetMethods(BindingFlags.Public | BindingFlags.Static).FirstOrDefault(m => m.Name == "Toggle" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
        if (menu != null && method != null) upperSkill = method.MakeGenericMethod(menu).CreateDelegate<Action>();
    }

    private void DrawUpperSkill()
    {
        if (upperSkill == null) return;
        var rect = CoinAmmoUtilitySlot(layout, 2);
        InventoryButtonSurface(rect, "Tool", Color.White);
        upperIcon ??= Main.Assets.Request<Texture2D>("Images/UI/Settings_Inputs").Value;
        var icon = rect;
        icon.Inflate(-rect.Width / 7, -rect.Height / 7);
        Main.spriteBatch.Draw(upperIcon, icon, upperIcon.Frame(2, 2), Color.White);
        Tooltip(rect, T("FargoSkillMenu"));
        if (Click(rect)) upperSkill();
    }
}

internal sealed class FargoInventoryIntegration : MobileSystem
{
    public override void PostSetupContent() => MobileControlsSession.Get<MobileInventorySystem>().LoadFargoInventory();
    public override void Unload() => MobileControlsSession.Get<MobileInventorySystem>().UnloadFargoInventory();
}
