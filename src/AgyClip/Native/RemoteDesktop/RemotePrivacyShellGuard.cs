using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AgyClip.Infrastructure;
using AgyClip.Models;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// Root-cause privacy blackout guards for Windows DWM high-Z-order-band system surfaces
/// (Start Menu / Search / Action Center in ZBID_IMMERSIVE_MOGO and Modern IME TextInputHost in ZBID_IMMERSIVE_INACTIVEMOBODY)
/// which Windows DWM always composites above standard ZBID_DESKTOP WDA_EXCLUDEFROMCAPTURE curtains.
/// </summary>
public static class RemotePrivacyShellGuard
{
    private const ushort VK_TAB = 0x09;
    private const ushort VK_ESCAPE = 0x1B;
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_RWIN = 0x5C;

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint WM_IME_CONTROL = 0x0283;
    private static readonly IntPtr IMC_SETOPENSTATUS = new(0x0006);
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint GA_ROOT = 2;

    private static readonly HashSet<string> HighBandShellFlyoutProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "StartMenuExperienceHost",
        "SearchHost",
        "SearchApp",
        "ShellExperienceHost",
        "ShellHost",
        "Widgets"
    };

    private static readonly HashSet<string> HighBandShellFlyoutClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "MultitaskingViewFrame",
        "TopLevelWindowForOverflowXamlIsland",
        "NotifyIconOverflowWindow",
        "XamlExplorerHostIslandWindow"
    };

    private static readonly HashSet<string> HighBandTaskbarTriggerClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Start",
        "TrayButton",
        "TrayNotifyWnd",
        "TrayClockWClass",
        "TrayShowDesktopButtonWClass",
        "ControlCenterButton"
    };

    private static readonly ConcurrentDictionary<uint, string> ProcessNameCache = new();
    private static long _lastDismissTickMs;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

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
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL, wParamH;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT pt);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetDefaultIMEWnd(IntPtr hWnd);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    public static bool IsBlockedHighBandShellKey(
        ushort vk,
        bool ctrlHeld,
        bool shiftHeld,
        bool altHeld,
        bool winHeld)
    {
        if (vk is VK_LWIN or VK_RWIN)
            return true;

        if (winHeld)
            return true;

        if (vk == VK_ESCAPE && ctrlHeld && !shiftHeld && !altHeld)
            return true;

        if (altHeld && !ctrlHeld && (vk == VK_TAB || vk == VK_ESCAPE))
            return true;

        return false;
    }

    public static bool IsBlockedSpecialShortcut(RemoteSpecialShortcut shortcut) =>
        shortcut is RemoteSpecialShortcut.WinD or RemoteSpecialShortcut.AltTab;

    public static bool IsHighBandShellFlyoutProcess(string? processName) =>
        !string.IsNullOrWhiteSpace(processName) && HighBandShellFlyoutProcesses.Contains(processName!.Trim());

    public static bool IsHighBandShellFlyoutClass(string? className) =>
        !string.IsNullOrWhiteSpace(className) && HighBandShellFlyoutClasses.Contains(className!.Trim());

    public static bool IsPointOnHighBandShellTrigger(int screenX, int screenY)
    {
        try
        {
            IntPtr child = WindowFromPoint(new POINT { X = screenX, Y = screenY });
            if (child == IntPtr.Zero) return false;

            string childClass = ReadClassName(child);
            if (HighBandTaskbarTriggerClasses.Contains(childClass) || HighBandShellFlyoutClasses.Contains(childClass))
                return true;

            IntPtr root = GetAncestor(child, GA_ROOT);
            if (root == IntPtr.Zero) root = child;
            string rootClass = ReadClassName(root);
            if (HighBandShellFlyoutClasses.Contains(rootClass))
                return true;

            GetWindowThreadProcessId(root, out uint pid);
            if (pid != 0 && IsHighBandShellFlyoutProcess(ResolveProcessName(pid)))
                return true;
        }
        catch { }
        return false;
    }

    public static void TryCloseForegroundIme(IntPtr targetHwnd = default)
    {
        try
        {
            IntPtr fg = targetHwnd != IntPtr.Zero ? targetHwnd : GetForegroundWindow();
            if (fg == IntPtr.Zero) return;
            IntPtr imeWnd = ImmGetDefaultIMEWnd(fg);
            if (imeWnd == IntPtr.Zero) return;
            SendMessageTimeoutW(imeWnd, WM_IME_CONTROL, IMC_SETOPENSTATUS, IntPtr.Zero, SMTO_ABORTIFHUNG, 40, out _);
        }
        catch { }
    }

    /// <summary>
    /// Reliably dismisses Windows high-band shell flyouts (Start Menu, Search, Action Center, Quick Settings,
    /// Task View, Tray Overflow) even from a background process where SetForegroundWindow is blocked by Windows:
    /// verifies the live foreground HWND is a shell flyout and sends a rate-limited synthetic VK_ESCAPE.
    /// </summary>
    public static bool TryDismissHighBandShellFlyout(IntPtr hwnd)
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            IntPtr target = fg != IntPtr.Zero ? fg : hwnd;
            if (target == IntPtr.Zero)
                return false;

            if (!IsHighBandShellFlyoutWindow(target))
            {
                if (hwnd != IntPtr.Zero && hwnd != target && IsHighBandShellFlyoutWindow(hwnd))
                    target = hwnd;
                else
                    return false;
            }

            long now = Net48Compat.TickCount64;
            long prev = Interlocked.Read(ref _lastDismissTickMs);
            if (now - prev < 100)
                return true;
            if (Interlocked.CompareExchange(ref _lastDismissTickMs, now, prev) != prev)
                return true;

            // Only inject VK_ESCAPE when the verified live foreground window is the shell flyout itself,
            // guaranteeing we never close a normal user application dialog.
            if (fg != IntPtr.Zero && IsHighBandShellFlyoutWindow(fg))
            {
                var inputs = new[]
                {
                    new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = VK_ESCAPE, wScan = 0x01 } } },
                    new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = VK_ESCAPE, wScan = 0x01, dwFlags = KEYEVENTF_KEYUP } } }
                };
                SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
            }

            IntPtr shell = GetShellWindow();
            if (shell != IntPtr.Zero)
                SetForegroundWindow(shell);

            return true;
        }
        catch { }
        return false;
    }

    private static bool IsHighBandShellFlyoutWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        string cls = ReadClassName(hwnd);
        if (IsHighBandShellFlyoutClass(cls))
            return true;

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return false;
        return IsHighBandShellFlyoutProcess(ResolveProcessName(pid));
    }

    private static string ReadClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(96);
        int len = GetClassNameW(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : string.Empty;
    }

    private static string? ResolveProcessName(uint pid)
    {
        if (ProcessNameCache.TryGetValue(pid, out string? cached))
            return cached;

        if (ProcessNameCache.Count > 256)
            ProcessNameCache.Clear();

        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero)
            return null;

        try
        {
            var sb = new StringBuilder(260);
            int len = sb.Capacity;
            if (!QueryFullProcessImageNameW(hProc, 0, sb, ref len) || len <= 0)
                return null;
            string name = Path.GetFileNameWithoutExtension(sb.ToString());
            ProcessNameCache[pid] = name;
            return name;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }
}
