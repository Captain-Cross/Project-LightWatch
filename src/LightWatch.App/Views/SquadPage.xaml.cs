// File: Project-LightWatch-App/src/LightWatch.App/Views/SquadPage.xaml.cs
// Purpose: SquadPage code-behind — generates & imports LW1-... codes, copies to clipboard,
//          auto-arms WFP on squad import, enforces the 6-player cap, and validates Phase 3
//          zero-OAuth Discord bind codes.

using System.Collections.ObjectModel;
using LightWatch.Core.Squad;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace LightWatch.App.Views;

public sealed partial class SquadPage : Page
{
    private readonly ObservableCollection<SquadMember> _roster = new();

    public SquadPage()
    {
        InitializeComponent();
        SquadRosterListView.ItemsSource = _roster;
        RefreshSquadUi();
    }

    private void OnGenerateShareCodeClick(object sender, RoutedEventArgs e)
    {
        List<string> blocked = App.Runtime.Wfp.ArmedDatacenterCodes.Count > 0
            ? App.Runtime.Wfp.ArmedDatacenterCodes.ToList()
            : App.Runtime.Settings.LastArmedBlockCodes;

        SquadShareResult share = App.Runtime.SquadCodec.CreateShareCode(
            App.Runtime.Database.DbVersion,
            blocked,
            App.Runtime.Settings.DiscordCallsign ?? "Leader");

        SquadActionFeedbackText.Text = $"Created Squad Room {share.RoomId} blocking {share.BlockedCodes.Count} datacenter(s).";
        RefreshSquadUi();
    }

    private void OnCopyCodeClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(App.Runtime.SquadCodec.ShareCode)) return;

        var pkg = new DataPackage();
        pkg.SetText(App.Runtime.SquadCodec.ShareCode);
        Clipboard.SetContent(pkg);
        SquadActionFeedbackText.Text = "Copied Share Code to clipboard — paste it to your teammates!";
    }

    private void OnLeaveSquadClick(object sender, RoutedEventArgs e)
    {
        App.Runtime.SquadCodec.LeaveSquad();
        SquadActionFeedbackText.Text = "Left squad session (returned to Solo mode).";
        RefreshSquadUi();
    }

    private void OnImportShareCodeClick(object sender, RoutedEventArgs e)
    {
        string raw = ImportCodeBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;

        try
        {
            SquadImportResult res = App.Runtime.SquadCodec.ImportShareCode(
                raw,
                App.Runtime.Database,
                App.Runtime.Settings.DiscordCallsign ?? "Teammate");

            // Automatically arm the leader's exact blocked datacenters so the stack matches 1:1
            App.Runtime.ArmBlockedDatacenters(res.BlockedCodes);

            string warn = string.IsNullOrWhiteSpace(res.DbVersionWarning) ? string.Empty : $" | {res.DbVersionWarning}";
            SquadActionFeedbackText.Text = $"Synced & armed Squad Room {res.RoomId} ({res.BlockedCodes.Count} blocked datacenter(s)){warn}";
            RefreshSquadUi();
        }
        catch (Exception ex)
        {
            SquadActionFeedbackText.Text = $"Import failed: {ex.Message}";
        }
    }

    private void OnAddTeammateClick(object sender, RoutedEventArgs e)
    {
        string name = AddTeammateBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;

        SquadAddMemberResult res = App.Runtime.SquadCodec.AddTeammate(name);
        SquadActionFeedbackText.Text = res.Reason;
        if (res.Added) AddTeammateBox.Text = string.Empty;
        RefreshSquadUi();
    }

    private async void OnRedeemDiscordBindClick(object sender, RoutedEventArgs e)
    {
        string code = DiscordBindCodeBox.Text.Trim();
        DiscordBindResult res = await App.Runtime.SquadRelay.RedeemDiscordBindCodeAsync(code);
        DiscordBindStatusText.Text = res.Message ?? (res.Bound ? $"Bound as {res.Callsign}" : "Not bound.");
    }

    private void RefreshSquadUi()
    {
        SquadConfigCodec codec = App.Runtime.SquadCodec;
        GeneratedCodeBox.Text = codec.ShareCode ?? string.Empty;
        GeneratedUriBox.Text = codec.ShareUri ?? string.Empty;
        CopyCodeButton.IsEnabled = codec.IsActive && !string.IsNullOrWhiteSpace(codec.ShareCode);
        LeaveSquadButton.IsEnabled = codec.IsActive;

        _roster.Clear();
        IReadOnlyList<SquadMember> members = codec.GetMembersSnapshot();
        foreach (SquadMember m in members) _roster.Add(m);

        string roomPart = codec.IsActive ? $"Room {codec.RoomId} — " : string.Empty;
        RosterHeaderText.Text = $"{roomPart}Active Squad Roster ({members.Count} / {SquadConfigCodec.MaxSquadSize})";
        RelayTransportText.Text = $"RELAY: {App.Runtime.SquadRelay.TransportMode}";
    }
}