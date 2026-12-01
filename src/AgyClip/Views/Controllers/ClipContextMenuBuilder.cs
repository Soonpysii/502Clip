using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using AgyClip.Models;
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
            Header = viewModel.IsAutoFollowEnabled ? "✓ 自动跟随当前前台软件" : "恢复自动跟随当前前台软件"
        };
        autoItem.Click += (_, _) => onEnableAutoFollow();
        menu.Items.Add(autoItem);

        var globalViewItem = new MenuItem
        {
            Header = viewModel.ScopeMode == ViewScopeMode.GlobalSnippets ? "✓ 查看：全局通用片段" : "切换到：全局通用片段"
        };
        globalViewItem.Click += (_, _) => onSelectScope(ViewScopeMode.GlobalSnippets);
        menu.Items.Add(globalViewItem);

        var allViewItem = new MenuItem
        {
            Header = viewModel.ScopeMode == ViewScopeMode.AllHistory ? "✓ 查看：全部软件记录" : "切换到：全部软件记录"
        };
        allViewItem.Click += (_, _) => onSelectScope(ViewScopeMode.AllHistory);
        menu.Items.Add(allViewItem);

        menu.Items.Add(new Separator());

        foreach (var app in viewModel.KnownApps)
        {
            var capturedApp = app;
            var label = string.Equals(capturedApp.ProfileKey, capturedApp.AppKey, StringComparison.OrdinalIgnoreCase)
                ? $"{capturedApp.DisplayName} ({capturedApp.AppKey})"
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
        Action<ClipItemViewModel, PinScope> onSetPinScope,
        Action<ClipItemViewModel> onEdit,
        Action<ClipItemViewModel, AppProfile> onCopyToApp,
        Action<ClipItemViewModel> onDelete,
        Action<bool> onOpenStateChanged)
    {
        var menu = new ContextMenu();
        menu.Opened += (_, _) => onOpenStateChanged(true);
        menu.Closed += (_, _) => onOpenStateChanged(false);

        var copyAll = new MenuItem { Header = "写入剪贴板（完整原格式）" };
        copyAll.Click += (_, _) => onCopy(vm, false);
        menu.Items.Add(copyAll);

        if (vm.HasPlainText)
        {
            var copyPlain = new MenuItem { Header = "仅以纯文本写入剪贴板" };
            copyPlain.Click += (_, _) => onCopy(vm, true);
            menu.Items.Add(copyPlain);
        }

        menu.Items.Add(new Separator());

        var pinApp = new MenuItem { Header = vm.PinScope == PinScope.AppPinned ? "取消当前软件置顶" : "置顶到当前软件" };
        pinApp.Click += (_, _) => onSetPinScope(vm, vm.PinScope == PinScope.AppPinned ? PinScope.None : PinScope.AppPinned);
        menu.Items.Add(pinApp);

        var pinGlobal = new MenuItem { Header = vm.PinScope == PinScope.GlobalPinned ? "取消全局通用置顶" : "存入全局通用片段" };
        pinGlobal.Click += (_, _) => onSetPinScope(vm, vm.PinScope == PinScope.GlobalPinned ? PinScope.None : PinScope.GlobalPinned);
        menu.Items.Add(pinGlobal);

        var editItem = new MenuItem { Header = "编辑短标题 / 备注 / 内容..." };
        editItem.Click += (_, _) => onEdit(vm);
        menu.Items.Add(editItem);

        viewModel.RefreshApps();
        var otherApps = viewModel.KnownApps
            .Where(a => !string.Equals(a.ProfileKey, vm.ProfileKey, StringComparison.OrdinalIgnoreCase))
            .Take(12)
            .ToList();
        if (otherApps.Count > 0)
        {
            var copyToMenu = new MenuItem { Header = "复制到其他软件分组" };
            foreach (var app in otherApps)
            {
                var target = app;
                var sub = new MenuItem { Header = $"{target.DisplayName} ({target.AppKey})" };
                sub.Click += (_, _) => onCopyToApp(vm, target);
                copyToMenu.Items.Add(sub);
            }
            menu.Items.Add(copyToMenu);
        }

        menu.Items.Add(new Separator());

        var delItem = new MenuItem { Header = "删除此条目" };
        delItem.Click += (_, _) => onDelete(vm);
        menu.Items.Add(delItem);

        return menu;
    }
}
