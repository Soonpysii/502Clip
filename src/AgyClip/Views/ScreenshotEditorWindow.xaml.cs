using System.Drawing;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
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

    private ScreenshotFrameStyle _preferredFrameStyle = ScreenshotFrameStyle.Minimal;
    private uint _frameBorderArgb = 0xFFD1D1D6;
    private ScreenshotFrameOptions _activeFrame = ScreenshotFrameOptions.None;
    private int _ocrGeneration;

    public ScreenshotEditorWindow(
        ScreenshotCacheEntry entry,
        byte[] rawPngBytes,
        Action<Win32ScreenCapture.CroppedImageData, IReadOnlyList<ScreenshotAnnotation>, ScreenshotFrameOptions> onSaveCache,
        Func<Win32ScreenCapture.CroppedImageData, bool> onCopyImage,
        Action<Win32ScreenCapture.CroppedImageData> onSaveToClip,
        Action<string> onCopyOcrText,
        Action<string> onSaveOcrText)
    {
        InitializeComponent();
        _entry = entry;
        _onSaveCache = onSaveCache;
        _onCopyImage = onCopyImage;
        _onSaveToClip = onSaveToClip;
        _onCopyOcrText = onCopyOcrText;
        _onSaveOcrText = onSaveOcrText;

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

        var ts = DateTimeOffset.FromUnixTimeMilliseconds(entry.CapturedAtUtc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var targetName = string.IsNullOrWhiteSpace(entry.TargetAppName)
            ? AppLocalization.T("Str_ShotCacheDesktopTarget")
            : entry.TargetAppName;
        TargetInfoText.Text = $"{targetName} · {ts}";
        MetaInfoText.Text = string.IsNullOrWhiteSpace(entry.TargetWindowTitle) ||
                            string.Equals(entry.TargetWindowTitle, targetName, StringComparison.OrdinalIgnoreCase)
            ? $"{_pixelWidth} × {_pixelHeight} px"
            : $"{entry.TargetWindowTitle} · {_pixelWidth} × {_pixelHeight} px";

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
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_ocrController.IsActive)
        {
            if (e.Key == Key.Escape)
            {
                ExitOcrMode();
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
            FrameStyleBar.Visibility = Visibility.Collapsed;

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
            return;
        }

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

    private async void OcrButton_Click(object sender, RoutedEventArgs e)
    {
        SetActiveTool(AnnotationTool.None);
        FrameStyleBar.Visibility = Visibility.Collapsed;
        MainToolbarRow.Visibility = Visibility.Collapsed;
        OcrActionBar.Visibility = Visibility.Visible;

        OcrOverlayHost.Width = _dipWidth;
        OcrOverlayHost.Height = _dipHeight;
        _ocrController.ShowLoading();

        int gen = ++_ocrGeneration;
        var result = await Task.Run(() =>
            WindowsOcrService.RecognizeBgraAsync(_rawBgraPixels, _pixelWidth, _pixelHeight, _stride, _scaleX, _scaleY));
        if (gen != _ocrGeneration || !IsLoaded || !_ocrController.IsActive)
            return;

        _ocrController.DisplayResult(result, _dipWidth, _dipHeight);
        SyncOcrToolbarState();
    }

    private void SyncOcrToolbarState()
    {
        int count = _ocrController.SelectedCount;
        bool hasAny = _ocrController.HasRecognizedText;

        OcrCopySelectedBtn.IsEnabled = count > 0;
        OcrCopySelectedBtn.Content = count > 0
            ? AppLocalization.F("Str_ShotOcrCopySelectedCount", count)
            : AppLocalization.T("Str_ShotOcrCopySelected");
        OcrSaveClipBtn.IsEnabled = hasAny;
        OcrCopyAllBtn.IsEnabled = hasAny;
        OcrSplitModeBtn.Content = AppLocalization.T(
            _ocrController.IsCharSplitMode ? "Str_ShotOcrSmartPhrase" : "Str_ShotOcrSplitChars");
    }

    private void OcrCopySelected_Click(object sender, RoutedEventArgs e)
    {
        var text = _ocrController.SelectedText;
        if (string.IsNullOrEmpty(text)) return;
        _onCopyOcrText(text);
        StatusFeedbackText.Text = AppLocalization.T("Str_ToastOcrCopied");
        ExitOcrMode();
    }

    private void OcrSaveClip_Click(object sender, RoutedEventArgs e)
    {
        var text = _ocrController.SelectedCount > 0 ? _ocrController.SelectedText : _ocrController.AllText;
        if (string.IsNullOrEmpty(text)) return;
        _onSaveOcrText(text);
        StatusFeedbackText.Text = AppLocalization.T("Str_ToastOcrCopied");
        ExitOcrMode();
    }

    private void OcrCopyAll_Click(object sender, RoutedEventArgs e)
    {
        var text = _ocrController.AllText;
        if (string.IsNullOrEmpty(text)) return;
        _onCopyOcrText(text);
        StatusFeedbackText.Text = AppLocalization.T("Str_ToastOcrCopied");
        ExitOcrMode();
    }

    private void OcrToggleSplitMode_Click(object sender, RoutedEventArgs e)
    {
        _ocrController.ToggleSplitMode(_dipWidth, _dipHeight);
        SyncOcrToolbarState();
    }

    private void OcrSelectAll_Click(object sender, RoutedEventArgs e) => _ocrController.SelectAll();
    private void OcrClearSelection_Click(object sender, RoutedEventArgs e) => _ocrController.ClearSelection();
    private void OcrBack_Click(object sender, RoutedEventArgs e) => ExitOcrMode();

    private void ExitOcrMode()
    {
        _ocrGeneration++;
        _ocrController.Hide();
        OcrActionBar.Visibility = Visibility.Collapsed;
        MainToolbarRow.Visibility = Visibility.Visible;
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
            StatusFeedbackText.Text = AppLocalization.F("Str_ToastShotCopied", rendered.Width, rendered.Height);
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
            FileName = ScreenshotCacheService.BuildSuggestedFileName(_entry.TargetAppName, _entry.CapturedAtUtc)
        };
        if (dialog.ShowDialog(this) == true)
        {
            File.WriteAllBytes(dialog.FileName, rendered.PngBytes);
            StatusFeedbackText.Text = AppLocalization.T("Str_ToastShotSavedPng");
        }
    }
}
