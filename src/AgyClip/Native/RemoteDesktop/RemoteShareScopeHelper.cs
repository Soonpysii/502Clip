using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using AgyClip.Models;

namespace AgyClip.Native.RemoteDesktop;

public enum RemoteLockedWindowState
{
    Available = 0,
    Minimized = 1,
    Hidden = 2,
    Closed = 3
}

public readonly record struct RemoteWindowBoundsSnapshot(
    RemoteLockedWindowState State,
    Rectangle ScreenRectPx);

public readonly record struct RemoteZOrderWindowRect(
    Rectangle ScreenRectPx,
    bool IsAllowed);

public readonly record struct RemoteLockedWindowVisualSet(
    RemoteLockedWindowState MainState,
    Rectangle MainRectPx,
    Rectangle UnionRectPx,
    bool HasExpandedPopups,
    IReadOnlyList<RemoteZOrderWindowRect> TopDownZOrderRects,
    IReadOnlyCollection<uint>? AllowedAuxiliaryPids = null);

public enum LockedWindowOwnerLink
{
    UnownedOrSelfOwned = 0,
    OwnedByTarget = 1,
    OwnedByExcludedSibling = 2,
    OwnedByForeign = 3
}

/// <summary>
/// Win32 geometry, BGRA cropping, Z-order foreign-window privacy masking, placeholder rendering,
/// and input-firewall helpers for Host-enforced partial screen / locked application sharing.
/// </summary>
public static class RemoteShareScopeHelper
{
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const long WS_POPUP = 0x80000000L;
    private const long WS_MINIMIZEBOX = 0x00020000L;
    private const long WS_MAXIMIZEBOX = 0x00010000L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_TRANSPARENT = 0x00000020L;
    private const long WS_EX_LAYERED = 0x00080000L;
    private const uint LWA_ALPHA = 0x00000002;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const uint GUI_INMOVESIZE = 0x00000002;
    private const uint GW_HWNDPREV = 3;
    private const uint GW_OWNER = 4;
    private const uint GA_ROOT = 2;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int ProcessMetaCacheTtlMs = 15_000;
    private const int MaxOcclusionWalk = 256;

    private static readonly HashSet<string> ProtectedShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland"
    };

    private static readonly HashSet<string> SystemDialogClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "#32770",
        "OperationStatusWindow",
        "Credential Dialog Xaml Host"
    };

    private static readonly HashSet<string> SystemDialogProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "PickerHost",
        "dllhost",
        "PrintDialog",
        "OpenWith",
        "CredentialUIBroker",
        "splwow64",
        "PrintIsolationHost"
    };

    private static readonly HashSet<string> TransientPopupClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "#32768",
        "#32770",
        "ComboLBox",
        "Auto-Suggest Dropdown",
        "DropDown",
        "ListviewPopup"
    };

    private static readonly HashSet<string> ImeProcessExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "TextInputHost",
        "WindowsInputExperience",
        "ChsIME",
        "ChtIME",
        "ChsWubi",
        "ImeBroker",
        "ctfmon",
        "TabTip",
        "MSIME",
        "IMJP",
        "IMKR"
    };

    private static readonly string[] ImeProcessPrefixes =
    {
        "wetype",
        "sogou",
        "sgpinyin",
        "sgtool",
        "sopy",
        "baiduime",
        "baidupinyin",
        "baidushurufa",
        "qqpy",
        "qqpinyin",
        "qqwubi",
        "iflyime",
        "iflyinput",
        "iflyvoice",
        "weasel",
        "palminput",
        "unispim",
        "huayupy",
        "bingime",
        "googlepinyin",
        "2345pinyin",
        "WindowsInternal.ComposableShell.Experiences.TextInput"
    };

    private static readonly HashSet<string> ImeClassExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CiceroUIWndFrame",
        "MSCTFIME UI",
        "IME"
    };

    private static readonly string[] ImeClassPrefixes =
    {
        "CandidateWindow",
        "Microsoft.IME",
        "Sogou_",
        "SoPY_",
        "QQPinyin",
        "BaiduPinyin",
        "WeType",
        "wetype",
        "Weasel",
        "iFlyIME",
        "PalmInput"
    };

    private static readonly string[] ImeClassContains =
    {
        "CandidateWindow",
        "ImeCandidate"
    };

    [ThreadStatic]
    private static byte[]? _tlsDarkRow;
    [ThreadStatic]
    private static byte _tlsDarkB, _tlsDarkG, _tlsDarkR;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private const ushort VK_TAB = 0x09;
    private const ushort VK_ESCAPE = 0x1B;
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_RWIN = 0x5C;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLayeredWindowAttributes(IntPtr hwnd, out uint pcrKey, out byte pbAlpha, out uint pdwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint dwAffinity);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public UIntPtr UniqueProcessId;
        public UIntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        ref PROCESS_BASIC_INFORMATION processInformation,
        int processInformationLength,
        out int returnLength);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    private static long GetWindowLongPtrValue(IntPtr hwnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, nIndex).ToInt64() : GetWindowLong32(hwnd, nIndex).ToInt64();

    public static uint GetWindowProcessId(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return 0;
        try
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            return pid;
        }
        catch
        {
            return 0;
        }
    }

    public static bool TryDescribeWindow(IntPtr hwnd, out uint processId, out string processName, out string title)
    {
        processId = 0;
        processName = string.Empty;
        title = string.Empty;

        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            return false;

        try
        {
            GetWindowThreadProcessId(hwnd, out processId);
            var sb = new StringBuilder(256);
            int len = GetWindowText(hwnd, sb, sb.Capacity);
            title = len > 0 ? sb.ToString().Trim() : string.Empty;

            if (processId != 0)
            {
                try
                {
                    using var proc = Process.GetProcessById((int)processId);
                    processName = (proc.ProcessName ?? string.Empty).Trim();
                }
                catch { }
            }

            if (string.IsNullOrWhiteSpace(processName) && !string.IsNullOrWhiteSpace(title))
                processName = title;

            return processId != 0 || !string.IsNullOrEmpty(title);
        }
        catch
        {
            return false;
        }
    }

    public static RemoteWindowBoundsSnapshot QueryWindowBounds(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            return new RemoteWindowBoundsSnapshot(RemoteLockedWindowState.Closed, Rectangle.Empty);

        if (IsIconic(hwnd))
            return new RemoteWindowBoundsSnapshot(RemoteLockedWindowState.Minimized, Rectangle.Empty);

        if (!IsWindowVisible(hwnd))
            return new RemoteWindowBoundsSnapshot(RemoteLockedWindowState.Hidden, Rectangle.Empty);

        try
        {
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return new RemoteWindowBoundsSnapshot(RemoteLockedWindowState.Hidden, Rectangle.Empty);
        }
        catch { }

        if (!TryGetVisibleWindowRect(hwnd, out var rect) || rect.Width < 16 || rect.Height < 16)
            return new RemoteWindowBoundsSnapshot(RemoteLockedWindowState.Hidden, Rectangle.Empty);

        return new RemoteWindowBoundsSnapshot(RemoteLockedWindowState.Available, rect);
    }

    private static bool TryGetVisibleWindowRect(IntPtr hwnd, out Rectangle bounds)
    {
        bounds = Rectangle.Empty;
        try
        {
            if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT dwmRect, Marshal.SizeOf<RECT>()) == 0)
            {
                int w = dwmRect.Right - dwmRect.Left;
                int h = dwmRect.Bottom - dwmRect.Top;
                if (w > 0 && h > 0)
                {
                    bounds = Rectangle.FromLTRB(dwmRect.Left, dwmRect.Top, dwmRect.Right, dwmRect.Bottom);
                    return true;
                }
            }
        }
        catch { }

        if (GetWindowRect(hwnd, out RECT winRect))
        {
            int w = winRect.Right - winRect.Left;
            int h = winRect.Bottom - winRect.Top;
            if (w > 0 && h > 0)
            {
                bounds = Rectangle.FromLTRB(winRect.Left, winRect.Top, winRect.Right, winRect.Bottom);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Selects the display with maximum overlap against desiredScreenRect, clamps within that display,
    /// and aligns dimensions to even integers >= 64 (required by H.264 / NV12).
    /// </summary>
    public static bool ResolveCropRectOnDisplay(
        Rectangle desiredScreenRect,
        IReadOnlyList<RemoteDisplayInfo> displays,
        out int displayIndex,
        out Rectangle cropRelPx,
        out Rectangle cropScreenPx)
    {
        displayIndex = 0;
        cropRelPx = Rectangle.Empty;
        cropScreenPx = Rectangle.Empty;

        if (displays is null || displays.Count == 0)
            return false;

        int bestIdx = 0;
        long bestArea = -1;
        long bestDistSq = long.MaxValue;
        long desiredCx = desiredScreenRect.Left + (long)desiredScreenRect.Width / 2;
        long desiredCy = desiredScreenRect.Top + (long)desiredScreenRect.Height / 2;

        for (int i = 0; i < displays.Count; i++)
        {
            var d = displays[i];
            var dRect = new Rectangle(d.Left, d.Top, Math.Max(1, d.Width), Math.Max(1, d.Height));
            var inter = Rectangle.Intersect(dRect, desiredScreenRect);
            long area = (!inter.IsEmpty && inter.Width > 0 && inter.Height > 0)
                ? (long)inter.Width * inter.Height
                : 0;

            if (area > bestArea)
            {
                bestArea = area;
                bestIdx = i;
            }
            else if (area == 0 && bestArea <= 0)
            {
                long dx = (d.Left + (long)d.Width / 2) - desiredCx;
                long dy = (d.Top + (long)d.Height / 2) - desiredCy;
                long distSq = dx * dx + dy * dy;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    bestIdx = i;
                }
            }
        }

        var chosen = displays[bestIdx];
        int monW = Math.Max(2, chosen.Width);
        int monH = Math.Max(2, chosen.Height);
        int maxEvenW = Math.Max(2, monW & ~1);
        int maxEvenH = Math.Max(2, monH & ~1);
        int minW = Math.Min(64, maxEvenW);
        int minH = Math.Min(64, maxEvenH);

        var monRect = new Rectangle(chosen.Left, chosen.Top, monW, monH);
        var clipped = Rectangle.Intersect(monRect, desiredScreenRect);
        int rawLeft, rawTop, rawW, rawH;

        if (!clipped.IsEmpty && clipped.Width > 0 && clipped.Height > 0)
        {
            rawLeft = clipped.Left - chosen.Left;
            rawTop = clipped.Top - chosen.Top;
            rawW = clipped.Width;
            rawH = clipped.Height;
        }
        else
        {
            rawW = Math.Min(maxEvenW, Math.Max(minW, desiredScreenRect.Width));
            rawH = Math.Min(maxEvenH, Math.Max(minH, desiredScreenRect.Height));
            rawLeft = Math.Max(0, Math.Min(monW - rawW, desiredScreenRect.Left - chosen.Left));
            rawTop = Math.Max(0, Math.Min(monH - rawH, desiredScreenRect.Top - chosen.Top));
        }

        int evenW = Math.Max(minW, Math.Min(maxEvenW, rawW & ~1));
        int evenH = Math.Max(minH, Math.Min(maxEvenH, rawH & ~1));
        int relX = Math.Max(0, Math.Min(monW - evenW, rawLeft));
        int relY = Math.Max(0, Math.Min(monH - evenH, rawTop));

        displayIndex = bestIdx;
        cropRelPx = new Rectangle(relX, relY, evenW, evenH);
        cropScreenPx = new Rectangle(chosen.Left + relX, chosen.Top + relY, evenW, evenH);
        return true;
    }

    public static void CropTopDownBgra(
        byte[] srcBgra,
        int srcStride,
        int srcWidth,
        int srcHeight,
        Rectangle cropRelPx,
        byte[] dstBgra,
        int dstStride)
    {
        if (srcBgra is null || dstBgra is null || cropRelPx.Width <= 0 || cropRelPx.Height <= 0)
            return;

        int x = Math.Max(0, cropRelPx.Left);
        int y = Math.Max(0, cropRelPx.Top);
        int copyW = Math.Min(cropRelPx.Width, Math.Max(0, srcWidth - x));
        int copyH = Math.Min(cropRelPx.Height, Math.Max(0, srcHeight - y));
        if (copyW <= 0 || copyH <= 0)
            return;

        int rowBytes = copyW * 4;
        if (rowBytes > dstStride)
            rowBytes = dstStride & ~3;

        int xByteOffset = x * 4;
        for (int row = 0; row < copyH; row++)
        {
            int srcOff = (y + row) * srcStride + xByteOffset;
            int dstOff = row * dstStride;
            if (srcOff < 0 || srcOff + rowBytes > srcBgra.Length || dstOff + rowBytes > dstBgra.Length)
                break;
            Buffer.BlockCopy(srcBgra, srcOff, dstBgra, dstOff, rowBytes);
        }
    }

    /// <summary>
    /// Walks windows strictly above lockedHwnd in Z-order and collects crop-relative rectangles
    /// of visible foreign-process windows that overlap cropScreenPx.
    /// Same-PID windows (menus, dropdowns, dialogs of the locked app) are never masked.
    /// </summary>
    public static List<Rectangle> CollectForeignOcclusionRects(
        IntPtr lockedHwnd,
        uint lockedPid,
        Rectangle cropScreenPx)
    {
        var result = new List<Rectangle>();
        if (lockedHwnd == IntPtr.Zero || lockedPid == 0 || cropScreenPx.Width <= 0 || cropScreenPx.Height <= 0)
            return result;

        try
        {
            IntPtr cur = GetWindow(lockedHwnd, GW_HWNDPREV);
            int walked = 0;
            while (cur != IntPtr.Zero && walked++ < MaxOcclusionWalk)
            {
                if (cur != lockedHwnd && IsWindowVisible(cur) && !IsIconic(cur))
                {
                    bool skip = false;
                    try
                    {
                        if (DwmGetWindowAttribute(cur, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                            skip = true;
                    }
                    catch { }

                    if (!skip)
                    {
                        long exStyle = GetWindowLongPtrValue(cur, GWL_EXSTYLE);
                        if ((exStyle & WS_EX_LAYERED) != 0)
                        {
                            if ((exStyle & WS_EX_TRANSPARENT) != 0)
                                skip = true;
                            else if (GetLayeredWindowAttributes(cur, out _, out byte alpha, out uint flags) &&
                                     (flags & LWA_ALPHA) != 0 && alpha == 0)
                                skip = true;
                        }
                    }

                    if (!skip)
                    {
                        GetWindowThreadProcessId(cur, out uint pid);
                        if (pid != 0 && pid != lockedPid && TryGetVisibleWindowRect(cur, out var winRect))
                        {
                            var inter = Rectangle.Intersect(winRect, cropScreenPx);
                            if (!inter.IsEmpty && inter.Width > 0 && inter.Height > 0)
                            {
                                result.Add(new Rectangle(
                                    inter.Left - cropScreenPx.Left,
                                    inter.Top - cropScreenPx.Top,
                                    inter.Width,
                                    inter.Height));
                            }
                        }
                    }
                }

                cur = GetWindow(cur, GW_HWNDPREV);
            }
        }
        catch { }

        return result;
    }

    private static byte[] GetOrCreateDarkRow(int width, byte b, byte g, byte r)
    {
        int needed = width * 4;
        var row = _tlsDarkRow;
        if (row is null || row.Length < needed || _tlsDarkB != b || _tlsDarkG != g || _tlsDarkR != r)
        {
            row = new byte[Math.Max(needed, 2048 * 4)];
            for (int i = 0; i < row.Length; i += 4)
            {
                row[i] = b;
                row[i + 1] = g;
                row[i + 2] = r;
                row[i + 3] = 0xFF;
            }
            _tlsDarkRow = row;
            _tlsDarkB = b;
            _tlsDarkG = g;
            _tlsDarkR = r;
        }
        return row;
    }

    public static void ApplyDarkMaskRects(
        byte[] cropBgra,
        int width,
        int height,
        int stride,
        IReadOnlyList<Rectangle> maskRectsRel,
        byte b = 0x1A,
        byte g = 0x16,
        byte r = 0x14)
    {
        if (cropBgra is null || maskRectsRel is null || maskRectsRel.Count == 0 || width <= 0 || height <= 0)
            return;

        byte[] fillRow = GetOrCreateDarkRow(width, b, g, r);

        for (int i = 0; i < maskRectsRel.Count; i++)
        {
            var rect = maskRectsRel[i];
            int x0 = Math.Max(0, rect.Left);
            int y0 = Math.Max(0, rect.Top);
            int x1 = Math.Min(width, rect.Right);
            int y1 = Math.Min(height, rect.Bottom);
            int copyBytes = (x1 - x0) * 4;
            if (copyBytes <= 0 || y1 <= y0)
                continue;

            int xByteOffset = x0 * 4;
            for (int y = y0; y < y1; y++)
            {
                int dstOff = y * stride + xByteOffset;
                if (dstOff < 0 || dstOff + copyBytes > cropBgra.Length)
                    break;
                Buffer.BlockCopy(fillRow, 0, cropBgra, dstOff, copyBytes);
            }
        }
    }

    public static byte[] RenderPlaceholderBgra(int width, int height, string title, string subtitle)
    {
        int w = Math.Max(64, width & ~1);
        int h = Math.Max(64, height & ~1);
        int stride = w * 4;
        var buffer = new byte[stride * h];

        try
        {
            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.Clear(Color.FromArgb(255, 0x14, 0x16, 0x1A));

                float cardW = Math.Min(w - 24f, Math.Max(160f, Math.Min(420f, w * 0.72f)));
                float cardH = Math.Min(h - 24f, Math.Max(52f, Math.Min(128f, h * 0.56f)));
                float cardX = (w - cardW) / 2f;
                float cardY = (h - cardH) / 2f;
                float radius = Math.Min(12f, Math.Min(cardW, cardH) * 0.2f);

                using (var cardBg = new SolidBrush(Color.FromArgb(255, 0x1B, 0x1E, 0x24)))
                using (var cardBorder = new Pen(Color.FromArgb(255, 0x30, 0x35, 0x40), 1f))
                using (var path = CreateRoundedRect(cardX, cardY, cardW, cardH, radius))
                {
                    g.FillPath(cardBg, path);
                    g.DrawPath(cardBorder, path);
                }

                float centerY = cardY + cardH / 2f;
                bool showSubtitle = cardH >= 74f && !string.IsNullOrWhiteSpace(subtitle);
                float titleSize = Math.Max(11f, Math.Min(18f, cardW / 20f));
                float subSize = Math.Max(9.5f, Math.Min(12.5f, cardW / 30f));

                using var dotBrush = new SolidBrush(Color.FromArgb(255, 0xFF, 0x6B, 0x00));
                float dotR = 4f;
                g.FillEllipse(dotBrush, w / 2f - dotR, showSubtitle ? centerY - titleSize - 13f : centerY - titleSize - 4f, dotR * 2f, dotR * 2f);

                using var titleFont = new Font("Microsoft YaHei UI", titleSize, FontStyle.Bold, GraphicsUnit.Pixel);
                using var titleBrush = new SolidBrush(Color.FromArgb(255, 0xF5, 0xF6, 0xF8));
                var titleRect = showSubtitle
                    ? new RectangleF(cardX + 12f, centerY - titleSize * 0.9f, cardW - 24f, titleSize * 1.6f)
                    : new RectangleF(cardX + 12f, centerY - titleSize * 0.4f, cardW - 24f, titleSize * 1.8f);
                GdiOpticalText.DrawSingleLineCentered(
                    g,
                    title ?? string.Empty,
                    titleFont,
                    titleBrush,
                    titleRect,
                    StringAlignment.Center,
                    StringTrimming.EllipsisCharacter,
                    opticalSample: GdiOpticalText.CanonicalOpticalSample);

                if (showSubtitle)
                {
                    using var subFont = new Font("Microsoft YaHei UI", subSize, FontStyle.Regular, GraphicsUnit.Pixel);
                    using var subBrush = new SolidBrush(Color.FromArgb(255, 0x9B, 0xA2, 0xAE));
                    var subRect = new RectangleF(cardX + 14f, centerY + titleSize * 0.65f, cardW - 28f, subSize * 1.9f);
                    GdiOpticalText.DrawSingleLineCentered(
                        g,
                        subtitle,
                        subFont,
                        subBrush,
                        subRect,
                        StringAlignment.Center,
                        StringTrimming.EllipsisCharacter,
                        opticalSample: GdiOpticalText.CanonicalOpticalSample);
                }
            }

            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < h; y++)
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), buffer, y * stride, stride);
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }
        catch
        {
            for (int i = 0; i < buffer.Length; i += 4)
            {
                buffer[i] = 0x1A;
                buffer[i + 1] = 0x16;
                buffer[i + 2] = 0x14;
                buffer[i + 3] = 0xFF;
            }
        }

        return buffer;
    }

    private static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        float d = r * 2f;
        path.AddArc(x, y, d, d, 180f, 90f);
        path.AddArc(x + w - d, y, d, d, 270f, 90f);
        path.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
        path.AddArc(x, y + h - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }

    public static bool IsWindowInMoveSizeLoop(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            uint tid = GetWindowThreadProcessId(hwnd, out _);
            if (tid == 0) return false;
            var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
            if (!GetGUIThreadInfo(tid, ref info))
                return false;
            return (info.flags & GUI_INMOVESIZE) != 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsProtectedHostUiAtPoint(int screenX, int screenY, uint selfPid)
    {
        try
        {
            IntPtr hit = WindowFromPoint(new POINT { X = screenX, Y = screenY });
            if (hit == IntPtr.Zero) return false;

            if (selfPid != 0 && GetWindowProcessId(hit) == selfPid)
                return true;

            IntPtr root = GetAncestor(hit, GA_ROOT);
            if (root == IntPtr.Zero) root = hit;

            if (selfPid != 0 && GetWindowProcessId(root) == selfPid)
                return true;

            var sb = new StringBuilder(64);
            int len = GetClassName(root, sb, sb.Capacity);
            if (len > 0 && ProtectedShellClasses.Contains(sb.ToString()))
                return true;

            return false;
        }
        catch
        {
            return false;
        }
    }

    public static List<Rectangle> CollectUnexcludedProcessWindowRects(uint targetPid, Rectangle cropScreenPx)
    {
        var result = new List<Rectangle>();
        if (targetPid == 0 || cropScreenPx.Width <= 0 || cropScreenPx.Height <= 0)
            return result;

        try
        {
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
                    return true;

                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid != targetPid)
                    return true;

                try
                {
                    if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                        return true;
                }
                catch { }

                try
                {
                    if (GetWindowDisplayAffinity(hwnd, out uint affinity) && affinity == WDA_EXCLUDEFROMCAPTURE)
                        return true;
                }
                catch { }

                long exStyle = GetWindowLongPtrValue(hwnd, GWL_EXSTYLE);
                if ((exStyle & WS_EX_LAYERED) != 0 &&
                    GetLayeredWindowAttributes(hwnd, out uint _, out byte alpha, out uint flags) &&
                    (flags & LWA_ALPHA) != 0 && alpha == 0)
                {
                    return true;
                }

                if (TryGetVisibleWindowRect(hwnd, out var winRect))
                {
                    var inter = Rectangle.Intersect(winRect, cropScreenPx);
                    if (!inter.IsEmpty && inter.Width > 0 && inter.Height > 0)
                    {
                        result.Add(new Rectangle(
                            inter.Left - cropScreenPx.Left,
                            inter.Top - cropScreenPx.Top,
                            inter.Width,
                            inter.Height));
                    }
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }

        return result;
    }

    public static List<long> CaptureExistingSiblingHwnds(IntPtr lockedHwnd, uint lockedPid)
    {
        var excluded = new List<long>();
        if (lockedHwnd == IntPtr.Zero || lockedPid == 0)
            return excluded;

        try
        {
            EnumWindows((hwnd, _) =>
            {
                if (hwnd == lockedHwnd || (!IsWindowVisible(hwnd) && !IsIconic(hwnd)))
                    return true;

                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid != lockedPid)
                    return true;

                if (IsCloaked(hwnd))
                    return true;

                if (IsOwnedByWindow(hwnd, lockedHwnd) || IsTransientPopupOrDialog(hwnd))
                    return true;

                excluded.Add(hwnd.ToInt64());
                return true;
            }, IntPtr.Zero);
        }
        catch { }

        return excluded;
    }

    private readonly record struct VisualWindowCandidate(
        IntPtr Hwnd,
        uint Pid,
        Rectangle Rect,
        string ClassName,
        bool IsMain,
        bool IsProtectedShell,
        bool IsExcludedSibling,
        LockedWindowOwnerLink OwnerLink,
        bool IsSystemDialog,
        bool IsDescendantOfLocked,
        bool IsImeCandidate,
        bool IsTransientPopup);

    public static (bool IsAllowed, bool ExpandsUnion, bool IsCrossProcessDialog) ClassifyLockedWindowCandidate(
        bool isMain,
        uint pid,
        uint lockedPid,
        uint selfPid,
        bool isExcludedSibling,
        bool isProtectedShell,
        LockedWindowOwnerLink ownerLink,
        bool isSystemDialog,
        bool isDescendantOfLocked,
        bool mainModalBlocked,
        bool isAboveMainInZOrder,
        bool allowImeOverlay,
        bool isImeCandidate,
        int rectWidth,
        int rectHeight,
        bool isTransientPopup = false)
    {
        if (isMain)
            return (true, true, false);

        if ((selfPid != 0 && pid == selfPid) ||
            isProtectedShell ||
            isExcludedSibling ||
            ownerLink == LockedWindowOwnerLink.OwnedByExcludedSibling)
        {
            return (false, false, false);
        }

        // IME candidate windows must never expand the locked-window union rect (prevents viewport squeeze/wobble while typing)
        if (isImeCandidate)
            return allowImeOverlay ? (true, false, false) : (false, false, false);

        bool usableSize = rectWidth >= 16 && rectHeight >= 14;
        if (ownerLink == LockedWindowOwnerLink.OwnedByTarget && usableSize)
            return (true, true, lockedPid != 0 && pid != lockedPid);

        if (lockedPid != 0 && pid == lockedPid && ownerLink == LockedWindowOwnerLink.UnownedOrSelfOwned && usableSize)
            return (true, true, false);

        if (ownerLink == LockedWindowOwnerLink.UnownedOrSelfOwned &&
            isSystemDialog &&
            usableSize &&
            isAboveMainInZOrder &&
            (mainModalBlocked || isDescendantOfLocked))
        {
            return (true, true, lockedPid != 0 && pid != lockedPid);
        }

        if (ownerLink == LockedWindowOwnerLink.UnownedOrSelfOwned &&
            isDescendantOfLocked &&
            isTransientPopup &&
            usableSize &&
            isAboveMainInZOrder)
        {
            return (true, true, lockedPid != 0 && pid != lockedPid);
        }

        return (false, false, false);
    }

    /// <summary>
    /// Captures the locked window together with owned popups, cross-process system modal dialogs
    /// (such as Edge's File Open / Save As / Print / PickerHost / dllhost dialogs), their dropdowns/menus,
    /// and newly opened child windows of the same process in exact top-down Z-order.
    /// Pre-existing unrelated sibling windows, foreign windows, shell chrome, and 502Clip UI stay excluded and masked out.
    /// </summary>
    public static RemoteLockedWindowVisualSet QueryLockedWindowVisualSet(
        IntPtr lockedHwnd,
        uint lockedPid,
        IReadOnlyCollection<long>? excludedSiblingHwnds,
        IReadOnlyList<RemoteDisplayInfo> displays) =>
        QueryLockedWindowVisualSet(
            lockedHwnd,
            lockedPid,
            excludedSiblingHwnds,
            displays,
            (uint)Process.GetCurrentProcess().Id);

    public static RemoteLockedWindowVisualSet QueryLockedWindowVisualSet(
        IntPtr lockedHwnd,
        uint lockedPid,
        IReadOnlyCollection<long>? excludedSiblingHwnds,
        IReadOnlyList<RemoteDisplayInfo> displays,
        uint selfPid)
    {
        var mainSnap = QueryWindowBounds(lockedHwnd);
        if (mainSnap.State != RemoteLockedWindowState.Available)
        {
            return new RemoteLockedWindowVisualSet(
                mainSnap.State,
                Rectangle.Empty,
                Rectangle.Empty,
                false,
                Array.Empty<RemoteZOrderWindowRect>(),
                Array.Empty<uint>());
        }

        Rectangle mainRect = mainSnap.ScreenRectPx;
        Rectangle mainMonitorRect = ResolveBestMonitorBounds(mainRect, displays);
        Rectangle mainClipped = mainMonitorRect.IsEmpty ? mainRect : Rectangle.Intersect(mainRect, mainMonitorRect);
        if (mainClipped.IsEmpty || mainClipped.Width <= 0 || mainClipped.Height <= 0)
            mainClipped = mainRect;

        bool mainModalBlocked = false;
        try { mainModalBlocked = !IsWindowEnabled(lockedHwnd); } catch { }

        uint uwpInnerPid = 0;
        string mainCls = GetWindowClassNameSafe(lockedHwnd);
        if (string.Equals(mainCls, "ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                IntPtr coreChild = FindWindowEx(lockedHwnd, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
                if (coreChild != IntPtr.Zero)
                {
                    uint childPid = GetWindowProcessId(coreChild);
                    if (childPid != 0 && childPid != lockedPid && (selfPid == 0 || childPid != selfPid))
                        uwpInnerPid = childPid;
                }
            }
            catch { }
        }

        var excludedSet = excludedSiblingHwnds is { Count: > 0 }
            ? new HashSet<long>(excludedSiblingHwnds)
            : null;

        var candidates = new List<VisualWindowCandidate>();
        int mainZIndex = int.MaxValue;

        try
        {
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
                    return true;

                if (IsCloaked(hwnd))
                    return true;

                if (TryIsCaptureExcluded(hwnd))
                    return true;

                long exStyle = GetWindowLongPtrValue(hwnd, GWL_EXSTYLE);
                if ((exStyle & WS_EX_LAYERED) != 0)
                {
                    if ((exStyle & WS_EX_TRANSPARENT) != 0)
                        return true;
                    if (GetLayeredWindowAttributes(hwnd, out uint _, out byte alpha, out uint flags) &&
                        (flags & LWA_ALPHA) != 0 && alpha < 20)
                    {
                        return true;
                    }
                }

                string clsName = GetWindowClassNameSafe(hwnd);
                if (string.Equals(clsName, "tooltips_class32", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(clsName, "SysDragImage", StringComparison.OrdinalIgnoreCase) ||
                    ((exStyle & WS_EX_TOOLWINDOW) != 0 && (exStyle & WS_EX_TRANSPARENT) != 0))
                {
                    return true;
                }

                if (!TryGetVisibleWindowRect(hwnd, out var winRect) || winRect.Width <= 0 || winRect.Height <= 0)
                    return true;

                bool isMain = hwnd == lockedHwnd;
                uint pid = GetWindowProcessId(hwnd);
                bool isProtectedShell = !string.IsNullOrEmpty(clsName) && ProtectedShellClasses.Contains(clsName);
                bool isExcludedSibling = !isMain && excludedSet is not null && excludedSet.Contains(hwnd.ToInt64());
                LockedWindowOwnerLink ownerLink = isMain
                    ? LockedWindowOwnerLink.UnownedOrSelfOwned
                    : ClassifyOwnerLink(hwnd, pid, lockedHwnd, lockedPid, excludedSet);
                bool isSystemDialog = !isMain && !isProtectedShell && (selfPid == 0 || pid != selfPid) && IsSystemDialogWindow(hwnd, pid, clsName);
                bool isDescendantOfLocked = !isMain && !isProtectedShell && lockedPid != 0 && pid != lockedPid && IsDescendantProcess(pid, lockedPid);
                bool isImeCandidate = !isMain && !isProtectedShell && IsImeCandidateWindow(pid, clsName);
                bool isTransientPopup = !isMain && IsTransientPopupOrDialog(hwnd, clsName);

                if (isMain)
                    mainZIndex = candidates.Count;

                candidates.Add(new VisualWindowCandidate(
                    hwnd,
                    pid,
                    winRect,
                    clsName,
                    isMain,
                    isProtectedShell,
                    isExcludedSibling,
                    ownerLink,
                    isSystemDialog,
                    isDescendantOfLocked,
                    isImeCandidate,
                    isTransientPopup));

                return true;
            }, IntPtr.Zero);
        }
        catch { }

        var isAllowedArr = new bool[candidates.Count];
        var expandsUnionArr = new bool[candidates.Count];
        var allowedCrossPids = new HashSet<uint>();
        var allowedCrossHwnds = new HashSet<IntPtr>();
        if (uwpInnerPid != 0)
            allowedCrossPids.Add(uwpInnerPid);
        Rectangle crossMonitorModalRect = Rectangle.Empty;

        // Pass 1: primary locked window, same-PID windows, UWP inner process windows, cross-PID owned dialogs, and modal/descendant system dialogs/popups
        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            var res = ClassifyLockedWindowCandidate(
                c.IsMain,
                c.Pid,
                lockedPid,
                selfPid,
                c.IsExcludedSibling,
                c.IsProtectedShell,
                c.OwnerLink,
                c.IsSystemDialog,
                c.IsDescendantOfLocked,
                mainModalBlocked,
                isAboveMainInZOrder: i < mainZIndex,
                allowImeOverlay: false,
                c.IsImeCandidate,
                c.Rect.Width,
                c.Rect.Height,
                isTransientPopup: c.IsTransientPopup);

            bool isUwpInnerWindow = !res.IsAllowed &&
                                    uwpInnerPid != 0 &&
                                    c.Pid == uwpInnerPid &&
                                    (selfPid == 0 || c.Pid != selfPid) &&
                                    !c.IsProtectedShell &&
                                    !c.IsExcludedSibling &&
                                    c.OwnerLink != LockedWindowOwnerLink.OwnedByExcludedSibling &&
                                    c.OwnerLink != LockedWindowOwnerLink.OwnedByForeign &&
                                    c.Rect.Width >= 16 &&
                                    c.Rect.Height >= 14;

            if (!res.IsAllowed && !isUwpInnerWindow)
                continue;

            bool expands = res.IsAllowed ? res.ExpandsUnion : true;
            bool isCrossDialog = res.IsAllowed ? res.IsCrossProcessDialog : true;

            bool onMainMon = mainMonitorRect.IsEmpty || Rectangle.Intersect(c.Rect, mainMonitorRect).Width > 0;
            if (onMainMon)
            {
                isAllowedArr[i] = true;
                expandsUnionArr[i] = expands;
                if (isCrossDialog && c.Pid != 0)
                {
                    allowedCrossPids.Add(c.Pid);
                    allowedCrossHwnds.Add(c.Hwnd);
                }
            }
            else if (!onMainMon && mainModalBlocked && (c.OwnerLink == LockedWindowOwnerLink.OwnedByTarget || isCrossDialog))
            {
                crossMonitorModalRect = crossMonitorModalRect.IsEmpty
                    ? c.Rect
                    : Rectangle.Union(crossMonitorModalRect, c.Rect);
                isAllowedArr[i] = true;
                if (isCrossDialog && c.Pid != 0)
                {
                    allowedCrossPids.Add(c.Pid);
                    allowedCrossHwnds.Add(c.Hwnd);
                }
            }
        }

        // Compute IME allowance after Pass 1 so CJK IME candidate bars work inside cross-PID system dialogs
        // and stay visible during brief 3rd-party IME candidate-bar focus switches
        bool allowImeOverlay =
            IsForegroundAllowedWindow(lockedHwnd, lockedPid, selfPid, excludedSiblingHwnds, allowedCrossPids) ||
            IsForegroundImeForAvailableWindow(lockedHwnd);

        // Pass 2: dropdowns/context menus/sub-dialogs belonging to allowed cross-PID dialogs + IME overlay
        for (int i = 0; i < candidates.Count; i++)
        {
            if (isAllowedArr[i])
                continue;

            var c = candidates[i];
            if ((selfPid != 0 && c.Pid == selfPid) ||
                c.IsProtectedShell ||
                c.IsExcludedSibling ||
                c.OwnerLink == LockedWindowOwnerLink.OwnedByExcludedSibling)
            {
                continue;
            }

            if (allowedCrossPids.Count > 0 &&
                allowedCrossPids.Contains(c.Pid) &&
                c.OwnerLink != LockedWindowOwnerLink.OwnedByForeign &&
                c.Rect.Width >= 16 &&
                c.Rect.Height >= 14 &&
                (c.IsTransientPopup || IsOwnedByAny(c.Hwnd, allowedCrossHwnds)))
            {
                bool onMainMon = mainMonitorRect.IsEmpty || Rectangle.Intersect(c.Rect, mainMonitorRect).Width > 0;
                isAllowedArr[i] = true;
                expandsUnionArr[i] = onMainMon;
            }
            else if (allowImeOverlay && c.IsImeCandidate)
            {
                isAllowedArr[i] = true;
                expandsUnionArr[i] = false;
            }
        }

        Rectangle unionRect = mainClipped;
        int allowedCountOnMainMonitor = 0;
        for (int i = 0; i < candidates.Count; i++)
        {
            if (!expandsUnionArr[i])
                continue;

            var rect = candidates[i].Rect;
            if (mainMonitorRect.IsEmpty || Rectangle.Intersect(rect, mainMonitorRect).Width > 0)
            {
                var clipped = mainMonitorRect.IsEmpty ? rect : Rectangle.Intersect(rect, mainMonitorRect);
                if (!clipped.IsEmpty && clipped.Width > 0 && clipped.Height > 0)
                {
                    unionRect = Rectangle.Union(unionRect, clipped);
                    allowedCountOnMainMonitor++;
                }
            }
        }

        if (mainModalBlocked && !crossMonitorModalRect.IsEmpty)
        {
            unionRect = crossMonitorModalRect;
        }

        // Keep only entries intersecting unionRect, stopping after the bottom-most allowed window
        int lastAllowedIdx = -1;
        for (int i = 0; i < candidates.Count; i++)
        {
            if (isAllowedArr[i] && !Rectangle.Intersect(candidates[i].Rect, unionRect).IsEmpty)
                lastAllowedIdx = i;
        }

        var zEntries = new List<RemoteZOrderWindowRect>();
        if (lastAllowedIdx >= 0)
        {
            for (int i = 0; i <= lastAllowedIdx; i++)
            {
                var inter = Rectangle.Intersect(candidates[i].Rect, unionRect);
                if (!inter.IsEmpty && inter.Width > 0 && inter.Height > 0)
                    zEntries.Add(new RemoteZOrderWindowRect(inter, isAllowedArr[i]));
            }
        }
        else
        {
            zEntries.Add(new RemoteZOrderWindowRect(mainClipped, true));
        }

        bool hasExpanded = unionRect != mainClipped || allowedCountOnMainMonitor > 1 || (mainModalBlocked && !crossMonitorModalRect.IsEmpty);
        return new RemoteLockedWindowVisualSet(
            RemoteLockedWindowState.Available,
            mainRect,
            unionRect,
            hasExpanded,
            zEntries,
            allowedCrossPids.Count > 0 ? allowedCrossPids.ToArray() : Array.Empty<uint>());
    }

    /// <summary>
    /// Exact top-down painter's-algorithm visibility masker.
    /// Everything NOT covered by an allowed window (desktop gaps around L-shaped popups,
    /// foreign windows, excluded siblings) is filled with #14161A, while allowed popups/menus
    /// overlapping foreign windows remain completely visible.
    /// </summary>
    public static void ApplyZOrderAllowedMask(
        byte[] cropBgra,
        int width,
        int height,
        int stride,
        Rectangle cropScreenPx,
        IReadOnlyList<RemoteZOrderWindowRect> topDownZOrderRects,
        ref byte[]? scratchRowAllowed,
        byte b = 0x1A,
        byte g = 0x16,
        byte r = 0x14)
    {
        if (cropBgra is null || width <= 0 || height <= 0 || topDownZOrderRects is null || topDownZOrderRects.Count == 0)
            return;

        var clipped = new List<(int X0, int Y0, int X1, int Y1, bool IsAllowed)>(topDownZOrderRects.Count);
        for (int i = 0; i < topDownZOrderRects.Count; i++)
        {
            var e = topDownZOrderRects[i];
            int x0 = Math.Max(0, e.ScreenRectPx.Left - cropScreenPx.Left);
            int y0 = Math.Max(0, e.ScreenRectPx.Top - cropScreenPx.Top);
            int x1 = Math.Min(width, e.ScreenRectPx.Right - cropScreenPx.Left);
            int y1 = Math.Min(height, e.ScreenRectPx.Bottom - cropScreenPx.Top);
            if (x1 > x0 && y1 > y0)
                clipped.Add((x0, y0, x1, y1, e.IsAllowed));
        }

        if (clipped.Count == 0)
        {
            ApplyDarkMaskRects(cropBgra, width, height, stride, new[] { new Rectangle(0, 0, width, height) }, b, g, r);
            return;
        }

        // Fast path: bottom entry is allowed and covers the entire crop -> just paint foreign rects above it
        var bottom = clipped[clipped.Count - 1];
        if (bottom.IsAllowed && bottom.X0 == 0 && bottom.Y0 == 0 && bottom.X1 == width && bottom.Y1 == height)
        {
            bool anyForeignAbove = false;
            for (int i = 0; i < clipped.Count - 1; i++)
            {
                if (!clipped[i].IsAllowed)
                {
                    anyForeignAbove = true;
                    break;
                }
            }
            if (!anyForeignAbove)
                return;

            bool anyAllowedAbove = false;
            for (int i = 0; i < clipped.Count - 1; i++)
            {
                if (clipped[i].IsAllowed)
                {
                    anyAllowedAbove = true;
                    break;
                }
            }
            if (!anyAllowedAbove)
            {
                var foreigns = new List<Rectangle>(clipped.Count - 1);
                for (int i = 0; i < clipped.Count - 1; i++)
                {
                    var c = clipped[i];
                    foreigns.Add(Rectangle.FromLTRB(c.X0, c.Y0, c.X1, c.Y1));
                }
                ApplyDarkMaskRects(cropBgra, width, height, stride, foreigns, b, g, r);
                return;
            }
        }

        // General exact painter's-algorithm path (handles L-shaped popups, menus, and interleaved Z-order)
        if (scratchRowAllowed is null || scratchRowAllowed.Length < width)
            scratchRowAllowed = new byte[width];
        byte[] rowAllowed = scratchRowAllowed;
        byte[] darkRow = GetOrCreateDarkRow(width, b, g, r);

        for (int y = 0; y < height; y++)
        {
            Array.Clear(rowAllowed, 0, width);
            for (int i = clipped.Count - 1; i >= 0; i--)
            {
                var e = clipped[i];
                if (y < e.Y0 || y >= e.Y1)
                    continue;
                byte val = e.IsAllowed ? (byte)1 : (byte)0;
                for (int x = e.X0; x < e.X1; x++)
                    rowAllowed[x] = val;
            }

            int rowOff = y * stride;
            int xCur = 0;
            while (xCur < width)
            {
                if (rowAllowed[xCur] != 0)
                {
                    xCur++;
                    continue;
                }
                int runStart = xCur;
                while (xCur < width && rowAllowed[xCur] == 0)
                    xCur++;
                int copyBytes = (xCur - runStart) * 4;
                int dstOff = rowOff + runStart * 4;
                if (dstOff >= 0 && dstOff + copyBytes <= cropBgra.Length)
                    Buffer.BlockCopy(darkRow, 0, cropBgra, dstOff, copyBytes);
            }
        }
    }

    private static readonly ConcurrentDictionary<uint, (string Name, uint ParentPid, long ExpireTickMs)> ProcessMetaCache = new();

    private static long MonotonicTickMs() => (Stopwatch.GetTimestamp() * 1000L) / Stopwatch.Frequency;

    private static bool TryGetProcessMeta(uint pid, out string name, out uint parentPid)
    {
        name = string.Empty;
        parentPid = 0;
        if (pid == 0) return false;

        long now = MonotonicTickMs();
        if (ProcessMetaCache.TryGetValue(pid, out var cached) && now < cached.ExpireTickMs)
        {
            name = cached.Name;
            parentPid = cached.ParentPid;
            return true;
        }

        try
        {
            using var proc = Process.GetProcessById((int)pid);
            name = proc.ProcessName ?? string.Empty;
        }
        catch
        {
            name = string.Empty;
        }

        IntPtr hProc = IntPtr.Zero;
        try
        {
            hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc != IntPtr.Zero)
            {
                var pbi = new PROCESS_BASIC_INFORMATION();
                int status = NtQueryInformationProcess(hProc, 0, ref pbi, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _);
                if (status == 0)
                    parentPid = unchecked((uint)pbi.InheritedFromUniqueProcessId.ToUInt64());
            }
        }
        catch { }
        finally
        {
            if (hProc != IntPtr.Zero)
                CloseHandle(hProc);
        }

        if (ProcessMetaCache.Count > 512)
            ProcessMetaCache.Clear();
        ProcessMetaCache[pid] = (name, parentPid, now + ProcessMetaCacheTtlMs);
        return !string.IsNullOrEmpty(name) || parentPid != 0;
    }

    private static bool IsDescendantProcess(uint candidatePid, uint ancestorPid)
    {
        if (candidatePid == 0 || ancestorPid == 0 || candidatePid == ancestorPid)
            return false;

        uint cur = candidatePid;
        HashSet<uint>? visited = null;
        for (int i = 0; i < 4; i++)
        {
            if (!TryGetProcessMeta(cur, out _, out uint parentPid) || parentPid == 0)
                return false;
            if (parentPid == ancestorPid)
                return true;
            if (parentPid == cur)
                return false;
            visited ??= new HashSet<uint> { cur };
            if (!visited.Add(parentPid))
                return false;
            cur = parentPid;
        }
        return false;
    }

    private static bool IsSystemDialogProcess(uint pid) =>
        TryGetProcessMeta(pid, out string name, out _) &&
        !string.IsNullOrEmpty(name) &&
        SystemDialogProcessNames.Contains(name);

    private static bool IsSystemDialogWindow(IntPtr hwnd, uint pid, string? knownClassName = null)
    {
        string cls = knownClassName ?? GetWindowClassNameSafe(hwnd);
        if (!string.IsNullOrEmpty(cls) && SystemDialogClasses.Contains(cls))
            return true;

        if (IsSystemDialogProcess(pid))
            return true;

        if (hwnd != IntPtr.Zero && string.Equals(cls, "ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                IntPtr coreChild = FindWindowEx(hwnd, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
                if (coreChild != IntPtr.Zero && IsSystemDialogProcess(GetWindowProcessId(coreChild)))
                    return true;
            }
            catch { }
        }

        return false;
    }

    public static bool IsImeCandidateWindowInfo(string? processName, string? className)
    {
        if (className is { Length: > 0 } cls)
        {
            if (ImeClassExactNames.Contains(cls))
                return true;
            for (int i = 0; i < ImeClassPrefixes.Length; i++)
            {
                if (cls.StartsWith(ImeClassPrefixes[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            for (int i = 0; i < ImeClassContains.Length; i++)
            {
                if (cls.IndexOf(ImeClassContains[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
        }

        if (processName is { Length: > 0 } proc)
        {
            if (ImeProcessExactNames.Contains(proc))
                return true;
            for (int i = 0; i < ImeProcessPrefixes.Length; i++)
            {
                if (proc.StartsWith(ImeProcessPrefixes[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    internal static bool IsImeCandidateWindow(uint pid, string className)
    {
        if (!string.IsNullOrEmpty(className) && IsImeCandidateWindowInfo(null, className))
            return true;
        return TryGetProcessMeta(pid, out string name, out _) &&
               !string.IsNullOrEmpty(name) &&
               IsImeCandidateWindowInfo(name, className);
    }

    private static bool IsForegroundImeForAvailableWindow(IntPtr lockedHwnd)
    {
        if (lockedHwnd == IntPtr.Zero)
            return false;
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero)
                return false;
            uint fgPid = GetWindowProcessId(fg);
            string fgCls = GetWindowClassNameSafe(fg);
            if (!IsImeCandidateWindow(fgPid, fgCls))
                return false;
            if (IsOwnedByWindow(fg, lockedHwnd))
                return true;
            return TryGetVisibleWindowRect(lockedHwnd, out var lockedRect) &&
                   TryGetVisibleWindowRect(fg, out var fgRect) &&
                   RectsIntersectOrNear(fgRect, lockedRect, 48);
        }
        catch
        {
            return false;
        }
    }

    private static bool RectsIntersectOrNear(Rectangle a, Rectangle b, int marginPx)
    {
        if (a.IsEmpty || b.IsEmpty)
            return false;
        var expanded = Rectangle.Inflate(b, marginPx, marginPx);
        return expanded.IntersectsWith(a);
    }

    private static bool IsCloaked(IntPtr hwnd)
    {
        try
        {
            return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;
        }
        catch { return false; }
    }

    private static bool TryIsCaptureExcluded(IntPtr hwnd)
    {
        try
        {
            return GetWindowDisplayAffinity(hwnd, out uint affinity) && affinity == WDA_EXCLUDEFROMCAPTURE;
        }
        catch { return false; }
    }

    private static string GetWindowClassNameSafe(IntPtr hwnd)
    {
        try
        {
            var sb = new StringBuilder(64);
            int len = GetClassName(hwnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString() : string.Empty;
        }
        catch { return string.Empty; }
    }

    private static LockedWindowOwnerLink ClassifyOwnerLink(
        IntPtr candidate,
        uint candidatePid,
        IntPtr lockedHwnd,
        uint lockedPid,
        HashSet<long>? excludedSet)
    {
        if (candidate == IntPtr.Zero)
            return LockedWindowOwnerLink.UnownedOrSelfOwned;

        bool sawAnyOwner = false;
        uint lastOwnerPid = 0;
        IntPtr cur = candidate;
        for (int i = 0; i < 16; i++)
        {
            IntPtr owner = GetWindow(cur, GW_OWNER);
            if (owner == IntPtr.Zero)
                break;

            sawAnyOwner = true;
            IntPtr ownerRoot = GetAncestor(owner, GA_ROOT);
            if (ownerRoot == IntPtr.Zero)
                ownerRoot = owner;

            if (lockedHwnd != IntPtr.Zero && (owner == lockedHwnd || ownerRoot == lockedHwnd))
                return LockedWindowOwnerLink.OwnedByTarget;

            if (excludedSet is not null && excludedSet.Contains(ownerRoot.ToInt64()))
                return LockedWindowOwnerLink.OwnedByExcludedSibling;

            uint ownerPid = GetWindowProcessId(ownerRoot);
            if (lockedPid != 0 && ownerPid == lockedPid)
                return LockedWindowOwnerLink.OwnedByTarget;

            lastOwnerPid = ownerPid;
            if (owner == cur)
                break;
            cur = owner;
        }

        if (!sawAnyOwner || (candidatePid != 0 && lastOwnerPid == candidatePid))
            return LockedWindowOwnerLink.UnownedOrSelfOwned;

        return LockedWindowOwnerLink.OwnedByForeign;
    }

    private static bool IsOwnedByAny(IntPtr candidate, HashSet<IntPtr> targetHwnds)
    {
        if (candidate == IntPtr.Zero || targetHwnds.Count == 0)
            return false;

        IntPtr cur = candidate;
        for (int i = 0; i < 16; i++)
        {
            IntPtr owner = GetWindow(cur, GW_OWNER);
            if (owner == IntPtr.Zero)
                return false;
            IntPtr ownerRoot = GetAncestor(owner, GA_ROOT);
            if (ownerRoot == IntPtr.Zero)
                ownerRoot = owner;
            if (targetHwnds.Contains(owner) || targetHwnds.Contains(ownerRoot))
                return true;
            if (owner == cur)
                return false;
            cur = owner;
        }
        return false;
    }

    private static bool IsOwnedByWindow(IntPtr candidate, IntPtr rootOwner)
    {
        if (candidate == IntPtr.Zero || rootOwner == IntPtr.Zero) return false;
        IntPtr cur = candidate;
        for (int i = 0; i < 16; i++)
        {
            IntPtr owner = GetWindow(cur, GW_OWNER);
            if (owner == IntPtr.Zero) return false;
            if (owner == rootOwner) return true;
            if (owner == cur) return false;
            cur = owner;
        }
        return false;
    }

    private static bool IsTransientPopupOrDialog(IntPtr hwnd, string? knownClassName = null)
    {
        string cls = knownClassName ?? GetWindowClassNameSafe(hwnd);
        if (!string.IsNullOrEmpty(cls) && TransientPopupClasses.Contains(cls))
            return true;

        long style = GetWindowLongPtrValue(hwnd, GWL_STYLE);
        if ((style & WS_POPUP) != 0)
            return true;
        if ((style & WS_MINIMIZEBOX) == 0 && (style & WS_MAXIMIZEBOX) == 0)
            return true;

        return false;
    }

    private static Rectangle ResolveBestMonitorBounds(Rectangle rect, IReadOnlyList<RemoteDisplayInfo> displays)
    {
        if (displays is null || displays.Count == 0)
            return Rectangle.Empty;

        int bestIdx = 0;
        long bestArea = -1;
        for (int i = 0; i < displays.Count; i++)
        {
            var d = displays[i];
            var dRect = new Rectangle(d.Left, d.Top, Math.Max(1, d.Width), Math.Max(1, d.Height));
            var inter = Rectangle.Intersect(dRect, rect);
            long area = (!inter.IsEmpty && inter.Width > 0 && inter.Height > 0)
                ? (long)inter.Width * inter.Height
                : 0;
            if (area > bestArea)
            {
                bestArea = area;
                bestIdx = i;
            }
        }
        var chosen = displays[bestIdx];
        return new Rectangle(chosen.Left, chosen.Top, Math.Max(1, chosen.Width), Math.Max(1, chosen.Height));
    }

    private static bool IsHwndAllowedForLockedTarget(
        IntPtr rootHwnd,
        IntPtr lockedHwnd,
        uint lockedPid,
        uint selfPid,
        IReadOnlyCollection<long>? excludedSiblingHwnds,
        IReadOnlyCollection<uint>? allowedAuxiliaryPids,
        bool allowImeHit)
    {
        if (rootHwnd == IntPtr.Zero || lockedPid == 0)
            return false;

        uint pid = GetWindowProcessId(rootHwnd);
        if (selfPid != 0 && pid == selfPid)
            return false;

        string cls = GetWindowClassNameSafe(rootHwnd);
        if (!string.IsNullOrEmpty(cls) && ProtectedShellClasses.Contains(cls))
            return false;

        var excludedSet = excludedSiblingHwnds is { Count: > 0 }
            ? new HashSet<long>(excludedSiblingHwnds)
            : null;
        if (excludedSet is not null && excludedSet.Contains(rootHwnd.ToInt64()))
            return false;

        if (lockedHwnd != IntPtr.Zero && rootHwnd == lockedHwnd)
            return true;

        var ownerLink = ClassifyOwnerLink(rootHwnd, pid, lockedHwnd, lockedPid, excludedSet);
        if (ownerLink == LockedWindowOwnerLink.OwnedByExcludedSibling)
            return false;
        if (ownerLink == LockedWindowOwnerLink.OwnedByTarget)
            return true;
        if (ownerLink == LockedWindowOwnerLink.OwnedByForeign)
            return false;

        if (pid == lockedPid)
            return true;

        bool mainModalBlocked = false;
        if (lockedHwnd != IntPtr.Zero)
        {
            try { mainModalBlocked = !IsWindowEnabled(lockedHwnd); } catch { }
        }

        if (IsSystemDialogWindow(rootHwnd, pid, cls) && (mainModalBlocked || IsDescendantProcess(pid, lockedPid)))
            return true;

        if (allowedAuxiliaryPids is { Count: > 0 } &&
            allowedAuxiliaryPids.Contains(pid) &&
            IsTransientPopupOrDialog(rootHwnd, cls))
        {
            return true;
        }

        if (allowImeHit &&
            IsImeCandidateWindow(pid, cls) &&
            (IsForegroundAllowedWindow(lockedHwnd, lockedPid, selfPid, excludedSiblingHwnds, allowedAuxiliaryPids) ||
             IsForegroundImeForAvailableWindow(lockedHwnd)))
        {
            return true;
        }

        return false;
    }

    public static bool IsPointInAllowedProcess(int screenX, int screenY, uint allowedPid) =>
        IsPointInAllowedWindow(screenX, screenY, allowedPid, null);

    public static bool IsPointInAllowedWindow(
        int screenX,
        int screenY,
        uint allowedPid,
        IReadOnlyCollection<long>? excludedSiblingHwnds) =>
        IsPointInAllowedWindow(screenX, screenY, IntPtr.Zero, allowedPid, 0, excludedSiblingHwnds, null);

    public static bool IsPointInAllowedWindow(
        int screenX,
        int screenY,
        IntPtr lockedHwnd,
        uint lockedPid,
        uint selfPid,
        IReadOnlyCollection<long>? excludedSiblingHwnds,
        IReadOnlyCollection<uint>? allowedAuxiliaryPids = null)
    {
        if (lockedPid == 0) return false;
        try
        {
            IntPtr hit = WindowFromPoint(new POINT { X = screenX, Y = screenY });
            if (hit == IntPtr.Zero) return false;
            IntPtr root = GetAncestor(hit, GA_ROOT);
            if (root == IntPtr.Zero) root = hit;
            return IsHwndAllowedForLockedTarget(root, lockedHwnd, lockedPid, selfPid, excludedSiblingHwnds, allowedAuxiliaryPids, allowImeHit: true);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsForegroundAllowedProcess(uint allowedPid) =>
        IsForegroundAllowedWindow(allowedPid, null);

    public static bool IsForegroundAllowedWindow(
        uint allowedPid,
        IReadOnlyCollection<long>? excludedSiblingHwnds) =>
        IsForegroundAllowedWindow(IntPtr.Zero, allowedPid, 0, excludedSiblingHwnds, null);

    public static bool IsForegroundAllowedWindow(
        IntPtr lockedHwnd,
        uint lockedPid,
        uint selfPid,
        IReadOnlyCollection<long>? excludedSiblingHwnds,
        IReadOnlyCollection<uint>? allowedAuxiliaryPids = null)
    {
        if (lockedPid == 0) return false;
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            return IsHwndAllowedForLockedTarget(fg, lockedHwnd, lockedPid, selfPid, excludedSiblingHwnds, allowedAuxiliaryPids, allowImeHit: false);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsBlockedEscapeKey(ushort vk, bool ctrlHeld, bool shiftHeld, bool altHeld)
    {
        if (vk == VK_LWIN || vk == VK_RWIN)
            return true;
        if (altHeld && (vk == VK_TAB || vk == VK_ESCAPE))
            return true;
        if (ctrlHeld && vk == VK_ESCAPE)
            return true;
        _ = shiftHeld;
        return false;
    }

    public static (int X, int Y) MapNormToScreenPixel(RemoteDisplayInfo display, ushort normX, ushort normY)
    {
        int monW = Math.Max(1, display.Width);
        int monH = Math.Max(1, display.Height);
        int x = display.Left + (int)Math.Round((normX / 65535.0) * Math.Max(0, monW - 1));
        int y = display.Top + (int)Math.Round((normY / 65535.0) * Math.Max(0, monH - 1));
        return (x, y);
    }
}
