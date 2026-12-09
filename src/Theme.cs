using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace CodexSwitch;

internal static class Theme
{
    public static bool? ForcedDark { get; set; }

    public static bool IsDarkApp()
    {
        if (ForcedDark is { } forced) return forced;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch { return false; }
    }

    public static bool IsDarkTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int value && value == 0;
        }
        catch { return false; }
    }

    public static void Apply(Window? window = null)
    {
        var resources = Application.Current?.Resources;
        if (resources is null) return;

        bool highContrast = SystemParameters.HighContrast;
        bool dark = !highContrast && IsDarkApp();

        void Set(string key, string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            resources[key] = brush;
        }

        if (highContrast)
        {
            resources["PaneBrush"] = SystemColors.WindowBrush;
            resources["CardBrush"] = SystemColors.WindowBrush;
            resources["SubtleSurfaceBrush"] = SystemColors.ControlBrush;
            resources["MenuBrush"] = SystemColors.WindowBrush;
            resources["TextBrush"] = SystemColors.WindowTextBrush;
            resources["SecondaryTextBrush"] = SystemColors.WindowTextBrush;
            resources["TertiaryTextBrush"] = SystemColors.GrayTextBrush;
            resources["BorderBrush"] = SystemColors.WindowTextBrush;
            resources["OuterBorderBrush"] = SystemColors.WindowTextBrush;
            resources["DividerBrush"] = SystemColors.WindowTextBrush;
            resources["HoverBrush"] = SystemColors.ControlBrush;
            resources["PressedBrush"] = SystemColors.HighlightBrush;
            resources["SelectedRowBrush"] = SystemColors.HighlightBrush;
            resources["SelectedRowTextBrush"] = SystemColors.HighlightTextBrush;
            resources["ControlBrush"] = SystemColors.WindowBrush;
            resources["PrimaryBrush"] = SystemColors.HighlightBrush;
            resources["PrimaryHoverBrush"] = SystemColors.HighlightBrush;
            resources["AccentTextBrush"] = SystemColors.HighlightTextBrush;
            resources["SuccessBrush"] = SystemColors.HighlightBrush;
            resources["SuccessSoftBrush"] = SystemColors.ControlBrush;
            resources["WarningBrush"] = SystemColors.WindowTextBrush;
            resources["WarningSoftBrush"] = SystemColors.ControlBrush;
            resources["SwitchTrackBrush"] = SystemColors.ControlDarkBrush;
            resources["SwitchThumbBrush"] = SystemColors.HighlightTextBrush;
            resources["ThumbBrush"] = SystemColors.WindowTextBrush;
            resources["ScrimBrush"] = new SolidColorBrush(Color.FromArgb(140, 0, 0, 0));
        }
        else if (dark)
        {
            Set("PaneBrush", "#1C1B19");
            Set("CardBrush", "#242220");
            Set("SubtleSurfaceBrush", "#1B1917");
            Set("MenuBrush", "#2C2A27");
            Set("TextBrush", "#F3EEE7");
            Set("SecondaryTextBrush", "#B5AEA5");
            Set("TertiaryTextBrush", "#857E75");
            Set("BorderBrush", "#1AF3EEE7");
            Set("OuterBorderBrush", "#29F3EEE7");
            Set("DividerBrush", "#12F3EEE7");
            Set("HoverBrush", "#14F3EEE7");
            Set("PressedBrush", "#24F3EEE7");
            Set("SelectedRowBrush", "#2671937B");
            Set("SelectedRowTextBrush", "#F3EEE7");
            Set("ControlBrush", "#14FFFFFF");
            Set("PrimaryBrush", "#6E9178");
            Set("PrimaryHoverBrush", "#7CA086");
            Set("AccentTextBrush", "#101A13");
            Set("SuccessBrush", "#8BB898");
            Set("SuccessSoftBrush", "#228BB898");
            Set("WarningBrush", "#DFAF98");
            Set("WarningSoftBrush", "#24DFAF98");
            Set("SwitchTrackBrush", "#484542");
            Set("SwitchThumbBrush", "#F3EEE7");
            Set("ThumbBrush", "#66EBE1D2");
            Set("ScrimBrush", "#78000000");
        }
        else
        {
            Set("PaneBrush", "#F7F4EF");
            Set("CardBrush", "#CCFFFFFF");
            Set("SubtleSurfaceBrush", "#0D48301C");
            Set("MenuBrush", "#FFFBF7");
            Set("TextBrush", "#26231F");
            Set("SecondaryTextBrush", "#6E6860");
            Set("TertiaryTextBrush", "#8C857C");
            Set("BorderBrush", "#1C41382D");
            Set("OuterBorderBrush", "#2B41382D");
            Set("DividerBrush", "#1241382D");
            Set("HoverBrush", "#1248301C");
            Set("PressedBrush", "#2248301C");
            Set("SelectedRowBrush", "#1A526D59");
            Set("SelectedRowTextBrush", "#26231F");
            Set("ControlBrush", "#D6FFFFFF");
            Set("PrimaryBrush", "#526D59");
            Set("PrimaryHoverBrush", "#455E4B");
            Set("AccentTextBrush", "#FFFFFF");
            Set("SuccessBrush", "#4C7557");
            Set("SuccessSoftBrush", "#1A4C7557");
            Set("WarningBrush", "#92553F");
            Set("WarningSoftBrush", "#1A92553F");
            Set("SwitchTrackBrush", "#CFCBC5");
            Set("SwitchThumbBrush", "#FFFFFF");
            Set("ThumbBrush", "#664C4236");
            Set("ScrimBrush", "#4526231F");
        }

        if (window is not null)
        {
            ApplyFlyoutWindowStyle(window);
        }
    }

    /// <summary>
    /// Configures the tray flyout HWND so one per-pixel alpha surface owns the rounded rim,
    /// and marks it as a tool window so it never appears in the taskbar or Alt+Tab.
    /// </summary>
    public static void ApplyFlyoutWindowStyle(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        // Add WS_EX_TOOLWINDOW so the flyout stays out of Alt+Tab and taskbar
        const int GWL_EXSTYLE = -20;
        const long WS_EX_TOOLWINDOW = 0x00000080L;
        const long WS_EX_APPWINDOW = 0x00040000L;
        long exStyle = GetWindowLongPtrW(hwnd, GWL_EXSTYLE).ToInt64();
        long desired = (exStyle | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
        if (desired != exStyle) SetWindowLongPtrW(hwnd, GWL_EXSTYLE, new IntPtr(desired));

        // Let the WPF per-pixel alpha surface own the smooth rounded corners (no double rim).
        int value = 1; // DWMNCRP_DISABLED
        DwmSetWindowAttribute(hwnd, 2, ref value, sizeof(int));
        if (Environment.OSVersion.Version.Build >= 22000)
        {
            value = 1; // DWMWCP_DONOTROUND
            DwmSetWindowAttribute(hwnd, 33, ref value, sizeof(int));
            value = unchecked((int)0xFFFFFFFE); // DWMWA_COLOR_NONE
            DwmSetWindowAttribute(hwnd, 34, ref value, sizeof(int));
        }
        if (Environment.OSVersion.Version.Build >= 22621)
        {
            value = 1; // DWMSBT_NONE
            DwmSetWindowAttribute(hwnd, 38, ref value, sizeof(int));
        }
        if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
            target.BackgroundColor = Colors.Transparent;
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll")]
    static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);
    [DllImport("user32.dll")]
    static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);
}
