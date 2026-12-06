using AgyClip.Models;
using AgyClip.Native;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Deep controller managing the single global Win32 Screenshot hotkey registration and WM_HOTKEY dispatch.
/// </summary>
public sealed class WindowHotkeyController : IDisposable
{
    private const int ScreenshotHotkeyId = 0xA9C3;

    private IntPtr _hwnd;

    public event EventHandler? ScreenshotRequested;

    public void Register(IntPtr hwnd, AppSettings settings)
    {
        _hwnd = hwnd;
        if (_hwnd == IntPtr.Zero) return;

        Unregister();

        Win32WindowStyles.RegisterHotKey(
            _hwnd, ScreenshotHotkeyId,
            settings.ScreenshotHotkeyModifiers | Win32WindowStyles.MOD_NOREPEAT,
            settings.ScreenshotHotkeyVirtualKey);
    }

    public bool TryHandleMessage(int msg, IntPtr wParam)
    {
        if (msg != Win32WindowStyles.WM_HOTKEY)
            return false;

        if (wParam.ToInt32() == ScreenshotHotkeyId)
        {
            ScreenshotRequested?.Invoke(this, EventArgs.Empty);
            return true;
        }

        return false;
    }

    public void Unregister()
    {
        if (_hwnd == IntPtr.Zero) return;
        Win32WindowStyles.UnregisterHotKey(_hwnd, ScreenshotHotkeyId);
    }

    public void Dispose() => Unregister();
}
