// File: Project-LightWatch-App/src/LightWatch.Core/Native/SystemInterop.cs
// Purpose: Windows 11 x64 runtime utilities — last logical CPU thread pinning,
//          Windows 11 EcoQoS throttling control, Base Filtering Engine (BFE) service
//          health check, zero-handle-spam passive Overwatch.exe PID detection, and
//          disk/registry Steam + Battle.net Overwatch.exe path discovery.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace LightWatch.Core.Native;

public sealed record EnvironmentStatus(
    int OsBuild,
    bool IsWindows11,
    bool Is64BitProcess,
    bool IsAdministrator,
    bool BfeServiceActive,
    int LogicalCpuCount,
    bool ReadyForWfp);

public sealed record CpuIsolationResult(
    int ProcessId,
    int PinnedThreadIndex,
    int TotalThreads,
    string PriorityClass,
    bool EcoQoSEnabled);

public sealed record OverwatchProcessStatus(
    bool IsRunning,
    int? ProcessId,
    bool IsOverwatchAdmin,
    string? HotkeyWarning);

[SupportedOSPlatform("windows")]
public static class SystemInterop
{
    private const int ProcessPowerThrottling = 4;
    private const uint ProcessPowerThrottlingCurrentVersion = 1;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenElevation = 20;

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceRunning = 0x00000004;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_ELEVATION
    {
        public int TokenIsElevated;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE processInformation,
        uint processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        out TOKEN_ELEVATION tokenInformation,
        int tokenInformationLength,
        out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    public static bool SetCurrentProcessEcoQoS(bool enable)
    {
        var state = new PROCESS_POWER_THROTTLING_STATE
        {
            Version = ProcessPowerThrottlingCurrentVersion,
            ControlMask = ProcessPowerThrottlingExecutionSpeed,
            StateMask = enable ? ProcessPowerThrottlingExecutionSpeed : 0u
        };

        return SetProcessInformation(
            GetCurrentProcess(),
            ProcessPowerThrottling,
            ref state,
            (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
    }

    /// <summary>
    /// Queries elevation strictly for the current LightWatch process (never opens game handles).
    /// </summary>
    public static int GetProcessElevationState(int pid)
    {
        IntPtr hProc = IntPtr.Zero;
        IntPtr hToken = IntPtr.Zero;
        try
        {
            hProc = pid == Environment.ProcessId
                ? GetCurrentProcess()
                : OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (hProc == IntPtr.Zero) return -1;

            if (!OpenProcessToken(hProc, TokenQuery, out hToken)) return -1;

            if (!GetTokenInformation(hToken, TokenElevation, out TOKEN_ELEVATION elev,
                    Marshal.SizeOf<TOKEN_ELEVATION>(), out _))
            {
                return -1;
            }

            return elev.TokenIsElevated != 0 ? 1 : 0;
        }
        finally
        {
            if (hToken != IntPtr.Zero) CloseHandle(hToken);
            if (hProc != IntPtr.Zero && pid != Environment.ProcessId) CloseHandle(hProc);
        }
    }

    public static bool IsCurrentProcessAdmin()
    {
        return GetProcessElevationState(Environment.ProcessId) == 1;
    }

    public static bool IsBfeServiceRunning()
    {
        IntPtr scManager = IntPtr.Zero;
        IntPtr service = IntPtr.Zero;
        try
        {
            scManager = OpenSCManagerW(null, null, ScManagerConnect);
            if (scManager == IntPtr.Zero) return false;

            service = OpenServiceW(scManager, "BFE", ServiceQueryStatus);
            if (service == IntPtr.Zero) return false;

            return QueryServiceStatus(service, out SERVICE_STATUS status) &&
                   status.dwCurrentState == ServiceRunning;
        }
        finally
        {
            if (service != IntPtr.Zero) CloseServiceHandle(service);
            if (scManager != IntPtr.Zero) CloseServiceHandle(scManager);
        }
    }

    public static EnvironmentStatus CheckEnvironment()
    {
        Version ver = Environment.OSVersion.Version;
        bool isWin11 = ver.Major >= 10 && ver.Build >= 22000;
        bool is64 = Environment.Is64BitProcess;
        bool isAdmin = IsCurrentProcessAdmin();
        bool bfeActive = IsBfeServiceRunning();

        return new EnvironmentStatus(
            OsBuild: ver.Build,
            IsWindows11: isWin11,
            Is64BitProcess: is64,
            IsAdministrator: isAdmin,
            BfeServiceActive: bfeActive,
            LogicalCpuCount: Environment.ProcessorCount,
            ReadyForWfp: is64 && isAdmin && bfeActive);
    }

    public static CpuIsolationResult ApplyCpuIsolation(bool pinLastThread = true, bool enableEcoQoS = true)
    {
        using Process proc = Process.GetCurrentProcess();
        int cpuCount = Environment.ProcessorCount;
        int targetThreadIndex = Math.Min(cpuCount, 64) - 1;
        bool affinityApplied = false;

        if (pinLastThread && targetThreadIndex >= 0)
        {
            try
            {
                proc.ProcessorAffinity = (IntPtr)(1L << targetThreadIndex);
                proc.PriorityClass = ProcessPriorityClass.BelowNormal;
                affinityApplied = true;
            }
            catch { }
        }

        bool ecoApplied = false;
        try { ecoApplied = SetCurrentProcessEcoQoS(enableEcoQoS); } catch { }

        return new CpuIsolationResult(
            ProcessId: proc.Id,
            PinnedThreadIndex: affinityApplied ? targetThreadIndex : -1,
            TotalThreads: cpuCount,
            PriorityClass: proc.PriorityClass.ToString(),
            EcoQoSEnabled: enableEcoQoS && ecoApplied);
    }

    public static bool ToggleEcoQoS(bool enable)
    {
        try
        {
            using Process proc = Process.GetCurrentProcess();
            proc.PriorityClass = enable ? ProcessPriorityClass.BelowNormal : ProcessPriorityClass.Normal;
        }
        catch { }

        return SetCurrentProcessEcoQoS(enable);
    }

    /// <summary>
    /// Discovers Overwatch.exe strictly via user paths, Steam VDF libraries, Battle.net
    /// registry keys, and standard folders first — avoiding opening handles to a running
    /// Overwatch.exe process unless no installation was found on disk.
    /// </summary>
    public static List<string> FindOverwatchExecutables(IEnumerable<string>? customPaths = null)
    {
        var discovered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. User-configured custom paths
        if (customPaths != null)
        {
            foreach (string raw in customPaths)
            {
                if (!string.IsNullOrWhiteSpace(raw) && File.Exists(raw))
                {
                    discovered.Add(Path.GetFullPath(raw));
                }
            }
        }

        // 2. Steam Registry + libraryfolders.vdf across all drives
        try
        {
            using RegistryKey? steamKey = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            string? steamPath = steamKey?.GetValue("SteamPath") as string;
            if (!string.IsNullOrWhiteSpace(steamPath))
            {
                string steamRoot = steamPath.Replace('/', '\\');
                var libs = new List<string> { steamRoot };

                string vdfPath = Path.Combine(steamRoot, @"steamapps\libraryfolders.vdf");
                if (File.Exists(vdfPath))
                {
                    foreach (string line in File.ReadLines(vdfPath))
                    {
                        Match m = Regex.Match(line, "\"path\"\\s+\"([^\"]+)\"");
                        if (m.Success)
                        {
                            libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
                        }
                    }
                }

                foreach (string lib in libs)
                {
                    AddIfExists(discovered, Path.Combine(lib, @"steamapps\common\Overwatch\_retail_\Overwatch.exe"));
                    AddIfExists(discovered, Path.Combine(lib, @"steamapps\common\Overwatch\Overwatch.exe"));
                }
            }
        }
        catch { }

        // 3. Battle.net Uninstall registry keys
        string[] bnetKeys =
        [
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Overwatch",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Overwatch"
        ];
        foreach (string subKey in bnetKeys)
        {
            try
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(subKey);
                string? installDir = key?.GetValue("InstallLocation") as string;
                if (!string.IsNullOrWhiteSpace(installDir))
                {
                    AddIfExists(discovered, Path.Combine(installDir, @"_retail_\Overwatch.exe"));
                    AddIfExists(discovered, Path.Combine(installDir, "Overwatch.exe"));
                }
            }
            catch { }
        }

        // 4. Default fallback locations
        AddIfExists(discovered, @"C:\Program Files (x86)\Overwatch\_retail_\Overwatch.exe");
        AddIfExists(discovered, @"C:\Program Files\Overwatch\_retail_\Overwatch.exe");
        AddIfExists(discovered, @"D:\Games\Overwatch\_retail_\Overwatch.exe");

        return discovered.ToList();
    }

    /// <summary>
    /// Passive Overwatch.exe presence & PID check using OS process snapshot only.
    /// Never calls OpenProcess on Overwatch.exe (anti-cheat safe).
    /// </summary>
    public static OverwatchProcessStatus GetOverwatchProcessStatus()
    {
        Process[] procs = Process.GetProcessesByName("Overwatch");
        if (procs.Length == 0)
        {
            return new OverwatchProcessStatus(false, null, false, null);
        }

        try
        {
            int pid = procs[0].Id;
            return new OverwatchProcessStatus(true, pid, IsOverwatchAdmin: false, HotkeyWarning: null);
        }
        finally
        {
            foreach (Process p in procs) p.Dispose();
        }
    }

    private static void AddIfExists(HashSet<string> set, string candidate)
    {
        if (File.Exists(candidate))
        {
            set.Add(Path.GetFullPath(candidate));
        }
    }
}