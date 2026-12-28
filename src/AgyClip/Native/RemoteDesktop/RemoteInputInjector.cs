using System.Runtime.InteropServices;
using System.Security.Principal;
using AgyClip.Models;

namespace AgyClip.Native.RemoteDesktop;

public interface IRemoteInputInjector
{
    void InjectMouseMove(RemoteDisplayInfo display, ushort normX, ushort normY);
    void InjectMouseButton(RemoteDisplayInfo display, ushort normX, ushort normY, RemoteMouseButtonKind button, bool isDown);
    void InjectMouseWheel(RemoteDisplayInfo display, ushort normX, ushort normY, short deltaY, short deltaX);
    void InjectAbsolutePixelMove(int screenX, int screenY);
    void InjectRelativeMouseMove(int dx, int dy);
    bool TryGetCursorPosition(out int screenX, out int screenY);
    void InjectCurrentMouseButton(RemoteMouseButtonKind button, bool isDown);
    void InjectCurrentMouseWheel(short deltaY, short deltaX);
    void WakeCursorVisibility();
    void InjectKey(ushort virtualKey, ushort scanCode, RemoteKeyFlags flags);
    void InjectSpecialShortcut(RemoteSpecialShortcut shortcut);
    void ReleaseAllInputs();
    bool IsForegroundWindowElevated();
    bool IsCurrentProcessElevated();
}

/// <summary>
/// Precision Win32 SendInput injector with:
/// - Exact multi-monitor negative-coordinate Virtual Desktop absolute mapping (MOUSEEVENTF_VIRTUALDESK)
/// - Hardware ScanCode + Extended-key forwarding (preserves Left/Right modifiers, Numpad, Remote IME)
/// - Tracked held-state table guaranteeing zero stuck keys/buttons on focus loss or disconnect
/// - UIPI elevated-foreground-window detection
/// </summary>
public sealed class Win32RemoteInputInjector : IRemoteInputInjector
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_XDOWN = 0x0080;
    private const uint MOUSEEVENTF_XUP = 0x0100;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint XBUTTON1 = 0x0001;
    private const uint XBUTTON2 = 0x0002;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_SCANCODE = 0x0008;
    private const uint MAPVK_VK_TO_VSC = 0;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenElevation = 20;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, out int tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    private readonly object _stateLock = new();
    private readonly HashSet<(ushort Vk, ushort Scan, bool Extended)> _heldKeys = new();
    private readonly HashSet<RemoteMouseButtonKind> _heldMouseButtons = new();
    private readonly bool _isSelfElevated;

    public Win32RemoteInputInjector()
    {
        _isSelfElevated = QueryCurrentProcessElevated();
    }

    /// <summary>
    /// Pure testable math mapping monitor-normalized [0..65535] coordinates onto the Windows Virtual Desktop [0..65535] range,
    /// accurately supporting secondary displays at negative X/Y coordinates.
    /// </summary>
    public static (int AbsDx, int AbsDy) MapNormalizedMonitorToVirtualDesktop(
        RemoteDisplayInfo display,
        ushort normX,
        ushort normY,
        int virtualLeft,
        int virtualTop,
        int virtualWidth,
        int virtualHeight)
    {
        int monW = Math.Max(1, display.Width);
        int monH = Math.Max(1, display.Height);
        double pxX = display.Left + (normX / 65535.0) * Math.Max(0, monW - 1);
        double pxY = display.Top + (normY / 65535.0) * Math.Max(0, monH - 1);

        int vSpanX = Math.Max(1, virtualWidth - 1);
        int vSpanY = Math.Max(1, virtualHeight - 1);

        int dx = (int)Math.Round(((pxX - virtualLeft) / vSpanX) * 65535.0);
        int dy = (int)Math.Round(((pxY - virtualTop) / vSpanY) * 65535.0);

        return (Net48Compat.Clamp(dx, 0, 65535), Net48Compat.Clamp(dy, 0, 65535));
    }

    public void InjectMouseMove(RemoteDisplayInfo display, ushort normX, ushort normY)
    {
        var (dx, dy) = MapToCurrentVirtualDesktop(display, normX, normY);
        SendMouseInput(dx, dy, 0, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
    }

    public void InjectMouseButton(RemoteDisplayInfo display, ushort normX, ushort normY, RemoteMouseButtonKind button, bool isDown)
    {
        var (dx, dy) = MapToCurrentVirtualDesktop(display, normX, normY);
        uint mouseData = 0;
        uint btnFlag = button switch
        {
            RemoteMouseButtonKind.Left => isDown ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP,
            RemoteMouseButtonKind.Right => isDown ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
            RemoteMouseButtonKind.Middle => isDown ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
            RemoteMouseButtonKind.XButton1 => isDown ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP,
            RemoteMouseButtonKind.XButton2 => isDown ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP,
            _ => 0
        };
        if (btnFlag == 0) return;

        if (button == RemoteMouseButtonKind.XButton1) mouseData = XBUTTON1;
        else if (button == RemoteMouseButtonKind.XButton2) mouseData = XBUTTON2;

        lock (_stateLock)
        {
            if (isDown) _heldMouseButtons.Add(button);
            else _heldMouseButtons.Remove(button);
        }

        SendMouseInput(dx, dy, mouseData, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK | btnFlag);
    }

    public void InjectMouseWheel(RemoteDisplayInfo display, ushort normX, ushort normY, short deltaY, short deltaX)
    {
        var (dx, dy) = MapToCurrentVirtualDesktop(display, normX, normY);
        if (deltaY != 0)
            SendMouseInput(dx, dy, unchecked((uint)(int)deltaY), MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK | MOUSEEVENTF_WHEEL);
        if (deltaX != 0)
            SendMouseInput(dx, dy, unchecked((uint)(int)deltaX), MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK | MOUSEEVENTF_HWHEEL);
    }

    public static (int AbsDx, int AbsDy) MapPixelToVirtualDesktop(
        int screenX,
        int screenY,
        int virtualLeft,
        int virtualTop,
        int virtualWidth,
        int virtualHeight)
    {
        int vSpanX = Math.Max(1, virtualWidth - 1);
        int vSpanY = Math.Max(1, virtualHeight - 1);
        int dx = (int)Math.Round(((screenX - virtualLeft) / (double)vSpanX) * 65535.0);
        int dy = (int)Math.Round(((screenY - virtualTop) / (double)vSpanY) * 65535.0);
        return (Net48Compat.Clamp(dx, 0, 65535), Net48Compat.Clamp(dy, 0, 65535));
    }

    public void InjectAbsolutePixelMove(int screenX, int screenY)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        var (dx, dy) = MapPixelToVirtualDesktop(screenX, screenY, vx, vy, vw, vh);
        SendMouseInput(dx, dy, 0, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
    }

    public void InjectRelativeMouseMove(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        // Omit MOUSEEVENTF_ABSOLUTE so win32k applies the Secondary PC's native pointer speed & EPP curve.
        SendMouseInput(dx, dy, 0, MOUSEEVENTF_MOVE);
    }

    public bool TryGetCursorPosition(out int screenX, out int screenY)
    {
        if (GetCursorPos(out var pt))
        {
            screenX = pt.X;
            screenY = pt.Y;
            return true;
        }
        screenX = 0;
        screenY = 0;
        return false;
    }

    public void InjectCurrentMouseButton(RemoteMouseButtonKind button, bool isDown)
    {
        uint mouseData = 0;
        uint btnFlag = button switch
        {
            RemoteMouseButtonKind.Left => isDown ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP,
            RemoteMouseButtonKind.Right => isDown ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
            RemoteMouseButtonKind.Middle => isDown ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
            RemoteMouseButtonKind.XButton1 => isDown ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP,
            RemoteMouseButtonKind.XButton2 => isDown ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP,
            _ => 0
        };
        if (btnFlag == 0) return;
        if (button == RemoteMouseButtonKind.XButton1) mouseData = XBUTTON1;
        else if (button == RemoteMouseButtonKind.XButton2) mouseData = XBUTTON2;

        lock (_stateLock)
        {
            if (isDown) _heldMouseButtons.Add(button);
            else _heldMouseButtons.Remove(button);
        }

        SendMouseInput(0, 0, mouseData, btnFlag);
    }

    public void InjectCurrentMouseWheel(short deltaY, short deltaX)
    {
        if (deltaY != 0)
            SendMouseInput(0, 0, unchecked((uint)(int)deltaY), MOUSEEVENTF_WHEEL);
        if (deltaX != 0)
            SendMouseInput(0, 0, unchecked((uint)(int)deltaX), MOUSEEVENTF_HWHEEL);
    }

    public void WakeCursorVisibility()
    {
        // Relative (+1,0) then (-1,0) clears Windows 10/11 suppressed cursor state on laptops without USB mice.
        var inputs = new[]
        {
            new INPUT
            {
                type = INPUT_MOUSE,
                u = new InputUnion { mi = new MOUSEINPUT { dx = 1, dy = 0, dwFlags = MOUSEEVENTF_MOVE } }
            },
            new INPUT
            {
                type = INPUT_MOUSE,
                u = new InputUnion { mi = new MOUSEINPUT { dx = -1, dy = 0, dwFlags = MOUSEEVENTF_MOVE } }
            }
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    public static (ushort EffectiveVk, ushort EffectiveScan, uint DwFlags) BuildKeyboardInputParams(
        ushort virtualKey,
        ushort scanCode,
        RemoteKeyFlags flags)
    {
        bool isUp = (flags & RemoteKeyFlags.KeyUp) != 0;
        bool isExt = (flags & RemoteKeyFlags.Extended) != 0;
        ushort resolvedVk = virtualKey switch
        {
            0x11 => isExt ? (ushort)0xA3 : (ushort)0xA2, // VK_CONTROL -> R/LCONTROL
            0x12 => isExt ? (ushort)0xA5 : (ushort)0xA4, // VK_MENU -> R/LMENU
            0x10 => scanCode == 0x36 ? (ushort)0xA1 : (ushort)0xA0, // VK_SHIFT -> R/LSHIFT
            _ => virtualKey
        };
        ushort effectiveScan = scanCode != 0 ? scanCode : (ushort)MapVirtualKey(resolvedVk, MAPVK_VK_TO_VSC);

        uint dwFlags = 0;
        if (isExt) dwFlags |= KEYEVENTF_EXTENDEDKEY;
        if (isUp) dwFlags |= KEYEVENTF_KEYUP;
        // Send wVk + wScan without KEYEVENTF_SCANCODE for normal virtual keys so Ctrl+C/V/X/A
        // and GetKeyState() work consistently across WPF, Win32, browsers, and Chinese IME.
        if (resolvedVk == 0 && effectiveScan != 0)
            dwFlags |= KEYEVENTF_SCANCODE;

        return (resolvedVk, effectiveScan, dwFlags);
    }

    public void InjectKey(ushort virtualKey, ushort scanCode, RemoteKeyFlags flags)
    {
        bool isUp = (flags & RemoteKeyFlags.KeyUp) != 0;
        bool isExt = (flags & RemoteKeyFlags.Extended) != 0;
        var (effVk, effScan, dwFlags) = BuildKeyboardInputParams(virtualKey, scanCode, flags);

        lock (_stateLock)
        {
            var entry = (effVk, effScan, isExt);
            if (isUp) _heldKeys.Remove(entry);
            else _heldKeys.Add(entry);
        }

        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = effVk,
                    wScan = effScan,
                    dwFlags = dwFlags
                }
            }
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    public void InjectSpecialShortcut(RemoteSpecialShortcut shortcut)
    {
        switch (shortcut)
        {
            case RemoteSpecialShortcut.WinL:
                try { LockWorkStation(); } catch { }
                break;

            case RemoteSpecialShortcut.CtrlShiftEsc:
                SendChord(new (ushort Vk, bool Ext)[] { (0xA2, false), (0xA0, false), (0x1B, false) });
                break;

            case RemoteSpecialShortcut.WinD:
                SendChord(new (ushort Vk, bool Ext)[] { (0x5B, true), (0x44, false) });
                break;

            case RemoteSpecialShortcut.AltTab:
                SendChord(new (ushort Vk, bool Ext)[] { (0xA4, false), (0x09, false) });
                break;
        }
    }

    public void ReleaseAllInputs()
    {
        List<(ushort Vk, ushort Scan, bool Extended)> keys;
        List<RemoteMouseButtonKind> buttons;
        lock (_stateLock)
        {
            keys = _heldKeys.ToList();
            buttons = _heldMouseButtons.ToList();
            _heldKeys.Clear();
            _heldMouseButtons.Clear();
        }

        var inputs = new List<INPUT>(keys.Count + buttons.Count);
        foreach (var (vk, scan, ext) in keys)
        {
            var upFlags = RemoteKeyFlags.KeyUp | (ext ? RemoteKeyFlags.Extended : RemoteKeyFlags.None);
            var (effVk, effScan, dwFlags) = BuildKeyboardInputParams(vk, scan, upFlags);
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion
                {
                    ki = new KEYBDINPUT { wVk = effVk, wScan = effScan, dwFlags = dwFlags }
                }
            });
        }

        foreach (var btn in buttons)
        {
            uint mouseData = btn == RemoteMouseButtonKind.XButton1 ? XBUTTON1 : (btn == RemoteMouseButtonKind.XButton2 ? XBUTTON2 : 0);
            uint flag = btn switch
            {
                RemoteMouseButtonKind.Left => MOUSEEVENTF_LEFTUP,
                RemoteMouseButtonKind.Right => MOUSEEVENTF_RIGHTUP,
                RemoteMouseButtonKind.Middle => MOUSEEVENTF_MIDDLEUP,
                RemoteMouseButtonKind.XButton1 or RemoteMouseButtonKind.XButton2 => MOUSEEVENTF_XUP,
                _ => 0
            };
            if (flag != 0)
            {
                inputs.Add(new INPUT
                {
                    type = INPUT_MOUSE,
                    u = new InputUnion { mi = new MOUSEINPUT { mouseData = mouseData, dwFlags = flag } }
                });
            }
        }

        if (inputs.Count > 0)
            SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
    }

    public bool IsCurrentProcessElevated() => _isSelfElevated;

    public bool IsForegroundWindowElevated()
    {
        if (_isSelfElevated) return false;
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            GetWindowThreadProcessId(fg, out uint pid);
            if (pid == 0) return false;

            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return false;
            try
            {
                if (!OpenProcessToken(hProc, TOKEN_QUERY, out IntPtr hToken) || hToken == IntPtr.Zero)
                    return false;
                try
                {
                    return GetTokenInformation(hToken, TokenElevation, out int elevated, sizeof(int), out _) && elevated != 0;
                }
                finally { CloseHandle(hToken); }
            }
            finally { CloseHandle(hProc); }
        }
        catch
        {
            return false;
        }
    }

    private static bool QueryCurrentProcessElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static (int AbsDx, int AbsDy) MapToCurrentVirtualDesktop(RemoteDisplayInfo display, ushort normX, ushort normY)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        return MapNormalizedMonitorToVirtualDesktop(display, normX, normY, vx, vy, vw, vh);
    }

    private static void SendMouseInput(int dx, int dy, uint mouseData, uint flags)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion
            {
                mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = mouseData, dwFlags = flags }
            }
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static void SendChord((ushort Vk, bool Ext)[] keys)
    {
        var inputs = new List<INPUT>(keys.Length * 2);
        for (int i = 0; i < keys.Length; i++)
            inputs.Add(BuildVkInput(keys[i].Vk, keys[i].Ext, keyUp: false));
        for (int i = keys.Length - 1; i >= 0; i--)
            inputs.Add(BuildVkInput(keys[i].Vk, keys[i].Ext, keyUp: true));
        SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
    }

    private static INPUT BuildVkInput(ushort vk, bool ext, bool keyUp)
    {
        uint flags = 0;
        if (ext) flags |= KEYEVENTF_EXTENDEDKEY;
        if (keyUp) flags |= KEYEVENTF_KEYUP;
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC),
                    dwFlags = flags
                }
            }
        };
    }
}
