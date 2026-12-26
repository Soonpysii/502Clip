using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using Forms = System.Windows.Forms;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;

namespace AgyClip.Views;

/// <summary>
/// Minimalist frosted translation popup following active theme &amp; opacity tokens.
/// Pure 2D border styling (zero DropShadowEffect), delta-based dragging (zero DragMove),
/// single Copy &amp; auto-close primary action, and built-in 50-entry persistent history view.
/// </summary>
public partial class TranslationPopupWindow : Window
{
    private readonly TranslationService _translationService;
    private readonly TranslationHistoryService _historyService;
    private readonly IAppSettingsStore _settingsStore;
    private readonly DispatcherTimer _debounceTimer;

    private CancellationTokenSource? _requestCts;
    private TranslationDirection _currentDirection = TranslationDirection.EnToZh;
    private bool _directionLockedManually;
    private bool _isPinned;
    private bool _isHistoryView;
    private bool _suppressTextChanged;
    private bool _isDraggingWindow;
    private Point _dragStartScreenPx;
    private double _dragStartLeft;
    private double _dragStartTop;
    private long _shownAtTick;
    private string _currentTranslation = string.Empty;

    public event EventHandler<string>? CopyRequested;

    public IntPtr Handle => new WindowInteropHelper(this).Handle;

    public TranslationPopupWindow(
        TranslationService translationService,
        TranslationHistoryService historyService,
        IAppSettingsStore settingsStore)
    {
        InitializeComponent();
        _translationService = translationService;
        _historyService = historyService;
        _settingsStore = settingsStore;

        _debounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _debounceTimer.Tick += (_, _) =>
        {
            _debounceTimer.Stop();
            _ = RunTranslationAsync();
        };

        UpdateDirectionPill();
        RefreshHistoryUi();
        ApplyBackdropOpacity();

        _settingsStore.SettingsChanged += OnSettingsChanged;
        AppLocalization.LanguageChanged += OnLanguageChanged;
        Deactivated += OnDeactivated;
        PreviewKeyDown += OnPreviewKeyDown;
        Closing += OnClosing;
    }

    public void ShowAtScreenPoint(int cursorPxX, int cursorPxY, string? initialText)
    {
        ApplyBackdropOpacity();
        _shownAtTick = Net48Compat.TickCount64;
        _directionLockedManually = false;
        SetHistoryView(false);
        RefreshHistoryUi();

        bool wasVisible = IsVisible;
        bool hasInitial = !string.IsNullOrWhiteSpace(initialText);

        // Keep existing popup position intact when already open and re-triggered
        if (!wasVisible)
        {
            var dpiBefore = VisualTreeHelper.GetDpi(this);
            PositionNearPoint(cursorPxX, cursorPxY);
            Show();
            var dpiAfter = VisualTreeHelper.GetDpi(this);
            if (Math.Abs(dpiAfter.DpiScaleX - dpiBefore.DpiScaleX) > 0.01 ||
                Math.Abs(dpiAfter.DpiScaleY - dpiBefore.DpiScaleY) > 0.01)
            {
                PositionNearPoint(cursorPxX, cursorPxY);
            }
        }
        Topmost = true;
        if (!wasVisible || !hasInitial)
            Win32WindowStyles.ForceForegroundWindow(Handle);

        _suppressTextChanged = true;
        SourceTextBox.Text = hasInitial ? initialText!.Trim() : string.Empty;
        _suppressTextChanged = false;
        UpdateSourcePlaceholderAndClear();

        if (hasInitial)
        {
            _currentDirection = TranslationDirectionResolver.ResolveAutoDirection(SourceTextBox.Text);
            UpdateDirectionPill();
            _ = RunTranslationAsync();
        }
        else
        {
            CancelPendingRequest();
            _currentTranslation = string.Empty;
            ResultTextBox.Text = string.Empty;
            StatusOverlayPanel.Visibility = Visibility.Collapsed;
            CopyBtn.IsEnabled = false;
            _currentDirection = TranslationDirection.EnToZh;
            UpdateDirectionPill();
            SourceTextBox.Focus();
            SourceTextBox.SelectAll();
        }
    }

    public void ForceClose()
    {
        Closing -= OnClosing;
        CancelPendingRequest();
        _debounceTimer.Stop();
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        AppLocalization.LanguageChanged -= OnLanguageChanged;
        Close();
    }

    private void PositionNearPoint(int cursorPxX, int cursorPxY)
    {
        var screen = Forms.Screen.FromPoint(new System.Drawing.Point(cursorPxX, cursorPxY));
        var area = screen.WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        double areaLeft = area.Left / scaleX;
        double areaTop = area.Top / scaleY;
        double areaRight = area.Right / scaleX;
        double areaBottom = area.Bottom / scaleY;

        double winW = Width > 0 ? Width : 408;
        double winH = Height > 0 ? Height : 306;

        double desiredLeft = (cursorPxX / scaleX) + 12;
        double desiredTop = (cursorPxY / scaleY) + 16;

        Left = Math.Max(areaLeft + 8, Math.Min(areaRight - winW - 8, desiredLeft));
        Top = Math.Max(areaTop + 8, Math.Min(areaBottom - winH - 8, desiredTop));
    }

    private void ApplyBackdropOpacity()
    {
        double op = Net48Compat.Clamp(_settingsStore.Current.WindowOpacity, 0.72, 1.0);
        ShellBackdrop.Opacity = op;
    }

    private async Task RunTranslationAsync()
    {
        CancelPendingRequest();
        string source = SourceTextBox.Text?.Trim() ?? string.Empty;
        if (source.Length == 0)
        {
            _currentTranslation = string.Empty;
            ResultTextBox.Text = string.Empty;
            StatusOverlayPanel.Visibility = Visibility.Collapsed;
            CopyBtn.IsEnabled = false;
            return;
        }

        var cts = new CancellationTokenSource();
        _requestCts = cts;
        var direction = _currentDirection;
        var customConfig = TranslationProviderConfig.FromSettings(_settingsStore.Current);

        ResultTextBox.Text = string.Empty;
        _currentTranslation = string.Empty;
        CopyBtn.IsEnabled = false;
        StatusOverlayText.Text = AppLocalization.T("Str_Translate_Loading");
        StatusOverlayText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        RetryBtn.Visibility = Visibility.Collapsed;
        StatusOverlayPanel.Visibility = Visibility.Visible;

        try
        {
            var result = await _translationService.TranslateAsync(source, direction, customConfig, cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_requestCts, cts))
                return;

            if (result.Success)
            {
                _currentTranslation = result.TranslatedText;
                StatusOverlayPanel.Visibility = Visibility.Collapsed;
                ResultTextBox.Text = result.TranslatedText;
                CopyBtn.IsEnabled = true;

                _historyService.Record(source, result.TranslatedText, direction);
                RefreshHistoryUi();
            }
            else
            {
                StatusOverlayText.Text = result.ErrorMessage ?? AppLocalization.T("Str_Translate_AllFailed");
                StatusOverlayText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
                RetryBtn.Visibility = Visibility.Visible;
                StatusOverlayPanel.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer text or popup dismissed
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested || !ReferenceEquals(_requestCts, cts))
                return;
            StatusOverlayText.Text = ex.Message;
            StatusOverlayText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            RetryBtn.Visibility = Visibility.Visible;
            StatusOverlayPanel.Visibility = Visibility.Visible;
        }
    }

    private void CancelPendingRequest()
    {
        var prev = _requestCts;
        _requestCts = null;
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
    }

    private void UpdateDirectionPill()
    {
        DirectionPillBtn.Content = AppLocalization.T(
            _currentDirection == TranslationDirection.ZhToEn
                ? "Str_Translate_DirZhToEn"
                : "Str_Translate_DirEnToZh");
    }

    private void UpdateSourcePlaceholderAndClear()
    {
        bool empty = string.IsNullOrEmpty(SourceTextBox.Text);
        SourcePlaceholderText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearSourceBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetHistoryView(bool showHistory)
    {
        _isHistoryView = showHistory;
        TranslateViewPanel.Visibility = showHistory ? Visibility.Collapsed : Visibility.Visible;
        HistoryViewPanel.Visibility = showHistory ? Visibility.Visible : Visibility.Collapsed;

        if (showHistory)
        {
            HistoryToggleBtn.SetResourceReference(BackgroundProperty, "BrandOrangeSoftBrush");
            HistoryToggleBtn.SetResourceReference(ForegroundProperty, "BrandOrangeBrush");
            RefreshHistoryUi();
        }
        else
        {
            HistoryToggleBtn.ClearValue(BackgroundProperty);
            HistoryToggleBtn.ClearValue(ForegroundProperty);
        }
    }

    private void RefreshHistoryUi()
    {
        var entries = _historyService.GetAll();
        HistoryListControl.ItemsSource = entries;
        bool hasItems = entries.Count > 0;
        HistoryEmptyText.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
        ClearHistoryBtn.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SourceTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressTextChanged) return;
        UpdateSourcePlaceholderAndClear();
        if (!_directionLockedManually)
        {
            _currentDirection = TranslationDirectionResolver.ResolveAutoDirection(SourceTextBox.Text);
            UpdateDirectionPill();
        }
        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    private void SourceTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            _debounceTimer.Stop();
            _ = RunTranslationAsync();
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Hide();
        }
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (_isPinned || _isDraggingWindow) return;
        if (Net48Compat.TickCount64 - _shownAtTick < 260) return;
        Hide();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
    }

    private void OnSettingsChanged(object? sender, AppSettings settings) =>
        Dispatcher.BeginInvoke(ApplyBackdropOpacity);

    private void OnLanguageChanged(object? sender, string lang) =>
        Dispatcher.BeginInvoke(UpdateDirectionPill);

    private void SwapDirectionBtn_Click(object sender, RoutedEventArgs e)
    {
        _directionLockedManually = true;
        _currentDirection = TranslationDirectionResolver.Flip(_currentDirection);
        UpdateDirectionPill();
        if (_isHistoryView) SetHistoryView(false);
        _debounceTimer.Stop();
        _ = RunTranslationAsync();
    }

    private void HistoryToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        SetHistoryView(!_isHistoryView);
        RefreshHistoryUi();
    }

    private void HistoryRow_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && IsInsideButton(dep))
            return;
        if ((sender as FrameworkElement)?.Tag is not TranslationHistoryEntry entry)
            return;

        CancelPendingRequest();
        _debounceTimer.Stop();
        _directionLockedManually = true;
        _currentDirection = entry.Direction;
        UpdateDirectionPill();

        _suppressTextChanged = true;
        SourceTextBox.Text = entry.SourceText;
        _suppressTextChanged = false;
        UpdateSourcePlaceholderAndClear();

        _currentTranslation = entry.TranslatedText;
        ResultTextBox.Text = entry.TranslatedText;
        StatusOverlayPanel.Visibility = Visibility.Collapsed;
        CopyBtn.IsEnabled = true;

        SetHistoryView(false);
        RefreshHistoryUi();
    }

    private void HistoryCopyBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.Tag is not TranslationHistoryEntry entry)
            return;
        if (string.IsNullOrEmpty(entry.TranslatedText))
            return;

        CopyRequested?.Invoke(this, entry.TranslatedText);
        Hide();
    }

    private void HistoryDeleteBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.Tag is not TranslationHistoryEntry entry)
            return;

        _historyService.Remove(entry.Id);
        RefreshHistoryUi();
    }

    private void ClearHistoryBtn_Click(object sender, RoutedEventArgs e)
    {
        _historyService.Clear();
        RefreshHistoryUi();
    }

    private void PinToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _isPinned = !_isPinned;
        PinIconPath.Opacity = _isPinned ? 1.0 : 0.68;
        if (_isPinned)
        {
            PinToggleBtn.SetResourceReference(BackgroundProperty, "BrandOrangeSoftBrush");
            PinToggleBtn.SetResourceReference(ForegroundProperty, "BrandOrangeBrush");
        }
        else
        {
            PinToggleBtn.ClearValue(BackgroundProperty);
            PinToggleBtn.ClearValue(ForegroundProperty);
        }
    }

    private void ClearSourceBtn_Click(object sender, RoutedEventArgs e)
    {
        SourceTextBox.Text = string.Empty;
        SourceTextBox.Focus();
    }

    private void RetryBtn_Click(object sender, RoutedEventArgs e) => _ = RunTranslationAsync();
    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Hide();

    private void CopyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentTranslation)) return;
        CopyRequested?.Invoke(this, _currentTranslation);
        Hide();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && IsInsideButton(dep))
            return;
        if (!Win32WindowStyles.GetCursorPos(out var pt))
            return;

        _isDraggingWindow = true;
        _dragStartScreenPx = new Point(pt.X, pt.Y);
        _dragStartLeft = Left;
        _dragStartTop = Top;
        ((UIElement)sender).CaptureMouse();
        e.Handled = true;
    }

    private void Header_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingWindow || !Win32WindowStyles.GetCursorPos(out var pt))
            return;

        var dpi = VisualTreeHelper.GetDpi(this);
        double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        Left = _dragStartLeft + (pt.X - _dragStartScreenPx.X) / scaleX;
        Top = _dragStartTop + (pt.Y - _dragStartScreenPx.Y) / scaleY;
    }

    private void Header_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingWindow) return;
        _isDraggingWindow = false;
        ((UIElement)sender).ReleaseMouseCapture();
        e.Handled = true;
    }

    private void ResizeGrip_DragDelta(object sender, DragDeltaEventArgs e)
    {
        Width = Math.Max(MinWidth, Width + e.HorizontalChange);
        Height = Math.Max(MinHeight, Height + e.VerticalChange);
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is System.Windows.Controls.Button)
                return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }
}
