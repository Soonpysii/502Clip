using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.ViewModels;
using AgyClip.Views.Controllers;
using UserControl = System.Windows.Controls.UserControl;

namespace AgyClip.Views.Controls;

public partial class HorizontalStripView : UserControl
{
    private const int WmMouseHWheel = 0x020E;

    public event EventHandler<MouseButtonEventArgs>? DragSurfaceMouseDown;
    public event EventHandler<UIElement>? GripPetContextMenuRequested;
    public event EventHandler<UIElement>? AppSelectorClicked;
    public event EventHandler<UIElement>? AppSelectorRightClicked;
    public event EventHandler? CaptureClipboardClicked;
    public event EventHandler? ScreenshotClicked;
    public event EventHandler? TranslateClicked;
    public event EventHandler? PinnedWindowsBadgeClicked;
    public event EventHandler<WindowDisplayMode>? SwitchModeRequested;
    public event EventHandler? HideClicked;
    public event EventHandler<ClipItemViewModel>? ItemClicked;
    public event EventHandler<(FrameworkElement Target, ClipItemViewModel Item)>? ItemContextMenuRequested;
    public event EventHandler<IReadOnlyList<long>>? ItemsReordered;
    public event EventHandler<double>? ResizeWidthDelta;
    public event EventHandler? ResizeCompleted;

    private readonly ClipItemReorderHelper _reorderHelper;
    private HwndSource? _hwndSource;
    private Window? _hostWindow;
    private bool _generatorHooked;
    private INotifyCollectionChanged? _subscribedItems;
    private int _ensureScheduled;
    private int _postRenderRetryCount;

    public HorizontalStripView()
    {
        InitializeComponent();
        _reorderHelper = new ClipItemReorderHelper(ClipItemsControl, isHorizontal: true, ids => ItemsReordered?.Invoke(this, ids));
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
        SizeChanged += (_, _) => { if (IsVisible) ScheduleEnsureItemsRendered(); };
        DataContextChanged += OnDataContextChanged;
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        SyncItemsSourceBinding();
        if (e.NewValue is true)
        {
            _postRenderRetryCount = 0;
            ChipsScrollViewer.ScrollToLeftEnd();
            ScheduleEnsureItemsRendered();
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        AttachItemsSubscription();
        SyncItemsSourceBinding();
        ScheduleEnsureItemsRendered();
    }

    private void AttachItemsSubscription()
    {
        DetachItemsSubscription();
        if (DataContext is MainViewModel vm)
        {
            _subscribedItems = vm.Items;
            _subscribedItems.CollectionChanged += OnItemsCollectionChanged;
        }
    }

    private void DetachItemsSubscription()
    {
        if (_subscribedItems is not null)
        {
            _subscribedItems.CollectionChanged -= OnItemsCollectionChanged;
            _subscribedItems = null;
        }
    }

    private void SyncItemsSourceBinding()
    {
        if (IsVisible && DataContext is MainViewModel vm)
        {
            if (!ReferenceEquals(ClipItemsControl.ItemsSource, vm.Items))
                ClipItemsControl.ItemsSource = vm.Items;
        }
        else if (ClipItemsControl.ItemsSource is not null)
        {
            // Detach while collapsed so hidden views never accumulate stale WPF ItemContainerGenerator state
            ClipItemsControl.ItemsSource = null;
        }
    }

    private void OnItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _postRenderRetryCount = 0;
        if (e.Action == NotifyCollectionChangedAction.Reset)
            ChipsScrollViewer.ScrollToLeftEnd();
        if (IsVisible)
            ScheduleEnsureItemsRendered();
    }

    private void OnHostWindowContentRendered(object? sender, EventArgs e)
    {
        _postRenderRetryCount = 0;
        if (IsVisible)
            ScheduleEnsureItemsRendered();
    }

    private void OnItemContainerGeneratorStatusChanged(object? sender, EventArgs e)
    {
        if (ClipItemsControl.ItemContainerGenerator.Status == GeneratorStatus.ContainersGenerated && IsVisible)
        {
            ClipItemsControl.InvalidateVisual();
            UpdateScrollChrome();
        }
    }

    private void ScheduleEnsureItemsRendered(DispatcherPriority priority = DispatcherPriority.Loaded)
    {
        if (Interlocked.Exchange(ref _ensureScheduled, 1) != 0)
            return;
        Dispatcher.BeginInvoke(priority, new Action(() =>
        {
            Interlocked.Exchange(ref _ensureScheduled, 0);
            EnsureItemsRendered();
        }));
    }

    private void EnsureItemsRendered()
    {
        if (!IsVisible || DataContext is not MainViewModel vm)
            return;

        if (!ReferenceEquals(ClipItemsControl.ItemsSource, vm.Items))
        {
            ClipItemsControl.ItemsSource = vm.Items;
            ClipItemsControl.UpdateLayout();
        }

        if (ChipsScrollViewer.HorizontalOffset > ChipsScrollViewer.ScrollableWidth)
            ChipsScrollViewer.ScrollToHorizontalOffset(Math.Max(0, ChipsScrollViewer.ScrollableWidth));

        if (vm.Items.Count > 0)
        {
            if (ChipsScrollViewer.ViewportWidth <= 0 || ActualWidth <= 0)
            {
                if (_postRenderRetryCount < 3)
                {
                    _postRenderRetryCount++;
                    ScheduleEnsureItemsRendered(DispatcherPriority.ContextIdle);
                }
                return;
            }

            bool needsRebuild = ClipItemsControl.Items.Count != vm.Items.Count ||
                                ClipItemsControl.ActualWidth <= 0 ||
                                ClipItemsControl.ActualHeight <= 0;

            if (!needsRebuild)
            {
                var first = ClipItemsControl.ItemContainerGenerator.ContainerFromIndex(0) as FrameworkElement;
                needsRebuild = first is null ||
                               first.ActualWidth <= 0 ||
                               first.ActualHeight <= 0 ||
                               VisualTreeHelper.GetChildrenCount(first) == 0;
            }

            if (needsRebuild)
            {
                // Hard-reset ItemsSource (far stronger than Items.Refresh()) to guarantee fresh container & DataTemplate realization
                ClipItemsControl.ItemsSource = null;
                ClipItemsControl.ItemsSource = vm.Items;
                ClipItemsControl.ApplyTemplate();
                ClipItemsControl.InvalidateMeasure();
                ChipsScrollViewer.InvalidateMeasure();
                UpdateLayout();
                ClipItemsControl.InvalidateVisual();
                InvalidateVisual();

                var firstAfter = ClipItemsControl.ItemContainerGenerator.ContainerFromIndex(0) as FrameworkElement;
                bool stillUnrealized = firstAfter is null ||
                                       firstAfter.ActualWidth <= 0 ||
                                       firstAfter.ActualHeight <= 0 ||
                                       VisualTreeHelper.GetChildrenCount(firstAfter) == 0;
                if (stillUnrealized && _postRenderRetryCount < 3)
                {
                    _postRenderRetryCount++;
                    ScheduleEnsureItemsRendered(DispatcherPriority.ContextIdle);
                }
                else
                {
                    _postRenderRetryCount = 0;
                }
            }
            else
            {
                _postRenderRetryCount = 0;
            }
        }

        UpdateScrollChrome();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachItemsSubscription();
        SyncItemsSourceBinding();
        if (!_generatorHooked)
        {
            ClipItemsControl.ItemContainerGenerator.StatusChanged += OnItemContainerGeneratorStatusChanged;
            _generatorHooked = true;
        }
        var win = Window.GetWindow(this);
        if (!ReferenceEquals(_hostWindow, win))
        {
            if (_hostWindow is not null)
                _hostWindow.ContentRendered -= OnHostWindowContentRendered;
            _hostWindow = win;
            if (_hostWindow is not null)
                _hostWindow.ContentRendered += OnHostWindowContentRendered;
        }
        if (_hwndSource is null && PresentationSource.FromVisual(this) is HwndSource source)
        {
            _hwndSource = source;
            _hwndSource.AddHook(WndProcHook);
        }
        _postRenderRetryCount = 0;
        ScheduleEnsureItemsRendered();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachItemsSubscription();
        if (_generatorHooked)
        {
            ClipItemsControl.ItemContainerGenerator.StatusChanged -= OnItemContainerGeneratorStatusChanged;
            _generatorHooked = false;
        }
        if (_hostWindow is not null)
        {
            _hostWindow.ContentRendered -= OnHostWindowContentRendered;
            _hostWindow = null;
        }
        ClipItemsControl.ItemsSource = null;
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProcHook);
            _hwndSource = null;
        }
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmMouseHWheel && IsVisible && IsMouseOver && ChipsScrollViewer.ScrollableWidth > 1)
        {
            int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            if (delta != 0)
            {
                ChipsScrollViewer.ScrollToHorizontalOffset(ChipsScrollViewer.HorizontalOffset + delta * 0.65);
                handled = true;
            }
        }
        return IntPtr.Zero;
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
    private void AppSelector_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is UIElement el)
        {
            AppSelectorRightClicked?.Invoke(this, el);
            e.Handled = true;
        }
    }
    private void Capture_Click(object sender, RoutedEventArgs e) => CaptureClipboardClicked?.Invoke(this, EventArgs.Empty);
    private void Screenshot_Click(object sender, RoutedEventArgs e) => ScreenshotClicked?.Invoke(this, EventArgs.Empty);
    private void Translate_Click(object sender, RoutedEventArgs e) => TranslateClicked?.Invoke(this, EventArgs.Empty);
    private void PinnedWindowsBadge_Click(object sender, RoutedEventArgs e) => PinnedWindowsBadgeClicked?.Invoke(this, EventArgs.Empty);
    private void SwitchToVertical_Click(object sender, RoutedEventArgs e) => SwitchModeRequested?.Invoke(this, WindowDisplayMode.CompactVertical);
    private void SwitchToStandard_Click(object sender, RoutedEventArgs e) => SwitchModeRequested?.Invoke(this, WindowDisplayMode.Standard);
    private void Hide_Click(object sender, RoutedEventArgs e) => HideClicked?.Invoke(this, EventArgs.Empty);
    private void Resize_DragDelta(object sender, DragDeltaEventArgs e) => ResizeWidthDelta?.Invoke(this, e.HorizontalChange);
    private void Resize_DragCompleted(object sender, DragCompletedEventArgs e) => ResizeCompleted?.Invoke(this, EventArgs.Empty);

    private void ScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (ChipsScrollViewer.ScrollableWidth <= 1) return;
        ChipsScrollViewer.ScrollToHorizontalOffset(ChipsScrollViewer.HorizontalOffset - e.Delta * 0.72);
        e.Handled = true;
    }

    private void ScrollLeft_Click(object sender, RoutedEventArgs e)
    {
        double step = Math.Max(92, ChipsScrollViewer.ViewportWidth * 0.72);
        ChipsScrollViewer.ScrollToHorizontalOffset(Math.Max(0, ChipsScrollViewer.HorizontalOffset - step));
    }

    private void ScrollRight_Click(object sender, RoutedEventArgs e)
    {
        double step = Math.Max(92, ChipsScrollViewer.ViewportWidth * 0.72);
        ChipsScrollViewer.ScrollToHorizontalOffset(Math.Min(ChipsScrollViewer.ScrollableWidth, ChipsScrollViewer.HorizontalOffset + step));
    }

    private void ChipsScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateScrollChrome();

    private void UpdateScrollChrome()
    {
        double scrollable = ChipsScrollViewer.ScrollableWidth;
        bool hasOverflow = scrollable > 1.5;

        ScrollLeftButton.Visibility = hasOverflow && ChipsScrollViewer.HorizontalOffset > 1.5
            ? Visibility.Visible : Visibility.Collapsed;
        ScrollRightButton.Visibility = hasOverflow && (scrollable - ChipsScrollViewer.HorizontalOffset) > 1.5
            ? Visibility.Visible : Visibility.Collapsed;
        ScrollProgressTrack.Visibility = hasOverflow ? Visibility.Visible : Visibility.Collapsed;

        if (!hasOverflow) return;

        double trackW = ScrollProgressTrack.ActualWidth;
        if (trackW <= 2) trackW = Math.Max(20, ChipsScrollViewer.ViewportWidth);

        double ratio = ChipsScrollViewer.ExtentWidth > 0
            ? Math.Max(0.16, Math.Min(1.0, ChipsScrollViewer.ViewportWidth / ChipsScrollViewer.ExtentWidth))
            : 1.0;
        double thumbW = Math.Max(18, trackW * ratio);
        double progress = scrollable > 0 ? Math.Max(0, Math.Min(1, ChipsScrollViewer.HorizontalOffset / scrollable)) : 0;
        double left = (trackW - thumbW) * progress;

        ScrollProgressThumb.Width = thumbW;
        ScrollProgressThumb.Margin = new Thickness(Math.Max(0, left), 0, 0, 0);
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
}
