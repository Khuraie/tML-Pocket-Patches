using System.Collections;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;

namespace MobileLauncher.Patches.Performance;

internal static partial class LuminancePerfPatch
{
    // =========================================================================
    // 3. RenderTargetManager & ManagedRenderTarget leak + resize + flush fixes
    // =========================================================================

    private static bool TryInstallRenderTargetFixes(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? rtmType = asm.GetType("Luminance.Core.Graphics.RenderTargetManager");
            Type? rtType = asm.GetType("Luminance.Core.Graphics.ManagedRenderTarget");
            if (rtmType is null || rtType is null)
            {
                return false;
            }

            MethodInfo? targetGetter = rtType.GetProperty("Target", AnyFlags)?.GetGetMethod(true);
            MethodInfo? isUninitGetter = rtType.GetProperty("IsUninitialized", AnyFlags)?.GetGetMethod(true);
            MethodInfo? setDisposed = rtType.GetProperty("IsDisposed", AnyFlags)?.GetSetMethod(true);
            MethodInfo? shouldResetGetter = rtType.GetProperty("ShouldResetUponScreenResize", AnyFlags)?.GetGetMethod(true);
            MethodInfo? waitingGetter = rtType.GetProperty("WaitingForFirstInitialization", AnyFlags)?.GetGetMethod(true);
            MethodInfo? subjectGcGetter = rtType.GetProperty("SubjectToGarbageCollection", AnyFlags)?.GetGetMethod(true);
            MethodInfo? timeGetter = rtType.GetProperty("TimeSinceLastUsage", AnyFlags)?.GetGetMethod(true);
            MethodInfo? timeSetter = rtType.GetProperty("TimeSinceLastUsage", AnyFlags)?.GetSetMethod(true);
            MethodInfo? recreateMethod = rtType.GetMethod("Recreate", AnyFlags, null, new[] { typeof(int), typeof(int) }, null);

            MethodInfo? handleUpdate = rtmType.GetMethod("HandleTargetUpdateLoop", AnyFlags);
            MethodInfo? resizeTargets = rtmType.GetMethod("ResizeScreenSizedTargets", AnyFlags);
            FieldInfo? targetsField = rtmType.GetField("ManagedTargets", AnyFlags);
            FieldInfo? updateEventField = rtmType.GetField("RenderTargetUpdateLoopEvent", AnyFlags);

            if (targetGetter is null || isUninitGetter is null || setDisposed is null ||
                shouldResetGetter is null || waitingGetter is null || subjectGcGetter is null ||
                timeGetter is null || timeSetter is null || recreateMethod is null ||
                handleUpdate is null || resizeTargets is null || targetsField is null || updateEventField is null)
            {
                return false;
            }

            if (targetsField.GetValue(null) is not IList targetsList)
            {
                return false;
            }

            _getRtIsUninitialized = EmitInstanceMethodFunc<bool>(rtType, isUninitGetter);
            _setRtIsDisposed = EmitInstanceAction<bool>(rtType, setDisposed);
            _getRtShouldReset = EmitInstanceMethodFunc<bool>(rtType, shouldResetGetter);
            _getRtWaitingForFirstInit = EmitInstanceMethodFunc<bool>(rtType, waitingGetter);
            _getRtSubjectToGc = EmitInstanceMethodFunc<bool>(rtType, subjectGcGetter);
            _getRtTimeSinceLastUsage = EmitInstanceMethodFunc<int>(rtType, timeGetter);
            _setRtTimeSinceLastUsage = EmitInstanceAction<int>(rtType, timeSetter);
            _recreateRt = EmitInstanceAction2<int, int>(rtType, recreateMethod);
            _managedTargetsList = targetsList;
            _rtUpdateEventField = updateEventField;
            _invokeRtUpdateEvent = EmitVoidDelegateInvoker(updateEventField.FieldType);

            created.Add(new Hook(targetGetter, (GetTargetHook)OnManagedRtGetTarget, order));
            created.Add(new Hook(handleUpdate, (HandleRtUpdateHook)OnHandleTargetUpdateLoop, order));
            created.Add(new Hook(resizeTargets, (ResizeRtHook)OnResizeScreenSizedTargets, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] rtFix skipped: {ex.Message}");
            return false;
        }
    }

    private static RenderTarget2D OnManagedRtGetTarget(Func<object, RenderTarget2D> orig, object self)
    {
        bool wasUninit = _getRtIsUninitialized!(self);
        RenderTarget2D rt = orig(self);
        if (wasUninit)
        {
            // Luminance forgets to clear IsDisposed after lazy recreation, causing permanent GPU VRAM leaks.
            _setRtIsDisposed!(self, false);
        }

        return rt;
    }

    private static void OnHandleTargetUpdateLoop(Action<object, GameTime> orig, object self, GameTime gameTime)
    {
        Delegate? updateEvent = _rtUpdateEventField?.GetValue(null) as Delegate;
        if (updateEvent is not null)
        {
            GraphicsDevice gd = Main.instance.GraphicsDevice;
            Action<Delegate> invokeRt = _invokeRtUpdateEvent!;
            if (DeviceRenderTargetCountRef(gd) == 0)
            {
                // Backbuffer is already bound (99.9% of frames): avoid GetRenderTargets() allocation
                // and only reset to backbuffer if a subscriber actually left an RT bound.
                invokeRt(updateEvent);
                if (DeviceRenderTargetCountRef(gd) != 0)
                {
                    gd.SetRenderTarget(null);
                }
            }
            else
            {
                RenderTargetBinding[] saved = gd.GetRenderTargets();
                invokeRt(updateEvent);
                gd.SetRenderTargets(saved);
            }
        }

        IList? targets = _managedTargetsList;
        if (targets is null)
        {
            return;
        }

        int count = targets.Count;
        for (int i = 0; i < count; i++)
        {
            object? t = targets[i];
            if (t is not null && _getRtSubjectToGc!(t) && !_getRtIsUninitialized!(t))
            {
                int age = _getRtTimeSinceLastUsage!(t) + 1;
                _setRtTimeSinceLastUsage!(t, age);
                if (age >= UnusedRenderTargetTimeoutFrames && t is IDisposable disp)
                {
                    disp.Dispose();
                }
            }
        }
    }

    private static void OnResizeScreenSizedTargets(
        Action<object, On_Main.orig_SetDisplayMode, int, int, bool> orig,
        object self,
        On_Main.orig_SetDisplayMode setDisplayOrig,
        int width,
        int height,
        bool fullscreen)
    {
        int oldW = Main.screenWidth;
        int oldH = Main.screenHeight;
        setDisplayOrig(width, height, fullscreen);
        if (Main.screenWidth == oldW && Main.screenHeight == oldH)
        {
            return;
        }

        IList? targets = _managedTargetsList;
        if (targets is null)
        {
            return;
        }

        int count = targets.Count;
        for (int i = 0; i < count; i++)
        {
            object? target = targets[i];
            if (target is not null && _getRtShouldReset!(target) && !_getRtWaitingForFirstInit!(target))
            {
                object captured = target;
                Main.QueueMainThreadAction(() => _recreateRt!(captured, Main.screenWidth, Main.screenHeight));
            }
        }
    }
}
