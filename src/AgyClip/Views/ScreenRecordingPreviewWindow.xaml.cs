using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using AgyClip.Native;
using AgyClip.Services;

namespace AgyClip.Views;

/// <summary>
/// Topmost video preview dialog shown immediately after stopping a region screen recording.
/// Does NOT save permanently by default; user chooses Save As MP4, Copy File, or Close (leaving
/// the single-slot temp file to be auto-purged on the next recording).
/// </summary>
public partial class ScreenRecordingPreviewWindow : Window
{
    private readonly ScreenRecordingResult _result;
    private readonly bool _isSavedFile;
    private readonly DispatcherTimer _seekTimer;
    private bool _isPlaying;
    private bool _isDraggingSlider;
    private double _totalSeconds;

    public bool WasSavedByUser { get; private set; }

    public ScreenRecordingPreviewWindow(ScreenRecordingResult result, bool isSavedFile = false)
    {
        InitializeComponent();
        _result = result;
        _isSavedFile = isSavedFile;

        MetaSummaryText.Text = $"{result.Width} × {result.Height} · {FormatTime(result.Duration)} · {ClipContentHelper.FormatBytes(result.FileSizeBytes)}";
        AudioTagText.Text = AppLocalization.T(result.HasAudio ? "Str_RecTagWithAudio" : "Str_RecTagMuted");

        if (_isSavedFile)
        {
            NoticeText.Text = AppLocalization.F("Str_RecSavedPathFmt", result.FilePath);
            NoticeText.ToolTip = result.FilePath;
            OpenFolderBtn.Visibility = Visibility.Visible;
        }

        _seekTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _seekTimer.Tick += (_, _) => UpdateSeekUi();

        Loaded += OnLoaded;
        Closing += OnClosing;
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Topmost = true;
        Activate();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            Win32WindowStyles.ForceForegroundWindow(hwnd);

        if (File.Exists(_result.FilePath))
        {
            VideoPlayer.Source = new Uri(_result.FilePath, UriKind.Absolute);
            VideoPlayer.Play();
            _isPlaying = true;
            PlayPauseBtn.Content = "⏸";
            _seekTimer.Start();
        }
    }

    private void VideoPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (VideoPlayer.NaturalDuration.HasTimeSpan)
        {
            _totalSeconds = Math.Max(0.1, VideoPlayer.NaturalDuration.TimeSpan.TotalSeconds);
            SeekSlider.Maximum = _totalSeconds;
            UpdateSeekUi();
        }
    }

    private void VideoPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        VideoPlayer.Position = TimeSpan.Zero;
        VideoPlayer.Play();
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_isPlaying)
        {
            VideoPlayer.Pause();
            _isPlaying = false;
            PlayPauseBtn.Content = "▶";
        }
        else
        {
            VideoPlayer.Play();
            _isPlaying = true;
            PlayPauseBtn.Content = "⏸";
        }
    }

    private void SeekSlider_DragStart(object sender, MouseButtonEventArgs e) => _isDraggingSlider = true;

    private void SeekSlider_DragEnd(object sender, MouseButtonEventArgs e)
    {
        _isDraggingSlider = false;
        VideoPlayer.Position = TimeSpan.FromSeconds(SeekSlider.Value);
    }

    private void UpdateSeekUi()
    {
        if (_totalSeconds <= 0) return;
        var pos = VideoPlayer.Position;
        if (!_isDraggingSlider)
            SeekSlider.Value = Math.Min(_totalSeconds, pos.TotalSeconds);
        TimeCodeText.Text = $"{FormatTime(pos)} / {FormatTime(TimeSpan.FromSeconds(_totalSeconds))}";
    }

    private void SaveVideo_Click(object sender, RoutedEventArgs e)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = AppLocalization.T("Str_RecSaveDialogTitle"),
            Filter = "MP4 Video (*.mp4)|*.mp4",
            FileName = _isSavedFile && !string.IsNullOrWhiteSpace(_result.FilePath)
                ? Path.GetFileName(_result.FilePath)
                : $"502Clip_Record_{stamp}.mp4"
        };

        if (dialog.ShowDialog(this) == true)
        {
            try
            {
                File.Copy(_result.FilePath, dialog.FileName, overwrite: true);
                WasSavedByUser = true;
                StatusText.Text = AppLocalization.T("Str_ToastRecSaved");
            }
            catch
            {
                StatusText.Text = AppLocalization.T("Str_ToastRecSaveFailed");
            }
        }
    }

    private void CopyVideoFile_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(_result.FilePath)) return;
        try
        {
            var files = new StringCollection { _result.FilePath };
            System.Windows.Clipboard.SetFileDropList(files);
            StatusText.Text = AppLocalization.T("Str_ToastRecCopiedFile");
        }
        catch
        {
            StatusText.Text = AppLocalization.T("Str_ToastRecSaveFailed");
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(_result.FilePath))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_result.FilePath}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private void DiscardClose_Click(object sender, RoutedEventArgs e) => Close();

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.Space)
        {
            PlayPause_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _seekTimer.Stop();
        try
        {
            VideoPlayer.Stop();
            VideoPlayer.Close();
            VideoPlayer.Source = null;
        }
        catch { }
    }

    private static string FormatTime(TimeSpan ts) =>
        $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}";
}
