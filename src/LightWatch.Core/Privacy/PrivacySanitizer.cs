// File: Project-LightWatch-App/src/LightWatch.Core/Privacy/PrivacySanitizer.cs
// Purpose: Hardcoded, non-bypassable privacy redaction gate for Project LightWatch.
//          Enforces a constant minimum cut of traceroute hops 1-4, drops all RFC1918/CGNAT/
//          Link-Local/Loopback and user public IPs, converts post-hop-4 transit routers strictly
//          to ASN numbers via native Windows dnsapi.dll (Team Cymru DNS), builds telemetry
//          via an explicit allowlist, and executes a final PII leak audit before export.

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LightWatch.Core.Models;

namespace LightWatch.Core.Privacy;

public sealed record PrivacyAuditResult(bool Passed, IReadOnlyList<string> Violations);

public sealed class SanitizedAsnHop
{
    [JsonPropertyName("hop_number")] public int HopNumber { get; init; }
    [JsonPropertyName("asn")] public string Asn { get; init; } = "AS_UNKNOWN";
    [JsonPropertyName("rtt_ms")] public long RttMs { get; init; }
}

public sealed class SanitizedTraceroute
{
    [JsonPropertyName("target_key")] public string TargetKey { get; init; } = string.Empty;
    [JsonPropertyName("initial_hops_cut")] public int InitialHopsCut { get; init; }
    [JsonPropertyName("sanitized_asn_hops")] public List<SanitizedAsnHop> SanitizedAsnHops { get; init; } = new();
}

public sealed class SanitizedMatchRecord
{
    [JsonPropertyName("game_mode")] public string GameMode { get; init; } = string.Empty;
    [JsonPropertyName("detected_datacenter")] public string DetectedDatacenter { get; init; } = string.Empty;
    [JsonPropertyName("remote_server_ip")] public string RemoteServerIp { get; init; } = string.Empty;
    [JsonPropertyName("matched_cidr")] public string? MatchedCidr { get; init; }
    [JsonPropertyName("is_unmapped_ip")] public bool IsUnmappedIp { get; init; }
    [JsonPropertyName("blocked_leak_detected")] public bool BlockedLeakDetected { get; init; }
    [JsonPropertyName("active_blocked_codes")] public List<string> ActiveBlockedCodes { get; init; } = new();
    [JsonPropertyName("user_feedback")] public string? UserFeedback { get; init; }
    [JsonPropertyName("user_confirmed_server")] public string? UserConfirmedServer { get; init; }
    [JsonPropertyName("approx_duration_minutes")] public int ApproxDurationMinutes { get; init; }
}

public sealed class PrivacyGuaranteesMetadata
{
    [JsonPropertyName("initial_hops_stripped")] public int InitialHopsStripped { get; init; }
    [JsonPropertyName("asn_only_routing")] public bool AsnOnlyRouting { get; init; } = true;
    [JsonPropertyName("no_pii_allowlist_used")] public bool NoPiiAllowlistUsed { get; init; } = true;
}

public sealed class SanitizedTelemetryBundle
{
    [JsonPropertyName("schema_version")] public string SchemaVersion { get; init; } = "2.0.0";
    [JsonPropertyName("client_build")] public string ClientBuild { get; init; } = "LightWatch-Phase2-WinUI3";
    [JsonPropertyName("db_version")] public string DbVersion { get; init; } = string.Empty;
    [JsonPropertyName("submitted_utc_hour")] public string SubmittedUtcHour { get; init; } = string.Empty;
    [JsonPropertyName("estimated_region_group")] public string EstimatedRegionGroup { get; init; } = string.Empty;
    [JsonPropertyName("privacy_guarantees")] public PrivacyGuaranteesMetadata PrivacyGuarantees { get; init; } = new();
    [JsonPropertyName("matches")] public List<SanitizedMatchRecord> Matches { get; init; } = new();
    [JsonPropertyName("sanitized_asn_paths")] public List<SanitizedTraceroute> SanitizedAsnPaths { get; init; } = new();
}

public static partial class PrivacySanitizer
{
    // Hardcoded immutable floor: cannot be lowered even by tampering with app_settings.json
    public const int HardcodedMinStripHops = 4;

    private const ushort DNS_TYPE_TEXT = 0x0010;
    private const uint DNS_QUERY_STANDARD = 0x00000000;
    private const int DnsFreeRecordList = 1;

    // Native Windows x64 DNS_RECORD layout for TXT records
    [StructLayout(LayoutKind.Sequential)]
    private struct DNS_RECORD_TXT_X64
    {
        public IntPtr pNext;
        public IntPtr pName;
        public ushort wType;
        public ushort wDataLength;
        public uint Flags;
        public uint dwTtl;
        public uint dwReserved;
        public uint dwStringCount;
        public IntPtr pFirstString;
    }

    [DllImport("dnsapi.dll", EntryPoint = "DnsQuery_W", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DnsQueryW(
        string pszName,
        ushort wType,
        uint options,
        IntPtr pExtra,
        out IntPtr ppQueryResults,
        IntPtr pReserved);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern void DnsRecordListFree(IntPtr pRecordList, int freeType);

    [GeneratedRegex(@"\b(10\.\d{1,3}\.\d{1,3}\.\d{1,3}|127\.\d{1,3}\.\d{1,3}\.\d{1,3}|169\.254\.\d{1,3}\.\d{1,3}|192\.168\.\d{1,3}\.\d{1,3}|172\.(1[6-9]|2\d|3[0-1])\.\d{1,3}\.\d{1,3}|100\.(6[4-9]|[7-9]\d|1[01]\d|12[0-7])\.\d{1,3}\.\d{1,3})\b", RegexOptions.Compiled)]
    private static partial Regex PrivateIpRegex();

    [GeneratedRegex(@"^\d+", RegexOptions.Compiled)]
    private static partial Regex LeadingDigitsRegex();

    /// <summary>
    /// Returns true if an IP belongs to RFC1918 LAN, CGNAT (100.64/10), Loopback,
    /// Link-Local/APIPA, Multicast, Reserved, or IPv6 ULA ranges.
    /// </summary>
    public static bool IsSensitiveIp(string? ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress) || ipAddress == "*") return true;
        if (!IPAddress.TryParse(ipAddress.Trim(), out IPAddress? parsed)) return true;

        if (parsed.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = parsed.GetAddressBytes();
            if (b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;
            if (b[0] == 192 && b[1] == 0 && b[2] == 2) return true;
            return false;
        }

        if (parsed.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(parsed) || parsed.IsIPv6LinkLocal ||
                parsed.IsIPv6Multicast || parsed.IsIPv6SiteLocal) return true;

            byte[] b = parsed.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true; // fc00::/7 ULA
            return false;
        }

        return true;
    }

    public static HashSet<string> GetLocalInterfaceIps()
    {
        var ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                IPInterfaceProperties props = nic.GetIPProperties();
                foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
                {
                    ips.Add(uni.Address.ToString().Split('%')[0]);
                }
                foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
                {
                    ips.Add(gw.Address.ToString().Split('%')[0]);
                }
            }
        }
        catch { }
        return ips;
    }

    /// <summary>
    /// Resolves a public post-hop-4 transit IP to an anonymous ASN (e.g. "AS15169")
    /// using native Windows DnsQuery_W against Team Cymru's stateless TXT zone.
    /// Never called for hops 1-4 or any private/CGNAT IP.
    /// </summary>
    public static string ResolvePublicIpv4ToAsn(string publicIpv4)
    {
        if (IsSensitiveIp(publicIpv4)) return "REDACTED";
        if (!IPAddress.TryParse(publicIpv4.Trim(), out IPAddress? parsed) ||
            parsed.AddressFamily != AddressFamily.InterNetwork)
        {
            return "AS_UNKNOWN";
        }

        byte[] b = parsed.GetAddressBytes();
        string queryName = $"{b[3]}.{b[2]}.{b[1]}.{b[0]}.origin.asn.cymru.com";

        IntPtr resultsPtr = IntPtr.Zero;
        try
        {
            int status = DnsQueryW(queryName, DNS_TYPE_TEXT, DNS_QUERY_STANDARD, IntPtr.Zero, out resultsPtr, IntPtr.Zero);
            if (status != 0 || resultsPtr == IntPtr.Zero) return "AS_UNKNOWN";

            IntPtr current = resultsPtr;
            while (current != IntPtr.Zero)
            {
                DNS_RECORD_TXT_X64 rec = Marshal.PtrToStructure<DNS_RECORD_TXT_X64>(current);
                if (rec.wType == DNS_TYPE_TEXT && rec.dwStringCount > 0 && rec.pFirstString != IntPtr.Zero)
                {
                    string? txt = Marshal.PtrToStringUni(rec.pFirstString);
                    if (!string.IsNullOrWhiteSpace(txt))
                    {
                        string firstField = txt.Split('|')[0].Trim();
                        Match m = LeadingDigitsRegex().Match(firstField);
                        if (m.Success) return "AS" + m.Value;
                    }
                }
                current = rec.pNext;
            }
        }
        catch { }
        finally
        {
            if (resultsPtr != IntPtr.Zero) DnsRecordListFree(resultsPtr, DnsFreeRecordList);
        }

        return "AS_UNKNOWN";
    }

    public static SanitizedTraceroute SanitizeTraceroute(
        RawTracerouteRecord raw,
        int configuredStripHops = 4,
        string? userPublicIpToStrip = null,
        bool enableDnsAsnLookup = true)
    {
        int stripCount = Math.Max(HardcodedMinStripHops, configuredStripHops);
        var cleanHops = new List<SanitizedAsnHop>();
        var asnCache = new Dictionary<string, string>(StringComparer.Ordinal);
        string trimmedPub = userPublicIpToStrip?.Trim() ?? string.Empty;

        foreach (TraceHop hop in raw.Hops)
        {
            // Hardcoded Rule 1: Unconditionally drop LAN & ISP access hops 1..4
            if (hop.HopNumber <= stripCount) continue;

            string ip = hop.HopIp?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(ip) || ip == "*") continue;

            // Hardcoded Rule 2: Drop any private, CGNAT, or user-public IP
            if (IsSensitiveIp(ip)) continue;
            if (trimmedPub.Length > 0 && string.Equals(ip, trimmedPub, StringComparison.OrdinalIgnoreCase)) continue;

            // Hardcoded Rule 3: Replace IP with ASN only (never export raw transit router IPs)
            if (!asnCache.TryGetValue(ip, out string? asn))
            {
                asn = enableDnsAsnLookup ? ResolvePublicIpv4ToAsn(ip) : "AS_OFFLINE";
                asnCache[ip] = asn;
            }

            cleanHops.Add(new SanitizedAsnHop
            {
                HopNumber = hop.HopNumber,
                Asn = asn,
                RttMs = hop.RttMs
            });
        }

        return new SanitizedTraceroute
        {
            TargetKey = raw.TargetKey,
            InitialHopsCut = stripCount,
            SanitizedAsnHops = cleanHops
        };
    }

    /// <summary>
    /// Strict allowlist serializer constructing a zero-PII telemetry bundle.
    /// Rounds submission timestamp to the UTC hour and match durations to whole minutes.
    /// </summary>
    public static SanitizedTelemetryBundle BuildSanitizedBundle(
        string dbVersion,
        string estimatedRegionGroup,
        IEnumerable<MatchRecord>? matchHistory,
        IReadOnlyDictionary<string, RawTracerouteRecord>? rawTraceCache,
        int configuredStripHops = 4,
        string? userPublicIpToStrip = null,
        bool enableDnsAsnLookup = true)
    {
        int enforcedStrip = Math.Max(HardcodedMinStripHops, configuredStripHops);
        var cleanMatches = new List<SanitizedMatchRecord>();

        if (matchHistory != null)
        {
            foreach (MatchRecord m in matchHistory)
            {
                if (IsSensitiveIp(m.RemoteIp)) continue;
                int approxMin = Math.Max(1, (int)Math.Round(m.DurationSeconds / 60.0));

                cleanMatches.Add(new SanitizedMatchRecord
                {
                    GameMode = m.GameModeTag,
                    DetectedDatacenter = m.DetectedDatacenter,
                    RemoteServerIp = m.RemoteIp,
                    MatchedCidr = m.MatchedCidr,
                    IsUnmappedIp = m.IsUnmappedIp,
                    BlockedLeakDetected = m.BlockedDatacenterLeak,
                    ActiveBlockedCodes = m.ActiveBlockedDatacenters.ToList(),
                    UserFeedback = m.UserFeedback,
                    UserConfirmedServer = m.UserConfirmedServerCode,
                    ApproxDurationMinutes = approxMin
                });
            }
        }

        var cleanTraces = new List<SanitizedTraceroute>();
        if (rawTraceCache != null)
        {
            foreach (RawTracerouteRecord raw in rawTraceCache.Values)
            {
                cleanTraces.Add(SanitizeTraceroute(raw, enforcedStrip, userPublicIpToStrip, enableDnsAsnLookup));
            }
        }

        return new SanitizedTelemetryBundle
        {
            DbVersion = dbVersion,
            SubmittedUtcHour = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:00:00Z"),
            EstimatedRegionGroup = estimatedRegionGroup,
            PrivacyGuarantees = new PrivacyGuaranteesMetadata { InitialHopsStripped = enforcedStrip },
            Matches = cleanMatches,
            SanitizedAsnPaths = cleanTraces
        };
    }

    /// <summary>
    /// Independent final audit run on the serialized JSON string before saving or uploading.
    /// Hard-aborts export if local username, machine name, NIC/gateway IP, user public IP,
    /// or any RFC1918/CGNAT IP pattern appears anywhere in the JSON.
    /// </summary>
    public static PrivacyAuditResult AuditSerializedJson(string serializedJson, string? userPublicIpToStrip = null)
    {
        var violations = new List<string>();

        if (!string.IsNullOrWhiteSpace(Environment.UserName) && Environment.UserName.Length >= 3)
        {
            if (Regex.IsMatch(serializedJson, $@"\b{Regex.Escape(Environment.UserName)}\b", RegexOptions.IgnoreCase))
            {
                violations.Add("Detected local Windows username in telemetry payload.");
            }
        }

        if (!string.IsNullOrWhiteSpace(Environment.MachineName) && Environment.MachineName.Length >= 3)
        {
            if (Regex.IsMatch(serializedJson, $@"\b{Regex.Escape(Environment.MachineName)}\b", RegexOptions.IgnoreCase))
            {
                violations.Add("Detected local Windows machine name in telemetry payload.");
            }
        }

        foreach (string localIp in GetLocalInterfaceIps())
        {
            if (localIp.Length >= 7 && serializedJson.Contains(localIp, StringComparison.OrdinalIgnoreCase))
            {
                violations.Add($"Detected local interface/gateway IP ({localIp}) in telemetry payload.");
            }
        }

        if (!string.IsNullOrWhiteSpace(userPublicIpToStrip) &&
            serializedJson.Contains(userPublicIpToStrip.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            violations.Add("Detected user public IP in telemetry payload.");
        }

        Match privMatch = PrivateIpRegex().Match(serializedJson);
        if (privMatch.Success)
        {
            violations.Add($"Detected private/CGNAT IP pattern ({privMatch.Value}) in telemetry payload.");
        }

        return new PrivacyAuditResult(violations.Count == 0, violations);
    }
}