// File: Project-LightWatch-App/src/LightWatch.Core/Storage/LocalHistoryService.cs
// Purpose: Indefinite, client-only persistent Match & Party history store (zero external
//          dependencies, crash-safe atomic writes, strictly isolated from telemetry/DB servers).

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LightWatch.Core.Models;

namespace LightWatch.Core.Storage;

public sealed class LocalHistoryArchive
{
    [JsonPropertyName("schema_version")]
    public string SchemaVersion { get; set; } = "1.0.0";

    [JsonPropertyName("matches")]
    public List<MatchRecord> Matches { get; set; } = new();

    [JsonPropertyName("parties")]
    public List<TeamUpHistoryEntry> Parties { get; set; } = new();
}

public sealed class LocalHistoryService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _archivePath;
    private readonly object _lock = new();
    private LocalHistoryArchive _archive = new();

    public string ArchivePath => _archivePath;

    public LocalHistoryService(string archivePath)
    {
        _archivePath = archivePath;
        LoadFromDisk();
    }

    public int TotalMatchCount
    {
        get { lock (_lock) { return _archive.Matches.Count; } }
    }

    public int TotalPartyCount
    {
        get { lock (_lock) { return _archive.Parties.Count; } }
    }

    public void LoadFromDisk()
    {
        lock (_lock)
        {
            if (!File.Exists(_archivePath))
            {
                _archive = new LocalHistoryArchive();
                return;
            }

            try
            {
                string json = File.ReadAllText(_archivePath, Encoding.UTF8);
                _archive = JsonSerializer.Deserialize<LocalHistoryArchive>(json, JsonOpts) ?? new LocalHistoryArchive();
            }
            catch
            {
                _archive = new LocalHistoryArchive();
            }
        }
    }

    public void UpsertMatch(MatchRecord match)
    {
        lock (_lock)
        {
            int idx = _archive.Matches.FindIndex(m => string.Equals(m.MatchId, match.MatchId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _archive.Matches[idx] = match;
            }
            else
            {
                _archive.Matches.Add(match);
            }
            SaveAtomicLocked();
        }
    }

    public void UpsertPartySession(TeamUpHistoryEntry entry)
    {
        lock (_lock)
        {
            int idx = _archive.Parties.FindIndex(p => string.Equals(p.RoomId, entry.RoomId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _archive.Parties[idx] = entry;
            }
            else
            {
                _archive.Parties.Insert(0, entry);
            }
            SaveAtomicLocked();
        }
    }

    public IReadOnlyList<MatchRecord> GetAllMatchesNewestFirst()
    {
        lock (_lock)
        {
            return _archive.Matches
                .OrderByDescending(m => m.StartUtc)
                .ToArray();
        }
    }

    public IReadOnlyList<TeamUpHistoryEntry> GetAllPartiesNewestFirst()
    {
        lock (_lock)
        {
            return _archive.Parties
                .OrderByDescending(p => p.TimestampUtc)
                .ToArray();
        }
    }

    private void SaveAtomicLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_archivePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string tmp = _archivePath + ".tmp";
            string json = JsonSerializer.Serialize(_archive, JsonOpts);
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, _archivePath, overwrite: true);
        }
        catch { }
    }
}