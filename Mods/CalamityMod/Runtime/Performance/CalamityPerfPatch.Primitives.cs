using System.Reflection;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance;

internal static partial class CalamityPerfPatch
{
    // =========================================================================
    // 4. PrimitiveRenderer.PrivateRender: Rasterizer isolation + NoOverwrite ring
    // =========================================================================

    private static bool TryInstallPrimitiveRendererRing(
        Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? primType = asm.GetType("CalamityMod.Graphics.Primitives.PrimitiveRenderer");
            if (primType is null)
            {
                return false;
            }

            MethodInfo? privateRender = primType.GetMethod("PrivateRender", AnyFlags, null, Type.EmptyTypes, null);
            FieldInfo? vbF = primType.GetField("VertexBuffer", AnyFlags);
            FieldInfo? ibF = primType.GetField("IndexBuffer", AnyFlags);
            FieldInfo? vertsF = primType.GetField("MainVertices", AnyFlags);
            FieldInfo? indicesF = primType.GetField("MainIndices", AnyFlags);
            FieldInfo? vertIdxF = primType.GetField("VerticesIndex", AnyFlags);
            FieldInfo? idxIdxF = primType.GetField("IndicesIndex", AnyFlags);
            FieldInfo? topoF = primType.GetField("ActiveTopology", AnyFlags);
            if (privateRender is null || vbF is null || ibF is null ||
                vertsF is null || indicesF is null || vertIdxF is null || idxIdxF is null || topoF is null)
            {
                return false;
            }

            Type? vertexElementType = vertsF.FieldType.GetElementType();
            if (vertexElementType is null)
            {
                return false;
            }

            if (topoF.FieldType.IsEnum)
            {
                try
                {
                    _triangleStripTopologyValue = Convert.ToInt32(Enum.Parse(topoF.FieldType, "TriangleStrip"));
                }
                catch
                {
                    _triangleStripTopologyValue = 1;
                }
            }

            _getPrimVb = CompileStaticRefGetter<DynamicVertexBuffer>(vbF);
            _getPrimIb = CompileStaticRefGetter<DynamicIndexBuffer>(ibF);
            _getPrimMainVerts = CompileStaticRefGetter<Array>(vertsF);
            _getPrimMainIndices = CompileStaticRefGetter<short[]>(indicesF);
            _getPrimVertIdx = CompileStaticInt32FieldGetter(vertIdxF);
            _getPrimIdxIdx = CompileStaticInt32FieldGetter(idxIdxF);
            _getPrimActiveTopology = CompileStaticInt32FieldGetter(topoF);
            _setDynamicVbData = CompileSetDynamicVbData(vertexElementType);

            FieldInfo isolatedCullNoneF = typeof(CalamityPerfPatch).GetField(
                nameof(IsolatedCullNoneScreen), BindingFlags.Static | BindingFlags.NonPublic)!;
            MethodInfo uploadAndDrawM = typeof(CalamityPerfPatch).GetMethod(
                nameof(UploadAndDrawCalamityIndexed), BindingFlags.Static | BindingFlags.NonPublic)!;

            GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                "Calamity.PrimitiveRenderer.PrivateRenderRing",
                privateRender,
                il =>
                {
                    var c = new ILCursor(il);
                    bool patchedRaster = false;

                    // Replace `RasterizerState.CullNone` + `.ScissorTestEnable = true` with isolated state.
                    if (c.TryGotoNext(MoveType.Before,
                        i => i.OpCode == CecilOpCodes.Ldsfld &&
                             i.Operand is FieldReference fr &&
                             fr.Name == "CullNone" &&
                             fr.DeclaringType.Name == "RasterizerState"))
                    {
                        c.Next!.Operand = il.Import(isolatedCullNoneF);
                        patchedRaster = true;

                        // Neutralize the immediately following `GraphicsDevice.RasterizerState.ScissorTestEnable = true`
                        // by removing the callvirt set_ScissorTestEnable sequence if present within 10 instrs.
                        var sc = new ILCursor(c);
                        int startIdx = sc.Index;
                        if (sc.TryGotoNext(MoveType.Before,
                            i => i.OpCode == CecilOpCodes.Callvirt &&
                                 i.Operand is MethodReference mr &&
                                 mr.Name == "set_ScissorTestEnable") &&
                            sc.Index - startIdx <= 12)
                        {
                            // Stack before set_ScissorTestEnable has [RasterizerState, bool]; pop both instead of mutating!
                            sc.Next!.OpCode = CecilOpCodes.Pop;
                            sc.Next.Operand = null;
                            sc.Emit(CecilOpCodes.Pop);
                        }
                    }

                    // Locate [ldsfld VertexBuffer .. callvirt DrawIndexedPrimitives] and replace with ring-buffer call.
                    c.Index = 0;
                    if (!c.TryGotoNext(MoveType.Before,
                        i => i.OpCode == CecilOpCodes.Ldsfld &&
                             i.Operand is FieldReference fr &&
                             fr.Name == "VertexBuffer"))
                    {
                        return patchedRaster;
                    }

                    int startDraw = c.Index;
                    if (!c.TryGotoNext(MoveType.After,
                        i => i.OpCode == CecilOpCodes.Callvirt &&
                             i.Operand is MethodReference mr &&
                             mr.Name == "DrawIndexedPrimitives"))
                    {
                        return patchedRaster;
                    }

                    int endDraw = c.Index;
                    if (endDraw <= startDraw)
                    {
                        return patchedRaster;
                    }

                    c.Index = startDraw;
                    c.RemoveRange(endDraw - startDraw);
                    c.Emit(CecilOpCodes.Call, il.Import(uploadAndDrawM));
                    return true;
                },
                config: order);

            if (res.Hook is not null)
            {
                created.Add(res.Hook);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfCalamity] primRing skipped: {ex.Message}");
            return false;
        }
    }

    private static void UploadAndDrawCalamityIndexed()
    {
        DynamicVertexBuffer? vb = _getPrimVb?.Invoke();
        DynamicIndexBuffer? ib = _getPrimIb?.Invoke();
        Array? verts = _getPrimMainVerts?.Invoke();
        short[]? indices = _getPrimMainIndices?.Invoke();
        if (vb is null || ib is null || verts is null || indices is null || _setDynamicVbData is null)
        {
            return;
        }

        int vertCount = _getPrimVertIdx?.Invoke() ?? 0;
        int idxCount = _getPrimIdxIdx?.Invoke() ?? 0;
        if (vertCount <= 0 || idxCount <= 0)
        {
            return;
        }

        bool isStrip = (_getPrimActiveTopology?.Invoke() ?? 0) == _triangleStripTopologyValue;
        PrimitiveType primType = isStrip ? PrimitiveType.TriangleStrip : PrimitiveType.TriangleList;
        int primCount = isStrip ? Math.Max(idxCount - 2, 0) : idxCount / 3;
        if (primCount <= 0)
        {
            return;
        }

        if (!ReferenceEquals(_lastPrimVb, vb) || vb.IsContentLost || vb.IsDisposed)
        {
            _lastPrimVb = vb;
            _primVertCursor = 0;
        }

        if (!ReferenceEquals(_lastPrimIb, ib) || ib.IsContentLost || ib.IsDisposed)
        {
            _lastPrimIb = ib;
            _primIdxCursor = 0;
        }

        int vbCap = vb.VertexCount;
        int ibCap = ib.IndexCount;
        int stride = vb.VertexDeclaration.VertexStride;

        SetDataOptions vbOpt;
        int baseVertex;
        if (_primVertCursor > 0 && _primVertCursor + vertCount <= vbCap)
        {
            baseVertex = _primVertCursor;
            vbOpt = SetDataOptions.NoOverwrite;
        }
        else
        {
            baseVertex = 0;
            vbOpt = SetDataOptions.Discard;
        }

        _setDynamicVbData(vb, baseVertex * stride, verts, 0, vertCount, stride, vbOpt);
        _primVertCursor = baseVertex + vertCount;

        SetDataOptions ibOpt;
        int startIndex;
        if (_primIdxCursor > 0 && _primIdxCursor + idxCount <= ibCap)
        {
            startIndex = _primIdxCursor;
            ibOpt = SetDataOptions.NoOverwrite;
        }
        else
        {
            startIndex = 0;
            ibOpt = SetDataOptions.Discard;
        }

        ib.SetData(startIndex * sizeof(short), indices, 0, idxCount, ibOpt);
        _primIdxCursor = startIndex + idxCount;

        GraphicsDevice gd = Main.instance.GraphicsDevice;
        gd.SetVertexBuffer(vb);
        gd.Indices = ib;
        gd.DrawIndexedPrimitives(primType, baseVertex, 0, vertCount, startIndex, primCount);
    }
}
