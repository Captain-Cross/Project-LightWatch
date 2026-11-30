// File: Project-LightWatch-App/src/LightWatch.Core/Network/ProberEngine.cs
// Purpose: Progressive location-aware TCP/SYN-ACK latency, jitter, and packet-loss prober
//          that estimates the user's region offline (zero IP geolocation servers), probes the
//          closest servers first in waves, streams live per-server results via callback, and
//          collects local-only structured TTL traceroutes.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using LightWatch.Core.Models;
using LightWatch.Core.Native;

namespace LightWatch.Core.Network;

public sealed record LatencySweepReport(
    DateTime TimestampUtc,
    string EstimatedRegion,
    IReadOnlyList<ProbeResult> LikelyLockOnServers,
    IReadOnlyList<ProbeResult> Results);

public sealed class ProberEngine
{
    private readonly Dictionary<string, RawTracerouteRecord> _localTraceCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _cacheLock = new();

    public IReadOnlyDictionary<string, RawTracerouteRecord> GetLocalTracerouteCacheSnapshot()
    {
        lock (_cacheLock)
        {
            return new Dictionary<string, RawTracerouteRecord>(_localTraceCache, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Orders datacenters into progressive waves starting with the closest region inferred
    /// strictly offline from Windows Regional Settings + local UTC offset.
    /// </summary>
    public static List<List<DatacenterEntry>> BuildProgressiveWaves(ServerDatabase serverDb)
    {
        List<DatacenterEntry> eligible = serverDb.Datacenters
            .Where(d => d.ProbeEndpoint != null && !string.IsNullOrWhiteSpace(d.ProbeEndpoint.Host))
            .ToList();

        string country = string.Empty;
        try { country = RegionInfo.CurrentRegion.TwoLetterISORegionName.ToUpperInvariant(); } catch { }
        double utcHours = TimeZoneInfo.Local.BaseUtcOffset.TotalHours;

        string[][] waveOrder = SelectWaveOrder(country, utcHours);

        var byCode = eligible.ToDictionary(d => d.Code, StringComparer.OrdinalIgnoreCase);
        var assigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var waves = new List<List<DatacenterEntry>>();

        foreach (string[] waveCodes in waveOrder)
        {
            var wave = new List<DatacenterEntry>();
            foreach (string code in waveCodes)
            {
                if (byCode.TryGetValue(code, out DatacenterEntry? dc) && assigned.Add(dc.Code))
                {
                    wave.Add(dc);
                }
            }
            if (wave.Count > 0) waves.Add(wave);
        }

        // Append any future/unlisted datacenters to the final wave so nothing is ever skipped
        List<DatacenterEntry> leftovers = eligible.Where(d => !assigned.Contains(d.Code)).ToList();
        if (leftovers.Count > 0) waves.Add(leftovers);

        return waves;
    }

    private static string[][] SelectWaveOrder(string country, double utcHours)
    {
        // South Asia (India, Pakistan, Bangladesh, Sri Lanka, Nepal)
        if (country is "IN" or "PK" or "BD" or "LK" or "NP" || (utcHours >= 5.0 && utcHours <= 6.5))
        {
            return
            [
                ["gsg1", "gmec2", "mes1"],
                ["tpe1", "icn1", "gtk1"],
                ["syd2", "gew2", "ams1", "cdg1", "gen1"],
                ["ord1", "lax1", "gbr1"]
            ];
        }

        // Southeast Asia
        if (country is "SG" or "MY" or "TH" or "ID" or "VN" or "PH")
        {
            return
            [
                ["gsg1", "tpe1"],
                ["gtk1", "icn1", "syd2"],
                ["gmec2", "mes1", "gew2", "ams1", "cdg1", "gen1"],
                ["lax1", "ord1", "gbr1"]
            ];
        }

        // East Asia
        if (country is "JP" or "KR" or "TW" or "HK" or "CN" || (utcHours >= 7.0 && utcHours <= 9.5))
        {
            return
            [
                ["gtk1", "icn1", "tpe1"],
                ["gsg1", "syd2"],
                ["lax1", "gmec2", "mes1", "gen1", "gew2", "ams1", "cdg1"],
                ["ord1", "gbr1"]
            ];
        }

        // Oceania
        if (country is "AU" or "NZ" || utcHours >= 10.0)
        {
            return
            [
                ["syd2", "gsg1"],
                ["gtk1", "tpe1", "icn1"],
                ["lax1", "ord1", "gmec2", "mes1"],
                ["ams1", "gew2", "cdg1", "gen1", "gbr1"]
            ];
        }

        // Middle East
        if (country is "AE" or "SA" or "BH" or "QA" or "KW" or "OM" or "EG" or "IL" or "JO" || (utcHours >= 3.0 && utcHours < 5.0))
        {
            return
            [
                ["gmec2", "mes1"],
                ["gew2", "ams1", "cdg1", "gsg1"],
                ["gen1", "tpe1", "gtk1", "icn1"],
                ["syd2", "ord1", "lax1", "gbr1"]
            ];
        }

        // Europe
        if (utcHours >= -1.0 && utcHours < 3.0)
        {
            return
            [
                ["ams1", "gew2", "cdg1", "gen1"],
                ["gmec2", "mes1", "ord1"],
                ["lax1", "gbr1", "gsg1"],
                ["tpe1", "gtk1", "icn1", "syd2"]
            ];
        }

        // South America
        if (country is "BR" or "AR" or "CL" or "CO" or "PE" or "UY")
        {
            return
            [
                ["gbr1", "ord1"],
                ["lax1", "cdg1", "ams1", "gew2"],
                ["gen1", "gmec2", "mes1"],
                ["gsg1", "gtk1", "tpe1", "icn1", "syd2"]
            ];
        }

        // North America / Default
        return
        [
            ["ord1", "lax1"],
            ["gbr1", "ams1", "cdg1", "gew2"],
            ["gen1", "gtk1", "icn1", "syd2"],
            ["tpe1", "gsg1", "gmec2", "mes1"]
        ];
    }

    public async Task<LatencySweepReport> RunLatencySweepAsync(
        ServerDatabase serverDb,
        int samplesPerDatacenter = 20,
        int timeoutMs = 1500,
        int maxParallel = 8,
        bool liftEcoQoSDuringSweep = true,
        CancellationToken cancellationToken = default,
        Action<ProbeResult>? onServerProbed = null)
    {
        samplesPerDatacenter = Math.Clamp(samplesPerDatacenter, 1, 50);
        timeoutMs = Math.Clamp(timeoutMs, 250, 5000);
        maxParallel = Math.Clamp(maxParallel, 1, 16);

        if (liftEcoQoSDuringSweep)
        {
            SystemInterop.ToggleEcoQoS(false);
        }

        try
        {
            List<List<DatacenterEntry>> waves = BuildProgressiveWaves(serverDb);
            var allResults = new List<ProbeResult>();
            object resultsLock = new();

            using var throttler = new SemaphoreSlim(maxParallel, maxParallel);

            foreach (List<DatacenterEntry> wave in waves)
            {
                cancellationToken.ThrowIfCancellationRequested();

                Task[] waveTasks = wave.Select(dc => Task.Run(async () =>
                {
                    await throttler.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        ProbeResult res = await ProbeSingleDatacenterAsync(dc, samplesPerDatacenter, timeoutMs, cancellationToken)
                            .ConfigureAwait(false);
                        lock (resultsLock) { allResults.Add(res); }
                        onServerProbed?.Invoke(res);
                    }
                    finally
                    {
                        throttler.Release();
                    }
                }, cancellationToken)).ToArray();

                await Task.WhenAll(waveTasks).ConfigureAwait(false);
            }

            List<ProbeResult> sorted = allResults
                .OrderBy(r => r.Reachable ? 0 : 1)
                .ThenBy(r => r.AvgMs)
                .ThenBy(r => r.LossPercent)
                .ThenBy(r => r.JitterMs)
                .ToList();

            List<ProbeResult> reachable = sorted.Where(r => r.Reachable).ToList();
            string estimatedRegion = "Unknown";
            List<ProbeResult> likelyLockOn = new();

            if (reachable.Count > 0)
            {
                ProbeResult best = reachable[0];
                estimatedRegion = best.RegionGroup;
                double lockThresholdMs = best.AvgMs + 25.0;
                likelyLockOn = reachable.Where(r => r.AvgMs <= lockThresholdMs).Take(3).ToList();
            }

            return new LatencySweepReport(
                TimestampUtc: DateTime.UtcNow,
                EstimatedRegion: estimatedRegion,
                LikelyLockOnServers: likelyLockOn,
                Results: sorted);
        }
        finally
        {
            if (liftEcoQoSDuringSweep)
            {
                SystemInterop.ToggleEcoQoS(true);
            }
        }
    }

    private static async Task<ProbeResult> ProbeSingleDatacenterAsync(
        DatacenterEntry dc,
        int samples,
        int timeoutMs,
        CancellationToken ct)
    {
        var res = new ProbeResult
        {
            Code = dc.Code,
            DisplayName = dc.DisplayName,
            RegionGroup = dc.RegionGroup,
            Provider = dc.Provider,
            SamplesRequested = samples,
            ConfidenceScore = dc.ConfidenceScore,
            LossPercent = 100.0,
            Reachable = false
        };

        string host = dc.ProbeEndpoint!.Host;
        int port = dc.ProbeEndpoint.Port;

        if (!IPAddress.TryParse(host, out IPAddress? targetIp))
        {
            try
            {
                IPAddress[] addrs = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
                targetIp = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                           ?? addrs.FirstOrDefault();
            }
            catch (Exception ex)
            {
                res.SamplesLost = samples;
                res.ErrorNote = $"DNS resolution failed: {ex.Message}";
                return res;
            }
        }

        if (targetIp == null)
        {
            res.SamplesLost = samples;
            res.ErrorNote = "No IP resolved for anchor host.";
            return res;
        }

        res.ResolvedIp = targetIp.ToString();
        var rtts = new List<double>(samples);

        for (int s = 0; s < samples; s++)
        {
            ct.ThrowIfCancellationRequested();
            double? rtt = await MeasureSingleTcpRttAsync(targetIp, port, timeoutMs, ct).ConfigureAwait(false);
            if (rtt.HasValue) rtts.Add(rtt.Value);

            if (s < samples - 1)
            {
                await Task.Delay(35, ct).ConfigureAwait(false);
            }
        }

        res.SamplesSucceeded = rtts.Count;
        res.SamplesLost = samples - rtts.Count;
        res.LossPercent = Math.Round((double)res.SamplesLost / samples * 100.0, 2);

        if (rtts.Count == 0)
        {
            res.ErrorNote = "All TCP anchor probes timed out.";
            return res;
        }

        double sum = 0;
        double min = double.MaxValue;
        double max = double.MinValue;
        double jitterSum = 0;

        for (int i = 0; i < rtts.Count; i++)
        {
            double v = rtts[i];
            sum += v;
            if (v < min) min = v;
            if (v > max) max = v;
            if (i > 0) jitterSum += Math.Abs(v - rtts[i - 1]);
        }

        res.Reachable = true;
        res.AvgMs = Math.Round(sum / rtts.Count, 2);
        res.MinMs = Math.Round(min, 2);
        res.MaxMs = Math.Round(max, 2);
        res.JitterMs = rtts.Count > 1 ? Math.Round(jitterSum / (rtts.Count - 1), 2) : 0.0;
        res.IsDegraded = res.LossPercent >= 5.0 || res.JitterMs > 25.0 || (res.MaxMs - res.MinMs) > 80.0;
        return res;
    }

    private static async Task<double?> MeasureSingleTcpRttAsync(
        IPAddress ip,
        int port,
        int timeoutMs,
        CancellationToken outerCt)
    {
        using var sock = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        timeoutCts.CancelAfter(timeoutMs);

        var sw = Stopwatch.StartNew();
        try
        {
            await sock.ConnectAsync(new IPEndPoint(ip, port), timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();
            return sw.Elapsed.TotalMilliseconds;
        }
        catch (SocketException sex)
        {
            sw.Stop();
            if (sex.SocketErrorCode == SocketError.ConnectionRefused && sw.Elapsed.TotalMilliseconds > 0.2)
            {
                return sw.Elapsed.TotalMilliseconds;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<RawTracerouteRecord> RunLocalTracerouteAsync(
        string targetKey,
        string targetHostOrIp,
        int maxHops = 22,
        int timeoutMs = 1200,
        CancellationToken ct = default)
    {
        maxHops = Math.Clamp(maxHops, 1, 30);
        timeoutMs = Math.Clamp(timeoutMs, 250, 4000);

        IPAddress? destIp;
        if (!IPAddress.TryParse(targetHostOrIp, out destIp))
        {
            IPAddress[] addrs = await Dns.GetHostAddressesAsync(targetHostOrIp, ct).ConfigureAwait(false);
            destIp = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
        }

        var hops = new List<TraceHop>();
        if (destIp != null)
        {
            byte[] payload = new byte[32];
            int consecutiveTimeouts = 0;

            using var pinger = new Ping();
            for (int ttl = 1; ttl <= maxHops; ttl++)
            {
                ct.ThrowIfCancellationRequested();
                var opts = new PingOptions(ttl, true);
                var sw = Stopwatch.StartNew();
                PingReply? reply = null;

                try
                {
                    reply = await pinger.SendPingAsync(destIp, timeoutMs, payload, opts).ConfigureAwait(false);
                }
                catch { }
                sw.Stop();

                if (reply == null || (reply.Status != IPStatus.TtlExpired && reply.Status != IPStatus.Success))
                {
                    hops.Add(new TraceHop
                    {
                        HopNumber = ttl,
                        HopIp = "*",
                        RttMs = -1,
                        Status = reply?.Status.ToString() ?? "Error"
                    });

                    consecutiveTimeouts++;
                    if (consecutiveTimeouts >= 4 && ttl >= 12) break;
                    continue;
                }

                consecutiveTimeouts = 0;
                string hopAddr = reply.Address?.ToString() ?? "*";
                hops.Add(new TraceHop
                {
                    HopNumber = ttl,
                    HopIp = hopAddr,
                    RttMs = (long)Math.Round(sw.Elapsed.TotalMilliseconds),
                    Status = reply.Status.ToString()
                });

                if (reply.Status == IPStatus.Success || string.Equals(hopAddr, destIp.ToString(), StringComparison.Ordinal))
                {
                    break;
                }
            }
        }

        var record = new RawTracerouteRecord
        {
            TargetKey = targetKey,
            TargetHostOrIp = targetHostOrIp,
            CapturedUtc = DateTime.UtcNow,
            IsSanitized = false,
            Hops = hops
        };

        lock (_cacheLock)
        {
            _localTraceCache[targetKey] = record;
        }

        return record;
    }
}