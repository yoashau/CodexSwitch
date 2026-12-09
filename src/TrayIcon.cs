using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodexSwitch;

internal sealed class SingleInstance : IDisposable
{
    readonly Mutex mutex;
    public bool IsFirst { get; }

    public SingleInstance(string name)
    {
        mutex = new Mutex(false, name);
        try { IsFirst = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { IsFirst = true; }
    }

    public void Dispose()
    {
        try { if (IsFirst) mutex.ReleaseMutex(); }
        catch (ApplicationException) { }
        mutex.Dispose();
    }
}

internal static class TrayIcon
{
    const string LightResource = "CodexSwitch.CodexSwitch.ico";
    const string DarkResource = "CodexSwitch.CodexSwitch-dark.ico";
    static readonly byte[] LightIco = ReadResource(LightResource);
    static readonly byte[] DarkIco = ReadResource(DarkResource);

    static byte[] ReadResource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing embedded icon resource: {name}");
        using var data = new MemoryStream();
        stream.CopyTo(data);
        return data.ToArray();
    }

    /// <summary>
    /// Extracts straight-alpha top-down BGRA pixels for the exact physical size from an embedded ICO.
    /// </summary>
    internal static (int Size, byte[] Bgra) ExtractBgra(bool darkSurface, int targetPixels)
    {
        var ico = darkSurface ? DarkIco : LightIco;
        int count = BitConverter.ToUInt16(ico, 4);
        int bestIndex = -1;
        int bestSize = 0;
        int bestDiff = int.MaxValue;
        for (int i = 0; i < count; i++)
        {
            int entry = 6 + i * 16;
            int w = ico[entry] == 0 ? 256 : ico[entry];
            int diff = w == targetPixels ? 0 : (w > targetPixels ? w - targetPixels : (targetPixels - w) + 512);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestIndex = i;
                bestSize = w;
                if (diff == 0) break;
            }
        }
        if (bestIndex < 0) throw new InvalidOperationException("Embedded ICO has no entries.");

        int dir = 6 + bestIndex * 16;
        int length = BitConverter.ToInt32(ico, dir + 8);
        int offset = BitConverter.ToInt32(ico, dir + 12);

        if (length >= 8 && ico[offset] == 0x89 && ico[offset + 1] == 0x50 && ico[offset + 2] == 0x4E && ico[offset + 3] == 0x47)
        {
            using var ms = new MemoryStream(ico, offset, length, writable: false);
            var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
            int size = frame.PixelWidth;
            var pixels = new byte[size * size * 4];
            frame.CopyPixels(pixels, size * 4, 0);
            return (size, pixels);
        }

        int headerSize = BitConverter.ToInt32(ico, offset);
        int pixelStart = offset + headerSize;
        int stride = bestSize * 4;
        var bgra = new byte[bestSize * stride];
        for (int y = 0; y < bestSize; y++)
        {
            int srcRow = pixelStart + (bestSize - 1 - y) * stride;
            Buffer.BlockCopy(ico, srcRow, bgra, y * stride, stride);
        }
        return (bestSize, bgra);
    }

    /// <summary>
    /// Creates an owned Win32 HICON at the exact physical pixel size matching the taskbar theme.
    /// Caller owns the returned handle and must free it via DestroyIcon.
    /// </summary>
    internal static IntPtr CreateHicon(int targetPixels, bool darkSurface)
    {
        bool highContrast = SystemParameters.HighContrast;
        var (size, bgra) = ExtractBgra(highContrast || darkSurface, targetPixels);
        Color? tint = highContrast ? SystemColors.WindowTextColor : null;

        var premul = new byte[bgra.Length];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            byte a = bgra[i + 3];
            byte r = tint?.R ?? bgra[i + 2];
            byte g = tint?.G ?? bgra[i + 1];
            byte b = tint?.B ?? bgra[i];
            premul[i] = (byte)((b * a + 127) / 255);
            premul[i + 1] = (byte)((g * a + 127) / 255);
            premul[i + 2] = (byte)((r * a + 127) / 255);
            premul[i + 3] = a;
        }

        IntPtr dc = GetDC(IntPtr.Zero);
        IntPtr colorBmp = IntPtr.Zero;
        IntPtr maskBmp = IntPtr.Zero;
        try
        {
            var header = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = size,
                Height = -size,
                Planes = 1,
                BitCount = 32,
                Compression = 0
            };
            colorBmp = CreateDIBSection(dc, ref header, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (colorBmp == IntPtr.Zero || bits == IntPtr.Zero) return IntPtr.Zero;
            Marshal.Copy(premul, 0, bits, premul.Length);

            maskBmp = CreateBitmap(size, size, 1, 1, IntPtr.Zero);
            if (maskBmp == IntPtr.Zero) return IntPtr.Zero;

            var iconInfo = new IconInfo { IsIcon = true, MaskBitmap = maskBmp, ColorBitmap = colorBmp };
            return CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            if (colorBmp != IntPtr.Zero) DeleteObject(colorBmp);
            if (maskBmp != IntPtr.Zero) DeleteObject(maskBmp);
            if (dc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, dc);
        }
    }

    internal static void VerifyEmbeddedIcons()
    {
        foreach (bool dark in new[] { false, true })
        {
            foreach (int size in new[] { 16, 20, 24, 28, 32, 40, 48, 64, 128, 256 })
            {
                var (actual, bgra) = ExtractBgra(dark, size);
                if (actual != size)
                    throw new InvalidOperationException($"Expected {size}px icon frame (dark={dark}), got {actual}px.");
                byte maxAlpha = 0, minAlpha = 255;
                for (int i = 3; i < bgra.Length; i += 4)
                {
                    if (bgra[i] > maxAlpha) maxAlpha = bgra[i];
                    if (bgra[i] < minAlpha) minAlpha = bgra[i];
                }
                int expectedMax = dark ? 255 : 228;
                if (minAlpha != 0 || Math.Abs(maxAlpha - expectedMax) > 1)
                    throw new InvalidOperationException($"Icon alpha bounds mismatch at {size}px (dark={dark}): min={minAlpha}, max={maxAlpha}.");
            }
            IntPtr hicon = CreateHicon(24, dark);
            if (hicon == IntPtr.Zero) throw new InvalidOperationException("Failed to build native HICON.");
            DestroyIcon(hicon);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IconInfo { public bool IsIcon; public int XHotspot, YHotspot; public IntPtr MaskBitmap, ColorBitmap; }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfoHeader
    {
        public uint Size; public int Width, Height; public ushort Planes, BitCount;
        public uint Compression, SizeImage; public int XPels, YPels; public uint ClrUsed, ClrImportant;
    }

    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] static extern IntPtr CreateBitmap(int width, int height, uint planes, uint bpp, IntPtr bits);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll")] static extern IntPtr CreateIconIndirect(ref IconInfo info);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr FindWindowW(string className, string? windowName);
    [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] internal static extern int GetSystemMetricsForDpi(int index, uint dpi);
}

internal sealed class TrayHost : IDisposable
{
    const int CallbackMessage = 0x8001;
    readonly uint taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    readonly MainWindow panel;
    readonly Action exitAction;
    readonly HwndSource source;
    readonly LowLevelMouseProc mouseCallback;
    IntPtr mouseHook;
    IntPtr iconHandle;
    ContextMenu? menu;
    bool presenting;
    bool disposed;

    public TrayHost(MainWindow panel, Action exitAction)
    {
        this.panel = panel;
        this.exitAction = exitAction;
        mouseCallback = OnLowLevelMouse;
        var parameters = new HwndSourceParameters("CodexSwitch.Tray")
        {
            Width = 0, Height = 0, WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80
        };
        source = new HwndSource(parameters);
        source.AddHook(WndProc);
        panel.AccountStateChanged += UpdateTooltip;
        panel.Deactivated += OnPanelDeactivated;
        panel.IsVisibleChanged += OnPanelVisibleChanged;
        panel.SizeChanged += OnPanelSizeChanged;
        RefreshIcon(add: true);
    }

    public void Refresh()
    {
        if (disposed) return;
        Theme.Apply(panel);
        RefreshIcon(add: false);
    }

    public void UpdateTooltip()
    {
        if (disposed || iconHandle == IntPtr.Zero) return;
        var data = MakeData(iconHandle);
        data.Flags = 4; // NIF_TIP
        data.Tip = panel.TraySummary;
        Shell_NotifyIconW(1, ref data);
    }

    void OnPanelVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateMouseHook();

    void OnPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!disposed && panel.IsVisible && !presenting) PositionPanel();
    }

    void OnPanelDeactivated(object? sender, EventArgs e)
    {
        if (disposed || presenting) return;
        GetCursorPos(out var mouse);
        var bounds = GetIconRect();
        GetWindowThreadProcessId(GetForegroundWindow(), out uint fgPid);
        if (!bounds.Contains(mouse.X, mouse.Y) && menu?.IsOpen != true && fgPid != Environment.ProcessId)
            panel.Dismiss();
    }

    void UpdateMouseHook()
    {
        if (panel.IsVisible && !disposed && mouseHook == IntPtr.Zero)
        {
            mouseHook = SetWindowsHookExW(14, mouseCallback, IntPtr.Zero, 0);
        }
        else if ((!panel.IsVisible || disposed) && mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(mouseHook);
            mouseHook = IntPtr.Zero;
        }
    }

    IntPtr OnLowLevelMouse(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0 && panel.IsVisible && (int)message is 0x201 or 0x204 or 0x207 or 0x20b)
        {
            var pt = Marshal.PtrToStructure<MouseHookStruct>(data).Point;
            var hwnd = new WindowInteropHelper(panel).Handle;
            if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var rect))
            {
                bool inside = pt.X >= rect.Left && pt.X < rect.Right && pt.Y >= rect.Top && pt.Y < rect.Bottom;
                GetWindowThreadProcessId(WindowFromPoint(pt), out uint targetPid);
                if (!inside && targetPid != Environment.ProcessId)
                {
                    bool onTray = GetIconRect().Contains(pt.X, pt.Y);
                    panel.Dispatcher.BeginInvoke(() =>
                    {
                        panel.CloseDropDowns();
                        if (!onTray) panel.Dismiss();
                    });
                }
            }
        }
        return CallNextHookEx(mouseHook, code, message, data);
    }

    void RefreshIcon(bool add)
    {
        if (disposed) return;
        bool darkTaskbar = Theme.IsDarkTaskbar();
        var taskbar = TrayIcon.FindWindowW("Shell_TrayWnd", null);
        uint dpi = TrayIcon.GetDpiForWindow(taskbar != IntPtr.Zero ? taskbar : source.Handle);
        if (dpi == 0) dpi = 96;
        int pixels = Math.Max(16, TrayIcon.GetSystemMetricsForDpi(49, dpi));

        IntPtr next = TrayIcon.CreateHicon(pixels, darkTaskbar);
        if (next == IntPtr.Zero) return;

        var data = MakeData(next);
        data.Flags = 1 | 2 | 4;
        data.Callback = CallbackMessage;
        data.Tip = panel.TraySummary;

        if (!Shell_NotifyIconW(add ? 0u : 1u, ref data))
        {
            TrayIcon.DestroyIcon(next);
            return;
        }
        if (iconHandle != IntPtr.Zero) TrayIcon.DestroyIcon(iconHandle);
        iconHandle = next;

        if (add)
        {
            data.VersionOrTimeout = 4; // NOTIFYICON_VERSION_4
            Shell_NotifyIconW(4, ref data);
        }
    }

    NotifyIconData MakeData(IntPtr icon) => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = source.Handle,
        Id = 1,
        Icon = icon,
        Tip = "",
        Info = "",
        InfoTitle = ""
    };

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (disposed) return IntPtr.Zero;
        if ((uint)msg == taskbarCreated) RefreshIcon(add: true);
        else if (msg is 0x007E or 0x02E0) RefreshIcon(add: false);
        else if (msg == CallbackMessage)
        {
            int code = (int)((long)lParam & 0xFFFF);
            if (code is 0x400 or 0x401)
            {
                if (panel.IsVisible && !panel.IsDismissing) panel.Dismiss();
                else ShowFlyout();
            }
            else if (code == 0x7b) ShowContextMenu();
        }
        else if (msg == 0x0010)
        {
            exitAction();
            handled = true;
        }
        return IntPtr.Zero;
    }

    IntPtr PreparePanelHandle(PixelRect bounds)
    {
        var handle = new WindowInteropHelper(panel).EnsureHandle();
        var (_, work) = GetMonitorBounds(bounds);
        // Move hidden HWND onto the destination monitor first so GetDpiForWindow reports the right DPI.
        if (!panel.IsVisible)
            SetWindowPos(handle, IntPtr.Zero, work.Left + work.Width / 2, work.Top + work.Height / 2, 0, 0, 0x0015);
        return handle;
    }

    void PositionPanel()
    {
        var bounds = GetIconRect();
        var (monitor, work) = GetMonitorBounds(bounds);
        var handle = new WindowInteropHelper(panel).Handle;
        double scale = Math.Max(96u, TrayIcon.GetDpiForWindow(handle)) / 96.0;
        int widthPx = (int)Math.Ceiling(panel.Width * scale);
        int heightPx = (int)Math.Ceiling(Math.Min(panel.Height, panel.MaxHeight) * scale);
        var placement = FlyoutPlacement.Calculate(bounds, monitor, work, widthPx, heightPx, scale);
        SetWindowPos(handle, new IntPtr(-1), placement.Left, placement.Top, placement.Width, placement.Height, 0x0010);
    }

    public void ShowFlyout()
    {
        if (disposed) return;
        presenting = true;
        try
        {
            if (menu is not null) menu.IsOpen = false;
            var bounds = GetIconRect();
            var (_, work) = GetMonitorBounds(bounds);
            var handle = PreparePanelHandle(bounds);
            double scale = Math.Max(96u, TrayIcon.GetDpiForWindow(handle)) / 96.0;
            panel.Width = Math.Min(MainWindow.DesignWidth, work.Width / scale - 24);
            panel.MaxHeight = Math.Max(320, Math.Min(MainWindow.DesignHeight, work.Height / scale - 24));
            panel.Height = Math.Min(MainWindow.DesignHeight, panel.MaxHeight);
            Theme.Apply(panel);
            PositionPanel();
            panel.AnimateOpen();
            panel.Show();
            panel.UpdateLayout();
            SetForegroundWindow(handle);
            panel.Activate();
        }
        finally { presenting = false; }
    }

    void ShowContextMenu()
    {
        panel.Hide();
        var anchor = GetIconRect();
        var handle = PreparePanelHandle(anchor);
        Theme.Apply(panel);

        menu = new ContextMenu
        {
            Placement = PlacementMode.Custom,
            PlacementRectangle = new Rect(anchor.Left, anchor.Top, Math.Max(1, anchor.Width), Math.Max(1, anchor.Height)),
            Style = (Style)Application.Current.FindResource("TrayContextMenu"),
            CustomPopupPlacementCallback = (popupSize, _, _) =>
            {
                var bounds = GetIconRect();
                var (monitor, work) = GetMonitorBounds(bounds);
                double scale = Math.Max(96u, TrayIcon.GetDpiForWindow(handle)) / 96.0;
                int w = (int)Math.Ceiling(popupSize.Width);
                int h = (int)Math.Ceiling(popupSize.Height);
                var placement = FlyoutPlacement.Calculate(bounds, monitor, work, w, h, scale, centerOnIcon: false);
                return [new CustomPopupPlacement(new Point(placement.Left - anchor.Left, placement.Top - anchor.Top), PopupPrimaryAxis.None)];
            }
        };

        void AddItem(string header, Action click)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => click();
            menu.Items.Add(item);
        }

        AddItem("显示 CodexSwitch", ShowFlyout);
        AddItem("刷新环境", () => { ShowFlyout(); _ = panel.RefreshEnvironmentAsync(); });
        menu.Items.Add(new Separator());
        AddItem("退出", exitAction);

        SetForegroundWindow(source.Handle);
        menu.IsOpen = true;
    }

    PixelRect GetIconRect()
    {
        var id = new IconIdentifier { Size = (uint)Marshal.SizeOf<IconIdentifier>(), Window = source.Handle, Id = 1 };
        if (Shell_NotifyIconGetRect(ref id, out var rect) == 0)
            return new PixelRect(rect.Left, rect.Top, rect.Right, rect.Bottom);
        GetCursorPos(out var pt);
        return new PixelRect(pt.X, pt.Y, pt.X + 1, pt.Y + 1);
    }

    static (PixelRect Monitor, PixelRect Work) GetMonitorBounds(PixelRect rect)
    {
        var pt = new NativePoint { X = rect.Left + rect.Width / 2, Y = rect.Top + rect.Height / 2 };
        var monitor = MonitorFromPoint(pt, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor != IntPtr.Zero && GetMonitorInfoW(monitor, ref info))
            return (
                new PixelRect(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right, info.Monitor.Bottom),
                new PixelRect(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom));
        var fallback = new PixelRect(0, 0, (int)SystemParameters.PrimaryScreenWidth, (int)SystemParameters.PrimaryScreenHeight);
        return (fallback, fallback);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        UpdateMouseHook();
        panel.AccountStateChanged -= UpdateTooltip;
        panel.Deactivated -= OnPanelDeactivated;
        panel.IsVisibleChanged -= OnPanelVisibleChanged;
        panel.SizeChanged -= OnPanelSizeChanged;
        if (menu is not null) menu.IsOpen = false;
        var data = MakeData(iconHandle);
        Shell_NotifyIconW(2, ref data);
        if (iconHandle != IntPtr.Zero) { TrayIcon.DestroyIcon(iconHandle); iconHandle = IntPtr.Zero; }
        source.RemoveHook(WndProc);
        source.Dispose();
    }

    delegate IntPtr LowLevelMouseProc(int code, IntPtr message, IntPtr data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NotifyIconData
    {
        public uint Size; public IntPtr Window; public uint Id, Flags, Callback; public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint VersionOrTimeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags; public Guid Guid; public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)] struct IconIdentifier { public uint Size; public IntPtr Window; public uint Id; public Guid Guid; }
    [StructLayout(LayoutKind.Sequential)] struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct MouseHookStruct { public NativePoint Point; public uint MouseData, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool Shell_NotifyIconW(uint msg, ref NotifyIconData data);
    [DllImport("shell32.dll")] static extern int Shell_NotifyIconGetRect(ref IconIdentifier id, out NativeRect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessageW(string text);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool GetCursorPos(out NativePoint pt);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(NativePoint pt, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookExW(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(NativePoint pt);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
}
