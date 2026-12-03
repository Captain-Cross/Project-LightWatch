// File: Project-LightWatch-App/src/LightWatch.App/MainWindow.xaml.cs
// Purpose: MainWindow code-behind — DPI-aware min window size (980x660 DIPs),
//          DISENGAGED/ENGAGED/BYPASSED status pill, Hotkeys/Squad/Match History routing,
//          SystemTrayService, 1-click lightwatch:// Auto-Bind & Join deep links.

using System.Runtime.InteropServices;
using LightWatch.App.Services;
using LightWatch.App.Views;
using LightWatch.Core.Models;
using LightWatch.Core.Network;
using LightWatch.Core.Squad;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace LightWatch.App;

public sealed partial class MainWindow : Window
{
    private const int MinWidthDips = 980;
    private const int MinHeightDips = 660;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    private readonly SystemTrayService _trayService;
    private bool _isExiting;
    private bool _wasPanicBypassed;
    private readonly UpdateCheckerService _updateChecker = new();
    private string _latestReleaseUrl = "https://github.com/Captain-Cross/Project-LightWatch/releases";

    public event Action? ServersMapViewToggleRequested;
    public event Action? ReplayTutorialRequested;
    public FrameworkElement PanicButtonAnchor => TopPanicButton;

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        AppWindow.Resize(new SizeInt32(1220, 800));
        ApplyMinimumWindowBounds();
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidSizeChange || args.DidPositionChange) ApplyMinimumWindowBounds();
        };
        AppWindow.Closing += OnAppWindowClosing;

        ApplyBrandIcons();
        ApplyBackdropStyle(App.Runtime.Settings.BackdropStyle);
        ConsoleNavItem.Visibility = App.Runtime.Settings.AdvancedLogMode ? Visibility.Visible : Visibility.Collapsed;

        string icoPath = System.IO.Path.Combine(App.Runtime.AppBaseDirectory, "Assets", "LightWatch.ico");
        _trayService = new SystemTrayService(icoPath, GetTrayMenuSnapshot);
        _trayService.OpenRequested += () => DispatcherQueue.TryEnqueue(ShowAndActivate);
        _trayService.ProfileRequested += slot => DispatcherQueue.TryEnqueue(() => App.Runtime.ActivateProfile(slot));
        _trayService.PanicRequested += () => DispatcherQueue.TryEnqueue(() => TriggerPanicFromUi());
        _trayService.QuitRequested += () => DispatcherQueue.TryEnqueue(ExitApplication);
        _trayService.Start();

        StartupRestoreBanner.RestoreAccepted += remember => App.Runtime.ApplyRestoredLastSessionRules(remember);
        StartupRestoreBanner.RestoreDeclined += remember => App.Runtime.DeclineRestoredLastSessionRules(remember);
        if (App.Runtime.ShouldPromptRestoreLastBlockers())
        {
            StartupRestoreBanner.ShowForStates(App.Runtime.Database, App.Runtime.Settings.LastSessionServerStates);
        }

        App.Runtime.FilterStateChanged += OnFilterStateChanged;
        App.Runtime.ActiveMatchChanged += OnActiveMatchChanged;
        App.Runtime.NotificationRequested += OnNotificationRequested;
        App.Runtime.DismissNewIpNotificationRequested += OnDismissNewIpRequested;
        App.Runtime.PendingDownvotesChanged += OnPendingDownvotesChanged;
        App.Runtime.PartyRosterChanged += OnPartyRosterChanged;
        App.Runtime.RelayConnectionStateChanged += _ => DispatcherQueue.TryEnqueue(() => PartyDock.RefreshFromRuntime());
        App.Runtime.AdvancedLogModeChanged += OnAdvancedLogModeChanged;
        App.Runtime.DatabaseSyncStatusChanged += OnDatabaseSyncStatusChanged;
        App.Runtime.DatabaseUpdateAvailableChanged += OnDatabaseUpdateAvailableChanged;
        if (App.Runtime.IsDatabaseSyncing) OnDatabaseSyncStatusChanged(true, "Downloading latest Overwatch Server Database from LWS...");

        Closed += (_, _) => _trayService.Dispose();

        UpdateWfpBadge(App.Runtime.FilterState);
        PartyDock.RefreshFromRuntime();
        ContentFrame.Navigate(typeof(DashboardPage));
        _ = CheckForGitHubUpdateAsync();
    }

    private void ApplyMinimumWindowBounds()
    {
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                IntPtr hwnd = WindowNative.GetWindowHandle(this);
                uint dpi = hwnd != IntPtr.Zero ? GetDpiForWindow(hwnd) : 96;
                double scale = dpi > 0 ? dpi / 96.0 : 1.0;

                int minW = (int)Math.Round(MinWidthDips * scale);
                int minH = (int)Math.Round(MinHeightDips * scale);

                if (presenter.PreferredMinimumWidth != minW) presenter.PreferredMinimumWidth = minW;
                if (presenter.PreferredMinimumHeight != minH) presenter.PreferredMinimumHeight = minH;
            }
        }
        catch { }
    }

    public void HandleDeepLinkUri(string rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri)) return;

        DispatcherQueue.TryEnqueue(async () =>
        {
            ShowAndActivate();

            string trimmed = rawUri.Trim().Trim('"');
            const string bindPrefix = "lightwatch://bind/";
            const string joinPrefix = "lightwatch://join/";
            const string syncPrefix = "lightwatch://sync/v1/";

            if (trimmed.StartsWith(bindPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string code = Uri.UnescapeDataString(trimmed[bindPrefix.Length..]).Trim().TrimEnd('/');
                App.Runtime.Logs.Log("Party", "Received 1-click lightwatch://bind deep link — redeeming with LWS...");

                LiveDiscordBindResult res = await App.Runtime.LiveRelay.RedeemDiscordBindCodeAsync(code);
                if (res.Bound && !string.IsNullOrWhiteSpace(res.Callsign))
                {
                    App.Runtime.Settings.DiscordUserId = res.UserId;
                    App.Runtime.Settings.DiscordUsername = res.Username;
                    App.Runtime.Settings.DiscordCallsign = res.Callsign;
                    App.Runtime.Settings.DiscordGuildId = res.GuildId;
                    App.Runtime.Settings.DiscordAvatarUrl = res.AvatarUrl;
                    App.Runtime.Settings.DiscordActionToken = res.ActionToken;
                    App.Runtime.SaveSettings();
                    App.Runtime.NotifyDiscordIdentityChanged(isNowLinked: true);

                    NotificationHost.Show(new InAppNotificationRequest
                    {
                        Trigger = NotificationTriggerType.PartyActivity,
                        Title = "DISCORD LINKED",
                        Subtitle = $"Auto-linked as {res.Callsign} (zero-OAuth).",
                        AutoDismissMs = 4200
                    });
                }
                else
                {
                    NotificationHost.Show(new InAppNotificationRequest
                    {
                        Trigger = NotificationTriggerType.RecoverySuggestion,
                        Title = "DISCORD LINK FAILED",
                        Subtitle = res.Message ?? "Could not redeem bind code. Run /lw bind for a fresh code.",
                        AutoDismissMs = 5000
                    });
                }

                SelectNavByTag("Discord");
                ContentFrame.Navigate(typeof(DiscordPage));
                return;
            }

            if (trimmed.StartsWith(joinPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string code = Uri.UnescapeDataString(trimmed[joinPrefix.Length..]).Trim().TrimEnd('/');
                App.Runtime.Logs.Log("Party", $"Received lightwatch://join/{code} deep link — opening Squad tab.");
                SelectNavByTag("Squad");
                ContentFrame.Navigate(typeof(InvitePage), code);
                return;
            }

            if (trimmed.StartsWith(syncPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string code = Uri.UnescapeDataString(trimmed[syncPrefix.Length..]).Trim().TrimEnd('/');
                App.Runtime.Logs.Log("Party", "Received lightwatch://sync deep link — opening Squad tab.");
                SelectNavByTag("Squad");
                ContentFrame.Navigate(typeof(InvitePage), code);
            }
        });
    }

    public void NavigateToDiscordHistory(string? highlightRoomId = null)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            SelectNavByTag("Discord");
            ContentFrame.Navigate(typeof(DiscordPage), highlightRoomId);
        });
    }

    public void NavigateToHotkeys()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            SelectNavByTag("Hotkeys");
            if (ContentFrame.CurrentSourcePageType != typeof(HotkeysPage))
            {
                ContentFrame.Navigate(typeof(HotkeysPage));
            }
        });
    }

    private void SelectNavByTag(string tag)
    {
        foreach (object item in RootNavView.MenuItems.Concat(RootNavView.FooterMenuItems))
        {
            if (item is NavigationViewItem nav && string.Equals(nav.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                RootNavView.SelectedItem = nav;
                return;
            }
        }
    }

    private (string P1, string P2, string P3, string Status) GetTrayMenuSnapshot()
    {
        var profiles = App.Runtime.Settings.Profiles;
        string p1 = profiles.FirstOrDefault(p => p.Slot == 1)?.Name ?? "East Asia";
        string p2 = profiles.FirstOrDefault(p => p.Slot == 2)?.Name ?? "EU Ranked";
        string p3 = profiles.FirstOrDefault(p => p.Slot == 3)?.Name ?? "Custom";
        string status = App.Runtime.FilterState == "ARMED" ? "Engaged" : "Disengaged";
        return (p1, p2, p3, status);
    }

    public void HideToTray() => AppWindow.Hide();

    public void ShowAndActivate()
    {
        AppWindow.Show();
        Activate();
    }

    public void ExitApplication()
    {
        _isExiting = true;
        _trayService.Dispose();
        Close();
    }

    public void NavigateToServersAndReplayTutorial()
    {
        SelectNavByTag("Servers");

        if (ContentFrame.CurrentSourcePageType != typeof(DashboardPage))
        {
            ContentFrame.Navigate(typeof(DashboardPage), "replay_tour");
        }
        else
        {
            DispatcherQueue.TryEnqueue(() => ReplayTutorialRequested?.Invoke());
        }
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_isExiting && App.Runtime.Settings.MinimizeToTray)
        {
            args.Cancel = true;
            AppWindow.Hide();
            App.Runtime.Logs.Log("Runtime", "Minimized to Windows system tray (protection stays active).");
        }
    }

    private void ApplyBrandIcons()
    {
        string icoPath = System.IO.Path.Combine(App.Runtime.AppBaseDirectory, "Assets", "LightWatch.ico");
        if (File.Exists(icoPath)) AppWindow.SetIcon(icoPath);

        string pngPath = System.IO.Path.Combine(App.Runtime.AppBaseDirectory, "Assets", "LightWatchLogo.png");
        if (File.Exists(pngPath)) TitleBarLogoImage.Source = new BitmapImage(new Uri(pngPath));
    }

    public void ApplyBackdropStyle(string? style)
    {
        SystemBackdrop = style switch
        {
            "Mica" => new MicaBackdrop { Kind = MicaKind.Base },
            "Acrylic" => new DesktopAcrylicBackdrop(),
            _ => new MicaBackdrop { Kind = MicaKind.BaseAlt }
        };
    }

    private void OnAdvancedLogModeChanged(bool enabled)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ConsoleNavItem.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            if (!enabled && ContentFrame.CurrentSourcePageType == typeof(ConsolePage))
            {
                SelectNavByTag("Servers");
                ContentFrame.Navigate(typeof(DashboardPage));
            }
        });
    }

    private void OnNavItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer?.Tag is not string tag) return;

        if (tag == "Shutdown")
        {
            ExitApplication();
            return;
        }

        if (tag == "Servers" && ContentFrame.CurrentSourcePageType == typeof(DashboardPage))
        {
            ServersMapViewToggleRequested?.Invoke();
            return;
        }

        Type targetPage = tag switch
        {
            "Squad"    => typeof(InvitePage),
            "Matches"  => typeof(MatchesPage),
            "Hotkeys"  => typeof(HotkeysPage),
            "Discord"  => typeof(DiscordPage),
            "Privacy"  => typeof(PrivacyPage),
            "Console"  => typeof(ConsolePage),
            "Settings" => typeof(SettingsPage),
            _          => typeof(DashboardPage)
        };

        if (ContentFrame.CurrentSourcePageType != targetPage)
        {
            ContentFrame.Navigate(targetPage);
        }
    }

    private void TriggerPanicFromUi()
    {
        _wasPanicBypassed = true;
        App.Runtime.TriggerPanicDisconnect();
    }

    private void OnPanicClick(object sender, RoutedEventArgs e) => TriggerPanicFromUi();

    private void OnReconnectClick(object sender, RoutedEventArgs e)
    {
        _wasPanicBypassed = false;
        App.Runtime.TriggerReconnect();
    }

    private void OnNotificationRequested(InAppNotificationRequest req)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (req.Trigger == NotificationTriggerType.PanicDeactivated)
            {
                _wasPanicBypassed = true;
                UpdateWfpBadge(App.Runtime.FilterState);
            }
            NotificationHost.Show(req);
        });
    }

    private void OnDismissNewIpRequested()
    {
        DispatcherQueue.TryEnqueue(() => NotificationHost.Hide(invokeDismissCallback: false));
    }

    private void OnPartyRosterChanged()
    {
        DispatcherQueue.TryEnqueue(() => PartyDock.RefreshFromRuntime());
    }

    private void OnFilterStateChanged(string newState)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (newState == "ARMED") _wasPanicBypassed = false;
            UpdateWfpBadge(newState);
        });
    }

    private void UpdateWfpBadge(string state)
    {
        if (state == "ARMED")
        {
            int blockedCount = App.Runtime.Wfp.ArmedDatacenterCodes.Count;
            WfpStateText.Text = blockedCount > 0 ? $"ENGAGED • {blockedCount} BLOCKED" : "ENGAGED";
            WfpStateText.Foreground = new SolidColorBrush(Color.FromArgb(255, 103, 232, 249));
            WfpStateDot.Fill = new SolidColorBrush(Color.FromArgb(255, 34, 197, 94));
            WfpStateBadge.Background = new SolidColorBrush(Color.FromArgb(48, 14, 165, 233));
            WfpStateBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(190, 40, 200, 255));
            ToolTipService.SetToolTip(WfpStateBadge, $"WFP kernel routing engaged ({App.Runtime.Wfp.ActiveFilterCount} active filters on Overwatch.exe)");
            _trayService.UpdateTooltip($"Project LightWatch — Engaged ({blockedCount} server(s) filtered)");
        }
        else if (_wasPanicBypassed)
        {
            WfpStateText.Text = "BYPASSED";
            WfpStateText.Foreground = new SolidColorBrush(Color.FromArgb(255, 253, 224, 71));
            WfpStateDot.Fill = new SolidColorBrush(Color.FromArgb(255, 245, 158, 11));
            WfpStateBadge.Background = new SolidColorBrush(Color.FromArgb(44, 245, 158, 11));
            WfpStateBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(175, 245, 158, 11));
            ToolTipService.SetToolTip(WfpStateBadge, "All filters cleared via Panic Reset — click Reconnect to restore your previous rules");
            _trayService.UpdateTooltip("Project LightWatch — Bypassed (Panic Reset)");
        }
        else
        {
            WfpStateText.Text = "DISENGAGED";
            WfpStateText.Foreground = new SolidColorBrush(Color.FromArgb(255, 148, 163, 184));
            WfpStateDot.Fill = new SolidColorBrush(Color.FromArgb(255, 100, 116, 139));
            WfpStateBadge.Background = new SolidColorBrush(Color.FromArgb(34, 100, 116, 139));
            WfpStateBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(90, 100, 116, 139));
            ToolTipService.SetToolTip(WfpStateBadge, "No server filters active — Overwatch routes normally");
            _trayService.UpdateTooltip("Project LightWatch — Disengaged");
        }
    }

    private void OnActiveMatchChanged(MatchRecord? match)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (match == null)
            {
                ActiveMatchBadge.Visibility = Visibility.Collapsed;
            }
            else
            {
                string routeSuffix = match.IsRelayedConnection ? " (RELAY)" : string.Empty;
                ActiveMatchText.Text = $"LIVE: {match.DetectedDatacenter.ToUpperInvariant()}{routeSuffix}";
                ActiveMatchBadge.Visibility = Visibility.Visible;
            }
        });
    }

    private void OnPendingDownvotesChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            int count;
            lock (App.Runtime.PendingDownvotes) { count = App.Runtime.PendingDownvotes.Count; }
            DownvoteNavBadge.Value = count;
            DownvoteNavBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        });
    }

    private async Task CheckForGitHubUpdateAsync()
    {
        UpdateCheckResult res = await _updateChecker.CheckForUpdatesAsync().ConfigureAwait(false);
        if (!res.UpdateAvailable) return;

        _latestReleaseUrl = res.ReleaseUrl;
        DispatcherQueue.TryEnqueue(() =>
        {
            UpdateAvailableText.Text = "Update v" + res.LatestVersion;
            UpdateAvailableButton.Visibility = Visibility.Visible;
        });
    }

    private void OnOpenUpdateReleaseClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _latestReleaseUrl,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void OnDatabaseSyncStatusChanged(bool isSyncing, string message)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            DbSyncOverlay.Visibility = isSyncing ? Visibility.Visible : Visibility.Collapsed;
            DbSyncSpinner.IsActive = isSyncing;
            if (!string.IsNullOrWhiteSpace(message))
            {
                DbSyncOverlayMessage.Text = message;
            }
        });
    }

    private void OnDatabaseUpdateAvailableChanged(bool available, string remoteVersion)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            DbUpdateAvailableText.Text = string.IsNullOrWhiteSpace(remoteVersion)
                ? "Server DB Update"
                : "Server DB Update (" + remoteVersion + ")";
            DbUpdateAvailableButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        });
    }

    private async void OnManualDbUpdateClick(object sender, RoutedEventArgs e)
    {
        DbUpdateAvailableButton.IsEnabled = false;
        try
        {
            await App.Runtime.SyncDatabaseAsync(reason: "Downloading latest Overwatch Server Database from LWS...");
        }
        finally
        {
            DbUpdateAvailableButton.IsEnabled = true;
        }
    }
}
