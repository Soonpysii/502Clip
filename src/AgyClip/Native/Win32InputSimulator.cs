using System.Runtime.InteropServices;

namespace AgyClip.Native;

/// <summary>
/// Win32 hardware-level input synthesis for optional single-click Auto-Paste (Ctrl+V).
/// </summary>
public static class Win32InputSimulator
{
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint MAPVK_VK_TO_VSC = 0;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_MENU = 0x12;
    private const ushort VK_INSERT = 0x2D;
    private const ushort VK_C = 0x43;
    private const ushort VK_V = 0x56;
    private const ushort VK_LSHIFT = 0xA0;
    private const ushort VK_RSHIFT = 0xA1;
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_RWIN = 0x5C;
    private const ushort VK_LMENU = 0xA4;
    private const ushort VK_RMENU = 0xA5;
    private const uint WM_COPY = 0x0301;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint GUI_INMENUMODE = 0x00000004;
    private const uint GUI_POPUPMENUMODE = 0x00000010;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint Msg,
        UIntPtr wParam,
        IntPtr lParam,
        uint fuFlags,
        uint uTimeout,
        out UIntPtr lpdwResult);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    // Must include MOUSEINPUT so sizeof(INPUT) matches native x64 (40 bytes) / x86 (28 bytes)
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

    public static async Task<bool> SendCtrlVAsync(IntPtr ownHwnd, IntPtr lastTargetHwnd)
    {
        // If AgyClip currently holds focus (e.g., user just typed in SearchBox), return focus to target app first
        if (ownHwnd != IntPtr.Zero &&
            Win32WindowHook.GetForegroundWindow() == ownHwnd &&
            lastTargetHwnd != IntPtr.Zero &&
            IsWindow(lastTargetHwnd))
        {
            SetForegroundWindow(lastTargetHwnd);
            await Task.Delay(45).ConfigureAwait(false);
        }
        else
        {
            // Small settle delay so clipboard write completes across processes before Ctrl+V arrives
            await Task.Delay(25).ConfigureAwait(false);
        }

        var inputs = new INPUT[]
        {
            CreateKeyInput(VK_CONTROL, keyUp: false),
            CreateKeyInput(VK_V, keyUp: false),
            CreateKeyInput(VK_V, keyUp: true),
            CreateKeyInput(VK_CONTROL, keyUp: true)
        };

        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        return sent == inputs.Length;
    }

    public static bool TryActivateWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            return false;
        return SetForegroundWindow(hwnd);
    }

    /// <summary>
    /// Reliably synthesizes a stepped hardware-scancode Ctrl+C chord for Chromium/Electron/Office/WeChat.
    /// Waits for double-Alt menu focus release and physical modifier keys to settle without injecting
    /// redundant abstract VK_MENU key-ups that can re-activate Edge/Chrome toolbar menus.
    /// </summary>
    public static async Task<bool> SendCtrlCAsync(bool afterDoubleAlt = false)
    {
        await WaitAndReleaseStuckModifiersAsync(afterDoubleAlt).ConfigureAwait(false);

        int cbSize = Marshal.SizeOf<INPUT>();
        uint sent = 0;
        sent += SendInput(1, [CreateKeyInput(VK_CONTROL, keyUp: false)], cbSize);
        await Task.Delay(20).ConfigureAwait(false);
        sent += SendInput(1, [CreateKeyInput(VK_C, keyUp: false)], cbSize);
        await Task.Delay(25).ConfigureAwait(false);
        sent += SendInput(1, [CreateKeyInput(VK_C, keyUp: true)], cbSize);
        await Task.Delay(15).ConfigureAwait(false);
        sent += SendInput(1, [CreateKeyInput(VK_CONTROL, keyUp: true)], cbSize);
        return sent == 4;
    }

    /// <summary>
    /// Secondary universal copy chord (Ctrl+Insert) that bypasses websites intercepting Ctrl+C keydown.
    /// </summary>
    public static async Task<bool> SendCtrlInsertAsync()
    {
        await WaitAndReleaseStuckModifiersAsync(afterDoubleAlt: false).ConfigureAwait(false);

        int cbSize = Marshal.SizeOf<INPUT>();
        uint sent = 0;
        sent += SendInput(1, [CreateKeyInput(VK_CONTROL, keyUp: false)], cbSize);
        await Task.Delay(20).ConfigureAwait(false);
        sent += SendInput(1, [CreateKeyInput(VK_INSERT, keyUp: false, extended: true)], cbSize);
        await Task.Delay(25).ConfigureAwait(false);
        sent += SendInput(1, [CreateKeyInput(VK_INSERT, keyUp: true, extended: true)], cbSize);
        await Task.Delay(15).ConfigureAwait(false);
        sent += SendInput(1, [CreateKeyInput(VK_CONTROL, keyUp: true)], cbSize);
        return sent == 4;
    }

    public static bool IsWindowInMenuMode(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        uint tid = Win32WindowHook.GetWindowThreadProcessId(hwnd, out _);
        if (tid == 0) return false;
        var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (!GetGUIThreadInfo(tid, ref info)) return false;
        return (info.flags & (GUI_INMENUMODE | GUI_POPUPMENUMODE)) != 0;
    }

    public static async Task DismissMenuModeAsync()
    {
        int cbSize = Marshal.SizeOf<INPUT>();
        SendInput(1, [CreateKeyInput(VK_MENU, keyUp: false)], cbSize);
        SendInput(1, [CreateKeyInput(VK_MENU, keyUp: true)], cbSize);
        await Task.Delay(35).ConfigureAwait(false);
    }

    public static bool TrySendWmCopyToFocusedControl(IntPtr targetHwnd)
    {
        if (targetHwnd == IntPtr.Zero || !IsWindow(targetHwnd))
            return false;

        uint tid = Win32WindowHook.GetWindowThreadProcessId(targetHwnd, out _);
        IntPtr hwndFocus = targetHwnd;
        if (tid != 0)
        {
            var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
            if (GetGUIThreadInfo(tid, ref info) && info.hwndFocus != IntPtr.Zero)
                hwndFocus = info.hwndFocus;
        }

        return SendMessageTimeout(hwndFocus, WM_COPY, UIntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 120, out _) != IntPtr.Zero;
    }

    private static async Task WaitAndReleaseStuckModifiersAsync(bool afterDoubleAlt)
    {
        if (afterDoubleAlt)
            await Task.Delay(60).ConfigureAwait(false);

        // Wait up to 90ms for the user to physically release modifier keys
        ushort[] physicalMods = [VK_LMENU, VK_RMENU, VK_LSHIFT, VK_RSHIFT, VK_LWIN, VK_RWIN];
        for (int wait = 0; wait < 6; wait++)
        {
            bool anyHeld = false;
            foreach (ushort vk in physicalMods)
            {
                if ((GetAsyncKeyState(vk) & 0x8000) != 0)
                {
                    anyHeld = true;
                    break;
                }
            }
            if (!anyHeld) break;
            await Task.Delay(15).ConfigureAwait(false);
        }

        // Only release specific physical modifiers that are still stuck down
        var releaseInputs = new List<INPUT>(4);
        foreach (ushort vk in physicalMods)
        {
            if ((GetAsyncKeyState(vk) & 0x8000) != 0)
                releaseInputs.Add(CreateKeyInput(vk, keyUp: true));
        }
        if (releaseInputs.Count > 0)
        {
            SendInput((uint)releaseInputs.Count, releaseInputs.ToArray(), Marshal.SizeOf<INPUT>());
            await Task.Delay(20).ConfigureAwait(false);
        }
    }

    private static INPUT CreateKeyInput(ushort vk, bool keyUp, bool extended = false)
    {
        uint flags = 0;
        if (extended) flags |= KEYEVENTF_EXTENDEDKEY;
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
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }
}
