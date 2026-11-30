// File: Project-LightWatch-App/src/LightWatch.App/App.xaml.cs
// Purpose: WinUI 3 application entry point with Single-Instance Mutex + Named Pipe IPC,
//          HKCU lightwatch:// URI registration, and crash-safe global exception handlers
//          that immediately flush WFP filters and write PII-sanitized crash logs.

using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using LightWatch.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.Win32;

namespace LightWatch.App;

[SupportedOSPlatform("windows10.0.22000.0")]
public partial class App : Application
{
    private const string PipeName = "ProjectLightWatch_Ipc_v1";
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private static Mutex? _singleInstanceMutex;
    private CancellationTokenSource? _ipcCts;

    public static LightWatchRuntimeService Runtime { get; private set; } = null!;
    public static MainWindow? MainWindowInstance { get; private set; }

    public App()
    {
        InitializeComponent();
        WireGlobalCrashHandlers();
    }

    private void WireGlobalCrashHandlers()
    {
        UnhandledException += (_, e) =>
        {
            HandleFatalCrash("WinUI.UnhandledException", e.Exception);
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            HandleFatalCrash("AppDomain.UnhandledException", e.ExceptionObject as Exception);
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteSanitizedCrashLog("TaskScheduler.UnobservedTaskException", e.Exception);
            e.SetObserved();
        };
    }

    private static void HandleFatalCrash(string source, Exception? ex)
    {
        // Priority 1: Immediately flush WFP filters so a crash can never strand Overwatch routing
        try { Runtime?.Wfp?.PanicUnblock(); } catch { }
        WriteSanitizedCrashLog(source, ex);
    }

    private static void WriteSanitizedCrashLog(string source, Exception? ex)
    {
        try
        {
            string logDir = Path.Combine(AppContext.BaseDirectory, "logs");
            Directory.CreateDirectory(logDir);
            string file = Path.Combine(logDir, $"crash_{DateTime.UtcNow:yyyyMMdd_HHmmss}.txt");

            string raw = $"[{DateTime.UtcNow:O}] {source}\r\n{ex}\r\n";
            if (!string.IsNullOrWhiteSpace(Environment.UserName))
            {
                raw = Regex.Replace(raw, Regex.Escape(Environment.UserName), "<USER>", RegexOptions.IgnoreCase);
            }
            if (!string.IsNullOrWhiteSpace(Environment.MachineName))
            {
                raw = Regex.Replace(raw, Regex.Escape(Environment.MachineName), "<PC>", RegexOptions.IgnoreCase);
            }

            File.WriteAllText(file, raw, Encoding.UTF8);
        }
        catch { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        string[] cmdArgs = Environment.GetCommandLineArgs();
        string? deepLink = cmdArgs.FirstOrDefault(a =>
            a.StartsWith("lightwatch://", StringComparison.OrdinalIgnoreCase));

        _singleInstanceMutex = new Mutex(true, @"Local\ProjectLightWatch_SingleInstance_v1", out bool createdNew);
        if (!createdNew)
        {
            if (!string.IsNullOrWhiteSpace(deepLink))
            {
                TryForwardUriToRunningInstance(deepLink);
            }

            IntPtr existingHwnd = FindWindowW(null, "Project LightWatch");
            if (existingHwnd != IntPtr.Zero)
            {
                ShowWindow(existingHwnd, SW_RESTORE);
                SetForegroundWindow(existingHwnd);
            }
            Environment.Exit(0);
            return;
        }

        EnsureLightWatchUriProtocolRegistered();

        Runtime = new LightWatchRuntimeService();
        Runtime.Start();

        bool startMinimized = cmdArgs.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase)) &&
                              string.IsNullOrWhiteSpace(deepLink);

        MainWindowInstance = new MainWindow();
        MainWindowInstance.Closed += (_, _) =>
        {
            _ipcCts?.Cancel();
            _ipcCts?.Dispose();
            Runtime.Dispose();
            try
            {
                _singleInstanceMutex?.ReleaseMutex();
                _singleInstanceMutex?.Dispose();
            }
            catch { }
        };

        StartIpcPipeServer();

        if (startMinimized && Runtime.Settings.MinimizeToTray)
        {
            MainWindowInstance.HideToTray();
        }
        else
        {
            MainWindowInstance.Activate();
        }

        if (!string.IsNullOrWhiteSpace(deepLink))
        {
            MainWindowInstance.HandleDeepLinkUri(deepLink);
        }
    }

    private void StartIpcPipeServer()
    {
        _ipcCts = new CancellationTokenSource();
        CancellationToken ct = _ipcCts.Token;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.In,
                        maxNumberOfServerInstances: 2,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    string? uri = await reader.ReadLineAsync(ct).ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(uri))
                    {
                        MainWindowInstance?.HandleDeepLinkUri(uri.Trim());
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    try { await Task.Delay(250, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        }, ct);
    }

    private static void TryForwardUriToRunningInstance(string uri)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(1200);
            using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
            writer.WriteLine(uri);
        }
        catch { }
    }

    private static void EnsureLightWatchUriProtocolRegistered()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;

            using RegistryKey? root = Registry.CurrentUser.CreateSubKey(@"Software\Classes\lightwatch");
            if (root == null) return;

            root.SetValue(string.Empty, "URL:Project LightWatch Protocol", RegistryValueKind.String);
            root.SetValue("URL Protocol", string.Empty, RegistryValueKind.String);

            using RegistryKey? iconKey = root.CreateSubKey("DefaultIcon");
            iconKey?.SetValue(string.Empty, $"\"{exePath}\",0", RegistryValueKind.String);

            using RegistryKey? cmdKey = root.CreateSubKey(@"shell\open\command");
            cmdKey?.SetValue(string.Empty, $"\"{exePath}\" \"%1\"", RegistryValueKind.String);
        }
        catch { }
    }
}
