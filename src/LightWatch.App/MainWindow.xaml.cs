// File: Project-LightWatch-App/src/LightWatch.App/MainWindow.xaml.cs
// Purpose: MainWindow code-behind — binds Locked Logo #3, wires SystemTrayService &
//          minimize-to-tray behavior, hosts the Startup Restore Rules visual chart banner,
//          shows/hides ConsoleNavItem, and coordinates Servers List <-> Map + Onboarding.

using LightWatch.App.Services;
using LightWatch.App.Views;
using LightWatch.Core.Models;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.UI;

namespace LightWatch.App;

public sealed partial class MainWindow : Window
{
    private readonly SystemTrayService _trayService;
    private bool _isExiting;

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
        AppWindow.Resize(new SizeInt32(1200, 780));
        AppWindow.Closing += OnAppWindowClosing;

        ApplyBrandIcons();
        ApplyBackdropStyle(App.Runtime.Settings.BackdropStyle);
        ConsoleNavItem.Visibility = App.Runtime.Settings.AdvancedLogMode ? Visibility.Visible : Visibility.Collapsed;

        // Wire System Tray icon & quick menu
        string icoPath = System.IO.Path.Combine(App.Runtime.AppBaseDirectory, "Assets", "LightWatch.ico");
        _trayService = new SystemTrayService(icoPath, GetTrayMenuSnapshot);
        _trayService.OpenRequested += () => DispatcherQueue.TryEnqueue(ShowAndActivate);
        _trayService.ProfileRequested += slot => DispatcherQueue.TryEnqueue(() => App.Runtime.ActivateProfile(slot));
        _trayService.PanicRequested += () => DispatcherQueue.TryEnqueue(() => App.Runtime.TriggerPanicDisconnect());
        _trayService.QuitRequested += () => DispatcherQueue.TryEnqueue(ExitApplication);
        _trayService.Start();

        // Wire Startup Restore Rules Banner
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
        App.Runtime.AdvancedLogModeChanged += OnAdvancedLogModeChanged;

        Closed += (_, _) => _trayService.Dispose();

        UpdateWfpBadge(App.Runtime.FilterState);
        PartyDock.RefreshFromRuntime();
        ContentFrame.Navigate(typeof(DashboardPage));
    }

    private (string P1, string P2, string P3, string Status) GetTrayMenuSnapshot()
    {
        var profiles = App.Runtime.Settings.Profiles;
        string p1 = profiles.FirstOrDefault(p => p.Slot == 1)?.Name ?? "East Asia";
        string p2 = profiles.FirstOrDefault(p => p.Slot == 2)?.Name ?? "EU Ranked";
        string p3 = profiles.FirstOrDefault(p => p.Slot == 3)?.Name ?? "Custom";
        string status = App.Runtime.FilterState == "ARMED" ? "Protected" : "Passive";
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
        if (RootNavView.MenuItems.FirstOrDefault() is NavigationViewItem serversItem)
        {
            RootNavView.SelectedItem = serversItem;
        }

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
        if (File.Exists(icoPath))
        {
            AppWindow.SetIcon(icoPath);
        }

        string pngPath = System.IO.Path.Combine(App.Runtime.AppBaseDirectory, "Assets", "LightWatchLogo.png");
        if (File.Exists(pngPath))
        {
            TitleBarLogoImage.Source = new BitmapImage(new Uri(pngPath));
        }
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
                ContentFrame.Navigate(typeof(DashboardPage));
            }
        });
    }

    private void OnNavItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer?.Tag is not string tag) return;

        if (tag == "Servers" && ContentFrame.CurrentSourcePageType == typeof(DashboardPage))
        {
            ServersMapViewToggleRequested?.Invoke();
            return;
        }

        Type targetPage = tag switch
        {
            "Matches" => typeof(MatchesPage),
            "Invite" => typeof(InvitePage),
            "Discord" => typeof(DiscordPage),
            "Privacy" => typeof(PrivacyPage),
            "Console" => typeof(ConsolePage),
            "Settings" => typeof(SettingsPage),
            _ => typeof(DashboardPage)
        };

        if (ContentFrame.CurrentSourcePageType != targetPage)
        {
            ContentFrame.Navigate(targetPage);
        }
    }

    private void OnPanicClick(object sender, RoutedEventArgs e) => App.Runtime.TriggerPanicDisconnect();
    private void OnReconnectClick(object sender, RoutedEventArgs e) => App.Runtime.TriggerReconnect();

    private void OnNotificationRequested(InAppNotificationRequest req)
    {
        DispatcherQueue.TryEnqueue(() => NotificationHost.Show(req));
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
        DispatcherQueue.TryEnqueue(() => UpdateWfpBadge(newState));
    }

    private void UpdateWfpBadge(string state)
    {
        if (state == "ARMED")
        {
            WfpStateText.Text = "PROTECTED";
            WfpStateText.Foreground = new SolidColorBrush(Color.FromArgb(255, 103, 232, 249));
            WfpStateBadge.Background = new SolidColorBrush(Color.FromArgb(46, 40, 200, 255));
            WfpStateBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(165, 40, 200, 255));
            _trayService.UpdateTooltip($"Project LightWatch — Protected ({App.Runtime.Wfp.ActiveFilterCount} filters)");
        }
        else
        {
            WfpStateText.Text = "PASSIVE";
            WfpStateText.Foreground = new SolidColorBrush(Color.FromArgb(255, 148, 163, 184));
            WfpStateBadge.Background = new SolidColorBrush(Color.FromArgb(34, 148, 163, 184));
            WfpStateBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(75, 148, 163, 184));
            _trayService.UpdateTooltip("Project LightWatch — Passive");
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
}
