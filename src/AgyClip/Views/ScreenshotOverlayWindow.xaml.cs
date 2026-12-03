using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using Cursor = System.Windows.Input.Cursor;
using Cursors = System.Windows.Input.Cursors;
using MediaColor = System.Windows.Media.Color;

namespace AgyClip.Views;

public partial class ScreenshotOverlayWindow : Window
{
    private const double HandleHalfSize = 4.5;

    private readonly Win32ScreenCapture.CapturedDesktop _desktop;
    private readonly Rectangle _virtualBoundsPx;
    private readonly Func<Rectangle, bool>? _onSelectionCommitted;
    private readonly Action? _onOverlayVisible;
    private readonly Border[] _handles;
    private readonly Cursor _crosshairCursor;
    private readonly SolidColorBrush _swatchBrush = new(MediaColor.FromRgb(255, 255, 255));

    private SelectionDragMode _dragMode = SelectionDragMode.None;
    private SelectionBounds _dragOrigin;
    private System.Windows.Point _startDip;
    private SelectionBounds _selection;
    private bool _hasSelection;

    public ScreenshotAction ChosenAction { get; private set; } = ScreenshotAction.Cancel;
    public Rectangle SelectedRegionPx { get; private set; }
    public bool CopiedToClipboard { get; private set; }

    public ScreenshotOverlayWindow(
        Win32ScreenCapture.CapturedDesktop desktop,
        DpiScale initialDpi,
        Func<Rectangle, bool>? onSelectionCommitted = null,
        Action? onOverlayVisible = null)
    {
        InitializeComponent();
        _desktop = desktop;
        _virtualBoundsPx = desktop.VirtualBoundsPx;
        _onSelectionCommitted = onSelectionCommitted;
        _onOverlayVisible = onOverlayVisible;
        DesktopImage.Source = desktop.FrozenSource;
        ColorSwatchDot.Background = _swatchBrush;
        _handles = [HandleNW, HandleN, HandleNE, HandleE, HandleSE, HandleS, HandleSW, HandleW];

        // Colorful high-contrast hardware cursor (falls back cleanly to Cross if Win32 fails)
        _crosshairCursor = Win32CursorHelper.TryCreateColorfulCrosshairCursor() ?? Cursors.Cross;
        Cursor = _crosshairCursor;
        RootGrid.Cursor = _crosshairCursor;

        // Pre-position before Show() to eliminate any frame-0 jump or black flash
        double sx = initialDpi.DpiScaleX > 0 ? initialDpi.DpiScaleX : 1.0;
        double sy = initialDpi.DpiScaleY > 0 ? initialDpi.DpiScaleY : 1.0;
        Left = _virtualBoundsPx.Left / sx;
        Top = _virtualBoundsPx.Top / sy;
        Width = _virtualBoundsPx.Width / sx;
        Height = _virtualBoundsPx.Height / sy;
        FullScreenGeo.Rect = new Rect(0, 0, Width, Height);

        Loaded += OnLoaded;
        ContentRendered += OnContentRendered;
        KeyDown += OnKeyDown;
        Closed += OnClosed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        Left = _virtualBoundsPx.Left / dpi.DpiScaleX;
        Top = _virtualBoundsPx.Top / dpi.DpiScaleY;
        Width = _virtualBoundsPx.Width / dpi.DpiScaleX;
        Height = _virtualBoundsPx.Height / dpi.DpiScaleY;
        FullScreenGeo.Rect = new Rect(0, 0, Width, Height);

        var primaryLeftDip = (0 - _virtualBoundsPx.Left) / dpi.DpiScaleX;
        var primaryTopDip = (0 - _virtualBoundsPx.Top) / dpi.DpiScaleY;
        var primaryWidthDip = SystemParameters.PrimaryScreenWidth;
        Canvas.SetLeft(InitialHintPill, Math.Max(20, primaryLeftDip + (primaryWidthDip - 360) / 2.0));
        Canvas.SetTop(InitialHintPill, Math.Max(24, primaryTopDip + 34));

        Activate();
        Focus();
    }

    private void OnContentRendered(object? sender, EventArgs e)
    {
        // Hide 502Clip silently now that our pixel-identical frozen screen is already covering the display
        _onOverlayVisible?.Invoke();

        // Silky 125ms dim-veil fade + top hint glide-in (zero flash, zero crash feel)
        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        DimOverlayPath.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(125))
        {
            EasingFunction = ease
        });
        InitialHintPill.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(170))
        {
            EasingFunction = ease
        });
        HintPillTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(190))
        {
            EasingFunction = ease
        });

        // Show precision guide lines immediately at current cursor position
        if (Win32WindowStyles.GetCursorPos(out var pt))
        {
            var local = PointFromScreen(new System.Windows.Point(pt.X, pt.Y));
            UpdateAimingGuides(local);
        }
    }

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Complete(_hasSelection ? ScreenshotAction.CopyToClipboard : ScreenshotAction.Cancel);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _hasSelection)
        {
            Complete(ScreenshotAction.CopyToClipboard);
            e.Handled = true;
        }
    }

    private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ActionToolbar.IsVisible && ActionToolbar.IsMouseOver)
            return;

        var pt = e.GetPosition(OverlayCanvas);
        var hit = _hasSelection
            ? ScreenshotSelectionGeometry.HitTest(_selection, pt.X, pt.Y)
            : SelectionDragMode.NewSelection;

        if (e.ClickCount == 2 && hit == SelectionDragMode.MoveSelection)
        {
            Complete(ScreenshotAction.CopyToClipboard);
            e.Handled = true;
            return;
        }

        _dragMode = hit;
        _startDip = pt;
        _dragOrigin = _selection;

        if (_dragMode == SelectionDragMode.NewSelection)
        {
            _hasSelection = false;
            _selection = new SelectionBounds(pt.X, pt.Y, 0, 0);
        }

        HideAimingGuides();
        InitialHintPill.Visibility = Visibility.Collapsed;
        ActionToolbar.Visibility = Visibility.Collapsed;
        UpdateSelectionVisuals(_selection, showCopiedSuffix: false, showHandles: _dragMode != SelectionDragMode.NewSelection);
        RootGrid.CaptureMouse();
    }

    private void RootGrid_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var cur = e.GetPosition(OverlayCanvas);

        if (_dragMode == SelectionDragMode.None)
        {
            UpdateHoverCursor(cur);
            if (!_hasSelection)
                UpdateAimingGuides(cur);
            return;
        }

        _selection = ScreenshotSelectionGeometry.ApplyDrag(
            _dragMode,
            _dragOrigin,
            _startDip.X,
            _startDip.Y,
            cur.X,
            cur.Y,
            ActualWidth,
            ActualHeight);

        UpdateSelectionVisuals(_selection, showCopiedSuffix: false, showHandles: _dragMode != SelectionDragMode.NewSelection);
    }

    private void RootGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode == SelectionDragMode.None) return;

        _dragMode = SelectionDragMode.None;
        if (RootGrid.IsMouseCaptured)
            RootGrid.ReleaseMouseCapture();

        if (!_selection.IsValid)
        {
            _hasSelection = false;
            SelectionCutoutGeo.Rect = Rect.Empty;
            SelectionBorder.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            ActionToolbar.Visibility = Visibility.Collapsed;
            SetHandlesVisibility(Visibility.Collapsed);
            InitialHintPill.Visibility = Visibility.Visible;
            RootGrid.Cursor = _crosshairCursor;
            UpdateAimingGuides(e.GetPosition(OverlayCanvas));
            return;
        }

        _hasSelection = true;
        SelectedRegionPx = ConvertDipToPhysicalCrop(_selection);
        CopiedToClipboard = _onSelectionCommitted?.Invoke(SelectedRegionPx) ?? false;

        UpdateSelectionVisuals(_selection, showCopiedSuffix: CopiedToClipboard, showHandles: true);
        PositionActionToolbar(_selection);
        AnimateToolbarEntrance();
        UpdateHoverCursor(e.GetPosition(OverlayCanvas));
    }

    private void RootGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        Complete(_hasSelection ? ScreenshotAction.CopyToClipboard : ScreenshotAction.Cancel);
        e.Handled = true;
    }

    private void UpdateAimingGuides(System.Windows.Point pt)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;

        double x = Math.Clamp(pt.X, 0, ActualWidth);
        double y = Math.Clamp(pt.Y, 0, ActualHeight);

        HorizontalGuideLine.X1 = 0;
        HorizontalGuideLine.Y1 = y;
        HorizontalGuideLine.X2 = ActualWidth;
        HorizontalGuideLine.Y2 = y;
        HorizontalGuideLine.Visibility = Visibility.Visible;

        VerticalGuideLine.X1 = x;
        VerticalGuideLine.Y1 = 0;
        VerticalGuideLine.X2 = x;
        VerticalGuideLine.Y2 = ActualHeight;
        VerticalGuideLine.Visibility = Visibility.Visible;

        int px = (int)Math.Round(x * (_virtualBoundsPx.Width / ActualWidth));
        int py = (int)Math.Round(y * (_virtualBoundsPx.Height / ActualHeight));
        var sample = Win32ScreenCapture.SamplePixelColor(_desktop.Bitmap, px, py);

        _swatchBrush.Color = MediaColor.FromRgb(sample.R, sample.G, sample.B);
        CursorInfoText.Text = $"{px}, {py} · #{sample.R:X2}{sample.G:X2}{sample.B:X2}";
        CursorInfoPill.Visibility = Visibility.Visible;

        double pillLeft = x + 18 + 168 <= ActualWidth ? x + 18 : Math.Max(8, x - 178);
        double pillTop = y + 18 + 30 <= ActualHeight ? y + 18 : Math.Max(8, y - 38);
        Canvas.SetLeft(CursorInfoPill, pillLeft);
        Canvas.SetTop(CursorInfoPill, pillTop);
    }

    private void HideAimingGuides()
    {
        HorizontalGuideLine.Visibility = Visibility.Collapsed;
        VerticalGuideLine.Visibility = Visibility.Collapsed;
        CursorInfoPill.Visibility = Visibility.Collapsed;
    }

    private void UpdateHoverCursor(System.Windows.Point pt)
    {
        if (ActionToolbar.IsVisible && ActionToolbar.IsMouseOver)
        {
            RootGrid.Cursor = Cursors.Arrow;
            return;
        }

        if (!_hasSelection)
        {
            RootGrid.Cursor = _crosshairCursor;
            return;
        }

        RootGrid.Cursor = GetCursorForMode(ScreenshotSelectionGeometry.HitTest(_selection, pt.X, pt.Y));
    }

    private Cursor GetCursorForMode(SelectionDragMode mode) => mode switch
    {
        SelectionDragMode.ResizeNW or SelectionDragMode.ResizeSE => Cursors.SizeNWSE,
        SelectionDragMode.ResizeNE or SelectionDragMode.ResizeSW => Cursors.SizeNESW,
        SelectionDragMode.ResizeN or SelectionDragMode.ResizeS => Cursors.SizeNS,
        SelectionDragMode.ResizeW or SelectionDragMode.ResizeE => Cursors.SizeWE,
        SelectionDragMode.MoveSelection => Cursors.SizeAll,
        _ => _crosshairCursor
    };

    private void UpdateSelectionVisuals(SelectionBounds bounds, bool showCopiedSuffix, bool showHandles)
    {
        if (bounds.Width < 1 || bounds.Height < 1)
        {
            SelectionCutoutGeo.Rect = Rect.Empty;
            SelectionBorder.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            SetHandlesVisibility(Visibility.Collapsed);
            return;
        }

        SelectionCutoutGeo.Rect = new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        SelectionBorder.Visibility = Visibility.Visible;
        Canvas.SetLeft(SelectionBorder, bounds.X - 2);
        Canvas.SetTop(SelectionBorder, bounds.Y - 2);
        SelectionBorder.Width = bounds.Width + 4;
        SelectionBorder.Height = bounds.Height + 4;

        if (showHandles)
        {
            PositionHandles(bounds);
            SetHandlesVisibility(Visibility.Visible);
        }
        else
        {
            SetHandlesVisibility(Visibility.Collapsed);
        }

        var pxRect = ConvertDipToPhysicalCrop(bounds);
        SizeBadgeText.Text = showCopiedSuffix
            ? AppLocalization.F("Str_ShotCopiedBadge", pxRect.Width, pxRect.Height)
            : $"{pxRect.Width} × {pxRect.Height} px";
        SizeBadge.Visibility = Visibility.Visible;

        double badgeTop = bounds.Y >= 32 ? bounds.Y - 30 : bounds.Y + 6;
        double badgeLeft = Math.Clamp(bounds.X, 4, Math.Max(4, ActualWidth - 200));
        Canvas.SetLeft(SizeBadge, badgeLeft);
        Canvas.SetTop(SizeBadge, badgeTop);
    }

    private void PositionHandles(SelectionBounds b)
    {
        double midX = b.X + b.Width / 2.0;
        double midY = b.Y + b.Height / 2.0;

        PlaceHandle(HandleNW, b.X, b.Y);
        PlaceHandle(HandleN, midX, b.Y);
        PlaceHandle(HandleNE, b.Right, b.Y);
        PlaceHandle(HandleE, b.Right, midY);
        PlaceHandle(HandleSE, b.Right, b.Bottom);
        PlaceHandle(HandleS, midX, b.Bottom);
        PlaceHandle(HandleSW, b.X, b.Bottom);
        PlaceHandle(HandleW, b.X, midY);
    }

    private static void PlaceHandle(Border handle, double centerX, double centerY)
    {
        Canvas.SetLeft(handle, centerX - HandleHalfSize);
        Canvas.SetTop(handle, centerY - HandleHalfSize);
    }

    private void SetHandlesVisibility(Visibility visibility)
    {
        foreach (var h in _handles)
            h.Visibility = visibility;
    }

    private void PositionActionToolbar(SelectionBounds b)
    {
        ActionToolbar.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double tbWidth = ActionToolbar.DesiredSize.Width > 0 ? ActionToolbar.DesiredSize.Width : 260;
        double tbHeight = ActionToolbar.DesiredSize.Height > 0 ? ActionToolbar.DesiredSize.Height : 42;

        double left = Math.Clamp(b.Right - tbWidth, 8, Math.Max(8, ActualWidth - tbWidth - 8));
        double top;
        if (b.Bottom + 10 + tbHeight <= ActualHeight - 8)
            top = b.Bottom + 10;
        else if (b.Y - 10 - tbHeight >= 8)
            top = b.Y - 10 - tbHeight;
        else
            top = Math.Max(8, b.Bottom - tbHeight - 10);

        Canvas.SetLeft(ActionToolbar, left);
        Canvas.SetTop(ActionToolbar, top);
    }

    private void AnimateToolbarEntrance()
    {
        ActionToolbar.Visibility = Visibility.Visible;
        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        ActionToolbar.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = ease
        });
        ToolbarTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = ease
        });
    }

    private Rectangle ConvertDipToPhysicalCrop(SelectionBounds bounds)
    {
        double scaleX = ActualWidth > 0 ? _virtualBoundsPx.Width / ActualWidth : 1.0;
        double scaleY = ActualHeight > 0 ? _virtualBoundsPx.Height / ActualHeight : 1.0;

        int x = (int)Math.Round(bounds.X * scaleX);
        int y = (int)Math.Round(bounds.Y * scaleY);
        int w = Math.Max(1, (int)Math.Round(bounds.Width * scaleX));
        int h = Math.Max(1, (int)Math.Round(bounds.Height * scaleY));

        return new Rectangle(x, y, w, h);
    }

    private void SaveToClipButton_Click(object sender, RoutedEventArgs e) => Complete(ScreenshotAction.SaveToLibraryAndCopy);
    private void SavePngButton_Click(object sender, RoutedEventArgs e) => Complete(ScreenshotAction.SavePngFile);
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Complete(_hasSelection ? ScreenshotAction.CopyToClipboard : ScreenshotAction.Cancel);

    private void Complete(ScreenshotAction action)
    {
        ChosenAction = action;
        DialogResult = action != ScreenshotAction.Cancel;
        Close();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        DesktopImage.Source = null;
        if (!ReferenceEquals(_crosshairCursor, Cursors.Cross))
            _crosshairCursor.Dispose();
    }
}
