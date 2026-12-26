using System.Drawing;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.Views.Controllers;
using Cursors = System.Windows.Input.Cursors;
using MediaColor = System.Windows.Media.Color;
using RadioButton = System.Windows.Controls.RadioButton;

namespace AgyClip.Views;

/// <summary>
/// Centered Apple-style non-destructive re-editor for cached screenshots:
/// loads raw PNG + restores editable vector annotations & image frame + supports Big-Bang OCR.
/// </summary>
public partial class ScreenshotEditorWindow : Window
{
    private readonly ScreenshotCacheEntry _entry;
    private readonly byte[] _rawBgraPixels;
    private readonly int _pixelWidth;
    private readonly int _pixelHeight;
    private readonly int _stride;
    private readonly double _dipWidth;
    private readonly double _dipHeight;
    private readonly double _scaleX;
    private readonly double _scaleY;
    private readonly ToggleButton[] _toolButtons;
    private readonly ScreenshotAnnotationCanvasController _annotationController;
    private readonly ScreenshotOcrOverlayController _ocrController;

    private readonly Action<Win32ScreenCapture.CroppedImageData, IReadOnlyList<ScreenshotAnnotation>, ScreenshotFrameOptions> _onSaveCache;
    private readonly Func<Win32ScreenCapture.CroppedImageData, bool> _onCopyImage;
    private readonly Action<Win32ScreenCapture.CroppedImageData> _onSaveToClip;
    private readonly Action<string> _onCopyOcrText;
    private readonly Action<string> _onSaveOcrText;
    private readonly Action<string?>? _onRename;
    private readonly bool _autoStartOcr;

    private const double MinZoom = 0.25;
    private const double MaxZoom = 4.00;
    private double _zoomScale = 1.0;
    private double _fitScale = 1.0;
    private bool _isAutoFitMode = true;
    private bool _isPanning;
    private bool _isSpaceHeld;
    private bool _isRenaming;
    private System.Windows.Point _panStartPoint;
    private double _panStartOffsetX;
    private double _panStartOffsetY;

    private ScreenshotFrameStyle _preferredFrameStyle = ScreenshotFrameStyle.Minimal;
    private uint _frameBorderArgb = 0xFFD1D1D6;
    private ScreenshotFrameOptions _activeFrame = ScreenshotFrameOptions.None;
    private int _ocrGeneration;
    private readonly List<Run> _ocrSideRuns = new();
    private static readonly SolidColorBrush OcrSideSelectedBg = new(MediaColor.FromRgb(37, 99, 235));
    private static readonly SolidColorBrush OcrSideNormalFg = new(MediaColor.FromRgb(229, 229, 234));

    public ScreenshotEditorWindow(
        ScreenshotCacheEntry entry,
        byte[] rawPngBytes,
        Action<Win32ScreenCapture.CroppedImageData, IReadOnlyList<ScreenshotAnnotation>, ScreenshotFrameOptions> onSaveCache,
        Func<Win32ScreenCapture.CroppedImageData, bool> onCopyImage,
        Action<Win32ScreenCapture.CroppedImageData> onSaveToClip,
        Action<string> onCopyOcrText,
        Action<string> onSaveOcrText,
        Action<string?>? onRename = null,
        bool autoStartOcr = false)
    {
        InitializeComponent();
        _entry = entry;
        _onSaveCache = onSaveCache;
        _onCopyImage = onCopyImage;
        _onSaveToClip = onSaveToClip;
        _onCopyOcrText = onCopyOcrText;
        _onSaveOcrText = onSaveOcrText;
        _onRename = onRename;
        _autoStartOcr = autoStartOcr;
        if (_autoStartOcr)
            Width = 1040;
        if (_onRename is null)
            RenameTitleBtn.Visibility = Visibility.Collapsed;

        var decoded = Win32ScreenCapture.DecodePngToBgra(rawPngBytes);
        _rawBgraPixels = decoded.BgraPixels;
        _pixelWidth = decoded.Width;
        _pixelHeight = decoded.Height;
        _stride = decoded.Stride;
        _scaleX = entry.ScaleX > 0 ? entry.ScaleX : 1.0;
        _scaleY = entry.ScaleY > 0 ? entry.ScaleY : 1.0;
        _dipWidth = Math.Max(1, _pixelWidth / _scaleX);
        _dipHeight = Math.Max(1, _pixelHeight / _scaleY);

        SourceImage.Source = decoded.FrozenSource;
        CanvasSurface.Width = _dipWidth;
        CanvasSurface.Height = _dipHeight;
        SourceImage.Width = _dipWidth;
        SourceImage.Height = _dipHeight;

        RefreshHeaderTitle();

        _toolButtons = [RectToolBtn, EllipseToolBtn, ArrowToolBtn, PenToolBtn, MosaicToolBtn, TextToolBtn, StepNumberToolBtn];
        _annotationController = new ScreenshotAnnotationCanvasController(
            AnnotationCanvas,
            _rawBgraPixels,
            _pixelWidth,
            _pixelHeight,
            _stride,
            OnAnnotationsChanged);
        _annotationController.UpdateSelectionFrame(0, 0, _dipWidth, _dipHeight, _scaleX, _scaleY);
        _annotationController.LoadAnnotations(entry.Annotations);
        UndoBtn.IsEnabled = _annotationController.HasAnnotations;

        _ocrController = new ScreenshotOcrOverlayController(OcrOverlayHost);
        _ocrController.SelectionChanged += (_, _) => SyncOcrToolbarState();
        _ocrController.QuickCopyRequested += (_, text) =>
        {
            _onCopyOcrText(text);
            StatusFeedbackText.Text = AppLocalization.T("Str_ToastOcrCopied");
            ExitOcrMode();
        };
        _ocrController.QuickSaveToClipRequested += (_, text) =>
        {
            _onSaveOcrText(text);
            StatusFeedbackText.Text = AppLocalization.T("Str_ToastOcrCopied");
            ExitOcrMode();
        };

        // Restore saved frame configuration
        var savedFrame = entry.Frame ?? ScreenshotFrameOptions.None;
        _frameBorderArgb = savedFrame.BorderArgb != 0 ? savedFrame.BorderArgb : 0xFFD1D1D6;
        if (savedFrame.Style != ScreenshotFrameStyle.None)
        {
            _preferredFrameStyle = savedFrame.Style;
            _activeFrame = savedFrame;
            FrameToolBtn.IsChecked = true;
        }
        SyncFrameControls();
        ApplyFramePreview();

        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;
        Loaded += OnWindowLoaded;
        StateChanged += OnWindowStateChanged;
        CanvasScrollViewer.SizeChanged += OnCanvasViewportSizeChanged;
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        // Force topmost foreground activation even when opened from WS_EX_NOACTIVATE floating bar
        Topmost = true;
        Activate();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            Win32WindowStyles.ForceForegroundWindow(hwnd);

        ApplyFitZoom(resetScrollToTop: true);
        if (_autoStartOcr)
            BeginOcrRecognition();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        _isAutoFitMode = true;
        Dispatcher.BeginInvoke(
            new Action(() => ApplyFitZoom()),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void OnCanvasViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsLoaded && _isAutoFitMode)
            ApplyFitZoom();
    }

    private void RefreshHeaderTitle()
    {
        var ts = DateTimeOffset.FromUnixTimeMilliseconds(_entry.CapturedAtUtc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var targetName = string.IsNullOrWhiteSpace(_entry.TargetAppName)
            ? AppLocalization.T("Str_ShotCacheDesktopTarget")
            : _entry.TargetAppName;
        TargetInfoText.Text = !string.IsNullOrWhiteSpace(_entry.CustomTitle)
            ? _entry.CustomTitle.Trim()
            : $"{targetName} · {ts}";
        MetaInfoText.Text = !string.IsNullOrWhiteSpace(_entry.CustomTitle)
            ? $"{targetName} · {_pixelWidth} × {_pixelHeight} px"
            : (string.IsNullOrWhiteSpace(_entry.TargetWindowTitle) ||
               string.Equals(_entry.TargetWindowTitle, targetName, StringComparison.OrdinalIgnoreCase)
                ? $"{_pixelWidth} × {_pixelHeight} px"
                : $"{_entry.TargetWindowTitle} · {_pixelWidth} × {_pixelHeight} px");
    }

    private void RenameTitleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_onRename is null) return;
        _isRenaming = true;
        TargetInfoText.Visibility = Visibility.Collapsed;
        RenameTitleBtn.Visibility = Visibility.Collapsed;
        RenameTextBox.Text = _entry.CustomTitle ?? string.Empty;
        RenameTextBox.Visibility = Visibility.Visible;
        RenameTextBox.Focus();
        RenameTextBox.SelectAll();
    }

    private void RenameTextBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitInlineRename(save: true);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CommitInlineRename(save: false);
            e.Handled = true;
        }
    }

    private void RenameTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_isRenaming)
            CommitInlineRename(save: true);
    }

    private void CommitInlineRename(bool save)
    {
        if (!_isRenaming) return;
        _isRenaming = false;

        if (save && _onRename is not null)
        {
            var newTitle = RenameTextBox.Text.Trim();
            _entry.CustomTitle = newTitle;
            _onRename(newTitle);
            RefreshHeaderTitle();
            StatusFeedbackText.Text = AppLocalization.T("Str_ToastShotRenamed");
        }

        RenameTextBox.Visibility = Visibility.Collapsed;
        TargetInfoText.Visibility = Visibility.Visible;
        if (_onRename is not null)
            RenameTitleBtn.Visibility = Visibility.Visible;
    }

    public static double ComputeFitZoomScale(
        double viewportW,
        double viewportH,
        double contentW,
        double contentH,
        bool allowUpscale,
        double minZoom = MinZoom,
        double maxZoom = MaxZoom)
    {
        bool isLongImage = contentH > contentW * 2.0;
        double maxAllowed = allowUpscale ? maxZoom : 1.0;
        double fit = isLongImage
            ? (viewportW - 20) / Math.Max(1, contentW)
            : Math.Min(viewportW / Math.Max(1, contentW), viewportH / Math.Max(1, contentH));
        return Math.Max(minZoom, Math.Min(maxAllowed, fit));
    }

    private void ApplyFitZoom(bool resetScrollToTop = false)
    {
        double vw = Math.Max(200, CanvasScrollViewer.ViewportWidth - 36);
        double vh = Math.Max(160, CanvasScrollViewer.ViewportHeight - 36);
        double frameExtra = _activeFrame.Style switch
        {
            ScreenshotFrameStyle.Card => 28,
            ScreenshotFrameStyle.Elevated => 40,
            _ => 6
        };
        double contentW = _dipWidth + frameExtra;
        double contentH = _dipHeight + frameExtra;

        bool isLongImage = contentH > contentW * 2.0;
        bool allowUpscale = WindowState == WindowState.Maximized;
        _fitScale = ComputeFitZoomScale(vw, vh, contentW, contentH, allowUpscale, MinZoom, MaxZoom);
        SetZoom(_fitScale, anchorPoint: null, isUserManualZoom: false);
        if (resetScrollToTop && isLongImage)
            CanvasScrollViewer.ScrollToVerticalOffset(0);
    }

    private void SetZoom(double newScale, System.Windows.Point? anchorPoint, bool isUserManualZoom = true)
    {
        if (isUserManualZoom)
            _isAutoFitMode = false;

        double clamped = Math.Max(MinZoom, Math.Min(MaxZoom, Math.Round(newScale, 3)));
        double oldScale = _zoomScale;
        if (Math.Abs(clamped - oldScale) < 0.001)
        {
            ZoomPercentText.Text = $"{Math.Round(clamped * 100)}%";
            return;
        }

        double relX = 0.5, relY = 0.5;
        if (anchorPoint.HasValue && CanvasScrollViewer.ExtentWidth > 0 && CanvasScrollViewer.ExtentHeight > 0)
        {
            relX = (CanvasScrollViewer.HorizontalOffset + anchorPoint.Value.X) / CanvasScrollViewer.ExtentWidth;
            relY = (CanvasScrollViewer.VerticalOffset + anchorPoint.Value.Y) / CanvasScrollViewer.ExtentHeight;
        }

        _zoomScale = clamped;
        CanvasZoomTransform.ScaleX = clamped;
        CanvasZoomTransform.ScaleY = clamped;
        ZoomPercentText.Text = $"{Math.Round(clamped * 100)}%";
        UpdateIdleCanvasCursor();

        if (anchorPoint.HasValue)
        {
            CanvasScrollViewer.UpdateLayout();
            double targetH = relX * CanvasScrollViewer.ExtentWidth - anchorPoint.Value.X;
            double targetV = relY * CanvasScrollViewer.ExtentHeight - anchorPoint.Value.Y;
            CanvasScrollViewer.ScrollToHorizontalOffset(Math.Max(0, Math.Min(CanvasScrollViewer.ScrollableWidth, targetH)));
            CanvasScrollViewer.ScrollToVerticalOffset(Math.Max(0, Math.Min(CanvasScrollViewer.ScrollableHeight, targetV)));
        }
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => SetZoom(_zoomScale * 1.18, anchorPoint: null);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => SetZoom(_zoomScale / 1.18, anchorPoint: null);

    private void ZoomResetToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isAutoFitMode && Math.Abs(_zoomScale - 1.0) >= 0.02)
        {
            SetZoom(1.0, anchorPoint: null, isUserManualZoom: true);
        }
        else
        {
            _isAutoFitMode = true;
            ApplyFitZoom();
        }
    }

    private void CanvasScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        bool isTallScrollable = _dipHeight > _dipWidth * 1.8 && CanvasScrollViewer.ScrollableHeight > 20;
        // Allow seamless scroll-wheel zoom in OCR mode too (just like WeChat OCR viewer!)
        bool wheelZoom = ctrl || (_annotationController.ActiveTool == AnnotationTool.None && !isTallScrollable);

        if (wheelZoom)
        {
            double factor = e.Delta > 0 ? 1.14 : (1.0 / 1.14);
            SetZoom(_zoomScale * factor, e.GetPosition(CanvasScrollViewer));
            e.Handled = true;
        }
    }

    private void CanvasScrollViewer_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_isRenaming) return;

        bool canScroll = CanvasScrollViewer.ScrollableWidth > 1 || CanvasScrollViewer.ScrollableHeight > 1;
        bool wantPan = e.ChangedButton == MouseButton.Middle ||
                       (e.ChangedButton == MouseButton.Left && (_isSpaceHeld || (canScroll && !_ocrController.IsActive && _annotationController.ActiveTool == AnnotationTool.None)));

        if (wantPan)
        {
            _isPanning = true;
            _panStartPoint = e.GetPosition(CanvasScrollViewer);
            _panStartOffsetX = CanvasScrollViewer.HorizontalOffset;
            _panStartOffsetY = CanvasScrollViewer.VerticalOffset;
            CanvasScrollViewer.Cursor = Cursors.ScrollAll;
            CanvasScrollViewer.CaptureMouse();
            e.Handled = true;
        }
    }

    private void CanvasScrollViewer_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isPanning) return;
        var pos = e.GetPosition(CanvasScrollViewer);
        CanvasScrollViewer.ScrollToHorizontalOffset(Math.Max(0, Math.Min(CanvasScrollViewer.ScrollableWidth, _panStartOffsetX - (pos.X - _panStartPoint.X))));
        CanvasScrollViewer.ScrollToVerticalOffset(Math.Max(0, Math.Min(CanvasScrollViewer.ScrollableHeight, _panStartOffsetY - (pos.Y - _panStartPoint.Y))));
        e.Handled = true;
    }

    private void CanvasScrollViewer_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning) return;
        _isPanning = false;
        if (CanvasScrollViewer.IsMouseCaptured)
            CanvasScrollViewer.ReleaseMouseCapture();
        CanvasScrollViewer.Cursor = Cursors.Arrow;
        UpdateIdleCanvasCursor();
        e.Handled = true;
    }

    private void UpdateIdleCanvasCursor()
    {
        if (_annotationController.ActiveTool != AnnotationTool.None) return;
        bool canScroll = CanvasScrollViewer.ScrollableWidth > 1 || CanvasScrollViewer.ScrollableHeight > 1;
        CanvasSurface.Cursor = (_isSpaceHeld || canScroll) ? Cursors.Hand : Cursors.Arrow;
    }

    private void OnPreviewKeyUp(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Space)
        {
            _isSpaceHeld = false;
            UpdateIdleCanvasCursor();
        }
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_isRenaming) return;

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        if (ctrl && !_annotationController.IsEditingText)
        {
            if (e.Key is Key.OemPlus or Key.Add)
            {
                SetZoom(_zoomScale * 1.18, anchorPoint: null);
                e.Handled = true;
                return;
            }
            if (e.Key is Key.OemMinus or Key.Subtract)
            {
                SetZoom(_zoomScale / 1.18, anchorPoint: null);
                e.Handled = true;
                return;
            }
            if (e.Key is Key.D0 or Key.NumPad0)
            {
                _isAutoFitMode = true;
                ApplyFitZoom();
                e.Handled = true;
                return;
            }
            if (e.Key is Key.D1 or Key.NumPad1)
            {
                SetZoom(1.0, anchorPoint: null);
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Space && !_annotationController.IsEditingText)
        {
            _isSpaceHeld = true;
            UpdateIdleCanvasCursor();
        }

        if (_ocrController.IsActive)
        {
            if (e.Key == Key.Escape)
            {
                if (_autoStartOcr) Close();
                else ExitOcrMode();
                e.Handled = true;
            }
            else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                var text = _ocrController.SelectedCount > 0 ? _ocrController.SelectedText : _ocrController.AllText;
                if (!string.IsNullOrEmpty(text))
                {
                    _onCopyOcrText(text);
                    StatusFeedbackText.Text = AppLocalization.T("Str_ToastOcrCopied");
                }
                e.Handled = true;
            }
            else if (e.Key == Key.A && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                _ocrController.SelectAll();
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Z && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && !_annotationController.IsEditingText)
        {
            if (_annotationController.Undo())
                e.Handled = true;
            return;
        }

        if (!_annotationController.IsEditingText && e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void CanvasSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_ocrController.IsActive) return;

        var pt = e.GetPosition(CanvasSurface);
        if (_annotationController.TryBeginInteraction(pt))
        {
            if (_annotationController.IsDrawing)
                CanvasSurface.CaptureMouse();
            e.Handled = true;
        }
    }

    private void CanvasSurface_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_ocrController.IsActive) return;
        if (_annotationController.IsDrawing)
            _annotationController.UpdateDrawing(e.GetPosition(CanvasSurface));
    }

    private void CanvasSurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_ocrController.IsActive) return;
        if (_annotationController.IsDrawing)
        {
            if (CanvasSurface.IsMouseCaptured)
                CanvasSurface.ReleaseMouseCapture();
            _annotationController.FinishDrawing(e.GetPosition(CanvasSurface));
        }
    }

    private void OnAnnotationsChanged()
    {
        UndoBtn.IsEnabled = _annotationController.HasAnnotations;
    }

    private void ToolButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton btn || btn.Tag is not string tag) return;
        if (!Enum.TryParse<AnnotationTool>(tag, out var tool)) return;
        SetActiveTool(btn.IsChecked == true ? tool : AnnotationTool.None);
    }

    private void SetActiveTool(AnnotationTool tool)
    {
        if (_annotationController.IsEditingText)
            _annotationController.CommitPendingText();

        _annotationController.ActiveTool = tool;
        foreach (var tb in _toolButtons)
        {
            bool match = tb.Tag is string s && Enum.TryParse<AnnotationTool>(s, out var t) && t == tool;
            tb.IsChecked = match;
        }

        AnnotationStyleBar.Visibility = tool != AnnotationTool.None ? Visibility.Visible : Visibility.Collapsed;
        ColorSwatchesPanel.Visibility = tool == AnnotationTool.Mosaic ? Visibility.Collapsed : Visibility.Visible;
        if (tool != AnnotationTool.None)
        {
            if (_ocrController.IsActive) ExitOcrMode();
            FrameStyleBar.Visibility = Visibility.Collapsed;
        }

        CanvasSurface.Cursor = tool switch
        {
            AnnotationTool.None => Cursors.Arrow,
            AnnotationTool.Text => Cursors.IBeam,
            _ => Cursors.Cross
        };
    }

    private void FrameButton_Click(object sender, RoutedEventArgs e)
    {
        bool enable = FrameToolBtn.IsChecked == true;
        _activeFrame = enable
            ? new ScreenshotFrameOptions(_preferredFrameStyle, _frameBorderArgb, 2)
            : ScreenshotFrameOptions.None;

        if (enable)
        {
            SetActiveTool(AnnotationTool.None);
            FrameStyleBar.Visibility = Visibility.Visible;
        }
        else
        {
            FrameStyleBar.Visibility = Visibility.Collapsed;
        }

        ApplyFramePreview();
    }

    private void FrameStyle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string tag &&
            Enum.TryParse<ScreenshotFrameStyle>(tag, out var style))
        {
            _preferredFrameStyle = style;
            FrameToolBtn.IsChecked = true;
            _activeFrame = new ScreenshotFrameOptions(_preferredFrameStyle, _frameBorderArgb, 2);
            ApplyFramePreview();
        }
    }

    private void FrameColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string hex &&
            uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint argb))
        {
            _frameBorderArgb = argb;
            if (FrameToolBtn.IsChecked == true)
            {
                _activeFrame = new ScreenshotFrameOptions(_preferredFrameStyle, _frameBorderArgb, 2);
                ApplyFramePreview();
            }
        }
    }

    private void SyncFrameControls()
    {
        FrameMinimalRadio.IsChecked = _preferredFrameStyle == ScreenshotFrameStyle.Minimal;
        FrameCardRadio.IsChecked = _preferredFrameStyle == ScreenshotFrameStyle.Card;
        FrameElevatedRadio.IsChecked = _preferredFrameStyle == ScreenshotFrameStyle.Elevated;

        FrameColorSilver.IsChecked = _frameBorderArgb == 0xFFD1D1D6;
        FrameColorDark.IsChecked = _frameBorderArgb == 0xFF1D1D1F;
        FrameColorOrange.IsChecked = _frameBorderArgb == 0xFFFF6B00;
        FrameColorBlue.IsChecked = _frameBorderArgb == 0xFF007AFF;
    }

    private void ApplyFramePreview()
    {
        if (_activeFrame.Style == ScreenshotFrameStyle.None)
        {
            FrameContainer.Background = System.Windows.Media.Brushes.Transparent;
            FrameContainer.BorderThickness = new Thickness(0);
            FrameContainer.Padding = new Thickness(0);
            FrameContainer.CornerRadius = new CornerRadius(0);
        }
        else
        {
            var borderBrush = new SolidColorBrush(MediaColor.FromArgb(
                (byte)((_activeFrame.BorderArgb >> 24) & 0xFF),
                (byte)((_activeFrame.BorderArgb >> 16) & 0xFF),
                (byte)((_activeFrame.BorderArgb >> 8) & 0xFF),
                (byte)(_activeFrame.BorderArgb & 0xFF)));

            switch (_activeFrame.Style)
            {
                case ScreenshotFrameStyle.Minimal:
                    FrameContainer.Background = System.Windows.Media.Brushes.Transparent;
                    FrameContainer.BorderBrush = borderBrush;
                    FrameContainer.BorderThickness = new Thickness(2.5);
                    FrameContainer.Padding = new Thickness(0);
                    FrameContainer.CornerRadius = new CornerRadius(0);
                    break;

                case ScreenshotFrameStyle.Card:
                    FrameContainer.Background = new SolidColorBrush(MediaColor.FromRgb(247, 247, 249));
                    FrameContainer.BorderBrush = borderBrush;
                    FrameContainer.BorderThickness = new Thickness(1.5);
                    FrameContainer.Padding = new Thickness(12);
                    FrameContainer.CornerRadius = new CornerRadius(10);
                    break;

                case ScreenshotFrameStyle.Elevated:
                    FrameContainer.Background = new SolidColorBrush(MediaColor.FromRgb(242, 243, 247));
                    FrameContainer.BorderBrush = borderBrush;
                    FrameContainer.BorderThickness = new Thickness(2);
                    FrameContainer.Padding = new Thickness(18);
                    FrameContainer.CornerRadius = new CornerRadius(12);
                    break;
            }
        }

        if (IsLoaded && _isAutoFitMode)
        {
            Dispatcher.BeginInvoke(
                new Action(() => ApplyFitZoom()),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private void StrokeSize_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string s &&
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double size))
        {
            _annotationController.ActiveStrokeWidth = size;
        }
    }

    private void ColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string hex &&
            uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint argb))
        {
            _annotationController.ActiveArgbColor = argb;
        }
    }

    private void UndoButton_Click(object sender, RoutedEventArgs e) => _annotationController.Undo();

    private void OcrButton_Click(object sender, RoutedEventArgs e)
    {
        if (_ocrController.IsActive)
            ExitOcrMode();
        else
            BeginOcrRecognition();
    }

    private async void BeginOcrRecognition()
    {
        SetActiveTool(AnnotationTool.None);
        FrameStyleBar.Visibility = Visibility.Collapsed;
        OcrToolBtn.IsChecked = true;
        OcrSidePanel.Visibility = Visibility.Visible;
        SetOcrSidePlainText(AppLocalization.T("Str_ShotOcrRecognizing"));

        OcrOverlayHost.Width = _dipWidth;
        OcrOverlayHost.Height = _dipHeight;
        _ocrController.ShowLoading();

        int gen = ++_ocrGeneration;
        var result = await Task.Run(() =>
            WindowsOcrService.RecognizeBgraAsync(_rawBgraPixels, _pixelWidth, _pixelHeight, _stride, _scaleX, _scaleY));
        if (gen != _ocrGeneration || !IsLoaded || !_ocrController.IsActive)
            return;

        _ocrController.DisplayResult(result, _dipWidth, _dipHeight);
        if (_ocrController.HasRecognizedText)
            RebuildOcrSideDocument();
        else
            SetOcrSidePlainText(AppLocalization.T(result.ErrorKey ?? "Str_ShotOcrEmpty"));
        SyncOcrToolbarState();
    }

    private void SetOcrSidePlainText(string message)
    {
        _ocrSideRuns.Clear();
        var doc = new FlowDocument { PagePadding = new Thickness(0) };
        doc.Blocks.Add(new Paragraph(new Run(message) { Foreground = OcrSideNormalFg }) { Margin = new Thickness(0, 0, 0, 4) });
        OcrSideRichText.Document = doc;
    }

    private void RebuildOcrSideDocument()
    {
        _ocrSideRuns.Clear();
        var doc = new FlowDocument { PagePadding = new Thickness(0) };
        var tokens = _ocrController.CurrentTokens;
        Paragraph? curPara = null;
        int curLine = -1;
        string? prevText = null;

        for (int i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (tok.LineIndex != curLine || curPara is null)
            {
                curLine = tok.LineIndex;
                curPara = new Paragraph { Margin = new Thickness(0, 0, 0, 5), LineHeight = 20 };
                doc.Blocks.Add(curPara);
                prevText = null;
            }
            else if (prevText is not null && BigBangTokenizer.NeedsSpace(prevText, tok.Text))
            {
                curPara.Inlines.Add(new Run(" ") { Foreground = OcrSideNormalFg });
            }

            var run = new Run(tok.Text)
            {
                Foreground = OcrSideNormalFg,
                Background = System.Windows.Media.Brushes.Transparent
            };
            curPara.Inlines.Add(run);
            _ocrSideRuns.Add(run);
            prevText = tok.Text;
        }

        OcrSideRichText.Document = doc;
        SyncOcrSideHighlight();
    }

    private void SyncOcrSideHighlight()
    {
        if (_ocrSideRuns.Count == 0) return;
        var selected = _ocrController.GetSelectedTokenIndices();
        Run? firstSelected = null;

        for (int i = 0; i < _ocrSideRuns.Count; i++)
        {
            bool isSel = selected.Contains(i);
            var run = _ocrSideRuns[i];
            if (isSel)
            {
                run.Background = OcrSideSelectedBg;
                run.Foreground = System.Windows.Media.Brushes.White;
                firstSelected ??= run;
            }
            else
            {
                run.Background = System.Windows.Media.Brushes.Transparent;
                run.Foreground = OcrSideNormalFg;
            }
        }

        if (firstSelected is not null)
        {
            if (OcrSidePanel.Visibility != Visibility.Visible)
                OcrSidePanel.Visibility = Visibility.Visible;
            try { firstSelected.BringIntoView(); } catch { }
        }
    }

    private void OcrSideCopy_Click(object sender, RoutedEventArgs e)
    {
        var sideSelection = OcrSideRichText.Selection?.Text;
        var text = !string.IsNullOrWhiteSpace(sideSelection)
            ? sideSelection
            : (_ocrController.SelectedCount > 0 ? _ocrController.SelectedText : _ocrController.AllText);
        if (string.IsNullOrEmpty(text)) return;
        _onCopyOcrText(text);
        StatusFeedbackText.Text = AppLocalization.T("Str_ToastOcrCopied");
    }

    private void OcrSideSave_Click(object sender, RoutedEventArgs e)
    {
        var sideSelection = OcrSideRichText.Selection?.Text;
        var text = !string.IsNullOrWhiteSpace(sideSelection)
            ? sideSelection
            : (_ocrController.SelectedCount > 0 ? _ocrController.SelectedText : _ocrController.AllText);
        if (string.IsNullOrEmpty(text)) return;
        _onSaveOcrText(text);
        StatusFeedbackText.Text = AppLocalization.T("Str_ToastOcrCopied");
    }

    private void SyncOcrToolbarState()
    {
        SyncOcrSideHighlight();
    }

    private void OcrBack_Click(object sender, RoutedEventArgs e) => ExitOcrMode();

    private void ExitOcrMode()
    {
        _ocrGeneration++;
        _ocrController.Hide();
        OcrSidePanel.Visibility = Visibility.Collapsed;
        OcrToolBtn.IsChecked = false;
    }

    private Win32ScreenCapture.CroppedImageData RenderCurrentImage()
    {
        _annotationController.CommitPendingText();
        var annotations = _annotationController.SnapshotAnnotations();
        return Win32ScreenCapture.CropToPngAndDib(
            _rawBgraPixels,
            _pixelWidth,
            _pixelHeight,
            _stride,
            new Rectangle(0, 0, _pixelWidth, _pixelHeight),
            annotations,
            _scaleX,
            _scaleY,
            _activeFrame);
    }

    private void SaveChangesButton_Click(object sender, RoutedEventArgs e)
    {
        var rendered = RenderCurrentImage();
        _onSaveCache(rendered, _annotationController.SnapshotAnnotations(), _activeFrame);
        Close();
    }

    private void CopyImageButton_Click(object sender, RoutedEventArgs e)
    {
        var rendered = RenderCurrentImage();
        if (_onCopyImage(rendered))
            Close();
    }

    private void SaveToClipButton_Click(object sender, RoutedEventArgs e)
    {
        var rendered = RenderCurrentImage();
        _onSaveToClip(rendered);
        Close();
    }

    private void SavePngButton_Click(object sender, RoutedEventArgs e)
    {
        var rendered = RenderCurrentImage();
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = AppLocalization.T("Str_ShotSaveDialogTitle"),
            Filter = "PNG (*.png)|*.png",
            FileName = ScreenshotCacheService.BuildSuggestedFileName(
                !string.IsNullOrWhiteSpace(_entry.CustomTitle) ? _entry.CustomTitle : _entry.TargetAppName,
                _entry.CapturedAtUtc)
        };
        if (dialog.ShowDialog(this) == true)
        {
            File.WriteAllBytes(dialog.FileName, rendered.PngBytes);
            StatusFeedbackText.Text = AppLocalization.T("Str_ToastShotSavedPng");
        }
    }
}
