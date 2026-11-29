// File: Project-LightWatch-App/src/LightWatch.App/Views/DiscordPage.xaml.cs
// Purpose: DiscordPage code-behind — redeems live /lw bind codes via Cloudflare Worker
//          (/api/bind/redeem) and displays indefinite client-only Team-Up History.

using System.Collections.ObjectModel;
using LightWatch.Core.Models;
using LightWatch.Core.Squad;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LightWatch.App.Views;

public sealed class TeamUpHistoryRowItem
{
    public string WhenLocal { get; init; } = string.Empty;
    public string RoomLabel { get; init; } = string.Empty;
    public string TeammatesSummary { get; init; } = string.Empty;
}

public sealed partial class DiscordPage : Page
{
    private readonly ObservableCollection<TeamUpHistoryRowItem> _history = new();

    public DiscordPage()
    {
        InitializeComponent();
        TeamUpHistoryListView.ItemsSource = _history;
        RefreshUi();
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshUi();

    private async void OnRedeemBindCodeClick(object sender, RoutedEventArgs e)
    {
        string code = BindCodeBox.Text.Trim();
        BindFeedbackText.Text = "Verifying bind code with LightWatch Relay...";

        LiveDiscordBindResult res = await App.Runtime.LiveRelay.RedeemDiscordBindCodeAsync(code);

        if (res.Bound && !string.IsNullOrWhiteSpace(res.Callsign))
        {
            App.Runtime.Settings.DiscordCallsign = res.Callsign;
            App.Runtime.Settings.DiscordAvatarUrl = res.AvatarUrl;
            App.Runtime.SaveSettings();
            BindCodeBox.Text = string.Empty;
        }

        BindFeedbackText.Text = res.Message ?? (res.Bound ? $"Linked as {res.Callsign}." : "Could not link Discord.");
        RefreshUi();
    }

    private void OnUnlinkClick(object sender, RoutedEventArgs e)
    {
        App.Runtime.Settings.DiscordCallsign = null;
        App.Runtime.Settings.DiscordAvatarUrl = null;
        App.Runtime.Settings.DiscordDpapiTokenB64 = null;
        App.Runtime.SaveSettings();
        BindFeedbackText.Text = "Unlinked Discord account locally.";
        RefreshUi();
    }

    private void RefreshUi()
    {
        bool linked = !string.IsNullOrWhiteSpace(App.Runtime.Settings.DiscordCallsign);
        UnlinkButton.IsEnabled = linked;

        if (linked)
        {
            DiscordStatusText.Text = $"LINKED: {App.Runtime.Settings.DiscordCallsign}";
            DiscordStatusText.Foreground = new SolidColorBrush(Color.FromArgb(255, 34, 197, 94));
            DiscordStatusBadge.Background = new SolidColorBrush(Color.FromArgb(40, 34, 197, 94));
        }
        else
        {
            DiscordStatusText.Text = "NOT LINKED";
            DiscordStatusText.Foreground = new SolidColorBrush(Color.FromArgb(255, 159, 176, 199));
            DiscordStatusBadge.Background = new SolidColorBrush(Color.FromArgb(38, 148, 163, 184));
        }

        _history.Clear();
        IReadOnlyList<TeamUpHistoryEntry> allParties = App.Runtime.History.GetAllPartiesNewestFirst();
        TeamUpHeaderText.Text = $"All-Time Team-Up History ({allParties.Count} Local Sessions)";

        foreach (TeamUpHistoryEntry entry in allParties)
        {
            string names = entry.Teammates.Count > 0
                ? string.Join(", ", entry.Teammates.Select(t => t.DisplayName))
                : "Solo";

            _history.Add(new TeamUpHistoryRowItem
            {
                WhenLocal = entry.TimestampUtc.ToLocalTime().ToString("MMM dd, HH:mm"),
                RoomLabel = $"Room {entry.RoomId}",
                TeammatesSummary = names
            });
        }
    }
}