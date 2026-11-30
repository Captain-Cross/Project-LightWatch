// File: Project-LightWatch-App/src/LightWatch.App/Views/DashboardPage.xaml.cs
// Purpose: Phase 2.3/2.4 DashboardPage code-behind — layout-safe 4-step TeachingTip tour
//          (Step 4 anchored to MainWindow.PanicButtonAnchor), full-width Explorer-style sorting,
//          1-click Copy Rules for Discord, diagonal emerald/crimson 3-state rows, SVG flags,
//          3 Profiles, and Global Map toggle.

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using LightWatch.Core.Diagnostics;
using LightWatch.Core.Models;
using LightWatch.Core.Network;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.UI;

namespace LightWatch.App.Views;

public sealed class DatacenterRowItem : ObservableObject
{
    private string _latencyText = "—";
    private string _jitterText = "—";
    private string _lossText = "—";
    private double _avgMs = -1;
    private double _jitterMs = -1;
    private double _lossPercent = -1;
    private bool _isReachable;
    private ServerSelectionState _selectionState = ServerSelectionState.Default;

    private SolidColorBrush _latencyBrush = new(Color.FromArgb(255, 159, 176, 199));
    private Brush _rowBackgroundBrush = CreateDefaultGradient();
    private SolidColorBrush _rowBorderBrush = new(Color.FromArgb(85, 100, 116, 139));
    private SolidColorBrush _statusPillBgBrush = new(Color.FromArgb(30, 148, 163, 184));
    private SolidColorBrush _stateBadgeFgBrush = new(Color.FromArgb(255, 159, 176, 199));
    private string _stateBadgeText = "DEFAULT";

    public string Code { get; init; } = string.Empty;
    public string CodeUpper => Code.ToUpperInvariant();
    public string DisplayName { get; init; } = string.Empty;
    public string RegionGroup { get; init; } = string.Empty;
    public ImageSource? FlagImageSource { get; init; }

    public double AvgMs { get => _avgMs; set => _avgMs = value; }
    public double JitterMs { get => _jitterMs; set => _jitterMs = value; }
    public double LossPercent { get => _lossPercent; set => _lossPercent = value; }
    public bool IsReachable { get => _isReachable; set => _isReachable = value; }

    public string LatencyText { get => _latencyText; set => SetProperty(ref _latencyText, value); }
    public string JitterText { get => _jitterText; set => SetProperty(ref _jitterText, value); }
    public string LossText { get => _lossText; set => SetProperty(ref _lossText, value); }
    public SolidColorBrush LatencyBrush { get => _latencyBrush; set => SetProperty(ref _latencyBrush, value); }

    public Brush RowBackgroundBrush { get => _rowBackgroundBrush; set => SetProperty(ref _rowBackgroundBrush, value); }
    public SolidColorBrush RowBorderBrush { get => _rowBorderBrush; set => SetProperty(ref _rowBorderBrush, value); }
    public SolidColorBrush StatusPillBgBrush { get => _statusPillBgBrush; set => SetProperty(ref _statusPillBgBrush, value); }
    public SolidColorBrush StateBadgeFgBrush { get => _stateBadgeFgBrush; set => SetProperty(ref _stateBadgeFgBrush, value); }
    public string StateBadgeText { get => _stateBadgeText; set => SetProperty(ref _stateBadgeText, value); }

    public ServerSelectionState SelectionState
    {
        get => _selectionState;
        set
        {
            if (SetProperty(ref _selectionState, value)) ApplyStateVisuals(value);
        }
    }

    public void ApplyStateVisuals(ServerSelectionState state)
    {
        switch (state)
        {
            case ServerSelectionState.Preferred:
                RowBackgroundBrush = CreateWashGradient(
                    Color.FromArgb(72, 22, 163, 74),
                    Color.FromArgb(34, 21, 128, 61),
                    Color.FromArgb(24, 15, 29, 36));
                RowBorderBrush = new SolidColorBrush(Color.FromArgb(185, 34, 197, 94));
                StatusPillBgBrush = new SolidColorBrush(Color.FromArgb(52, 34, 197, 94));
                StateBadgeFgBrush = new SolidColorBrush(Color.FromArgb(255, 134, 239, 172));
                StateBadgeText = "✓ PREFERRED";
                break;

            case ServerSelectionState.Blocked:
                RowBackgroundBrush = CreateWashGradient(
                    Color.FromArgb(72, 220, 38, 38),
                    Color.FromArgb(34, 153, 27, 27),
                    Color.FromArgb(24, 28, 16, 26));
                RowBorderBrush = new SolidColorBrush(Color.FromArgb(185, 239, 68, 68));
                StatusPillBgBrush = new SolidColorBrush(Color.FromArgb(52, 239, 68, 68));
                StateBadgeFgBrush = new SolidColorBrush(Color.FromArgb(255, 252, 165, 165));
                StateBadgeText = "✕ BLOCKED";
                break;

            default:
                RowBackgroundBrush = CreateDefaultGradient();
                RowBorderBrush = new SolidColorBrush(Color.FromArgb(85, 100, 116, 139));
                StatusPillBgBrush = new SolidColorBrush(Color.FromArgb(32, 148, 163, 184));
                StateBadgeFgBrush = new SolidColorBrush(Color.FromArgb(255, 159, 176, 199));
                StateBadgeText = "DEFAULT";
                break;
        }
    }

    private static LinearGradientBrush CreateDefaultGradient() => CreateWashGradient(
        Color.FromArgb(46, 28, 40, 58),
        Color.FromArgb(32, 18, 26, 40),
        Color.FromArgb(38, 22, 32, 48));

    private static LinearGradientBrush CreateWashGradient(Color left, Color mid, Color right)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0.35)
        };
        brush.GradientStops.Add(new GradientStop { Color = left, Offset = 0.0 });
        brush.GradientStops.Add(new GradientStop { Color = mid, Offset = 0.42 });
        brush.GradientStops.Add(new GradientStop { Color = right, Offset = 1.0 });
        return brush;
    }
}

public sealed partial class DashboardPage : Page
{
    private readonly ObservableCollection<DatacenterRowItem> _rows = new();
    private string _sortColumn = "Ping";
    private bool _sortAscending = true;
    private bool _isMapView;
    private bool _forceTourOnLoad;

    public DashboardPage()
    {
        InitializeComponent();
        DatacentersListView.ItemsSource = _rows;

        OnboardingTip1.Target = SweepButton;
        OnboardingTip2.Target = ServerHeaderBar;
        OnboardingTip3.Target = Profile1Btn;
        OnboardingTip4.Target = App.MainWindowInstance?.PanicButtonAnchor ?? ResetAllBtn;

        LoadRowsFromDatabase();
        GlobalMapControl.LoadDatacenters(App.Runtime.Database);
        RefreshProfileButtons();
        UpdateViewToggleVisuals();

        if (App.Runtime.LastSweep != null)
        {
            ApplySweepResults(App.Runtime.LastSweep);
        }

        App.Runtime.SweepCompleted += OnSweepCompleted;
        App.Runtime.ServerStatesChanged += OnServerStatesChanged;
        App.Runtime.ActiveProfileChanged += OnActiveProfileChanged;
        App.Runtime.DatabaseUpdated += OnDatabaseUpdated;

        if (App.MainWindowInstance != null)
        {
            App.MainWindowInstance.ServersMapViewToggleRequested += OnServersNavToggleRequested;
            App.MainWindowInstance.ReplayTutorialRequested += OnReplayTutorialRequested;
        }

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string param && param.Equals("replay_tour", StringComparison.OrdinalIgnoreCase))
        {
            _forceTourOnLoad = true;
        }
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (_forceTourOnLoad || !App.Runtime.Settings.HasCompletedOnboarding)
        {
            _forceTourOnLoad = false;
            await StartOnboardingTourAsync();
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        CloseAllOnboardingTips();
        App.Runtime.SweepCompleted -= OnSweepCompleted;
        App.Runtime.ServerStatesChanged -= OnServerStatesChanged;
        App.Runtime.ActiveProfileChanged -= OnActiveProfileChanged;
        App.Runtime.DatabaseUpdated -= OnDatabaseUpdated;

        if (App.MainWindowInstance != null)
        {
            App.MainWindowInstance.ServersMapViewToggleRequested -= OnServersNavToggleRequested;
            App.MainWindowInstance.ReplayTutorialRequested -= OnReplayTutorialRequested;
        }
    }

    // -------------------------------------------------------------------------
    // 4-Step First-Run TeachingTip Onboarding Tour (Post-Layout Safe)
    // -------------------------------------------------------------------------
    private void OnReplayTutorialRequested() => DispatcherQueue?.TryEnqueue(() => _ = StartOnboardingTourAsync());

    private async Task StartOnboardingTourAsync()
    {
        _isMapView = false;
        UpdateViewToggleVisuals();
        CloseAllOnboardingTips();

        // Wait for WinUI 3 to measure and place all targets before opening Tip 1
        await Task.Delay(220);
        if (!IsLoaded) return;

        if (App.MainWindowInstance != null)
        {
            OnboardingTip4.Target = App.MainWindowInstance.PanicButtonAnchor;
        }

        OnboardingTip1.IsOpen = true;
    }

    private void OnTip1NextClick(TeachingTip sender, object args)
    {
        OnboardingTip1.IsOpen = false;
        OnboardingTip2.IsOpen = true;
    }

    private void OnTip2NextClick(TeachingTip sender, object args)
    {
        OnboardingTip2.IsOpen = false;
        OnboardingTip3.IsOpen = true;
    }

    private void OnTip3NextClick(TeachingTip sender, object args)
    {
        OnboardingTip3.IsOpen = false;
        OnboardingTip4.IsOpen = true;
    }

    private void OnTip4DoneClick(TeachingTip sender, object args) => FinishOnboardingTour();

    private void OnOnboardingSkipClick(TeachingTip sender, object args) => FinishOnboardingTour();

    private void CloseAllOnboardingTips()
    {
        OnboardingTip1.IsOpen = false;
        OnboardingTip2.IsOpen = false;
        OnboardingTip3.IsOpen = false;
        OnboardingTip4.IsOpen = false;
    }

    private void FinishOnboardingTour()
    {
        CloseAllOnboardingTips();
        if (!App.Runtime.Settings.HasCompletedOnboarding)
        {
            App.Runtime.Settings.HasCompletedOnboarding = true;
            App.Runtime.SaveSettings();
        }
    }

    // -------------------------------------------------------------------------
    // 1-Click Copy Active Server Rules for Discord
    // -------------------------------------------------------------------------
    private async void OnCopyRulesForDiscordClick(object sender, RoutedEventArgs e)
    {
        string? activeProfName = App.Runtime.Settings.ActiveProfileSlot is int slot
            ? App.Runtime.Settings.Profiles.FirstOrDefault(p => p.Slot == slot)?.Name
            : null;

        string md = DiscordRecapFormatter.FormatServerRulesBackup(
            App.Runtime.Database,
            App.Runtime.Settings.ServerStates,
            activeProfName,
            App.Runtime.Settings.StrictRelayContainment);

        var pkg = new DataPackage();
        pkg.SetText(md);
        Clipboard.SetContent(pkg);

        CopyRulesButtonText.Text = "Copied!";
        await Task.Delay(1600);
        if (CopyRulesButtonText != null) CopyRulesButtonText.Text = "Copy Rules";
    }

    private void OnSweepCompleted(LatencySweepReport report) => DispatcherQueue?.TryEnqueue(() => ApplySweepResults(report));
    private void OnServerStatesChanged() => DispatcherQueue?.TryEnqueue(SyncStatesFromRuntime);
    private void OnActiveProfileChanged(int? _) => DispatcherQueue?.TryEnqueue(RefreshProfileButtons);
    private void OnDatabaseUpdated() => DispatcherQueue?.TryEnqueue(() =>
    {
        LoadRowsFromDatabase();
        GlobalMapControl.LoadDatacenters(App.Runtime.Database);
    });

    private void OnServersNavToggleRequested() => DispatcherQueue?.TryEnqueue(() =>
    {
        _isMapView = !_isMapView;
        UpdateViewToggleVisuals();
    });

    private void LoadRowsFromDatabase()
    {
        _rows.Clear();
        foreach (DatacenterEntry dc in App.Runtime.Database.Datacenters)
        {
            ImageSource? flag = null;
            string flagPath = System.IO.Path.Combine(App.Runtime.FlagsDirectory, $"{dc.CountryCode}.svg");
            if (!string.IsNullOrWhiteSpace(dc.CountryCode) && File.Exists(flagPath))
            {
                flag = new SvgImageSource(new Uri(flagPath));
            }

            var item = new DatacenterRowItem
            {
                Code = dc.Code,
                DisplayName = dc.DisplayName,
                RegionGroup = dc.RegionGroup,
                FlagImageSource = flag
            };
            item.SelectionState = App.Runtime.GetServerState(dc.Code);
            item.ApplyStateVisuals(item.SelectionState);
            _rows.Add(item);
        }
    }

    private void SyncStatesFromRuntime()
    {
        foreach (DatacenterRowItem row in _rows)
        {
            ServerSelectionState st = App.Runtime.GetServerState(row.Code);
            row.SelectionState = st;
            row.ApplyStateVisuals(st);
        }
        GlobalMapControl.RefreshStates();
    }

    private void OnServerRowTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is Border { Tag: string code })
        {
            App.Runtime.ToggleServerState(code);
        }
    }

    private void OnServerRowDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is Border { Tag: string code })
        {
            e.Handled = true;
            App.Runtime.ResetServerToDefault(code);
        }
    }

    private void OnServerRowPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Border b) b.Opacity = 0.90;
    }

    private void OnServerRowPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Border b) b.Opacity = 1.0;
    }

    private void OnProfileClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string slotStr } && int.TryParse(slotStr, out int slot))
        {
            App.Runtime.ActivateProfile(slot);
        }
    }

    private void OnResetAllClick(object sender, RoutedEventArgs e)
    {
        App.Runtime.DeactivateProfile(playAudio: false, showNotification: false);
    }

    private void RefreshProfileButtons()
    {
        var bindings = App.Runtime.Hotkeys.GetActiveBindingsSnapshot()
            .ToDictionary(b => b.Action, b => b.DisplayLabel, StringComparer.OrdinalIgnoreCase);

        (Button Btn, TextBlock Txt, int Slot)[] slots =
        [
            (Profile1Btn, Profile1Text, 1),
            (Profile2Btn, Profile2Text, 2),
            (Profile3Btn, Profile3Text, 3)
        ];

        foreach ((Button btn, TextBlock txt, int slot) in slots)
        {
            ServerProfile? prof = App.Runtime.Settings.Profiles.FirstOrDefault(p => p.Slot == slot);
            string name = prof?.Name ?? $"Profile {slot}";
            string hk = bindings.TryGetValue($"PROFILE_{slot}", out string? label) ? $" [{label}]" : string.Empty;
            txt.Text = $"Profile {slot}: {name}{hk}";

            bool isActive = App.Runtime.Settings.ActiveProfileSlot == slot;
            if (isActive)
            {
                var glowBg = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
                glowBg.GradientStops.Add(new GradientStop { Color = Color.FromArgb(72, 40, 200, 255), Offset = 0.0 });
                glowBg.GradientStops.Add(new GradientStop { Color = Color.FromArgb(44, 14, 116, 168), Offset = 1.0 });
                btn.Background = glowBg;
                btn.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 103, 232, 249));
            }
            else
            {
                btn.Background = new SolidColorBrush(Color.FromArgb(85, 15, 23, 38));
                btn.BorderBrush = new SolidColorBrush(Color.FromArgb(85, 100, 116, 139));
            }
        }
    }

    private void OnShowListViewClick(object sender, RoutedEventArgs e)
    {
        _isMapView = false;
        UpdateViewToggleVisuals();
    }

    private void OnShowMapViewClick(object sender, RoutedEventArgs e)
    {
        _isMapView = true;
        UpdateViewToggleVisuals();
    }

    private void UpdateViewToggleVisuals()
    {
        ServerListContainer.Visibility = _isMapView ? Visibility.Collapsed : Visibility.Visible;
        GlobalMapControl.Visibility = _isMapView ? Visibility.Visible : Visibility.Collapsed;
        PageHeaderTitle.Text = _isMapView ? "Server Map" : "Server Control";

        var activeBg = new SolidColorBrush(Color.FromArgb(95, 56, 189, 248));
        var activeFg = new SolidColorBrush(Color.FromArgb(255, 244, 241, 234));
        var idleBg = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        var idleFg = new SolidColorBrush(Color.FromArgb(255, 159, 176, 199));

        ListViewToggleBtn.Background = _isMapView ? idleBg : activeBg;
        ListViewToggleBtn.Foreground = _isMapView ? idleFg : activeFg;
        MapViewToggleBtn.Background = _isMapView ? activeBg : idleBg;
        MapViewToggleBtn.Foreground = _isMapView ? activeFg : idleFg;
    }

    private void OnSortColumnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string col }) return;

        if (_sortColumn == col) _sortAscending = !_sortAscending;
        else { _sortColumn = col; _sortAscending = true; }

        ApplyCurrentSort();
    }

    private void ApplyCurrentSort()
    {
        IEnumerable<DatacenterRowItem> ordered = _sortColumn switch
        {
            "Server" => _sortAscending
                ? _rows.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase)
                : _rows.OrderByDescending(r => r.DisplayName, StringComparer.OrdinalIgnoreCase),

            "Region" => _sortAscending
                ? _rows.OrderBy(r => r.RegionGroup, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.DisplayName)
                : _rows.OrderByDescending(r => r.RegionGroup, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.DisplayName),

            "Ping" => _sortAscending
                ? _rows.OrderBy(r => r.IsReachable ? 0 : 1).ThenBy(r => r.AvgMs)
                : _rows.OrderBy(r => r.IsReachable ? 0 : 1).ThenByDescending(r => r.AvgMs),

            "Stability" => _sortAscending
                ? _rows.OrderBy(r => r.IsReachable ? 0 : 1).ThenBy(r => r.JitterMs)
                : _rows.OrderBy(r => r.IsReachable ? 0 : 1).ThenByDescending(r => r.JitterMs),

            "Loss" => _sortAscending
                ? _rows.OrderBy(r => r.LossPercent < 0 ? 999 : r.LossPercent)
                : _rows.OrderByDescending(r => r.LossPercent < 0 ? -1 : r.LossPercent),

            "Status" => _sortAscending
                ? _rows.OrderBy(r => r.SelectionState == ServerSelectionState.Preferred ? 0 : r.SelectionState == ServerSelectionState.Blocked ? 1 : 2)
                : _rows.OrderByDescending(r => r.SelectionState == ServerSelectionState.Preferred ? 0 : r.SelectionState == ServerSelectionState.Blocked ? 1 : 2),

            _ => _rows
        };

        List<DatacenterRowItem> sorted = ordered.ToList();
        _rows.Clear();
        foreach (DatacenterRowItem item in sorted) _rows.Add(item);

        UpdateSortHeaderArrows();
    }

    private void UpdateSortHeaderArrows()
    {
        string arrow = _sortAscending ? " ▲" : " ▼";
        SortHeaderServer.Text = "SERVER" + (_sortColumn == "Server" ? arrow : "");
        SortHeaderRegion.Text = "REGION" + (_sortColumn == "Region" ? arrow : "");
        SortHeaderPing.Text = "PING" + (_sortColumn == "Ping" ? arrow : "");
        SortHeaderStability.Text = "STABILITY" + (_sortColumn == "Stability" ? arrow : "");
        SortHeaderLoss.Text = "LOSS" + (_sortColumn == "Loss" ? arrow : "");
        SortHeaderStatus.Text = "STATUS" + (_sortColumn == "Status" ? arrow : "");
    }

    private async void OnRunSweepClick(object sender, RoutedEventArgs e)
    {
        SweepButton.IsEnabled = false;
        SweepSpinner.Visibility = Visibility.Visible;
        SweepSpinner.IsActive = true;

        try
        {
            await App.Runtime.RunSweepAsync();
        }
        finally
        {
            SweepSpinner.IsActive = false;
            SweepSpinner.Visibility = Visibility.Collapsed;
            SweepButton.IsEnabled = true;
        }
    }

    private void ApplySweepResults(LatencySweepReport report)
    {
        string lockStr = report.LikelyLockOnServers.Count > 0
            ? string.Join(", ", report.LikelyLockOnServers.Select(s => $"{s.DisplayName.Split('(')[0].Trim()} ({s.AvgMs:0} ms)"))
            : "None";
        RegionSummaryText.Text = $"Best Region: {report.EstimatedRegion}  •  Fastest: {lockStr}";

        var byCode = report.Results.ToDictionary(r => r.Code, StringComparer.OrdinalIgnoreCase);
        foreach (DatacenterRowItem row in _rows)
        {
            if (!byCode.TryGetValue(row.Code, out ProbeResult? p)) continue;

            row.IsReachable = p.Reachable;
            if (!p.Reachable)
            {
                row.AvgMs = -1;
                row.JitterMs = -1;
                row.LossPercent = 100;
                row.LatencyText = "Offline";
                row.JitterText = "—";
                row.LossText = "100%";
                row.LatencyBrush = new SolidColorBrush(Color.FromArgb(255, 148, 163, 184));
                continue;
            }

            row.AvgMs = p.AvgMs;
            row.JitterMs = p.JitterMs;
            row.LossPercent = p.LossPercent;
            row.LatencyText = $"{p.AvgMs:0} ms";
            row.JitterText = $"±{p.JitterMs:0} ms";
            row.LossText = $"{p.LossPercent:0}%";

            if (p.IsDegraded)
                row.LatencyBrush = new SolidColorBrush(Color.FromArgb(255, 245, 158, 11));
            else if (p.AvgMs <= 80)
                row.LatencyBrush = new SolidColorBrush(Color.FromArgb(255, 34, 197, 94));
            else if (p.AvgMs <= 145)
                row.LatencyBrush = new SolidColorBrush(Color.FromArgb(255, 245, 158, 11));
            else
                row.LatencyBrush = new SolidColorBrush(Color.FromArgb(255, 239, 68, 68));
        }

        GlobalMapControl.ApplySweepResults(report);
        ApplyCurrentSort();
    }
}