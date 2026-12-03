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
    private readonly Func<Rectangle, Task<bool>>? _onSelectionCommittedAsync;
    private readonly Action? _onOverlayVisible;
    private readonly Border[] _handles;
    private readonly Cursor _crosshairCursor;
    private readonly SolidColorBrush _swatchBrush = new(MediaColor.FromRgb(255, 255, 255));

    private SelectionDragMode _dragMode = SelectionDragMode.None;
    private SelectionBounds _dragOrigin;
    private System.Windows.Point _startDip;
    private SelectionBounds _selection;
    private bool _hasSelection;
    private int _commitGeneration;
    private Cursor? _lastAppliedCursor;

    public ScreenshotAction ChosenAction { get; private set; } = ScreenshotAction.Cancel;
    public Rectangle SelectedRegionPx { get; private set; }
    public bool CopiedToClipboard { get; private set; }

    public ScreenshotOverlayWindow(
        Win32ScreenCapture.CapturedDesktop desktop,
        DpiScale initialDpi,
        Func<Rectangle, Task<bool>>? onSelectionCommittedAsync = null,
        Action? onOverlayVisible = null)
    {
        InitializeComponent();
        _desktop = desktop;
        _virtualBoundsPx = desktop.VirtualBoundsPx;
        _onSelectionCommittedAsync = onSelectionCommittedAsync;
        _onOverlayVisible = onOverlayVisible;
        DesktopImage.Source = desktop.FrozenSource;
        ColorSwatchDot.Background = _swatchBrush;
        _handles = [HandleNW, HandleN, HandleNE, HandleE, HandleSE, HandleS, HandleSW, HandleW];

        // Process-cached colorful hardware crosshair cursor (zero per-launch GDI+ build latency)
        _crosshairCursor = Win32CursorHelper.GetSharedColorfulCrosshairCursor() ?? Cursors.Cross;
        Cursor = _crosshairCursor;
        SetGridCursor(_crosshairCursor);

        // Pre-position before Show() to eliminate frame-0 jump or black flash
        double sx = initialDpi.DpiScaleX > 0 ? initialDpi.DpiScaleX : 1.0;
        double sy = initialDpi.DpiScaleY > 0 ? initialDpi.DpiScaleY : 1.0;
        Left = _virtualBoundsPx.Left / sx;
        Top = _virtualBoundsPx.Top / sy;
        Width = _virtualBoundsPx.Width / sx;
        Height = _virtualBoundsPx.Height / sy;
        SyncFullScreenGeometry(Width, Height);

        Loaded += OnLoaded;
        ContentRendered += OnContentRendered;
        KeyDown += OnKeyDown;
        Closed += OnClosed;
    }

    private void SyncFullScreenGeometry(double w, double h)
    {
        HorizontalGuideLine.X2 = w;
        VerticalGuideLine.Y2 = h;
        ResetDimFullScreen(w, h);
    }

    private void ResetDimFullScreen(double w, double h)
    {
        Canvas.SetLeft(DimTop, 0);
        Canvas.SetTop(DimTop, 0);
        DimTop.Width = Math.Max(0, w);
        DimTop.Height = Math.Max(0, h);
        DimTop.Visibility = Visibility.Visible;

        DimBottom.Visibility = Visibility.Collapsed;
        DimLeft.Visibility = Visibility.Collapsed;
        DimRight.Visibility = Visibility.Collapsed;
    }

    private void UpdateDimStrips(SelectionBounds b)
    {
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        if (b.Width < 1 || b.Height < 1)
        {
            ResetDimFullScreen(w, h);
            return;
        }

        double x1 = Math.Clamp(b.X, 0, w);
        double y1 = Math.Clamp(b.Y, 0, h);
        double x2 = Math.Clamp(b.Right, x1, w);
        double y2 = Math.Clamp(b.Bottom, y1, h);
        double selH = Math.Max(0, y2 - y1);

        // Top strip
        Canvas.SetLeft(DimTop, 0);
        Canvas.SetTop(DimTop, 0);
        DimTop.Width = w;
        DimTop.Height = y1;
        DimTop.Visibility = y1 > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Bottom strip
        double bottomH = Math.Max(0, h - y2);
        Canvas.SetLeft(DimBottom, 0);
        Canvas.SetTop(DimBottom, y2);
        DimBottom.Width = w;
        DimBottom.Height = bottomH;
        DimBottom.Visibility = bottomH > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Left strip
        Canvas.SetLeft(DimLeft, 0);
        Canvas.SetTop(DimLeft, y1);
        DimLeft.Width = x1;
        DimLeft.Height = selH;
        DimLeft.Visibility = x1 > 0 && selH > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Right strip
        double rightW = Math.Max(0, w - x2);
        Canvas.SetLeft(DimRight, x2);
        Canvas.SetTop(DimRight, y1);
        DimRight.Width = rightW;
        DimRight.Height = selH;
        DimRight.Visibility = rightW > 0 && selH > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        Left = _virtualBoundsPx.Left / dpi.DpiScaleX;
        Top = _virtualBoundsPx.Top / dpi.DpiScaleY;
        Width = _virtualBoundsPx.Width / dpi.DpiScaleX;
        Height = _virtualBoundsPx.Height / dpi.DpiScaleY;
        SyncFullScreenGeometry(Width, Height);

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
        _onOverlayVisible?.Invoke();

        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        DimOverlayLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(110))
        {
            EasingFunction = ease
        });
        InitialHintPill.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = ease
        });
        HintPillTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = ease
        });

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
        _commitGeneration++;

        if (_dragMode == SelectionDragMode.NewSelection)
        {
            _hasSelection = false;
            CopiedToClipboard = false;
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
            CopiedToClipboard = false;
            ResetDimFullScreen(ActualWidth, ActualHeight);
            SelectionBorder.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            ActionToolbar.Visibility = Visibility.Collapsed;
            SetHandlesVisibility(Visibility.Collapsed);
            InitialHintPill.Visibility = Visibility.Visible;
            SetGridCursor(_crosshairCursor);
            UpdateAimingGuides(e.GetPosition(OverlayCanvas));
            return;
        }

        _hasSelection = true;
        SelectedRegionPx = ConvertDipToPhysicalCrop(_selection);
        CopiedToClipboard = false;

        // Present handles + ActionToolbar with 0ms latency while PNG/DIB encodes off the UI thread
        UpdateSelectionVisuals(_selection, showCopiedSuffix: false, showHandles: true);
        PositionActionToolbar(_selection);
        AnimateToolbarEntrance();
        UpdateHoverCursor(e.GetPosition(OverlayCanvas));

        int gen = ++_commitGeneration;
        var region = SelectedRegionPx;
        _ = CommitSelectionInBackgroundAsync(region, gen);
    }

    private async Task CommitSelectionInBackgroundAsync(Rectangle region, int generation)
    {
        if (_onSelectionCommittedAsync is null) return;

        bool copied = await _onSelectionCommittedAsync(region);
        if (generation != _commitGeneration || !IsLoaded)
            return;

        CopiedToClipboard = copied;
        if (copied && _hasSelection && _dragMode == SelectionDragMode.None)
        {
            var pxRect = ConvertDipToPhysicalCrop(_selection);
            SizeBadgeText.Text = AppLocalization.F("Str_ShotCopiedBadge", pxRect.Width, pxRect.Height);
        }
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

        HorizontalGuideTransform.Y = y;
        VerticalGuideTransform.X = x;
        if (HorizontalGuideLine.Visibility != Visibility.Visible)
        {
            HorizontalGuideLine.Visibility = Visibility.Visible;
            VerticalGuideLine.Visibility = Visibility.Visible;
        }

        int px = (int)Math.Round(x * (_virtualBoundsPx.Width / ActualWidth));
        int py = (int)Math.Round(y * (_virtualBoundsPx.Height / ActualHeight));
        var sample = _desktop.SamplePixel(px, py);

        _swatchBrush.Color = MediaColor.FromRgb(sample.R, sample.G, sample.B);
        CursorInfoText.Text = $"{px}, {py} · #{sample.R:X2}{sample.G:X2}{sample.B:X2}";
        if (CursorInfoPill.Visibility != Visibility.Visible)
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
            SetGridCursor(Cursors.Arrow);
            return;
        }

        if (!_hasSelection)
        {
            SetGridCursor(_crosshairCursor);
            return;
        }

        SetGridCursor(GetCursorForMode(ScreenshotSelectionGeometry.HitTest(_selection, pt.X, pt.Y)));
    }

    private void SetGridCursor(Cursor cursor)
    {
        if (ReferenceEquals(_lastAppliedCursor, cursor))
            return;

        _lastAppliedCursor = cursor;
        RootGrid.Cursor = cursor;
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
            ResetDimFullScreen(ActualWidth, ActualHeight);
            SelectionBorder.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            SetHandlesVisibility(Visibility.Collapsed);
            return;
        }

        UpdateDimStrips(bounds);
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
        ActionToolbar.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130))
        {
            EasingFunction = ease
        });
        ToolbarTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(140))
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
        _commitGeneration++;
        DesktopImage.Source = null;
    }
}
