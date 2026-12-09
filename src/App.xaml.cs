using System.IO;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace CodexSwitch;

public partial class App : Application
{
    SingleInstance? instance;
    EventWaitHandle? activate;
    RegisteredWaitHandle? activationWait;
    MainWindow? panel;
    TrayHost? tray;
    bool stopping;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Theme.Apply();

        if (e.Args is ["--self-test", var result, ..] &&
            (e.Args.Length == 2 || e.Args is [_, _, "--installed-codex" or "--device-code"]))
        {
            try
            {
                RunVaultCheck();
                TrayIcon.VerifyEmbeddedIcons();
                VerifyFlyoutPlacement();
                new MainWindow().VerifyAccountSelection(
                    new Account("first", "first@example.test", "workspace-a"),
                    new Account("second", "second@example.test", "workspace-b"));
                new MainWindow().VerifyDeviceLoginControls();
                var summary = "PASS: Windows vault, icons, flyout placement, SSH aliases, synced/unsynced selection and device-code controls.";
                if (e.Args is [_, _, "--installed-codex"]) summary += "\n" + await CheckInstalledCodexAsync();
                if (e.Args is [_, _, "--device-code"])
                {
                    var folder = Directory.CreateTempSubdirectory("codexswitch-device-check-");
                    try
                    {
                        var fixture = new WindowsVault(folder.FullName, Path.Combine(folder.FullName, "vault"));
                        await new MainWindow().VerifyLiveDevicePromptAsync(fixture);
                        if (Directory.EnumerateFiles(folder.FullName, "auth.json", SearchOption.AllDirectories).Any())
                            throw new InvalidOperationException("The device-code probe unexpectedly saved credentials.");
                        summary += "\nPASS: Displayed a real device code from the installed engine and cancelled the isolated login.";
                    }
                    finally { folder.Delete(recursive: true); }
                }
                File.WriteAllText(result, summary);
                Shutdown(0);
            }
            catch (Exception error) { File.WriteAllText(result, error.ToString()); Shutdown(1); }
            return;
        }

        if (e.Args.Length >= 2 && e.Args[0] == "--preview")
        {
            string output = e.Args[1];
            bool demo = e.Args.Contains("--demo", StringComparer.OrdinalIgnoreCase);
            bool unsynced = e.Args.Contains("--unsynced", StringComparer.OrdinalIgnoreCase);
            bool login = e.Args.Contains("--login", StringComparer.OrdinalIgnoreCase);
            bool synced = e.Args.Contains("--synced", StringComparer.OrdinalIgnoreCase);
            bool active = e.Args.Contains("--active", StringComparer.OrdinalIgnoreCase);
            int dpi = 96;
            for (int i = 2; i < e.Args.Length - 1; i++)
            {
                if (e.Args[i].Equals("--theme", StringComparison.OrdinalIgnoreCase))
                    Theme.ForcedDark = e.Args[i + 1].Equals("dark", StringComparison.OrdinalIgnoreCase);
                else if (e.Args[i].Equals("--dpi", StringComparison.OrdinalIgnoreCase) && int.TryParse(e.Args[i + 1], out int parsed))
                    dpi = Math.Clamp(parsed, 96, 288);
            }
            Theme.Apply();

            var previewWindow = new MainWindow
            {
                ShowActivated = false,
                ShowInTaskbar = false,
                Left = -2000,
                Top = 0,
                WindowStartupLocation = WindowStartupLocation.Manual
            };
            MainWindow = previewWindow;
            previewWindow.Loaded += async (_, _) =>
            {
                Theme.Apply(previewWindow);
                if (demo) previewWindow.ApplyPreviewFixture(syncWindows: !unsynced, showLogin: login, staleRemote: !synced, selectActive: active);
                else await previewWindow.RefreshEnvironmentAsync();

                await previewWindow.Dispatcher.InvokeAsync(() =>
                {
                    var content = (FrameworkElement)previewWindow.Content;
                    double scale = dpi / 96.0;
                    int width = Math.Max(1, (int)Math.Ceiling(content.ActualWidth * scale));
                    int height = Math.Max(1, (int)Math.Ceiling(content.ActualHeight * scale));
                    var bitmap = new RenderTargetBitmap(width, height, dpi, dpi, PixelFormats.Pbgra32);
                    bitmap.Render(content);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(bitmap));
                    using (var file = File.Create(output)) png.Save(file);
                    previewWindow.CloseForExit();
                    Shutdown();
                }, DispatcherPriority.ApplicationIdle);
            };
            previewWindow.Show();
            return;
        }

        // Pure tray application with single-instance activation.
        string user = WindowsIdentity.GetCurrent().User!.Value;
        instance = new SingleInstance(@"Local\CodexSwitch.SingleInstance." + user);
        activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CodexSwitch.Activate." + user);
        if (!instance.IsFirst)
        {
            activate.Set();
            Shutdown();
            return;
        }

        panel = new MainWindow();
        MainWindow = panel;
        tray = new TrayHost(panel, ExitApp);
        activationWait = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) =>
            Dispatcher.BeginInvoke(() => tray?.ShowFlyout()), null, Timeout.Infinite, false);
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SessionEnding += OnSessionEnding;

        // Pre-warm local Windows state & target list quietly in the background.
        _ = panel.RefreshEnvironmentAsync();
        if (e.Args.Contains("--show", StringComparer.OrdinalIgnoreCase)) tray.ShowFlyout();
    }

    void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) =>
        Dispatcher.BeginInvoke(() => tray?.Refresh());

    void OnSessionEnding(object sender, SessionEndingCancelEventArgs e) => ExitApp();

    void ExitApp()
    {
        if (stopping) return;
        stopping = true;
        activationWait?.Unregister(null);
        activationWait = null;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SessionEnding -= OnSessionEnding;
        tray?.Dispose();
        tray = null;
        panel?.CloseForExit();
        panel = null;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ExitApp();
        activate?.Dispose();
        instance?.Dispose();
        base.OnExit(e);
    }

    static void VerifyFlyoutPlacement()
    {
        // 150% DPI bottom taskbar: 1920x1080 screen, 72px taskbar (work.Bottom = 1008), 12 DIP gap = 18px.
        var monitor = new PixelRect(0, 0, 1920, 1080);
        var work = new PixelRect(0, 0, 1920, 1008);
        var icon = new PixelRect(1720, 1008, 1756, 1080);
        var placed = FlyoutPlacement.Calculate(icon, monitor, work, 936, 690, 1.5);
        if (work.Bottom - placed.Bottom != 18)
            throw new InvalidOperationException($"Expected 18px (12 DIP) gap above taskbar, got {work.Bottom - placed.Bottom}px.");
        if (work.Right - placed.Right != 18)
            throw new InvalidOperationException($"Expected 18px (12 DIP) right edge inset, got {work.Right - placed.Right}px.");

        // Top taskbar: work.Top = 48 at 100% DPI -> 12px gap below taskbar.
        var topWork = new PixelRect(0, 48, 1920, 1080);
        var topIcon = new PixelRect(1720, 0, 1744, 48);
        var topPlaced = FlyoutPlacement.Calculate(topIcon, monitor, topWork, 624, 460, 1.0);
        if (topPlaced.Top - topWork.Top != 12)
            throw new InvalidOperationException($"Expected 12px gap below top taskbar, got {topPlaced.Top - topWork.Top}px.");
    }

    static async Task<string> CheckInstalledCodexAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var executable = await Runtime.FindWindowsCodexAsync(timeout.Token);
        var info = Runtime.ProcessInfo(executable, "login", "--help");
        using var process = System.Diagnostics.Process.Start(info)!;
        try
        {
            process.StandardInput.Close();
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0 || !(output + await errors).Contains("--device-auth", StringComparison.Ordinal))
                throw new InvalidOperationException("The detected Codex engine did not report device-code login support.");
            return $"PASS: Found and ran {executable} (device login help).";
        }
        finally { Runtime.Stop(process); }
    }

    static void RunVaultCheck()
    {
        var folder = Directory.CreateTempSubdirectory("codexswitch-check-");
        try
        {
            var home = Directory.CreateDirectory(Path.Combine(folder.FullName, "home")).FullName;
            var profiles = Path.Combine(folder.FullName, "vault");
            var live = Path.Combine(home, "auth.json");
            var vault = new WindowsVault(home, profiles);
            byte[] User(string name, string token, int refresh)
            {
                var claims = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    email = name + "@example.test", sub = name,
                }))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                return JsonSerializer.SerializeToUtf8Bytes(new
                {
                    auth_mode = "chatgpt", last_refresh = $"2026-11-01T00:00:{refresh:00}Z",
                    tokens = new { account_id = "workspace", id_token = $"e30.{claims}.fake", access_token = token, refresh_token = "fake" },
                });
            }
            var original = User("first", "first-live", 1);
            File.WriteAllBytes(live, original);
            var first = vault.Capture();
            File.WriteAllBytes(live, User("second", "second-live", 2));
            var second = vault.Capture();
            vault.Prepare(first.Id);
            vault.Activate(first.Id);
            if (vault.Status().Current?.Id != first.Id || !File.ReadAllBytes(live).SequenceEqual(original))
                throw new InvalidOperationException("Activation did not restore the first fixture.");
            var refreshed = User("first", "first-rotated", 3);
            File.WriteAllBytes(live, refreshed);
            vault.Activate(second.Id);
            vault.Activate(first.Id);
            if (!File.ReadAllBytes(live).SequenceEqual(refreshed))
                throw new InvalidOperationException("Outgoing credential rotation was not preserved.");
            if (File.ReadAllBytes(Path.Combine(profiles, first.Id + ".bin")).SequenceEqual(refreshed))
                throw new InvalidOperationException("Windows snapshot was saved without DPAPI.");
            vault.Remove(second.Id);
            if (vault.Status().Accounts.Length != 1) throw new InvalidOperationException("Profile removal failed.");

            var ssh = Path.Combine(folder.FullName, ".ssh");
            var includes = Directory.CreateDirectory(Path.Combine(ssh, "config.d")).FullName;
            File.WriteAllText(Path.Combine(ssh, "config"), "Include ~/.ssh/config.d/*.conf\nHost example *.suffix !ignored # comment");
            File.WriteAllText(Path.Combine(includes, "work.conf"), "Host devbox example\n  HostName work.example.test");
            if (!Runtime.DiscoverSshAliases(ssh).SequenceEqual(new[] { "devbox", "example" }))
                throw new InvalidOperationException("SSH Includes or host alias selection did not resolve.");
        }
        finally { folder.Delete(recursive: true); }
    }
}
