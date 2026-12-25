using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using AgyClip.Models;
using AgyClip.ViewModels;
using AgyClip.Views.Controllers;
using UserControl = System.Windows.Controls.UserControl;

namespace AgyClip.Views.Controls;

public partial class StandardPanelView : UserControl
{
    public event EventHandler<MouseButtonEventArgs>? DragSurfaceMouseDown;
    public event EventHandler<UIElement>? GripPetContextMenuRequested;
    public event EventHandler<UIElement>? AppSelectorClicked;
    public event EventHandler<WindowDisplayMode>? SwitchModeRequested;
    public event EventHandler? ToggleAutoFollowClicked;
    public event EventHandler? ToggleLockExpandClicked;
    public event EventHandler? SettingsClicked;
    public event EventHandler? HideClicked;
    public event EventHandler? CaptureClipboardClicked;
    public event EventHandler? ScreenshotClicked;
    public event EventHandler? TranslateClicked;
    public event EventHandler? PinnedWindowsBadgeClicked;
    public event EventHandler? NewSnippetClicked;
    public event EventHandler<(bool Focused, UIElement? Target)>? TextInputFocusChanged;
    public event EventHandler<ClipContentType?>? TypeFilterChanged;
    public event EventHandler<ClipItemViewModel>? ItemClicked;
    public event EventHandler<(FrameworkElement Target, ClipItemViewModel Item)>? ItemContextMenuRequested;
    public event EventHandler<ClipItemViewModel>? ItemFavoriteClicked;
    public event EventHandler<ClipItemViewModel>? ItemPinClicked;
    public event EventHandler<ClipItemViewModel>? ItemEditClicked;
    public event EventHandler<ClipItemViewModel>? ItemDeleteClicked;
    public event EventHandler<IReadOnlyList<long>>? ItemsReordered;
    public event EventHandler<ScreenshotCacheItemViewModel>? ScreenshotCacheItemClicked;
    public event EventHandler<ScreenshotCacheItemViewModel>? ScreenshotCacheFavoriteClicked;
    public event EventHandler<ScreenshotCacheItemViewModel>? ScreenshotCacheCopyClicked;
    public event EventHandler<ScreenshotCacheItemViewModel>? ScreenshotCacheRenameClicked;
    public event EventHandler<ScreenshotCacheItemViewModel>? ScreenshotCacheDeleteClicked;
    public event EventHandler? ScreenshotCacheClearClicked;
    public event EventHandler<(double DLeft, double DTop, double DWidth, double DHeight)>? ResizeDelta;
    public event EventHandler? ResizeCompleted;

    private readonly ClipItemReorderHelper _reorderHelper;

    public bool IsMouseOverTextInput => SearchTextBox.IsMouseOver || AirDropView.IsMouseOverTextInput;
    public AirDropPanelView AirDropPanel => AirDropView;

    public StandardPanelView()
    {
        InitializeComponent();
        _reorderHelper = new ClipItemReorderHelper(ClipListBox, isHorizontal: false, ids => ItemsReordered?.Invoke(this, ids));
        AirDropView.TextInputFocusChanged += (_, args) => TextInputFocusChanged?.Invoke(this, args);
    }

    public void FocusSearchInput() => SearchTextBox.Focus();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => DragSurfaceMouseDown?.Invoke(this, e);
    private void GripPet_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is UIElement el)
        {
            GripPetContextMenuRequested?.Invoke(this, el);
            e.Handled = true;
        }
    }
    private void AppSelector_Click(object sender, RoutedEventArgs e) => AppSelectorClicked?.Invoke(this, AppSelectorButton);
    private void SwitchToHorizontal_Click(object sender, RoutedEventArgs e) => SwitchModeRequested?.Invoke(this, WindowDisplayMode.CompactHorizontal);
    private void SwitchToVertical_Click(object sender, RoutedEventArgs e) => SwitchModeRequested?.Invoke(this, WindowDisplayMode.CompactVertical);
    private void ToggleAutoFollow_Click(object sender, RoutedEventArgs e) => ToggleAutoFollowClicked?.Invoke(this, EventArgs.Empty);
    private void ToggleLockExpand_Click(object sender, RoutedEventArgs e) => ToggleLockExpandClicked?.Invoke(this, EventArgs.Empty);
    private void Settings_Click(object sender, RoutedEventArgs e) => SettingsClicked?.Invoke(this, EventArgs.Empty);
    private void Hide_Click(object sender, RoutedEventArgs e) => HideClicked?.Invoke(this, EventArgs.Empty);
    private void Capture_Click(object sender, RoutedEventArgs e) => CaptureClipboardClicked?.Invoke(this, EventArgs.Empty);
    private void Screenshot_Click(object sender, RoutedEventArgs e) => ScreenshotClicked?.Invoke(this, EventArgs.Empty);
    private void Translate_Click(object sender, RoutedEventArgs e) => TranslateClicked?.Invoke(this, EventArgs.Empty);
    private void PinnedWindowsBadge_Click(object sender, RoutedEventArgs e) => PinnedWindowsBadgeClicked?.Invoke(this, EventArgs.Empty);
    private void NewSnippet_Click(object sender, RoutedEventArgs e) => NewSnippetClicked?.Invoke(this, EventArgs.Empty);
    private void ResizeTop_DragDelta(object sender, DragDeltaEventArgs e) => ResizeDelta?.Invoke(this, (0, e.VerticalChange, 0, -e.VerticalChange));
    private void ResizeBottom_DragDelta(object sender, DragDeltaEventArgs e) => ResizeDelta?.Invoke(this, (0, 0, 0, e.VerticalChange));
    private void ResizeLeft_DragDelta(object sender, DragDeltaEventArgs e) => ResizeDelta?.Invoke(this, (e.HorizontalChange, 0, -e.HorizontalChange, 0));
    private void ResizeRight_DragDelta(object sender, DragDeltaEventArgs e) => ResizeDelta?.Invoke(this, (0, 0, e.HorizontalChange, 0));
    private void ResizeBottomLeft_DragDelta(object sender, DragDeltaEventArgs e) => ResizeDelta?.Invoke(this, (e.HorizontalChange, 0, -e.HorizontalChange, e.VerticalChange));
    private void Resize_DragDelta(object sender, DragDeltaEventArgs e) => ResizeDelta?.Invoke(this, (0, 0, e.HorizontalChange, e.VerticalChange));
    private void Resize_DragCompleted(object sender, DragCompletedEventArgs e) => ResizeCompleted?.Invoke(this, EventArgs.Empty);

    private void SearchTextBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => TextInputFocusChanged?.Invoke(this, (true, SearchTextBox));
    private void SearchTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is System.Windows.Controls.Primitives.TextBoxBase) return;
        TextInputFocusChanged?.Invoke(this, (false, null));
    }

    private void SearchTextBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;

        if (!string.IsNullOrEmpty(SearchTextBox.Text))
        {
            if (DataContext is MainViewModel vm) vm.SearchKeyword = string.Empty;
        }
        else
        {
            Keyboard.ClearFocus();
            TextInputFocusChanged?.Invoke(this, (false, null));
        }
        e.Handled = true;
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.SearchKeyword = string.Empty;
    }

    private void TypeChip_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.RadioButton rb) return;
        ClipContentType? filter = (rb.Tag as string) switch
        {
            "Text" => ClipContentType.Text,
            "Image" => ClipContentType.Image,
            "Files" => ClipContentType.Files,
            "Other" => ClipContentType.Custom,
            _ => null
        };
        TypeFilterChanged?.Invoke(this, filter);
    }

    private void Card_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (WindowDragController.IsAncestorOfType<System.Windows.Controls.Button>(e.OriginalSource as DependencyObject))
            return;

        if (sender is FrameworkElement { DataContext: ClipItemViewModel vm })
            ItemClicked?.Invoke(this, vm);
    }

    private void Card_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipItemViewModel vm } fe)
        {
            ItemContextMenuRequested?.Invoke(this, (fe, vm));
            e.Handled = true;
        }
    }

    private void CardFavorite_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ClipItemViewModel vm })
            ItemFavoriteClicked?.Invoke(this, vm);
    }

    private void CardPin_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ClipItemViewModel vm })
            ItemPinClicked?.Invoke(this, vm);
    }

    private void CardEdit_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ClipItemViewModel vm })
            ItemEditClicked?.Invoke(this, vm);
    }

    private void CardDelete_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ClipItemViewModel vm })
            ItemDeleteClicked?.Invoke(this, vm);
    }

    private void ShotCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (WindowDragController.IsAncestorOfType<System.Windows.Controls.Button>(e.OriginalSource as DependencyObject))
            return;

        if (sender is FrameworkElement { DataContext: ScreenshotCacheItemViewModel vm })
            ScreenshotCacheItemClicked?.Invoke(this, vm);
    }

    private void ShotCard_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ScreenshotCacheItemViewModel vm } fe) return;
        e.Handled = true;

        var menu = new System.Windows.Controls.ContextMenu();
        var editItem = new System.Windows.Controls.MenuItem { Header = AgyClip.Services.AppLocalization.T("Str_ShotEditorTitle") };
        editItem.Click += (_, _) => ScreenshotCacheItemClicked?.Invoke(this, vm);
        var renameItem = new System.Windows.Controls.MenuItem { Header = AgyClip.Services.AppLocalization.T("Str_ShotCacheRename") };
        renameItem.Click += (_, _) => ScreenshotCacheRenameClicked?.Invoke(this, vm);
        var copyItem = new System.Windows.Controls.MenuItem { Header = AgyClip.Services.AppLocalization.T("Str_ShotCacheCopyImg") };
        copyItem.Click += (_, _) => ScreenshotCacheCopyClicked?.Invoke(this, vm);
        var deleteItem = new System.Windows.Controls.MenuItem { Header = AgyClip.Services.AppLocalization.T("Str_ShotCacheDelete") };
        deleteItem.Click += (_, _) => ScreenshotCacheDeleteClicked?.Invoke(this, vm);

        menu.Items.Add(editItem);
        menu.Items.Add(renameItem);
        menu.Items.Add(copyItem);
        menu.Items.Add(new System.Windows.Controls.Separator());
        menu.Items.Add(deleteItem);
        menu.PlacementTarget = fe;
        menu.IsOpen = true;
    }

    private void ShotCardRename_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ScreenshotCacheItemViewModel vm })
            ScreenshotCacheRenameClicked?.Invoke(this, vm);
    }

    private void ShotCardFavorite_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ScreenshotCacheItemViewModel vm })
            ScreenshotCacheFavoriteClicked?.Invoke(this, vm);
    }

    private void ShotCardCopy_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ScreenshotCacheItemViewModel vm })
            ScreenshotCacheCopyClicked?.Invoke(this, vm);
    }

    private void ShotCardDelete_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ScreenshotCacheItemViewModel vm })
            ScreenshotCacheDeleteClicked?.Invoke(this, vm);
    }

    private void ShotCacheClear_Click(object sender, RoutedEventArgs e) =>
        ScreenshotCacheClearClicked?.Invoke(this, EventArgs.Empty);
}
