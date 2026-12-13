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

    public static string FormatHotkey(uint modifiers, uint virtualKey)
    {
        var parts = new List<string>(4);
        if ((modifiers & Win32WindowStyles.MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((modifiers & Win32WindowStyles.MOD_ALT) != 0) parts.Add("Alt");
        if ((modifiers & Win32WindowStyles.MOD_SHIFT) != 0) parts.Add("Shift");
        parts.Add(FormatVirtualKey(virtualKey));
        return string.Join("+", parts);
    }

    private static string FormatVirtualKey(uint vk) => vk switch
    {
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x70 and <= 0x7B => $"F{vk - 0x6F}",
        _ => $"0x{vk:X2}"
    };

    public void Dispose() => Unregister();
}
