using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using AgyClip.Native;

namespace AgyClip.Views;

/// <summary>
/// PowerToys Always-On-Top style 2px orange border overlay: 100% click-through (WS_EX_TRANSPARENT)
/// and aligned pixel-accurately to the pinned window's DWM extended frame bounds.
/// </summary>
public partial class PinnedWindowBorderOverlay : Window
{
    private const double BorderPaddingPx = 2.0;

    public PinnedWindowBorderOverlay()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            Win32TopmostWindow.ApplyClickThroughBorderStyles(hwnd);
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

        if (!IsVisible)
            Show();

        var source = PresentationSource.FromVisual(this);
        double scaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double scaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
        if (scaleX <= 0) scaleX = 1.0;
        if (scaleY <= 0) scaleY = 1.0;

        Left = (rect.Left - BorderPaddingPx) / scaleX;
        Top = (rect.Top - BorderPaddingPx) / scaleY;
        Width = (rect.Width + BorderPaddingPx * 2) / scaleX;
        Height = (rect.Height + BorderPaddingPx * 2) / scaleY;
    }
}
