using System.Windows;
using System.Windows.Input;
using AgyClip.Models;
using UserControl = System.Windows.Controls.UserControl;

namespace AgyClip.Views.Controls;

public partial class CollapsedEdgeHandleControl : UserControl
{
    public event EventHandler<UIElement>? GripPetContextMenuRequested;

    public CollapsedEdgeHandleControl()
    {
        InitializeComponent();
    }

    private void PetCollapsedCapsule_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is UIElement el)
        {
            GripPetContextMenuRequested?.Invoke(this, el);
            e.Handled = true;
        }
    }

    public void SetState(bool isCollapsed, DockEdge edge, bool isPetCapsule = false)
    {
        bool showPet = isCollapsed && isPetCapsule;
        PetCollapsedCapsule.Visibility = showPet ? Visibility.Visible : Visibility.Collapsed;
        LeftCollapsedHandle.Visibility = isCollapsed && !showPet && edge == DockEdge.Right ? Visibility.Visible : Visibility.Collapsed;
        RightCollapsedHandle.Visibility = isCollapsed && !showPet && edge == DockEdge.Left ? Visibility.Visible : Visibility.Collapsed;
        TopCollapsedHandle.Visibility = isCollapsed && !showPet && edge == DockEdge.Top ? Visibility.Visible : Visibility.Collapsed;
    }
}
