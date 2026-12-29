using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance;

internal static partial class LuminancePerfPatch
{
    // =========================================================================
    // 4. PrimitiveRenderer NoOverwrite ring buffer + O(N) trail + raster fix
    // =========================================================================

    private static int TryInstallPrimitiveRendererFastPaths(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            Type? primType = asm.GetType("Luminance.Core.Graphics.PrimitiveRenderer");
            Type? settingsType = asm.GetType("Luminance.Core.Graphics.PrimitiveSettings");
            Type? vertexType = asm.GetType("Luminance.Core.Graphics.VertexPosition2DColorTexture");
            if (primType is null || settingsType is null || vertexType is null)
            {
                return 0;
            }

            FieldInfo? fVb = primType.GetField("VertexBuffer", AnyFlags);
            FieldInfo? fIb = primType.GetField("IndexBuffer", AnyFlags);
            FieldInfo? fVerts = primType.GetField("MainVertices", AnyFlags);
            FieldInfo? fIndices = primType.GetField("MainIndices", AnyFlags);
            FieldInfo? fQuadIndices = primType.GetField("QuadIndices", AnyFlags);
            FieldInfo? fMainPos = primType.GetField("MainPositions", AnyFlags);
            FieldInfo? fPosIdx = primType.GetField("PositionsIndex", AnyFlags);
            FieldInfo? fVertIdx = primType.GetField("VerticesIndex", AnyFlags);
            FieldInfo? fIdxIdx = primType.GetField("IndicesIndex", AnyFlags);

            if (fVb is null || fIb is null || fVerts is null || fIndices is null || fQuadIndices is null ||
                fMainPos is null || fPosIdx is null || fVertIdx is null || fIdxIdx is null)
            {
                return 0;
            }

            _setDynamicVbData = EmitSetDynamicVbData(vertexType);
            if (_setDynamicVbData is null)
            {
                return 0;
            }

            _getPrimVb = EmitStaticFieldGetter<DynamicVertexBuffer?>(fVb);
            _getPrimIb = EmitStaticFieldGetter<DynamicIndexBuffer?>(fIb);
            _getPrimMainVerts = EmitStaticFieldGetter<Array?>(fVerts);
            _getPrimMainIndices = EmitStaticFieldGetter<short[]?>(fIndices);
            _getPrimQuadIndices = EmitStaticFieldGetter<short[]?>(fQuadIndices);
            _getPrimMainPositions = EmitStaticFieldGetter<Vector2[]?>(fMainPos);
            _setPrimPositionsIndex = EmitStaticFieldSetter<short>(fPosIdx);

            // 4a. PrivateRender: isolated rasterizer + NoOverwrite ring-buffer draw
            MethodInfo? privateRender = primType.GetMethod("PrivateRender", AnyFlags, null, Type.EmptyTypes, null);
            if (privateRender is not null && IlConflictGuard.TryInstallILHook(
                "Luminance.PrimPrivateRenderRing",
                privateRender,
                il => PatchPrimIndexedDrawAndRaster(il, fVertIdx, fIdxIdx, useQuadIndices: false),
                config: order).Hook is { } h1)
            {
                created.Add(h1);
                count++;
            }

            // 4b. RenderQuad (Vector2 scale overload): isolated rasterizer + NoOverwrite ring-buffer draw
            MethodInfo? renderQuad = primType.GetMethod(
                "RenderQuad",
                AnyFlags,
                null,
                new[]
                {
                    typeof(Texture2D), typeof(Vector2), typeof(Vector2), typeof(float),
                    typeof(Color?), asm.GetType("Luminance.Core.Graphics.ManagedShader")!, typeof(Quaternion?)
                },
                null);
            if (renderQuad is not null && IlConflictGuard.TryInstallILHook(
                "Luminance.PrimRenderQuadRing",
                renderQuad,
                il => PatchPrimIndexedDrawAndRaster(il, fVertIdx, fIdxIdx, useQuadIndices: true),
                config: order).Hook is { } h2)
            {
                created.Add(h2);
                count++;
            }

            // 4c. RenderCircle: add isolated rasterizer + NoOverwrite ring-buffer draw
            MethodInfo? renderCircle = primType.GetMethod("RenderCircle", AnyFlags);
            if (renderCircle is not null && IlConflictGuard.TryInstallILHook(
                "Luminance.PrimRenderCircleRing",
                renderCircle,
                il => PatchPrimIndexedDrawAndRaster(il, fVertIdx, fIdxIdx, useQuadIndices: false, insertRasterBeforeApply: true),
                config: order).Hook is { } h3)
            {
                created.Add(h3);
                count++;
            }

            // 4d. RenderCircleEdge: add isolated rasterizer + NoOverwrite ring-buffer strip draw
            MethodInfo? renderCircleEdge = primType.GetMethod("RenderCircleEdge", AnyFlags);
            if (renderCircleEdge is not null && IlConflictGuard.TryInstallILHook(
                "Luminance.PrimRenderCircleEdgeRing",
                renderCircleEdge,
                il => PatchPrimStripDrawAndRaster(il, fVertIdx),
                config: order).Hook is { } h4)
            {
                created.Add(h4);
                count++;
            }

            // 4e. AssignPointsRectangleTrail: zero-alloc O(N) scratch array (eliminates O(N^2) Where/ElementAt & new List)
            MethodInfo? assignPoints = primType.GetMethod("AssignPointsRectangleTrail", AnyFlags);
            MethodInfo? smoothenGetter = settingsType.GetProperty("Smoothen", AnyFlags)?.GetGetMethod(true);
            MethodInfo? offsetGetter = settingsType.GetProperty("OffsetFunction", AnyFlags)?.GetGetMethod(true);
            Type? offsetDelType = settingsType.GetNestedType("VertexOffsetFunction", AnyFlags);
            if (assignPoints is not null && smoothenGetter is not null && offsetGetter is not null && offsetDelType is not null)
            {
                _getPrimSettingsSmoothen = EmitInstanceMethodFunc<bool>(settingsType, smoothenGetter);
                _getPrimSettingsOffsetFunc = EmitInstanceMethodFunc<Delegate?>(settingsType, offsetGetter);
                _invokeOffsetFunc = EmitFloatToVector2DelegateInvoker(offsetDelType);
                created.Add(new Hook(assignPoints, (AssignPointsHook)OnAssignPointsRectangleTrail, order));
                count++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] primRing skipped: {ex.Message}");
        }

        return count;
    }

    private static bool PatchPrimIndexedDrawAndRaster(
        ILContext il,
        FieldInfo vertIdxField,
        FieldInfo idxIdxField,
        bool useQuadIndices,
        bool insertRasterBeforeApply = false)
    {
        MethodInfo? applyRaster = typeof(LuminancePerfPatch).GetMethod(nameof(ApplyIsolatedPrimRasterizer), AnyFlags);
        MethodInfo? uploadDraw = typeof(LuminancePerfPatch).GetMethod(
            useQuadIndices ? nameof(UploadAndDrawQuad) : nameof(UploadAndDrawMainIndexed), AnyFlags);
        if (applyRaster is null || uploadDraw is null)
        {
            return false;
        }

        // Replace `GraphicsDevice.RasterizerState = RasterizerState.CullNone; .ScissorTestEnable = true; ScissorRectangle = ...`
        // if present, or insert ApplyIsolatedPrimRasterizer before VertexBuffer.SetData.
        int vbSetIdx = -1;
        int drawIdx = -1;
        for (int i = 0; i < il.Instrs.Count; i++)
        {
            if (il.Instrs[i].OpCode == CecilOpCodes.Ldsfld &&
                il.Instrs[i].Operand is FieldReference fr &&
                fr.Name == "VertexBuffer" &&
                vbSetIdx < 0)
            {
                vbSetIdx = i;
            }
            else if (vbSetIdx >= 0 &&
                     (il.Instrs[i].OpCode == CecilOpCodes.Callvirt || il.Instrs[i].OpCode == CecilOpCodes.Call) &&
                     il.Instrs[i].Operand is MethodReference mr &&
                     mr.Name == "DrawIndexedPrimitives")
            {
                drawIdx = i;
                break;
            }
        }

        if (vbSetIdx < 0 || drawIdx <= vbSetIdx)
        {
            return false;
        }

        // Neutralize any `set_ScissorTestEnable(true)` mutation on the global RasterizerState.CullNone singleton.
        if (!insertRasterBeforeApply)
        {
            for (int i = 0; i < vbSetIdx; i++)
            {
                if ((il.Instrs[i].OpCode == CecilOpCodes.Call || il.Instrs[i].OpCode == CecilOpCodes.Ldsfld) &&
                    ((il.Instrs[i].Operand is FieldReference f && f.Name == "CullNone") ||
                     (il.Instrs[i].Operand is MethodReference m && m.Name == "get_CullNone")))
                {
                    // Replace RasterizerState.CullNone with our isolated state field so .ScissorTestEnable = true
                    // only touches IsolatedCullNoneScreen (never FNA's shared CullNone singleton).
                    FieldInfo isolatedField = typeof(LuminancePerfPatch).GetField(nameof(IsolatedCullNoneScreen), AnyFlags)!;
                    il.Instrs[i].OpCode = CecilOpCodes.Ldsfld;
                    il.Instrs[i].Operand = il.Import(isolatedField);
                }
            }
        }

        // Replace [vbSetIdx .. drawIdx] with call to UploadAndDraw* (keeping original first instruction as jump target!).
        var cursor = new ILCursor(il);
        cursor.Index = vbSetIdx;
        cursor.Emit(CecilOpCodes.Call, il.Import(applyRaster));

        if (useQuadIndices)
        {
            cursor.Emit(CecilOpCodes.Call, il.Import(uploadDraw));
        }
        else
        {
            cursor.Emit(CecilOpCodes.Ldsfld, il.Import(vertIdxField));
            cursor.Emit(CecilOpCodes.Ldsfld, il.Import(idxIdxField));
            cursor.Emit(CecilOpCodes.Call, il.Import(uploadDraw));
        }

        int removeCount = drawIdx - vbSetIdx + 1;
        cursor.RemoveRange(removeCount);
        return true;
    }

    private static bool PatchPrimStripDrawAndRaster(ILContext il, FieldInfo vertIdxField)
    {
        MethodInfo? applyRaster = typeof(LuminancePerfPatch).GetMethod(nameof(ApplyIsolatedPrimRasterizer), AnyFlags);
        MethodInfo? uploadStrip = typeof(LuminancePerfPatch).GetMethod(nameof(UploadAndDrawMainStrip), AnyFlags);
        if (applyRaster is null || uploadStrip is null)
        {
            return false;
        }

        int vbSetIdx = -1;
        int drawIdx = -1;
        for (int i = 0; i < il.Instrs.Count; i++)
        {
            if (il.Instrs[i].OpCode == CecilOpCodes.Ldsfld &&
                il.Instrs[i].Operand is FieldReference fr &&
                fr.Name == "VertexBuffer" &&
                vbSetIdx < 0)
            {
                vbSetIdx = i;
            }
            else if (vbSetIdx >= 0 &&
                     (il.Instrs[i].OpCode == CecilOpCodes.Callvirt || il.Instrs[i].OpCode == CecilOpCodes.Call) &&
                     il.Instrs[i].Operand is MethodReference mr &&
                     mr.Name == "DrawPrimitives")
            {
                drawIdx = i;
                break;
            }
        }

        if (vbSetIdx < 0 || drawIdx <= vbSetIdx)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        cursor.Index = vbSetIdx;
        cursor.Emit(CecilOpCodes.Call, il.Import(applyRaster));
        cursor.Emit(CecilOpCodes.Ldsfld, il.Import(vertIdxField));
        cursor.Emit(CecilOpCodes.Call, il.Import(uploadStrip));
        cursor.RemoveRange(drawIdx - vbSetIdx + 1);
        return true;
    }

    private static void ApplyIsolatedPrimRasterizer()
    {
        GraphicsDevice gd = Main.instance.GraphicsDevice;
        gd.RasterizerState = IsolatedCullNoneScreen;
        gd.ScissorRectangle = gd.Viewport.Bounds;
    }

    private static void UploadAndDrawMainIndexed(short vertCount, short idxCount)
    {
        short[]? indices = _getPrimMainIndices?.Invoke();
        if (indices is not null)
        {
            UploadAndDrawIndexedCore(vertCount, indices, idxCount);
        }
    }

    private static void UploadAndDrawQuad()
    {
        short[]? quadIndices = _getPrimQuadIndices?.Invoke();
        if (quadIndices is not null)
        {
            UploadAndDrawIndexedCore(4, quadIndices, quadIndices.Length);
        }
    }

    private static void UploadAndDrawIndexedCore(int vertCount, short[] indices, int idxCount)
    {
        DynamicVertexBuffer? vb = _getPrimVb?.Invoke();
        DynamicIndexBuffer? ib = _getPrimIb?.Invoke();
        Array? verts = _getPrimMainVerts?.Invoke();
        SetDynamicVbDataDelegate? setVb = _setDynamicVbData;
        if (vb is null || vb.IsDisposed || ib is null || ib.IsDisposed || verts is null || setVb is null || vertCount <= 0 || idxCount < 3)
        {
            return;
        }

        if (!ReferenceEquals(vb, _lastPrimVb) || vb.IsContentLost)
        {
            _lastPrimVb = vb;
            _primVertCursor = 0;
        }

        if (!ReferenceEquals(ib, _lastPrimIb) || ib.IsContentLost)
        {
            _lastPrimIb = ib;
            _primIdxCursor = 0;
        }

        int stride = vb.VertexDeclaration.VertexStride;
        SetDataOptions vOpt;
        if (_primVertCursor + vertCount > vb.VertexCount || _primVertCursor == 0)
        {
            _primVertCursor = 0;
            vOpt = SetDataOptions.Discard;
        }
        else
        {
            vOpt = SetDataOptions.NoOverwrite;
        }

        int baseVertex = _primVertCursor;
        setVb(vb, baseVertex * stride, verts, 0, vertCount, stride, vOpt);
        _primVertCursor = baseVertex + vertCount;

        SetDataOptions iOpt;
        if (_primIdxCursor + idxCount > ib.IndexCount || _primIdxCursor == 0)
        {
            _primIdxCursor = 0;
            iOpt = SetDataOptions.Discard;
        }
        else
        {
            iOpt = SetDataOptions.NoOverwrite;
        }

        int startIndex = _primIdxCursor;
        ib.SetData(startIndex * sizeof(short), indices, 0, idxCount, iOpt);
        _primIdxCursor = startIndex + idxCount;

        GraphicsDevice gd = Main.instance.GraphicsDevice;
        gd.SetVertexBuffer(vb);
        gd.Indices = ib;
        gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, baseVertex, 0, vertCount, startIndex, idxCount / 3);
    }

    private static void UploadAndDrawMainStrip(short vertCount)
    {
        DynamicVertexBuffer? vb = _getPrimVb?.Invoke();
        Array? verts = _getPrimMainVerts?.Invoke();
        SetDynamicVbDataDelegate? setVb = _setDynamicVbData;
        if (vb is null || vb.IsDisposed || verts is null || setVb is null || vertCount < 3)
        {
            return;
        }

        if (!ReferenceEquals(vb, _lastPrimVb) || vb.IsContentLost)
        {
            _lastPrimVb = vb;
            _primVertCursor = 0;
        }

        int stride = vb.VertexDeclaration.VertexStride;
        SetDataOptions vOpt;
        if (_primVertCursor + vertCount > vb.VertexCount || _primVertCursor == 0)
        {
            _primVertCursor = 0;
            vOpt = SetDataOptions.Discard;
        }
        else
        {
            vOpt = SetDataOptions.NoOverwrite;
        }

        int baseVertex = _primVertCursor;
        setVb(vb, baseVertex * stride, verts, 0, vertCount, stride, vOpt);
        _primVertCursor = baseVertex + vertCount;

        GraphicsDevice gd = Main.instance.GraphicsDevice;
        gd.SetVertexBuffer(vb);
        gd.DrawPrimitives(PrimitiveType.TriangleStrip, baseVertex, vertCount - 2);
    }

    private static bool OnAssignPointsRectangleTrail(
        Func<IEnumerable<Vector2>, object, int, bool> orig,
        IEnumerable<Vector2> positions,
        object settings,
        int pointsToCreate)
    {
        Vector2[]? mainPos = _getPrimMainPositions?.Invoke();
        if (mainPos is null || positions is null || settings is null)
        {
            return orig(positions!, settings!, pointsToCreate);
        }

        pointsToCreate = Math.Min(pointsToCreate, 1999);
        bool smoothen = _getPrimSettingsSmoothen!(settings);
        Vector2 screenPos = Main.screenPosition;

        if (!smoothen)
        {
            // Materialize non-zero positions once into _trailScratch (O(N) instead of O(N^2) Where().ElementAt()).
            int count = CopyNonZeroPositions(positions, ref _trailScratch);
            if (count <= 2)
            {
                _setPrimPositionsIndex!(0);
                return false;
            }

            if (NativeRenderKernels.IsV4Available &&
                pointsToCreate > 1 &&
                mainPos.Length >= pointsToCreate)
            {
                int sampled;
                unsafe
                {
                    fixed (Vector2* pSrc = _trailScratch)
                    fixed (Vector2* pDst = mainPos)
                    {
                        sampled = NativeRenderKernels.TrailSampleLinear(
                            (float*)pSrc,
                            count,
                            (float*)pDst,
                            pointsToCreate,
                            screenPos.X,
                            screenPos.Y);
                    }
                }
                if (sampled >= 0)
                {
                    _setPrimPositionsIndex!((short)sampled);
                    return true;
                }
            }

            float denom = pointsToCreate - 1f;
            float countMinus1 = count - 1;
            short posIdx = 0;
            for (int i = 0; i < pointsToCreate; i++)
            {
                float t = (float)i / denom;
                float scaled = t * countMinus1;
                int idx = (int)scaled;
                Vector2 a = _trailScratch[idx];
                Vector2 b = _trailScratch[(idx + 1) % count];
                mainPos[posIdx++] = Vector2.Lerp(a, b, scaled % 0.99999f) - screenPos;
            }

            _setPrimPositionsIndex!(posIdx);
            return true;
        }

        // Smoothen == true: single pass into _trailScratch (replaces per-draw `new List<Vector2>()`).
        Delegate? offsetFunc = _getPrimSettingsOffsetFunc!(settings);
        Func<Delegate, float, Vector2>? invokeOffset = _invokeOffsetFunc;
        int totalInput = positions is ICollection<Vector2> col ? col.Count : CountEnumerable(positions);
        int validCount = 0;
        if (positions is Vector2[] arr)
        {
            if (_trailScratch.Length < arr.Length) Array.Resize(ref _trailScratch, arr.Length);
            for (int i = 0; i < arr.Length; i++)
            {
                Vector2 p = arr[i];
                if (p == Vector2.Zero) continue;
                Vector2 off = -screenPos;
                if (offsetFunc is not null) off += invokeOffset!(offsetFunc, (float)validCount / totalInput);
                _trailScratch[validCount++] = p + off;
            }
        }
        else if (positions is IList<Vector2> list)
        {
            int n = list.Count;
            if (_trailScratch.Length < n) Array.Resize(ref _trailScratch, n);
            for (int i = 0; i < n; i++)
            {
                Vector2 p = list[i];
                if (p == Vector2.Zero) continue;
                Vector2 off = -screenPos;
                if (offsetFunc is not null) off += invokeOffset!(offsetFunc, (float)validCount / totalInput);
                _trailScratch[validCount++] = p + off;
            }
        }
        else
        {
            foreach (Vector2 p in positions)
            {
                if (p == Vector2.Zero) continue;
                if (validCount >= _trailScratch.Length) Array.Resize(ref _trailScratch, _trailScratch.Length * 2);
                Vector2 off = -screenPos;
                if (offsetFunc is not null) off += invokeOffset!(offsetFunc, (float)validCount / totalInput);
                _trailScratch[validCount++] = p + off;
            }
        }

        if (validCount <= 4)
        {
            _setPrimPositionsIndex!(1);
            return false;
        }

        if (NativeRenderKernels.IsV4Available &&
            pointsToCreate > 1 &&
            mainPos.Length >= pointsToCreate + 2)
        {
            int sampled;
            unsafe
            {
                fixed (Vector2* pSrc = _trailScratch)
                fixed (Vector2* pDst = mainPos)
                {
                    sampled = NativeRenderKernels.TrailSampleCatmull(
                        (float*)pSrc,
                        validCount,
                        (float*)pDst,
                        pointsToCreate);
                }
            }
            if (sampled >= 0)
            {
                _setPrimPositionsIndex!((short)sampled);
                return true;
            }
        }

        short outIdx = 1;
        float lastIndexF = validCount - 1f;
        for (int i = 0; i < pointsToCreate; i++)
        {
            float t = (float)i / pointsToCreate;
            float scaled = t * lastIndexF;
            float amount = scaled % 1f;
            int idx = (int)scaled;
            Vector2 v1 = _trailScratch[idx];
            Vector2 v2 = _trailScratch[idx + 1];
            Vector2 v0 = idx > 0 ? _trailScratch[idx - 1] : v1 * 2f - v2;
            Vector2 v3 = idx < validCount - 2 ? _trailScratch[idx + 2] : v2 * 2f - v1;
            mainPos[outIdx++] = Vector2.CatmullRom(v0, v1, v2, v3, amount);
        }

        mainPos[0] = _trailScratch[0];
        mainPos[outIdx++] = _trailScratch[validCount - 1];
        _setPrimPositionsIndex!(outIdx);
        return true;
    }

    private static int CopyNonZeroPositions(IEnumerable<Vector2> positions, ref Vector2[] dst)
    {
        int count = 0;
        if (positions is Vector2[] arr)
        {
            if (dst.Length < arr.Length) Array.Resize(ref dst, arr.Length);
            for (int i = 0; i < arr.Length; i++)
            {
                Vector2 p = arr[i];
                if (p != Vector2.Zero) dst[count++] = p;
            }
            return count;
        }

        if (positions is IList<Vector2> list)
        {
            int n = list.Count;
            if (dst.Length < n) Array.Resize(ref dst, n);
            for (int i = 0; i < n; i++)
            {
                Vector2 p = list[i];
                if (p != Vector2.Zero) dst[count++] = p;
            }
            return count;
        }

        foreach (Vector2 p in positions)
        {
            if (p != Vector2.Zero)
            {
                if (count >= dst.Length) Array.Resize(ref dst, dst.Length * 2);
                dst[count++] = p;
            }
        }

        return count;
    }

    private static int CountEnumerable(IEnumerable<Vector2> positions)
    {
        int n = 0;
        foreach (Vector2 _ in positions) n++;
        return n;
    }
}
