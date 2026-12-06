using System.Reflection;
using Microsoft.Xna.Framework.Graphics;
using MobileLauncher.Bootstrap.Compatibility;
using MobileLauncher.Bootstrap.Platform;
using MobileLauncher.Patches.Rendering;
using MonoMod.RuntimeDetour;

namespace MobileLauncher.Patches;

/// <summary>Owns only the allowlisted adapters shipped in the APK, never imported patch DLLs.</summary>
public sealed class PatchSession : IDisposable
{
    private delegate void PresentHook(Action<GraphicsDevice> original, GraphicsDevice device);

    private readonly List<IDisposable> hooks = new();

    public static IDisposable Initialize(Assembly game, IAndroidBridge bridge)
    {
        var session = new PatchSession();
        try
        {
            Touch.TouchInputPatch.Apply(session.hooks, game);
            Compatibility.ConsoleCompatibility.Install(session.hooks);
            Compatibility.ItemStackFontFallback.Install(session.hooks);
            FrameStatistics.Publish();
            session.InstallRendering(bridge);
            var enabled = (Environment.GetEnvironmentVariable("TML_MOBILE_PATCHES") ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            // The frame timing lifecycle must wrap hosting's lifecycle during reloads.
            if (Hosting.Patcher.Initialize(IntPtr.Zero, 0) != 0)
                bridge.ShowToast("联机托管补丁安装失败，已回退为普通客户端");
            int frameRateCap = Environment.GetEnvironmentVariable("TML_GAME_FRAME_RATE_CAP") switch
            {
                "0" => 0,
                "120" => 120,
                null when enabled.Contains("mobile-framerate") => 120,
                _ => 60,
            };
            bridge.SetTargetFrameRate(60);
            FrameRate.Patcher.AttachBridge(bridge, frameRateCap);
            if (frameRateCap != 60 && FrameRate.Patcher.Initialize(IntPtr.Zero, 0) != 0)
                bridge.ShowToast("高帧率补丁安装失败，已回退为原生帧率");
            bool enableGcTuning = enabled.Contains("mobile-perf-gc") || IsTruthyEnv("TML_PERF_GC_TUNING");
            if (enableGcTuning && Performance.GcTuningPatch.Initialize() != 0)
                Console.WriteLine("[MobilePatches] GC tuning patch initialization failed; continuing with default GC behavior.");
            bool enablePerfSuite = enabled.Contains("mobile-perf") || IsTruthyEnv("TML_PERF_SUITE");
            if (Performance.PerfPatchManager.Initialize(bridge, enablePerfSuite) != 0)
                Console.WriteLine("[MobilePatches] Performance patch suite initialization failed; continuing with defaults.");
            if (Performance.AdpfPatch.Initialize(bridge) != 0)
                Console.WriteLine("[MobilePatches] ADPF bridge patch initialization failed; continuing without ADPF hooks.");
            Console.WriteLine($"[MobilePatches] Ready; required=touch,fullscreen,console,resources,hosting; optional={string.Join(',', enabled)}; gcTuning={(enableGcTuning ? "on" : "off")}; perfSuite={(enablePerfSuite ? "on" : "off")}.");
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private void InstallRendering(IAndroidBridge bridge)
    {
        var firstFrame = new FirstFrameSignal(bridge.HideStartupStatus);
        Action<int> reportFrameRate = bridge.ReportFrameRate;
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
        // The overload with GraphicsAdapter owns the reset.
        var reset = typeof(GraphicsDevice).GetMethod("Reset", flags, null,
            new[] { typeof(PresentationParameters), typeof(GraphicsAdapter) }, null)!;
        hooks.Add(new RuntimeMethodHook(reset, (args, next) =>
        {
            var parameters = (PresentationParameters)args[1];
            FullscreenPresentPatch.ResetPrefix(parameters, bridge);
            return next();
        }));
        // FNA's Game.EndDraw calls the parameterless overload directly; it does
        // not delegate to Present(Rectangle?, Rectangle?, IntPtr).
        var present = typeof(GraphicsDevice).GetMethod("Present", flags, null, Type.EmptyTypes, null)!;
        hooks.Add(new Hook(present, (PresentHook)((original, device) =>
        {
            Performance.AdpfPatch.OnBeforePresent(bridge);
            if (FullscreenPresentPatch.PresentPrefix(device, bridge, out bool presented))
            {
                original(device);
                presented = true;
            }
            if (presented)
            {
                FrameRate.Patcher.PaceStockFrames(bridge);
                FrameStatistics.AfterPresent(reportFrameRate);
                firstFrame.AfterPresent(() => null);
            }
        })));
    }

    public void Dispose()
    {
        FrameStatistics.Unpublish();
        Performance.AdpfPatch.Shutdown();
        Performance.PerfPatchManager.Shutdown();
        Performance.GcTuningPatch.Shutdown();
        FrameRate.Patcher.Shutdown();
        Hosting.Patcher.Shutdown();
        for (int index = hooks.Count - 1; index >= 0; index--) hooks[index].Dispose();
        hooks.Clear();
    }

    private static bool IsTruthyEnv(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.Equals(value, "1", StringComparison.Ordinal) ||
            string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }
}
