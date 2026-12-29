using System.Collections;
using System.Reflection;
using Microsoft.Xna.Framework.Graphics;

namespace MobileLauncher.Patches.Performance;

internal static partial class LuminancePerfPatch
{
    // =========================================================================
    // 1. Global RasterizerState singleton corruption fix
    // =========================================================================

    private static bool TryFixRasterizerSingletons(Assembly asm)
    {
        try
        {
            // Restore FNA's shared mutable RasterizerState singletons in case Luminance already mutated them.
            RasterizerState.CullNone.ScissorTestEnable = false;
            RasterizerState.CullClockwise.ScissorTestEnable = false;
            RasterizerState.CullCounterClockwise.ScissorTestEnable = false;

            Type? utilType = asm.GetType("Luminance.Common.Utilities.Utilities");
            if (utilType is null)
            {
                return false;
            }

            FieldInfo? cwField = utilType.GetField("cullClockwiseAndScreen", AnyFlags);
            FieldInfo? ccwField = utilType.GetField("cullCounterclockwiseAndScreen", AnyFlags);
            FieldInfo? noneField = utilType.GetField("cullOnlyScreen", AnyFlags);
            if (cwField?.FieldType != typeof(RasterizerState) ||
                ccwField?.FieldType != typeof(RasterizerState) ||
                noneField?.FieldType != typeof(RasterizerState))
            {
                return false;
            }

            cwField.SetValue(null, IsolatedCullClockwiseScreen);
            ccwField.SetValue(null, IsolatedCullCounterClockwiseScreen);
            noneField.SetValue(null, IsolatedCullNoneScreen);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLuminance] rasterIsolate skipped: {ex.Message}");
            return false;
        }
    }

    private static void TryBindScreenModifierInspector(Assembly asm)
    {
        try
        {
            Type? smType = asm.GetType("Luminance.Core.Graphics.ScreenModifierManager");
            Type? csType = asm.GetType("Luminance.Core.Cutscenes.CutsceneManager");
            Type? shaderMgrType = asm.GetType("Luminance.Core.Graphics.ShaderManager");
            Type? filterType = asm.GetType("Luminance.Core.Graphics.ManagedScreenFilter");
            if (smType is null || csType is null || shaderMgrType is null || filterType is null)
            {
                return;
            }

            FieldInfo? modsField = smType.GetField("screenModifiers", AnyFlags);
            MethodInfo? anyActiveGet = csType.GetProperty("AnyActive", AnyFlags)?.GetGetMethod(true);
            FieldInfo? filtersField = shaderMgrType.GetField("filters", AnyFlags);
            MethodInfo? opacityGet = filterType.GetProperty("Opacity", AnyFlags)?.GetGetMethod(true);
            if (modsField is null || anyActiveGet is null || filtersField is null || opacityGet is null)
            {
                return;
            }

            _getScreenModifiersList = EmitStaticFieldGetter<ICollection?>(modsField);
            _getCutsceneAnyActive = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), anyActiveGet);
            _getFiltersDict ??= EmitStaticFieldGetter<IDictionary?>(filtersField);
            _getScreenFilterOpacity ??= EmitInstanceMethodFunc<float>(filterType, opacityGet);
            _screenModifierInspectorReady = true;
        }
        catch
        {
            _screenModifierInspectorReady = false;
        }
    }
}
