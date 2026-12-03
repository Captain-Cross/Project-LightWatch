// File: Project-LightWatch-App/src/LightWatch.Core/Network/ServerDatabaseService.cs
// Purpose: Loads and saves servers.json & app_settings.json (crash-safe atomic writes),
//          syncs servers.json from Captain-Cross/Project-LightWatch on GitHub with
//          downgrade protection, verifies optional ECDSA P-256 signatures, and resolves
//          3-state Smart Force rules.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LightWatch.Core.Models;

namespace LightWatch.Core.Network;

public sealed record DatabaseSyncResult(
    bool Updated,
    string Reason,
    string? NewVersion,
    int DatacenterCount,
    string SignatureStatus);

public sealed class ServerDatabaseService
{

    public const string LwsServersDbUrl = "https://lightwatch-relay.project-lightwatch.workers.dev/api/db/servers.json";
    public const string LwsDbVersionUrl = "https://lightwatch-relay.project-lightwatch.workers.dev/api/db/version";
    private static readonly HttpClient LwsVersionHttp = new() { Timeout = TimeSpan.FromSeconds(8) };

    public async Task<(bool UpdateAvailable, string RemoteVersion)> CheckRemoteDatabaseVersionAsync(string currentVersion, CancellationToken ct = default)
    {
        try
        {
            using HttpResponseMessage res = await LwsVersionHttp.GetAsync(LwsDbVersionUrl, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return (false, currentVersion);
            string json = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(json);
            string remoteVer = doc.RootElement.TryGetProperty("db_version", out var v) ? (v.GetString() ?? string.Empty) : string.Empty;
            if (string.IsNullOrWhiteSpace(remoteVer)) return (false, currentVersion);
            bool isDifferent = !string.Equals(remoteVer.Trim(), (currentVersion ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);
            return (isDifferent, remoteVer.Trim());
        }
        catch
        {
            return (false, currentVersion);
        }
    }

    public const string LockedRemoteDbUrl = "https://raw.githubusercontent.com/Captain-Cross/Project-LightWatch/main/data/servers.json";
    public const string LockedRemoteDbSigUrl = "https://raw.githubusercontent.com/Captain-Cross/Project-LightWatch/main/data/servers.json.sig";
    public const int AutoSyncIntervalHours = 3;

    private static readonly object SettingsFileLock = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    public ServerDatabase LoadLocalDatabase(string localDbPath)
    {
        if (!File.Exists(localDbPath))
        {
            return new ServerDatabase { DbVersion = "uninitialized", Datacenters = new List<DatacenterEntry>() };
        }

        string json = File.ReadAllText(localDbPath, Encoding.UTF8);
        ServerDatabase? db = JsonSerializer.Deserialize<ServerDatabase>(json, JsonOpts);
        if (db == null || db.Datacenters.Count == 0)
        {
            throw new InvalidDataException("Local servers.json is empty or malformed.");
        }

        ValidateDatabaseSafety(db);
        return db;
    }

    public AppSettings LoadOrCreateSettings(string settingsPath)
    {
        if (File.Exists(settingsPath))
        {
            try
            {
                string json = File.ReadAllText(settingsPath, Encoding.UTF8);
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
                if (loaded != null)
                {
                    bool migrated = false;
                    if (loaded.Profiles == null || loaded.Profiles.Count == 0)
                    {
                        loaded.Profiles = AppSettings.CreateDefaultProfiles();
                        migrated = true;
                    }
                    if (string.IsNullOrWhiteSpace(loaded.RemoteDbUrl) ||
                        loaded.RemoteDbUrl.Contains("YOUR-ORG", StringComparison.OrdinalIgnoreCase))
                    {
                        loaded.RemoteDbUrl = LockedRemoteDbUrl;
                        loaded.RemoteDbSigUrl = LockedRemoteDbSigUrl;
                        migrated = true;
                    }
                    if (migrated) SaveSettings(settingsPath, loaded);
                    return loaded;
                }
            }
            catch { }
        }

        var defaults = new AppSettings();
        SaveSettings(settingsPath, defaults);
        return defaults;
    }

    /// <summary>
    /// Thread-safe, crash-safe atomic settings persistence (writes .tmp then atomically replaces).
    /// </summary>
    public void SaveSettings(string settingsPath, AppSettings settings)
    {
        lock (SettingsFileLock)
        {
            string? dir = Path.GetDirectoryName(settingsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string tmpPath = settingsPath + ".tmp";
            string json = JsonSerializer.Serialize(settings, JsonOpts);
            File.WriteAllText(tmpPath, json, Encoding.UTF8);
            File.Move(tmpPath, settingsPath, overwrite: true);
        }
    }

    public static List<string> ComputeEffectiveBlockedCodes(
        ServerDatabase db,
        IReadOnlyDictionary<string, ServerSelectionState> serverStates)
    {
        var preferred = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in serverStates)
        {
            if (kv.Value == ServerSelectionState.Preferred) preferred.Add(kv.Key);
            else if (kv.Value == ServerSelectionState.Blocked) blocked.Add(kv.Key);
        }

        if (preferred.Count > 0)
        {
            return db.Datacenters
                .Select(d => d.Code.ToLowerInvariant())
                .Where(code => !preferred.Contains(code))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (blocked.Count > 0)
        {
            return db.Datacenters
                .Select(d => d.Code.ToLowerInvariant())
                .Where(code => blocked.Contains(code))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return new List<string>();
    }

    public Task<DatabaseSyncResult> SyncFromGitHubAsync(
        AppSettings settings,
        string localDbPath,
        CancellationToken ct = default)
        => SyncLockedDatabaseAsync(settings, localDbPath, isMatchActive: false, forceSync: true, ct);

    public async Task<DatabaseSyncResult> SyncLockedDatabaseAsync(
        AppSettings settings,
        string localDbPath,
        bool isMatchActive,
        bool forceSync = false,
        CancellationToken ct = default)
    {
        if (isMatchActive && !forceSync)
        {
            return new DatabaseSyncResult(
                false,
                "Match currently active — automatic database sync deferred until match ends.",
                null,
                0,
                "DEFERRED_IN_MATCH");
        }

        try
        {
            byte[] rawBytes;
            try
            {
                rawBytes = await SharedHttp.GetByteArrayAsync(LwsServersDbUrl, ct).ConfigureAwait(false);
            }
            catch
            {
                rawBytes = await SharedHttp.GetByteArrayAsync(LockedRemoteDbUrl, ct).ConfigureAwait(false);
            }
            string rawJson = Encoding.UTF8.GetString(rawBytes);

            ServerDatabase? parsed = JsonSerializer.Deserialize<ServerDatabase>(rawJson, JsonOpts);
            if (parsed == null || parsed.Datacenters.Count < 3)
            {
                return new DatabaseSyncResult(false, "Downloaded server database failed sanity check.", null, 0, "REJECTED");
            }

            ValidateDatabaseSafety(parsed);

            // Protect against downgrading a newer local database with an older remote file
            if (File.Exists(localDbPath))
            {
                try
                {
                    ServerDatabase local = LoadLocalDatabase(localDbPath);
                    bool hasLocalTime = DateTime.TryParse(local.GeneratedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out DateTime localUtc);
                    bool hasRemoteTime = DateTime.TryParse(parsed.GeneratedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out DateTime remoteUtc);

                    if (hasLocalTime && hasRemoteTime && remoteUtc < localUtc)
                    {
                        settings.LastDbSyncUtc = DateTime.UtcNow;
                        return new DatabaseSyncResult(
                            false,
                            $"Kept newer local database ({local.DbVersion}; remote is {parsed.DbVersion}).",
                            local.DbVersion,
                            local.Datacenters.Count,
                            "LOCAL_NEWER");
                    }

                    if (!forceSync && string.Equals(local.DbVersion, parsed.DbVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        settings.LastDbSyncUtc = DateTime.UtcNow;
                        return new DatabaseSyncResult(
                            false,
                            $"Server database is already up to date ({parsed.DbVersion}).",
                            parsed.DbVersion,
                            parsed.Datacenters.Count,
                            "UP_TO_DATE");
                    }
                }
                catch { }
            }

            string sigStatus = "UNSIGNED_ALPHA_MODE";
            if (!string.IsNullOrWhiteSpace(settings.Ed25519PublicKeyB64) &&
                !settings.Ed25519PublicKeyB64.StartsWith("REPLACE_WITH_", StringComparison.OrdinalIgnoreCase))
            {
                string sigB64 = (await SharedHttp.GetStringAsync(LockedRemoteDbSigUrl, ct).ConfigureAwait(false)).Trim();
                bool verified = VerifyDetachedEcdsaSignature(rawBytes, sigB64, settings.Ed25519PublicKeyB64);
                if (!verified)
                {
                    return new DatabaseSyncResult(false, "REJECTED: Remote server database signature verification failed.", null, 0, "SIGNATURE_INVALID");
                }
                sigStatus = "SIGNATURE_VERIFIED";
            }

            string? dir = Path.GetDirectoryName(localDbPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            if (File.Exists(localDbPath))
            {
                File.Copy(localDbPath, localDbPath + ".bak", overwrite: true);
            }

            string tmpDb = localDbPath + ".tmp";
            await File.WriteAllBytesAsync(tmpDb, rawBytes, ct).ConfigureAwait(false);
            File.Move(tmpDb, localDbPath, overwrite: true);

            settings.LastDbSyncUtc = DateTime.UtcNow;

            return new DatabaseSyncResult(
                true,
                $"Synced server database {parsed.DbVersion} ({parsed.Datacenters.Count} datacenters) from GitHub.",
                parsed.DbVersion,
                parsed.Datacenters.Count,
                sigStatus);
        }
        catch (Exception ex)
        {
            return new DatabaseSyncResult(false, $"Database sync skipped (kept local copy): {ex.Message}", null, 0, "ERROR");
        }
    }

    public static bool VerifyDetachedEcdsaSignature(byte[] payloadBytes, string signatureBase64, string publicKeySpkiBase64)
    {
        try
        {
            byte[] pubKeyBytes = Convert.FromBase64String(publicKeySpkiBase64.Trim());
            byte[] sigBytes = Convert.FromBase64String(signatureBase64.Trim());

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(pubKeyBytes, out _);
            return ecdsa.VerifyData(payloadBytes, sigBytes, HashAlgorithmName.SHA256);
        }
        catch
        {
            return false;
        }
    }

    public static void ValidateDatabaseSafety(ServerDatabase db)
    {
        foreach (DatacenterEntry dc in db.Datacenters)
        {
            foreach (string cidr in dc.CidrsV4.Concat(dc.CidrsV6))
            {
                if (cidr.Trim().EndsWith("/0", StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"Rejected dangerous /0 wildcard CIDR in datacenter '{dc.Code}'.");
                }
            }
        }
    }

    public static int MergeCommunityReliability(
        ServerDatabase db,
        IReadOnlyDictionary<string, LightWatch.Core.Squad.DatacenterReliabilityStats> statsByCode)
    {
        int updated = 0;
        foreach (DatacenterEntry dc in db.Datacenters)
        {
            if (statsByCode.TryGetValue(dc.Code, out var st))
            {
                dc.CommunityUpvotes = st.Upvotes;
                dc.CommunityDownvotes = st.Downvotes;
                dc.CommunityLeaks = st.Leaks;
                dc.ReliabilityScore = st.ReliabilityScore;
                dc.ConfidenceScore = Math.Round(st.ReliabilityScore / 100.0, 2);
                updated++;
            }
            else if (dc.ReliabilityScore <= 0)
            {
                dc.ReliabilityScore = (int)Math.Round(Math.Clamp(dc.ConfidenceScore, 0.0, 1.0) * 100.0);
            }
        }
        return updated;
    }
}
