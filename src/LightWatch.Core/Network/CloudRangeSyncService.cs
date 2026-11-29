// File: Project-LightWatch-App/src/LightWatch.Core/Network/CloudRangeSyncService.cs
// Purpose: Fetches, parses, and locally caches official Google Cloud (cloud.json) and
//          Amazon AWS (ip-ranges.json) IP prefix feeds, mapping every live IPv4/IPv6
//          prefix directly to its Overwatch datacenter code so spillover IPs like
//          136.110.43.148 (asia-southeast1 -> gsg1) are never missed.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LightWatch.Core.Models;

namespace LightWatch.Core.Network;

public sealed record CloudFeedSyncResult(
    bool Success,
    bool FromCache,
    int TotalCidrsMerged,
    int DatacentersEnriched,
    DateTime SyncedUtc,
    string Summary);

public sealed class CloudRangesCacheDocument
{
    [JsonPropertyName("synced_utc")]
    public DateTime SyncedUtc { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("gcp_sync_token")]
    public string? GcpSyncToken { get; set; }

    [JsonPropertyName("aws_sync_token")]
    public string? AwsSyncToken { get; set; }

    [JsonPropertyName("cidrs_v4_by_dc")]
    public Dictionary<string, List<string>> CidrsV4ByDc { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("cidrs_v6_by_dc")]
    public Dictionary<string, List<string>> CidrsV6ByDc { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class CloudRangeSyncService
{
    public const string GoogleCloudRangesUrl = "https://www.gstatic.com/ipranges/cloud.json";
    public const string AwsIpRangesUrl = "https://ip-ranges.amazonaws.com/ip-ranges.json";

    // Official Google Cloud region -> Overwatch datacenter code mapping
    private static readonly Dictionary<string, string> GcpScopeToDc = new(StringComparer.OrdinalIgnoreCase)
    {
        ["asia-southeast1"]      = "gsg1",  // Singapore
        ["asia-northeast1"]      = "gtk1",  // Tokyo
        ["asia-northeast3"]      = "icn1",  // Seoul (Korea local pool)
        ["asia-east1"]           = "tpe1",  // Taipei / Changhua
        ["australia-southeast1"] = "syd2",  // Sydney
        ["me-central2"]          = "gmec2", // Dammam (Middle East)
        ["europe-west4"]         = "ams1",  // Amsterdam / Netherlands
        ["europe-west9"]         = "cdg1",  // Paris
        ["europe-west3"]         = "gew2",  // Frankfurt
        ["europe-north1"]        = "gen1",  // Hamina (Finland)
        ["us-central1"]          = "ord1",  // Council Bluffs / US Central
        ["us-west2"]             = "lax1",  // Los Angeles
        ["southamerica-east1"]   = "gbr1"   // Sao Paulo
    };

    // Official AWS EC2 region -> Overwatch datacenter code mapping
    private static readonly Dictionary<string, string> AwsRegionToDc = new(StringComparer.OrdinalIgnoreCase)
    {
        ["me-south-1"] = "mes1" // Bahrain
    };

    // Built-in verified spillover baselines (active immediately even before first online sync)
    private static readonly Dictionary<string, string[]> VerifiedBaselineV4 = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gsg1"] = ["136.110.0.0/18", "137.221.112.0/24"]
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(18)
    };

    private sealed class GcpCloudJson
    {
        [JsonPropertyName("syncToken")] public string? SyncToken { get; set; }
        [JsonPropertyName("prefixes")] public List<GcpPrefixEntry>? Prefixes { get; set; }
    }

    private sealed class GcpPrefixEntry
    {
        [JsonPropertyName("ipv4Prefix")] public string? Ipv4Prefix { get; set; }
        [JsonPropertyName("ipv6Prefix")] public string? Ipv6Prefix { get; set; }
        [JsonPropertyName("scope")] public string? Scope { get; set; }
    }

    private sealed class AwsIpRangesJson
    {
        [JsonPropertyName("syncToken")] public string? SyncToken { get; set; }
        [JsonPropertyName("prefixes")] public List<AwsV4PrefixEntry>? Prefixes { get; set; }
        [JsonPropertyName("ipv6_prefixes")] public List<AwsV6PrefixEntry>? Ipv6Prefixes { get; set; }
    }

    private sealed class AwsV4PrefixEntry
    {
        [JsonPropertyName("ip_prefix")] public string? IpPrefix { get; set; }
        [JsonPropertyName("region")] public string? Region { get; set; }
        [JsonPropertyName("service")] public string? Service { get; set; }
    }

    private sealed class AwsV6PrefixEntry
    {
        [JsonPropertyName("ipv6_prefix")] public string? Ipv6Prefix { get; set; }
        [JsonPropertyName("region")] public string? Region { get; set; }
        [JsonPropertyName("service")] public string? Service { get; set; }
    }

    /// <summary>
    /// Applies verified baseline ranges and any cached official cloud ranges synchronously
    /// at startup so WFP has full cloud coverage immediately before async refresh completes.
    /// </summary>
    public int ApplyCachedOrBaselineRanges(ServerDatabase db, string cachePath)
    {
        int added = MergeBaselineSpillovers(db);

        if (File.Exists(cachePath))
        {
            try
            {
                string json = File.ReadAllText(cachePath, Encoding.UTF8);
                CloudRangesCacheDocument? cache = JsonSerializer.Deserialize<CloudRangesCacheDocument>(json, JsonOpts);
                if (cache != null)
                {
                    added += MergeCacheIntoDatabase(db, cache);
                }
            }
            catch { }
        }

        TagRegionalNotes(db);
        return added;
    }

    /// <summary>
    /// Downloads official Google Cloud + AWS IP feeds, saves a local cache, and merges
    /// all mapped IPv4/IPv6 CIDRs directly into the in-memory ServerDatabase.
    /// </summary>
    public async Task<CloudFeedSyncResult> SyncOfficialFeedsAsync(
        ServerDatabase db,
        string cachePath,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        // Reuse fresh cache (< 3 hours old) unless forceRefresh is requested
        if (!forceRefresh && File.Exists(cachePath))
        {
            try
            {
                string existingJson = await File.ReadAllTextAsync(cachePath, Encoding.UTF8, ct).ConfigureAwait(false);
                CloudRangesCacheDocument? existing = JsonSerializer.Deserialize<CloudRangesCacheDocument>(existingJson, JsonOpts);
                if (existing != null && (DateTime.UtcNow - existing.SyncedUtc).TotalHours < 3.0)
                {
                    int merged = MergeBaselineSpillovers(db) + MergeCacheIntoDatabase(db, existing);
                    TagRegionalNotes(db);
                    return new CloudFeedSyncResult(
                        true,
                        true,
                        merged,
                        existing.CidrsV4ByDc.Count,
                        existing.SyncedUtc,
                        $"Loaded fresh cloud IP cache ({merged} new CIDR(s) merged).");
                }
            }
            catch { }
        }

        try
        {
            Task<string> gcpTask = SharedHttp.GetStringAsync(GoogleCloudRangesUrl, ct);
            Task<string> awsTask = SharedHttp.GetStringAsync(AwsIpRangesUrl, ct);
            await Task.WhenAll(gcpTask, awsTask).ConfigureAwait(false);

            CloudRangesCacheDocument parsed = ParseFeeds(gcpTask.Result, awsTask.Result);

            string? dir = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(parsed, JsonOpts), Encoding.UTF8, ct).ConfigureAwait(false);

            int added = MergeBaselineSpillovers(db) + MergeCacheIntoDatabase(db, parsed);
            TagRegionalNotes(db);

            int totalInCache = parsed.CidrsV4ByDc.Values.Sum(l => l.Count) + parsed.CidrsV6ByDc.Values.Sum(l => l.Count);
            return new CloudFeedSyncResult(
                true,
                false,
                totalInCache,
                parsed.CidrsV4ByDc.Count,
                parsed.SyncedUtc,
                $"Synced official GCP + AWS feeds ({totalInCache} prefixes across {parsed.CidrsV4ByDc.Count} datacenters; {added} newly added).");
        }
        catch (Exception ex)
        {
            int fallback = ApplyCachedOrBaselineRanges(db, cachePath);
            return new CloudFeedSyncResult(
                false,
                true,
                fallback,
                0,
                DateTime.UtcNow,
                $"Cloud feed sync skipped (using local cache/baseline): {ex.Message}");
        }
    }

    /// <summary>
    /// Pure parser for Google cloud.json + AWS ip-ranges.json (unit-tested directly).
    /// </summary>
    public static CloudRangesCacheDocument ParseFeeds(string? gcpJson, string? awsJson)
    {
        var v4Sets = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var v6Sets = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        string? gcpToken = null;
        string? awsToken = null;

        if (!string.IsNullOrWhiteSpace(gcpJson))
        {
            GcpCloudJson? gcp = JsonSerializer.Deserialize<GcpCloudJson>(gcpJson, JsonOpts);
            gcpToken = gcp?.SyncToken;
            if (gcp?.Prefixes != null)
            {
                foreach (GcpPrefixEntry p in gcp.Prefixes)
                {
                    if (string.IsNullOrWhiteSpace(p.Scope) || !GcpScopeToDc.TryGetValue(p.Scope, out string? dcCode))
                        continue;

                    if (IsSafeCidr(p.Ipv4Prefix))
                        AddToSet(v4Sets, dcCode, p.Ipv4Prefix!.Trim());
                    if (IsSafeCidr(p.Ipv6Prefix))
                        AddToSet(v6Sets, dcCode, p.Ipv6Prefix!.Trim());
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(awsJson))
        {
            AwsIpRangesJson? aws = JsonSerializer.Deserialize<AwsIpRangesJson>(awsJson, JsonOpts);
            awsToken = aws?.SyncToken;
            if (aws?.Prefixes != null)
            {
                foreach (AwsV4PrefixEntry p in aws.Prefixes)
                {
                    if (!string.Equals(p.Service, "EC2", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrWhiteSpace(p.Region) || !AwsRegionToDc.TryGetValue(p.Region, out string? dcCode))
                        continue;

                    if (IsSafeCidr(p.IpPrefix))
                        AddToSet(v4Sets, dcCode, p.IpPrefix!.Trim());
                }
            }

            if (aws?.Ipv6Prefixes != null)
            {
                foreach (AwsV6PrefixEntry p in aws.Ipv6Prefixes)
                {
                    if (!string.Equals(p.Service, "EC2", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrWhiteSpace(p.Region) || !AwsRegionToDc.TryGetValue(p.Region, out string? dcCode))
                        continue;

                    if (IsSafeCidr(p.Ipv6Prefix))
                        AddToSet(v6Sets, dcCode, p.Ipv6Prefix!.Trim());
                }
            }
        }

        return new CloudRangesCacheDocument
        {
            SyncedUtc = DateTime.UtcNow,
            GcpSyncToken = gcpToken,
            AwsSyncToken = awsToken,
            CidrsV4ByDc = v4Sets.ToDictionary(kv => kv.Key, kv => kv.Value.OrderBy(x => x, StringComparer.Ordinal).ToList(), StringComparer.OrdinalIgnoreCase),
            CidrsV6ByDc = v6Sets.ToDictionary(kv => kv.Key, kv => kv.Value.OrderBy(x => x, StringComparer.Ordinal).ToList(), StringComparer.OrdinalIgnoreCase)
        };
    }

    public static int MergeCacheIntoDatabase(ServerDatabase db, CloudRangesCacheDocument cache)
    {
        int addedCount = 0;
        var dcMap = db.Datacenters.ToDictionary(d => d.Code, StringComparer.OrdinalIgnoreCase);

        foreach (var kv in cache.CidrsV4ByDc)
        {
            if (!dcMap.TryGetValue(kv.Key, out DatacenterEntry? dc)) continue;
            var existing = new HashSet<string>(dc.CidrsV4, StringComparer.OrdinalIgnoreCase);
            foreach (string cidr in kv.Value)
            {
                if (IsSafeCidr(cidr) && existing.Add(cidr))
                {
                    dc.CidrsV4.Add(cidr);
                    addedCount++;
                }
            }
        }

        foreach (var kv in cache.CidrsV6ByDc)
        {
            if (!dcMap.TryGetValue(kv.Key, out DatacenterEntry? dc)) continue;
            var existing = new HashSet<string>(dc.CidrsV6, StringComparer.OrdinalIgnoreCase);
            foreach (string cidr in kv.Value)
            {
                if (IsSafeCidr(cidr) && existing.Add(cidr))
                {
                    dc.CidrsV6.Add(cidr);
                    addedCount++;
                }
            }
        }

        return addedCount;
    }

    public static int MergeBaselineSpillovers(ServerDatabase db)
    {
        int added = 0;
        var dcMap = db.Datacenters.ToDictionary(d => d.Code, StringComparer.OrdinalIgnoreCase);

        foreach (var kv in VerifiedBaselineV4)
        {
            if (!dcMap.TryGetValue(kv.Key, out DatacenterEntry? dc)) continue;
            var existing = new HashSet<string>(dc.CidrsV4, StringComparer.OrdinalIgnoreCase);
            foreach (string cidr in kv.Value)
            {
                if (existing.Add(cidr))
                {
                    dc.CidrsV4.Add(cidr);
                    added++;
                }
            }
        }

        return added;
    }

    private static void TagRegionalNotes(ServerDatabase db)
    {
        DatacenterEntry? icn = db.Datacenters.FirstOrDefault(d => d.Code.Equals("icn1", StringComparison.OrdinalIgnoreCase));
        if (icn != null && !icn.Notes.Contains("Korea Local Pool", StringComparison.OrdinalIgnoreCase))
        {
            icn.Notes = string.IsNullOrWhiteSpace(icn.Notes)
                ? "Korea Local Pool (restricted from global routing)"
                : $"{icn.Notes} | Korea Local Pool";
        }
    }

    private static void AddToSet(Dictionary<string, HashSet<string>> dict, string key, string value)
    {
        if (!dict.TryGetValue(key, out HashSet<string>? set))
        {
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            dict[key] = set;
        }
        set.Add(value);
    }

    private static bool IsSafeCidr(string? cidr)
    {
        if (string.IsNullOrWhiteSpace(cidr)) return false;
        string trimmed = cidr.Trim();
        return trimmed.Contains('/') && !trimmed.EndsWith("/0", StringComparison.Ordinal);
    }
}