using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;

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

        _borderSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(55) };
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
            FeedbackToastRequested?.Invoke(this, "请先切换到需要置顶的目标窗口");
            return;
        }

        ExecuteToggle(fg);
    }

    public void UnpinAll()
    {
        _pinService.UnpinAll();
        SyncOverlaysAndCount();
        FeedbackToastRequested?.Invoke(this, "已取消全部窗口置顶");
    }

    public ContextMenu BuildPinnedWindowsMenu(Action<bool> onOpenStateChanged)
    {
        _pinService.PruneClosedWindows();
        var pinned = _pinService.GetPinnedWindows();

        var menu = new ContextMenu();
        menu.Opened += (_, _) => onOpenStateChanged(true);
        menu.Closed += (_, _) => onOpenStateChanged(false);

        if (pinned.Count == 0)
        {
            menu.Items.Add(new MenuItem
            {
                Header = "将任意窗口拖到 502Clip 上即可置顶",
                IsEnabled = false
            });
            return menu;
        }

        var header = new MenuItem
        {
            Header = $"当前已置顶 {pinned.Count} 个窗口（点击取消置顶）",
            IsEnabled = false
        };
        menu.Items.Add(header);
        menu.Items.Add(new Separator());

        foreach (var info in pinned)
        {
            var target = info;
            var item = new MenuItem { Header = $"📌 {target.Title}" };
            item.Click += (_, _) =>
            {
                _pinService.Unpin(target.Handle);
                FeedbackToastRequested?.Invoke(this, $"已取消置顶「{target.Title}」");
            };
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        var clearAll = new MenuItem { Header = "取消全部窗口置顶" };
        clearAll.Click += (_, _) => UnpinAll();
        menu.Items.Add(clearAll);

        menu.Placement = PlacementMode.Bottom;
        return menu;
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
                    ExecuteToggle(droppedHwnd);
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
                ? $"松开取消置顶 · {label}"
                : $"松开即可置顶 · {label}";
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

    private void ExecuteToggle(IntPtr targetHwnd)
    {
        var (result, info) = _pinService.TogglePin(targetHwnd, _ownHwnd);
        switch (result)
        {
            case WindowPinResult.Pinned when info is not null:
                FeedbackToastRequested?.Invoke(this, $"已置顶「{info.Title}」📌");
                break;

            case WindowPinResult.Unpinned when info is not null:
                FeedbackToastRequested?.Invoke(this, $"已取消置顶「{info.Title}」");
                break;

            case WindowPinResult.AccessDenied:
                FeedbackToastRequested?.Invoke(this, "目标为管理员权限窗口，请以管理员运行 502Clip");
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
            _borderSyncTimer.Start();
        else
            _borderSyncTimer.Stop();

        PinnedCountChanged?.Invoke(this, pinned.Count);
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
