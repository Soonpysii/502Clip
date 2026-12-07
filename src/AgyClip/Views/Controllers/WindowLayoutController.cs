using System.Windows;
using System.Windows.Media;
using AgyClip.Models;
using AgyClip.Services;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Deep controller owning display-mode sizing, screen-safe initial placement, resizing,
/// and per-mode geometry persistence via IAppSettingsStore.
/// </summary>
public sealed class WindowLayoutController
{
    public const double CompactHorizontalHeight = 46.0;
    public const double CompactVerticalWidth = 100.0;

    private readonly Window _window;
    private readonly IAppSettingsStore _settingsStore;

    public bool IsResizing { get; private set; }

    public WindowLayoutController(Window window, IAppSettingsStore settingsStore)
    {
        _window = window;
        _settingsStore = settingsStore;
    }

    public void ApplyDimensions(WindowDisplayMode mode)
    {
        var s = _settingsStore.Current;
        switch (mode)
        {
            case WindowDisplayMode.CompactHorizontal:
                _window.Width = Net48Compat.Clamp(s.CompactHorizontalWidth, 240, 1200);
                _window.Height = CompactHorizontalHeight;
                break;

            case WindowDisplayMode.CompactVertical:
                _window.Width = CompactVerticalWidth;
                _window.Height = Net48Compat.Clamp(s.CompactVerticalHeight, 200, 960);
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
            var savedX = AppSettingsStore.SanitizeCoord(s.CompactHorizontalLeft);
            var savedY = AppSettingsStore.SanitizeCoord(s.CompactHorizontalTop);
            var probe = savedX.HasValue && savedY.HasValue
                ? new System.Windows.Point(savedX.Value + 40, savedY.Value + 20)
                : new System.Windows.Point(100, 100);
            var wa = EdgeDockController.GetWorkAreaDipForPoint(probe, dpi.DpiScaleX, dpi.DpiScaleY);

            _window.Left = ClampVisible(savedX ?? (wa.Left + (wa.Width - _window.Width) / 2.0), wa.Left - _window.Width + 80, wa.Right - 80);
            _window.Top = ClampVisible(savedY ?? (wa.Top + 28), wa.Top, wa.Bottom - _window.Height);
            return;
        }

        if (mode == WindowDisplayMode.CompactVertical)
        {
            var savedX = AppSettingsStore.SanitizeCoord(s.CompactVerticalLeft);
            var savedY = AppSettingsStore.SanitizeCoord(s.CompactVerticalTop);
            var probe = savedX.HasValue && savedY.HasValue
                ? new System.Windows.Point(savedX.Value + 20, savedY.Value + 40)
                : new System.Windows.Point(100, 100);
            var wa = EdgeDockController.GetWorkAreaDipForPoint(probe, dpi.DpiScaleX, dpi.DpiScaleY);

            _window.Left = ClampVisible(savedX ?? (wa.Right - _window.Width - 24), wa.Left, wa.Right - _window.Width);
            _window.Top = ClampVisible(savedY ?? (wa.Top + (wa.Height - _window.Height) / 2.0), wa.Top, wa.Bottom - 80);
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

        _window.Left = target.X;
        _window.Top = target.Y;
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
    }

    private static double ClampVisible(double val, double min, double max) =>
        double.IsNaN(val) || double.IsInfinity(val) || max < min ? min : Net48Compat.Clamp(val, min, max);
}
