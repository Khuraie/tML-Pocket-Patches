using System.Collections;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

internal static partial class LuminancePerfPatch
{
    // =========================================================================
    // 2. PrimitivePixelationSystem empty RT clear / overdraw / alloc skip
    // =========================================================================

    private static bool TryInstallPixelationFastPath(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? sysType = asm.GetType("Luminance.Core.Graphics.PrimitivePixelationSystem");
            Type? ifaceType = asm.GetType("Luminance.Core.Graphics.IPixelatedPrimitiveRenderer");
            Type? layerEnum = asm.GetType("Luminance.Core.Graphics.PixelationPrimitiveLayer");
            Type? rtType = asm.GetType("Luminance.Core.Graphics.ManagedRenderTarget");
            if (sysType is null || ifaceType is null || layerEnum is null || rtType is null)
            {
                return false;
            }

            MethodInfo? drawToTargets = sysType.GetMethod("DrawToTargets", AnyFlags);
            MethodInfo? drawTargetScaled = sysType.GetMethod("DrawTargetScaled", AnyFlags);
            MethodInfo? layerGetter = ifaceType.GetProperty("LayerToRenderTo", AnyFlags)?.GetGetMethod(true);
            MethodInfo? renderMethod = ifaceType.GetMethod("RenderPixelatedPrimitives", AnyFlags, null, new[] { typeof(SpriteBatch) }, null);
            MethodInfo? setRendering = sysType.GetProperty("CurrentlyRendering", AnyFlags)?.GetSetMethod(true);
            FieldInfo? fBeforeNpcs = sysType.GetField("PixelationTarget_BeforeNPCs", AnyFlags);
            FieldInfo? fAfterNpcs = sysType.GetField("PixelationTarget_AfterNPCs", AnyFlags);
            FieldInfo? fBeforeProjs = sysType.GetField("PixelationTarget_BeforeProjectiles", AnyFlags);
            FieldInfo? fAfterProjs = sysType.GetField("PixelationTarget_AfterProjectiles", AnyFlags);
            FieldInfo? fCustomActions = sysType.GetField("CustomDrawActionsByLayer", AnyFlags);
            MethodInfo? rtTargetGetter = rtType.GetProperty("Target", AnyFlags)?.GetGetMethod(true);

            if (drawToTargets is null || drawTargetScaled is null || layerGetter is null || renderMethod is null ||
                setRendering is null || fBeforeNpcs is null || fAfterNpcs is null || fBeforeProjs is null ||
                fAfterProjs is null || fCustomActions is null || rtTargetGetter is null)
            {
                return false;
            }

            if (fCustomActions.GetValue(null) is not IDictionary customDict)
            {
                return false;
            }

            // Pre-seed all 4 enum keys so RenderToPrimsNextFrame never throws KeyNotFoundException before CheckMonoliths.
            for (int i = 0; i < 4; i++)
            {
                object enumKey = Enum.ToObject(layerEnum, i);
                if (!customDict.Contains(enumKey))
                {
                    customDict[enumKey] = new Queue<Action>();
                }

                PixelLayerKeys[i] = enumKey;
            }

            _pixelRendererInterface = ifaceType;
            _pixelCustomActions = customDict;
            _getPixelLayer = EmitInterfaceIntGetter(ifaceType, layerGetter);
            _renderPixelatedPrimitives = EmitInterfaceSpriteBatchCall(ifaceType, renderMethod);
            _getPixelTargetBeforeNpcs = EmitStaticObjectGetter(fBeforeNpcs);
            _getPixelTargetAfterNpcs = EmitStaticObjectGetter(fAfterNpcs);
            _getPixelTargetBeforeProjs = EmitStaticObjectGetter(fBeforeProjs);
            _getPixelTargetAfterProjs = EmitStaticObjectGetter(fAfterProjs);
            _setPixelCurrentlyRendering = (Action<bool>)Delegate.CreateDelegate(typeof(Action<bool>), setRendering);
            _getManagedRtTarget ??= EmitInstanceMethodFunc<RenderTarget2D>(rtType, rtTargetGetter);

            created.Add(new Hook(drawToTargets, (CheckMonolithsHook)OnPixelDrawToTargets, order));
            created.Add(new Hook(drawTargetScaled, (DrawTargetScaledHook)OnPixelDrawTargetScaled, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] pixelSkip skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnPixelDrawToTargets(
        Action<object, On_Main.orig_CheckMonoliths> orig,
        object self,
        On_Main.orig_CheckMonoliths checkOrig)
    {
        if (Main.gameMenu)
        {
            PixelLayerHasContent[0] = false;
            PixelLayerHasContent[1] = false;
            PixelLayerHasContent[2] = false;
            PixelLayerHasContent[3] = false;
            checkOrig();
            return;
        }

        Type? iface = _pixelRendererInterface;
        Func<object, int>? getLayer = _getPixelLayer;
        Action<object, SpriteBatch>? renderPrim = _renderPixelatedPrimitives;
        Func<object, RenderTarget2D>? getRt = _getManagedRtTarget;
        if (iface is null || getLayer is null || renderPrim is null || getRt is null)
        {
            orig(self, checkOrig);
            return;
        }

        PixelLayerLists[0].Clear();
        PixelLayerLists[1].Clear();
        PixelLayerLists[2].Clear();
        PixelLayerLists[3].Clear();

        Projectile[] projectiles = Main.projectile;
        int projLen = Math.Min(Main.maxProjectiles, projectiles.Length);
        for (int i = 0; i < projLen; i++)
        {
            Projectile p = projectiles[i];
            if (p is not null && p.active)
            {
                ModProjectile? mp = p.ModProjectile;
                if (mp is not null && iface.IsInstanceOfType(mp))
                {
                    int layer = getLayer(mp);
                    if ((uint)layer > 3u) layer = 3;
                    PixelLayerLists[layer].Add(mp);
                }
            }
        }

        NPC[] npcs = Main.npc;
        int npcLen = Math.Min(Main.maxNPCs, npcs.Length);
        for (int i = 0; i < npcLen; i++)
        {
            NPC n = npcs[i];
            if (n is not null && n.active)
            {
                ModNPC? mn = n.ModNPC;
                if (mn is not null && iface.IsInstanceOfType(mn))
                {
                    int layer = getLayer(mn);
                    if ((uint)layer > 3u) layer = 3;
                    PixelLayerLists[layer].Add(mn);
                }
            }
        }

        GraphicsDevice gd = Main.instance.GraphicsDevice;
        RenderTargetBinding[]? saved = DeviceRenderTargetCountRef(gd) > 0 ? gd.GetRenderTargets() : null;
        bool swappedAny = false;
        _setPixelCurrentlyRendering!(true);
        try
        {
            DrawPixelLayerIfNonEmpty(0, _getPixelTargetBeforeNpcs!(), PixelLayerLists[0], _pixelCustomActions?[PixelLayerKeys[0]!] as Queue<Action>, renderPrim, getRt, ref swappedAny);
            DrawPixelLayerIfNonEmpty(1, _getPixelTargetAfterNpcs!(), PixelLayerLists[1], _pixelCustomActions?[PixelLayerKeys[1]!] as Queue<Action>, renderPrim, getRt, ref swappedAny);
            DrawPixelLayerIfNonEmpty(2, _getPixelTargetBeforeProjs!(), PixelLayerLists[2], _pixelCustomActions?[PixelLayerKeys[2]!] as Queue<Action>, renderPrim, getRt, ref swappedAny);
            DrawPixelLayerIfNonEmpty(3, _getPixelTargetAfterProjs!(), PixelLayerLists[3], _pixelCustomActions?[PixelLayerKeys[3]!] as Queue<Action>, renderPrim, getRt, ref swappedAny);
        }
        finally
        {
            _setPixelCurrentlyRendering(false);
            if (swappedAny)
            {
                if (saved is null) gd.SetRenderTarget(null);
                else gd.SetRenderTargets(saved);
            }
        }

        checkOrig();
    }

    private static void DrawPixelLayerIfNonEmpty(
        int layerIdx,
        object? managedRt,
        List<object> renderers,
        Queue<Action>? manualQueue,
        Action<object, SpriteBatch> renderPrim,
        Func<object, RenderTarget2D> getRt,
        ref bool swappedAny)
    {
        PixelLayerHasContent[layerIdx] = false;
        int rCount = renderers.Count;
        int qCount = manualQueue?.Count ?? 0;
        if (rCount == 0 && qCount == 0)
        {
            return;
        }

        if (managedRt is null)
        {
            return;
        }

        RenderTarget2D? rt = getRt(managedRt);
        if (rt is null || rt.IsDisposed || rt.IsContentLost) return;
        GraphicsDevice gd = Main.graphics.GraphicsDevice;
        swappedAny = true;
        gd.SetRenderTarget(rt);
        gd.Clear(Color.Transparent);

        SpriteBatch sb = Main.spriteBatch;
        sb.Begin(
            SpriteSortMode.Immediate,
            BlendState.AlphaBlend,
            Main.DefaultSamplerState,
            DepthStencilState.None,
            Main.Rasterizer,
            null);

        try
        {
            for (int i = 0; i < rCount; i++)
                renderPrim(renderers[i], sb);
            if (manualQueue is not null)
                while (manualQueue.TryDequeue(out Action? act)) act();
        }
        finally
        {
            sb.End();
        }
        PixelLayerHasContent[layerIdx] = true;
    }

    private static void OnPixelDrawTargetScaled(Action<object> orig, object target)
    {
        if (target is null || _getManagedRtTarget?.Invoke(target) is not { IsDisposed: false, IsContentLost: false })
        {
            return;
        }

        if (ReferenceEquals(target, _getPixelTargetBeforeNpcs?.Invoke()))
        {
            if (!PixelLayerHasContent[0]) return;
        }
        else if (ReferenceEquals(target, _getPixelTargetAfterNpcs?.Invoke()))
        {
            if (!PixelLayerHasContent[1]) return;
        }
        else if (ReferenceEquals(target, _getPixelTargetBeforeProjs?.Invoke()))
        {
            if (!PixelLayerHasContent[2]) return;
        }
        else if (ReferenceEquals(target, _getPixelTargetAfterProjs?.Invoke()))
        {
            if (!PixelLayerHasContent[3]) return;
        }

        orig(target);
    }
}
