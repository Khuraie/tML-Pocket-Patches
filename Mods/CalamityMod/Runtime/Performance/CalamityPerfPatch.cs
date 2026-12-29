using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Runtime bugfix and zero-visual-loss optimization module for <c>CalamityMod</c> (v2.2.x+).
/// Automatically activates whenever <c>CalamityMod</c> is loaded and cleans up on <see cref="ModLoader.Unload"/>.
/// <list type="bullet">
/// <item><c>PrimitivePixelationSystem</c>: eliminates 9x per-frame list allocations, 9x <c>Enum.HasFlag</c>
/// boxing per entity, 9x empty half-screen RT clears/restores, and 9x empty full-screen composite quads.</item>
/// <item><c>GeneralParticleHandler</c>: fixes the <c>DrawParticlesWithShaders</c> early-<c>return</c> VFX bug
/// (silently dropping subsequent custom-shader particles), stops mutating FNA's global <see cref="RasterizerState"/>
/// singletons, skips empty per-layer <see cref="SpriteBatch"/> &amp; <c>PixelationManager.AddPixelatedDrawer</c>
/// passes, and replaces O(N^2) <c>Update</c> compaction with O(N) compaction.</item>
/// <item><c>MetaballManager</c>: skips empty per-layer <c>DrawMetaballs</c> <see cref="SpriteBatch.Begin(SpriteSortMode, BlendState)"/>
/// passes (9x/frame) and eliminates per-frame LINQ allocations in <c>PostUpdateEverything</c> and
/// <c>PrepareMetaballTargets</c>.</item>
/// <item><c>PrimitiveRenderer</c>: isolates <see cref="RasterizerState"/> scissor state in <c>PrivateRender</c>
/// and upgrades VBO/IBO uploads from per-draw <see cref="SetDataOptions.Discard"/> to a
/// <see cref="SetDataOptions.NoOverwrite"/> ring buffer.</item>
/// </list>
/// </summary>
internal static partial class CalamityPerfPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int PixelLayerCount = 9;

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

    private delegate void VoidInstanceHook(Action<object> orig, object self);
    private delegate void VoidStaticHook(Action orig);
    private delegate void SetDynamicVbDataDelegate(
        DynamicVertexBuffer vb,
        int offsetInBytes,
        Array data,
        int startIndex,
        int elementCount,
        int vertexStride,
        SetDataOptions options);

    // ---- PrimitivePixelationSystem state ----
    private static readonly List<object>[] PixelLayerLists = CreateLayerLists();
    private static readonly bool[] PixelLayerHasContent = new bool[PixelLayerCount];
    private static readonly Func<RenderTarget2D?>?[] PixelTargetGetters = new Func<RenderTarget2D?>?[PixelLayerCount];
    private static Type? _pixelRendererInterface;
    private static Func<object, int>? _getPixelLayerMask;
    private static Action<object, SpriteBatch, int>? _renderPixelatedPrimitives;
    private static Action<bool>? _setPixelCurrentlyRendering;
    private static bool _pixelationHookActive;

    internal static bool IsPixelationHookActive => _pixelationHookActive;

    // ---- GeneralParticleHandler state ----
    private static readonly object ParticleSyncLock = new();
    private static Func<IList?>? _getActiveParticles;
    private static Func<IList?>? _getParticlesToKill;
    private static Func<IDictionary?>? _getSpawnNextFrame;
    private static Func<IDictionary?>? _getSpawnNextFramePixelated;
    private static Func<IDictionary?>? _getParticlesToDraw;
    private static Func<IDictionary?>? _getParticlesToDrawPixelated;
    private static Func<IDictionary?>? _getParticlesToDrawCustomShader;
    private static Action<object, bool, int>? _spawnParticle;
    private static Action<object>? _drawParticleInstance;
    private static Action<object, Effect>? _prepareCustomShader;
    private static Func<object, int>? _getParticleDrawLayer;
    private static Func<object, bool>? _stepAndCheckParticleDead;
    private static Type? _cachedQueueClearType;
    private static Action<object>? _cachedQueueClear;
    private static readonly Dictionary<Type, Action<object>?> QueueClearCache = new();
    private static Action<Action<Matrix>, int, BlendState?>? _addPixelatedDrawer;
    private static readonly HashSet<object> DeadParticlesSet = new(ReferenceEqualityComparer.Instance);
    private static readonly List<object> DeadCollectionCleanupScratch = new(16);
    private static readonly List<(BlendState Blend, IList List)> DrawBlendScratch = new(4);
    private static bool _drawBlendScratchInUse;
    private static readonly List<(Effect Effect, BlendState Blend, IList List)> DrawShaderScratch = new(8);
    private static bool _drawShaderScratchInUse;
    private static readonly Dictionary<Type, Action<IDictionary, List<(BlendState Blend, IList List)>>?> TypedBlendSnapshotters = new();
    private static readonly Dictionary<Type, Action<IDictionary, List<(Effect Effect, BlendState Blend, IList List)>>?> TypedShaderSnapshotters = new();
    private static readonly Dictionary<Type, Action<IDictionary, HashSet<object>>?> TypedBlendCompactors = new();
    private static readonly Dictionary<Type, Action<IDictionary, HashSet<object>>?> TypedShaderCompactors = new();

    // ---- MetaballManager state ----
    private static IList? _metaballsList;
    private static Func<object, bool>? _getMetaballAnythingToDraw;
    private static Func<object, int>? _getMetaballDrawLayer;
    private static Func<object, bool>? _getMetaballIgnoreFps;
    private static Action<object>? _metaballUpdate;

    // ---- PrimitiveRenderer ring-buffer state ----
    private static Func<DynamicVertexBuffer?>? _getPrimVb;
    private static Func<DynamicIndexBuffer?>? _getPrimIb;
    private static Func<Array?>? _getPrimMainVerts;
    private static Func<short[]?>? _getPrimMainIndices;
    private static Func<int>? _getPrimVertIdx;
    private static Func<int>? _getPrimIdxIdx;
    private static Func<int>? _getPrimActiveTopology;
    private static int _triangleStripTopologyValue = 1;
    private static SetDynamicVbDataDelegate? _setDynamicVbData;
    private static DynamicVertexBuffer? _lastPrimVb;
    private static DynamicIndexBuffer? _lastPrimIb;
    private static int _primVertCursor;
    private static int _primIdxCursor;

    private static List<object>[] CreateLayerLists()
    {
        var lists = new List<object>[PixelLayerCount];
        for (int i = 0; i < PixelLayerCount; i++)
        {
            lists[i] = new List<object>(16);
        }

        return lists;
    }

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ResetState();

        if (!config.HotLoopPooling || !ModLoader.TryGetMod("CalamityMod", out Mod? calamityMod) || calamityMod?.Code is null)
        {
            return Array.Empty<IDisposable>();
        }

        return InstallForAssembly(calamityMod.Code, calamityMod.Version.ToString());
    }

    internal static IReadOnlyList<IDisposable> InstallForAssembly(Assembly calamityAsm, string versionLabel)
    {
        ArgumentNullException.ThrowIfNull(calamityAsm);
        ResetState();

        var created = new List<IDisposable>();
        var order = new DetourConfig("app.com.tmlpocket.perf.calamity", priority: 906);

        RestoreVanillaRasterizerSingletons();

        bool pixelOk = TryInstallPrimitivePixelation(calamityAsm, created, order);
        _pixelationHookActive = pixelOk;
        int particleHooks = InstallGeneralParticleHandler(calamityAsm, created, order);
        int metaballHooks = InstallMetaballManager(calamityAsm, created, order);
        bool primRingOk = TryInstallPrimitiveRendererRing(calamityAsm, created, order);

        if (created.Count > 0)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfCalamity] Active (CalamityMod v{versionLabel}): " +
                $"pixelSkip={(pixelOk ? "on" : "off")}, particles={particleHooks}/3, " +
                $"metaballs={metaballHooks}/3, primRing={(primRingOk ? "on" : "off")}.");
        }

        return created;
    }

    private static void RestoreVanillaRasterizerSingletons()
    {
        try
        {
            RasterizerState.CullCounterClockwise.ScissorTestEnable = false;
            RasterizerState.CullClockwise.ScissorTestEnable = false;
            RasterizerState.CullNone.ScissorTestEnable = false;
        }
        catch
        {
            // Ignore in headless/non-GPU test contexts.
        }
    }

    private static void ResetState()
    {
        Array.Clear(PixelLayerHasContent);
        Array.Clear(PixelTargetGetters);
        for (int i = 0; i < PixelLayerCount; i++)
        {
            PixelLayerLists[i].Clear();
        }

        _pixelRendererInterface = null;
        _getPixelLayerMask = null;
        _renderPixelatedPrimitives = null;
        _setPixelCurrentlyRendering = null;
        _pixelationHookActive = false;

        _getActiveParticles = null;
        _getParticlesToKill = null;
        _getSpawnNextFrame = null;
        _getSpawnNextFramePixelated = null;
        _getParticlesToDraw = null;
        _getParticlesToDrawPixelated = null;
        _getParticlesToDrawCustomShader = null;
        _spawnParticle = null;
        _drawParticleInstance = null;
        _prepareCustomShader = null;
        _getParticleDrawLayer = null;
        _stepAndCheckParticleDead = null;
        _cachedQueueClearType = null;
        _cachedQueueClear = null;
        QueueClearCache.Clear();
        _addPixelatedDrawer = null;
        DeadParticlesSet.Clear();
        DeadCollectionCleanupScratch.Clear();
        DrawBlendScratch.Clear();
        _drawBlendScratchInUse = false;
        DrawShaderScratch.Clear();
        _drawShaderScratchInUse = false;
        TypedBlendSnapshotters.Clear();
        TypedShaderSnapshotters.Clear();
        TypedBlendCompactors.Clear();
        TypedShaderCompactors.Clear();

        _metaballsList = null;
        _getMetaballAnythingToDraw = null;
        _getMetaballDrawLayer = null;
        _getMetaballIgnoreFps = null;
        _metaballUpdate = null;

        _getPrimVb = null;
        _getPrimIb = null;
        _getPrimMainVerts = null;
        _getPrimMainIndices = null;
        _getPrimVertIdx = null;
        _getPrimIdxIdx = null;
        _getPrimActiveTopology = null;
        _triangleStripTopologyValue = 1;
        _setDynamicVbData = null;
        _lastPrimVb = null;
        _lastPrimIb = null;
        _primVertCursor = 0;
        _primIdxCursor = 0;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose()
        {
            ResetState();
            RestoreVanillaRasterizerSingletons();
        }
    }
}
