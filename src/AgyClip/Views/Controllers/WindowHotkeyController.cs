using AgyClip.Models;
using AgyClip.Native;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Deep controller managing global Win32 hotkey registration and WM_HOTKEY dispatch.
/// </summary>
public sealed class WindowHotkeyController : IDisposable
{
    private const int ShowHotkeyId = 0xA9C1;
    private const int QuickSaveHotkeyId = 0xA9C2;
    private const int ScreenshotHotkeyId = 0xA9C3;
    private const int PinWindowHotkeyId = 0xA9C4;

    private IntPtr _hwnd;

    public event EventHandler? ShowOrToggleRequested;
    public event EventHandler? QuickSaveRequested;
    public event EventHandler? ScreenshotRequested;
    public event EventHandler? PinWindowRequested;

    public void Register(IntPtr hwnd, AppSettings settings)
    {
        _hwnd = hwnd;
        if (_hwnd == IntPtr.Zero) return;

        Unregister();

        Win32WindowStyles.RegisterHotKey(
            _hwnd, ShowHotkeyId,
            settings.HotkeyModifiers | Win32WindowStyles.MOD_NOREPEAT,
            settings.HotkeyVirtualKey);

        Win32WindowStyles.RegisterHotKey(
            _hwnd, QuickSaveHotkeyId,
            settings.QuickSaveHotkeyModifiers | Win32WindowStyles.MOD_NOREPEAT,
            settings.QuickSaveHotkeyVirtualKey);

        Win32WindowStyles.RegisterHotKey(
            _hwnd, ScreenshotHotkeyId,
            settings.ScreenshotHotkeyModifiers | Win32WindowStyles.MOD_NOREPEAT,
            settings.ScreenshotHotkeyVirtualKey);

        Win32WindowStyles.RegisterHotKey(
            _hwnd, PinWindowHotkeyId,
            settings.PinWindowHotkeyModifiers | Win32WindowStyles.MOD_NOREPEAT,
            settings.PinWindowHotkeyVirtualKey);
    }

    public bool TryHandleMessage(int msg, IntPtr wParam)
    {
        if (msg != Win32WindowStyles.WM_HOTKEY)
            return false;

        switch (wParam.ToInt32())
        {
            case ShowHotkeyId:
                ShowOrToggleRequested?.Invoke(this, EventArgs.Empty);
                return true;

            case QuickSaveHotkeyId:
                QuickSaveRequested?.Invoke(this, EventArgs.Empty);
                return true;

            case ScreenshotHotkeyId:
                ScreenshotRequested?.Invoke(this, EventArgs.Empty);
                return true;

            case PinWindowHotkeyId:
                PinWindowRequested?.Invoke(this, EventArgs.Empty);
                return true;

            default:
                return false;
        }
    }

    public void Unregister()
    {
        if (_hwnd == IntPtr.Zero) return;
        Win32WindowStyles.UnregisterHotKey(_hwnd, ShowHotkeyId);
        Win32WindowStyles.UnregisterHotKey(_hwnd, QuickSaveHotkeyId);
        Win32WindowStyles.UnregisterHotKey(_hwnd, ScreenshotHotkeyId);
        Win32WindowStyles.UnregisterHotKey(_hwnd, PinWindowHotkeyId);
    }

    public void Dispose() => Unregister();
}
