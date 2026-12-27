using System.Windows;
using System.Windows.Interop;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;

namespace AgyClip.Views;

/// <summary>
/// Non-intrusive top-center Host indicator pill shown whenever a LAN peer is viewing or controlling this PC.
/// Excluded from screen capture via WDA_EXCLUDEFROMCAPTURE so it never obstructs the remote viewer's canvas.
/// </summary>
public partial class RemoteDesktopHostBannerWindow : Window
{
    private readonly Action _onDisconnect;
    private readonly Action _onRevokeAndDisconnect;
    private readonly Action _onRestartElevated;

    public RemoteDesktopHostBannerWindow(
        RemoteHostSessionInfo info,
        Action onDisconnect,
        Action onRevokeAndDisconnect,
        Action onRestartElevated)
    {
        InitializeComponent();
        _onDisconnect = onDisconnect;
        _onRevokeAndDisconnect = onRevokeAndDisconnect;
        _onRestartElevated = onRestartElevated;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32WindowStyles.ApplyFloatingToolWindowStyles(hwnd, noActivate: true);
            Win32ScreenCapture.TrySetExcludeFromCapture(hwnd, true);
        };
        Loaded += (_, _) => RepositionTopCenter();
        SizeChanged += (_, _) => RepositionTopCenter();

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
    }

    private void RepositionTopCenter()
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Left + (wa.Width - ActualWidth) / 2.0;
        Top = wa.Top + 6;
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e) => _onDisconnect();
    private void RevokeDisconnect_Click(object sender, RoutedEventArgs e) => _onRevokeAndDisconnect();
    private void RestartAdmin_Click(object sender, RoutedEventArgs e) => _onRestartElevated();
}
