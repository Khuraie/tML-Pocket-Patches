using System;
using Microsoft.Xna.Framework;

namespace MobileJoystick;

internal static class MobileCalamityLayout
{
	internal const int DifficultyFrameSize = 74;

	internal static Rectangle PanelBounds(Rectangle native, int width, int height, MobileInterfaceRegionLayout entry)
	{
		if (native.Width <= 0 || native.Height <= 0 || width <= 0 || height <= 0) return Rectangle.Empty;
		float scale = Math.Min(entry?.Scale ?? 1f, Math.Min(width / (float)native.Width, height / (float)native.Height));
		int w = Math.Clamp((int)MathF.Round(native.Width * scale), 1, width);
		int h = Math.Clamp((int)MathF.Round(native.Height * scale), 1, height);
		int x = entry == null ? native.X : (int)MathF.Round(entry.CenterX * width) - w / 2;
		int y = entry == null ? native.Y : (int)MathF.Round(entry.CenterY * height) - h / 2;
		return new Rectangle(Math.Clamp(x, 0, width - w), Math.Clamp(y, 0, height - h), w, h);
	}

	internal static Rectangle DifficultyBounds(int width, int height, float uiScale, MobileInterfaceRegionLayout position)
	{
		if (width <= 0 || height <= 0) return Rectangle.Empty;
		var inventory = new MobileInventoryLayout(width, height);
		Rectangle safe = inventory.SafeViewport;
		int size = Math.Clamp((int)MathF.Round(DifficultyFrameSize * Math.Min(uiScale, inventory.Scale)), 1, Math.Min(safe.Width, safe.Height));
		// Center the indicator in the top gap between ammo and recipes on the reference inventory screen.
		Point anchor = new((int)MathF.Round(width * (1384f / 2400f)), (int)MathF.Round(height * (62f / 1080f)));
		int x = Math.Clamp(anchor.X - size / 2, safe.Left, safe.Right - size);
		int y = Math.Clamp(anchor.Y - size / 2, safe.Top, safe.Bottom - size);
		var defaults = new Rectangle(x, y, size, size);
		return MobileInterfaceLayoutProfile.Transform(position, defaults, defaults, new Rectangle(0, 0, width, height), safe);
	}
}
