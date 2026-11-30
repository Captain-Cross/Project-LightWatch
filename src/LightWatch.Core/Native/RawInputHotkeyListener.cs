// File: Project-LightWatch-App/src/LightWatch.Core/Native/RawInputHotkeyListener.cs
// Purpose: Anti-cheat-safe passive Win32 Raw Input global hotkey sink (RIDEV_INPUTSINK).
//          Phase 2.1: supports customizable bindings, top-row + Numpad aliases, Profile 1-3
//          hotkeys, Ctrl+Shift+1..4 game-mode switching, context-gated Ctrl+Alt+1..4/Down
//          New-IP tagging, AltGr immunity, and interactive key-capture for Settings rebinding.

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using LightWatch.Core.Models;

namespace LightWatch.Core.Native;

public sealed record HotkeyEvent(string Action, DateTime TimestampUtc);

public sealed class RawInputHotkeyListener : IDisposable
{
    private static readonly IntPtr HWND_MESSAGE = new(-3);
    private const uint WM_INPUT = 0x00FF;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_DESTROY = 0x0002;

    private const ushort HID_USAGE_PAGE_GENERIC = 0x01;
    private const ushort HID_USAGE_GENERIC_KEYBOARD = 0x06;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIM_TYPEKEYBOARD = 1;

    private const ushort RI_KEY_BREAK = 0x0001;
    private const ushort RI_KEY_E0 = 0x0002;

    public const ushort VK_SHIFT = 0x10;
    public const ushort VK_CONTROL = 0x11;
    public const ushort VK_MENU = 0x12;
    public const ushort VK_LEFT = 0x25;
    public const ushort VK_UP = 0x26;
    public const ushort VK_RIGHT = 0x27;
    public const ushort VK_DOWN = 0x28;
    public const ushort VK_1 = 0x31;
    public const ushort VK_2 = 0x32;
    public const ushort VK_3 = 0x33;
    public const ushort VK_4 = 0x34;
    public const ushort VK_NUMPAD0 = 0x60;
    public const ushort VK_NUMPAD9 = 0x69;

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
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public IntPtr hDevice;
        public IntPtr wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWKEYBOARD
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VKey;
        public uint Message;
        public uint ExtraInformation;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Beep(uint dwFreq, uint dwDuration);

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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(
        [MarshalAs(UnmanagedType.LPArray)] RAWINPUTDEVICE[] pRawInputDevices,
        uint uiNumDevices,
        uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(
        IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);

    private readonly ConcurrentQueue<HotkeyEvent> _eventQueue = new();
    private readonly ManualResetEventSlim _readySignal = new(false);
    private readonly object _bindingsLock = new();
    private List<HotkeyBinding> _bindings = GetDefaultBindings();

    private Thread? _pumpThread;
    private IntPtr _hwnd = IntPtr.Zero;
    private IntPtr _hInstance = IntPtr.Zero;
    private string? _windowClassName;
    private WndProcDelegate? _wndProcDelegate;
    private Exception? _startupError;
    private volatile bool _isRunning;
    private volatile bool _isNewIpPromptActive;
    private Action<HotkeyBinding>? _pendingCaptureCallback;
    private bool _disposed;

    private bool _leftCtrlDown;
    private bool _rightCtrlDown;
    private bool _leftAltDown;
    private bool _rightAltDown;
    private bool _shiftDown;
    private DateTime _lastTriggerUtc = DateTime.MinValue;
    private string _lastAction = string.Empty;

    public bool IsRunning => _isRunning;

    /// <summary>
    /// Must be set to true ONLY while the in-app "New Server Found" popup is displayed.
    /// Gates Ctrl+Alt+1..4 and Ctrl+Alt+Down so they never misfire during normal play.
    /// </summary>
    public bool IsNewIpPromptActive
    {
        get => _isNewIpPromptActive;
        set => _isNewIpPromptActive = value;
    }

    public event Action<HotkeyEvent>? HotkeyTriggered;

    public static List<HotkeyBinding> GetDefaultBindings() =>
    [
        // Core WFP & Match Feedback (Right modifiers keep AltGr completely immune)
        new HotkeyBinding { Action = "PANIC_DISCONNECT", Ctrl = true, Alt = true, RequireRightModifiers = true, VKey = VK_LEFT, DisplayLabel = "RCtrl + RAlt + Left" },
        new HotkeyBinding { Action = "RECONNECT", Ctrl = true, Alt = true, RequireRightModifiers = true, VKey = VK_RIGHT, DisplayLabel = "RCtrl + RAlt + Right" },
        new HotkeyBinding { Action = "UPVOTE", Ctrl = true, Alt = true, RequireRightModifiers = true, VKey = VK_UP, DisplayLabel = "RCtrl + RAlt + Up" },
        new HotkeyBinding { Action = "DOWNVOTE", Ctrl = true, Alt = true, RequireRightModifiers = true, VKey = VK_DOWN, DisplayLabel = "RCtrl + RAlt + Down" },

        // 3 Customizable Profiles (Top-row + Numpad)
        new HotkeyBinding { Action = "PROFILE_1", Ctrl = true, Alt = true, RequireRightModifiers = true, VKey = VK_1, AllowNumpadAlias = true, DisplayLabel = "RCtrl + RAlt + 1" },
        new HotkeyBinding { Action = "PROFILE_2", Ctrl = true, Alt = true, RequireRightModifiers = true, VKey = VK_2, AllowNumpadAlias = true, DisplayLabel = "RCtrl + RAlt + 2" },
        new HotkeyBinding { Action = "PROFILE_3", Ctrl = true, Alt = true, RequireRightModifiers = true, VKey = VK_3, AllowNumpadAlias = true, DisplayLabel = "RCtrl + RAlt + 3" },

        // Game Mode Quick Switch (Ctrl+Shift+1..4 + Numpad)
        new HotkeyBinding { Action = "MODE_COMPETITIVE", Ctrl = true, Shift = true, VKey = VK_1, AllowNumpadAlias = true, DisplayLabel = "Ctrl + Shift + 1" },
        new HotkeyBinding { Action = "MODE_QUICKPLAY", Ctrl = true, Shift = true, VKey = VK_2, AllowNumpadAlias = true, DisplayLabel = "Ctrl + Shift + 2" },
        new HotkeyBinding { Action = "MODE_ARCADE", Ctrl = true, Shift = true, VKey = VK_3, AllowNumpadAlias = true, DisplayLabel = "Ctrl + Shift + 3" },
        new HotkeyBinding { Action = "MODE_CUSTOM", Ctrl = true, Shift = true, VKey = VK_4, AllowNumpadAlias = true, DisplayLabel = "Ctrl + Shift + 4" },

        // Context-Gated New-IP Quick Tagging (Active ONLY while New Server Found popup is open)
        new HotkeyBinding { Action = "NEW_IP_TAG_1", Ctrl = true, Alt = true, VKey = VK_1, AllowNumpadAlias = true, ContextOnlyNewIp = true, DisplayLabel = "Ctrl + Alt + 1" },
        new HotkeyBinding { Action = "NEW_IP_TAG_2", Ctrl = true, Alt = true, VKey = VK_2, AllowNumpadAlias = true, ContextOnlyNewIp = true, DisplayLabel = "Ctrl + Alt + 2" },
        new HotkeyBinding { Action = "NEW_IP_TAG_3", Ctrl = true, Alt = true, VKey = VK_3, AllowNumpadAlias = true, ContextOnlyNewIp = true, DisplayLabel = "Ctrl + Alt + 3" },
        new HotkeyBinding { Action = "NEW_IP_TAG_4", Ctrl = true, Alt = true, VKey = VK_4, AllowNumpadAlias = true, ContextOnlyNewIp = true, DisplayLabel = "Ctrl + Alt + 4" },
        new HotkeyBinding { Action = "NEW_IP_NONE", Ctrl = true, Alt = true, VKey = VK_DOWN, ContextOnlyNewIp = true, DisplayLabel = "Ctrl + Alt + Down" }
    ];

    public void SetBindings(IEnumerable<HotkeyBinding>? customBindings)
    {
        List<HotkeyBinding> defaults = GetDefaultBindings();
        if (customBindings != null)
        {
            var overrides = customBindings.ToDictionary(b => b.Action, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < defaults.Count; i++)
            {
                if (overrides.TryGetValue(defaults[i].Action, out HotkeyBinding? custom) && (custom.VKey != 0 || string.Equals(custom.DisplayLabel, "Unbound", StringComparison.OrdinalIgnoreCase)))
                {
                    defaults[i] = custom;
                }
            }
        }

        lock (_bindingsLock)
        {
            _bindings = defaults;
        }
    }

    public IReadOnlyList<HotkeyBinding> GetActiveBindingsSnapshot()
    {
        lock (_bindingsLock) { return _bindings.ToArray(); }
    }

    public void BeginCaptureNextBinding(Action<HotkeyBinding> onCaptured) => _pendingCaptureCallback = onCaptured;
    public void CancelCapture() => _pendingCaptureCallback = null;

    /// <summary>
    /// Pure helper for matching a key press against active bindings (also used by xUnit tests).
    /// Context-only New-IP bindings take priority when IsNewIpPromptActive is true.
    /// </summary>
    public string? EvaluateMatch(ushort vKey, bool leftCtrl, bool rightCtrl, bool leftAlt, bool rightAlt, bool shift)
    {
        ushort normalizedKey = NormalizeNumpadKey(vKey);
        bool anyCtrl = leftCtrl || rightCtrl;
        bool anyAlt = leftAlt || rightAlt;

        List<HotkeyBinding> snapshot;
        lock (_bindingsLock) { snapshot = new List<HotkeyBinding>(_bindings); }

        // Evaluate context-gated New-IP bindings first when popup is visible
        IEnumerable<HotkeyBinding> ordered = _isNewIpPromptActive
            ? snapshot.OrderByDescending(b => b.ContextOnlyNewIp)
            : snapshot.Where(b => !b.ContextOnlyNewIp);

        foreach (HotkeyBinding b in ordered)
        {
            if (b.VKey == 0) continue;
            if (b.ContextOnlyNewIp && !_isNewIpPromptActive) continue;

            bool keyMatches = b.VKey == vKey || (b.AllowNumpadAlias && b.VKey == normalizedKey);
            if (!keyMatches) continue;

            if (b.Shift != shift) continue;

            if (b.RequireRightModifiers)
            {
                if (b.Ctrl && !rightCtrl) continue;
                if (!b.Ctrl && anyCtrl) continue;
                if (b.Alt && !rightAlt) continue;
                if (!b.Alt && anyAlt) continue;
            }
            else
            {
                if (b.Ctrl != anyCtrl) continue;
                if (b.Alt != anyAlt) continue;
            }

            return b.Action;
        }

        return null;
    }

    public static ushort NormalizeNumpadKey(ushort vKey)
    {
        if (vKey >= VK_NUMPAD0 && vKey <= VK_NUMPAD9)
        {
            return (ushort)(0x30 + (vKey - VK_NUMPAD0));
        }
        return vKey;
    }

    public static string FormatBindingLabel(HotkeyBinding b)
    {
        var parts = new List<string>();
        if (b.Ctrl) parts.Add(b.RequireRightModifiers ? "RCtrl" : "Ctrl");
        if (b.Alt) parts.Add(b.RequireRightModifiers ? "RAlt" : "Alt");
        if (b.Shift) parts.Add("Shift");
        parts.Add(FormatVKeyName(b.VKey));
        return string.Join(" + ", parts);
    }

    public static string FormatVKeyName(ushort vKey) => vKey switch
    {
        VK_LEFT => "Left",
        VK_RIGHT => "Right",
        VK_UP => "Up",
        VK_DOWN => "Down",
        >= 0x30 and <= 0x39 => ((char)vKey).ToString(),
        >= 0x41 and <= 0x5A => ((char)vKey).ToString(),
        >= VK_NUMPAD0 and <= VK_NUMPAD9 => $"Num{vKey - VK_NUMPAD0}",
        >= 0x70 and <= 0x7B => $"F{vKey - 0x6F}",
        _ => $"0x{vKey:X2}"
    };

    public void Start()
    {
        if (_isRunning) return;

        _startupError = null;
        _readySignal.Reset();
        _windowClassName = "LightWatch_RawInputSink_" + Guid.NewGuid().ToString("N");

        _pumpThread = new Thread(MessagePumpLoop)
        {
            IsBackground = true,
            Name = "LightWatch_RawInput_Pump"
        };
        _pumpThread.Start();

        if (!_readySignal.Wait(3000))
        {
            throw new TimeoutException("Raw Input hotkey window failed to initialize within 3 seconds.");
        }

        if (_startupError != null)
        {
            throw new InvalidOperationException($"Raw Input hotkey listener failed to start: {_startupError.Message}", _startupError);
        }
    }

    private void MessagePumpLoop()
    {
        try
        {
            _hInstance = GetModuleHandleW(null);
            _wndProcDelegate = WndProc;

            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                hInstance = _hInstance,
                lpszClassName = _windowClassName!
            };

            if (RegisterClassExW(ref wc) == 0)
            {
                throw new InvalidOperationException($"RegisterClassExW failed. Win32 error: {Marshal.GetLastWin32Error()}");
            }

            _hwnd = CreateWindowExW(0, _windowClassName!, "LightWatch RawInput Sink", 0, 0, 0, 0, 0,
                HWND_MESSAGE, IntPtr.Zero, _hInstance, IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
            {
                throw new InvalidOperationException($"CreateWindowExW failed. Win32 error: {Marshal.GetLastWin32Error()}");
            }

            var rid = new RAWINPUTDEVICE[]
            {
                new()
                {
                    usUsagePage = HID_USAGE_PAGE_GENERIC,
                    usUsage = HID_USAGE_GENERIC_KEYBOARD,
                    dwFlags = RIDEV_INPUTSINK,
                    hwndTarget = _hwnd
                }
            };

            if (!RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
                throw new InvalidOperationException($"RegisterRawInputDevices failed. Win32 error: {Marshal.GetLastWin32Error()}");
            }

            _isRunning = true;
            _readySignal.Set();

            while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            _startupError = ex;
            _readySignal.Set();
        }
        finally
        {
            _isRunning = false;
            if (!string.IsNullOrEmpty(_windowClassName) && _hInstance != IntPtr.Zero)
            {
                UnregisterClassW(_windowClassName, _hInstance);
            }
        }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_INPUT:
                ProcessRawInput(lParam);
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

    private void ProcessRawInput(IntPtr hRawInput)
    {
        uint headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        uint dwSize = 0;

        if (GetRawInputData(hRawInput, RID_INPUT, IntPtr.Zero, ref dwSize, headerSize) != 0 || dwSize < headerSize)
            return;

        IntPtr buffer = Marshal.AllocHGlobal((int)dwSize);
        try
        {
            if (GetRawInputData(hRawInput, RID_INPUT, buffer, ref dwSize, headerSize) != dwSize) return;

            RAWINPUTHEADER header = Marshal.PtrToStructure<RAWINPUTHEADER>(buffer);
            if (header.dwType != RIM_TYPEKEYBOARD) return;

            RAWKEYBOARD kb = Marshal.PtrToStructure<RAWKEYBOARD>(IntPtr.Add(buffer, (int)headerSize));
            bool isKeyUp = (kb.Flags & RI_KEY_BREAK) != 0;
            bool isE0 = (kb.Flags & RI_KEY_E0) != 0;

            if (kb.VKey == VK_CONTROL)
            {
                if (isE0) _rightCtrlDown = !isKeyUp; else _leftCtrlDown = !isKeyUp;
                return;
            }
            if (kb.VKey == VK_MENU)
            {
                if (isE0) _rightAltDown = !isKeyUp; else _leftAltDown = !isKeyUp;
                return;
            }
            if (kb.VKey == VK_SHIFT)
            {
                _shiftDown = !isKeyUp;
                return;
            }
            if (isKeyUp) return;

            // Interactive Click-to-Rebind capture mode (for Settings UI)
            Action<HotkeyBinding>? captureCb = _pendingCaptureCallback;
            if (captureCb != null)
            {
                bool anyCtrl = _leftCtrlDown || _rightCtrlDown;
                bool anyAlt = _leftAltDown || _rightAltDown;
                if (anyCtrl || anyAlt || _shiftDown)
                {
                    _pendingCaptureCallback = null;
                    bool rightOnly = _rightCtrlDown && _rightAltDown && !_leftCtrlDown && !_leftAltDown;
                    ushort norm = NormalizeNumpadKey(kb.VKey);
                    var captured = new HotkeyBinding
                    {
                        Ctrl = anyCtrl,
                        Alt = anyAlt,
                        Shift = _shiftDown,
                        RequireRightModifiers = rightOnly,
                        VKey = norm,
                        AllowNumpadAlias = norm is >= 0x30 and <= 0x39
                    };
                    captured.DisplayLabel = FormatBindingLabel(captured);
                    captureCb(captured);
                }
                return;
            }

            string? action = EvaluateMatch(kb.VKey, _leftCtrlDown, _rightCtrlDown, _leftAltDown, _rightAltDown, _shiftDown);
            if (action == null) return;

            DateTime now = DateTime.UtcNow;
            if (action == _lastAction && (now - _lastTriggerUtc).TotalMilliseconds < 350.0) return;

            _lastAction = action;
            _lastTriggerUtc = now;

            var ev = new HotkeyEvent(action, now);
            _eventQueue.Enqueue(ev);
            HotkeyTriggered?.Invoke(ev);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public HotkeyEvent[] DrainEvents()
    {
        if (_eventQueue.IsEmpty) return [];
        var list = new List<HotkeyEvent>();
        while (_eventQueue.TryDequeue(out HotkeyEvent? ev)) list.Add(ev);
        return list.ToArray();
    }

    public static void PlayAudioCueAsync(string action, bool enabled = true)
    {
        if (!enabled) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                switch (action)
                {
                    case "PANIC_DISCONNECT": Beep(880, 90); Beep(440, 140); break;
                    case "RECONNECT": Beep(523, 80); Beep(784, 110); break;
                    case "UPVOTE": Beep(659, 70); Beep(988, 90); break;
                    case "DOWNVOTE": Beep(392, 90); Beep(330, 120); break;
                    case "WARNING": Beep(1046, 80); Thread.Sleep(50); Beep(1046, 80); break;
                }
            }
            catch { }
        });
    }

    public void Stop()
    {
        if (_hwnd != IntPtr.Zero)
        {
            PostMessageW(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            _hwnd = IntPtr.Zero;
        }

        if (_pumpThread != null && _pumpThread.IsAlive)
        {
            _pumpThread.Join(1500);
            _pumpThread = null;
        }
        _isRunning = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        Stop();
        _readySignal.Dispose();
        _disposed = true;
    }
}