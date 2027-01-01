using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Native.RemoteDesktop;

namespace AgyClip.Views;

/// <summary>
/// Pure Win32 click-through, capture-excluded 2px orange outline drawn on the Host desktop around
/// the active locked share region or locked software window.
/// Kernel-verifies WDA_EXCLUDEFROMCAPTURE before raising alpha from 0 so the outline is never leaked
/// to the remote Viewer.
/// </summary>
public sealed class RemoteShareBorderOverlayManager : IDisposable
{
    private const string BorderClassName = "AgyClipRemoteShareBorder";
    private const int ErrorClassAlreadyExists = 1410;
    private const int BorderThicknessPx = 2;

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int BorderExStyle = WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TRANSPARENT;

    private const uint LWA_ALPHA = 0x00000002;
    private const byte VisibleAlpha = 215;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 8;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const uint SWP_ASYNCWINDOWPOS = 0x4000;
    private const int RGN_DIFF = 4;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    private const uint EVENT_OBJECT_DESTROY = 0x8001;
    private const uint EVENT_OBJECT_SHOW = 0x8002;
    private const uint EVENT_OBJECT_HIDE = 0x8003;
    private const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    private const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    private const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
    private const int OBJID_WINDOW = 0;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    private const int WM_PAINT = 0x000F;
    private const int WM_ERASEBKGND = 0x0014;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_NCHITTEST = 0x0084;
    private const int HTTRANSPARENT = -1;
    private const int MA_NOACTIVATE = 3;

    // COLORREF is 0x00BBGGRR; #EA580C -> B=0x0C, G=0x58, R=0xEA
    private const uint BorderColorRef = 0x000C58EA;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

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
    private static extern IntPtr BeginPaint(IntPtr hWnd, out PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, [MarshalAs(UnmanagedType.Bool)] bool bErase);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hDC, ref RECT lprc, IntPtr hbr);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int x1, int y1, int x2, int y2);

    [DllImport("gdi32.dll")]
    private static extern int CombineRgn(IntPtr hrgnDst, IntPtr hrgnSrc1, IntPtr hrgnSrc2, int iMode);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    private static readonly object ClassLock = new();
    private static readonly WndProcDelegate BorderWndProcDelegate = BorderWndProc;
    private static bool _classRegistered;
    private static IntPtr _orangeBrush;

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _trackTimer;
    private readonly WinEventDelegate _winEventCallback;
    private RemoteShareScope _scope = RemoteShareScope.FullScreen;
    private IntPtr _hwnd;
    private IntPtr _targetHwnd;
    private IntPtr _objectEventHook;
    private IntPtr _minimizeEventHook;
    private Rectangle _lastAppliedRect;
    private bool _isHiddenByOverlay;
    private bool _temporarilyHidden;
    private bool _disposed;

    public RemoteShareBorderOverlayManager(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _winEventCallback = OnTargetWinEvent;
        _trackTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(1000)
        };
        _trackTimer.Tick += (_, _) => SyncGeometryAndTopmost();
    }

    public void UpdateScope(RemoteShareScope? scope)
    {
        if (_disposed) return;

        UninstallWindowHooks();
        _scope = scope ?? RemoteShareScope.FullScreen;
        _targetHwnd = _scope.Mode == RemoteShareScopeMode.LockedWindow ? new IntPtr(_scope.WindowHwnd) : IntPtr.Zero;

        if (!_scope.IsLocked)
        {
            HideAndDestroy();
            return;
        }

        if (!Win32ScreenCapture.IsCaptureExclusionOsSupported())
        {
            HideAndDestroy();
            return;
        }

        _trackTimer.Interval = _scope.Mode == RemoteShareScopeMode.LockedWindow
            ? TimeSpan.FromMilliseconds(500)
            : TimeSpan.FromMilliseconds(1000);

        if (_temporarilyHidden)
        {
            HideWindowOnly();
            _trackTimer.Stop();
            return;
        }

        EnsureWindowCreated();
        if (_scope.Mode == RemoteShareScopeMode.LockedWindow)
            InstallWindowHooks(_targetHwnd);
        SyncGeometryAndTopmost();
        _trackTimer.Start();
    }

    public void SetTemporarilyHidden(bool hidden)
    {
        if (_disposed || _temporarilyHidden == hidden) return;
        _temporarilyHidden = hidden;

        if (hidden)
        {
            UninstallWindowHooks();
            HideWindowOnly();
            _trackTimer.Stop();
        }
        else if (_scope.IsLocked)
        {
            EnsureWindowCreated();
            if (_scope.Mode == RemoteShareScopeMode.LockedWindow)
                InstallWindowHooks(_targetHwnd);
            SyncGeometryAndTopmost();
            _trackTimer.Start();
        }
    }

    private void InstallWindowHooks(IntPtr targetHwnd)
    {
        UninstallWindowHooks();
        if (targetHwnd == IntPtr.Zero) return;

        uint tid = GetWindowThreadProcessId(targetHwnd, out uint pid);
        if (pid == 0 || tid == 0) return;

        const uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
        _objectEventHook = SetWinEventHook(EVENT_OBJECT_DESTROY, EVENT_OBJECT_LOCATIONCHANGE, IntPtr.Zero, _winEventCallback, pid, tid, flags);
        _minimizeEventHook = SetWinEventHook(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND, IntPtr.Zero, _winEventCallback, pid, tid, flags);
    }

    private void UninstallWindowHooks()
    {
        if (_objectEventHook != IntPtr.Zero)
        {
            try { UnhookWinEvent(_objectEventHook); } catch { }
            _objectEventHook = IntPtr.Zero;
        }
        if (_minimizeEventHook != IntPtr.Zero)
        {
            try { UnhookWinEvent(_minimizeEventHook); } catch { }
            _minimizeEventHook = IntPtr.Zero;
        }
    }

    private void OnTargetWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_disposed || _temporarilyHidden || _hwnd == IntPtr.Zero || hwnd != _targetHwnd || idObject != OBJID_WINDOW)
            return;

        switch (eventType)
        {
            case EVENT_OBJECT_HIDE:
            case EVENT_OBJECT_DESTROY:
            case EVENT_SYSTEM_MINIMIZESTART:
                HideWindowOnly();
                break;

            case EVENT_OBJECT_LOCATIONCHANGE:
            case EVENT_OBJECT_SHOW:
            case EVENT_SYSTEM_MINIMIZEEND:
                FastSyncLockedWindowBounds();
                break;
        }
    }

    private void FastSyncLockedWindowBounds()
    {
        if (_hwnd == IntPtr.Zero || _targetHwnd == IntPtr.Zero)
            return;

        if (!Win32TopmostWindow.IsVisibleAndNotMinimized(_targetHwnd))
        {
            HideWindowOnly();
            return;
        }

        if (!Win32TopmostWindow.TryGetVisualBoundsPx(_targetHwnd, out var rect) || rect.Width < 16 || rect.Height < 16)
        {
            HideWindowOnly();
            return;
        }

        bool sizeChanged = rect.Width != _lastAppliedRect.Width || rect.Height != _lastAppliedRect.Height;
        bool moved = rect.Left != _lastAppliedRect.Left || rect.Top != _lastAppliedRect.Top;

        if (!_isHiddenByOverlay && !sizeChanged && !moved)
            return;

        var nextRect = new Rectangle(rect.Left, rect.Top, rect.Width, rect.Height);
        if (!_isHiddenByOverlay && !sizeChanged)
        {
            // Synchronous atomic move on our own overlay HWND stays VSync-locked to the dragged window
            SetWindowPos(_hwnd, IntPtr.Zero, rect.Left, rect.Top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            _lastAppliedRect = nextRect;
            return;
        }

        ApplyHollowFrameRegion(_hwnd, rect.Width, rect.Height);
        uint flags = SWP_NOACTIVATE | SWP_NOOWNERZORDER | (_isHiddenByOverlay ? SWP_SHOWWINDOW : 0u);
        SetWindowPos(_hwnd, HWND_TOPMOST, rect.Left, rect.Top, rect.Width, rect.Height, flags);
        InvalidateRect(_hwnd, IntPtr.Zero, true);
        _lastAppliedRect = nextRect;
        _isHiddenByOverlay = false;
    }

    private void EnsureWindowCreated()
    {
        if (_hwnd != IntPtr.Zero) return;

        var initial = ResolveTargetRect();
        bool hasInitial = !initial.IsEmpty && initial.Width >= 16 && initial.Height >= 16;
        var rect = hasInitial ? initial : new Rectangle(0, 0, 100, 100);

        IntPtr hInstance = EnsureClassRegistered();
        IntPtr hwnd = CreateWindowExW(
            BorderExStyle,
            BorderClassName,
            string.Empty,
            WS_POPUP,
            rect.Left,
            rect.Top,
            Math.Max(16, rect.Width),
            Math.Max(16, rect.Height),
            IntPtr.Zero,
            IntPtr.Zero,
            hInstance,
            IntPtr.Zero);

        if (hwnd == IntPtr.Zero)
            return;

        SetLayeredWindowAttributes(hwnd, 0, 0, LWA_ALPHA);
        ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        SetWindowPos(hwnd, HWND_TOPMOST, rect.Left, rect.Top, rect.Width, rect.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_ASYNCWINDOWPOS);

        if (!Win32ScreenCapture.TrySetExcludeFromCapture(hwnd, true))
        {
            AppLogger.LogError(
                "RemoteShareBorderOverlayManager.ExcludeVerify",
                new InvalidOperationException($"TrySetExcludeFromCapture failed (Build={Win32ScreenCapture.GetOsBuildNumber()}, LastErr={Marshal.GetLastWin32Error()})."));
            DestroyWindow(hwnd);
            return;
        }

        ApplyHollowFrameRegion(hwnd, rect.Width, rect.Height);
        Win32ScreenCapture.FlushDwmFrame();
        SetLayeredWindowAttributes(hwnd, 0, VisibleAlpha, LWA_ALPHA);

        _hwnd = hwnd;
        if (!hasInitial)
        {
            ShowWindow(hwnd, SW_HIDE);
            _lastAppliedRect = Rectangle.Empty;
            _isHiddenByOverlay = true;
        }
        else
        {
            _lastAppliedRect = rect;
            _isHiddenByOverlay = false;
        }
    }

    private void SyncGeometryAndTopmost()
    {
        if (_disposed || _temporarilyHidden || !_scope.IsLocked || _hwnd == IntPtr.Zero)
            return;

        var target = ResolveTargetRect();
        if (target.IsEmpty || target.Width < 16 || target.Height < 16)
        {
            HideWindowOnly();
            return;
        }

        bool sizeChanged = target.Width != _lastAppliedRect.Width || target.Height != _lastAppliedRect.Height;
        bool moved = target.Left != _lastAppliedRect.Left || target.Top != _lastAppliedRect.Top;

        if (_isHiddenByOverlay || sizeChanged || moved)
        {
            if (sizeChanged || _isHiddenByOverlay)
                ApplyHollowFrameRegion(_hwnd, target.Width, target.Height);

            uint flags = SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS | (_isHiddenByOverlay ? SWP_SHOWWINDOW : 0u);
            SetWindowPos(_hwnd, HWND_TOPMOST, target.Left, target.Top, target.Width, target.Height, flags);
            if (sizeChanged || _isHiddenByOverlay)
                InvalidateRect(_hwnd, IntPtr.Zero, true);
            _lastAppliedRect = target;
            _isHiddenByOverlay = false;
        }
        else
        {
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
        }
    }

    private Rectangle ResolveTargetRect()
    {
        if (_scope.Mode == RemoteShareScopeMode.LockedWindow)
        {
            var snap = RemoteShareScopeHelper.QueryWindowBounds(new IntPtr(_scope.WindowHwnd));
            return snap.State == RemoteLockedWindowState.Available ? snap.ScreenRectPx : Rectangle.Empty;
        }

        if (_scope.Mode == RemoteShareScopeMode.FixedRegion)
        {
            return new Rectangle(_scope.RegionLeft, _scope.RegionTop, Math.Max(64, _scope.RegionWidth), Math.Max(64, _scope.RegionHeight));
        }

        return Rectangle.Empty;
    }

    private void HideWindowOnly()
    {
        if (_hwnd != IntPtr.Zero && !_isHiddenByOverlay)
        {
            ShowWindow(_hwnd, SW_HIDE);
            _isHiddenByOverlay = true;
        }
    }

    private void HideAndDestroy()
    {
        UninstallWindowHooks();
        _trackTimer.Stop();
        if (_hwnd != IntPtr.Zero)
        {
            try { DestroyWindow(_hwnd); } catch { }
            _hwnd = IntPtr.Zero;
        }
        _targetHwnd = IntPtr.Zero;
        _lastAppliedRect = Rectangle.Empty;
        _isHiddenByOverlay = false;
    }

    private static void ApplyHollowFrameRegion(IntPtr hwnd, int w, int h)
    {
        int t = Math.Min(BorderThicknessPx, Math.Min(w, h) / 4);
        if (t <= 0) return;

        IntPtr outer = CreateRectRgn(0, 0, w, h);
        IntPtr inner = CreateRectRgn(t, t, Math.Max(t, w - t), Math.Max(t, h - t));
        if (outer != IntPtr.Zero && inner != IntPtr.Zero)
        {
            CombineRgn(outer, outer, inner, RGN_DIFF);
            DeleteObject(inner);
            if (SetWindowRgn(hwnd, outer, true) == 0)
                DeleteObject(outer);
            return;
        }
        if (outer != IntPtr.Zero) DeleteObject(outer);
        if (inner != IntPtr.Zero) DeleteObject(inner);
    }

    private static IntPtr EnsureClassRegistered()
    {
        lock (ClassLock)
        {
            IntPtr hInstance = GetModuleHandleW(null);
            if (_orangeBrush == IntPtr.Zero)
                _orangeBrush = CreateSolidBrush(BorderColorRef);

            if (_classRegistered)
                return hInstance;

            var wc = new WNDCLASSEXW
            {
                cbSize = Marshal.SizeOf<WNDCLASSEXW>(),
                style = 0,
                lpfnWndProc = BorderWndProcDelegate,
                hInstance = hInstance,
                hCursor = IntPtr.Zero,
                hbrBackground = _orangeBrush,
                lpszClassName = BorderClassName
            };

            ushort atom = RegisterClassExW(ref wc);
            if (atom != 0 || Marshal.GetLastWin32Error() == ErrorClassAlreadyExists)
                _classRegistered = true;

            return hInstance;
        }
    }

    private static IntPtr BorderWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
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
                if (hdc != IntPtr.Zero && _orangeBrush != IntPtr.Zero)
                    FillRect(hdc, ref ps.rcPaint, _orangeBrush);
                EndPaint(hwnd, ref ps);
                return IntPtr.Zero;
            }
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        HideAndDestroy();
    }
}
