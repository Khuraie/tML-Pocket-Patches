using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

namespace MobileLauncher.Patches.Touch;

// Matches MouseSource in jni_entry.cpp. Only Android events can select a physical
// device on Android, even when CoreCLR identifies the host as Linux.
internal enum MouseSource { Touch, Absolute, AbsoluteChanged, Relative, Keyboard, Desktop }

internal readonly record struct HardwareMouse(MouseSource Source, float X, float Y, int Buttons)
{
    [DllImport("main", EntryPoint = "tml_pocket_read_surface_mouse")]
    private static extern MouseSource ReadSurfaceMouse(out float x, out float y, out int buttons);

    private static bool bridgeAvailable = true;

    internal static HardwareMouse Read()
    {
        if (bridgeAvailable)
        {
            try
            {
                var source = ReadSurfaceMouse(out float x, out float y, out int buttons);
                return new(source, x, y, buttons);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                bridgeAvailable = false;
            }
        }
        return OperatingSystem.IsAndroid() || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANDROID_ROOT"))
            ? default : new(MouseSource.Desktop, 0, 0, 0);
    }

    internal bool WantsPointer(bool gamepad) => Source == MouseSource.AbsoluteChanged
        || !gamepad && Source != MouseSource.Touch;

    // Vanilla MouseInput applies RawMouseScale. Convert Android's view-relative
    // position back to FNA units once and keep all five physical buttons together.
    internal MouseState Snapshot(MouseState raw, int width, int height, Vector2 scale)
    {
        if (Source is MouseSource.Relative or MouseSource.Desktop) return raw;
        if (Source == MouseSource.Keyboard)
            return new MouseState(raw.X, raw.Y, raw.ScrollWheelValue, default, default, default, default, default);

        int buttons = Buttons;
        ButtonState Button(int mask) => (buttons & mask) != 0 ? ButtonState.Pressed : ButtonState.Released;
        return new MouseState(RawCoordinate(X * Math.Max(0, width - 1), scale.X),
            RawCoordinate(Y * Math.Max(0, height - 1), scale.Y), raw.ScrollWheelValue,
            Button(1), Button(4), Button(2), Button(8), Button(16));
    }

    internal static int RawCoordinate(float position, float scale) =>
        (int)MathF.Round(position / (scale > 0 ? scale : 1));
}
