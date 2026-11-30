// File: Project-LightWatch-App/src/LightWatch.App/Views/HotkeysPage.xaml.cs
// Purpose: HotkeysPage code-behind — Raw Input click-to-rebind with duplicate conflict
//          detection, persistent Clear/Unbind, and Reset Defaults.

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using LightWatch.Core.Models;
using LightWatch.Core.Native;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LightWatch.App.Views;

public sealed class HotkeyRowItem : ObservableObject
{
    private string _keyLabel = string.Empty;

    public string Action { get; init; } = string.Empty;
    public string FriendlyName { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public Visibility ContextBadgeVisibility { get; init; } = Visibility.Collapsed;

    public string KeyLabel
    {
        get => _keyLabel;
        set => SetProperty(ref _keyLabel, value);
    }
}

public sealed partial class HotkeysPage : Page
{
    private readonly ObservableCollection<HotkeyRowItem> _hotkeyRows = new();

    public HotkeysPage()
    {
        InitializeComponent();
        HotkeysItemsControl.ItemsSource = _hotkeyRows;
        LoadHotkeyRows();
        Unloaded += (_, _) => App.Runtime.Hotkeys.CancelCapture();
    }

    private void LoadHotkeyRows()
    {
        _hotkeyRows.Clear();
        IReadOnlyList<HotkeyBinding> active = App.Runtime.Hotkeys.GetActiveBindingsSnapshot();

        (string Action, string Name, string Desc, bool PopupOnly)[] displayOrder =
        [
            ("PANIC_DISCONNECT", "Panic Reset", "Flushes all server filters in under 5ms and resets to Disengaged", false),
            ("RECONNECT",        "Reconnect Last Rules", "Re-engages the server rules active before Panic Reset", false),
            ("PROFILE_1",        "Activate Profile 1", "Applies or toggles Profile slot #1 (supports Numpad)", false),
            ("PROFILE_2",        "Activate Profile 2", "Applies or toggles Profile slot #2 (supports Numpad)", false),
            ("PROFILE_3",        "Activate Profile 3", "Applies or toggles Profile slot #3 (supports Numpad)", false),
            ("UPVOTE",           "Upvote Match Server", "Confirms the server you're playing on (boosts LWS reliability)", false),
            ("DOWNVOTE",         "Downvote / Flag Server", "Flags a mismatched or unwanted server to tag after the match", false),
            ("MODE_COMPETITIVE", "Mode: Competitive", "Tags live matches as Competitive (supports Numpad)", false),
            ("MODE_QUICKPLAY",   "Mode: QuickPlay", "Tags live matches as QuickPlay (supports Numpad)", false),
            ("MODE_ARCADE",      "Mode: Arcade", "Tags live matches as Arcade (supports Numpad)", false),
            ("MODE_CUSTOM",      "Mode: Custom", "Tags live matches as Custom (supports Numpad)", false),
            ("NEW_IP_TAG_1",     "New Server Popup: Pick #1", "Active only while a New Server tagging prompt is visible", true),
            ("NEW_IP_TAG_2",     "New Server Popup: Pick #2", "Active only while a New Server tagging prompt is visible", true),
            ("NEW_IP_TAG_3",     "New Server Popup: Pick #3", "Active only while a New Server tagging prompt is visible", true),
            ("NEW_IP_TAG_4",     "New Server Popup: Pick #4", "Active only while a New Server tagging prompt is visible", true),
            ("NEW_IP_NONE",      "New Server Popup: None / Next Guesses", "Active only while a New Server tagging prompt is visible", true)
        ];

        var byAction = active.ToDictionary(b => b.Action, StringComparer.OrdinalIgnoreCase);
        foreach ((string action, string name, string desc, bool popupOnly) in displayOrder)
        {
            string label = byAction.TryGetValue(action, out HotkeyBinding? b) && b.VKey != 0
                ? b.DisplayLabel
                : "Unbound";

            _hotkeyRows.Add(new HotkeyRowItem
            {
                Action = action,
                FriendlyName = name,
                Description = desc,
                ContextBadgeVisibility = popupOnly ? Visibility.Visible : Visibility.Collapsed,
                KeyLabel = label
            });
        }
    }

    private void OnRebindHotkeyClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string action }) return;

        HotkeyRowItem? row = _hotkeyRows.FirstOrDefault(r => r.Action == action);
        if (row == null) return;

        ConflictInfoBar.IsOpen = false;
        row.KeyLabel = "Press modifier + key...";
        App.Runtime.Hotkeys.BeginCaptureNextBinding(captured =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                bool isContextNewIp = action.StartsWith("NEW_IP_", StringComparison.OrdinalIgnoreCase);
                captured.Action = action;
                captured.ContextOnlyNewIp = isContextNewIp;

                List<HotkeyBinding> current = App.Runtime.Hotkeys.GetActiveBindingsSnapshot().ToList();

                // Check for duplicate binding within the same scope (global vs. popup-only)
                HotkeyBinding? conflict = current.FirstOrDefault(b =>
                    !b.Action.Equals(action, StringComparison.OrdinalIgnoreCase) &&
                    b.VKey != 0 &&
                    b.ContextOnlyNewIp == isContextNewIp &&
                    b.VKey == captured.VKey &&
                    b.Ctrl == captured.Ctrl &&
                    b.Alt == captured.Alt &&
                    b.Shift == captured.Shift &&
                    b.RequireRightModifiers == captured.RequireRightModifiers);

                if (conflict != null)
                {
                    HotkeyRowItem? conflictRow = _hotkeyRows.FirstOrDefault(r => r.Action.Equals(conflict.Action, StringComparison.OrdinalIgnoreCase));
                    string conflictName = conflictRow?.FriendlyName ?? conflict.Action;
                    ConflictInfoBar.Message = $"{captured.DisplayLabel} is already assigned to '{conflictName}'. Pick another key or clear '{conflictName}' first.";
                    ConflictInfoBar.IsOpen = true;
                    LoadHotkeyRows();
                    return;
                }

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

    private void OnClearHotkeyClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string action }) return;

        App.Runtime.Hotkeys.CancelCapture();
        ConflictInfoBar.IsOpen = false;

        List<HotkeyBinding> current = App.Runtime.Hotkeys.GetActiveBindingsSnapshot().ToList();
        var unbound = new HotkeyBinding
        {
            Action = action,
            VKey = 0,
            DisplayLabel = "Unbound",
            ContextOnlyNewIp = action.StartsWith("NEW_IP_", StringComparison.OrdinalIgnoreCase)
        };

        int idx = current.FindIndex(b => b.Action.Equals(action, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) current[idx] = unbound;
        else current.Add(unbound);

        App.Runtime.Settings.CustomHotkeys = current;
        App.Runtime.Hotkeys.SetBindings(current);
        App.Runtime.SaveSettings();
        LoadHotkeyRows();
    }

    private void OnResetHotkeysClick(object sender, RoutedEventArgs e)
    {
        App.Runtime.Hotkeys.CancelCapture();
        ConflictInfoBar.IsOpen = false;
        App.Runtime.Settings.CustomHotkeys = RawInputHotkeyListener.GetDefaultBindings();
        App.Runtime.Hotkeys.SetBindings(App.Runtime.Settings.CustomHotkeys);
        App.Runtime.SaveSettings();
        LoadHotkeyRows();
    }
}