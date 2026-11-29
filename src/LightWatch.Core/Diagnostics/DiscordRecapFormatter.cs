// File: Project-LightWatch-App/src/LightWatch.Core/Diagnostics/DiscordRecapFormatter.cs
// Purpose: Formats human-readable Discord Markdown recaps of Match History and active
//          Server Rules for 1-click clipboard sharing and Phase 3 LWDB bot responses.

using System.Text;
using LightWatch.Core.Models;

namespace LightWatch.Core.Diagnostics;

public static class DiscordRecapFormatter
{
    public static string FormatSessionRecap(
        IReadOnlyList<MatchRecord> matches,
        string scopeTitle,
        ServerDatabase? db = null,
        IReadOnlyDictionary<string, ServerSelectionState>? currentStates = null,
        bool strictRelayContainment = true)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"### LightWatch {scopeTitle} • {DateTime.Now:MMM dd, yyyy}");

        if (db != null && currentStates != null)
        {
            sb.AppendLine(FormatInlineRulesLine(db, currentStates, strictRelayContainment));
        }

        if (matches.Count == 0)
        {
            sb.AppendLine("**Matches:** None recorded yet.");
            return sb.ToString().TrimEnd();
        }

        var dcCounts = matches
            .GroupBy(m => m.DetectedDatacenter.ToUpperInvariant())
            .OrderByDescending(g => g.Count())
            .Select(g => $"`{g.Key} ×{g.Count()}`");

        var modeCounts = matches
            .GroupBy(m => m.GameModeTag)
            .OrderByDescending(g => g.Count())
            .Select(g => $"{g.Key} ({g.Count()})");

        sb.AppendLine($"**Games Played ({matches.Count}):** {string.Join(" • ", dcCounts)}");
        sb.AppendLine($"**Modes:** {string.Join(", ", modeCounts)}");

        var uniqueMates = matches
            .SelectMany(m => m.Teammates)
            .Select(t => t.DisplayName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (uniqueMates.Count > 0)
        {
            sb.AppendLine($"**Party Teammates:** {string.Join(", ", uniqueMates)}");
        }

        sb.AppendLine();
        sb.AppendLine("**Recent Matches:**");
        foreach (MatchRecord m in matches.OrderByDescending(x => x.StartUtc).Take(10))
        {
            string time = m.StartUtc.ToLocalTime().ToString("HH:mm");
            string server = string.IsNullOrWhiteSpace(m.DisplayName)
                ? m.DetectedDatacenter.ToUpperInvariant()
                : $"{m.DisplayName.Split('(')[0].Trim()} (`{m.DetectedDatacenter.ToUpperInvariant()}`)";
            int mins = Math.Max(1, (int)Math.Round(m.DurationSeconds / 60.0));
            string route = m.IsRelayedConnection ? " • Relayed" : string.Empty;
            string mates = m.Teammates.Count > 0 ? $" • w/ {string.Join(", ", m.Teammates.Select(t => t.DisplayName))}" : string.Empty;
            sb.AppendLine($"- `{time}` **{server}** — {m.GameModeTag} (~{mins}m{route}{mates})");
        }

        return sb.ToString().TrimEnd();
    }

    public static string FormatServerRulesBackup(
        ServerDatabase db,
        IReadOnlyDictionary<string, ServerSelectionState> states,
        string? activeProfileName = null,
        bool strictRelayContainment = true)
    {
        var sb = new StringBuilder();
        string profileTag = string.IsNullOrWhiteSpace(activeProfileName) ? "Custom Rules" : $"Profile: {activeProfileName}";
        sb.AppendLine($"### LightWatch Server Rules • {profileTag}");
        sb.AppendLine(FormatInlineRulesLine(db, states, strictRelayContainment));
        sb.AppendLine($"**Database:** `{db.DbVersion}` • **Relay Containment:** {(strictRelayContainment ? "ON (`137.221.64.0/18`)" : "OFF")}");
        return sb.ToString().TrimEnd();
    }

    private static string FormatInlineRulesLine(
        ServerDatabase db,
        IReadOnlyDictionary<string, ServerSelectionState> states,
        bool strictRelayContainment)
    {
        var nameByCode = db.Datacenters.ToDictionary(
            d => d.Code,
            d => $"{d.DisplayName.Split('(')[0].Trim()} ({d.Code.ToUpperInvariant()})",
            StringComparer.OrdinalIgnoreCase);

        List<string> preferred = states
            .Where(kv => kv.Value == ServerSelectionState.Preferred)
            .Select(kv => nameByCode.TryGetValue(kv.Key, out string? n) ? n : kv.Key.ToUpperInvariant())
            .ToList();

        List<string> blocked = states
            .Where(kv => kv.Value == ServerSelectionState.Blocked)
            .Select(kv => nameByCode.TryGetValue(kv.Key, out string? n) ? n : kv.Key.ToUpperInvariant())
            .ToList();

        if (preferred.Count > 0)
        {
            return $"**Active Rules (Smart Force):** Preferred {string.Join(", ", preferred)} • Relay Lock: {(strictRelayContainment ? "ON" : "OFF")}";
        }

        if (blocked.Count > 0)
        {
            return $"**Active Rules (Blocklist):** Blocked {string.Join(", ", blocked)} • Relay Lock: {(strictRelayContainment ? "ON" : "OFF")}";
        }

        return "**Active Rules:** Passive (all servers Default)";
    }
}