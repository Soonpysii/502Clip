using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Deep controller enabling PowerToys-style Always-On-Top by dragging any external window onto 502Clip.
/// Manages Win32 MOVESIZE hooks, magnetic drop-zone detection, and 2px orange DWM border overlays.
/// </summary>
public sealed class WindowPinDropController : IDisposable
{
    private const int DropHaloPx = 16;

    private readonly Window _hostWindow;
    private readonly WindowPinService _pinService;
    private readonly IAppSettingsStore _settingsStore;
    private readonly DispatcherTimer _dragHoverTimer;
    private readonly DispatcherTimer _borderSyncTimer;
    private readonly Dictionary<nint, PinnedWindowBorderOverlay> _overlays = new();

    private IntPtr _ownHwnd;
    private IntPtr _moveHookHandle;
    private Win32WindowHook.WinEventDelegate? _moveHookDelegate;
    private IntPtr _locationHookHandle;
    private Win32WindowHook.WinEventDelegate? _locationHookDelegate;

    private IntPtr _draggingForeignHwnd;
    private bool _isDropHoverActive;

    public bool IsDraggingForeignWindow => _draggingForeignHwnd != IntPtr.Zero;

    public event EventHandler<(bool IsHovering, string HintText)>? DropHoverChanged;
    public event EventHandler<string>? FeedbackToastRequested;
    public event EventHandler<int>? PinnedCountChanged;

    public WindowPinDropController(
        Window hostWindow,
        WindowPinService pinService,
        IAppSettingsStore settingsStore)
    {
        _hostWindow = hostWindow;
        _pinService = pinService;
        _settingsStore = settingsStore;

        _dragHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _dragHoverTimer.Tick += OnDragHoverTick;

        // Low-frequency housekeeping fallback (closed/minimized windows); live drag movement is driven at native 0ms via EVENT_OBJECT_LOCATIONCHANGE
        _borderSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _borderSyncTimer.Tick += OnBorderSyncTick;

        _pinService.PinnedWindowsChanged += (_, _) => _hostWindow.Dispatcher.BeginInvoke(SyncOverlaysAndCount);
        _settingsStore.SettingsChanged += (_, _) => _hostWindow.Dispatcher.BeginInvoke(SyncOverlaysAndCount);
    }

    public void Start(IntPtr ownHwnd)
    {
        _ownHwnd = ownHwnd;
        if (_moveHookHandle != IntPtr.Zero) return;

        _moveHookDelegate = OnMoveSizeWinEvent;
        _moveHookHandle = Win32WindowHook.SetWinEventHook(
            Win32TopmostWindow.EVENT_SYSTEM_MOVESIZESTART,
            Win32TopmostWindow.EVENT_SYSTEM_MOVESIZEEND,
            IntPtr.Zero,
            _moveHookDelegate,
            0,
            0,
            Win32WindowHook.WINEVENT_OUTOFCONTEXT | Win32WindowHook.WINEVENT_SKIPOWNPROCESS);
    }

    public void ToggleCurrentForegroundWindow()
    {
        var fg = Win32TopmostWindow.GetRootWindow(Win32WindowHook.GetForegroundWindow());
        if (fg == IntPtr.Zero || fg == _ownHwnd)
        {
            FeedbackToastRequested?.Invoke(this, AppLocalization.T("Str_ToastPinNeedTarget"));
            return;
        }

        ExecuteToggle(fg, avoidHostOverlap: false);
    }

    public void UnpinAll()
    {
        _pinService.PruneClosedWindows();
        var pinned = _pinService.GetPinnedWindows();
        if (pinned.Count == 0)
        {
            SyncOverlaysAndCount();
            return;
        }

        _pinService.UnpinAll();
        SyncOverlaysAndCount();

        FeedbackToastRequested?.Invoke(
            this,
            pinned.Count == 1
                ? AppLocalization.F("Str_ToastUnpinnedWindow", pinned[0].Title)
                : AppLocalization.F("Str_ToastUnpinnedAll", pinned.Count));
    }

    private void OnMoveSizeWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (hwnd == IntPtr.Zero) return;
        var rootHwnd = Win32TopmostWindow.GetRootWindow(hwnd);
        if (rootHwnd == IntPtr.Zero || rootHwnd == _ownHwnd) return;

        if (eventType == Win32TopmostWindow.EVENT_SYSTEM_MOVESIZESTART)
        {
            if (Win32WindowHook.IsIgnoredSystemShellWindow(rootHwnd))
                return;

            _hostWindow.Dispatcher.BeginInvoke(() =>
            {
                _draggingForeignHwnd = rootHwnd;
                _dragHoverTimer.Start();
            });
        }
        else if (eventType == Win32TopmostWindow.EVENT_SYSTEM_MOVESIZEEND)
        {
            _hostWindow.Dispatcher.BeginInvoke(() =>
            {
                var droppedHwnd = _draggingForeignHwnd != IntPtr.Zero ? _draggingForeignHwnd : rootHwnd;
                bool wasHovering = _isDropHoverActive || IsCursorOverHostWindow();

                _draggingForeignHwnd = IntPtr.Zero;
                _dragHoverTimer.Stop();
                SetDropHoverState(false, string.Empty);

                if (wasHovering && droppedHwnd != IntPtr.Zero && droppedHwnd != _ownHwnd)
                {
                    ExecuteToggle(droppedHwnd, avoidHostOverlap: true);
                }
            });
        }
    }

    private void OnDragHoverTick(object? sender, EventArgs e)
    {
        if (_draggingForeignHwnd == IntPtr.Zero)
        {
            _dragHoverTimer.Stop();
            SetDropHoverState(false, string.Empty);
            return;
        }

        if (IsCursorOverHostWindow())
        {
            var label = _pinService.GetDisplayLabel(_draggingForeignHwnd);
            bool alreadyPinned = _pinService.IsPinned(_draggingForeignHwnd);
            var hint = alreadyPinned
                ? AppLocalization.F("Str_DropHintUnpin", label)
                : AppLocalization.F("Str_DropHintPin", label);
            SetDropHoverState(true, hint);
        }
        else
        {
            SetDropHoverState(false, string.Empty);
        }
    }

    private void SetDropHoverState(bool hovering, string hintText)
    {
        if (_isDropHoverActive == hovering && !hovering)
            return;

        _isDropHoverActive = hovering;
        DropHoverChanged?.Invoke(this, (hovering, hintText));
    }

    private bool IsCursorOverHostWindow()
    {
        if (!_hostWindow.IsVisible || _ownHwnd == IntPtr.Zero || !Win32WindowStyles.GetCursorPos(out var pt))
            return false;

        if (Win32TopmostWindow.TryGetVisualBoundsPx(_ownHwnd, out var hostRect))
        {
            return pt.X >= hostRect.Left - DropHaloPx &&
                   pt.X <= hostRect.Right + DropHaloPx &&
                   pt.Y >= hostRect.Top - DropHaloPx &&
                   pt.Y <= hostRect.Bottom + DropHaloPx;
        }

        var dpi = VisualTreeHelper.GetDpi(_hostWindow);
        double leftPx = _hostWindow.Left * dpi.DpiScaleX;
        double topPx = _hostWindow.Top * dpi.DpiScaleY;
        double rightPx = (_hostWindow.Left + _hostWindow.Width) * dpi.DpiScaleX;
        double bottomPx = (_hostWindow.Top + _hostWindow.Height) * dpi.DpiScaleY;

        return pt.X >= leftPx - DropHaloPx &&
               pt.X <= rightPx + DropHaloPx &&
               pt.Y >= topPx - DropHaloPx &&
               pt.Y <= bottomPx + DropHaloPx;
    }

    private void ExecuteToggle(IntPtr targetHwnd, bool avoidHostOverlap)
    {
        var (result, info) = _pinService.TogglePin(targetHwnd, _ownHwnd);
        int shadowPx = (int)Math.Round(EdgeDockBehavior.OuterShadowMargin * VisualTreeHelper.GetDpi(_hostWindow).DpiScaleX);

        switch (result)
        {
            case WindowPinResult.Pinned when info is not null:
                if (avoidHostOverlap && _ownHwnd != IntPtr.Zero)
                {
                    Win32TopmostWindow.PositionWindowAvoidingHost(targetHwnd, _ownHwnd, hostOuterShadowPx: shadowPx);
                    Win32TopmostWindow.EnsureWindowOnTop(_ownHwnd);
                    SyncOverlaysAndCount();
                }
                FeedbackToastRequested?.Invoke(this, AppLocalization.F("Str_ToastPinnedWindow", info.Title));
                break;

            case WindowPinResult.Unpinned when info is not null:
                if (avoidHostOverlap && _ownHwnd != IntPtr.Zero)
                {
                    Win32TopmostWindow.PositionWindowAvoidingHost(targetHwnd, _ownHwnd, hostOuterShadowPx: shadowPx);
                }
                FeedbackToastRequested?.Invoke(this, AppLocalization.F("Str_ToastUnpinnedWindow", info.Title));
                break;

            case WindowPinResult.AccessDenied:
                FeedbackToastRequested?.Invoke(this, AppLocalization.T("Str_ToastPinAdminRequired"));
                break;
        }
    }

    private void SyncOverlaysAndCount()
    {
        _pinService.PruneClosedWindows();
        var pinned = _pinService.GetPinnedWindows();
        var activeHandles = new HashSet<nint>(pinned.Select(p => p.Handle));

        // Close overlays for windows no longer pinned
        var staleHandles = _overlays.Keys.Where(h => !activeHandles.Contains(h)).ToList();
        foreach (var h in staleHandles)
        {
            _overlays[h].Close();
            _overlays.Remove(h);
        }

        // Create/sync overlays for currently pinned windows
        bool showBorder = _settingsStore.Current.ShowTopmostBorder;
        bool createdAnyOverlay = false;
        foreach (var info in pinned)
        {
            if (!_overlays.TryGetValue(info.Handle, out var overlay))
            {
                overlay = new PinnedWindowBorderOverlay();
                _overlays[info.Handle] = overlay;
                createdAnyOverlay = true;
            }
            overlay.SyncToTarget(info.Handle, showBorder);
        }

        // Keep 502Clip independently floating above newly created border overlays
        if (createdAnyOverlay && _ownHwnd != IntPtr.Zero && _hostWindow.IsVisible)
            Win32TopmostWindow.EnsureWindowOnTop(_ownHwnd);

        if (pinned.Count > 0)
        {
            EnsureLocationHookInstalled();
            _borderSyncTimer.Start();
        }
        else
        {
            UnhookLocationHook();
            _borderSyncTimer.Stop();
        }

        PinnedCountChanged?.Invoke(this, pinned.Count);
    }

    private void EnsureLocationHookInstalled()
    {
        if (_locationHookHandle != IntPtr.Zero) return;

        _locationHookDelegate = OnLocationChangeWinEvent;
        _locationHookHandle = Win32WindowHook.SetWinEventHook(
            Win32TopmostWindow.EVENT_OBJECT_LOCATIONCHANGE,
            Win32TopmostWindow.EVENT_OBJECT_LOCATIONCHANGE,
            IntPtr.Zero,
            _locationHookDelegate,
            0,
            0,
            Win32WindowHook.WINEVENT_OUTOFCONTEXT | Win32WindowHook.WINEVENT_SKIPOWNPROCESS);
    }

    private void UnhookLocationHook()
    {
        if (_locationHookHandle != IntPtr.Zero)
        {
            Win32WindowHook.UnhookWinEvent(_locationHookHandle);
            _locationHookHandle = IntPtr.Zero;
        }
        _locationHookDelegate = null;
    }

    private void OnLocationChangeWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        // Only handle top-level window moves/resizes for currently pinned windows (runs directly on UI thread, 0ms latency)
        if (idObject != Win32TopmostWindow.OBJID_WINDOW || idChild != 0 || hwnd == IntPtr.Zero)
            return;

        if (_overlays.TryGetValue(hwnd, out var overlay))
        {
            overlay.SyncToTarget(hwnd, _settingsStore.Current.ShowTopmostBorder);
        }
    }

    private void OnBorderSyncTick(object? sender, EventArgs e)
    {
        if (_pinService.PruneClosedWindows() > 0)
        {
            SyncOverlaysAndCount();
            return;
        }

        bool showBorder = _settingsStore.Current.ShowTopmostBorder;
        foreach (var (hwnd, overlay) in _overlays)
        {
            overlay.SyncToTarget(hwnd, showBorder);
        }
    }

    public void Dispose()
    {
        _dragHoverTimer.Stop();
        _borderSyncTimer.Stop();
        UnhookLocationHook();

        if (_moveHookHandle != IntPtr.Zero)
        {
            Win32WindowHook.UnhookWinEvent(_moveHookHandle);
            _moveHookHandle = IntPtr.Zero;
        }
        _moveHookDelegate = null;

        foreach (var overlay in _overlays.Values)
        {
            try { overlay.Close(); } catch { }
        }
        _overlays.Clear();

        if (_settingsStore.Current.UnpinWindowsOnExit)
        {
            _pinService.UnpinAll();
        }
    }
}
