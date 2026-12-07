using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using AgyClip.Native;
using AgyClip.ViewModels;
using AgyClip.Views.Controls;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Deep controller providing DPI-accurate, WS_EX_NOACTIVATE-safe window dragging via Win32 GetCursorPos + CaptureMouse.
/// Replaces WPF Window.DragMove() which conflicts with non-activating floating tool windows.
/// </summary>
public sealed class WindowDragController
{
    private const int DragThresholdPx = 4;

    private readonly Window _window;
    private Win32WindowStyles.POINT _startCursorPx;
    private double _startLeftDip;
    private double _startTopDip;
    private DpiScale _dragDpi;
    private bool _startedOnGripPet;
    private bool _movedBeyondThreshold;

    public bool IsDragging { get; private set; }
    public event EventHandler? DragCompleted;

    public WindowDragController(Window window)
    {
        _window = window;
        _window.MouseMove += OnMouseMove;
        _window.MouseLeftButtonUp += OnMouseLeftButtonUp;
        _window.LostMouseCapture += (_, _) => EndDrag();
    }

    public bool TryBeginDrag(MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            return false;

        var origin = e.OriginalSource as DependencyObject;
        if (IsAncestorOfType<System.Windows.Controls.Primitives.ButtonBase>(origin) ||
            IsAncestorOfType<System.Windows.Controls.TextBox>(origin) ||
            IsAncestorOfType<Thumb>(origin) ||
            IsInsideClipItemElement(origin))
        {
            return false;
        }

        if (!Win32WindowStyles.GetCursorPos(out _startCursorPx))
            return false;

        _window.BeginAnimation(Window.LeftProperty, null);
        _window.BeginAnimation(Window.TopProperty, null);

        _startLeftDip = _window.Left;
        _startTopDip = _window.Top;
        _dragDpi = VisualTreeHelper.GetDpi(_window);
        _startedOnGripPet = IsAncestorOfType<GripPetControl>(origin);
        _movedBeyondThreshold = false;
        IsDragging = true;
        if (!_startedOnGripPet)
            GripPetActivityBus.SetDragging(true);
        _window.CaptureMouse();
        e.Handled = true;
        return true;
    }

    private void OnMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!IsDragging) return;

        if (Mouse.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag();
            return;
        }

        if (Win32WindowStyles.GetCursorPos(out var cur))
        {
            int dxPx = cur.X - _startCursorPx.X;
            int dyPx = cur.Y - _startCursorPx.Y;
            if (!_movedBeyondThreshold)
            {
                if (Math.Abs(dxPx) < DragThresholdPx && Math.Abs(dyPx) < DragThresholdPx)
                    return;

                _movedBeyondThreshold = true;
                if (_startedOnGripPet)
                    GripPetActivityBus.SetDragging(true);
            }

            double dxDip = dxPx / _dragDpi.DpiScaleX;
            double dyDip = dyPx / _dragDpi.DpiScaleY;
            _window.Left = _startLeftDip + dxDip;
            _window.Top = _startTopDip + dyDip;
        }
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (IsDragging)
        {
            EndDrag();
            e.Handled = true;
        }
    }

    public void EndDrag()
    {
        if (!IsDragging) return;

        bool wasPetClick = _startedOnGripPet && !_movedBeyondThreshold;
        try
        {
            IsDragging = false;
            _startedOnGripPet = false;
            _movedBeyondThreshold = false;
            if (_window.IsMouseCaptured)
                _window.ReleaseMouseCapture();

            if (!wasPetClick)
                DragCompleted?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            IsDragging = false;
            GripPetActivityBus.SetDragging(false);
            if (wasPetClick)
                GripPetActivityBus.PulseFeed();
            if (_window.IsMouseCaptured)
                _window.ReleaseMouseCapture();
        }
    }

    public static bool IsAncestorOfType<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T) return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private static bool IsInsideClipItemElement(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is FrameworkElement { DataContext: ClipItemViewModel })
                return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }
}
