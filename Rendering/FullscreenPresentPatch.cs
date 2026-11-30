using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MobileLauncher.Bootstrap.Platform;
using Terraria;

namespace MobileLauncher.Patches.Rendering;

internal static class FullscreenPresentPatch
{
    private readonly record struct PresentSizes(
        Point Surface, Point Backbuffer, Point Viewport, Point Preferred, Point Screen,
        Point? ScreenTarget, Point? TileTarget);

    private static PresentSizes? _lastPresentSizes;
    private static int _presentLogCount;

    internal static bool SynchronizeDrawableSize(IntPtr window, int width, int height)
    {
        if (window == IntPtr.Zero || width <= 0 || height <= 0)
            return false;

        SDL2.SDL.SDL_GL_GetDrawableSize(window, out int oldWidth, out int oldHeight);
        if (oldWidth == width && oldHeight == height)
            return false;

        // Android SDL2 reports its logical window size as the GL drawable size.
        // FNA3D must see the real Surface size to allocate a scaling backbuffer.
        SDL2.SDL.SDL_SetWindowSize(window, width, height);
        SDL2.SDL.SDL_GL_GetDrawableSize(window, out int newWidth, out int newHeight);
        bool changed = newWidth != oldWidth || newHeight != oldHeight;
        if (changed)
            Console.WriteLine($"[TModLoaderFullscreenPatch] SDL drawable synchronized: {oldWidth}x{oldHeight} -> {newWidth}x{newHeight}.");
        return changed;
    }

    private static bool TryGetTargetSurfaceSize(IAndroidBridge bridge, out int width, out int height, out bool isEgl)
    {
        if (EglSurfaceSize.TryGetCurrentSurfaceSize(out width, out height))
        {
            isEgl = true;
            return true;
        }

        // SDL_GPU Vulkan has no EGL surface; fall back to Android display bounds
        // so SDL window dimensions stay synchronized across scaled backbuffers.
        if (bridge.TryGetDisplaySize(out width, out height) && width > 0 && height > 0)
        {
            isEgl = false;
            return true;
        }

        isEgl = false;
        return false;
    }

    public static void ResetPrefix(PresentationParameters presentationParameters, IAndroidBridge bridge)
    {
        if (SDL2.SDL.SDL_GetCurrentVideoDriver() == "Android" &&
            TryGetTargetSurfaceSize(bridge, out int width, out int height, out _))
        {
            SynchronizeDrawableSize(presentationParameters.DeviceWindowHandle, width, height);
        }
    }

    public static bool PresentPrefix(GraphicsDevice device, IAndroidBridge bridge, out bool presented)
    {
        presented = false;
        try
        {
            if (SDL2.SDL.SDL_GetCurrentVideoDriver() != "Android" ||
                !TryGetTargetSurfaceSize(bridge, out int width, out int height, out bool isEgl))
            {
                return true;
            }

            var parameters = device.PresentationParameters;
            if (SynchronizeDrawableSize(parameters.DeviceWindowHandle, width, height))
            {
                // The initial device or a recreated Surface may precede a managed Reset.
                // Rebuild with the corrected drawable size, then redraw on the next frame.
                device.Reset(parameters);
                _lastPresentSizes = null;
                return false;
            }

            if (_presentLogCount < 20)
            {
                var viewport = device.Viewport;
                var manager = Main.graphics;
                var screenTarget = Main.screenTarget;
                var tileTarget = Main.instance?.tileTarget;
                var sizes = new PresentSizes(
                    new Point(width, height),
                    new Point(parameters.BackBufferWidth, parameters.BackBufferHeight),
                    new Point(viewport.Width, viewport.Height),
                    new Point(manager?.PreferredBackBufferWidth ?? -1, manager?.PreferredBackBufferHeight ?? -1),
                    new Point(Main.screenWidth, Main.screenHeight),
                    screenTarget is null ? null : new Point(screenTarget.Width, screenTarget.Height),
                    tileTarget is null ? null : new Point(tileTarget.Width, tileTarget.Height));
                if (sizes != _lastPresentSizes)
                {
                    _lastPresentSizes = sizes;
                    _presentLogCount++;
                    var scissor = device.ScissorRectangle;
                    Console.WriteLine(
                        $"[TModLoaderFullscreenPatch] Present ({(isEgl ? "EGL" : "SDL_GPU")}) surface={width}x{height}, " +
                        $"backbuffer={parameters.BackBufferWidth}x{parameters.BackBufferHeight}, " +
                        $"viewport={viewport.X},{viewport.Y} {viewport.Width}x{viewport.Height}, " +
                        $"scissor={scissor.Width}x{scissor.Height}, " +
                        $"preferred={sizes.Preferred.X}x{sizes.Preferred.Y}, " +
                        $"screen={sizes.Screen.X}x{sizes.Screen.Y}, " +
                        $"screenTarget={FormatSize(sizes.ScreenTarget)}, tileTarget={FormatSize(sizes.TileTarget)}."
                    );
                }
            }

            if (!isEgl)
            {
                // SDLGPU_SwapBuffers blits fauxBackbufferColorTexture to the acquired Vulkan swapchain size.
                return true;
            }

            device.Present(null, new Rectangle(0, 0, width, height), parameters.DeviceWindowHandle);
            presented = true;
            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[TModLoaderFullscreenPatch] Fullscreen present failed; using FNA default: {ex.Message}");
            return true;
        }
    }

    private static string FormatSize(Point? size) => size is Point value ? $"{value.X}x{value.Y}" : "null";
}
