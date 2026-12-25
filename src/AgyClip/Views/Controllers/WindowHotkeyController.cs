using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Deep controller managing global Win32 Screenshot &amp; Translate hotkeys plus optional double-tap Alt detection.
/// </summary>
public sealed class WindowHotkeyController : IDisposable
{
    private const int ScreenshotHotkeyId = 0xA9C3;
    private const int TranslateHotkeyId = 0xA9C4;

    private readonly DoubleTapAltDetector _doubleAltDetector = new();
    private Win32DoubleTapAltHook? _doubleAltHook;
    private IntPtr _hwnd;

    public event EventHandler? ScreenshotRequested;
    public event EventHandler<bool>? TranslateRequested;

    public void Register(IntPtr hwnd, AppSettings settings)
    {
        _hwnd = hwnd;
        if (_hwnd == IntPtr.Zero) return;

        Unregister();

        Win32WindowStyles.RegisterHotKey(
            _hwnd, ScreenshotHotkeyId,
            settings.ScreenshotHotkeyModifiers | Win32WindowStyles.MOD_NOREPEAT,
            settings.ScreenshotHotkeyVirtualKey);

        if (settings.TranslateUseDoubleAlt)
        {
            _doubleAltDetector.Reset();
            _doubleAltHook ??= CreateDoubleAltHook();
            _doubleAltHook.Install();
            return;
        }

        bool conflictsWithShot = settings.TranslateHotkeyModifiers == settings.ScreenshotHotkeyModifiers &&
                                 settings.TranslateHotkeyVirtualKey == settings.ScreenshotHotkeyVirtualKey;
        if (!conflictsWithShot && settings.TranslateHotkeyVirtualKey != 0)
        {
            Win32WindowStyles.RegisterHotKey(
                _hwnd, TranslateHotkeyId,
                settings.TranslateHotkeyModifiers | Win32WindowStyles.MOD_NOREPEAT,
                settings.TranslateHotkeyVirtualKey);
        }
    }

    private Win32DoubleTapAltHook CreateDoubleAltHook()
    {
        var hook = new Win32DoubleTapAltHook(_doubleAltDetector.ProcessKeyEvent);
        hook.DoubleAltPressed += (_, _) => TranslateRequested?.Invoke(this, true);
        return hook;
    }

    public bool TryHandleMessage(int msg, IntPtr wParam)
    {
        if (msg != Win32WindowStyles.WM_HOTKEY)
            return false;

        int id = wParam.ToInt32();
        if (id == ScreenshotHotkeyId)
        {
            ScreenshotRequested?.Invoke(this, EventArgs.Empty);
            return true;
        }
        if (id == TranslateHotkeyId)
        {
            TranslateRequested?.Invoke(this, false);
            return true;
        }

        return false;
    }

    public void Unregister()
    {
        _doubleAltHook?.Uninstall();
        _doubleAltDetector.Reset();
        if (_hwnd == IntPtr.Zero) return;
        Win32WindowStyles.UnregisterHotKey(_hwnd, ScreenshotHotkeyId);
        Win32WindowStyles.UnregisterHotKey(_hwnd, TranslateHotkeyId);
    }

    public static string FormatTranslateHotkey(AppSettings settings) =>
        settings.TranslateUseDoubleAlt
            ? "Alt×2"
            : FormatHotkey(settings.TranslateHotkeyModifiers, settings.TranslateHotkeyVirtualKey);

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
