using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using ReLogic.Threading;
using Terraria;
using Terraria.Graphics.Light;
using Terraria.ID;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Accelerates <see cref="LightingEngine.ApplyPerFrameLights"/> and
/// <see cref="TileLightScanner.ExportTo"/> using batched ARM64 NEON Rust kernels in
/// <c>libmain.so</c> (<c>tml-perf-core</c>):
/// <list type="bullet">
/// <item><c>ApplyPerFrameLights</c>: blends the entire contiguous <c>_perFrameLights</c> span
/// into <c>_workingLightMap._colors</c> in a single P/Invoke using NEON <c>vmaxnmq_f32</c>.</item>
/// <item><c>TileLightScanner.ExportTo</c>: eliminates per-frame closure allocation, computes
/// 100% of <c>LightMap._mask</c> directly over tModLoader's pinned <c>TileData&lt;T&gt;</c>
/// buffers, fast-resolves open sky air, dark underground tiles, and opaque surface blocks in
/// Rust NEON, and invokes managed <c>GetTileLight</c> only for emissive / edge tiles.</item>
/// </list>
/// Every hook is guarded by <see cref="IlConflictGuard"/> so mod hooks always take precedence.
/// </summary>
internal static class LightingScanFastPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    // Exact set of vanilla walls handled in Terraria.Graphics.Light.TileLightScanner.ApplyWallLight.
    private static readonly int[] VanillaEmissiveWalls =
    {
        33, 44, 137, 153, 154, 155, 156, 164, 165, 166,
        174, 175, 176, 182, 341, 342, 343, 344, 345, 346,
    };

    private delegate void ApplyPerFrameLightsOrig(LightingEngine self);
    private delegate void ApplyPerFrameLightsHook(ApplyPerFrameLightsOrig orig, LightingEngine self);

    private delegate void ExportToOrig(TileLightScanner self, Rectangle area, LightMap outputMap, TileLightScannerOptions options);
    private delegate void ExportToHook(ExportToOrig orig, TileLightScanner self, Rectangle area, LightMap outputMap, TileLightScannerOptions options);
    private delegate LightMaskMode GetTileMaskDelegate(TileLightScanner self, Tile tile);

    private sealed class ScanContext
    {
        public TileLightScanner Scanner = null!;
        public Vector3[] Colors = Array.Empty<Vector3>();
        public LightMaskMode[] Mask = Array.Empty<LightMaskMode>();
        public bool[] TileBlockLight = Array.Empty<bool>();
        public bool[] TileLighted = Array.Empty<bool>();
        public bool[] TileNoSunLight = Array.Empty<bool>();
        public bool[] AllowLightInWater = Array.Empty<bool>();
        public byte[] WallEmissive = Array.Empty<byte>();
        public NativeRenderKernels.TileDataPointers TileData;
        public int WorldWidth;
        public int WorldHeight;
        public int TileStrideY;
        public int AreaX;
        public int AreaY;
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

    private static ScanContext? _pooledScanContext = new();
    private static readonly ParallelForAction ScanSliceDelegate = ScanSlice;
    [ThreadStatic]
    private static uint[]? _fallbackCoordBuffer;

    private static Func<LightingEngine, Array?>? _getPerFrameLightsItems;
    private static Func<LightingEngine, int>? _getPerFrameLightsCount;
    private static Action<LightingEngine>? _clearPerFrameLights;
    private static GetTileMaskDelegate? _getTileMask;

    private static byte[] _wallEmissiveMask = Array.Empty<byte>();
    private static bool _hasGlobalWallLight;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_workingLightMap")]
    private static extern ref LightMap WorkingLightMapRef(LightingEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_workingProcessedArea")]
    private static extern ref Rectangle WorkingProcessedAreaRef(LightingEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_colors")]
    private static extern ref Vector3[] LightMapColorsRef(LightMap map);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_mask")]
    private static extern ref LightMaskMode[] LightMapMaskRef(LightMap map);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_drawInvisibleWalls")]
    private static extern ref bool ScannerDrawInvisibleWallsRef(TileLightScanner scanner);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetTileLight")]
    private static extern void CallGetTileLight(TileLightScanner scanner, int x, int y, out Vector3 outputColor);

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        if (!config.HotLoopPooling && !config.SimdLightBlur)
        {
            ResetState();
            return created;
        }

        if (!NativeRenderKernels.IsV2Available)
        {
            ResetState();
            return created;
        }

        ResetState();

        try
        {
            var hookOrder = new DetourConfig("app.com.tmlpocket.perf.lightscan", priority: 895);
            bool perFrameOk = TryInstallPerFrameLights(created, hookOrder);
            bool tileScanOk = TryInstallTileLightScan(created, hookOrder);

            if (created.Count > 0)
            {
                created.Insert(0, new StateResetDisposable());
                Console.WriteLine(
                    $"[MobilePerfLightScan] Active: perFrameLights={(perFrameOk ? "on:rust-neon" : "off")}, " +
                    $"tileLightScan={(tileScanOk ? "on:rust-neon" : "off")} (globalWallLight={(_hasGlobalWallLight ? "yes" : "no")}).");
            }

            return created;
        }
        catch (Exception ex)
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }

            ResetState();
            Console.WriteLine($"[MobilePerfLightScan] Skipped ({ex.Message}).");
            return Array.Empty<IDisposable>();
        }
    }

    private static bool TryInstallPerFrameLights(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type leType = typeof(LightingEngine);
            MethodInfo? applyMethod = leType.GetMethod("ApplyPerFrameLights", AnyFlags, null, Type.EmptyTypes, null);
            FieldInfo? listField = leType.GetField("_perFrameLights", AnyFlags);
            FieldInfo? workMapField = leType.GetField("_workingLightMap", AnyFlags);
            FieldInfo? workAreaField = leType.GetField("_workingProcessedArea", AnyFlags);
            if (applyMethod is null || listField is null ||
                workMapField?.FieldType != typeof(LightMap) ||
                workAreaField?.FieldType != typeof(Rectangle) ||
                !IsUnhooked(applyMethod))
            {
                return false;
            }

            Type listType = listField.FieldType;
            if (!listType.IsGenericType || listType.GetGenericTypeDefinition() != typeof(List<>))
            {
                return false;
            }

            Type elemType = listType.GetGenericArguments()[0];
            if (!elemType.IsValueType ||
                Marshal.SizeOf(elemType) != 20 ||
                Marshal.OffsetOf(elemType, "Position").ToInt32() != 0 ||
                Marshal.OffsetOf(elemType, "Color").ToInt32() != 8)
            {
                return false;
            }

            FieldInfo? itemsField = listType.GetField("_items", AnyFlags);
            FieldInfo? sizeField = listType.GetField("_size", AnyFlags);
            MethodInfo? clearMethod = listType.GetMethod("Clear", AnyFlags, null, Type.EmptyTypes, null);
            if (itemsField is null || sizeField is null || clearMethod is null)
            {
                return false;
            }

            // Getter 1: engine => (Array?)engine._perFrameLights?._items
            var mItems = new DynamicMethod(
                "LightScan_GetPerFrameLightsItems",
                typeof(Array),
                new[] { leType },
                leType,
                skipVisibility: true);
            ILGenerator il1 = mItems.GetILGenerator();
            il1.Emit(OpCodes.Ldarg_0);
            il1.Emit(OpCodes.Ldfld, listField);
            il1.Emit(OpCodes.Ldfld, itemsField);
            il1.Emit(OpCodes.Ret);

            // Getter 2: engine => engine._perFrameLights._size
            var mCount = new DynamicMethod(
                "LightScan_GetPerFrameLightsCount",
                typeof(int),
                new[] { leType },
                leType,
                skipVisibility: true);
            ILGenerator il2 = mCount.GetILGenerator();
            il2.Emit(OpCodes.Ldarg_0);
            il2.Emit(OpCodes.Ldfld, listField);
            il2.Emit(OpCodes.Ldfld, sizeField);
            il2.Emit(OpCodes.Ret);

            // Clearer: engine => engine._perFrameLights.Clear()
            var mClear = new DynamicMethod(
                "LightScan_ClearPerFrameLights",
                typeof(void),
                new[] { leType },
                leType,
                skipVisibility: true);
            ILGenerator il3 = mClear.GetILGenerator();
            il3.Emit(OpCodes.Ldarg_0);
            il3.Emit(OpCodes.Ldfld, listField);
            il3.Emit(OpCodes.Callvirt, clearMethod);
            il3.Emit(OpCodes.Ret);

            _getPerFrameLightsItems = mItems.CreateDelegate<Func<LightingEngine, Array?>>();
            _getPerFrameLightsCount = mCount.CreateDelegate<Func<LightingEngine, int>>();
            _clearPerFrameLights = mClear.CreateDelegate<Action<LightingEngine>>();

            created.Add(new Hook(applyMethod, (ApplyPerFrameLightsHook)OnApplyPerFrameLights, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLightScan] ApplyPerFrameLights skipped ({ex.Message}).");
            _getPerFrameLightsItems = null;
            _getPerFrameLightsCount = null;
            _clearPerFrameLights = null;
            return false;
        }
    }

    private static bool TryInstallTileLightScan(List<IDisposable> created, DetourConfig order)
    {
        if (!NativeRenderKernels.IsTileDataAvailable)
        {
            return false;
        }

        try
        {
            Type scannerType = typeof(TileLightScanner);
            MethodInfo? exportMethod = scannerType.GetMethod(
                nameof(TileLightScanner.ExportTo),
                AnyFlags,
                null,
                new[] { typeof(Rectangle), typeof(LightMap), typeof(TileLightScannerOptions) },
                null);
            MethodInfo? getTileLight = scannerType.GetMethod(
                "GetTileLight",
                AnyFlags,
                null,
                new[] { typeof(int), typeof(int), typeof(Vector3).MakeByRefType() },
                null);
            MethodInfo? getTileMask = scannerType.GetMethod("GetTileMask", AnyFlags, null, new[] { typeof(Tile) }, null);
            MethodInfo? lightBlocked = scannerType.GetMethod("LightIsBlocked", AnyFlags, null, new[] { typeof(Tile) }, null);
            MethodInfo? applySurface = scannerType.GetMethod("ApplySurfaceLight", AnyFlags);
            MethodInfo? applyWall = scannerType.GetMethod("ApplyWallLight", AnyFlags);
            MethodInfo? applyTile = scannerType.GetMethod("ApplyTileLight", AnyFlags);
            MethodInfo? applyLiquid = scannerType.GetMethod("ApplyLiquidLight", AnyFlags);
            FieldInfo? drawInvisField = scannerType.GetField("_drawInvisibleWalls", AnyFlags);

            FieldInfo? tileHookField = typeof(TileLoader).GetField("HookModifyLight", BindingFlags.Static | BindingFlags.NonPublic);
            bool hasGlobalTileLight = tileHookField?.GetValue(null) is not Delegate[] tileHooks || tileHooks.Length > 0;

            if (exportMethod is null ||
                getTileLight is null ||
                getTileMask is null ||
                lightBlocked is null ||
                hasGlobalTileLight ||
                drawInvisField?.FieldType != typeof(bool) ||
                !IsUnhooked(exportMethod) ||
                !IsUnhooked(getTileLight) ||
                !IsUnhooked(getTileMask) ||
                !IsUnhooked(lightBlocked) ||
                (applySurface is not null && !IsUnhooked(applySurface)) ||
                (applyWall is not null && !IsUnhooked(applyWall)) ||
                (applyTile is not null && !IsUnhooked(applyTile)) ||
                (applyLiquid is not null && !IsUnhooked(applyLiquid)))
            {
                return false;
            }

            if (typeof(LightMap).GetField("_colors", AnyFlags)?.FieldType != typeof(Vector3[]) ||
                typeof(LightMap).GetField("_mask", AnyFlags)?.FieldType != typeof(LightMaskMode[]))
            {
                return false;
            }

            BuildWallEmissiveTable(out byte[] wallEmissive, out bool hasGlobalWallLight);
            _wallEmissiveMask = wallEmissive;
            _hasGlobalWallLight = hasGlobalWallLight;
            _getTileMask = (GetTileMaskDelegate)Delegate.CreateDelegate(typeof(GetTileMaskDelegate), getTileMask);

            created.Add(new Hook(exportMethod, (ExportToHook)OnTileLightExportTo, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLightScan] TileLightScanner.ExportTo skipped ({ex.Message}).");
            _wallEmissiveMask = Array.Empty<byte>();
            _hasGlobalWallLight = false;
            _getTileMask = null;
            return false;
        }
    }

    private static void BuildWallEmissiveTable(out byte[] table, out bool hasGlobalWallLight)
    {
        FieldInfo? hookField = typeof(WallLoader).GetField("HookModifyLight", BindingFlags.Static | BindingFlags.NonPublic);
        hasGlobalWallLight = hookField?.GetValue(null) is not Delegate[] globalHooks || globalHooks.Length > 0;

        int wallCount = Math.Max(WallLoader.WallCount, WallID.Count);
        table = new byte[Math.Max(wallCount, 350)];
        for (int i = 0; i < VanillaEmissiveWalls.Length; i++)
        {
            int id = VanillaEmissiveWalls[i];
            if ((uint)id < (uint)table.Length)
            {
                table[id] = 1;
            }
        }

        Type[] modifyLightArgs =
        {
            typeof(int), typeof(int),
            typeof(float).MakeByRefType(), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(),
        };
        for (int w = WallID.Count; w < wallCount; w++)
        {
            ModWall? modWall = WallLoader.GetWall(w);
            if (modWall is null)
            {
                continue;
            }

            MethodInfo? impl = modWall.GetType().GetMethod(nameof(ModBlockType.ModifyLight), AnyFlags, null, modifyLightArgs, null);
            if (impl is not null && impl.DeclaringType != impl.GetBaseDefinition().DeclaringType)
            {
                table[w] = 1;
            }
        }
    }

    private static bool IsUnhooked(MethodInfo method)
    {
        IlInspectionResult inspection = IlConflictGuard.Inspect(method);
        return !inspection.HasExternalILHooks && !inspection.HasExternalDetours;
    }

    private static void OnApplyPerFrameLights(ApplyPerFrameLightsOrig orig, LightingEngine self)
    {
        if (self is null || _getPerFrameLightsItems is null || _getPerFrameLightsCount is null || _clearPerFrameLights is null)
        {
            orig(self!);
            return;
        }

        int count = _getPerFrameLightsCount(self);
        if (count <= 0)
        {
            return;
        }

        Array? items = _getPerFrameLightsItems(self);
        LightMap? map = WorkingLightMapRef(self);
        if (items is null || count > items.Length || map is null)
        {
            orig(self);
            return;
        }

        Vector3[]? colors = LightMapColorsRef(map);
        ref Rectangle area = ref WorkingProcessedAreaRef(self);
        int mapHeight = map.Height;
        if (colors is null ||
            area.Width <= 0 ||
            area.Height <= 0 ||
            mapHeight < area.Height ||
            (long)(area.Width - 1) * mapHeight + (area.Height - 1) >= colors.Length)
        {
            orig(self);
            return;
        }

        unsafe
        {
            fixed (byte* pLights = &MemoryMarshal.GetArrayDataReference(items))
            fixed (Vector3* pColors = colors)
            {
                NativeRenderKernels.ApplyPerFrameLights(
                    pLights,
                    count,
                    pColors,
                    area.X,
                    area.Y,
                    area.Width,
                    area.Height,
                    mapHeight);
            }
        }

        _clearPerFrameLights(self);
    }

    private static void OnTileLightExportTo(ExportToOrig orig, TileLightScanner self, Rectangle area, LightMap outputMap, TileLightScannerOptions options)
    {
        if (self is null || outputMap is null)
        {
            orig(self!, area, outputMap!, options);
            return;
        }

        Vector3[]? colors = LightMapColorsRef(outputMap);
        LightMaskMode[]? mask = LightMapMaskRef(outputMap);
        Tilemap tiles = Main.tile;
        int worldW = Math.Min(Main.maxTilesX, tiles.Width);
        int worldH = Math.Min(Main.maxTilesY, tiles.Height);
        int mapH = outputMap.Height;
        bool[]? tileBlockLight = Main.tileBlockLight;
        bool[]? tileLighted = Main.tileLighted;
        bool[]? tileNoSunLight = Main.tileNoSunLight;
        bool[]? allowLightInWater = TileID.Sets.AllowLightInWater;
        bool[]? wallLight = Main.wallLight;
        byte[] wallEmissive = _wallEmissiveMask;

        if (colors is null ||
            mask is null ||
            !Lighting.UsingNewLighting ||
            _getTileMask is null ||
            tileBlockLight is null ||
            tileLighted is null ||
            tileNoSunLight is null ||
            allowLightInWater is null ||
            wallLight is null ||
            wallEmissive.Length == 0 ||
            area.Width <= 0 ||
            area.Height <= 0 ||
            area.Right > tiles.Width ||
            area.Bottom > tiles.Height ||
            area.Right > 65536 ||
            area.Bottom > 65536 ||
            mapH < area.Height ||
            (long)(area.Width - 1) * mapH + (area.Height - 1) >= colors.Length ||
            colors.Length != mask.Length ||
            !NativeRenderKernels.TryGetTileDataPointers(tiles.Width, tiles.Height, out NativeRenderKernels.TileDataPointers td))
        {
            orig(self, area, outputMap, options);
            return;
        }

        ScannerDrawInvisibleWallsRef(self) = options.DrawInvisibleWalls;

        float shimmerScale = 1f - Main.shimmerDarken;
        float sunR = (Main.tileColor.R / 255f) * shimmerScale;
        float sunG = (Main.tileColor.G / 255f) * shimmerScale;
        float sunB = (Main.tileColor.B / 255f) * shimmerScale;

        uint flags = 0u;
        if (options.DrawInvisibleWalls)
        {
            flags |= NativeRenderKernels.TileLightFlagDrawInvisWalls;
        }
        if (_hasGlobalWallLight)
        {
            flags |= NativeRenderKernels.TileLightFlagHasGlobalWallLight;
        }
        if (wallLight.Length > 0 && wallLight[0])
        {
            flags |= NativeRenderKernels.TileLightFlagWallLightZero;
        }

        ScanContext ctx = Interlocked.Exchange(ref _pooledScanContext, null) ?? new ScanContext();
        ctx.Scanner = self;
        ctx.Colors = colors;
        ctx.Mask = mask;
        ctx.TileBlockLight = tileBlockLight;
        ctx.TileLighted = tileLighted;
        ctx.TileNoSunLight = tileNoSunLight;
        ctx.AllowLightInWater = allowLightInWater;
        ctx.WallEmissive = wallEmissive;
        ctx.TileData = td;
        ctx.WorldWidth = worldW;
        ctx.WorldHeight = worldH;
        ctx.TileStrideY = tiles.Height;
        ctx.AreaX = area.X;
        ctx.AreaY = area.Y;
        ctx.AreaTop = area.Top;
        ctx.AreaBottom = area.Bottom;
        ctx.MapHeight = mapH;
        ctx.WorldSurface = (int)Main.worldSurface;
        ctx.UnderworldLayer = Main.UnderworldLayer;
        ctx.SunR = sunR;
        ctx.SunG = sunG;
        ctx.SunB = sunB;
        ctx.Flags = flags;

        try
        {
            ParallelAndLockPatch.For(area.Left, area.Right, ScanSliceDelegate, ctx);
        }
        finally
        {
            ctx.Scanner = null!;
            ctx.Colors = Array.Empty<Vector3>();
            ctx.Mask = Array.Empty<LightMaskMode>();
            Interlocked.CompareExchange(ref _pooledScanContext, ctx, null);
        }
    }

    private static void ScanSlice(int start, int end, object? context)
    {
        if (context is not ScanContext ctx || start >= end || ctx.AreaTop >= ctx.AreaBottom)
        {
            return;
        }

        int sliceCells = (end - start) * (ctx.AreaBottom - ctx.AreaTop);
        uint[]? buf = _fallbackCoordBuffer;
        if (buf is null || buf.Length < sliceCells)
        {
            buf = new uint[Math.Max(sliceCells, 2048)];
            _fallbackCoordBuffer = buf;
        }

        int fallbackCount;
        unsafe
        {
            fixed (Vector3* pColors = ctx.Colors)
            fixed (LightMaskMode* pMask = ctx.Mask)
            fixed (bool* pBlock = ctx.TileBlockLight)
            fixed (bool* pLighted = ctx.TileLighted)
            fixed (bool* pNoSun = ctx.TileNoSunLight)
            fixed (bool* pAllowWater = ctx.AllowLightInWater)
            fixed (byte* pWallEmissive = ctx.WallEmissive)
            fixed (uint* pFallback = buf)
            {
                var scanParams = new NativeRenderKernels.TileLightScanParams
                {
                    TileStates = ctx.TileData.TileStates,
                    TileTypes = ctx.TileData.TileTypes,
                    WallTypes = ctx.TileData.WallTypes,
                    Liquids = ctx.TileData.Liquids,
                    BrightInvis = ctx.TileData.BrightInvis,
                    TileBlockLight = (byte*)pBlock,
                    TileLighted = (byte*)pLighted,
                    TileNoSunLight = (byte*)pNoSun,
                    AllowLightInWater = (byte*)pAllowWater,
                    WallEmissive = pWallEmissive,
                    OutColors = (float*)pColors,
                    OutMask = (byte*)pMask,
                    TileBlockLightLen = ctx.TileBlockLight.Length,
                    TileLightedLen = ctx.TileLighted.Length,
                    TileNoSunLightLen = ctx.TileNoSunLight.Length,
                    AllowLightInWaterLen = ctx.AllowLightInWater.Length,
                    WallEmissiveLen = ctx.WallEmissive.Length,
                    WorldWidth = ctx.WorldWidth,
                    WorldHeight = ctx.WorldHeight,
                    TileStrideY = ctx.TileStrideY,
                    AreaX = ctx.AreaX,
                    AreaY = ctx.AreaY,
                    StartX = start,
                    EndX = end,
                    AreaTop = ctx.AreaTop,
                    AreaBottom = ctx.AreaBottom,
                    MapHeight = ctx.MapHeight,
                    WorldSurface = ctx.WorldSurface,
                    UnderworldLayer = ctx.UnderworldLayer,
                    SunR = ctx.SunR,
                    SunG = ctx.SunG,
                    SunB = ctx.SunB,
                    Flags = ctx.Flags,
                };

                fallbackCount = NativeRenderKernels.TileLightScanSlice(&scanParams, pFallback, buf.Length);
            }
        }

        TileLightScanner scanner = ctx.Scanner;
        ref Vector3 colorsBase = ref MemoryMarshal.GetArrayDataReference(ctx.Colors);
        ref LightMaskMode masksBase = ref MemoryMarshal.GetArrayDataReference(ctx.Mask);
        int areaX = ctx.AreaX;
        int areaY = ctx.AreaY;
        int mapH = ctx.MapHeight;

        if (fallbackCount >= 0)
        {
            for (int i = 0; i < fallbackCount; i++)
            {
                uint packed = buf[i];
                int fx = (int)(packed & 0xFFFFu);
                int fy = (int)(packed >> 16);
                CallGetTileLight(scanner, fx, fy, out Vector3 color);
                Unsafe.Add(ref colorsBase, (fx - areaX) * mapH + (fy - areaY)) = color;
            }

            return;
        }

        // Defensive full fallback if native scan ever reports overflow/invalid bounds.
        int maxX = ctx.WorldWidth - 1;
        int maxY = ctx.WorldHeight - 1;
        Tilemap tilemap = Main.tile;
        GetTileMaskDelegate getTileMask = _getTileMask!;
        for (int x = start; x < end; x++)
        {
            int dstCol = (x - areaX) * mapH;
            for (int y = ctx.AreaTop; y < ctx.AreaBottom; y++)
            {
                int dst = dstCol + (y - areaY);
                if (x < 1 || x >= maxX || y < 1 || y >= maxY)
                {
                    Unsafe.Add(ref masksBase, dst) = LightMaskMode.None;
                    Unsafe.Add(ref colorsBase, dst) = Vector3.Zero;
                    continue;
                }

                Tile tile = tilemap[x, y];
                Unsafe.Add(ref masksBase, dst) = getTileMask(scanner, tile);
                CallGetTileLight(scanner, x, y, out Vector3 color);
                Unsafe.Add(ref colorsBase, dst) = color;
            }
        }
    }

    private static void ResetState()
    {
        _getPerFrameLightsItems = null;
        _getPerFrameLightsCount = null;
        _clearPerFrameLights = null;
        _getTileMask = null;
        _wallEmissiveMask = Array.Empty<byte>();
        _hasGlobalWallLight = false;
        ScanContext? pooled = Volatile.Read(ref _pooledScanContext);
        if (pooled is not null)
        {
            pooled.Scanner = null!;
            pooled.Colors = Array.Empty<Vector3>();
            pooled.Mask = Array.Empty<LightMaskMode>();
        }
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
