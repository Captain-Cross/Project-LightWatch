// File: Project-LightWatch-App/src/LightWatch.App/Views/DiscordPage.xaml.cs
// Purpose: DiscordPage code-behind — Linked Profile Card, legacy-bind notice,
//          Team-Up History highlighting (from Match History jump), and 1-click DM invites.

using System.Collections.ObjectModel;
using LightWatch.App.Services;
using LightWatch.Core.Models;
using LightWatch.Core.Network;
using LightWatch.Core.Squad;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.UI;

namespace LightWatch.App.Views;

public sealed class HistoryTeammateChip
{
    public string DisplayName { get; init; } = string.Empty;
    public string DiscordUserId { get; init; } = string.Empty;
    public Visibility InviteVisibility { get; init; } = Visibility.Collapsed;
}

public sealed class TeamUpHistoryRowItem
{
    public string RoomId { get; init; } = string.Empty;
    public string WhenLocal { get; init; } = string.Empty;
    public string RoomLabel { get; init; } = string.Empty;
    public List<HistoryTeammateChip> TeammateChips { get; init; } = new();
    public SolidColorBrush RowBgBrush { get; init; } = new(Color.FromArgb(32, 255, 255, 255));
    public SolidColorBrush RowBorderBrush { get; init; } = new(Color.FromArgb(38, 255, 255, 255));
}

public sealed partial class DiscordPage : Page
{
    private readonly ObservableCollection<TeamUpHistoryRowItem> _history = new();
    private string? _highlightRoomId;

    public DiscordPage()
    {
        InitializeComponent();
        TeamUpHistoryListView.ItemsSource = _history;
        RefreshUi();

        App.Runtime.DiscordIdentityChanged += OnDiscordIdentityChanged;
        Unloaded += (_, _) => App.Runtime.DiscordIdentityChanged -= OnDiscordIdentityChanged;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string roomId && !string.IsNullOrWhiteSpace(roomId))
        {
            _highlightRoomId = roomId.Trim();
            RefreshUi();
        }
    }

    private void OnDiscordIdentityChanged() => DispatcherQueue?.TryEnqueue(RefreshUi);
    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshUi();

    private async void OnRedeemBindCodeClick(object sender, RoutedEventArgs e)
    {
        string code = BindCodeBox.Text.Trim();
        BindFeedbackText.Text = "Verifying bind code with LightWatch Relay...";

        LiveDiscordBindResult res = await App.Runtime.LiveRelay.RedeemDiscordBindCodeAsync(code);

        if (res.Bound && !string.IsNullOrWhiteSpace(res.Callsign))
        {
            AppSettings s = App.Runtime.Settings;
            s.DiscordUserId = res.UserId;
            s.DiscordUsername = res.Username;
            s.DiscordCallsign = res.Callsign;
            s.DiscordGuildId = res.GuildId;
            s.DiscordAvatarUrl = res.AvatarUrl;
            s.DiscordActionToken = res.ActionToken;
            App.Runtime.SaveSettings();
            App.Runtime.NotifyDiscordIdentityChanged(isNowLinked: true);
            BindCodeBox.Text = string.Empty;
        }

        BindFeedbackText.Text = res.Message ?? (res.Bound ? "Linked as " + res.Callsign + "." : "Could not link Discord.");
        RefreshUi();
    }

    private void OnUnlinkClick(object sender, RoutedEventArgs e)
    {
        AppSettings s = App.Runtime.Settings;
        s.DiscordUserId = null;
        s.DiscordUsername = null;
        s.DiscordCallsign = null;
        s.DiscordGuildId = null;
        s.DiscordAvatarUrl = null;
        s.DiscordActionToken = null;
        App.Runtime.SaveSettings();
        App.Runtime.NotifyDiscordIdentityChanged(isNowLinked: false);
        BindFeedbackText.Text = "Unlinked Discord account locally.";
        RefreshUi();
    }

    private async void OnInvitePastTeammateClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string targetUid } || string.IsNullOrWhiteSpace(targetUid)) return;

        string? actionToken = App.Runtime.Settings.DiscordActionToken;
        if (string.IsNullOrWhiteSpace(actionToken))
        {
            BindFeedbackText.Text = "Refresh your Discord link via /lw bind first to send Team-Up invites.";
            return;
        }

        Button btn = (Button)sender;
        btn.IsEnabled = false;
        btn.Content = "Sending...";

        try
        {
            List<string> effectiveBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(
                App.Runtime.Database, App.Runtime.GetServerStatesSnapshot());

            // Auto-create an open squad if user isn't in one yet so Invite works in 1 click
            if (!App.Runtime.SquadCodec.IsActive || string.IsNullOrWhiteSpace(App.Runtime.SquadCodec.RoomId))
            {
                LocalPlayerIdentity id = App.Runtime.GetLocalIdentity();
                SquadShareResult share = App.Runtime.SquadCodec.CreateShareCode(
                    dbVersion: App.Runtime.Database.DbVersion,
                    blockedCodes: effectiveBlocks,
                    leaderLabel: id.DisplayName,
                    lockMode: PartyLockMode.None,
                    allowPublicLinkOnRequest: App.Runtime.Settings.AllowPublicPartyLinkOnRequest,
                    leaderAccentColorHex: id.AccentColorHex,
                    leaderAvatarUrl: id.AvatarUrl,
                    leaderPings: App.Runtime.GetLocalPingSnapshot(),
                    leaderDiscordUserId: App.Runtime.Settings.DiscordUserId,
                    leaderClientId: App.Runtime.LiveRelay.LocalClientId);

                _ = App.Runtime.ConnectLivePartyAsync(share.RoomId, isLeader: true);
                App.Runtime.NotifyPartyActivity("SQUAD CREATED", "Created Squad " + share.DisplayCode + " to invite past teammate.");
            }

            SquadConfigCodec codec = App.Runtime.SquadCodec;
            DiscordShareResult res = await App.Runtime.LiveRelay.InviteDiscordUserAsync(
                actionToken: actionToken,
                targetUserId: targetUid,
                shortCode: codec.RoomId!,
                displayCode: codec.DisplayShortCode ?? codec.RoomId!,
                lockMode: codec.ActiveLockMode,
                blockedCodes: effectiveBlocks);

            BindFeedbackText.Text = res.Message;
            if (res.Ok) App.Runtime.PlaySemanticCue("server_confirmed", "chime_confirm");
        }
        finally
        {
            btn.IsEnabled = true;
            btn.Content = "Invite";
        }
    }

    private void RefreshUi()
    {
        AppSettings s = App.Runtime.Settings;
        bool linked = !string.IsNullOrWhiteSpace(s.DiscordCallsign);
        bool needsUpgrade = linked && string.IsNullOrWhiteSpace(s.DiscordActionToken);

        LinkedProfilePanel.Visibility = linked ? Visibility.Visible : Visibility.Collapsed;
        UnlinkedBindPanel.Visibility = linked ? Visibility.Collapsed : Visibility.Visible;
        UpgradeBindInfoBar.IsOpen = needsUpgrade;

        if (linked)
        {
            string serverName = s.DiscordCallsign!;
            string actualUser = string.IsNullOrWhiteSpace(s.DiscordUsername) ? serverName : s.DiscordUsername;
            string userIdStr = string.IsNullOrWhiteSpace(s.DiscordUserId)
                ? "Unlink & run /lw bind once"
                : s.DiscordUserId;

            DiscordStatusText.Text = "LINKED: " + serverName;
            DiscordStatusText.Foreground = new SolidColorBrush(Color.FromArgb(255, 34, 197, 94));
            DiscordStatusBadge.Background = new SolidColorBrush(Color.FromArgb(40, 34, 197, 94));

            LinkedServerNameText.Text = serverName;
            LinkedAccountDetailsText.Text = string.Format("@{0}  •  User ID: {1}", actualUser, userIdStr);
            LinkedAvatarInitials.Text = serverName.Length >= 2
                ? serverName[..2].ToUpperInvariant()
                : serverName.ToUpperInvariant();

            if (!string.IsNullOrWhiteSpace(s.DiscordAvatarUrl))
            {
                try
                {
                    LinkedAvatarBrush.ImageSource = new BitmapImage(new Uri(s.DiscordAvatarUrl));
                    LinkedAvatarEllipse.Visibility = Visibility.Visible;
                }
                catch
                {
                    LinkedAvatarEllipse.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                LinkedAvatarEllipse.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            DiscordStatusText.Text = "NOT LINKED";
            DiscordStatusText.Foreground = new SolidColorBrush(Color.FromArgb(255, 159, 176, 199));
            DiscordStatusBadge.Background = new SolidColorBrush(Color.FromArgb(38, 148, 163, 184));
        }

        _history.Clear();
        IReadOnlyList<TeamUpHistoryEntry> allParties = App.Runtime.History.GetAllPartiesNewestFirst();
        TeamUpHeaderText.Text = string.Format("All-Time Team-Up History ({0} Local Sessions)", allParties.Count);

        EmptyHistoryState.Visibility = allParties.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TeamUpHistoryListView.Visibility = allParties.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        string? myUid = s.DiscordUserId;
        bool canInvite = !string.IsNullOrWhiteSpace(s.DiscordActionToken);

        foreach (TeamUpHistoryEntry entry in allParties)
        {
            bool highlighted = !string.IsNullOrWhiteSpace(_highlightRoomId) &&
                               string.Equals(entry.RoomId, _highlightRoomId, StringComparison.OrdinalIgnoreCase);

            var chips = new List<HistoryTeammateChip>();
            if (entry.Teammates.Count == 0)
            {
                chips.Add(new HistoryTeammateChip { DisplayName = "Solo" });
            }
            else
            {
                foreach (MatchTeammate t in entry.Teammates)
                {
                    bool hasOtherUid = !string.IsNullOrWhiteSpace(t.DiscordUserId) &&
                                       !string.Equals(t.DiscordUserId, myUid, StringComparison.OrdinalIgnoreCase);

                    chips.Add(new HistoryTeammateChip
                    {
                        DisplayName = t.DisplayName,
                        DiscordUserId = t.DiscordUserId ?? string.Empty,
                        InviteVisibility = (canInvite && hasOtherUid) ? Visibility.Visible : Visibility.Collapsed
                    });
                }
            }

            string formattedRoom = SquadConfigCodec.FormatShortCode(entry.RoomId) ?? entry.RoomId;
            _history.Add(new TeamUpHistoryRowItem
            {
                RoomId = entry.RoomId,
                WhenLocal = entry.TimestampUtc.ToLocalTime().ToString("MMM dd, HH:mm"),
                RoomLabel = "Squad " + formattedRoom,
                TeammateChips = chips,
                RowBgBrush = highlighted
                    ? new SolidColorBrush(Color.FromArgb(55, 40, 200, 255))
                    : new SolidColorBrush(Color.FromArgb(32, 255, 255, 255)),
                RowBorderBrush = highlighted
                    ? new SolidColorBrush(Color.FromArgb(200, 40, 200, 255))
                    : new SolidColorBrush(Color.FromArgb(38, 255, 255, 255))
            });
        }
    }
}