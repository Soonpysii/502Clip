using System.Windows;
using System.Windows.Interop;
using AgyClip.Native;

namespace AgyClip.Views;

/// <summary>
/// PowerToys Always-On-Top style 2px orange border overlay: 100% click-through (WS_EX_TRANSPARENT),
/// synced frame-for-frame in physical pixels via single atomic Win32 SetWindowPos calls.
/// </summary>
public partial class PinnedWindowBorderOverlay : Window
{
    private const int BorderPaddingPx = 2;

    private IntPtr _hwnd;
    private int _lastX = int.MinValue;
    private int _lastY = int.MinValue;
    private int _lastW = -1;
    private int _lastH = -1;

    public PinnedWindowBorderOverlay()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        if (_hwnd != IntPtr.Zero)
        {
            Win32TopmostWindow.ApplyClickThroughBorderStyles(_hwnd);
        }
    }

    public void SyncToTarget(nint targetHwnd, bool borderEnabled)
    {
        if (!borderEnabled || !Win32TopmostWindow.IsVisibleAndNotMinimized((IntPtr)targetHwnd))
        {
            if (IsVisible) Hide();
            return;
        }

        if (!Win32TopmostWindow.TryGetVisualBoundsPx((IntPtr)targetHwnd, out var rect))
        {
            if (IsVisible) Hide();
            return;
        }

        int targetX = rect.Left - BorderPaddingPx;
        int targetY = rect.Top - BorderPaddingPx;
        int targetW = rect.Width + BorderPaddingPx * 2;
        int targetH = rect.Height + BorderPaddingPx * 2;

        if (!IsVisible)
        {
            Show();
            if (_hwnd == IntPtr.Zero)
                _hwnd = new WindowInteropHelper(this).Handle;

            // Force full position + size sync after becoming visible
            _lastX = int.MinValue;
            _lastW = -1;
        }

        if (_hwnd == IntPtr.Zero)
            _hwnd = new WindowInteropHelper(this).Handle;

        if (targetX == _lastX && targetY == _lastY && targetW == _lastW && targetH == _lastH)
            return;

        bool sizeChanged = targetW != _lastW || targetH != _lastH;
        _lastX = targetX;
        _lastY = targetY;
        _lastW = targetW;
        _lastH = targetH;

        Win32TopmostWindow.MoveOverlayWindowPx(_hwnd, targetX, targetY, targetW, targetH, sizeChanged);
    }
}
