// File: Project-LightWatch-App/src/LightWatch.App/App.xaml.cs
// Purpose: WinUI 3 application entry point with Single-Instance Mutex guard, --minimized
//          tray-startup support, and clean WFP/ETW/Tray shutdown teardown.

using System.Runtime.InteropServices;
using LightWatch.App.Services;
using Microsoft.UI.Xaml;

namespace LightWatch.App;

public partial class App : Application
{
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private static Mutex? _singleInstanceMutex;

    public static LightWatchRuntimeService Runtime { get; private set; } = null!;
    public static MainWindow? MainWindowInstance { get; private set; }

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Single-instance guard: focus existing window instead of spawning duplicate sessions
        _singleInstanceMutex = new Mutex(true, @"Local\ProjectLightWatch_SingleInstance_v1", out bool createdNew);
        if (!createdNew)
        {
            IntPtr existingHwnd = FindWindowW(null, "Project LightWatch");
            if (existingHwnd != IntPtr.Zero)
            {
                ShowWindow(existingHwnd, SW_RESTORE);
                SetForegroundWindow(existingHwnd);
            }
            Environment.Exit(0);
            return;
        }

        Runtime = new LightWatchRuntimeService();
        Runtime.Start();

        bool startMinimized = Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        MainWindowInstance = new MainWindow();
        MainWindowInstance.Closed += (_, _) =>
        {
            Runtime.Dispose();
            try
            {
                _singleInstanceMutex?.ReleaseMutex();
                _singleInstanceMutex?.Dispose();
            }
            catch { }
        };

        if (startMinimized && Runtime.Settings.MinimizeToTray)
        {
            MainWindowInstance.HideToTray();
        }
        else
        {
            MainWindowInstance.Activate();
        }
    }
}