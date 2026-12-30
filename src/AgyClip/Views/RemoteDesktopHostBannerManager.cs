using System.Collections.Concurrent;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services;
using DrawingBitmap = System.Drawing.Bitmap;
using DrawingColor = System.Drawing.Color;
using DrawingFont = System.Drawing.Font;
using DrawingFontStyle = System.Drawing.FontStyle;
using DrawingGraphics = System.Drawing.Graphics;
using DrawingGraphicsPath = System.Drawing.Drawing2D.GraphicsPath;
using DrawingPen = System.Drawing.Pen;
using DrawingPixelFormat = System.Drawing.Imaging.PixelFormat;
using DrawingPixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode;
using DrawingSmoothingMode = System.Drawing.Drawing2D.SmoothingMode;
using DrawingSolidBrush = System.Drawing.SolidBrush;
using DrawingStringAlignment = System.Drawing.StringAlignment;
using DrawingStringFormat = System.Drawing.StringFormat;
using DrawingStringFormatFlags = System.Drawing.StringFormatFlags;
using DrawingStringTrimming = System.Drawing.StringTrimming;
using DrawingTextRenderingHint = System.Drawing.Text.TextRenderingHint;

namespace AgyClip.Views;

/// <summary>
/// Pure Win32 multi-monitor Host top-center status pill shown during non-blackout Remote Desktop sessions.
/// Uses CreateWindowExW WS_POPUP with WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE |
/// WS_EX_LAYERED | WS_EX_TRANSPARENT (0x080800A8) and kernel-verifies WDA_EXCLUDEFROMCAPTURE before
/// raising alpha from 0 to 242 so it is visible on the controlled PC, completely invisible to the
/// remote viewer on both Win10 (2004+) and Win11, and 100% click-through at the top edge.
/// </summary>
public sealed class RemoteDesktopHostBannerManager : IDisposable
{
    private const string BannerClassName = "AgyClipHostStatusBanner";
    private const int ErrorClassAlreadyExists = 1410;

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int BannerExStyle = WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TRANSPARENT;

    private const uint LWA_ALPHA = 0x00000002;
    private const byte VisibleAlpha = 242;
    private const int SW_SHOWNOACTIVATE = 8;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_ASYNCWINDOWPOS = 0x4000;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    private const int WM_PAINT = 0x000F;
    private const int WM_ERASEBKGND = 0x0014;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_NCHITTEST = 0x0084;
    private const int HTTRANSPARENT = -1;
    private const int MA_NOACTIVATE = 3;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public int fErase;
        public RECT rcPaint;
        public int fRestore;
        public int fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] rgbReserved;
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
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, [MarshalAs(UnmanagedType.Bool)] bool bRedraw);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, [MarshalAs(UnmanagedType.Bool)] bool bErase);

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr hWnd, out PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int cx, int cy);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    private sealed class BannerSurfaceState
    {
        public RemoteDisplayInfo Display { get; set; } = new();
        public float Scale { get; set; } = 1.0f;
        public string PrimaryText { get; set; } = string.Empty;
        public string SecondaryText { get; set; } = string.Empty;
        public bool IsElevatedWarning { get; set; }
        public DrawingColor SurfaceColor { get; set; }
        public DrawingColor AccentColor { get; set; }
        public DrawingColor PrimaryTextColor { get; set; }
        public DrawingColor MutedTextColor { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    private sealed record BannerPalette(
        DrawingColor Surface,
        DrawingColor Accent,
        DrawingColor PrimaryText,
        DrawingColor MutedText);

    private static readonly object ClassLock = new();
    // Pinned static delegate prevents GC collection of native callback
    private static readonly WndProcDelegate BannerWndProcDelegate = BannerWndProc;
    private static readonly ConcurrentDictionary<IntPtr, BannerSurfaceState> Surfaces = new();
    private static bool _classRegistered;

    private readonly Dispatcher _dispatcher;
    private readonly List<IntPtr> _bannerHwnds = new();
    private readonly DispatcherTimer _topmostTimer;
    private RemoteHostSessionInfo? _currentInfo;
    private Func<bool>? _activeOsCheck;
    private Func<IntPtr, bool>? _activeExclusionApplier;
    private bool _eventsHooked;
    private bool _disposed;

    public bool IsVisible { get; private set; }
    public bool IsSuppressedByPrivacyScreen { get; private set; }
    public IReadOnlyList<IntPtr> ActiveBannerHandles => _bannerHwnds;

    public static bool ShouldDisplayBanner(bool isCaptureExcluded, bool isPrivacyBlackoutActive) =>
        isCaptureExcluded && !isPrivacyBlackoutActive;

    public RemoteDesktopHostBannerManager(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _topmostTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(1000)
        };
        _topmostTimer.Tick += (_, _) => RaiseBannersTopmost();
    }

    public bool Show(
        RemoteHostSessionInfo info,
        Func<bool>? osSupportCheck = null,
        Func<IntPtr, bool>? exclusionApplier = null)
    {
        if (_disposed || info is null)
            return false;

        _currentInfo = info;
        _activeOsCheck = osSupportCheck;
        _activeExclusionApplier = exclusionApplier;

        if (IsSuppressedByPrivacyScreen)
        {
            Hide();
            return false;
        }

        var checkOs = osSupportCheck ?? Win32ScreenCapture.IsCaptureExclusionOsSupported;
        var applyExclude = exclusionApplier ?? (hwnd => Win32ScreenCapture.TrySetExcludeFromCapture(hwnd, true));

        if (!checkOs())
        {
            Hide();
            AppLogger.LogError(
                "RemoteDesktopHostBannerManager.OsCheck",
                new PlatformNotSupportedException($"WDA_EXCLUDEFROMCAPTURE unsupported on OS Build {Win32ScreenCapture.GetOsBuildNumber()}."));
            return false;
        }

        Hide();

        var created = CreateAndVerifyBanners(info, applyExclude);
        if (created is null || created.Count == 0)
            return false;

        _bannerHwnds.AddRange(created);
        RevealVerifiedBanners(_bannerHwnds);
        _topmostTimer.Start();
        HookEvents();
        IsVisible = true;
        return true;
    }

    public void UpdateSessionInfo(RemoteHostSessionInfo info)
    {
        if (_disposed || info is null)
            return;

        _currentInfo = info;
        if (!IsVisible || IsSuppressedByPrivacyScreen)
            return;

        ApplyCurrentVisualsToExistingHwnds();
    }

    public void SetSuppressedByPrivacyScreen(bool suppressed)
    {
        if (_disposed)
            return;

        IsSuppressedByPrivacyScreen = suppressed;
        if (suppressed)
        {
            Hide();
            return;
        }

        if (_currentInfo is not null && !IsVisible)
            Show(_currentInfo, _activeOsCheck, _activeExclusionApplier);
    }

    public void RefreshVisuals()
    {
        if (_disposed || !IsVisible || IsSuppressedByPrivacyScreen || _currentInfo is null)
            return;

        ApplyCurrentVisualsToExistingHwnds();
    }

    public void Hide()
    {
        _topmostTimer.Stop();
        UnhookEvents();
        DestroyHandleList(_bannerHwnds);
        _bannerHwnds.Clear();
        IsVisible = false;
    }

    private static IntPtr EnsureClassRegistered()
    {
        lock (ClassLock)
        {
            IntPtr hInstance = GetModuleHandleW(null);
            if (_classRegistered)
                return hInstance;

            var wc = new WNDCLASSEXW
            {
                cbSize = Marshal.SizeOf<WNDCLASSEXW>(),
                style = 0,
                lpfnWndProc = BannerWndProcDelegate,
                hInstance = hInstance,
                hCursor = IntPtr.Zero,
                hbrBackground = IntPtr.Zero,
                lpszClassName = BannerClassName
            };

            ushort atom = RegisterClassExW(ref wc);
            if (atom != 0 || Marshal.GetLastWin32Error() == ErrorClassAlreadyExists)
                _classRegistered = true;

            return hInstance;
        }
    }

    private static List<IntPtr>? CreateAndVerifyBanners(RemoteHostSessionInfo info, Func<IntPtr, bool> applyExclude)
    {
        var displays = RemoteDisplayEnumerator.EnumerateDisplays();
        if (displays.Count == 0)
            return null;

        IntPtr hInstance = EnsureClassRegistered();
        var palette = ResolvePalette();
        var (primaryText, secondaryText, isElevated) = BuildBannerText(info);
        var created = new List<IntPtr>(displays.Count);

        try
        {
            foreach (var d in displays)
            {
                float scale = GetMonitorScale(d);
                var (w, h) = MeasureBannerBounds(d, scale, primaryText, secondaryText);
                int x = d.Left + (d.Width - w) / 2;
                int y = d.Top;

                IntPtr hwnd = CreateWindowExW(
                    BannerExStyle,
                    BannerClassName,
                    string.Empty,
                    WS_POPUP,
                    x,
                    y,
                    w,
                    h,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    hInstance,
                    IntPtr.Zero);

                if (hwnd == IntPtr.Zero)
                    throw new InvalidOperationException($"CreateWindowExW failed (LastErr={Marshal.GetLastWin32Error()}, Display={d.DeviceName}).");

                ApplyRoundedBottomRegion(hwnd, w, h, scale);

                Surfaces[hwnd] = new BannerSurfaceState
                {
                    Display = d,
                    Scale = scale,
                    PrimaryText = primaryText,
                    SecondaryText = secondaryText,
                    IsElevatedWarning = isElevated,
                    SurfaceColor = palette.Surface,
                    AccentColor = palette.Accent,
                    PrimaryTextColor = palette.PrimaryText,
                    MutedTextColor = palette.MutedText,
                    Width = w,
                    Height = h
                };

                SetLayeredWindowAttributes(hwnd, 0, 0, LWA_ALPHA);
                ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                SetWindowPos(hwnd, HWND_TOPMOST, x, y, w, h, SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_ASYNCWINDOWPOS);

                if (!applyExclude(hwnd))
                {
                    int lastErr = Marshal.GetLastWin32Error();
                    AppLogger.LogError(
                        "RemoteDesktopHostBannerManager.ExcludeVerify",
                        new InvalidOperationException($"TrySetExcludeFromCapture failed (Build={Win32ScreenCapture.GetOsBuildNumber()}, LastErr={lastErr}, Display={d.DeviceName})."));
                    DestroyHandleList(created);
                    Surfaces.TryRemove(hwnd, out _);
                    DestroyWindow(hwnd);
                    return null;
                }

                created.Add(hwnd);
            }

            return created;
        }
        catch (Exception ex)
        {
            AppLogger.LogError("RemoteDesktopHostBannerManager.CreateBanners", ex);
            DestroyHandleList(created);
            return null;
        }
    }

    private void ApplyCurrentVisualsToExistingHwnds()
    {
        if (_currentInfo is null || _bannerHwnds.Count == 0)
            return;

        var palette = ResolvePalette();
        var (primaryText, secondaryText, isElevated) = BuildBannerText(_currentInfo);

        for (int i = 0; i < _bannerHwnds.Count; i++)
        {
            IntPtr hwnd = _bannerHwnds[i];
            if (hwnd == IntPtr.Zero || !Surfaces.TryGetValue(hwnd, out var state))
                continue;

            var (w, h) = MeasureBannerBounds(state.Display, state.Scale, primaryText, secondaryText);
            bool sizeChanged = w != state.Width || h != state.Height;

            state.PrimaryText = primaryText;
            state.SecondaryText = secondaryText;
            state.IsElevatedWarning = isElevated;
            state.SurfaceColor = palette.Surface;
            state.AccentColor = palette.Accent;
            state.PrimaryTextColor = palette.PrimaryText;
            state.MutedTextColor = palette.MutedText;
            state.Width = w;
            state.Height = h;

            if (sizeChanged)
            {
                int x = state.Display.Left + (state.Display.Width - w) / 2;
                int y = state.Display.Top;
                ApplyRoundedBottomRegion(hwnd, w, h, state.Scale);
                SetWindowPos(hwnd, HWND_TOPMOST, x, y, w, h, SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
            }

            InvalidateRect(hwnd, IntPtr.Zero, true);
        }
    }

    private static void RevealVerifiedBanners(List<IntPtr> hwnds)
    {
        Win32ScreenCapture.FlushDwmFrame();
        for (int i = 0; i < hwnds.Count; i++)
        {
            IntPtr hwnd = hwnds[i];
            if (hwnd != IntPtr.Zero)
            {
                SetLayeredWindowAttributes(hwnd, 0, VisibleAlpha, LWA_ALPHA);
                InvalidateRect(hwnd, IntPtr.Zero, true);
            }
        }
    }

    private void RaiseBannersTopmost()
    {
        if (!IsVisible)
            return;

        for (int i = 0; i < _bannerHwnds.Count; i++)
        {
            IntPtr hwnd = _bannerHwnds[i];
            if (hwnd != IntPtr.Zero)
                SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
        }
    }

    private static void ApplyRoundedBottomRegion(IntPtr hwnd, int w, int h, float scale)
    {
        int r = Math.Max(4, (int)Math.Round(11 * scale));
        IntPtr hrgn = CreateRoundRectRgn(0, -r, w + 1, h + 1, r * 2, r * 2);
        if (hrgn == IntPtr.Zero)
            return;

        // Windows owns hrgn after a successful SetWindowRgn call; only delete on failure.
        if (SetWindowRgn(hwnd, hrgn, false) == 0)
            DeleteObject(hrgn);
    }

    private static float GetMonitorScale(RemoteDisplayInfo display)
    {
        try
        {
            var pt = new POINT { X = display.Left + display.Width / 2, Y = display.Top + display.Height / 2 };
            IntPtr hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX >= 72)
                return Math.Max(1.0f, Math.Min(3.0f, dpiX / 96.0f));
        }
        catch { }
        return 1.0f;
    }

    private static (string Primary, string Secondary, bool IsElevated) BuildBannerText(RemoteHostSessionInfo info)
    {
        string primary = info.Permission == RemoteAccessPermission.Control
            ? AppLocalization.F("Str_Remote_HostControllingFmt", info.ViewerName)
            : AppLocalization.F("Str_Remote_HostViewingFmt", info.ViewerName);

        bool showElev = info.IsForegroundElevated && !info.IsHostProcessElevated;
        string secondary = AppLocalization.T(showElev ? "Str_Remote_ElevatedBannerHost" : "Str_Remote_HostBannerTrayHint");
        return (primary, secondary, showElev);
    }

    private static (int Width, int Height) MeasureBannerBounds(
        RemoteDisplayInfo display,
        float scale,
        string primaryText,
        string secondaryText)
    {
        int h = Math.Max(24, (int)Math.Round(30 * scale));
        int minW = (int)Math.Round(180 * scale);
        int maxW = Math.Max(minW, display.Width - (int)Math.Round(32 * scale));

        float padLeft = 14f * scale;
        float dotSize = 7f * scale;
        float dotGap = 7f * scale;
        float sepPad = 12f * scale;
        float padRight = 14f * scale;

        try
        {
            using var scratch = new DrawingBitmap(1, 1, DrawingPixelFormat.Format32bppPArgb);
            using var g = DrawingGraphics.FromImage(scratch);
            using var primaryFont = new DrawingFont("Microsoft YaHei UI", 12.5f * scale, DrawingFontStyle.Bold, GraphicsUnit.Pixel);
            using var secondaryFont = new DrawingFont("Microsoft YaHei UI", 11.5f * scale, DrawingFontStyle.Regular, GraphicsUnit.Pixel);
            using var fmt = new DrawingStringFormat(DrawingStringFormat.GenericTypographic)
            {
                FormatFlags = DrawingStringFormatFlags.NoWrap | DrawingStringFormatFlags.MeasureTrailingSpaces
            };

            float primaryW = g.MeasureString(primaryText, primaryFont, int.MaxValue, fmt).Width;
            float sepW = g.MeasureString("·", secondaryFont, int.MaxValue, fmt).Width;
            float secondaryW = g.MeasureString(secondaryText, secondaryFont, int.MaxValue, fmt).Width;
            int contentW = (int)Math.Ceiling(padLeft + dotSize + dotGap + primaryW + sepPad + sepW + secondaryW + padRight);
            int w = Math.Max(minW, Math.Min(maxW, contentW));
            return (w, h);
        }
        catch
        {
            return (Math.Min(maxW, (int)Math.Round(280 * scale)), h);
        }
    }

    private static BannerPalette ResolvePalette()
    {
        var surface = TryResolveBrushColor("ShellSurfaceBrush", DrawingColor.FromArgb(255, 0x1C, 0x1F, 0x24));
        var accent = TryResolveBrushColor("BrandOrangeBrush", DrawingColor.FromArgb(255, 0xF9, 0x73, 0x16));
        var textPrimary = TryResolveBrushColor("TextPrimaryBrush", DrawingColor.FromArgb(255, 0xF3, 0xF4, 0xF6));
        var textMuted = TryResolveBrushColor("TextMutedBrush", DrawingColor.FromArgb(255, 0x9C, 0xA3, 0xAF));

        // Ensure opaque surface fill inside the layered window so alpha stays uniform at VisibleAlpha.
        surface = DrawingColor.FromArgb(255, surface.R, surface.G, surface.B);
        return new BannerPalette(surface, accent, textPrimary, textMuted);
    }

    private static DrawingColor TryResolveBrushColor(string resourceKey, DrawingColor fallback)
    {
        try
        {
            if (System.Windows.Application.Current?.TryFindResource(resourceKey) is SolidColorBrush brush)
            {
                var c = brush.Color;
                return DrawingColor.FromArgb(c.A == 0 ? (byte)255 : c.A, c.R, c.G, c.B);
            }
        }
        catch { }
        return fallback;
    }

    private static IntPtr BannerWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_NCHITTEST:
                return new IntPtr(HTTRANSPARENT);

            case WM_MOUSEACTIVATE:
                return new IntPtr(MA_NOACTIVATE);

            case WM_ERASEBKGND:
                return new IntPtr(1);

            case WM_PAINT:
            {
                IntPtr hdc = BeginPaint(hwnd, out var ps);
                if (hdc != IntPtr.Zero)
                {
                    try
                    {
                        GetClientRect(hwnd, out var rc);
                        int w = rc.Right - rc.Left;
                        int h = rc.Bottom - rc.Top;
                        if (w > 0 && h > 0 && Surfaces.TryGetValue(hwnd, out var state))
                        {
                            using var bmp = new DrawingBitmap(w, h, DrawingPixelFormat.Format32bppPArgb);
                            using (var g = DrawingGraphics.FromImage(bmp))
                            {
                                PaintBannerSurface(g, w, h, state);
                            }
                            using var target = DrawingGraphics.FromHdc(hdc);
                            target.DrawImageUnscaled(bmp, 0, 0);
                        }
                    }
                    catch { }
                }
                EndPaint(hwnd, ref ps);
                return IntPtr.Zero;
            }
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void PaintBannerSurface(DrawingGraphics g, int w, int h, BannerSurfaceState state)
    {
        float scale = state.Scale;
        g.SmoothingMode = DrawingSmoothingMode.AntiAlias;
        g.PixelOffsetMode = DrawingPixelOffsetMode.HighQuality;
        g.TextRenderingHint = DrawingTextRenderingHint.ClearTypeGridFit;
        g.Clear(state.SurfaceColor);

        // Clean pure-2D rounded-bottom outline flush with the top edge (zero DropShadowEffect).
        float stroke = Math.Max(1.0f, 1.5f * scale);
        float half = stroke / 2f;
        float r = Math.Max(4f, 11f * scale);
        float maxR = Math.Min((w - stroke) / 2f, h - stroke);
        if (r > maxR) r = Math.Max(1f, maxR);
        float d = r * 2f;

        var borderColor = DrawingColor.FromArgb(190, state.AccentColor.R, state.AccentColor.G, state.AccentColor.B);
        using (var pen = new DrawingPen(borderColor, stroke))
        using (var path = new DrawingGraphicsPath())
        {
            path.AddLine(half, 0f, half, h - half - r);
            path.AddArc(half, h - half - d, d, d, 180f, -90f);
            path.AddLine(half + r, h - half, w - half - r, h - half);
            path.AddArc(w - half - d, h - half - d, d, d, 90f, -90f);
            path.AddLine(w - half, h - half - r, w - half, 0f);
            g.DrawPath(pen, path);
        }

        float padLeft = 14f * scale;
        float padRight = 14f * scale;
        float dotSize = 7f * scale;
        float dotGap = 7f * scale;
        float dotX = padLeft;
        float dotY = (h - dotSize) / 2f;

        using (var dotBrush = new DrawingSolidBrush(state.AccentColor))
        {
            g.FillEllipse(dotBrush, dotX, dotY, dotSize, dotSize);
        }

        float textX = dotX + dotSize + dotGap;
        float availW = Math.Max(20f, w - textX - padRight);

        using var primaryFont = new DrawingFont("Microsoft YaHei UI", 12.5f * scale, DrawingFontStyle.Bold, GraphicsUnit.Pixel);
        using var secondaryFont = new DrawingFont("Microsoft YaHei UI", 11.5f * scale, DrawingFontStyle.Regular, GraphicsUnit.Pixel);
        using var primaryBrush = new DrawingSolidBrush(state.PrimaryTextColor);
        using var secondaryBrush = new DrawingSolidBrush(state.IsElevatedWarning ? state.AccentColor : state.MutedTextColor);
        using var sepBrush = new DrawingSolidBrush(state.MutedTextColor);
        using var measureFmt = new DrawingStringFormat(DrawingStringFormat.GenericTypographic)
        {
            FormatFlags = DrawingStringFormatFlags.NoWrap | DrawingStringFormatFlags.MeasureTrailingSpaces
        };
        using var drawFmt = new DrawingStringFormat(DrawingStringFormat.GenericTypographic)
        {
            Alignment = DrawingStringAlignment.Near,
            LineAlignment = DrawingStringAlignment.Center,
            Trimming = DrawingStringTrimming.EllipsisCharacter,
            FormatFlags = DrawingStringFormatFlags.NoWrap
        };

        float primaryNaturalW = g.MeasureString(state.PrimaryText, primaryFont, int.MaxValue, measureFmt).Width;
        float sepGap = 6f * scale;
        float sepW = g.MeasureString("·", secondaryFont, int.MaxValue, measureFmt).Width;
        float secondaryNaturalW = g.MeasureString(state.SecondaryText, secondaryFont, int.MaxValue, measureFmt).Width;

        float totalW = primaryNaturalW + sepGap + sepW + sepGap + secondaryNaturalW;
        if (totalW <= availW)
        {
            float startX = textX + (availW - totalW) / 2f;
            var primaryRect = new RectangleF(startX, 0f, primaryNaturalW + 2f, h);
            g.DrawString(state.PrimaryText, primaryFont, primaryBrush, primaryRect, drawFmt);

            float sepX = startX + primaryNaturalW + sepGap;
            var sepRect = new RectangleF(sepX, 0f, sepW + 2f, h);
            g.DrawString("·", secondaryFont, sepBrush, sepRect, drawFmt);

            float secX = sepX + sepW + sepGap;
            var secRect = new RectangleF(secX, 0f, Math.Max(10f, w - padRight - secX), h);
            g.DrawString(state.SecondaryText, secondaryFont, secondaryBrush, secRect, drawFmt);
        }
        else
        {
            var fullText = $"{state.PrimaryText} · {state.SecondaryText}";
            var fullRect = new RectangleF(textX, 0f, availW, h);
            g.DrawString(fullText, primaryFont, primaryBrush, fullRect, drawFmt);
        }
    }

    private void HookEvents()
    {
        if (_eventsHooked)
            return;

        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        AppLocalization.LanguageChanged += OnLanguageChanged;
        _eventsHooked = true;
    }

    private void UnhookEvents()
    {
        if (!_eventsHooked)
            return;

        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        AppLocalization.LanguageChanged -= OnLanguageChanged;
        _eventsHooked = false;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !IsVisible || IsSuppressedByPrivacyScreen || _currentInfo is null)
                return;

            var info = _currentInfo;
            Hide();
            Show(info, _activeOsCheck, _activeExclusionApplier);
        });
    }

    private void OnLanguageChanged(object? sender, string e)
    {
        _dispatcher.BeginInvoke(RefreshVisuals);
    }

    private static void DestroyHandleList(List<IntPtr> list)
    {
        for (int i = 0; i < list.Count; i++)
        {
            IntPtr hwnd = list[i];
            if (hwnd != IntPtr.Zero)
            {
                Surfaces.TryRemove(hwnd, out _);
                try { DestroyWindow(hwnd); } catch { }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Hide();
        _currentInfo = null;
    }
}
