using System.Diagnostics;
using System.Windows.Automation;

namespace AgyClip.Native;

/// <summary>
/// 5-layer lossless text selection capture pipeline:
/// 1) UIA FocusedElement + up to 4 raw ancestors (~15ms).
/// 2) UIA FromHandle(candidateHwnd) -> ControlType.Document (works on Edge/Chrome/Electron/PDF even unfocused or oncopy-blocked).
/// 3) UIA FromPoint(cursor) + up to 8 raw ancestors (catches textareas, inputs, nested frames).
/// 4) UIA deep Document/Edit scan (first 24 elements within budget).
/// 5) Universal lossless clipboard fallback: Ctrl+C -> WM_COPY -> Ctrl+Insert -> retry Ctrl+C, restoring exact original clipboard.
/// </summary>
public static class Win32SelectionReader
{
    private const long MaxBackupBytes = 32L * 1024 * 1024;
    private const int UiaTotalBudgetMs = 900;
    private const int UiaOuterWaitMs = 950;
    private const int MaxDeepScanElements = 24;

    private static readonly Condition DocumentCondition =
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document);

    private static readonly Condition EditCondition =
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);

    private static readonly Condition DocumentOrEditCondition =
        new OrCondition(DocumentCondition, EditCondition);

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
        // Layers 1-4: Non-destructive UIA on a dedicated STA thread (never skips Chromium/Edge/Electron)
        string? uiaText = await Task.Run(() => TryReadSelectionViaUia(candidateHwnds, cursorX, cursorY))
            .ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(uiaText))
            return uiaText;

        // Layer 5: Universal lossless clipboard fallback for non-UIA apps
        if (clipboardTargetHwnd == IntPtr.Zero)
            return null;

        if (Win32WindowHook.GetForegroundWindow() != clipboardTargetHwnd)
        {
            Win32WindowStyles.ForceForegroundWindow(clipboardTargetHwnd);
            await Task.Delay(50).ConfigureAwait(false);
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

                // Attempt 1: Stepped Ctrl+C
                await Win32InputSimulator.SendCtrlCAsync(afterDoubleAlt).ConfigureAwait(false);
                sequenceChanged = await WaitSequenceChangeAsync(seqBefore, maxPollSteps: 16).ConfigureAwait(false);

                // Attempt 2: WM_COPY to focused child control
                if (!sequenceChanged)
                {
                    Win32InputSimulator.TrySendWmCopyToFocusedControl(clipboardTargetHwnd);
                    sequenceChanged = await WaitSequenceChangeAsync(seqBefore, maxPollSteps: 4).ConfigureAwait(false);
                }

                // Attempt 3: Stepped Ctrl+Insert (bypasses JS Ctrl+C keydown blockers & works in terminals)
                if (!sequenceChanged)
                {
                    await Win32InputSimulator.SendCtrlInsertAsync().ConfigureAwait(false);
                    sequenceChanged = await WaitSequenceChangeAsync(seqBefore, maxPollSteps: 14).ConfigureAwait(false);
                }

                // Attempt 4: Re-verify foreground & retry Ctrl+C after double-Alt settle
                if (!sequenceChanged && afterDoubleAlt)
                {
                    await Task.Delay(50).ConfigureAwait(false);
                    if (Win32WindowHook.GetForegroundWindow() != clipboardTargetHwnd)
                    {
                        Win32WindowStyles.ForceForegroundWindow(clipboardTargetHwnd);
                        await Task.Delay(35).ConfigureAwait(false);
                    }
                    await Win32InputSimulator.SendCtrlCAsync(afterDoubleAlt: false).ConfigureAwait(false);
                    sequenceChanged = await WaitSequenceChangeAsync(seqBefore, maxPollSteps: 12).ConfigureAwait(false);
                }

                if (sequenceChanged)
                {
                    for (int attempt = 0; attempt < 4; attempt++)
                    {
                        capturedText = Win32Clipboard.TryReadUnicodeText(ownHwnd);
                        if (!string.IsNullOrWhiteSpace(capturedText))
                            break;
                        await Task.Delay(15).ConfigureAwait(false);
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

    private static async Task<bool> WaitSequenceChangeAsync(uint seqBefore, int maxPollSteps)
    {
        for (int i = 0; i < maxPollSteps; i++)
        {
            await Task.Delay(15).ConfigureAwait(false);
            if (Win32Clipboard.GetClipboardSequenceNumber() != seqBefore)
                return true;
        }
        return false;
    }

    private static string? TryReadSelectionViaUia(IReadOnlyList<IntPtr> candidateHwnds, int cursorX, int cursorY)
    {
        var uniqueHwnds = new List<IntPtr>(candidateHwnds.Count);
        foreach (IntPtr h in candidateHwnds)
        {
            if (h != IntPtr.Zero && !uniqueHwnds.Contains(h))
                uniqueHwnds.Add(h);
        }

        string? result = null;
        var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            try
            {
                var sw = Stopwatch.StartNew();

                // Layer 1: FocusedElement + up to 4 raw ancestors
                string? hit = TryReadFromFocusedElement();
                if (hit is not null)
                {
                    result = hit;
                    return;
                }

                // Layer 2: Fast ControlType.Document lookup across candidate windows
                foreach (IntPtr hwnd in uniqueHwnds)
                {
                    if (sw.ElapsedMilliseconds >= 700)
                        break;

                    hit = TryReadFromWindowDocument(hwnd);
                    if (hit is not null)
                    {
                        result = hit;
                        return;
                    }
                }

                // Layer 3: Element under cursor + up to 8 raw ancestors
                if (sw.ElapsedMilliseconds < 750)
                {
                    hit = TryReadFromPoint(cursorX, cursorY);
                    if (hit is not null)
                    {
                        result = hit;
                        return;
                    }
                }

                // Layer 4: Deep Document/Edit scan on primary candidate window
                if (sw.ElapsedMilliseconds < 700 && uniqueHwnds.Count > 0)
                {
                    hit = TryReadFromDeepScan(uniqueHwnds[0], sw);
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
                return null;
            return result;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadFromFocusedElement()
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null || IsOwnProcessElement(focused))
                return null;

            return WalkAncestorsForSelection(focused, maxAncestors: 4);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadFromWindowDocument(IntPtr hwnd)
    {
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root is null || IsOwnProcessElement(root))
                return null;

            var doc = root.FindFirst(TreeScope.Descendants, DocumentCondition);
            return TryExtractTextPatternSelection(doc);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadFromPoint(int cursorX, int cursorY)
    {
        try
        {
            var el = AutomationElement.FromPoint(new System.Windows.Point(cursorX, cursorY));
            if (el is null || IsOwnProcessElement(el))
                return null;

            return WalkAncestorsForSelection(el, maxAncestors: 8);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadFromDeepScan(IntPtr hwnd, Stopwatch sw)
    {
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root is null || IsOwnProcessElement(root))
                return null;

            var matches = root.FindAll(TreeScope.Descendants, DocumentOrEditCondition);
            if (matches is null || matches.Count == 0)
                return null;

            int limit = Math.Min(matches.Count, MaxDeepScanElements);
            for (int i = 0; i < limit; i++)
            {
                if (sw.ElapsedMilliseconds >= Math.Min(880, UiaTotalBudgetMs))
                    break;

                string? hit = TryExtractTextPatternSelection(matches[i]);
                if (hit is not null)
                    return hit;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string? WalkAncestorsForSelection(AutomationElement start, int maxAncestors)
    {
        AutomationElement? current = start;
        var walker = TreeWalker.RawViewWalker;
        for (int depth = 0; depth <= maxAncestors && current is not null; depth++)
        {
            string? hit = TryExtractTextPatternSelection(current);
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

    private static string? TryExtractTextPatternSelection(AutomationElement? el)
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
                        return NormalizeCapturedSelection(string.Join(Environment.NewLine, parts));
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
