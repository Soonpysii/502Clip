using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using AgyClip.Infrastructure;
using AgyClip.Native;
using AgyClip.Services;
using Brushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;

namespace AgyClip.Views;

/// <summary>
/// Interactive rolling long-screenshot capture HUD paired with a click-through hollow orange border.
/// Features:
/// 1) Closed-loop step-capture-stitch auto-scroll (sends 1 gentle wheel notch, waits for frame settle,
///    stitches, then advances — NEVER spams blind wheel events or hijacks the mouse with repeated SetCursorPos);
/// 2) Global low-level emergency brake hooks (active ONLY while auto-scroll is running):
///    moving mouse &gt;28px, clicking any mouse button, or pressing Esc/Space stops auto-scroll in 0ms;
/// 3) Unified no-progress circuit breaker (stops cleanly after 5 consecutive non-appended steps regardless
///    of whether the page reached bottom or failed alignment).
/// </summary>
public partial class LongScreenshotCaptureWindow : Window
{
    public const int AutoScrollMaxNoProgressSteps = 5;
    private const int EmergencyMouseMoveThresholdPx = 28;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_LAYERED = 0x00080000;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint WM_MOUSEWHEEL = 0x020A;

    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const uint LLMHF_INJECTED = 0x00000001;
    private const uint VK_ESCAPE = 0x1B;
    private const uint VK_SPACE = 0x20;

    private delegate IntPtr LowLevelHookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, int dx, int dy, int dwData, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelHookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    private readonly Rectangle _screenRectPx;
    private readonly double _scaleX;
    private readonly double _scaleY;
    private readonly LongScreenshotStitcher _stitcher;
    private readonly object _stitchLock = new();
    private readonly Window _borderOverlay;

    private Thread? _captureThread;
    private volatile bool _stopRequested;
    private volatile bool _autoScrollActive;
    private volatile bool _cropScrollOnly;
    private volatile bool _autoUseCursorWheelFallback;
    private volatile bool _autoCursorPositionedOnce;
    private int _autoScrollWheelDelta = 120;
    private int _consecutiveMismatchTicks;
    private bool _finished;

    // Emergency brake global hooks (installed ONLY while _autoScrollActive is true)
    private IntPtr _kbHookHandle;
    private IntPtr _mouseHookHandle;
    private LowLevelHookProc? _kbHookProc;
    private LowLevelHookProc? _mouseHookProc;
    private POINT _autoScrollAnchorCursor;
    private long _autoScrollIgnoreMoveUntilTick;

    public bool CompletedSuccessfully { get; private set; }
    public byte[]? FinalBgraPixels { get; private set; }
    public int FinalWidth { get; private set; }
    public int FinalHeight { get; private set; }
    public int FinalStride { get; private set; }

    public static bool ShouldStopAutoScroll(int consecutiveNoProgressSteps) =>
        consecutiveNoProgressSteps >= AutoScrollMaxNoProgressSteps;

    public LongScreenshotCaptureWindow(Rectangle screenRectPx, double scaleX, double scaleY)
    {
        InitializeComponent();
        _screenRectPx = screenRectPx;
        _scaleX = scaleX > 0 ? scaleX : 1.0;
        _scaleY = scaleY > 0 ? scaleY : 1.0;

        _stitcher = new LongScreenshotStitcher(screenRectPx.Width);
        _borderOverlay = CreateClickThroughFrameWindow(screenRectPx, _scaleX, _scaleY, MediaColor.FromRgb(255, 107, 0));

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
            var preStepBuf = new byte[capturer.BufferLength];
            bool hasPrevRaw = false;
            int motionDeferCount = 0;
            int autoNoProgressSteps = 0;
            int autoPostMessageMisses = 0;

            while (!_stopRequested)
            {
                if (_autoScrollActive && _stitcher.FrameCount > 0)
                {
                    // Closed-loop step: snapshot current frame -> send 1 gentle wheel notch -> wait for settle -> stitch
                    if (!capturer.CaptureFrame(preStepBuf, drawCursor: false))
                    {
                        Thread.Sleep(50);
                        continue;
                    }

                    if (!_autoScrollActive || _stopRequested) continue;

                    int delta = Volatile.Read(ref _autoScrollWheelDelta);
                    SendOneAutoScrollNotch(delta);

                    // Wait for screen content to react and settle (up to ~340ms total)
                    bool sawMotion = false;
                    int stableStreak = 0;
                    Buffer.BlockCopy(preStepBuf, 0, prevRawBuf, 0, preStepBuf.Length);

                    for (int poll = 0; poll < 9 && _autoScrollActive && !_stopRequested; poll++)
                    {
                        Thread.Sleep(38);
                        if (!capturer.CaptureFrame(frameBuf, drawCursor: false))
                            break;

                        double vsPreStep = ComputeFastFrameDiff(preStepBuf, frameBuf, capturer.Width, capturer.Height, capturer.Stride);
                        double vsLastPoll = ComputeFastFrameDiff(prevRawBuf, frameBuf, capturer.Width, capturer.Height, capturer.Stride);
                        Buffer.BlockCopy(frameBuf, 0, prevRawBuf, 0, frameBuf.Length);

                        if (vsPreStep >= 0.75)
                            sawMotion = true;

                        if (sawMotion && vsLastPoll < 0.75)
                        {
                            stableStreak++;
                            if (stableStreak >= 2)
                                break;
                        }
                        else
                        {
                            stableStreak = 0;
                        }
                    }

                    if (!_autoScrollActive || _stopRequested)
                        continue;

                    // If PostMessage WM_MOUSEWHEEL got zero visual motion on first try, switch once to cursor wheel fallback
                    if (!sawMotion && !_autoUseCursorWheelFallback)
                    {
                        autoPostMessageMisses++;
                        if (autoPostMessageMisses >= 1)
                        {
                            _autoUseCursorWheelFallback = true;
                            continue;
                        }
                    }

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
                        autoNoProgressSteps = 0;
                        autoPostMessageMisses = 0;
                        Interlocked.Exchange(ref _consecutiveMismatchTicks, 0);

                        // Adaptive wheel step: if scroll delta was very small, keep 120; if healthy, maintain smooth pace
                        if (step.AppendedRows > capturer.Height * 0.55)
                            Volatile.Write(ref _autoScrollWheelDelta, 60);

                        DispatchAppendedUi(step, preview);
                        if (step.ReachedMaxHeight)
                        {
                            RequestStopAutoScroll(hintKey: "Str_LongShotMaxReached", isWarning: true);
                        }
                    }
                    else
                    {
                        autoNoProgressSteps++;
                        if (step.Status == LongStitchStatus.MismatchOrTooFast)
                        {
                            // Soften wheel delta to half-notch so large jumps in AutoShop/editors regain high overlap
                            Volatile.Write(ref _autoScrollWheelDelta, 60);
                        }

                        if (ShouldStopAutoScroll(autoNoProgressSteps))
                        {
                            autoNoProgressSteps = 0;
                            RequestStopAutoScroll(hintKey: "Str_LongShotAutoStopped", isWarning: false);
                        }
                    }

                    continue;
                }

                // Manual scroll mode: smooth motion-settled capture at ~55ms cadence
                autoNoProgressSteps = 0;
                autoPostMessageMisses = 0;

                if (capturer.CaptureFrame(frameBuf, drawCursor: false))
                {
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
                            Interlocked.Exchange(ref _consecutiveMismatchTicks, 0);
                            DispatchAppendedUi(step, preview);
                        }
                        else if (step.Status == LongStitchStatus.MismatchOrTooFast)
                        {
                            if (Interlocked.Increment(ref _consecutiveMismatchTicks) >= 3)
                            {
                                Dispatcher.BeginInvoke(() =>
                                {
                                    if (_finished || _autoScrollActive) return;
                                    HintText.Foreground = new SolidColorBrush(MediaColor.FromRgb(255, 145, 70));
                                    HintText.Text = AppLocalization.T("Str_LongShotTooFastHint");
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

    private void DispatchAppendedUi(LongStitchStepResult step, System.Windows.Media.Imaging.BitmapSource? preview)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_finished) return;
            if (preview is not null) LivePreviewImage.Source = preview;
            StatsText.Text = $"{_screenRectPx.Width} × {step.TotalHeight} px";
            if (step.ReachedMaxHeight)
            {
                HintText.Foreground = new SolidColorBrush(MediaColor.FromRgb(255, 165, 90));
                HintText.Text = AppLocalization.T("Str_LongShotMaxReached");
            }
            else if (_autoScrollActive)
            {
                HintText.Foreground = new SolidColorBrush(MediaColor.FromRgb(120, 195, 255));
                HintText.Text = AppLocalization.T("Str_LongShotAutoRunningHint");
            }
            else
            {
                HintText.Foreground = new SolidColorBrush(MediaColor.FromRgb(184, 184, 192));
                HintText.Text = AppLocalization.T("Str_LongShotHint");
            }
        });
    }

    private void SendOneAutoScrollNotch(int wheelDelta)
    {
        if (_finished || !_autoScrollActive) return;

        int cx = _screenRectPx.Left + _screenRectPx.Width / 2;
        int cy = _screenRectPx.Top + _screenRectPx.Height / 2;
        int signedDelta = -Math.Max(40, Math.Min(120, wheelDelta));

        if (!_autoUseCursorWheelFallback)
        {
            // Preferred zero-hijack path: post WM_MOUSEWHEEL directly to the target scroll HWND without touching cursor
            var targetHwnd = WindowFromPoint(new POINT { X = cx, Y = cy });
            if (targetHwnd != IntPtr.Zero)
            {
                IntPtr wParam = new((signedDelta & 0xFFFF) << 16);
                IntPtr lParam = new(((cy & 0xFFFF) << 16) | (cx & 0xFFFF));
                PostMessage(targetHwnd, WM_MOUSEWHEEL, wParam, lParam);
                return;
            }
            _autoUseCursorWheelFallback = true;
        }

        // Fallback for DirectUI/CEF apps ignoring background WM_MOUSEWHEEL:
        // Move cursor ONCE on first fallback step only (NEVER loop SetCursorPos); user moving >28px stops instantly.
        if (!_autoCursorPositionedOnce)
        {
            _autoCursorPositionedOnce = true;
            Volatile.Write(ref _autoScrollIgnoreMoveUntilTick, Environment.TickCount + 120);
            SetCursorPos(cx, cy);
            _autoScrollAnchorCursor = new POINT { X = cx, Y = cy };
            Thread.Sleep(25);
        }

        if (_autoScrollActive && !_finished)
            mouse_event(MOUSEEVENTF_WHEEL, 0, 0, signedDelta, UIntPtr.Zero);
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

    private void AutoScrollToggle_Click(object sender, RoutedEventArgs e)
    {
        if (AutoScrollToggle.IsChecked == true)
        {
            StartAutoScroll();
        }
        else
        {
            StopAutoScrollOnUiThread(hintKey: "Str_LongShotHint", isWarning: false);
        }
    }

    private void StartAutoScroll()
    {
        _autoUseCursorWheelFallback = false;
        _autoCursorPositionedOnce = false;
        Volatile.Write(ref _autoScrollWheelDelta, 120);

        if (GetCursorPos(out var pt))
            _autoScrollAnchorCursor = pt;
        Volatile.Write(ref _autoScrollIgnoreMoveUntilTick, Environment.TickCount + 160);

        InstallEmergencyBrakeHooks();
        _autoScrollActive = true;

        HintText.Foreground = new SolidColorBrush(MediaColor.FromRgb(120, 195, 255));
        HintText.Text = AppLocalization.T("Str_LongShotAutoRunningHint");
    }

    private void RequestStopAutoScroll(string hintKey, bool isWarning)
    {
        _autoScrollActive = false;
        Dispatcher.BeginInvoke(() => StopAutoScrollOnUiThread(hintKey, isWarning));
    }

    private void StopAutoScrollOnUiThread(string hintKey, bool isWarning)
    {
        _autoScrollActive = false;
        UninstallEmergencyBrakeHooks();
        if (_finished) return;

        AutoScrollToggle.IsChecked = false;
        HintText.Foreground = new SolidColorBrush(isWarning
            ? MediaColor.FromRgb(255, 165, 90)
            : MediaColor.FromRgb(184, 184, 192));
        HintText.Text = AppLocalization.T(hintKey);
    }

    private void InstallEmergencyBrakeHooks()
    {
        UninstallEmergencyBrakeHooks();

        var hMod = GetModuleHandle(null);
        _kbHookProc = KeyboardEmergencyHookCallback;
        _mouseHookProc = MouseEmergencyHookCallback;
        _kbHookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _kbHookProc, hMod, 0);
        _mouseHookHandle = SetWindowsHookEx(WH_MOUSE_LL, _mouseHookProc, hMod, 0);
    }

    private void UninstallEmergencyBrakeHooks()
    {
        if (_kbHookHandle != IntPtr.Zero)
        {
            try { UnhookWindowsHookEx(_kbHookHandle); } catch { }
            _kbHookHandle = IntPtr.Zero;
        }
        if (_mouseHookHandle != IntPtr.Zero)
        {
            try { UnhookWindowsHookEx(_mouseHookHandle); } catch { }
            _mouseHookHandle = IntPtr.Zero;
        }
        _kbHookProc = null;
        _mouseHookProc = null;
    }

    private IntPtr KeyboardEmergencyHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _autoScrollActive)
        {
            int msg = wParam.ToInt32();
            if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
            {
                var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                if (kb.vkCode == VK_ESCAPE || kb.vkCode == VK_SPACE)
                {
                    RequestStopAutoScroll(hintKey: "Str_LongShotHint", isWarning: false);
                }
            }
        }
        return CallNextHookEx(_kbHookHandle, nCode, wParam, lParam);
    }

    private IntPtr MouseEmergencyHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _autoScrollActive)
        {
            var ms = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            bool isInjected = (ms.flags & LLMHF_INJECTED) != 0;
            if (!isInjected)
            {
                int msg = wParam.ToInt32();
                if (msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN || msg == WM_MBUTTONDOWN)
                {
                    RequestStopAutoScroll(hintKey: "Str_LongShotHint", isWarning: false);
                }
                else if (msg == WM_MOUSEMOVE && Environment.TickCount >= Volatile.Read(ref _autoScrollIgnoreMoveUntilTick))
                {
                    int dx = ms.pt.X - _autoScrollAnchorCursor.X;
                    int dy = ms.pt.Y - _autoScrollAnchorCursor.Y;
                    if (dx * dx + dy * dy >= EmergencyMouseMoveThresholdPx * EmergencyMouseMoveThresholdPx)
                    {
                        RequestStopAutoScroll(hintKey: "Str_LongShotHint", isWarning: false);
                    }
                }
            }
        }
        return CallNextHookEx(_mouseHookHandle, nCode, wParam, lParam);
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
            if (_autoScrollActive)
                StopAutoScrollOnUiThread(hintKey: "Str_LongShotHint", isWarning: false);
            else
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
        UninstallEmergencyBrakeHooks();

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
        UninstallEmergencyBrakeHooks();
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
