using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AgyClip.Models;
using AgyClip.Native;

namespace AgyClip.Views;

public partial class ScreenshotOverlayWindow : Window
{
    private readonly Rectangle _virtualBoundsPx;
    private bool _isDragging;
    private bool _hasSelection;
    private System.Windows.Point _startDip;
    private Rect _selectionDip;

    public ScreenshotAction ChosenAction { get; private set; } = ScreenshotAction.Cancel;
    public Rectangle SelectedRegionPx { get; private set; }

    public ScreenshotOverlayWindow(Win32ScreenCapture.CapturedDesktop desktop)
    {
        InitializeComponent();
        _virtualBoundsPx = desktop.VirtualBoundsPx;
        DesktopImage.Source = desktop.FrozenSource;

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

        // Place initial hint pill near top-center of primary monitor
        var primaryLeftDip = (0 - _virtualBoundsPx.Left) / dpi.DpiScaleX;
        var primaryTopDip = (0 - _virtualBoundsPx.Top) / dpi.DpiScaleY;
        var primaryWidthDip = SystemParameters.PrimaryScreenWidth;
        Canvas.SetLeft(InitialHintPill, Math.Max(20, primaryLeftDip + (primaryWidthDip - 290) / 2.0));
        Canvas.SetTop(InitialHintPill, Math.Max(24, primaryTopDip + 36));

        Activate();
        Focus();
    }

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Complete(ScreenshotAction.Cancel);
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
        // Ignore clicks on the floating action toolbar buttons
        if (ActionToolbar.IsVisible && ActionToolbar.IsMouseOver)
            return;

        var pt = e.GetPosition(OverlayCanvas);

        // Double-click inside existing selection immediately copies
        if (e.ClickCount == 2 && _hasSelection && _selectionDip.Contains(pt))
        {
            Complete(ScreenshotAction.CopyToClipboard);
            e.Handled = true;
            return;
        }

        _isDragging = true;
        _hasSelection = false;
        _startDip = pt;
        _selectionDip = new Rect(pt, new System.Windows.Size(0, 0));

        InitialHintPill.Visibility = Visibility.Collapsed;
        ActionToolbar.Visibility = Visibility.Collapsed;
        UpdateSelectionVisuals(_selectionDip);
        RootGrid.CaptureMouse();
    }

    private void RootGrid_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDragging) return;

        var cur = e.GetPosition(OverlayCanvas);
        double x = Math.Clamp(Math.Min(_startDip.X, cur.X), 0, ActualWidth);
        double y = Math.Clamp(Math.Min(_startDip.Y, cur.Y), 0, ActualHeight);
        double x2 = Math.Clamp(Math.Max(_startDip.X, cur.X), 0, ActualWidth);
        double y2 = Math.Clamp(Math.Max(_startDip.Y, cur.Y), 0, ActualHeight);

        _selectionDip = new Rect(x, y, x2 - x, y2 - y);
        UpdateSelectionVisuals(_selectionDip);
    }

    private void RootGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;

        _isDragging = false;
        if (RootGrid.IsMouseCaptured)
            RootGrid.ReleaseMouseCapture();

        if (_selectionDip.Width < 4 || _selectionDip.Height < 4)
        {
            _hasSelection = false;
            SelectionCutoutGeo.Rect = Rect.Empty;
            SelectionBorder.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            ActionToolbar.Visibility = Visibility.Collapsed;
            InitialHintPill.Visibility = Visibility.Visible;
            return;
        }

        _hasSelection = true;
        SelectedRegionPx = ConvertDipToPhysicalCrop(_selectionDip);
        PositionActionToolbar(_selectionDip);
        ActionToolbar.Visibility = Visibility.Visible;
    }

    private void RootGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        Complete(ScreenshotAction.Cancel);
        e.Handled = true;
    }

    private void UpdateSelectionVisuals(Rect rect)
    {
        if (rect.Width < 1 || rect.Height < 1)
        {
            SelectionCutoutGeo.Rect = Rect.Empty;
            SelectionBorder.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            return;
        }

        SelectionCutoutGeo.Rect = rect;
        SelectionBorder.Visibility = Visibility.Visible;
        Canvas.SetLeft(SelectionBorder, rect.X - 2);
        Canvas.SetTop(SelectionBorder, rect.Y - 2);
        SelectionBorder.Width = rect.Width + 4;
        SelectionBorder.Height = rect.Height + 4;

        var pxRect = ConvertDipToPhysicalCrop(rect);
        SizeBadgeText.Text = $"{pxRect.Width} × {pxRect.Height} px";
        SizeBadge.Visibility = Visibility.Visible;

        double badgeTop = rect.Y >= 30 ? rect.Y - 28 : rect.Y + 6;
        double badgeLeft = Math.Clamp(rect.X, 4, Math.Max(4, ActualWidth - 110));
        Canvas.SetLeft(SizeBadge, badgeLeft);
        Canvas.SetTop(SizeBadge, badgeTop);
    }

    private void PositionActionToolbar(Rect rect)
    {
        ActionToolbar.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double tbWidth = ActionToolbar.DesiredSize.Width > 0 ? ActionToolbar.DesiredSize.Width : 310;
        double tbHeight = ActionToolbar.DesiredSize.Height > 0 ? ActionToolbar.DesiredSize.Height : 42;

        // Align to selection's right edge (clamped inside screen), below selection (or flip above/inside near bottom)
        double left = Math.Clamp(rect.Right - tbWidth, 8, Math.Max(8, ActualWidth - tbWidth - 8));
        double top;
        if (rect.Bottom + 10 + tbHeight <= ActualHeight - 8)
            top = rect.Bottom + 10;
        else if (rect.Top - 10 - tbHeight >= 8)
            top = rect.Top - 10 - tbHeight;
        else
            top = Math.Max(8, rect.Bottom - tbHeight - 10);

        Canvas.SetLeft(ActionToolbar, left);
        Canvas.SetTop(ActionToolbar, top);
    }

    private Rectangle ConvertDipToPhysicalCrop(Rect dipRect)
    {
        double scaleX = ActualWidth > 0 ? _virtualBoundsPx.Width / ActualWidth : 1.0;
        double scaleY = ActualHeight > 0 ? _virtualBoundsPx.Height / ActualHeight : 1.0;

        int x = (int)Math.Round(dipRect.X * scaleX);
        int y = (int)Math.Round(dipRect.Y * scaleY);
        int w = Math.Max(1, (int)Math.Round(dipRect.Width * scaleX));
        int h = Math.Max(1, (int)Math.Round(dipRect.Height * scaleY));

        return new Rectangle(x, y, w, h);
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e) => Complete(ScreenshotAction.CopyToClipboard);
    private void SaveToClipButton_Click(object sender, RoutedEventArgs e) => Complete(ScreenshotAction.SaveToLibraryAndCopy);
    private void SavePngButton_Click(object sender, RoutedEventArgs e) => Complete(ScreenshotAction.SavePngFile);
    private void CancelButton_Click(object sender, RoutedEventArgs e) => Complete(ScreenshotAction.Cancel);

    private void Complete(ScreenshotAction action)
    {
        ChosenAction = action;
        DialogResult = action != ScreenshotAction.Cancel;
        Close();
    }
}
