// File: Project-LightWatch-App/src/LightWatch.App/Views/PrivacyPage.xaml.cs
// Purpose: PrivacyPage code-behind — runs PrivacySanitizer + PII leak audit off the UI
//          thread for Inspect-Before-Sending preview, saves E2EE-sealed or plain audited
//          reports to exports/, and opens pre-filled GitHub Issue URLs on explicit user click.

using System.Diagnostics;
using System.Text.Json;
using LightWatch.Core.Models;
using LightWatch.Core.Privacy;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LightWatch.App.Views;

public sealed partial class PrivacyPage : Page
{
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };
    private string? _lastGitHubIssueUrl;

    public PrivacyPage()
    {
        InitializeComponent();
    }

    private async void OnPreviewClick(object sender, RoutedEventArgs e)
    {
        PreviewButton.IsEnabled = false;
        ExportStatusText.Text = "Running PrivacySanitizer (stripping hops 1-4, converting transit hops to ASNs, auditing for PII)...";

        try
        {
            IReadOnlyList<MatchRecord> matches = App.Runtime.MatchMonitor.GetMatchHistorySnapshot();
            IReadOnlyDictionary<string, RawTracerouteRecord> traces = App.Runtime.Prober.GetLocalTracerouteCacheSnapshot();

            (string json, PrivacyAuditResult audit) = await Task.Run(() =>
            {
                SanitizedTelemetryBundle bundle = PrivacySanitizer.BuildSanitizedBundle(
                    dbVersion: App.Runtime.Database.DbVersion,
                    estimatedRegionGroup: App.Runtime.EstimatedRegion,
                    matchHistory: matches,
                    rawTraceCache: traces,
                    configuredStripHops: App.Runtime.Settings.StripTracerouteInitialHops);

                string serialized = JsonSerializer.Serialize(bundle, PrettyJson);
                PrivacyAuditResult auditRes = PrivacySanitizer.AuditSerializedJson(serialized);
                return (serialized, auditRes);
            });

            InspectJsonBox.Text = json;
            UpdateAuditBadge(audit);
            ExportStatusText.Text = audit.Passed
                ? $"Privacy Audit PASSED ({matches.Count} match(es), {traces.Count} ASN-redacted trace(s)). Every byte above is safe to share."
                : $"PRIVACY ABORT: {string.Join("; ", audit.Violations)}";
        }
        finally
        {
            PreviewButton.IsEnabled = true;
        }
    }

    private async void OnExportClick(object sender, RoutedEventArgs e)
    {
        ExportButton.IsEnabled = false;
        ExportStatusText.Text = "Auditing and exporting telemetry report locally...";

        try
        {
            IReadOnlyList<MatchRecord> matches = App.Runtime.MatchMonitor.GetMatchHistorySnapshot();
            IReadOnlyDictionary<string, RawTracerouteRecord> traces = App.Runtime.Prober.GetLocalTracerouteCacheSnapshot();

            TelemetryExportResult res = await Task.Run(() => TelemetrySealer.ExportAuditedReport(
                exportDirectory: App.Runtime.ExportsDirectory,
                settings: App.Runtime.Settings,
                dbVersion: App.Runtime.Database.DbVersion,
                estimatedRegionGroup: App.Runtime.EstimatedRegion,
                matchHistory: matches,
                rawTraceCache: traces));

            UpdateAuditBadge(new PrivacyAuditResult(res.AuditPassed, res.AuditViolations));

            if (!res.AuditPassed)
            {
                ExportStatusText.Text = $"EXPORT ABORTED BY PRIVACY AUDIT: {string.Join("; ", res.AuditViolations)}";
                OpenIssueButton.IsEnabled = false;
                return;
            }

            InspectJsonBox.Text = res.PlainSanitizedJson ?? string.Empty;
            _lastGitHubIssueUrl = res.GitHubIssueUrl;
            OpenIssueButton.IsEnabled = !string.IsNullOrWhiteSpace(_lastGitHubIssueUrl) &&
                                        !_lastGitHubIssueUrl.Contains("YOUR-ORG", StringComparison.OrdinalIgnoreCase);

            string sealNote = res.IsEncrypted ? "E2EE Sealed (P-256)" : "Plaintext Audited (Phase 1/2 Dev Key)";
            ExportStatusText.Text = $"Saved locally to: {res.SavedPath}  |  Mode: {sealNote}";
        }
        finally
        {
            ExportButton.IsEnabled = true;
        }
    }

    private void OnOpenGitHubIssueClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastGitHubIssueUrl)) return;
        Process.Start(new ProcessStartInfo(_lastGitHubIssueUrl) { UseShellExecute = true });
    }

    private void UpdateAuditBadge(PrivacyAuditResult audit)
    {
        if (audit.Passed)
        {
            AuditBadgeText.Text = "AUDIT PASSED (0 PII)";
            AuditBadgeText.Foreground = new SolidColorBrush(Color.FromArgb(255, 34, 197, 94));
            AuditBadge.Background = new SolidColorBrush(Color.FromArgb(40, 34, 197, 94));
        }
        else
        {
            AuditBadgeText.Text = $"BLOCKED ({audit.Violations.Count} LEAK)";
            AuditBadgeText.Foreground = new SolidColorBrush(Color.FromArgb(255, 239, 68, 68));
            AuditBadge.Background = new SolidColorBrush(Color.FromArgb(45, 239, 68, 68));
        }
    }
}