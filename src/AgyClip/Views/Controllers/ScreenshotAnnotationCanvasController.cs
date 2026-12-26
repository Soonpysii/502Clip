using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using Image = System.Windows.Controls.Image;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;
using TextBox = System.Windows.Controls.TextBox;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Manages interactive vector + circled step-number + mosaic + inline-text annotations on a
/// selection-clipped canvas. Shared seamlessly by both live ScreenshotOverlayWindow and
/// non-destructive ScreenshotEditorWindow.
/// </summary>
public sealed class ScreenshotAnnotationCanvasController
{
    private readonly Canvas _canvas;
    private readonly byte[] _sourcePixels;
    private readonly int _sourcePixelWidth;
    private readonly int _sourcePixelHeight;
    private readonly int _sourceStride;
    private readonly Action _onAnnotationsChanged;
    private readonly List<ScreenshotAnnotation> _annotations = [];
    private readonly List<UIElement> _visuals = [];

    private bool _isDrawing;
    private AnnotationPoint _drawStart;
    private List<AnnotationPoint>? _freehandPoints;
    private UIElement? _previewElement;
    private TextBox? _activeTextBox;
    private AnnotationPoint _activeTextPos;
    private double _activeTextWrapWidth;

    private double _selectionX;
    private double _selectionY;
    private double _scaleX = 1.0;
    private double _scaleY = 1.0;

    public AnnotationTool ActiveTool { get; set; } = AnnotationTool.None;
    public uint ActiveArgbColor { get; set; } = 0xFFFF3B30;
    public double ActiveStrokeWidth { get; set; } = 3.5;

    public bool HasAnnotations => _annotations.Count > 0;
    public bool IsDrawing => _isDrawing;
    public bool IsEditingText => _activeTextBox is not null;
    public IReadOnlyList<ScreenshotAnnotation> SnapshotAnnotations() => _annotations.ToArray();

    public ScreenshotAnnotationCanvasController(
        Canvas annotationCanvas,
        Win32ScreenCapture.CapturedDesktop desktop,
        Action onAnnotationsChanged)
        : this(annotationCanvas, desktop.Pixels, desktop.PixelWidth, desktop.PixelHeight, desktop.Stride, onAnnotationsChanged)
    {
    }

    public ScreenshotAnnotationCanvasController(
        Canvas annotationCanvas,
        byte[] sourcePixels,
        int sourcePixelWidth,
        int sourcePixelHeight,
        int sourceStride,
        Action onAnnotationsChanged)
    {
        _canvas = annotationCanvas;
        _sourcePixels = sourcePixels;
        _sourcePixelWidth = sourcePixelWidth;
        _sourcePixelHeight = sourcePixelHeight;
        _sourceStride = sourceStride;
        _onAnnotationsChanged = onAnnotationsChanged;
    }

    public void UpdateSelectionFrame(double selX, double selY, double selW, double selH, double scaleX, double scaleY)
    {
        _selectionX = selX;
        _selectionY = selY;
        _scaleX = scaleX > 0 ? scaleX : 1.0;
        _scaleY = scaleY > 0 ? scaleY : 1.0;

        Canvas.SetLeft(_canvas, selX);
        Canvas.SetTop(_canvas, selY);
        _canvas.Width = Math.Max(0, selW);
        _canvas.Height = Math.Max(0, selH);
        _canvas.Visibility = selW >= 1 && selH >= 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Restores saved annotations into live editable visuals (for non-destructive re-editing).
    /// </summary>
    public void LoadAnnotations(IReadOnlyList<ScreenshotAnnotation> existing)
    {
        Clear();
        foreach (var ann in existing)
        {
            var visual = BuildVisualForAnnotation(ann);
            if (visual is null) continue;
            _canvas.Children.Add(visual);
            _annotations.Add(ann);
            _visuals.Add(visual);
        }
    }

    public int GetNextStepNumber()
    {
        int max = 0;
        for (int i = 0; i < _annotations.Count; i++)
        {
            if (_annotations[i].Tool == AnnotationTool.StepNumber && _annotations[i].StepNumber > max)
                max = _annotations[i].StepNumber;
        }
        return max + 1;
    }

    public bool TryBeginInteraction(Point overlayPt)
    {
        if (ActiveTool == AnnotationTool.None)
            return false;

        double localX = overlayPt.X - _selectionX;
        double localY = overlayPt.Y - _selectionY;
        if (localX < 0 || localY < 0 || localX > _canvas.Width || localY > _canvas.Height)
            return false;

        if (_activeTextBox is not null)
        {
            CommitPendingText();
            if (ActiveTool == AnnotationTool.Text)
                return true;
        }

        if (ActiveTool == AnnotationTool.Text)
        {
            BeginInlineTextInput(localX, localY);
            return true;
        }

        if (ActiveTool == AnnotationTool.StepNumber)
        {
            int nextNum = GetNextStepNumber();
            var center = new AnnotationPoint(localX, localY);
            var ann = new ScreenshotAnnotation(
                AnnotationTool.StepNumber,
                ActiveArgbColor,
                ActiveStrokeWidth,
                center,
                center,
                StepNumber: nextNum);

            var badge = BuildStepNumberVisual(ann);
            _canvas.Children.Add(badge);
            _annotations.Add(ann);
            _visuals.Add(badge);
            _onAnnotationsChanged();
            return true;
        }

        _isDrawing = true;
        _drawStart = new AnnotationPoint(localX, localY);

        if (ActiveTool == AnnotationTool.Freehand)
        {
            _freehandPoints = [_drawStart];
            var poly = new Polyline
            {
                Stroke = CreateBrush(ActiveArgbColor),
                StrokeThickness = ActiveStrokeWidth,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                IsHitTestVisible = false
            };
            poly.Points.Add(new Point(localX, localY));
            _previewElement = poly;
            _canvas.Children.Add(poly);
        }
        else if (ActiveTool == AnnotationTool.Rectangle)
        {
            var rect = new Rectangle
            {
                Stroke = CreateBrush(ActiveArgbColor),
                StrokeThickness = ActiveStrokeWidth,
                StrokeLineJoin = PenLineJoin.Round,
                Fill = Brushes.Transparent,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(rect, localX);
            Canvas.SetTop(rect, localY);
            _previewElement = rect;
            _canvas.Children.Add(rect);
        }
        else if (ActiveTool == AnnotationTool.Ellipse)
        {
            var ellipse = new Ellipse
            {
                Stroke = CreateBrush(ActiveArgbColor),
                StrokeThickness = ActiveStrokeWidth,
                Fill = Brushes.Transparent,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(ellipse, localX);
            Canvas.SetTop(ellipse, localY);
            _previewElement = ellipse;
            _canvas.Children.Add(ellipse);
        }
        else if (ActiveTool == AnnotationTool.Arrow)
        {
            var path = new Path
            {
                Fill = CreateBrush(ActiveArgbColor),
                IsHitTestVisible = false
            };
            _previewElement = path;
            _canvas.Children.Add(path);
        }
        else if (ActiveTool == AnnotationTool.Mosaic)
        {
            var previewRect = new Rectangle
            {
                Fill = new SolidColorBrush(Color.FromArgb(115, 29, 29, 31)),
                Stroke = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
                StrokeThickness = 1,
                StrokeDashArray = [3, 2],
                IsHitTestVisible = false
            };
            Canvas.SetLeft(previewRect, localX);
            Canvas.SetTop(previewRect, localY);
            _previewElement = previewRect;
            _canvas.Children.Add(previewRect);
        }

        return true;
    }

    public void UpdateDrawing(Point overlayPt)
    {
        if (!_isDrawing || _previewElement is null)
            return;

        double localX = Net48Compat.Clamp(overlayPt.X - _selectionX, 0, _canvas.Width);
        double localY = Net48Compat.Clamp(overlayPt.Y - _selectionY, 0, _canvas.Height);

        switch (ActiveTool)
        {
            case AnnotationTool.Freehand when _previewElement is Polyline poly && _freehandPoints is not null:
            {
                var last = _freehandPoints[^1];
                double dx = localX - last.X;
                double dy = localY - last.Y;
                if (dx * dx + dy * dy >= 4.0)
                {
                    _freehandPoints.Add(new AnnotationPoint(localX, localY));
                    poly.Points.Add(new Point(localX, localY));
                }
                break;
            }

            case AnnotationTool.Rectangle when _previewElement is Rectangle rect:
                PositionShapeBounds(rect, _drawStart.X, _drawStart.Y, localX, localY);
                break;

            case AnnotationTool.Ellipse when _previewElement is Ellipse ellipse:
                PositionShapeBounds(ellipse, _drawStart.X, _drawStart.Y, localX, localY);
                break;

            case AnnotationTool.Mosaic when _previewElement is Rectangle mosaicPreview:
                PositionShapeBounds(mosaicPreview, _drawStart.X, _drawStart.Y, localX, localY);
                break;

            case AnnotationTool.Arrow when _previewElement is Path arrowPath:
                arrowPath.Data = BuildArrowGeometry(_drawStart.X, _drawStart.Y, localX, localY, ActiveStrokeWidth);
                break;
        }
    }

    public void FinishDrawing(Point overlayPt)
    {
        if (!_isDrawing)
            return;

        _isDrawing = false;
        double localX = Net48Compat.Clamp(overlayPt.X - _selectionX, 0, _canvas.Width);
        double localY = Net48Compat.Clamp(overlayPt.Y - _selectionY, 0, _canvas.Height);
        var endPt = new AnnotationPoint(localX, localY);

        var preview = _previewElement;
        _previewElement = null;

        if (preview is null)
            return;

        if (ActiveTool == AnnotationTool.Freehand)
        {
            var pts = _freehandPoints ?? [_drawStart];
            _freehandPoints = null;
            if (pts.Count < 2)
            {
                _canvas.Children.Remove(preview);
                return;
            }

            var ann = new ScreenshotAnnotation(AnnotationTool.Freehand, ActiveArgbColor, ActiveStrokeWidth, _drawStart, endPt, pts.ToArray());
            _annotations.Add(ann);
            _visuals.Add(preview);
            _onAnnotationsChanged();
            return;
        }

        double distSq = (endPt.X - _drawStart.X) * (endPt.X - _drawStart.X) + (endPt.Y - _drawStart.Y) * (endPt.Y - _drawStart.Y);
        if (distSq < 16.0)
        {
            _canvas.Children.Remove(preview);
            return;
        }

        if (ActiveTool == AnnotationTool.Mosaic)
        {
            _canvas.Children.Remove(preview);
            var ann = new ScreenshotAnnotation(AnnotationTool.Mosaic, ActiveArgbColor, ActiveStrokeWidth, _drawStart, endPt);
            var mosaicVisual = BuildLiveMosaicVisual(ann);
            if (mosaicVisual is null) return;

            _canvas.Children.Add(mosaicVisual);
            _annotations.Add(ann);
            _visuals.Add(mosaicVisual);
            _onAnnotationsChanged();
            return;
        }

        var committed = new ScreenshotAnnotation(ActiveTool, ActiveArgbColor, ActiveStrokeWidth, _drawStart, endPt);
        _annotations.Add(committed);
        _visuals.Add(preview);
        _onAnnotationsChanged();
    }

    public void CommitPendingText()
    {
        if (_activeTextBox is null)
            return;

        var tb = _activeTextBox;
        _activeTextBox = null;
        string text = tb.Text.Trim();
        double actualHeight = tb.ActualHeight;
        _canvas.Children.Remove(tb);

        if (string.IsNullOrWhiteSpace(text))
            return;

        var startPos = _activeTextPos;
        if (_canvas.Height > 8 && actualHeight > 0 && startPos.Y + actualHeight > _canvas.Height - 2)
        {
            startPos = new AnnotationPoint(startPos.X, Math.Max(2.0, _canvas.Height - actualHeight - 2.0));
        }

        double wrapW = _activeTextWrapWidth > 24.0
            ? _activeTextWrapWidth
            : Math.Max(24.0, _canvas.Width - startPos.X - 4.0);

        var ann = new ScreenshotAnnotation(
            AnnotationTool.Text,
            ActiveArgbColor,
            ActiveStrokeWidth,
            startPos,
            new AnnotationPoint(startPos.X + wrapW, startPos.Y),
            Text: text);

        var label = BuildTextVisual(ann);
        _canvas.Children.Add(label);
        _annotations.Add(ann);
        _visuals.Add(label);
        _onAnnotationsChanged();
    }

    public void CancelPendingText()
    {
        if (_activeTextBox is null)
            return;

        _canvas.Children.Remove(_activeTextBox);
        _activeTextBox = null;
    }

    public bool Undo()
    {
        if (_activeTextBox is not null)
        {
            CancelPendingText();
            return true;
        }

        if (_annotations.Count == 0)
            return false;

        int last = _annotations.Count - 1;
        _annotations.RemoveAt(last);
        if (last < _visuals.Count)
        {
            _canvas.Children.Remove(_visuals[last]);
            _visuals.RemoveAt(last);
        }

        _onAnnotationsChanged();
        return true;
    }

    public void Clear()
    {
        CancelPendingText();
        if (_previewElement is not null)
        {
            _canvas.Children.Remove(_previewElement);
            _previewElement = null;
        }

        _isDrawing = false;
        _freehandPoints = null;
        _annotations.Clear();
        _visuals.Clear();
        _canvas.Children.Clear();
    }

    private UIElement? BuildVisualForAnnotation(ScreenshotAnnotation ann)
    {
        switch (ann.Tool)
        {
            case AnnotationTool.Rectangle:
            {
                var rect = new Rectangle
                {
                    Stroke = CreateBrush(ann.ArgbColor),
                    StrokeThickness = ann.StrokeWidth,
                    StrokeLineJoin = PenLineJoin.Round,
                    Fill = Brushes.Transparent,
                    IsHitTestVisible = false
                };
                PositionShapeBounds(rect, ann.Start.X, ann.Start.Y, ann.End.X, ann.End.Y);
                return rect;
            }
            case AnnotationTool.Ellipse:
            {
                var el = new Ellipse
                {
                    Stroke = CreateBrush(ann.ArgbColor),
                    StrokeThickness = ann.StrokeWidth,
                    Fill = Brushes.Transparent,
                    IsHitTestVisible = false
                };
                PositionShapeBounds(el, ann.Start.X, ann.Start.Y, ann.End.X, ann.End.Y);
                return el;
            }
            case AnnotationTool.Arrow:
                return new Path
                {
                    Fill = CreateBrush(ann.ArgbColor),
                    Data = BuildArrowGeometry(ann.Start.X, ann.Start.Y, ann.End.X, ann.End.Y, ann.StrokeWidth),
                    IsHitTestVisible = false
                };
            case AnnotationTool.Freehand when ann.Points is { Count: > 0 }:
            {
                var poly = new Polyline
                {
                    Stroke = CreateBrush(ann.ArgbColor),
                    StrokeThickness = ann.StrokeWidth,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    IsHitTestVisible = false
                };
                foreach (var pt in ann.Points)
                    poly.Points.Add(new Point(pt.X, pt.Y));
                return poly;
            }
            case AnnotationTool.Mosaic:
                return BuildLiveMosaicVisual(ann);
            case AnnotationTool.Text when !string.IsNullOrWhiteSpace(ann.Text):
                return BuildTextVisual(ann);
            case AnnotationTool.StepNumber:
                return BuildStepNumberVisual(ann);
            default:
                return null;
        }
    }

    public static (double X, double Y, double WrapWidth) ComputeTextBoxLayout(
        double clickX,
        double clickY,
        double canvasWidth,
        double canvasHeight,
        double fontDip)
    {
        double minBoxW = Math.Min(120.0, Math.Max(24.0, canvasWidth - 8.0));
        double clampedX = Net48Compat.Clamp(clickX, 4.0, Math.Max(4.0, canvasWidth - minBoxW));
        double wrapWidth = Math.Max(24.0, canvasWidth - clampedX - 4.0);
        double clampedY = Net48Compat.Clamp(clickY - fontDip * 0.5, 2.0, Math.Max(2.0, canvasHeight - fontDip - 10.0));
        return (clampedX, clampedY, wrapWidth);
    }

    private UIElement BuildTextVisual(ScreenshotAnnotation ann)
    {
        double fontDip = Math.Max(14.0, 12.0 + ann.StrokeWidth * 2.5);
        double rawWrapW = ann.End.X > ann.Start.X + 4.0
            ? (ann.End.X - ann.Start.X)
            : Math.Max(24.0, _canvas.Width - ann.Start.X - 4.0);
        double maxCanvasW = _canvas.Width > 8.0
            ? Math.Max(24.0, _canvas.Width - ann.Start.X - 2.0)
            : rawWrapW;
        double wrapW = Math.Min(rawWrapW, maxCanvasW);

        var label = new TextBlock
        {
            Text = ann.Text,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = fontDip,
            FontWeight = FontWeights.Bold,
            Foreground = CreateBrush(ann.ArgbColor),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = wrapW,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(label, ann.Start.X);
        Canvas.SetTop(label, ann.Start.Y);
        return label;
    }

    private static UIElement BuildStepNumberVisual(ScreenshotAnnotation ann)
    {
        int number = Math.Max(1, ann.StepNumber);
        double d = ScreenshotAnnotationRenderer.GetStepBadgeDiameterDip(ann.StrokeWidth);
        string text = number.ToString(CultureInfo.InvariantCulture);

        var grid = new Grid
        {
            Width = d,
            Height = d,
            IsHitTestVisible = false
        };
        grid.Children.Add(new Ellipse
        {
            Fill = CreateBrush(ann.ArgbColor),
            Stroke = Brushes.White,
            StrokeThickness = 1.8
        });
        grid.Children.Add(new TextBlock
        {
            Text = text,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = Math.Max(10.0, d * (text.Length >= 2 ? 0.48 : 0.56)),
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });

        Canvas.SetLeft(grid, ann.Start.X - d * 0.5);
        Canvas.SetTop(grid, ann.Start.Y - d * 0.5);
        return grid;
    }

    private void BeginInlineTextInput(double localX, double localY)
    {
        double fontDip = Math.Max(14.0, 12.0 + ActiveStrokeWidth * 2.5);
        var (clampedX, clampedY, wrapWidth) = ComputeTextBoxLayout(localX, localY, _canvas.Width, _canvas.Height, fontDip);
        _activeTextPos = new AnnotationPoint(clampedX, clampedY);
        _activeTextWrapWidth = wrapWidth;

        var tb = new TextBox
        {
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = fontDip,
            FontWeight = FontWeights.Bold,
            Foreground = CreateBrush(ActiveArgbColor),
            CaretBrush = CreateBrush(ActiveArgbColor),
            Background = new SolidColorBrush(Color.FromArgb(170, 29, 29, 31)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4, 1, 4, 1),
            MinWidth = Math.Min(96.0, wrapWidth),
            MaxWidth = wrapWidth,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = false,
            ToolTip = AppLocalization.T("Str_ShotTextHint")
        };

        tb.SizeChanged += (_, _) =>
        {
            if (_activeTextBox != tb || _canvas.Height <= 8 || tb.ActualHeight <= 0)
                return;
            if (_activeTextPos.Y + tb.ActualHeight > _canvas.Height - 2)
            {
                double newY = Math.Max(2.0, _canvas.Height - tb.ActualHeight - 2.0);
                _activeTextPos = new AnnotationPoint(_activeTextPos.X, newY);
                Canvas.SetTop(tb, newY);
            }
        };
        tb.PreviewKeyDown += OnInlineTextKeyDown;
        tb.LostKeyboardFocus += (_, _) => CommitPendingText();

        Canvas.SetLeft(tb, clampedX);
        Canvas.SetTop(tb, clampedY);
        _activeTextBox = tb;
        _canvas.Children.Add(tb);
        tb.Focus();
    }

    private void OnInlineTextKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
        {
            if (sender is TextBox tb)
            {
                int caret = tb.CaretIndex;
                tb.Text = tb.Text.Insert(caret, Environment.NewLine);
                tb.CaretIndex = caret + Environment.NewLine.Length;
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            CommitPendingText();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CancelPendingText();
            e.Handled = true;
        }
    }

    private Image? BuildLiveMosaicVisual(ScreenshotAnnotation ann)
    {
        double leftDip = Math.Min(ann.Start.X, ann.End.X);
        double topDip = Math.Min(ann.Start.Y, ann.End.Y);
        double wDip = Math.Abs(ann.End.X - ann.Start.X);
        double hDip = Math.Abs(ann.End.Y - ann.Start.Y);
        if (wDip < 2 || hDip < 2 || _sourcePixels.Length == 0) return null;

        int srcX = Net48Compat.Clamp((int)Math.Round((_selectionX + leftDip) * _scaleX), 0, Math.Max(0, _sourcePixelWidth - 1));
        int srcY = Net48Compat.Clamp((int)Math.Round((_selectionY + topDip) * _scaleY), 0, Math.Max(0, _sourcePixelHeight - 1));
        int pxW = Net48Compat.Clamp((int)Math.Round(wDip * _scaleX), 1, _sourcePixelWidth - srcX);
        int pxH = Net48Compat.Clamp((int)Math.Round(hDip * _scaleY), 1, _sourcePixelHeight - srcY);

        int dstStride = pxW * 4;
        var patch = new byte[dstStride * pxH];
        for (int row = 0; row < pxH; row++)
        {
            int sOff = (srcY + row) * _sourceStride + (srcX << 2);
            Buffer.BlockCopy(_sourcePixels, sOff, patch, row * dstStride, dstStride);
        }

        var patchAnn = ann with
        {
            Start = new AnnotationPoint(0, 0),
            End = new AnnotationPoint(wDip, hDip)
        };
        ScreenshotAnnotationRenderer.RenderOntoBgra(patch, pxW, pxH, dstStride, [patchAnn], _scaleX, _scaleY);

        var bmp = BitmapSource.Create(pxW, pxH, 96, 96, PixelFormats.Bgr32, null, patch, dstStride);
        bmp.Freeze();

        var img = new Image
        {
            Source = bmp,
            Width = wDip,
            Height = hDip,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
        Canvas.SetLeft(img, leftDip);
        Canvas.SetTop(img, topDip);
        return img;
    }

    private static void PositionShapeBounds(FrameworkElement el, double x1, double y1, double x2, double y2)
    {
        Canvas.SetLeft(el, Math.Min(x1, x2));
        Canvas.SetTop(el, Math.Min(y1, y2));
        el.Width = Math.Abs(x2 - x1);
        el.Height = Math.Abs(y2 - y1);
    }

    private static Geometry BuildArrowGeometry(double x1, double y1, double x2, double y2, double stroke)
    {
        double dx = x2 - x1;
        double dy = y2 - y1;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 2.0) return Geometry.Empty;

        double ux = dx / len;
        double uy = dy / len;
        double px = -uy;
        double py = ux;

        double headLen = Net48Compat.Clamp(stroke * 4.4, 12.0, Math.Max(12.0, len * 0.55));
        double headHalfW = headLen * 0.48;
        double halfStroke = stroke * 0.5;
        double shaftEndX = x2 - ux * (headLen * 0.72);
        double shaftEndY = y2 - uy * (headLen * 0.72);

        var fig = new PathFigure { StartPoint = new Point(x1 + px * halfStroke, y1 + py * halfStroke), IsClosed = true, IsFilled = true };
        fig.Segments.Add(new LineSegment(new Point(shaftEndX + px * halfStroke, shaftEndY + py * halfStroke), true));
        fig.Segments.Add(new LineSegment(new Point(x2 - ux * headLen + px * headHalfW, y2 - uy * headLen + py * headHalfW), true));
        fig.Segments.Add(new LineSegment(new Point(x2, y2), true));
        fig.Segments.Add(new LineSegment(new Point(x2 - ux * headLen - px * headHalfW, y2 - uy * headLen - py * headHalfW), true));
        fig.Segments.Add(new LineSegment(new Point(shaftEndX - px * halfStroke, shaftEndY - py * halfStroke), true));
        fig.Segments.Add(new LineSegment(new Point(x1 - px * halfStroke, y1 - py * halfStroke), true));

        var geo = new PathGeometry([fig]);
        geo.Freeze();
        return geo;
    }

    private static SolidColorBrush CreateBrush(uint argb)
    {
        byte a = (byte)((argb >> 24) & 0xFF);
        byte r = (byte)((argb >> 16) & 0xFF);
        byte g = (byte)((argb >> 8) & 0xFF);
        byte b = (byte)(argb & 0xFF);
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
