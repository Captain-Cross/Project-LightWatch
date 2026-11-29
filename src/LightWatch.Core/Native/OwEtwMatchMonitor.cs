// File: Project-LightWatch-App/src/LightWatch.Core/Native/OwEtwMatchMonitor.cs
// Purpose: Anti-cheat-safe passive Overwatch.exe UDP match detector and session ledger using
//          Windows 11 x64 ETW (Microsoft-Windows-Kernel-Network). Uses Longest-Prefix Match
//          across merged Cloud + Seed CIDRs, recognizes Blizzard AS57976 edge relays
//          (137.221.64.0/18), and runs passive OS reverse-DNS (PTR) facility decoding.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using LightWatch.Core.Models;
using LightWatch.Core.Network;

namespace LightWatch.Core.Native;

public sealed class UdpFlowSnapshot
{
    public string RemoteIp { get; init; } = string.Empty;
    public int RemotePort { get; init; }
    public long PacketsInWindow { get; init; }
    public long TotalPackets { get; init; }
    public long TotalBytes { get; init; }
    public DateTime FirstSeenUtc { get; init; }
    public DateTime LastSeenUtc { get; init; }
}

public sealed class OwEtwMatchMonitor : IDisposable
{
    private static readonly Guid KERNEL_NETWORK_PROVIDER_GUID = new("7dd42a49-5329-4832-8dfd-43d979153a88");
    private const ulong KERNEL_NETWORK_KEYWORD_IPV4_IPV6 = 0x30UL;

    private const uint WNODE_FLAG_TRACED_GUID = 0x00020000;
    private const uint EVENT_TRACE_REAL_TIME_MODE = 0x00000100;
    private const uint EVENT_TRACE_CONTROL_STOP = 1;
    private const uint EVENT_CONTROL_CODE_ENABLE = 1;
    private const byte TRACE_LEVEL_INFORMATION = 4;
    private const uint PROCESS_TRACE_MODE_REAL_TIME = 0x00000100;
    private const uint PROCESS_TRACE_MODE_EVENT_RECORD = 0x10000000;
    private const uint ERROR_SUCCESS = 0;
    private const ulong INVALID_PROCESSTRACE_HANDLE = 0xFFFFFFFFFFFFFFFFUL;

    private const ushort EVENT_ID_UDPV4_SEND = 42;
    private const ushort EVENT_ID_UDPV6_SEND = 58;
    private const string SESSION_NAME = "ProjectLightWatch_OwNetMon";

    private sealed class InternalUdpFlow
    {
        public string RemoteIp = string.Empty;
        public int RemotePort;
        public long TotalPackets;
        public long TotalBytes;
        public DateTime FirstSeenUtc;
        public DateTime LastSeenUtc;
        public DateTime WindowStartUtc;
        public long PacketsInWindow;
    }

    // -------------------------------------------------------------------------
    // Byte-Exact Windows 11 x64 ETW Struct Layouts
    // -------------------------------------------------------------------------
    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_DESCRIPTOR
    {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_HEADER
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EVENT_DESCRIPTOR EventDescriptor;
        public ulong ProcessorTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ETW_BUFFER_CONTEXT
    {
        public ushort ProcessorIndex;
        public ushort LoggerId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;
        public ETW_BUFFER_CONTEXT BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public IntPtr ExtendedData;
        public IntPtr UserData;
        public IntPtr UserContext;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventRecordCallbackDelegate(IntPtr eventRecordPtr);

    [StructLayout(LayoutKind.Explicit, Size = 448)]
    private struct EVENT_TRACE_LOGFILEW_X64
    {
        [FieldOffset(0)] public IntPtr LogFileName;
        [FieldOffset(8)] public IntPtr LoggerName;
        [FieldOffset(16)] public long CurrentTime;
        [FieldOffset(24)] public uint BuffersRead;
        [FieldOffset(28)] public uint ProcessTraceMode;
        [FieldOffset(400)] public IntPtr BufferCallback;
        [FieldOffset(408)] public uint BufferSize;
        [FieldOffset(412)] public uint Filled;
        [FieldOffset(416)] public uint EventsLost;
        [FieldOffset(424)] public IntPtr EventRecordCallback;
        [FieldOffset(432)] public uint IsKernelTrace;
        [FieldOffset(440)] public IntPtr Context;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint StartTraceW(out ulong sessionHandle, string sessionName, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ControlTraceW(ulong sessionHandle, string sessionName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll")]
    private static extern uint EnableTraceEx2(ulong traceHandle, ref Guid providerId, uint controlCode, byte level, ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, IntPtr enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW_X64 logFile);

    [DllImport("advapi32.dll")]
    private static extern uint ProcessTrace(ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll")]
    private static extern uint CloseTrace(ulong traceHandle);

    // -------------------------------------------------------------------------
    // Monitor & Match Session Ledger State
    // -------------------------------------------------------------------------
    private ulong _sessionHandle;
    private ulong _traceHandle = INVALID_PROCESSTRACE_HANDLE;
    private IntPtr _loggerNamePtr = IntPtr.Zero;
    private Thread? _consumerThread;
    private EventRecordCallbackDelegate? _callbackDelegate;
    private volatile int _targetOwPid;
    private volatile bool _isRunning;
    private bool _disposed;

    private readonly ConcurrentDictionary<string, InternalUdpFlow> _flows = new(StringComparer.Ordinal);
    private readonly List<MatchRecord> _matchHistory = new();
    private readonly Dictionary<string, int> _datacenterPlayCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _ledgerLock = new();

    public MatchRecord? ActiveMatch { get; private set; }
    public MatchRecord? LastCompletedMatch { get; private set; }
    public string CurrentGameModeTag { get; set; } = "Competitive";
    public bool IsRunning => _isRunning;
    public int TargetPid => _targetOwPid;

    public event Action<MatchRecord>? MatchStarted;
    public event Action<MatchRecord>? MatchEnded;
    public event Action<MatchRecord, RelayFacilityInfo>? MatchRelayPtrDecoded;

    public IReadOnlyList<MatchRecord> GetMatchHistorySnapshot()
    {
        lock (_ledgerLock) { return _matchHistory.ToArray(); }
    }

    public IReadOnlyDictionary<string, int> GetDatacenterPlayCountsSnapshot()
    {
        lock (_ledgerLock) { return new Dictionary<string, int>(_datacenterPlayCounts, StringComparer.OrdinalIgnoreCase); }
    }

    public void SetTargetOverwatchPid(int pid)
    {
        if (_targetOwPid != pid)
        {
            _targetOwPid = pid;
            if (pid <= 0) _flows.Clear();
        }
    }

    public void Start(int initialOverwatchPid = 0)
    {
        if (_isRunning) return;

        _targetOwPid = initialOverwatchPid;
        StopExistingSessionByName();

        IntPtr propsPtr = AllocateTracePropertiesBuffer();
        try
        {
            uint startStatus = StartTraceW(out _sessionHandle, SESSION_NAME, propsPtr);
            if (startStatus != ERROR_SUCCESS)
            {
                throw new InvalidOperationException($"ETW StartTraceW failed with Win32 error {startStatus}. Ensure Administrator privileges.");
            }

            Guid provider = KERNEL_NETWORK_PROVIDER_GUID;
            uint enableStatus = EnableTraceEx2(
                _sessionHandle, ref provider, EVENT_CONTROL_CODE_ENABLE,
                TRACE_LEVEL_INFORMATION, KERNEL_NETWORK_KEYWORD_IPV4_IPV6, 0UL, 0, IntPtr.Zero);

            if (enableStatus != ERROR_SUCCESS)
            {
                StopExistingSessionByName();
                throw new InvalidOperationException($"ETW EnableTraceEx2 failed with Win32 error {enableStatus}.");
            }

            _callbackDelegate = OnEventRecord;
            _loggerNamePtr = Marshal.StringToHGlobalUni(SESSION_NAME);

            var logFile = new EVENT_TRACE_LOGFILEW_X64
            {
                LoggerName = _loggerNamePtr,
                ProcessTraceMode = PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD,
                EventRecordCallback = Marshal.GetFunctionPointerForDelegate(_callbackDelegate)
            };

            _traceHandle = OpenTraceW(ref logFile);
            if (_traceHandle == INVALID_PROCESSTRACE_HANDLE)
            {
                StopExistingSessionByName();
                throw new InvalidOperationException("ETW OpenTraceW returned INVALID_PROCESSTRACE_HANDLE.");
            }

            _isRunning = true;
            _consumerThread = new Thread(ConsumeLoop)
            {
                IsBackground = true,
                Name = "LightWatch_ETW_Consumer"
            };
            _consumerThread.Start();
        }
        finally
        {
            Marshal.FreeHGlobal(propsPtr);
        }
    }

    private void ConsumeLoop()
    {
        try
        {
            ProcessTrace([_traceHandle], 1, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
        finally
        {
            _isRunning = false;
        }
    }

    private void OnEventRecord(IntPtr recordPtr)
    {
        int targetPid = _targetOwPid;
        if (targetPid <= 0 || recordPtr == IntPtr.Zero) return;

        EVENT_RECORD rec = Marshal.PtrToStructure<EVENT_RECORD>(recordPtr);
        ushort eventId = rec.EventHeader.EventDescriptor.Id;
        if ((eventId != EVENT_ID_UDPV4_SEND && eventId != EVENT_ID_UDPV6_SEND) || rec.UserData == IntPtr.Zero) return;

        string remoteIpStr;
        int remotePort;
        uint pktSize;

        if (eventId == EVENT_ID_UDPV4_SEND && rec.UserDataLength >= 20)
        {
            uint payloadPid = (uint)Marshal.ReadInt32(rec.UserData, 0);
            if ((int)payloadPid != targetPid && (int)rec.EventHeader.ProcessId != targetPid) return;

            pktSize = (uint)Marshal.ReadInt32(rec.UserData, 4);

            byte[] daddrBytes = new byte[4];
            Marshal.Copy(IntPtr.Add(rec.UserData, 8), daddrBytes, 0, 4);
            if (IsIgnoredIpv4(daddrBytes)) return;

            remotePort = (Marshal.ReadByte(rec.UserData, 16) << 8) | Marshal.ReadByte(rec.UserData, 17);
            if (IsIgnoredPort(remotePort)) return;

            remoteIpStr = new IPAddress(daddrBytes).ToString();
        }
        else if (eventId == EVENT_ID_UDPV6_SEND && rec.UserDataLength >= 44)
        {
            uint payloadPid = (uint)Marshal.ReadInt32(rec.UserData, 0);
            if ((int)payloadPid != targetPid && (int)rec.EventHeader.ProcessId != targetPid) return;

            pktSize = (uint)Marshal.ReadInt32(rec.UserData, 4);

            byte[] daddrBytes = new byte[16];
            Marshal.Copy(IntPtr.Add(rec.UserData, 8), daddrBytes, 0, 16);

            var v6 = new IPAddress(daddrBytes);
            if (IPAddress.IsLoopback(v6) || v6.IsIPv6LinkLocal || v6.IsIPv6Multicast || v6.IsIPv6SiteLocal) return;

            remotePort = (Marshal.ReadByte(rec.UserData, 40) << 8) | Marshal.ReadByte(rec.UserData, 41);
            if (IsIgnoredPort(remotePort)) return;

            remoteIpStr = v6.ToString();
        }
        else
        {
            return;
        }

        DateTime now = DateTime.UtcNow;
        string key = $"{remoteIpStr}:{remotePort}";

        _flows.AddOrUpdate(
            key,
            _ => new InternalUdpFlow
            {
                RemoteIp = remoteIpStr,
                RemotePort = remotePort,
                TotalPackets = 1,
                TotalBytes = pktSize,
                FirstSeenUtc = now,
                LastSeenUtc = now,
                WindowStartUtc = now,
                PacketsInWindow = 1
            },
            (_, existing) =>
            {
                existing.TotalPackets++;
                existing.TotalBytes += pktSize;
                existing.LastSeenUtc = now;

                if ((now - existing.WindowStartUtc).TotalSeconds > 5.0)
                {
                    existing.WindowStartUtc = now;
                    existing.PacketsInWindow = 1;
                }
                else
                {
                    existing.PacketsInWindow++;
                }
                return existing;
            });
    }

    private static bool IsIgnoredPort(int port)
    {
        return port < 1024 || port == 3478 || port == 29523 || (port >= 27000 && port <= 27100);
    }

    private static bool IsIgnoredIpv4(byte[] b)
    {
        if (b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224) return true;
        if (b[0] == 169 && b[1] == 254) return true;
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
        if (b[0] == 192 && b[1] == 168) return true;
        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;
        if (b[0] == 85 && b[1] == 236 && b[2] >= 96 && b[2] <= 111) return true; // Vivox voice
        return false;
    }

    public UdpFlowSnapshot[] GetActiveFlows(int maxIdleSeconds = 15)
    {
        DateTime now = DateTime.UtcNow;
        var active = new List<UdpFlowSnapshot>();

        foreach (var kv in _flows)
        {
            double idleSec = (now - kv.Value.LastSeenUtc).TotalSeconds;
            if (idleSec > 60.0)
            {
                _flows.TryRemove(kv.Key, out _);
                continue;
            }

            if (idleSec <= maxIdleSeconds)
            {
                active.Add(new UdpFlowSnapshot
                {
                    RemoteIp = kv.Value.RemoteIp,
                    RemotePort = kv.Value.RemotePort,
                    PacketsInWindow = kv.Value.PacketsInWindow,
                    TotalPackets = kv.Value.TotalPackets,
                    TotalBytes = kv.Value.TotalBytes,
                    FirstSeenUtc = kv.Value.FirstSeenUtc,
                    LastSeenUtc = kv.Value.LastSeenUtc
                });
            }
        }

        return active.ToArray();
    }

    public void PollMatchState(
        ServerDatabase serverDb,
        IReadOnlyList<string> activeBlockedCodes,
        int minMatchPacketsInWindow = 65,
        int matchEndIdleSeconds = 15)
    {
        if (!_isRunning) return;

        Process[] owProcs = Process.GetProcessesByName("Overwatch");
        int owPid = owProcs.Length > 0 ? owProcs[0].Id : 0;
        foreach (Process p in owProcs) p.Dispose();

        SetTargetOverwatchPid(owPid);

        DateTime nowUtc = DateTime.UtcNow;
        UdpFlowSnapshot? dominant = GetActiveFlows(matchEndIdleSeconds)
            .Where(f => f.PacketsInWindow >= minMatchPacketsInWindow)
            .OrderByDescending(f => f.PacketsInWindow)
            .ThenByDescending(f => f.TotalBytes)
            .FirstOrDefault();

        if (dominant != null)
        {
            bool isNew = ActiveMatch == null ||
                         !string.Equals(ActiveMatch.RemoteIp, dominant.RemoteIp, StringComparison.Ordinal) ||
                         ActiveMatch.RemotePort != dominant.RemotePort;

            if (isNew)
            {
                if (ActiveMatch != null) CompleteActiveMatch(nowUtc);

                ResolvedDatacenterInfo dcInfo = ResolveIpToDatacenter(dominant.RemoteIp, serverDb);
                bool blockedLeak = activeBlockedCodes.Any(c => c.Equals(dcInfo.DatacenterCode, StringComparison.OrdinalIgnoreCase));

                var match = new MatchRecord
                {
                    StartUtc = nowUtc,
                    RemoteIp = dominant.RemoteIp,
                    RemotePort = dominant.RemotePort,
                    DetectedDatacenter = dcInfo.DatacenterCode,
                    DisplayName = dcInfo.DisplayName,
                    Provider = dcInfo.Provider,
                    MatchedCidr = dcInfo.MatchedCidr,
                    IsUnmappedIp = dcInfo.IsUnmappedIp,
                    BlockedDatacenterLeak = blockedLeak,
                    GameModeTag = CurrentGameModeTag,
                    ActiveBlockedDatacenters = activeBlockedCodes.ToList(),
                    TotalPackets = dominant.TotalPackets,
                    TotalBytes = dominant.TotalBytes,
                    LastSeenUtc = dominant.LastSeenUtc
                };

                ActiveMatch = match;
                MatchStarted?.Invoke(match);

                // Passive reverse-DNS (PTR) lookup for Blizzard AS57976 edge relays
                if (BlizzardRelayService.IsBlizzardRelayIp(match.RemoteIp))
                {
                    _ = Task.Run(async () =>
                    {
                        RelayFacilityInfo ptr = await BlizzardRelayService.ResolveRelayPtrAsync(match.RemoteIp).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(ptr.EquinixCode))
                        {
                            match.DisplayName = $"{ptr.CityName} ({ptr.EquinixCode})";
                            if (match.DetectedDatacenter is "RELAY" or "UNKNOWN")
                            {
                                match.DetectedDatacenter = ptr.DatacenterCode;
                            }
                        }
                        MatchRelayPtrDecoded?.Invoke(match, ptr);
                    });
                }
            }
            else if (ActiveMatch != null)
            {
                ActiveMatch.TotalPackets = dominant.TotalPackets;
                ActiveMatch.TotalBytes = dominant.TotalBytes;
                ActiveMatch.LastSeenUtc = dominant.LastSeenUtc;
                ActiveMatch.DurationSeconds = Math.Round((nowUtc - ActiveMatch.StartUtc).TotalSeconds, 1);
            }
        }
        else if (ActiveMatch != null)
        {
            double idleSec = (nowUtc - ActiveMatch.LastSeenUtc).TotalSeconds;
            if (owPid == 0 || idleSec >= matchEndIdleSeconds)
            {
                CompleteActiveMatch(nowUtc);
            }
        }
    }

    public MatchRecord? GetCurrentOrLastMatch() => ActiveMatch ?? LastCompletedMatch;

    private void CompleteActiveMatch(DateTime endUtc)
    {
        MatchRecord? m = ActiveMatch;
        if (m == null) return;

        m.EndUtc = endUtc;
        m.DurationSeconds = Math.Round((endUtc - m.StartUtc).TotalSeconds, 1);

        lock (_ledgerLock)
        {
            _matchHistory.Add(m);
            _datacenterPlayCounts[m.DetectedDatacenter] =
                _datacenterPlayCounts.TryGetValue(m.DetectedDatacenter, out int cur) ? cur + 1 : 1;
        }

        LastCompletedMatch = m;
        ActiveMatch = null;
        MatchEnded?.Invoke(m);
    }

    public static bool IsIpInCidr(string ipAddress, string cidr)
    {
        string[] parts = cidr.Split('/');
        if (parts.Length != 2) return false;
        if (!IPAddress.TryParse(ipAddress, out IPAddress? targetIp)) return false;
        if (!IPAddress.TryParse(parts[0], out IPAddress? netIp)) return false;
        if (targetIp.AddressFamily != netIp.AddressFamily) return false;
        if (!int.TryParse(parts[1], out int prefixLen)) return false;

        byte[] ipBytes = targetIp.GetAddressBytes();
        byte[] netBytes = netIp.GetAddressBytes();
        int fullBytes = prefixLen / 8;
        int remBits = prefixLen % 8;

        if (prefixLen < 0 || prefixLen > ipBytes.Length * 8) return false;

        for (int i = 0; i < fullBytes; i++)
        {
            if (ipBytes[i] != netBytes[i]) return false;
        }

        if (remBits > 0)
        {
            byte mask = (byte)((0xFF << (8 - remBits)) & 0xFF);
            if ((ipBytes[fullBytes] & mask) != (netBytes[fullBytes] & mask)) return false;
        }

        return true;
    }

    /// <summary>
    /// Resolves a remote IP using Longest-Prefix Match across all datacenter CIDRs
    /// (so a specific /24 always wins over a broader /18 or /16), with automatic
    /// recognition of Blizzard AS57976 Equinix Edge Relays (137.221.64.0/18).
    /// </summary>
    public static ResolvedDatacenterInfo ResolveIpToDatacenter(string ipAddress, ServerDatabase serverDb)
    {
        ResolvedDatacenterInfo? bestMatch = null;
        int bestPrefixLen = -1;

        foreach (DatacenterEntry dc in serverDb.Datacenters)
        {
            foreach (string cidr in dc.CidrsV4.Concat(dc.CidrsV6))
            {
                if (!IsIpInCidr(ipAddress, cidr)) continue;

                int slashIdx = cidr.IndexOf('/');
                int prefixLen = slashIdx >= 0 && int.TryParse(cidr.AsSpan(slashIdx + 1), out int p) ? p : 0;

                if (prefixLen > bestPrefixLen)
                {
                    bestPrefixLen = prefixLen;
                    bestMatch = new ResolvedDatacenterInfo
                    {
                        RemoteIp = ipAddress,
                        DatacenterCode = dc.Code,
                        DisplayName = dc.DisplayName,
                        Provider = dc.Provider,
                        Asn = dc.Asn,
                        MatchedCidr = cidr,
                        IsUnmappedIp = false
                    };
                }
            }
        }

        if (bestMatch != null) return bestMatch;

        if (BlizzardRelayService.IsBlizzardRelayIp(ipAddress))
        {
            return new ResolvedDatacenterInfo
            {
                RemoteIp = ipAddress,
                DatacenterCode = "RELAY",
                DisplayName = "Blizzard Edge Relay (AS57976)",
                Provider = "Blizzard Edge Relay (AS57976)",
                Asn = "AS57976",
                MatchedCidr = BlizzardRelayService.PrimaryRelayCidr,
                IsUnmappedIp = true
            };
        }

        return new ResolvedDatacenterInfo { RemoteIp = ipAddress, IsUnmappedIp = true };
    }

    private static IntPtr AllocateTracePropertiesBuffer()
    {
        int structSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        int totalSize = structSize + 1024;
        IntPtr ptr = Marshal.AllocHGlobal(totalSize);
        Marshal.Copy(new byte[totalSize], 0, ptr, totalSize);

        var props = new EVENT_TRACE_PROPERTIES
        {
            Wnode = new WNODE_HEADER
            {
                BufferSize = (uint)totalSize,
                Flags = WNODE_FLAG_TRACED_GUID,
                ClientContext = 1
            },
            LogFileMode = EVENT_TRACE_REAL_TIME_MODE,
            BufferSize = 64,
            MinimumBuffers = 2,
            MaximumBuffers = 8,
            FlushTimer = 1,
            LoggerNameOffset = (uint)structSize
        };

        Marshal.StructureToPtr(props, ptr, false);
        return ptr;
    }

    private static void StopExistingSessionByName()
    {
        IntPtr propsPtr = AllocateTracePropertiesBuffer();
        try { ControlTraceW(0UL, SESSION_NAME, propsPtr, EVENT_TRACE_CONTROL_STOP); }
        finally { Marshal.FreeHGlobal(propsPtr); }
    }

    public void Stop()
    {
        if (ActiveMatch != null) CompleteActiveMatch(DateTime.UtcNow);

        if (!_isRunning && _sessionHandle == 0 && _traceHandle == INVALID_PROCESSTRACE_HANDLE) return;

        _isRunning = false;

        if (_traceHandle != INVALID_PROCESSTRACE_HANDLE)
        {
            CloseTrace(_traceHandle);
            _traceHandle = INVALID_PROCESSTRACE_HANDLE;
        }

        StopExistingSessionByName();
        _sessionHandle = 0;

        if (_consumerThread != null && _consumerThread.IsAlive)
        {
            _consumerThread.Join(1500);
            _consumerThread = null;
        }

        if (_loggerNamePtr != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_loggerNamePtr);
            _loggerNamePtr = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Stop();
        _disposed = true;
    }
}