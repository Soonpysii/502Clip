using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using AgyClip.Models;
using AgyClip.ViewModels;
using UserControl = System.Windows.Controls.UserControl;

namespace AgyClip.Views.Controls;

public partial class HorizontalStripView : UserControl
{
    public event EventHandler<MouseButtonEventArgs>? DragSurfaceMouseDown;
    public event EventHandler<UIElement>? GripPetContextMenuRequested;
    public event EventHandler<UIElement>? AppSelectorClicked;
    public event EventHandler? CaptureClipboardClicked;
    public event EventHandler? ScreenshotClicked;
    public event EventHandler? PinnedWindowsBadgeClicked;
    public event EventHandler<WindowDisplayMode>? SwitchModeRequested;
    public event EventHandler? HideClicked;
    public event EventHandler<ClipItemViewModel>? ItemClicked;
    public event EventHandler<(FrameworkElement Target, ClipItemViewModel Item)>? ItemContextMenuRequested;
    public event EventHandler<ScreenshotCacheItemViewModel>? ScreenshotCacheItemClicked;
    public event EventHandler<(FrameworkElement Target, ScreenshotCacheItemViewModel Item)>? ScreenshotCacheContextMenuRequested;
    public event EventHandler<double>? ResizeWidthDelta;
    public event EventHandler? ResizeCompleted;

    public HorizontalStripView()
    {
        InitializeComponent();
    }

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => DragSurfaceMouseDown?.Invoke(this, e);
    private void GripPet_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is UIElement el)
        {
            GripPetContextMenuRequested?.Invoke(this, el);
            e.Handled = true;
        }
    }
    private void AppSelector_Click(object sender, RoutedEventArgs e) => AppSelectorClicked?.Invoke(this, (UIElement)sender);
    private void Capture_Click(object sender, RoutedEventArgs e) => CaptureClipboardClicked?.Invoke(this, EventArgs.Empty);
    private void Screenshot_Click(object sender, RoutedEventArgs e) => ScreenshotClicked?.Invoke(this, EventArgs.Empty);
    private void PinnedWindowsBadge_Click(object sender, RoutedEventArgs e) => PinnedWindowsBadgeClicked?.Invoke(this, EventArgs.Empty);
    private void SwitchToVertical_Click(object sender, RoutedEventArgs e) => SwitchModeRequested?.Invoke(this, WindowDisplayMode.CompactVertical);
    private void SwitchToStandard_Click(object sender, RoutedEventArgs e) => SwitchModeRequested?.Invoke(this, WindowDisplayMode.Standard);
    private void Hide_Click(object sender, RoutedEventArgs e) => HideClicked?.Invoke(this, EventArgs.Empty);
    private void Resize_DragDelta(object sender, DragDeltaEventArgs e) => ResizeWidthDelta?.Invoke(this, e.HorizontalChange);
    private void Resize_DragCompleted(object sender, DragCompletedEventArgs e) => ResizeCompleted?.Invoke(this, EventArgs.Empty);

    private void ScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer sv)
        {
            sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta * 0.6);
            e.Handled = true;
        }
    }

    private void Chip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipItemViewModel vm })
            ItemClicked?.Invoke(this, vm);
    }

    private void Chip_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipItemViewModel vm } fe)
        {
            ItemContextMenuRequested?.Invoke(this, (fe, vm));
            e.Handled = true;
        }
    }

    private void ShotChip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ScreenshotCacheItemViewModel vm })
            ScreenshotCacheItemClicked?.Invoke(this, vm);
    }

    private void ShotChip_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ScreenshotCacheItemViewModel vm } fe)
        {
            ScreenshotCacheContextMenuRequested?.Invoke(this, (fe, vm));
            e.Handled = true;
        }
    }
}
