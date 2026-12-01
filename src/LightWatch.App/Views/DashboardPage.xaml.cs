// File: Project-LightWatch-App/src/LightWatch.App/Views/DashboardPage.xaml.cs
// Purpose: Server Control code-behind — dynamic 1-8 Profile Bar + full Profile Manager
//          ContentDialog (create, delete, rename, pre-configure per-server rules),
//          progressive wave ping streaming, LWS reliability scores, and 4-step tour.

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using LightWatch.Core.Diagnostics;
using LightWatch.Core.Models;
using LightWatch.Core.Native;
using LightWatch.Core.Network;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace LightWatch.App.Views;

public sealed class ProfilePillItem
{
    public int Slot { get; init; }
    public string Label { get; init; } = string.Empty;
    public string TooltipText { get; init; } = string.Empty;
    public Brush BgBrush { get; init; } = new SolidColorBrush(Color.FromArgb(85, 15, 23, 38));
    public SolidColorBrush BorderBrush { get; init; } = new(Color.FromArgb(85, 100, 116, 139));
}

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
    private string _stateBadgeText = "NO FILTER";

    public string Code { get; init; } = string.Empty;
    public string CodeUpper => Code.ToUpperInvariant();
    public string CodeAndReliability { get; init; } = string.Empty;
    public string ReliabilityTooltip { get; init; } = string.Empty;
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

    public void ApplyProbeResult(ProbeResult p)
    {
        IsReachable = p.Reachable;
        if (!p.Reachable)
        {
            AvgMs = -1;
            JitterMs = -1;
            LossPercent = 100;
            LatencyText = "Offline";
            JitterText = "—";
            LossText = "100%";
            LatencyBrush = new SolidColorBrush(Color.FromArgb(255, 148, 163, 184));
            return;
        }

        AvgMs = p.AvgMs;
        JitterMs = p.JitterMs;
        LossPercent = p.LossPercent;
        LatencyText = string.Format("{0:0} ms", p.AvgMs);
        JitterText = string.Format("±{0:0} ms", p.JitterMs);
        LossText = string.Format("{0:0}%", p.LossPercent);

        if (p.IsDegraded)
            LatencyBrush = new SolidColorBrush(Color.FromArgb(255, 245, 158, 11));
        else if (p.AvgMs <= 80)
            LatencyBrush = new SolidColorBrush(Color.FromArgb(255, 34, 197, 94));
        else if (p.AvgMs <= 145)
            LatencyBrush = new SolidColorBrush(Color.FromArgb(255, 245, 158, 11));
        else
            LatencyBrush = new SolidColorBrush(Color.FromArgb(255, 239, 68, 68));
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
                StateBadgeText = "✓ FORCED";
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
                StateBadgeText = "NO FILTER";
                break;
        }
    }

    private static LinearGradientBrush CreateDefaultGradient() => CreateWashGradient(
        Color.FromArgb(46, 28, 40, 58),
        Color.FromArgb(32, 18, 26, 40),
        Color.FromArgb(38, 22, 32, 48));

    private static LinearGradientBrush CreateWashGradient(Color left, Color mid, Color right)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0.35) };
        brush.GradientStops.Add(new GradientStop { Color = left, Offset = 0.0 });
        brush.GradientStops.Add(new GradientStop { Color = mid, Offset = 0.42 });
        brush.GradientStops.Add(new GradientStop { Color = right, Offset = 1.0 });
        return brush;
    }
}

public sealed partial class DashboardPage : Page
{
    private readonly ObservableCollection<DatacenterRowItem> _rows = new();
    private readonly ObservableCollection<ProfilePillItem> _profilePills = new();
    private string _sortColumn = "Ping";
    private bool _sortAscending = true;
    private bool _isMapView;
    private bool _forceTourOnLoad;
    private int _probedInCurrentSweep;

    public DashboardPage()
    {
        InitializeComponent();
        DatacentersListView.ItemsSource = _rows;
        ProfilesItemsControl.ItemsSource = _profilePills;

        OnboardingTip1.Target = SweepButton;
        OnboardingTip2.Target = ServerHeaderBar;
        OnboardingTip3.Target = ProfilesBarContainer;
        OnboardingTip4.Target = App.MainWindowInstance?.PanicButtonAnchor ?? ResetAllBtn;

        LoadRowsFromDatabase();
        GlobalMapControl.LoadDatacenters(App.Runtime.Database);
        RefreshProfileButtons();
        UpdateViewToggleVisuals();
        OwMissingInfoBar.IsOpen = App.Runtime.OverwatchExePaths.Count == 0;

        if (App.Runtime.LastSweep != null)
        {
            ApplySweepResults(App.Runtime.LastSweep);
        }

        App.Runtime.ServerProbed += OnServerProbed;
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
        App.Runtime.ServerProbed -= OnServerProbed;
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

    private async void OnLocateOverwatchClick(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance == null) return;

        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".exe");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindowInstance));

            StorageFile? file = await picker.PickSingleFileAsync();
            if (file == null || !File.Exists(file.Path)) return;

            if (!App.Runtime.Settings.CustomOverwatchPaths.Contains(file.Path, StringComparer.OrdinalIgnoreCase))
            {
                App.Runtime.Settings.CustomOverwatchPaths.Add(file.Path);
                App.Runtime.SaveSettings();
            }

            App.Runtime.OverwatchExePaths = SystemInterop.FindOverwatchExecutables(App.Runtime.Settings.CustomOverwatchPaths);
            OwMissingInfoBar.IsOpen = App.Runtime.OverwatchExePaths.Count == 0;
            App.Runtime.Logs.Log("Runtime", "Added Overwatch.exe path: " + file.Path);
        }
        catch (Exception ex)
        {
            OwMissingInfoBar.Message = "File picker unavailable while elevated — paste your Overwatch.exe path in Settings -> Overwatch Game Location.";
            App.Runtime.Logs.Log("Warning", "FileOpenPicker unavailable under elevation: " + ex.Message);
        }
    }

    // -------------------------------------------------------------------------
    // Full Server Profile Manager (Create / Delete / Rename / Pre-Configure)
    // -------------------------------------------------------------------------
    private async void OnManageProfilesClick(object sender, RoutedEventArgs e)
    {
        List<ServerProfile> working = App.Runtime.Settings.Profiles
            .OrderBy(p => p.Slot)
            .Select(p => new ServerProfile
            {
                Slot = p.Slot,
                Name = p.Name,
                IsDefaultOnLaunch = p.IsDefaultOnLaunch,
                ServerStates = new Dictionary<string, ServerSelectionState>(p.ServerStates, StringComparer.OrdinalIgnoreCase)
            })
            .ToList();

        if (working.Count == 0) working = AppSettings.CreateDefaultProfiles();

        ServerProfile selected = working[0];
        var profileList = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 250 };
        var nameBox = new TextBox { Header = "Profile Name", PlaceholderText = "e.g. Tokyo Solo Queue" };
        var launchDefaultCheck = new CheckBox { Content = "Activate automatically when LightWatch launches" };
        var rulesPanel = new StackPanel { Spacing = 5 };
        var countHint = new TextBlock { FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromArgb(255, 159, 176, 199)) };

        bool suppressingEvents = false;

        void UpdateRuleSummaryText()
        {
            int forced = selected.ServerStates.Values.Count(v => v == ServerSelectionState.Preferred);
            int blocked = selected.ServerStates.Values.Count(v => v == ServerSelectionState.Blocked);
            countHint.Text = string.Format(
                "Pre-configured rules: {0} Forced (Green), {1} Blocked (Red) • Click any server below to cycle",
                forced, blocked);
        }

        void RebuildServerRulesEditor()
        {
            rulesPanel.Children.Clear();
            UpdateRuleSummaryText();

            foreach (DatacenterEntry dc in App.Runtime.Database.Datacenters)
            {
                selected.ServerStates.TryGetValue(dc.Code, out ServerSelectionState st);
                var btn = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 6, 10, 6),
                    Tag = dc.Code
                };

                void ApplyBtnLook(ServerSelectionState state)
                {
                    string badge = state switch
                    {
                        ServerSelectionState.Preferred => "✓ FORCE",
                        ServerSelectionState.Blocked   => "✕ BLOCK",
                        _                              => "NO FILTER"
                    };
                    Color fg = state switch
                    {
                        ServerSelectionState.Preferred => Color.FromArgb(255, 134, 239, 172),
                        ServerSelectionState.Blocked   => Color.FromArgb(255, 252, 165, 165),
                        _                              => Color.FromArgb(255, 159, 176, 199)
                    };
                    Color bg = state switch
                    {
                        ServerSelectionState.Preferred => Color.FromArgb(52, 22, 163, 74),
                        ServerSelectionState.Blocked   => Color.FromArgb(52, 220, 38, 38),
                        _                              => Color.FromArgb(35, 30, 41, 59)
                    };

                    var rowGrid = new Grid();
                    rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var left = new TextBlock
                    {
                        Text = string.Format("{0} ({1})", dc.DisplayName, dc.Code.ToUpperInvariant()),
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var right = new TextBlock
                    {
                        Text = badge,
                        FontSize = 11,
                        FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                        Foreground = new SolidColorBrush(fg),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(right, 1);
                    rowGrid.Children.Add(left);
                    rowGrid.Children.Add(right);

                    btn.Content = rowGrid;
                    btn.Background = new SolidColorBrush(bg);
                }

                ApplyBtnLook(st);
                btn.Click += (_, _) =>
                {
                    selected.ServerStates.TryGetValue(dc.Code, out ServerSelectionState cur);
                    ServerSelectionState next = cur switch
                    {
                        ServerSelectionState.Default   => ServerSelectionState.Preferred,
                        ServerSelectionState.Preferred => ServerSelectionState.Blocked,
                        _                              => ServerSelectionState.Default
                    };
                    if (next == ServerSelectionState.Default) selected.ServerStates.Remove(dc.Code);
                    else selected.ServerStates[dc.Code] = next;

                    ApplyBtnLook(next);
                    UpdateRuleSummaryText();
                };

                rulesPanel.Children.Add(btn);
            }
        }

        string FormatProfileRowLabel(ServerProfile p)
        {
            string hkTag = p.Slot <= 3 ? " [P" + p.Slot + "]" : "";
            string defTag = p.IsDefaultOnLaunch ? " ★" : "";
            return p.Name + hkTag + defTag;
        }

        void RefreshProfileList(int selectSlot)
        {
            suppressingEvents = true;
            profileList.Items.Clear();
            List<ServerProfile> ordered = working.OrderBy(x => x.Slot).ToList();
            foreach (ServerProfile p in ordered)
            {
                profileList.Items.Add(new ListViewItem { Content = FormatProfileRowLabel(p), Tag = p.Slot });
            }

            int idx = ordered.FindIndex(p => p.Slot == selectSlot);
            if (idx < 0) idx = 0;
            profileList.SelectedIndex = idx;
            selected = ordered[idx];

            nameBox.Text = selected.Name;
            launchDefaultCheck.IsChecked = selected.IsDefaultOnLaunch;
            RebuildServerRulesEditor();
            suppressingEvents = false;
        }

        profileList.SelectionChanged += (_, _) =>
        {
            if (suppressingEvents) return;
            if (profileList.SelectedItem is ListViewItem { Tag: int slot })
            {
                ServerProfile? match = working.FirstOrDefault(p => p.Slot == slot);
                if (match != null)
                {
                    selected = match;
                    suppressingEvents = true;
                    nameBox.Text = selected.Name;
                    launchDefaultCheck.IsChecked = selected.IsDefaultOnLaunch;
                    suppressingEvents = false;
                    RebuildServerRulesEditor();
                }
            }
        };

        nameBox.TextChanged += (_, _) =>
        {
            if (suppressingEvents) return;
            selected.Name = string.IsNullOrWhiteSpace(nameBox.Text) ? "Profile " + selected.Slot : nameBox.Text.Trim();
            if (profileList.SelectedItem is ListViewItem item)
            {
                item.Content = FormatProfileRowLabel(selected);
            }
        };

        launchDefaultCheck.Click += (_, _) =>
        {
            if (suppressingEvents) return;
            bool isChecked = launchDefaultCheck.IsChecked == true;
            foreach (ServerProfile p in working) p.IsDefaultOnLaunch = false;
            selected.IsDefaultOnLaunch = isChecked;
            RefreshProfileList(selected.Slot);
        };

        var addBtn = new Button { Content = "+ New Profile", HorizontalAlignment = HorizontalAlignment.Stretch };
        addBtn.Click += (_, _) =>
        {
            if (working.Count >= 8) return;
            int nextSlot = Enumerable.Range(1, 8).First(s => !working.Any(p => p.Slot == s));
            var created = new ServerProfile { Slot = nextSlot, Name = "Profile " + nextSlot };
            working.Add(created);
            RefreshProfileList(created.Slot);
        };

        var saveCurrentBtn = new Button { Content = "Copy Current Table", HorizontalAlignment = HorizontalAlignment.Stretch };
        saveCurrentBtn.Click += (_, _) =>
        {
            selected.ServerStates = App.Runtime.GetServerStatesSnapshot();
            RebuildServerRulesEditor();
        };

        var deleteBtn = new Button
        {
            Content = "Delete Selected",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = new SolidColorBrush(Color.FromArgb(65, 239, 68, 68))
        };
        deleteBtn.Click += (_, _) =>
        {
            if (working.Count <= 1) return;
            working.Remove(selected);
            RefreshProfileList(working[0].Slot);
        };

        var leftCol = new StackPanel { Spacing = 8, Width = 185 };
        leftCol.Children.Add(new TextBlock { Text = "Profiles (Max 8)", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        leftCol.Children.Add(profileList);
        leftCol.Children.Add(addBtn);
        leftCol.Children.Add(saveCurrentBtn);
        leftCol.Children.Add(deleteBtn);

        var rightCol = new StackPanel { Spacing = 8 };
        rightCol.Children.Add(nameBox);
        rightCol.Children.Add(launchDefaultCheck);
        rightCol.Children.Add(countHint);
        rightCol.Children.Add(new ScrollViewer { MaxHeight = 290, Content = rulesPanel });

        var rootGrid = new Grid { ColumnSpacing = 16, Width = 660 };
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(leftCol, 0);
        Grid.SetColumn(rightCol, 1);
        rootGrid.Children.Add(leftCol);
        rootGrid.Children.Add(rightCol);

        RefreshProfileList(App.Runtime.Settings.ActiveProfileSlot ?? working[0].Slot);

        var dialog = new ContentDialog
        {
            Title = "Server Profile Manager",
            Content = rootGrid,
            PrimaryButtonText = "Save Profiles",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = ElementTheme.Dark,
            XamlRoot = XamlRoot
        };
        // Override WinUI 3's default 548px ContentDialogMaxWidth so the 2-column editor never clips
        dialog.Resources["ContentDialogMaxWidth"] = 740d;

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            App.Runtime.Settings.Profiles = working.OrderBy(p => p.Slot).ToList();
            if (App.Runtime.Settings.ActiveProfileSlot is int activeSlot &&
                !working.Any(p => p.Slot == activeSlot))
            {
                App.Runtime.Settings.ActiveProfileSlot = null;
            }
            App.Runtime.SaveSettings();
            RefreshProfileButtons();
        }
    }

    private void OnDynamicProfileClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int slot })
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
            .Where(b => b.VKey != 0)
            .ToDictionary(b => b.Action, b => b.DisplayLabel, StringComparer.OrdinalIgnoreCase);

        _profilePills.Clear();
        foreach (ServerProfile prof in App.Runtime.Settings.Profiles.OrderBy(p => p.Slot))
        {
            string profileKey = "PROFILE_" + prof.Slot;
            string hk = bindings.TryGetValue(profileKey, out string? label) ? " [" + label + "]" : string.Empty;
            bool isActive = App.Runtime.Settings.ActiveProfileSlot == prof.Slot;
            int forced = prof.ServerStates.Values.Count(v => v == ServerSelectionState.Preferred);
            int blocked = prof.ServerStates.Values.Count(v => v == ServerSelectionState.Blocked);

            Brush bg;
            SolidColorBrush border;
            if (isActive)
            {
                var glowBg = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
                glowBg.GradientStops.Add(new GradientStop { Color = Color.FromArgb(72, 40, 200, 255), Offset = 0.0 });
                glowBg.GradientStops.Add(new GradientStop { Color = Color.FromArgb(44, 14, 116, 168), Offset = 1.0 });
                bg = glowBg;
                border = new SolidColorBrush(Color.FromArgb(255, 103, 232, 249));
            }
            else
            {
                bg = new SolidColorBrush(Color.FromArgb(85, 15, 23, 38));
                border = new SolidColorBrush(Color.FromArgb(85, 100, 116, 139));
            }

            string defaultNote = prof.IsDefaultOnLaunch ? " • Launch Default" : string.Empty;
            _profilePills.Add(new ProfilePillItem
            {
                Slot = prof.Slot,
                Label = prof.Name + hk,
                TooltipText = string.Format("{0} • {1} Forced, {2} Blocked{3}", prof.Name, forced, blocked, defaultNote),
                BgBrush = bg,
                BorderBrush = border
            });
        }
    }

    // -------------------------------------------------------------------------
    // 4-Step First-Run TeachingTip Onboarding Tour
    // -------------------------------------------------------------------------
    private void OnReplayTutorialRequested() => DispatcherQueue?.TryEnqueue(() => _ = StartOnboardingTourAsync());

    private async Task StartOnboardingTourAsync()
    {
        _isMapView = false;
        UpdateViewToggleVisuals();
        CloseAllOnboardingTips();

        await Task.Delay(220);
        if (!IsLoaded) return;

        if (App.MainWindowInstance != null)
        {
            OnboardingTip4.Target = App.MainWindowInstance.PanicButtonAnchor;
        }

        OnboardingTip1.IsOpen = true;
    }

    private void OnTip1NextClick(TeachingTip sender, object args) { OnboardingTip1.IsOpen = false; OnboardingTip2.IsOpen = true; }
    private void OnTip2NextClick(TeachingTip sender, object args) { OnboardingTip2.IsOpen = false; OnboardingTip3.IsOpen = true; }
    private void OnTip3NextClick(TeachingTip sender, object args) { OnboardingTip3.IsOpen = false; OnboardingTip4.IsOpen = true; }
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
            App.Runtime.GetServerStatesSnapshot(),
            activeProfName,
            App.Runtime.Settings.StrictRelayContainment);

        var pkg = new DataPackage();
        pkg.SetText(md);
        Clipboard.SetContent(pkg);

        CopyRulesButtonText.Text = "Copied!";
        await Task.Delay(1600);
        if (CopyRulesButtonText != null) CopyRulesButtonText.Text = "Copy Rules";
    }

    private void OnServerProbed(ProbeResult result) => DispatcherQueue?.TryEnqueue(() =>
    {
        _probedInCurrentSweep++;
        DatacenterRowItem? row = _rows.FirstOrDefault(r => r.Code.Equals(result.Code, StringComparison.OrdinalIgnoreCase));
        row?.ApplyProbeResult(result);
        RegionSummaryText.Text = string.Format("Testing closest servers first ({0}/{1})…", _probedInCurrentSweep, _rows.Count);
    });

    private void OnSweepCompleted(LatencySweepReport report) => DispatcherQueue?.TryEnqueue(() => ApplySweepResults(report));

    private void OnServerStatesChanged() => DispatcherQueue?.TryEnqueue(() =>
    {
        OwMissingInfoBar.IsOpen = App.Runtime.OverwatchExePaths.Count == 0;
        SyncStatesFromRuntime();
    });

    private void OnActiveProfileChanged(int? _) => DispatcherQueue?.TryEnqueue(RefreshProfileButtons);

    private void OnDatabaseUpdated() => DispatcherQueue?.TryEnqueue(() =>
    {
        LoadRowsFromDatabase();
        GlobalMapControl.LoadDatacenters(App.Runtime.Database);
        if (App.Runtime.LastSweep != null) ApplySweepResults(App.Runtime.LastSweep);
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
            string flagPath = System.IO.Path.Combine(App.Runtime.FlagsDirectory, dc.CountryCode + ".svg");
            if (!string.IsNullOrWhiteSpace(dc.CountryCode) && File.Exists(flagPath))
            {
                flag = new SvgImageSource(new Uri(flagPath));
            }

            int relPct = dc.ReliabilityScore > 0 ? dc.ReliabilityScore : (int)Math.Round(dc.ConfidenceScore * 100);
            int votes = dc.CommunityUpvotes + dc.CommunityDownvotes;
            string codeUpper = dc.Code.ToUpperInvariant();
            string subtext = votes > 0
                ? string.Format("{0}  •  {1}% reliable ({2} votes)", codeUpper, relPct, votes)
                : string.Format("{0}  •  {1}% reliability", codeUpper, relPct);

            string tooltip = string.Format(
                "Left-Click: Force (Green ✓) → Block (Red ✕) → No Filter • Right-Click: Clear\nLWS Community Reliability: {0}% ({1} upvotes, {2} downvotes, {3} leaks)",
                relPct, dc.CommunityUpvotes, dc.CommunityDownvotes, dc.CommunityLeaks);

            var item = new DatacenterRowItem
            {
                Code = dc.Code,
                CodeAndReliability = subtext,
                ReliabilityTooltip = tooltip,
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
        if (sender is Border { Tag: string code }) App.Runtime.ToggleServerState(code);
    }

    private void OnServerRowRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is Border { Tag: string code })
        {
            e.Handled = true;
            App.Runtime.ResetServerToDefault(code);
        }
    }

    private void OnServerRowPointerEntered(object sender, PointerRoutedEventArgs e) { if (sender is Border b) b.Opacity = 0.90; }
    private void OnServerRowPointerExited(object sender, PointerRoutedEventArgs e) { if (sender is Border b) b.Opacity = 1.0; }

    private void OnShowListViewClick(object sender, RoutedEventArgs e) { _isMapView = false; UpdateViewToggleVisuals(); }
    private void OnShowMapViewClick(object sender, RoutedEventArgs e) { _isMapView = true; UpdateViewToggleVisuals(); }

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
            "Server"    => _sortAscending ? _rows.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase) : _rows.OrderByDescending(r => r.DisplayName, StringComparer.OrdinalIgnoreCase),
            "Region"    => _sortAscending ? _rows.OrderBy(r => r.RegionGroup, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.DisplayName) : _rows.OrderByDescending(r => r.RegionGroup, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.DisplayName),
            "Ping"      => _sortAscending ? _rows.OrderBy(r => r.IsReachable ? 0 : 1).ThenBy(r => r.AvgMs) : _rows.OrderBy(r => r.IsReachable ? 0 : 1).ThenByDescending(r => r.AvgMs),
            "Stability" => _sortAscending ? _rows.OrderBy(r => r.IsReachable ? 0 : 1).ThenBy(r => r.JitterMs) : _rows.OrderBy(r => r.IsReachable ? 0 : 1).ThenByDescending(r => r.JitterMs),
            "Loss"      => _sortAscending ? _rows.OrderBy(r => r.LossPercent < 0 ? 999 : r.LossPercent) : _rows.OrderByDescending(r => r.LossPercent < 0 ? -1 : r.LossPercent),
            "Status"    => _sortAscending ? _rows.OrderBy(r => r.SelectionState == ServerSelectionState.Preferred ? 0 : r.SelectionState == ServerSelectionState.Blocked ? 1 : 2) : _rows.OrderByDescending(r => r.SelectionState == ServerSelectionState.Preferred ? 0 : r.SelectionState == ServerSelectionState.Blocked ? 1 : 2),
            _           => _rows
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
        _probedInCurrentSweep = 0;
        SweepButton.IsEnabled = false;
        SweepSpinner.Visibility = Visibility.Visible;
        SweepSpinner.IsActive = true;

        try { await App.Runtime.RunSweepAsync(); }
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
            ? string.Join(", ", report.LikelyLockOnServers.Select(s => string.Format("{0} ({1:0} ms)", s.DisplayName.Split('(')[0].Trim(), s.AvgMs)))
            : "None";
        RegionSummaryText.Text = string.Format("Best Region: {0}  •  Fastest: {1}", report.EstimatedRegion, lockStr);

        var byCode = report.Results.ToDictionary(r => r.Code, StringComparer.OrdinalIgnoreCase);
        foreach (DatacenterRowItem row in _rows)
        {
            if (byCode.TryGetValue(row.Code, out ProbeResult? p)) row.ApplyProbeResult(p);
        }

        GlobalMapControl.ApplySweepResults(report);
        ApplyCurrentSort();
    }
}