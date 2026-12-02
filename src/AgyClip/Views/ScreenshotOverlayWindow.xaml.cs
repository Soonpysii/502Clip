using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using Cursor = System.Windows.Input.Cursor;
using Cursors = System.Windows.Input.Cursors;

namespace AgyClip.Views;

public partial class ScreenshotOverlayWindow : Window
{
    private const double HandleHalfSize = 4.0;

    private readonly Rectangle _virtualBoundsPx;
    private readonly Func<Rectangle, bool>? _onSelectionCommitted;
    private readonly Border[] _handles;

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
        Func<Rectangle, bool>? onSelectionCommitted = null)
    {
        InitializeComponent();
        _virtualBoundsPx = desktop.VirtualBoundsPx;
        _onSelectionCommitted = onSelectionCommitted;
        DesktopImage.Source = desktop.FrozenSource;
        _handles = [HandleNW, HandleN, HandleNE, HandleE, HandleSE, HandleS, HandleSW, HandleW];

        Loaded += OnLoaded;
        KeyDown += OnKeyDown;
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
        Canvas.SetLeft(InitialHintPill, Math.Max(20, primaryLeftDip + (primaryWidthDip - 430) / 2.0));
        Canvas.SetTop(InitialHintPill, Math.Max(24, primaryTopDip + 36));

        Activate();
        Focus();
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

        // Double-clicking inside existing selection closes immediately (clipboard already populated)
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
            RootGrid.Cursor = Cursors.Cross;
            return;
        }

        _hasSelection = true;
        SelectedRegionPx = ConvertDipToPhysicalCrop(_selection);

        // Copying to clipboard is the default action right when selection or resize completes
        CopiedToClipboard = _onSelectionCommitted?.Invoke(SelectedRegionPx) ?? false;

        UpdateSelectionVisuals(_selection, showCopiedSuffix: CopiedToClipboard, showHandles: true);
        PositionActionToolbar(_selection);
        ActionToolbar.Visibility = Visibility.Visible;
        UpdateHoverCursor(e.GetPosition(OverlayCanvas));
    }

    private void RootGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        Complete(_hasSelection ? ScreenshotAction.CopyToClipboard : ScreenshotAction.Cancel);
        e.Handled = true;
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
            RootGrid.Cursor = Cursors.Cross;
            return;
        }

        RootGrid.Cursor = GetCursorForMode(ScreenshotSelectionGeometry.HitTest(_selection, pt.X, pt.Y));
    }

    private static Cursor GetCursorForMode(SelectionDragMode mode) => mode switch
    {
        SelectionDragMode.ResizeNW or SelectionDragMode.ResizeSE => Cursors.SizeNWSE,
        SelectionDragMode.ResizeNE or SelectionDragMode.ResizeSW => Cursors.SizeNESW,
        SelectionDragMode.ResizeN or SelectionDragMode.ResizeS => Cursors.SizeNS,
        SelectionDragMode.ResizeW or SelectionDragMode.ResizeE => Cursors.SizeWE,
        SelectionDragMode.MoveSelection => Cursors.SizeAll,
        _ => Cursors.Cross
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
            ? $"{pxRect.Width} × {pxRect.Height} px · 已复制到剪贴板"
            : $"{pxRect.Width} × {pxRect.Height} px";
        SizeBadge.Visibility = Visibility.Visible;

        double badgeTop = bounds.Y >= 30 ? bounds.Y - 28 : bounds.Y + 6;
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
}
