using System.Collections;
using System.Reflection;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;

namespace MobileLauncher.Patches.Performance;

internal static partial class LuminancePerfPatch
{
    // =========================================================================
    // 8. ScreenShakeSystem.ShakeInfo.None singleton + zero-alloc ModifyScreenPosition
    // =========================================================================

    private static bool TryInstallScreenShakeFix(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? sysType = asm.GetType("Luminance.Core.Graphics.ScreenShakeSystem");
            Type? infoType = sysType?.GetNestedType("ShakeInfo", AnyFlags);
            if (sysType is null || infoType is null)
            {
                return false;
            }

            MethodInfo? noneGetter = infoType.GetProperty("None", AnyFlags)?.GetGetMethod(true);
            MethodInfo? intensityGetter = sysType.GetProperty("OverallShakeIntensity", AnyFlags)?.GetGetMethod(true);
            MethodInfo? modifyScreen = sysType.GetMethod("ModifyScreenPosition", AnyFlags, null, Type.EmptyTypes, null);
            FieldInfo? fShakes = sysType.GetField("shakes", AnyFlags);
            FieldInfo? fRumble = sysType.GetField("universalRumble", AnyFlags);
            FieldInfo? fStrength = infoType.GetField("ShakeStrength", AnyFlags);
            FieldInfo? fDissip = infoType.GetField("ShakeStrengthDissipationIncrement", AnyFlags);
            MethodInfo? applyMethod = infoType.GetMethod("Apply", AnyFlags, null, Type.EmptyTypes, null);

            if (noneGetter is null || intensityGetter is null || modifyScreen is null ||
                fShakes is null || fRumble is null || fStrength is null || fDissip is null || applyMethod is null)
            {
                return false;
            }

            _shakesList = fShakes.GetValue(null) as IList;
            if (_shakesList is null)
            {
                return false;
            }

            _cachedShakeNone = Activator.CreateInstance(infoType);
            if (_cachedShakeNone is null)
            {
                return false;
            }

            _universalRumbleField = fRumble;
            _getShakeStrength = EmitInstanceFieldGetter<float>(infoType, fStrength);
            _setShakeStrength = EmitInstanceFieldSetter<float>(infoType, fStrength);
            _getShakeDissipation = EmitInstanceFieldGetter<float>(infoType, fDissip);
            _applyShake = EmitInstanceVoidCall(infoType, applyMethod);

            // Point idle universalRumble at our cached None singleton so `!= None` stops firing every frame.
            object? currentRumble = fRumble.GetValue(null);
            if (currentRumble is null || _getShakeStrength(currentRumble) <= 0f)
            {
                fRumble.SetValue(null, _cachedShakeNone);
            }

            created.Add(new Hook(noneGetter, (GetShakeNoneHook)OnGetShakeNone, order));
            created.Add(new Hook(intensityGetter, (GetShakeIntensityHook)OnGetOverallShakeIntensity, order));
            created.Add(new Hook(modifyScreen, (VoidInstanceHook)OnModifyScreenPosition, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] shake skipped: {ex.Message}");
            return false;
        }
    }

    private static object OnGetShakeNone(Func<object> orig) => _cachedShakeNone!;

    private static float OnGetOverallShakeIntensity(Func<float> orig)
    {
        IList? list = _shakesList;
        if (list is null || list.Count == 0)
        {
            return 0f;
        }

        float sum = 0f;
        Func<object, float> getStr = _getShakeStrength!;
        for (int i = 0; i < list.Count; i++)
        {
            sum += getStr(list[i]!);
        }

        return sum;
    }

    private static void OnModifyScreenPosition(Action<object> orig, object self)
    {
        IList? shakes = _shakesList;
        object? rumble = _universalRumbleField?.GetValue(null);
        int shakeCount = shakes?.Count ?? 0;
        bool hasRumble = rumble is not null && !ReferenceEquals(rumble, _cachedShakeNone) && _getShakeStrength!(rumble) > 0f;
        if (shakeCount == 0 && !hasRumble)
        {
            return;
        }

        Func<object, float> getStr = _getShakeStrength!;
        Action<object, float> setStr = _setShakeStrength!;
        Func<object, float> getDiss = _getShakeDissipation!;
        Action<object> apply = _applyShake!;

        float totalIntensity = 0f;
        if (shakes is not null && shakeCount > 0)
        {
            int write = 0;
            for (int i = 0; i < shakeCount; i++)
            {
                object s = shakes[i]!;
                if (getStr(s) > 0f)
                {
                    if (write != i) shakes[write] = s;
                    write++;
                }
            }

            for (int i = shakeCount - 1; i >= write; i--)
            {
                shakes.RemoveAt(i);
            }

            for (int i = 0; i < write; i++)
            {
                object s = shakes[i]!;
                apply(s);
                float next = MathHelper.Clamp(getStr(s) - getDiss(s), 0f, 50f);
                setStr(s, next);
                totalIntensity += next;
            }
        }

        if (hasRumble && totalIntensity < getStr(rumble!))
        {
            apply(rumble!);
            shakes?.Clear();
            float next = MathHelper.Clamp(getStr(rumble!) - getDiss(rumble!), 0f, 50f);
            setStr(rumble!, next);
            if (next <= 0f)
            {
                _universalRumbleField!.SetValue(null, _cachedShakeNone);
            }
        }
    }
}
