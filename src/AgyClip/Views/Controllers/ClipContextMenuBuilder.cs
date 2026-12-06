using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using AgyClip.Models;
using AgyClip.Services;
using AgyClip.ViewModels;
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
        menu.Opened += (_, _) => onOpenStateChanged(true);
        menu.Closed += (_, _) => onOpenStateChanged(false);

        var autoItem = new MenuItem
        {
            Header = viewModel.IsAutoFollowEnabled
                ? AppLocalization.T("Str_MenuAutoFollowChecked")
                : AppLocalization.T("Str_MenuAutoFollow")
        };
        autoItem.Click += (_, _) => onEnableAutoFollow();
        menu.Items.Add(autoItem);

        var globalViewItem = new MenuItem
        {
            Header = viewModel.ScopeMode == ViewScopeMode.GlobalSnippets
                ? AppLocalization.T("Str_MenuGlobalChecked")
                : AppLocalization.T("Str_GlobalScope")
        };
        globalViewItem.Click += (_, _) => onSelectScope(ViewScopeMode.GlobalSnippets);
        menu.Items.Add(globalViewItem);

        var allViewItem = new MenuItem
        {
            Header = viewModel.ScopeMode == ViewScopeMode.AllHistory
                ? AppLocalization.T("Str_MenuAllChecked")
                : AppLocalization.T("Str_AllRecords")
        };
        allViewItem.Click += (_, _) => onSelectScope(ViewScopeMode.AllHistory);
        menu.Items.Add(allViewItem);

        var shotViewItem = new MenuItem
        {
            Header = viewModel.ScopeMode == ViewScopeMode.ScreenshotHistory
                ? AppLocalization.T("Str_MenuScreenshotsChecked")
                : AppLocalization.T("Str_TabScreenshots")
        };
        shotViewItem.Click += (_, _) => onSelectScope(ViewScopeMode.ScreenshotHistory);
        menu.Items.Add(shotViewItem);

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

    public static ContextMenu BuildClipItemMenu(
        ClipItemViewModel vm,
        MainViewModel viewModel,
        Action<ClipItemViewModel, bool> onCopy,
        Action<ClipItemViewModel> onToggleFavorite,
        Action<ClipItemViewModel, PinScope> onSetPinScope,
        Action<ClipItemViewModel> onEdit,
        Action<ClipItemViewModel, AppProfile> onCopyToApp,
        Action<ClipItemViewModel> onDelete,
        Action<bool> onOpenStateChanged)
    {
        var menu = new ContextMenu();
        menu.Opened += (_, _) => onOpenStateChanged(true);
        menu.Closed += (_, _) => onOpenStateChanged(false);

        var copyAll = new MenuItem { Header = AppLocalization.T("Str_MenuCopyFull") };
        copyAll.Click += (_, _) => onCopy(vm, false);
        menu.Items.Add(copyAll);

        if (vm.HasPlainText)
        {
            var copyPlain = new MenuItem { Header = AppLocalization.T("Str_MenuCopyPlain") };
            copyPlain.Click += (_, _) => onCopy(vm, true);
            menu.Items.Add(copyPlain);
        }

        menu.Items.Add(new Separator());

        var favItem = new MenuItem
        {
            Header = vm.IsFavorite
                ? $"★ {AppLocalization.T("Str_FavoriteRemove")}"
                : $"☆ {AppLocalization.T("Str_FavoriteAdd")}"
        };
        favItem.Click += (_, _) => onToggleFavorite(vm);
        menu.Items.Add(favItem);

        var pinApp = new MenuItem
        {
            Header = vm.PinScope == PinScope.AppPinned
                ? AppLocalization.T("Str_PinAppUnpin")
                : AppLocalization.T("Str_PinToApp")
        };
        pinApp.Click += (_, _) => onSetPinScope(vm, vm.PinScope == PinScope.AppPinned ? PinScope.None : PinScope.AppPinned);
        menu.Items.Add(pinApp);

        var pinGlobal = new MenuItem
        {
            Header = vm.PinScope == PinScope.GlobalPinned
                ? AppLocalization.T("Str_PinGlobalUnpin")
                : AppLocalization.T("Str_MenuPinGlobal")
        };
        pinGlobal.Click += (_, _) => onSetPinScope(vm, vm.PinScope == PinScope.GlobalPinned ? PinScope.None : PinScope.GlobalPinned);
        menu.Items.Add(pinGlobal);

        var editItem = new MenuItem { Header = AppLocalization.T("Str_Edit") };
        editItem.Click += (_, _) => onEdit(vm);
        menu.Items.Add(editItem);

        viewModel.RefreshApps();
        var otherApps = viewModel.KnownApps
            .Where(a => !string.Equals(a.ProfileKey, vm.ProfileKey, StringComparison.OrdinalIgnoreCase))
            .Take(12)
            .ToList();
        if (otherApps.Count > 0)
        {
            var copyToMenu = new MenuItem { Header = AppLocalization.T("Str_MenuCopyTo") };
            foreach (var app in otherApps)
            {
                var target = app;
                var sub = new MenuItem { Header = target.DisplayName };
                sub.Click += (_, _) => onCopyToApp(vm, target);
                copyToMenu.Items.Add(sub);
            }
            menu.Items.Add(copyToMenu);
        }

        menu.Items.Add(new Separator());

        var delItem = new MenuItem { Header = AppLocalization.T("Str_Delete") };
        delItem.Click += (_, _) => onDelete(vm);
        menu.Items.Add(delItem);

        return menu;
    }

    public static ContextMenu BuildGripPetMenu(
        IGripPetCatalogService catalog,
        string activePetId,
        Action<GripPetDefinition> onSelectPet,
        Action onManagePets,
        Action<bool> onOpenStateChanged)
    {
        catalog.ReloadCustomPets();
        var menu = new ContextMenu();
        menu.Opened += (_, _) => onOpenStateChanged(true);
        menu.Closed += (_, _) => onOpenStateChanged(false);

        var titleItem = new MenuItem
        {
            Header = AppLocalization.T("Str_PetMenuSwitch"),
            IsEnabled = false
        };
        menu.Items.Add(titleItem);
        menu.Items.Add(new Separator());

        foreach (var pet in catalog.GetAllPets())
        {
            var captured = pet;
            bool isSelected = string.Equals(pet.Id, activePetId, StringComparison.OrdinalIgnoreCase);
            var name = GripPetCatalogService.GetLocalizedName(pet);
            var item = new MenuItem
            {
                Header = isSelected ? $"✓ {name}" : $"   {name}"
            };
            item.Click += (_, _) => onSelectPet(captured);
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        var manage = new MenuItem { Header = AppLocalization.T("Str_PetMenuManage") };
        manage.Click += (_, _) => onManagePets();
        menu.Items.Add(manage);

        return menu;
    }

    public static ContextMenu BuildScreenshotChipMenu(
        ScreenshotCacheItemViewModel vm,
        Action<ScreenshotCacheItemViewModel> onEdit,
        Action<ScreenshotCacheItemViewModel> onCopy,
        Action<ScreenshotCacheItemViewModel> onToggleFavorite,
        Action<ScreenshotCacheItemViewModel> onDelete,
        Action<bool> onOpenStateChanged)
    {
        var menu = new ContextMenu();
        menu.Opened += (_, _) => onOpenStateChanged(true);
        menu.Closed += (_, _) => onOpenStateChanged(false);

        var edit = new MenuItem { Header = AppLocalization.T("Str_ShotCacheReEdit") };
        edit.Click += (_, _) => onEdit(vm);
        menu.Items.Add(edit);

        var copy = new MenuItem { Header = AppLocalization.T("Str_ShotCacheCopyImg") };
        copy.Click += (_, _) => onCopy(vm);
        menu.Items.Add(copy);

        var fav = new MenuItem { Header = AppLocalization.T(vm.IsFavorite ? "Str_FavoriteRemove" : "Str_FavoriteAdd") };
        fav.Click += (_, _) => onToggleFavorite(vm);
        menu.Items.Add(fav);

        menu.Items.Add(new Separator());
        var del = new MenuItem { Header = AppLocalization.T("Str_ShotCacheDelete") };
        del.Click += (_, _) => onDelete(vm);
        menu.Items.Add(del);

        return menu;
    }
}
