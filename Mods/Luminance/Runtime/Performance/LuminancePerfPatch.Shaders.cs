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
    // 6. ManagedShader / ManagedScreenFilter / ShaderManager GC & bug fixes
    // =========================================================================

    private static int TryInstallShaderFastPaths(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            Type? msType = asm.GetType("Luminance.Core.Graphics.ManagedShader");
            Type? sfType = asm.GetType("Luminance.Core.Graphics.ManagedScreenFilter");
            Type? smType = asm.GetType("Luminance.Core.Graphics.ShaderManager");
            Type? rtType = asm.GetType("Luminance.Core.Graphics.ManagedRenderTarget");

            if (msType is not null)
            {
                FieldInfo? fShader = msType.GetField("Shader", AnyFlags);
                FieldInfo? fCache = msType.GetField("parameterCache", AnyFlags);
                MethodInfo? disposedGetter = msType.GetProperty("Disposed", AnyFlags)?.GetGetMethod(true);
                MethodInfo? trySet = msType.GetMethod("TrySetParameter", AnyFlags, null, new[] { typeof(string), typeof(object) }, null);
                MethodInfo? setTex = msType.GetMethod("SetTexture", AnyFlags, null, new[] { typeof(Texture2D), typeof(int), typeof(SamplerState) }, null);
                MethodInfo? apply = msType.GetMethod("Apply", AnyFlags, null, new[] { typeof(string) }, null);
                MethodInfo? resetCache = msType.GetMethod("ResetCache", AnyFlags, null, Type.EmptyTypes, null);

                if (fShader is not null && fCache is not null && disposedGetter is not null)
                {
                    _getManagedShaderRef = EmitInstanceFieldGetter<Ref<Effect>?>(msType, fShader);
                    _getManagedShaderParamCache = EmitInstanceFieldGetter<Dictionary<string, object>?>(msType, fCache);
                    _getManagedShaderDisposed = EmitInstanceMethodFunc<bool>(msType, disposedGetter);

                    if (trySet is not null)
                    {
                        created.Add(new Hook(trySet, (TrySetParamHook)OnManagedShaderTrySetParameter, order));
                        count++;
                    }

                    if (setTex is not null)
                    {
                        created.Add(new Hook(setTex, (SetTexHook)OnManagedShaderSetTexture, order));
                        count++;
                    }

                    if (apply is not null)
                    {
                        created.Add(new Hook(apply, (ManagedShaderApplyHook)OnManagedShaderApply, order));
                        count++;
                    }

                    if (resetCache is not null)
                    {
                        created.Add(new Hook(resetCache, (VoidInstanceHook)OnManagedShaderResetCache, order));
                    }
                }
            }

            if (sfType is not null)
            {
                MethodInfo? shaderGetter = sfType.GetProperty("Shader", AnyFlags)?.GetGetMethod(true);
                FieldInfo? fCache = sfType.GetField("parameterCache", AnyFlags);
                MethodInfo? opacityGetter = sfType.GetProperty("Opacity", AnyFlags)?.GetGetMethod(true);
                MethodInfo? focusGetter = sfType.GetProperty("FocusPosition", AnyFlags)?.GetGetMethod(true);
                FieldInfo? fDeferred = sfType.GetField("DeferredTextures", AnyFlags);
                Type? defTexType = sfType.GetNestedType("DeferredTexture", AnyFlags);

                if (shaderGetter is not null && fCache is not null && opacityGetter is not null &&
                    focusGetter is not null && fDeferred is not null && defTexType is not null)
                {
                    _getScreenFilterRef = EmitInstanceMethodFunc<Ref<Effect>?>(sfType, shaderGetter);
                    _getScreenFilterParamCache = EmitInstanceFieldGetter<Dictionary<string, object>?>(sfType, fCache);
                    _getScreenFilterOpacity = EmitInstanceMethodFunc<float>(sfType, opacityGetter);
                    _getScreenFilterFocusPos = EmitInstanceMethodFunc<Vector2>(sfType, focusGetter);
                    _getScreenFilterDeferredTex = EmitInstanceFieldGetter<IDictionary?>(sfType, fDeferred);

                    MethodInfo? texGetter = defTexType.GetProperty("Texture", AnyFlags)?.GetGetMethod(true);
                    MethodInfo? idxGetter = defTexType.GetProperty("Index", AnyFlags)?.GetGetMethod(true);
                    MethodInfo? sampGetter = defTexType.GetProperty("SamplerState", AnyFlags)?.GetGetMethod(true);
                    if (texGetter is not null && idxGetter is not null && sampGetter is not null)
                    {
                        _getDeferredTexTexture = EmitInstanceMethodFunc<Texture2D?>(defTexType, texGetter);
                        _getDeferredTexIndex = EmitInstanceMethodFunc<int>(defTexType, idxGetter);
                        _getDeferredTexSampler = EmitInstanceMethodFunc<SamplerState?>(defTexType, sampGetter);
                    }

                    MethodInfo? trySet = sfType.GetMethod("TrySetParameter", AnyFlags, null, new[] { typeof(string), typeof(object) }, null);
                    if (trySet is not null)
                    {
                        created.Add(new Hook(trySet, (TrySetParamHook)OnScreenFilterTrySetParameter, order));
                        count++;
                    }

                    MethodInfo? setCommon = sfType.GetMethod("SetCommonParameters", AnyFlags, null, Type.EmptyTypes, null);
                    if (setCommon is not null)
                    {
                        created.Add(new Hook(setCommon, (VoidInstanceHook)OnScreenFilterSetCommonParameters, order));
                        count++;
                    }

                    MethodInfo? supplyDef = sfType.GetMethod("SupplyDeferredTextures", AnyFlags, null, Type.EmptyTypes, null);
                    if (supplyDef is not null && _getDeferredTexTexture is not null)
                    {
                        created.Add(new Hook(supplyDef, (VoidInstanceHook)OnScreenFilterSupplyDeferredTextures, order));
                        count++;
                    }

                    MethodInfo? applyMethod = sfType.GetMethod("Apply", AnyFlags, null, new[] { typeof(bool), typeof(string) }, null);
                    if (applyMethod is not null)
                    {
                        _screenFilterApply = EmitInstanceAction2<bool, string?>(sfType, applyMethod);
                    }
                }
            }

            if (smType is not null && rtType is not null && _getScreenFilterOpacity is not null && _screenFilterApply is not null)
            {
                FieldInfo? fFilters = smType.GetField("filters", AnyFlags);
                MethodInfo? mainTargetGetter = smType.GetProperty("MainTarget", AnyFlags)?.GetGetMethod(true);
                MethodInfo? auxTargetGetter = smType.GetProperty("AuxiliaryTarget", AnyFlags)?.GetGetMethod(true);
                MethodInfo? rtTargetGetter = rtType.GetProperty("Target", AnyFlags)?.GetGetMethod(true);
                MethodInfo? applyFilters = smType.GetMethod("ApplyScreenFilters", AnyFlags);

                if (fFilters is not null && mainTargetGetter is not null && auxTargetGetter is not null &&
                    rtTargetGetter is not null && applyFilters is not null)
                {
                    _getFiltersDict = EmitStaticFieldGetter<IDictionary?>(fFilters);
                    _getShaderMainTarget = EmitStaticMethodObjectGetter(mainTargetGetter);
                    _getShaderAuxTarget = EmitStaticMethodObjectGetter(auxTargetGetter);
                    _getManagedRtTarget ??= EmitInstanceMethodFunc<RenderTarget2D>(rtType, rtTargetGetter);

                    created.Add(new Hook(applyFilters, (ApplyScreenFiltersHook)OnApplyScreenFilters, order));
                    count++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] shaders skipped: {ex.Message}");
        }

        return count;
    }

    private static EffectParamSlotCache GetSlotCache(Effect effect) =>
        EffectSlotCaches.GetValue(effect, static e => new EffectParamSlotCache(e));

    private static bool TrySetParamCore(Effect effect, Dictionary<string, object> cache, string name, object value)
    {
        EffectParameter? p = GetSlotCache(effect).GetParam(name);
        if (p is null)
        {
            return false;
        }

        // Never treat Array values as cache hits via Array.Equals (reference equality), because mods
        // frequently mutate float[]/Vector2[]/Matrix[] buffers in place between frames.
        bool isArray = value is Array;
        if (!isArray && cache.TryGetValue(name, out object? existing) && existing is not null && existing.Equals(value))
        {
            return false;
        }

        if (!isArray)
        {
            cache[name] = value;
        }
        else
        {
            cache.Remove(name);
        }

        switch (value)
        {
            case float v: p.SetValue(v); return true;
            case Vector2 v: p.SetValue(v); return true;
            case Vector4 v: p.SetValue(v); return true;
            case Matrix v: p.SetValue(v); return true;
            case Color c: p.SetValue(c.ToVector3()); return true;
            case Vector3 v: p.SetValue(v); return true;
            case bool v: p.SetValue(v); return true;
            case int v: p.SetValue(v); return true;
            case Rectangle r: p.SetValue(new Vector4(r.X, r.Y, r.Width, r.Height)); return true;
            case Texture2D t: p.SetValue(t); return true;
            case float[] a: p.SetValue(a); return true;
            case Vector2[] a: p.SetValue(a); return true;
            case Vector3[] a: p.SetValue(a); return true;
            case Vector4[] a: p.SetValue(a); return true;
            case Matrix[] a: p.SetValue(a); return true;
            case int[] a: p.SetValue(a); return true;
            case bool[] a: p.SetValue(a); return true;
            default: return false;
        }
    }

    private static bool OnManagedShaderTrySetParameter(
        Func<object, string, object, bool> orig, object self, string name, object value)
    {
        if (Main.dedServ || name is null)
        {
            return false;
        }

        Effect? effect = _getManagedShaderRef!(self)?.Value;
        Dictionary<string, object>? cache = _getManagedShaderParamCache!(self);
        if (effect is null || cache is null)
        {
            return orig(self, name, value);
        }

        if (name == "globalTime" && value is float f)
        {
            ManagedShaderRuntimeState state = ManagedShaderStates.GetOrCreateValue(self);
            if (ReferenceEquals(state.LastEffect, effect) && state.LastGlobalTime == f)
            {
                return false;
            }

            EffectParameter? gt = GetSlotCache(effect).GlobalTime;
            if (gt is null) return false;
            state.LastEffect = effect;
            state.LastGlobalTime = f;
            gt.SetValue(f);
            return true;
        }

        return TrySetParamCore(effect, cache, name, value);
    }

    private static void OnManagedShaderSetTexture(
        Action<object, Texture2D, int, SamplerState?> orig,
        object self,
        Texture2D texture,
        int textureIndex,
        SamplerState? samplerStateOverride)
    {
        if (Main.dedServ)
        {
            return;
        }

        Effect? effect = _getManagedShaderRef!(self)?.Value;
        if (effect is not null && texture is not null && (uint)textureIndex < 16u)
        {
            EffectParameter? sizeParam = GetSlotCache(effect).TextureSize[textureIndex];
            if (sizeParam is not null)
            {
                sizeParam.SetValue(new Vector2(texture.Width, texture.Height));
                _getManagedShaderParamCache!(self)?.Remove(TextureSizeParamNames[textureIndex]);
            }
        }
        else if (effect is not null && texture is not null)
        {
            TrySetParamCore(effect, _getManagedShaderParamCache!(self)!, $"textureSize{textureIndex}", texture.Size());
        }

        GraphicsDevice gd = Main.instance.GraphicsDevice;
        gd.Textures[textureIndex] = texture;
        if (samplerStateOverride is not null)
        {
            gd.SamplerStates[textureIndex] = samplerStateOverride;
        }
    }

    private static void OnManagedShaderApply(Action<object, string> orig, object self, string passName)
    {
        if (Main.dedServ || _getManagedShaderDisposed!(self))
        {
            return;
        }

        Effect? effect = _getManagedShaderRef!(self)?.Value;
        if (effect is null)
        {
            orig(self, passName);
            return;
        }

        EffectParamSlotCache slots = GetSlotCache(effect);
        if (slots.GlobalTime is not null)
        {
            float now = Main.GlobalTimeWrappedHourly;
            ManagedShaderRuntimeState state = ManagedShaderStates.GetOrCreateValue(self);
            if (!ReferenceEquals(state.LastEffect, effect) || state.LastGlobalTime != now)
            {
                state.LastEffect = effect;
                state.LastGlobalTime = now;
                slots.GlobalTime.SetValue(now);
                _getManagedShaderParamCache!(self)?.Remove("globalTime");
            }
        }

        EffectPass? pass = slots.GetPass(passName);
        if (pass is not null)
        {
            pass.Apply();
        }
        else if (passName is null)
        {
            effect.CurrentTechnique.Passes[0].Apply();
        }
        else
        {
            effect.CurrentTechnique.Passes[passName].Apply();
        }
    }

    private static void OnManagedShaderResetCache(Action<object> orig, object self)
    {
        orig(self);
        if (ManagedShaderStates.TryGetValue(self, out ManagedShaderRuntimeState? state))
        {
            state.LastEffect = null;
            state.LastGlobalTime = float.NaN;
        }
    }

    private static bool OnScreenFilterTrySetParameter(
        Func<object, string, object, bool> orig, object self, string name, object value)
    {
        if (Main.dedServ || name is null)
        {
            return false;
        }

        Effect? effect = _getScreenFilterRef!(self)?.Value;
        Dictionary<string, object>? cache = _getScreenFilterParamCache!(self);
        if (effect is null || cache is null)
        {
            return orig(self, name, value);
        }

        return TrySetParamCore(effect, cache, name, value);
    }

    private static void OnScreenFilterSetCommonParameters(Action<object> orig, object self)
    {
        Effect? effect = _getScreenFilterRef!(self)?.Value;
        if (effect is null)
        {
            orig(self);
            return;
        }

        EffectParamSlotCache slots = GetSlotCache(effect);
        slots.GlobalTime?.SetValue(Main.GlobalTimeWrappedHourly);
        slots.Opacity?.SetValue(_getScreenFilterOpacity!(self));
        slots.FocusPosition?.SetValue(_getScreenFilterFocusPos!(self));
        slots.ScreenPosition?.SetValue(Main.screenPosition);
        slots.ScreenSize?.SetValue(new Vector2(Main.screenWidth, Main.screenHeight));
        Dictionary<string, object>? cache = _getScreenFilterParamCache?.Invoke(self);
        if (cache is not null && cache.Count > 0)
        {
            cache.Remove("globalTime");
            cache.Remove("opacity");
            cache.Remove("focusPosition");
            cache.Remove("screenPosition");
            cache.Remove("screenSize");
        }
    }

    private static void OnScreenFilterSupplyDeferredTextures(Action<object> orig, object self)
    {
        Effect? effect = _getScreenFilterRef!(self)?.Value;
        IDictionary? deferred = _getScreenFilterDeferredTex!(self);
        if (effect is null || deferred is null || deferred.Count == 0)
        {
            return;
        }

        EffectParamSlotCache slots = GetSlotCache(effect);
        Dictionary<string, object>? cache = _getScreenFilterParamCache?.Invoke(self);
        GraphicsDevice gd = Main.instance.GraphicsDevice;
        Action<IDictionary, EffectParamSlotCache, Dictionary<string, object>?, GraphicsDevice>? typed = GetTypedDeferredTexSupplier(deferred.GetType());
        if (typed is not null)
        {
            typed(deferred, slots, cache, gd);
            return;
        }

        foreach (DictionaryEntry entry in deferred)
        {
            SupplyDeferredTextureEntry(entry.Value, slots, cache, gd);
        }
    }

    private static void OnApplyScreenFilters(
        Action<RenderTarget2D, RenderTarget2D, RenderTarget2D, Color> orig,
        RenderTarget2D unused1,
        RenderTarget2D screenTarget1,
        RenderTarget2D unused2,
        Color clearColor)
    {
        IDictionary? filters = _getFiltersDict?.Invoke();
        if (filters is null || filters.Count == 0)
        {
            return;
        }

        ActiveFiltersScratch.Clear();
        Func<object, float> getOpacity = _getScreenFilterOpacity!;
        Action<IDictionary, Func<object, float>, List<object>>? typedFilters = GetTypedFilterCollector(filters.GetType());
        if (typedFilters is not null)
        {
            typedFilters(filters, getOpacity, ActiveFiltersScratch);
        }
        else
        {
            foreach (DictionaryEntry entry in filters)
            {
                object? f = entry.Value;
                if (f is not null && getOpacity(f) > 0f)
                {
                    ActiveFiltersScratch.Add(f);
                }
            }
        }

        // Skip both gravDir == -1f RT blits when no Luminance screen filter is active.
        if (ActiveFiltersScratch.Count == 0)
        {
            return;
        }

        GraphicsDevice gd = Main.instance.GraphicsDevice;
        SpriteBatch sb = Main.spriteBatch;
        Func<object, RenderTarget2D> getRt = _getManagedRtTarget!;
        object mainManaged = _getShaderMainTarget!()!;
        object auxManaged = _getShaderAuxTarget!()!;

        RenderTarget2D? output = null;
        RenderTarget2D input = screenTarget1;
        if (Main.player[Main.myPlayer].gravDir == -1f)
        {
            RenderTarget2D auxRt = getRt(auxManaged);
            output = auxRt;
            gd.SetRenderTarget(auxRt);
            gd.Clear(clearColor);
            sb.Begin(
                SpriteSortMode.Immediate,
                BlendState.AlphaBlend,
                SamplerState.LinearClamp,
                DepthStencilState.Default,
                RasterizerState.CullNone,
                null,
                Matrix.Invert(Main.GameViewMatrix.EffectMatrix));
            sb.Draw(input, Vector2.Zero, null, Color.White, 0f, Vector2.Zero, 1f, SpriteEffects.FlipVertically, 0f);
            sb.End();
            input = auxRt;
        }

        RenderTarget2D mainRt = getRt(mainManaged);
        Action<object, bool, string?> applyFilter = _screenFilterApply!;
        int activeCount = ActiveFiltersScratch.Count;
        for (int i = 0; i < activeCount; i++)
        {
            output = ReferenceEquals(input, mainRt) ? getRt(auxManaged) : mainRt;
            gd.SetRenderTarget(output);
            gd.Clear(clearColor);
            sb.Begin(SpriteSortMode.Immediate, BlendState.AlphaBlend);
            applyFilter(ActiveFiltersScratch[i], true, null);
            sb.Draw(input, Vector2.Zero, Main.ColorOfTheSkies);
            sb.End();
            input = output;
        }

        ActiveFiltersScratch.Clear();

        if (output is not null)
        {
            gd.SetRenderTarget(screenTarget1);
            // Replace every pixel, including transparent pixels from the filter.
            sb.Begin(SpriteSortMode.Deferred, BlendState.Opaque);
            sb.Draw(output, Vector2.Zero, Color.White);
            sb.End();
        }
    }

    private static void SupplyDeferredTextureEntry(
        object? dt, EffectParamSlotCache slots, Dictionary<string, object>? cache, GraphicsDevice gd)
    {
        if (dt is null) return;
        int idx = _getDeferredTexIndex!(dt);
        Texture2D? tex = _getDeferredTexTexture!(dt);
        SamplerState? samp = _getDeferredTexSampler!(dt);
        if (tex is not null)
        {
            if ((uint)idx < 16u)
            {
                slots.TextureSize[idx]?.SetValue(new Vector2(tex.Width, tex.Height));
                cache?.Remove(TextureSizeParamNames[idx]);
            }
            else
            {
                string sizeName = $"textureSize{idx}";
                slots.GetParam(sizeName)?.SetValue(tex.Size());
                cache?.Remove(sizeName);
            }
        }

        gd.Textures[idx] = tex;
        if (samp is not null)
        {
            gd.SamplerStates[idx] = samp;
        }
    }

    private static Func<IDictionary, Func<object, float>, bool>? GetTypedFilterAnyActive(Type dictType)
    {
        if (TypedFilterAnyActive.TryGetValue(dictType, out var cached)) return cached;
        Func<IDictionary, Func<object, float>, bool>? built = null;
        if (dictType.IsGenericType && dictType.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            Type[] args = dictType.GetGenericArguments();
            MethodInfo m = typeof(LuminancePerfPatch)
                .GetMethod(nameof(FilterAnyActiveTyped), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(args[0], args[1]);
            built = (Func<IDictionary, Func<object, float>, bool>)Delegate.CreateDelegate(
                typeof(Func<IDictionary, Func<object, float>, bool>), m);
        }
        TypedFilterAnyActive[dictType] = built;
        return built;
    }

    private static bool FilterAnyActiveTyped<TKey, TValue>(IDictionary raw, Func<object, float> getOpacity)
        where TKey : notnull
    {
        var dict = (Dictionary<TKey, TValue>)raw;
        foreach (KeyValuePair<TKey, TValue> kv in dict)
        {
            if (kv.Value is object f && getOpacity(f) > 0f)
            {
                return true;
            }
        }
        return false;
    }

    private static Action<IDictionary, Func<object, float>, List<object>>? GetTypedFilterCollector(Type dictType)
    {
        if (TypedFilterCollectors.TryGetValue(dictType, out var cached)) return cached;
        Action<IDictionary, Func<object, float>, List<object>>? built = null;
        if (dictType.IsGenericType && dictType.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            Type[] args = dictType.GetGenericArguments();
            MethodInfo m = typeof(LuminancePerfPatch)
                .GetMethod(nameof(CollectActiveFiltersTyped), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(args[0], args[1]);
            built = (Action<IDictionary, Func<object, float>, List<object>>)Delegate.CreateDelegate(
                typeof(Action<IDictionary, Func<object, float>, List<object>>), m);
        }
        TypedFilterCollectors[dictType] = built;
        return built;
    }

    private static void CollectActiveFiltersTyped<TKey, TValue>(IDictionary raw, Func<object, float> getOpacity, List<object> dst)
        where TKey : notnull
    {
        var dict = (Dictionary<TKey, TValue>)raw;
        foreach (KeyValuePair<TKey, TValue> kv in dict)
        {
            if (kv.Value is object f && getOpacity(f) > 0f)
            {
                dst.Add(f);
            }
        }
    }

    private static Action<IDictionary, EffectParamSlotCache, Dictionary<string, object>?, GraphicsDevice>? GetTypedDeferredTexSupplier(Type dictType)
    {
        if (TypedDeferredTexSuppliers.TryGetValue(dictType, out var cached)) return cached;
        Action<IDictionary, EffectParamSlotCache, Dictionary<string, object>?, GraphicsDevice>? built = null;
        if (dictType.IsGenericType && dictType.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            Type[] args = dictType.GetGenericArguments();
            MethodInfo m = typeof(LuminancePerfPatch)
                .GetMethod(nameof(SupplyDeferredTexturesTyped), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(args[0], args[1]);
            built = (Action<IDictionary, EffectParamSlotCache, Dictionary<string, object>?, GraphicsDevice>)Delegate.CreateDelegate(
                typeof(Action<IDictionary, EffectParamSlotCache, Dictionary<string, object>?, GraphicsDevice>), m);
        }
        TypedDeferredTexSuppliers[dictType] = built;
        return built;
    }

    private static void SupplyDeferredTexturesTyped<TKey, TValue>(
        IDictionary raw, EffectParamSlotCache slots, Dictionary<string, object>? cache, GraphicsDevice gd)
        where TKey : notnull
    {
        var dict = (Dictionary<TKey, TValue>)raw;
        foreach (KeyValuePair<TKey, TValue> kv in dict)
        {
            SupplyDeferredTextureEntry(kv.Value, slots, cache, gd);
        }
    }
}
