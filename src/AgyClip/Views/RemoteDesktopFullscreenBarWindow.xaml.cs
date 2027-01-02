using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using Color = System.Windows.Media.Color;

namespace AgyClip.Views;

/// <summary>
/// Owned pure-2D floating top bar shown during fullscreen remote desktop sessions.
/// Renders cleanly above the DirectX HwndHost SwapChain without WPF airspace clipping.
/// </summary>
public partial class RemoteDesktopFullscreenBarWindow : Window
{
    private readonly Action<int> _onSelectDisplay;
    private readonly Action _onTogglePrivacyScreen;
    private readonly Action _onToggleSubtitleMic;
    private readonly Action _onOpenSubtitleText;
    private readonly Action _onOpenSubtitleMenu;
    private readonly Action<ScreenRecordAudioMode> _onStartRecording;
    private readonly Action _onTogglePauseRecording;
    private readonly Action _onStopRecording;
    private readonly Action _onExitFullscreen;
    private readonly Action _onDisconnect;
    private System.Windows.Controls.ContextMenu? _recordMenu;
    private bool _isLoading;
    private bool _isRecording;
    private bool _isFinalizing;
    private Rect _lastMonitorDipBounds;

    public bool IsPinned => PinToggle.IsChecked == true;
    public bool IsRecordMenuOpen => _recordMenu?.IsOpen == true;

    public RemoteDesktopFullscreenBarWindow(
        string hostName,
        Action<int> onSelectDisplay,
        Action onTogglePrivacyScreen,
        Action<ScreenRecordAudioMode> onStartRecording,
        Action onTogglePauseRecording,
        Action onStopRecording,
        Action onExitFullscreen,
        Action onDisconnect,
        Action? onToggleSubtitleMic = null,
        Action? onOpenSubtitleText = null,
        Action? onOpenSubtitleMenu = null)
    {
        InitializeComponent();
        HostNameText.Text = hostName;
        _onSelectDisplay = onSelectDisplay;
        _onTogglePrivacyScreen = onTogglePrivacyScreen;
        _onToggleSubtitleMic = onToggleSubtitleMic ?? (() => { });
        _onOpenSubtitleText = onOpenSubtitleText ?? (() => { });
        _onOpenSubtitleMenu = onOpenSubtitleMenu ?? (() => { });
        _onStartRecording = onStartRecording;
        _onTogglePauseRecording = onTogglePauseRecording;
        _onStopRecording = onStopRecording;
        _onExitFullscreen = onExitFullscreen;
        _onDisconnect = onDisconnect;
    }

    public void SetPrivacyButtonVisible(bool visible)
    {
        PrivacyScreenBtn.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        RecenterIfPositioned();
    }

    public void UpdatePrivacyScreenState(bool isActive, bool isPending)
    {
        PrivacyScreenBtn.IsEnabled = !isPending;
        PrivacyDot.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
        PrivacyBtnText.Text = AppLocalization.T(isActive ? "Str_Remote_BtnPrivacyScreenOn" : "Str_Remote_BtnPrivacyScreen");
        if (isActive)
        {
            PrivacyScreenBtn.SetResourceReference(BackgroundProperty, "BrandOrangeSoftBrush");
            PrivacyScreenBtn.SetResourceReference(BorderBrushProperty, "BrandOrangeBrush");
            PrivacyScreenBtn.SetResourceReference(ForegroundProperty, "BrandOrangeBrush");
            PrivacyBtnText.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            PrivacyScreenBtn.ClearValue(BackgroundProperty);
            PrivacyScreenBtn.ClearValue(BorderBrushProperty);
            PrivacyScreenBtn.ClearValue(ForegroundProperty);
            PrivacyBtnText.FontWeight = FontWeights.Normal;
        }
        RecenterIfPositioned();
    }

    public void UpdateSubtitleState(bool isMicOn, bool isDownloading, int downloadPercent)
    {
        if (isDownloading)
        {
            SubtitleBtn.IsEnabled = false;
            SubtitleDot.Visibility = Visibility.Visible;
            SubtitleDot.Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x00));
            SubtitleBtnText.Text = AppLocalization.F("Str_Remote_SubBtnDownloadingFmt", downloadPercent);
            SubtitleBtn.ClearValue(BackgroundProperty);
            SubtitleBtn.ClearValue(BorderBrushProperty);
            SubtitleBtn.ClearValue(ForegroundProperty);
            SubtitleBtnText.FontWeight = FontWeights.Normal;
        }
        else if (isMicOn)
        {
            SubtitleBtn.IsEnabled = true;
            SubtitleDot.Visibility = Visibility.Visible;
            SubtitleDot.Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x00));
            SubtitleBtnText.Text = AppLocalization.T("Str_Remote_SubBtnOn");
            SubtitleBtn.SetResourceReference(BackgroundProperty, "BrandOrangeSoftBrush");
            SubtitleBtn.SetResourceReference(BorderBrushProperty, "BrandOrangeBrush");
            SubtitleBtn.SetResourceReference(ForegroundProperty, "BrandOrangeBrush");
            SubtitleBtnText.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            SubtitleBtn.IsEnabled = true;
            SubtitleDot.Visibility = Visibility.Collapsed;
            SubtitleDot.Fill = TryFindResource("BrandOrangeBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Orange;
            SubtitleBtnText.Text = AppLocalization.T("Str_Remote_SubBtn");
            SubtitleBtn.ClearValue(BackgroundProperty);
            SubtitleBtn.ClearValue(BorderBrushProperty);
            SubtitleBtn.ClearValue(ForegroundProperty);
            SubtitleBtnText.FontWeight = FontWeights.Normal;
        }
        RecenterIfPositioned();
    }

    public void UpdateRecordingState(bool isRecording, TimeSpan elapsed, bool isFinalizing, bool dotVisible = true, bool isPaused = false)
    {
        _isRecording = isRecording;
        _isFinalizing = isFinalizing;
        RecordBtn.IsEnabled = !isFinalizing;
        RecordPauseBtn.Visibility = (isRecording && !isFinalizing) ? Visibility.Visible : Visibility.Collapsed;
        if (isRecording && !isFinalizing)
            RecordPauseBtn.Content = AppLocalization.T(isPaused ? "Str_RecResumeBtn" : "Str_RecPauseBtn");

        if (isFinalizing)
        {
            RecordDot.Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30));
            RecordDot.Opacity = 0.45;
            RecordBtnText.Text = AppLocalization.T("Str_Remote_BtnRecordSaving");
            RecordBtn.ToolTip = AppLocalization.T("Str_Remote_RecordStopTip");
            RecordBtn.ClearValue(BackgroundProperty);
            RecordBtn.ClearValue(BorderBrushProperty);
            RecordBtn.ClearValue(ForegroundProperty);
            RecordBtnText.FontWeight = FontWeights.Normal;
        }
        else if (isRecording)
        {
            RecordDot.Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30));
            RecordDot.Opacity = isPaused ? 0.35 : (dotVisible ? 1.0 : 0.35);
            RecordBtnText.Text = isPaused
                ? $"⏸ {(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}"
                : $"{(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}";
            RecordBtn.ToolTip = AppLocalization.T("Str_Remote_RecordStopTip");
            RecordBtn.Background = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0x3B, 0x30));
            RecordBtn.BorderBrush = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0x3B, 0x30));
            RecordBtn.SetResourceReference(ForegroundProperty, "DangerBrush");
            RecordBtnText.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            RecordDot.Fill = TryFindResource("TextMutedBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Gray;
            RecordDot.Opacity = 0.75;
            RecordBtnText.Text = AppLocalization.T("Str_Remote_BtnRecord");
            RecordBtn.ToolTip = AppLocalization.T("Str_Remote_RecordTip");
            RecordBtn.ClearValue(BackgroundProperty);
            RecordBtn.ClearValue(BorderBrushProperty);
            RecordBtn.ClearValue(ForegroundProperty);
            RecordBtnText.FontWeight = FontWeights.Normal;
        }
        RecenterIfPositioned();
    }

    public void UpdateDisplays(RemoteDisplayTopologyPayload topo)
    {
        _isLoading = true;
        try
        {
            DisplayComboBox.Items.Clear();
            foreach (var d in topo.Displays)
            {
                string label = d.IsPrimary
                    ? AppLocalization.F("Str_Remote_DisplayPrimaryFmt", d.Index + 1, d.Width, d.Height)
                    : AppLocalization.F("Str_Remote_DisplaySecondaryFmt", d.Index + 1, d.Width, d.Height);
                DisplayComboBox.Items.Add(new ComboBoxItem { Content = label, Tag = d.Index });
            }
            if (topo.SelectedIndex >= 0 && topo.SelectedIndex < DisplayComboBox.Items.Count)
                DisplayComboBox.SelectedIndex = topo.SelectedIndex;
            else if (DisplayComboBox.Items.Count > 0)
                DisplayComboBox.SelectedIndex = 0;

            ScopeLockBadge.Visibility = topo.IsShareScopeLocked ? Visibility.Visible : Visibility.Collapsed;
            if (topo.IsShareScopeLocked)
                ScopeLockBadgeText.Text = AppLocalization.F("Str_Remote_ViewerScopeLockedFmt", topo.ShareScopeLabel);

            DisplayComboBox.Visibility = (!topo.IsShareScopeLocked && topo.Displays.Count > 1) ? Visibility.Visible : Visibility.Collapsed;
            RecenterIfPositioned();
        }
        finally
        {
            _isLoading = false;
        }
    }

    public void UpdateTelemetry(string text) => TelemetryText.Text = text;

    public void CenterOnMonitor(Rect monitorDipBounds)
    {
        _lastMonitorDipBounds = monitorDipBounds;
        UpdateLayout();
        double w = ActualWidth > 0 ? ActualWidth : 480;
        Left = monitorDipBounds.Left + Math.Max(0, (monitorDipBounds.Width - w) / 2.0);
        Top = monitorDipBounds.Top;
    }

    private void RecenterIfPositioned()
    {
        if (!_lastMonitorDipBounds.IsEmpty)
            CenterOnMonitor(_lastMonitorDipBounds);
    }

    private void DisplayComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;
        if (DisplayComboBox.SelectedItem is ComboBoxItem { Tag: int idx })
            _onSelectDisplay(idx);
    }

    private void PrivacyScreen_Click(object sender, RoutedEventArgs e) => _onTogglePrivacyScreen();
    private void Subtitle_Click(object sender, RoutedEventArgs e) => _onToggleSubtitleMic();
    private void SubtitleText_Click(object sender, RoutedEventArgs e) => _onOpenSubtitleText();
    private void Subtitle_RightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _onOpenSubtitleMenu();
        e.Handled = true;
    }
    private void RecordPause_Click(object sender, RoutedEventArgs e) => _onTogglePauseRecording();

    private void Record_Click(object sender, RoutedEventArgs e)
    {
        if (_isFinalizing) return;
        if (_isRecording)
        {
            _onStopRecording();
            return;
        }

        _recordMenu = RemoteDesktopViewerWindow.BuildRecordAudioMenu(mode => _onStartRecording(mode));
        _recordMenu.PlacementTarget = RecordBtn;
        _recordMenu.Placement = PlacementMode.Bottom;
        _recordMenu.IsOpen = true;
    }

    private void ExitFullscreen_Click(object sender, RoutedEventArgs e) => _onExitFullscreen();
    private void Disconnect_Click(object sender, RoutedEventArgs e) => _onDisconnect();
}
