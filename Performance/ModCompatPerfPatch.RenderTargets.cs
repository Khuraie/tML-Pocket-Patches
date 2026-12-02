using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using Terraria;
using Terraria.Graphics.Shaders;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

internal static partial class ModCompatPerfPatch
{
    private delegate void InstanceVoidOrig(object self);
    private delegate void InstanceVoidHook(InstanceVoidOrig orig, object self);
    private delegate void GameTimeOrig(GameTime time);
    private delegate void GameTimeHook(GameTimeOrig orig, GameTime time);
    private delegate void TileEdgeCombineOrig(object self, On_Main.orig_UpdateAtmosphereTransparencyToSkyColor origVanilla);
    private delegate void TileEdgeCombineHook(TileEdgeCombineOrig origHook, object self, On_Main.orig_UpdateAtmosphereTransparencyToSkyColor origVanilla);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private readonly struct BatchedPrimitiveVertex : IVertexType
    {
        public readonly Vector2 Position;
        public readonly Color Color;
        public readonly Vector3 TextureCoordinates;

        public static readonly VertexDeclaration Declaration = new(
            new VertexElement(0, VertexElementFormat.Vector2, VertexElementUsage.Position, 0),
            new VertexElement(8, VertexElementFormat.Color, VertexElementUsage.Color, 0),
            new VertexElement(12, VertexElementFormat.Vector3, VertexElementUsage.TextureCoordinate, 0));

        VertexDeclaration IVertexType.VertexDeclaration => Declaration;

        public BatchedPrimitiveVertex(Vector2 position, Color color, Vector2 uv, float widthCorrection)
        {
            Position = position;
            Color = color;
            TextureCoordinates = new Vector3(uv, widthCorrection);
        }

        public BatchedPrimitiveVertex(Vector2 position, Color color, Vector3 textureCoordinates)
        {
            Position = position;
            Color = color;
            TextureCoordinates = textureCoordinates;
        }
    }

    private sealed class DogArmCache
    {
        public List<Vector2>? PointsRef;
        public int PointsVersion;
        public int PointCount;
        public float Depth;
        public float MaxWidth;
        public int PointsToCreate;
        public float SkyIntensity;
        public Vector2 FirstPoint;
        public Vector2 MidPoint;
        public Vector2 LastPoint;
        public BatchedPrimitiveVertex[] LocalVertices = Array.Empty<BatchedPrimitiveVertex>();
        public int VertexCount;
        public bool Valid;
    }

    private const float PrimitiveEpsilon = 1E-06f;
    private const int DogMaxArmPoints = 1000;

    // C.1: DoGSky.DrawRiftToRenderTarget batched buffers
    private static Func<object, IList?>? _dogGetRiftArms;
    private static Func<float>? _dogGetSkyIntensity;
    private static Func<object, List<Vector2>?>? _dogArmGetPoints;
    private static Func<object, float>? _dogArmGetDepth;
    private static Func<object, float>? _dogArmGetMaxWidth;
    private static Func<object, int>? _dogArmGetTotalPoints;
    private static Func<List<Vector2>, int>? _dogListGetVersion;
    private static ConditionalWeakTable<object, DogArmCache> _dogArmGeometryCache = new();
    private static BatchedPrimitiveVertex[] _dogBatchVertices = new BatchedPrimitiveVertex[4096];
    private static short[] _dogBatchIndices = new short[12288];
    private static int _dogUploadedIndexCount;
    private static int _dogUploadedArmTopologyHash;
    private static readonly Vector2[] _dogScaledPts = new Vector2[DogMaxArmPoints];
    private static readonly int[] _dogNonZeroIdx = new int[DogMaxArmPoints];
    private static readonly Vector2[] _dogResampledPts = new Vector2[DogMaxArmPoints];
    private static readonly float[] _dogCompletion = new float[DogMaxArmPoints];
    private static readonly Vector2[] _dogTangents = new Vector2[DogMaxArmPoints];
    private static readonly Vector2[] _dogNormals = new Vector2[DogMaxArmPoints];
    private static readonly RasterizerState DogScissorCullNone = new()
    {
        CullMode = CullMode.None,
        ScissorTestEnable = true,
    };

    private static DynamicVertexBuffer? _dogVertexBuffer;
    private static DynamicIndexBuffer? _dogIndexBuffer;

    // C.3: CalamityHunt.TileEdgeHighlight
    private static Func<object, bool>? _tileEdgeActiveGetter;
    private static Func<object, float>? _tileEdgeFadeGetter;

    // C.4: Daybreak.ItemPreRenderer
    private static IDictionary? _daybreakRenderTargets;
    private static RenderTarget2D[] _daybreakTargetArray = Array.Empty<RenderTarget2D>();
    private static bool _daybreakInitialPopulated;
    private static int _daybreakCachedTargetCount;
    private static int _daybreakSkippedFrames;
    private static bool[] _daybreakItemMask = Array.Empty<bool>();

    // C.8: NoxusBoss.GenesisGrassTargetManager
    private static int _genesisGrassTileType = -1;
    private static Func<object?>? _genesisGrassTargetGetter;
    private static Func<object, RenderTarget2D?>? _genesisManagedTargetGetter;
    private static RenderTarget2D? _lastGenesisGrassRt;
    private static bool _genesisGrassHadTiles = true;

    // C.9: CalamityMod.ModLavaStyleSystem
    private static Func<bool>? _lavaGetInitialized;
    private static Func<bool>? _lavaGetTextureArrayReady;
    private static Func<float[]?>? _lavaGetAlpha;
    private static Func<Asset<Texture2D>[]?>? _lavaGetTextures;
    private static Func<Asset<Texture2D>[]?>? _lavaGetBlockTextures;
    private static Func<Asset<Texture2D>[]?>? _lavaGetSlopeTextures;
    private static Func<Asset<Texture2D>[]?>? _lavaGetWaterfallTextures;
    private static Func<RenderTarget2D?>? _lavaGetRt;
    private static Func<RenderTarget2D?>? _lavaGetBlockRt;
    private static Func<RenderTarget2D?>? _lavaGetSlopeRt;
    private static Func<RenderTarget2D?>? _lavaGetWaterfallRt;
    private static float[] _lastLavaAlpha = Array.Empty<float>();
    private static Texture2D?[] _lastLavaTex = Array.Empty<Texture2D?>();
    private static Texture2D?[] _lastLavaBlockTex = Array.Empty<Texture2D?>();
    private static Texture2D?[] _lastLavaSlopeTex = Array.Empty<Texture2D?>();
    private static Texture2D?[] _lastLavaWaterfallTex = Array.Empty<Texture2D?>();
    private static RenderTarget2D? _lastLavaRt;
    private static RenderTarget2D? _lastLavaBlockRt;
    private static RenderTarget2D? _lastLavaSlopeRt;
    private static RenderTarget2D? _lastLavaWaterfallRt;
    private static bool _lavaRtSnapshotValid;

    // C.10: NoxusBoss.TileTargetManagers
    private static Func<Rectangle>? _getPermafrostKeepArea;
    private static Func<bool>? _getTileDistortionInUse;
    private static Func<bool>? _getGenesisVisualsActive;
    private static ICollection? _growingGenesisPoints;
    private static int _eternalGardenWaterSlot = -1;
    private static Func<string, object?>? _luminanceTryGetFilter;
    private static Func<object, float>? _luminanceFilterOpacityGetter;
    private static object? _tileDistortionFilter;
    private static object? _genesisWaveFilter;
    private static object? _genesisOverlayFilter;
    private static object? _cosmicWaterFilter;

    private static void InstallRenderTargetFastPaths(List<IDisposable> hooks, DetourConfig order)
    {
        TryInstallDoGSkyBatchFastPath(hooks, order);
        TryInstallTileEdgeHighlightFastPath(hooks, order);
        TryInstallDaybreakItemPreRendererFastPath(hooks, order);
        TryInstallGenesisGrassTargetFastPath(hooks, order);
        TryInstallModLavaStyleFastPath(hooks, order);
        TryInstallNoxusTileTargetManagersFastPath(hooks, order);
    }

    private static void ResetRenderTargetState()
    {
        _dogGetRiftArms = null;
        _dogGetSkyIntensity = null;
        _dogArmGetPoints = null;
        _dogArmGetDepth = null;
        _dogArmGetMaxWidth = null;
        _dogArmGetTotalPoints = null;
        _dogListGetVersion = null;
        _dogArmGeometryCache = new ConditionalWeakTable<object, DogArmCache>();
        _dogUploadedIndexCount = 0;
        _dogUploadedArmTopologyHash = 0;
        DisposeGraphicsBuffer(ref _dogVertexBuffer, deferToMainThread: true);
        DisposeGraphicsBuffer(ref _dogIndexBuffer, deferToMainThread: true);

        _tileEdgeActiveGetter = null;
        _tileEdgeFadeGetter = null;

        _daybreakRenderTargets = null;
        _daybreakTargetArray = Array.Empty<RenderTarget2D>();
        _daybreakInitialPopulated = false;
        _daybreakCachedTargetCount = 0;
        _daybreakSkippedFrames = 0;
        _daybreakItemMask = Array.Empty<bool>();

        _genesisGrassTileType = -1;
        _genesisGrassTargetGetter = null;
        _genesisManagedTargetGetter = null;
        _lastGenesisGrassRt = null;
        _genesisGrassHadTiles = true;

        _lavaGetInitialized = null;
        _lavaGetTextureArrayReady = null;
        _lavaGetAlpha = null;
        _lavaGetTextures = null;
        _lavaGetBlockTextures = null;
        _lavaGetSlopeTextures = null;
        _lavaGetWaterfallTextures = null;
        _lavaGetRt = null;
        _lavaGetBlockRt = null;
        _lavaGetSlopeRt = null;
        _lavaGetWaterfallRt = null;
        _lastLavaAlpha = Array.Empty<float>();
        _lastLavaTex = Array.Empty<Texture2D?>();
        _lastLavaBlockTex = Array.Empty<Texture2D?>();
        _lastLavaSlopeTex = Array.Empty<Texture2D?>();
        _lastLavaWaterfallTex = Array.Empty<Texture2D?>();
        _lastLavaRt = null;
        _lastLavaBlockRt = null;
        _lastLavaSlopeRt = null;
        _lastLavaWaterfallRt = null;
        _lavaRtSnapshotValid = false;

        _getPermafrostKeepArea = null;
        _getTileDistortionInUse = null;
        _getGenesisVisualsActive = null;
        _growingGenesisPoints = null;
        _eternalGardenWaterSlot = -1;
        _luminanceTryGetFilter = null;
        _luminanceFilterOpacityGetter = null;
        _tileDistortionFilter = null;
        _genesisWaveFilter = null;
        _genesisOverlayFilter = null;
        _cosmicWaterFilter = null;
    }

    private static void DisposeGraphicsBuffer<T>(ref T? resource, bool deferToMainThread = false) where T : GraphicsResource
    {
        T? current = resource;
        resource = null;
        if (current is null || current.IsDisposed)
        {
            return;
        }

        if (deferToMainThread)
        {
            // Mod load/unload runs off the graphics thread; dispose FNA3D/Vulkan buffers on the main thread.
            Main.QueueMainThreadAction(() => DisposeNow(current));
            return;
        }

        DisposeNow(current);

        static void DisposeNow(T buffer)
        {
            if (buffer.IsDisposed)
            {
                return;
            }

            try
            {
                buffer.Dispose();
            }
            catch
            {
                // Ignore graphics device teardown races on unload.
            }
        }
    }

    // ---- C.1: CalamityMod.Skies.DoGSky.DrawRiftToRenderTarget -----------------------------

    private static void TryInstallDoGSkyBatchFastPath(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CalamityMod", out Mod? calamity) || calamity?.Code is null)
            {
                return;
            }

            Type? skyType = calamity.Code.GetType("CalamityMod.Skies.DoGSky");
            Type? armType = skyType?.GetNestedType("DistortionRiftArm", AnyMember);
            MethodInfo? drawRift = skyType?.GetMethod("DrawRiftToRenderTarget", AnyMember, null, Type.EmptyTypes, null);
            if (skyType is null || armType is null || drawRift is null)
            {
                return;
            }

            Func<object, IList?>? armsGetter = CreateInstanceFieldGetter<IList?>(skyType, skyType.GetField("DistortionRiftArms", AnyMember));
            Func<float>? skyIntensityGetter = CreateStaticPropertyGetter<float>(skyType.GetProperty("SkyIntensity", AnyMember));
            Func<object, List<Vector2>?>? pointsGetter = CreateInstanceFieldGetter<List<Vector2>?>(armType, armType.GetField("ArmPoints", AnyMember));
            Func<object, float>? depthGetter = CreateInstanceFieldGetter<float>(armType, armType.GetField("Depth", AnyMember));
            Func<object, float>? maxWidthGetter = CreateInstanceFieldGetter<float>(armType, armType.GetField("MaxWidth", AnyMember));
            Func<object, int>? totalPointsGetter = CreateInstanceFieldGetter<int>(armType, armType.GetField("TotalPoints", AnyMember));

            if (armsGetter is null || skyIntensityGetter is null || pointsGetter is null ||
                depthGetter is null || maxWidthGetter is null || totalPointsGetter is null)
            {
                return;
            }

            _dogGetRiftArms = armsGetter;
            _dogGetSkyIntensity = skyIntensityGetter;
            _dogArmGetPoints = pointsGetter;
            _dogArmGetDepth = depthGetter;
            _dogArmGetMaxWidth = maxWidthGetter;
            _dogArmGetTotalPoints = totalPointsGetter;
            _dogListGetVersion = CreateListVector2VersionGetter();

            hooks.Add(new Hook(drawRift, (InstanceVoidHook)OnCalamityDoGDrawRift, order));
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: CalamityMod.DoGSky.DrawRiftToRenderTarget single-batch cached-geometry draw enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityMod.DoGSky.DrawRiftToRenderTarget ({ex.Message}).");
        }
    }

    private static void OnCalamityDoGDrawRift(InstanceVoidOrig orig, object self)
    {
        IList? arms = _dogGetRiftArms?.Invoke(self);
        float skyIntensity = _dogGetSkyIntensity?.Invoke() ?? 0f;
        if (arms is null || arms.Count == 0 || skyIntensity <= 0f)
        {
            return;
        }

        if (!GameShaders.Misc.TryGetValue("CalamityMod:StandardPrimitiveShader", out MiscShaderData? shader) || shader?.Shader is null)
        {
            orig(self);
            return;
        }

        Func<object, List<Vector2>?>? getPoints = _dogArmGetPoints;
        Func<object, float>? getDepth = _dogArmGetDepth;
        Func<object, float>? getMaxWidth = _dogArmGetMaxWidth;
        Func<object, int>? getTotalPoints = _dogArmGetTotalPoints;
        if (getPoints is null || getDepth is null || getMaxWidth is null || getTotalPoints is null)
        {
            orig(self);
            return;
        }

        Vector2 screenCenter = Main.screenPosition + new Vector2(Main.screenWidth, Main.screenHeight) * 0.5f;
        Func<List<Vector2>, int>? getListVersion = _dogListGetVersion;
        int vertCount = 0;
        int idxCount = 0;
        int topologyHash = 17;

        for (int a = 0; a < arms.Count; a++)
        {
            object? arm = arms[a];
            if (arm is null)
            {
                continue;
            }

            List<Vector2>? armPoints = getPoints(arm);
            if (armPoints is null || armPoints.Count <= 2 || armPoints.Count > DogMaxArmPoints)
            {
                continue;
            }

            float depth = getDepth(arm);
            if (Math.Abs(depth) <= PrimitiveEpsilon)
            {
                continue;
            }

            int pointsToCreate = Math.Clamp(getTotalPoints(arm) + 16, 2, DogMaxArmPoints);
            if (pointsToCreate <= 2)
            {
                continue;
            }

            float maxWidth = getMaxWidth(arm);
            Vector2 invDepth = new(1f / depth, 0.9f / depth);
            // (armPoints[j] - screenCenter) * invDepth + screenCenter - Main.screenPosition
            // == armPoints[j] * invDepth + armOffset; everything except armOffset is invariant to camera pan.
            Vector2 armOffset = screenCenter * (Vector2.One - invDepth) - Main.screenPosition;

            int pointCount = armPoints.Count;
            int listVersion = getListVersion is not null ? getListVersion(armPoints) : 0;
            DogArmCache cache = _dogArmGeometryCache.GetOrCreateValue(arm);

            bool cacheHit = cache.Valid &&
                ReferenceEquals(cache.PointsRef, armPoints) &&
                cache.PointCount == pointCount &&
                cache.PointsVersion == listVersion &&
                cache.Depth == depth &&
                cache.MaxWidth == maxWidth &&
                cache.PointsToCreate == pointsToCreate &&
                cache.SkyIntensity == skyIntensity;

            if (cacheHit && getListVersion is null)
            {
                cacheHit = cache.FirstPoint == armPoints[0] &&
                    cache.MidPoint == armPoints[pointCount >> 1] &&
                    cache.LastPoint == armPoints[pointCount - 1];
            }

            if (!cacheHit)
            {
                if (!BuildDogArmLocalCache(cache, armPoints, pointCount, listVersion, depth, invDepth, maxWidth, pointsToCreate, skyIntensity))
                {
                    continue;
                }
            }

            int addedVerts = cache.VertexCount;
            if (addedVerts <= 2)
            {
                continue;
            }

            int armSamples = addedVerts >> 1;
            int addedIndices = (armSamples - 1) * 6;
            if (vertCount + addedVerts > short.MaxValue)
            {
                orig(self);
                return;
            }

            if (vertCount + addedVerts > _dogBatchVertices.Length)
            {
                Array.Resize(ref _dogBatchVertices, Math.Max(_dogBatchVertices.Length * 2, vertCount + addedVerts));
            }

            if (idxCount + addedIndices > _dogBatchIndices.Length)
            {
                Array.Resize(ref _dogBatchIndices, Math.Max(_dogBatchIndices.Length * 2, idxCount + addedIndices));
            }

            int baseVertex = vertCount;
            BatchedPrimitiveVertex[] srcVerts = cache.LocalVertices;
            for (int v = 0; v < addedVerts; v++)
            {
                BatchedPrimitiveVertex src = srcVerts[v];
                _dogBatchVertices[vertCount++] = new BatchedPrimitiveVertex(src.Position + armOffset, src.Color, src.TextureCoordinates);
            }

            for (int p = 0; p < armSamples - 1; p++)
            {
                short v0 = (short)(baseVertex + p * 2);
                _dogBatchIndices[idxCount++] = v0;
                _dogBatchIndices[idxCount++] = (short)(v0 + 1);
                _dogBatchIndices[idxCount++] = (short)(v0 + 2);
                _dogBatchIndices[idxCount++] = (short)(v0 + 2);
                _dogBatchIndices[idxCount++] = (short)(v0 + 1);
                _dogBatchIndices[idxCount++] = (short)(v0 + 3);
            }

            topologyHash = unchecked(topologyHash * 31 + armSamples);
        }

        if (vertCount <= 3 || idxCount < 6)
        {
            return;
        }

        GraphicsDevice gd = Main.instance.GraphicsDevice;
        gd.RasterizerState = DogScissorCullNone;
        gd.ScissorRectangle = new Rectangle(0, 0, Main.screenWidth, Main.screenHeight);

        Matrix projection = Matrix.CreateOrthographicOffCenter(0f, Main.screenWidth, Main.screenHeight, 0f, -1f, 1f);
        shader.Shader.Parameters["uWorldViewProjection"].SetValue(projection);
        shader.Apply(null);

        if (_dogVertexBuffer is null || _dogVertexBuffer.IsDisposed || _dogVertexBuffer.GraphicsDevice != gd || _dogVertexBuffer.VertexCount < vertCount)
        {
            DisposeGraphicsBuffer(ref _dogVertexBuffer);
            _dogVertexBuffer = new DynamicVertexBuffer(gd, BatchedPrimitiveVertex.Declaration, Math.Max(4096, vertCount), BufferUsage.WriteOnly);
        }

        bool uploadIndices = false;
        if (_dogIndexBuffer is null || _dogIndexBuffer.IsDisposed || _dogIndexBuffer.GraphicsDevice != gd || _dogIndexBuffer.IndexCount < idxCount)
        {
            DisposeGraphicsBuffer(ref _dogIndexBuffer);
            _dogIndexBuffer = new DynamicIndexBuffer(gd, IndexElementSize.SixteenBits, Math.Max(12288, idxCount), BufferUsage.WriteOnly);
            uploadIndices = true;
        }
        else if (_dogUploadedIndexCount != idxCount || _dogUploadedArmTopologyHash != topologyHash)
        {
            uploadIndices = true;
        }

        _dogVertexBuffer.SetData(_dogBatchVertices, 0, vertCount, SetDataOptions.Discard);
        if (uploadIndices)
        {
            _dogIndexBuffer.SetData(_dogBatchIndices, 0, idxCount, SetDataOptions.Discard);
            _dogUploadedIndexCount = idxCount;
            _dogUploadedArmTopologyHash = topologyHash;
        }

        gd.SetVertexBuffer(_dogVertexBuffer);
        gd.Indices = _dogIndexBuffer;
        gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, vertCount, 0, idxCount / 3);
    }

    private static bool BuildDogArmLocalCache(
        DogArmCache cache,
        List<Vector2> armPoints,
        int pointCount,
        int listVersion,
        float depth,
        Vector2 invDepth,
        float maxWidth,
        int pointsToCreate,
        float skyIntensity)
    {
        int nonZeroCount = 0;
        for (int j = 0; j < pointCount; j++)
        {
            Vector2 pt = armPoints[j];
            Vector2 localScaled = pt * invDepth;
            _dogScaledPts[j] = localScaled;
            if (pt != Vector2.Zero)
            {
                _dogNonZeroIdx[nonZeroCount++] = j;
            }
        }

        if (nonZeroCount <= 2)
        {
            cache.Valid = false;
            cache.VertexCount = 0;
            return false;
        }

        int lastIdx = nonZeroCount - 1;
        float invSteps = 1f / (pointsToCreate - 1);
        float lastIdxF = lastIdx;
        for (int j = 0; j < pointsToCreate; j++)
        {
            float t = j * invSteps * lastIdxF;
            int lo = (int)t;
            int hi = Math.Min(lo + 1, lastIdx);
            Vector2 p0 = _dogScaledPts[_dogNonZeroIdx[lo]];
            Vector2 p1 = _dogScaledPts[_dogNonZeroIdx[hi]];
            _dogResampledPts[j] = Vector2.Lerp(p0, p1, t - lo);
        }

        // Completion ratios along local-space polyline
        float totalLength = 0f;
        _dogCompletion[0] = 0f;
        for (int p = 1; p < pointsToCreate; p++)
        {
            totalLength += Vector2.Distance(_dogResampledPts[p], _dogResampledPts[p - 1]);
            _dogCompletion[p] = totalLength;
        }

        if (totalLength > PrimitiveEpsilon)
        {
            float invLen = 1f / totalLength;
            for (int p = 1; p < pointsToCreate; p++)
            {
                _dogCompletion[p] *= invLen;
            }

            _dogCompletion[pointsToCreate - 1] = 1f;
        }
        else
        {
            for (int p = 1; p < pointsToCreate; p++)
            {
                _dogCompletion[p] = 0f;
            }
        }

        // Tangents + parallel-transport normals (100% translation-invariant)
        Vector2 prevTangent = Vector2.UnitX;
        int lastPos = pointsToCreate - 1;
        for (int p = 0; p < pointsToCreate; p++)
        {
            Vector2 tan;
            if (p <= 0)
            {
                tan = _dogResampledPts[1] - _dogResampledPts[0];
            }
            else if (p >= lastPos)
            {
                tan = _dogResampledPts[lastPos] - _dogResampledPts[lastPos - 1];
            }
            else
            {
                Vector2 fwd = _dogResampledPts[p + 1] - _dogResampledPts[p];
                Vector2 bwd = _dogResampledPts[p] - _dogResampledPts[p - 1];
                tan = fwd + bwd;
                if (tan.LengthSquared() <= PrimitiveEpsilon)
                {
                    tan = fwd.LengthSquared() >= bwd.LengthSquared() ? fwd : bwd;
                }
            }

            if (tan.LengthSquared() <= PrimitiveEpsilon)
            {
                tan = prevTangent.LengthSquared() > PrimitiveEpsilon ? prevTangent : Vector2.UnitX;
            }

            tan = Utils.SafeNormalize(tan, Utils.SafeNormalize(prevTangent, Vector2.UnitX));
            _dogTangents[p] = tan;
            prevTangent = tan;
        }

        Vector2 prevNormal = Vector2.Zero;
        for (int p = 0; p < pointsToCreate; p++)
        {
            Vector2 tan = _dogTangents[p];
            if (tan.LengthSquared() <= PrimitiveEpsilon)
            {
                tan = Utils.SafeNormalize(prevTangent, Vector2.UnitX);
            }

            Vector2 perp = new(-tan.Y, tan.X);
            Vector2 normal;
            if (p > 0 && prevNormal.LengthSquared() > PrimitiveEpsilon)
            {
                Vector2 tPrev = _dogTangents[p - 1];
                float cos = MathHelper.Clamp(Vector2.Dot(tPrev, tan), -1f, 1f);
                float sin = tPrev.X * tan.Y - tPrev.Y * tan.X;
                normal = new Vector2(cos * prevNormal.X - sin * prevNormal.Y, sin * prevNormal.X + cos * prevNormal.Y);
            }
            else
            {
                normal = perp;
            }

            if (normal.LengthSquared() <= PrimitiveEpsilon)
            {
                normal = prevNormal.LengthSquared() > PrimitiveEpsilon ? prevNormal : perp;
            }

            normal = Utils.SafeNormalize(normal, prevNormal.LengthSquared() > PrimitiveEpsilon ? prevNormal : Vector2.UnitY);
            _dogNormals[p] = normal;
            prevNormal = normal;
        }

        int addedVerts = pointsToCreate * 2;
        if (cache.LocalVertices.Length < addedVerts)
        {
            cache.LocalVertices = new BatchedPrimitiveVertex[addedVerts];
        }

        BatchedPrimitiveVertex[] dst = cache.LocalVertices;
        int outIdx = 0;
        for (int p = 0; p < pointsToCreate; p++)
        {
            float ratio = _dogCompletion[p];
            float halfWidth = Math.Max(MathHelper.Lerp(0f, maxWidth, 1f - ratio) * skyIntensity, 0f);
            Vector2 pos = _dogResampledPts[p];
            Vector2 left;
            Vector2 right;
            float effectiveHalfWidth;

            if (halfWidth <= 0f)
            {
                left = pos;
                right = pos;
                effectiveHalfWidth = PrimitiveEpsilon;
            }
            else
            {
                Vector2 normal = _dogNormals[p];
                if (normal.LengthSquared() <= PrimitiveEpsilon)
                {
                    normal = Vector2.UnitY;
                }

                Vector2 offset;
                if (p == 0 || p == lastPos)
                {
                    offset = normal * halfWidth;
                }
                else
                {
                    Vector2 nPrev = _dogNormals[p - 1];
                    if (nPrev.LengthSquared() <= PrimitiveEpsilon)
                    {
                        nPrev = normal;
                    }

                    Vector2 nNext = _dogNormals[p + 1];
                    if (nNext.LengthSquared() <= PrimitiveEpsilon)
                    {
                        nNext = normal;
                    }

                    Vector2 avg = (nPrev + normal + nNext) * (1f / 3f);
                    if (avg.LengthSquared() <= PrimitiveEpsilon)
                    {
                        avg = normal;
                    }

                    offset = Utils.SafeNormalize(avg, normal) * halfWidth;
                }

                left = pos - offset;
                right = pos + offset;
                effectiveHalfWidth = Math.Max(halfWidth, PrimitiveEpsilon);
            }

            float u = MathHelper.Clamp(ratio, 0f, 1f);
            dst[outIdx++] = new BatchedPrimitiveVertex(left, Color.White, new Vector2(u, 0.5f - effectiveHalfWidth * 0.5f), effectiveHalfWidth);
            dst[outIdx++] = new BatchedPrimitiveVertex(right, Color.White, new Vector2(u, 0.5f + effectiveHalfWidth * 0.5f), effectiveHalfWidth);
        }

        cache.PointsRef = armPoints;
        cache.PointsVersion = listVersion;
        cache.PointCount = pointCount;
        cache.Depth = depth;
        cache.MaxWidth = maxWidth;
        cache.PointsToCreate = pointsToCreate;
        cache.SkyIntensity = skyIntensity;
        cache.FirstPoint = armPoints[0];
        cache.MidPoint = armPoints[pointCount >> 1];
        cache.LastPoint = armPoints[pointCount - 1];
        cache.VertexCount = addedVerts;
        cache.Valid = true;
        return true;
    }

    private static Func<List<Vector2>, int>? CreateListVector2VersionGetter()
    {
        FieldInfo? versionField = typeof(List<Vector2>).GetField("_version", BindingFlags.Instance | BindingFlags.NonPublic);
        if (versionField is null || versionField.FieldType != typeof(int))
        {
            return null;
        }

        var dm = new DynamicMethod(
            "ModCompat_GetListVector2Version",
            typeof(int),
            new[] { typeof(List<Vector2>) },
            typeof(List<Vector2>),
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, versionField);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (Func<List<Vector2>, int>)dm.CreateDelegate(typeof(Func<List<Vector2>, int>));
    }

    // ---- C.3: CalamityHunt.Common.Systems.TileEdgeHighlight.CombineTileTargets ------------

    private static void TryInstallTileEdgeHighlightFastPath(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CalamityHunt", out Mod? hunt) || hunt?.Code is null)
            {
                return;
            }

            Type? tileEdgeType = hunt.Code.GetType("CalamityHunt.Common.Systems.TileEdgeHighlight");
            MethodInfo? combine = tileEdgeType?.GetMethod(
                "CombineTileTargets",
                AnyMember,
                null,
                new[] { typeof(On_Main.orig_UpdateAtmosphereTransparencyToSkyColor) },
                null);
            if (tileEdgeType is null || combine is null)
            {
                return;
            }

            Func<object, bool>? activeGetter = CreateInstancePropertyGetter<bool>(tileEdgeType, tileEdgeType.GetProperty("Active", AnyMember));
            Func<object, float>? fadeGetter = CreateInstanceFieldGetter<float>(tileEdgeType, tileEdgeType.GetField("_fade", AnyMember));
            if (activeGetter is null || fadeGetter is null)
            {
                return;
            }

            _tileEdgeActiveGetter = activeGetter;
            _tileEdgeFadeGetter = fadeGetter;
            hooks.Add(new Hook(combine, (TileEdgeCombineHook)OnCalamityHuntCombineTileTargets, order));
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: CalamityHunt.TileEdgeHighlight idle RT skip enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityHunt.TileEdgeHighlight ({ex.Message}).");
        }
    }

    private static void OnCalamityHuntCombineTileTargets(
        TileEdgeCombineOrig origHook,
        object self,
        On_Main.orig_UpdateAtmosphereTransparencyToSkyColor origVanilla)
    {
        if (_tileEdgeActiveGetter is not null &&
            _tileEdgeFadeGetter is not null &&
            !_tileEdgeActiveGetter(self) &&
            _tileEdgeFadeGetter(self) <= 0.01f)
        {
            origVanilla();
            return;
        }

        origHook(self, origVanilla);
    }

    // ---- C.4: Daybreak.Common.Features.Rendering.ItemPreRenderer.PopulateTargets ----------

    private static void TryInstallDaybreakItemPreRendererFastPath(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("Daybreak", out Mod? daybreak) || daybreak?.Code is null)
            {
                return;
            }

            Type? preRenderer = daybreak.Code.GetType("Daybreak.Common.Features.Rendering.ItemPreRenderer");
            MethodInfo? populate = preRenderer?.GetMethod("PopulateTargets", AnyMember, null, Type.EmptyTypes, null);
            FieldInfo? renderTargetsField = preRenderer?.GetField("render_targets", AnyMember);
            if (populate is null || !populate.IsStatic || renderTargetsField is null ||
                renderTargetsField.GetValue(null) is not IDictionary renderTargets)
            {
                return;
            }

            _daybreakRenderTargets = renderTargets;
            _daybreakInitialPopulated = false;
            _daybreakCachedTargetCount = -1;
            _daybreakSkippedFrames = 0;

            hooks.Add(new Hook(populate, (VoidHook)OnDaybreakPopulateTargets, order));
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: Daybreak.ItemPreRenderer visibility-gated RT refresh enabled (targets={renderTargets.Count}).");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped Daybreak.ItemPreRenderer ({ex.Message}).");
        }
    }

    private static void RebuildDaybreakItemMask(IDictionary targets)
    {
        int count = ItemLoader.ItemCount;
        if (_daybreakItemMask.Length != count)
        {
            _daybreakItemMask = new bool[count];
        }
        else
        {
            Array.Clear(_daybreakItemMask, 0, count);
        }

        var flatTargets = new List<RenderTarget2D>(targets.Count);
        foreach (DictionaryEntry entry in targets)
        {
            if (entry.Key is int itemType && (uint)itemType < (uint)count)
            {
                _daybreakItemMask[itemType] = true;
            }

            if (entry.Value is RenderTarget2D rt)
            {
                flatTargets.Add(rt);
            }
        }

        _daybreakTargetArray = flatTargets.ToArray();
        _daybreakCachedTargetCount = targets.Count;
        _daybreakInitialPopulated = false;
    }

    private static bool AnyDaybreakTargetLost()
    {
        RenderTarget2D[] targets = _daybreakTargetArray;
        for (int i = 0; i < targets.Length; i++)
        {
            RenderTarget2D rt = targets[i];
            if (rt.IsDisposed || rt.IsContentLost)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ItemMatchesDaybreakMask(Item? item)
    {
        bool[] mask = _daybreakItemMask;
        return item is not null && !item.IsAir && (uint)item.type < (uint)mask.Length && mask[item.type];
    }

    private static bool ArrayHasPreRenderedItem(Item[]? items, int maxIndex)
    {
        if (items is null)
        {
            return false;
        }

        int limit = Math.Min(items.Length, maxIndex);
        bool[] mask = _daybreakItemMask;
        int maskLen = mask.Length;
        for (int i = 0; i < limit; i++)
        {
            Item? item = items[i];
            if (item is not null && !item.IsAir && (uint)item.type < (uint)maskLen && mask[item.type])
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPreRenderedItemVisible()
    {
        bool[] mask = _daybreakItemMask;
        int maskLen = mask.Length;
        if (maskLen == 0)
        {
            return false;
        }

        Player? player = Main.LocalPlayer;
        if (player is not null)
        {
            Item? held = player.HeldItem;
            if (held is not null && !held.IsAir && (uint)held.type < (uint)maskLen && mask[held.type])
            {
                return true;
            }

            if (ArrayHasPreRenderedItem(player.inventory, Main.playerInventory ? 58 : 10))
            {
                return true;
            }

            if (Main.mouseItem is not null && !Main.mouseItem.IsAir &&
                (uint)Main.mouseItem.type < (uint)maskLen && mask[Main.mouseItem.type])
            {
                return true;
            }

            if (Main.playerInventory)
            {
                if (ItemMatchesDaybreakMask(player.trashItem) ||
                    ItemMatchesDaybreakMask(Main.guideItem) ||
                    ItemMatchesDaybreakMask(Main.reforgeItem) ||
                    ArrayHasPreRenderedItem(player.armor, player.armor.Length) ||
                    ArrayHasPreRenderedItem(player.dye, player.dye.Length) ||
                    ArrayHasPreRenderedItem(player.miscEquips, player.miscEquips.Length) ||
                    ArrayHasPreRenderedItem(player.miscDyes, player.miscDyes.Length) ||
                    ArrayHasPreRenderedItem(player.bank.item, player.bank.item.Length) ||
                    ArrayHasPreRenderedItem(player.bank2.item, player.bank2.item.Length) ||
                    ArrayHasPreRenderedItem(player.bank3.item, player.bank3.item.Length) ||
                    ArrayHasPreRenderedItem(player.bank4.item, player.bank4.item.Length))
                {
                    return true;
                }

                if (player.chest >= 0 && player.chest < Main.chest.Length)
                {
                    Chest? chest = Main.chest[player.chest];
                    if (chest is not null && ArrayHasPreRenderedItem(chest.item, chest.item.Length))
                    {
                        return true;
                    }
                }
            }
        }

        Item[] worldItems = Main.item;
        if (worldItems is not null)
        {
            int itemLimit = Math.Min(Main.maxItems, worldItems.Length);
            for (int i = 0; i < itemLimit; i++)
            {
                Item item = worldItems[i];
                if (item is not null && item.active && (uint)item.type < (uint)maskLen && mask[item.type])
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void OnDaybreakPopulateTargets(VoidOrig orig)
    {
        IDictionary? targets = _daybreakRenderTargets;
        if (targets is null || targets.Count == 0)
        {
            return;
        }

        if (targets.Count != _daybreakCachedTargetCount)
        {
            RebuildDaybreakItemMask(targets);
        }

        if (!_daybreakInitialPopulated || AnyDaybreakTargetLost())
        {
            orig();
            _daybreakInitialPopulated = true;
            _daybreakSkippedFrames = 0;
            return;
        }

        if (Main.InGameUI?.CurrentState is not null ||
            Main.inFancyUI ||
            Main.npcShop > 0 ||
            HasPreRenderedItemVisible())
        {
            orig();
            _daybreakSkippedFrames = 0;
            return;
        }

        if (++_daybreakSkippedFrames >= 30)
        {
            _daybreakSkippedFrames = 0;
            orig();
        }
    }

    // ---- C.8: NoxusBoss.GenesisGrassTargetManager.RenderToGrassTargetWrapper -------------

    private static void TryInstallGenesisGrassTargetFastPath(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("NoxusBoss", out Mod? noxus) || noxus?.Code is null)
            {
                return;
            }

            if (!noxus.TryFind<ModTile>("GenesisGrass", out ModTile? grassTile) || grassTile is null)
            {
                return;
            }

            Type? mgrType = noxus.Code.GetType("NoxusBoss.Content.Tiles.GenesisComponents.GenesisGrassTargetManager");
            MethodInfo? renderWrapper = mgrType?.GetMethod("RenderToGrassTargetWrapper", AnyMember, null, Type.EmptyTypes, null);
            Func<object?>? targetGetter = CreateStaticPropertyGetter<object?>(mgrType?.GetProperty("GrassTarget", AnyMember));
            Func<object, RenderTarget2D?>? rtGetter = EnsureLuminanceManagedTargetGetter();
            if (renderWrapper is null || !renderWrapper.IsStatic || targetGetter is null || rtGetter is null)
            {
                return;
            }

            _genesisGrassTileType = grassTile.Type;
            _genesisGrassTargetGetter = targetGetter;
            _genesisManagedTargetGetter = rtGetter;
            _genesisGrassHadTiles = true;

            hooks.Add(new Hook(renderWrapper, (VoidHook)OnNoxusRenderGenesisGrassTarget, order));
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: NoxusBoss.GenesisGrassTargetManager 8x-MSAA idle flush skip enabled (tileType={_genesisGrassTileType}).");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped NoxusBoss.GenesisGrassTargetManager ({ex.Message}).");
        }
    }

    private static void OnNoxusRenderGenesisGrassTarget(VoidOrig orig)
    {
        if (Main.gameMenu)
        {
            return;
        }

        bool hasGrass = _genesisGrassTileType >= 0 && Main.SceneMetrics.GetTileCount((ushort)_genesisGrassTileType) > 0;
        object? managed = _genesisGrassTargetGetter?.Invoke();
        RenderTarget2D? rt = managed is not null ? _genesisManagedTargetGetter?.Invoke(managed) : null;
        if (rt is null || rt.IsDisposed || rt.IsContentLost || !ReferenceEquals(rt, _lastGenesisGrassRt))
        {
            _genesisGrassHadTiles = hasGrass;
            orig();
            _lastGenesisGrassRt = managed is not null ? _genesisManagedTargetGetter?.Invoke(managed) : null;
            return;
        }

        if (hasGrass)
        {
            _genesisGrassHadTiles = true;
            orig();
            return;
        }

        if (_genesisGrassHadTiles)
        {
            _genesisGrassHadTiles = false;
            orig();
        }
    }

    // ---- C.9: CalamityMod.Systems.Graphic.LiquidSystem.ModLavaStyleSystem.UpdateRT --------

    private static void TryInstallModLavaStyleFastPath(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("CalamityMod", out Mod? calamity) || calamity?.Code is null)
            {
                return;
            }

            Type? lavaType = calamity.Code.GetType("CalamityMod.Systems.Graphic.LiquidSystem.ModLavaStyleSystem");
            MethodInfo? updateRt = lavaType?.GetMethod("UpdateRT", AnyMember, null, new[] { typeof(GameTime) }, null);
            if (lavaType is null || updateRt is null || !updateRt.IsStatic)
            {
                return;
            }

            Func<bool>? getInit = CreateStaticPropertyGetter<bool>(lavaType.GetProperty("Initialized", AnyMember));
            Func<bool>? getReady = CreateStaticPropertyGetter<bool>(lavaType.GetProperty("TextureArrayReady", AnyMember));
            Func<float[]?>? getAlpha = CreateStaticFieldGetter<float[]?>(lavaType.GetField("LavaAlpha", AnyMember));
            Func<Asset<Texture2D>[]?>? getTextures = CreateStaticFieldGetter<Asset<Texture2D>[]?>(lavaType.GetField("Textures", AnyMember));
            Func<Asset<Texture2D>[]?>? getBlockTextures = CreateStaticFieldGetter<Asset<Texture2D>[]?>(lavaType.GetField("BlockTextures", AnyMember));
            Func<Asset<Texture2D>[]?>? getSlopeTextures = CreateStaticFieldGetter<Asset<Texture2D>[]?>(lavaType.GetField("SlopeTextures", AnyMember));
            Func<Asset<Texture2D>[]?>? getWaterfallTextures = CreateStaticFieldGetter<Asset<Texture2D>[]?>(lavaType.GetField("WaterfallTextures", AnyMember));
            Func<RenderTarget2D?>? getRt = CreateStaticPropertyGetter<RenderTarget2D?>(lavaType.GetProperty("LavaRT", AnyMember));
            Func<RenderTarget2D?>? getBlockRt = CreateStaticPropertyGetter<RenderTarget2D?>(lavaType.GetProperty("LavaBlockRT", AnyMember));
            Func<RenderTarget2D?>? getSlopeRt = CreateStaticPropertyGetter<RenderTarget2D?>(lavaType.GetProperty("LavaSlopeRT", AnyMember));
            Func<RenderTarget2D?>? getWaterfallRt = CreateStaticPropertyGetter<RenderTarget2D?>(lavaType.GetProperty("LavaWaterfallRT", AnyMember));

            if (getInit is null || getReady is null || getAlpha is null ||
                getTextures is null || getBlockTextures is null || getSlopeTextures is null || getWaterfallTextures is null ||
                getRt is null || getBlockRt is null || getSlopeRt is null || getWaterfallRt is null)
            {
                return;
            }

            _lavaGetInitialized = getInit;
            _lavaGetTextureArrayReady = getReady;
            _lavaGetAlpha = getAlpha;
            _lavaGetTextures = getTextures;
            _lavaGetBlockTextures = getBlockTextures;
            _lavaGetSlopeTextures = getSlopeTextures;
            _lavaGetWaterfallTextures = getWaterfallTextures;
            _lavaGetRt = getRt;
            _lavaGetBlockRt = getBlockRt;
            _lavaGetSlopeRt = getSlopeRt;
            _lavaGetWaterfallRt = getWaterfallRt;
            _lavaRtSnapshotValid = false;

            hooks.Add(new Hook(updateRt, (GameTimeHook)OnCalamityLavaUpdateRt, order));
            Console.WriteLine("[MobilePerfSuite] ModCompatPerf: CalamityMod.ModLavaStyleSystem.UpdateRT idle skip enabled (4 RTs).");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped CalamityMod.ModLavaStyleSystem ({ex.Message}).");
        }
    }

    private static bool IsValidTarget(RenderTarget2D? rt, RenderTarget2D? expected) =>
        rt is not null && ReferenceEquals(rt, expected) && !rt.IsDisposed && !rt.IsContentLost;

    private static bool AssetMatches(Asset<Texture2D>[]? assets, int index, Texture2D?[] expected) =>
        assets is not null &&
        (uint)index < (uint)assets.Length &&
        assets[index] is { IsLoaded: true } asset &&
        ReferenceEquals(asset.Value, expected[index]);

    private static bool MatchesLavaInputs(
        float[]? current,
        Asset<Texture2D>[]? textures,
        Asset<Texture2D>[]? blockTextures,
        Asset<Texture2D>[]? slopeTextures,
        Asset<Texture2D>[]? waterfallTextures)
    {
        if (current is null || current.Length != _lastLavaAlpha.Length)
        {
            return false;
        }

        for (int i = 0; i < current.Length; i++)
        {
            if (current[i] != _lastLavaAlpha[i])
            {
                return false;
            }

            if (current[i] > 0f &&
                (!AssetMatches(textures, i, _lastLavaTex) ||
                 !AssetMatches(blockTextures, i, _lastLavaBlockTex) ||
                 !AssetMatches(slopeTextures, i, _lastLavaSlopeTex) ||
                 !AssetMatches(waterfallTextures, i, _lastLavaWaterfallTex)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool CaptureActiveAssetValues(float[] alpha, Asset<Texture2D>[]? assets, ref Texture2D?[] snapshot)
    {
        if (assets is null || assets.Length < alpha.Length)
        {
            return false;
        }

        if (snapshot.Length != alpha.Length)
        {
            snapshot = new Texture2D?[alpha.Length];
        }

        for (int i = 0; i < alpha.Length; i++)
        {
            if (alpha[i] <= 0f)
            {
                snapshot[i] = null;
                continue;
            }

            Asset<Texture2D>? asset = assets[i];
            if (asset is null || !asset.IsLoaded || asset.Value is null)
            {
                return false;
            }

            snapshot[i] = asset.Value;
        }

        return true;
    }

    private static void OnCalamityLavaUpdateRt(GameTimeOrig orig, GameTime time)
    {
        if (Main.gameMenu ||
            _lavaGetInitialized?.Invoke() != true ||
            _lavaGetTextureArrayReady?.Invoke() != true)
        {
            return;
        }

        float[]? alpha = _lavaGetAlpha?.Invoke();
        Asset<Texture2D>[]? textures = _lavaGetTextures?.Invoke();
        Asset<Texture2D>[]? blockTextures = _lavaGetBlockTextures?.Invoke();
        Asset<Texture2D>[]? slopeTextures = _lavaGetSlopeTextures?.Invoke();
        Asset<Texture2D>[]? waterfallTextures = _lavaGetWaterfallTextures?.Invoke();
        RenderTarget2D? rt = _lavaGetRt?.Invoke();
        RenderTarget2D? blockRt = _lavaGetBlockRt?.Invoke();
        RenderTarget2D? slopeRt = _lavaGetSlopeRt?.Invoke();
        RenderTarget2D? waterfallRt = _lavaGetWaterfallRt?.Invoke();

        if (_lavaRtSnapshotValid &&
            MatchesLavaInputs(alpha, textures, blockTextures, slopeTextures, waterfallTextures) &&
            IsValidTarget(rt, _lastLavaRt) &&
            IsValidTarget(blockRt, _lastLavaBlockRt) &&
            IsValidTarget(slopeRt, _lastLavaSlopeRt) &&
            IsValidTarget(waterfallRt, _lastLavaWaterfallRt))
        {
            return;
        }

        orig(time);

        alpha = _lavaGetAlpha?.Invoke();
        textures = _lavaGetTextures?.Invoke();
        blockTextures = _lavaGetBlockTextures?.Invoke();
        slopeTextures = _lavaGetSlopeTextures?.Invoke();
        waterfallTextures = _lavaGetWaterfallTextures?.Invoke();
        rt = _lavaGetRt?.Invoke();
        blockRt = _lavaGetBlockRt?.Invoke();
        slopeRt = _lavaGetSlopeRt?.Invoke();
        waterfallRt = _lavaGetWaterfallRt?.Invoke();

        if (alpha is not null &&
            rt is not null && !rt.IsDisposed &&
            blockRt is not null && !blockRt.IsDisposed &&
            slopeRt is not null && !slopeRt.IsDisposed &&
            waterfallRt is not null && !waterfallRt.IsDisposed &&
            CaptureActiveAssetValues(alpha, textures, ref _lastLavaTex) &&
            CaptureActiveAssetValues(alpha, blockTextures, ref _lastLavaBlockTex) &&
            CaptureActiveAssetValues(alpha, slopeTextures, ref _lastLavaSlopeTex) &&
            CaptureActiveAssetValues(alpha, waterfallTextures, ref _lastLavaWaterfallTex))
        {
            if (_lastLavaAlpha.Length != alpha.Length)
            {
                _lastLavaAlpha = new float[alpha.Length];
            }

            Array.Copy(alpha, _lastLavaAlpha, alpha.Length);
            _lastLavaRt = rt;
            _lastLavaBlockRt = blockRt;
            _lastLavaSlopeRt = slopeRt;
            _lastLavaWaterfallRt = waterfallRt;
            _lavaRtSnapshotValid = true;
        }
        else
        {
            _lavaRtSnapshotValid = false;
        }
    }

    // ---- C.10: NoxusBoss.Core.Graphics.SpecificEffectManagers.TileTargetManagers -----------

    private static void TryInstallNoxusTileTargetManagersFastPath(List<IDisposable> hooks, DetourConfig order)
    {
        try
        {
            if (!ModLoader.TryGetMod("NoxusBoss", out Mod? noxus) || noxus?.Code is null)
            {
                return;
            }

            if (!ModLoader.TryGetMod("Luminance", out Mod? luminance) || luminance?.Code is null)
            {
                return;
            }

            Type? mgrType = noxus.Code.GetType("NoxusBoss.Core.Graphics.SpecificEffectManagers.TileTargetManagers");
            MethodInfo? recordTiles = mgrType?.GetMethod("RecordTiles", AnyMember, null, Type.EmptyTypes, null);
            MethodInfo? recordLiquids = mgrType?.GetMethod("RecordLiquids", AnyMember, null, Type.EmptyTypes, null);
            if (mgrType is null)
            {
                return;
            }

            Type? keepWorldGen = noxus.Code.GetType("NoxusBoss.Core.World.WorldGeneration.PermafrostKeepWorldGen");
            Func<Rectangle>? keepAreaGetter = CreateStaticPropertyGetter<Rectangle>(keepWorldGen?.GetProperty("KeepArea", AnyMember));
            if (keepAreaGetter is null)
            {
                return;
            }

            _getPermafrostKeepArea = keepAreaGetter;

            // Bind Luminance TryGetFilter + Opacity once so both RecordTiles and RecordLiquids track filter fade-outs without exceptions.
            Type? shaderMgrType = luminance.Code.GetType("Luminance.Core.Graphics.ShaderManager");
            Type? filterType = luminance.Code.GetType("Luminance.Core.Graphics.ManagedScreenFilter");
            Func<string, object?>? tryGetFilter = shaderMgrType is not null && filterType is not null
                ? CreateLuminanceTryGetFilter(shaderMgrType, filterType)
                : null;
            Func<object, float>? opacityGetter = filterType is not null
                ? CreateInstancePropertyGetter<float>(filterType, filterType.GetProperty("Opacity", AnyMember))
                : null;
            if (tryGetFilter is null || opacityGetter is null)
            {
                return;
            }

            _luminanceTryGetFilter = tryGetFilter;
            _luminanceFilterOpacityGetter = opacityGetter;

            // RecordTiles readers
            Type? distortionType = noxus.Code.GetType("NoxusBoss.Core.Graphics.SpecificEffectManagers.TileDistortionSystem");
            Type? genesisVisualsType = noxus.Code.GetType("NoxusBoss.Core.Graphics.GenesisEffects.GenesisVisualsSystem");
            Type? growingGenesisType = noxus.Code.GetType("NoxusBoss.Content.Tiles.GenesisComponents.Seedling.GrowingGenesisRenderSystem");
            Func<bool>? distortionGetter = CreateStaticPropertyGetter<bool>(distortionType?.GetProperty("EffectInUse", AnyMember));
            Func<bool>? genesisActiveGetter = CreateStaticPropertyGetter<bool>(genesisVisualsType?.GetProperty("EffectActive", AnyMember));
            FieldInfo? genesisPointsField = growingGenesisType?.GetField("genesisPoints", AnyMember);
            ICollection? genesisPoints = genesisPointsField?.GetValue(null) as ICollection;

            if (recordTiles is not null && !recordTiles.IsStatic &&
                distortionGetter is not null && genesisActiveGetter is not null && genesisPoints is not null)
            {
                _getTileDistortionInUse = distortionGetter;
                _getGenesisVisualsActive = genesisActiveGetter;
                _growingGenesisPoints = genesisPoints;
                hooks.Add(new Hook(recordTiles, (InstanceVoidHook)OnNoxusRecordTiles, order));
                Console.WriteLine("[MobilePerfSuite] ModCompatPerf: NoxusBoss.TileTargetManagers.RecordTiles reader-gated skip enabled.");
            }

            // RecordLiquids readers
            if (recordLiquids is not null && !recordLiquids.IsStatic &&
                noxus.TryFind<ModWaterStyle>("EternalGardenWater", out ModWaterStyle? gardenWater) && gardenWater is not null)
            {
                _eternalGardenWaterSlot = gardenWater.Slot;
                hooks.Add(new Hook(recordLiquids, (InstanceVoidHook)OnNoxusRecordLiquids, order));
                Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: NoxusBoss.TileTargetManagers.RecordLiquids reader-gated skip enabled (waterSlot={_eternalGardenWaterSlot}).");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSuite] ModCompatPerf: skipped NoxusBoss.TileTargetManagers ({ex.Message}).");
        }
    }

    private static Func<string, object?>? CreateLuminanceTryGetFilter(Type shaderMgrType, Type filterType)
    {
        MethodInfo? tryGet = shaderMgrType.GetMethod(
            "TryGetFilter",
            AnyMember,
            null,
            new[] { typeof(string), filterType.MakeByRefType() },
            null);
        if (tryGet is null || !tryGet.IsStatic || tryGet.ReturnType != typeof(bool))
        {
            return null;
        }

        var dm = new DynamicMethod(
            "ModCompat_LuminanceTryGetFilter",
            typeof(object),
            new[] { typeof(string) },
            shaderMgrType,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        LocalBuilder local = il.DeclareLocal(filterType);
        Label miss = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, local);
        il.Emit(OpCodes.Call, tryGet);
        il.Emit(OpCodes.Brfalse_S, miss);
        il.Emit(OpCodes.Ldloc, local);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(miss);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
        return (Func<string, object?>)dm.CreateDelegate(typeof(Func<string, object?>));
    }

    private static bool IsLuminanceFilterOpaque(ref object? cachedFilter, string filterName)
    {
        object? filter = cachedFilter;
        if (filter is null && _luminanceTryGetFilter is not null)
        {
            filter = _luminanceTryGetFilter(filterName);
            cachedFilter = filter;
        }

        return filter is not null &&
            _luminanceFilterOpacityGetter is not null &&
            _luminanceFilterOpacityGetter(filter) > 0f;
    }

    private static bool IsPermafrostKeepOnScreen()
    {
        if (_getPermafrostKeepArea is null)
        {
            return false;
        }

        Rectangle keepArea = _getPermafrostKeepArea();
        if (keepArea.Width <= 0 || keepArea.Height <= 0)
        {
            return false;
        }

        Rectangle screenTiles = new(
            (int)(Main.screenPosition.X / 16f) - 15,
            (int)(Main.screenPosition.Y / 16f) - 15,
            (int)(Main.screenWidth / 16f) + 30,
            (int)(Main.screenHeight / 16f) + 30);
        return keepArea.Intersects(screenTiles);
    }

    private static void OnNoxusRecordTiles(InstanceVoidOrig orig, object self)
    {
        if (Main.gameMenu)
        {
            return;
        }

        bool needed = (IsPermafrostKeepOnScreen() && Lighting.NotRetro) ||
            (_getTileDistortionInUse?.Invoke() == true) ||
            (_getGenesisVisualsActive?.Invoke() == true) ||
            (_growingGenesisPoints is not null && _growingGenesisPoints.Count > 0) ||
            IsLuminanceFilterOpaque(ref _tileDistortionFilter, "NoxusBoss.TileDistortionShader") ||
            IsLuminanceFilterOpaque(ref _genesisWaveFilter, "NoxusBoss.GenesisWaveMotionBlurShader") ||
            IsLuminanceFilterOpaque(ref _genesisOverlayFilter, "NoxusBoss.GenesisOverlayShader");
        if (!needed)
        {
            return;
        }

        orig(self);
    }

    private static void OnNoxusRecordLiquids(InstanceVoidOrig orig, object self)
    {
        if (Main.gameMenu)
        {
            return;
        }

        bool needed = (IsPermafrostKeepOnScreen() && Lighting.NotRetro) ||
            (_eternalGardenWaterSlot >= 0 && Main.waterStyle == _eternalGardenWaterSlot) ||
            IsLuminanceFilterOpaque(ref _cosmicWaterFilter, "NoxusBoss.CosmicWaterShader");
        if (!needed)
        {
            return;
        }

        orig(self);
    }
}
