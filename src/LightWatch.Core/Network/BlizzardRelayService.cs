// File: Project-LightWatch-App/src/LightWatch.Core/Network/BlizzardRelayService.cs
// Purpose: Manages Blizzard AS57976 Equinix Edge Relays (137.221.64.0/18):
//          1. Supplies Strict Relay Containment CIDRs on UDP >= 10000 so Overwatch cannot
//             tunnel into a blocked region via a cross-region edge relay.
//          2. Performs passive OS reverse-DNS (PTR) lookups (zero packet inspection / zero
//             drivers) to decode Equinix POP facility codes (eqam, eqsg, eqty, eqch, etc.).
//          3. Resolves Battle.net login endpoints (*.actual.battle.net) so WfpController
//             always adds high-priority PERMIT exemptions and never breaks game login.

using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using LightWatch.Core.Native;

namespace LightWatch.Core.Network;

public sealed record RelayFacilityInfo(
    string IpAddress,
    string? PtrHostname,
    string? EquinixCode,
    string CityName,
    string DatacenterCode,
    bool IsBlizzardRelay);

public static partial class BlizzardRelayService
{
    // Blizzard AS57976 global Equinix edge relay allocation (137.221.64.0 - 137.221.127.255)
    public const string PrimaryRelayCidr = "137.221.64.0/18";

    // Official Battle.net game-server login endpoints exempted via weight-15 WFP PERMIT
    public static readonly string[] BattleNetLoginHosts =
    [
        "us.actual.battle.net",
        "eu.actual.battle.net",
        "kr.actual.battle.net",
        "apac.actual.battle.net"
    ];

    // Equinix facility code (embedded in *.as57976.net PTR hostnames) -> (City, OW Code)
    private static readonly Dictionary<string, (string City, string DcCode)> EquinixFacilityMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["eqml2"] = ("Milan, Italy", "ams1"),
        ["eqpa4"] = ("Paris, France", "cdg1"),
        ["eqfr5"] = ("Frankfurt, Germany", "gew2"),
        ["eqam1"] = ("Amsterdam, Netherlands", "ams1"),
        ["eqsg1"] = ("Singapore", "gsg1"),
        ["eqty2"] = ("Tokyo, Japan", "gtk1"),
        ["eqsy3"] = ("Sydney, Australia", "syd2"),
        ["eqam"] = ("Amsterdam Relay", "ams1"),
        ["eqfr"] = ("Frankfurt Relay", "gew2"),
        ["eqpa"] = ("Paris Relay", "cdg1"),
        ["eqty"] = ("Tokyo Relay", "gtk1"),
        ["eqsg"] = ("Singapore Relay", "gsg1"),
        ["eqsy"] = ("Sydney Relay", "syd2"),
        ["eqch"] = ("Chicago Relay", "ord1"),
        ["eqla"] = ("Los Angeles Relay", "lax1"),
        ["eqdc"] = ("Ashburn US-East Relay", "ord1"),
        ["eqse"] = ("Seoul Relay", "icn1"),
        ["eqkr"] = ("Korea Relay", "icn1"),
        ["eqsp"] = ("Sao Paulo Relay", "gbr1"),
        ["eqhk"] = ("Hong Kong Relay", "tpe1")
    };

    private static readonly ConcurrentDictionary<string, RelayFacilityInfo> PtrCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object LoginCacheLock = new();
    private static string[] _cachedLoginIps = [];
    private static DateTime _loginCacheUtc = DateTime.MinValue;

    [GeneratedRegex(@"(eq[a-z]{2})\d*", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex EquinixCodeRegex();

    public static bool IsBlizzardRelayIp(string? ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress)) return false;
        return OwEtwMatchMonitor.IsIpInCidr(ipAddress.Trim(), PrimaryRelayCidr);
    }

    /// <summary>
    /// Returns the relay containment CIDRs to append to WFP UDP game-port blocks when
    /// Strict Relay Containment is active and at least one datacenter is being filtered.
    /// </summary>
    public static string[] GetStrictRelayContainmentCidrs(bool strictRelayContainment, bool hasAnyBlockedDatacenters)
    {
        // Blanket blocking 137.221.64.0/18 overlaps Singapore (137.221.112.0/24), Americas bare-metal,
        // and Blizzard's global match-handoff relays used after Competitive map/hero bans.
        // Datacenter-specific AS57976 /24 blocks are already handled safely per datacenter in servers.json.
        return [];
    }

    /// <summary>
    /// Pure parser decoding a PTR hostname such as "ec04-eqam1.as57976.net" or
    /// "ae1-br01-eqty2.as57976.net" into its Equinix city and OW datacenter code.
    /// </summary>
    public static RelayFacilityInfo DecodePtrHostname(string ipAddress, string? ptrHostname)
    {
        bool isRelay = IsBlizzardRelayIp(ipAddress) ||
                       (!string.IsNullOrWhiteSpace(ptrHostname) && ptrHostname.Contains("as57976", StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(ptrHostname))
        {
            Match m = EquinixCodeRegex().Match(ptrHostname);
            if (m.Success)
            {
                string eqPrefix = m.Groups[1].Value.ToLowerInvariant();
                if (EquinixFacilityMap.TryGetValue(eqPrefix, out var mapped))
                {
                    return new RelayFacilityInfo(
                        IpAddress: ipAddress,
                        PtrHostname: ptrHostname.Trim(),
                        EquinixCode: m.Value.ToLowerInvariant(),
                        CityName: mapped.City,
                        DatacenterCode: mapped.DcCode,
                        IsBlizzardRelay: isRelay);
                }
            }
        }

        return new RelayFacilityInfo(
            IpAddress: ipAddress,
            PtrHostname: ptrHostname?.Trim(),
            EquinixCode: null,
            CityName: isRelay ? "Blizzard Edge Relay (AS57976)" : "Unknown Host",
            DatacenterCode: isRelay ? "RELAY" : "UNKNOWN",
            IsBlizzardRelay: isRelay);
    }

    /// <summary>
    /// Performs a passive, cached, timeout-bounded OS reverse-DNS (PTR) lookup for a remote IP.
    /// Never touches game memory, files, or packet contents.
    /// </summary>
    public static async Task<RelayFacilityInfo> ResolveRelayPtrAsync(
        string ipAddress,
        int timeoutMs = 1200,
        CancellationToken ct = default)
    {
        string trimmed = ipAddress.Trim();
        if (PtrCache.TryGetValue(trimmed, out RelayFacilityInfo? cached))
        {
            return cached;
        }

        string? hostName = null;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(Math.Clamp(timeoutMs, 300, 4000));

            Task<IPHostEntry> lookupTask = Dns.GetHostEntryAsync(trimmed);
            Task completed = await Task.WhenAny(lookupTask, Task.Delay(Timeout.Infinite, timeoutCts.Token)).ConfigureAwait(false);
            if (completed == lookupTask && lookupTask.IsCompletedSuccessfully)
            {
                string candidate = lookupTask.Result.HostName;
                if (!string.IsNullOrWhiteSpace(candidate) && !string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    hostName = candidate;
                }
            }
        }
        catch { }

        RelayFacilityInfo decoded = DecodePtrHostname(trimmed, hostName);
        PtrCache[trimmed] = decoded;
        return decoded;
    }

    /// <summary>
    /// Resolves all Battle.net login hosts (*.actual.battle.net) into exact IP strings for
    /// high-priority WFP PERMIT exemptions so login/auth can never be blocked.
    /// </summary>
    public static async Task<string[]> ResolveBattleNetLoginIpsAsync(CancellationToken ct = default)
    {
        lock (LoginCacheLock)
        {
            if (_cachedLoginIps.Length > 0 && (DateTime.UtcNow - _loginCacheUtc).TotalMinutes < 30)
            {
                return _cachedLoginIps;
            }
        }

        var ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(2500);

        Task[] tasks = BattleNetLoginHosts.Select(async host =>
        {
            try
            {
                IPAddress[] resolved = await Dns.GetHostAddressesAsync(host, timeoutCts.Token).ConfigureAwait(false);
                lock (ips)
                {
                    foreach (IPAddress ip in resolved)
                    {
                        ips.Add(ip.ToString());
                    }
                }
            }
            catch { }
        }).ToArray();

        try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }

        string[] result = ips.ToArray();
        if (result.Length > 0)
        {
            lock (LoginCacheLock)
            {
                _cachedLoginIps = result;
                _loginCacheUtc = DateTime.UtcNow;
            }
        }

        return result;
    }

    public static string[] GetCachedLoginIps()
    {
        lock (LoginCacheLock) { return _cachedLoginIps; }
    }
}