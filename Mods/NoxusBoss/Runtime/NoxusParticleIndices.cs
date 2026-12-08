using System.Reflection;
using Microsoft.Xna.Framework.Graphics;
using MobileLauncher.Patches.Performance;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.ModTargets;

internal sealed class NoxusParticleIndices
{
    private readonly int maxIndices = Math.Clamp(BuiltinPatchSettings.Integer("noxus-particle-indices", "maxCacheKiB", 4096), 64, 16384) * 1024 / sizeof(int);
    private int[] indices = Array.Empty<int>();
    private readonly object resizeLock = new();

    internal static IDisposable? Install(Mod mod)
    {
        var type = mod.Code.GetType("NoxusBoss.Core.Graphics.FastParticleSystems.FastParticleSystem");
        var method = type?.GetMethod("PopulateIndexBuffer", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
        var buffer = type?.GetField("indexData");
        var count = type?.GetField("MaxIndices");
        if (method?.ReturnType != typeof(void) || buffer?.FieldType != typeof(DynamicIndexBuffer) ||
            count?.FieldType != typeof(int) || buffer.IsStatic || count.IsStatic) return null;

        var cache = new NoxusParticleIndices();
        return IlConflictGuard.TryInstallILHook("NoxusBoss.ParticleIndices", method, il =>
        {
            var cursor = new ILCursor(il);
            var original = cursor.DefineLabel();
            cursor.Emit(OpCodes.Ldarg_0);
            cursor.Emit(OpCodes.Ldfld, buffer);
            cursor.Emit(OpCodes.Ldarg_0);
            cursor.Emit(OpCodes.Ldfld, count);
            cursor.EmitDelegate<Func<DynamicIndexBuffer?, int, bool>>(cache.TryUpload);
            cursor.Emit(OpCodes.Brfalse, original);
            cursor.Emit(OpCodes.Ret);
            cursor.MarkLabel(original);
            return true;
        }).Hook;
    }

    private bool TryUpload(DynamicIndexBuffer? buffer, int count)
    {
        // For unusually large systems keep the mod's pooled path instead of retaining a large array.
        if (count < 0 || count > maxIndices || count % 6 != 0) return false;
        if (buffer != null) buffer.SetData(GetIndices(count), 0, count);
        return true;
    }

    internal int[] GetIndices(int count)
    {
        var current = Volatile.Read(ref indices);
        if (current.Length >= count) return current;
        lock (resizeLock)
        {
            if (indices.Length >= count) return indices;
            var expanded = new int[count];
            indices.CopyTo(expanded, 0);
            for (int offset = indices.Length; offset < count; offset += 6)
            {
                int vertex = offset / 6 * 4;
                expanded[offset] = expanded[offset + 5] = vertex;
                expanded[offset + 1] = vertex + 1;
                expanded[offset + 2] = expanded[offset + 3] = vertex + 2;
                expanded[offset + 4] = vertex + 3;
            }
            Volatile.Write(ref indices, expanded);
            return expanded;
        }
    }
}
