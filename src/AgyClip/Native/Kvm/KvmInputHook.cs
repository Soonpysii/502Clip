using System.Diagnostics;
using System.Runtime.InteropServices;
using AgyClip.Models;

namespace AgyClip.Native.Kvm;

/// <summary>
/// Best-practice Windows Raw Input (WM_INPUT) + low-level swallow hook pump for Software KVM Master PCs.
/// Hardware mouse deltas come directly from WM_INPUT (RIDEV_INPUTSINK) on a hidden HWND_MESSAGE window,
/// making them 100% immune to SetCursorPos, screen-edge clamping, and mixed-DPI scaling.
/// WH_MOUSE_LL and WH_KEYBOARD_LL ONLY swallow events while ControllingPeer is active.
/// </summary>
public sealed class KvmInputHook : IDisposable
{
    private const string MsgWindowClassName = "AgyClipKvmRawInputMsgWnd";
    private const int ERROR_CLASS_ALREADY_EXISTS = 1410;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_INPUT = 0x00FF;
    private const uint WM_APP = 0x8000;
    private const uint WM_APP_ENTER_CONTROL = WM_APP + 1;
    private const uint WM_APP_EXIT_CONTROL = WM_APP + 2;

    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const int WM_XBUTTONUP = 0x020C;
    private const int WM_MOUSEHWHEEL = 0x020E;

    private const uint LLKHF_EXTENDED = 0x01;
    private const uint LLKHF_LOWER_IL_INJECTED = 0x02;
    private const uint LLKHF_INJECTED = 0x10;
    private const uint LLMHF_INJECTED = 0x01;
    private const uint LLMHF_LOWER_IL_INJECTED = 0x02;

    private const uint RID_INPUT = 0x10000003;
    private const uint RIM_TYPEMOUSE = 0;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint RIDEV_REMOVE = 0x00000001;
    private const ushort MOUSE_MOVE_ABSOLUTE = 0x0001;

    private const uint VK_CONTROL = 0x11;
    private const uint VK_MENU = 0x12;
    private const uint VK_ESCAPE = 0x1B;
    private const uint VK_HOME = 0x24;
    private const uint VK_LCONTROL = 0xA2;
    private const uint VK_RCONTROL = 0xA3;
    private const uint VK_LMENU = 0xA4;
    private const uint VK_RMENU = 0xA5;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private delegate IntPtr LowLevelHookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    // x64: 4+4+8+8 = 24 bytes
    [StructLayout(LayoutKind.Sequential)]
    public struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public IntPtr hDevice;
        public IntPtr wParam;
    }

    // x64: Explicit layout = 24 bytes (matches Win32 RAWMOUSE union layout)
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    public struct RAWMOUSE
    {
        [FieldOffset(0)] public ushort usFlags;
        [FieldOffset(4)] public uint ulButtons;
        [FieldOffset(4)] public ushort usButtonFlags;
        [FieldOffset(6)] public ushort usButtonData;
        [FieldOffset(8)] public uint ulRawButtons;
        [FieldOffset(12)] public int lLastX;
        [FieldOffset(16)] public int lLastY;
        [FieldOffset(20)] public uint ulExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public int cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelHookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    private static readonly object ClassLock = new();
    private static readonly WndProcDelegate MsgWndProcDelegate = MsgWndProc;
    private static bool _classRegistered;
    private static KvmInputHook? _activeInstance;

    private readonly object _lifecycleLock = new();
    private readonly object _warpLock = new();
    private readonly LowLevelHookProc _keyboardProc;
    private readonly LowLevelHookProc _mouseProc;
    private Thread? _hookThread;
    private ManualResetEventSlim? _readyEvent;
    private uint _hookThreadId;
    private IntPtr _hMod;
    private IntPtr _msgHwnd;
    private IntPtr _keyboardHook;
    private IntPtr _mouseHook;
    private IntPtr _rawBuf = IntPtr.Zero;
    private uint _rawBufSize;
    private int _pendingParkX;
    private int _pendingParkY;
    private bool _hasPendingReturn;
    private int _pendingReturnX;
    private int _pendingReturnY;

    private bool _hasLastAbs;
    private int _lastAbsX;
    private int _lastAbsY;

    private volatile bool _isControllingPeer;
    private volatile bool _isPaused;
    private bool _physCtrlDown;
    private bool _physAltDown;
    private int _escapeDispatched;
    private bool _disposed;

    public bool IsInstalled => _hookThread is not null;
    public bool IsControllingPeer => _isControllingPeer;

    /// <summary>Fired ONLY on real hardware Raw Input mouse movement while in ConnectedIdle mode.</summary>
    public event Action<int, int, int, int>? LocalPhysicalMouseDeltaObserved;

    /// <summary>Fired ONLY on real hardware Raw Input mouse movement while in ControllingPeer mode.</summary>
    public event Action<short, short>? RemoteMouseDeltaCaptured;

    public event Action<RemoteMouseButtonKind, bool>? RemoteMouseButtonCaptured;
    public event Action<short, short>? RemoteMouseWheelCaptured;
    public event Action<ushort, ushort, RemoteKeyFlags>? RemoteKeyCaptured;
    public event Action? EmergencyEscapeRequested;

    public KvmInputHook()
    {
        _keyboardProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;
    }

    /// <summary>
    /// Pure helper translating a Win32 RAWMOUSE report into relative hardware (dx, dy) deltas.
    /// Rejects injected events (hDevice == IntPtr.Zero).
    /// </summary>
    public static bool TryParseRawMouseDelta(
        IntPtr hDevice,
        ushort usFlags,
        int lLastX,
        int lLastY,
        ref bool hasLastAbs,
        ref int lastAbsX,
        ref int lastAbsY,
        out int dx,
        out int dy)
    {
        dx = 0;
        dy = 0;
        if (hDevice == IntPtr.Zero)
            return false;

        if ((usFlags & MOUSE_MOVE_ABSOLUTE) != 0)
        {
            if (!hasLastAbs)
            {
                hasLastAbs = true;
                lastAbsX = lLastX;
                lastAbsY = lLastY;
                return false;
            }
            dx = lLastX - lastAbsX;
            dy = lLastY - lastAbsY;
            lastAbsX = lLastX;
            lastAbsY = lLastY;
            return dx != 0 || dy != 0;
        }

        hasLastAbs = false;
        dx = lLastX;
        dy = lLastY;
        return dx != 0 || dy != 0;
    }

    private static IntPtr EnsureMessageClassRegistered()
    {
        lock (ClassLock)
        {
            IntPtr hInstance = GetModuleHandleW(null);
            if (_classRegistered) return hInstance;

            var wc = new WNDCLASSEXW
            {
                cbSize = Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = MsgWndProcDelegate,
                hInstance = hInstance,
                lpszClassName = MsgWindowClassName
            };

            ushort atom = RegisterClassExW(ref wc);
            if (atom != 0 || Marshal.GetLastWin32Error() == ERROR_CLASS_ALREADY_EXISTS)
                _classRegistered = true;

            return hInstance;
        }
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_disposed || _hookThread is not null) return;
            _readyEvent = new ManualResetEventSlim(false);
            _hookThread = new Thread(HookThreadLoop)
            {
                IsBackground = true,
                Name = "502Clip-KvmHook",
                Priority = ThreadPriority.AboveNormal
            };
            _hookThread.SetApartmentState(ApartmentState.STA);
            _hookThread.Start();
            _readyEvent.Wait(2000);
        }
    }

    public void Stop()
    {
        Thread? thread;
        uint tid;
        ManualResetEventSlim? ready;
        lock (_lifecycleLock)
        {
            _isControllingPeer = false;
            _physCtrlDown = false;
            _physAltDown = false;
            thread = _hookThread;
            tid = _hookThreadId;
            ready = _readyEvent;
            _hookThread = null;
            _hookThreadId = 0;
            _readyEvent = null;
        }

        if (tid != 0)
            try { PostThreadMessage(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero); } catch { }
        try { thread?.Join(500); } catch { }
        try { ready?.Dispose(); } catch { }
    }

    public void EnterControllingPeer(int parkX, int parkY)
    {
        lock (_warpLock)
        {
            _pendingParkX = parkX;
            _pendingParkY = parkY;
        }
        _physCtrlDown = false;
        _physAltDown = false;
        _hasLastAbs = false;
        Interlocked.Exchange(ref _escapeDispatched, 0);
        _isControllingPeer = true;

        if (GetCurrentThreadId() == _hookThreadId)
        {
            ApplyEnterControlOnThread();
            return;
        }

        IntPtr hwnd = _msgHwnd;
        if (hwnd != IntPtr.Zero)
            PostMessage(hwnd, WM_APP_ENTER_CONTROL, IntPtr.Zero, IntPtr.Zero);
        else
            try { SetCursorPos(parkX, parkY); } catch { }
    }

    public void ExitControllingPeer(int? returnX = null, int? returnY = null)
    {
        _isControllingPeer = false;
        _physCtrlDown = false;
        _physAltDown = false;
        _hasLastAbs = false;
        lock (_warpLock)
        {
            _hasPendingReturn = returnX.HasValue && returnY.HasValue;
            if (_hasPendingReturn)
            {
                _pendingReturnX = returnX!.Value;
                _pendingReturnY = returnY!.Value;
            }
        }

        if (GetCurrentThreadId() == _hookThreadId)
        {
            ApplyExitControlOnThread();
            return;
        }

        IntPtr hwnd = _msgHwnd;
        if (hwnd != IntPtr.Zero)
            PostMessage(hwnd, WM_APP_EXIT_CONTROL, IntPtr.Zero, IntPtr.Zero);
        else if (returnX.HasValue && returnY.HasValue)
            try { SetCursorPos(returnX.Value, returnY.Value); } catch { }
    }

    private void InstallControlHooksOnThread()
    {
        if (_keyboardHook == IntPtr.Zero)
            _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, _hMod, 0);
        if (_mouseHook == IntPtr.Zero)
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, _hMod, 0);
    }

    private void UninstallControlHooksOnThread()
    {
        if (_keyboardHook != IntPtr.Zero)
        {
            try { UnhookWindowsHookEx(_keyboardHook); } catch { }
            _keyboardHook = IntPtr.Zero;
        }
        if (_mouseHook != IntPtr.Zero)
        {
            try { UnhookWindowsHookEx(_mouseHook); } catch { }
            _mouseHook = IntPtr.Zero;
        }
    }

    private void ApplyEnterControlOnThread()
    {
        if (_disposed || !_isControllingPeer || _isPaused)
            return;
        InstallControlHooksOnThread();
        int px, py;
        lock (_warpLock)
        {
            px = _pendingParkX;
            py = _pendingParkY;
        }
        try { SetCursorPos(px, py); } catch { }
    }

    private void ApplyExitControlOnThread()
    {
        if (_isControllingPeer)
            return;
        UninstallControlHooksOnThread();
        bool hasReturn;
        int rx = 0, ry = 0;
        lock (_warpLock)
        {
            hasReturn = _hasPendingReturn;
            rx = _pendingReturnX;
            ry = _pendingReturnY;
            _hasPendingReturn = false;
        }
        if (hasReturn)
            try { SetCursorPos(rx, ry); } catch { }
    }

    public void SetPaused(bool paused)
    {
        _isPaused = paused;
        if (paused && _isControllingPeer)
            ExitControllingPeer();
    }

    private void HookThreadLoop()
    {
        _hookThreadId = GetCurrentThreadId();
        _activeInstance = this;

        _hMod = EnsureMessageClassRegistered();
        _msgHwnd = CreateWindowExW(0, MsgWindowClassName, string.Empty, 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, _hMod, IntPtr.Zero);

        if (_msgHwnd != IntPtr.Zero)
        {
            var rid = new[]
            {
                new RAWINPUTDEVICE
                {
                    usUsagePage = 0x01, // Generic Desktop
                    usUsage = 0x02,     // Mouse
                    dwFlags = RIDEV_INPUTSINK,
                    hwndTarget = _msgHwnd
                }
            };
            RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        }

        // Low-level hooks are installed ON DEMAND only while ControllingPeer is active
        // so Windows never silently drops them during idle browsing.
        try { _readyEvent?.Set(); } catch { }

        try
        {
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            if (_msgHwnd != IntPtr.Zero)
            {
                try
                {
                    var remove = new[]
                    {
                        new RAWINPUTDEVICE
                        {
                            usUsagePage = 0x01,
                            usUsage = 0x02,
                            dwFlags = RIDEV_REMOVE,
                            hwndTarget = IntPtr.Zero
                        }
                    };
                    RegisterRawInputDevices(remove, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
                }
                catch { }
                try { DestroyWindow(_msgHwnd); } catch { }
                _msgHwnd = IntPtr.Zero;
            }

            UninstallControlHooksOnThread();

            if (_rawBuf != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_rawBuf);
                _rawBuf = IntPtr.Zero;
                _rawBufSize = 0;
            }

            if (ReferenceEquals(_activeInstance, this))
                _activeInstance = null;
        }
    }

    private static IntPtr MsgWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        var inst = _activeInstance;
        if (inst is not null)
        {
            if (msg == WM_INPUT)
            {
                inst.HandleRawInput(lParam);
                return IntPtr.Zero;
            }
            if (msg == WM_APP_ENTER_CONTROL)
            {
                inst.ApplyEnterControlOnThread();
                return IntPtr.Zero;
            }
            if (msg == WM_APP_EXIT_CONTROL)
            {
                inst.ApplyExitControlOnThread();
                return IntPtr.Zero;
            }
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void HandleRawInput(IntPtr hRawInput)
    {
        if (_disposed || _isPaused) return;

        uint headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        uint size = 0;
        if (GetRawInputData(hRawInput, RID_INPUT, IntPtr.Zero, ref size, headerSize) != 0 || size < headerSize + 24)
            return;

        if (_rawBufSize < size)
        {
            if (_rawBuf != IntPtr.Zero) Marshal.FreeHGlobal(_rawBuf);
            _rawBufSize = Math.Max(size, 64);
            _rawBuf = Marshal.AllocHGlobal((int)_rawBufSize);
        }

        uint copied = GetRawInputData(hRawInput, RID_INPUT, _rawBuf, ref size, headerSize);
        if (copied < headerSize + 24) return;

        var header = Marshal.PtrToStructure<RAWINPUTHEADER>(_rawBuf);
        if (header.dwType != RIM_TYPEMOUSE) return;

        IntPtr mousePtr = IntPtr.Add(_rawBuf, (int)headerSize);
        var mouse = Marshal.PtrToStructure<RAWMOUSE>(mousePtr);

        if (!TryParseRawMouseDelta(
                header.hDevice,
                mouse.usFlags,
                mouse.lLastX,
                mouse.lLastY,
                ref _hasLastAbs,
                ref _lastAbsX,
                ref _lastAbsY,
                out int dx,
                out int dy))
        {
            return;
        }

        if (_isControllingPeer)
        {
            short sdx = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, dx));
            short sdy = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, dy));
            RemoteMouseDeltaCaptured?.Invoke(sdx, sdy);
        }
        else if (GetCursorPos(out var pt))
        {
            LocalPhysicalMouseDeltaObserved?.Invoke(pt.X, pt.Y, dx, dy);
        }
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // Only swallow local mouse events while actively controlling the peer PC.
        if (nCode >= 0 && !_disposed && _isControllingPeer && !_isPaused)
        {
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if ((info.flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) == 0)
            {
                int msg = wParam.ToInt32();
                switch (msg)
                {
                    case WM_MOUSEMOVE:
                        // Swallow only; true relative hardware deltas arrive via WM_INPUT.
                        return new IntPtr(1);
                    case WM_LBUTTONDOWN:
                        RemoteMouseButtonCaptured?.Invoke(RemoteMouseButtonKind.Left, true);
                        return new IntPtr(1);
                    case WM_LBUTTONUP:
                        RemoteMouseButtonCaptured?.Invoke(RemoteMouseButtonKind.Left, false);
                        return new IntPtr(1);
                    case WM_RBUTTONDOWN:
                        RemoteMouseButtonCaptured?.Invoke(RemoteMouseButtonKind.Right, true);
                        return new IntPtr(1);
                    case WM_RBUTTONUP:
                        RemoteMouseButtonCaptured?.Invoke(RemoteMouseButtonKind.Right, false);
                        return new IntPtr(1);
                    case WM_MBUTTONDOWN:
                        RemoteMouseButtonCaptured?.Invoke(RemoteMouseButtonKind.Middle, true);
                        return new IntPtr(1);
                    case WM_MBUTTONUP:
                        RemoteMouseButtonCaptured?.Invoke(RemoteMouseButtonKind.Middle, false);
                        return new IntPtr(1);
                    case WM_XBUTTONDOWN:
                    {
                        int xBtn = unchecked((int)((info.mouseData >> 16) & 0xFFFF));
                        RemoteMouseButtonCaptured?.Invoke(
                            xBtn == 2 ? RemoteMouseButtonKind.XButton2 : RemoteMouseButtonKind.XButton1, true);
                        return new IntPtr(1);
                    }
                    case WM_XBUTTONUP:
                    {
                        int xBtn = unchecked((int)((info.mouseData >> 16) & 0xFFFF));
                        RemoteMouseButtonCaptured?.Invoke(
                            xBtn == 2 ? RemoteMouseButtonKind.XButton2 : RemoteMouseButtonKind.XButton1, false);
                        return new IntPtr(1);
                    }
                    case WM_MOUSEWHEEL:
                    {
                        short deltaY = unchecked((short)((info.mouseData >> 16) & 0xFFFF));
                        if (deltaY != 0)
                            RemoteMouseWheelCaptured?.Invoke(deltaY, 0);
                        return new IntPtr(1);
                    }
                    case WM_MOUSEHWHEEL:
                    {
                        short deltaX = unchecked((short)((info.mouseData >> 16) & 0xFFFF));
                        if (deltaX != 0)
                            RemoteMouseWheelCaptured?.Invoke(0, deltaX);
                        return new IntPtr(1);
                    }
                }
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_disposed && _isControllingPeer && !_isPaused)
        {
            int msg = wParam.ToInt32();
            if (msg is WM_KEYDOWN or WM_KEYUP or WM_SYSKEYDOWN or WM_SYSKEYUP)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                if ((info.flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) == 0)
                {
                    bool isUp = msg is WM_KEYUP or WM_SYSKEYUP;
                    if (info.vkCode is VK_CONTROL or VK_LCONTROL or VK_RCONTROL)
                        _physCtrlDown = !isUp;
                    else if (info.vkCode is VK_MENU or VK_LMENU or VK_RMENU)
                        _physAltDown = !isUp;

                    bool asyncCtrl = (GetAsyncKeyState((int)VK_CONTROL) & 0x8000) != 0;
                    bool asyncAlt = (GetAsyncKeyState((int)VK_MENU) & 0x8000) != 0;

                    if (!isUp &&
                        (_physCtrlDown || asyncCtrl) &&
                        (_physAltDown || asyncAlt) &&
                        (info.vkCode == VK_ESCAPE || info.vkCode == VK_HOME))
                    {
                        if (Interlocked.Exchange(ref _escapeDispatched, 1) == 0)
                            ThreadPool.QueueUserWorkItem(_ => { try { EmergencyEscapeRequested?.Invoke(); } catch { } });
                        return new IntPtr(1);
                    }

                    var keyFlags = RemoteKeyFlags.None;
                    if (isUp) keyFlags |= RemoteKeyFlags.KeyUp;
                    if ((info.flags & LLKHF_EXTENDED) != 0) keyFlags |= RemoteKeyFlags.Extended;
                    RemoteKeyCaptured?.Invoke((ushort)info.vkCode, (ushort)info.scanCode, keyFlags);
                    return new IntPtr(1);
                }
            }
        }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
