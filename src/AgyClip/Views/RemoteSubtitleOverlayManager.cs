using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.Services.RemoteDesktop;

namespace AgyClip.Views;

/// <summary>
/// Pure Win32 per-pixel-alpha layered dual-track live subtitle bar.
/// - Host mode (excludeFromCapture: true): global WS_EX_TOPMOST with kernel-verified WDA_EXCLUDEFROMCAPTURE
///   so the controlled PC sees both tracks clearly while DXGI capture / remote viewer sees zero double-subtitles.
/// - Viewer mode (excludeFromCapture: false): owned by Viewer HWND so it floats cleanly above DirectX HwndHost
///   without WPF airspace clipping.
/// Zero WPF DropShadowEffect shaders, 100% click-through (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE).
/// </summary>
public sealed class RemoteSubtitleOverlayManager : IDisposable
{
    private const string WindowClassName = "AgyClipLiveSubtitleOverlay";
    private const int ErrorClassAlreadyExists = 1410;

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 8;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_ASYNCWINDOWPOS = 0x4000;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);

    private const uint ULW_ALPHA = 0x00000002;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const int WM_NCHITTEST = 0x0084;
    private const int HTTRANSPARENT = -1;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int MA_NOACTIVATE = 3;
    private const uint MONITOR_DEFAULTTOPRIMARY = 1;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    private const int SubtitleExpireMs = 7500;
    private const int SubtitleFadeMs = 350;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int CX, CY; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public int cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint dwAffinity);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    private static readonly object ClassLock = new();
    private static bool _classRegistered;
    private static readonly WndProcDelegate SharedWndProc = WndProc;

    private readonly Dispatcher _dispatcher;
    private readonly bool _excludeFromCapture;
    private readonly RemoteSubtitleTrackState _trackState = new();
    private readonly DispatcherTimer _fadeTimer;

    private IntPtr _ownerHwnd;
    private IntPtr _hwnd;
    private bool _isVisible;
    private bool _suppressedByPrivacy;
    private bool _suppressedByUser;
    private bool _suppressedByMinimize;
    private bool _isFullscreenTopmost;
    private bool _captureVerified;
    private Rectangle _anchorScreenRect;
    private string? _lastRenderKey;
    private bool _disposed;

    public bool IsSuppressedByUser
    {
        get => _suppressedByUser;
        set
        {
            if (_suppressedByUser == value) return;
            _suppressedByUser = value;
            RenderOrHide();
        }
    }

    public RemoteSubtitleOverlayManager(Dispatcher dispatcher, bool excludeFromCapture, IntPtr ownerHwnd = default)
    {
        _dispatcher = dispatcher;
        _excludeFromCapture = excludeFromCapture;
        _ownerHwnd = ownerHwnd;

        _fadeTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(80)
        };
        _fadeTimer.Tick += (_, _) => RenderOrHide();
    }

    public void AttachOwner(IntPtr ownerHwnd)
    {
        if (_disposed) return;
        _ownerHwnd = ownerHwnd;
        if (_hwnd != IntPtr.Zero)
        {
            try { DestroyWindow(_hwnd); } catch { }
            _hwnd = IntPtr.Zero;
            _isVisible = false;
            _captureVerified = false;
        }
        RenderOrHide();
    }

    public void SetTopmost(bool topmost)
    {
        _isFullscreenTopmost = topmost;
        if (_hwnd != IntPtr.Zero && !_excludeFromCapture)
        {
            SetWindowPos(
                _hwnd,
                topmost ? HWND_TOPMOST : HWND_NOTOPMOST,
                0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
        }
    }

    public void SetSuppressedByPrivacyScreen(bool suppressed)
    {
        if (_suppressedByPrivacy == suppressed) return;
        _suppressedByPrivacy = suppressed;
        RenderOrHide();
    }

    public void SetSuppressedByMinimize(bool suppressed)
    {
        if (_suppressedByMinimize == suppressed) return;
        _suppressedByMinimize = suppressed;
        RenderOrHide();
    }

    public void UpdateAnchorScreenRect(Rectangle screenRectPx)
    {
        if (_anchorScreenRect == screenRectPx) return;
        _anchorScreenRect = screenRectPx;
        if (_isVisible)
            RenderOrHide();
    }

    public void PushSubtitle(RemoteLiveSubtitlePayload payload)
    {
        if (_disposed || payload is null) return;
        if (_dispatcher.CheckAccess())
        {
            _trackState.ApplyUpdate(payload, Net48Compat.TickCount64);
            RenderOrHide();
        }
        else
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                _trackState.ApplyUpdate(payload, Net48Compat.TickCount64);
                RenderOrHide();
            });
        }
    }

    public void Clear()
    {
        if (_dispatcher.CheckAccess())
        {
            _trackState.Clear();
            HideWindow();
        }
        else
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                _trackState.Clear();
                HideWindow();
            });
        }
    }

    private void RenderOrHide()
    {
        if (_disposed || _suppressedByPrivacy || _suppressedByUser || _suppressedByMinimize)
        {
            HideWindow();
            return;
        }

        var snap = _trackState.GetVisibleSnapshot(Net48Compat.TickCount64, SubtitleExpireMs, SubtitleFadeMs);
        if (!snap.HasAnyVisible)
        {
            HideWindow();
            return;
        }

        if (!EnsureWindowCreated())
            return;

        if (_excludeFromCapture && !_captureVerified)
        {
            // Never show unverified Host overlay to prevent double-subtitle leak on Viewer
            HideWindow();
            return;
        }

        var (anchorRect, dpiScale) = ResolveAnchorAndDpi();
        if (anchorRect.Width < 120 || anchorRect.Height < 80)
        {
            HideWindow();
            return;
        }

        int vAlphaBucket = (int)Math.Round(snap.ViewerOpacity * 40.0);
        int hAlphaBucket = (int)Math.Round(snap.HostOpacity * 40.0);
        string renderKey = $"{snap.HasViewerLine}|{snap.ViewerText}|{snap.ViewerIsFinal}|{vAlphaBucket}|{snap.HasHostLine}|{snap.HostText}|{snap.HostIsFinal}|{hAlphaBucket}|{anchorRect.Left},{anchorRect.Top},{anchorRect.Width},{anchorRect.Height}|{dpiScale:F2}|{AppLocalization.CurrentLanguage}";
        if (_isVisible && string.Equals(renderKey, _lastRenderKey, StringComparison.Ordinal))
            return;

        using var bmp = RenderSubtitleBitmap(snap, anchorRect.Width, dpiScale);
        if (bmp is null)
        {
            HideWindow();
            return;
        }

        int bottomMargin = (int)Math.Round((_excludeFromCapture ? 58 : 26) * dpiScale);
        int x = anchorRect.Left + Math.Max(0, (anchorRect.Width - bmp.Width) / 2);
        int y = Math.Max(anchorRect.Top + 8, anchorRect.Bottom - bmp.Height - bottomMargin);

        if (ApplyBitmapLayered(_hwnd, bmp, x, y))
        {
            _lastRenderKey = renderKey;
            if (!_isVisible)
            {
                ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
                _isVisible = true;
                if (_excludeFromCapture || _isFullscreenTopmost)
                {
                    SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
                }
            }
            if (!_fadeTimer.IsEnabled)
                _fadeTimer.Start();
        }
    }

    private void HideWindow()
    {
        if (_fadeTimer.IsEnabled)
            _fadeTimer.Stop();

        _lastRenderKey = null;
        if (_hwnd != IntPtr.Zero && _isVisible)
        {
            ShowWindow(_hwnd, SW_HIDE);
            _isVisible = false;
        }
    }

    private bool EnsureWindowCreated()
    {
        if (_hwnd != IntPtr.Zero)
            return true;

        try
        {
            EnsureClassRegistered();
            int exStyle = WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TRANSPARENT;
            if (_excludeFromCapture || _isFullscreenTopmost)
                exStyle |= WS_EX_TOPMOST;

            IntPtr parent = _excludeFromCapture ? IntPtr.Zero : _ownerHwnd;
            IntPtr hInstance = GetModuleHandleW(null);
            IntPtr hwnd = CreateWindowExW(
                exStyle,
                WindowClassName,
                "502Clip Live Subtitles",
                WS_POPUP,
                0, 0, 1, 1,
                parent,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
                return false;

            if (_excludeFromCapture)
            {
                bool setOk = Win32ScreenCapture.TrySetExcludeFromCapture(hwnd, true);
                bool verified = setOk && GetWindowDisplayAffinity(hwnd, out uint aff) && aff == WDA_EXCLUDEFROMCAPTURE;
                _captureVerified = verified;
                if (!verified)
                {
                    AppLogger.LogError("RemoteSubtitleOverlayManager", new InvalidOperationException("WDA_EXCLUDEFROMCAPTURE verification failed."));
                    DestroyWindow(hwnd);
                    return false;
                }
            }

            _hwnd = hwnd;
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.LogError("RemoteSubtitleOverlayManager.EnsureWindowCreated", ex);
            return false;
        }
    }

    private (Rectangle Rect, double DpiScale) ResolveAnchorAndDpi()
    {
        if (!_excludeFromCapture && _anchorScreenRect.Width >= 120 && _anchorScreenRect.Height >= 80)
        {
            var pt = new POINT
            {
                X = _anchorScreenRect.Left + _anchorScreenRect.Width / 2,
                Y = _anchorScreenRect.Top + _anchorScreenRect.Height / 2
            };
            IntPtr hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            return (_anchorScreenRect, ReadMonitorDpiScale(hMon));
        }

        IntPtr mon = MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (mon != IntPtr.Zero && GetMonitorInfo(mon, ref mi))
        {
            var work = Rectangle.FromLTRB(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom);
            return (work, ReadMonitorDpiScale(mon));
        }

        return (new Rectangle(0, 0, 1280, 720), 1.0);
    }

    private static double ReadMonitorDpiScale(IntPtr hMon)
    {
        try
        {
            if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX >= 72)
                return Math.Max(0.85, Math.Min(3.0, dpiX / 96.0));
        }
        catch { }
        return 1.0;
    }

    private static Bitmap? RenderSubtitleBitmap(RemoteSubtitleTrackSnapshot snap, int containerWidthPx, double dpiScale)
    {
        float s = (float)dpiScale;
        int maxPillW = Math.Max(260, Math.Min((int)(containerWidthPx * 0.78), (int)Math.Round(760 * s)));
        float padX = 14f * s;
        float padY = 10f * s;
        float rowGap = 8f * s;
        float badgePadX = 8f * s;
        float badgeGap = 10f * s;
        float badgeFontPx = 11.5f * s;
        float textFontPx = 14f * s;

        string viewerBadge = AppLocalization.T("Str_Remote_SubRoleViewer");
        string hostBadge = AppLocalization.T("Str_Remote_SubRoleHost");

        using var measureBmp = new Bitmap(1, 1, PixelFormat.Format32bppPArgb);
        using var mg = Graphics.FromImage(measureBmp);
        mg.TextRenderingHint = TextRenderingHint.AntiAlias;

        using var badgeFont = new Font("Microsoft YaHei UI", badgeFontPx, FontStyle.Bold, GraphicsUnit.Pixel);
        using var textFont = new Font("Microsoft YaHei UI", textFontPx, FontStyle.Regular, GraphicsUnit.Pixel);
        using var singleFmt = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces
        };
        using var wrapFmt = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.LineLimit
        };

        // Measure actual single-line metrics using wrapFmt (the exact StringFormat used to draw wrapped text) so 1-line and 2-line rows never clip vertically.
        float singleLineH = Math.Max(textFontPx * 1.45f, (float)Math.Ceiling(mg.MeasureString("中Ag", textFont, new SizeF(400f, 200f), wrapFmt).Height));
        float minLineH = Math.Max(24f * s, singleLineH + 4f * s);
        float maxTwoLineH = (float)Math.Ceiling(singleLineH * 2.25f) + 8f * s;

        // Dynamically scale caption window width units to available pill width so text fits cleanly within 2 lines.
        int maxUnitsForTwoLines = Math.Max(24, Math.Min(48, (int)Math.Floor(((maxPillW - padX * 2f - 70f * s) / Math.Max(10f, textFontPx)) * 1.72f)));

        var rows = new List<(string Badge, Color BadgeBg, string Text, bool IsFinal, double Opacity, float BadgeW, float TextW, float RowH, bool IsSingleLine)>(2);
        if (snap.HasViewerLine)
        {
            string label = FormatLineText(snap.ViewerText, maxUnitsForTwoLines);
            float bw = (float)Math.Ceiling(mg.MeasureString(viewerBadge, badgeFont, 400, singleFmt).Width) + badgePadX * 2f;
            float maxTextW = Math.Max(100f, maxPillW - padX * 2f - bw - badgeGap);
            var measured = mg.MeasureString(label, textFont, new SizeF(maxTextW, maxTwoLineH), wrapFmt);
            float tw = Math.Min(maxTextW, (float)Math.Ceiling(measured.Width) + 6f * s);
            float rh = Math.Max(minLineH, Math.Min(maxTwoLineH, (float)Math.Ceiling(measured.Height) + 6f * s));
            bool isSingleLine = measured.Height <= singleLineH * 1.35f;
            rows.Add((viewerBadge, Color.FromArgb(0xFF, 0x6B, 0x00), label, snap.ViewerIsFinal, snap.ViewerOpacity, bw, tw, rh, isSingleLine));
        }
        if (snap.HasHostLine)
        {
            string label = FormatLineText(snap.HostText, maxUnitsForTwoLines);
            float bw = (float)Math.Ceiling(mg.MeasureString(hostBadge, badgeFont, 400, singleFmt).Width) + badgePadX * 2f;
            float maxTextW = Math.Max(100f, maxPillW - padX * 2f - bw - badgeGap);
            var measured = mg.MeasureString(label, textFont, new SizeF(maxTextW, maxTwoLineH), wrapFmt);
            float tw = Math.Min(maxTextW, (float)Math.Ceiling(measured.Width) + 6f * s);
            float rh = Math.Max(minLineH, Math.Min(maxTwoLineH, (float)Math.Ceiling(measured.Height) + 6f * s));
            bool isSingleLine = measured.Height <= singleLineH * 1.35f;
            rows.Add((hostBadge, Color.FromArgb(0x2E, 0xB8, 0x5C), label, snap.HostIsFinal, snap.HostOpacity, bw, tw, rh, isSingleLine));
        }

        if (rows.Count == 0)
            return null;

        float contentW = 0f;
        float contentH = 0f;
        double maxRowOpacity = 0.0;
        for (int i = 0; i < rows.Count; i++)
        {
            contentW = Math.Max(contentW, rows[i].BadgeW + badgeGap + rows[i].TextW);
            contentH += rows[i].RowH;
            if (i > 0) contentH += rowGap;
            maxRowOpacity = Math.Max(maxRowOpacity, rows[i].Opacity);
        }

        int bmpW = Math.Min(maxPillW, Math.Max(160, (int)Math.Ceiling(contentW + padX * 2f) + 2));
        int bmpH = Math.Max(42, (int)Math.Ceiling(contentH + padY * 2f) + 2);
        var bmp = new Bitmap(bmpW, bmpH, PixelFormat.Format32bppPArgb);

        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.Clear(Color.Transparent);

            float radius = Math.Min(13f * s, (bmpH - 2f) / 2f);
            int bgAlpha = (int)Math.Round(220 * maxRowOpacity);
            int borderAlpha = (int)Math.Round(76 * maxRowOpacity);

            using (var pillPath = CreateRoundedRect(1f, 1f, bmpW - 2f, bmpH - 2f, radius))
            using (var bgBrush = new SolidBrush(Color.FromArgb(bgAlpha, 0x14, 0x16, 0x1A)))
            using (var borderPen = new Pen(Color.FromArgb(borderAlpha, 0xFF, 0xFF, 0xFF), 1f))
            {
                g.FillPath(bgBrush, pillPath);
                g.DrawPath(borderPen, pillPath);
            }

            float curY = (bmpH - contentH) / 2f;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                int rowA = (int)Math.Round(255 * r.Opacity);
                float badgeH = Math.Max(20f * s, Math.Min(23f * s, singleLineH + 1f * s));
                float badgeY = curY + (r.RowH - badgeH) / 2f;
                float badgeX = 1f + padX;

                using (var badgePath = CreateRoundedRect(badgeX, badgeY, r.BadgeW, badgeH, badgeH / 2f))
                using (var badgeBg = new SolidBrush(Color.FromArgb((int)Math.Round(235 * r.Opacity), r.BadgeBg.R, r.BadgeBg.G, r.BadgeBg.B)))
                using (var badgeFg = new SolidBrush(Color.FromArgb(rowA, 0xFF, 0xFF, 0xFF)))
                {
                    g.FillPath(badgeBg, badgePath);
                    GdiOpticalText.DrawSingleLineCentered(
                        g,
                        r.Badge,
                        badgeFont,
                        badgeFg,
                        new RectangleF(badgeX, badgeY, r.BadgeW, badgeH),
                        StringAlignment.Center);
                }

                float textX = badgeX + r.BadgeW + badgeGap;
                float textW = Math.Max(60f, bmpW - textX - padX - 1f);
                Color textColor = r.IsFinal
                    ? Color.FromArgb(rowA, 0xF8, 0xFA, 0xFC)
                    : Color.FromArgb((int)Math.Round(225 * r.Opacity), 0xCB, 0xD2, 0xDC);
                using (var textBrush = new SolidBrush(textColor))
                {
                    var textRect = new RectangleF(textX, curY, textW, r.RowH);
                    if (r.IsSingleLine)
                    {
                        GdiOpticalText.DrawSingleLineCentered(
                            g,
                            r.Text,
                            textFont,
                            textBrush,
                            textRect,
                            StringAlignment.Near,
                            StringTrimming.EllipsisCharacter,
                            opticalSample: GdiOpticalText.CanonicalOpticalSample);
                    }
                    else
                    {
                        g.DrawString(r.Text, textFont, textBrush, new RectangleF(textRect.X, textRect.Y + 0.5f, textRect.Width, textRect.Height), wrapFmt);
                    }
                }

                curY += r.RowH + rowGap;
            }
        }

        return bmp;
    }

    private static string FormatLineText(string text, int maxUnits)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        return AgyClip.Native.RemoteDesktop.TinyAsrTranscriptAssembler.TrimStreamingCaption(text, maxUnits);
    }

    private static bool ApplyBitmapLayered(IntPtr hwnd, Bitmap bmp, int screenX, int screenY)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return false;
        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return false;
            hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
            oldObj = SelectObject(memDc, hBitmap);

            var dstPt = new POINT { X = screenX, Y = screenY };
            var size = new SIZE { CX = bmp.Width, CY = bmp.Height };
            var srcPt = new POINT { X = 0, Y = 0 };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA
            };
            return UpdateLayeredWindow(hwnd, screenDc, ref dstPt, ref size, memDc, ref srcPt, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero)
                SelectObject(memDc, oldObj);
            if (hBitmap != IntPtr.Zero)
                DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero)
                DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        float d = Math.Max(1f, r * 2f);
        path.AddArc(x, y, d, d, 180f, 90f);
        path.AddArc(x + w - d, y, d, d, 270f, 90f);
        path.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
        path.AddArc(x, y + h - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }

    private static void EnsureClassRegistered()
    {
        lock (ClassLock)
        {
            if (_classRegistered) return;
            var wc = new WNDCLASSEXW
            {
                cbSize = Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = SharedWndProc,
                hInstance = GetModuleHandleW(null),
                lpszClassName = WindowClassName
            };
            if (RegisterClassExW(ref wc) == 0)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != ErrorClassAlreadyExists)
                    throw new InvalidOperationException($"RegisterClassExW failed: {err}");
            }
            _classRegistered = true;
        }
    }

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_NCHITTEST)
            return new IntPtr(HTTRANSPARENT);
        if (msg == WM_MOUSEACTIVATE)
            return new IntPtr(MA_NOACTIVATE);
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _fadeTimer.Stop();
        if (_hwnd != IntPtr.Zero)
        {
            try { DestroyWindow(_hwnd); } catch { }
            _hwnd = IntPtr.Zero;
            _isVisible = false;
        }
    }
}
