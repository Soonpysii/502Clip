using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;

namespace AgyClip.Views;

/// <summary>
/// Brief bottom-right Host indicator toast shown locally when a LAN peer starts controlling this PC.
/// Kernel-verifies WDA_EXCLUDEFROMCAPTURE before becoming visible (stays hidden if DWM cannot guarantee
/// exclusion so it NEVER leaks into the remote viewer stream), and auto-hides after a few seconds.
/// </summary>
public partial class RemoteDesktopHostBannerWindow : Window
{
    private const int InitialAutoHideMs = 3500;
    private const int ElevatedAutoHideMs = 5000;
    private const int MouseLeaveHideMs = 1000;

    private readonly Action _onDisconnect;
    private readonly Action _onRestartElevated;
    private readonly DispatcherTimer _autoHideTimer;
    private bool _captureExcluded;
    private bool _lastElevatedWarningShown;

    public static bool ShouldDisplayBanner(bool isCaptureExcluded) => isCaptureExcluded;

    public RemoteDesktopHostBannerWindow(
        RemoteHostSessionInfo info,
        Action onDisconnect,
        Action onRestartElevated)
    {
        InitializeComponent();
        _onDisconnect = onDisconnect;
        _onRestartElevated = onRestartElevated;

        _autoHideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(InitialAutoHideMs)
        };
        _autoHideTimer.Tick += (_, _) =>
        {
            _autoHideTimer.Stop();
            Opacity = 0;
            Hide();
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32WindowStyles.ApplyFloatingToolWindowStyles(hwnd, noActivate: true);
            _captureExcluded = Win32ScreenCapture.TrySetExcludeFromCapture(hwnd, true);
            if (!ShouldDisplayBanner(_captureExcluded))
            {
                Opacity = 0;
                Dispatcher.BeginInvoke(Hide);
            }
        };
        Loaded += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            _captureExcluded = Win32ScreenCapture.TrySetExcludeFromCapture(hwnd, true);
            if (!ShouldDisplayBanner(_captureExcluded))
            {
                Opacity = 0;
                Hide();
                return;
            }

            RepositionBottomRight();
            Win32ScreenCapture.FlushDwmFrame();
            Opacity = 1.0;
            RestartAutoHide(InitialAutoHideMs);
        };
        SizeChanged += (_, _) => RepositionBottomRight();
        MouseEnter += (_, _) => _autoHideTimer.Stop();
        MouseLeave += (_, _) =>
        {
            if (IsVisible && ShouldDisplayBanner(_captureExcluded))
                RestartAutoHide(MouseLeaveHideMs);
        };
        Closed += (_, _) => _autoHideTimer.Stop();

        UpdateSessionInfo(info);
    }

    public void UpdateSessionInfo(RemoteHostSessionInfo info)
    {
        StatusText.Text = info.Permission == RemoteAccessPermission.Control
            ? AppLocalization.F("Str_Remote_HostControllingFmt", info.ViewerName)
            : AppLocalization.F("Str_Remote_HostViewingFmt", info.ViewerName);

        bool showElev = info.IsForegroundElevated && !info.IsHostProcessElevated;
        ElevatedHintText.Visibility = showElev ? Visibility.Visible : Visibility.Collapsed;
        RestartAdminBtn.Visibility = showElev ? Visibility.Visible : Visibility.Collapsed;

        if (showElev && !_lastElevatedWarningShown)
        {
            _lastElevatedWarningShown = true;
            if (_captureExcluded)
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                _captureExcluded = Win32ScreenCapture.TrySetExcludeFromCapture(hwnd, true);
                if (ShouldDisplayBanner(_captureExcluded))
                {
                    RepositionBottomRight();
                    Win32ScreenCapture.FlushDwmFrame();
                    Show();
                    Opacity = 1.0;
                    RestartAutoHide(ElevatedAutoHideMs);
                }
            }
        }
        else if (!showElev)
        {
            _lastElevatedWarningShown = false;
        }
    }

    private void RestartAutoHide(int delayMs)
    {
        _autoHideTimer.Stop();
        _autoHideTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _autoHideTimer.Start();
    }

    private void RepositionBottomRight()
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - ActualWidth - 16;
        Top = wa.Bottom - ActualHeight - 16;
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e) => _onDisconnect();
    private void RestartAdmin_Click(object sender, RoutedEventArgs e) => _onRestartElevated();
}
