using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AgyClip.Models;
using AgyClip.Services;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Deep controller owning display-mode sizing, screen-safe initial placement, resizing,
/// per-mode geometry persistence, and automatic per-app fullscreen placement memory
/// for Horizontal and Vertical strip modes via IAppSettingsStore.
/// </summary>
public sealed class WindowLayoutController : IDisposable
{
    public const double CompactHorizontalHeight = 46.0;
    public const double CompactVerticalWidth = 100.0;

    private readonly Window _window;
    private readonly IAppSettingsStore _settingsStore;
    private readonly ForegroundTrackerService? _foregroundTracker;
    private readonly Func<(WindowDisplayMode Mode, bool IsInteractionBusy)>? _stateProvider;

    public bool IsResizing { get; private set; }

    public WindowLayoutController(
        Window window,
        IAppSettingsStore settingsStore,
        ForegroundTrackerService? foregroundTracker = null,
        Func<(WindowDisplayMode Mode, bool IsInteractionBusy)>? stateProvider = null)
    {
        _window = window;
        _settingsStore = settingsStore;
        _foregroundTracker = foregroundTracker;
        _stateProvider = stateProvider;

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
                _window.Width = Net48Compat.Clamp(fsPlacement?.Length ?? s.CompactHorizontalWidth, 240, 1200);
                _window.Height = CompactHorizontalHeight;
                break;

            case WindowDisplayMode.CompactVertical:
                _window.Width = CompactVerticalWidth;
                _window.Height = Net48Compat.Clamp(fsPlacement?.Length ?? s.CompactVerticalHeight, 200, 960);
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
                _window.Width = Net48Compat.Clamp(fsWidth, 240, 1200);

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
        _window.Width = Net48Compat.Clamp(_window.Width + dx, 240, 1200);
    }

    public void ResizeVerticalHeight(double dy)
    {
        IsResizing = true;
        _window.Height = Net48Compat.Clamp(_window.Height + dy, 200, 960);
    }

    public void CompleteResize(WindowDisplayMode mode, bool isCollapsed)
    {
        IsResizing = false;
        SaveGeometry(mode, isCollapsed);
    }

    public void SaveGeometry(WindowDisplayMode mode, bool isCollapsed)
    {
        double w = _window.Width;
        double h = _window.Height;
        double l = _window.Left;
        double t = _window.Top;

        string? fsKey = null;
        if (mode is WindowDisplayMode.CompactHorizontal or WindowDisplayMode.CompactVertical &&
            _foregroundTracker?.CurrentApp is { } currentApp &&
            _foregroundTracker.IsForegroundWindowCurrentlyFullScreen())
        {
            fsKey = AppSettings.BuildFullscreenPlacementKey(currentApp.AppKey, mode);
        }

        _settingsStore.Update(s =>
        {
            switch (mode)
            {
                case WindowDisplayMode.CompactHorizontal:
                    s.CompactHorizontalWidth = w;
                    s.CompactHorizontalLeft = l;
                    s.CompactHorizontalTop = t;
                    if (fsKey is not null)
                        s.FullscreenStripPlacements[fsKey] = new AppStripPlacement { Left = l, Top = t, Length = w };
                    break;
                case WindowDisplayMode.CompactVertical:
                    s.CompactVerticalHeight = h;
                    s.CompactVerticalLeft = l;
                    s.CompactVerticalTop = t;
                    if (fsKey is not null)
                        s.FullscreenStripPlacements[fsKey] = new AppStripPlacement { Left = l, Top = t, Length = h };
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
    }

    private void OnForegroundStateChanged(object? sender, ForegroundWindowState state)
    {
        if (!state.IsFullScreen || _stateProvider is null)
            return;

        _window.Dispatcher.BeginInvoke(() =>
        {
            if (!_window.IsLoaded)
                return;

            var (mode, isBusy) = _stateProvider();
            if (isBusy || IsResizing || mode is not (WindowDisplayMode.CompactHorizontal or WindowDisplayMode.CompactVertical))
                return;

            TryRestoreFullscreenPlacement(state.App.AppKey, mode, animate: _window.IsVisible);
        });
    }

    private AppStripPlacement? TryResolveActiveFullscreenPlacement(WindowDisplayMode mode)
    {
        if (mode is not (WindowDisplayMode.CompactHorizontal or WindowDisplayMode.CompactVertical))
            return null;

        if (_foregroundTracker?.CurrentApp is not { } app || !_foregroundTracker.IsForegroundWindowCurrentlyFullScreen())
            return null;

        var key = AppSettings.BuildFullscreenPlacementKey(app.AppKey, mode);
        if (key is null)
            return null;

        return _settingsStore.Current.FullscreenStripPlacements.TryGetValue(key, out var placement)
            ? placement
            : null;
    }

    private void TryRestoreFullscreenPlacement(string appKey, WindowDisplayMode mode, bool animate)
    {
        var key = AppSettings.BuildFullscreenPlacementKey(appKey, mode);
        if (key is null)
            return;

        if (!_settingsStore.Current.FullscreenStripPlacements.TryGetValue(key, out var placement))
            return;

        if (placement.Length is double savedLength)
        {
            if (mode == WindowDisplayMode.CompactHorizontal)
                _window.Width = Net48Compat.Clamp(savedLength, 240, 1200);
            else if (mode == WindowDisplayMode.CompactVertical)
                _window.Height = Net48Compat.Clamp(savedLength, 200, 960);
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
            double x = ClampVisible(savedX ?? (wa.Left + (wa.Width - _window.Width) / 2.0), wa.Left - _window.Width + 80, wa.Right - 80);
            double y = ClampVisible(savedY ?? (wa.Top + 28), wa.Top, wa.Bottom - _window.Height);
            return (x, y);
        }
        else
        {
            var probe = savedX.HasValue && savedY.HasValue
                ? new System.Windows.Point(savedX.Value + 20, savedY.Value + 40)
                : new System.Windows.Point(100, 100);
            var wa = EdgeDockController.GetWorkAreaDipForPoint(probe, dpi.DpiScaleX, dpi.DpiScaleY);
            double x = ClampVisible(savedX ?? (wa.Right - _window.Width - 24), wa.Left, wa.Right - _window.Width);
            double y = ClampVisible(savedY ?? (wa.Top + (wa.Height - _window.Height) / 2.0), wa.Top, wa.Bottom - 80);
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
