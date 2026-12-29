using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent.Liquid;
using Terraria.Graphics.Light;
using Terraria.Map;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Opt-in P/Invoke bridge to ARM64 NEON rendering, lighting, viewport-scan, minimap, and
/// vertex-replay kernels compiled into <c>libmain.so</c> (<c>tml-perf-core</c> Rust crate).
/// Disabled by default because .NET TieredPGO <c>AdvSimd.Arm64</c> + single-pass C# paths
/// outperformed the cross-FFI kernels on Snapdragon 8 Gen 2 / Turnip benchmarks; opt in via
/// <c>TML_ENABLE_RUST_RENDER_KERNELS=1</c> for A/B testing.
/// </summary>
internal static unsafe class NativeRenderKernels
{
    private const uint MinAbiVersion = 1;
    private const uint V2AbiVersion = 2;
    private const uint V3AbiVersion = 3;
    private const uint V4AbiVersion = 4;

    internal const uint ViewportFlagHasTiles = 1u << 0;
    internal const uint ViewportFlagHasWalls = 1u << 1;
    internal const uint ViewportFlagHasNormalLiquid = 1u << 2;
    internal const uint ViewportFlagHasShimmerLiquid = 1u << 3;
    internal const uint ViewportScanError = uint.MaxValue;

    internal const uint TileLightFlagDrawInvisWalls = 1u << 0;
    internal const uint TileLightFlagHasGlobalWallLight = 1u << 1;
    internal const uint TileLightFlagWallLightZero = 1u << 2;

    internal const uint SceneScanFlagOreFinder = 1u << 0;
    internal const uint SceneScanFlagGlobalNearby = 1u << 1;

    internal const uint SceneStatusCampfire = 1u << 0;
    internal const uint SceneStatusCatBast = 1u << 1;
    internal const uint SceneStatusHeartLantern = 1u << 2;
    internal const uint SceneStatusStarInBottle = 1u << 3;

    internal const ushort LiquidCellIsSolid = 1 << 0;
    internal const ushort LiquidCellIsHalfBrick = 1 << 1;
    internal const ushort LiquidCellHasLiquid = 1 << 2;
    internal const ushort LiquidCellHasVisibleLiquid = 1 << 3;
    internal const ushort LiquidCellHasWall = 1 << 4;
    internal const ushort LiquidCellHasEdgeData = 1 << 9;

    internal const uint LiquidFinishFlagEdgeActive = 1u << 0;
    internal const uint LiquidFinishFlagCollectLava = 1u << 1;

    internal const uint BlackScanFlagShowInvisible = 1u << 0;
    internal const uint BlackScanFlagEdgeActive = 1u << 1;
    internal const uint BlackScanFlagHasLiquidRenderer = 1u << 2;
    internal const uint BlackScanFlagDrawToScreen = 1u << 3;

    internal const int LiquidDrawCacheStrideBytes = 36;
    internal const int LiquidDrawCacheOffIsVisible = 24;
    internal const int LiquidDrawCacheOffIsSurfaceLiquid = 33;

    [StructLayout(LayoutKind.Sequential)]
    internal struct VertexTranslateRange
    {
        public int Start;
        public int End;
        public float Dx;
        public float Dy;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TileLightScanParams
    {
        public ulong* TileStates;
        public ushort* TileTypes;
        public ushort* WallTypes;
        public byte* Liquids;
        public byte* BrightInvis;
        public byte* TileBlockLight;
        public byte* TileLighted;
        public byte* TileNoSunLight;
        public byte* AllowLightInWater;
        public byte* WallEmissive;
        public float* OutColors;
        public byte* OutMask;
        public int TileBlockLightLen;
        public int TileLightedLen;
        public int TileNoSunLightLen;
        public int AllowLightInWaterLen;
        public int WallEmissiveLen;
        public int WorldWidth;
        public int WorldHeight;
        public int TileStrideY;
        public int AreaX;
        public int AreaY;
        public int StartX;
        public int EndX;
        public int AreaTop;
        public int AreaBottom;
        public int MapHeight;
        public int WorldSurface;
        public int UnderworldLayer;
        public float SunR;
        public float SunG;
        public float SunB;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BlackRunScanParams
    {
        public float* LightColors;
        public ulong* TileStates;
        public ushort* TileTypes;
        public ushort* WallTypes;
        public byte* Liquids;
        public byte* BrightInvis;
        public byte* TileBlockLight;
        public byte* WallTransparent;
        public byte* TileSolid;
        public byte* TileSolidTop;
        public byte* LiquidDrawCache;
        public int TileBlockLightLen;
        public int WallTransparentLen;
        public int TileSolidLen;
        public int TileSolidTopLen;
        public int LiquidDrawCacheLen;
        public int LightAreaX;
        public int LightAreaY;
        public int LightAreaW;
        public int LightAreaH;
        public int LightMapHeight;
        public float GlobalBrightness;
        public int TileStrideY;
        public int XStart;
        public int XEnd;
        public int YStart;
        public int YEnd;
        public double WorldSurface;
        public int UnderworldLayer;
        public float BaseThreshold;
        public uint Flags;
        public int LiquidAreaX;
        public int LiquidAreaY;
        public int LiquidAreaH;
        public int LiquidDrawCacheStride;
        public int LiquidDrawCacheOffVisible;
        public int LiquidDrawCacheOffSurface;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WallCandidateScanParams
    {
        public ulong* TileStates;
        public ushort* TileTypes;
        public ushort* WallTypes;
        public byte* BrightInvis;
        public byte* TileSolid;
        public byte* TileSolidTop;
        public byte* TileLargeFrames;
        public byte* DrawsWalls;
        public int TileSolidLen;
        public int TileSolidTopLen;
        public int TileLargeFramesLen;
        public int DrawsWallsLen;
        public int WorldWidth;
        public int TileStrideY;
        public int XStart;
        public int XEnd;
        public int YStart;
        public int YEnd;
        public int ShowInvisible;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LiquidBehindScanParams
    {
        public ulong* TileStates;
        public ushort* TileTypes;
        public byte* TileSolidTop;
        public byte* BlocksWater;
        public int TileSolidTopLen;
        public int BlocksWaterLen;
        public int TileStrideY;
        public int XStart;
        public int XEnd;
        public int YStart;
        public int YEnd;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PrepareAreaParams
    {
        public ulong* TileStates;
        public ushort* TileTypes;
        public ushort* WallTypes;
        public int TileStrideY;
        public int StartX;
        public int EndX;
        public int StartY;
        public int EndY;
        public int MaxTileType;
        public int MaxWallType;
        public ulong* OutTileSeenBits;
        public ulong* OutWallSeenBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SceneMetricsScanParams
    {
        public ulong* TileStates;
        public ushort* TileTypes;
        public byte* Liquids;
        public byte* IsDesertSand;
        public short* OrePriority;
        public byte* BiomeNearbyMask;
        public byte* VisualInterestMask;
        public int* OutTileCounts;
        public int* OutLiquidCounts;
        public double OceanLevelF64;
        public int TileStrideY;
        public int MaxTilesX;
        public int BeachDistance;
        public int IsDesertSandLen;
        public int OrePriorityLen;
        public int BiomeNearbyMaskLen;
        public int VisualInterestMaskLen;
        public int OutTileCountsLen;
        public int OutLiquidCountsLen;
        public int BiomeX0;
        public int BiomeX1;
        public int BiomeY0;
        public int BiomeY1;
        public int VisualX0;
        public int VisualX1;
        public int VisualY0;
        public int VisualY1;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SceneMetricsScanResult
    {
        public int WaterCandleCount;
        public int PeaceCandleCount;
        public int ShadowCandleCount;
        public uint StatusFlags;
        public int BannerCount;
        public int OreCount;
        public int BiomeNearbyCount;
        public int VisualEventCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LiquidWorkCell
    {
        public float LiquidLevel;
        public float VisibleLiquidLevel;
        public float Opacity;
        public float LeftWall;
        public float RightWall;
        public float BottomWall;
        public float TopWall;
        public float VisLeftWall;
        public float VisRightWall;
        public float VisBottomWall;
        public float VisTopWall;
        public int FrameOffX;
        public int FrameOffY;
        public int EdgeSrcX;
        public int EdgeSrcY;
        public int EdgeSrcW;
        public int EdgeSrcH;
        public float EdgeOffX;
        public float EdgeOffY;
        public ushort Flags;
        public byte LiqType;
        public byte VisType;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LiquidPass1Params
    {
        public ulong* TileStates;
        public ushort* TileTypes;
        public ushort* WallTypes;
        public byte* Liquids;
        public byte* TileSolid;
        public byte* TileSolidTop;
        public byte* TilePlatforms;
        public LiquidWorkCell* OutCells;
        public int TileSolidLen;
        public int TileSolidTopLen;
        public int TilePlatformsLen;
        public int WorldWidth;
        public int WorldHeight;
        public int TileStrideY;
        public int RectX;
        public int RectY;
        public int RectW;
        public int RectH;
        public int EdgeRendererActive;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LiquidFinishParams
    {
        public LiquidWorkCell* Cells;
        public void* OutDrawCache;
        public uint* OutWaveMask;
        public byte* OutCacheBase;
        public int* WaterfallLengths;
        public byte* WaveMaskStrength;
        public byte* ViscosityMask;
        public double WorldSurface;
        public int RectX;
        public int RectY;
        public int RectW;
        public int RectH;
        public int WaterfallLengthsLen;
        public int WaveMaskLen;
        public int CacheStrideBytes;
        public int CacheOffHasVis;
        public int CacheOffVisLevel;
        public uint Flags;
    }

    internal struct TileDataPointers
    {
        public ulong* TileStates;
        public ushort* TileTypes;
        public ushort* WallTypes;
        public byte* Liquids;
        public byte* BrightInvis;
    }

    private static Func<uint>? _getTileDataLength;
    private static Func<nint>? _getTileStatesPtr;
    private static Func<nint>? _getTileTypesPtr;
    private static Func<nint>? _getWallTypesPtr;
    private static Func<nint>? _getLiquidsPtr;
    private static Func<nint>? _getBrightInvisPtr;

    private static readonly uint ProbedVersion = ProbeVersion();
    internal static readonly bool IsAvailable = ProbedVersion >= MinAbiVersion;
    internal static readonly bool IsV2Available = ProbedVersion >= V2AbiVersion;
    internal static readonly bool IsV3Available = ProbedVersion >= V3AbiVersion;
    internal static readonly bool IsV4Available = ProbedVersion >= V4AbiVersion;
    internal static readonly bool IsTileDataAvailable = IsV2Available && InitTileDataAccessors();
    internal static readonly bool IsTileDataV3Available = IsV3Available && IsTileDataAvailable;
    internal static int LiquidCacheStrideBytes { get; private set; }
    internal static int LiquidCacheOffHasVis { get; private set; }
    internal static int LiquidCacheOffVisLevel { get; private set; }
    internal static readonly bool IsLiquidV3Available = IsTileDataV3Available && InitLiquidCacheLayout();

    private static uint ProbeVersion()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("TML_ENABLE_RUST_RENDER_KERNELS"),
                "1",
                StringComparison.Ordinal) ||
            string.Equals(
                Environment.GetEnvironmentVariable("TML_DISABLE_RUST_RENDER_KERNELS"),
                "1",
                StringComparison.Ordinal))
        {
            return 0;
        }

        if (!VerifyStructLayouts())
        {
            return 0;
        }

        try
        {
            return NativeVersion();
        }
        catch (DllNotFoundException)
        {
            return 0;
        }
        catch (EntryPointNotFoundException)
        {
            return 0;
        }
        catch (BadImageFormatException)
        {
            return 0;
        }
    }

    private static bool VerifyStructLayouts()
    {
        if (Unsafe.SizeOf<Vector2>() != 8 ||
            Unsafe.SizeOf<Vector3>() != 12 ||
            Unsafe.SizeOf<LightMaskMode>() != 1 ||
            Unsafe.SizeOf<MapTile>() != 4 ||
            Unsafe.SizeOf<VertexPositionColorTexture>() != 24 ||
            Unsafe.SizeOf<VertexTranslateRange>() != 16 ||
            Unsafe.SizeOf<bool>() != 1)
        {
            return false;
        }

        LightMaskMode maskNone = LightMaskMode.None;
        LightMaskMode maskSolid = LightMaskMode.Solid;
        LightMaskMode maskWater = LightMaskMode.Water;
        LightMaskMode maskHoney = LightMaskMode.Honey;
        if ((byte)maskNone != 0 ||
            (byte)maskSolid != 1 ||
            (byte)maskWater != 2 ||
            (byte)maskHoney != 3)
        {
            return false;
        }

        // Verify MapTile.Light sits at byte offset 2 (bits 16..23).
        MapTile probeTile = default;
        probeTile.Light = 0x5A;
        uint tileBits = Unsafe.As<MapTile, uint>(ref probeTile);
        if (((tileBits >> 16) & 0xFFu) != 0x5Au)
        {
            return false;
        }

        // Verify VertexPositionColorTexture.Position.X/Y sit at byte offsets 0 and 4.
        VertexPositionColorTexture probeVertex = default;
        probeVertex.Position = new Vector3(1.25f, -3.5f, 7.0f);
        float* vPtr = (float*)&probeVertex;
        if (vPtr[0] != 1.25f || vPtr[1] != -3.5f || vPtr[2] != 7.0f)
        {
            return false;
        }

        return true;
    }

    private static bool VerifyTileStructBitLayouts()
    {
        if (Unsafe.SizeOf<TileWallWireStateData>() != 8 ||
            Unsafe.SizeOf<TileTypeData>() != 2 ||
            Unsafe.SizeOf<WallTypeData>() != 2 ||
            Unsafe.SizeOf<LiquidData>() != 2 ||
            Unsafe.SizeOf<TileWallBrightnessInvisibilityData>() != 1)
        {
            return false;
        }

        // Verify TileWallWireStateData bit positions in upper u32 (bitpack).
        TileWallWireStateData state = default;
        state.HasTile = true;
        ulong raw = Unsafe.As<TileWallWireStateData, ulong>(ref state);
        if (((uint)(raw >> 32)) != 1u)
        {
            return false;
        }

        state = default;
        state.IsActuated = true;
        raw = Unsafe.As<TileWallWireStateData, ulong>(ref state);
        if (((uint)(raw >> 32)) != (1u << 1))
        {
            return false;
        }

        state = default;
        state.IsHalfBlock = true;
        raw = Unsafe.As<TileWallWireStateData, ulong>(ref state);
        if (((uint)(raw >> 32)) != (1u << 24))
        {
            return false;
        }

        state = default;
        state.Slope = (Terraria.ID.SlopeType)5;
        raw = Unsafe.As<TileWallWireStateData, ulong>(ref state);
        if ((((uint)(raw >> 32)) >> 25) != 5u)
        {
            return false;
        }

        // Verify TileFrameX (bits 0..15), TileFrameY (bits 16..31), TileColor (bits 3..7 of bitpack),
        // and WallColor (bits 8..12 of bitpack).
        state = default;
        state.TileFrameX = 108;
        state.TileFrameY = -54;
        state.TileColor = 19;
        state.WallColor = 27;
        raw = Unsafe.As<TileWallWireStateData, ulong>(ref state);
        uint bpColor = (uint)(raw >> 32);
        if ((short)(raw & 0xFFFFu) != 108 ||
            (short)((raw >> 16) & 0xFFFFu) != -54 ||
            ((bpColor >> 3) & 0x1Fu) != 19u ||
            ((bpColor >> 8) & 0x1Fu) != 27u)
        {
            return false;
        }

        // Verify LiquidData byte 0 = Amount, byte 1 bits 0..5 = LiquidType.
        LiquidData liq = default;
        liq.Amount = 173;
        liq.LiquidType = 3; // Shimmer
        ushort liqRaw = Unsafe.As<LiquidData, ushort>(ref liq);
        if ((liqRaw & 0xFFu) != 173u || (((liqRaw >> 8) & 0x3Fu) != 3u))
        {
            return false;
        }

        // Verify TileWallBrightnessInvisibilityData bit 0 = IsTileInvisible.
        TileWallBrightnessInvisibilityData bi = default;
        bi.IsTileInvisible = true;
        if (Unsafe.As<TileWallBrightnessInvisibilityData, byte>(ref bi) != 1)
        {
            return false;
        }

        return true;
    }

    private static bool InitTileDataAccessors()
    {
        if (!VerifyTileStructBitLayouts())
        {
            return false;
        }

        try
        {
            Assembly terrariaAsm = typeof(Tile).Assembly;
            Type? tileDataNonGen = terrariaAsm.GetType("Terraria.TileData", throwOnError: false);
            Type? tileDataGen = terrariaAsm.GetType("Terraria.TileData`1", throwOnError: false);
            if (tileDataNonGen is null || tileDataGen is null)
            {
                return false;
            }

            const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            FieldInfo? lenField = tileDataNonGen.GetField("<Length>k__BackingField", StaticAny);
            if (lenField is null || lenField.FieldType != typeof(uint))
            {
                return false;
            }

            Func<uint>? lenGetter = EmitStaticUIntGetter(lenField);
            Func<nint>? statesGetter = EmitTileDataPtrGetter(tileDataGen, typeof(TileWallWireStateData));
            Func<nint>? typesGetter = EmitTileDataPtrGetter(tileDataGen, typeof(TileTypeData));
            Func<nint>? wallsGetter = EmitTileDataPtrGetter(tileDataGen, typeof(WallTypeData));
            Func<nint>? liquidsGetter = EmitTileDataPtrGetter(tileDataGen, typeof(LiquidData));
            Func<nint>? brightInvisGetter = EmitTileDataPtrGetter(tileDataGen, typeof(TileWallBrightnessInvisibilityData));

            if (lenGetter is null || statesGetter is null || typesGetter is null ||
                wallsGetter is null || liquidsGetter is null || brightInvisGetter is null)
            {
                return false;
            }

            _getTileDataLength = lenGetter;
            _getTileStatesPtr = statesGetter;
            _getTileTypesPtr = typesGetter;
            _getWallTypesPtr = wallsGetter;
            _getLiquidsPtr = liquidsGetter;
            _getBrightInvisPtr = brightInvisGetter;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool InitLiquidCacheLayout()
    {
        try
        {
            if (Unsafe.SizeOf<LiquidWorkCell>() != 80 ||
                Unsafe.SizeOf<LiquidRenderer.LiquidDrawCache>() != 36 ||
                Unsafe.SizeOf<Color>() != 4 ||
                new Color(1, 2, 3, 4).PackedValue != 0x04030201u)
            {
                return false;
            }

            LiquidRenderer.LiquidDrawCache dc = default;
            ref byte dcBase = ref Unsafe.As<LiquidRenderer.LiquidDrawCache, byte>(ref dc);
            if (Unsafe.ByteOffset(ref dcBase, ref Unsafe.As<Rectangle, byte>(ref dc.SourceRectangle)) != 0 ||
                Unsafe.ByteOffset(ref dcBase, ref Unsafe.As<Vector2, byte>(ref dc.LiquidOffset)) != 16 ||
                Unsafe.ByteOffset(ref dcBase, ref Unsafe.As<bool, byte>(ref dc.IsVisible)) != 24 ||
                Unsafe.ByteOffset(ref dcBase, ref Unsafe.As<float, byte>(ref dc.Opacity)) != 28 ||
                Unsafe.ByteOffset(ref dcBase, ref dc.Type) != 32 ||
                Unsafe.ByteOffset(ref dcBase, ref Unsafe.As<bool, byte>(ref dc.IsSurfaceLiquid)) != 33 ||
                Unsafe.ByteOffset(ref dcBase, ref Unsafe.As<bool, byte>(ref dc.HasWall)) != 34)
            {
                return false;
            }

            LiquidRenderer.LiquidCache lc = default;
            ref byte lcBase = ref Unsafe.As<LiquidRenderer.LiquidCache, byte>(ref lc);
            int stride = Unsafe.SizeOf<LiquidRenderer.LiquidCache>();
            int offHasVis = (int)Unsafe.ByteOffset(ref lcBase, ref Unsafe.As<bool, byte>(ref lc.HasVisibleLiquid));
            int offVisLvl = (int)Unsafe.ByteOffset(ref lcBase, ref Unsafe.As<float, byte>(ref lc.VisibleLiquidLevel));
            if (stride <= 0 || offHasVis < 0 || offVisLvl < 0 ||
                offHasVis + 1 > stride || offVisLvl + 4 > stride)
            {
                return false;
            }

            LiquidCacheStrideBytes = stride;
            LiquidCacheOffHasVis = offHasVis;
            LiquidCacheOffVisLevel = offVisLvl;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static Func<uint>? EmitStaticUIntGetter(FieldInfo field)
    {
        var dm = new DynamicMethod(
            "NativeKernels_GetTileDataLength",
            typeof(uint),
            Type.EmptyTypes,
            field.DeclaringType!,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldsfld, field);
        il.Emit(OpCodes.Ret);
        return dm.CreateDelegate<Func<uint>>();
    }

    private static Func<nint>? EmitTileDataPtrGetter(Type tileDataGen, Type elementType)
    {
        Type closed = tileDataGen.MakeGenericType(elementType);
        FieldInfo? ptrField = closed.GetField("<ptr>k__BackingField", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (ptrField is null || !ptrField.FieldType.IsPointer)
        {
            return null;
        }

        var dm = new DynamicMethod(
            $"NativeKernels_GetTileDataPtr_{elementType.Name}",
            typeof(nint),
            Type.EmptyTypes,
            closed,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldsfld, ptrField);
        il.Emit(OpCodes.Conv_I);
        il.Emit(OpCodes.Ret);
        return dm.CreateDelegate<Func<nint>>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryGetTileDataPointers(int worldWidth, int worldHeight, out TileDataPointers pointers)
    {
        if (!IsTileDataAvailable || worldWidth <= 0 || worldHeight <= 0)
        {
            pointers = default;
            return false;
        }

        ulong required = (ulong)(uint)worldWidth * (ulong)(uint)worldHeight;
        if (required == 0 || _getTileDataLength!() < required)
        {
            pointers = default;
            return false;
        }

        nint states = _getTileStatesPtr!();
        nint types = _getTileTypesPtr!();
        nint walls = _getWallTypesPtr!();
        nint liquids = _getLiquidsPtr!();
        nint bi = _getBrightInvisPtr!();
        if (states == 0 || types == 0 || walls == 0 || liquids == 0 || bi == 0)
        {
            pointers = default;
            return false;
        }

        pointers = new TileDataPointers
        {
            TileStates = (ulong*)states,
            TileTypes = (ushort*)types,
            WallTypes = (ushort*)walls,
            Liquids = (byte*)liquids,
            BrightInvis = (byte*)bi,
        };
        return true;
    }

    [DllImport("main", EntryPoint = "tml_perf_render_kernels_version", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint NativeVersion();

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_lightmap_blur_columns", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void BlurColumns(
        Vector3* colors,
        LightMaskMode* mask,
        int width,
        int height,
        int nonVisiblePadding,
        int startX,
        int endX,
        float airDecay,
        float solidDecay,
        float waterR,
        float waterG,
        float waterB,
        float honeyR,
        float honeyG,
        float honeyB,
        ulong randomSeed);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_lightmap_blur_rows", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void BlurRows(
        Vector3* colors,
        LightMaskMode* mask,
        int width,
        int height,
        int nonVisiblePadding,
        int startY,
        int endY,
        float airDecay,
        float solidDecay,
        float waterR,
        float waterG,
        float waterB,
        float honeyR,
        float honeyG,
        float honeyB,
        ulong randomSeed);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_minimap_scan_slice", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int MinimapScanSlice(
        Vector3* colors,
        MapTile* mapTiles,
        int activeAreaX,
        int activeAreaY,
        int lightMapHeight,
        int worldHeight,
        int startX,
        int endX,
        int areaTop,
        int areaBottom,
        ulong* outItems,
        int outCapacity);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_copy_translate_vertices_xy", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void CopyTranslateVerticesXy(
        VertexPositionColorTexture* src,
        VertexPositionColorTexture* dst,
        int vertexCount,
        float dx,
        float dy);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_copy_vertices_max_dist_sq", CallingConvention = CallingConvention.Cdecl)]
    internal static extern float CopyVerticesMaxDistSq(
        VertexPositionColorTexture* src,
        VertexPositionColorTexture* dst,
        int vertexCount,
        float centerX,
        float centerY);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_translate_vertex_ranges_xy", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void TranslateVertexRangesXy(
        VertexPositionColorTexture* vertices,
        int vertexCount,
        VertexTranslateRange* ranges,
        int rangeCount);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_scan_viewport_tiles", CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint ScanViewportTiles(
        ulong* tileStates,
        ushort* wallTypes,
        byte* liquids,
        int worldHeight,
        int firstX,
        int lastX,
        int firstY,
        int lastY,
        int stopWhenAnyLiquid);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_scan_viewport_liquids", CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint ScanViewportLiquids(
        byte* liquids,
        int worldHeight,
        int x0,
        int x1,
        int y0,
        int y1);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_apply_per_frame_lights", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ApplyPerFrameLights(
        void* lights,
        int lightCount,
        Vector3* colors,
        int areaX,
        int areaY,
        int areaW,
        int areaH,
        int mapHeight);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_tile_light_scan_slice", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int TileLightScanSlice(
        TileLightScanParams* scanParams,
        uint* outFallback,
        int outCapacity);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_copy_translate_vertex_ranges_xy", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void CopyTranslateVertexRangesXy(
        VertexPositionColorTexture* src,
        VertexPositionColorTexture* dst,
        int vertexCount,
        VertexTranslateRange* ranges,
        int rangeCount);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_scan_liquid_behind_candidates", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int ScanLiquidBehindCandidates(
        LiquidBehindScanParams* scanParams,
        uint* outCoords,
        int outCapacity);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_scan_black_runs", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int ScanBlackRuns(
        BlackRunScanParams* scanParams,
        ulong* outRuns,
        int outCapacity);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_scan_wall_candidates", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int ScanWallCandidates(
        WallCandidateScanParams* scanParams,
        uint* outCoords,
        int outCapacity);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_trail_sample_linear", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int TrailSampleLinear(
        float* src,
        int srcCount,
        float* dst,
        int pointsToCreate,
        float screenX,
        float screenY);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_trail_sample_catmull", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int TrailSampleCatmull(
        float* src,
        int srcCount,
        float* dst,
        int pointsToCreate);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_scan_prepare_area", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int ScanPrepareArea(
        PrepareAreaParams* scanParams,
        ulong* outPainted,
        int outPaintedCapacity);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_scene_metrics_scan", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int SceneMetricsScan(
        SceneMetricsScanParams* scanParams,
        uint* outBanners,
        int outBannersCap,
        uint* outOres,
        int outOresCap,
        uint* outBiomeNearby,
        int outBiomeNearbyCap,
        uint* outVisualEvents,
        int outVisualEventsCap,
        SceneMetricsScanResult* outResult);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_liquid_prepare_pass1", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LiquidPreparePass1(
        LiquidPass1Params* pass1Params,
        uint* outEdgeCandidates,
        int outEdgeCapacity);

    [SuppressGCTransition]
    [DllImport("main", EntryPoint = "tml_perf_liquid_prepare_finish", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LiquidPrepareFinish(
        LiquidFinishParams* finishParams,
        uint* outLavaCoords,
        int outLavaCapacity);
}
