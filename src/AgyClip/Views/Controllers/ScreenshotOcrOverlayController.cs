using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AgyClip.Models;
using AgyClip.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using FontFamily = System.Windows.Media.FontFamily;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Smartisan Big-Bang ("大爆炸") floating word-chip overlay controller.
/// Renders clickable/drag-selectable token pills directly over recognized text positions on the image,
/// supporting Smart Phrase vs Single-Character split toggling, Select All, Clear, and Smart Join.
/// </summary>
public sealed class ScreenshotOcrOverlayController
{
    private static readonly SolidColorBrush BackdropBrush = Freeze(new SolidColorBrush(Color.FromArgb(118, 16, 16, 20)));
    private static readonly SolidColorBrush ChipIdleBg = Freeze(new SolidColorBrush(Color.FromArgb(236, 255, 255, 255)));
    private static readonly SolidColorBrush ChipIdleBorder = Freeze(new SolidColorBrush(Color.FromArgb(220, 209, 209, 214)));
    private static readonly SolidColorBrush ChipIdleFg = Freeze(new SolidColorBrush(Color.FromRgb(29, 29, 31)));
    private static readonly SolidColorBrush ChipSelectedBg = Freeze(new SolidColorBrush(Color.FromRgb(255, 107, 0)));
    private static readonly SolidColorBrush ChipSelectedBorder = Freeze(new SolidColorBrush(Color.FromRgb(230, 92, 0)));
    private static readonly SolidColorBrush ChipSelectedFg = Freeze(new SolidColorBrush(Color.FromRgb(255, 255, 255)));

    private readonly Grid _host;
    private readonly Canvas _chipCanvas;
    private readonly Border _statusPill;
    private readonly TextBlock _statusText;
    private readonly List<ChipEntry> _chips = [];

    private OcrRecognitionResult? _lastResult;
    private bool _charSplitMode;
    private bool _isSweepDragging;
    private bool _sweepTargetSelected;

    public bool IsActive => _host.Visibility == Visibility.Visible;
    public bool IsCharSplitMode => _charSplitMode;
    public bool HasRecognizedText => _lastResult is { Lines.Count: > 0 };
    public int SelectedCount => _chips.Count(c => c.IsSelected);

    public string SelectedText =>
        BigBangTokenizer.JoinSelectedTokens(_chips.Where(c => c.IsSelected).Select(c => c.Token).ToList());

    public string AllText =>
        _lastResult is { Lines.Count: > 0 } ? BigBangTokenizer.JoinAllLines(_lastResult.Lines) : string.Empty;

    public event EventHandler? SelectionChanged;

    private sealed class ChipEntry
    {
        public required BigBangToken Token { get; init; }
        public required Border Border { get; init; }
        public required TextBlock Label { get; init; }
        public bool IsSelected { get; set; }
    }

    public ScreenshotOcrOverlayController(Grid host)
    {
        _host = host;
        _host.Background = BackdropBrush;
        _host.ClipToBounds = true;

        _chipCanvas = new Canvas
        {
            Background = Brushes.Transparent,
            ClipToBounds = true
        };
        _chipCanvas.MouseLeftButtonUp += OnCanvasMouseUp;
        _chipCanvas.MouseLeave += (_, _) => _isSweepDragging = false;

        _statusText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 12.5,
            FontWeight = FontWeights.Medium
        };
        _statusPill = new Border
        {
            Background = Freeze(new SolidColorBrush(Color.FromArgb(228, 29, 29, 31))),
            BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(72, 255, 255, 255))),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 7, 14, 7),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = _statusText
        };

        _host.Children.Clear();
        _host.Children.Add(_chipCanvas);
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
        _lastResult = null;
        _chips.Clear();
        _chipCanvas.Children.Clear();
        _statusText.Text = AppLocalization.T("Str_ShotOcrRecognizing");
        _statusPill.Visibility = Visibility.Visible;
        _host.Visibility = Visibility.Visible;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void DisplayResult(OcrRecognitionResult result, double viewportWidth, double viewportHeight)
    {
        _lastResult = result;
        _host.Visibility = Visibility.Visible;

        if (!result.IsAvailable || result.Lines.Count == 0)
        {
            _chips.Clear();
            _chipCanvas.Children.Clear();
            _statusText.Text = AppLocalization.T(result.ErrorKey ?? "Str_ShotOcrEmpty");
            _statusPill.Visibility = Visibility.Visible;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        _statusPill.Visibility = Visibility.Collapsed;
        RebuildChips(viewportWidth, viewportHeight);
    }

    public void ToggleSplitMode(double viewportWidth, double viewportHeight)
    {
        _charSplitMode = !_charSplitMode;
        if (_lastResult is { Lines.Count: > 0 })
        {
            RebuildChips(viewportWidth, viewportHeight);
        }
    }

    public void SelectAll()
    {
        foreach (var chip in _chips)
            SetChipSelected(chip, true);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearSelection()
    {
        foreach (var chip in _chips)
            SetChipSelected(chip, false);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Hide()
    {
        _isSweepDragging = false;
        _lastResult = null;
        _chips.Clear();
        _chipCanvas.Children.Clear();
        _statusPill.Visibility = Visibility.Collapsed;
        _host.Visibility = Visibility.Collapsed;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RebuildChips(double viewW, double viewH)
    {
        _chips.Clear();
        _chipCanvas.Children.Clear();
        if (_lastResult is null) return;

        var tokens = BigBangTokenizer.Tokenize(_lastResult.Lines, _charSplitMode);
        double safeW = Math.Max(40, viewW > 0 ? viewW : _host.Width);
        double safeH = Math.Max(30, viewH > 0 ? viewH : _host.Height);

        // Layout chips cleanly over their original OCR line positions with horizontal anti-overlap nudging
        double lastLineY = double.MinValue;
        int prevLineIdx = -1;
        double cursorX = 0;

        foreach (var token in tokens)
        {
            double fontSize = Net48Compat.Clamp(token.Bounds.Height * 0.72, 11.5, 16.0);
            var label = new TextBlock
            {
                Text = token.Text,
                FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI"),
                FontSize = fontSize,
                FontWeight = FontWeights.Medium,
                Foreground = ChipIdleFg,
                VerticalAlignment = VerticalAlignment.Center
            };

            var border = new Border
            {
                Background = ChipIdleBg,
                BorderBrush = ChipIdleBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(5.5, 2, 5.5, 2),
                Cursor = Cursors.Hand,
                Child = label
            };

            border.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            double chipW = Math.Max(18, border.DesiredSize.Width);
            double chipH = Math.Max(20, border.DesiredSize.Height);

            double x = token.Bounds.X - 2;
            double y = token.Bounds.Y - 2;

            if (token.LineIndex != prevLineIdx)
            {
                // Avoid vertical overlap with previous line if OCR lines are tightly packed
                if (prevLineIdx >= 0 && y < lastLineY)
                    y = lastLineY;

                prevLineIdx = token.LineIndex;
                cursorX = Math.Max(4, x);
                lastLineY = y + chipH + 3;
            }
            else
            {
                x = Math.Max(x, cursorX);
                // Wrap cleanly to next sub-row if chip exceeds right boundary
                if (x + chipW > safeW - 4 && cursorX > 8)
                {
                    x = 6;
                    y = lastLineY;
                    lastLineY = y + chipH + 3;
                }
            }

            x = Net48Compat.Clamp(x, 4, Math.Max(4, safeW - chipW - 4));
            y = Net48Compat.Clamp(y, 4, Math.Max(4, safeH - chipH - 4));
            cursorX = x + chipW + 4;

            Canvas.SetLeft(border, x);
            Canvas.SetTop(border, y);

            var entry = new ChipEntry { Token = token, Border = border, Label = label, IsSelected = false };
            border.MouseLeftButtonDown += (_, e) =>
            {
                _isSweepDragging = true;
                _sweepTargetSelected = !entry.IsSelected;
                SetChipSelected(entry, _sweepTargetSelected);
                SelectionChanged?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
            };
            border.MouseEnter += (_, e) =>
            {
                if (_isSweepDragging && e.LeftButton == MouseButtonState.Pressed)
                {
                    if (entry.IsSelected != _sweepTargetSelected)
                    {
                        SetChipSelected(entry, _sweepTargetSelected);
                        SelectionChanged?.Invoke(this, EventArgs.Empty);
                    }
                }
            };
            border.MouseLeftButtonUp += (_, e) =>
            {
                _isSweepDragging = false;
                e.Handled = true;
            };

            _chips.Add(entry);
            _chipCanvas.Children.Add(border);
        }

        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        _isSweepDragging = false;
    }

    private static void SetChipSelected(ChipEntry chip, bool selected)
    {
        chip.IsSelected = selected;
        chip.Border.Background = selected ? ChipSelectedBg : ChipIdleBg;
        chip.Border.BorderBrush = selected ? ChipSelectedBorder : ChipIdleBorder;
        chip.Label.Foreground = selected ? ChipSelectedFg : ChipIdleFg;
    }

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
