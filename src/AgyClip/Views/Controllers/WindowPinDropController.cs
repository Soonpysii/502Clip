using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Deep controller enabling PowerToys-style Always-On-Top by dragging any external window onto 502Clip.
/// Uses per-window scoped EVENT_OBJECT_LOCATIONCHANGE hooks, pooled border overlays, and async SetWindowPos
/// to ensure 144Hz border tracking with zero cross-process deadlocks or re-entrancy hangs.
/// </summary>
public sealed class WindowPinDropController : IDisposable
{
    private const int DropHaloPx = 16;
    private const int MaxPooledOverlays = 4;

    private readonly Window _hostWindow;
    private readonly WindowPinService _pinService;
    private readonly IAppSettingsStore _settingsStore;
    private readonly DispatcherTimer _dragHoverTimer;
    private readonly DispatcherTimer _borderSyncTimer;
    private readonly Dictionary<nint, PinnedWindowBorderOverlay> _overlays = new();
    private readonly Dictionary<nint, IntPtr> _locationHooks = new();
    private readonly Stack<PinnedWindowBorderOverlay> _overlayPool = new();

    private IntPtr _ownHwnd;
    private IntPtr _moveHookHandle;
    private Win32WindowHook.WinEventDelegate? _moveHookDelegate;
    private Win32WindowHook.WinEventDelegate? _locationHookDelegate;

    private IntPtr _draggingForeignHwnd;
    private string _draggingLabel = string.Empty;
    private bool _isDropHoverActive;
    private bool _isSyncingOverlays;
    private bool _isDisposed;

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

        // Low-frequency housekeeping fallback (closed/minimized windows); live drag movement is driven at 0ms via per-window hooks
        _borderSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _borderSyncTimer.Tick += OnBorderSyncTick;

        _locationHookDelegate = OnLocationChangeWinEvent;

        _pinService.PinnedWindowsChanged += (_, _) => QueueSyncOverlaysAndCount();
        _settingsStore.SettingsChanged += (_, _) => QueueSyncOverlaysAndCount();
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
        if (_isDisposed || hwnd == IntPtr.Zero) return;
        var rootHwnd = Win32TopmostWindow.GetRootWindow(hwnd);
        if (rootHwnd == IntPtr.Zero || rootHwnd == _ownHwnd) return;

        if (eventType == Win32TopmostWindow.EVENT_SYSTEM_MOVESIZESTART)
        {
            if (Win32WindowHook.IsIgnoredSystemShellWindow(rootHwnd))
                return;

            _hostWindow.Dispatcher.BeginInvoke(() =>
            {
                if (_isDisposed) return;
                _draggingForeignHwnd = rootHwnd;
                _draggingLabel = _pinService.GetDisplayLabel(rootHwnd);
                _dragHoverTimer.Start();
            });
        }
        else if (eventType == Win32TopmostWindow.EVENT_SYSTEM_MOVESIZEEND)
        {
            _hostWindow.Dispatcher.BeginInvoke(() =>
            {
                if (_isDisposed) return;
                var droppedHwnd = _draggingForeignHwnd != IntPtr.Zero ? _draggingForeignHwnd : rootHwnd;
                bool wasHovering = _isDropHoverActive || IsCursorOverHostWindow();

                ClearDragHoverState();

                if (wasHovering && droppedHwnd != IntPtr.Zero && droppedHwnd != _ownHwnd)
                {
                    ExecuteToggle(droppedHwnd, avoidHostOverlap: true);
                }
            });
        }
    }

    private void ClearDragHoverState()
    {
        _draggingForeignHwnd = IntPtr.Zero;
        _draggingLabel = string.Empty;
        _dragHoverTimer.Stop();
        SetDropHoverState(false, string.Empty);
    }

    private void OnDragHoverTick(object? sender, EventArgs e)
    {
        // Auto-recover if Windows missed EVENT_SYSTEM_MOVESIZEEND and mouse button is already up
        if (_draggingForeignHwnd == IntPtr.Zero || !Win32TopmostWindow.IsLeftMouseButtonDown())
        {
            ClearDragHoverState();
            return;
        }

        if (IsCursorOverHostWindow())
        {
            var label = string.IsNullOrEmpty(_draggingLabel)
                ? _pinService.GetDisplayLabel(_draggingForeignHwnd)
                : _draggingLabel;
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

    private void QueueSyncOverlaysAndCount()
    {
        if (_isDisposed) return;
        _hostWindow.Dispatcher.BeginInvoke(SyncOverlaysAndCount);
    }

    private void SyncOverlaysAndCount()
    {
        if (_isDisposed || _isSyncingOverlays) return;
        _isSyncingOverlays = true;

        try
        {
            _pinService.PruneClosedWindows();
            var pinned = _pinService.GetPinnedWindows();
            var activeHandles = new HashSet<nint>(pinned.Select(p => p.Handle));

            // Detach and pool overlays for windows no longer pinned (zero WPF HWND close/recreate thrash)
            var staleHandles = _overlays.Keys.Where(h => !activeHandles.Contains(h)).ToList();
            foreach (var h in staleHandles)
            {
                UnhookLocationHookFor(h);
                if (_overlays.Remove(h, out var overlay))
                {
                    overlay.DetachAndHide();
                    if (_overlayPool.Count < MaxPooledOverlays)
                        _overlayPool.Push(overlay);
                    else
                        overlay.Close();
                }
            }

            // Acquire/sync overlays and install per-window scoped location hooks
            bool showBorder = _settingsStore.Current.ShowTopmostBorder;
            bool activatedAnyOverlay = false;
            foreach (var info in pinned)
            {
                if (!_overlays.TryGetValue(info.Handle, out var overlay))
                {
                    overlay = _overlayPool.Count > 0
                        ? _overlayPool.Pop()
                        : new PinnedWindowBorderOverlay();
                    _overlays[info.Handle] = overlay;
                    activatedAnyOverlay = true;
                }

                overlay.SyncToTarget(info.Handle, showBorder);
                EnsureLocationHookFor(info.Handle);
            }

            if (activatedAnyOverlay && _ownHwnd != IntPtr.Zero && _hostWindow.IsVisible)
                Win32TopmostWindow.EnsureWindowOnTop(_ownHwnd);

            if (pinned.Count > 0)
                _borderSyncTimer.Start();
            else
                _borderSyncTimer.Stop();

            PinnedCountChanged?.Invoke(this, pinned.Count);
        }
        finally
        {
            _isSyncingOverlays = false;
        }
    }

    private void EnsureLocationHookFor(nint targetHwnd)
    {
        if (_locationHooks.ContainsKey(targetHwnd) || _locationHookDelegate is null)
            return;

        uint tid = Win32WindowHook.GetWindowThreadProcessId((IntPtr)targetHwnd, out uint pid);
        if (pid == 0 || tid == 0)
            return;

        // Scoped ONLY to this pinned window's process & thread — eliminates system-wide WinEvent flooding
        var hook = Win32WindowHook.SetWinEventHook(
            Win32TopmostWindow.EVENT_OBJECT_LOCATIONCHANGE,
            Win32TopmostWindow.EVENT_OBJECT_LOCATIONCHANGE,
            IntPtr.Zero,
            _locationHookDelegate,
            pid,
            tid,
            Win32WindowHook.WINEVENT_OUTOFCONTEXT | Win32WindowHook.WINEVENT_SKIPOWNPROCESS);

        if (hook != IntPtr.Zero)
            _locationHooks[targetHwnd] = hook;
    }

    private void UnhookLocationHookFor(nint targetHwnd)
    {
        if (_locationHooks.Remove(targetHwnd, out var hook) && hook != IntPtr.Zero)
        {
            Win32WindowHook.UnhookWinEvent(hook);
        }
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
        // Pure Win32 fast path: never re-enter WPF Show/Hide/Close during a WinEvent callback
        if (_isDisposed || _isSyncingOverlays || idObject != Win32TopmostWindow.OBJID_WINDOW || idChild != 0 || hwnd == IntPtr.Zero)
            return;

        if (_settingsStore.Current.ShowTopmostBorder && _overlays.TryGetValue(hwnd, out var overlay))
        {
            overlay.FastMoveIfVisible(hwnd);
        }
    }

    private void OnBorderSyncTick(object? sender, EventArgs e)
    {
        if (_isDisposed || _isSyncingOverlays) return;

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
        if (_isDisposed) return;
        _isDisposed = true;

        _dragHoverTimer.Stop();
        _borderSyncTimer.Stop();

        foreach (var hook in _locationHooks.Values)
        {
            if (hook != IntPtr.Zero)
                Win32WindowHook.UnhookWinEvent(hook);
        }
        _locationHooks.Clear();

        if (_moveHookHandle != IntPtr.Zero)
        {
            Win32WindowHook.UnhookWinEvent(_moveHookHandle);
            _moveHookHandle = IntPtr.Zero;
        }
        _moveHookDelegate = null;
        _locationHookDelegate = null;

        foreach (var overlay in _overlays.Values)
        {
            try { overlay.Close(); } catch { }
        }
        _overlays.Clear();

        while (_overlayPool.Count > 0)
        {
            try { _overlayPool.Pop().Close(); } catch { }
        }

        if (_settingsStore.Current.UnpinWindowsOnExit)
        {
            _pinService.UnpinAll();
        }
    }
}
