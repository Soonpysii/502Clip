namespace AgyClip.Models;

public sealed record PinnedWindowInfo(
    nint Handle,
    string Title,
    string ProcessName,
    long PinnedAtUtc);

public enum WindowPinResult
{
    Pinned,
    Unpinned,
    AccessDenied,
    InvalidTarget
}

public enum ScreenshotAction
{
    Cancel,
    CopyToClipboard,
    SaveToLibraryAndCopy,
    SavePngFile,
    ArchiveToScreenshotCache,
    StartLongScreenshot,
    StartScreenRecording,
    OpenOcrViewer
}

/// <summary>
/// Platform contract for external window topmost management, enabling pure unit testing of WindowPinService.
/// </summary>
public interface IWindowTopmostPlatform
{
    bool IsValidWindow(nint hwnd);
    bool IsIgnoredShellWindow(nint hwnd);
    bool SetTopmost(nint hwnd, bool topmost);
    void RaiseTopmost(nint hwnd);
    string GetWindowTitle(nint hwnd);
    string GetProcessName(nint hwnd);
}
