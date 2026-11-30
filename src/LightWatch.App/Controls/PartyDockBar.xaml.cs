// File: Project-LightWatch-App/src/LightWatch.App/Controls/PartyDockBar.xaml.cs
// Purpose: Updates PartyDockBar with live LWS roster, real Discord circular avatars,
//          live relay pill, Predicted Match Server, and Leader Disband vs. Member Leave.

using System.Collections.ObjectModel;
using LightWatch.Core.Models;
using LightWatch.Core.Network;
using LightWatch.Core.Squad;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace LightWatch.App.Controls;

public sealed class PartyAvatarItem
{
    public string DisplayName { get; init; } = string.Empty;
    public string Initials { get; init; } = "T";
    public string RoleLabel { get; init; } = "Member";
    public ImageSource? AvatarSource { get; init; }
    public Visibility AvatarVisibility { get; init; } = Visibility.Collapsed;
    public SolidColorBrush RingBrush { get; init; } = new(Color.FromArgb(255, 40, 200, 255));
    public SolidColorBrush AvatarBgBrush { get; init; } = new(Color.FromArgb(42, 40, 200, 255));
}

public sealed partial class PartyDockBar : UserControl
{
    private readonly ObservableCollection<PartyAvatarItem> _items = new();

    public PartyDockBar()
    {
        InitializeComponent();
        MembersItemsControl.ItemsSource = _items;
    }

    public void RefreshFromRuntime()
    {
        _items.Clear();
        SquadConfigCodec codec = App.Runtime.SquadCodec;

        if (!codec.IsActive)
        {
            PartyDockRoot.Visibility = Visibility.Collapsed;
            return;
        }

        IReadOnlyList<SquadMember> members = codec.GetMembersSnapshot();
        int genericIdx = 1;

        foreach (SquadMember m in members)
        {
            bool isLeader = string.Equals(m.Role, "LEADER", StringComparison.OrdinalIgnoreCase);
            string name = string.IsNullOrWhiteSpace(m.Label) ? "Teammate " + (genericIdx++) : m.Label;
            string initials = name.Length >= 2 ? name[..2].ToUpperInvariant() : name.ToUpperInvariant();

            Color ringColor = ParseHexColor(
                m.AccentColorHex,
                isLeader ? Color.FromArgb(255, 217, 179, 95) : Color.FromArgb(255, 40, 200, 255));

            ImageSource? avatarImg = null;
            if (!string.IsNullOrWhiteSpace(m.AvatarUrl))
            {
                try { avatarImg = new BitmapImage(new Uri(m.AvatarUrl)); } catch { }
            }

            _items.Add(new PartyAvatarItem
            {
                DisplayName = name,
                Initials = initials,
                RoleLabel = isLeader ? "Leader" : "Squad",
                AvatarSource = avatarImg,
                AvatarVisibility = avatarImg != null ? Visibility.Visible : Visibility.Collapsed,
                RingBrush = new SolidColorBrush(ringColor),
                AvatarBgBrush = new SolidColorBrush(Color.FromArgb(48, ringColor.R, ringColor.G, ringColor.B))
            });
        }

        string shortTag = !string.IsNullOrWhiteSpace(codec.DisplayShortCode) ? " • " + codec.DisplayShortCode : string.Empty;
        string lockTag = codec.ActiveLockMode switch
        {
            PartyLockMode.Passcode      => "SQUAD" + shortTag + " • PASSCODE",
            PartyLockMode.AnimalPicture => "SQUAD" + shortTag + " • ANIMAL LOCK",
            _                           => "SQUAD" + shortTag
        };
        PartyBadgeHeader.Text = lockTag;
        PartyCountText.Text = string.Format("{0} / {1}", members.Count, SquadConfigCodec.MaxSquadSize);

        // Role-aware button: Disband (Leader, crimson) vs. Leave (Member)
        if (codec.IsLocalLeader)
        {
            DockLeaveOrDisbandBtn.Content = "Disband";
            DockLeaveOrDisbandBtn.Background = new SolidColorBrush(Color.FromArgb(65, 239, 68, 68));
            DockLeaveOrDisbandBtn.BorderBrush = new SolidColorBrush(Color.FromArgb(165, 239, 68, 68));
            DockLeaveOrDisbandBtn.Foreground = new SolidColorBrush(Color.FromArgb(255, 252, 165, 165));
        }
        else
        {
            DockLeaveOrDisbandBtn.Content = "Leave";
            DockLeaveOrDisbandBtn.Background = new SolidColorBrush(Color.FromArgb(45, 100, 116, 139));
            DockLeaveOrDisbandBtn.BorderBrush = new SolidColorBrush(Color.FromArgb(85, 100, 116, 139));
            DockLeaveOrDisbandBtn.Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 241, 234));
        }

        RelayConnectionState conn = App.Runtime.LiveRelay.ConnectionState;
        if (conn == RelayConnectionState.Connected)
        {
            DockRelayText.Text = "LIVE";
            DockRelayText.Foreground = new SolidColorBrush(Color.FromArgb(255, 134, 239, 172));
            DockRelayPill.Background = new SolidColorBrush(Color.FromArgb(45, 34, 197, 94));
        }
        else
        {
            DockRelayText.Text = "SYNCING";
            DockRelayText.Foreground = new SolidColorBrush(Color.FromArgb(255, 253, 224, 71));
            DockRelayPill.Background = new SolidColorBrush(Color.FromArgb(45, 245, 158, 11));
        }

        List<string> effectiveBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(
            App.Runtime.Database, App.Runtime.GetServerStatesSnapshot());

        PartyServerPrediction? pred = codec.PredictPartyMatchServer(
            App.Runtime.Database,
            effectiveBlocks,
            App.Runtime.GetLocalPingSnapshot());

        PredictedServerText.Text = pred != null
            ? string.Format("Likely Match Server: {0} ({1}) • Avg {2:0} ms • Max {3:0} ms", pred.DisplayName, pred.DatacenterCode.ToUpperInvariant(), pred.GroupAvgPingMs, pred.GroupMaxPingMs)
            : "Likely Match Server: Run Test Ping on Servers tab to predict";

        MismatchWarningPill.Visibility = codec.HasRuleMismatchWarning ? Visibility.Visible : Visibility.Collapsed;
        PartyDockRoot.Visibility = members.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnLeavePartyClick(object sender, RoutedEventArgs e)
    {
        if (App.Runtime.SquadCodec.IsLocalLeader)
        {
            await App.Runtime.DisbandSquadAsync();
        }
        else
        {
            App.Runtime.SquadCodec.LeaveSquad();
            _ = App.Runtime.DisconnectLivePartyAsync();
            App.Runtime.NotifyPartyActivity("LEFT SQUAD", "Returned to solo play.");
        }
    }

    public static Color ParseHexColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        string clean = hex.Trim().TrimStart('#');
        if (clean.Length == 6 &&
            byte.TryParse(clean[0..2], System.Globalization.NumberStyles.HexNumber, null, out byte r) &&
            byte.TryParse(clean[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g) &&
            byte.TryParse(clean[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b))
        {
            return Color.FromArgb(255, r, g, b);
        }
        return fallback;
    }
}