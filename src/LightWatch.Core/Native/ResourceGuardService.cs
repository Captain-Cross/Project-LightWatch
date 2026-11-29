// File: Project-LightWatch-App/src/LightWatch.Core/Native/ResourceGuardService.cs
// Purpose: Enforces LightWatch's strict low-overhead guardrails on Windows 11 x64:
//          1. Native Windows Job Object 5% CPU hard cap (JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP).
//          2. Crash-free 3-layer RAM budget (150 MB target on >= 32 GB systems; 120 MB on <= 24 GB)
//             using managed GC compaction + SetProcessWorkingSetSizeEx working-set trimming
//             (never sets a hard OS commit wall that would crash WinUI 3 XAML rendering).

using System.Runtime;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LightWatch.Core.Native;

public sealed record ResourceSnapshot(
    double WorkingSetMb,
    int TargetRamMb,
    double TotalSystemRamGb,
    bool CpuCapApplied,
    int CpuCapPercent);

[SupportedOSPlatform("windows")]
public sealed class ResourceGuardService : IDisposable
{
    public const int DefaultCpuCapPercent = 5;
    public const int HighRamTargetMb = 150;
    public const int StandardRamTargetMb = 120;

    private const int JobObjectCpuRateControlInformation = 15;
    private const uint JOB_OBJECT_CPU_RATE_CONTROL_ENABLE = 0x00000001;
    private const uint JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP = 0x00000004;

    [StructLayout(LayoutKind.Explicit, Size = 8)]
    private struct JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
    {
        [FieldOffset(0)] public uint ControlFlags;
        [FieldOffset(4)] public uint CpuRate; // In hundredths of a percent (500 = 5.00%)
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int jobObjectInfoClass,
        ref JOBOBJECT_CPU_RATE_CONTROL_INFORMATION lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(
        IntPtr hProcess,
        IntPtr dwMinimumWorkingSetSize,
        IntPtr dwMaximumWorkingSetSize,
        uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private IntPtr _jobHandle = IntPtr.Zero;
    private bool _disposed;

    public bool CpuCapApplied { get; private set; }
    public int CpuCapPercent { get; private set; } = DefaultCpuCapPercent;
    public double TotalSystemRamGb { get; }
    public int TargetRamMb { get; }

    public ResourceGuardService()
    {
        TotalSystemRamGb = DetectTotalSystemRamGb();
        TargetRamMb = ComputeTargetRamMb(TotalSystemRamGb);
    }

    /// <summary>
    /// Selects 150 MB budget for 32 GB+ systems (using 28 GB threshold to account for
    /// hardware/iGPU reserved RAM) and 120 MB for 24 GB or lower systems.
    /// </summary>
    public static int ComputeTargetRamMb(double totalSystemRamGb)
        => totalSystemRamGb >= 28.0 ? HighRamTargetMb : StandardRamTargetMb;

    public bool ApplyCpuHardCap(int maxCpuPercent = DefaultCpuCapPercent)
    {
        int clamped = Math.Clamp(maxCpuPercent, 1, 100);
        CpuCapPercent = clamped;

        try
        {
            if (_jobHandle == IntPtr.Zero)
            {
                _jobHandle = CreateJobObjectW(IntPtr.Zero, null);
                if (_jobHandle == IntPtr.Zero)
                {
                    CpuCapApplied = false;
                    return false;
                }
            }

            var info = new JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
            {
                ControlFlags = JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP,
                CpuRate = (uint)(clamped * 100)
            };

            if (!SetInformationJobObject(
                    _jobHandle,
                    JobObjectCpuRateControlInformation,
                    ref info,
                    (uint)Marshal.SizeOf<JOBOBJECT_CPU_RATE_CONTROL_INFORMATION>()))
            {
                CpuCapApplied = false;
                return false;
            }

            if (!AssignProcessToJobObject(_jobHandle, GetCurrentProcess()))
            {
                // On rare systems where assigning fails, fail open without crashing
                CpuCapApplied = false;
                return false;
            }

            CpuCapApplied = true;
            return true;
        }
        catch
        {
            CpuCapApplied = false;
            return false;
        }
    }

    public void RemoveCpuHardCap()
    {
        if (_jobHandle != IntPtr.Zero)
        {
            CloseHandle(_jobHandle);
            _jobHandle = IntPtr.Zero;
        }
        CpuCapApplied = false;
    }

    /// <summary>
    /// Performs non-blocking managed GC compaction + OS working-set trim when physical RAM
    /// crosses TargetRamMb (or when forced). Returns true if a trim was executed.
    /// </summary>
    public bool TrimMemoryIfNeeded(bool force = false)
    {
        double currentMb = Environment.WorkingSet / (1024.0 * 1024.0);
        if (!force && currentMb <= TargetRamMb)
        {
            return false;
        }

        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, force ? GCCollectionMode.Forced : GCCollectionMode.Optimized, blocking: force, compacting: true);
            SetProcessWorkingSetSizeEx(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1), 0);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public ResourceSnapshot GetSnapshot()
    {
        double wsMb = Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 1);
        return new ResourceSnapshot(
            WorkingSetMb: wsMb,
            TargetRamMb: TargetRamMb,
            TotalSystemRamGb: Math.Round(TotalSystemRamGb, 1),
            CpuCapApplied: CpuCapApplied,
            CpuCapPercent: CpuCapPercent);
    }

    private static double DetectTotalSystemRamGb()
    {
        try
        {
            var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref mem) && mem.ullTotalPhys > 0)
            {
                return mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
            }
        }
        catch { }

        return GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024.0 * 1024.0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RemoveCpuHardCap();
    }
}