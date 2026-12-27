using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.ViewModels;
using AgyClip.Views.Controllers;
using UserControl = System.Windows.Controls.UserControl;

namespace AgyClip.Views.Controls;

public partial class VerticalStripView : UserControl
{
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
    public event EventHandler<double>? ResizeHeightDelta;
    public event EventHandler? ResizeCompleted;

    private readonly ClipItemReorderHelper _reorderHelper;
    private Window? _hostWindow;
    private bool _generatorHooked;
    private INotifyCollectionChanged? _subscribedItems;
    private int _ensureScheduled;
    private int _postRenderRetryCount;

    public VerticalStripView()
    {
        InitializeComponent();
        _reorderHelper = new ClipItemReorderHelper(ClipItemsControl, isHorizontal: false, ids => ItemsReordered?.Invoke(this, ids));
        Loaded += OnLoaded;
        IsVisibleChanged += OnIsVisibleChanged;
        SizeChanged += (_, _) => { if (IsVisible) ScheduleEnsureItemsRendered(); };
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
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
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        SyncItemsSourceBinding();
        if (e.NewValue is true)
        {
            _postRenderRetryCount = 0;
            ChipsScrollViewer.ScrollToTop();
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
            ClipItemsControl.ItemsSource = null;
        }
    }

    private void OnItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _postRenderRetryCount = 0;
        if (e.Action == NotifyCollectionChangedAction.Reset)
            ChipsScrollViewer.ScrollToTop();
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

        if (ChipsScrollViewer.VerticalOffset > ChipsScrollViewer.ScrollableHeight)
            ChipsScrollViewer.ScrollToVerticalOffset(Math.Max(0, ChipsScrollViewer.ScrollableHeight));

        if (vm.Items.Count > 0)
        {
            if (ChipsScrollViewer.ViewportHeight <= 0 || ActualHeight <= 0)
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
    private void SwitchToHorizontal_Click(object sender, RoutedEventArgs e) => SwitchModeRequested?.Invoke(this, WindowDisplayMode.CompactHorizontal);
    private void SwitchToStandard_Click(object sender, RoutedEventArgs e) => SwitchModeRequested?.Invoke(this, WindowDisplayMode.Standard);
    private void Hide_Click(object sender, RoutedEventArgs e) => HideClicked?.Invoke(this, EventArgs.Empty);
    private void Resize_DragDelta(object sender, DragDeltaEventArgs e) => ResizeHeightDelta?.Invoke(this, e.VerticalChange);
    private void Resize_DragCompleted(object sender, DragCompletedEventArgs e) => ResizeCompleted?.Invoke(this, EventArgs.Empty);

    private void ScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (ChipsScrollViewer.ScrollableHeight <= 1) return;
        ChipsScrollViewer.ScrollToVerticalOffset(ChipsScrollViewer.VerticalOffset - e.Delta * 0.65);
        e.Handled = true;
    }

    private void ScrollUp_Click(object sender, RoutedEventArgs e)
    {
        double step = Math.Max(74, ChipsScrollViewer.ViewportHeight * 0.72);
        ChipsScrollViewer.ScrollToVerticalOffset(Math.Max(0, ChipsScrollViewer.VerticalOffset - step));
    }

    private void ScrollDown_Click(object sender, RoutedEventArgs e)
    {
        double step = Math.Max(74, ChipsScrollViewer.ViewportHeight * 0.72);
        ChipsScrollViewer.ScrollToVerticalOffset(Math.Min(ChipsScrollViewer.ScrollableHeight, ChipsScrollViewer.VerticalOffset + step));
    }

    private void ChipsScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateScrollChrome();

    private void UpdateScrollChrome()
    {
        double scrollable = ChipsScrollViewer.ScrollableHeight;
        bool hasOverflow = scrollable > 1.5;

        ScrollUpButton.Visibility = hasOverflow && ChipsScrollViewer.VerticalOffset > 1.5
            ? Visibility.Visible : Visibility.Collapsed;
        ScrollDownButton.Visibility = hasOverflow && (scrollable - ChipsScrollViewer.VerticalOffset) > 1.5
            ? Visibility.Visible : Visibility.Collapsed;
        ScrollProgressTrack.Visibility = hasOverflow ? Visibility.Visible : Visibility.Collapsed;

        if (!hasOverflow) return;

        double trackH = ScrollProgressTrack.ActualHeight;
        if (trackH <= 2) trackH = Math.Max(20, ChipsScrollViewer.ViewportHeight);

        double ratio = ChipsScrollViewer.ExtentHeight > 0
            ? Math.Max(0.16, Math.Min(1.0, ChipsScrollViewer.ViewportHeight / ChipsScrollViewer.ExtentHeight))
            : 1.0;
        double thumbH = Math.Max(18, trackH * ratio);
        double progress = scrollable > 0 ? Math.Max(0, Math.Min(1, ChipsScrollViewer.VerticalOffset / scrollable)) : 0;
        double top = (trackH - thumbH) * progress;

        ScrollProgressThumb.Height = thumbH;
        ScrollProgressThumb.Margin = new Thickness(0, Math.Max(0, top), 0, 0);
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
