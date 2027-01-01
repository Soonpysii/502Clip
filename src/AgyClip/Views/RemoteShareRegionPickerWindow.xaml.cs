using System.Diagnostics;
using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services;
using AgyClip.Services.RemoteDesktop;
using Cursors = System.Windows.Input.Cursors;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;

namespace AgyClip.Views;

/// <summary>
/// Full-virtual-desktop interactive picker allowing the Host to lock Remote Desktop sharing
/// either to a custom screen rectangle or to a specific top-level software window.
/// Pure 2D overlays (zero DropShadowEffect, zero DragMove).
/// </summary>
public partial class RemoteShareRegionPickerWindow : Window
{
    private const double MinDragThresholdDip = 8.0;
    private const int MinSelectionPx = 64;

    private static bool _isOpen;
    public static event EventHandler<bool>? PickerOpenStateChanged;

    private readonly Win32ScreenCapture.CapturedDesktop _desktop;
    private readonly Rectangle _virtualBoundsPx;
    private readonly List<CandidateWindow> _candidates;
    private readonly DispatcherTimer _hintResetTimer;

    private bool _isDragging;
    private bool _isConfirming;
    private bool _confirmPrefersWindow;
    private WpfPoint _dragStartDip;
    private Rectangle _selectedRectRelPx;
    private CandidateWindow? _hoveredWindow;
    private CandidateWindow? _confirmWindow;
    private long _lastClickTickMs;
    private IntPtr _lastClickHwnd;
    private double _dpiScaleX = 1.0;
    private double _dpiScaleY = 1.0;

    public RemoteShareScope? SelectedScope { get; private set; }

    private sealed record CandidateWindow(
        IntPtr Hwnd,
        uint ProcessId,
        string ProcessName,
        string Title,
        Rectangle BoundsRelPx,
        Rectangle ScreenRectPx);

    public static async Task<bool> PickAndApplyAsync(
        RemoteDesktopService? remoteService,
        Window? windowToTemporarilyHide = null,
        Action<bool>? onModalStateChanged = null)
    {
        if (remoteService is null || _isOpen)
            return false;

        _isOpen = true;
        var hiddenWindows = new List<Window>();
        DpiScale initialDpi = new(1.0, 1.0);
        RemoteShareScope? picked = null;

        try
        {
            PickerOpenStateChanged?.Invoke(null, true);
            onModalStateChanged?.Invoke(true);
            if (windowToTemporarilyHide is not null)
            {
                try { initialDpi = VisualTreeHelper.GetDpi(windowToTemporarilyHide); } catch { }
            }

            // Temporarily hide ALL visible 502Clip windows so none appear in the frozen picker snapshot
            var app = System.Windows.Application.Current;
            if (app is not null)
            {
                foreach (Window w in app.Windows)
                {
                    if (w is RemoteDesktopViewerWindow or RemoteDesktopFullscreenBarWindow)
                        continue;
                    if (w.IsVisible)
                    {
                        hiddenWindows.Add(w);
                        w.Hide();
                    }
                }
            }
            if (windowToTemporarilyHide is not null && windowToTemporarilyHide.IsVisible && !hiddenWindows.Contains(windowToTemporarilyHide))
            {
                hiddenWindows.Add(windowToTemporarilyHide);
                windowToTemporarilyHide.Hide();
            }
            if (hiddenWindows.Count > 0)
                await Task.Delay(75);

            using var desktop = Win32ScreenCapture.CaptureVirtualDesktop();
            var snapSession = Win32WindowElementDetector.CaptureSessionSnapshot(desktop.VirtualBoundsPx, IntPtr.Zero);
            var picker = new RemoteShareRegionPickerWindow(desktop, snapSession, initialDpi);
            bool? result = picker.ShowDialog();
            if (result == true && picker.SelectedScope is not null)
                picked = picker.SelectedScope;
        }
        catch
        {
            picked = null;
        }
        finally
        {
            for (int i = 0; i < hiddenWindows.Count; i++)
            {
                try { hiddenWindows[i].Show(); } catch { }
            }
            onModalStateChanged?.Invoke(false);
            PickerOpenStateChanged?.Invoke(null, false);
            _isOpen = false;
        }

        if (picked is null)
            return false;

        remoteService.SetHostShareScope(picked);
        return true;
    }

    private RemoteShareRegionPickerWindow(
        Win32ScreenCapture.CapturedDesktop desktop,
        Win32WindowElementDetector.WindowSnapSession snapSession,
        DpiScale initialDpi)
    {
        InitializeComponent();
        _desktop = desktop;
        _virtualBoundsPx = desktop.VirtualBoundsPx;
        _candidates = BuildCandidateWindows(snapSession);

        DesktopImage.Source = desktop.FrozenSource;
        HintPillText.Text = AppLocalization.T("Str_Remote_ScopePickerHint");
        RepickBtn.Content = AppLocalization.T("Str_Remote_ScopePickerRepick");
        CancelBtn.Content = AppLocalization.T("Str_Cancel");
        Cursor = Cursors.Cross;

        _dpiScaleX = initialDpi.DpiScaleX > 0 ? initialDpi.DpiScaleX : 1.0;
        _dpiScaleY = initialDpi.DpiScaleY > 0 ? initialDpi.DpiScaleY : 1.0;
        Left = _virtualBoundsPx.Left / _dpiScaleX;
        Top = _virtualBoundsPx.Top / _dpiScaleY;
        Width = _virtualBoundsPx.Width / _dpiScaleX;
        Height = _virtualBoundsPx.Height / _dpiScaleY;

        _hintResetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
        _hintResetTimer.Tick += (_, _) =>
        {
            _hintResetTimer.Stop();
            HintPillText.Text = AppLocalization.T("Str_Remote_ScopePickerHint");
        };

        Loaded += OnLoaded;
        PreviewKeyDown += OnPreviewKeyDown;
        Closed += (_, _) => _hintResetTimer.Stop();
    }

    private static List<CandidateWindow> BuildCandidateWindows(Win32WindowElementDetector.WindowSnapSession snapSession)
    {
        uint selfPid = (uint)Process.GetCurrentProcess().Id;
        var list = new List<CandidateWindow>();
        var topWindows = snapSession.TopWindows;
        for (int i = 0; i < topWindows.Count; i++)
        {
            var entry = topWindows[i];
            if (entry.Hwnd == IntPtr.Zero || entry.ScreenClippedPx.Width < MinSelectionPx || entry.ScreenClippedPx.Height < MinSelectionPx)
                continue;
            if (!RemoteShareScopeHelper.TryDescribeWindow(entry.Hwnd, out uint pid, out string procName, out string title))
                continue;
            if (pid == selfPid)
                continue;

            list.Add(new CandidateWindow(entry.Hwnd, pid, procName, title, entry.BoundsRelPx, entry.ScreenClippedPx));
        }
        return list;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is not null)
        {
            var m = source.CompositionTarget.TransformToDevice;
            if (m.M11 > 0 && m.M22 > 0)
            {
                _dpiScaleX = m.M11;
                _dpiScaleY = m.M22;
                Left = _virtualBoundsPx.Left / _dpiScaleX;
                Top = _virtualBoundsPx.Top / _dpiScaleY;
                Width = _virtualBoundsPx.Width / _dpiScaleX;
                Height = _virtualBoundsPx.Height / _dpiScaleY;
            }
        }

        UpdateLayout();
        ResetToFullDim();
        Activate();
        Focus();
    }

    private double ScaleX => ActualWidth > 0 ? _virtualBoundsPx.Width / ActualWidth : _dpiScaleX;
    private double ScaleY => ActualHeight > 0 ? _virtualBoundsPx.Height / ActualHeight : _dpiScaleY;

    private Rectangle DipRectToRelPx(WpfRect dipRect)
    {
        double sx = ScaleX;
        double sy = ScaleY;
        int x = Math.Max(0, (int)Math.Round(dipRect.Left * sx));
        int y = Math.Max(0, (int)Math.Round(dipRect.Top * sy));
        int r = Math.Min(_virtualBoundsPx.Width, (int)Math.Round(dipRect.Right * sx));
        int b = Math.Min(_virtualBoundsPx.Height, (int)Math.Round(dipRect.Bottom * sy));
        return new Rectangle(x, y, Math.Max(0, r - x), Math.Max(0, b - y));
    }

    private WpfRect RelPxToDipRect(Rectangle px)
    {
        double sx = ScaleX;
        double sy = ScaleY;
        return new WpfRect(px.Left / sx, px.Top / sy, px.Width / sx, px.Height / sy);
    }

    private CandidateWindow? HitTestWindow(WpfPoint dipPos)
    {
        int rx = (int)Math.Round(dipPos.X * ScaleX);
        int ry = (int)Math.Round(dipPos.Y * ScaleY);
        for (int i = 0; i < _candidates.Count; i++)
        {
            if (_candidates[i].BoundsRelPx.Contains(rx, ry))
                return _candidates[i];
        }
        return null;
    }

    private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isConfirming)
        {
            if (_confirmPrefersWindow && _confirmWindow is not null && !ConfirmBar.IsMouseOver)
            {
                long now = Environment.TickCount;
                if (e.ClickCount >= 2 ||
                    (_confirmWindow.Hwnd == _lastClickHwnd && unchecked((uint)(now - (int)_lastClickTickMs)) <= 450))
                {
                    CommitLockedWindow(_confirmWindow);
                    e.Handled = true;
                }
            }
            return;
        }

        _dragStartDip = e.GetPosition(RootGrid);
        _isDragging = true;
        _hoveredWindow = HitTestWindow(_dragStartDip);
        RootGrid.CaptureMouse();
        e.Handled = true;
    }

    private void RootGrid_MouseMove(object sender, MouseEventArgs e)
    {
        if (_isConfirming)
            return;

        var pos = e.GetPosition(RootGrid);
        UpdateGuideLines(pos);

        if (_isDragging)
        {
            double dx = Math.Abs(pos.X - _dragStartDip.X);
            double dy = Math.Abs(pos.Y - _dragStartDip.Y);
            if (dx >= MinDragThresholdDip || dy >= MinDragThresholdDip)
            {
                var dragRect = new WpfRect(
                    Math.Min(_dragStartDip.X, pos.X),
                    Math.Min(_dragStartDip.Y, pos.Y),
                    dx,
                    dy);
                var px = DipRectToRelPx(dragRect);
                ShowSelectionVisual(px, $"{px.Width}×{px.Height}");
                return;
            }
        }

        _hoveredWindow = HitTestWindow(pos);
        if (_hoveredWindow is not null)
        {
            string label = $"{_hoveredWindow.ProcessName} · {_hoveredWindow.BoundsRelPx.Width}×{_hoveredWindow.BoundsRelPx.Height}";
            ShowSelectionVisual(_hoveredWindow.BoundsRelPx, label);
        }
        else
        {
            ResetToFullDim();
        }
    }

    private void RootGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging)
            return;

        _isDragging = false;
        RootGrid.ReleaseMouseCapture();
        var pos = e.GetPosition(RootGrid);
        double dx = Math.Abs(pos.X - _dragStartDip.X);
        double dy = Math.Abs(pos.Y - _dragStartDip.Y);

        if (dx >= MinDragThresholdDip || dy >= MinDragThresholdDip)
        {
            var dragRect = new WpfRect(
                Math.Min(_dragStartDip.X, pos.X),
                Math.Min(_dragStartDip.Y, pos.Y),
                dx,
                dy);
            var px = DipRectToRelPx(dragRect);
            if (px.Width < MinSelectionPx || px.Height < MinSelectionPx)
            {
                ShowTransientHint(AppLocalization.T("Str_Remote_ScopePickerTooSmall"));
                ResetToHover();
                return;
            }

            var centerDip = new WpfPoint(dragRect.Left + dragRect.Width / 2.0, dragRect.Top + dragRect.Height / 2.0);
            var centerWin = HitTestWindow(centerDip);
            EnterConfirmMode(px, centerWin, preferWindow: false);
            e.Handled = true;
            return;
        }

        // Single click on a hovered top-level window
        var hit = HitTestWindow(pos);
        if (hit is null)
        {
            ResetToHover();
            return;
        }

        long now = Environment.TickCount;
        if (hit.Hwnd == _lastClickHwnd && unchecked((uint)(now - (int)_lastClickTickMs)) <= 420)
        {
            CommitLockedWindow(hit);
            return;
        }
        _lastClickHwnd = hit.Hwnd;
        _lastClickTickMs = now;

        EnterConfirmMode(hit.BoundsRelPx, hit, preferWindow: true);
        e.Handled = true;
    }

    private void RootGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDragging)
        {
            _isDragging = false;
            RootGrid.ReleaseMouseCapture();
        }

        if (_isConfirming)
            ResetToHover();
        else
            CancelPicker();

        e.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_isConfirming) ResetToHover();
            else CancelPicker();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _isConfirming)
        {
            if (_confirmPrefersWindow && _confirmWindow is not null)
                CommitLockedWindow(_confirmWindow);
            else
                CommitFixedRegion(_selectedRectRelPx);
            e.Handled = true;
        }
    }

    private void EnterConfirmMode(Rectangle rectRelPx, CandidateWindow? candidateWindow, bool preferWindow)
    {
        _isConfirming = true;
        _selectedRectRelPx = rectRelPx;
        _confirmWindow = candidateWindow;
        _confirmPrefersWindow = preferWindow && candidateWindow is not null;

        GuideLineH.Visibility = Visibility.Collapsed;
        GuideLineV.Visibility = Visibility.Collapsed;
        HintPill.Visibility = Visibility.Collapsed;

        string badge = _confirmPrefersWindow && candidateWindow is not null
            ? $"{candidateWindow.ProcessName} · {rectRelPx.Width}×{rectRelPx.Height}"
            : $"{rectRelPx.Width}×{rectRelPx.Height}";
        ShowSelectionVisual(rectRelPx, badge);

        if (candidateWindow is not null)
        {
            ConfirmWindowBtn.Visibility = Visibility.Visible;
            if (preferWindow)
            {
                ConfirmWindowBtn.Content = AppLocalization.F("Str_Remote_ScopePickerConfirmWindowFmt", candidateWindow.ProcessName);
                ConfirmWindowBtn.Style = (Style)FindResource("PrimaryButtonStyle");
                ConfirmRegionBtn.Content = AppLocalization.T("Str_Remote_ScopePickerRegionOnly");
                ConfirmRegionBtn.Style = (Style)FindResource("SecondaryButtonStyle");
            }
            else
            {
                ConfirmRegionBtn.Content = AppLocalization.F("Str_Remote_ScopePickerConfirmRegionFmt", $"{rectRelPx.Width}×{rectRelPx.Height}");
                ConfirmRegionBtn.Style = (Style)FindResource("PrimaryButtonStyle");
                ConfirmWindowBtn.Content = AppLocalization.F("Str_Remote_ScopePickerSwitchToWindowFmt", candidateWindow.ProcessName);
                ConfirmWindowBtn.Style = (Style)FindResource("SecondaryButtonStyle");
            }
        }
        else
        {
            ConfirmWindowBtn.Visibility = Visibility.Collapsed;
            ConfirmRegionBtn.Content = AppLocalization.F("Str_Remote_ScopePickerConfirmRegionFmt", $"{rectRelPx.Width}×{rectRelPx.Height}");
            ConfirmRegionBtn.Style = (Style)FindResource("PrimaryButtonStyle");
        }

        ConfirmBar.Visibility = Visibility.Visible;
        ConfirmBar.UpdateLayout();
        PositionConfirmBar(RelPxToDipRect(rectRelPx));
    }

    private void PositionConfirmBar(WpfRect selDip)
    {
        double barW = ConfirmBar.ActualWidth > 0 ? ConfirmBar.ActualWidth : 340;
        double barH = ConfirmBar.ActualHeight > 0 ? ConfirmBar.ActualHeight : 42;
        double maxW = ActualWidth > 0 ? ActualWidth : Width;
        double maxH = ActualHeight > 0 ? ActualHeight : Height;

        double left = selDip.Right - barW;
        if (left < 12) left = 12;
        if (left + barW > maxW - 12) left = Math.Max(12, maxW - barW - 12);

        double top = selDip.Bottom + 10;
        if (top + barH > maxH - 12)
            top = selDip.Top - barH - 10;
        if (top < 12)
            top = Math.Max(12, selDip.Bottom - barH - 12);

        Canvas.SetLeft(ConfirmBar, left);
        Canvas.SetTop(ConfirmBar, top);
    }

    private void ShowSelectionVisual(Rectangle px, string badgeText)
    {
        var dip = RelPxToDipRect(px);
        double totalW = ActualWidth > 0 ? ActualWidth : Width;
        double totalH = ActualHeight > 0 ? ActualHeight : Height;

        Canvas.SetLeft(DimTop, 0);
        Canvas.SetTop(DimTop, 0);
        DimTop.Width = Math.Max(0, totalW);
        DimTop.Height = Math.Max(0, dip.Top);

        Canvas.SetLeft(DimBottom, 0);
        Canvas.SetTop(DimBottom, dip.Bottom);
        DimBottom.Width = Math.Max(0, totalW);
        DimBottom.Height = Math.Max(0, totalH - dip.Bottom);

        Canvas.SetLeft(DimLeft, 0);
        Canvas.SetTop(DimLeft, dip.Top);
        DimLeft.Width = Math.Max(0, dip.Left);
        DimLeft.Height = Math.Max(0, dip.Height);

        Canvas.SetLeft(DimRight, dip.Right);
        Canvas.SetTop(DimRight, dip.Top);
        DimRight.Width = Math.Max(0, totalW - dip.Right);
        DimRight.Height = Math.Max(0, dip.Height);

        Canvas.SetLeft(SelectionBorder, dip.Left);
        Canvas.SetTop(SelectionBorder, dip.Top);
        SelectionBorder.Width = Math.Max(1, dip.Width);
        SelectionBorder.Height = Math.Max(1, dip.Height);
        SelectionBorder.Visibility = Visibility.Visible;

        InfoBadgeText.Text = badgeText;
        InfoBadge.Visibility = Visibility.Visible;
        InfoBadge.UpdateLayout();
        double badgeY = dip.Top - (InfoBadge.ActualHeight > 0 ? InfoBadge.ActualHeight : 24) - 6;
        if (badgeY < 6) badgeY = dip.Top + 6;
        double badgeX = Math.Max(6, Math.Min(totalW - (InfoBadge.ActualWidth > 0 ? InfoBadge.ActualWidth : 120) - 6, dip.Left));
        Canvas.SetLeft(InfoBadge, badgeX);
        Canvas.SetTop(InfoBadge, badgeY);
    }

    private void UpdateGuideLines(WpfPoint pos)
    {
        double totalW = ActualWidth > 0 ? ActualWidth : Width;
        double totalH = ActualHeight > 0 ? ActualHeight : Height;
        GuideLineH.X2 = totalW;
        GuideLineV.Y2 = totalH;
        GuideTransformH.Y = pos.Y;
        GuideTransformV.X = pos.X;
        GuideLineH.Visibility = Visibility.Visible;
        GuideLineV.Visibility = Visibility.Visible;
    }

    private void ResetToFullDim()
    {
        double totalW = ActualWidth > 0 ? ActualWidth : Width;
        double totalH = ActualHeight > 0 ? ActualHeight : Height;
        Canvas.SetLeft(DimTop, 0);
        Canvas.SetTop(DimTop, 0);
        DimTop.Width = Math.Max(0, totalW);
        DimTop.Height = Math.Max(0, totalH);
        DimBottom.Width = 0; DimBottom.Height = 0;
        DimLeft.Width = 0; DimLeft.Height = 0;
        DimRight.Width = 0; DimRight.Height = 0;
        SelectionBorder.Visibility = Visibility.Collapsed;
        InfoBadge.Visibility = Visibility.Collapsed;
    }

    private void ResetToHover()
    {
        _isConfirming = false;
        _confirmWindow = null;
        _confirmPrefersWindow = false;
        ConfirmBar.Visibility = Visibility.Collapsed;
        HintPill.Visibility = Visibility.Visible;
        ResetToFullDim();
    }

    private void ShowTransientHint(string text)
    {
        HintPillText.Text = text;
        HintPill.Visibility = Visibility.Visible;
        _hintResetTimer.Stop();
        _hintResetTimer.Start();
    }

    private void ConfirmWindowBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_confirmWindow is not null)
            CommitLockedWindow(_confirmWindow);
    }

    private void ConfirmRegionBtn_Click(object sender, RoutedEventArgs e) =>
        CommitFixedRegion(_selectedRectRelPx);

    private void RepickBtn_Click(object sender, RoutedEventArgs e) => ResetToHover();

    private void CancelBtn_Click(object sender, RoutedEventArgs e) => CancelPicker();

    private void CommitFixedRegion(Rectangle relPx)
    {
        int screenLeft = _virtualBoundsPx.Left + relPx.Left;
        int screenTop = _virtualBoundsPx.Top + relPx.Top;
        SelectedScope = RemoteShareScope.ForFixedRegion(screenLeft, screenTop, relPx.Width, relPx.Height);
        DialogResult = true;
        Close();
    }

    private void CommitLockedWindow(CandidateWindow win)
    {
        var excludedSiblings = RemoteShareScopeHelper.CaptureExistingSiblingHwnds(win.Hwnd, win.ProcessId);
        SelectedScope = RemoteShareScope.ForLockedWindow(
            win.Hwnd.ToInt64(),
            win.ProcessId,
            win.ProcessName,
            win.Title,
            win.ScreenRectPx.Left,
            win.ScreenRectPx.Top,
            win.ScreenRectPx.Width,
            win.ScreenRectPx.Height,
            excludedSiblings);
        DialogResult = true;
        Close();
    }

    private void CancelPicker()
    {
        SelectedScope = null;
        DialogResult = false;
        Close();
    }
}
