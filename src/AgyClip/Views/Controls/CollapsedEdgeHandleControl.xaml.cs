using System.Windows;
using AgyClip.Models;
using UserControl = System.Windows.Controls.UserControl;

namespace AgyClip.Views.Controls;

public partial class CollapsedEdgeHandleControl : UserControl
{
    public CollapsedEdgeHandleControl()
    {
        InitializeComponent();
    }

    public void SetState(bool isCollapsed, DockEdge edge)
    {
        LeftCollapsedHandle.Visibility = isCollapsed && edge == DockEdge.Right ? Visibility.Visible : Visibility.Collapsed;
        RightCollapsedHandle.Visibility = isCollapsed && edge == DockEdge.Left ? Visibility.Visible : Visibility.Collapsed;
        TopCollapsedHandle.Visibility = isCollapsed && edge == DockEdge.Top ? Visibility.Visible : Visibility.Collapsed;
    }
}
