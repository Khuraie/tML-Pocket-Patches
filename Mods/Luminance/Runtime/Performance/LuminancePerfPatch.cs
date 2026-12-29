using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Runtime bugfix and zero-visual-loss optimization module for the <c>Luminance</c> library mod
/// (used by Wrath of the Gods / NoxusBoss and other VFX-heavy mods).
/// Automatically activates whenever <c>Luminance</c> is loaded and cleans up on <see cref="ModLoader.Unload"/>.
/// <list type="bullet">
/// <item>Fixes global FNA <see cref="RasterizerState"/> singleton corruption in <c>Utilities</c> and
/// <c>PrimitiveRenderer</c>, and ensures <c>RenderCircle</c>/<c>RenderCircleEdge</c> bind scissor state.</item>
/// <item>Eliminates 4x empty half-screen RT clears, 4x empty full-screen composites, and 4x list
/// allocations per frame in <c>PrimitivePixelationSystem</c>, and fixes <c>RenderToPrimsNextFrame</c>
/// missing-key throws.</item>
/// <item>Fixes <c>ManagedRenderTarget.IsDisposed</c> VRAM leak on recreation, respects
/// <c>ShouldResetUponScreenResize</c>, raises idle RT GC timeout (10s -&gt; 60s), and eliminates
/// per-frame <c>GetRenderTargets()</c>/<c>SetRenderTargets()</c> flushes when backbuffer-bound.</item>
/// <item>Switches <c>PrimitiveRenderer</c> VBO/IBO uploads from per-draw <see cref="SetDataOptions.Discard"/>
/// to a <see cref="SetDataOptions.NoOverwrite"/> ring buffer, and replaces O(N^2) <c>Where().ElementAt()</c>
/// and per-trail <c>List&lt;Vector2&gt;</c> allocations in <c>AssignPointsRectangleTrail</c>.</item>
/// <item>Skips empty <c>ParticleManager</c> and <c>MetaballManager</c> <see cref="SpriteBatch"/> passes,
/// replaces O(N^2) dead-particle removal with O(N) compaction, fixes <c>OnWorldUnload</c> manual-renderer
/// leaks, and fixes <c>Particle.Spawn</c> repeated index-0 eviction.</item>
/// <item>Caches <see cref="EffectParameter"/>/<see cref="EffectPass"/> lookups and eliminates
/// <c>"textureSize" + i</c> strings and <c>globalTime</c> boxing in <c>ManagedShader</c>/<c>ManagedScreenFilter</c>,
/// fixes array-mutation caching bug, and skips <c>ShaderManager.ApplyScreenFilters</c> <c>gravDir == -1</c>
/// RT flips when 0 filters are active.</item>
/// <item>Fixes <c>ScreenShakeSystem.ShakeInfo.None</c> per-frame allocation + LINQ <c>.Sum()</c>,
/// <c>InternalBalancingManager.ApplyFromProjectile</c> empty-rules Dictionary allocation,
/// <c>BlockerSystem.UpdateUI</c> <c>BlockUI</c>/<c>BlockInputs</c> copy-paste bug, and adds tight
/// screen-space bounding-box drawing for standard <c>MetaballType.RenderLayerWithShader</c>.</item>
/// </list>
/// </summary>
internal static partial class LuminancePerfPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int UnusedRenderTargetTimeoutFrames = 3600; // 60s at 60 FPS (vanilla Luminance: 600 = 10s)

    private static readonly string[] TextureSizeParamNames =
    {
        "textureSize0", "textureSize1", "textureSize2", "textureSize3",
        "textureSize4", "textureSize5", "textureSize6", "textureSize7",
        "textureSize8", "textureSize9", "textureSize10", "textureSize11",
        "textureSize12", "textureSize13", "textureSize14", "textureSize15"
    };

    private static readonly RasterizerState IsolatedCullClockwiseScreen = new()
    {
        CullMode = CullMode.CullClockwiseFace,
        ScissorTestEnable = true
    };

    private static readonly RasterizerState IsolatedCullCounterClockwiseScreen = new()
    {
        CullMode = CullMode.CullCounterClockwiseFace,
        ScissorTestEnable = true
    };

    private static readonly RasterizerState IsolatedCullNoneScreen = new()
    {
        CullMode = CullMode.None,
        ScissorTestEnable = true
    };

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "renderTargetCount")]
    private static extern ref int DeviceRenderTargetCountRef(GraphicsDevice device);

    // ---- PrimitivePixelationSystem state ----
    private delegate void CheckMonolithsOrig(On_Main.orig_CheckMonoliths orig);
    private delegate void CheckMonolithsHook(Action<object, On_Main.orig_CheckMonoliths> orig, object self, On_Main.orig_CheckMonoliths checkOrig);
    private delegate void DrawTargetScaledHook(Action<object> orig, object target);

    private static readonly List<object>[] PixelLayerLists = { new(16), new(16), new(16), new(16) };
    private static readonly bool[] PixelLayerHasContent = new bool[4];
    private static Type? _pixelRendererInterface;
    private static Func<object, int>? _getPixelLayer;
    private static Action<object, SpriteBatch>? _renderPixelatedPrimitives;
    private static Func<object?>? _getPixelTargetBeforeNpcs;
    private static Func<object?>? _getPixelTargetAfterNpcs;
    private static Func<object?>? _getPixelTargetBeforeProjs;
    private static Func<object?>? _getPixelTargetAfterProjs;
    private static Action<bool>? _setPixelCurrentlyRendering;
    private static bool _pixelationHookActive;

    internal static bool IsPixelationHookActive => _pixelationHookActive;
    private static IDictionary? _pixelCustomActions;
    private static readonly object?[] PixelLayerKeys = new object?[4];

    // ---- RenderTargetManager / ManagedRenderTarget state ----
    private delegate RenderTarget2D GetTargetHook(Func<object, RenderTarget2D> orig, object self);
    private delegate void HandleRtUpdateHook(Action<object, GameTime> orig, object self, GameTime gameTime);
    private delegate void ResizeRtHook(
        Action<object, On_Main.orig_SetDisplayMode, int, int, bool> orig,
        object self,
        On_Main.orig_SetDisplayMode setDisplayOrig,
        int width,
        int height,
        bool fullscreen);

    private static Func<object, bool>? _getRtIsUninitialized;
    private static Action<object, bool>? _setRtIsDisposed;
    private static Func<object, bool>? _getRtShouldReset;
    private static Func<object, bool>? _getRtWaitingForFirstInit;
    private static Func<object, bool>? _getRtSubjectToGc;
    private static Func<object, int>? _getRtTimeSinceLastUsage;
    private static Action<object, int>? _setRtTimeSinceLastUsage;
    private static Action<object, int, int>? _recreateRt;
    private static Func<object, RenderTarget2D>? _getManagedRtTarget;
    private static IList? _managedTargetsList;
    private static FieldInfo? _rtUpdateEventField;
    private static Action<Delegate>? _invokeRtUpdateEvent;

    // ---- PrimitiveRenderer ring-buffer & trail scratch state ----
    private delegate bool AssignPointsHook(
        Func<IEnumerable<Vector2>, object, int, bool> orig,
        IEnumerable<Vector2> positions,
        object settings,
        int pointsToCreate);
    private delegate void SetDynamicVbDataDelegate(
        DynamicVertexBuffer vb,
        int offsetInBytes,
        Array data,
        int startIndex,
        int elementCount,
        int vertexStride,
        SetDataOptions options);

    private static Vector2[] _trailScratch = new Vector2[2000];
    private static Func<DynamicVertexBuffer?>? _getPrimVb;
    private static Func<DynamicIndexBuffer?>? _getPrimIb;
    private static Func<Array?>? _getPrimMainVerts;
    private static Func<short[]?>? _getPrimMainIndices;
    private static Func<short[]?>? _getPrimQuadIndices;
    private static Func<Vector2[]?>? _getPrimMainPositions;
    private static Action<short>? _setPrimPositionsIndex;
    private static Func<object, bool>? _getPrimSettingsSmoothen;
    private static Func<object, Delegate?>? _getPrimSettingsOffsetFunc;
    private static Func<Delegate, float, Vector2>? _invokeOffsetFunc;
    private static SetDynamicVbDataDelegate? _setDynamicVbData;
    private static DynamicVertexBuffer? _lastPrimVb;
    private static DynamicIndexBuffer? _lastPrimIb;
    private static int _primVertCursor;
    private static int _primIdxCursor;

    // ---- ParticleManager & Particle state ----
    private delegate void VoidInstanceHook(Action<object> orig, object self);
    private delegate void DrawParticlesHook(Action<object, On_Main.orig_DrawDust, Main> orig, object self, On_Main.orig_DrawDust drawOrig, Main main);
    private delegate object ParticleSpawnHook(Func<object, object> orig, object self);

    private static IList? _activeParticles;
    private static IDictionary? _drawCollectionsByBlend;
    private static IDictionary? _manualDrawCollections;
    private static IDictionary? _manualRenderers;
    private static readonly object ParticleSyncLock = new();
    private static readonly List<(object Key, IList List)> ParticleDrawSnapshot = new(8);
    private static readonly List<ArrayList> ParticleBuffers = new(8);

    internal static void CopyParticleBucket(IList source, ArrayList buffer)
    {
        buffer.Clear();
        for (int i = 0; i < source.Count; i++) buffer.Add(source[i]);
    }
    private static readonly List<object> ManualRendererSnapshot = new(8);
    private static Func<object, bool>? _stepAndCheckParticleDead;
    private static Func<object, bool>? _isParticleDead;
    private static Func<object, bool>? _getParticleManuallyDrawn;
    private static Action<object, SpriteBatch>? _drawParticle;
    private static Action<object, object>? _manualRendererRemove;
    private static Action<object>? _manualRendererRender;
    private static Action<object>? _particleKill;
    private static Func<int>? _getMaxParticlesConfig;
    private static int _particleEvictHint;

    // ---- ManagedShader / ManagedScreenFilter / ShaderManager state ----
    private delegate bool TrySetParamHook(Func<object, string, object, bool> orig, object self, string name, object value);
    private delegate void SetTexHook(Action<object, Texture2D, int, SamplerState?> orig, object self, Texture2D tex, int index, SamplerState? sampler);
    private delegate void ManagedShaderApplyHook(Action<object, string> orig, object self, string passName);
    private delegate void ApplyScreenFiltersHook(
        Action<RenderTarget2D, RenderTarget2D, RenderTarget2D, Color> orig,
        RenderTarget2D a,
        RenderTarget2D screenTarget1,
        RenderTarget2D b,
        Color clearColor);

    internal sealed class EffectParamSlotCache
    {
        public readonly Effect Effect;
        public readonly Dictionary<string, EffectParameter?> Params = new(StringComparer.Ordinal);
        public readonly EffectParameter?[] TextureSize = new EffectParameter?[16];
        public readonly EffectParameter? GlobalTime;
        public readonly EffectParameter? Opacity;
        public readonly EffectParameter? FocusPosition;
        public readonly EffectParameter? ScreenPosition;
        public readonly EffectParameter? ScreenSize;
        public readonly EffectTechnique? Technique;
        public readonly EffectPass? DefaultPass;
        public readonly Dictionary<string, EffectPass?> Passes = new(StringComparer.Ordinal);

        public EffectParamSlotCache(Effect effect)
        {
            Effect = effect;
            EffectParameterCollection p = effect.Parameters;
            for (int i = 0; i < p.Count; i++)
            {
                EffectParameter param = p[i];
                if (param.Name is not null)
                {
                    Params[param.Name] = param;
                }
            }

            for (int i = 0; i < 16; i++)
            {
                Params.TryGetValue(TextureSizeParamNames[i], out TextureSize[i]);
            }

            Params.TryGetValue("globalTime", out GlobalTime);
            Params.TryGetValue("opacity", out Opacity);
            Params.TryGetValue("focusPosition", out FocusPosition);
            Params.TryGetValue("screenPosition", out ScreenPosition);
            Params.TryGetValue("screenSize", out ScreenSize);

            Technique = effect.CurrentTechnique;
            EffectPassCollection? passes = Technique?.Passes;
            if (passes is not null)
            {
                for (int i = 0; i < passes.Count; i++)
                {
                    EffectPass pass = passes[i];
                    if (pass.Name is not null)
                    {
                        Passes[pass.Name] = pass;
                    }
                }

                Passes.TryGetValue("AutoloadPass", out DefaultPass);
            }
        }

        internal EffectPass? GetPass(string? name)
        {
            // Parameters belong to the effect. Passes belong to one technique only.
            EffectTechnique current = Effect.CurrentTechnique;
            if (!ReferenceEquals(current, Technique))
                return current.Passes[name ?? "AutoloadPass"];

            return name is null or "AutoloadPass" ? DefaultPass : Passes.GetValueOrDefault(name);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public EffectParameter? GetParam(string name) =>
            Params.TryGetValue(name, out EffectParameter? param) ? param : null;
    }

    private sealed class ManagedShaderRuntimeState
    {
        public Effect? LastEffect;
        public float LastGlobalTime = float.NaN;
    }

    private static readonly ConditionalWeakTable<Effect, EffectParamSlotCache> EffectSlotCaches = new();
    private static readonly ConditionalWeakTable<object, ManagedShaderRuntimeState> ManagedShaderStates = new();
    private static Func<object, Ref<Effect>?>? _getManagedShaderRef;
    private static Func<object, Dictionary<string, object>?>? _getManagedShaderParamCache;
    private static Func<object, bool>? _getManagedShaderDisposed;
    private static Func<object, Ref<Effect>?>? _getScreenFilterRef;
    private static Func<object, Dictionary<string, object>?>? _getScreenFilterParamCache;
    private static Func<object, float>? _getScreenFilterOpacity;
    private static Func<object, Vector2>? _getScreenFilterFocusPos;
    private static Func<object, IDictionary?>? _getScreenFilterDeferredTex;
    private static Func<object, Texture2D?>? _getDeferredTexTexture;
    private static Func<object, int>? _getDeferredTexIndex;
    private static Func<object, SamplerState?>? _getDeferredTexSampler;
    private static Action<object, bool, string?>? _screenFilterApply;
    private static Func<IDictionary?>? _getFiltersDict;
    private static Func<object?>? _getShaderMainTarget;
    private static Func<object?>? _getShaderAuxTarget;
    private static readonly List<object> ActiveFiltersScratch = new(8);
    private static readonly Dictionary<Type, Func<IDictionary, Func<object, float>, bool>?> TypedFilterAnyActive = new();
    private static readonly Dictionary<Type, Action<IDictionary, Func<object, float>, List<object>>?> TypedFilterCollectors = new();
    private static readonly Dictionary<Type, Action<IDictionary, Func<object, bool>>?> TypedBlendParticleCompactors = new();
    private static readonly Dictionary<Type, Action<IDictionary, List<(object Key, IList List)>, List<ArrayList>>?> TypedBlendParticleSnapshotters = new();
    private static readonly Dictionary<Type, Action<IDictionary, List<object>>?> TypedDictValueCollectors = new();
    private static readonly Dictionary<Type, Action<IDictionary, EffectParamSlotCache, Dictionary<string, object>?, GraphicsDevice>?> TypedDeferredTexSuppliers = new();

    // ---- MetaballManager / MetaballType state ----
    private static IList? _metaballTypesList;
    private static Func<object, bool>? _getMetaballShouldRender;
    private static Func<object, bool>? _getMetaballDrawnManually;
    private static Func<object, IList?>? _getMetaballLayerTargets;
    private static Func<object, IList?>? _getMetaballParticles;
    private static Func<object, Vector2>? _getMetaballInstCenter;
    private static Func<object, float>? _getMetaballInstSize;
    private static Func<object, object, bool>? _stepAndCheckMetaballDead;
    private static Action<object>? _metaballUpdate;
    private static Func<object, SpriteBatch, bool>? _metaballCustomBegin;
    private static Action<object>? _metaballDrawInstances;
    private static Action<object>? _metaballRenderLayerWithShader;
    private static Action<object, int>? _metaballPrepareShaderForTarget;
    private static MethodInfo? _baseMetaballDrawInstances;
    private static MethodInfo? _baseMetaballExtraDrawing;
    private static MethodInfo? _baseMetaballCustomBegin;
    private static readonly Dictionary<Type, bool> MetaballCanUseTightBbox = new();

    // ---- ScreenShakeSystem state ----
    private delegate object GetShakeNoneHook(Func<object> orig);
    private delegate float GetShakeIntensityHook(Func<float> orig);

    private static object? _cachedShakeNone;
    private static IList? _shakesList;
    private static FieldInfo? _universalRumbleField;
    private static Func<object, float>? _getShakeStrength;
    private static Action<object, float>? _setShakeStrength;
    private static Func<object, float>? _getShakeDissipation;
    private static Action<object>? _applyShake;

    // ---- InternalBalancingManager state ----
    private delegate void ApplyFromProjOrig(NPC npc, ref NPC.HitModifiers modifiers, Projectile proj);
    private delegate void ApplyFromProjHook(ApplyFromProjOrig orig, NPC npc, ref NPC.HitModifiers modifiers, Projectile proj);

    private static Func<Array?>? _getNpcHitRulesTable;
    private static Action<int>? _populateNpcHitRules;

    // ---- BlockerSystem state ----
    private delegate void UpdateUiHook(Action<object, GameTime> orig, object self, GameTime gameTime);

    private static IList? _blockerConditions;
    private static Action<bool>? _setAnythingWasBlocked;
    private static Func<object, bool>? _getBlockInputs;
    private static Func<object, bool>? _getBlockUi;
    private static Func<object, Func<bool>?>? _getBlockIsInEffect;

    // ---- ScreenModifierManager inspector (for Luminance-aware FilterManager bypass) ----
    private static Func<ICollection?>? _getScreenModifiersList;
    private static Func<bool>? _getCutsceneAnyActive;
    private static bool _screenModifierInspectorReady;

    internal static bool CanInspectScreenModifiers => _screenModifierInspectorReady;

    internal static bool HasActiveScreenModifiers()
    {
        if (!_screenModifierInspectorReady)
        {
            return true;
        }

        ICollection? mods = _getScreenModifiersList?.Invoke();
        // Vanilla Luminance registers exactly 2 modifiers (CutsceneManager.DrawWorld + ShaderManager.ApplyScreenFilters).
        // If any other mod registers a custom ScreenModifier, never bypass FilterManager.
        if (mods is null || mods.Count != 2)
        {
            return true;
        }

        if (_getCutsceneAnyActive?.Invoke() == true)
        {
            return true;
        }

        IDictionary? filters = _getFiltersDict?.Invoke();
        Func<object, float>? getOpacity = _getScreenFilterOpacity;
        if (filters is null || getOpacity is null)
        {
            return true;
        }

        if (filters.Count > 0)
        {
            Func<IDictionary, Func<object, float>, bool>? typed = GetTypedFilterAnyActive(filters.GetType());
            if (typed is not null)
            {
                return typed(filters, getOpacity);
            }

            IDictionaryEnumerator e = filters.GetEnumerator();
            while (e.MoveNext())
            {
                object? f = e.Value;
                if (f is not null && getOpacity(f) > 0f)
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ResetState();

        var created = new List<IDisposable>();
        if (!config.HotLoopPooling)
        {
            return created;
        }

        if (!ModLoader.TryGetMod("Luminance", out Mod? luminanceMod) || luminanceMod?.Code is null)
        {
            return created;
        }

        return InstallForAssembly(luminanceMod.Code, luminanceMod.Version.ToString());
    }

    internal static IReadOnlyList<IDisposable> InstallForAssembly(Assembly luminanceAsm, string versionLabel)
    {
        ArgumentNullException.ThrowIfNull(luminanceAsm);
        ResetState();

        var created = new List<IDisposable>();
        var order = new DetourConfig("app.com.tmlpocket.perf.luminance", priority: 900);

        bool rasterOk = TryFixRasterizerSingletons(luminanceAsm);
        bool pixelOk = TryInstallPixelationFastPath(luminanceAsm, created, order);
        _pixelationHookActive = pixelOk;
        bool rtOk = TryInstallRenderTargetFixes(luminanceAsm, created, order);
        int primCount = TryInstallPrimitiveRendererFastPaths(luminanceAsm, created, order);
        int partCount = TryInstallParticleManagerFastPaths(luminanceAsm, created, order);
        int shaderCount = TryInstallShaderFastPaths(luminanceAsm, created, order);
        int metaCount = TryInstallMetaballFastPaths(luminanceAsm, created, order);
        bool shakeOk = TryInstallScreenShakeFix(luminanceAsm, created, order);
        bool balanceOk = TryInstallBalancingFastExit(luminanceAsm, created, order);
        bool blockerOk = TryInstallBlockerSystemFix(luminanceAsm, created, order);
        TryBindScreenModifierInspector(luminanceAsm);

        if (created.Count > 0 || rasterOk || _screenModifierInspectorReady)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfLuminance] Active (v{versionLabel}): " +
                $"rasterIsolate={(rasterOk ? "on" : "off")}, " +
                $"pixelSkip={(pixelOk ? "on" : "off")}, " +
                $"rtFix={(rtOk ? "on" : "off")}, " +
                $"primRing={primCount}/5, " +
                $"particles={partCount}/4, " +
                $"shaders={shaderCount}/7, " +
                $"metaballs={metaCount}/3, " +
                $"shake={(shakeOk ? "on" : "off")}, " +
                $"balance={(balanceOk ? "on" : "off")}, " +
                $"blocker={(blockerOk ? "on" : "off")}.");
        }

        return created;
    }

    private static void ResetState()
    {
        for (int i = 0; i < 4; i++)
        {
            PixelLayerLists[i].Clear();
            PixelLayerHasContent[i] = false;
            PixelLayerKeys[i] = null;
        }

        _pixelRendererInterface = null;
        _getPixelLayer = null;
        _renderPixelatedPrimitives = null;
        _getPixelTargetBeforeNpcs = null;
        _getPixelTargetAfterNpcs = null;
        _getPixelTargetBeforeProjs = null;
        _getPixelTargetAfterProjs = null;
        _setPixelCurrentlyRendering = null;
        _pixelationHookActive = false;
        _pixelCustomActions = null;

        _getRtIsUninitialized = null;
        _setRtIsDisposed = null;
        _getRtShouldReset = null;
        _getRtWaitingForFirstInit = null;
        _getRtSubjectToGc = null;
        _getRtTimeSinceLastUsage = null;
        _setRtTimeSinceLastUsage = null;
        _recreateRt = null;
        _getManagedRtTarget = null;
        _managedTargetsList = null;
        _rtUpdateEventField = null;
        _invokeRtUpdateEvent = null;

        _getPrimVb = null;
        _getPrimIb = null;
        _getPrimMainVerts = null;
        _getPrimMainIndices = null;
        _getPrimQuadIndices = null;
        _getPrimMainPositions = null;
        _setPrimPositionsIndex = null;
        _getPrimSettingsSmoothen = null;
        _getPrimSettingsOffsetFunc = null;
        _invokeOffsetFunc = null;
        _setDynamicVbData = null;
        _lastPrimVb = null;
        _lastPrimIb = null;
        _primVertCursor = 0;
        _primIdxCursor = 0;

        _activeParticles = null;
        _drawCollectionsByBlend = null;
        _manualDrawCollections = null;
        _manualRenderers = null;
        _stepAndCheckParticleDead = null;
        _isParticleDead = null;
        _getParticleManuallyDrawn = null;
        _drawParticle = null;
        _manualRendererRemove = null;
        _manualRendererRender = null;
        ParticleBuffers.Clear();
        ParticleDrawSnapshot.Clear();
        ManualRendererSnapshot.Clear();
        _particleKill = null;
        _getMaxParticlesConfig = null;
        _particleEvictHint = 0;

        _getManagedShaderRef = null;
        _getManagedShaderParamCache = null;
        _getManagedShaderDisposed = null;
        _getScreenFilterRef = null;
        _getScreenFilterParamCache = null;
        _getScreenFilterOpacity = null;
        _getScreenFilterFocusPos = null;
        _getScreenFilterDeferredTex = null;
        _getDeferredTexTexture = null;
        _getDeferredTexIndex = null;
        _getDeferredTexSampler = null;
        _screenFilterApply = null;
        _getFiltersDict = null;
        _getShaderMainTarget = null;
        _getShaderAuxTarget = null;
        ActiveFiltersScratch.Clear();
        TypedFilterAnyActive.Clear();
        TypedFilterCollectors.Clear();
        TypedBlendParticleCompactors.Clear();
        TypedBlendParticleSnapshotters.Clear();
        TypedDictValueCollectors.Clear();
        TypedDeferredTexSuppliers.Clear();

        _metaballTypesList = null;
        _getMetaballShouldRender = null;
        _getMetaballDrawnManually = null;
        _getMetaballLayerTargets = null;
        _getMetaballParticles = null;
        _getMetaballInstCenter = null;
        _getMetaballInstSize = null;
        _stepAndCheckMetaballDead = null;
        _metaballUpdate = null;
        _metaballCustomBegin = null;
        _metaballDrawInstances = null;
        _metaballRenderLayerWithShader = null;
        _metaballPrepareShaderForTarget = null;
        _baseMetaballDrawInstances = null;
        _baseMetaballExtraDrawing = null;
        _baseMetaballCustomBegin = null;
        MetaballCanUseTightBbox.Clear();

        _cachedShakeNone = null;
        _shakesList = null;
        _universalRumbleField = null;
        _getShakeStrength = null;
        _setShakeStrength = null;
        _getShakeDissipation = null;
        _applyShake = null;

        _getNpcHitRulesTable = null;
        _populateNpcHitRules = null;

        _blockerConditions = null;
        _setAnythingWasBlocked = null;
        _getBlockInputs = null;
        _getBlockUi = null;
        _getBlockIsInEffect = null;

        _getScreenModifiersList = null;
        _getCutsceneAnyActive = null;
        _screenModifierInspectorReady = false;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
