using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Safe reflection bridge for InnoVault's render-handle capture pipeline and scenario takeovers.
/// Installed first in <see cref="PerfPatchManager"/> so downstream performance patches can inspect
/// InnoVault runtime state without disabling mobile fast paths when InnoVault is idle, and cleanly
/// cleared on mod unload so mod AssemblyLoadContexts can collect.
/// </summary>
internal static class InnoVaultPerfInspector
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    internal const string FilterBeginCaptureSource =
        "InnoVault:InnoVault.RenderHandles.RenderHandleLoader.FilterManager_BeginCapture";
    internal const string FilterEndCaptureSource =
        "InnoVault:InnoVault.RenderHandles.RenderHandleLoader.FilterManager_EndCapture";
    internal const string UnderworldBackgroundHookSource =
        "InnoVault:InnoVault.RenderHandles.RenderHandleLoader.UnderworldBackgroundHook";
    internal const string ScenariosPrefix =
        "InnoVault:InnoVault.Scenarios.";
    internal const string UnderworldLightTakeoverPrefix =
        "InnoVault:InnoVault.Scenarios.UnderworldLightTakeover.";
    internal const string DrawBlackTakeoverPrefix =
        "InnoVault:InnoVault.Scenarios.DrawBlackTakeover.";

    private static bool _canInspectCapture;
    private static Action? _keepCaptureAlive;
    private static Func<bool>? _getForceScreenCapture;
    private static Func<IList>? _getRenderHandleInstances;
    private static Func<object, bool>? _getHandleRequireCapture;
    private static Func<object, bool>? _getHandleActive;
    private static Func<object, int>? _getHandleIgnoreBug;

    private static bool _canInspectScenarios;
    private static Func<bool>? _getInScenarioStage;
    private static Func<bool>? _getEnvironmentAny;
    private static Func<bool>? _getHideUnderworldLight;
    private static Func<bool>? _getHideUnderworldBackground;
    private static Func<bool>? _getFullRangeBlackout;

    internal static bool CanInspectCapture => _canInspectCapture;
    internal static bool CanInspectScenarios => _canInspectScenarios;

    internal static IReadOnlyList<IDisposable> Install()
    {
        ResetState();
        DecoupledWorldScalePatch.InvalidateEndCaptureInspection();

        if (!ModLoader.TryGetMod("InnoVault", out Mod? vault) || vault.Code is null)
        {
            return Array.Empty<IDisposable>();
        }

        Assembly code = vault.Code;
        bool captureOk = TryBindCaptureInspector(code, out int totalHandles, out List<string> captureHandleNames);
        bool scenarioOk = TryBindScenarioInspector(code);

        if (!captureOk && !scenarioOk)
        {
            ResetState();
            return Array.Empty<IDisposable>();
        }

        string handleSummary = captureHandleNames.Count > 0
            ? string.Join(", ", captureHandleNames)
            : "none";
        Console.WriteLine(
            $"[MobilePerfInnoVault] Ready: capture={(captureOk ? "on" : "off")} " +
            $"(handles={totalHandles}, requireCapture={captureHandleNames.Count} [{handleSummary}]), " +
            $"scenarios={(scenarioOk ? "on" : "off")}.");

        return new IDisposable[] { new StateResetDisposable() };
    }

    internal static bool IsOnlyKeepCaptureAlive(Action? onPostDraw) =>
        IsOnlyKeepCaptureAlive(onPostDraw, _keepCaptureAlive);

    internal static bool IsOnlyKeepCaptureAlive(Action? onPostDraw, Action? keepCaptureAlive)
    {
        if (onPostDraw is null)
        {
            return true;
        }

        return keepCaptureAlive is not null && ReferenceEquals(onPostDraw, keepCaptureAlive);
    }

    internal static bool HasActiveScreenCapture()
    {
        if (!_canInspectCapture)
        {
            return true;
        }

        try
        {
            if (_getForceScreenCapture!())
            {
                return true;
            }

            IList? instances = _getRenderHandleInstances!();
            if (instances is null)
            {
                return false;
            }

            Func<object, int> getIgnoreBug = _getHandleIgnoreBug!;
            Func<object, bool> getRequireCapture = _getHandleRequireCapture!;
            Func<object, bool> getActive = _getHandleActive!;
            for (int i = 0; i < instances.Count; i++)
            {
                object? handle = instances[i];
                if (handle is null)
                {
                    continue;
                }

                if (getIgnoreBug(handle) <= 0 && getRequireCapture(handle) && getActive(handle))
                {
                    return true;
                }
            }

            return false;
        }
        catch
        {
            return true;
        }
    }

    internal static bool IsScenarioEnvironmentActive()
    {
        if (!_canInspectScenarios)
        {
            return true;
        }

        try
        {
            return _getInScenarioStage!() ||
                _getEnvironmentAny!() ||
                _getHideUnderworldLight!() ||
                _getHideUnderworldBackground!() ||
                _getFullRangeBlackout!();
        }
        catch
        {
            return true;
        }
    }

    internal static bool HideUnderworldLight()
    {
        if (!_canInspectScenarios)
        {
            return false;
        }

        try
        {
            return _getHideUnderworldLight!();
        }
        catch
        {
            return false;
        }
    }

    private static bool TryBindCaptureInspector(Assembly code, out int totalHandles, out List<string> captureHandleNames)
    {
        totalHandles = 0;
        captureHandleNames = new List<string>();
        try
        {
            Type? loaderType = code.GetType("InnoVault.RenderHandles.RenderHandleLoader", false);
            Type? handleType = code.GetType("InnoVault.RenderHandles.RenderHandle", false);
            if (loaderType is null || handleType is null)
            {
                return false;
            }

            FieldInfo? keepAliveField = loaderType.GetField("KeepCaptureAlive", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            FieldInfo? forceCaptureField = loaderType.GetField("forceScreenCapture", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            PropertyInfo? instancesProp = handleType.GetProperty("Instances", BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            PropertyInfo? requireProp = handleType.GetProperty("RequireScreenCapture", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            PropertyInfo? activeProp = handleType.GetProperty("Active", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            FieldInfo? ignoreBugField = FindInstanceField(handleType, "ignoreBug");

            if (keepAliveField?.GetValue(null) is not Action keepAlive ||
                forceCaptureField?.FieldType != typeof(bool) ||
                instancesProp?.GetMethod is null ||
                !typeof(IList).IsAssignableFrom(instancesProp.PropertyType) ||
                requireProp?.GetMethod is null || requireProp.PropertyType != typeof(bool) ||
                activeProp?.GetMethod is null || activeProp.PropertyType != typeof(bool) ||
                ignoreBugField?.FieldType != typeof(int))
            {
                return false;
            }

            ParameterExpression objParam = Expression.Parameter(typeof(object), "handle");
            UnaryExpression typed = Expression.Convert(objParam, handleType);

            _keepCaptureAlive = keepAlive;
            _getForceScreenCapture = Expression.Lambda<Func<bool>>(Expression.Field(null, forceCaptureField)).Compile();
            _getRenderHandleInstances = Expression.Lambda<Func<IList>>(
                Expression.Convert(Expression.Property(null, instancesProp), typeof(IList))).Compile();
            _getHandleRequireCapture = Expression.Lambda<Func<object, bool>>(
                Expression.Property(typed, requireProp), objParam).Compile();
            _getHandleActive = Expression.Lambda<Func<object, bool>>(
                Expression.Property(typed, activeProp), objParam).Compile();
            _getHandleIgnoreBug = Expression.Lambda<Func<object, int>>(
                Expression.Field(typed, ignoreBugField), objParam).Compile();
            _canInspectCapture = true;

            IList? instances = _getRenderHandleInstances();
            if (instances is not null)
            {
                totalHandles = instances.Count;
                for (int i = 0; i < instances.Count; i++)
                {
                    object? handle = instances[i];
                    if (handle is null) continue;
                    try
                    {
                        if (_getHandleRequireCapture(handle))
                        {
                            captureHandleNames.Add(handle.GetType().FullName ?? handle.GetType().Name);
                        }
                    }
                    catch
                    {
                        captureHandleNames.Add((handle.GetType().FullName ?? handle.GetType().Name) + "(err)");
                    }
                }
            }

            return true;
        }
        catch
        {
            _canInspectCapture = false;
            _keepCaptureAlive = null;
            _getForceScreenCapture = null;
            _getRenderHandleInstances = null;
            _getHandleRequireCapture = null;
            _getHandleActive = null;
            _getHandleIgnoreBug = null;
            return false;
        }
    }

    private static bool TryBindScenarioInspector(Assembly code)
    {
        try
        {
            Type? runtimeType = code.GetType("InnoVault.Scenarios.ScenarioRuntime", false);
            Type? drawRulesType = code.GetType("InnoVault.Scenarios.ScenarioDrawRules", false);
            if (runtimeType is null || drawRulesType is null)
            {
                return false;
            }

            PropertyInfo? inStageProp = runtimeType.GetProperty("InScenarioStage", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            PropertyInfo? envProp = runtimeType.GetProperty("Environment", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            PropertyInfo? envAnyProp = envProp?.PropertyType.GetProperty("Any", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            PropertyInfo? hideLightProp = drawRulesType.GetProperty("HideUnderworldLight", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            PropertyInfo? hideBgProp = drawRulesType.GetProperty("HideUnderworldBackground", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? fullBlackoutMethod = drawRulesType.GetMethod("FullRangeBlackout", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);

            if (inStageProp?.GetMethod is null || inStageProp.PropertyType != typeof(bool) ||
                envProp?.GetMethod is null || envAnyProp?.GetMethod is null || envAnyProp.PropertyType != typeof(bool) ||
                hideLightProp?.GetMethod is null || hideLightProp.PropertyType != typeof(bool) ||
                hideBgProp?.GetMethod is null || hideBgProp.PropertyType != typeof(bool) ||
                fullBlackoutMethod is null || fullBlackoutMethod.ReturnType != typeof(bool))
            {
                return false;
            }

            ParameterExpression envVar = Expression.Variable(envProp.PropertyType, "env");
            BlockExpression envAnyExpr = Expression.Block(
                new[] { envVar },
                Expression.Assign(envVar, Expression.Property(null, envProp)),
                Expression.AndAlso(
                    Expression.NotEqual(envVar, Expression.Constant(null, envProp.PropertyType)),
                    Expression.Property(envVar, envAnyProp)));

            _getInScenarioStage = Expression.Lambda<Func<bool>>(Expression.Property(null, inStageProp)).Compile();
            _getEnvironmentAny = Expression.Lambda<Func<bool>>(envAnyExpr).Compile();
            _getHideUnderworldLight = Expression.Lambda<Func<bool>>(Expression.Property(null, hideLightProp)).Compile();
            _getHideUnderworldBackground = Expression.Lambda<Func<bool>>(Expression.Property(null, hideBgProp)).Compile();
            _getFullRangeBlackout = Expression.Lambda<Func<bool>>(Expression.Call(null, fullBlackoutMethod)).Compile();
            _canInspectScenarios = true;
            return true;
        }
        catch
        {
            _canInspectScenarios = false;
            _getInScenarioStage = null;
            _getEnvironmentAny = null;
            _getHideUnderworldLight = null;
            _getHideUnderworldBackground = null;
            _getFullRangeBlackout = null;
            return false;
        }
    }

    private static FieldInfo? FindInstanceField(Type type, string name)
    {
        for (Type? t = type; t is not null; t = t.BaseType)
        {
            FieldInfo? f = t.GetField(name, BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (f is not null)
            {
                return f;
            }
        }
        return null;
    }

    private static void ResetState()
    {
        _canInspectCapture = false;
        _keepCaptureAlive = null;
        _getForceScreenCapture = null;
        _getRenderHandleInstances = null;
        _getHandleRequireCapture = null;
        _getHandleActive = null;
        _getHandleIgnoreBug = null;

        _canInspectScenarios = false;
        _getInScenarioStage = null;
        _getEnvironmentAny = null;
        _getHideUnderworldLight = null;
        _getHideUnderworldBackground = null;
        _getFullRangeBlackout = null;

        DecoupledWorldScalePatch.InvalidateEndCaptureInspection();
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
