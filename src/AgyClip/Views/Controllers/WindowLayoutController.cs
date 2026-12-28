using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AgyClip.Models;
using AgyClip.Services;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Deep controller owning display-mode sizing, screen-safe initial placement, resizing,
/// per-mode geometry persistence, and automatic per-app fullscreen placement & strip-orientation memory
/// for Horizontal and Vertical strip modes via IAppSettingsStore.
/// </summary>
public sealed class WindowLayoutController : IDisposable
{
    public const double CompactHorizontalHeight = 46.0;
    public const double CompactVerticalWidth = 100.0;
    public const double MinCompactHorizontalWidth = 310.0;
    public const double MinCompactVerticalHeight = 200.0;

    private readonly Window _window;
    private readonly IAppSettingsStore _settingsStore;
    private readonly ForegroundTrackerService? _foregroundTracker;
    private readonly Func<(WindowDisplayMode Mode, bool IsInteractionBusy)>? _stateProvider;
    private readonly Action<WindowDisplayMode>? _onAutoSwitchStripMode;

    public bool IsResizing { get; private set; }
    public event EventHandler? StripPlacementMemoryChanged;

    public WindowLayoutController(
        Window window,
        IAppSettingsStore settingsStore,
        ForegroundTrackerService? foregroundTracker = null,
        Func<(WindowDisplayMode Mode, bool IsInteractionBusy)>? stateProvider = null,
        Action<WindowDisplayMode>? onAutoSwitchStripMode = null)
    {
        _window = window;
        _settingsStore = settingsStore;
        _foregroundTracker = foregroundTracker;
        _stateProvider = stateProvider;
        _onAutoSwitchStripMode = onAutoSwitchStripMode;

        if (_foregroundTracker is not null)
            _foregroundTracker.ForegroundStateChanged += OnForegroundStateChanged;
    }

    public void ApplyDimensions(WindowDisplayMode mode)
    {
        var s = _settingsStore.Current;
        var fsPlacement = TryResolveActiveFullscreenPlacement(mode);
        switch (mode)
        {
            case WindowDisplayMode.CompactHorizontal:
                _window.Width = Net48Compat.Clamp(fsPlacement?.Length ?? s.CompactHorizontalWidth, MinCompactHorizontalWidth, 1200);
                _window.Height = CompactHorizontalHeight;
                break;

            case WindowDisplayMode.CompactVertical:
                _window.Width = CompactVerticalWidth;
                _window.Height = Net48Compat.Clamp(fsPlacement?.Length ?? s.CompactVerticalHeight, MinCompactVerticalHeight, 960);
                break;

            default:
                _window.Width = Net48Compat.Clamp(s.WindowWidth, 290, 900);
                _window.Height = Net48Compat.Clamp(s.WindowHeight, 360, 1200);
                break;
        }
    }

    public void PositionForMode(WindowDisplayMode mode, DockEdge standardDockEdge)
    {
        var s = _settingsStore.Current;
        var dpi = VisualTreeHelper.GetDpi(_window);

        if (mode == WindowDisplayMode.CompactHorizontal)
        {
            var fsPlacement = TryResolveActiveFullscreenPlacement(mode);
            if (fsPlacement?.Length is double fsWidth)
                _window.Width = Net48Compat.Clamp(fsWidth, MinCompactHorizontalWidth, 1200);

            var savedX = AppSettingsStore.SanitizeCoord(fsPlacement?.Left ?? s.CompactHorizontalLeft);
            var savedY = AppSettingsStore.SanitizeCoord(fsPlacement?.Top ?? s.CompactHorizontalTop);
            var (x, y) = ComputeScreenSafeCompactPosition(mode, savedX, savedY, dpi);
            MoveWindowTo(x, y, animate: false);
            return;
        }

        if (mode == WindowDisplayMode.CompactVertical)
        {
            var fsPlacement = TryResolveActiveFullscreenPlacement(mode);
            if (fsPlacement?.Length is double fsHeight)
                _window.Height = Net48Compat.Clamp(fsHeight, 200, 960);

            var savedX = AppSettingsStore.SanitizeCoord(fsPlacement?.Left ?? s.CompactVerticalLeft);
            var savedY = AppSettingsStore.SanitizeCoord(fsPlacement?.Top ?? s.CompactVerticalTop);
            var (x, y) = ComputeScreenSafeCompactPosition(mode, savedX, savedY, dpi);
            MoveWindowTo(x, y, animate: false);
            return;
        }

        var stdX = AppSettingsStore.SanitizeCoord(s.LastLeft);
        var stdY = AppSettingsStore.SanitizeCoord(s.LastTop);
        var stdProbe = stdX.HasValue && stdY.HasValue
            ? new System.Windows.Point(stdX.Value + 40, stdY.Value + 40)
            : new System.Windows.Point(100, 100);
        var stdWa = EdgeDockController.GetWorkAreaDipForPoint(stdProbe, dpi.DpiScaleX, dpi.DpiScaleY);

        var target = EdgeDockController.ComputeTargetPosition(
            standardDockEdge,
            stdWa,
            new System.Windows.Size(_window.Width, _window.Height),
            stdX ?? (stdWa.Right - _window.Width - (standardDockEdge == DockEdge.None ? 36 : 0)),
            stdY ?? (stdWa.Top + (stdWa.Height - _window.Height) / 2.0),
            Math.Max(14, s.EdgeStripThickness),
            collapsed: false,
            outerShadowMargin: EdgeDockBehavior.OuterShadowMargin);

        MoveWindowTo(target.X, target.Y, animate: false);
    }

    public void ResizeStandard(double dLeft, double dTop, double dWidth, double dHeight, DockEdge currentEdge)
    {
        IsResizing = true;
        double oldWidth = _window.Width;
        double oldHeight = _window.Height;

        double newWidth = Net48Compat.Clamp(oldWidth + dWidth, 290, 900);
        double newHeight = Net48Compat.Clamp(oldHeight + dHeight, 360, 1200);

        double actualDw = newWidth - oldWidth;
        double actualDh = newHeight - oldHeight;

        if (dLeft != 0)
            _window.Left -= actualDw;
        else if (dWidth != 0 && currentEdge == DockEdge.Right)
            _window.Left -= actualDw;

        if (dTop != 0)
            _window.Top -= actualDh;

        _window.Width = newWidth;
        _window.Height = newHeight;
    }

    public void ResizeHorizontalWidth(double dx)
    {
        IsResizing = true;
        _window.Width = Net48Compat.Clamp(_window.Width + dx, MinCompactHorizontalWidth, 1200);
    }

    public void ResizeVerticalHeight(double dy)
    {
        IsResizing = true;
        _window.Height = Net48Compat.Clamp(_window.Height + dy, MinCompactVerticalHeight, 960);
    }

    public void CompleteResize(WindowDisplayMode mode, bool isCollapsed, string? activeAppKey = null)
    {
        IsResizing = false;
        if (!isCollapsed && mode is WindowDisplayMode.CompactHorizontal or WindowDisplayMode.CompactVertical)
        {
            var dpi = VisualTreeHelper.GetDpi(_window);
            var bounds = new Rect(_window.Left, _window.Top, _window.Width, _window.Height);
            var wa = EdgeDockController.GetWorkAreaDipForPoint(
                new System.Windows.Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2),
                dpi.DpiScaleX, dpi.DpiScaleY);
            var safe = EdgeDockController.ClampInsideWorkArea(bounds, wa);
            if (Math.Abs(safe.X - _window.Left) > 0.5 || Math.Abs(safe.Y - _window.Top) > 0.5)
                MoveWindowTo(safe.X, safe.Y, animate: true);
        }
        SaveGeometry(mode, isCollapsed, autoRememberIfUnremembered: true, activeAppKey: activeAppKey);
    }

    public static bool TryRememberAppStripPlacementIfUnremembered(
        IAppSettingsStore settingsStore,
        string? appKey,
        WindowDisplayMode mode,
        double left,
        double top,
        double length)
    {
        if (HasRememberedAppStripPlacement(settingsStore.Current, appKey))
            return false;

        return TryRememberAppStripPlacement(settingsStore, appKey, mode, left, top, length);
    }

    public static bool TryRememberAppStripPlacement(
        IAppSettingsStore settingsStore,
        string? appKey,
        WindowDisplayMode mode,
        double left,
        double top,
        double length)
    {
        if (mode is not (WindowDisplayMode.CompactHorizontal or WindowDisplayMode.CompactVertical))
            return false;

        if (string.IsNullOrWhiteSpace(appKey) || settingsStore.Current.IsFullscreenPlacementExcluded(appKey))
            return false;

        var placementKey = AppSettings.BuildFullscreenPlacementKey(appKey, mode);
        if (placementKey is null)
            return false;

        var normalizedApp = appKey!.Trim().ToLowerInvariant();
        settingsStore.Update(s =>
        {
            s.FullscreenPreferredStripModes[normalizedApp] = mode;
            s.FullscreenStripPlacements[placementKey] = new AppStripPlacement
            {
                Left = left,
                Top = top,
                Length = length
            };
        });
        return true;
    }

    public static bool TryClearAppStripPlacement(IAppSettingsStore settingsStore, string? appKey)
    {
        if (string.IsNullOrWhiteSpace(appKey))
            return false;

        var normalizedApp = appKey!.Trim().ToLowerInvariant();
        var hKey = AppSettings.BuildFullscreenPlacementKey(normalizedApp, WindowDisplayMode.CompactHorizontal);
        var vKey = AppSettings.BuildFullscreenPlacementKey(normalizedApp, WindowDisplayMode.CompactVertical);

        bool removed = false;
        settingsStore.Update(s =>
        {
            removed |= s.FullscreenPreferredStripModes.Remove(normalizedApp);
            if (hKey is not null) removed |= s.FullscreenStripPlacements.Remove(hKey);
            if (vKey is not null) removed |= s.FullscreenStripPlacements.Remove(vKey);
        });
        return removed;
    }

    public static bool HasRememberedAppStripPlacement(AppSettings settings, string? appKey)
    {
        if (string.IsNullOrWhiteSpace(appKey) || settings.IsFullscreenPlacementExcluded(appKey))
            return false;

        var normalized = appKey!.Trim().ToLowerInvariant();
        if (settings.FullscreenPreferredStripModes.ContainsKey(normalized))
            return true;

        var hKey = AppSettings.BuildFullscreenPlacementKey(normalized, WindowDisplayMode.CompactHorizontal);
        var vKey = AppSettings.BuildFullscreenPlacementKey(normalized, WindowDisplayMode.CompactVertical);
        return (hKey is not null && settings.FullscreenStripPlacements.ContainsKey(hKey)) ||
               (vKey is not null && settings.FullscreenStripPlacements.ContainsKey(vKey));
    }

    public static bool ShouldAutoApplyAppStripPlacement(
        AppSettings settings,
        string? appKey,
        bool isWindowFullScreenOrMaximized)
    {
        if (settings.CompactStripAutoHideAsPet || !isWindowFullScreenOrMaximized)
            return false;

        if (string.IsNullOrWhiteSpace(appKey) || settings.IsFullscreenPlacementExcluded(appKey))
            return false;

        return HasRememberedAppStripPlacement(settings, appKey);
    }

    public bool TryAutoRememberStripPlacementIfUnremembered(string? activeAppKey, WindowDisplayMode mode, bool isCollapsed)
    {
        if (!_window.IsLoaded || isCollapsed || _settingsStore.Current.CompactStripAutoHideAsPet)
            return false;

        if (mode is not (WindowDisplayMode.CompactHorizontal or WindowDisplayMode.CompactVertical))
            return false;

        if (_foregroundTracker is null || !_foregroundTracker.IsForegroundWindowCurrentlyFullScreen())
            return false;

        string? appKey = ResolveTargetAppKey(activeAppKey);
        double length = mode == WindowDisplayMode.CompactHorizontal ? _window.Width : _window.Height;
        bool saved = TryRememberAppStripPlacementIfUnremembered(_settingsStore, appKey, mode, _window.Left, _window.Top, length);
        if (saved)
            StripPlacementMemoryChanged?.Invoke(this, EventArgs.Empty);
        return saved;
    }

    public bool RememberCurrentAppStripPlacement(string? activeAppKey, WindowDisplayMode mode, bool isCollapsed)
    {
        if (!_window.IsLoaded || isCollapsed)
            return false;

        if (mode is not (WindowDisplayMode.CompactHorizontal or WindowDisplayMode.CompactVertical))
            return false;

        string? appKey = ResolveTargetAppKey(activeAppKey);
        double length = mode == WindowDisplayMode.CompactHorizontal ? _window.Width : _window.Height;
        bool saved = TryRememberAppStripPlacement(_settingsStore, appKey, mode, _window.Left, _window.Top, length);
        if (saved)
            StripPlacementMemoryChanged?.Invoke(this, EventArgs.Empty);
        return saved;
    }

    public bool ClearAppStripPlacement(string? activeAppKey)
    {
        string? appKey = ResolveTargetAppKey(activeAppKey);
        bool cleared = TryClearAppStripPlacement(_settingsStore, appKey);
        if (cleared)
            StripPlacementMemoryChanged?.Invoke(this, EventArgs.Empty);
        return cleared;
    }

    private string? ResolveTargetAppKey(string? activeAppKey) =>
        !string.IsNullOrWhiteSpace(activeAppKey) &&
        !string.Equals(activeAppKey, AppProfile.GlobalKey, StringComparison.OrdinalIgnoreCase)
            ? activeAppKey
            : _foregroundTracker?.CurrentApp?.AppKey;

    public void SaveGeometry(WindowDisplayMode mode, bool isCollapsed, bool autoRememberIfUnremembered = false, string? activeAppKey = null)
    {
        if (!_window.IsLoaded)
            return;

        if (mode is WindowDisplayMode.CompactHorizontal or WindowDisplayMode.CompactVertical &&
            (isCollapsed || _settingsStore.Current.CompactStripAutoHideAsPet))
        {
            return;
        }

        double w = _window.Width;
        double h = _window.Height;
        double l = _window.Left;
        double t = _window.Top;

        _settingsStore.Update(s =>
        {
            switch (mode)
            {
                case WindowDisplayMode.CompactHorizontal:
                    s.CompactHorizontalWidth = w;
                    s.CompactHorizontalLeft = l;
                    s.CompactHorizontalTop = t;
                    break;
                case WindowDisplayMode.CompactVertical:
                    s.CompactVerticalHeight = h;
                    s.CompactVerticalLeft = l;
                    s.CompactVerticalTop = t;
                    break;
                default:
                    s.WindowWidth = w;
                    s.WindowHeight = h;
                    if (!isCollapsed)
                    {
                        s.LastLeft = l;
                        s.LastTop = t;
                    }
                    break;
            }
        });

        if (autoRememberIfUnremembered)
            TryAutoRememberStripPlacementIfUnremembered(activeAppKey, mode, isCollapsed);
    }

    private void OnForegroundStateChanged(object? sender, ForegroundWindowState state)
    {
        if (_stateProvider is null)
            return;

        // Edge-docked compact pet mode always has highest priority, and auto-switching only fires when maximized/fullscreen
        if (!ShouldAutoApplyAppStripPlacement(_settingsStore.Current, state.App.AppKey, state.IsFullScreen))
            return;

        _window.Dispatcher.BeginInvoke(() =>
        {
            if (!_window.IsLoaded)
                return;

            if (_foregroundTracker is not null &&
                (!_foregroundTracker.IsCurrentWindowFullScreen ||
                 !string.Equals(_foregroundTracker.CurrentApp?.AppKey, state.App.AppKey, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            var (currentMode, isBusy) = _stateProvider();
            if (isBusy || IsResizing || currentMode is not (WindowDisplayMode.CompactHorizontal or WindowDisplayMode.CompactVertical))
                return;

            var targetMode = ResolveTargetStripMode(state.App.AppKey, currentMode);
            if (targetMode != currentMode && _onAutoSwitchStripMode is not null)
            {
                _onAutoSwitchStripMode(targetMode);
                return;
            }

            TryRestoreFullscreenPlacement(state.App.AppKey, targetMode, animate: _window.IsVisible);
        });
    }

    private WindowDisplayMode ResolveTargetStripMode(string appKey, WindowDisplayMode fallbackMode)
    {
        var normalized = appKey.Trim().ToLowerInvariant();
        if (_settingsStore.Current.FullscreenPreferredStripModes.TryGetValue(normalized, out var preferred) &&
            preferred is WindowDisplayMode.CompactHorizontal or WindowDisplayMode.CompactVertical)
        {
            return preferred;
        }
        return fallbackMode;
    }

    private AppStripPlacement? TryResolveActiveFullscreenPlacement(WindowDisplayMode mode)
    {
        if (mode is not (WindowDisplayMode.CompactHorizontal or WindowDisplayMode.CompactVertical))
            return null;

        if (_foregroundTracker?.CurrentApp is not { } app ||
            _settingsStore.Current.IsFullscreenPlacementExcluded(app.AppKey) ||
            !_foregroundTracker.IsForegroundWindowCurrentlyFullScreen())
        {
            return null;
        }

        var key = AppSettings.BuildFullscreenPlacementKey(app.AppKey, mode);
        if (key is null)
            return null;

        return _settingsStore.Current.FullscreenStripPlacements.TryGetValue(key, out var placement)
            ? placement
            : null;
    }

    private void TryRestoreFullscreenPlacement(string appKey, WindowDisplayMode mode, bool animate)
    {
        if (_settingsStore.Current.IsFullscreenPlacementExcluded(appKey))
            return;

        var key = AppSettings.BuildFullscreenPlacementKey(appKey, mode);
        if (key is null)
            return;

        if (!_settingsStore.Current.FullscreenStripPlacements.TryGetValue(key, out var placement))
            return;

        if (placement.Length is double savedLength)
        {
            if (mode == WindowDisplayMode.CompactHorizontal)
                _window.Width = Net48Compat.Clamp(savedLength, MinCompactHorizontalWidth, 1200);
            else if (mode == WindowDisplayMode.CompactVertical)
                _window.Height = Net48Compat.Clamp(savedLength, MinCompactVerticalHeight, 960);
        }

        var dpi = VisualTreeHelper.GetDpi(_window);
        var (x, y) = ComputeScreenSafeCompactPosition(
            mode,
            AppSettingsStore.SanitizeCoord(placement.Left),
            AppSettingsStore.SanitizeCoord(placement.Top),
            dpi);

        MoveWindowTo(x, y, animate);
    }

    private (double Left, double Top) ComputeScreenSafeCompactPosition(
        WindowDisplayMode mode,
        double? savedX,
        double? savedY,
        DpiScale dpi)
    {
        if (mode == WindowDisplayMode.CompactHorizontal)
        {
            var probe = savedX.HasValue && savedY.HasValue
                ? new System.Windows.Point(savedX.Value + 40, savedY.Value + 20)
                : new System.Windows.Point(100, 100);
            var wa = EdgeDockController.GetWorkAreaDipForPoint(probe, dpi.DpiScaleX, dpi.DpiScaleY);
            double defaultX = _settingsStore.Current.DefaultDockEdge == DockEdge.Left
                ? wa.Left + 24
                : wa.Right - _window.Width - 24;
            double defaultY = wa.Top + Math.Min(120, Math.Max(64, (wa.Height - _window.Height) * 0.16));
            double x = ClampVisible(savedX ?? defaultX, wa.Left, wa.Right - _window.Width);
            double y = ClampVisible(savedY ?? defaultY, wa.Top, wa.Bottom - _window.Height);
            return (x, y);
        }
        else
        {
            var probe = savedX.HasValue && savedY.HasValue
                ? new System.Windows.Point(savedX.Value + 20, savedY.Value + 40)
                : new System.Windows.Point(100, 100);
            var wa = EdgeDockController.GetWorkAreaDipForPoint(probe, dpi.DpiScaleX, dpi.DpiScaleY);
            double x = ClampVisible(savedX ?? (wa.Right - _window.Width - 24), wa.Left, wa.Right - _window.Width);
            double y = ClampVisible(savedY ?? (wa.Top + (wa.Height - _window.Height) / 2.0), wa.Top, wa.Bottom - _window.Height);
            return (x, y);
        }
    }

    private void MoveWindowTo(double targetLeft, double targetTop, bool animate)
    {
        double fromLeft = _window.Left;
        double fromTop = _window.Top;
        _window.BeginAnimation(Window.LeftProperty, null);
        _window.BeginAnimation(Window.TopProperty, null);
        _window.Left = targetLeft;
        _window.Top = targetTop;

        if (!animate || double.IsNaN(fromLeft) || double.IsNaN(fromTop))
            return;

        if (Math.Abs(targetLeft - fromLeft) < 2.0 && Math.Abs(targetTop - fromTop) < 2.0)
            return;

        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(160);
        _window.BeginAnimation(Window.LeftProperty, new DoubleAnimation(fromLeft, targetLeft, dur) { FillBehavior = FillBehavior.Stop, EasingFunction = ease });
        _window.BeginAnimation(Window.TopProperty, new DoubleAnimation(fromTop, targetTop, dur) { FillBehavior = FillBehavior.Stop, EasingFunction = ease });
    }

    public void Dispose()
    {
        if (_foregroundTracker is not null)
            _foregroundTracker.ForegroundStateChanged -= OnForegroundStateChanged;
    }

    private static double ClampVisible(double val, double min, double max) =>
        double.IsNaN(val) || double.IsInfinity(val) || max < min ? min : Net48Compat.Clamp(val, min, max);
}
