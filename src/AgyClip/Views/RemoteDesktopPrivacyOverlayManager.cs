using System.Runtime.InteropServices;
using System.Windows.Threading;
using AgyClip.Infrastructure;
using AgyClip.Native;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services;

namespace AgyClip.Views;

/// <summary>
/// Pure Win32 multi-monitor Host Privacy Blackout curtain manager.
/// Uses CreateWindowExW popup HWNDs with WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE |
/// WS_EX_LAYERED | WS_EX_TRANSPARENT (0x80800A8) so remote mouse clicks pass straight through to the
/// real desktop underneath (avoiding WPF's AllowsTransparency=false stripping WS_EX_LAYERED) while
/// kernel-verifying WDA_EXCLUDEFROMCAPTURE before raising alpha from 0 to 255.
/// </summary>
public sealed class RemoteDesktopPrivacyOverlayManager : IDisposable
{
    private const string CurtainClassName = "AgyClipPrivacyCurtain";
    private const int ERROR_CLASS_ALREADY_EXISTS = 1410;

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int GWLP_USERDATA = -21;

    private const uint LWA_ALPHA = 0x00000002;
    private const int SW_SHOWNOACTIVATE = 8;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_ASYNCWINDOWPOS = 0x4000;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_MENUSTART = 0x0004;
    private const uint EVENT_SYSTEM_MENUPOPUPSTART = 0x0006;
    private const uint EVENT_OBJECT_SHOW = 0x8002;
    private const uint EVENT_OBJECT_REORDER = 0x8004;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const int OBJID_WINDOW = 0;

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    private const int WM_PAINT = 0x000F;
    private const int WM_ERASEBKGND = 0x0014;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_NCHITTEST = 0x0084;
    private const int HTTRANSPARENT = -1;
    private const int MA_NOACTIVATE = 3;

    private const int TRANSPARENT = 1;
    private const uint DT_CENTER = 0x00000001;
    private const uint DT_WORDBREAK = 0x00000010;
    private const uint DT_CALCRECT = 0x00000400;
    private const uint DarkBgColorRef = 0x00080605;   // BGR for #050608
    private const uint HintTextColorRef = 0x006B605A; // BGR for #5A606B

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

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

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc,
        uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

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
    private static extern int FillRect(IntPtr hDC, ref RECT lprc, IntPtr hbr);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DrawTextW(IntPtr hdc, string lpchText, int cchText, ref RECT lprc, uint format);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint crColor);

    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(IntPtr hdc, uint color);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFontW(
        int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight,
        uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet,
        uint iOutPrecision, uint iClipPrecision, uint iQuality, uint iPitchAndFamily, string pszFaceName);

    private static readonly object ClassLock = new();
    // Pinned static delegate prevents GC collection of native callback
    private static readonly WndProcDelegate CurtainWndProcDelegate = CurtainWndProc;
    private static bool _classRegistered;
    private static IntPtr _darkBrush;
    private static IntPtr _hintFont;

    private readonly Dispatcher _dispatcher;
    private readonly List<IntPtr> _overlayHwnds = new();
    private readonly DispatcherTimer _topmostTimer;
    private readonly IRemotePrivacyCursorHider _cursorHider;
    private readonly bool _ownsCursorHider;
    private readonly WinEventDelegate _winEventCallback;
    private IntPtr _systemEventHook;
    private IntPtr _objectEventHook;
    private RemotePrivacyInputGuard? _inputGuard;
    private Func<bool>? _activeOsCheck;
    private Func<IntPtr, bool>? _activeExclusionApplier;
    private bool _displayHooked;
    private bool _disposed;

    public bool IsActive { get; private set; }
    public IReadOnlyList<IntPtr> ActiveOverlayHandles => _overlayHwnds;

    public event EventHandler? LocalEscapeTriggered;

    public RemoteDesktopPrivacyOverlayManager(Dispatcher dispatcher, IRemotePrivacyCursorHider? cursorHider = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _ownsCursorHider = cursorHider is null;
        _cursorHider = cursorHider ?? new RemotePrivacyCursorHider();
        _winEventCallback = OnDesktopWinEvent;
        _topmostTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(150)
        };
        _topmostTimer.Tick += (_, _) => RaiseOverlaysTopmost();
    }

    public (bool IsActive, string ReasonCode) SetEnabled(
        bool enable,
        Func<bool>? osSupportCheck = null,
        Func<IntPtr, bool>? exclusionApplier = null)
    {
        if (_disposed)
            return (false, "Failed");

        if (!enable)
        {
            Disable();
            return (false, "Disabled");
        }

        if (IsActive)
            return (true, "Enabled");

        var checkOs = osSupportCheck ?? Win32ScreenCapture.IsCaptureExclusionOsSupported;
        var applyExclude = exclusionApplier ?? (hwnd => Win32ScreenCapture.TrySetExcludeFromCapture(hwnd, true));

        if (!checkOs())
        {
            AppLogger.LogError("RemoteDesktopPrivacyOverlayManager.OsCheck",
                new PlatformNotSupportedException($"WDA_EXCLUDEFROMCAPTURE unsupported on OS Build {Win32ScreenCapture.GetOsBuildNumber()}."));
            return (false, "UnsupportedOs");
        }

        _activeOsCheck = checkOs;
        _activeExclusionApplier = applyExclude;

        var created = CreateAndVerifyOverlays(applyExclude);
        if (created is null)
            return (false, "UnsupportedOs");

        _overlayHwnds.AddRange(created);
        RevealVerifiedOverlays(_overlayHwnds);

        _inputGuard = new RemotePrivacyInputGuard(OnLocalEscapeFromHook);
        _inputGuard.Install();
        try { _cursorHider.Hide(); } catch { }
        RemotePrivacyShellGuard.TryDismissHighBandShellFlyout(IntPtr.Zero);
        RemotePrivacyShellGuard.TryCloseForegroundIme();
        InstallZOrderEventHooks();
        _topmostTimer.Start();
        HookDisplayChanges();
        IsActive = true;
        return (true, "Enabled");
    }

    public void Disable()
    {
        _topmostTimer.Stop();
        UninstallZOrderEventHooks();
        UnhookDisplayChanges();

        var guard = _inputGuard;
        _inputGuard = null;
        try { guard?.Dispose(); } catch { }

        try { _cursorHider.Restore(); } catch { }
        CloseAllOverlays();
        _activeOsCheck = null;
        _activeExclusionApplier = null;
        IsActive = false;
    }

    private static IntPtr EnsureClassRegistered()
    {
        lock (ClassLock)
        {
            IntPtr hInstance = GetModuleHandleW(null);
            if (_classRegistered) return hInstance;

            if (_darkBrush == IntPtr.Zero)
                _darkBrush = CreateSolidBrush(DarkBgColorRef);

            if (_hintFont == IntPtr.Zero)
                _hintFont = CreateFontW(-20, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Microsoft YaHei UI");

            var wc = new WNDCLASSEXW
            {
                cbSize = Marshal.SizeOf<WNDCLASSEXW>(),
                style = 0,
                lpfnWndProc = CurtainWndProcDelegate,
                hInstance = hInstance,
                hCursor = IntPtr.Zero,
                hbrBackground = _darkBrush,
                lpszClassName = CurtainClassName
            };

            ushort atom = RegisterClassExW(ref wc);
            if (atom != 0 || Marshal.GetLastWin32Error() == ERROR_CLASS_ALREADY_EXISTS)
                _classRegistered = true;

            return hInstance;
        }
    }

    private static IntPtr CurtainWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_NCHITTEST:
                return new IntPtr(HTTRANSPARENT);

            case WM_MOUSEACTIVATE:
                return new IntPtr(MA_NOACTIVATE);

            case WM_ERASEBKGND:
                if (_darkBrush != IntPtr.Zero && wParam != IntPtr.Zero)
                {
                    GetClientRect(hwnd, out var rc);
                    FillRect(wParam, ref rc, _darkBrush);
                }
                return new IntPtr(1);

            case WM_PAINT:
            {
                IntPtr hdc = BeginPaint(hwnd, out var ps);
                if (hdc != IntPtr.Zero)
                {
                    GetClientRect(hwnd, out var clientRc);
                    if (_darkBrush != IntPtr.Zero)
                        FillRect(hdc, ref clientRc, _darkBrush);

                    if (Win32WindowStyles.GetWindowLongPtr(hwnd, GWLP_USERDATA) == new IntPtr(1))
                    {
                        string text = $"{AppLocalization.T("Str_Remote_PrivacyOverlayTitle")}\r\n{AppLocalization.T("Str_Remote_PrivacyOverlayHint")}";
                        SetBkMode(hdc, TRANSPARENT);
                        SetTextColor(hdc, HintTextColorRef);
                        IntPtr oldFont = _hintFont != IntPtr.Zero ? SelectObject(hdc, _hintFont) : IntPtr.Zero;

                        var measureRc = new RECT { Left = 40, Top = 0, Right = Math.Max(120, clientRc.Right - 40), Bottom = 0 };
                        int textHeight = DrawTextW(hdc, text, text.Length, ref measureRc, DT_CENTER | DT_WORDBREAK | DT_CALCRECT);
                        int totalH = clientRc.Bottom - clientRc.Top;
                        int top = Math.Max(0, (totalH - textHeight) / 2);
                        var drawRc = new RECT
                        {
                            Left = 40,
                            Top = top,
                            Right = Math.Max(120, clientRc.Right - 40),
                            Bottom = Math.Min(clientRc.Bottom, top + Math.Max(1, textHeight))
                        };
                        DrawTextW(hdc, text, text.Length, ref drawRc, DT_CENTER | DT_WORDBREAK);

                        if (oldFont != IntPtr.Zero)
                            SelectObject(hdc, oldFont);
                    }
                }
                EndPaint(hwnd, ref ps);
                return IntPtr.Zero;
            }
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static List<IntPtr>? CreateAndVerifyOverlays(Func<IntPtr, bool> applyExclude)
    {
        var displays = RemoteDisplayEnumerator.EnumerateDisplays();
        if (displays.Count == 0) return null;

        IntPtr hInstance = EnsureClassRegistered();
        var created = new List<IntPtr>(displays.Count);
        const int exStyle = WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TRANSPARENT;

        try
        {
            foreach (var d in displays)
            {
                IntPtr hwnd = CreateWindowExW(
                    exStyle,
                    CurtainClassName,
                    string.Empty,
                    WS_POPUP,
                    d.Left,
                    d.Top,
                    Math.Max(16, d.Width),
                    Math.Max(16, d.Height),
                    IntPtr.Zero,
                    IntPtr.Zero,
                    hInstance,
                    IntPtr.Zero);

                if (hwnd == IntPtr.Zero)
                    throw new InvalidOperationException($"CreateWindowExW failed (LastErr={Marshal.GetLastWin32Error()}, Display={d.DeviceName}).");

                Win32WindowStyles.SetWindowLongPtr(hwnd, GWLP_USERDATA, new IntPtr(d.IsPrimary ? 1 : 0));
                SetLayeredWindowAttributes(hwnd, 0, 0, LWA_ALPHA);
                ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                SetWindowPos(hwnd, HWND_TOPMOST, d.Left, d.Top, d.Width, d.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);

                if (!applyExclude(hwnd))
                {
                    int lastErr = Marshal.GetLastWin32Error();
                    AppLogger.LogError("RemoteDesktopPrivacyOverlayManager.ExcludeVerify",
                        new InvalidOperationException($"TrySetExcludeFromCapture failed (Build={Win32ScreenCapture.GetOsBuildNumber()}, LastErr={lastErr}, Display={d.DeviceName})."));
                    DestroyHandleList(created);
                    DestroyWindow(hwnd);
                    return null;
                }

                created.Add(hwnd);
            }
            return created;
        }
        catch (Exception ex)
        {
            AppLogger.LogError("RemoteDesktopPrivacyOverlayManager.CreateOverlays", ex);
            DestroyHandleList(created);
            return null;
        }
    }

    private static void RevealVerifiedOverlays(List<IntPtr> hwnds)
    {
        Win32ScreenCapture.FlushDwmFrame();
        for (int i = 0; i < hwnds.Count; i++)
        {
            IntPtr hwnd = hwnds[i];
            if (hwnd != IntPtr.Zero)
            {
                SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);
                InvalidateRect(hwnd, IntPtr.Zero, true);
            }
        }
    }

    private void RaiseOverlaysTopmost()
    {
        if (!IsActive) return;
        RemotePrivacyShellGuard.TryDismissHighBandShellFlyout(IntPtr.Zero);
        RemotePrivacyShellGuard.TryCloseForegroundIme();
        for (int i = 0; i < _overlayHwnds.Count; i++)
        {
            IntPtr hwnd = _overlayHwnds[i];
            if (hwnd != IntPtr.Zero)
                SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
        }
        try { _cursorHider.EnsureHidden(); } catch { }
    }

    private void InstallZOrderEventHooks()
    {
        if (_systemEventHook == IntPtr.Zero)
        {
            _systemEventHook = SetWinEventHook(
                EVENT_SYSTEM_FOREGROUND,
                EVENT_SYSTEM_MENUPOPUPSTART,
                IntPtr.Zero,
                _winEventCallback,
                0,
                0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        }
        if (_objectEventHook == IntPtr.Zero)
        {
            _objectEventHook = SetWinEventHook(
                EVENT_OBJECT_SHOW,
                EVENT_OBJECT_REORDER,
                IntPtr.Zero,
                _winEventCallback,
                0,
                0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        }
    }

    private void UninstallZOrderEventHooks()
    {
        if (_systemEventHook != IntPtr.Zero)
        {
            try { UnhookWinEvent(_systemEventHook); } catch { }
            _systemEventHook = IntPtr.Zero;
        }
        if (_objectEventHook != IntPtr.Zero)
        {
            try { UnhookWinEvent(_objectEventHook); } catch { }
            _objectEventHook = IntPtr.Zero;
        }
    }

    private void OnDesktopWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_disposed || !IsActive || hwnd == IntPtr.Zero)
            return;

        if ((eventType == EVENT_OBJECT_SHOW || eventType == EVENT_OBJECT_REORDER) && idObject != OBJID_WINDOW)
            return;

        if (eventType == EVENT_SYSTEM_FOREGROUND || eventType == EVENT_OBJECT_SHOW)
        {
            RemotePrivacyShellGuard.TryDismissHighBandShellFlyout(hwnd);
            if (eventType == EVENT_SYSTEM_FOREGROUND)
                RemotePrivacyShellGuard.TryCloseForegroundIme(hwnd);
        }

        // Immediately re-assert HWND_TOPMOST on all curtains when any foreign popup, classic IME, or menu surfaces.
        for (int i = 0; i < _overlayHwnds.Count; i++)
        {
            IntPtr overlay = _overlayHwnds[i];
            if (overlay != IntPtr.Zero)
                SetWindowPos(overlay, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
        }
    }

    private void HookDisplayChanges()
    {
        if (_displayHooked) return;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        _displayHooked = true;
    }

    private void UnhookDisplayChanges()
    {
        if (!_displayHooked) return;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _displayHooked = false;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !IsActive) return;
            var checkOs = _activeOsCheck ?? Win32ScreenCapture.IsCaptureExclusionOsSupported;
            var applyExclude = _activeExclusionApplier ?? (hwnd => Win32ScreenCapture.TrySetExcludeFromCapture(hwnd, true));
            if (!checkOs())
            {
                Disable();
                LocalEscapeTriggered?.Invoke(this, EventArgs.Empty);
                return;
            }

            CloseAllOverlays();
            var rebuilt = CreateAndVerifyOverlays(applyExclude);
            if (rebuilt is null)
            {
                Disable();
                LocalEscapeTriggered?.Invoke(this, EventArgs.Empty);
                return;
            }

            _overlayHwnds.AddRange(rebuilt);
            RevealVerifiedOverlays(_overlayHwnds);
        });
    }

    private void OnLocalEscapeFromHook()
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !IsActive) return;
            Disable();
            LocalEscapeTriggered?.Invoke(this, EventArgs.Empty);
        });
    }

    private void CloseAllOverlays()
    {
        DestroyHandleList(_overlayHwnds);
        _overlayHwnds.Clear();
    }

    private static void DestroyHandleList(List<IntPtr> list)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] != IntPtr.Zero)
            {
                try { DestroyWindow(list[i]); } catch { }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Disable();
        if (_ownsCursorHider)
        {
            try { _cursorHider.Dispose(); } catch { }
        }
    }
}
