using System.Collections.Concurrent;
using System.Drawing;
using System.Runtime.InteropServices;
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

public sealed class RemoteHostBannerCallbacks
{
    public Action? OnToggleVoice { get; set; }
    public Action? OnSendTypedSubtitle { get; set; }
    public Action? OnToggleShareScope { get; set; }
    public Action? OnRepickShareScope { get; set; }
    public Action? OnDisconnect { get; set; }
}

public enum RemoteHostCapsuleButton : byte
{
    None = 0,
    Voice = 1,
    Text = 2,
    Scope = 3,
    Disconnect = 4
}

/// <summary>
/// Pure Win32 multi-monitor Host bottom-right interactive status &amp; quick-control capsule shown during
/// non-blackout Remote Desktop sessions.
/// - Anchored at bottom-right above the taskbar so top tabs/titlebars and bottom-center live subtitles stay clear.
/// - Uses per-pixel-alpha UpdateLayeredWindow (zero DropShadowEffect shader) with orange wireframe aesthetic.
/// - Kernel-verifies WDA_EXCLUDEFROMCAPTURE before raising alpha above 0 so the remote viewer never sees it.
/// - Ignores remotely injected mouse events (tagged with Win32RemoteInputInjector.RemoteInjectedInputTag) so the
///   remote controller can never accidentally click Host buttons or drag the capsule.
/// - Supports direct local clicks on Voice (right-click for typed subtitle), Scope Lock (right-click to re-pick),
///   Disconnect, and dragging the status strip to reposition within the monitor work area.
/// </summary>
public sealed class RemoteDesktopHostBannerManager : IDisposable
{
    private const string BannerClassName = "AgyClipHostControlCapsule";
    private const int ErrorClassAlreadyExists = 1410;

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    public const int BannerExStyle = WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED;
    private const int RemotePassThroughHoldMs = 350;

    private const uint ULW_ALPHA = 0x00000002;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 8;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_ASYNCWINDOWPOS = 0x4000;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const uint TME_LEAVE = 0x00000002;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    private const int WM_ERASEBKGND = 0x0014;
    private const int WM_SETCURSOR = 0x0020;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CAPTURECHANGED = 0x0215;
    private const int WM_MOUSELEAVE = 0x02A3;
    private const int MA_NOACTIVATE = 3;
    private const int HTCLIENT = 1;
    private const int IDC_ARROW = 32512;
    private const int IDC_HAND = 32649;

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

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT
    {
        public int cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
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
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern IntPtr GetMessageExtraInfo();

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    private sealed class CapsuleSurfaceState
    {
        public RemoteDesktopHostBannerManager Owner { get; set; } = null!;
        public RemoteDisplayInfo Display { get; set; } = new();
        public Rectangle WorkArea { get; set; }
        public float Scale { get; set; } = 1.0f;
        public string PrimaryText { get; set; } = string.Empty;
        public string SecondaryText { get; set; } = string.Empty;
        public bool IsVoiceActive { get; set; }
        public bool IsVoiceDownloading { get; set; }
        public bool IsScopeLocked { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public bool HasCustomPosition { get; set; }
        public object PassThroughLock { get; } = new();
        public bool IsRemotePassThrough;
        public long RemotePassThroughUntilTick;
        public RectangleF VoiceRect { get; set; }
        public RectangleF TextRect { get; set; }
        public RectangleF ScopeRect { get; set; }
        public RectangleF DisconnectRect { get; set; }
        public RemoteHostCapsuleButton HoverButton { get; set; }
        public RemoteHostCapsuleButton PressedButton { get; set; }
        public bool IsTrackingMouse { get; set; }
        public bool IsDragging { get; set; }
        public bool DragMoved { get; set; }
        public POINT DragStartCursor { get; set; }
        public int DragStartX { get; set; }
        public int DragStartY { get; set; }
    }

    private sealed record CapsuleLayout(
        int Width,
        int Height,
        float StatusTextX,
        float StatusTextMaxW,
        float DividerX,
        RectangleF VoiceRect,
        RectangleF TextRect,
        RectangleF ScopeRect,
        RectangleF DisconnectRect,
        string VoiceLabel,
        string TextLabel,
        string ScopeLabel,
        string DisconnectLabel);

    private static readonly object ClassLock = new();
    // Pinned static delegate prevents GC collection of native callback
    private static readonly WndProcDelegate BannerWndProcDelegate = BannerWndProc;
    private static readonly ConcurrentDictionary<IntPtr, CapsuleSurfaceState> Surfaces = new();
    private static bool _classRegistered;

    private readonly Dispatcher _dispatcher;
    private readonly List<IntPtr> _bannerHwnds = new();
    private readonly DispatcherTimer _topmostTimer;
    private readonly DispatcherTimer _passThroughRestoreTimer;
    private RemoteHostSessionInfo? _currentInfo;
    private RemoteHostBannerCallbacks? _callbacks;
    private Func<bool>? _activeOsCheck;
    private Func<IntPtr, bool>? _activeExclusionApplier;
    private bool _isVoiceActive;
    private bool _isVoiceDownloading;
    private bool _isTemporarilyHidden;
    private bool _eventsHooked;
    private bool _disposed;

    public bool IsVisible { get; private set; }
    public bool IsSuppressedByPrivacyScreen { get; private set; }
    public IReadOnlyList<IntPtr> ActiveBannerHandles => _bannerHwnds;

    public static bool ShouldDisplayBanner(bool isCaptureExcluded, bool isPrivacyBlackoutActive) =>
        isCaptureExcluded && !isPrivacyBlackoutActive;

    public static bool IsRemoteInjectedExtraInfo(IntPtr extraInfo) =>
        extraInfo == Win32RemoteInputInjector.RemoteInjectedInputTag;

    public static (int X, int Y) ComputeDefaultBottomRightPosition(Rectangle workArea, int width, int height, float scale)
    {
        int marginRight = Math.Max(8, (int)Math.Round(14 * scale));
        int marginBottom = Math.Max(8, (int)Math.Round(12 * scale));
        int x = Math.Max(workArea.Left + 4, workArea.Right - marginRight - width);
        int y = Math.Max(workArea.Top + 4, workArea.Bottom - marginBottom - height);
        return (x, y);
    }

    public static RemoteHostCapsuleButton HitTestCapsuleButton(
        float x,
        float y,
        RectangleF voiceRect,
        RectangleF textRect,
        RectangleF scopeRect,
        RectangleF disconnectRect)
    {
        if (voiceRect.Contains(x, y)) return RemoteHostCapsuleButton.Voice;
        if (textRect.Contains(x, y)) return RemoteHostCapsuleButton.Text;
        if (scopeRect.Contains(x, y)) return RemoteHostCapsuleButton.Scope;
        if (disconnectRect.Contains(x, y)) return RemoteHostCapsuleButton.Disconnect;
        return RemoteHostCapsuleButton.None;
    }

    public RemoteDesktopHostBannerManager(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _topmostTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(1000)
        };
        _topmostTimer.Tick += (_, _) => RaiseBannersTopmost();
        _passThroughRestoreTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _passThroughRestoreTimer.Tick += (_, _) => RestoreExpiredRemotePassThrough();
    }

    /// <summary>
    /// Called synchronously on the Host input thread BEFORE injecting a remote mouse move/click/wheel.
    /// If the remote pointer targets an area covered by this capture-excluded (invisible to remote) capsule,
    /// temporarily enables WS_EX_TRANSPARENT so the remote click/scroll/drag passes straight through to the
    /// real app underneath instead of being swallowed or triggering Host buttons.
    /// </summary>
    public void NotifyRemotePointerAt(int screenX, int screenY)
    {
        if (_disposed || !IsVisible)
            return;

        long now = Net48Compat.TickCount64;
        foreach (var kv in Surfaces)
        {
            var state = kv.Value;
            if (!ReferenceEquals(state.Owner, this))
                continue;

            int left = state.X - 6;
            int top = state.Y - 6;
            int right = state.X + state.Width + 6;
            int bottom = state.Y + state.Height + 6;
            bool inside = screenX >= left && screenX <= right && screenY >= top && screenY <= bottom;
            if (!inside)
                continue;

            lock (state.PassThroughLock)
            {
                state.RemotePassThroughUntilTick = now + RemotePassThroughHoldMs;
                if (!state.IsRemotePassThrough)
                {
                    state.IsRemotePassThrough = true;
                    Win32WindowStyles.SetWindowLongPtr(kv.Key, Win32WindowStyles.GWL_EXSTYLE, new IntPtr(BannerExStyle | WS_EX_TRANSPARENT));
                }
            }
        }
    }

    private void RestoreExpiredRemotePassThrough()
    {
        if (_disposed || !IsVisible)
            return;

        long now = Net48Compat.TickCount64;
        for (int i = 0; i < _bannerHwnds.Count; i++)
        {
            IntPtr hwnd = _bannerHwnds[i];
            if (hwnd == IntPtr.Zero || !Surfaces.TryGetValue(hwnd, out var state))
                continue;

            lock (state.PassThroughLock)
            {
                if (state.IsRemotePassThrough && now >= state.RemotePassThroughUntilTick)
                {
                    state.IsRemotePassThrough = false;
                    Win32WindowStyles.SetWindowLongPtr(hwnd, Win32WindowStyles.GWL_EXSTYLE, new IntPtr(BannerExStyle));
                }
            }
        }
    }

    public bool Show(
        RemoteHostSessionInfo info,
        Func<bool>? osSupportCheck = null,
        Func<IntPtr, bool>? exclusionApplier = null,
        RemoteHostBannerCallbacks? callbacks = null)
    {
        if (_disposed || info is null)
            return false;

        _currentInfo = info;
        if (callbacks is not null)
            _callbacks = callbacks;
        _activeOsCheck = osSupportCheck;
        _activeExclusionApplier = exclusionApplier;

        if (IsSuppressedByPrivacyScreen || _isTemporarilyHidden)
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
        _passThroughRestoreTimer.Start();
        HookEvents();
        IsVisible = true;
        return true;
    }

    public void UpdateSessionInfo(RemoteHostSessionInfo info)
    {
        if (_disposed || info is null)
            return;

        _currentInfo = info;
        if (!IsVisible || IsSuppressedByPrivacyScreen || _isTemporarilyHidden)
            return;

        ApplyCurrentVisualsToExistingHwnds();
    }

    public void SetVoiceActive(bool isActive)
    {
        if (_disposed || _isVoiceActive == isActive)
            return;

        _isVoiceActive = isActive;
        if (!IsVisible || IsSuppressedByPrivacyScreen || _isTemporarilyHidden)
            return;

        ApplyCurrentVisualsToExistingHwnds();
    }

    public void SetVoiceDownloading(bool isDownloading)
    {
        if (_disposed || _isVoiceDownloading == isDownloading)
            return;

        _isVoiceDownloading = isDownloading;
        if (!IsVisible || IsSuppressedByPrivacyScreen || _isTemporarilyHidden)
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

        if (_currentInfo is not null && !IsVisible && !_isTemporarilyHidden)
            Show(_currentInfo, _activeOsCheck, _activeExclusionApplier, _callbacks);
    }

    public void SetTemporarilyHidden(bool hidden)
    {
        if (_disposed || _isTemporarilyHidden == hidden)
            return;

        _isTemporarilyHidden = hidden;
        if (hidden)
        {
            Hide();
            return;
        }

        if (_currentInfo is not null && !IsVisible && !IsSuppressedByPrivacyScreen)
            Show(_currentInfo, _activeOsCheck, _activeExclusionApplier, _callbacks);
    }

    public void RefreshVisuals()
    {
        if (_disposed || !IsVisible || IsSuppressedByPrivacyScreen || _isTemporarilyHidden || _currentInfo is null)
            return;

        ApplyCurrentVisualsToExistingHwnds();
    }

    public void Hide()
    {
        _topmostTimer.Stop();
        _passThroughRestoreTimer.Stop();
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
                hCursor = LoadCursorW(IntPtr.Zero, new IntPtr(IDC_ARROW)),
                hbrBackground = IntPtr.Zero,
                lpszClassName = BannerClassName
            };

            ushort atom = RegisterClassExW(ref wc);
            if (atom != 0 || Marshal.GetLastWin32Error() == ErrorClassAlreadyExists)
                _classRegistered = true;

            return hInstance;
        }
    }

    private List<IntPtr>? CreateAndVerifyBanners(RemoteHostSessionInfo info, Func<IntPtr, bool> applyExclude)
    {
        var displays = RemoteDisplayEnumerator.EnumerateDisplays();
        if (displays.Count == 0)
            return null;

        IntPtr hInstance = EnsureClassRegistered();
        var (primaryText, secondaryText) = BuildBannerText(info);
        var created = new List<IntPtr>(displays.Count);

        try
        {
            foreach (var d in displays)
            {
                float scale = GetMonitorScale(d);
                var work = GetMonitorWorkArea(d);
                var layout = ComputeLayout(work, scale, primaryText, secondaryText, _isVoiceActive, _isVoiceDownloading, info.IsShareScopeLocked);
                var (x, y) = ComputeDefaultBottomRightPosition(work, layout.Width, layout.Height, scale);

                IntPtr hwnd = CreateWindowExW(
                    BannerExStyle,
                    BannerClassName,
                    string.Empty,
                    WS_POPUP,
                    x,
                    y,
                    layout.Width,
                    layout.Height,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    hInstance,
                    IntPtr.Zero);

                if (hwnd == IntPtr.Zero)
                    throw new InvalidOperationException($"CreateWindowExW failed (LastErr={Marshal.GetLastWin32Error()}, Display={d.DeviceName}).");

                Surfaces[hwnd] = new CapsuleSurfaceState
                {
                    Owner = this,
                    Display = d,
                    WorkArea = work,
                    Scale = scale,
                    PrimaryText = primaryText,
                    SecondaryText = secondaryText,
                    IsVoiceActive = _isVoiceActive,
                    IsVoiceDownloading = _isVoiceDownloading,
                    IsScopeLocked = info.IsShareScopeLocked,
                    X = x,
                    Y = y,
                    Width = layout.Width,
                    Height = layout.Height,
                    VoiceRect = layout.VoiceRect,
                    TextRect = layout.TextRect,
                    ScopeRect = layout.ScopeRect,
                    DisconnectRect = layout.DisconnectRect
                };

                // Keep invisible (alpha=0) until WDA_EXCLUDEFROMCAPTURE is kernel-verified.
                PushZeroAlphaFrame(hwnd, x, y, layout.Width, layout.Height);
                ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                SetWindowPos(hwnd, HWND_TOPMOST, x, y, layout.Width, layout.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_ASYNCWINDOWPOS);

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

        var (primaryText, secondaryText) = BuildBannerText(_currentInfo);

        for (int i = 0; i < _bannerHwnds.Count; i++)
        {
            IntPtr hwnd = _bannerHwnds[i];
            if (hwnd == IntPtr.Zero || !Surfaces.TryGetValue(hwnd, out var state))
                continue;

            int oldRight = state.X + state.Width;
            int oldBottom = state.Y + state.Height;
            var layout = ComputeLayout(state.WorkArea, state.Scale, primaryText, secondaryText, _isVoiceActive, _isVoiceDownloading, _currentInfo.IsShareScopeLocked);

            state.PrimaryText = primaryText;
            state.SecondaryText = secondaryText;
            state.IsVoiceActive = _isVoiceActive;
            state.IsVoiceDownloading = _isVoiceDownloading;
            state.IsScopeLocked = _currentInfo.IsShareScopeLocked;
            state.Width = layout.Width;
            state.Height = layout.Height;
            state.VoiceRect = layout.VoiceRect;
            state.TextRect = layout.TextRect;
            state.ScopeRect = layout.ScopeRect;
            state.DisconnectRect = layout.DisconnectRect;

            if (state.HasCustomPosition)
            {
                state.X = Clamp(oldRight - layout.Width, state.WorkArea.Left + 4, Math.Max(state.WorkArea.Left + 4, state.WorkArea.Right - layout.Width - 4));
                state.Y = Clamp(oldBottom - layout.Height, state.WorkArea.Top + 4, Math.Max(state.WorkArea.Top + 4, state.WorkArea.Bottom - layout.Height - 4));
            }
            else
            {
                var (nx, ny) = ComputeDefaultBottomRightPosition(state.WorkArea, layout.Width, layout.Height, state.Scale);
                state.X = nx;
                state.Y = ny;
            }

            RenderCapsuleLayered(hwnd, state, layout);
        }
    }

    private static void RevealVerifiedBanners(List<IntPtr> hwnds)
    {
        Win32ScreenCapture.FlushDwmFrame();
        for (int i = 0; i < hwnds.Count; i++)
        {
            IntPtr hwnd = hwnds[i];
            if (hwnd != IntPtr.Zero && Surfaces.TryGetValue(hwnd, out var state))
            {
                var layout = ComputeLayout(state.WorkArea, state.Scale, state.PrimaryText, state.SecondaryText, state.IsVoiceActive, state.IsVoiceDownloading, state.IsScopeLocked);
                state.VoiceRect = layout.VoiceRect;
                state.TextRect = layout.TextRect;
                state.ScopeRect = layout.ScopeRect;
                state.DisconnectRect = layout.DisconnectRect;
                RenderCapsuleLayered(hwnd, state, layout);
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

    private static Rectangle GetMonitorWorkArea(RemoteDisplayInfo display)
    {
        try
        {
            var pt = new POINT { X = display.Left + display.Width / 2, Y = display.Top + display.Height / 2 };
            IntPtr hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (hMon != IntPtr.Zero && GetMonitorInfo(hMon, ref mi))
            {
                var rc = Rectangle.FromLTRB(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom);
                if (rc.Width >= 200 && rc.Height >= 120)
                    return rc;
            }
        }
        catch { }

        return new Rectangle(display.Left, display.Top, Math.Max(320, display.Width), Math.Max(200, display.Height));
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

    private static (string Primary, string Secondary) BuildBannerText(RemoteHostSessionInfo info)
    {
        string primary = info.Permission == RemoteAccessPermission.Control
            ? AppLocalization.F("Str_Remote_HostControllingFmt", info.ViewerName)
            : AppLocalization.F("Str_Remote_HostViewingFmt", info.ViewerName);

        bool showElev = (info.IsForegroundElevated || info.IsSecureDesktop) && !info.IsHostProcessElevated && !info.IsSystemServiceActive;
        string scopeNote = info.IsShareScopeLocked && !string.IsNullOrWhiteSpace(info.ShareScopeLabel)
            ? AppLocalization.F("Str_Remote_ScopeBannerFmt", info.ShareScopeLabel)
            : string.Empty;
        string secondary = (showElev, !string.IsNullOrEmpty(scopeNote)) switch
        {
            (true, true) => $"{scopeNote} · {AppLocalization.T("Str_Remote_ElevatedBannerHost")}",
            (false, true) => scopeNote,
            (true, false) => AppLocalization.T("Str_Remote_ElevatedBannerHost"),
            _ => string.Empty
        };
        return (primary, secondary);
    }

    private static CapsuleLayout ComputeLayout(
        Rectangle workArea,
        float scale,
        string primaryText,
        string secondaryText,
        bool isVoiceActive,
        bool isVoiceDownloading,
        bool isScopeLocked)
    {
        int h = Math.Max(30, (int)Math.Round(34 * scale));
        int maxW = Math.Max((int)Math.Round(280 * scale), Math.Min((int)Math.Round(workArea.Width * 0.72), workArea.Width - (int)Math.Round(28 * scale)));

        string voiceLabel = isVoiceDownloading
            ? AppLocalization.T("Str_Remote_HostBarVoiceLoading")
            : (isVoiceActive ? AppLocalization.T("Str_Remote_HostBarVoiceOn") : AppLocalization.T("Str_Remote_HostBarVoice"));
        string textLabel = AppLocalization.T("Str_Remote_HostBarText");
        string scopeLabel = isScopeLocked ? AppLocalization.T("Str_Remote_HostBarScopeLocked") : AppLocalization.T("Str_Remote_HostBarScope");
        string disconnectLabel = AppLocalization.T("Str_Remote_HostBarDisconnect");

        float padLeft = 12f * scale;
        float dotSize = 6f * scale;
        float dotGap = 6.5f * scale;
        float statusRightGap = 10f * scale;
        float dividerGap = 9f * scale;
        float btnGap = 5.5f * scale;
        float padRight = 8f * scale;
        float btnH = Math.Max(22f, 24f * scale);
        float btnY = (h - btnH) / 2f;
        float btnPadX = 8.5f * scale;
        float voiceDotExtra = isVoiceActive ? (9f * scale) : 0f;

        float primaryW = 120f * scale;
        float secondaryW = 0f;
        float voiceBtnW = 46f * scale;
        float textBtnW = 42f * scale;
        float scopeBtnW = 54f * scale;
        float discBtnW = 46f * scale;

        try
        {
            using var scratch = new DrawingBitmap(1, 1, DrawingPixelFormat.Format32bppPArgb);
            using var g = DrawingGraphics.FromImage(scratch);
            g.TextRenderingHint = DrawingTextRenderingHint.AntiAliasGridFit;
            using var primaryFont = new DrawingFont("Microsoft YaHei UI", 11.5f * scale, DrawingFontStyle.Bold, GraphicsUnit.Pixel);
            using var secondaryFont = new DrawingFont("Microsoft YaHei UI", 10.5f * scale, DrawingFontStyle.Regular, GraphicsUnit.Pixel);
            using var btnFont = new DrawingFont("Microsoft YaHei UI", 11f * scale, DrawingFontStyle.Bold, GraphicsUnit.Pixel);
            using var fmt = new DrawingStringFormat(DrawingStringFormat.GenericTypographic)
            {
                FormatFlags = DrawingStringFormatFlags.NoWrap | DrawingStringFormatFlags.MeasureTrailingSpaces
            };

            primaryW = g.MeasureString(primaryText, primaryFont, int.MaxValue, fmt).Width + 2f * scale;
            if (!string.IsNullOrEmpty(secondaryText))
                secondaryW = g.MeasureString(" · " + secondaryText, secondaryFont, int.MaxValue, fmt).Width + 2f * scale;

            voiceBtnW = Math.Max(42f * scale, g.MeasureString(voiceLabel, btnFont, int.MaxValue, fmt).Width + btnPadX * 2f + voiceDotExtra);
            textBtnW = Math.Max(40f * scale, g.MeasureString(textLabel, btnFont, int.MaxValue, fmt).Width + btnPadX * 2f);
            scopeBtnW = Math.Max(48f * scale, g.MeasureString(scopeLabel, btnFont, int.MaxValue, fmt).Width + btnPadX * 2f);
            discBtnW = Math.Max(42f * scale, g.MeasureString(disconnectLabel, btnFont, int.MaxValue, fmt).Width + btnPadX * 2f);
        }
        catch { }

        float statusTextX = padLeft + dotSize + dotGap;
        float buttonsBlockW = dividerGap + voiceBtnW + btnGap + textBtnW + btnGap + scopeBtnW + btnGap + discBtnW + padRight;
        float desiredTextW = primaryW + secondaryW;
        float maxTextW = Math.Max(70f * scale, maxW - statusTextX - statusRightGap - buttonsBlockW);
        float actualTextW = Math.Min(desiredTextW, maxTextW);

        float dividerX = statusTextX + actualTextW + statusRightGap;
        float voiceX = dividerX + dividerGap;
        float textX = voiceX + voiceBtnW + btnGap;
        float scopeX = textX + textBtnW + btnGap;
        float discX = scopeX + scopeBtnW + btnGap;
        int totalW = (int)Math.Ceiling(discX + discBtnW + padRight);

        return new CapsuleLayout(
            Width: Math.Min(maxW, Math.Max((int)Math.Round(280 * scale), totalW)),
            Height: h,
            StatusTextX: statusTextX,
            StatusTextMaxW: actualTextW,
            DividerX: dividerX,
            VoiceRect: new RectangleF(voiceX, btnY, voiceBtnW, btnH),
            TextRect: new RectangleF(textX, btnY, textBtnW, btnH),
            ScopeRect: new RectangleF(scopeX, btnY, scopeBtnW, btnH),
            DisconnectRect: new RectangleF(discX, btnY, discBtnW, btnH),
            VoiceLabel: voiceLabel,
            TextLabel: textLabel,
            ScopeLabel: scopeLabel,
            DisconnectLabel: disconnectLabel);
    }

    private static void RenderCapsuleLayered(IntPtr hwnd, CapsuleSurfaceState state, CapsuleLayout layout)
    {
        try
        {
            using var bmp = new DrawingBitmap(layout.Width, layout.Height, DrawingPixelFormat.Format32bppPArgb);
            using (var g = DrawingGraphics.FromImage(bmp))
            {
                PaintCapsuleSurface(g, state, layout);
            }
            ApplyBitmapLayered(hwnd, bmp, state.X, state.Y, 255);
        }
        catch (Exception ex)
        {
            AppLogger.LogError("RemoteDesktopHostBannerManager.RenderCapsule", ex);
        }
    }

    private static void PushZeroAlphaFrame(IntPtr hwnd, int x, int y, int width, int height)
    {
        try
        {
            using var bmp = new DrawingBitmap(Math.Max(1, width), Math.Max(1, height), DrawingPixelFormat.Format32bppPArgb);
            ApplyBitmapLayered(hwnd, bmp, x, y, 0);
        }
        catch { }
    }

    private static bool ApplyBitmapLayered(IntPtr hwnd, DrawingBitmap bmp, int screenX, int screenY, byte sourceAlpha)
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
            hBitmap = bmp.GetHbitmap(DrawingColor.FromArgb(0));
            oldObj = SelectObject(memDc, hBitmap);

            var dstPt = new POINT { X = screenX, Y = screenY };
            var size = new SIZE { CX = bmp.Width, CY = bmp.Height };
            var srcPt = new POINT { X = 0, Y = 0 };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = sourceAlpha,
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

    private static void PaintCapsuleSurface(DrawingGraphics g, CapsuleSurfaceState state, CapsuleLayout layout)
    {
        float s = state.Scale;
        int w = layout.Width;
        int h = layout.Height;

        g.SmoothingMode = DrawingSmoothingMode.AntiAlias;
        g.PixelOffsetMode = DrawingPixelOffsetMode.HighQuality;
        g.TextRenderingHint = DrawingTextRenderingHint.AntiAlias;
        g.Clear(DrawingColor.Transparent);

        // Pure-2D semi-transparent frosted orange-wireframe capsule (zero DropShadowEffect shader).
        float stroke = Math.Max(1.0f, 1.35f * s);
        float inset = stroke / 2f + 0.5f;
        float radius = (h - inset * 2f) / 2f;

        using (var pill = CreateRoundedRect(inset, inset, w - inset * 2f, h - inset * 2f, radius))
        using (var bgBrush = new DrawingSolidBrush(DrawingColor.FromArgb(234, 0xFF, 0xF7, 0xF0)))
        using (var borderPen = new DrawingPen(DrawingColor.FromArgb(235, 0xEA, 0x58, 0x0C), stroke))
        {
            g.FillPath(bgBrush, pill);
            g.DrawPath(borderPen, pill);
        }

        // Status live orange dot
        float dotSize = 6f * s;
        float dotX = 12f * s;
        float dotY = (h - dotSize) / 2f;
        using (var dotBrush = new DrawingSolidBrush(DrawingColor.FromArgb(255, 0xEA, 0x58, 0x0C)))
        {
            g.FillEllipse(dotBrush, dotX, dotY, dotSize, dotSize);
        }

        // Status text (primary + optional scope/elevation note)
        using var primaryFont = new DrawingFont("Microsoft YaHei UI", 11.5f * s, DrawingFontStyle.Bold, GraphicsUnit.Pixel);
        using var secondaryFont = new DrawingFont("Microsoft YaHei UI", 10.5f * s, DrawingFontStyle.Regular, GraphicsUnit.Pixel);
        using var primaryBrush = new DrawingSolidBrush(DrawingColor.FromArgb(255, 0xC2, 0x41, 0x0C));
        using var secondaryBrush = new DrawingSolidBrush(DrawingColor.FromArgb(235, 0x9A, 0x34, 0x12));
        using var measureFmt = new DrawingStringFormat(DrawingStringFormat.GenericTypographic)
        {
            FormatFlags = DrawingStringFormatFlags.NoWrap | DrawingStringFormatFlags.MeasureTrailingSpaces
        };

        if (string.IsNullOrEmpty(state.SecondaryText))
        {
            GdiOpticalText.DrawSingleLineCentered(
                g,
                state.PrimaryText,
                primaryFont,
                primaryBrush,
                new RectangleF(layout.StatusTextX, 0f, layout.StatusTextMaxW + 2f, h),
                DrawingStringAlignment.Near,
                DrawingStringTrimming.EllipsisCharacter,
                opticalSample: GdiOpticalText.CanonicalOpticalSample);
        }
        else
        {
            float pW = g.MeasureString(state.PrimaryText, primaryFont, int.MaxValue, measureFmt).Width;
            if (pW + 28f * s <= layout.StatusTextMaxW)
            {
                GdiOpticalText.DrawSingleLineCentered(
                    g,
                    state.PrimaryText,
                    primaryFont,
                    primaryBrush,
                    new RectangleF(layout.StatusTextX, 0f, pW + 2f, h),
                    DrawingStringAlignment.Near,
                    DrawingStringTrimming.EllipsisCharacter,
                    opticalSample: GdiOpticalText.CanonicalOpticalSample);
                float secX = layout.StatusTextX + pW;
                GdiOpticalText.DrawSingleLineCentered(
                    g,
                    " · " + state.SecondaryText,
                    secondaryFont,
                    secondaryBrush,
                    new RectangleF(secX, 0f, Math.Max(12f, layout.StatusTextX + layout.StatusTextMaxW - secX + 2f), h),
                    DrawingStringAlignment.Near,
                    DrawingStringTrimming.EllipsisCharacter,
                    opticalSample: GdiOpticalText.CanonicalOpticalSample);
            }
            else
            {
                GdiOpticalText.DrawSingleLineCentered(
                    g,
                    $"{state.PrimaryText} · {state.SecondaryText}",
                    primaryFont,
                    primaryBrush,
                    new RectangleF(layout.StatusTextX, 0f, layout.StatusTextMaxW + 2f, h),
                    DrawingStringAlignment.Near,
                    DrawingStringTrimming.EllipsisCharacter,
                    opticalSample: GdiOpticalText.CanonicalOpticalSample);
            }
        }

        // Subtle divider between status and action buttons
        using (var divPen = new DrawingPen(DrawingColor.FromArgb(75, 0xEA, 0x58, 0x0C), Math.Max(1f, s)))
        {
            g.DrawLine(divPen, layout.DividerX, 7f * s, layout.DividerX, h - 7f * s);
        }

        // Action buttons: Voice, Text, Scope Lock, Disconnect
        using var btnFont = new DrawingFont("Microsoft YaHei UI", 11f * s, DrawingFontStyle.Bold, GraphicsUnit.Pixel);
        DrawActionButton(
            g, layout.VoiceRect, layout.VoiceLabel, btnFont, s,
            isActive: state.IsVoiceActive,
            isDanger: false,
            isHover: state.HoverButton == RemoteHostCapsuleButton.Voice,
            isPressed: state.PressedButton == RemoteHostCapsuleButton.Voice,
            activeFill: DrawingColor.FromArgb(242, 0x16, 0xA3, 0x4A),
            activeHoverFill: DrawingColor.FromArgb(250, 0x15, 0x80, 0x3D),
            showLeadingDot: state.IsVoiceActive);

        DrawActionButton(
            g, layout.TextRect, layout.TextLabel, btnFont, s,
            isActive: false,
            isDanger: false,
            isHover: state.HoverButton == RemoteHostCapsuleButton.Text,
            isPressed: state.PressedButton == RemoteHostCapsuleButton.Text,
            activeFill: DrawingColor.FromArgb(242, 0xEA, 0x58, 0x0C),
            activeHoverFill: DrawingColor.FromArgb(250, 0xC2, 0x41, 0x0C),
            showLeadingDot: false);

        DrawActionButton(
            g, layout.ScopeRect, layout.ScopeLabel, btnFont, s,
            isActive: state.IsScopeLocked,
            isDanger: false,
            isHover: state.HoverButton == RemoteHostCapsuleButton.Scope,
            isPressed: state.PressedButton == RemoteHostCapsuleButton.Scope,
            activeFill: DrawingColor.FromArgb(242, 0xEA, 0x58, 0x0C),
            activeHoverFill: DrawingColor.FromArgb(250, 0xC2, 0x41, 0x0C),
            showLeadingDot: false);

        DrawActionButton(
            g, layout.DisconnectRect, layout.DisconnectLabel, btnFont, s,
            isActive: false,
            isDanger: true,
            isHover: state.HoverButton == RemoteHostCapsuleButton.Disconnect,
            isPressed: state.PressedButton == RemoteHostCapsuleButton.Disconnect,
            activeFill: DrawingColor.FromArgb(242, 0xDC, 0x26, 0x26),
            activeHoverFill: DrawingColor.FromArgb(250, 0xB9, 0x1C, 0x1C),
            showLeadingDot: false);
    }

    private static void DrawActionButton(
        DrawingGraphics g,
        RectangleF rect,
        string label,
        DrawingFont font,
        float scale,
        bool isActive,
        bool isDanger,
        bool isHover,
        bool isPressed,
        DrawingColor activeFill,
        DrawingColor activeHoverFill,
        bool showLeadingDot)
    {
        DrawingColor fill;
        DrawingColor border;
        DrawingColor fg;

        if (isActive)
        {
            fill = (isHover || isPressed) ? activeHoverFill : activeFill;
            border = fill;
            fg = DrawingColor.White;
        }
        else if (isDanger)
        {
            if (isPressed)
            {
                fill = DrawingColor.FromArgb(250, 0xB9, 0x1C, 0x1C);
                border = fill;
                fg = DrawingColor.White;
            }
            else if (isHover)
            {
                fill = DrawingColor.FromArgb(242, 0xDC, 0x26, 0x26);
                border = fill;
                fg = DrawingColor.White;
            }
            else
            {
                fill = DrawingColor.FromArgb(26, 0xDC, 0x26, 0x26);
                border = DrawingColor.FromArgb(115, 0xDC, 0x26, 0x26);
                fg = DrawingColor.FromArgb(255, 0xDC, 0x26, 0x26);
            }
        }
        else
        {
            if (isPressed)
            {
                fill = DrawingColor.FromArgb(88, 0xEA, 0x58, 0x0C);
                border = DrawingColor.FromArgb(180, 0xEA, 0x58, 0x0C);
            }
            else if (isHover)
            {
                fill = DrawingColor.FromArgb(56, 0xEA, 0x58, 0x0C);
                border = DrawingColor.FromArgb(150, 0xEA, 0x58, 0x0C);
            }
            else
            {
                fill = DrawingColor.FromArgb(24, 0xEA, 0x58, 0x0C);
                border = DrawingColor.FromArgb(95, 0xEA, 0x58, 0x0C);
            }
            fg = DrawingColor.FromArgb(255, 0xC2, 0x41, 0x0C);
        }

        using (var path = CreateRoundedRect(rect.X, rect.Y, rect.Width, rect.Height, rect.Height / 2f))
        using (var fillBrush = new DrawingSolidBrush(fill))
        using (var borderPen = new DrawingPen(border, Math.Max(1f, 1.0f * scale)))
        {
            g.FillPath(fillBrush, path);
            g.DrawPath(borderPen, path);
        }

        using var fgBrush = new DrawingSolidBrush(fg);
        if (showLeadingDot)
        {
            float d = 5f * scale;
            float dotX = rect.X + 7.5f * scale;
            float dotY = rect.Y + (rect.Height - d) / 2f;
            g.FillEllipse(fgBrush, dotX, dotY, d, d);
            var textRect = new RectangleF(dotX + d + 3f * scale, rect.Y, Math.Max(8f, rect.Right - (dotX + d + 3f * scale) - 5f * scale), rect.Height);
            GdiOpticalText.DrawSingleLineCentered(g, label, font, fgBrush, textRect, DrawingStringAlignment.Center, opticalSample: GdiOpticalText.CanonicalOpticalSample);
        }
        else
        {
            GdiOpticalText.DrawSingleLineCentered(g, label, font, fgBrush, rect, DrawingStringAlignment.Center, opticalSample: GdiOpticalText.CanonicalOpticalSample);
        }
    }

    private static DrawingGraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
    {
        float radius = Math.Max(1f, Math.Min(r, Math.Min(w, h) / 2f));
        float d = radius * 2f;
        var path = new DrawingGraphicsPath();
        path.AddArc(x, y, d, d, 180f, 90f);
        path.AddArc(x + w - d, y, d, d, 270f, 90f);
        path.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
        path.AddArc(x, y + h - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }

    private static IntPtr BannerWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_MOUSEACTIVATE:
                return new IntPtr(MA_NOACTIVATE);

            case WM_ERASEBKGND:
                return new IntPtr(1);

            case WM_SETCURSOR:
            {
                if (((int)lParam.ToInt64() & 0xFFFF) == HTCLIENT && Surfaces.TryGetValue(hwnd, out var st))
                {
                    int cursorId = st.HoverButton != RemoteHostCapsuleButton.None ? IDC_HAND : IDC_ARROW;
                    SetCursor(LoadCursorW(IntPtr.Zero, new IntPtr(cursorId)));
                    return new IntPtr(1);
                }
                break;
            }

            case WM_MOUSEMOVE:
            {
                if (IsRemoteInjectedExtraInfo(GetMessageExtraInfo()))
                    return IntPtr.Zero;

                if (!Surfaces.TryGetValue(hwnd, out var state))
                    return IntPtr.Zero;

                if (state.IsDragging)
                {
                    if (GetCursorPos(out var cur))
                    {
                        int dx = cur.X - state.DragStartCursor.X;
                        int dy = cur.Y - state.DragStartCursor.Y;
                        if (state.DragMoved || Math.Abs(dx) >= 4 || Math.Abs(dy) >= 4)
                        {
                            state.DragMoved = true;
                            state.HasCustomPosition = true;
                            int nx = Clamp(state.DragStartX + dx, state.WorkArea.Left + 4, Math.Max(state.WorkArea.Left + 4, state.WorkArea.Right - state.Width - 4));
                            int ny = Clamp(state.DragStartY + dy, state.WorkArea.Top + 4, Math.Max(state.WorkArea.Top + 4, state.WorkArea.Bottom - state.Height - 4));
                            if (nx != state.X || ny != state.Y)
                            {
                                state.X = nx;
                                state.Y = ny;
                                SetWindowPos(hwnd, HWND_TOPMOST, nx, ny, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
                            }
                        }
                    }
                    return IntPtr.Zero;
                }

                if (!state.IsTrackingMouse)
                {
                    var tme = new TRACKMOUSEEVENT
                    {
                        cbSize = Marshal.SizeOf<TRACKMOUSEEVENT>(),
                        dwFlags = TME_LEAVE,
                        hwndTrack = hwnd
                    };
                    if (TrackMouseEvent(ref tme))
                        state.IsTrackingMouse = true;
                }

                var (mx, my) = UnpackPoint(lParam);
                var hit = HitTestCapsuleButton(mx, my, state.VoiceRect, state.TextRect, state.ScopeRect, state.DisconnectRect);
                if (hit != state.HoverButton)
                {
                    state.HoverButton = hit;
                    RepaintSingleHwnd(hwnd, state);
                }
                return IntPtr.Zero;
            }

            case WM_MOUSELEAVE:
            {
                if (Surfaces.TryGetValue(hwnd, out var state))
                {
                    state.IsTrackingMouse = false;
                    if (state.HoverButton != RemoteHostCapsuleButton.None || state.PressedButton != RemoteHostCapsuleButton.None)
                    {
                        state.HoverButton = RemoteHostCapsuleButton.None;
                        state.PressedButton = RemoteHostCapsuleButton.None;
                        RepaintSingleHwnd(hwnd, state);
                    }
                }
                return IntPtr.Zero;
            }

            case WM_LBUTTONDOWN:
            {
                if (IsRemoteInjectedExtraInfo(GetMessageExtraInfo()))
                    return IntPtr.Zero;

                if (!Surfaces.TryGetValue(hwnd, out var state))
                    return IntPtr.Zero;

                var (mx, my) = UnpackPoint(lParam);
                var hit = HitTestCapsuleButton(mx, my, state.VoiceRect, state.TextRect, state.ScopeRect, state.DisconnectRect);
                if (hit != RemoteHostCapsuleButton.None)
                {
                    state.PressedButton = hit;
                    state.HoverButton = hit;
                    SetCapture(hwnd);
                    RepaintSingleHwnd(hwnd, state);
                }
                else if (GetCursorPos(out var cur))
                {
                    state.IsDragging = true;
                    state.DragMoved = false;
                    state.DragStartCursor = cur;
                    state.DragStartX = state.X;
                    state.DragStartY = state.Y;
                    SetCapture(hwnd);
                }
                return IntPtr.Zero;
            }

            case WM_LBUTTONUP:
            {
                if (IsRemoteInjectedExtraInfo(GetMessageExtraInfo()))
                    return IntPtr.Zero;

                if (!Surfaces.TryGetValue(hwnd, out var state))
                    return IntPtr.Zero;

                if (state.IsDragging)
                {
                    state.IsDragging = false;
                    ReleaseCapture();
                    return IntPtr.Zero;
                }

                var pressed = state.PressedButton;
                state.PressedButton = RemoteHostCapsuleButton.None;
                ReleaseCapture();

                var (mx, my) = UnpackPoint(lParam);
                var hit = HitTestCapsuleButton(mx, my, state.VoiceRect, state.TextRect, state.ScopeRect, state.DisconnectRect);
                state.HoverButton = hit;
                RepaintSingleHwnd(hwnd, state);

                if (pressed != RemoteHostCapsuleButton.None && pressed == hit)
                    state.Owner.InvokeCapsuleAction(pressed, isRightClick: false);
                return IntPtr.Zero;
            }

            case WM_RBUTTONDOWN:
                return IntPtr.Zero;

            case WM_RBUTTONUP:
            {
                if (IsRemoteInjectedExtraInfo(GetMessageExtraInfo()))
                    return IntPtr.Zero;

                if (!Surfaces.TryGetValue(hwnd, out var state))
                    return IntPtr.Zero;

                var (mx, my) = UnpackPoint(lParam);
                var hit = HitTestCapsuleButton(mx, my, state.VoiceRect, state.TextRect, state.ScopeRect, state.DisconnectRect);
                if (hit is RemoteHostCapsuleButton.Voice or RemoteHostCapsuleButton.Scope)
                    state.Owner.InvokeCapsuleAction(hit, isRightClick: true);
                return IntPtr.Zero;
            }

            case WM_CAPTURECHANGED:
            {
                if (Surfaces.TryGetValue(hwnd, out var state))
                {
                    state.IsDragging = false;
                    if (state.PressedButton != RemoteHostCapsuleButton.None)
                    {
                        state.PressedButton = RemoteHostCapsuleButton.None;
                        RepaintSingleHwnd(hwnd, state);
                    }
                }
                return IntPtr.Zero;
            }
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void RepaintSingleHwnd(IntPtr hwnd, CapsuleSurfaceState state)
    {
        var layout = ComputeLayout(state.WorkArea, state.Scale, state.PrimaryText, state.SecondaryText, state.IsVoiceActive, state.IsVoiceDownloading, state.IsScopeLocked);
        state.VoiceRect = layout.VoiceRect;
        state.TextRect = layout.TextRect;
        state.ScopeRect = layout.ScopeRect;
        state.DisconnectRect = layout.DisconnectRect;
        RenderCapsuleLayered(hwnd, state, layout);
    }

    private void InvokeCapsuleAction(RemoteHostCapsuleButton button, bool isRightClick)
    {
        var cb = _callbacks;
        if (_disposed || cb is null)
            return;

        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            switch (button)
            {
                case RemoteHostCapsuleButton.Voice:
                    if (isRightClick) cb.OnSendTypedSubtitle?.Invoke();
                    else cb.OnToggleVoice?.Invoke();
                    break;
                case RemoteHostCapsuleButton.Text:
                    cb.OnSendTypedSubtitle?.Invoke();
                    break;
                case RemoteHostCapsuleButton.Scope:
                    if (isRightClick) cb.OnRepickShareScope?.Invoke();
                    else cb.OnToggleShareScope?.Invoke();
                    break;
                case RemoteHostCapsuleButton.Disconnect:
                    cb.OnDisconnect?.Invoke();
                    break;
            }
        });
    }

    private static (int X, int Y) UnpackPoint(IntPtr lParam)
    {
        long v = lParam.ToInt64();
        short x = unchecked((short)(v & 0xFFFF));
        short y = unchecked((short)((v >> 16) & 0xFFFF));
        return (x, y);
    }

    private static int Clamp(int value, int min, int max) =>
        value < min ? min : (value > max ? max : value);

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
            if (_disposed || !IsVisible || IsSuppressedByPrivacyScreen || _isTemporarilyHidden || _currentInfo is null)
                return;

            var info = _currentInfo;
            Hide();
            Show(info, _activeOsCheck, _activeExclusionApplier, _callbacks);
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
        _callbacks = null;
    }
}
