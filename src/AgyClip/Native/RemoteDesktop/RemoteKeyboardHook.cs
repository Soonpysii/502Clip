using System.Diagnostics;
using System.Runtime.InteropServices;
using AgyClip.Models;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// Scoped low-level keyboard interceptor active ONLY while the Remote Desktop Viewer window has focus
/// and "Grab System Keys" is enabled. Captures Win, Alt+Tab, Win+D, PrintScreen, etc. and forwards them
/// directly to the remote PC while reserving Ctrl+Alt+Home to locally exit keyboard grab / fullscreen.
/// </summary>
public sealed class RemoteKeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const uint LLKHF_EXTENDED = 0x01;
    private const uint LLKHF_INJECTED = 0x10;

    private const ushort VK_SHIFT = 0x10;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_MENU = 0x12;
    private const ushort VK_TAB = 0x09;
    private const ushort VK_CANCEL = 0x03;
    private const ushort VK_RETURN = 0x0D;
    private const ushort VK_PAUSE = 0x13;
    private const ushort VK_ESCAPE = 0x1B;
    private const ushort VK_HOME = 0x24;
    private const ushort VK_INSERT = 0x2D;
    private const ushort VK_V = 0x56;
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_RWIN = 0x5C;
    private const ushort VK_F11 = 0x7A;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private readonly LowLevelKeyboardProc _proc;
    private readonly Func<bool> _shouldIntercept;
    private readonly Action<ushort, ushort, RemoteKeyFlags> _onKeyForward;
    private readonly Action _onEscapeGrab;
    private readonly Action? _onBeforePasteShortcut;
    private readonly Func<bool>? _isLocalImePassthrough;
    private IntPtr _hookHandle;
    private bool _disposed;

    public bool IsInstalled => _hookHandle != IntPtr.Zero;

    public RemoteKeyboardHook(
        Func<bool> shouldIntercept,
        Action<ushort, ushort, RemoteKeyFlags> onKeyForward,
        Action onEscapeGrab,
        Action? onBeforePasteShortcut = null,
        Func<bool>? isLocalImePassthrough = null)
    {
        _shouldIntercept = shouldIntercept;
        _onKeyForward = onKeyForward;
        _onEscapeGrab = onEscapeGrab;
        _onBeforePasteShortcut = onBeforePasteShortcut;
        _isLocalImePassthrough = isLocalImePassthrough;
        _proc = HookCallback;
    }

    public void SetEnabled(bool enabled)
    {
        if (_disposed) return;
        if (enabled && _hookHandle == IntPtr.Zero)
        {
            using var proc = Process.GetCurrentProcess();
            using var mod = proc.MainModule;
            IntPtr hMod = mod is not null ? GetModuleHandle(mod.ModuleName) : IntPtr.Zero;
            _hookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, hMod, 0);
        }
        else if (!enabled && _hookHandle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _shouldIntercept())
        {
            int msg = wParam.ToInt32();
            if (msg is WM_KEYDOWN or WM_KEYUP or WM_SYSKEYDOWN or WM_SYSKEYUP)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                if ((info.flags & LLKHF_INJECTED) == 0)
                {
                    bool isUp = msg is WM_KEYUP or WM_SYSKEYUP;
                    bool shiftDown = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
                    bool ctrlDown = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
                    bool altDown = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;

                    // Local escape triggers: F11, Ctrl+Alt+Esc/Home/Break/Pause/Enter exit fullscreen cleanly
                    bool isLocalEscape = !isUp && (
                        info.vkCode == VK_F11 ||
                        (ctrlDown && altDown && (
                            info.vkCode == VK_ESCAPE ||
                            info.vkCode == VK_HOME ||
                            info.vkCode == VK_CANCEL ||
                            info.vkCode == VK_PAUSE ||
                            info.vkCode == VK_RETURN)));
                    if (isLocalEscape)
                    {
                        _onEscapeGrab();
                        return new IntPtr(1);
                    }

                    if (!isUp && ((ctrlDown && !altDown && info.vkCode == VK_V) || (shiftDown && !ctrlDown && !altDown && info.vkCode == VK_INSERT)))
                    {
                        try { _onBeforePasteShortcut?.Invoke(); } catch { }
                    }

                    // During Privacy Blackout local-IME mode, swallow high-band shell keys (Win / Alt+Tab / Ctrl+Esc)
                    // so neither local nor remote Start Menu pops out, while passing all normal typing keys through to
                    // RemoteVideoHwndHost so the Controller's local IME can compose Chinese into Unicode!
                    if (_isLocalImePassthrough?.Invoke() == true)
                    {
                        bool isShellKey =
                            info.vkCode is VK_LWIN or VK_RWIN ||
                            (altDown && !ctrlDown && (info.vkCode == VK_TAB || info.vkCode == VK_ESCAPE)) ||
                            (ctrlDown && !shiftDown && !altDown && info.vkCode == VK_ESCAPE);
                        if (isShellKey)
                            return new IntPtr(1);
                        return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
                    }

                    var flags = RemoteKeyFlags.None;
                    if (isUp) flags |= RemoteKeyFlags.KeyUp;
                    if ((info.flags & LLKHF_EXTENDED) != 0) flags |= RemoteKeyFlags.Extended;

                    _onKeyForward((ushort)info.vkCode, (ushort)info.scanCode, flags);
                    return new IntPtr(1);
                }
            }
        }
        return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SetEnabled(false);
    }
}
