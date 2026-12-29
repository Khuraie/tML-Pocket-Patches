using System.Collections;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;

namespace MobileLauncher.Patches.Performance;

internal static partial class LuminancePerfPatch
{
    // =========================================================================
    // 7. MetaballManager & MetaballType zero-LINQ + tight bounding-box draw
    // =========================================================================

    private static int TryInstallMetaballFastPaths(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            Type? mmType = asm.GetType("Luminance.Core.Graphics.MetaballManager");
            Type? mtType = asm.GetType("Luminance.Core.Graphics.MetaballType");
            Type? miType = asm.GetType("Luminance.Core.Graphics.MetaballInstance");
            Type? rtType = asm.GetType("Luminance.Core.Graphics.ManagedRenderTarget");
            if (mmType is null || mtType is null || miType is null || rtType is null)
            {
                return 0;
            }

            _metaballTypesList = mmType.GetField("MetaballTypes", AnyFlags)?.GetValue(null) as IList;
            MethodInfo? shouldRenderGetter = mtType.GetProperty("ShouldRender", AnyFlags)?.GetGetMethod(true);
            MethodInfo? drawnManuallyGetter = mtType.GetProperty("DrawnManually", AnyFlags)?.GetGetMethod(true);
            FieldInfo? fLayerTargets = mtType.GetField("LayerTargets", AnyFlags);
            FieldInfo? fParticles = mtType.GetField("Particles", AnyFlags);
            FieldInfo? fCenter = miType.GetField("Center", AnyFlags);
            FieldInfo? fSize = miType.GetField("Size", AnyFlags);
            MethodInfo? updateMethod = mtType.GetMethod("Update", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? customBegin = mtType.GetMethod("PerformCustomSpritebatchBegin", AnyFlags, null, new[] { typeof(SpriteBatch) }, null);
            MethodInfo? drawInstances = mtType.GetMethod("DrawInstances", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? extraDrawing = mtType.GetMethod("ExtraDrawing", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? renderLayer = mtType.GetMethod("RenderLayerWithShader", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? prepareShader = mtType.GetMethod("PrepareShaderForTarget", AnyFlags, null, new[] { typeof(int) }, null);
            MethodInfo? rtTargetGetter = rtType.GetProperty("Target", AnyFlags)?.GetGetMethod(true);

            if (_metaballTypesList is null || shouldRenderGetter is null || drawnManuallyGetter is null ||
                fLayerTargets is null || fParticles is null || fCenter is null || fSize is null ||
                updateMethod is null || customBegin is null || drawInstances is null || extraDrawing is null ||
                renderLayer is null || prepareShader is null || rtTargetGetter is null)
            {
                return 0;
            }

            _getMetaballShouldRender = EmitInstanceMethodFunc<bool>(mtType, shouldRenderGetter);
            _getMetaballDrawnManually = EmitInstanceMethodFunc<bool>(mtType, drawnManuallyGetter);
            _getMetaballLayerTargets = EmitInstanceFieldGetter<IList?>(mtType, fLayerTargets);
            _getMetaballParticles = EmitInstanceFieldGetter<IList?>(mtType, fParticles);
            _getMetaballInstCenter = EmitInstanceFieldGetter<Vector2>(miType, fCenter);
            _getMetaballInstSize = EmitInstanceFieldGetter<float>(miType, fSize);
            _stepAndCheckMetaballDead = EmitStepAndCheckMetaballDead(mtType, miType);
            _metaballUpdate = EmitInstanceVoidCall(mtType, updateMethod);
            _metaballCustomBegin = EmitInstanceMethodFunc1<SpriteBatch, bool>(mtType, customBegin);
            _metaballDrawInstances = EmitInstanceVoidCall(mtType, drawInstances);
            _metaballRenderLayerWithShader = EmitInstanceVoidCall(mtType, renderLayer);
            _metaballPrepareShaderForTarget = EmitInstanceAction<int>(mtType, prepareShader);
            _getManagedRtTarget ??= EmitInstanceMethodFunc<RenderTarget2D>(rtType, rtTargetGetter);
            _baseMetaballDrawInstances = drawInstances;
            _baseMetaballExtraDrawing = extraDrawing;
            _baseMetaballCustomBegin = customBegin;

            MethodInfo? prepareTargets = mmType.GetMethod("PrepareMetaballTargets", AnyFlags);
            if (prepareTargets is not null)
            {
                created.Add(new Hook(prepareTargets, (VoidInstanceHook)OnPrepareMetaballTargets, order));
                count++;
            }

            if (_stepAndCheckMetaballDead is not null)
            {
                created.Add(new Hook(updateMethod, (VoidInstanceHook)OnMetaballUpdate, order));
                count++;
            }

            created.Add(new Hook(renderLayer, (VoidInstanceHook)OnMetaballRenderLayerWithShader, order));
            count++;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] metaballs skipped: {ex.Message}");
        }

        return count;
    }

    private static void OnPrepareMetaballTargets(Action<object> orig, object self)
    {
        if (Main.gameMenu)
        {
            return;
        }

        IList? types = _metaballTypesList;
        if (types is null || types.Count == 0)
        {
            return;
        }

        bool swappedAny = false;
        GraphicsDevice gd = Main.graphics.GraphicsDevice;
        RenderTargetBinding[] savedTargets = gd.GetRenderTargets();
        SpriteBatch sb = Main.spriteBatch;
        Func<object, RenderTarget2D> getRt = _getManagedRtTarget!;

        try
        {
            int count = types.Count;
            for (int i = 0; i < count; i++)
            {
                object? item = types[i];
                if (item is null || !_getMetaballShouldRender!(item))
                {
                    continue;
                }

                if (!Main.gamePaused)
                {
                    _metaballUpdate!(item);
                }

                IList? layers = _getMetaballLayerTargets!(item);
                if (layers is null || layers.Count == 0)
                {
                    continue;
                }

                int layerCount = layers.Count;
                for (int l = 0; l < layerCount; l++)
                {
                    object? layerRt = layers[l];
                    if (layerRt is null) continue;
                    RenderTarget2D target = getRt(layerRt);
                    if (target is null || target.IsDisposed || target.IsContentLost) continue;
                    swappedAny = true;
                    gd.SetRenderTarget(target);
                    gd.Clear(Color.Transparent);

                    if (!_metaballCustomBegin!(item, sb))
                    {
                        sb.Begin(
                            SpriteSortMode.Deferred,
                            BlendState.AlphaBlend,
                            Main.DefaultSamplerState,
                            DepthStencilState.Default,
                            RasterizerState.CullNone,
                            null,
                            Matrix.Identity);
                    }

                    try
                    {
                        _metaballDrawInstances!(item);
                    }
                    finally
                    {
                        sb.End();
                    }
                }
            }
        }
        finally
        {
            if (swappedAny) gd.SetRenderTargets(savedTargets);
        }
    }

    private static void OnMetaballUpdate(Action<object> orig, object self)
    {
        IList? particles = _getMetaballParticles!(self);
        if (particles is null || particles.Count == 0)
        {
            return;
        }

        UpdateMetaballs(self, particles, _stepAndCheckMetaballDead!);
    }

    internal static void UpdateMetaballs(object owner, IList particles, Func<object, object, bool> stepAndKill)
    {
        int count = particles.Count;
        // The prefix must remain intact while callbacks run. Newly appended
        // particles survive untouched and start updating on the next tick.
        object[] snapshot = System.Buffers.ArrayPool<object>.Shared.Rent(count);
        bool[]? rented = null;
        try
        {
            particles.CopyTo(snapshot, 0);
            Span<bool> dead = count <= 1024 ? stackalloc bool[count] : rented = System.Buffers.ArrayPool<bool>.Shared.Rent(count);
            for (int i = 0; i < count; i++)
                dead[i] = snapshot[i] is null || stepAndKill(owner, snapshot[i]);

            if (particles.Count < count) return;
            for (int i = 0; i < count; i++)
                if (!ReferenceEquals(particles[i], snapshot[i])) return;

            int write = 0;
            for (int i = 0; i < particles.Count; i++)
            {
                if (i < count && dead[i]) continue;
                if (write != i) particles[write] = particles[i];
                write++;
            }
            while (particles.Count > write) particles.RemoveAt(particles.Count - 1);
        }
        finally
        {
            if (rented is not null) System.Buffers.ArrayPool<bool>.Shared.Return(rented);
            Array.Clear(snapshot, 0, count);
            System.Buffers.ArrayPool<object>.Shared.Return(snapshot);
        }
    }

    private static bool CanMetaballUseTightBbox(object metaball)
    {
        Type t = metaball.GetType();
        if (MetaballCanUseTightBbox.TryGetValue(t, out bool cached))
        {
            return cached;
        }

        MethodInfo? drawInst = t.GetMethod("DrawInstances", AnyFlags, null, Type.EmptyTypes, null);
        MethodInfo? extraDraw = t.GetMethod("ExtraDrawing", AnyFlags, null, Type.EmptyTypes, null);
        MethodInfo? customBegin = t.GetMethod("PerformCustomSpritebatchBegin", AnyFlags, null, new[] { typeof(SpriteBatch) }, null);
        bool ok = drawInst == _baseMetaballDrawInstances &&
                  extraDraw == _baseMetaballExtraDrawing &&
                  customBegin == _baseMetaballCustomBegin;
        MetaballCanUseTightBbox[t] = ok;
        return ok;
    }

    private static void OnMetaballRenderLayerWithShader(Action<object> orig, object self)
    {
        IList? layers = _getMetaballLayerTargets!(self);
        if (layers is null || layers.Count == 0)
        {
            return;
        }

        if (!CanMetaballUseTightBbox(self))
        {
            orig(self);
            return;
        }

        IList? particles = _getMetaballParticles!(self);
        if (particles is null || particles.Count == 0)
        {
            return;
        }

        Vector2 screenPos = Main.screenPosition;
        Vector2 frameDelta = Main.screenLastPosition - screenPos;
        float padX = MathF.Abs(frameDelta.X) + 32f;
        float padY = MathF.Abs(frameDelta.Y) + 32f;

        float minX = float.MaxValue;
        float minY = float.MaxValue;
        float maxX = float.MinValue;
        float maxY = float.MinValue;
        int pCount = particles.Count;
        for (int i = 0; i < pCount; i++)
        {
            object p = particles[i]!;
            Vector2 c = _getMetaballInstCenter!(p) - screenPos;
            float half = MathF.Abs(_getMetaballInstSize!(p)) * 0.5f;
            float x0 = c.X - half - padX;
            float y0 = c.Y - half - padY;
            float x1 = c.X + half + padX;
            float y1 = c.Y + half + padY;
            if (x0 < minX) minX = x0;
            if (y0 < minY) minY = y0;
            if (x1 > maxX) maxX = x1;
            if (y1 > maxY) maxY = y1;
        }

        SpriteBatch sb = Main.spriteBatch;
        Func<object, RenderTarget2D> getRt = _getManagedRtTarget!;
        int layerCount = layers.Count;
        for (int i = 0; i < layerCount; i++)
        {
            RenderTarget2D rt = getRt(layers[i]!);
            int w = rt.Width;
            int h = rt.Height;
            if (w != Main.screenWidth || h != Main.screenHeight)
            {
                _metaballPrepareShaderForTarget!(self, i);
                sb.Draw(rt, frameDelta, Color.White);
                continue;
            }

            int ix0 = Math.Clamp((int)MathF.Floor(minX), 0, w);
            int iy0 = Math.Clamp((int)MathF.Floor(minY), 0, h);
            int ix1 = Math.Clamp((int)MathF.Ceiling(maxX), 0, w);
            int iy1 = Math.Clamp((int)MathF.Ceiling(maxY), 0, h);
            int bw = ix1 - ix0;
            int bh = iy1 - iy0;
            if (bw <= 0 || bh <= 0)
            {
                continue;
            }

            _metaballPrepareShaderForTarget!(self, i);
            if ((long)bw * bh < (long)w * h * 85L / 100L)
            {
                Rectangle src = new Rectangle(ix0, iy0, bw, bh);
                sb.Draw(rt, new Vector2(ix0 + frameDelta.X, iy0 + frameDelta.Y), src, Color.White);
            }
            else
            {
                sb.Draw(rt, frameDelta, Color.White);
            }
        }
    }
}
