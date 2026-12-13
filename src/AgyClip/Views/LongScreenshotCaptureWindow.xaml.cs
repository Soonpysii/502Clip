using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AgyClip.Infrastructure;
using AgyClip.Native;
using AgyClip.Services;
using Brushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;

namespace AgyClip.Views;

/// <summary>
/// Interactive rolling long-screenshot capture HUD paired with a click-through hollow orange border.
/// Owns Win32ScreenCapture.RegionCapturer on a single dedicated background worker thread so GDI HDC
/// affinity is 100% respected and UI stays completely responsive.
/// </summary>
public partial class LongScreenshotCaptureWindow : Window
{
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_LAYERED = 0x00080000;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, int dx, int dy, int dwData, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    private readonly Rectangle _screenRectPx;
    private readonly double _scaleX;
    private readonly double _scaleY;
    private readonly LongScreenshotStitcher _stitcher;
    private readonly object _stitchLock = new();
    private readonly DispatcherTimer _autoScrollTimer;
    private readonly Window _borderOverlay;

    private Thread? _captureThread;
    private volatile bool _stopRequested;
    private volatile bool _autoScrollActive;
    private volatile bool _cropScrollOnly;
    private int _stagnantAutoTicks;
    private int _consecutiveMismatchTicks;
    private bool _finished;

    public bool CompletedSuccessfully { get; private set; }
    public byte[]? FinalBgraPixels { get; private set; }
    public int FinalWidth { get; private set; }
    public int FinalHeight { get; private set; }
    public int FinalStride { get; private set; }

    public LongScreenshotCaptureWindow(Rectangle screenRectPx, double scaleX, double scaleY)
    {
        InitializeComponent();
        _screenRectPx = screenRectPx;
        _scaleX = scaleX > 0 ? scaleX : 1.0;
        _scaleY = scaleY > 0 ? scaleY : 1.0;

        _stitcher = new LongScreenshotStitcher(screenRectPx.Width);
        _borderOverlay = CreateClickThroughFrameWindow(screenRectPx, _scaleX, _scaleY, MediaColor.FromRgb(255, 107, 0));

        _autoScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _autoScrollTimer.Tick += (_, _) => SendAutoWheelStep();

        StatsText.Text = $"{screenRectPx.Width} × {screenRectPx.Height} px";

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        PreviewKeyDown += OnPreviewKeyDown;
        Closed += OnClosed;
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

        _stopRequested = false;
        _captureThread = new Thread(CaptureWorkerLoop)
        {
            IsBackground = true,
            Name = "502Clip-LongShotWorker"
        };
        _captureThread.Start();
    }

    private void CaptureWorkerLoop()
    {
        Win32ScreenCapture.RegionCapturer? capturer = null;
        try
        {
            capturer = new Win32ScreenCapture.RegionCapturer(_screenRectPx, bottomUp: false);
            var frameBuf = new byte[capturer.BufferLength];
            var prevRawBuf = new byte[capturer.BufferLength];
            bool hasPrevRaw = false;
            int motionDeferCount = 0;

            while (!_stopRequested)
            {
                if (capturer.CaptureFrame(frameBuf, drawCursor: false))
                {
                    // Lightweight motion-settle gate: avoid feeding mid-animation / mid-lazy-load blur frames
                    // if the screen is still actively morphing (defer at most 2 ticks = ~110ms)
                    bool shouldFeed = true;
                    if (hasPrevRaw && _stitcher.FrameCount > 0)
                    {
                        double rawStepDiff = ComputeFastFrameDiff(prevRawBuf, frameBuf, capturer.Width, capturer.Height, capturer.Stride);
                        if (rawStepDiff >= 2.2 && motionDeferCount < 2)
                        {
                            motionDeferCount++;
                            shouldFeed = false;
                        }
                        else
                        {
                            motionDeferCount = 0;
                        }
                    }

                    Buffer.BlockCopy(frameBuf, 0, prevRawBuf, 0, frameBuf.Length);
                    hasPrevRaw = true;

                    if (shouldFeed)
                    {
                        LongStitchStepResult step;
                        System.Windows.Media.Imaging.BitmapSource? preview = null;
                        lock (_stitchLock)
                        {
                            step = _stitcher.AppendFrame(frameBuf, capturer.Height);
                            if (step.Appended)
                                preview = _stitcher.BuildLivePreviewBitmap(maxPreviewHeightPx: 900);
                        }

                        if (step.Appended)
                        {
                            Interlocked.Exchange(ref _stagnantAutoTicks, 0);
                            Interlocked.Exchange(ref _consecutiveMismatchTicks, 0);
                            Dispatcher.BeginInvoke(() =>
                            {
                                if (_finished) return;
                                if (preview is not null) LivePreviewImage.Source = preview;
                                StatsText.Text = $"{_screenRectPx.Width} × {step.TotalHeight} px";
                                if (step.ReachedMaxHeight)
                                {
                                    _autoScrollActive = false;
                                    AutoScrollToggle.IsChecked = false;
                                    _autoScrollTimer.Stop();
                                    HintText.Foreground = new SolidColorBrush(MediaColor.FromRgb(255, 165, 90));
                                    HintText.Text = AppLocalization.T("Str_LongShotMaxReached");
                                }
                                else
                                {
                                    HintText.Foreground = new SolidColorBrush(MediaColor.FromRgb(184, 184, 192));
                                    HintText.Text = AppLocalization.T("Str_LongShotHint");
                                }
                            });
                        }
                        else if (step.Status == LongStitchStatus.MismatchOrTooFast)
                        {
                            if (Interlocked.Increment(ref _consecutiveMismatchTicks) >= 3)
                            {
                                Dispatcher.BeginInvoke(() =>
                                {
                                    if (_finished) return;
                                    HintText.Foreground = new SolidColorBrush(MediaColor.FromRgb(255, 145, 70));
                                    HintText.Text = AppLocalization.T("Str_LongShotTooFastHint");
                                });
                            }
                        }
                        else if (_autoScrollActive)
                        {
                            if (Interlocked.Increment(ref _stagnantAutoTicks) >= 16)
                            {
                                _autoScrollActive = false;
                                Dispatcher.BeginInvoke(() =>
                                {
                                    AutoScrollToggle.IsChecked = false;
                                    _autoScrollTimer.Stop();
                                });
                            }
                        }
                    }
                }

                Thread.Sleep(55);
            }
        }
        catch (Exception ex)
        {
            AppLogger.LogError("LongScreenshotCaptureWindow.CaptureWorkerLoop", ex);
        }
        finally
        {
            capturer?.Dispose();
        }
    }

    private void PositionHudNearRegion()
    {
        double regionLeft = _screenRectPx.Left / _scaleX;
        double regionTop = _screenRectPx.Top / _scaleY;
        double regionRight = _screenRectPx.Right / _scaleX;
        double regionBottom = _screenRectPx.Bottom / _scaleY;
        var wa = EdgeDockController.GetWorkAreaDipForPoint(new System.Windows.Point(regionLeft + 10, regionTop + 10), _scaleX, _scaleY);

        UpdateLayout();
        double hudW = ActualWidth > 0 ? ActualWidth : 210;
        double hudH = ActualHeight > 0 ? ActualHeight : 300;

        double left = regionRight + 12;
        double top = Math.Max(wa.Top + 8, Math.Min(wa.Bottom - hudH - 8, regionTop));
        if (left + hudW > wa.Right - 8)
            left = regionLeft - hudW - 12;
        if (left < wa.Left + 8)
        {
            left = Math.Max(wa.Left + 8, Math.Min(wa.Right - hudW - 8, regionRight - hudW - 12));
            top = regionBottom + 10 + hudH <= wa.Bottom - 8 ? regionBottom + 10 : Math.Max(wa.Top + 12, regionTop + 12);
        }

        Left = left;
        Top = top;
    }

    private void SendAutoWheelStep()
    {
        if (_finished) return;
        int cx = _screenRectPx.Left + _screenRectPx.Width / 2;
        int cy = _screenRectPx.Top + _screenRectPx.Height / 2;
        SetCursorPos(cx, cy);
        mouse_event(MOUSEEVENTF_WHEEL, 0, 0, -240, UIntPtr.Zero);
    }

    private void AutoScrollToggle_Click(object sender, RoutedEventArgs e)
    {
        if (AutoScrollToggle.IsChecked == true)
        {
            Interlocked.Exchange(ref _stagnantAutoTicks, 0);
            _autoScrollActive = true;
            _autoScrollTimer.Start();
            SendAutoWheelStep();
        }
        else
        {
            _autoScrollActive = false;
            _autoScrollTimer.Stop();
        }
    }

    private void CropScrollOnlyCheck_Changed(object sender, RoutedEventArgs e)
    {
        _cropScrollOnly = CropScrollOnlyCheck.IsChecked == true;
    }

    private static double ComputeFastFrameDiff(byte[] a, byte[] b, int width, int height, int stride)
    {
        int stepY = Math.Max(4, height / 20);
        int stepX = Math.Max(4, width / 24);
        long sum = 0;
        int cnt = 0;
        for (int y = height / 10; y < height - height / 10; y += stepY)
        {
            int row = y * stride;
            for (int x = width / 10; x < width - width / 10; x += stepX)
            {
                int o = row + (x << 2);
                sum += Math.Abs(a[o] - b[o]) + Math.Abs(a[o + 1] - b[o + 1]) + Math.Abs(a[o + 2] - b[o + 2]);
                cnt += 3;
            }
        }
        return cnt > 0 ? (double)sum / cnt : 0;
    }

    private void Finish_Click(object sender, RoutedEventArgs e) => FinishAndClose(save: true);
    private void Cancel_Click(object sender, RoutedEventArgs e) => FinishAndClose(save: false);

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            FinishAndClose(save: false);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            FinishAndClose(save: true);
            e.Handled = true;
        }
    }

    private void FinishAndClose(bool save)
    {
        if (_finished) return;
        _finished = true;
        _stopRequested = true;
        _autoScrollActive = false;
        _autoScrollTimer.Stop();

        try { _captureThread?.Join(TimeSpan.FromSeconds(2)); } catch { }
        _captureThread = null;

        if (save)
        {
            lock (_stitchLock)
            {
                if (_stitcher.TotalHeight > 0)
                {
                    var final = _stitcher.BuildFinalBgra(cropToScrollingColumns: _cropScrollOnly);
                    FinalBgraPixels = final.BgraPixels;
                    FinalWidth = final.Width;
                    FinalHeight = final.Height;
                    FinalStride = final.Stride;
                    CompletedSuccessfully = true;
                }
            }
        }

        Close();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _finished = true;
        _stopRequested = true;
        _autoScrollActive = false;
        _autoScrollTimer.Stop();
        try { _captureThread?.Join(TimeSpan.FromSeconds(1)); } catch { }
        _captureThread = null;
        try { _borderOverlay.Close(); } catch { }
    }

    internal static Window CreateClickThroughFrameWindow(Rectangle screenRectPx, double scaleX, double scaleY, MediaColor accentColor)
    {
        const double pad = 3.0;
        var win = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize,
            IsHitTestVisible = false,
            Left = screenRectPx.Left / scaleX - pad,
            Top = screenRectPx.Top / scaleY - pad,
            Width = screenRectPx.Width / scaleX + pad * 2,
            Height = screenRectPx.Height / scaleY + pad * 2,
            Content = new Border
            {
                BorderBrush = new SolidColorBrush(accentColor),
                BorderThickness = new Thickness(pad),
                Background = Brushes.Transparent,
                IsHitTestVisible = false
            }
        };

        win.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd == IntPtr.Zero) return;
            long style = Win32WindowStyles.GetWindowLongPtr(hwnd, Win32WindowStyles.GWL_EXSTYLE).ToInt64();
            style |= Win32WindowStyles.WS_EX_TOOLWINDOW | Win32WindowStyles.WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_LAYERED;
            Win32WindowStyles.SetWindowLongPtr(hwnd, Win32WindowStyles.GWL_EXSTYLE, new IntPtr(style));
            Win32ScreenCapture.TrySetExcludeFromCapture(hwnd, exclude: true);
        };

        return win;
    }
}
