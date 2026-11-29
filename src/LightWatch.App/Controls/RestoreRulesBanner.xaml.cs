// File: Project-LightWatch-App/src/LightWatch.App/Controls/RestoreRulesBanner.xaml.cs
// Purpose: Code-behind for the startup Restore Last Blockers visual chart card.

using LightWatch.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LightWatch.App.Controls;

public sealed partial class RestoreRulesBanner : UserControl
{
    public event Action<bool>? RestoreAccepted;
    public event Action<bool>? RestoreDeclined;

    public RestoreRulesBanner()
    {
        InitializeComponent();
    }

    public void ShowForStates(ServerDatabase db, IReadOnlyDictionary<string, ServerSelectionState> states)
    {
        var nameByCode = db.Datacenters.ToDictionary(
            d => d.Code,
            d => d.DisplayName.Split('(')[0].Trim(),
            StringComparer.OrdinalIgnoreCase);

        List<string> preferred = states
            .Where(kv => kv.Value == ServerSelectionState.Preferred)
            .Select(kv => nameByCode.TryGetValue(kv.Key, out string? n) ? n : kv.Key.ToUpperInvariant())
            .ToList();

        List<string> blocked = states
            .Where(kv => kv.Value == ServerSelectionState.Blocked)
            .Select(kv => nameByCode.TryGetValue(kv.Key, out string? n) ? n : kv.Key.ToUpperInvariant())
            .ToList();

        int total = Math.Max(1, db.Datacenters.Count);
        int defaultCount = Math.Max(0, total - preferred.Count - blocked.Count);

        PreferredBarCol.Width = new GridLength(preferred.Count, GridUnitType.Star);
        BlockedBarCol.Width = new GridLength(blocked.Count, GridUnitType.Star);
        DefaultBarCol.Width = new GridLength(defaultCount, GridUnitType.Star);

        SummarySubtitle.Text = preferred.Count > 0
            ? $"Smart Force will route Overwatch strictly to your {preferred.Count} preferred server(s) and block all others."
            : $"Explicit Blocklist will block {blocked.Count} server(s) and leave {defaultCount} open.";

        PreferredListText.Text = preferred.Count > 0 ? $"Preferred ({preferred.Count}): {string.Join(", ", preferred)}" : string.Empty;
        PreferredListText.Visibility = preferred.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        BlockedListText.Text = blocked.Count > 0 ? $"Blocked ({blocked.Count}): {string.Join(", ", blocked)}" : string.Empty;
        BlockedListText.Visibility = blocked.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        DefaultCountText.Text = $"Default: {defaultCount} server(s)";
        RememberChoiceCheckBox.IsChecked = false;
        BannerRoot.Visibility = Visibility.Visible;
    }

    public void Hide() => BannerRoot.Visibility = Visibility.Collapsed;

    private void OnRestoreClick(object sender, RoutedEventArgs e)
    {
        bool remember = RememberChoiceCheckBox.IsChecked == true;
        Hide();
        RestoreAccepted?.Invoke(remember);
    }

    private void OnStayPassiveClick(object sender, RoutedEventArgs e)
    {
        bool remember = RememberChoiceCheckBox.IsChecked == true;
        Hide();
        RestoreDeclined?.Invoke(remember);
    }
}