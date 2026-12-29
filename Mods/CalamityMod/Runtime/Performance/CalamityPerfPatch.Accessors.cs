using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance;

internal static partial class CalamityPerfPatch
{
    // =========================================================================
    // DynamicMethod compiled accessor builders (zero reflection per frame)
    // =========================================================================

    private static Func<RenderTarget2D?> CompileStaticLeaseTargetGetter(FieldInfo leaseField, MethodInfo targetGetter)
    {
        var dm = new DynamicMethod(
            "Cal_GetLeaseRt_" + leaseField.Name,
            typeof(RenderTarget2D),
            Type.EmptyTypes,
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        Label retNull = il.DefineLabel();
        LocalBuilder loc = il.DeclareLocal(leaseField.FieldType);

        il.Emit(EmitOpCodes.Ldsfld, leaseField);
        il.Emit(EmitOpCodes.Stloc, loc);
        if (!leaseField.FieldType.IsValueType)
        {
            il.Emit(EmitOpCodes.Ldloc, loc);
            il.Emit(EmitOpCodes.Brfalse, retNull);
            il.Emit(EmitOpCodes.Ldloc, loc);
            il.Emit(EmitOpCodes.Callvirt, targetGetter);
            il.Emit(EmitOpCodes.Ret);
        }
        else
        {
            il.Emit(EmitOpCodes.Ldloca, loc);
            il.Emit(EmitOpCodes.Call, targetGetter);
            il.Emit(EmitOpCodes.Ret);
        }

        il.MarkLabel(retNull);
        il.Emit(EmitOpCodes.Ldnull);
        il.Emit(EmitOpCodes.Ret);
        return (Func<RenderTarget2D?>)dm.CreateDelegate(typeof(Func<RenderTarget2D?>));
    }

    private static Func<object, int> CompileInstanceIntGetter(Type ownerType, MethodInfo getter)
    {
        var dm = new DynamicMethod(
            "Cal_GetInt_" + getter.Name,
            typeof(int),
            new[] { typeof(object) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, ownerType);
        il.Emit(EmitOpCodes.Callvirt, getter);
        il.Emit(EmitOpCodes.Ret);
        return (Func<object, int>)dm.CreateDelegate(typeof(Func<object, int>));
    }

    private static Func<object, bool> CompileInstanceBoolGetter(Type ownerType, MethodInfo getter)
    {
        var dm = new DynamicMethod(
            "Cal_GetBool_" + getter.Name,
            typeof(bool),
            new[] { typeof(object) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, ownerType);
        il.Emit(EmitOpCodes.Callvirt, getter);
        il.Emit(EmitOpCodes.Ret);
        return (Func<object, bool>)dm.CreateDelegate(typeof(Func<object, bool>));
    }

    private static Func<object, int> CompileInstanceIntFieldGetter(Type ownerType, FieldInfo field)
    {
        var dm = new DynamicMethod(
            "Cal_GetIntF_" + field.Name,
            typeof(int),
            new[] { typeof(object) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, ownerType);
        il.Emit(EmitOpCodes.Ldfld, field);
        il.Emit(EmitOpCodes.Ret);
        return (Func<object, int>)dm.CreateDelegate(typeof(Func<object, int>));
    }

    private static Action<object, SpriteBatch, int> CompileRenderPixelatedPrimitives(
        Type ifaceType, MethodInfo method, Type drawLayerType)
    {
        var dm = new DynamicMethod(
            "Cal_RenderPixelatedPrims",
            typeof(void),
            new[] { typeof(object), typeof(SpriteBatch), typeof(int) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, ifaceType);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Ldarg_2);
        il.Emit(EmitOpCodes.Callvirt, method);
        il.Emit(EmitOpCodes.Ret);
        return (Action<object, SpriteBatch, int>)dm.CreateDelegate(typeof(Action<object, SpriteBatch, int>));
    }

    private static Func<T?> CompileStaticRefGetter<T>(FieldInfo field) where T : class
    {
        var dm = new DynamicMethod(
            "Cal_StaticRef_" + field.Name,
            typeof(T),
            Type.EmptyTypes,
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldsfld, field);
        il.Emit(EmitOpCodes.Ret);
        return (Func<T?>)dm.CreateDelegate(typeof(Func<T?>));
    }

    private static Func<int> CompileStaticInt32FieldGetter(FieldInfo field)
    {
        var dm = new DynamicMethod(
            "Cal_StaticI32_" + field.Name,
            typeof(int),
            Type.EmptyTypes,
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldsfld, field);
        il.Emit(EmitOpCodes.Conv_I4);
        il.Emit(EmitOpCodes.Ret);
        return (Func<int>)dm.CreateDelegate(typeof(Func<int>));
    }

    private static Action<object> CompileStaticObjectAction(MethodInfo method, Type paramType)
    {
        var dm = new DynamicMethod(
            "Cal_StaticAct_" + method.Name,
            typeof(void),
            new[] { typeof(object) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, paramType);
        il.Emit(EmitOpCodes.Call, method);
        il.Emit(EmitOpCodes.Ret);
        return (Action<object>)dm.CreateDelegate(typeof(Action<object>));
    }

    private static Action<object> CompileInstanceVoidAction(Type ownerType, MethodInfo method)
    {
        var dm = new DynamicMethod(
            "Cal_InstVoid_" + method.Name,
            typeof(void),
            new[] { typeof(object) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, ownerType);
        il.Emit(EmitOpCodes.Callvirt, method);
        il.Emit(EmitOpCodes.Ret);
        return (Action<object>)dm.CreateDelegate(typeof(Action<object>));
    }

    private static Action<object, TArg> CompileInstanceObjectArgAction<TArg>(
        Type ownerType, MethodInfo method, Type argType)
    {
        var dm = new DynamicMethod(
            "Cal_InstArg_" + method.Name,
            typeof(void),
            new[] { typeof(object), typeof(TArg) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, ownerType);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Callvirt, method);
        il.Emit(EmitOpCodes.Ret);
        return (Action<object, TArg>)dm.CreateDelegate(typeof(Action<object, TArg>));
    }

    private static Action<object, Effect> CompileInstanceObjectArgAction(
        Type ownerType, MethodInfo method, Type argType) =>
        CompileInstanceObjectArgAction<Effect>(ownerType, method, argType);

    private static Func<object, T?> CompileInstanceRefFieldGetter<T>(Type ownerType, FieldInfo field) where T : class
    {
        var dm = new DynamicMethod(
            "Cal_InstField_" + field.Name,
            typeof(T),
            new[] { typeof(object) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, ownerType);
        il.Emit(EmitOpCodes.Ldfld, field);
        il.Emit(EmitOpCodes.Ret);
        return (Func<object, T?>)dm.CreateDelegate(typeof(Func<object, T?>));
    }

    private static Func<object, T?> CompileInstanceRefGetter<T>(Type ownerType, MethodInfo getter) where T : class
    {
        var dm = new DynamicMethod(
            "Cal_InstRef_" + getter.Name,
            typeof(T),
            new[] { typeof(object) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, ownerType);
        il.Emit(EmitOpCodes.Callvirt, getter);
        il.Emit(EmitOpCodes.Ret);
        return (Func<object, T?>)dm.CreateDelegate(typeof(Func<object, T?>));
    }

    private static Action<Action<Matrix>, int, BlendState?> CompileAddPixelatedDrawer(
        MethodInfo method, Type drawLayerType)
    {
        var dm = new DynamicMethod(
            "Cal_AddPixelatedDrawer",
            typeof(void),
            new[] { typeof(Action<Matrix>), typeof(int), typeof(BlendState) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Ldarg_2);
        il.Emit(EmitOpCodes.Call, method);
        il.Emit(EmitOpCodes.Ret);
        return (Action<Action<Matrix>, int, BlendState?>)dm.CreateDelegate(typeof(Action<Action<Matrix>, int, BlendState?>));
    }

    private static Action<object, bool, int> CompileSpawnParticle(
        MethodInfo spawnMethod, Type particleType, Type drawLayerType)
    {
        Type nullableLayer = typeof(Nullable<>).MakeGenericType(drawLayerType);
        ConstructorInfo nullableCtor = nullableLayer.GetConstructor(new[] { drawLayerType })!;

        var dm = new DynamicMethod(
            "Cal_SpawnParticle",
            typeof(void),
            new[] { typeof(object), typeof(bool), typeof(int) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, particleType);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Ldarg_2);
        il.Emit(EmitOpCodes.Newobj, nullableCtor);
        il.Emit(EmitOpCodes.Call, spawnMethod);
        il.Emit(EmitOpCodes.Ret);
        return (Action<object, bool, int>)dm.CreateDelegate(typeof(Action<object, bool, int>));
    }

    private static DynamicMethod? CompileStepAndCheckParticleDeadMethod(Type particleType)
    {
        FieldInfo? posF = particleType.GetField("Position", AnyFlags);
        FieldInfo? velF = particleType.GetField("Velocity", AnyFlags);
        FieldInfo? timeF = particleType.GetField("Time", AnyFlags);
        FieldInfo? lifeF = particleType.GetField("Lifetime", AnyFlags);
        PropertyInfo? setLifeP = particleType.GetProperty("SetLifetime", AnyFlags);
        MethodInfo? updateM = particleType.GetMethod("Update", AnyFlags, null, Type.EmptyTypes, null);
        MethodInfo? vecAdd = typeof(Vector2).GetMethod("op_Addition", new[] { typeof(Vector2), typeof(Vector2) });
        if (posF is null || velF is null || timeF is null || lifeF is null ||
            setLifeP?.GetGetMethod(true) is null || updateM is null || vecAdd is null)
        {
            return null;
        }

        var dm = new DynamicMethod(
            "Cal_StepAndCheckParticleDead",
            typeof(bool),
            new[] { typeof(object) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        LocalBuilder p = il.DeclareLocal(particleType);
        Label notDead = il.DefineLabel();

        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, particleType);
        il.Emit(EmitOpCodes.Stloc, p);

        // p.Position = p.Position + p.Velocity;
        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Ldfld, posF);
        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Ldfld, velF);
        il.Emit(EmitOpCodes.Call, vecAdd);
        il.Emit(EmitOpCodes.Stfld, posF);

        // p.Time++;
        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Ldfld, timeF);
        il.Emit(EmitOpCodes.Ldc_I4_1);
        il.Emit(EmitOpCodes.Add);
        il.Emit(EmitOpCodes.Stfld, timeF);

        // p.Update();
        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Callvirt, updateM);

        // return p.Time >= p.Lifetime && p.SetLifetime;
        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Ldfld, timeF);
        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Ldfld, lifeF);
        il.Emit(EmitOpCodes.Blt_S, notDead);

        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Callvirt, setLifeP.GetGetMethod(true)!);
        il.Emit(EmitOpCodes.Ret);

        il.MarkLabel(notDead);
        il.Emit(EmitOpCodes.Ldc_I4_0);
        il.Emit(EmitOpCodes.Ret);
        return dm;
    }

    private static SetDynamicVbDataDelegate CompileSetDynamicVbData(Type vertexType)
    {
        MethodInfo? genericSetData = null;
        foreach (MethodInfo m in typeof(DynamicVertexBuffer).GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (m.Name != nameof(DynamicVertexBuffer.SetData) || !m.IsGenericMethodDefinition)
            {
                continue;
            }

            ParameterInfo[] ps = m.GetParameters();
            if (ps.Length == 6 &&
                ps[0].ParameterType == typeof(int) &&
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
            throw new MissingMethodException(nameof(DynamicVertexBuffer), nameof(DynamicVertexBuffer.SetData));
        }

        MethodInfo closedSetData = genericSetData.MakeGenericMethod(vertexType);
        var dm = new DynamicMethod(
            "Cal_SetDynamicVbData",
            typeof(void),
            new[] { typeof(DynamicVertexBuffer), typeof(int), typeof(Array), typeof(int), typeof(int), typeof(int), typeof(SetDataOptions) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Ldarg_2);
        il.Emit(EmitOpCodes.Castclass, vertexType.MakeArrayType());
        il.Emit(EmitOpCodes.Ldarg_3);
        il.Emit(EmitOpCodes.Ldarg_S, (byte)4);
        il.Emit(EmitOpCodes.Ldarg_S, (byte)5);
        il.Emit(EmitOpCodes.Ldarg_S, (byte)6);
        il.Emit(EmitOpCodes.Callvirt, closedSetData);
        il.Emit(EmitOpCodes.Ret);
        return (SetDynamicVbDataDelegate)dm.CreateDelegate(typeof(SetDynamicVbDataDelegate));
    }

    private static Action<object>? GetOrCompileQueueClear(Type collectionType)
    {
        if (ReferenceEquals(_cachedQueueClearType, collectionType))
        {
            return _cachedQueueClear;
        }

        if (!QueueClearCache.TryGetValue(collectionType, out Action<object>? compiled))
        {
            MethodInfo? clearM = collectionType.GetMethod("Clear", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
            if (clearM is not null)
            {
                var dm = new DynamicMethod(
                    $"CalamityQueueClear_{collectionType.Name}",
                    typeof(void),
                    new[] { typeof(object) },
                    typeof(CalamityPerfPatch).Module,
                    skipVisibility: true);
                ILGenerator il = dm.GetILGenerator();
                il.Emit(EmitOpCodes.Ldarg_0);
                il.Emit(EmitOpCodes.Castclass, collectionType);
                il.Emit(EmitOpCodes.Callvirt, clearM);
                il.Emit(EmitOpCodes.Ret);
                compiled = (Action<object>)dm.CreateDelegate(typeof(Action<object>));
            }

            QueueClearCache[collectionType] = compiled;
        }

        _cachedQueueClearType = collectionType;
        _cachedQueueClear = compiled;
        return compiled;
    }
}
