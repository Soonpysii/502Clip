using System.Diagnostics;
using System.Runtime.InteropServices;
using AgyClip.Infrastructure;

namespace AgyClip.Native.RemoteDesktop;

public enum PrivacyKeyboardDecision : byte
{
    PassThrough = 0,
    Block = 1,
    LocalEscape = 2
}

/// <summary>
/// Scoped low-level keyboard and mouse guard active ONLY while Host Privacy Blackout is enabled.
/// Blocks local physical input while passing all injected remote SendInput events untouched,
/// and tracks physical Ctrl/Alt state directly because swallowed keydowns do not update GetAsyncKeyState.
/// Local emergency escape: Ctrl+Alt+End or Ctrl+Alt+Esc.
/// </summary>
public sealed class RemotePrivacyInputGuard : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private const uint LLKHF_LOWER_IL_INJECTED = 0x02;
    private const uint LLKHF_INJECTED = 0x10;
    private const uint LLMHF_INJECTED = 0x01;
    private const uint LLMHF_LOWER_IL_INJECTED = 0x02;

    private const uint VK_CONTROL = 0x11;
    private const uint VK_MENU = 0x12;
    private const uint VK_ESCAPE = 0x1B;
    private const uint VK_END = 0x23;
    private const uint VK_LCONTROL = 0xA2;
    private const uint VK_RCONTROL = 0xA3;
    private const uint VK_LMENU = 0xA4;
    private const uint VK_RMENU = 0xA5;

    private delegate IntPtr LowLevelHookProc(int nCode, IntPtr wParam, IntPtr lParam);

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
    private struct POINT
    {
        public int X;
        public int Y;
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

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelHookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private readonly LowLevelHookProc _keyboardProc;
    private readonly LowLevelHookProc _mouseProc;
    private readonly Action _onLocalEscape;
    private IntPtr _keyboardHook;
    private IntPtr _mouseHook;
    private bool _physCtrlDown;
    private bool _physAltDown;
    private int _escapeDispatched;
    private bool _disposed;

    public bool IsInstalled => _keyboardHook != IntPtr.Zero || _mouseHook != IntPtr.Zero;

    public RemotePrivacyInputGuard(Action onLocalEscape)
    {
        _onLocalEscape = onLocalEscape ?? throw new ArgumentNullException(nameof(onLocalEscape));
        _keyboardProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;
    }

    public static PrivacyKeyboardDecision EvaluateKeyboardInput(
        uint vkCode,
        uint flags,
        bool isKeyUp,
        ref bool physCtrlDown,
        ref bool physAltDown,
        bool asyncCtrlDown = false,
        bool asyncAltDown = false)
    {
        if ((flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) != 0)
            return PrivacyKeyboardDecision.PassThrough;

        if (vkCode is VK_CONTROL or VK_LCONTROL or VK_RCONTROL)
            physCtrlDown = !isKeyUp;
        else if (vkCode is VK_MENU or VK_LMENU or VK_RMENU)
            physAltDown = !isKeyUp;

        if (!isKeyUp &&
            (physCtrlDown || asyncCtrlDown) &&
            (physAltDown || asyncAltDown) &&
            (vkCode == VK_END || vkCode == VK_ESCAPE))
        {
            return PrivacyKeyboardDecision.LocalEscape;
        }

        return PrivacyKeyboardDecision.Block;
    }

    public static bool ShouldBlockMouseInput(uint flags) =>
        (flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) == 0;

    public void Install()
    {
        if (_disposed || IsInstalled) return;
        _physCtrlDown = false;
        _physAltDown = false;
        Interlocked.Exchange(ref _escapeDispatched, 0);

        IntPtr hMod = GetModuleHandle(null);

        _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, hMod, 0);
        if (_keyboardHook == IntPtr.Zero)
            AppLogger.LogError("RemotePrivacyInputGuard.Install", new InvalidOperationException($"WH_KEYBOARD_LL SetWindowsHookEx failed (LastErr={Marshal.GetLastWin32Error()})."));
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hMod, 0);
        if (_mouseHook == IntPtr.Zero)
            AppLogger.LogError("RemotePrivacyInputGuard.Install", new InvalidOperationException($"WH_MOUSE_LL SetWindowsHookEx failed (LastErr={Marshal.GetLastWin32Error()})."));
    }

    public void Uninstall()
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
        _physCtrlDown = false;
        _physAltDown = false;
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_disposed)
        {
            int msg = wParam.ToInt32();
            if (msg is WM_KEYDOWN or WM_KEYUP or WM_SYSKEYDOWN or WM_SYSKEYUP)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                bool isUp = msg is WM_KEYUP or WM_SYSKEYUP;
                bool asyncCtrl = (GetAsyncKeyState((int)VK_CONTROL) & 0x8000) != 0;
                bool asyncAlt = (GetAsyncKeyState((int)VK_MENU) & 0x8000) != 0;

                var decision = EvaluateKeyboardInput(
                    info.vkCode, info.flags, isUp, ref _physCtrlDown, ref _physAltDown, asyncCtrl, asyncAlt);

                if (decision == PrivacyKeyboardDecision.LocalEscape)
                {
                    if (Interlocked.Exchange(ref _escapeDispatched, 1) == 0)
                        ThreadPool.QueueUserWorkItem(_ => { try { _onLocalEscape(); } catch { } });
                    return new IntPtr(1);
                }

                if (decision == PrivacyKeyboardDecision.Block)
                    return new IntPtr(1);
            }
        }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_disposed)
        {
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if (ShouldBlockMouseInput(info.flags))
                return new IntPtr(1);
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Uninstall();
    }
}
