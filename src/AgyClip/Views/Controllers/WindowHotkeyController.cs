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

    private IntPtr _hwnd;

    public event EventHandler? ShowOrToggleRequested;
    public event EventHandler? QuickSaveRequested;

    public void Register(IntPtr hwnd, AppSettings settings)
    {
        _hwnd = hwnd;
        if (_hwnd == IntPtr.Zero) return;

        Unregister();

        Win32WindowStyles.RegisterHotKey(
            _hwnd,
            ShowHotkeyId,
            settings.HotkeyModifiers | Win32WindowStyles.MOD_NOREPEAT,
            settings.HotkeyVirtualKey);

        Win32WindowStyles.RegisterHotKey(
            _hwnd,
            QuickSaveHotkeyId,
            settings.QuickSaveHotkeyModifiers | Win32WindowStyles.MOD_NOREPEAT,
            settings.QuickSaveHotkeyVirtualKey);
    }

    public bool TryHandleMessage(int msg, IntPtr wParam)
    {
        if (msg != Win32WindowStyles.WM_HOTKEY)
            return false;

        int id = wParam.ToInt32();
        if (id == ShowHotkeyId)
        {
            ShowOrToggleRequested?.Invoke(this, EventArgs.Empty);
            return true;
        }

        if (id == QuickSaveHotkeyId)
        {
            QuickSaveRequested?.Invoke(this, EventArgs.Empty);
            return true;
        }

        return false;
    }

    public void Unregister()
    {
        if (_hwnd == IntPtr.Zero) return;
        Win32WindowStyles.UnregisterHotKey(_hwnd, ShowHotkeyId);
        Win32WindowStyles.UnregisterHotKey(_hwnd, QuickSaveHotkeyId);
    }

    public void Dispose() => Unregister();
}
