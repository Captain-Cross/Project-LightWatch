// File: Project-LightWatch-App/src/LightWatch.Core/Native/StartupTaskService.cs
// Purpose: Registers/removes a Windows Task Scheduler logon task with HIGHEST privileges
//          so elevated LightWatch.exe starts automatically at Windows logon with zero UAC prompt.

using System.Diagnostics;
using System.Runtime.Versioning;

namespace LightWatch.Core.Native;

public sealed record StartupTaskResult(bool Success, bool IsEnabled, string Message);

[SupportedOSPlatform("windows")]
public static class StartupTaskService
{
    public const string TaskName = "ProjectLightWatch_AutoStart";

    public static bool IsStartupEnabled()
    {
        try
        {
            (int exitCode, _, _) = RunSchtasks($"/Query /TN \"{TaskName}\"");
            return exitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static StartupTaskResult EnableStartup(string executablePath, string arguments = "--minimized")
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            return new StartupTaskResult(false, false, "LightWatch.exe path not found.");
        }

        string fullPath = Path.GetFullPath(executablePath);
        string taskCommand = string.IsNullOrWhiteSpace(arguments)
            ? $"\\\"{fullPath}\\\""
            : $"\\\"{fullPath}\\\" {arguments}";

        (int exitCode, _, string stdErr) = RunSchtasks(
            $"/Create /TN \"{TaskName}\" /TR \"{taskCommand}\" /SC ONLOGON /RL HIGHEST /F");

        if (exitCode == 0)
        {
            return new StartupTaskResult(true, true, "LightWatch will start automatically when Windows logs in.");
        }

        return new StartupTaskResult(false, false, $"Could not enable startup task: {stdErr.Trim()}");
    }

    public static StartupTaskResult DisableStartup()
    {
        (int exitCode, _, string stdErr) = RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
        if (exitCode == 0 || stdErr.Contains("cannot find", StringComparison.OrdinalIgnoreCase))
        {
            return new StartupTaskResult(true, false, "Removed LightWatch from Windows startup.");
        }

        return new StartupTaskResult(false, IsStartupEnabled(), $"Could not disable startup task: {stdErr.Trim()}");
    }

    private static (int ExitCode, string StdOut, string StdErr) RunSchtasks(string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using Process proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start schtasks.exe.");

        string stdOut = proc.StandardOutput.ReadToEnd();
        string stdErr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(5000);
        return (proc.ExitCode, stdOut, stdErr);
    }
}