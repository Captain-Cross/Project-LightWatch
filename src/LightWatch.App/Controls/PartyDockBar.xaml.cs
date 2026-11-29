// File: Project-LightWatch-App/src/LightWatch.App/Controls/PartyDockBar.xaml.cs
// Purpose: Updates the Overwatch-style bottom PartyDockBar with color-coded member rings,
//          lock status badge, and live Overwatch Party Predicted Match Server math.

using System.Collections.ObjectModel;
using LightWatch.Core.Models;
using LightWatch.Core.Network;
using LightWatch.Core.Squad;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LightWatch.App.Controls;

public sealed class PartyAvatarItem
{
    public string DisplayName { get; init; } = string.Empty;
    public string Initials { get; init; } = "T";
    public string RoleLabel { get; init; } = "Member";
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
            string name = string.IsNullOrWhiteSpace(m.Label) ? $"Teammate {genericIdx++}" : m.Label;
            string initials = name.Length >= 2 ? name[..2].ToUpperInvariant() : name.ToUpperInvariant();

            Color ringColor = ParseHexColor(
                m.AccentColorHex,
                isLeader ? Color.FromArgb(255, 217, 179, 95) : Color.FromArgb(255, 40, 200, 255));

            _items.Add(new PartyAvatarItem
            {
                DisplayName = name,
                Initials = initials,
                RoleLabel = isLeader ? "Leader" : "Party",
                RingBrush = new SolidColorBrush(ringColor),
                AvatarBgBrush = new SolidColorBrush(Color.FromArgb(48, ringColor.R, ringColor.G, ringColor.B))
            });
        }

        string lockTag = codec.ActiveLockMode switch
        {
            PartyLockMode.Passcode => "PARTY • PASSCODE",
            PartyLockMode.AnimalPicture => "PARTY • ANIMAL LOCK",
            _ => "PARTY"
        };
        PartyBadgeHeader.Text = lockTag;
        PartyCountText.Text = $"{members.Count} / {SquadConfigCodec.MaxSquadSize}";

        // Compute Overwatch Party Predicted Server from group ping vectors & active blocks
        List<string> effectiveBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(
            App.Runtime.Database, App.Runtime.Settings.ServerStates);

        PartyServerPrediction? pred = codec.PredictPartyMatchServer(
            App.Runtime.Database,
            effectiveBlocks,
            App.Runtime.GetLocalPingSnapshot());

        PredictedServerText.Text = pred != null
            ? $"Likely Match Server: {pred.DisplayName} ({pred.DatacenterCode.ToUpperInvariant()}) • Avg {pred.GroupAvgPingMs:0} ms • Max {pred.GroupMaxPingMs:0} ms"
            : "Likely Match Server: Run Test Ping on Servers tab to predict";

        MismatchWarningPill.Visibility = codec.HasRuleMismatchWarning ? Visibility.Visible : Visibility.Collapsed;
        PartyDockRoot.Visibility = members.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnLeavePartyClick(object sender, RoutedEventArgs e)
    {
        App.Runtime.SquadCodec.LeaveSquad();
        App.Runtime.NotifyPartyActivity("LEFT PARTY", "Returned to solo play.");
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