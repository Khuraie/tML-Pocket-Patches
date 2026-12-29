using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance;

internal static partial class CalamityPerfPatch
{
    // =========================================================================
    // 1. PrimitivePixelationSystem: zero-alloc lists + skip empty RTs/quads
    // =========================================================================

    private static bool TryInstallPrimitivePixelation(
        Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? sysType = asm.GetType("CalamityMod.Graphics.Primitives.PrimitivePixelationSystem");
            Type? ifaceType = asm.GetType("CalamityMod.Graphics.Primitives.IPixelatedPrimitiveRenderer");
            Type? drawLayerType = asm.GetType("CalamityMod.Enums.GeneralDrawLayer");
            Type? leaseType = asm.GetType("CalamityMod.Utilities.Daybreak.Buffers.RenderTargetLease");
            if (sysType is null || ifaceType is null || drawLayerType is null || leaseType is null)
            {
                return false;
            }

            MethodInfo? drawToTargets = sysType.GetMethod("DrawToTargets", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? drawTargetScaled = sysType.GetMethod("DrawTargetScaled", AnyFlags, null, new[] { drawLayerType }, null);
            PropertyInfo? layerProp = ifaceType.GetProperty("LayerToRenderTo", AnyFlags);
            MethodInfo? renderMethod = ifaceType.GetMethod("RenderPixelatedPrimitives", AnyFlags, null, new[] { typeof(SpriteBatch), drawLayerType }, null);
            PropertyInfo? currRenderingProp = sysType.GetProperty("CurrentlyRendering", AnyFlags);
            MethodInfo? leaseTargetGetter = leaseType.GetProperty("Target", AnyFlags)?.GetGetMethod(true);
            if (drawToTargets is null || drawTargetScaled is null ||
                layerProp?.GetGetMethod(true) is null || renderMethod is null ||
                currRenderingProp?.GetSetMethod(true) is null || leaseTargetGetter is null)
            {
                return false;
            }

            string[] fieldNames =
            {
                "PixelationTarget_BeforeAllTiles",
                "PixelationTarget_BeforeSolidTiles",
                "PixelationTarget_BeforeNPCs",
                "PixelationTarget_AfterNPCs",
                "PixelationTarget_BeforeProjectiles",
                "PixelationTarget_AfterProjectiles",
                "PixelationTarget_AfterPlayers",
                "PixelationTarget_AfterDusts",
                "PixelationTarget_AfterEverything"
            };

            for (int i = 0; i < PixelLayerCount; i++)
            {
                FieldInfo? f = sysType.GetField(fieldNames[i], AnyFlags);
                if (f is null)
                {
                    return false;
                }

                PixelTargetGetters[i] = CompileStaticLeaseTargetGetter(f, leaseTargetGetter);
            }

            _pixelRendererInterface = ifaceType;
            _getPixelLayerMask = CompileInstanceIntGetter(ifaceType, layerProp.GetGetMethod(true)!);
            _renderPixelatedPrimitives = CompileRenderPixelatedPrimitives(ifaceType, renderMethod, drawLayerType);
            _setPixelCurrentlyRendering = (Action<bool>)Delegate.CreateDelegate(
                typeof(Action<bool>), currRenderingProp.GetSetMethod(true)!);

            // Hook DrawTargetScaled via ILHook so GeneralDrawLayer enum arg maps cleanly as int32.
            MethodInfo shouldDraw = typeof(CalamityPerfPatch).GetMethod(
                nameof(ShouldDrawPixelLayer), BindingFlags.Static | BindingFlags.NonPublic)!;
            GuardedHookResult scaledRes = IlConflictGuard.TryInstallILHook(
                "Calamity.PrimitivePixelationSystem.DrawTargetScaledSkip",
                drawTargetScaled,
                il =>
                {
                    if (il.Instrs.Count == 0)
                    {
                        return false;
                    }

                    Mono.Cecil.Cil.Instruction originalFirst = il.Instrs[0];
                    var c = new ILCursor(il);
                    c.Emit(CecilOpCodes.Ldarg_0);
                    c.Emit(CecilOpCodes.Call, il.Import(shouldDraw));
                    c.Emit(CecilOpCodes.Brtrue, originalFirst);
                    c.Emit(CecilOpCodes.Ret);
                    return true;
                },
                config: order);

            if (scaledRes.Hook is null)
            {
                return false;
            }

            created.Add(scaledRes.Hook);
            created.Add(new Hook(drawToTargets, (VoidInstanceHook)OnDrawPixelTargets, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfCalamity] pixelSkip skipped: {ex.Message}");
            return false;
        }
    }

    private static bool ShouldDrawPixelLayer(int layerMask)
    {
        if (layerMask <= 0)
        {
            return false;
        }

        // Single-bit fast path (BeforeAllTiles = 1 .. AfterEverything = 0x100).
        if ((layerMask & (layerMask - 1)) == 0)
        {
            int bit = TrailingZeroBit(layerMask);
            if ((uint)bit < PixelLayerCount)
            {
                return PixelLayerHasContent[bit];
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int TrailingZeroBit(int value)
    {
        int bit = 0;
        uint u = (uint)value;
        while ((u & 1u) == 0u)
        {
            u >>= 1;
            bit++;
        }

        return bit;
    }

    private static void OnDrawPixelTargets(Action<object> orig, object self)
    {
        if (Main.gameMenu)
        {
            Array.Clear(PixelLayerHasContent);
            return;
        }

        Type? iface = _pixelRendererInterface;
        Func<object, int>? getMask = _getPixelLayerMask;
        Action<object, SpriteBatch, int>? renderPrim = _renderPixelatedPrimitives;
        Action<bool>? setCurr = _setPixelCurrentlyRendering;
        if (iface is null || getMask is null || renderPrim is null || setCurr is null)
        {
            Array.Fill(PixelLayerHasContent, true);
            orig(self);
            return;
        }

        for (int i = 0; i < PixelLayerCount; i++)
        {
            PixelLayerLists[i].Clear();
            PixelLayerHasContent[i] = false;
        }

        bool anyQueued = false;

        foreach (Projectile proj in Main.ActiveProjectiles)
        {
            ModProjectile? mp = proj.ModProjectile;
            if (mp is not null && iface.IsInstanceOfType(mp))
            {
                int mask = getMask(mp);
                if (mask != 0)
                {
                    anyQueued |= BucketRenderer(mp, mask);
                }
            }
        }

        foreach (NPC npc in Main.ActiveNPCs)
        {
            ModNPC? mn = npc.ModNPC;
            if (mn is not null && iface.IsInstanceOfType(mn))
            {
                int mask = getMask(mn);
                if (mask != 0)
                {
                    anyQueued |= BucketRenderer(mn, mask);
                }
            }
        }

        if (!anyQueued)
        {
            return;
        }

        GraphicsDevice gd = Main.instance.GraphicsDevice;
        RenderTargetBinding[]? savedTargets = null;
        bool hadRt = DeviceRenderTargetCountRef(gd) > 0;
        if (hadRt)
        {
            savedTargets = gd.GetRenderTargets();
        }

        bool swappedAny = false;
        setCurr(true);
        try
        {
            for (int bit = 0; bit < PixelLayerCount; bit++)
            {
                List<object> list = PixelLayerLists[bit];
                if (list.Count == 0)
                {
                    continue;
                }

                RenderTarget2D? rt = PixelTargetGetters[bit]?.Invoke();
                if (rt is null || rt.IsDisposed || rt.IsContentLost)
                {
                    continue;
                }

                swappedAny = true;
                gd.SetRenderTarget(rt);
                gd.Clear(Color.Transparent);

                int layerBit = 1 << bit;
                Main.spriteBatch.Begin(
                    SpriteSortMode.Immediate,
                    BlendState.AlphaBlend,
                    Main.DefaultSamplerState,
                    DepthStencilState.None,
                    Main.Rasterizer,
                    null);
                try
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        renderPrim(list[i], Main.spriteBatch, layerBit);
                    }
                }
                finally
                {
                    Main.spriteBatch.End();
                }
                PixelLayerHasContent[bit] = true;
            }
        }
        finally
        {
            setCurr(false);
            if (swappedAny)
            {
                if (savedTargets is not null)
                {
                    gd.SetRenderTargets(savedTargets);
                }
                else
                {
                    gd.SetRenderTarget(null);
                }
            }

            for (int i = 0; i < PixelLayerCount; i++)
            {
                PixelLayerLists[i].Clear();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool BucketRenderer(object renderer, int mask)
    {
        bool added = false;
        int remaining = mask & ((1 << PixelLayerCount) - 1);
        while (remaining != 0)
        {
            int bit = TrailingZeroBit(remaining);
            PixelLayerLists[bit].Add(renderer);
            remaining &= remaining - 1;
            added = true;
        }

        return added;
    }
}
