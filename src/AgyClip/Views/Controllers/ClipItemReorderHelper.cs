using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using AgyClip.ViewModels;
using Cursors = System.Windows.Input.Cursors;
using MediaPoint = System.Windows.Point;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using WpfScrollBar = System.Windows.Controls.Primitives.ScrollBar;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Non-activating, live in-place drag-to-reorder controller for ClipItem lists across
/// Standard Panel (vertical ListBox), Horizontal Strip (horizontal ItemsControl), and Vertical Strip.
/// Uses mouse capture + midpoint axis comparison (mathematically oscillation-free) instead of OLE DragDrop
/// so WS_EX_NOACTIVATE floating tool windows never lose focus or show forbidden cursors.
/// </summary>
public sealed class ClipItemReorderHelper
{
    private const double DragStartThresholdDip = 6.0;
    private const double AutoScrollEdgeMarginDip = 22.0;
    private const double AutoScrollStepDip = 10.0;

    public static bool IsReordering { get; private set; }

    private readonly ItemsControl _itemsControl;
    private readonly bool _isHorizontal;
    private readonly Action<IReadOnlyList<long>> _onReordered;

    private ClipItemViewModel? _pressedItem;
    private MediaPoint _pressPoint;
    private bool _isDragging;
    private bool _orderChanged;
    private FrameworkElement? _dimmedContainer;

    public ClipItemReorderHelper(ItemsControl itemsControl, bool isHorizontal, Action<IReadOnlyList<long>> onReordered)
    {
        _itemsControl = itemsControl;
        _isHorizontal = isHorizontal;
        _onReordered = onReordered;

        _itemsControl.PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
        _itemsControl.PreviewMouseMove += OnPreviewMouseMove;
        _itemsControl.PreviewMouseLeftButtonUp += OnPreviewMouseLeftButtonUp;
        _itemsControl.LostMouseCapture += (_, _) =>
        {
            if (_isDragging)
                FinishDrag(commit: true);
        };
    }

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;

        var origin = e.OriginalSource as DependencyObject;
        if (WindowDragController.IsAncestorOfType<WpfButtonBase>(origin) ||
            WindowDragController.IsAncestorOfType<WpfScrollBar>(origin) ||
            WindowDragController.IsAncestorOfType<Thumb>(origin))
        {
            return;
        }

        var vm = FindClipItemViewModel(origin);
        if (vm is null)
            return;

        if (_itemsControl.ItemsSource is not ObservableCollection<ClipItemViewModel> items || items.Count < 2)
            return;

        _pressedItem = vm;
        _pressPoint = e.GetPosition(_itemsControl);
        _isDragging = false;
        _orderChanged = false;
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_pressedItem is null)
            return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            FinishDrag(commit: true);
            return;
        }

        if (_itemsControl.ItemsSource is not ObservableCollection<ClipItemViewModel> items)
        {
            FinishDrag(commit: false);
            return;
        }

        var pos = e.GetPosition(_itemsControl);
        if (!_isDragging)
        {
            if (Math.Abs(pos.X - _pressPoint.X) < DragStartThresholdDip &&
                Math.Abs(pos.Y - _pressPoint.Y) < DragStartThresholdDip)
            {
                return;
            }

            _isDragging = true;
            IsReordering = true;
            _itemsControl.CaptureMouse();
            _itemsControl.Cursor = Cursors.SizeAll;
            ApplyDragVisual(_pressedItem);
        }

        AutoScrollIfNearEdge();

        int currentIndex = items.IndexOf(_pressedItem);
        if (currentIndex < 0)
        {
            FinishDrag(commit: false);
            return;
        }

        double pointerCoord = _isHorizontal ? pos.X : pos.Y;

        // Swap forward while pointer crosses next item's midpoint
        while (currentIndex + 1 < items.Count)
        {
            if (!TryGetContainerMidpoint(currentIndex + 1, out double nextMid) || pointerCoord <= nextMid)
                break;

            ClearDragVisual();
            items.Move(currentIndex, currentIndex + 1);
            currentIndex++;
            _orderChanged = true;
            _itemsControl.UpdateLayout();
            ApplyDragVisual(_pressedItem);
        }

        // Swap backward while pointer crosses previous item's midpoint
        while (currentIndex - 1 >= 0)
        {
            if (!TryGetContainerMidpoint(currentIndex - 1, out double prevMid) || pointerCoord >= prevMid)
                break;

            ClearDragVisual();
            items.Move(currentIndex, currentIndex - 1);
            currentIndex--;
            _orderChanged = true;
            _itemsControl.UpdateLayout();
            ApplyDragVisual(_pressedItem);
        }

        e.Handled = true;
    }

    private void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDragging)
        {
            FinishDrag(commit: true);
            e.Handled = true;
            return;
        }

        _pressedItem = null;
    }

    private void FinishDrag(bool commit)
    {
        ClearDragVisual();
        _itemsControl.Cursor = null;
        if (_itemsControl.IsMouseCaptured)
            _itemsControl.ReleaseMouseCapture();

        bool shouldCommit = commit && _orderChanged;
        List<long>? orderedIds = null;
        if (shouldCommit && _itemsControl.ItemsSource is ObservableCollection<ClipItemViewModel> items)
            orderedIds = items.Select(x => x.Id).ToList();

        _pressedItem = null;
        _isDragging = false;
        _orderChanged = false;
        IsReordering = false;

        if (orderedIds is { Count: >= 2 })
            _onReordered(orderedIds);
    }

    private bool TryGetContainerMidpoint(int index, out double midpoint)
    {
        midpoint = 0;
        if (_itemsControl.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement fe)
            return false;

        if (fe.ActualWidth <= 0 || fe.ActualHeight <= 0)
            return false;

        try
        {
            var topLeft = fe.TranslatePoint(new MediaPoint(0, 0), _itemsControl);
            midpoint = _isHorizontal
                ? topLeft.X + fe.ActualWidth * 0.5
                : topLeft.Y + fe.ActualHeight * 0.5;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ApplyDragVisual(ClipItemViewModel item)
    {
        ClearDragVisual();
        if (_itemsControl.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement fe)
        {
            fe.Opacity = 0.55;
            _dimmedContainer = fe;
        }
    }

    private void ClearDragVisual()
    {
        if (_dimmedContainer is not null)
        {
            _dimmedContainer.Opacity = 1.0;
            _dimmedContainer = null;
        }
    }

    private void AutoScrollIfNearEdge()
    {
        var sv = FindScrollViewer(_itemsControl);
        if (sv is null) return;

        var p = Mouse.GetPosition(sv);
        if (_isHorizontal)
        {
            if (p.X < AutoScrollEdgeMarginDip && sv.HorizontalOffset > 0)
                sv.ScrollToHorizontalOffset(Math.Max(0, sv.HorizontalOffset - AutoScrollStepDip));
            else if (p.X > sv.ActualWidth - AutoScrollEdgeMarginDip && sv.HorizontalOffset < sv.ScrollableWidth)
                sv.ScrollToHorizontalOffset(Math.Min(sv.ScrollableWidth, sv.HorizontalOffset + AutoScrollStepDip));
        }
        else
        {
            if (p.Y < AutoScrollEdgeMarginDip && sv.VerticalOffset > 0)
                sv.ScrollToVerticalOffset(Math.Max(0, sv.VerticalOffset - AutoScrollStepDip));
            else if (p.Y > sv.ActualHeight - AutoScrollEdgeMarginDip && sv.VerticalOffset < sv.ScrollableHeight)
                sv.ScrollToVerticalOffset(Math.Min(sv.ScrollableHeight, sv.VerticalOffset + AutoScrollStepDip));
        }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject control)
    {
        // Check ancestor first (HorizontalStripView / VerticalStripView wrap ItemsControl in a ScrollViewer)
        DependencyObject? cur = VisualTreeHelper.GetParent(control);
        while (cur is not null)
        {
            if (cur is ScrollViewer sv) return sv;
            cur = VisualTreeHelper.GetParent(cur);
        }

        // Otherwise check descendant (StandardPanelView ListBox contains an internal ScrollViewer)
        return FindDescendant<ScrollViewer>(control);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T matched) return matched;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static ClipItemViewModel? FindClipItemViewModel(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is FrameworkElement { DataContext: ClipItemViewModel vm })
                return vm;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
