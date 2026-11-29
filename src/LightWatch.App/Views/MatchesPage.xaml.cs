// File: Project-LightWatch-App/src/LightWatch.App/Views/MatchesPage.xaml.cs
// Purpose: MatchesPage code-behind — switches between Current Session and indefinite All-Time
//          local history, powers 1-click Copy for Discord recap, and runs AutoSuggestBox autofill.

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using LightWatch.Core.Diagnostics;
using LightWatch.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace LightWatch.App.Views;

public sealed class MatchRowItem
{
    public string StartLocal { get; init; } = string.Empty;
    public string Datacenter { get; init; } = string.Empty;
    public string Endpoint { get; init; } = string.Empty;
    public string Mode { get; init; } = string.Empty;
    public string TeammatesText { get; init; } = "Solo";
    public string DurationText { get; init; } = string.Empty;
    public string FeedbackText { get; init; } = "Logged";
}

public sealed class PendingDownvoteItem : ObservableObject
{
    private string _actualCodeInput = string.Empty;

    public string MatchId { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
    public MatchRecord Record { get; init; } = null!;

    public string ActualCodeInput
    {
        get => _actualCodeInput;
        set => SetProperty(ref _actualCodeInput, value);
    }
}

public sealed partial class MatchesPage : Page
{
    private readonly ObservableCollection<MatchRowItem> _historyRows = new();
    private readonly ObservableCollection<PendingDownvoteItem> _downvoteRows = new();
    private bool _isInitializing = true;
    private bool _showAllTimeHistory;

    public MatchesPage()
    {
        InitializeComponent();
        MatchHistoryListView.ItemsSource = _historyRows;
        PendingDownvotesList.ItemsSource = _downvoteRows;

        SelectSavedGameMode(App.Runtime.Settings.CurrentGameModeTag);
        _isInitializing = false;

        UpdateScopeVisuals();
        RefreshAll();

        App.Runtime.ActiveMatchChanged += OnActiveMatchChanged;
        App.Runtime.PendingDownvotesChanged += OnPendingDownvotesChanged;
        App.Runtime.GameModeChanged += OnGameModeChanged;
        Unloaded += OnPageUnloaded;
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        App.Runtime.ActiveMatchChanged -= OnActiveMatchChanged;
        App.Runtime.PendingDownvotesChanged -= OnPendingDownvotesChanged;
        App.Runtime.GameModeChanged -= OnGameModeChanged;
    }

    private void OnActiveMatchChanged(MatchRecord? _) => DispatcherQueue?.TryEnqueue(RefreshAll);
    private void OnPendingDownvotesChanged() => DispatcherQueue?.TryEnqueue(RefreshAll);
    private void OnGameModeChanged(string mode) => DispatcherQueue?.TryEnqueue(() =>
    {
        _isInitializing = true;
        SelectSavedGameMode(mode);
        _isInitializing = false;
    });

    private void SelectSavedGameMode(string mode)
    {
        for (int i = 0; i < GameModeComboBox.Items.Count; i++)
        {
            if (GameModeComboBox.Items[i] is ComboBoxItem item &&
                string.Equals(item.Content?.ToString(), mode, StringComparison.OrdinalIgnoreCase))
            {
                GameModeComboBox.SelectedIndex = i;
                return;
            }
        }
        GameModeComboBox.SelectedIndex = 0;
    }

    private void OnGameModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (GameModeComboBox.SelectedItem is ComboBoxItem item && item.Content is string mode)
        {
            App.Runtime.SetGameMode(mode, playAudio: false);
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshAll();

    private void OnShowSessionScopeClick(object sender, RoutedEventArgs e)
    {
        _showAllTimeHistory = false;
        UpdateScopeVisuals();
        RefreshAll();
    }

    private void OnShowAllTimeScopeClick(object sender, RoutedEventArgs e)
    {
        _showAllTimeHistory = true;
        UpdateScopeVisuals();
        RefreshAll();
    }

    private void UpdateScopeVisuals()
    {
        var activeBg = new SolidColorBrush(Color.FromArgb(95, 56, 189, 248));
        var activeFg = new SolidColorBrush(Color.FromArgb(255, 244, 241, 234));
        var idleBg = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        var idleFg = new SolidColorBrush(Color.FromArgb(255, 159, 176, 199));

        SessionScopeBtn.Background = _showAllTimeHistory ? idleBg : activeBg;
        SessionScopeBtn.Foreground = _showAllTimeHistory ? idleFg : activeFg;
        AllTimeScopeBtn.Background = _showAllTimeHistory ? activeBg : idleBg;
        AllTimeScopeBtn.Foreground = _showAllTimeHistory ? activeFg : idleFg;
    }

    private async void OnCopyRecapForDiscordClick(object sender, RoutedEventArgs e)
    {
        IReadOnlyList<MatchRecord> source = _showAllTimeHistory
            ? App.Runtime.History.GetAllMatchesNewestFirst()
            : App.Runtime.MatchMonitor.GetMatchHistorySnapshot();

        string scopeTitle = _showAllTimeHistory ? "All-Time History Recap" : "Session Recap";
        string markdown = DiscordRecapFormatter.FormatSessionRecap(
            source,
            scopeTitle,
            App.Runtime.Database,
            App.Runtime.Settings.ServerStates,
            App.Runtime.Settings.StrictRelayContainment);

        var pkg = new DataPackage();
        pkg.SetText(markdown);
        Clipboard.SetContent(pkg);

        CopyRecapButtonText.Text = "Copied!";
        await Task.Delay(1600);
        if (CopyRecapButtonText != null) CopyRecapButtonText.Text = "Copy for Discord";
    }

    private void OnServerSuggestTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;

        string query = sender.Text.Trim();
        IEnumerable<DatacenterEntry> matches = string.IsNullOrEmpty(query)
            ? App.Runtime.Database.Datacenters
            : App.Runtime.Database.Datacenters.Where(dc =>
                dc.Code.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                dc.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                dc.RegionGroup.Contains(query, StringComparison.OrdinalIgnoreCase));

        sender.ItemsSource = matches
            .OrderBy(dc => dc.Code.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(dc => dc.Code)
            .Select(dc => $"{dc.Code} — {dc.DisplayName}")
            .Take(8)
            .ToList();
    }

    private void OnServerSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is string label)
        {
            sender.Text = ExtractCodeFromInput(label);
        }
    }

    private async void OnServerSuggestQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        string raw = args.ChosenSuggestion is string chosen ? chosen : args.QueryText;
        sender.Text = ExtractCodeFromInput(raw);

        if (sender.Tag is string matchId && !string.IsNullOrWhiteSpace(sender.Text))
        {
            await ConfirmDownvoteByMatchIdAsync(matchId);
        }
    }

    private static string ExtractCodeFromInput(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return raw.Split('—', ' ', '-')[0].Trim().ToLowerInvariant();
    }

    private void RefreshAll()
    {
        MatchRecord? active = App.Runtime.MatchMonitor.ActiveMatch;
        if (active != null)
        {
            string route = active.IsRelayedConnection ? " • Relayed" : string.Empty;
            LiveMatchSummaryText.Text = $"LIVE: {active.DisplayName} ({active.DetectedDatacenter.ToUpperInvariant()}){route} • {active.GameModeTag}";
        }
        else
        {
            LiveMatchSummaryText.Text = "Waiting for your next Overwatch match...";
        }

        IReadOnlyList<MatchRecord> source = _showAllTimeHistory
            ? App.Runtime.History.GetAllMatchesNewestFirst()
            : App.Runtime.MatchMonitor.GetMatchHistorySnapshot().Reverse().ToArray();

        string breakdown = source.Count > 0
            ? string.Join("  •  ", source
                .GroupBy(m => m.DetectedDatacenter.ToUpperInvariant())
                .OrderByDescending(g => g.Count())
                .Take(6)
                .Select(g => $"{g.Key}: {g.Count()}"))
            : "No completed matches yet";

        string label = _showAllTimeHistory ? "All-Time Local Matches" : "Games This Session";
        SessionBreakdownText.Text = $"{label}: {source.Count}   ({breakdown})";
        AllTimeScopeBtn.Content = $"All-Time History ({App.Runtime.History.TotalMatchCount})";

        _historyRows.Clear();
        foreach (MatchRecord m in source)
        {
            string feedback = m.UserFeedback switch
            {
                "UPVOTE" => "Confirmed",
                "EXCLUDED_NONE" => "Excluded",
                "DOWNVOTE" => string.IsNullOrWhiteSpace(m.UserConfirmedServerCode)
                    ? "Needs Tag"
                    : $"Tagged: {m.UserConfirmedServerCode.ToUpperInvariant()}",
                _ => "Logged"
            };

            string teammates = m.Teammates.Count > 0
                ? string.Join(", ", m.Teammates.Select(t => t.DisplayName))
                : "Solo";

            int mins = Math.Max(1, (int)Math.Round(m.DurationSeconds / 60.0));
            _historyRows.Add(new MatchRowItem
            {
                StartLocal = _showAllTimeHistory
                    ? m.StartUtc.ToLocalTime().ToString("MMM dd HH:mm")
                    : m.StartUtc.ToLocalTime().ToString("HH:mm"),
                Datacenter = string.IsNullOrWhiteSpace(m.DisplayName) ? m.DetectedDatacenter.ToUpperInvariant() : m.DisplayName.Split('(')[0].Trim(),
                Endpoint = m.RemoteIp,
                Mode = m.GameModeTag,
                TeammatesText = teammates,
                DurationText = m.DurationSeconds < 60 ? $"{m.DurationSeconds:0}s" : $"{mins}m",
                FeedbackText = feedback
            });
        }

        _downvoteRows.Clear();
        lock (App.Runtime.PendingDownvotes)
        {
            foreach (MatchRecord dm in App.Runtime.PendingDownvotes)
            {
                _downvoteRows.Add(new PendingDownvoteItem
                {
                    MatchId = dm.MatchId,
                    Summary = $"{dm.RemoteIp} (Detected: {dm.DetectedDatacenter.ToUpperInvariant()} • {dm.GameModeTag})",
                    Record = dm
                });
            }
        }

        PendingDownvotesCard.Visibility = _downvoteRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnConfirmDownvoteClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string matchId })
        {
            await ConfirmDownvoteByMatchIdAsync(matchId);
        }
    }

    private async Task ConfirmDownvoteByMatchIdAsync(string matchId)
    {
        PendingDownvoteItem? item = _downvoteRows.FirstOrDefault(d => d.MatchId == matchId);
        if (item == null) return;

        string actualCode = ExtractCodeFromInput(item.ActualCodeInput);
        if (string.IsNullOrWhiteSpace(actualCode)) return;

        item.Record.UserConfirmedServerCode = actualCode;
        App.Runtime.PersistMatchUpdate(item.Record);

        lock (App.Runtime.PendingDownvotes)
        {
            App.Runtime.PendingDownvotes.Remove(item.Record);
        }

        App.Runtime.PlaySemanticCue("server_tagged", "chime_confirm");
        RefreshAll();

        string traceKey = $"downvote_{actualCode}_{item.Record.RemoteIp}";
        _ = await App.Runtime.Prober.RunLocalTracerouteAsync(traceKey, item.Record.RemoteIp);
    }
}