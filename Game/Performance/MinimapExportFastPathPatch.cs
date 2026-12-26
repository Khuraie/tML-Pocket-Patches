using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Threading;
using Terraria;
using Terraria.Graphics.Light;
using Terraria.Map;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Eliminates redundant minimap export overhead and 15 Hz <see cref="Main.DrawToMap"/> scan spikes in
/// <see cref="LightingEngine.ExportToMiniMap"/> without changing any explored map pixels:
/// <list type="bullet">
/// <item>Replaces the per-call closure and <see cref="ParallelForAction"/> allocation with a reusable
/// static delegate and context.</item>
/// <item>Reads <see cref="LightMap"/> colors and <see cref="WorldMap"/> tiles directly via cached
/// accessors.</item>
/// <item>Fast-skips already-explored pure sky air tiles (bit-exact match with
/// <see cref="MapHelper.CreateMapTile"/>).</item>
/// <item>Only sets <see cref="Main.updateMap"/> when at least one map tile actually changed or a
/// map clear/refresh/load/tile-update queue is pending, preventing idle 10k-24k tile main-thread
/// scans in <see cref="Main.DrawToMap"/>.</item>
/// </list>
/// </summary>
internal static class MinimapExportFastPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class ExportContext
    {
        public Vector3[] Colors = Array.Empty<Vector3>();
        public MapTile[,] MapTiles = null!;
        public Tilemap WorldTiles;
        public int ActiveAreaX;
        public int ActiveAreaY;
        public int MapHeight;
        public int WorldHeight;
        public int AreaTop;
        public int AreaBottom;
        public double WorldSurface;
        public ushort SkyPosition;
        public bool CanSkyFastPath;
        public bool UseNativeScan;
        public int AnyChanged;
    }

    private static readonly ExportContext SharedContext = new();
    private static readonly ParallelForAction ExportSliceDelegate = ExportSlice;
    [ThreadStatic]
    private static ulong[]? _nativeScanBuffer;

    private delegate void DrawToMapSectionOrig(Main self, int secX, int secY);
    private delegate void DrawToMapSectionHook(DrawToMapSectionOrig orig, Main self, int secX, int secY);

    private const int MapSectionWidth = 200;
    private const int MapSectionHeight = 150;

    private static Func<ushort>? _getSkyPosition;
    private static bool _allowSkyFastPath;
    private static bool _layoutVerified;
    private static bool _sectionBatchActive;
    private static RenderTarget2D? _batchedMapTarget;
    private static GraphicsDevice? _batchedMapDevice;

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "_mapColorCacheArray")]
    private static extern ref Color[]? MapColorCacheArrayRef(Main? main);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "mapTarget")]
    private static extern ref RenderTarget2D[,]? MapTargetRef(Main main);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "initMap")]
    private static extern ref bool[,]? InitMapRef(Main? main);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "mapSectionTexture")]
    private static extern ref RenderTarget2D? MapSectionTextureRef(Main main);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "checkMap")]
    private static extern bool CheckMap(Main main, int x, int y);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeLightMap")]
    private static extern ref LightMap ActiveLightMapRef(LightingEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeProcessedArea")]
    private static extern ref Rectangle ActiveProcessedAreaRef(LightingEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_colors")]
    private static extern ref Vector3[] LightMapColorsRef(LightMap map);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_tiles")]
    private static extern ref MapTile[,] WorldMapTilesRef(WorldMap map);

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        if (!config.HotLoopPooling && !config.SimdLightBlur)
        {
            ResetState();
            return created;
        }

        ResetState();

        try
        {
            MethodInfo? exportMethod = typeof(LightingEngine).GetMethod("ExportToMiniMap", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? updateLightingMethod = typeof(WorldMap).GetMethod(
                nameof(WorldMap.UpdateLighting),
                AnyFlags,
                null,
                new[] { typeof(int), typeof(int), typeof(byte) },
                null);
            MethodInfo? createMapTileMethod = typeof(MapHelper).GetMethod(
                nameof(MapHelper.CreateMapTile),
                AnyFlags,
                null,
                new[] { typeof(int), typeof(int), typeof(byte) },
                null);

            if (exportMethod is null ||
                updateLightingMethod is null ||
                createMapTileMethod is null ||
                !IsUnhooked(updateLightingMethod))
            {
                Console.WriteLine("[MobilePerfMinimap] Skipped (minimap export/update method unavailable or WorldMap.UpdateLighting hooked).");
                return created;
            }

            if (!TryVerifyFieldLayout())
            {
                Console.WriteLine("[MobilePerfMinimap] Skipped (LightingEngine/WorldMap internals did not match).");
                return created;
            }

            MethodInfo? fastExport = typeof(MinimapExportFastPathPatch).GetMethod(
                nameof(TryFastExportToMiniMap), AnyFlags, null, new[] { typeof(LightingEngine) }, null);
            if (fastExport is null)
            {
                return created;
            }

            // If a mod hooked MapHelper.CreateMapTile, disable only the sky fast-path so the mod's
            // CreateMapTile hook still runs on every tile while keeping zero-alloc parallel export + zeroChangeSkip.
            _allowSkyFastPath = _getSkyPosition is not null && IsUnhooked(createMapTileMethod);

            var hookOrder = new DetourConfig("app.com.tmlpocket.perf.minimap", priority: 900);
            GuardedHookResult res = IlConflictGuard.TryInstallFastPathILHook(
                "Minimap.ExportFast", exportMethod, fastExport, config: hookOrder);
            if (res.Hook is null)
            {
                ResetState();
                return created;
            }

            created.Add(new StateResetDisposable());
            created.Add(res.Hook);

            bool sectionFast = TryInstallDrawToMapSectionFastPath(created, hookOrder);

            Console.WriteLine(
                $"[MobilePerfMinimap] Active: zeroChangeSkip=on, skyFastPath={(_allowSkyFastPath ? "on" : "off")}, " +
                $"sectionFastPath={(sectionFast ? "on" : "off")}, nativeRust={(NativeRenderKernels.IsAvailable ? "on" : "off")}.");
            return created;
        }
        catch (Exception ex)
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }

            ResetState();
            Console.WriteLine($"[MobilePerfMinimap] Skipped ({ex.Message}).");
            return Array.Empty<IDisposable>();
        }
    }

    private static bool IsUnhooked(MethodInfo method)
    {
        IlInspectionResult inspection = IlConflictGuard.Inspect(method);
        return !inspection.HasExternalILHooks && !inspection.HasExternalDetours;
    }

    private static bool TryVerifyFieldLayout()
    {
        FieldInfo? activeLightMapField = typeof(LightingEngine).GetField("_activeLightMap", AnyFlags);
        FieldInfo? activeAreaField = typeof(LightingEngine).GetField("_activeProcessedArea", AnyFlags);
        FieldInfo? colorsField = typeof(LightMap).GetField("_colors", AnyFlags);
        FieldInfo? mapTilesField = typeof(WorldMap).GetField("_tiles", AnyFlags);
        FieldInfo? skyPosField = typeof(MapHelper).GetField("skyPosition", AnyFlags);

        if (activeLightMapField?.FieldType != typeof(LightMap) ||
            activeAreaField?.FieldType != typeof(Rectangle) ||
            colorsField?.FieldType != typeof(Vector3[]) ||
            mapTilesField?.FieldType != typeof(MapTile[,]))
        {
            return false;
        }

        if (skyPosField is not null && skyPosField.IsStatic && skyPosField.FieldType == typeof(ushort))
        {
            _getSkyPosition = CreateStaticUshortGetter(skyPosField);
        }

        _layoutVerified = true;
        return true;
    }

    private static Func<ushort>? CreateStaticUshortGetter(FieldInfo field)
    {
        try
        {
            var dm = new DynamicMethod(
                "GetMapHelperSkyPosition",
                typeof(ushort),
                Type.EmptyTypes,
                typeof(MapHelper),
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(EmitOpCodes.Ldsfld, field);
            il.Emit(EmitOpCodes.Ret);
            return dm.CreateDelegate<Func<ushort>>();
        }
        catch
        {
            return null;
        }
    }

    private static bool TryFastExportToMiniMap(LightingEngine self)
    {
        if (!_layoutVerified)
        {
            return false;
        }

        ref Rectangle activeArea = ref ActiveProcessedAreaRef(self);
        if (!Main.mapEnabled || activeArea.Width <= 0 || activeArea.Height <= 0)
        {
            return true;
        }

        LightMap? lightMap = ActiveLightMapRef(self);
        WorldMap? worldMap = Main.Map;
        if (lightMap is null || worldMap is null)
        {
            return false;
        }

        Vector3[]? colors = LightMapColorsRef(lightMap);
        MapTile[,]? mapTiles = WorldMapTilesRef(worldMap);
        int mapHeight = lightMap.Height;
        if (colors is null || mapTiles is null || mapHeight <= 0)
        {
            return false;
        }

        Rectangle area = new Rectangle(
            activeArea.X + 28,
            activeArea.Y + 28,
            activeArea.Width - 56,
            activeArea.Height - 56);
        Rectangle worldBounds = new Rectangle(0, 0, Main.maxTilesX, Main.maxTilesY);
        worldBounds.Inflate(-40, -40);
        area = Rectangle.Intersect(area, worldBounds);

        Main.mapMinX = area.Left;
        Main.mapMinY = area.Top;
        Main.mapMaxX = area.Right;
        Main.mapMaxY = area.Bottom;

        if (area.Width <= 0 || area.Height <= 0)
        {
            if (Main.clearMap || Main.refreshMap || Main.loadMap || MapHelper.numUpdateTile > 0)
            {
                Main.updateMap = true;
            }

            return true;
        }

        Tilemap worldTiles = Main.tile;
        int maxColOffset = area.Right - 1 - activeArea.X;
        int maxRowOffset = area.Bottom - 1 - activeArea.Y;
        if (area.Left < activeArea.X ||
            area.Top < activeArea.Y ||
            maxColOffset < 0 ||
            maxRowOffset < 0 ||
            maxRowOffset >= mapHeight ||
            (long)maxColOffset * mapHeight + maxRowOffset >= colors.Length ||
            area.Right > mapTiles.GetLength(0) ||
            area.Bottom > mapTiles.GetLength(1) ||
            area.Right > worldTiles.Width ||
            area.Bottom > worldTiles.Height)
        {
            return false;
        }

        ushort skyPos = _allowSkyFastPath && _getSkyPosition is not null ? _getSkyPosition() : (ushort)0;
        double worldSurface = Main.worldSurface;

        int worldHeight = mapTiles.GetLength(1);
        ExportContext ctx = SharedContext;
        ctx.Colors = colors;
        ctx.MapTiles = mapTiles;
        ctx.WorldTiles = worldTiles;
        ctx.ActiveAreaX = activeArea.X;
        ctx.ActiveAreaY = activeArea.Y;
        ctx.MapHeight = mapHeight;
        ctx.WorldHeight = worldHeight;
        ctx.AreaTop = area.Top;
        ctx.AreaBottom = area.Bottom;
        ctx.WorldSurface = worldSurface;
        ctx.SkyPosition = skyPos;
        ctx.CanSkyFastPath = _allowSkyFastPath && !Main.remixWorld && worldSurface > 0.0 && skyPos > 0;
        ctx.UseNativeScan = NativeRenderKernels.IsAvailable &&
            mapTiles.GetLowerBound(0) == 0 &&
            mapTiles.GetLowerBound(1) == 0 &&
            area.Left >= 0 &&
            area.Top >= 0 &&
            area.Right <= 65536 &&
            area.Bottom <= 65536;
        ctx.AnyChanged = 0;

        FastParallel.For(area.Left, area.Right, ExportSliceDelegate, ctx);

        // Preserve map updates on Android background/resume refreshes, clears, loads, and queued tile edits.
        if (Volatile.Read(ref ctx.AnyChanged) != 0 ||
            Main.clearMap ||
            Main.refreshMap ||
            Main.loadMap ||
            MapHelper.numUpdateTile > 0)
        {
            Main.updateMap = true;
        }

        return true;
    }

    private static void ExportSlice(int start, int end, object? context)
    {
        if (context is not ExportContext ctx)
        {
            return;
        }

        ref Vector3 colorsBase = ref MemoryMarshal.GetArrayDataReference(ctx.Colors);
        MapTile[,] mapTiles = ctx.MapTiles;
        Tilemap worldTiles = ctx.WorldTiles;
        int activeAreaX = ctx.ActiveAreaX;
        int activeAreaY = ctx.ActiveAreaY;
        int mapHeight = ctx.MapHeight;
        int areaTop = ctx.AreaTop;
        int areaBottom = ctx.AreaBottom;
        double worldSurface = ctx.WorldSurface;
        ushort skyPos = ctx.SkyPosition;
        bool canSkyFastPath = ctx.CanSkyFastPath;
        bool localChanged = false;

        if (ctx.UseNativeScan && end > start && areaBottom > areaTop)
        {
            int maxItems = (end - start) * (areaBottom - areaTop);
            ulong[]? buffer = _nativeScanBuffer;
            if (buffer is null || buffer.Length < maxItems)
            {
                buffer = new ulong[Math.Max(maxItems, 2048)];
                _nativeScanBuffer = buffer;
            }

            int worldHeight = ctx.WorldHeight;
            int candidateCount;
            unsafe
            {
                fixed (Vector3* pColors = ctx.Colors)
                fixed (MapTile* pMapTiles = &mapTiles[0, 0])
                fixed (ulong* pOut = buffer)
                {
                    candidateCount = NativeRenderKernels.MinimapScanSlice(
                        pColors,
                        pMapTiles,
                        activeAreaX,
                        activeAreaY,
                        mapHeight,
                        worldHeight,
                        start,
                        end,
                        areaTop,
                        areaBottom,
                        pOut,
                        buffer.Length);
                }
            }

            if (candidateCount >= 0)
            {
                ref MapTile mapTilesBase = ref Unsafe.As<byte, MapTile>(
                    ref MemoryMarshal.GetArrayDataReference((Array)mapTiles));

                for (int idx = 0; idx < candidateCount; idx++)
                {
                    ulong packed = buffer[idx];
                    int i = (int)(packed & 0xFFFFu);
                    int j = (int)((packed >> 16) & 0xFFFFu);
                    byte mergedLight = (byte)(packed >> 32);
                    byte existingLight = (byte)(packed >> 40);

                    ref MapTile existing = ref Unsafe.Add(ref mapTilesBase, i * worldHeight + j);
                    if (canSkyFastPath &&
                        (double)j < worldSurface &&
                        existingLight == 255 &&
                        existing.Color == 0)
                    {
                        Tile tile = worldTiles[i, j];
                        if (!tile.HasTile && tile.WallType == 0 && tile.LiquidAmount <= 32)
                        {
                            ushort expectedSky = (ushort)(skyPos + (byte)(255.0 * ((double)j / worldSurface)));
                            if (existing.Type == expectedSky)
                            {
                                continue;
                            }
                        }
                    }

                    MapTile updated = MapHelper.CreateMapTile(i, j, mergedLight);
                    if (!updated.Equals(ref existing))
                    {
                        existing = updated;
                        localChanged = true;
                    }
                }

                if (localChanged)
                {
                    Volatile.Write(ref ctx.AnyChanged, 1);
                }

                return;
            }
        }

        for (int i = start; i < end; i++)
        {
            int colBase = (i - activeAreaX) * mapHeight - activeAreaY;
            for (int j = areaTop; j < areaBottom; j++)
            {
                ref Vector3 vec = ref Unsafe.Add(ref colorsBase, colBase + j);
                float maxComponent = vec.X >= vec.Y ? vec.X : vec.Y;
                if (vec.Z > maxComponent)
                {
                    maxComponent = vec.Z;
                }

                int scaled = (int)(maxComponent * 255f);
                byte light = scaled >= 255 ? (byte)255 : (scaled <= 0 ? (byte)0 : (byte)scaled);

                ref MapTile existing = ref mapTiles[i, j];
                byte existingLight = existing.Light;
                if (light == 0 && existingLight == 0)
                {
                    continue;
                }

                if (canSkyFastPath &&
                    (double)j < worldSurface &&
                    existingLight == 255 &&
                    existing.Color == 0)
                {
                    Tile tile = worldTiles[i, j];
                    if (!tile.HasTile && tile.WallType == 0 && tile.LiquidAmount <= 32)
                    {
                        ushort expectedSky = (ushort)(skyPos + (byte)(255.0 * ((double)j / worldSurface)));
                        if (existing.Type == expectedSky)
                        {
                            continue;
                        }
                    }
                }

                byte mergedLight = existingLight >= light ? existingLight : light;
                MapTile updated = MapHelper.CreateMapTile(i, j, mergedLight);
                if (!updated.Equals(ref existing))
                {
                    existing = updated;
                    localChanged = true;
                }
            }
        }

        if (localChanged)
        {
            Volatile.Write(ref ctx.AnyChanged, 1);
        }
    }

    internal static bool VerifyDrawToMapSectionLayout()
    {
        Type mainType = typeof(Main);
        FieldInfo? colorCacheField = mainType.GetField("_mapColorCacheArray", AnyFlags);
        FieldInfo? mapTargetField = mainType.GetField("mapTarget", AnyFlags);
        FieldInfo? initMapField = mainType.GetField("initMap", AnyFlags);
        FieldInfo? sectionTexField = mainType.GetField("mapSectionTexture", AnyFlags);
        MethodInfo? checkMapMethod = mainType.GetMethod("checkMap", AnyFlags, null, new[] { typeof(int), typeof(int) }, null);

        return colorCacheField is { IsStatic: true } && colorCacheField.FieldType == typeof(Color[]) &&
            mapTargetField is { IsStatic: false } && mapTargetField.FieldType == typeof(RenderTarget2D[,]) &&
            initMapField is { IsStatic: true } && initMapField.FieldType == typeof(bool[,]) &&
            sectionTexField is { IsStatic: false } && sectionTexField.FieldType == typeof(RenderTarget2D) &&
            checkMapMethod is { IsStatic: false } && checkMapMethod.ReturnType == typeof(bool);
    }

    private static bool TryInstallDrawToMapSectionFastPath(List<IDisposable> created, DetourConfig hookOrder)
    {
        try
        {
            Type mainType = typeof(Main);
            MethodInfo? drawSection = mainType.GetMethod(
                "DrawToMap_Section", AnyFlags, null, new[] { typeof(int), typeof(int) }, null);
            MethodInfo? doDraw = mainType.GetMethod(
                "DoDraw", AnyFlags, null, new[] { typeof(GameTime) }, null);
            if (drawSection is null || !IsUnhooked(drawSection) || !VerifyDrawToMapSectionLayout())
            {
                return false;
            }

            created.Add(new Hook(drawSection, (DrawToMapSectionHook)OnDrawToMapSectionFast, hookOrder));

            if (doDraw is not null)
            {
                GuardedHookResult batchRes = IlConflictGuard.TryInstallILHook(
                    "Minimap.BatchMapSectionsInDoDraw",
                    doDraw,
                    TryPatchDoDrawMapSectionBatch,
                    skipIfExternalILHook: false);
                if (batchRes.Hook is not null)
                {
                    created.Add(batchRes.Hook);
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfMinimap] DrawToMap_Section fast path skipped: {ex.Message}");
            return false;
        }
    }

    internal static bool TryPatchDoDrawMapSectionBatch(ILContext il)
    {
        var instrs = il.Instrs;
        int callIdx = -1;
        for (int i = 0; i < instrs.Count; i++)
        {
            if (instrs[i].Operand is MethodReference mr &&
                mr.Name == "DrawToMap_Section" &&
                mr.DeclaringType.FullName == "Terraria.Main")
            {
                callIdx = i;
                break;
            }
        }

        if (callIdx < 0)
        {
            return false;
        }

        // Find the loop-exit call to `TimeLogger.DetailedDrawTime(3)` immediately after the while loop.
        int detailedIdx = -1;
        for (int k = callIdx + 1; k < Math.Min(instrs.Count, callIdx + 30); k++)
        {
            if (instrs[k].OpCode == CecilOpCodes.Call &&
                instrs[k].Operand is MethodReference mr &&
                mr.Name == "DetailedDrawTime" &&
                k > 0 && instrs[k - 1].MatchLdcI4(3))
            {
                detailedIdx = k - 1;
                break;
            }
        }

        // Walk back to the loop header (first instruction whose operand targets the while condition or `call GetNextMapDraw`).
        int loopStartIdx = -1;
        for (int k = callIdx - 1; k >= Math.Max(0, callIdx - 25); k--)
        {
            if (instrs[k].OpCode == CecilOpCodes.Callvirt &&
                instrs[k].Operand is MethodReference mr &&
                mr.Name == "Start" &&
                mr.DeclaringType.FullName == "System.Diagnostics.Stopwatch")
            {
                loopStartIdx = k + 1;
                break;
            }
        }

        if (loopStartIdx < 0 || detailedIdx <= callIdx || loopStartIdx >= callIdx)
        {
            return false;
        }

        Instruction afterLoop = instrs[detailedIdx];

        // Validate that wrapping [loopStartIdx, detailedIdx) in a try/finally produces legal CLR IL
        // even when external ILHooks have modified Main.DoDraw.
        for (int k = loopStartIdx; k < detailedIdx; k++)
        {
            Instruction ins = instrs[k];
            if (ins.OpCode == CecilOpCodes.Ret || ins.OpCode == CecilOpCodes.Switch)
            {
                return false;
            }

            Instruction? branchTarget = ins.Operand switch
            {
                Instruction t => t,
                ILLabel lbl => lbl.Target,
                _ => null,
            };
            if (branchTarget is not null && !ReferenceEquals(branchTarget, afterLoop))
            {
                int targetIdx = instrs.IndexOf(branchTarget);
                if (targetIdx < loopStartIdx || targetIdx >= detailedIdx)
                {
                    return false;
                }
            }
        }

        foreach (ExceptionHandler eh in il.Body.ExceptionHandlers)
        {
            int ehStart = eh.TryStart is not null ? instrs.IndexOf(eh.TryStart) : -1;
            int ehEnd = eh.HandlerEnd is not null ? instrs.IndexOf(eh.HandlerEnd) : instrs.Count;
            if (ehStart < 0 || ehEnd < 0)
            {
                return false;
            }
            bool completelyBefore = ehEnd <= loopStartIdx;
            bool completelyAfter = ehStart >= detailedIdx;
            bool completelyInside = ehStart >= loopStartIdx && ehEnd <= detailedIdx;
            if (!completelyBefore && !completelyAfter && !completelyInside)
            {
                return false;
            }
        }

        // Reject incoming branches from outside the try region into its interior (loopStartIdx, detailedIdx).
        for (int k = 0; k < instrs.Count; k++)
        {
            if (k >= loopStartIdx && k < detailedIdx)
            {
                continue;
            }

            Instruction ins = instrs[k];
            if (ins.Operand is Instruction[] switchTargets)
            {
                for (int s = 0; s < switchTargets.Length; s++)
                {
                    int targetIdx = instrs.IndexOf(switchTargets[s]);
                    if (targetIdx > loopStartIdx && targetIdx < detailedIdx)
                    {
                        return false;
                    }
                }
            }
            else if (ins.Operand is ILLabel[] switchLabels)
            {
                for (int s = 0; s < switchLabels.Length; s++)
                {
                    Instruction? t = switchLabels[s].Target;
                    if (t is not null)
                    {
                        int targetIdx = instrs.IndexOf(t);
                        if (targetIdx > loopStartIdx && targetIdx < detailedIdx)
                        {
                            return false;
                        }
                    }
                }
            }
            else
            {
                Instruction? branchTarget = ins.Operand switch
                {
                    Instruction t => t,
                    ILLabel lbl => lbl.Target,
                    _ => null,
                };
                if (branchTarget is not null)
                {
                    int targetIdx = instrs.IndexOf(branchTarget);
                    if (targetIdx > loopStartIdx && targetIdx < detailedIdx)
                    {
                        return false;
                    }
                }
            }
        }
        MethodReference beginBatch = il.Import(typeof(MinimapExportFastPathPatch).GetMethod(
            nameof(BeginMapSectionBatch), BindingFlags.Static | BindingFlags.NonPublic)!);
        MethodReference endBatch = il.Import(typeof(MinimapExportFastPathPatch).GetMethod(
            nameof(EndMapSectionBatch), BindingFlags.Static | BindingFlags.NonPublic)!);

        var c = new ILCursor(il) { Index = loopStartIdx };
        c.MoveAfterLabels();
        c.Emit(CecilOpCodes.Call, beginBatch);
        Instruction tryStart = c.Prev!;

        var endCursor = new ILCursor(il) { Index = il.Instrs.IndexOf(afterLoop) };
        endCursor.Emit(CecilOpCodes.Leave, afterLoop);
        Instruction leaveInstr = endCursor.Prev!;
        endCursor.Emit(CecilOpCodes.Call, endBatch);
        Instruction finallyStart = endCursor.Prev!;
        endCursor.Emit(CecilOpCodes.Endfinally);

        // Retarget any branch inside the try block that exited directly to `afterLoop` (e.g. `bge.s`
        // on the 5 ms Stopwatch check) so it exits cleanly through `leaveInstr` -> `finally`.
        int tryStartIdx = il.Instrs.IndexOf(tryStart);
        int leaveIdx = il.Instrs.IndexOf(leaveInstr);
        for (int k = tryStartIdx; k < leaveIdx; k++)
        {
            Instruction ins = il.Instrs[k];
            if (ReferenceEquals(ins.Operand, afterLoop))
            {
                ins.Operand = leaveInstr;
            }
            else if (ins.Operand is ILLabel label && ReferenceEquals(label.Target, afterLoop))
            {
                label.Target = leaveInstr;
            }
        }

        il.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = tryStart,
            TryEnd = finallyStart,
            HandlerStart = finallyStart,
            HandlerEnd = afterLoop,
        });
        return true;
    }

    internal static void BeginMapSectionBatch()
    {
        _sectionBatchActive = true;
        _batchedMapTarget = null;
        _batchedMapDevice = null;
    }

    internal static void EndMapSectionBatch()
    {
        _sectionBatchActive = false;
        UnbindBatchedMapTarget();
    }

    internal static void UnbindBatchedMapTarget()
    {
        RenderTarget2D? bound = _batchedMapTarget;
        GraphicsDevice? gd = _batchedMapDevice;
        _batchedMapTarget = null;
        _batchedMapDevice = null;
        if (bound is not null && gd is not null && !gd.IsDisposed)
        {
            gd.SetRenderTarget(null);
        }
    }

    internal static void RecordBatchedMapTargetBound(RenderTarget2D target, GraphicsDevice gd)
    {
        if (_sectionBatchActive)
        {
            _batchedMapTarget = target;
            _batchedMapDevice = gd;
        }
    }

    internal static bool HasBatchedMapTargetForTest => _batchedMapTarget is not null;
    internal static bool IsSectionBatchActiveForTest => _sectionBatchActive;

    private static void OnDrawToMapSectionFast(DrawToMapSectionOrig orig, Main self, int secX, int secY)
    {
        WorldMap? worldMap = Main.Map;
        Color[]? colorCache = MapColorCacheArrayRef(self);
        RenderTarget2D[,]? mapTargets = MapTargetRef(self);
        bool[,]? initMaps = InitMapRef(self);
        RenderTarget2D? sectionTex = MapSectionTextureRef(self);
        if (worldMap is null || colorCache is null || mapTargets is null || initMaps is null ||
            sectionTex is null || sectionTex.IsDisposed ||
            sectionTex.Width != MapSectionWidth || sectionTex.Height != MapSectionHeight ||
            colorCache.Length < MapSectionWidth * MapSectionHeight)
        {
            UnbindBatchedMapTarget();
            orig(self, secX, secY);
            return;
        }

        int texMaxW = Main.textureMaxWidth;
        int texMaxH = Main.textureMaxHeight;
        if (texMaxW <= 0 || texMaxH <= 0)
        {
            UnbindBatchedMapTarget();
            orig(self, secX, secY);
            return;
        }

        int xStart = secX * MapSectionWidth;
        int xEnd = xStart + MapSectionWidth;
        int yStart = secY * MapSectionHeight;
        int yEnd = yStart + MapSectionHeight;
        int tx = xStart / texMaxW;
        int ty = yStart / texMaxH;
        int dstX = xStart % texMaxW;
        int dstY = yStart % texMaxH;

        // Unbind before CheckMap whenever the target is not already initialized & ready so
        // CheckMap/external hooks cannot rebind/recreate targets behind our cached reference.
        if (_sectionBatchActive &&
            ((uint)tx >= (uint)initMaps.GetLength(0) ||
             (uint)ty >= (uint)initMaps.GetLength(1) ||
             (uint)tx >= (uint)mapTargets.GetLength(0) ||
             (uint)ty >= (uint)mapTargets.GetLength(1) ||
             !initMaps[tx, ty] ||
             mapTargets[tx, ty] is not { IsDisposed: false, IsContentLost: false }))
        {
            UnbindBatchedMapTarget();
        }

        if (!CheckMap(self, tx, ty))
        {
            return;
        }

        MapTile[,]? mapTiles = WorldMapTilesRef(worldMap);
        if (mapTiles is null || xStart < 0 || yStart < 0 ||
            xEnd > mapTiles.GetLength(0) || yEnd > mapTiles.GetLength(1))
        {
            UnbindBatchedMapTarget();
            orig(self, secX, secY);
            return;
        }

        // Column-major traversal matches WorldMap._tiles[x, y] layout while writing into the 120 KiB L2-resident cache.
        FillMapSectionColorCacheColumnMajor(mapTiles, colorCache, xStart, yStart);

        RenderTarget2D target = mapTargets[tx, ty];
        GraphicsDevice gd = self.GraphicsDevice;
        if (gd is null || gd.IsDisposed || target is null || target.IsDisposed || target.IsContentLost)
        {
            initMaps[tx, ty] = false;
            return;
        }

        bool reuseTarget = _sectionBatchActive && ReferenceEquals(_batchedMapTarget, target) && ReferenceEquals(_batchedMapDevice, gd);
        if (!reuseTarget)
        {
            try
            {
                gd.SetRenderTarget(target);
            }
            catch (Exception)
            {
                UnbindBatchedMapTarget();
                initMaps[tx, ty] = false;
                return;
            }

            // Track immediately after bind succeeds so any early return (e.g. sectionTex.IsDisposed)
            // still unbinds cleanly in EndMapSectionBatch().
            RecordBatchedMapTargetBound(target, gd);
        }

        if (sectionTex.IsDisposed)
        {
            if (!_sectionBatchActive)
            {
                gd.SetRenderTarget(null);
            }
            return;
        }

        SpriteBatch sb = Main.spriteBatch;
        sb.Begin(SpriteSortMode.Immediate, BlendState.AlphaBlend);
        try
        {
            sectionTex.SetData(colorCache, 0, MapSectionWidth * MapSectionHeight);
            sb.Draw(sectionTex, new Vector2(dstX, dstY), Color.White);
        }
        finally
        {
            sb.End();
        }

        if (!_sectionBatchActive)
        {
            gd.SetRenderTarget(null);
        }
    }

    internal static void FillMapSectionColorCacheColumnMajor(MapTile[,] mapTiles, Color[] dst, int xStart, int yStart)
    {
        int xEnd = xStart + MapSectionWidth;
        int yEnd = yStart + MapSectionHeight;
        for (int x = xStart; x < xEnd; x++)
        {
            int colOffset = x - xStart;
            for (int y = yStart; y < yEnd; y++)
            {
                MapTile mapTile = mapTiles[x, y];
                dst[(y - yStart) * MapSectionWidth + colOffset] = MapHelper.GetMapTileXnaColor(ref mapTile);
            }
        }
    }

    private static void ResetState()
    {
        _getSkyPosition = null;
        _allowSkyFastPath = false;
        _layoutVerified = false;
        _sectionBatchActive = false;
        _batchedMapTarget = null;
        _batchedMapDevice = null;
        SharedContext.Colors = Array.Empty<Vector3>();
        SharedContext.MapTiles = null!;
        SharedContext.WorldTiles = default;
        SharedContext.AnyChanged = 0;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
