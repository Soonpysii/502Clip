using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Shapes;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Services;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using Orientation = System.Windows.Controls.Orientation;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Builds the theme-adaptive WPF system tray context menu reusing Styles.xaml resources.
/// </summary>
public static class TrayContextMenuBuilder
{
    public static ContextMenu Build(TrayMenuSnapshot state, TrayMenuCallbacks callbacks)
    {
        var menu = new ContextMenu
        {
            MinWidth = 232,
            Placement = PlacementMode.MousePoint,
            StaysOpen = false
        };
        ContextMenuDismissHelper.AttachOutsideClickDismiss(menu, activateOnOpen: true);

        // Group 0: Active remote desktop / cross-screen KVM sessions (conditional)
        bool hasActiveSession = false;
        if (!string.IsNullOrWhiteSpace(state.ActiveRemoteViewerName))
        {
            var item = BuildActiveSessionItem(
                AppLocalization.F("Str_TrayDisconnectRemoteFmt", state.ActiveRemoteViewerName!),
                () => callbacks.OnDisconnectRemote?.Invoke());
            menu.Items.Add(item);
            if (callbacks.OnToggleHostSubtitleMic is not null)
            {
                menu.Items.Add(BuildCheckableItem(
                    AppLocalization.T("Str_TrayHostSubtitleMic"),
                    state.IsHostSubtitleMicActive,
                    () => callbacks.OnToggleHostSubtitleMic?.Invoke()));
            }
            if (callbacks.OnSendHostTypedSubtitle is not null)
            {
                menu.Items.Add(BuildActionItem(
                    AppLocalization.T("Str_TrayHostSubtitleText"),
                    string.Empty,
                    () => callbacks.OnSendHostTypedSubtitle?.Invoke()));
            }
            hasActiveSession = true;
        }
        if (!string.IsNullOrWhiteSpace(state.ActiveRemoteControlledPeerName))
        {
            var item = BuildActiveSessionItem(
                AppLocalization.F("Str_TrayDisconnectViewerFmt", state.ActiveRemoteControlledPeerName!),
                () => callbacks.OnDisconnectRemoteViewer?.Invoke());
            menu.Items.Add(item);
            hasActiveSession = true;
        }
        if (!string.IsNullOrWhiteSpace(state.ActiveKvmPeerName))
        {
            var item = BuildActiveSessionItem(
                AppLocalization.F("Str_TrayDisconnectKvmFmt", state.ActiveKvmPeerName!),
                () => callbacks.OnDisconnectKvm?.Invoke());
            menu.Items.Add(item);
            hasActiveSession = true;
        }
        if (!string.IsNullOrWhiteSpace(state.ActiveRemoteShareScopeLabel))
        {
            var item = BuildActiveSessionItem(
                AppLocalization.F("Str_TrayClearRemoteScopeFmt", state.ActiveRemoteShareScopeLabel!),
                () => callbacks.OnClearRemoteShareScope?.Invoke());
            menu.Items.Add(item);
            hasActiveSession = true;
        }
        if (hasActiveSession)
            menu.Items.Add(new Separator());

        // Group 1: Core quick actions with right-aligned shortcut hints
        menu.Items.Add(BuildActionItem(AppLocalization.T("Str_TrayShowHide"), "Alt+V", callbacks.OnToggleShow));
        menu.Items.Add(BuildActionItem(AppLocalization.T("Str_TraySaveClip"), "Alt+S", callbacks.OnQuickSave));
        menu.Items.Add(BuildActionItem(AppLocalization.T("Str_TrayScreenshot"), "Alt+A", callbacks.OnScreenshot));
        menu.Items.Add(BuildActionItem(AppLocalization.T("Str_TrayTranslate"), state.TranslateHotkey ?? string.Empty, callbacks.OnTranslate));
        menu.Items.Add(new Separator());

        // Group 2: Workspace and window controls
        string onlineBadge = state.OnlineAirDropPeers > 0
            ? AppLocalization.F("Str_AirDrop_OnlineBadgeFmt", state.OnlineAirDropPeers)
            : string.Empty;
        menu.Items.Add(BuildActionItem(AppLocalization.T("Str_AirDrop_MenuOpen"), onlineBadge, callbacks.OnOpenAirDrop));

        var modeMenu = new MenuItem { Header = AppLocalization.T("Str_TrayDisplayMode") };
        modeMenu.Items.Add(BuildCheckableItem(
            AppLocalization.T("Str_ModeStandard"),
            state.DisplayMode == WindowDisplayMode.Standard,
            () => callbacks.OnSwitchDisplayMode(WindowDisplayMode.Standard)));
        modeMenu.Items.Add(BuildCheckableItem(
            AppLocalization.T("Str_ModeHorizontal"),
            state.DisplayMode == WindowDisplayMode.CompactHorizontal,
            () => callbacks.OnSwitchDisplayMode(WindowDisplayMode.CompactHorizontal)));
        modeMenu.Items.Add(BuildCheckableItem(
            AppLocalization.T("Str_ModeVertical"),
            state.DisplayMode == WindowDisplayMode.CompactVertical,
            () => callbacks.OnSwitchDisplayMode(WindowDisplayMode.CompactVertical)));
        menu.Items.Add(modeMenu);

        menu.Items.Add(BuildActionItem(AppLocalization.T("Str_TrayUnpinAll"), string.Empty, callbacks.OnUnpinAllWindows));
        menu.Items.Add(BuildActionItem(
            AppLocalization.T(!string.IsNullOrWhiteSpace(state.ActiveRemoteShareScopeLabel)
                ? "Str_TrayChangeRemoteScope"
                : "Str_TrayLockRemoteScope"),
            string.Empty,
            () => callbacks.OnConfigureRemoteShareScope?.Invoke()));
        menu.Items.Add(new Separator());

        // Group 3: Toggles (all checkable, aligned via shared MenuCheckGutter)
        menu.Items.Add(BuildCheckableItem(
            AppLocalization.T("Str_AutoPaste"),
            state.AutoPaste,
            () => callbacks.OnToggleAutoPaste(!state.AutoPaste)));
        menu.Items.Add(BuildCheckableItem(
            AppLocalization.T("Str_TrayAutoCapture"),
            state.AutoCapture,
            () => callbacks.OnToggleAutoCapture(!state.AutoCapture)));
        menu.Items.Add(BuildCheckableItem(
            AppLocalization.T("Str_AirDrop_MenuDisabled"),
            state.AirDropEnabled,
            () => callbacks.OnToggleAirDrop(!state.AirDropEnabled)));
        menu.Items.Add(BuildCheckableItem(
            AppLocalization.T("Str_PetMenuKeepAwake"),
            state.KeepAwake,
            () => callbacks.OnToggleKeepAwake(!state.KeepAwake)));
        menu.Items.Add(new Separator());

        // Group 4: Settings and data directory
        menu.Items.Add(BuildActionItem(AppLocalization.T("Str_TraySettings"), string.Empty, callbacks.OnOpenSettings));
        menu.Items.Add(BuildActionItem(AppLocalization.T("Str_TrayOpenDataDir"), string.Empty, callbacks.OnOpenDataFolder));
        menu.Items.Add(new Separator());

        // Group 5: Exit
        menu.Items.Add(BuildActionItem(AppLocalization.T("Str_TrayExit"), string.Empty, callbacks.OnExit));

        return menu;
    }

    private static MenuItem BuildActiveSessionItem(string text, Action onClick)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var dot = new Ellipse
        {
            Width = 6.5,
            Height = 6.5,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        dot.SetResourceReference(Shape.FillProperty, "BrandOrangeBrush");

        var label = new TextBlock
        {
            Text = text,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "BrandOrangeBrush");

        row.Children.Add(dot);
        row.Children.Add(label);

        var item = new MenuItem { Header = row };
        item.Click += (_, _) => onClick();
        return item;
    }

    private static MenuItem BuildActionItem(string header, string gestureText, Action onClick)
    {
        var item = new MenuItem
        {
            Header = header,
            InputGestureText = gestureText
        };
        item.Click += (_, _) => onClick();
        return item;
    }

    private static MenuItem BuildCheckableItem(string header, bool isChecked, Action onClick)
    {
        var item = new MenuItem
        {
            Header = header,
            IsCheckable = true,
            IsChecked = isChecked
        };
        item.Click += (_, _) => onClick();
        return item;
    }
}
