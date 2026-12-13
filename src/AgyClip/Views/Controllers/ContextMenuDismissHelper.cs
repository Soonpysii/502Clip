using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using ContextMenu = System.Windows.Controls.ContextMenu;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Ensures WPF ContextMenus opened from a WS_EX_NOACTIVATE floating window reliably close whenever
/// the user clicks anywhere outside the menu (desktop, other apps, taskbar, or host window).
/// Installs a lightweight WH_MOUSE_LL hook ONLY while a menu is open (0% idle cost).
/// </summary>
public static class ContextMenuDismissHelper
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int WM_NCRBUTTONDOWN = 0x00A4;

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    private static ContextMenu? _activeMenu;
    private static IntPtr _activePopupHwnd;
    private static IntPtr _hookHandle;
    private static LowLevelMouseProc? _hookProc;

    public static void AttachOutsideClickDismiss(ContextMenu menu)
    {
        if (menu is null) return;

        menu.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && menu.IsOpen)
            {
                menu.IsOpen = false;
                e.Handled = true;
            }
        };

        menu.Opened += (_, _) =>
        {
            if (_activeMenu is not null && !ReferenceEquals(_activeMenu, menu) && _activeMenu.IsOpen)
                _activeMenu.IsOpen = false;

            UninstallHook();
            _activeMenu = menu;
            _activePopupHwnd = ResolvePopupHwnd(menu);
            InstallHook();
        };

        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeMenu, menu))
            {
                _activeMenu = null;
                _activePopupHwnd = IntPtr.Zero;
                UninstallHook();
            }
        };
    }

    private static IntPtr ResolvePopupHwnd(ContextMenu menu)
    {
        if (PresentationSource.FromVisual(menu) is HwndSource src)
            return src.Handle;
        return IntPtr.Zero;
    }

    private static void InstallHook()
    {
        if (_hookHandle != IntPtr.Zero) return;
        _hookProc = MouseHookCallback;
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        IntPtr hMod = curModule is not null ? GetModuleHandle(curModule.ModuleName) : IntPtr.Zero;
        _hookHandle = SetWindowsHookEx(WH_MOUSE_LL, _hookProc, hMod, 0);
    }

    private static void UninstallHook()
    {
        if (_hookHandle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
        _hookProc = null;
    }

    private static IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _activeMenu is { } menu)
        {
            int msg = wParam.ToInt32();
            if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_NCLBUTTONDOWN or WM_NCRBUTTONDOWN)
            {
                var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                bool inside = false;
                IntPtr hwnd = _activePopupHwnd;
                if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var rect))
                {
                    inside = info.pt.X >= rect.Left && info.pt.X <= rect.Right &&
                             info.pt.Y >= rect.Top && info.pt.Y <= rect.Bottom;
                }

                if (!inside)
                {
                    menu.Dispatcher.BeginInvoke((Action)(() =>
                    {
                        if (menu.IsOpen)
                            menu.IsOpen = false;
                    }));
                }
            }
        }

        return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }
}
