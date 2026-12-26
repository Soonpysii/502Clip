using System.Diagnostics;
using System.Windows.Automation;

namespace AgyClip.Native;

/// <summary>
/// Fast sub-300ms lossless text selection capture pipeline:
/// 1) UIA FocusedElement + up to 4 raw ancestors (~10-25ms).
/// 2) UIA FromHandle(candidateHwnd) -> ControlType.Document ONLY for Document-capable classes (Edge/Chrome/Electron/Firefox/Office/PDF).
/// 3) UIA FromPoint(cursor) + up to 5 raw ancestors.
/// 4) Wall-clock lossless clipboard fallback: WM_COPY -> atomic Ctrl+C -> Ctrl+Insert (skipped when UIA confirmed empty selection), restoring exact original clipboard.
/// </summary>
public static class Win32SelectionReader
{
    private const long MaxBackupBytes = 32L * 1024 * 1024;
    private const int UiaTotalBudgetMs = 340;
    private const int UiaOuterWaitMs = 380;

    private static readonly string[] DocumentUiaClassPrefixes =
    [
        "Chrome_WidgetWin",
        "MozillaWindowClass",
        "OpusApp",
        "ApplicationFrameWindow",
        "CefBrowserWindow",
        "AcrobatSDIWindow",
        "AVL_AVView",
        "WPS",
        "Internet Explorer_Server"
    ];

    private static readonly Condition DocumentCondition =
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document);

    public static bool SupportsDocumentUia(string? windowClassName)
    {
        if (string.IsNullOrWhiteSpace(windowClassName))
            return false;

        foreach (string prefix in DocumentUiaClassPrefixes)
        {
            if (windowClassName!.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static string? NormalizeCapturedSelection(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string normalized = raw!.Replace('\u00A0', ' ').Trim();
        return normalized.Length == 0 ? null : normalized;
    }

    public static async Task<string?> CaptureSelectedTextAsync(
        IntPtr ownHwnd,
        IReadOnlyList<IntPtr> candidateHwnds,
        IntPtr clipboardTargetHwnd,
        int cursorX,
        int cursorY,
        bool afterDoubleAlt,
        Func<IDisposable> suspendAutoCapture,
        Action markSelfWriteSequence)
    {
        var totalSw = Stopwatch.StartNew();

        // Layers 1-3: Fast non-destructive UIA (Document lookup restricted to Document-capable classes)
        var (uiaText, confirmedEmpty) = await Task.Run(() => TryReadSelectionViaUia(candidateHwnds, cursorX, cursorY))
            .ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(uiaText))
            return uiaText;

        // Layer 5: Fast wall-clock lossless clipboard fallback for non-UIA apps
        if (clipboardTargetHwnd == IntPtr.Zero)
            return null;

        if (Win32WindowHook.GetForegroundWindow() != clipboardTargetHwnd)
        {
            Win32WindowStyles.ForceForegroundWindow(clipboardTargetHwnd);
            await Task.Delay(30).ConfigureAwait(false);
        }

        if (afterDoubleAlt && Win32InputSimulator.IsWindowInMenuMode(clipboardTargetHwnd))
            await Win32InputSimulator.DismissMenuModeAsync().ConfigureAwait(false);

        uint seqBefore = Win32Clipboard.GetClipboardSequenceNumber();
        Win32Clipboard.ClipboardCaptureResult? snapshot = null;
        string? capturedText = null;
        bool sequenceChanged = false;

        using (suspendAutoCapture())
        {
            try
            {
                snapshot = Win32Clipboard.CaptureCurrentClipboard(ownHwnd, MaxBackupBytes);

                // Step 5a: Instant WM_COPY to focused child control
                Win32InputSimulator.TrySendWmCopyToFocusedControl(clipboardTargetHwnd, timeoutMs: 45);
                sequenceChanged = Win32Clipboard.GetClipboardSequenceNumber() != seqBefore ||
                                  await WaitSequenceChangeAsync(seqBefore, timeoutMs: 15).ConfigureAwait(false);

                // Step 5b: Fast atomic Ctrl+C
                if (!sequenceChanged)
                {
                    int extraSettle = afterDoubleAlt ? (int)Math.Max(0, 25 - totalSw.ElapsedMilliseconds) : 0;
                    await Win32InputSimulator.SendCtrlCAsync(extraSettle).ConfigureAwait(false);
                    sequenceChanged = await WaitSequenceChangeAsync(seqBefore, confirmedEmpty ? 85 : 115).ConfigureAwait(false);
                }

                // Step 5c: Fast atomic Ctrl+Insert (only when UIA did NOT already confirm empty selection)
                if (!sequenceChanged && !confirmedEmpty)
                {
                    await Win32InputSimulator.SendCtrlInsertAsync().ConfigureAwait(false);
                    sequenceChanged = await WaitSequenceChangeAsync(seqBefore, timeoutMs: 90).ConfigureAwait(false);
                }

                if (sequenceChanged)
                {
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        capturedText = Win32Clipboard.TryReadUnicodeText(ownHwnd);
                        if (!string.IsNullOrWhiteSpace(capturedText))
                            break;
                        await Task.Delay(10).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
                // Ignore transient clipboard contention and return whatever was read
            }
            finally
            {
                if (sequenceChanged && snapshot is { Formats.Count: > 0 })
                {
                    try
                    {
                        Win32Clipboard.WriteFormatsToClipboard(ownHwnd, snapshot.Formats);
                    }
                    catch
                    {
                        // Best-effort restore
                    }
                }
                markSelfWriteSequence();
            }
        }

        return NormalizeCapturedSelection(capturedText);
    }

    private static async Task<bool> WaitSequenceChangeAsync(uint seqBefore, int timeoutMs)
    {
        if (Win32Clipboard.GetClipboardSequenceNumber() != seqBefore)
            return true;

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay(10).ConfigureAwait(false);
            if (Win32Clipboard.GetClipboardSequenceNumber() != seqBefore)
                return true;
        }
        return Win32Clipboard.GetClipboardSequenceNumber() != seqBefore;
    }

    private static (string? Text, bool ConfirmedTextPatternEmpty) TryReadSelectionViaUia(
        IReadOnlyList<IntPtr> candidateHwnds,
        int cursorX,
        int cursorY)
    {
        var uniqueHwnds = new List<IntPtr>(candidateHwnds.Count);
        foreach (IntPtr h in candidateHwnds)
        {
            if (h != IntPtr.Zero && !uniqueHwnds.Contains(h))
                uniqueHwnds.Add(h);
        }

        string? result = null;
        bool sawEmptyTextPattern = false;
        var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            try
            {
                var sw = Stopwatch.StartNew();

                // Layer 1: FocusedElement + up to 4 raw ancestors
                string? hit = TryReadFromFocusedElement(ref sawEmptyTextPattern);
                if (hit is not null)
                {
                    result = hit;
                    return;
                }

                // Layer 2: Fast ControlType.Document lookup ONLY for Document-capable window classes
                foreach (IntPtr hwnd in uniqueHwnds)
                {
                    if (sw.ElapsedMilliseconds >= Math.Min(280, UiaTotalBudgetMs))
                        break;

                    if (!SupportsDocumentUia(Win32WindowHook.GetWindowClassName(hwnd)))
                        continue;

                    hit = TryReadFromWindowDocument(hwnd, ref sawEmptyTextPattern);
                    if (hit is not null)
                    {
                        result = hit;
                        return;
                    }
                }

                // Layer 3: Element under cursor + up to 5 raw ancestors
                if (sw.ElapsedMilliseconds < Math.Min(310, UiaTotalBudgetMs))
                {
                    hit = TryReadFromPoint(cursorX, cursorY, ref sawEmptyTextPattern);
                    if (hit is not null)
                        result = hit;
                }
            }
            catch
            {
                // Some apps do not expose TextPattern or block cross-process UIA queries
            }
            finally
            {
                done.Set();
            }
        })
        {
            IsBackground = true
        };

        try
        {
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            if (!done.Wait(UiaOuterWaitMs))
                return (null, false);
            return (result, result is null && sawEmptyTextPattern);
        }
        catch
        {
            return (null, false);
        }
    }

    private static string? TryReadFromFocusedElement(ref bool sawEmptyTextPattern)
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null || IsOwnProcessElement(focused))
                return null;

            return WalkAncestorsForSelection(focused, maxAncestors: 4, ref sawEmptyTextPattern);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadFromWindowDocument(IntPtr hwnd, ref bool sawEmptyTextPattern)
    {
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root is null || IsOwnProcessElement(root))
                return null;

            var doc = root.FindFirst(TreeScope.Descendants, DocumentCondition);
            return TryExtractTextPatternSelection(doc, ref sawEmptyTextPattern);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadFromPoint(int cursorX, int cursorY, ref bool sawEmptyTextPattern)
    {
        try
        {
            var el = AutomationElement.FromPoint(new System.Windows.Point(cursorX, cursorY));
            if (el is null || IsOwnProcessElement(el))
                return null;

            return WalkAncestorsForSelection(el, maxAncestors: 5, ref sawEmptyTextPattern);
        }
        catch
        {
            return null;
        }
    }

    private static string? WalkAncestorsForSelection(AutomationElement start, int maxAncestors, ref bool sawEmptyTextPattern)
    {
        AutomationElement? current = start;
        var walker = TreeWalker.RawViewWalker;
        for (int depth = 0; depth <= maxAncestors && current is not null; depth++)
        {
            string? hit = TryExtractTextPatternSelection(current, ref sawEmptyTextPattern);
            if (hit is not null)
                return hit;

            try
            {
                current = walker.GetParent(current);
                if (current is not null && IsOwnProcessElement(current))
                    return null;
            }
            catch
            {
                break;
            }
        }
        return null;
    }

    private static bool IsOwnProcessElement(AutomationElement el)
    {
        try
        {
            return el.Current.ProcessId == Net48Compat.CurrentProcessId;
        }
        catch
        {
            return true;
        }
    }

    private static string? TryExtractTextPatternSelection(AutomationElement? el, ref bool sawEmptyTextPattern)
    {
        if (el is null || IsOwnProcessElement(el))
            return null;

        try
        {
            if (el.TryGetCurrentPattern(TextPattern.Pattern, out object? patternObj) &&
                patternObj is TextPattern textPattern)
            {
                var ranges = textPattern.GetSelection();
                if (ranges is { Length: > 0 })
                {
                    var parts = new List<string>(ranges.Length);
                    foreach (var range in ranges)
                    {
                        string t = range.GetText(maxLength: 8192);
                        if (!string.IsNullOrWhiteSpace(t))
                            parts.Add(t);
                    }
                    if (parts.Count > 0)
                    {
                        string? normalized = NormalizeCapturedSelection(string.Join(Environment.NewLine, parts));
                        if (normalized is not null)
                            return normalized;
                    }
                    sawEmptyTextPattern = true;
                }
                else
                {
                    sawEmptyTextPattern = true;
                }
            }
        }
        catch
        {
            // Element does not expose TextPattern or went stale
        }
        return null;
    }
}
