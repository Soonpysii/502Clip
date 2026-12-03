using System.Windows;
using System.Windows.Interop;
using AgyClip.Native;

namespace AgyClip.Views;

/// <summary>
/// PowerToys Always-On-Top style 2px orange border overlay: 100% click-through (WS_EX_TRANSPARENT),
/// pooled across pin/unpin cycles (zero HWND creation/destruction thrash), and synced frame-for-frame
/// in physical pixels via single atomic Win32 SetWindowPos calls.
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

    /// <summary>
    /// Hides and resets cached bounds so this overlay can be safely reused on subsequent pin operations
    /// without destroying/recreating WPF AllowsTransparency HWNDs.
    /// </summary>
    public void DetachAndHide()
    {
        _lastX = int.MinValue;
        _lastY = int.MinValue;
        _lastW = -1;
        _lastH = -1;
        if (IsVisible)
            Hide();
    }

    /// <summary>
    /// Re-entrancy-safe pure Win32 fast path called directly from scoped EVENT_OBJECT_LOCATIONCHANGE.
    /// Never calls WPF Show()/Hide()/Close(); only issues atomic SetWindowPos when already visible.
    /// </summary>
    public void FastMoveIfVisible(nint targetHwnd)
    {
        if (_hwnd == IntPtr.Zero || !IsVisible)
            return;

        if (!Win32TopmostWindow.TryGetVisualBoundsPx((IntPtr)targetHwnd, out var rect))
            return;

        ApplyBoundsPx(rect);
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

        if (!IsVisible)
        {
            Show();
            if (_hwnd == IntPtr.Zero)
                _hwnd = new WindowInteropHelper(this).Handle;

            _lastX = int.MinValue;
            _lastW = -1;
        }

        if (_hwnd == IntPtr.Zero)
            _hwnd = new WindowInteropHelper(this).Handle;

        ApplyBoundsPx(rect);
    }

    private void ApplyBoundsPx(Win32TopmostWindow.RECT rect)
    {
        int targetX = rect.Left - BorderPaddingPx;
        int targetY = rect.Top - BorderPaddingPx;
        int targetW = rect.Width + BorderPaddingPx * 2;
        int targetH = rect.Height + BorderPaddingPx * 2;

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
