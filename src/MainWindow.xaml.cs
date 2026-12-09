using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace CodexSwitch;

public partial class MainWindow : Window
{
    internal const double DesignWidth = 704;
    internal const double DesignHeight = 492;
    const string SwapIconData = "M 2.5,5.5 L 13.5,5.5 M 10.8,2.8 L 13.5,5.5 L 10.8,8.2 M 13.5,10.5 L 2.5,10.5 M 5.2,7.8 L 2.5,10.5 L 5.2,13.2";
    const string CheckIconData = "M 3,8.5 L 6.5,12 L 13.2,4.5";

    enum SwitchScope { Both, RemoteOnly, WindowsOnly }

    readonly CancellationTokenSource lifetime = new();
    readonly WindowsVault windows = WindowsVault.Default();
    readonly TranslateTransform surfaceTranslation = new();
    AccountStatus? windowsState;
    AccountStatus? remoteState;
    RemoteSession? session;
    Target? sessionTarget;
    CancellationTokenSource? loginCancellation;
    TaskCompletionSource<bool>? confirmSource;
    string? selectedAccountId;
    SwitchScope activeScope = SwitchScope.Both;
    bool hasTransientStatus;
    bool allowClose;
    bool ready;
    bool busy;
    bool refreshingControls;
    int presentationVersion;
    string? loginUrl;
    string? loginCode;

    public bool IsDismissing { get; private set; }
    public event Action? AccountStateChanged;

    public MainWindow()
    {
        InitializeComponent();
        Surface.RenderTransform = surfaceTranslation;
        SurfaceContent.SizeChanged += (_, _) =>
            SurfaceContent.Clip = new RectangleGeometry(new Rect(SurfaceContent.RenderSize), 15, 15);
        SourceInitialized += (_, _) =>
        {
            Theme.Apply(this);
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(HandlePanelMouseDown);
        };
        Closing += (_, e) =>
        {
            if (allowClose) return;
            e.Cancel = true;
            Dismiss();
        };
        ready = true;
        RefreshControls();
    }

    internal bool SyncWindows => SyncWindowsSwitch.IsChecked == true;
    bool KeepConnection => KeepConnectionSwitch.IsChecked == true;
    Target? ActiveTarget => Destination.SelectedItem as Target;

    Account? SelectedAccount
    {
        get
        {
            if (selectedAccountId is null) return null;
            return activeScope == SwitchScope.WindowsOnly
                ? WindowsAccounts.Items.OfType<Account>().FirstOrDefault(x => x.Id == selectedAccountId)
                : RemoteAccounts.Items.OfType<Account>().FirstOrDefault(x => x.Id == selectedAccountId);
        }
    }

    public string TraySummary
    {
        get
        {
            if (loginCode is not null) return $"CodexSwitch · 设备码 {loginCode}";
            var win = windowsState?.Current?.Email;
            var rem = remoteState?.Current?.Email;
            if (win is null && rem is null) return "CodexSwitch";
            var summary = win is not null && rem is not null && ActiveTarget is not null
                ? $"CodexSwitch · {win} ↔ {rem}"
                : $"CodexSwitch · {win ?? rem}";
            return summary.Length > 127 ? summary[..127] : summary;
        }
    }

    internal void CloseForExit()
    {
        allowClose = true;
        Close();
    }

    internal void CloseDropDowns()
    {
        if (Destination.IsDropDownOpen) Destination.SetCurrentValue(ComboBox.IsDropDownOpenProperty, false);
    }

    IntPtr HandlePanelMouseDown(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message is not (0x201 or 0x204 or 0x207 or 0x20B) || !GetCursorPos(out var cursor)) return IntPtr.Zero;
        var screen = new Point(cursor.X, cursor.Y);
        if (!new Rect(RenderSize).Contains(PointFromScreen(screen))) return IntPtr.Zero;
        if (!Destination.IsDropDownOpen || IsInsideScreenBounds(Destination, screen)) return IntPtr.Zero;
        var popup = Destination.Template.FindName("PART_Popup", Destination) as Popup;
        if (popup?.Child is FrameworkElement child && child.IsVisible && IsInsideScreenBounds(child, screen)) return IntPtr.Zero;
        Destination.SetCurrentValue(ComboBox.IsDropDownOpenProperty, false);
        return IntPtr.Zero;
    }

    static bool IsInsideScreenBounds(FrameworkElement element, Point screen) =>
        new Rect(element.RenderSize).Contains(element.PointFromScreen(screen));

    public void AnimateOpen()
    {
        presentationVersion++;
        IsDismissing = false;
        surfaceTranslation.BeginAnimation(TranslateTransform.YProperty, null);
        Surface.BeginAnimation(OpacityProperty, null);
        bool animate = SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
        if (!animate)
        {
            surfaceTranslation.Y = 0;
            Surface.Opacity = 1;
            return;
        }
        surfaceTranslation.Y = 14;
        Surface.Opacity = 0;
        surfaceTranslation.BeginAnimation(TranslateTransform.YProperty, SlideAnimation(14, 0, 190));
        Surface.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
    }

    public void Dismiss()
    {
        if (!IsVisible || IsDismissing) return;
        CloseDropDowns();
        if (ConfirmOverlay.Visibility == Visibility.Visible) CloseConfirm(false);
        if (!SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast)
        {
            Hide();
            return;
        }
        IsDismissing = true;
        int version = ++presentationVersion;
        var slide = SlideAnimation(surfaceTranslation.Y, 12, 120, exit: true);
        var fade = new DoubleAnimation(Surface.Opacity, 0, TimeSpan.FromMilliseconds(110));
        slide.Completed += (_, _) =>
        {
            if (version == presentationVersion)
            {
                Hide();
                IsDismissing = false;
                surfaceTranslation.Y = 0;
                Surface.Opacity = 1;
            }
        };
        surfaceTranslation.BeginAnimation(TranslateTransform.YProperty, slide);
        Surface.BeginAnimation(OpacityProperty, fade);
    }

    static DoubleAnimationUsingKeyFrames SlideAnimation(double from, double to, int ms, bool exit = false)
    {
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        anim.KeyFrames.Add(new SplineDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)),
            new KeySpline(exit ? 0.4 : 0, 0, exit ? 1 : 0, 1)));
        return anim;
    }

    void SetTargets(Target[] targets, Target? preferred)
    {
        refreshingControls = true;
        try
        {
            Destination.ItemsSource = targets;
            Destination.SelectedItem = targets.FirstOrDefault(target => target == preferred) ?? targets.FirstOrDefault();
            NoTargetPlaceholder.Visibility = targets.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { refreshingControls = false; }
    }

    void RefreshControls()
    {
        refreshingControls = true;
        try
        {
            bool sync = SyncWindows;
            var allSaved = (windowsState?.Accounts ?? []).Concat(remoteState?.Accounts ?? []).DistinctBy(x => x.Id).ToArray();
            var knownAccounts = allSaved
                .Concat(new[] { windowsState?.Current, remoteState?.Current }.OfType<Account>()).DistinctBy(x => x.Id);
            var sharedEmails = knownAccounts.GroupBy(x => x.Email, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

            Account Decorate(Account x, string? currentId, bool canRemove) => x with
            {
                WorkspaceHint = sharedEmails.Contains(x.Email) ? x.ShortWorkspace : null,
                IsCurrent = x.Id == currentId,
                CanRemove = canRemove
            };

            // Apply locked-linked vs independent style on Windows list
            WindowsAccounts.Style = (Style)FindResource(sync ? "SyncedLockedListBox" : "AccountListBox");
            WindowsSyncedBadge.Visibility = sync ? Visibility.Visible : Visibility.Collapsed;

            var winCurrent = windowsState?.Current;
            var remCurrent = remoteState?.Current;
            var windowsItems = windowsState?.Accounts.Select(x => Decorate(x, winCurrent?.Id, canRemove: !sync)).ToArray();
            var remoteItems = remoteState?.Accounts.Select(x => Decorate(x, remCurrent?.Id, canRemove: true)).ToArray();

            // Resolve active scope & selection cleanly
            if (sync)
            {
                activeScope = SwitchScope.Both;
                if (remoteItems is { Length: > 0 })
                {
                    if (selectedAccountId is null || !remoteItems.Any(x => x.Id == selectedAccountId))
                        selectedAccountId = remoteItems.FirstOrDefault(x => x.Id != remCurrent?.Id)?.Id
                            ?? remoteItems[0].Id;
                }
                else
                {
                    selectedAccountId = null;
                }
            }
            else
            {
                if (activeScope == SwitchScope.Both)
                {
                    if (remoteItems is { Length: > 0 } && (selectedAccountId is null || remoteItems.Any(x => x.Id == selectedAccountId)))
                        activeScope = SwitchScope.RemoteOnly;
                    else if (windowsItems is { Length: > 0 })
                        activeScope = SwitchScope.WindowsOnly;
                    else
                        activeScope = SwitchScope.RemoteOnly;
                }

                if (activeScope == SwitchScope.WindowsOnly)
                {
                    if (windowsItems is { Length: > 0 })
                    {
                        if (selectedAccountId is null || !windowsItems.Any(x => x.Id == selectedAccountId))
                            selectedAccountId = windowsItems.FirstOrDefault(x => x.Id != winCurrent?.Id)?.Id
                                ?? windowsItems[0].Id;
                    }
                    else
                    {
                        selectedAccountId = null;
                    }
                }
                else
                {
                    if (remoteItems is { Length: > 0 })
                    {
                        if (selectedAccountId is null || !remoteItems.Any(x => x.Id == selectedAccountId))
                            selectedAccountId = remoteItems.FirstOrDefault(x => x.Id != remCurrent?.Id)?.Id
                                ?? remoteItems[0].Id;
                    }
                    else if (windowsItems is { Length: > 0 })
                    {
                        activeScope = SwitchScope.WindowsOnly;
                        selectedAccountId = windowsItems.FirstOrDefault(x => x.Id != winCurrent?.Id)?.Id
                            ?? windowsItems[0].Id;
                    }
                    else
                    {
                        selectedAccountId = null;
                    }
                }
            }

            // Windows active strip
            WindowsCurrent.Text = DisplayAccount(windowsState, sharedEmails);
            WindowsCurrent.Foreground = Res(winCurrent is not null ? "TextBrush" : "TertiaryTextBrush");
            WindowsCurrentDot.Fill = Res(winCurrent is not null ? "SuccessBrush" : "TertiaryTextBrush");
            WindowsCurrentWell.ToolTip = windowsState?.AuthPath is { } winPath
                ? $"ChatGPT Desktop 下次启动时读取的磁盘凭据\n{winPath}"
                : "ChatGPT Desktop 下次启动时读取的磁盘凭据";

            bool winUnsaved = winCurrent is not null && !(windowsState?.Accounts.Any(x => x.Id == winCurrent.Id) ?? false);
            WindowsCapture.Visibility = winCurrent is not null ? Visibility.Visible : Visibility.Collapsed;
            ConfigureCaptureButton(WindowsCapture, WindowsCaptureLabel, winUnsaved, "重新保存当前 Windows 磁盘凭据");

            // Remote active strip
            RemoteCurrent.Text = DisplayAccount(remoteState, sharedEmails);
            RemoteCurrent.Foreground = Res(remCurrent is not null ? "TextBrush" : "TertiaryTextBrush");
            RemoteCurrentWell.ToolTip = remoteState?.AuthPath is { } remPath
                ? $"远端新后台启动时读取的磁盘凭据\n{remPath}"
                : "远端新后台启动时读取的磁盘凭据";

            bool remUnsaved = remCurrent is not null && !(remoteState?.Accounts.Any(x => x.Id == remCurrent.Id) ?? false);
            RemoteCapture.Visibility = remCurrent is not null ? Visibility.Visible : Visibility.Collapsed;
            ConfigureCaptureButton(RemoteCapture, RemoteCaptureLabel, remUnsaved, "重新保存远端当前磁盘凭据");

            UpdateRemoteRuntimeBadge();

            // Populate & highlight lists
            WindowsAccounts.ItemsSource = windowsItems;
            RemoteAccounts.ItemsSource = remoteItems;

            if (sync)
            {
                // Selecting on Remote automatically highlights the matching account on Windows!
                RemoteAccounts.SelectedItem = remoteItems?.FirstOrDefault(x => x.Id == selectedAccountId);
                WindowsAccounts.SelectedItem = windowsItems?.FirstOrDefault(x => x.Id == selectedAccountId);
            }
            else
            {
                WindowsAccounts.SelectedItem = activeScope == SwitchScope.WindowsOnly
                    ? windowsItems?.FirstOrDefault(x => x.Id == selectedAccountId)
                    : null;
                RemoteAccounts.SelectedItem = activeScope == SwitchScope.RemoteOnly
                    ? remoteItems?.FirstOrDefault(x => x.Id == selectedAccountId)
                    : null;
            }

            WindowsCount.Text = windowsItems is { Length: > 0 } ? windowsItems.Length.ToString() : "";
            RemoteCount.Text = remoteItems is { Length: > 0 } ? remoteItems.Length.ToString() : "";

            UpdateEmptyOverlays(windowsItems, remoteItems);
            UpdateSwitchActionAppearance();

            if (!busy && !hasTransientStatus) UpdateIdleFooter();

            UpdateEnabled();
            AccountStateChanged?.Invoke();
        }
        finally { refreshingControls = false; }
    }

    bool IsSelectedAlreadyActive()
    {
        if (SelectedAccount is not { } account) return false;
        if (SyncWindows)
            return windowsState?.Current?.Id == account.Id
                && remoteState?.Current?.Id == account.Id
                && remoteState.Runtime?.State != "different";
        if (activeScope == SwitchScope.WindowsOnly)
            return windowsState?.Current?.Id == account.Id;
        return remoteState?.Current?.Id == account.Id && remoteState.Runtime?.State != "different";
    }

    void UpdateSwitchActionAppearance()
    {
        bool alreadyActive = IsSelectedAlreadyActive();
        if (alreadyActive)
        {
            SwitchLabel.Text = SyncWindows ? "两端已是此账号" :
                activeScope == SwitchScope.WindowsOnly ? "Windows 已是此账号" : "远端已是此账号";
            SwitchIcon.Data = Geometry.Parse(CheckIconData);
        }
        else
        {
            SwitchLabel.Text = SyncWindows ? "切换两端账号" :
                activeScope == SwitchScope.WindowsOnly ? "切换 Windows 账号" : "切换远端账号";
            SwitchIcon.Data = Geometry.Parse(SwapIconData);
        }
    }

    void ConfigureCaptureButton(Button button, TextBlock label, bool unsaved, string savedTip)
    {
        if (unsaved)
        {
            button.Style = (Style)FindResource("SoftPillButton");
            button.Width = double.NaN;
            button.Height = double.NaN;
            button.MinWidth = 0;
            button.MinHeight = 22;
            button.Padding = new Thickness(8, 1.5, 8, 1.5);
            label.Visibility = Visibility.Visible;
            button.ToolTip = "将当前磁盘登录保存到已保存列表";
        }
        else
        {
            button.Style = (Style)FindResource("IconButton");
            button.Width = 24;
            button.Height = 24;
            button.MinWidth = 24;
            button.MinHeight = 24;
            button.Padding = new Thickness(0);
            label.Visibility = Visibility.Collapsed;
            button.ToolTip = savedTip;
        }
    }

    void UpdateRemoteRuntimeBadge()
    {
        var runtime = remoteState?.Runtime;
        var current = remoteState?.Current;
        string? label = null;
        string? tip = null;
        string? fgKey = null;
        string? bgKey = null;

        switch (runtime)
        {
            case { State: "matching" } when current is not null:
                label = "已生效";
                tip = "远端 Codex 后台正在使用当前磁盘账号。";
                fgKey = "SuccessBrush";
                bgKey = "SuccessSoftBrush";
                break;
            case { State: "different", Email: { } email } when string.Equals(email, current?.Email, StringComparison.OrdinalIgnoreCase):
                label = "旧工作区";
                tip = "远端后台仍在使用同邮箱的旧工作区，重启远端 Codex 后生效。";
                fgKey = "WarningBrush";
                bgKey = "WarningSoftBrush";
                break;
            case { State: "different", Email: { } email }:
                label = "旧账号运行中";
                tip = $"远端后台仍在使用：{email}";
                fgKey = "WarningBrush";
                bgKey = "WarningSoftBrush";
                break;
            case { State: "different" }:
                label = "未生效";
                tip = "远端后台身份与磁盘账号不一致。";
                fgKey = "WarningBrush";
                bgKey = "WarningSoftBrush";
                break;
            case { State: "unverified" }:
                label = "状态未确认";
                tip = "无法确认远端后台正在使用的账号。";
                fgKey = "WarningBrush";
                bgKey = "WarningSoftBrush";
                break;
            case { State: "not_running" }:
                label = "后台未运行";
                tip = "远端 Codex 后台未运行，下次连接时将读取磁盘账号。";
                fgKey = "SecondaryTextBrush";
                bgKey = "HoverBrush";
                break;
        }

        if (label is null)
        {
            RemoteRuntimeBadge.Visibility = Visibility.Collapsed;
            RemoteCurrentDot.Fill = Res(current is not null ? "SuccessBrush" : "TertiaryTextBrush");
            return;
        }

        RemoteRuntime.Text = label;
        RemoteRuntime.Foreground = Res(fgKey!);
        RemoteRuntimeBadge.Background = Res(bgKey!);
        RemoteRuntimeBadge.ToolTip = tip;
        RemoteRuntimeBadge.Visibility = Visibility.Visible;
        RemoteCurrentDot.Fill = Res(runtime?.State is "different" or "unverified"
            ? "WarningBrush"
            : current is not null ? "SuccessBrush" : "TertiaryTextBrush");
    }

    void UpdateEmptyOverlays(Account[]? windowsItems, Account[]? remoteItems)
    {
        bool winEmpty = windowsState is not null && (windowsItems is null || windowsItems.Length == 0);
        WindowsEmptyText.Visibility = winEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (winEmpty)
            WindowsEmptyText.Text = windowsState?.Current is not null ? "当前登录尚未保存" : "暂无已保存账号";

        RemoteRead.Foreground = Res(remoteState is null && ActiveTarget is not null ? "PrimaryBrush" : "SecondaryTextBrush");

        if (ActiveTarget is null)
        {
            RemoteEmptyText.Visibility = Visibility.Visible;
            RemoteEmptyText.Text = "未发现 WSL 或 SSH 目标";
        }
        else if (remoteState is null)
        {
            RemoteEmptyText.Visibility = Visibility.Visible;
            RemoteEmptyText.Text = "点击刷新读取远端账号";
        }
        else if (remoteItems is null || remoteItems.Length == 0)
        {
            RemoteEmptyText.Visibility = Visibility.Visible;
            RemoteEmptyText.Text = remoteState.Current is not null ? "当前登录尚未保存" : "暂无已保存账号";
        }
        else
        {
            RemoteEmptyText.Visibility = Visibility.Collapsed;
        }
    }

    void UpdateIdleFooter()
    {
        StatusAccent.Visibility = Visibility.Collapsed;
        StatusTitle.Foreground = Res("TextBrush");

        if (SyncWindows)
        {
            if (ActiveTarget is null)
            {
                ReadinessChips.Visibility = Visibility.Collapsed;
                StatusTitle.Text = "未找到远端";
                StatusText.Text = "安装 WSL 或配置 ~/.ssh/config，或关闭同步替换单独切换 Windows。";
                StatusText.Visibility = Visibility.Visible;
                return;
            }
            if (remoteState is null)
            {
                ReadinessChips.Visibility = Visibility.Collapsed;
                StatusTitle.Text = "先读取远端账号";
                StatusText.Text = "点选远端账号后将联动选中 Windows 同账号。";
                StatusText.Visibility = Visibility.Visible;
                return;
            }
            if (SelectedAccount is not { } target)
            {
                ReadinessChips.Visibility = Visibility.Collapsed;
                StatusTitle.Text = "在远端保存或添加账号";
                StatusText.Visibility = Visibility.Collapsed;
                return;
            }

            bool winHas = windowsState?.Accounts.Any(x => x.Id == target.Id) ?? false;

            StatusTitle.Text = target.WorkspaceHint is not null ? $"{target.Email} · {target.WorkspaceHint}" : target.Email;
            ReadinessChips.Visibility = Visibility.Visible;
            SecondaryChip.Visibility = Visibility.Visible;
            SetChip(PrimaryChip, PrimaryChipText, winHas ? "Win ✓" : "Win 缺少", winHas ? "Success" : "Warning");
            SetChip(SecondaryChip, SecondaryChipText, "远端 ✓", "Success");

            if (!winHas)
            {
                StatusText.Text = "Windows 侧尚未保存此账号，可先在左侧添加或关闭同步替换。";
                StatusText.Visibility = Visibility.Visible;
            }
            else
            {
                StatusText.Visibility = Visibility.Collapsed;
            }
            return;
        }

        // Independent (unsynced) mode
        if (SelectedAccount is not { } single)
        {
            ReadinessChips.Visibility = Visibility.Collapsed;
            StatusTitle.Text = "请选择要切换的账号";
            StatusText.Visibility = Visibility.Collapsed;
            return;
        }

        StatusTitle.Text = single.WorkspaceHint is not null ? $"{single.Email} · {single.WorkspaceHint}" : single.Email;
        ReadinessChips.Visibility = Visibility.Visible;
        SecondaryChip.Visibility = Visibility.Collapsed;
        SetChip(PrimaryChip, PrimaryChipText, activeScope == SwitchScope.WindowsOnly ? "仅 Windows" : "仅远端", "Neutral");
        StatusText.Visibility = Visibility.Collapsed;
    }

    void SetChip(Border chip, TextBlock text, string label, string tone)
    {
        text.Text = label;
        switch (tone)
        {
            case "Success":
                chip.Background = Res("SuccessSoftBrush");
                text.Foreground = Res("SuccessBrush");
                break;
            case "Warning":
                chip.Background = Res("WarningSoftBrush");
                text.Foreground = Res("WarningBrush");
                break;
            default:
                chip.Background = Res("SubtleSurfaceBrush");
                text.Foreground = Res("SecondaryTextBrush");
                break;
        }
    }

    static string DisplayAccount(AccountStatus? status, HashSet<string> sharedEmails)
    {
        if (status?.Current is not { } account) return status is null ? "未读取" : "尚未登录";
        return sharedEmails.Contains(account.Email) ? $"{account.Email} · {account.ShortWorkspace}" : account.Email;
    }

    bool CanRestartRemote => remoteState?.Current is not null &&
        remoteState.Runtime?.State is "different" or "unverified";

    void UpdateEnabled()
    {
        if (!ready) return;
        SyncWindowsSwitch.IsEnabled = KeepConnectionSwitch.IsEnabled = Destination.IsEnabled =
            DiscoverButton.IsEnabled = RemoteAccounts.IsEnabled = !busy;
        WindowsAccounts.IsEnabled = !busy;
        WindowsLogin.IsEnabled = !busy;
        WindowsCapture.IsEnabled = !busy && windowsState?.Current is not null;
        RemoteRead.IsEnabled = RemoteLogin.IsEnabled = !busy && ActiveTarget is not null;
        RemoteCapture.IsEnabled = !busy && ActiveTarget is not null && remoteState?.Current is not null;
        RemoteRestart.Visibility = CanRestartRemote ? Visibility.Visible : Visibility.Collapsed;
        RemoteRestart.IsEnabled = !busy && CanRestartRemote;

        bool canSwitch = !busy && SelectedAccount is not null && !IsSelectedAlreadyActive() &&
            (activeScope == SwitchScope.WindowsOnly || ActiveTarget is not null);
        Switch.IsEnabled = canSwitch;
    }

    Brush Res(string key) => (Brush)FindResource(key);

    void SetStatus(string title, string? detail = null, string tone = "neutral")
    {
        hasTransientStatus = true;
        ReadinessChips.Visibility = Visibility.Collapsed;
        StatusTitle.Text = title;
        StatusTitle.Foreground = Res(tone == "error" ? "WarningBrush" : "TextBrush");
        if (tone is "success" or "error")
        {
            StatusAccent.Background = Res(tone == "error" ? "WarningBrush" : "SuccessBrush");
            StatusAccent.Visibility = Visibility.Visible;
        }
        else
        {
            StatusAccent.Visibility = Visibility.Collapsed;
        }
        StatusText.Text = detail;
        StatusText.Visibility = string.IsNullOrEmpty(detail) ? Visibility.Collapsed : Visibility.Visible;
    }

    async Task WorkAsync(string title, Func<CancellationToken, Task> action)
    {
        if (!ready || busy) return;
        busy = true;
        UpdateEnabled();
        ProgressBar.Visibility = Visibility.Visible;
        SetStatus(title);
        try { await action(lifetime.Token); }
        catch (OperationCanceledException)
        {
            if (!lifetime.IsCancellationRequested) SetStatus("已取消");
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException
            or System.ComponentModel.Win32Exception or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException
            or JsonException)
        {
            SetStatus("操作失败", error.Message, "error");
        }
        finally
        {
            busy = false;
            ProgressBar.Visibility = Visibility.Collapsed;
            RefreshControls();
        }
    }

    async Task<JsonElement> RemoteAsync(Target target, string action, string? account, CancellationToken token,
        IProgress<LoginPrompt>? progress = null)
    {
        if (sessionTarget != target || session?.Connected != true)
        {
            ReleaseRemote();
            session = await RemoteSession.ConnectAsync(target, token);
            sessionTarget = target;
        }
        try
        {
            return await session!.SendAsync(action, account, progress, token);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or JsonException)
        {
            ReleaseRemote();
            throw;
        }
    }

    void ReleaseRemote()
    {
        session?.Dispose();
        session = null;
        sessionTarget = null;
    }

    async Task ReadRemoteAsync(Target target, CancellationToken token)
    {
        try
        {
            remoteState = (await RemoteAsync(target, "status", null, token)).Deserialize<AccountStatus>(Runtime.Json);
        }
        finally { if (!KeepConnection) ReleaseRemote(); }
    }

    async void RefreshTargets(object sender, RoutedEventArgs e) => await RefreshEnvironmentAsync();

    internal Task RefreshEnvironmentAsync()
    {
        return WorkAsync("正在读取本机账号和远端列表…", async token =>
        {
            var previous = ActiveTarget;
            SetTargets(await Runtime.DiscoverAsync(token), previous);
            if (previous != ActiveTarget)
            {
                ReleaseRemote();
                remoteState = null;
            }
            windowsState = await Task.Run(windows.Status, token);
            if (ActiveTarget is { } target && KeepConnection) await ReadRemoteAsync(target, token);
            hasTransientStatus = false;
        });
    }

    async void DestinationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || refreshingControls || busy) return;
        ReleaseRemote();
        remoteState = null;
        hasTransientStatus = false;
        RefreshControls();
        if (ActiveTarget is not { } target || !KeepConnection) return;
        await WorkAsync("正在连接远端…", async token =>
        {
            await ReadRemoteAsync(target, token);
            hasTransientStatus = false;
        });
    }

    void SyncWindowsChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || busy) return;
        hasTransientStatus = false;
        RefreshControls();
    }

    async void KeepConnectionChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || busy) return;
        if (!KeepConnection)
        {
            ReleaseRemote();
            hasTransientStatus = false;
            RefreshControls();
            return;
        }
        if (ActiveTarget is not { } target) return;
        await WorkAsync("正在连接远端…", async token =>
        {
            await ReadRemoteAsync(target, token);
            hasTransientStatus = false;
        });
    }

    void WindowsAccountsPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!SyncWindows) return;
        // Allow interacting with ScrollBar while blocking clicks on Windows account rows.
        for (DependencyObject? node = e.OriginalSource as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ScrollBar) return;
            if (node is ListBoxItem)
            {
                e.Handled = true;
                return;
            }
        }
    }

    void ListChanged(object sender, SelectionChangedEventArgs e)
    {
        if (refreshingControls || busy) return;
        if (sender is not ListBox { SelectedItem: Account account } list) return;
        bool isWindows = ReferenceEquals(list, WindowsAccounts);
        if (isWindows && SyncWindows)
        {
            // Keep Windows locked to the Remote selection in Sync mode.
            RefreshControls();
            return;
        }
        selectedAccountId = account.Id;
        activeScope = SyncWindows ? SwitchScope.Both : (isWindows ? SwitchScope.WindowsOnly : SwitchScope.RemoteOnly);
        hasTransientStatus = false;
        RefreshControls();
    }

    async void ReadRemoteClicked(object sender, RoutedEventArgs e)
    {
        if (ActiveTarget is not { } target) return;
        await WorkAsync("正在读取远端账号…", async token =>
        {
            await ReadRemoteAsync(target, token);
            hasTransientStatus = false;
        });
    }

    async void RestartRemoteClicked(object sender, RoutedEventArgs e)
    {
        if (!CanRestartRemote || ActiveTarget is not { } target || remoteState?.Current is not { } account) return;
        if (!await ConfirmAsync("重启远端 Codex",
                $"请确认 {target.Label} 上的任务已结束并退出 ChatGPT Desktop。重启完成后重新打开 Desktop 即可连接。",
                "重启远端 Codex"))
            return;

        await WorkAsync("正在重启远端 Codex…", async token =>
        {
            try
            {
                var state = await RemoteAsync(target, "restart-daemon", account.Id, token);
                remoteState = state.Deserialize<AccountStatus>(Runtime.Json);
                if (remoteState?.Current?.Id != account.Id || remoteState.Runtime?.State is not ("matching" or "not_running"))
                {
                    SetStatus("远端账号待确认", "请点击刷新重新检查远端状态。", "error");
                    return;
                }
                if (remoteState.Runtime?.State == "not_running")
                    SetStatus("远端 Codex 已停止", "重新打开 ChatGPT Desktop 并连接远端。", "success");
                else
                    SetStatus("远端已应用新账号", "重新打开 ChatGPT Desktop 并连接远端。", "success");
            }
            finally { if (!KeepConnection) ReleaseRemote(); }
        });
    }

    async Task ManageAsync(bool local, string action, string? account, CancellationToken token,
        IProgress<LoginPrompt>? progress = null)
    {
        var target = ActiveTarget;
        if (local)
        {
            switch (action)
            {
                case "capture": await Task.Run(windows.Capture, token); break;
                case "login": await windows.LoginAsync(progress!, token); break;
                case "remove": await Task.Run(() => windows.Remove(account!), token); break;
            }
            windowsState = await Task.Run(windows.Status, token);
        }
        else if (target is not null)
        {
            try
            {
                await RemoteAsync(target, action, account, token, progress);
                await ReadRemoteAsync(target, token);
            }
            finally { if (!KeepConnection) ReleaseRemote(); }
        }
    }

    async void CaptureClicked(object sender, RoutedEventArgs e) =>
        await CaptureSideAsync((string)((Button)sender).Tag == "Windows");

    Task CaptureSideAsync(bool local) =>
        WorkAsync("正在保存当前账号…", async token =>
        {
            await ManageAsync(local, "capture", null, token);
            SetStatus("账号已保存", null, "success");
        });

    async void RemoveRowClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (busy || sender is not Button { DataContext: Account account, Tag: string side }) return;
        bool local = side == "Windows";
        if (local && SyncWindows) return;
        string where = local ? "Windows" : (ActiveTarget?.Label ?? "远端");
        if (!await ConfirmAsync("移除已保存账号", $"从 {where} 移除 {account.Email}？仅移除本地档案，不影响当前登录。", "移除"))
            return;

        await WorkAsync("正在移除账号…", async token =>
        {
            await ManageAsync(local, "remove", account.Id, token);
            SetStatus("账号已移除", null, "success");
        });
    }

    async void LoginClicked(object sender, RoutedEventArgs e) =>
        await LoginSideAsync((string)((Button)sender).Tag == "Windows");

    Task LoginSideAsync(bool local) =>
        WorkAsync("正在添加账号…", async token =>
        {
            using var login = CancellationTokenSource.CreateLinkedTokenSource(token);
            login.CancelAfter(TimeSpan.FromMinutes(15));
            loginCancellation = login;
            loginUrl = loginCode = null;
            LoginTargetLabel.Text = local ? "Windows 登录" : $"{ActiveTarget?.Name ?? "远端"} 登录";
            CopyLogin.Content = "复制";
            ShowLoginPrompt(new LoginPrompt(null, null));
            SetLoginMode(active: true);
            var progress = new Progress<LoginPrompt>(prompt =>
            {
                if (loginCancellation == login) ShowLoginPrompt(prompt);
            });
            try
            {
                await ManageAsync(local, "login", null, login.Token, progress);
                SetStatus("账号已添加", null, "success");
            }
            finally
            {
                loginCancellation = null;
                loginUrl = loginCode = null;
                LoginCodeText.Clear();
                SetLoginMode(active: false);
                AccountStateChanged?.Invoke();
            }
        });

    void SetLoginMode(bool active)
    {
        LoginPanel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        NormalFooter.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        FooterCard.SetResourceReference(Border.BorderBrushProperty, active ? "PrimaryBrush" : "BorderBrush");
    }

    void CancelLogin(object sender, RoutedEventArgs e) => loginCancellation?.Cancel();

    void ShowLoginPrompt(LoginPrompt prompt)
    {
        loginUrl = prompt.Url ?? loginUrl;
        loginCode = prompt.Code ?? loginCode;
        LoginCodeText.Text = loginCode is null ? "正在获取设备码…" : $"设备码  {loginCode}";
        CopyLogin.IsEnabled = loginCode is not null;
        OpenLogin.IsEnabled = loginCode is not null && loginUrl is not null;
        AccountStateChanged?.Invoke();
    }

    async void CopyLoginClicked(object sender, RoutedEventArgs e)
    {
        if (loginCode is null) return;
        try
        {
            Clipboard.SetText(loginCode);
            CopyLogin.Content = "已复制";
            await Task.Delay(1500);
            if (loginCode is not null) CopyLogin.Content = "复制";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            LoginCodeText.Focus();
            LoginCodeText.Select(LoginCodeText.Text.Length - loginCode.Length, loginCode.Length);
        }
    }

    void OpenLoginClicked(object sender, RoutedEventArgs e)
    {
        if (!Uri.TryCreate(loginUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.Host != "auth.openai.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.AbsolutePath != "/codex/device") return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { LoginCodeText.Text = $"{loginUrl}  {loginCode}"; }
    }

    Task<bool> ConfirmAsync(string title, string message, string acceptLabel)
    {
        confirmSource?.TrySetResult(false);
        confirmSource = new TaskCompletionSource<bool>();
        ConfirmTitle.Text = title;
        ConfirmMessage.Text = message;
        ConfirmAcceptButton.Content = acceptLabel;
        ConfirmOverlay.Visibility = Visibility.Visible;
        ConfirmAcceptButton.Focus();
        return confirmSource.Task;
    }

    void CloseConfirm(bool accepted)
    {
        ConfirmOverlay.Visibility = Visibility.Collapsed;
        var source = confirmSource;
        confirmSource = null;
        source?.TrySetResult(accepted);
    }

    void ConfirmAcceptClicked(object sender, RoutedEventArgs e) => CloseConfirm(true);
    void ConfirmCancelClicked(object sender, RoutedEventArgs e) => CloseConfirm(false);
    void ConfirmBackdropClicked(object sender, MouseButtonEventArgs e) => CloseConfirm(false);
    void ConfirmCardClicked(object sender, MouseButtonEventArgs e) => e.Handled = true;

    void WindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (ConfirmOverlay.Visibility == Visibility.Visible) CloseConfirm(false);
        else Dismiss();
        e.Handled = true;
    }

    internal void ApplyPreviewFixture(bool syncWindows = true, bool showLogin = false, bool staleRemote = true, bool selectActive = false)
    {
        var a1 = new Account(new string('a', 64), "alex@example.com", "9f4b2c10-a1b2-4c3d-8e9f");
        var a2 = new Account(new string('b', 64), "alex.work@example.com", "7a9c2e14-1234-5678-9abc");
        var a3 = new Account(new string('c', 64), "alex.work@example.com", "3f8b04d1-9876-5432-fedc");
        var target = new Target("WSL", "Ubuntu-24.04");
        SetTargets([target, new Target("SSH", "devbox")], target);
        windowsState = new AccountStatus(a1, [a1, a2, a3], @"C:\Users\dev\.codex\auth.json");
        remoteState = new AccountStatus(
            a1,
            [a1, a2],
            "/home/dev/.codex/auth.json",
            staleRemote ? new CliRuntime("different", a2.Email) : new CliRuntime("matching", a1.Email));
        SyncWindowsSwitch.IsChecked = syncWindows;
        activeScope = syncWindows ? SwitchScope.Both : SwitchScope.WindowsOnly;
        selectedAccountId = selectActive ? a1.Id : (syncWindows ? a2.Id : a3.Id);
        hasTransientStatus = false;
        RefreshControls();
        if (showLogin)
        {
            LoginTargetLabel.Text = "Windows 登录";
            ShowLoginPrompt(new LoginPrompt("https://auth.openai.com/codex/device", "A1BC-D2EFG"));
            SetLoginMode(active: true);
            ProgressBar.Visibility = Visibility.Visible;
        }
    }

    internal void VerifyAccountSelection(Account windowsAccount, Account remoteAccount)
    {
        var target = new Target("SSH", "test-host");
        SetTargets([target], target);
        // 1. Default Sync mode: Windows locked, selecting a Remote account highlights matching Windows account.
        if (!SyncWindows) throw new InvalidOperationException("SyncWindows should be enabled by default.");
        windowsState = new AccountStatus(windowsAccount, [windowsAccount, remoteAccount]);
        remoteState = new AccountStatus(windowsAccount, [windowsAccount, remoteAccount]);
        RefreshControls();

        RemoteAccounts.SelectedItem = RemoteAccounts.Items.OfType<Account>().Single(x => x.Id == remoteAccount.Id);
        if (SelectedAccount?.Id != remoteAccount.Id || !Switch.IsEnabled)
            throw new InvalidOperationException("Selecting an account on remote did not enable synced switching.");
        if ((WindowsAccounts.SelectedItem as Account)?.Id != remoteAccount.Id)
            throw new InvalidOperationException("Selecting a remote account did not highlight the matching Windows account.");
        if (SwitchLabel.Text != "切换两端账号")
            throw new InvalidOperationException("Synced switch button should describe switching both sides.");
        if (WindowsAccounts.Items.OfType<Account>().Any(x => x.CanRemove))
            throw new InvalidOperationException("Windows rows should be locked against direct removal while SyncWindows is enabled.");
        if (SelectedAccount.WorkspaceHint is not null)
            throw new InvalidOperationException("A unique email should be displayed without a workspace hint.");

        // Clicking/selecting a different Windows row directly while synced must stay locked to remote.
        WindowsAccounts.SelectedItem = WindowsAccounts.Items.OfType<Account>().Single(x => x.Id == windowsAccount.Id);
        if ((WindowsAccounts.SelectedItem as Account)?.Id != remoteAccount.Id)
            throw new InvalidOperationException("Windows selection changed despite SyncWindows lock.");

        // Selecting the already-active account on both sides turns the CTA button into "两端已是此账号".
        RemoteAccounts.SelectedItem = RemoteAccounts.Items.OfType<Account>().Single(x => x.Id == windowsAccount.Id);
        if (SwitchLabel.Text != "两端已是此账号" || Switch.IsEnabled || StatusText.Visibility == Visibility.Visible)
            throw new InvalidOperationException("Already-active synced selection should show status on the switch button without extra footer text.");

        // 2. Duplicate email workspace hint & stale remote runtime restart button
        remoteState = remoteState with
        {
            Accounts = [remoteAccount with { Email = windowsAccount.Email }],
            Runtime = new CliRuntime("different", windowsAccount.Email)
        };
        windowsState = windowsState with { Accounts = [windowsAccount] };
        RefreshControls();
        if (SelectedAccount?.WorkspaceHint is null || WindowsAccounts.Items.OfType<Account>().Single().WorkspaceHint is null)
            throw new InvalidOperationException("Accounts with the same email must show a workspace hint.");
        if (RemoteRestart.Visibility != Visibility.Visible || !Equals(RemoteRestart.Content, "重启远端 Codex"))
            throw new InvalidOperationException("The remote restart action should explain what it restarts.");

        // 3. Unsynced mode: Windows unlocks and switches independently from Remote.
        SyncWindowsSwitch.IsChecked = false;
        WindowsAccounts.SelectedItem = WindowsAccounts.Items.OfType<Account>().Single(x => x.Id == windowsAccount.Id);
        if (SelectedAccount?.Id != windowsAccount.Id || activeScope != SwitchScope.WindowsOnly ||
            RemoteAccounts.SelectedItem is not null || SwitchLabel.Text != "Windows 已是此账号" || Switch.IsEnabled)
            throw new InvalidOperationException("Unsynced selection of the active Windows account should show status on the button.");

        RemoteAccounts.SelectedItem = RemoteAccounts.Items.OfType<Account>().Single(x => x.Id == remoteAccount.Id);
        if (SelectedAccount?.Id != remoteAccount.Id || activeScope != SwitchScope.RemoteOnly ||
            WindowsAccounts.SelectedItem is not null || SwitchLabel.Text != "切换远端账号" || !Switch.IsEnabled)
            throw new InvalidOperationException("Unsynced Remote selection did not target Remote exclusively.");
    }

    internal void VerifyDeviceLoginControls()
    {
        var url = Runtime.ParseDeviceLoginPrompt("   \u001b[34mhttps://auth.openai.com/codex/device\u001b[0m");
        if (url?.Url is null) throw new InvalidOperationException("The device login URL was not parsed.");
        ShowLoginPrompt(url);
        if (OpenLogin.IsEnabled || CopyLogin.IsEnabled)
            throw new InvalidOperationException("Device login actions were enabled before the code arrived.");
        var code = Runtime.ParseDeviceLoginPrompt("   \u001b[0;34mA1BC-D2EFG\u001b[0m");
        if (code?.Code != "A1BC-D2EFG")
            throw new InvalidOperationException("The device code was not parsed from terminal output.");
        ShowLoginPrompt(code);
        if (!OpenLogin.IsEnabled || !CopyLogin.IsEnabled || LoginCodeText.Text != "设备码  A1BC-D2EFG")
            throw new InvalidOperationException("The UI did not show the device code and enable its actions.");
    }

    internal async Task VerifyLiveDevicePromptAsync(WindowsVault fixture)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var displayed = false;
        var progress = new Progress<LoginPrompt>(prompt =>
        {
            ShowLoginPrompt(prompt);
            if (!OpenLogin.IsEnabled || loginCode is null || !LoginCodeText.Text.EndsWith(loginCode)) return;
            displayed = true;
            timeout.Cancel();
        });
        try { await fixture.LoginAsync(progress, timeout.Token); }
        catch (OperationCanceledException) when (displayed) { return; }
        throw new InvalidOperationException("The installed Codex did not produce a displayable device login prompt.");
    }

    async void SwitchClicked(object sender, RoutedEventArgs e)
    {
        if (SelectedAccount is not { } account) return;
        var scope = SyncWindows ? SwitchScope.Both : activeScope;

        if (scope == SwitchScope.WindowsOnly)
        {
            await WorkAsync($"正在切换 Windows 到 {account.Email}…", async token =>
            {
                await Task.Run(() => windows.Prepare(account.Id), token);
                await Task.Run(() => windows.Activate(account.Id), token);
                windowsState = await Task.Run(windows.Status, token);
                if (windowsState.Current?.Id != account.Id)
                {
                    SetStatus("切换未完成", "Windows 未保存所选账号。", "error");
                    return;
                }
                SetStatus("Windows 账号已切换", "重启 ChatGPT Desktop 后生效，远端保持不变。", "success");
            });
            return;
        }

        if (ActiveTarget is not { } target) return;

        if (scope == SwitchScope.RemoteOnly)
        {
            await WorkAsync($"正在切换远端到 {account.Email}…", async token =>
            {
                var remoteSent = false;
                try
                {
                    await RemoteAsync(target, "prepare", account.Id, token);
                    remoteSent = true;
                    var activated = await RemoteAsync(target, "activate", account.Id, token);
                    var remoteAccount = activated.Deserialize<Account>(Runtime.Json);
                    if (remoteAccount?.Id != account.Id) throw new IOException("远端未保存所选账号。");
                    remoteState = remoteState is null ? new AccountStatus(remoteAccount, [remoteAccount])
                        : remoteState with { Current = remoteAccount };
                    await ReadRemoteAsync(target, token);
                    if (remoteState?.Current?.Id != account.Id)
                    {
                        SetStatus("切换未完成", $"{target.Label} 未保存所选账号。", "error");
                        return;
                    }
                    if (remoteState.Runtime?.State == "different")
                        SetStatus("远端仍在使用旧账号", "等任务结束并退出 Desktop，再点击「重启远端 Codex」。", "error");
                    else if (remoteState.Runtime?.State is not ("matching" or "not_running"))
                        SetStatus("远端账号待确认", "请刷新远端检查；需要重新加载时先退出 Desktop。", "error");
                    else
                        SetStatus("远端账号已切换", "仅切换了远端，Windows 保持不变。", "success");
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException)
                {
                    SetStatus(remoteSent ? "远端状态待确认" : "无法切换远端", error.Message, "error");
                }
                finally { if (!KeepConnection) ReleaseRemote(); }
            });
            return;
        }

        // Synced both-sides switch
        await WorkAsync($"正在切换到 {account.Email}…", async token =>
        {
            var remoteChanged = false;
            var remoteSent = false;
            var localChanged = false;
            try
            {
                await Task.Run(() => windows.Prepare(account.Id), token);
                await RemoteAsync(target, "prepare", account.Id, token);
                remoteSent = true;
                var activated = await RemoteAsync(target, "activate", account.Id, token);
                var remoteAccount = activated.Deserialize<Account>(Runtime.Json);
                if (remoteAccount?.Id != account.Id) throw new IOException("远端未保存所选账号。");
                remoteChanged = true;
                remoteState = remoteState is null ? new AccountStatus(remoteAccount, [remoteAccount])
                    : remoteState with { Current = remoteAccount };
                await Task.Run(() => windows.Activate(account.Id), token);
                localChanged = true;
                windowsState = await Task.Run(windows.Status, token);
                await ReadRemoteAsync(target, token);
                if (windowsState.Current?.Id != account.Id || remoteState?.Current?.Id != account.Id)
                {
                    var reverted = windowsState.Current?.Id != account.Id ? "Windows" : target.Label;
                    SetStatus("切换未完成", $"{reverted} 未保存所选账号。", "error");
                    return;
                }
                if (remoteState.Runtime?.State == "different")
                    SetStatus("远端仍在使用旧账号", "等任务结束并退出 Desktop，再点击「重启远端 Codex」。", "error");
                else if (remoteState.Runtime?.State is not ("matching" or "not_running"))
                    SetStatus("远端账号待确认", "请刷新远端检查；需要重新加载时先退出 Desktop。", "error");
                else
                    SetStatus("两端账号已切换", "重启 ChatGPT Desktop 后生效。", "success");
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException
                or JsonException or System.Security.Cryptography.CryptographicException)
            {
                SetStatus(localChanged ? "已切换，读取状态失败" :
                    remoteChanged ? "远端已切换，Windows 失败" :
                    remoteSent ? "远端待确认，Windows 未切换" : "无法切换", error.Message, "error");
            }
            finally { if (!KeepConnection) ReleaseRemote(); }
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        CloseConfirm(false);
        lifetime.Cancel();
        ReleaseRemote();
        base.OnClosed(e);
    }

    [StructLayout(LayoutKind.Sequential)] struct MousePoint { public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out MousePoint point);
}
