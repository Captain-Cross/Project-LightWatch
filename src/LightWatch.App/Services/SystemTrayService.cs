// File: Project-LightWatch-App/src/LightWatch.App/Services/SystemTrayService.cs
// Purpose: Pure Win32 Windows 11 notification-area (system tray) icon & quick-action menu
//          for Project LightWatch (uses Locked Logo #3 .ico, survives explorer.exe restarts,
//          runs on a dedicated hidden message pump so WinUI 3's WndProc stays untouched).

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LightWatch.App.Services;

[SupportedOSPlatform("windows")]
public sealed class SystemTrayService : IDisposable
{
    private const uint WM_NULL = 0x0000;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_APP = 0x8000;
    private const uint WM_TRAYICON = WM_APP + 42;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x0010;
    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_BOTTOMALIGN = 0x0020;

    private const uint CMD_OPEN = 1001;
    private const uint CMD_PROFILE_1 = 1011;
    private const uint CMD_PROFILE_2 = 1012;
    private const uint CMD_PROFILE_3 = 1013;
    private const uint CMD_PANIC = 1020;
    private const uint CMD_QUIT = 1099;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    private readonly string _iconPath;
    private readonly Func<(string P1, string P2, string P3, string Status)> _menuStateProvider;

    private Thread? _pumpThread;
    private WndProcDelegate? _wndProc;
    private IntPtr _hwnd = IntPtr.Zero;
    private IntPtr _hInstance = IntPtr.Zero;
    private IntPtr _hIcon = IntPtr.Zero;
    private bool _ownsIcon;
    private string? _className;
    private uint _wmTaskbarCreated;
    private string _currentTooltip = "Project LightWatch — Passive";
    private bool _iconAdded;
    private bool _disposed;

    public event Action? OpenRequested;
    public event Action<int>? ProfileRequested;
    public event Action? PanicRequested;
    public event Action? QuitRequested;

    public SystemTrayService(string iconPath, Func<(string P1, string P2, string P3, string Status)> menuStateProvider)
    {
        _iconPath = iconPath;
        _menuStateProvider = menuStateProvider;
    }

    public void Start()
    {
        if (_pumpThread != null) return;

        _className = "LightWatch_TraySink_" + Guid.NewGuid().ToString("N");
        _pumpThread = new Thread(PumpLoop)
        {
            IsBackground = true,
            Name = "LightWatch_Tray_Pump"
        };
        _pumpThread.Start();
    }

    public void UpdateTooltip(string tooltip)
    {
        _currentTooltip = tooltip.Length > 120 ? tooltip[..120] : tooltip;
        if (_hwnd != IntPtr.Zero && _iconAdded)
        {
            var nid = BuildIconData();
            Shell_NotifyIconW(NIM_MODIFY, ref nid);
        }
    }

    private void PumpLoop()
    {
        try
        {
            _hInstance = GetModuleHandleW(null);
            _wmTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
            _wndProc = WndProc;

            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = _hInstance,
                lpszClassName = _className!
            };

            if (RegisterClassExW(ref wc) == 0) return;

            _hwnd = CreateWindowExW(0, _className!, "LightWatch Tray Sink", 0, 0, 0, 0, 0,
                IntPtr.Zero, IntPtr.Zero, _hInstance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) return;

            if (File.Exists(_iconPath))
            {
                _hIcon = LoadImageW(IntPtr.Zero, _iconPath, IMAGE_ICON, 16, 16, LR_LOADFROMFILE);
                _ownsIcon = _hIcon != IntPtr.Zero;
            }
            if (_hIcon == IntPtr.Zero)
            {
                _hIcon = LoadIconW(IntPtr.Zero, new IntPtr(32512)); // IDI_APPLICATION fallback
                _ownsIcon = false;
            }

            AddTrayIcon();

            while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch { }
        finally
        {
            RemoveTrayIcon();
            if (_ownsIcon && _hIcon != IntPtr.Zero)
            {
                DestroyIcon(_hIcon);
                _hIcon = IntPtr.Zero;
            }
            if (!string.IsNullOrEmpty(_className) && _hInstance != IntPtr.Zero)
            {
                UnregisterClassW(_className, _hInstance);
            }
        }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (_wmTaskbarCreated != 0 && msg == _wmTaskbarCreated)
        {
            AddTrayIcon();
            return IntPtr.Zero;
        }

        switch (msg)
        {
            case WM_TRAYICON:
                uint mouseEvent = (uint)(lParam.ToInt64() & 0xFFFF);
                if (mouseEvent == WM_LBUTTONUP || mouseEvent == WM_LBUTTONDBLCLK)
                {
                    OpenRequested?.Invoke();
                }
                else if (mouseEvent == WM_RBUTTONUP)
                {
                    ShowContextMenu();
                }
                return IntPtr.Zero;

            case WM_CLOSE:
                DestroyWindow(hWnd);
                return IntPtr.Zero;

            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;

            default:
                return DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    private void ShowContextMenu()
    {
        IntPtr hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;

        try
        {
            (string p1, string p2, string p3, string status) = _menuStateProvider();

            AppendMenuW(hMenu, MF_STRING, new UIntPtr(CMD_OPEN), $"Open Project LightWatch ({status})");
            AppendMenuW(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MF_STRING, new UIntPtr(CMD_PROFILE_1), $"Profile 1: {p1}");
            AppendMenuW(hMenu, MF_STRING, new UIntPtr(CMD_PROFILE_2), $"Profile 2: {p2}");
            AppendMenuW(hMenu, MF_STRING, new UIntPtr(CMD_PROFILE_3), $"Profile 3: {p3}");
            AppendMenuW(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MF_STRING, new UIntPtr(CMD_PANIC), "Panic Reset (Clear All Blocks)");
            AppendMenuW(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MF_STRING, new UIntPtr(CMD_QUIT), "Quit & Unblock All");

            GetCursorPos(out POINT pt);
            SetForegroundWindow(_hwnd);
            uint cmd = TrackPopupMenuEx(hMenu, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            PostMessageW(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case CMD_OPEN:      OpenRequested?.Invoke(); break;
                case CMD_PROFILE_1: ProfileRequested?.Invoke(1); break;
                case CMD_PROFILE_2: ProfileRequested?.Invoke(2); break;
                case CMD_PROFILE_3: ProfileRequested?.Invoke(3); break;
                case CMD_PANIC:     PanicRequested?.Invoke(); break;
                case CMD_QUIT:      QuitRequested?.Invoke(); break;
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    private NOTIFYICONDATAW BuildIconData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = WM_TRAYICON,
        hIcon = _hIcon,
        szTip = _currentTooltip,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private void AddTrayIcon()
    {
        if (_hwnd == IntPtr.Zero) return;
        var nid = BuildIconData();
        _iconAdded = Shell_NotifyIconW(NIM_ADD, ref nid);
    }

    private void RemoveTrayIcon()
    {
        if (_hwnd == IntPtr.Zero || !_iconAdded) return;
        var nid = BuildIconData();
        Shell_NotifyIconW(NIM_DELETE, ref nid);
        _iconAdded = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_hwnd != IntPtr.Zero)
        {
            PostMessageW(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            _hwnd = IntPtr.Zero;
        }

        if (_pumpThread != null && _pumpThread.IsAlive)
        {
            _pumpThread.Join(1200);
            _pumpThread = null;
        }
    }
}