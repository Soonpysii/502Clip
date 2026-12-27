using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using AgyClip.Models;
using AgyClip.Services;
using AgyClip.ViewModels;
using Brushes = System.Windows.Media.Brushes;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Canonical builder for Clip Item and App Selector context menus shared across Standard, Horizontal, and Vertical views.
/// </summary>
public static class ClipContextMenuBuilder
{
    public static ContextMenu BuildAppSelectorMenu(
        MainViewModel viewModel,
        Action onEnableAutoFollow,
        Action<ViewScopeMode> onSelectScope,
        Action<AppProfile> onSelectSpecificApp,
        Action<bool> onOpenStateChanged)
    {
        viewModel.RefreshApps();
        var menu = new ContextMenu();
        ContextMenuDismissHelper.AttachOutsideClickDismiss(menu);
        menu.Opened += (_, _) => onOpenStateChanged(true);
        menu.Closed += (_, _) => onOpenStateChanged(false);

        var autoItem = new MenuItem
        {
            Header = AppLocalization.T("Str_MenuAutoFollow"),
            IsCheckable = true,
            IsChecked = viewModel.IsAutoFollowEnabled
        };
        autoItem.Click += (_, _) => onEnableAutoFollow();
        menu.Items.Add(autoItem);

        var allViewItem = new MenuItem
        {
            Header = AppLocalization.T("Str_AllRecords"),
            IsCheckable = true,
            IsChecked = viewModel.ScopeMode == ViewScopeMode.AllHistory
        };
        allViewItem.Click += (_, _) => onSelectScope(ViewScopeMode.AllHistory);
        menu.Items.Add(allViewItem);

        menu.Items.Add(new Separator());

        foreach (var app in viewModel.KnownApps)
        {
            var capturedApp = app;
            var label = string.Equals(capturedApp.ProfileKey, capturedApp.AppKey, StringComparison.OrdinalIgnoreCase)
                ? capturedApp.DisplayName
                : $"{capturedApp.DisplayName} · {capturedApp.ProfileKey}";

            var item = new MenuItem { Header = label };
            item.Click += (_, _) => onSelectSpecificApp(capturedApp);
            menu.Items.Add(item);
        }

        menu.Placement = PlacementMode.Bottom;
        return menu;
    }

    public static ContextMenu BuildCompactAppMemoryMenu(Action onClear, Action<bool> onOpenStateChanged)
    {
        var menu = new ContextMenu();
        ContextMenuDismissHelper.AttachOutsideClickDismiss(menu);
        menu.Opened += (_, _) => onOpenStateChanged(true);
        menu.Closed += (_, _) => onOpenStateChanged(false);

        var clearItem = new MenuItem { Header = AppLocalization.T("Str_ClearAppStripMemory") };
        clearItem.Click += (_, _) => onClear();
        menu.Items.Add(clearItem);
        menu.Placement = PlacementMode.Bottom;
        return menu;
    }

    public static ContextMenu BuildClipItemMenu(
        ClipItemViewModel vm,
        Action<ClipItemViewModel, bool> onCopy,
        Action<ClipItemViewModel> onReplaceWithClipboard,
        Action<ClipItemViewModel> onMoveToTop,
        Action<ClipItemViewModel> onMoveToBottom,
        Action<ClipItemViewModel> onEdit,
        Action<ClipItemViewModel> onDelete,
        Action<bool> onOpenStateChanged,
        Action<ContextMenu, ClipItemViewModel>? onAppendExtraItems = null,
        Action<ClipItemViewModel>? onTranslate = null)
    {
        var menu = new ContextMenu();
        ContextMenuDismissHelper.AttachOutsideClickDismiss(menu);
        menu.Opened += (_, _) => onOpenStateChanged(true);
        menu.Closed += (_, _) => onOpenStateChanged(false);

        // 1. Clipboard I/O group
        var copyAll = new MenuItem { Header = AppLocalization.T("Str_MenuCopyFull") };
        copyAll.Click += (_, _) => onCopy(vm, false);
        menu.Items.Add(copyAll);

        if (vm.HasPlainText)
        {
            var copyPlain = new MenuItem { Header = AppLocalization.T("Str_MenuCopyPlain") };
            copyPlain.Click += (_, _) => onCopy(vm, true);
            menu.Items.Add(copyPlain);

            if (onTranslate is not null)
            {
                var translateItem = new MenuItem { Header = AppLocalization.T("Str_MenuTranslate") };
                translateItem.Click += (_, _) => onTranslate(vm);
                menu.Items.Add(translateItem);
            }
        }

        var updateFromClipboardItem = new MenuItem { Header = AppLocalization.T("Str_MenuUpdateFromClipboard") };
        updateFromClipboardItem.Click += (_, _) => onReplaceWithClipboard(vm);
        menu.Items.Add(updateFromClipboardItem);

        onAppendExtraItems?.Invoke(menu, vm);

        menu.Items.Add(new Separator());

        // 2. Ordering group
        var moveTopItem = new MenuItem { Header = AppLocalization.T("Str_MenuMoveToTop") };
        moveTopItem.Click += (_, _) => onMoveToTop(vm);
        menu.Items.Add(moveTopItem);

        var moveBottomItem = new MenuItem { Header = AppLocalization.T("Str_MenuMoveToBottom") };
        moveBottomItem.Click += (_, _) => onMoveToBottom(vm);
        menu.Items.Add(moveBottomItem);

        menu.Items.Add(new Separator());

        // 3. Item management group
        var editItem = new MenuItem { Header = AppLocalization.T("Str_MenuEditItem") };
        editItem.Click += (_, _) => onEdit(vm);
        menu.Items.Add(editItem);

        menu.Items.Add(new Separator());

        // 4. Destructive action
        var delItem = new MenuItem { Header = AppLocalization.T("Str_MenuDeleteItem") };
        delItem.Click += (_, _) => onDelete(vm);
        menu.Items.Add(delItem);

        return menu;
    }

    public static ContextMenu BuildGripPetMenu(
        IGripPetCatalogService catalog,
        IGripPetGrowthService growth,
        string activePetId,
        string? appIconPetId,
        bool isAutoPasteEnabled,
        bool isKeepAwakeEnabled,
        bool isAirDropEnabled,
        int onlineAirDropPeers,
        Action<string?> onToggleAppIcon,
        Action onToggleAutoPaste,
        Action onToggleKeepAwake,
        Action onOpenAirDrop,
        Action onToggleAirDrop,
        Action onManagePets,
        Action onOpenSettings,
        Action<bool> onOpenStateChanged)
    {
        catalog.ReloadCustomPets();
        growth.ApplyDecayIfNeeded(activePetId);

        var menu = new ContextMenu();
        ContextMenuDismissHelper.AttachOutsideClickDismiss(menu);
        menu.Opened += (_, _) => onOpenStateChanged(true);
        menu.Closed += (_, _) => onOpenStateChanged(false);

        var activePet = catalog.GetActivePet(activePetId);
        var activeSnap = growth.GetSnapshot(activePet);

        if (activeSnap.IsSupported)
        {
            menu.Items.Add(BuildPetIdentityCard(activeSnap));

            bool isCurrentAppIcon = !string.IsNullOrWhiteSpace(appIconPetId) &&
                                    string.Equals(appIconPetId, activePet.Id, StringComparison.OrdinalIgnoreCase);

            if (isCurrentAppIcon)
            {
                var appIconItem = new MenuItem
                {
                    Header = AppLocalization.T("Str_PetMenuUseAsAppIcon"),
                    IsCheckable = true,
                    IsChecked = true
                };
                appIconItem.Click += (_, _) => onToggleAppIcon(null);
                menu.Items.Add(appIconItem);
            }
            else if (activeSnap.IsAppIconUnlocked)
            {
                var setIconItem = new MenuItem
                {
                    Header = AppLocalization.T("Str_PetMenuUseAsAppIcon"),
                    IsCheckable = true,
                    IsChecked = false
                };
                setIconItem.Click += (_, _) => onToggleAppIcon(activePet.Id);
                menu.Items.Add(setIconItem);
            }
            else
            {
                menu.Items.Add(new MenuItem
                {
                    Header = AppLocalization.T("Str_PetMenuUseAsAppIcon"),
                    InputGestureText = $"Lv.{GripPetGrowthConstants.AppIconUnlockLevel}",
                    IsCheckable = true,
                    IsEnabled = false
                });
            }
        }
        else
        {
            menu.Items.Add(new MenuItem
            {
                Header = GripPetCatalogService.GetLocalizedName(activePet),
                IsEnabled = false,
                FontWeight = FontWeights.SemiBold
            });
            if (!string.IsNullOrWhiteSpace(appIconPetId))
            {
                var restoreIconItem = new MenuItem
                {
                    Header = AppLocalization.T("Str_PetMenuRestoreAppIcon"),
                    IsCheckable = true,
                    IsChecked = false
                };
                restoreIconItem.Click += (_, _) => onToggleAppIcon(null);
                menu.Items.Add(restoreIconItem);
            }
        }

        menu.Items.Add(new Separator());

        var autoPasteItem = new MenuItem
        {
            Header = AppLocalization.T("Str_AutoPaste"),
            IsCheckable = true,
            IsChecked = isAutoPasteEnabled
        };
        autoPasteItem.Click += (_, _) => onToggleAutoPaste();
        menu.Items.Add(autoPasteItem);

        var keepAwakeItem = new MenuItem
        {
            Header = AppLocalization.T("Str_PetMenuKeepAwake"),
            IsCheckable = true,
            IsChecked = isKeepAwakeEnabled
        };
        keepAwakeItem.Click += (_, _) => onToggleKeepAwake();
        menu.Items.Add(keepAwakeItem);

        var toggleAirDropItem = new MenuItem
        {
            Header = AppLocalization.T("Str_AirDrop_MenuDisabled"),
            IsCheckable = true,
            IsChecked = isAirDropEnabled
        };
        toggleAirDropItem.Click += (_, _) => onToggleAirDrop();
        menu.Items.Add(toggleAirDropItem);

        var openAirDropItem = new MenuItem
        {
            Header = AppLocalization.T("Str_AirDrop_MenuOpen"),
            InputGestureText = onlineAirDropPeers > 0
                ? AppLocalization.F("Str_AirDrop_OnlineBadgeFmt", onlineAirDropPeers)
                : string.Empty,
            IsCheckable = true
        };
        openAirDropItem.Click += (_, _) => onOpenAirDrop();
        menu.Items.Add(openAirDropItem);

        menu.Items.Add(new Separator());

        var manage = new MenuItem
        {
            Header = AppLocalization.T("Str_PetMenuManage"),
            IsCheckable = true
        };
        manage.Click += (_, _) => onManagePets();
        menu.Items.Add(manage);

        var settings = new MenuItem
        {
            Header = AppLocalization.T("Str_TraySettings"),
            IsCheckable = true
        };
        settings.Click += (_, _) => onOpenSettings();
        menu.Items.Add(settings);

        return menu;
    }

    private static Border BuildPetIdentityCard(GripPetGrowthSnapshot snap)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(11, 9, 11, 9),
            Margin = new Thickness(3, 3, 3, 5),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
            BorderThickness = new Thickness(1)
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgStageBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

        var stack = new StackPanel();

        var headerRow = new DockPanel();
        var lvBadge = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6.5, 1.5, 6.5, 1.5),
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        lvBadge.SetResourceReference(Border.BackgroundProperty, "BrandOrangeBrush");
        lvBadge.Child = new TextBlock
        {
            Text = $"Lv.{snap.Level}",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White
        };
        DockPanel.SetDock(lvBadge, Dock.Right);
        headerRow.Children.Add(lvBadge);

        var nameText = new TextBlock
        {
            Text = snap.DisplayName,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        headerRow.Children.Add(nameText);
        stack.Children.Add(headerRow);

        double ratio = snap.ProgressRatio;
        var track = new Border
        {
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Margin = new Thickness(0, 8, 0, 5),
            ClipToBounds = true
        };
        track.SetResourceReference(Border.BackgroundProperty, "BgSecondaryBrush");

        if (ratio > 0)
        {
            var barGrid = new Grid();
            double fillStar = Math.Max(0.04, Math.Min(1.0, ratio));
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(fillStar, GridUnitType.Star) });
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0, 1.0 - fillStar), GridUnitType.Star) });
            var fill = new Border { CornerRadius = new CornerRadius(2) };
            fill.SetResourceReference(Border.BackgroundProperty, "BrandOrangeGradientBrush");
            Grid.SetColumn(fill, 0);
            barGrid.Children.Add(fill);
            track.Child = barGrid;
        }
        stack.Children.Add(track);

        string xpLabel = snap.Level >= GripPetGrowthConstants.MaxLevel
            ? "MAX"
            : $"{Math.Floor(snap.CurrentLevelXp):0} / {Math.Ceiling(snap.NextLevelXp):0} XP";
        var xpText = new TextBlock
        {
            Text = xpLabel,
            FontSize = 10.5
        };
        xpText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        stack.Children.Add(xpText);

        card.Child = stack;
        return card;
    }
}
