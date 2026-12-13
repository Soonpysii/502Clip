using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using AgyClip.Models;
using AgyClip.Services;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using FontFamily = System.Windows.Media.FontFamily;
using Panel = System.Windows.Controls.Panel;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace AgyClip.Views.Controllers;

/// <summary>
/// WeChat-style WYSIWYG in-place OCR overlay controller.
/// Keeps the original screenshot 100% clean &amp; unobstructed (zero cluttering idle underlines),
/// supports continuous I-Beam text-flow drag selection across lines (when dragging from text),
/// rubber-band marquee box selection (when dragging from empty space), double-click whole-line
/// selection, and floats a crisp quick-copy pill next to the selection.
/// </summary>
public sealed class ScreenshotOcrOverlayController
{
    private static readonly SolidColorBrush HitBackdropBrush = Freeze(new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)));
    private static readonly SolidColorBrush LoadingTintBrush = Freeze(new SolidColorBrush(Color.FromArgb(88, 16, 16, 20)));

    private static readonly SolidColorBrush TokenHoverBg = Freeze(new SolidColorBrush(Color.FromArgb(30, 0, 122, 255)));
    private static readonly SolidColorBrush TokenSelectedBg = Freeze(new SolidColorBrush(Color.FromArgb(86, 0, 122, 255)));

    private static readonly SolidColorBrush MarqueeFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(34, 0, 122, 255)));
    private static readonly SolidColorBrush MarqueeStrokeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0, 122, 255)));

    private static readonly SolidColorBrush PillBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(238, 29, 29, 31)));
    private static readonly SolidColorBrush PillBorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(72, 255, 255, 255)));
    private static readonly SolidColorBrush OrangeBtnBg = Freeze(new SolidColorBrush(Color.FromRgb(255, 107, 0)));
    private static readonly SolidColorBrush OrangeBtnHoverBg = Freeze(new SolidColorBrush(Color.FromRgb(235, 96, 0)));
    private static readonly SolidColorBrush GhostBtnBg = Freeze(new SolidColorBrush(Color.FromArgb(34, 255, 255, 255)));
    private static readonly SolidColorBrush GhostBtnHoverBg = Freeze(new SolidColorBrush(Color.FromArgb(62, 255, 255, 255)));

    private readonly Grid _host;
    private readonly Canvas _canvas;
    private readonly Rectangle _marqueeRect;
    private readonly Border _floatingCopyPill;
    private readonly TextBlock _floatingCopyLabel;
    private readonly Border _statusPill;
    private readonly TextBlock _statusText;
    private readonly List<TokenVisual> _tokens = [];
    private BigBangToken[] _tokenArray = Array.Empty<BigBangToken>();

    private OcrRecognitionResult? _lastResult;
    private double _viewportWidth;
    private double _viewportHeight;
    private bool _charSplitMode = true; // Character-level CJK granularity by default for surgical WeChat-style I-Beam drag

    private bool _isPointerDown;
    private bool _isDragging;
    private bool _isFlowSelectMode;
    private int _flowAnchorIndex = -1;
    private bool _additiveDrag;
    private Point _dragOrigin;
    private HashSet<int> _preDragSelection = [];
    private int _hoveredIndex = -1;

    public bool IsActive => _host.Visibility == Visibility.Visible;
    public bool IsCharSplitMode => _charSplitMode;
    public bool HasRecognizedText => _lastResult is { Lines.Count: > 0 };
    public int SelectedCount => _tokens.Count(t => t.IsSelected);
    public IReadOnlyList<BigBangToken> CurrentTokens => _tokenArray;

    public HashSet<int> GetSelectedTokenIndices()
    {
        var set = new HashSet<int>();
        for (int i = 0; i < _tokens.Count; i++)
        {
            if (_tokens[i].IsSelected) set.Add(i);
        }
        return set;
    }

    public string SelectedText =>
        BigBangTokenizer.JoinSelectedTokens(_tokens.Where(t => t.IsSelected).Select(t => t.Token).ToList());

    public string AllText =>
        _lastResult is { Lines.Count: > 0 } ? BigBangTokenizer.JoinAllLines(_lastResult.Lines) : string.Empty;

    public event EventHandler? SelectionChanged;
    public event EventHandler<string>? QuickCopyRequested;
    public event EventHandler<string>? QuickSaveToClipRequested;

    private sealed class TokenVisual
    {
        public required BigBangToken Token { get; init; }
        public required Border Box { get; init; }
        public bool IsSelected { get; set; }
    }

    public ScreenshotOcrOverlayController(Grid host)
    {
        _host = host;
        _host.Background = Brushes.Transparent;
        _host.ClipToBounds = true;

        _canvas = new Canvas
        {
            Background = HitBackdropBrush,
            ClipToBounds = true,
            Cursor = Cursors.Arrow,
            Visibility = Visibility.Collapsed
        };
        _canvas.MouseLeftButtonDown += Canvas_MouseLeftButtonDown;
        _canvas.MouseMove += Canvas_MouseMove;
        _canvas.MouseLeftButtonUp += Canvas_MouseLeftButtonUp;
        _canvas.MouseLeave += Canvas_MouseLeave;

        _marqueeRect = new Rectangle
        {
            Fill = MarqueeFillBrush,
            Stroke = MarqueeStrokeBrush,
            StrokeThickness = 1.2,
            RadiusX = 2,
            RadiusY = 2,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        Panel.SetZIndex(_marqueeRect, 50);

        _floatingCopyLabel = new TextBlock
        {
            Text = AppLocalization.T("Str_ShotOcrQuickCopy"),
            Foreground = Brushes.White,
            FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI"),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var copyBtn = BuildPillButton(_floatingCopyLabel, OrangeBtnBg, OrangeBtnHoverBg, () =>
        {
            var text = SelectedText;
            if (!string.IsNullOrEmpty(text))
                QuickCopyRequested?.Invoke(this, text);
        });

        var saveLabel = new TextBlock
        {
            Text = AppLocalization.T("Str_ShotOcrSaveClip"),
            Foreground = Brushes.White,
            FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI"),
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        var saveBtn = BuildPillButton(saveLabel, GhostBtnBg, GhostBtnHoverBg, () =>
        {
            var text = SelectedText;
            if (!string.IsNullOrEmpty(text))
                QuickSaveToClipRequested?.Invoke(this, text);
        });
        saveBtn.Margin = new Thickness(5, 0, 0, 0);

        var pillRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        pillRow.Children.Add(copyBtn);
        pillRow.Children.Add(saveBtn);

        _floatingCopyPill = new Border
        {
            Background = PillBgBrush,
            BorderBrush = PillBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(5, 4, 5, 4),
            Visibility = Visibility.Collapsed,
            Child = pillRow
        };
        _floatingCopyPill.MouseLeftButtonDown += (_, e) => e.Handled = true;
        _floatingCopyPill.MouseLeftButtonUp += (_, e) => e.Handled = true;
        Panel.SetZIndex(_floatingCopyPill, 60);

        _statusText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 12.5,
            FontWeight = FontWeights.Medium
        };
        _statusPill = new Border
        {
            Background = PillBgBrush,
            BorderBrush = PillBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 7, 14, 7),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = _statusText
        };
        Panel.SetZIndex(_statusPill, 70);

        _host.Children.Clear();
        _host.Children.Add(_canvas);
        _host.Children.Add(_statusPill);
    }

    public void UpdateFrame(double x, double y, double width, double height)
    {
        Canvas.SetLeft(_host, x);
        Canvas.SetTop(_host, y);
        _host.Width = Math.Max(0, width);
        _host.Height = Math.Max(0, height);
    }

    public void ShowLoading()
    {
        ResetInteraction();
        _lastResult = null;
        _tokens.Clear();
        _tokenArray = Array.Empty<BigBangToken>();
        _canvas.Children.Clear();
        _canvas.Visibility = Visibility.Collapsed;
        _floatingCopyPill.Visibility = Visibility.Collapsed;
        _host.Background = LoadingTintBrush;
        _statusText.Text = AppLocalization.T("Str_ShotOcrRecognizing");
        _statusPill.Visibility = Visibility.Visible;
        _host.Visibility = Visibility.Visible;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void DisplayResult(OcrRecognitionResult result, double viewportWidth, double viewportHeight)
    {
        ResetInteraction();
        _lastResult = result;
        _viewportWidth = Math.Max(1, viewportWidth);
        _viewportHeight = Math.Max(1, viewportHeight);
        _host.Visibility = Visibility.Visible;

        if (!result.IsAvailable || result.Lines.Count == 0)
        {
            _tokens.Clear();
            _tokenArray = Array.Empty<BigBangToken>();
            _canvas.Children.Clear();
            _canvas.Visibility = Visibility.Collapsed;
            _floatingCopyPill.Visibility = Visibility.Collapsed;
            _host.Background = LoadingTintBrush;
            _statusText.Text = AppLocalization.T(result.ErrorKey ?? "Str_ShotOcrEmpty");
            _statusPill.Visibility = Visibility.Visible;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        _host.Background = Brushes.Transparent;
        _statusPill.Visibility = Visibility.Collapsed;
        _canvas.Visibility = Visibility.Visible;
        RebuildInPlaceBoxes();
    }

    public void ToggleSplitMode(double viewportWidth, double viewportHeight)
    {
        _charSplitMode = !_charSplitMode;
        _viewportWidth = Math.Max(1, viewportWidth);
        _viewportHeight = Math.Max(1, viewportHeight);
        if (_lastResult is { Lines.Count: > 0 })
            RebuildInPlaceBoxes();
    }

    public void SelectAll()
    {
        for (int i = 0; i < _tokens.Count; i++)
            SetTokenSelected(i, true);
        UpdateFloatingCopyPill();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearSelection()
    {
        for (int i = 0; i < _tokens.Count; i++)
            SetTokenSelected(i, false);
        UpdateFloatingCopyPill();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Hide()
    {
        ResetInteraction();
        _lastResult = null;
        _tokens.Clear();
        _tokenArray = Array.Empty<BigBangToken>();
        _canvas.Children.Clear();
        _canvas.Visibility = Visibility.Collapsed;
        _floatingCopyPill.Visibility = Visibility.Collapsed;
        _statusPill.Visibility = Visibility.Collapsed;
        _host.Background = Brushes.Transparent;
        _host.Visibility = Visibility.Collapsed;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RebuildInPlaceBoxes()
    {
        _tokens.Clear();
        _tokenArray = Array.Empty<BigBangToken>();
        _canvas.Children.Clear();
        _hoveredIndex = -1;
        if (_lastResult is null) return;

        var parsed = BigBangTokenizer.Tokenize(_lastResult.Lines, _charSplitMode);
        foreach (var token in parsed)
        {
            double x = Math.Max(0, token.Bounds.X);
            double y = Math.Max(0, token.Bounds.Y);
            double w = Math.Max(4, token.Bounds.Width);
            double h = Math.Max(8, token.Bounds.Height);

            // Completely invisible when idle so the screenshot remains 100% pristine like WeChat OCR
            var box = new Border
            {
                Width = w,
                Height = h,
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(2),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(box, x);
            Canvas.SetTop(box, y);

            _tokens.Add(new TokenVisual { Token = token, Box = box, IsSelected = false });
            _canvas.Children.Add(box);
        }

        _tokenArray = _tokens.Select(t => t.Token).ToArray();
        _marqueeRect.Visibility = Visibility.Collapsed;
        _floatingCopyPill.Visibility = Visibility.Collapsed;
        _canvas.Children.Add(_marqueeRect);
        _canvas.Children.Add(_floatingCopyPill);

        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Canvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_tokens.Count == 0) return;

        var pt = e.GetPosition(_canvas);
        _isPointerDown = true;
        _isDragging = false;
        _dragOrigin = pt;
        _additiveDrag = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        _preDragSelection = new HashSet<int>();
        for (int i = 0; i < _tokens.Count; i++)
        {
            if (_tokens[i].IsSelected) _preDragSelection.Add(i);
        }

        int hitIdx = BigBangTokenizer.HitTestTokenIndex(_tokenArray, pt.X, pt.Y, slop: 5.0);

        // Double-click selects the entire text line
        if (e.ClickCount == 2 && hitIdx >= 0)
        {
            int targetLine = _tokens[hitIdx].Token.LineIndex;
            for (int i = 0; i < _tokens.Count; i++)
            {
                bool sel = _tokens[i].Token.LineIndex == targetLine || (_additiveDrag && _preDragSelection.Contains(i));
                SetTokenSelected(i, sel);
            }
            _isPointerDown = false;
            UpdateFloatingCopyPill();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }

        // Start on/near text -> smooth WeChat/PDF continuous reading-order flow selection!
        // Start on empty space -> rubber-band marquee box selection!
        _isFlowSelectMode = hitIdx >= 0;
        _flowAnchorIndex = hitIdx;

        _floatingCopyPill.Visibility = Visibility.Collapsed;
        _canvas.CaptureMouse();
        e.Handled = true;
    }

    private void Canvas_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_tokens.Count == 0) return;
        var pt = e.GetPosition(_canvas);

        if (!_isPointerDown)
        {
            int hit = BigBangTokenizer.HitTestTokenIndex(_tokenArray, pt.X, pt.Y, slop: 5.0);
            UpdateHoverVisual(hit);
            _canvas.Cursor = hit >= 0 ? Cursors.IBeam : Cursors.Arrow;
            return;
        }

        double dx = pt.X - _dragOrigin.X;
        double dy = pt.Y - _dragOrigin.Y;
        if (!_isDragging && (Math.Abs(dx) >= 3 || Math.Abs(dy) >= 3))
        {
            _isDragging = true;
            if (!_isFlowSelectMode)
                _marqueeRect.Visibility = Visibility.Visible;
        }

        if (!_isDragging) return;

        if (_isFlowSelectMode && _flowAnchorIndex >= 0)
        {
            var hits = BigBangTokenizer.SelectTokensForColumnAwareDrag(_tokenArray, _flowAnchorIndex, pt.X, pt.Y);
            bool anyChanged = false;
            for (int i = 0; i < _tokens.Count; i++)
            {
                bool inRange = hits.Contains(i);
                bool shouldSelect = _additiveDrag ? (_preDragSelection.Contains(i) || inRange) : inRange;
                if (_tokens[i].IsSelected != shouldSelect)
                {
                    SetTokenSelected(i, shouldSelect);
                    anyChanged = true;
                }
            }
            if (anyChanged) SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            double x = Math.Max(0, Math.Min(_dragOrigin.X, pt.X));
            double y = Math.Max(0, Math.Min(_dragOrigin.Y, pt.Y));
            double r = Math.Min(_viewportWidth, Math.Max(_dragOrigin.X, pt.X));
            double b = Math.Min(_viewportHeight, Math.Max(_dragOrigin.Y, pt.Y));
            double w = Math.Max(1, r - x);
            double h = Math.Max(1, b - y);

            Canvas.SetLeft(_marqueeRect, x);
            Canvas.SetTop(_marqueeRect, y);
            _marqueeRect.Width = w;
            _marqueeRect.Height = h;

            var hits = BigBangTokenizer.SelectTokensInMarquee(_tokenArray, new OcrRect(x, y, w, h));
            bool anyChanged = false;
            for (int i = 0; i < _tokens.Count; i++)
            {
                bool shouldSelect = _additiveDrag
                    ? (_preDragSelection.Contains(i) || hits.Contains(i))
                    : hits.Contains(i);
                if (_tokens[i].IsSelected != shouldSelect)
                {
                    SetTokenSelected(i, shouldSelect);
                    anyChanged = true;
                }
            }
            if (anyChanged) SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Canvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPointerDown) return;

        var pt = e.GetPosition(_canvas);
        bool wasDragging = _isDragging;
        _isPointerDown = false;
        _isDragging = false;
        _isFlowSelectMode = false;
        _flowAnchorIndex = -1;
        _marqueeRect.Visibility = Visibility.Collapsed;
        if (_canvas.IsMouseCaptured)
            _canvas.ReleaseMouseCapture();

        if (!wasDragging)
        {
            int hitIdx = BigBangTokenizer.HitTestTokenIndex(_tokenArray, pt.X, pt.Y, slop: 5.0);
            if (hitIdx >= 0)
            {
                if (!_additiveDrag)
                {
                    bool wasOnlyThis = _tokens[hitIdx].IsSelected && SelectedCount == 1;
                    for (int i = 0; i < _tokens.Count; i++)
                        SetTokenSelected(i, !wasOnlyThis && i == hitIdx);
                }
                else
                {
                    SetTokenSelected(hitIdx, !_tokens[hitIdx].IsSelected);
                }
            }
            else if (!_additiveDrag)
            {
                for (int i = 0; i < _tokens.Count; i++)
                    SetTokenSelected(i, false);
            }
        }

        UpdateFloatingCopyPill();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    private void Canvas_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isPointerDown)
            UpdateHoverVisual(-1);
    }

    private void UpdateHoverVisual(int newHover)
    {
        if (_hoveredIndex == newHover) return;

        if (_hoveredIndex >= 0 && _hoveredIndex < _tokens.Count && !_tokens[_hoveredIndex].IsSelected)
            _tokens[_hoveredIndex].Box.Background = Brushes.Transparent;

        _hoveredIndex = newHover;

        if (_hoveredIndex >= 0 && _hoveredIndex < _tokens.Count && !_tokens[_hoveredIndex].IsSelected)
            _tokens[_hoveredIndex].Box.Background = TokenHoverBg;
    }

    private void UpdateFloatingCopyPill()
    {
        int count = SelectedCount;
        if (count <= 0)
        {
            _floatingCopyPill.Visibility = Visibility.Collapsed;
            return;
        }

        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        foreach (var tv in _tokens)
        {
            if (!tv.IsSelected) continue;
            var b = tv.Token.Bounds;
            if (b.X < minX) minX = b.X;
            if (b.Y < minY) minY = b.Y;
            if (b.X + b.Width > maxX) maxX = b.X + b.Width;
            if (b.Y + b.Height > maxY) maxY = b.Y + b.Height;
        }

        _floatingCopyLabel.Text = AppLocalization.T("Str_ShotOcrQuickCopy");
        _floatingCopyPill.Visibility = Visibility.Visible;
        _floatingCopyPill.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double pillW = _floatingCopyPill.DesiredSize.Width;
        double pillH = _floatingCopyPill.DesiredSize.Height;

        double left = minX + (maxX - minX - pillW) * 0.5;
        left = Math.Max(6, Math.Min(Math.Max(6, _viewportWidth - pillW - 6), left));

        double top = maxY + 8;
        if (top + pillH > _viewportHeight - 6)
            top = Math.Max(6, minY - pillH - 8);

        Canvas.SetLeft(_floatingCopyPill, left);
        Canvas.SetTop(_floatingCopyPill, top);
    }

    private void SetTokenSelected(int index, bool selected)
    {
        var tv = _tokens[index];
        tv.IsSelected = selected;
        tv.Box.Background = selected ? TokenSelectedBg : Brushes.Transparent;
    }

    private void ResetInteraction()
    {
        _isPointerDown = false;
        _isDragging = false;
        _isFlowSelectMode = false;
        _flowAnchorIndex = -1;
        _hoveredIndex = -1;
        _marqueeRect.Visibility = Visibility.Collapsed;
        if (_canvas.IsMouseCaptured)
            _canvas.ReleaseMouseCapture();
    }

    private static Border BuildPillButton(UIElement content, SolidColorBrush idleBg, SolidColorBrush hoverBg, Action onClick)
    {
        var btn = new Border
        {
            Background = idleBg,
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 4, 10, 4),
            Cursor = Cursors.Hand,
            Child = content
        };
        btn.MouseEnter += (_, _) => btn.Background = hoverBg;
        btn.MouseLeave += (_, _) => btn.Background = idleBg;
        btn.MouseLeftButtonDown += (_, e) => e.Handled = true;
        btn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            onClick();
        };
        return btn;
    }

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
