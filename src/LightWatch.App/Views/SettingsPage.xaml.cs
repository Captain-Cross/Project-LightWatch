// File: Project-LightWatch-App/src/LightWatch.App/Views/SettingsPage.xaml.cs
// Purpose: Phase 2.3 SettingsPage code-behind — wires AudioCueMode, Minimize to Tray,
//          Startup Restore Prompt, Replay Onboarding Tutorial, Reset to Safe Defaults,
//          Relay Containment, Resource Caps, Click-to-Rebind Hotkeys, and Cloud + DB Sync.

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using LightWatch.Core.Models;
using LightWatch.Core.Native;
using LightWatch.Core.Network;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace LightWatch.App.Views;

public sealed class HotkeyRowItem : ObservableObject
{
    private string _keyLabel = string.Empty;

    public string Action { get; init; } = string.Empty;
    public string FriendlyName { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;

    public string KeyLabel
    {
        get => _keyLabel;
        set => SetProperty(ref _keyLabel, value);
    }
}

public sealed partial class SettingsPage : Page
{
    private readonly ObservableCollection<HotkeyRowItem> _hotkeyRows = new();
    private bool _isInitializing = true;

    public SettingsPage()
    {
        InitializeComponent();
        HotkeysItemsControl.ItemsSource = _hotkeyRows;

        LoadSettingsIntoUi();
        _isInitializing = false;

        Unloaded += (_, _) => App.Runtime.Hotkeys.CancelCapture();
    }

    private void LoadSettingsIntoUi()
    {
        AppSettings s = App.Runtime.Settings;

        // Engine & Relay Protection
        StrictRelayToggle.IsOn = s.StrictRelayContainment;
        AdvancedLogToggle.IsOn = s.AdvancedLogMode;
        RefreshDynamicBlocksStatus();

        // Backdrop
        SelectComboByContent(BackdropComboBox, s.BackdropStyle);

        // Performance, Tray, Restore Prompt, Resource Caps & Startup
        MinimizeToTrayToggle.IsOn = s.MinimizeToTray;
        RestorePromptToggle.IsOn = s.PromptRestoreLastBlockersOnLaunch && !s.AutoRestoreLastBlockers.HasValue;
        StartupToggle.IsOn = StartupTaskService.IsStartupEnabled();
        ResourceCapsToggle.IsOn = s.EnableResourceCaps;
        PinCpuToggle.IsOn = s.PinToLastCpuThread;
        EcoQoSToggle.IsOn = s.EnableEcoQoSWhenIdle;
        AutoArmToggle.IsOn = s.AutoArmOnOverwatchLaunch;
        RefreshResourceStatus();

        // Audio
        AudioCuesToggle.IsOn = s.AudioFeedbackEnabled;
        SelectComboByContent(AudioCueModeCombo, s.AudioCueMode);
        AudioVolumeSlider.Value = Math.Round(Math.Clamp(s.AudioVolume, 0.0, 1.0) * 100.0);
        AudioVolumeLabel.Text = $"{(int)AudioVolumeSlider.Value}%";

        // 3 Profiles
        Profile1NameBox.Text = s.Profiles.FirstOrDefault(p => p.Slot == 1)?.Name ?? "East Asia";
        Profile2NameBox.Text = s.Profiles.FirstOrDefault(p => p.Slot == 2)?.Name ?? "EU Ranked";
        Profile3NameBox.Text = s.Profiles.FirstOrDefault(p => p.Slot == 3)?.Name ?? "Custom";

        int defaultSlot = s.Profiles.FirstOrDefault(p => p.IsDefaultOnLaunch)?.Slot ?? 0;
        DefaultLaunchProfileCombo.SelectedIndex = defaultSlot is >= 1 and <= 3 ? defaultSlot : 0;

        LoadHotkeyRows();
        RefreshPathsAndDbSummary();
    }

    private static void SelectComboByContent(ComboBox combo, string? value)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Content?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }

    private void RefreshResourceStatus()
    {
        ResourceSnapshot snap = App.Runtime.Resources.GetSnapshot();
        string cpuText = snap.CpuCapApplied ? $"{snap.CpuCapPercent}% Hard Cap Active" : "Disabled";
        ResourceStatusText.Text = $"CPU Cap: {cpuText}  •  Working Set: {snap.WorkingSetMb:0.0} MB / {snap.TargetRamMb} MB Target ({snap.TotalSystemRamGb:0.0} GB System RAM)";
    }

    private void RefreshDynamicBlocksStatus()
    {
        int count = App.Runtime.Settings.DynamicBlockedSubnets.Count;
        if (count > 0)
        {
            DynamicBlocksText.Text = $"Escalated flagged subnets active: {string.Join(", ", App.Runtime.Settings.DynamicBlockedSubnets)}";
            DynamicBlocksPanel.Visibility = Visibility.Visible;
        }
        else
        {
            DynamicBlocksPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void LoadHotkeyRows()
    {
        _hotkeyRows.Clear();
        IReadOnlyList<HotkeyBinding> active = App.Runtime.Hotkeys.GetActiveBindingsSnapshot();

        (string Action, string Name, string Desc)[] displayOrder =
        [
            ("PANIC_DISCONNECT", "Panic Reset", "Flushes all blocks immediately and resets servers to Default"),
            ("RECONNECT", "Reconnect Last Profile", "Restores the server profile active before Panic Reset"),
            ("PROFILE_1", "Activate Profile 1", "Applies or toggles Profile 1 (supports Numpad)"),
            ("PROFILE_2", "Activate Profile 2", "Applies or toggles Profile 2 (supports Numpad)"),
            ("PROFILE_3", "Activate Profile 3", "Applies or toggles Profile 3 (supports Numpad)"),
            ("UPVOTE", "Upvote Match Server", "Confirms the server you're playing on"),
            ("DOWNVOTE", "Downvote / Flag Server", "Flags a mismatched server to tag after the game"),
            ("MODE_COMPETITIVE", "Mode: Competitive", "Tags live matches as Competitive (supports Numpad)"),
            ("MODE_QUICKPLAY", "Mode: QuickPlay", "Tags live matches as QuickPlay (supports Numpad)"),
            ("MODE_ARCADE", "Mode: Arcade", "Tags live matches as Arcade (supports Numpad)"),
            ("MODE_CUSTOM", "Mode: Custom", "Tags live matches as Custom (supports Numpad)"),
            ("NEW_IP_TAG_1", "New Server Popup: Pick #1", "Active ONLY while New Server popup is visible"),
            ("NEW_IP_TAG_2", "New Server Popup: Pick #2", "Active ONLY while New Server popup is visible"),
            ("NEW_IP_TAG_3", "New Server Popup: Pick #3", "Active ONLY while New Server popup is visible"),
            ("NEW_IP_TAG_4", "New Server Popup: Pick #4", "Active ONLY while New Server popup is visible"),
            ("NEW_IP_NONE", "New Server Popup: None / Next Guesses", "Active ONLY while New Server popup is visible")
        ];

        var byAction = active.ToDictionary(b => b.Action, StringComparer.OrdinalIgnoreCase);
        foreach ((string action, string name, string desc) in displayOrder)
        {
            string label = byAction.TryGetValue(action, out HotkeyBinding? b) ? b.DisplayLabel : "Unbound";
            _hotkeyRows.Add(new HotkeyRowItem
            {
                Action = action,
                FriendlyName = name,
                Description = desc,
                KeyLabel = label
            });
        }
    }

    private void RefreshPathsAndDbSummary()
    {
        DetectedOwPathsText.Text = App.Runtime.OverwatchExePaths.Count > 0
            ? string.Join(System.Environment.NewLine, App.Runtime.OverwatchExePaths)
            : "Overwatch.exe not found yet — add its path below.";

        int totalCidrs = App.Runtime.Database.Datacenters.Sum(d => d.CidrsV4.Count + d.CidrsV6.Count);
        string cloudNote = App.Runtime.LastCloudSync != null
            ? (App.Runtime.LastCloudSync.Success ? "Cloud Feeds Active" : "Local Cache")
            : "Syncing...";

        DbInfoText.Text = $"Version: {App.Runtime.Database.DbVersion}  •  Servers: {App.Runtime.Database.Datacenters.Count}  •  Loaded Prefixes: {totalCidrs} ({cloudNote})";
    }

    private void OnStrictRelayToggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        App.Runtime.SetStrictRelayContainment(StrictRelayToggle.IsOn);
    }

    private void OnAdvancedLogToggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        App.Runtime.SetAdvancedLogMode(AdvancedLogToggle.IsOn);
    }

    private void OnRestorePromptToggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        App.Runtime.Settings.PromptRestoreLastBlockersOnLaunch = RestorePromptToggle.IsOn;
        if (RestorePromptToggle.IsOn) App.Runtime.Settings.AutoRestoreLastBlockers = null;
        App.Runtime.SaveSettings();
    }

    private void OnResourceCapsToggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        App.Runtime.SetResourceCapsEnabled(ResourceCapsToggle.IsOn);
        RefreshResourceStatus();
    }

    private void OnClearDynamicBlocksClick(object sender, RoutedEventArgs e)
    {
        App.Runtime.ClearDynamicBlockedSubnets();
        RefreshDynamicBlocksStatus();
    }

    private void OnBackdropChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (BackdropComboBox.SelectedItem is ComboBoxItem { Content: string style })
        {
            App.Runtime.Settings.BackdropStyle = style;
            App.Runtime.SaveSettings();
            App.MainWindowInstance?.ApplyBackdropStyle(style);
        }
    }

    private void OnAudioCueModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (AudioCueModeCombo.SelectedItem is ComboBoxItem { Content: string mode })
        {
            App.Runtime.Settings.AudioCueMode = mode;
            App.Runtime.SaveSettings();
        }
    }

    private void OnStartupToggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        string exePath = System.Environment.ProcessPath
            ?? System.IO.Path.Combine(App.Runtime.AppBaseDirectory, "LightWatch.exe");

        StartupTaskResult res = StartupToggle.IsOn
            ? StartupTaskService.EnableStartup(exePath)
            : StartupTaskService.DisableStartup();

        App.Runtime.Settings.LaunchAtWindowsStartup = res.IsEnabled;
        App.Runtime.SaveSettings();

        StartupStatusText.Text = res.Message;
        StartupStatusText.Visibility = Visibility.Visible;

        if (!res.Success)
        {
            _isInitializing = true;
            StartupToggle.IsOn = res.IsEnabled;
            _isInitializing = false;
        }
    }

    private void OnRuntimeToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        AppSettings s = App.Runtime.Settings;
        s.MinimizeToTray = MinimizeToTrayToggle.IsOn;
        s.PinToLastCpuThread = PinCpuToggle.IsOn;
        s.EnableEcoQoSWhenIdle = EcoQoSToggle.IsOn;
        s.AudioFeedbackEnabled = AudioCuesToggle.IsOn;
        s.AutoArmOnOverwatchLaunch = AutoArmToggle.IsOn;
        App.Runtime.SaveSettings();

        SystemInterop.ApplyCpuIsolation(s.PinToLastCpuThread, s.EnableEcoQoSWhenIdle);
    }

    private void OnAudioVolumeChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isInitializing) return;
        int pct = (int)Math.Round(e.NewValue);
        AudioVolumeLabel.Text = $"{pct}%";
        App.Runtime.Settings.AudioVolume = pct / 100.0;
        App.Runtime.SaveSettings();
    }

    private void OnTestVoiceClick(object sender, RoutedEventArgs e)
    {
        App.Runtime.PlaySemanticCue("server_confirmed", "chime_confirm", forcePlay: true);
    }

    private void OnSaveProfilesClick(object sender, RoutedEventArgs e)
    {
        UpdateProfileName(1, Profile1NameBox.Text, "East Asia");
        UpdateProfileName(2, Profile2NameBox.Text, "EU Ranked");
        UpdateProfileName(3, Profile3NameBox.Text, "Custom");

        int selectedIdx = DefaultLaunchProfileCombo.SelectedIndex;
        App.Runtime.SetDefaultLaunchProfile(selectedIdx is >= 1 and <= 3 ? selectedIdx : null);
        App.Runtime.SaveSettings();

        ProfileSaveStatusText.Text = "Saved profile names and launch default.";
    }

    private static void UpdateProfileName(int slot, string rawName, string fallback)
    {
        ServerProfile? prof = App.Runtime.Settings.Profiles.FirstOrDefault(p => p.Slot == slot);
        if (prof != null)
        {
            prof.Name = string.IsNullOrWhiteSpace(rawName) ? fallback : rawName.Trim();
        }
    }

    private void OnRebindHotkeyClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string action }) return;

        HotkeyRowItem? row = _hotkeyRows.FirstOrDefault(r => r.Action == action);
        if (row == null) return;

        row.KeyLabel = "Press modifier + key...";
        App.Runtime.Hotkeys.BeginCaptureNextBinding(captured =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                bool isContextNewIp = action.StartsWith("NEW_IP_", StringComparison.OrdinalIgnoreCase);
                captured.Action = action;
                captured.ContextOnlyNewIp = isContextNewIp;

                List<HotkeyBinding> current = App.Runtime.Hotkeys.GetActiveBindingsSnapshot().ToList();
                int idx = current.FindIndex(b => b.Action.Equals(action, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) current[idx] = captured;
                else current.Add(captured);

                App.Runtime.Settings.CustomHotkeys = current;
                App.Runtime.Hotkeys.SetBindings(current);
                App.Runtime.SaveSettings();

                row.KeyLabel = captured.DisplayLabel;
            });
        });
    }

    private void OnResetHotkeysClick(object sender, RoutedEventArgs e)
    {
        App.Runtime.Hotkeys.CancelCapture();
        App.Runtime.Settings.CustomHotkeys = RawInputHotkeyListener.GetDefaultBindings();
        App.Runtime.Hotkeys.SetBindings(App.Runtime.Settings.CustomHotkeys);
        App.Runtime.SaveSettings();
        LoadHotkeyRows();
    }

    private void OnAddCustomPathClick(object sender, RoutedEventArgs e)
    {
        string path = CustomOwPathBox.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        if (!App.Runtime.Settings.CustomOverwatchPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            App.Runtime.Settings.CustomOverwatchPaths.Add(path);
            App.Runtime.SaveSettings();
        }

        App.Runtime.OverwatchExePaths = SystemInterop.FindOverwatchExecutables(App.Runtime.Settings.CustomOverwatchPaths);
        CustomOwPathBox.Text = string.Empty;
        RefreshPathsAndDbSummary();
    }

    private void OnRescanOwPathsClick(object sender, RoutedEventArgs e)
    {
        App.Runtime.OverwatchExePaths = SystemInterop.FindOverwatchExecutables(App.Runtime.Settings.CustomOverwatchPaths);
        RefreshPathsAndDbSummary();
    }

    private async void OnForceSyncDbClick(object sender, RoutedEventArgs e)
    {
        ForceSyncDbButton.IsEnabled = false;
        DbSyncStatusText.Text = "Syncing official Google Cloud, AWS & LightWatch feeds...";
        try
        {
            DatabaseSyncResult res = await App.Runtime.SyncDatabaseAsync();
            DbSyncStatusText.Text = res.Reason;
            RefreshPathsAndDbSummary();
        }
        finally
        {
            ForceSyncDbButton.IsEnabled = true;
        }
    }

    private void OnReplayTutorialClick(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.NavigateToServersAndReplayTutorial();
    }

    private void OnResetSafeDefaultsClick(object sender, RoutedEventArgs e)
    {
        App.Runtime.ResetToSafeDefaults();
        _isInitializing = true;
        LoadSettingsIntoUi();
        _isInitializing = false;
        App.MainWindowInstance?.ApplyBackdropStyle(App.Runtime.Settings.BackdropStyle);

        RecoveryStatusText.Text = "Restored LightWatch to safe factory defaults (local match & party history preserved).";
        RecoveryStatusText.Visibility = Visibility.Visible;
    }
}