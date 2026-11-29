// File: Project-LightWatch-App/src/LightWatch.Core/Network/ProberEngine.cs
// Purpose: Async parallel 20-sample TCP/SYN-ACK latency, jitter, and packet-loss prober
//          against regional datacenter anchors, degraded-server flagger, approximate region
//          & matchmaker lock-on estimator, and local-only structured TTL traceroute collector.

using System.Diagnostics;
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
    // Local-only raw traceroute cache; NEVER uploaded directly without PrivacySanitizer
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
    /// Probes every datacenter anchor concurrently (bounded by maxParallel).
    /// Temporarily lifts Windows 11 EcoQoS during the sweep so Stopwatch RTT measurements
    /// are not skewed by efficiency-core throttling, then restores EcoQoS in finally.
    /// </summary>
    public async Task<LatencySweepReport> RunLatencySweepAsync(
        ServerDatabase serverDb,
        int samplesPerDatacenter = 20,
        int timeoutMs = 1500,
        int maxParallel = 8,
        bool liftEcoQoSDuringSweep = true,
        CancellationToken cancellationToken = default)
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
            List<DatacenterEntry> targets = serverDb.Datacenters
                .Where(d => d.ProbeEndpoint != null && !string.IsNullOrWhiteSpace(d.ProbeEndpoint.Host))
                .ToList();

            var results = new ProbeResult[targets.Count];
            using var throttler = new SemaphoreSlim(maxParallel, maxParallel);

            Task[] tasks = new Task[targets.Count];
            for (int i = 0; i < targets.Count; i++)
            {
                int index = i;
                DatacenterEntry dc = targets[index];
                tasks[index] = Task.Run(async () =>
                {
                    await throttler.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        results[index] = await ProbeSingleDatacenterAsync(dc, samplesPerDatacenter, timeoutMs, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        throttler.Release();
                    }
                }, cancellationToken);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);

            List<ProbeResult> sorted = results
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

        // Pre-resolve IPv4 endpoint once so DNS lookup time never pollutes RTT/jitter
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
            if (rtt.HasValue)
            {
                rtts.Add(rtt.Value);
            }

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

        // Flag server as Degraded if packet loss >= 5% or jitter > 25ms or spike spread > 80ms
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
            // Active remote TCP RST still confirms authentic Layer-3/4 round-trip latency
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

    /// <summary>
    /// Runs a structured local-only TTL traceroute and stores it in memory tagged IsSanitized = false.
    /// Raw hops are NEVER exported until PrivacySanitizer strips hops 1-4 and converts to ASNs.
    /// </summary>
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