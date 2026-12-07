using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Deep controller encapsulating Standard-mode screen-edge docking, auto-collapse hover polling,
/// expand debounce, and smooth slide animations. Compact toolbar modes cleanly bypass this behavior.
/// </summary>
public sealed class EdgeDockBehavior : IDisposable
{
    public const double OuterShadowMargin = 0.0;

    private readonly Window _window;
    private readonly IAppSettingsStore _settingsStore;
    private readonly Func<bool> _canDockAndAutoHide;
    private readonly Func<bool> _isInteractionBusy;
    private readonly DispatcherTimer _expandTimer;
    private readonly DispatcherTimer _hoverPollTimer;

    private long _cursorLeftSinceTick;

    public DockEdge CurrentEdge { get; private set; }
    public bool IsCollapsed { get; private set; }

    public event EventHandler<(bool IsCollapsed, DockEdge Edge)>? StateChanged;

    public EdgeDockBehavior(
        Window window,
        IAppSettingsStore settingsStore,
        Func<bool> canDockAndAutoHide,
        Func<bool> isInteractionBusy)
    {
        _window = window;
        _settingsStore = settingsStore;
        _canDockAndAutoHide = canDockAndAutoHide;
        _isInteractionBusy = isInteractionBusy;
        CurrentEdge = settingsStore.Current.DefaultDockEdge;

        _expandTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(30, settingsStore.Current.ExpandDelayMs))
        };
        _expandTimer.Tick += (_, _) =>
        {
            _expandTimer.Stop();
            if (IsCollapsed && IsActiveDocking && IsCursorInsideWindow(marginPx: 12))
            {
                Expand(animate: true);
            }
        };

        _hoverPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _hoverPollTimer.Tick += OnHoverPollTick;

        _window.MouseEnter += (_, _) => OnMouseEnter();
    }

    private bool IsActiveDocking => _canDockAndAutoHide() && CurrentEdge != DockEdge.None;

    public void SetEdge(DockEdge edge)
    {
        CurrentEdge = edge;
        NotifyStateChanged();
    }

    public void EnableAutoCollapseAndDock()
    {
        if (!_canDockAndAutoHide())
            return;

        if (CurrentEdge == DockEdge.None)
        {
            CurrentEdge = DockEdge.Right;
            _settingsStore.Update(s => s.DefaultDockEdge = DockEdge.Right);
        }

        _cursorLeftSinceTick = 0;
        Collapse(animate: true);
        _hoverPollTimer.Start();
    }

    public void SyncPolling()
    {
        if (IsActiveDocking && _settingsStore.Current.AutoHideWhenDocked)
        {
            _cursorLeftSinceTick = 0;
            _hoverPollTimer.Start();
        }
        else
        {
            _hoverPollTimer.Stop();
            IsCollapsed = false;
            NotifyStateChanged();
        }
    }

    public void SnapAfterDrag()
    {
        if (!_canDockAndAutoHide())
        {
            IsCollapsed = false;
            _hoverPollTimer.Stop();
            NotifyStateChanged();
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(_window);
        var center = new System.Windows.Point(_window.Left + _window.Width / 2, _window.Top + _window.Height / 2);
        var wa = EdgeDockController.GetWorkAreaDipForPoint(center, dpi.DpiScaleX, dpi.DpiScaleY);
        var bounds = new Rect(_window.Left, _window.Top, _window.Width, _window.Height);

        CurrentEdge = EdgeDockController.DetectSnapEdge(bounds, wa);
        _settingsStore.Update(s =>
        {
            s.DefaultDockEdge = CurrentEdge;
            if (CurrentEdge == DockEdge.None)
                s.AutoHideWhenDocked = false;
        });

        if (CurrentEdge != DockEdge.None)
        {
            var snapped = EdgeDockController.ComputeTargetPosition(
                CurrentEdge, wa, new System.Windows.Size(_window.Width, _window.Height),
                _window.Left, _window.Top,
                Math.Max(14, _settingsStore.Current.EdgeStripThickness),
                collapsed: false,
                outerShadowMargin: OuterShadowMargin);

            _window.Left = snapped.X;
            _window.Top = snapped.Y;
            IsCollapsed = false;
            SyncPolling();
        }
        else
        {
            IsCollapsed = false;
            _hoverPollTimer.Stop();
        }

        NotifyStateChanged();
    }

    public void Expand(bool animate)
    {
        if (!_window.IsVisible) _window.Show();
        if (!IsActiveDocking)
        {
            IsCollapsed = false;
            NotifyStateChanged();
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(_window);
        var wa = EdgeDockController.GetWorkAreaDipForPoint(
            new System.Windows.Point(_window.Left + _window.Width / 2, _window.Top + _window.Height / 2),
            dpi.DpiScaleX, dpi.DpiScaleY);

        var target = EdgeDockController.ComputeTargetPosition(
            CurrentEdge, wa, new System.Windows.Size(_window.Width, _window.Height),
            _window.Left, _window.Top,
            Math.Max(14, _settingsStore.Current.EdgeStripThickness),
            collapsed: false,
            outerShadowMargin: OuterShadowMargin);

        IsCollapsed = false;
        NotifyStateChanged();
        AnimatePosition(target, animate);
        _cursorLeftSinceTick = 0;

        if (_settingsStore.Current.AutoHideWhenDocked)
            _hoverPollTimer.Start();
    }

    public void Collapse(bool animate)
    {
        if (!IsActiveDocking || !_settingsStore.Current.AutoHideWhenDocked)
            return;

        var dpi = VisualTreeHelper.GetDpi(_window);
        var wa = EdgeDockController.GetWorkAreaDipForPoint(
            new System.Windows.Point(_window.Left + _window.Width / 2, _window.Top + _window.Height / 2),
            dpi.DpiScaleX, dpi.DpiScaleY);

        var target = EdgeDockController.ComputeTargetPosition(
            CurrentEdge, wa, new System.Windows.Size(_window.Width, _window.Height),
            _window.Left, _window.Top,
            Math.Max(14, _settingsStore.Current.EdgeStripThickness),
            collapsed: true,
            outerShadowMargin: OuterShadowMargin);

        IsCollapsed = true;
        NotifyStateChanged();
        AnimatePosition(target, animate);
    }

    public void ToggleVisibilityOrCollapse()
    {
        if (!_window.IsVisible)
        {
            _window.Show();
            Expand(animate: true);
            return;
        }

        if (IsActiveDocking)
        {
            if (IsCollapsed)
                Expand(animate: true);
            else if (_settingsStore.Current.AutoHideWhenDocked)
                Collapse(animate: true);
            else
                _window.Hide();
        }
        else
        {
            _window.Hide();
        }
    }

    private void OnMouseEnter()
    {
        _cursorLeftSinceTick = 0;
        if (IsCollapsed && IsActiveDocking)
        {
            _expandTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(30, _settingsStore.Current.ExpandDelayMs));
            _expandTimer.Stop();
            _expandTimer.Start();
        }
    }

    private void OnHoverPollTick(object? sender, EventArgs e)
    {
        if (!IsActiveDocking || !_settingsStore.Current.AutoHideWhenDocked || IsCollapsed || _isInteractionBusy())
        {
            _cursorLeftSinceTick = 0;
            return;
        }

        if (IsCursorInsideWindow(marginPx: 8))
        {
            _cursorLeftSinceTick = 0;
            return;
        }

        long now = Net48Compat.TickCount64;
        if (_cursorLeftSinceTick == 0)
        {
            _cursorLeftSinceTick = now;
            return;
        }

        if (now - _cursorLeftSinceTick >= Math.Max(100, _settingsStore.Current.CollapseDelayMs))
        {
            _cursorLeftSinceTick = 0;
            Collapse(animate: true);
        }
    }

    private bool IsCursorInsideWindow(int marginPx)
    {
        if (!_window.IsVisible || !Win32WindowStyles.GetCursorPos(out var pt))
            return false;

        var dpi = VisualTreeHelper.GetDpi(_window);
        double leftPx = _window.Left * dpi.DpiScaleX;
        double topPx = _window.Top * dpi.DpiScaleY;
        double rightPx = (_window.Left + _window.Width) * dpi.DpiScaleX;
        double bottomPx = (_window.Top + _window.Height) * dpi.DpiScaleY;

        return pt.X >= leftPx - marginPx &&
               pt.X <= rightPx + marginPx &&
               pt.Y >= topPx - marginPx &&
               pt.Y <= bottomPx + marginPx;
    }

    private void AnimatePosition(System.Windows.Point target, bool animate)
    {
        _window.BeginAnimation(Window.LeftProperty, null);
        _window.BeginAnimation(Window.TopProperty, null);

        if (!animate)
        {
            _window.Left = target.X;
            _window.Top = target.Y;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(240);
        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };

        if (Math.Abs(_window.Left - target.X) > 0.5)
        {
            var animX = new DoubleAnimation(_window.Left, target.X, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            };
            animX.Completed += (_, _) => _window.Left = target.X;
            _window.BeginAnimation(Window.LeftProperty, animX);
        }
        else
        {
            _window.Left = target.X;
        }

        if (Math.Abs(_window.Top - target.Y) > 0.5)
        {
            var animY = new DoubleAnimation(_window.Top, target.Y, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            };
            animY.Completed += (_, _) => _window.Top = target.Y;
            _window.BeginAnimation(Window.TopProperty, animY);
        }
        else
        {
            _window.Top = target.Y;
        }
    }

    private void NotifyStateChanged()
    {
        bool collapsed = IsCollapsed && IsActiveDocking;
        ApplyCollapsedOpacity(collapsed);
        StateChanged?.Invoke(this, (collapsed, CurrentEdge));
    }

    public void SyncOpacity() => ApplyCollapsedOpacity(IsCollapsed && IsActiveDocking);

    private void ApplyCollapsedOpacity(bool collapsed)
    {
        double target = collapsed ? Net48Compat.Clamp(_settingsStore.Current.WindowOpacity, 0.25, 1.0) : 1.0;
        if (Math.Abs(_window.Opacity - target) < 0.01) return;
        _window.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    public void Dispose()
    {
        _expandTimer.Stop();
        _hoverPollTimer.Stop();
    }
}
