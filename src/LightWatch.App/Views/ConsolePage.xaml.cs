// File: Project-LightWatch-App/src/LightWatch.App/Views/ConsolePage.xaml.cs
// Purpose: ConsolePage code-behind — streams LiveLogService events in real time with
//          Phase 1 PowerShell color coding, category filtering, clipboard copy, and RAM trim.

using System.Collections.ObjectModel;
using LightWatch.Core.Diagnostics;
using LightWatch.Core.Native;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace LightWatch.App.Views;

public sealed class ConsoleLineItem
{
    public string TimeText { get; init; } = string.Empty;
    public string CategoryTag { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public SolidColorBrush AccentBrush { get; init; } = new(Color.FromArgb(255, 40, 200, 255));
    public SolidColorBrush MessageBrush { get; init; } = new(Color.FromArgb(255, 226, 232, 240));
}

public sealed partial class ConsolePage : Page
{
    private readonly SolidColorBrush _brushGreen = new(Color.FromArgb(255, 34, 197, 94));
    private readonly SolidColorBrush _brushCyan = new(Color.FromArgb(255, 56, 189, 248));
    private readonly SolidColorBrush _brushGold = new(Color.FromArgb(255, 217, 179, 95));
    private readonly SolidColorBrush _brushMagenta = new(Color.FromArgb(255, 232, 121, 249));
    private readonly SolidColorBrush _brushSky = new(Color.FromArgb(255, 125, 211, 252));
    private readonly SolidColorBrush _brushAmber = new(Color.FromArgb(255, 245, 158, 11));
    private readonly SolidColorBrush _brushWhite = new(Color.FromArgb(255, 241, 245, 249));
    private readonly SolidColorBrush _brushMuted = new(Color.FromArgb(255, 203, 213, 225));

    private readonly ObservableCollection<ConsoleLineItem> _lines = new();
    private string _activeFilter = "All";
    private bool _isInitializing = true;

    public ConsolePage()
    {
        InitializeComponent();
        LogListView.ItemsSource = _lines;
        CategoryFilterCombo.SelectedIndex = 0;
        _isInitializing = false;

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        ReloadLines();
        RefreshTelemetryStrip();

        App.Runtime.Logs.EntryAdded -= OnLogEntryAdded;
        App.Runtime.FilterStateChanged -= OnFilterStateChanged;
        App.Runtime.Logs.EntryAdded += OnLogEntryAdded;
        App.Runtime.FilterStateChanged += OnFilterStateChanged;
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        App.Runtime.Logs.EntryAdded -= OnLogEntryAdded;
        App.Runtime.FilterStateChanged -= OnFilterStateChanged;
    }

    private void OnFilterStateChanged(string _) => DispatcherQueue?.TryEnqueue(RefreshTelemetryStrip);

    private void OnLogEntryAdded(LiveLogEntry entry)
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (_activeFilter == "All" || entry.Category.Equals(_activeFilter, StringComparison.OrdinalIgnoreCase))
            {
                if (_lines.Count >= 1000) _lines.RemoveAt(0);
                ConsoleLineItem item = ToItem(entry);
                _lines.Add(item);

                if (IsLoaded && LogListView != null && PauseScrollToggle?.IsChecked != true)
                {
                    LogListView.ScrollIntoView(item);
                }
            }

            RefreshTelemetryStrip();
        });
    }

    private void ReloadLines()
    {
        _lines.Clear();
        LiveLogEntry[] snapshot = App.Runtime.Logs.GetSnapshot(_activeFilter);
        foreach (LiveLogEntry e in snapshot)
        {
            _lines.Add(ToItem(e));
        }

        if (IsLoaded && LogListView != null && _lines.Count > 0 && PauseScrollToggle?.IsChecked != true)
        {
            LogListView.ScrollIntoView(_lines[^1]);
        }
    }

    private void RefreshTelemetryStrip()
    {
        if (TelemetrySummaryText == null) return;

        ResourceSnapshot res = App.Runtime.Resources.GetSnapshot();
        string relayStatus = App.Runtime.Settings.StrictRelayContainment ? "Relay Lock: ON" : "Relay Lock: OFF";
        string cpuStatus = res.CpuCapApplied ? $"CPU Cap: {res.CpuCapPercent}%" : "CPU Cap: Off";
        TelemetrySummaryText.Text =
            $"WFP: {App.Runtime.FilterState} ({App.Runtime.Wfp.ActiveFilterCount} filters) • {relayStatus} • {cpuStatus} • Working Set: {res.WorkingSetMb:0.0} / {res.TargetRamMb} MB";
    }

    private void OnFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;

        if (CategoryFilterCombo?.SelectedItem is ComboBoxItem { Content: string cat })
        {
            _activeFilter = cat;
            ReloadLines();
        }
    }

    private void OnTrimRamClick(object sender, RoutedEventArgs e)
    {
        App.Runtime.Resources.TrimMemoryIfNeeded(force: true);
        ResourceSnapshot res = App.Runtime.Resources.GetSnapshot();
        App.Runtime.Logs.Log("Resource", $"Manual RAM trim -> {res.WorkingSetMb:0.0} MB (Target: {res.TargetRamMb} MB).");
        RefreshTelemetryStrip();
    }

    private void OnCopyLogClick(object sender, RoutedEventArgs e)
    {
        string text = App.Runtime.Logs.ExportPlainText(_activeFilter);
        var pkg = new DataPackage();
        pkg.SetText(text);
        Clipboard.SetContent(pkg);

        CopyStatusText.Text = $"Copied {_lines.Count} log line(s) to clipboard.";
        CopyStatusText.Visibility = Visibility.Visible;
    }

    private void OnClearLogClick(object sender, RoutedEventArgs e)
    {
        App.Runtime.Logs.Clear();
        _lines.Clear();
        CopyStatusText.Visibility = Visibility.Collapsed;
    }

    private ConsoleLineItem ToItem(LiveLogEntry entry)
    {
        (SolidColorBrush accent, SolidColorBrush msg) = entry.Category.ToLowerInvariant() switch
        {
            "runtime" or "cloud" or "resource" => (_brushGreen, _brushMuted),
            "prober"                           => (_brushCyan, _brushWhite),
            "wfp"                              => (_brushGold, _brushWhite),
            "match" or "etw"                   => (_brushSky, _brushWhite),
            "discovery" or "relay"             => (_brushMagenta, _brushWhite),
            "party"                            => (_brushSky, _brushMuted),
            "warning"                          => (_brushAmber, _brushAmber),
            _                                  => (_brushCyan, _brushMuted)
        };

        return new ConsoleLineItem
        {
            TimeText = entry.TimeLocal,
            CategoryTag = $"[{entry.Category}]",
            Message = entry.Message,
            AccentBrush = accent,
            MessageBrush = msg
        };
    }
}