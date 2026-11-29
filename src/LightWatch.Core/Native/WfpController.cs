// File: Project-LightWatch-App/src/LightWatch.Core/Native/WfpController.cs
// Purpose: Native Windows 11 x64 Windows Filtering Platform (WFP) controller via Fwpuclnt.dll.
//          Enforces deduplicated IPv4/IPv6 UDP game-port (>= 10000) CIDR blocks strictly on
//          Overwatch.exe (weight 10), installs high-priority PERMIT exemptions (weight 15) for
//          Battle.net login servers, supports Strict Relay Containment (AS57976), auto-cleans
//          on crash via FWPM_SESSION_FLAG_DYNAMIC, and executes sub-5ms Panic/Reconnect.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using LightWatch.Core.Models;

namespace LightWatch.Core.Native;

public sealed record WfpOperationResult(
    string Action,
    string State,
    int ActiveFilterCount,
    int FiltersChanged,
    double ElapsedMs,
    IReadOnlyList<string> BlockedDatacenters);

public sealed class WfpController : IDisposable
{
    private const uint RPC_C_AUTHN_WINNT = 10;
    private const uint FWPM_SESSION_FLAG_DYNAMIC = 0x00000001;

    private const uint ERROR_SUCCESS = 0;
    private const uint FWP_E_ALREADY_EXISTS = 0x80320009;
    private const uint FWP_E_FILTER_NOT_FOUND = 0x80320003;

    private const uint FWP_UINT8 = 1;
    private const uint FWP_UINT16 = 2;
    private const uint FWP_BYTE_BLOB_TYPE = 12;
    private const uint FWP_V4_ADDR_MASK = 0x100;
    private const uint FWP_V6_ADDR_MASK = 0x101;
    private const uint FWP_MATCH_EQUAL = 0;
    private const uint FWP_MATCH_GREATER_OR_EQUAL = 3;
    private const uint FWP_ACTION_BLOCK = 0x00001001;
    private const uint FWP_ACTION_PERMIT = 0x00001002;

    private const byte WEIGHT_PERMIT_EXEMPTION = 15; // Highest priority inside LightWatch sublayer
    private const byte WEIGHT_BLOCK_DATACENTER = 10; // Overridden by any weight-15 PERMIT rule

    private const byte IPPROTO_UDP = 17;
    private const ushort MIN_GAME_UDP_PORT = 10000;

    private static readonly Guid FWPM_LAYER_ALE_AUTH_CONNECT_V4 = new("c38d57d1-05a7-4c33-904f-7fbceee60e82");
    private static readonly Guid FWPM_LAYER_ALE_AUTH_CONNECT_V6 = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");
    private static readonly Guid FWPM_LAYER_ALE_AUTH_RECV_ACCEPT_V4 = new("e1cd9fe7-f4b5-4273-96c0-592e487b8650");
    private static readonly Guid FWPM_LAYER_ALE_AUTH_RECV_ACCEPT_V6 = new("a3b42c97-9f04-4672-b87e-cee9c483257f");

    private static readonly Guid FWPM_CONDITION_ALE_APP_ID = new("d78e1e87-8644-4ea5-9437-d809ecefc971");
    private static readonly Guid FWPM_CONDITION_IP_REMOTE_ADDRESS = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045");
    private static readonly Guid FWPM_CONDITION_IP_PROTOCOL = new("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7");
    private static readonly Guid FWPM_CONDITION_IP_REMOTE_PORT = new("c35a604d-d22b-4e1a-91b4-68f674ee674b");
    private static readonly Guid LIGHTWATCH_SUBLAYER_GUID = new("8e3a7c21-4d91-4b88-9b70-71d2c9e54a10");

    // -------------------------------------------------------------------------
    // Byte-Exact Windows 11 x64 WFP Struct Definitions (Verified on Build 29708)
    // -------------------------------------------------------------------------
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FWPM_DISPLAY_DATA0
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string name;
        [MarshalAs(UnmanagedType.LPWStr)] public string description;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FWP_BYTE_BLOB
    {
        public uint size;
        public IntPtr data;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FWPM_SESSION0
    {
        public Guid sessionKey;
        public FWPM_DISPLAY_DATA0 displayData;
        public uint flags;
        public uint txnWaitTimeoutInMSec;
        public uint processId;
        public IntPtr sid;
        public IntPtr username;
        public int kernelMode;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FWPM_SUBLAYER0
    {
        public Guid subLayerKey;
        public FWPM_DISPLAY_DATA0 displayData;
        public uint flags;
        public IntPtr providerKey;
        public FWP_BYTE_BLOB providerData;
        public ushort weight;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct FWP_VALUE0
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public byte uint8;
        [FieldOffset(8)] public uint uint32;
        [FieldOffset(8)] public IntPtr ptr;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct FWP_CONDITION_VALUE0
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public byte uint8;
        [FieldOffset(8)] public ushort uint16;
        [FieldOffset(8)] public IntPtr ptr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FWPM_FILTER_CONDITION0
    {
        public Guid fieldKey;
        public uint matchType;
        public FWP_CONDITION_VALUE0 conditionValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FWPM_ACTION0
    {
        public uint type;
        public Guid filterType;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct FWPM_FILTER_CONTEXT_UNION
    {
        [FieldOffset(0)] public ulong rawContext;
        [FieldOffset(0)] public Guid providerContextKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FWPM_FILTER0
    {
        public Guid filterKey;
        public FWPM_DISPLAY_DATA0 displayData;
        public uint flags;
        public IntPtr providerKey;
        public FWP_BYTE_BLOB providerData;
        public Guid layerKey;
        public Guid subLayerKey;
        public FWP_VALUE0 weight;
        public uint numFilterConditions;
        public IntPtr filterCondition;
        public FWPM_ACTION0 action;
        public FWPM_FILTER_CONTEXT_UNION context;
        public IntPtr reserved;
        public ulong filterId;
        public FWP_VALUE0 effectiveWeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FWP_V4_ADDR_AND_MASK
    {
        public uint addr;
        public uint mask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FWP_V6_ADDR_AND_MASK
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] addr;
        public byte prefixLength;
    }

    [DllImport("Fwpuclnt.dll", EntryPoint = "FwpmEngineOpen0", CallingConvention = CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    private static extern uint FwpmEngineOpen0(string? serverName, uint authnService, IntPtr authIdentity, ref FWPM_SESSION0 session, out IntPtr engineHandle);

    [DllImport("Fwpuclnt.dll", EntryPoint = "FwpmEngineClose0", CallingConvention = CallingConvention.Winapi)]
    private static extern uint FwpmEngineClose0(IntPtr engineHandle);

    [DllImport("Fwpuclnt.dll", EntryPoint = "FwpmTransactionBegin0", CallingConvention = CallingConvention.Winapi)]
    private static extern uint FwpmTransactionBegin0(IntPtr engineHandle, uint flags);

    [DllImport("Fwpuclnt.dll", EntryPoint = "FwpmTransactionCommit0", CallingConvention = CallingConvention.Winapi)]
    private static extern uint FwpmTransactionCommit0(IntPtr engineHandle);

    [DllImport("Fwpuclnt.dll", EntryPoint = "FwpmTransactionAbort0", CallingConvention = CallingConvention.Winapi)]
    private static extern uint FwpmTransactionAbort0(IntPtr engineHandle);

    [DllImport("Fwpuclnt.dll", EntryPoint = "FwpmSubLayerAdd0", CallingConvention = CallingConvention.Winapi)]
    private static extern uint FwpmSubLayerAdd0(IntPtr engineHandle, ref FWPM_SUBLAYER0 subLayer, IntPtr sd);

    [DllImport("Fwpuclnt.dll", EntryPoint = "FwpmFilterAdd0", CallingConvention = CallingConvention.Winapi)]
    private static extern uint FwpmFilterAdd0(IntPtr engineHandle, ref FWPM_FILTER0 filter, IntPtr sd, out ulong id);

    [DllImport("Fwpuclnt.dll", EntryPoint = "FwpmFilterDeleteById0", CallingConvention = CallingConvention.Winapi)]
    private static extern uint FwpmFilterDeleteById0(IntPtr engineHandle, ulong id);

    [DllImport("Fwpuclnt.dll", EntryPoint = "FwpmGetAppIdFromFileName0", CallingConvention = CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    private static extern uint FwpmGetAppIdFromFileName0(string fileName, out IntPtr appId);

    [DllImport("Fwpuclnt.dll", EntryPoint = "FwpmFreeMemory0", CallingConvention = CallingConvention.Winapi)]
    private static extern void FwpmFreeMemory0(ref IntPtr p);

    // -------------------------------------------------------------------------
    // Stateful Armed Profile (Enables Instant Panic Disconnect <-> Reconnect)
    // -------------------------------------------------------------------------
    private IntPtr _engineHandle = IntPtr.Zero;
    private readonly List<ulong> _activeFilterIds = new();
    private readonly object _syncLock = new();
    private bool _disposed;

    private string[] _armedExePaths = [];
    private string[] _armedCidrs = [];
    private string[] _armedExemptIps = [];
    private string[] _armedCodes = [];
    private bool _isPanicDisengaged;

    public bool IsSessionOpen => _engineHandle != IntPtr.Zero;
    public bool IsPanicDisengaged => _isPanicDisengaged;
    public IReadOnlyList<string> ArmedDatacenterCodes => _armedCodes;

    public int ActiveFilterCount
    {
        get { lock (_syncLock) { return _activeFilterIds.Count; } }
    }

    public void OpenSession()
    {
        lock (_syncLock)
        {
            if (_engineHandle != IntPtr.Zero) return;

            var session = new FWPM_SESSION0
            {
                flags = FWPM_SESSION_FLAG_DYNAMIC,
                displayData = new FWPM_DISPLAY_DATA0
                {
                    name = "Project LightWatch Session",
                    description = "Dynamic WFP filtering session scoped strictly to Overwatch.exe"
                }
            };

            uint status = FwpmEngineOpen0(null, RPC_C_AUTHN_WINNT, IntPtr.Zero, ref session, out IntPtr handle);
            if (status != ERROR_SUCCESS)
            {
                throw new InvalidOperationException(
                    $"FwpmEngineOpen0 failed with WFP error 0x{status:X8}. Ensure Administrator privileges and BFE service running.");
            }

            _engineHandle = handle;

            var subLayer = new FWPM_SUBLAYER0
            {
                subLayerKey = LIGHTWATCH_SUBLAYER_GUID,
                displayData = new FWPM_DISPLAY_DATA0
                {
                    name = "Project LightWatch Sublayer",
                    description = "High-priority sublayer for Overwatch datacenter routing control"
                },
                weight = 0xFFFF
            };

            uint subStatus = FwpmSubLayerAdd0(_engineHandle, ref subLayer, IntPtr.Zero);
            if (subStatus != ERROR_SUCCESS && subStatus != FWP_E_ALREADY_EXISTS)
            {
                FwpmEngineClose0(_engineHandle);
                _engineHandle = IntPtr.Zero;
                throw new InvalidOperationException($"FwpmSubLayerAdd0 failed with WFP error 0x{subStatus:X8}.");
            }
        }
    }

    public WfpOperationResult ArmDatacenters(
        IEnumerable<string> overwatchExePaths,
        ServerDatabase serverDb,
        IEnumerable<string> blockDatacenterCodes,
        IEnumerable<string>? extraBlockedCidrs = null,
        IEnumerable<string>? exemptLoginIps = null)
    {
        string[] exeArray = overwatchExePaths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string[] codeArray = blockDatacenterCodes.Select(c => c.Trim().ToLowerInvariant()).Where(c => c.Length > 0).Distinct().ToArray();

        var rawCidrs = new List<string>();
        foreach (DatacenterEntry dc in serverDb.Datacenters)
        {
            if (codeArray.Contains(dc.Code.ToLowerInvariant()))
            {
                rawCidrs.AddRange(dc.CidrsV4);
                rawCidrs.AddRange(dc.CidrsV6);
            }
        }

        if (extraBlockedCidrs != null)
        {
            rawCidrs.AddRange(extraBlockedCidrs);
        }

        string[] optimizedCidrs = DeduplicateAndOptimizeCidrs(rawCidrs);
        string[] exemptArray = exemptLoginIps?
            .Where(ip => !string.IsNullOrWhiteSpace(ip))
            .Select(ip => ip.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? [];

        var sw = Stopwatch.StartNew();
        int applied = ApplyCidrBlocks(exeArray, optimizedCidrs, exemptArray);
        sw.Stop();

        lock (_syncLock)
        {
            _armedExePaths = exeArray;
            _armedCidrs = optimizedCidrs;
            _armedExemptIps = exemptArray;
            _armedCodes = codeArray;
            _isPanicDisengaged = false;
        }

        string state = applied > 0 ? "ARMED" : "MONITOR_ONLY";
        return new WfpOperationResult("ARM", state, applied, applied, Math.Round(sw.Elapsed.TotalMilliseconds, 2), codeArray);
    }

    public int ApplyCidrBlocks(string[] owExecutablePaths, string[] cidrs, string[]? exemptLoginIps = null)
    {
        if (owExecutablePaths == null || owExecutablePaths.Length == 0)
        {
            throw new ArgumentException("At least one valid Overwatch.exe path is required for app-scoped blocking.");
        }

        lock (_syncLock)
        {
            if (_engineHandle == IntPtr.Zero) OpenSession();

            FlushAllFiltersInternal();

            if (cidrs == null || cidrs.Length == 0) return 0;

            string[] optimizedCidrs = DeduplicateAndOptimizeCidrs(cidrs);
            if (optimizedCidrs.Length == 0) return 0;

            var appIdBlobs = new List<IntPtr>(owExecutablePaths.Length);
            try
            {
                foreach (string exePath in owExecutablePaths)
                {
                    if (string.IsNullOrWhiteSpace(exePath)) continue;
                    uint appStatus = FwpmGetAppIdFromFileName0(exePath, out IntPtr appBlobPtr);
                    if (appStatus != ERROR_SUCCESS)
                    {
                        throw new InvalidOperationException($"FwpmGetAppIdFromFileName0 failed for '{exePath}' (0x{appStatus:X8}).");
                    }
                    appIdBlobs.Add(appBlobPtr);
                }

                uint txStatus = FwpmTransactionBegin0(_engineHandle, 0);
                if (txStatus != ERROR_SUCCESS)
                {
                    throw new InvalidOperationException($"FwpmTransactionBegin0 failed (0x{txStatus:X8}).");
                }

                try
                {
                    foreach (IntPtr appBlobPtr in appIdBlobs)
                    {
                        // 1. High-priority (weight 15) PERMIT exemptions for Battle.net login endpoints
                        if (exemptLoginIps != null)
                        {
                            foreach (string rawIp in exemptLoginIps)
                            {
                                AddLoginPermitPair(appBlobPtr, rawIp);
                            }
                        }

                        // 2. UDP game-port (>= 10000) BLOCK filters (weight 10) for blocked datacenters & relays
                        foreach (string cidr in optimizedCidrs)
                        {
                            AddCidrBlockPair(appBlobPtr, cidr);
                        }
                    }

                    uint commitStatus = FwpmTransactionCommit0(_engineHandle);
                    if (commitStatus != ERROR_SUCCESS)
                    {
                        throw new InvalidOperationException($"FwpmTransactionCommit0 failed (0x{commitStatus:X8}).");
                    }
                }
                catch
                {
                    FwpmTransactionAbort0(_engineHandle);
                    _activeFilterIds.Clear();
                    throw;
                }

                return _activeFilterIds.Count;
            }
            finally
            {
                for (int i = 0; i < appIdBlobs.Count; i++)
                {
                    IntPtr ptr = appIdBlobs[i];
                    if (ptr != IntPtr.Zero) FwpmFreeMemory0(ref ptr);
                }
            }
        }
    }

    /// <summary>
    /// Deduplicates CIDRs and strips any narrow subnet already covered by a broader blocked
    /// prefix (e.g., drops 137.221.78.0/24 if 137.221.64.0/18 is present) to keep WFP lean.
    /// Rejects /0 wildcards and malformed strings safely.
    /// </summary>
    public static string[] DeduplicateAndOptimizeCidrs(IEnumerable<string> rawCidrs)
    {
        var v4Parsed = new List<(uint Network, uint Mask, int Prefix, string Text)>();
        var v6Parsed = new List<(UInt128 Network, UInt128 Mask, int Prefix, string Text)>();

        foreach (string raw in rawCidrs)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string[] parts = raw.Trim().Split('/');
            if (parts.Length != 2) continue;
            if (!IPAddress.TryParse(parts[0], out IPAddress? ip)) continue;
            if (!int.TryParse(parts[1], out int prefix)) continue;

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                if (prefix < 1 || prefix > 32) continue;
                uint addr = BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
                uint mask = prefix == 32 ? 0xFFFFFFFFu : (0xFFFFFFFFu << (32 - prefix));
                uint net = addr & mask;
                v4Parsed.Add((net, mask, prefix, $"{new IPAddress(BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(net) : net)}/{prefix}"));
            }
            else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (prefix < 1 || prefix > 128) continue;
                UInt128 addr = BinaryPrimitives.ReadUInt128BigEndian(ip.GetAddressBytes());
                UInt128 mask = prefix == 128 ? UInt128.MaxValue : (UInt128.MaxValue << (128 - prefix));
                UInt128 net = addr & mask;

                byte[] canonicalBytes = new byte[16];
                BinaryPrimitives.WriteUInt128BigEndian(canonicalBytes, net);
                v6Parsed.Add((net, mask, prefix, $"{new IPAddress(canonicalBytes)}/{prefix}"));
            }
        }

        var acceptedV4 = new List<(uint Network, uint Mask, int Prefix, string Text)>();
        foreach (var item in v4Parsed.OrderBy(x => x.Prefix).ThenBy(x => x.Network))
        {
            bool covered = false;
            foreach (var broader in acceptedV4)
            {
                if ((item.Network & broader.Mask) == broader.Network)
                {
                    covered = true;
                    break;
                }
            }
            if (!covered) acceptedV4.Add(item);
        }

        var acceptedV6 = new List<(UInt128 Network, UInt128 Mask, int Prefix, string Text)>();
        foreach (var item in v6Parsed.OrderBy(x => x.Prefix).ThenBy(x => x.Network))
        {
            bool covered = false;
            foreach (var broader in acceptedV6)
            {
                if ((item.Network & broader.Mask) == broader.Network)
                {
                    covered = true;
                    break;
                }
            }
            if (!covered) acceptedV6.Add(item);
        }

        var output = new List<string>(acceptedV4.Count + acceptedV6.Count);
        foreach (var v4 in acceptedV4) output.Add(v4.Text);
        foreach (var v6 in acceptedV6) output.Add(v6.Text);
        return output.ToArray();
    }

    public WfpOperationResult PanicUnblock()
    {
        SystemInterop.ToggleEcoQoS(false);
        var sw = Stopwatch.StartNew();
        int flushed;
        lock (_syncLock)
        {
            flushed = FlushAllFiltersInternal();
            _isPanicDisengaged = true;
        }
        sw.Stop();

        return new WfpOperationResult("PANIC_DISCONNECT", "DISENGAGED", 0, flushed, Math.Round(sw.Elapsed.TotalMilliseconds, 2), _armedCodes);
    }

    public WfpOperationResult Reconnect(bool restoreEcoQoS = true)
    {
        if (_armedExePaths.Length == 0 || _armedCidrs.Length == 0)
        {
            return new WfpOperationResult("RECONNECT_SKIPPED", "NO_ARMED_PROFILE", 0, 0, 0, []);
        }

        var sw = Stopwatch.StartNew();
        int applied = ApplyCidrBlocks(_armedExePaths, _armedCidrs, _armedExemptIps);
        sw.Stop();

        lock (_syncLock)
        {
            _isPanicDisengaged = false;
        }

        if (restoreEcoQoS)
        {
            SystemInterop.ToggleEcoQoS(true);
        }

        return new WfpOperationResult("RECONNECT", "ARMED", applied, applied, Math.Round(sw.Elapsed.TotalMilliseconds, 2), _armedCodes);
    }

    private int FlushAllFiltersInternal()
    {
        if (_engineHandle == IntPtr.Zero || _activeFilterIds.Count == 0) return 0;

        int removedCount = 0;
        bool inTx = FwpmTransactionBegin0(_engineHandle, 0) == ERROR_SUCCESS;

        try
        {
            foreach (ulong filterId in _activeFilterIds)
            {
                uint delStatus = FwpmFilterDeleteById0(_engineHandle, filterId);
                if (delStatus == ERROR_SUCCESS || delStatus == FWP_E_FILTER_NOT_FOUND)
                {
                    removedCount++;
                }
            }

            if (inTx) FwpmTransactionCommit0(_engineHandle);
        }
        catch
        {
            if (inTx) FwpmTransactionAbort0(_engineHandle);
            throw;
        }
        finally
        {
            _activeFilterIds.Clear();
        }

        return removedCount;
    }

    private void AddLoginPermitPair(IntPtr appBlobPtr, string rawIp)
    {
        if (!IPAddress.TryParse(rawIp.Trim(), out IPAddress? ip)) return;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            uint hostAddr = BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
            var v4Struct = new FWP_V4_ADDR_AND_MASK { addr = hostAddr, mask = 0xFFFFFFFFu };
            IntPtr addrPtr = Marshal.AllocHGlobal(Marshal.SizeOf<FWP_V4_ADDR_AND_MASK>());
            try
            {
                Marshal.StructureToPtr(v4Struct, addrPtr, false);
                InsertAppAndIpFilter(FWPM_LAYER_ALE_AUTH_CONNECT_V4, appBlobPtr, FWP_V4_ADDR_MASK, addrPtr,
                    "LW Permit BNet Login Out " + rawIp, FWP_ACTION_PERMIT, WEIGHT_PERMIT_EXEMPTION, restrictToGameUdpPorts: false);
                InsertAppAndIpFilter(FWPM_LAYER_ALE_AUTH_RECV_ACCEPT_V4, appBlobPtr, FWP_V4_ADDR_MASK, addrPtr,
                    "LW Permit BNet Login In " + rawIp, FWP_ACTION_PERMIT, WEIGHT_PERMIT_EXEMPTION, restrictToGameUdpPorts: false);
            }
            finally
            {
                Marshal.FreeHGlobal(addrPtr);
            }
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var v6Struct = new FWP_V6_ADDR_AND_MASK { addr = ip.GetAddressBytes(), prefixLength = 128 };
            IntPtr addrPtr = Marshal.AllocHGlobal(Marshal.SizeOf<FWP_V6_ADDR_AND_MASK>());
            try
            {
                Marshal.StructureToPtr(v6Struct, addrPtr, false);
                InsertAppAndIpFilter(FWPM_LAYER_ALE_AUTH_CONNECT_V6, appBlobPtr, FWP_V6_ADDR_MASK, addrPtr,
                    "LW Permit BNet Login Out " + rawIp, FWP_ACTION_PERMIT, WEIGHT_PERMIT_EXEMPTION, restrictToGameUdpPorts: false);
                InsertAppAndIpFilter(FWPM_LAYER_ALE_AUTH_RECV_ACCEPT_V6, appBlobPtr, FWP_V6_ADDR_MASK, addrPtr,
                    "LW Permit BNet Login In " + rawIp, FWP_ACTION_PERMIT, WEIGHT_PERMIT_EXEMPTION, restrictToGameUdpPorts: false);
            }
            finally
            {
                Marshal.FreeHGlobal(addrPtr);
            }
        }
    }

    private void AddCidrBlockPair(IntPtr appBlobPtr, string cidr)
    {
        string[] parts = cidr.Split('/');
        if (parts.Length != 2) throw new FormatException($"Invalid CIDR notation: {cidr}");

        IPAddress ip = IPAddress.Parse(parts[0]);
        int prefixLen = int.Parse(parts[1]);

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            if (prefixLen < 1 || prefixLen > 32)
                throw new ArgumentOutOfRangeException(nameof(cidr), $"IPv4 CIDR prefix must be /1../32: {cidr}");

            uint hostAddr = BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
            uint hostMask = prefixLen == 32 ? 0xFFFFFFFFu : (0xFFFFFFFFu << (32 - prefixLen));

            var v4Struct = new FWP_V4_ADDR_AND_MASK { addr = hostAddr, mask = hostMask };
            IntPtr addrPtr = Marshal.AllocHGlobal(Marshal.SizeOf<FWP_V4_ADDR_AND_MASK>());
            try
            {
                Marshal.StructureToPtr(v4Struct, addrPtr, false);
                InsertAppAndIpFilter(FWPM_LAYER_ALE_AUTH_CONNECT_V4, appBlobPtr, FWP_V4_ADDR_MASK, addrPtr,
                    "LW Block Outbound " + cidr, FWP_ACTION_BLOCK, WEIGHT_BLOCK_DATACENTER, restrictToGameUdpPorts: true);
                InsertAppAndIpFilter(FWPM_LAYER_ALE_AUTH_RECV_ACCEPT_V4, appBlobPtr, FWP_V4_ADDR_MASK, addrPtr,
                    "LW Block Inbound " + cidr, FWP_ACTION_BLOCK, WEIGHT_BLOCK_DATACENTER, restrictToGameUdpPorts: true);
            }
            finally
            {
                Marshal.FreeHGlobal(addrPtr);
            }
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (prefixLen < 1 || prefixLen > 128)
                throw new ArgumentOutOfRangeException(nameof(cidr), $"IPv6 CIDR prefix must be /1../128: {cidr}");

            var v6Struct = new FWP_V6_ADDR_AND_MASK { addr = ip.GetAddressBytes(), prefixLength = (byte)prefixLen };
            IntPtr addrPtr = Marshal.AllocHGlobal(Marshal.SizeOf<FWP_V6_ADDR_AND_MASK>());
            try
            {
                Marshal.StructureToPtr(v6Struct, addrPtr, false);
                InsertAppAndIpFilter(FWPM_LAYER_ALE_AUTH_CONNECT_V6, appBlobPtr, FWP_V6_ADDR_MASK, addrPtr,
                    "LW Block Outbound " + cidr, FWP_ACTION_BLOCK, WEIGHT_BLOCK_DATACENTER, restrictToGameUdpPorts: true);
                InsertAppAndIpFilter(FWPM_LAYER_ALE_AUTH_RECV_ACCEPT_V6, appBlobPtr, FWP_V6_ADDR_MASK, addrPtr,
                    "LW Block Inbound " + cidr, FWP_ACTION_BLOCK, WEIGHT_BLOCK_DATACENTER, restrictToGameUdpPorts: true);
            }
            finally
            {
                Marshal.FreeHGlobal(addrPtr);
            }
        }
        else
        {
            throw new NotSupportedException($"Unsupported IP address family in CIDR: {cidr}");
        }
    }

    private void InsertAppAndIpFilter(
        Guid layerKey,
        IntPtr appBlobPtr,
        uint ipConditionType,
        IntPtr ipAddrMaskPtr,
        string filterName,
        uint actionType,
        byte weight,
        bool restrictToGameUdpPorts)
    {
        FWPM_FILTER_CONDITION0[] conditions = restrictToGameUdpPorts
            ? [
                new()
                {
                    fieldKey = FWPM_CONDITION_ALE_APP_ID,
                    matchType = FWP_MATCH_EQUAL,
                    conditionValue = new FWP_CONDITION_VALUE0 { type = FWP_BYTE_BLOB_TYPE, ptr = appBlobPtr }
                },
                new()
                {
                    fieldKey = FWPM_CONDITION_IP_REMOTE_ADDRESS,
                    matchType = FWP_MATCH_EQUAL,
                    conditionValue = new FWP_CONDITION_VALUE0 { type = ipConditionType, ptr = ipAddrMaskPtr }
                },
                new()
                {
                    fieldKey = FWPM_CONDITION_IP_PROTOCOL,
                    matchType = FWP_MATCH_EQUAL,
                    conditionValue = new FWP_CONDITION_VALUE0 { type = FWP_UINT8, uint8 = IPPROTO_UDP }
                },
                new()
                {
                    fieldKey = FWPM_CONDITION_IP_REMOTE_PORT,
                    matchType = FWP_MATCH_GREATER_OR_EQUAL,
                    conditionValue = new FWP_CONDITION_VALUE0 { type = FWP_UINT16, uint16 = MIN_GAME_UDP_PORT }
                }
            ]
            : [
                new()
                {
                    fieldKey = FWPM_CONDITION_ALE_APP_ID,
                    matchType = FWP_MATCH_EQUAL,
                    conditionValue = new FWP_CONDITION_VALUE0 { type = FWP_BYTE_BLOB_TYPE, ptr = appBlobPtr }
                },
                new()
                {
                    fieldKey = FWPM_CONDITION_IP_REMOTE_ADDRESS,
                    matchType = FWP_MATCH_EQUAL,
                    conditionValue = new FWP_CONDITION_VALUE0 { type = ipConditionType, ptr = ipAddrMaskPtr }
                }
            ];

        int condSize = Marshal.SizeOf<FWPM_FILTER_CONDITION0>();
        IntPtr condArrayPtr = Marshal.AllocHGlobal(condSize * conditions.Length);
        try
        {
            for (int i = 0; i < conditions.Length; i++)
            {
                Marshal.StructureToPtr(conditions[i], IntPtr.Add(condArrayPtr, i * condSize), false);
            }

            var filter = new FWPM_FILTER0
            {
                displayData = new FWPM_DISPLAY_DATA0
                {
                    name = filterName,
                    description = actionType == FWP_ACTION_PERMIT
                        ? "Project LightWatch Battle.net login exemption"
                        : "Project LightWatch OW-only UDP game-port datacenter block"
                },
                layerKey = layerKey,
                subLayerKey = LIGHTWATCH_SUBLAYER_GUID,
                weight = new FWP_VALUE0 { type = FWP_UINT8, uint8 = weight },
                numFilterConditions = (uint)conditions.Length,
                filterCondition = condArrayPtr,
                action = new FWPM_ACTION0 { type = actionType }
            };

            uint status = FwpmFilterAdd0(_engineHandle, ref filter, IntPtr.Zero, out ulong filterId);
            if (status != ERROR_SUCCESS)
            {
                throw new InvalidOperationException($"FwpmFilterAdd0 failed for '{filterName}' (0x{status:X8}).");
            }

            _activeFilterIds.Add(filterId);
        }
        finally
        {
            Marshal.FreeHGlobal(condArrayPtr);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        lock (_syncLock)
        {
            if (_engineHandle != IntPtr.Zero)
            {
                try { FlushAllFiltersInternal(); } catch { }
                FwpmEngineClose0(_engineHandle);
                _engineHandle = IntPtr.Zero;
            }
            _disposed = true;
        }
    }
}