namespace CodexSwitch;

internal readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
}

internal static class FlyoutPlacement
{
    /// <summary>
    /// Computes physical pixel placement anchored to the system tray icon,
    /// matching Windows 11 native flyouts and Portkey (12 DIP gap from taskbar).
    /// </summary>
    public static PixelRect Calculate(PixelRect icon, PixelRect monitor, PixelRect work, int width, int height, double scale, bool centerOnIcon = true)
    {
        int gap = (int)Math.Round(12 * scale);
        int edge = (int)Math.Round(12 * scale);
        int x = centerOnIcon ? icon.Left + icon.Width / 2 - width / 2 : icon.Left;
        int y = icon.Top - gap - height;
        bool sideTaskbar = false;

        if (work.Top > monitor.Top && icon.Bottom <= work.Top)
        {
            // Top taskbar
            y = icon.Bottom + gap;
        }
        else if (work.Left > monitor.Left && icon.Right <= work.Left)
        {
            // Left taskbar
            sideTaskbar = true;
            x = icon.Right + gap;
            y = icon.Top + icon.Height / 2 - height / 2;
        }
        else if (work.Right < monitor.Right && icon.Left >= work.Right)
        {
            // Right taskbar
            sideTaskbar = true;
            x = icon.Left - gap - width;
            y = icon.Top + icon.Height / 2 - height / 2;
        }
        else
        {
            // Bottom taskbar (default Windows 11): anchor 12 DIP above the taskbar top edge (work.Bottom),
            // even if the tray icon was opened from the overflow chevron.
            y = Math.Min(icon.Top, work.Bottom) - gap - height;
        }

        int minX = work.Left + (sideTaskbar ? 0 : edge);
        int maxX = Math.Max(minX, work.Right - width - (sideTaskbar ? 0 : edge));
        int minY = work.Top + (sideTaskbar ? edge : edge);
        int maxY = Math.Max(minY, work.Bottom - height - (sideTaskbar ? edge : gap));

        x = Math.Clamp(x, minX, maxX);
        y = Math.Clamp(y, minY, maxY);
        return new PixelRect(x, y, x + width, y + height);
    }
}
