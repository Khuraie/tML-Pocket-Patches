using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria.ModLoader;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance;

internal static partial class LuminancePerfPatch
{
    // =========================================================================
    // Compiled DynamicMethod helpers (zero per-frame reflection / boxing)
    // =========================================================================

    private static Func<object?> EmitStaticObjectGetter(FieldInfo field)
    {
        var dm = new DynamicMethod($"Lum_GetStatic_{field.Name}", typeof(object), Type.EmptyTypes, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldsfld, field);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object?>>();
    }

    private static Func<object?> EmitStaticMethodObjectGetter(MethodInfo method)
    {
        var dm = new DynamicMethod($"Lum_CallStatic_{method.Name}", typeof(object), Type.EmptyTypes, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Call, method);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object?>>();
    }

    private static Func<T> EmitStaticFieldGetter<T>(FieldInfo field)
    {
        var dm = new DynamicMethod($"Lum_GetStaticT_{field.Name}", typeof(T), Type.EmptyTypes, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldsfld, field);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<T>>();
    }

    private static Action<T> EmitStaticFieldSetter<T>(FieldInfo field)
    {
        var dm = new DynamicMethod($"Lum_SetStaticT_{field.Name}", typeof(void), new[] { typeof(T) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Stsfld, field);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Action<T>>();
    }

    private static Func<object, T> EmitInstanceFieldGetter<T>(Type owner, FieldInfo field)
    {
        var dm = new DynamicMethod($"Lum_GetFld_{owner.Name}_{field.Name}", typeof(T), new[] { typeof(object) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, owner);
        il.Emit(EmitOpCodes.Ldfld, field);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object, T>>();
    }

    private static Action<object, T> EmitInstanceFieldSetter<T>(Type owner, FieldInfo field)
    {
        var dm = new DynamicMethod($"Lum_SetFld_{owner.Name}_{field.Name}", typeof(void), new[] { typeof(object), typeof(T) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, owner);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Stfld, field);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Action<object, T>>();
    }

    private static Func<object, T> EmitInstanceMethodFunc<T>(Type owner, MethodInfo method)
    {
        var dm = new DynamicMethod($"Lum_CallF_{owner.Name}_{method.Name}", typeof(T), new[] { typeof(object) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, owner);
        il.Emit(method.IsVirtual ? EmitOpCodes.Callvirt : EmitOpCodes.Call, method);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object, T>>();
    }

    private static Func<object, TArg, TRes> EmitInstanceMethodFunc1<TArg, TRes>(Type owner, MethodInfo method)
    {
        var dm = new DynamicMethod($"Lum_CallF1_{owner.Name}_{method.Name}", typeof(TRes), new[] { typeof(object), typeof(TArg) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, owner);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(method.IsVirtual ? EmitOpCodes.Callvirt : EmitOpCodes.Call, method);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object, TArg, TRes>>();
    }

    private static Action<object> EmitInstanceVoidCall(Type owner, MethodInfo method)
    {
        var dm = new DynamicMethod($"Lum_CallV_{owner.Name}_{method.Name}", typeof(void), new[] { typeof(object) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, owner);
        il.Emit(method.IsVirtual ? EmitOpCodes.Callvirt : EmitOpCodes.Call, method);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Action<object>>();
    }

    private static Action<object, T> EmitInstanceAction<T>(Type owner, MethodInfo method)
    {
        var dm = new DynamicMethod($"Lum_CallA1_{owner.Name}_{method.Name}", typeof(void), new[] { typeof(object), typeof(T) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, owner);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(method.IsVirtual ? EmitOpCodes.Callvirt : EmitOpCodes.Call, method);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Action<object, T>>();
    }

    private static Action<object, T1, T2> EmitInstanceAction2<T1, T2>(Type owner, MethodInfo method)
    {
        var dm = new DynamicMethod($"Lum_CallA2_{owner.Name}_{method.Name}", typeof(void), new[] { typeof(object), typeof(T1), typeof(T2) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, owner);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Ldarg_2);
        il.Emit(method.IsVirtual ? EmitOpCodes.Callvirt : EmitOpCodes.Call, method);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Action<object, T1, T2>>();
    }

    private static Func<object, int> EmitInterfaceIntGetter(Type iface, MethodInfo getter)
    {
        var dm = new DynamicMethod($"Lum_IfaceInt_{getter.Name}", typeof(int), new[] { typeof(object) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, iface);
        il.Emit(EmitOpCodes.Callvirt, getter);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object, int>>();
    }

    private static Action<object, SpriteBatch> EmitInterfaceSpriteBatchCall(Type owner, MethodInfo method)
    {
        var dm = new DynamicMethod($"Lum_SbCall_{owner.Name}_{method.Name}", typeof(void), new[] { typeof(object), typeof(SpriteBatch) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, owner);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Callvirt, method);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Action<object, SpriteBatch>>();
    }

    private static Action<object, object> EmitInterfaceObjectArgCall(Type iface, MethodInfo method, Type argType)
    {
        var dm = new DynamicMethod($"Lum_ObjArg_{method.Name}", typeof(void), new[] { typeof(object), typeof(object) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, iface);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Castclass, argType);
        il.Emit(EmitOpCodes.Callvirt, method);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Action<object, object>>();
    }

    private static Action<Delegate> EmitVoidDelegateInvoker(Type delType)
    {
        MethodInfo invoke = delType.GetMethod("Invoke")!;
        var dm = new DynamicMethod("Lum_InvokeVoidDelegate", typeof(void), new[] { typeof(Delegate) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, delType);
        il.Emit(EmitOpCodes.Callvirt, invoke);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Action<Delegate>>();
    }

    private static Func<Delegate, float, Vector2> EmitFloatToVector2DelegateInvoker(Type delType)
    {
        MethodInfo invoke = delType.GetMethod("Invoke")!;
        var dm = new DynamicMethod("Lum_InvokeOffsetFunc", typeof(Vector2), new[] { typeof(Delegate), typeof(float) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, delType);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Callvirt, invoke);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<Delegate, float, Vector2>>();
    }

    private static SetDynamicVbDataDelegate? EmitSetDynamicVbData(Type vertexType)
    {
        MethodInfo? genericSetData = null;
        foreach (MethodInfo m in typeof(DynamicVertexBuffer).GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (m.Name != "SetData" || !m.IsGenericMethodDefinition) continue;
            ParameterInfo[] ps = m.GetParameters();
            if (ps.Length == 6 &&
                ps[0].ParameterType == typeof(int) &&
                ps[1].ParameterType.IsArray &&
                ps[2].ParameterType == typeof(int) &&
                ps[3].ParameterType == typeof(int) &&
                ps[4].ParameterType == typeof(int) &&
                ps[5].ParameterType == typeof(SetDataOptions))
            {
                genericSetData = m;
                break;
            }
        }

        if (genericSetData is null)
        {
            return null;
        }

        MethodInfo closed = genericSetData.MakeGenericMethod(vertexType);
        Type arrayType = vertexType.MakeArrayType();
        var dm = new DynamicMethod(
            "Lum_SetDynamicVbData",
            typeof(void),
            new[] { typeof(DynamicVertexBuffer), typeof(int), typeof(Array), typeof(int), typeof(int), typeof(int), typeof(SetDataOptions) },
            typeof(LuminancePerfPatch),
            true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Ldarg_2);
        il.Emit(EmitOpCodes.Castclass, arrayType);
        il.Emit(EmitOpCodes.Ldarg_3);
        il.Emit(EmitOpCodes.Ldarg_S, (byte)4);
        il.Emit(EmitOpCodes.Ldarg_S, (byte)5);
        il.Emit(EmitOpCodes.Ldarg_S, (byte)6);
        il.Emit(EmitOpCodes.Callvirt, closed);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<SetDynamicVbDataDelegate>();
    }

    private static Func<object, bool>? EmitStepAndCheckParticleDead(Type partType)
    {
        MethodInfo? update = partType.GetMethod("Update", AnyFlags, null, Type.EmptyTypes, null);
        FieldInfo? fPos = partType.GetField("Position", AnyFlags);
        FieldInfo? fVel = partType.GetField("Velocity", AnyFlags);
        FieldInfo? fTime = partType.GetField("Time", AnyFlags);
        FieldInfo? fLife = partType.GetField("Lifetime", AnyFlags);
        MethodInfo? vecAdd = typeof(Vector2).GetMethod("op_Addition", new[] { typeof(Vector2), typeof(Vector2) });
        if (update is null || fPos is null || fVel is null || fTime is null || fLife is null || vecAdd is null)
        {
            return null;
        }

        var dm = new DynamicMethod("Lum_StepParticle", typeof(bool), new[] { typeof(object) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        LocalBuilder pLocal = il.DeclareLocal(partType);
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, partType);
        il.Emit(EmitOpCodes.Stloc, pLocal);

        // p.Update();
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Callvirt, update);

        // p.Position = p.Position + p.Velocity;
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fPos);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fVel);
        il.Emit(EmitOpCodes.Call, vecAdd);
        il.Emit(EmitOpCodes.Stfld, fPos);

        // p.Time = p.Time + 1; return p.Time >= p.Lifetime;
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fTime);
        il.Emit(EmitOpCodes.Ldc_I4_1);
        il.Emit(EmitOpCodes.Add);
        il.Emit(EmitOpCodes.Stfld, fTime);

        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fTime);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fLife);
        il.Emit(EmitOpCodes.Clt);
        il.Emit(EmitOpCodes.Ldc_I4_0);
        il.Emit(EmitOpCodes.Ceq);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object, bool>>();
    }

    private static Func<object, bool>? EmitIsParticleDead(Type partType)
    {
        FieldInfo? fTime = partType.GetField("Time", AnyFlags);
        FieldInfo? fLife = partType.GetField("Lifetime", AnyFlags);
        if (fTime is null || fLife is null) return null;

        var dm = new DynamicMethod("Lum_IsParticleDead", typeof(bool), new[] { typeof(object) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        LocalBuilder pLocal = il.DeclareLocal(partType);
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, partType);
        il.Emit(EmitOpCodes.Stloc, pLocal);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fTime);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fLife);
        il.Emit(EmitOpCodes.Clt);
        il.Emit(EmitOpCodes.Ldc_I4_0);
        il.Emit(EmitOpCodes.Ceq);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object, bool>>();
    }

    private static Func<int>? EmitGetMaxParticlesConfig(Type cfgType, MethodInfo maxGetter)
    {
        MethodInfo? getInst = typeof(ModContent).GetMethod(nameof(ModContent.GetInstance), Type.EmptyTypes)?.MakeGenericMethod(cfgType);
        if (getInst is null) return null;

        var dm = new DynamicMethod("Lum_GetMaxParticles", typeof(int), Type.EmptyTypes, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Call, getInst);
        il.Emit(maxGetter.IsVirtual ? EmitOpCodes.Callvirt : EmitOpCodes.Call, maxGetter);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<int>>();
    }

    private static Func<object, object, bool>? EmitStepAndCheckMetaballDead(Type mtType, Type miType)
    {
        MethodInfo? updateP = mtType.GetMethod("UpdateParticle", AnyFlags, null, new[] { miType }, null);
        MethodInfo? shouldKill = mtType.GetMethod("ShouldKillParticle", AnyFlags, null, new[] { miType }, null);
        FieldInfo? fCenter = miType.GetField("Center", AnyFlags);
        FieldInfo? fVel = miType.GetField("Velocity", AnyFlags);
        MethodInfo? vecAdd = typeof(Vector2).GetMethod("op_Addition", new[] { typeof(Vector2), typeof(Vector2) });
        if (updateP is null || shouldKill is null || fCenter is null || fVel is null || vecAdd is null)
        {
            return null;
        }

        var dm = new DynamicMethod("Lum_StepMetaball", typeof(bool), new[] { typeof(object), typeof(object) }, typeof(LuminancePerfPatch), true);
        ILGenerator il = dm.GetILGenerator();
        LocalBuilder mLocal = il.DeclareLocal(mtType);
        LocalBuilder pLocal = il.DeclareLocal(miType);

        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, mtType);
        il.Emit(EmitOpCodes.Stloc, mLocal);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Castclass, miType);
        il.Emit(EmitOpCodes.Stloc, pLocal);

        // owner.UpdateParticle(p);
        il.Emit(EmitOpCodes.Ldloc, mLocal);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Callvirt, updateP);

        // p.Center = p.Center + p.Velocity;
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fCenter);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Ldfld, fVel);
        il.Emit(EmitOpCodes.Call, vecAdd);
        il.Emit(EmitOpCodes.Stfld, fCenter);

        // return owner.ShouldKillParticle(p);
        il.Emit(EmitOpCodes.Ldloc, mLocal);
        il.Emit(EmitOpCodes.Ldloc, pLocal);
        il.Emit(EmitOpCodes.Callvirt, shouldKill);
        il.Emit(EmitOpCodes.Ret);
        return dm.CreateDelegate<Func<object, object, bool>>();
    }
}
