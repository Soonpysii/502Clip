using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AgyClip.Models;
using AgyClip.Services;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using FontFamily = System.Windows.Media.FontFamily;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Smartisan Big-Bang ("锤子大爆炸") floating sheet controller.
/// Presents recognized tokens in a clean, ultra-readable frosted card grouped by line in strict
/// reading order (zero overlap, scrollable, click &amp; drag-sweep selectable, live selection preview,
/// and Hold-to-Peek original screenshot toggle).
/// </summary>
public sealed class ScreenshotOcrOverlayController
{
    private static readonly SolidColorBrush SheetBackdropBrush = Freeze(new SolidColorBrush(Color.FromArgb(245, 247, 248, 251)));
    private static readonly SolidColorBrush SheetBorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(220, 210, 212, 220)));
    private static readonly SolidColorBrush HeaderBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(230, 239, 241, 246)));
    private static readonly SolidColorBrush HeaderFgBrush = Freeze(new SolidColorBrush(Color.FromRgb(99, 99, 102)));
    private static readonly SolidColorBrush PeekBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(255, 255, 255)));
    private static readonly SolidColorBrush PeekHoverBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(255, 244, 236)));
    private static readonly SolidColorBrush PeekBorderBrush = Freeze(new SolidColorBrush(Color.FromRgb(209, 209, 214)));

    private static readonly SolidColorBrush ChipIdleBg = Freeze(new SolidColorBrush(Color.FromRgb(255, 255, 255)));
    private static readonly SolidColorBrush ChipIdleBorder = Freeze(new SolidColorBrush(Color.FromRgb(216, 216, 224)));
    private static readonly SolidColorBrush ChipIdleFg = Freeze(new SolidColorBrush(Color.FromRgb(29, 29, 31)));
    private static readonly SolidColorBrush ChipHoverBg = Freeze(new SolidColorBrush(Color.FromRgb(255, 244, 236)));
    private static readonly SolidColorBrush ChipHoverBorder = Freeze(new SolidColorBrush(Color.FromRgb(255, 159, 90)));
    private static readonly SolidColorBrush ChipSelectedBg = Freeze(new SolidColorBrush(Color.FromRgb(255, 107, 0)));
    private static readonly SolidColorBrush ChipSelectedBorder = Freeze(new SolidColorBrush(Color.FromRgb(224, 90, 0)));
    private static readonly SolidColorBrush ChipSelectedFg = Freeze(new SolidColorBrush(Color.FromRgb(255, 255, 255)));

    private static readonly SolidColorBrush PreviewBarBg = Freeze(new SolidColorBrush(Color.FromRgb(255, 248, 242)));
    private static readonly SolidColorBrush PreviewBarBorder = Freeze(new SolidColorBrush(Color.FromRgb(255, 216, 184)));
    private static readonly SolidColorBrush PreviewBarFg = Freeze(new SolidColorBrush(Color.FromRgb(180, 74, 0)));

    private readonly Grid _host;
    private readonly Border _sheetCard;
    private readonly ScrollViewer _scrollViewer;
    private readonly StackPanel _linesPanel;
    private readonly TextBlock _headerHintText;
    private readonly Border _previewBar;
    private readonly TextBlock _previewText;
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
        _host.Background = Brushes.Transparent;
        _host.ClipToBounds = true;

        _headerHintText = new TextBlock
        {
            Text = AppLocalization.T("Str_ShotOcrHint"),
            Foreground = HeaderFgBrush,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var peekBtn = new Border
        {
            Background = PeekBgBrush,
            BorderBrush = PeekBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(9, 3, 9, 3),
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = AppLocalization.T("Str_ShotOcrPeekOriginal"),
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                Foreground = ChipIdleFg
            }
        };
        peekBtn.MouseEnter += (_, _) => peekBtn.Background = PeekHoverBgBrush;
        peekBtn.MouseLeave += (_, _) =>
        {
            peekBtn.Background = PeekBgBrush;
            if (_sheetCard is not null) _sheetCard.Opacity = 1.0;
        };
        peekBtn.MouseLeftButtonDown += (_, e) =>
        {
            if (_sheetCard is not null) _sheetCard.Opacity = 0.06;
            peekBtn.CaptureMouse();
            e.Handled = true;
        };
        peekBtn.MouseLeftButtonUp += (_, e) =>
        {
            if (_sheetCard is not null) _sheetCard.Opacity = 1.0;
            if (peekBtn.IsMouseCaptured) peekBtn.ReleaseMouseCapture();
            e.Handled = true;
        };

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_headerHintText, 0);
        Grid.SetColumn(peekBtn, 1);
        headerGrid.Children.Add(_headerHintText);
        headerGrid.Children.Add(peekBtn);

        var headerBar = new Border
        {
            Background = HeaderBgBrush,
            BorderBrush = SheetBorderBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 6, 10, 6),
            Child = headerGrid
        };

        _linesPanel = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Vertical,
            Margin = new Thickness(12, 10, 12, 10)
        };

        _scrollViewer = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            PanningMode = PanningMode.VerticalOnly,
            Background = Brushes.Transparent,
            Content = _linesPanel
        };
        _scrollViewer.PreviewMouseLeftButtonUp += (_, _) => _isSweepDragging = false;
        _scrollViewer.MouseLeave += (_, _) => _isSweepDragging = false;

        _previewText = new TextBlock
        {
            Foreground = PreviewBarFg,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        _previewBar = new Border
        {
            Background = PreviewBarBg,
            BorderBrush = PreviewBarBorder,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 6, 12, 6),
            Visibility = Visibility.Collapsed,
            Child = _previewText
        };

        var sheetGrid = new Grid();
        sheetGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        sheetGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        sheetGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(headerBar, 0);
        Grid.SetRow(_scrollViewer, 1);
        Grid.SetRow(_previewBar, 2);
        sheetGrid.Children.Add(headerBar);
        sheetGrid.Children.Add(_scrollViewer);
        sheetGrid.Children.Add(_previewBar);

        _sheetCard = new Border
        {
            Background = SheetBackdropBrush,
            BorderBrush = SheetBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            Visibility = Visibility.Collapsed,
            Child = sheetGrid
        };

        _statusText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 12.5,
            FontWeight = FontWeights.Medium
        };
        _statusPill = new Border
        {
            Background = Freeze(new SolidColorBrush(Color.FromArgb(232, 29, 29, 31))),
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
        _host.Children.Add(_sheetCard);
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
        _linesPanel.Children.Clear();
        _sheetCard.Visibility = Visibility.Collapsed;
        _previewBar.Visibility = Visibility.Collapsed;
        _host.Background = Freeze(new SolidColorBrush(Color.FromArgb(90, 16, 16, 20)));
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
            _linesPanel.Children.Clear();
            _sheetCard.Visibility = Visibility.Collapsed;
            _previewBar.Visibility = Visibility.Collapsed;
            _host.Background = Freeze(new SolidColorBrush(Color.FromArgb(110, 16, 16, 20)));
            _statusText.Text = AppLocalization.T(result.ErrorKey ?? "Str_ShotOcrEmpty");
            _statusPill.Visibility = Visibility.Visible;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        _host.Background = Brushes.Transparent;
        _statusPill.Visibility = Visibility.Collapsed;
        _sheetCard.Opacity = 1.0;
        _sheetCard.Visibility = Visibility.Visible;
        _headerHintText.Text = AppLocalization.T("Str_ShotOcrHint");
        RebuildChips();
    }

    public void ToggleSplitMode(double viewportWidth, double viewportHeight)
    {
        _charSplitMode = !_charSplitMode;
        if (_lastResult is { Lines.Count: > 0 })
        {
            RebuildChips();
        }
    }

    public void SelectAll()
    {
        foreach (var chip in _chips)
            SetChipSelected(chip, true);
        UpdateSelectionPreview();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearSelection()
    {
        foreach (var chip in _chips)
            SetChipSelected(chip, false);
        UpdateSelectionPreview();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Hide()
    {
        _isSweepDragging = false;
        _lastResult = null;
        _chips.Clear();
        _linesPanel.Children.Clear();
        _sheetCard.Opacity = 1.0;
        _sheetCard.Visibility = Visibility.Collapsed;
        _previewBar.Visibility = Visibility.Collapsed;
        _statusPill.Visibility = Visibility.Collapsed;
        _host.Background = Brushes.Transparent;
        _host.Visibility = Visibility.Collapsed;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RebuildChips()
    {
        _chips.Clear();
        _linesPanel.Children.Clear();
        if (_lastResult is null) return;

        var tokens = BigBangTokenizer.Tokenize(_lastResult.Lines, _charSplitMode);
        WrapPanel? currentRow = null;
        int currentLineIdx = -1;

        foreach (var token in tokens)
        {
            if (token.LineIndex != currentLineIdx || currentRow is null)
            {
                currentLineIdx = token.LineIndex;
                currentRow = new WrapPanel
                {
                    Orientation = System.Windows.Controls.Orientation.Horizontal,
                    Margin = new Thickness(0, 0, 0, 6)
                };
                _linesPanel.Children.Add(currentRow);
            }

            var label = new TextBlock
            {
                Text = token.Text,
                FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI"),
                FontSize = 13.5,
                FontWeight = FontWeights.Medium,
                Foreground = ChipIdleFg,
                VerticalAlignment = VerticalAlignment.Center
            };

            var border = new Border
            {
                Background = ChipIdleBg,
                BorderBrush = ChipIdleBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(8.5, 4, 8.5, 4),
                Margin = new Thickness(0, 0, 5, 5),
                Cursor = Cursors.Hand,
                Child = label
            };

            var entry = new ChipEntry { Token = token, Border = border, Label = label, IsSelected = false };

            border.MouseLeftButtonDown += (_, e) =>
            {
                _isSweepDragging = true;
                _sweepTargetSelected = !entry.IsSelected;
                SetChipSelected(entry, _sweepTargetSelected);
                UpdateSelectionPreview();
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
                        UpdateSelectionPreview();
                        SelectionChanged?.Invoke(this, EventArgs.Empty);
                    }
                }
                else if (!entry.IsSelected)
                {
                    border.Background = ChipHoverBg;
                    border.BorderBrush = ChipHoverBorder;
                }
            };
            border.MouseLeave += (_, _) =>
            {
                if (!entry.IsSelected)
                {
                    border.Background = ChipIdleBg;
                    border.BorderBrush = ChipIdleBorder;
                }
            };
            border.MouseLeftButtonUp += (_, e) =>
            {
                _isSweepDragging = false;
                e.Handled = true;
            };

            _chips.Add(entry);
            currentRow.Children.Add(border);
        }

        _scrollViewer.ScrollToTop();
        UpdateSelectionPreview();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateSelectionPreview()
    {
        int count = SelectedCount;
        if (count <= 0)
        {
            _previewBar.Visibility = Visibility.Collapsed;
            return;
        }

        string joined = SelectedText.Replace("\r\n", " ").Replace("\n", " ");
        _previewText.Text = AppLocalization.F("Str_ShotOcrSelectedPreview", count, joined);
        _previewBar.Visibility = Visibility.Visible;
    }

    private static void SetChipSelected(ChipEntry chip, bool selected)
    {
        chip.IsSelected = selected;
        chip.Border.Background = selected ? ChipSelectedBg : ChipIdleBg;
        chip.Border.BorderBrush = selected ? ChipSelectedBorder : ChipIdleBorder;
        chip.Label.Foreground = selected ? ChipSelectedFg : ChipIdleFg;
        chip.Label.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Medium;
    }

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
