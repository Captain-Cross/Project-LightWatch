// File: Project-LightWatch-App/src/LightWatch.Core/Network/ServerDatabaseService.cs
// Purpose: Loads and saves servers.json & app_settings.json, enforces locked GitHub DB URLs,
//          provides 3-hour / launch / close match-safe syncing, verifies ECDSA P-256 signatures,
//          and resolves 3-state (Default / Preferred / Blocked) Smart Force WFP blocklists.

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
    // Locked official Project LightWatch database endpoints (hidden from Settings UI)
    public const string LockedRemoteDbUrl = "https://raw.githubusercontent.com/YOUR-ORG/Project-LightWatch-DB/main/servers.json";
    public const string LockedRemoteDbSigUrl = "https://raw.githubusercontent.com/YOUR-ORG/Project-LightWatch-DB/main/servers.json.sig";
    public const int AutoSyncIntervalHours = 3;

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
            throw new FileNotFoundException($"Seed database not found at '{localDbPath}'.", localDbPath);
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
                    if (loaded.Profiles == null || loaded.Profiles.Count < 3)
                    {
                        loaded.Profiles = AppSettings.CreateDefaultProfiles();
                    }
                    return loaded;
                }
            }
            catch { }
        }

        var defaults = new AppSettings();
        SaveSettings(settingsPath, defaults);
        return defaults;
    }

    public void SaveSettings(string settingsPath, AppSettings settings)
    {
        string? dir = Path.GetDirectoryName(settingsPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(settings, JsonOpts);
        File.WriteAllText(settingsPath, json, Encoding.UTF8);
    }

    /// <summary>
    /// Resolves the exact list of datacenter codes to block in WFP from 3-state selections:
    /// - If >= 1 server is Preferred (Green): Smart Force -> block all non-Preferred servers.
    /// - Else if >= 1 server is Blocked (Red): block only the explicitly Blocked servers.
    /// - Else (all Default): return empty list (0 WFP filters).
    /// </summary>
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

    /// <summary>
    /// Syncs servers.json strictly from the locked official URL. Automatically skips if a
    /// live Overwatch match is currently active unless forceDuringMatch is true.
    /// </summary>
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

        if (LockedRemoteDbUrl.Contains("YOUR-ORG", StringComparison.OrdinalIgnoreCase))
        {
            return new DatabaseSyncResult(
                false,
                "Official GitHub database hub is not published yet. Using bundled local server database.",
                null,
                0,
                "LOCAL_SEED");
        }

        try
        {
            byte[] rawBytes = await SharedHttp.GetByteArrayAsync(LockedRemoteDbUrl, ct).ConfigureAwait(false);
            string rawJson = Encoding.UTF8.GetString(rawBytes);

            ServerDatabase? parsed = JsonSerializer.Deserialize<ServerDatabase>(rawJson, JsonOpts);
            if (parsed == null || parsed.Datacenters.Count < 3)
            {
                return new DatabaseSyncResult(false, "Downloaded server database failed sanity check.", null, 0, "REJECTED");
            }

            ValidateDatabaseSafety(parsed);

            string sigStatus = "UNSIGNED_SEED_MODE";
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

            await File.WriteAllBytesAsync(localDbPath, rawBytes, ct).ConfigureAwait(false);
            settings.LastDbSyncUtc = DateTime.UtcNow;

            return new DatabaseSyncResult(true, "Server database updated.", parsed.DbVersion, parsed.Datacenters.Count, sigStatus);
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
}