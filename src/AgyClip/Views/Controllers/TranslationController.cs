using System.IO;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.Views.Controls;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Deep controller managing lazy translation service, 50-entry history, popup lifecycle,
/// lossless selection capture, and copy-to-clipboard round-trip.
/// </summary>
public sealed class TranslationController : IDisposable
{
    private readonly IAppSettingsStore _settingsStore;
    private readonly ForegroundTrackerService _foregroundTracker;
    private readonly ClipboardCoordinatorService _clipboardCoordinator;
    private readonly Func<IntPtr> _getMainHwnd;
    private readonly string _historyFilePath;
    private readonly Dispatcher _dispatcher;

    private TranslationService? _service;
    private TranslationHistoryService? _historyService;
    private TranslationPopupWindow? _popup;
    private bool _isCapturing;

    public TranslationController(
        IAppSettingsStore settingsStore,
        ForegroundTrackerService foregroundTracker,
        ClipboardCoordinatorService clipboardCoordinator,
        Func<IntPtr> getMainHwnd,
        string databasePath,
        Dispatcher dispatcher)
    {
        _settingsStore = settingsStore;
        _foregroundTracker = foregroundTracker;
        _clipboardCoordinator = clipboardCoordinator;
        _getMainHwnd = getMainHwnd;
        _dispatcher = dispatcher;

        string dir = Path.GetDirectoryName(databasePath) ?? AppContext.BaseDirectory;
        _historyFilePath = Path.Combine(dir, TranslationHistoryService.FileName);
    }

    public async Task TriggerSelectionTranslateAsync(bool triggeredByDoubleAlt = false, bool allowRestoreLastExternal = false)
    {
        if (_isCapturing) return;
        _isCapturing = true;

        try
        {
            IntPtr fgHwnd = Win32WindowHook.GetForegroundWindow();
            Win32WindowStyles.GetCursorPos(out var cursorPt);
            bool isOwnWindow = fgHwnd != IntPtr.Zero && IsOwnProcessWindow(fgHwnd);
            IntPtr popupHwnd = isOwnWindow && _popup is not null
                ? await _dispatcher.InvokeAsync(() => _popup?.Handle ?? IntPtr.Zero)
                : IntPtr.Zero;
            bool isInsidePopup = popupHwnd != IntPtr.Zero && fgHwnd == popupHwnd;

            string? selectedText = null;
            if (!isInsidePopup || allowRestoreLastExternal)
            {
                var candidateHwnds = new List<IntPtr>(6);
                void AddCandidate(IntPtr hwnd)
                {
                    if (!IsValidExternalWindow(hwnd) || candidateHwnds.Contains(hwnd))
                        return;
                    candidateHwnds.Add(hwnd);
                }

                if (!isOwnWindow)
                {
                    AddCandidate(Win32WindowHook.GetRootOwnerWindow(fgHwnd));
                    AddCandidate(fgHwnd);
                }

                IntPtr pointHwnd = Win32WindowHook.GetWindowFromPoint(cursorPt.X, cursorPt.Y);
                AddCandidate(Win32WindowHook.GetRootOwnerWindow(pointHwnd));

                IntPtr lastExt = _foregroundTracker.LastForegroundHwnd;
                AddCandidate(Win32WindowHook.GetRootOwnerWindow(lastExt));
                AddCandidate(lastExt);

                IntPtr clipboardTargetHwnd = IntPtr.Zero;
                if (!isOwnWindow && IsValidExternalWindow(fgHwnd))
                    clipboardTargetHwnd = fgHwnd;
                else if ((allowRestoreLastExternal || !isInsidePopup) && IsValidExternalWindow(lastExt))
                    clipboardTargetHwnd = lastExt;
                else if (candidateHwnds.Count > 0)
                    clipboardTargetHwnd = candidateHwnds[0];

                if (candidateHwnds.Count > 0 || clipboardTargetHwnd != IntPtr.Zero)
                {
                    selectedText = await Win32SelectionReader.CaptureSelectedTextAsync(
                        _getMainHwnd(),
                        candidateHwnds,
                        clipboardTargetHwnd,
                        cursorPt.X,
                        cursorPt.Y,
                        triggeredByDoubleAlt,
                        _clipboardCoordinator.SuspendAutoCapture,
                        _clipboardCoordinator.MarkSelfWriteSequence).ConfigureAwait(false);
                }
            }

            await _dispatcher.InvokeAsync(() =>
            {
                var popup = EnsurePopup();
                popup.ShowAtScreenPoint(cursorPt.X, cursorPt.Y, selectedText);
            });
        }
        finally
        {
            _isCapturing = false;
        }
    }

    public void OpenEmptyAtCursor()
    {
        Win32WindowStyles.GetCursorPos(out var cursorPt);
        EnsurePopup().ShowAtScreenPoint(cursorPt.X, cursorPt.Y, initialText: null);
    }

    public void TranslateText(string? text)
    {
        Win32WindowStyles.GetCursorPos(out var cursorPt);
        EnsurePopup().ShowAtScreenPoint(cursorPt.X, cursorPt.Y, text);
    }

    private TranslationPopupWindow EnsurePopup()
    {
        if (_popup is not null)
            return _popup;

        _service ??= new TranslationService();
        _historyService ??= new TranslationHistoryService(_historyFilePath);
        _popup = new TranslationPopupWindow(_service, _historyService, _settingsStore);
        _popup.CopyRequested += (_, translated) =>
        {
            if (_clipboardCoordinator.WritePlainTextToClipboard(translated))
                GripPetActivityBus.PulseCopyFlash();
        };
        return _popup;
    }

    private static bool IsValidExternalWindow(IntPtr hwnd) =>
        hwnd != IntPtr.Zero &&
        !IsOwnProcessWindow(hwnd) &&
        !Win32WindowHook.IsIgnoredSystemShellWindow(hwnd);

    private static bool IsOwnProcessWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        Win32WindowHook.GetWindowThreadProcessId(hwnd, out uint pid);
        return pid == (uint)Net48Compat.CurrentProcessId;
    }

    public void Dispose()
    {
        _popup?.ForceClose();
        _popup = null;
        _service?.Dispose();
        _service = null;
    }
}
