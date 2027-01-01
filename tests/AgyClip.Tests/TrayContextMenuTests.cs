using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Shapes;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Services;
using AgyClip.Views.Controllers;
using Xunit;
using MenuItem = System.Windows.Controls.MenuItem;

namespace AgyClip.Tests;

public sealed class TrayContextMenuTests
{
    [Fact]
    public void Build_IdleState_HasUnifiedGroupingShortcutsAndToggles()
    {
        RunOnSta(() =>
        {
            string prevLang = AppLocalization.CurrentLanguage;
            try
            {
                AppLocalization.SetLanguage("zh-CN");

                bool? toggledAutoPaste = null;
                bool? toggledAutoCapture = null;
                bool? toggledAirDrop = null;
                bool? toggledKeepAwake = null;
                WindowDisplayMode? selectedMode = null;

                var state = new TrayMenuSnapshot
                {
                    TranslateHotkey = "Alt×2",
                    AutoPaste = true,
                    AutoCapture = false,
                    AirDropEnabled = true,
                    KeepAwake = false,
                    DisplayMode = WindowDisplayMode.CompactHorizontal,
                    OnlineAirDropPeers = 0
                };
                var callbacks = new TrayMenuCallbacks
                {
                    OnToggleAutoPaste = v => toggledAutoPaste = v,
                    OnToggleAutoCapture = v => toggledAutoCapture = v,
                    OnToggleAirDrop = v => toggledAirDrop = v,
                    OnToggleKeepAwake = v => toggledKeepAwake = v,
                    OnSwitchDisplayMode = m => selectedMode = m
                };

                var menu = TrayContextMenuBuilder.Build(state, callbacks);

                Assert.Equal(PlacementMode.MousePoint, menu.Placement);
                Assert.True(menu.MinWidth >= 220);
                Assert.False(menu.StaysOpen);

                var separators = menu.Items.OfType<Separator>().ToList();
                Assert.Equal(4, separators.Count);

                var items = menu.Items.OfType<MenuItem>().ToList();
                Assert.Equal(15, items.Count);

                // Group 1: Core quick actions with shortcut hints
                Assert.Equal("Alt+V", items[0].InputGestureText);
                Assert.Equal("Alt+S", items[1].InputGestureText);
                Assert.Equal("Alt+A", items[2].InputGestureText);
                Assert.Equal("Alt×2", items[3].InputGestureText);

                // Group 2: Display mode submenu + lock share scope action
                var modeMenu = items[5];
                Assert.Equal(AppLocalization.T("Str_TrayDisplayMode"), modeMenu.Header);
                var modeItems = modeMenu.Items.OfType<MenuItem>().ToList();
                Assert.Equal(3, modeItems.Count);
                Assert.All(modeItems, m => Assert.True(m.IsCheckable));
                Assert.False(modeItems[0].IsChecked);
                Assert.True(modeItems[1].IsChecked);
                Assert.False(modeItems[2].IsChecked);
                modeItems[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, modeItems[2]));
                Assert.Equal(WindowDisplayMode.CompactVertical, selectedMode);
                Assert.Equal(AppLocalization.T("Str_TrayLockRemoteScope"), items[7].Header);

                // Group 3: State toggles
                var autoPasteItem = items[8];
                var autoCaptureItem = items[9];
                var airDropToggleItem = items[10];
                var keepAwakeItem = items[11];

                Assert.True(autoPasteItem.IsCheckable && autoPasteItem.IsChecked);
                Assert.True(autoCaptureItem.IsCheckable && !autoCaptureItem.IsChecked);
                Assert.True(airDropToggleItem.IsCheckable && airDropToggleItem.IsChecked);
                Assert.True(keepAwakeItem.IsCheckable && !keepAwakeItem.IsChecked);

                autoPasteItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, autoPasteItem));
                autoCaptureItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, autoCaptureItem));
                airDropToggleItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, airDropToggleItem));
                keepAwakeItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, keepAwakeItem));

                Assert.Equal(false, toggledAutoPaste);
                Assert.Equal(true, toggledAutoCapture);
                Assert.Equal(false, toggledAirDrop);
                Assert.Equal(true, toggledKeepAwake);
            }
            finally
            {
                AppLocalization.SetLanguage(prevLang);
            }
        });
    }

    [Fact]
    public void Build_ActiveSessionsAndPeers_ShowsDisconnectIndicatorsBadgeAndLocalizes()
    {
        RunOnSta(() =>
        {
            string prevLang = AppLocalization.CurrentLanguage;
            try
            {
                AppLocalization.SetLanguage("zh-CN");

                bool remoteDisconnected = false;
                bool viewerDisconnected = false;
                bool kvmDisconnected = false;
                var state = new TrayMenuSnapshot
                {
                    ActiveRemoteViewerName = "HOST-A",
                    ActiveRemoteControlledPeerName = "DESKTOP-D861L5L",
                    ActiveKvmPeerName = "DESKTOP-B",
                    TranslateHotkey = "Alt+D",
                    OnlineAirDropPeers = 2
                };
                var callbacks = new TrayMenuCallbacks
                {
                    OnDisconnectRemote = () => remoteDisconnected = true,
                    OnDisconnectRemoteViewer = () => viewerDisconnected = true,
                    OnDisconnectKvm = () => kvmDisconnected = true
                };

                var zhMenu = TrayContextMenuBuilder.Build(state, callbacks);
                Assert.Equal(5, zhMenu.Items.OfType<Separator>().Count());

                var zhItems = zhMenu.Items.OfType<MenuItem>().ToList();
                Assert.Equal(18, zhItems.Count);

                var remotePanel = Assert.IsType<StackPanel>(zhItems[0].Header);
                Assert.Single(remotePanel.Children.OfType<Ellipse>());
                Assert.Contains("HOST-A", Assert.Single(remotePanel.Children.OfType<TextBlock>()).Text);

                var viewerPanel = Assert.IsType<StackPanel>(zhItems[1].Header);
                Assert.Single(viewerPanel.Children.OfType<Ellipse>());
                Assert.Contains("DESKTOP-D861L5L", Assert.Single(viewerPanel.Children.OfType<TextBlock>()).Text);

                var kvmPanel = Assert.IsType<StackPanel>(zhItems[2].Header);
                Assert.Single(kvmPanel.Children.OfType<Ellipse>());
                Assert.Contains("DESKTOP-B", Assert.Single(kvmPanel.Children.OfType<TextBlock>()).Text);

                zhItems[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, zhItems[0]));
                zhItems[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, zhItems[1]));
                zhItems[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, zhItems[2]));
                Assert.True(remoteDisconnected);
                Assert.True(viewerDisconnected);
                Assert.True(kvmDisconnected);

                var zhAirDropItem = zhItems[7];
                Assert.Contains("2", zhAirDropItem.InputGestureText);

                // Rebuild after switching to en-US
                AppLocalization.SetLanguage("en-US");
                var enMenu = TrayContextMenuBuilder.Build(state, callbacks);
                var enItems = enMenu.Items.OfType<MenuItem>().ToList();
                var enRemoteText = Assert.Single(Assert.IsType<StackPanel>(enItems[0].Header).Children.OfType<TextBlock>()).Text;
                var enViewerText = Assert.Single(Assert.IsType<StackPanel>(enItems[1].Header).Children.OfType<TextBlock>()).Text;
                Assert.Equal(AppLocalization.F("Str_TrayDisconnectRemoteFmt", "HOST-A"), enRemoteText);
                Assert.Equal(AppLocalization.F("Str_TrayDisconnectViewerFmt", "DESKTOP-D861L5L"), enViewerText);
                Assert.Equal(AppLocalization.T("Str_TrayShowHide"), enItems[3].Header);
                Assert.Equal("Show / Hide", enItems[3].Header);
                Assert.Equal("Quit", enItems[17].Header);
            }
            finally
            {
                AppLocalization.SetLanguage(prevLang);
            }
        });
    }

    [Fact]
    public void Build_LockedShareScope_ShowsUnlockItemAndSwitchesGroup2Label()
    {
        RunOnSta(() =>
        {
            string prevLang = AppLocalization.CurrentLanguage;
            try
            {
                AppLocalization.SetLanguage("zh-CN");
                bool cleared = false;
                bool configured = false;
                var state = new TrayMenuSnapshot
                {
                    ActiveRemoteShareScopeLabel = "LabVIEW",
                    TranslateHotkey = "Alt×2"
                };
                var callbacks = new TrayMenuCallbacks
                {
                    OnClearRemoteShareScope = () => cleared = true,
                    OnConfigureRemoteShareScope = () => configured = true
                };

                var zhMenu = TrayContextMenuBuilder.Build(state, callbacks);
                Assert.Equal(5, zhMenu.Items.OfType<Separator>().Count());
                var zhItems = zhMenu.Items.OfType<MenuItem>().ToList();
                Assert.Equal(16, zhItems.Count);

                var unlockHeader = Assert.IsType<StackPanel>(zhItems[0].Header);
                Assert.Single(unlockHeader.Children.OfType<Ellipse>());
                Assert.Contains("LabVIEW", Assert.Single(unlockHeader.Children.OfType<TextBlock>()).Text);

                zhItems[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, zhItems[0]));
                Assert.True(cleared);

                var changeItem = zhItems[8];
                Assert.Equal(AppLocalization.T("Str_TrayChangeRemoteScope"), changeItem.Header);
                changeItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, changeItem));
                Assert.True(configured);

                AppLocalization.SetLanguage("en-US");
                var enMenu = TrayContextMenuBuilder.Build(state, callbacks);
                var enItems = enMenu.Items.OfType<MenuItem>().ToList();
                var enUnlockText = Assert.Single(Assert.IsType<StackPanel>(enItems[0].Header).Children.OfType<TextBlock>()).Text;
                Assert.Equal(AppLocalization.F("Str_TrayClearRemoteScopeFmt", "LabVIEW"), enUnlockText);
                Assert.Equal(AppLocalization.T("Str_TrayChangeRemoteScope"), enItems[8].Header);
            }
            finally
            {
                AppLocalization.SetLanguage(prevLang);
            }
        });
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw failure;
    }
}
