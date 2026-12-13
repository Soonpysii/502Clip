using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AgyClip.Native;
using AgyClip.Services;
using MediaBrush = System.Windows.Media.Brush;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;

namespace AgyClip.Views;

/// <summary>
/// Floating recording HUD paired with a click-through red capture frame and a 3-second visual countdown.
/// Lets the user choose audio mode (default Mute) before starting, purges previous temp cache on start,
/// supports stopping via the configured screenshot hotkey, and returns the finished ScreenRecordingResult on stop.
/// </summary>
public partial class ScreenRecordingHudWindow : Window
{
    private const int CountdownStartSeconds = 3;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_LAYERED = 0x00080000;

    private readonly Rectangle _screenRectPx;
    private readonly double _scaleX;
    private readonly double _scaleY;
    private readonly string _cacheRootDir;
    private readonly string _stopHotkeyLabel;
    private readonly Window _borderOverlay;
    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _countdownTimer;

    private Window? _countdownOverlay;
    private TextBlock? _countdownOverlayNumber;
    private ScaleTransform? _countdownOverlayScale;
    private ScreenRecordAudioMode _pendingAudioMode;
    private int _countdownRemaining;
    private bool _isCountingDown;

    private Win32ScreenRecorder? _recorder;
    private bool _isRecording;
    private bool _closed;

    public ScreenRecordingResult? RecordingResult { get; private set; }

    public ScreenRecordingHudWindow(
        Rectangle screenRectPx,
        double scaleX,
        double scaleY,
        string cacheRootDir,
        string? stopHotkeyLabel = null)
    {
        InitializeComponent();
        _screenRectPx = screenRectPx;
        _scaleX = scaleX > 0 ? scaleX : 1.0;
        _scaleY = scaleY > 0 ? scaleY : 1.0;
        _cacheRootDir = cacheRootDir;
        _stopHotkeyLabel = string.IsNullOrWhiteSpace(stopHotkeyLabel) ? "Alt+A" : stopHotkeyLabel!.Trim();

        HotkeyHintText.Text = AppLocalization.F("Str_RecHotkeyStopHint", _stopHotkeyLabel);

        _borderOverlay = LongScreenshotCaptureWindow.CreateClickThroughFrameWindow(
            screenRectPx, _scaleX, _scaleY, MediaColor.FromRgb(255, 59, 48));

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _uiTimer.Tick += (_, _) =>
        {
            if (_recorder is null) return;
            var elapsed = _recorder.Elapsed;
            TimerText.Text = $"{(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}";
            RecDot.Opacity = _recorder.IsPaused ? 0.35 : (RecDot.Opacity > 0.6 ? 0.45 : 1.0);
        };

        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdownTimer.Tick += OnCountdownTick;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        PreviewKeyDown += OnPreviewKeyDown;
        Closed += OnClosed;
    }

    /// <summary>
    /// Invoked when the user presses the global screenshot hotkey while this recording session is active.
    /// Stops recording (preserving the video for preview) or cancels an in-progress countdown.
    /// </summary>
    public void RequestStopFromHotkey()
    {
        if (_closed) return;

        void Handle()
        {
            if (_closed) return;
            if (_isRecording)
                StopAndClose(keepResult: true);
            else if (_isCountingDown)
                StopAndClose(keepResult: false);
        }

        if (Dispatcher.CheckAccess())
            Handle();
        else
            Dispatcher.BeginInvoke((Action)Handle);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32WindowStyles.ApplyFloatingToolWindowStyles(hwnd, noActivate: true);
        Win32ScreenCapture.TrySetExcludeFromCapture(hwnd, exclude: true);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _borderOverlay.Show();
        PositionHudNearRegion();
    }

    private void PositionHudNearRegion()
    {
        double regionLeft = _screenRectPx.Left / _scaleX;
        double regionTop = _screenRectPx.Top / _scaleY;
        double regionRight = _screenRectPx.Right / _scaleX;
        double regionBottom = _screenRectPx.Bottom / _scaleY;
        var wa = EdgeDockController.GetWorkAreaDipForPoint(new System.Windows.Point(regionLeft + 10, regionTop + 10), _scaleX, _scaleY);

        UpdateLayout();
        double hudW = ActualWidth > 0 ? ActualWidth : 340;
        double hudH = ActualHeight > 0 ? ActualHeight : 46;

        double left = regionLeft + (regionRight - regionLeft - hudW) * 0.5;
        left = Math.Max(wa.Left + 8, Math.Min(wa.Right - hudW - 8, left));

        double top = regionBottom + 10;
        if (top + hudH > wa.Bottom - 8)
            top = regionTop - hudH - 10;
        if (top < wa.Top + 8)
            top = wa.Top + 8;

        Left = left;
        Top = top;
    }

    private ScreenRecordAudioMode GetSelectedAudioMode()
    {
        if (AudioSystemRadio.IsChecked == true) return ScreenRecordAudioMode.SystemAudio;
        if (AudioMicRadio.IsChecked == true) return ScreenRecordAudioMode.Microphone;
        if (AudioBothRadio.IsChecked == true) return ScreenRecordAudioMode.SystemAndMic;
        return ScreenRecordAudioMode.None;
    }

    private void StartRecording_Click(object sender, RoutedEventArgs e)
    {
        if (_isRecording || _isCountingDown || _closed) return;

        _pendingAudioMode = GetSelectedAudioMode();
        _isCountingDown = true;
        _countdownRemaining = CountdownStartSeconds;

        SetupPanel.Visibility = Visibility.Collapsed;
        CountdownPanel.Visibility = Visibility.Visible;
        HudCountdownText.Text = _countdownRemaining.ToString();
        PositionHudNearRegion();

        ShowCountdownOverlay(_countdownRemaining);
        _countdownTimer.Start();
    }

    private void OnCountdownTick(object? sender, EventArgs e)
    {
        if (_closed || !_isCountingDown)
        {
            _countdownTimer.Stop();
            return;
        }

        _countdownRemaining--;
        if (_countdownRemaining > 0)
        {
            HudCountdownText.Text = _countdownRemaining.ToString();
            UpdateCountdownOverlay(_countdownRemaining);
            return;
        }

        _countdownTimer.Stop();
        _isCountingDown = false;
        CloseCountdownOverlay();
        BeginActualRecording(_pendingAudioMode);
    }

    private void ShowCountdownOverlay(int initialNumber)
    {
        CloseCountdownOverlay();

        double regionLeft = _screenRectPx.Left / _scaleX;
        double regionTop = _screenRectPx.Top / _scaleY;
        double regionW = _screenRectPx.Width / _scaleX;
        double regionH = _screenRectPx.Height / _scaleY;

        double badgeSize = Math.Max(64, Math.Min(108, Math.Min(regionW, regionH) * 0.45));
        double fontSize = Math.Max(30, badgeSize * 0.50);

        _countdownOverlayScale = new ScaleTransform(1.0, 1.0);
        _countdownOverlayNumber = new TextBlock
        {
            Text = initialNumber.ToString(),
            Foreground = MediaBrushes.White,
            FontSize = fontSize,
            FontWeight = FontWeights.Bold,
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI"),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var badge = new Border
        {
            Width = badgeSize,
            Height = badgeSize,
            CornerRadius = new CornerRadius(badgeSize * 0.5),
            Background = new SolidColorBrush(MediaColor.FromArgb(0xDC, 0x1D, 0x1D, 0x1F)),
            BorderBrush = new SolidColorBrush(MediaColor.FromRgb(0xFF, 0x6B, 0x00)),
            BorderThickness = new Thickness(2.5),
            RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
            RenderTransform = _countdownOverlayScale,
            Child = _countdownOverlayNumber
        };

        var overlay = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = MediaBrushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = ResizeMode.NoResize,
            IsHitTestVisible = false,
            Width = badgeSize + 28,
            Height = badgeSize + 28,
            Left = regionLeft + (regionW - (badgeSize + 28)) * 0.5,
            Top = regionTop + (regionH - (badgeSize + 28)) * 0.5,
            Content = new Grid { Children = { badge } }
        };

        overlay.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(overlay).Handle;
            Win32WindowStyles.ApplyFloatingToolWindowStyles(hwnd, noActivate: true);
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT | WS_EX_LAYERED);
            Win32ScreenCapture.TrySetExcludeFromCapture(hwnd, exclude: true);
        };

        _countdownOverlay = overlay;
        overlay.Show();
        PulseCountdownOverlay();
    }

    private void UpdateCountdownOverlay(int number)
    {
        if (_countdownOverlayNumber is not null)
            _countdownOverlayNumber.Text = number.ToString();
        PulseCountdownOverlay();
    }

    private void PulseCountdownOverlay()
    {
        if (_countdownOverlayScale is null) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var anim = new DoubleAnimation(1.20, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease };
        _countdownOverlayScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        _countdownOverlayScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void CloseCountdownOverlay()
    {
        if (_countdownOverlay is null) return;
        try { _countdownOverlay.Close(); } catch { }
        _countdownOverlay = null;
        _countdownOverlayNumber = null;
        _countdownOverlayScale = null;
    }

    private void BeginActualRecording(ScreenRecordAudioMode audioMode)
    {
        if (_isRecording || _closed) return;

        // Always delete previous unsaved recording cache before starting a new recording
        var outputPath = ScreenRecordingCacheManager.PrepareFreshRecordingPath(_cacheRootDir);

        _recorder = new Win32ScreenRecorder(_screenRectPx, outputPath, audioMode, fps: 24);
        _recorder.Start();
        _isRecording = true;

        CountdownPanel.Visibility = Visibility.Collapsed;
        SetupPanel.Visibility = Visibility.Collapsed;
        RecordingPanel.Visibility = Visibility.Visible;
        ActiveAudioBadge.Text = audioMode switch
        {
            ScreenRecordAudioMode.SystemAudio => AppLocalization.T("Str_RecAudioSystem"),
            ScreenRecordAudioMode.Microphone => AppLocalization.T("Str_RecAudioMic"),
            ScreenRecordAudioMode.SystemAndMic => AppLocalization.T("Str_RecAudioBoth"),
            _ => AppLocalization.T("Str_RecAudioMute")
        };

        PositionHudNearRegion();
        _uiTimer.Start();
    }

    private void PauseResume_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is null) return;
        _recorder.TogglePause();
        PauseBtn.Content = AppLocalization.T(_recorder.IsPaused ? "Str_RecResumeBtn" : "Str_RecPauseBtn");
    }

    private void StopRecording_Click(object sender, RoutedEventArgs e)
    {
        StopAndClose(keepResult: true);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        StopAndClose(keepResult: false);
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            StopAndClose(keepResult: _isRecording);
            e.Handled = true;
        }
    }

    private void StopAndClose(bool keepResult)
    {
        if (_closed) return;
        _closed = true;
        _isCountingDown = false;
        _countdownTimer.Stop();
        _uiTimer.Stop();
        CloseCountdownOverlay();

        if (_recorder is not null)
        {
            var res = _recorder.Stop();
            _recorder.Dispose();
            _recorder = null;

            if (keepResult && res.HasValue)
                RecordingResult = res;
            else
                ScreenRecordingCacheManager.PurgePreviousCache(_cacheRootDir);
        }

        Close();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _isCountingDown = false;
        _countdownTimer.Stop();
        _uiTimer.Stop();
        CloseCountdownOverlay();
        if (_recorder is not null)
        {
            try { _recorder.Stop(); } catch { }
            _recorder.Dispose();
            _recorder = null;
        }
        try { _borderOverlay.Close(); } catch { }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
