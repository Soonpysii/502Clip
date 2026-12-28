using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Deep controller encapsulating Standard-mode screen-edge docking, one-click Compact-strip
/// single-pet edge auto-hide (highest priority over fullscreen memory), anti-lost edge rebound,
/// expand debounce, and smooth slide animations.
/// </summary>
public sealed class EdgeDockBehavior : IDisposable
{
    public const double OuterShadowMargin = 0.0;
    public const double PetCapsuleSize = 44.0;

    private readonly Window _window;
    private readonly IAppSettingsStore _settingsStore;
    private readonly Func<bool> _canDockAndAutoHide;
    private readonly Func<bool> _isInteractionBusy;
    private readonly Func<bool> _isCompactStripMode;
    private readonly FrameworkElement? _backdropElement;
    private readonly FrameworkElement? _shellElement;
    private readonly ScaleTransform? _shellScale;
    private readonly UIElement? _stripViewsElement;
    private readonly UIElement? _collapsedHandleElement;
    private readonly DispatcherTimer _expandTimer;
    private readonly DispatcherTimer _hoverPollTimer;

    private long _cursorLeftSinceTick;
    private int _petAnimGeneration;
    private int _posAnimGeneration;
    private int _opacityAnimGeneration;
    private DispatcherTimer? _startupSettleTimer;
    private bool _isDisposed;
    private bool _isPetTransitionRunning;
    private DockEdge _compactEdge = DockEdge.None;
    private bool _isPetCapsuleCollapsed;
    private bool _wasCompactPetDockActive;
    private double _compactExpandedWidth;
    private double _compactExpandedHeight;
    private double _compactExpandedLeft;
    private double _compactExpandedTop;

    public DockEdge CurrentEdge { get; private set; }
    public bool IsCollapsed { get; private set; }
    public bool IsPetCapsuleCollapsed => _isPetCapsuleCollapsed;

    public event EventHandler<(bool IsCollapsed, DockEdge Edge, bool IsPetCapsule)>? StateChanged;
    public event EventHandler? CompactPetDockExited;

    public EdgeDockBehavior(
        Window window,
        IAppSettingsStore settingsStore,
        Func<bool> canDockAndAutoHide,
        Func<bool> isInteractionBusy,
        Func<bool>? isCompactStripMode = null,
        FrameworkElement? backdropElement = null,
        FrameworkElement? shellElement = null,
        ScaleTransform? shellScale = null,
        UIElement? stripViewsElement = null,
        UIElement? collapsedHandleElement = null)
    {
        _window = window;
        _settingsStore = settingsStore;
        _canDockAndAutoHide = canDockAndAutoHide;
        _isInteractionBusy = isInteractionBusy;
        _isCompactStripMode = isCompactStripMode ?? (() => !canDockAndAutoHide());
        _backdropElement = backdropElement;
        _shellElement = shellElement;
        _shellScale = shellScale;
        _stripViewsElement = stripViewsElement;
        _collapsedHandleElement = collapsedHandleElement;
        CurrentEdge = settingsStore.Current.DefaultDockEdge;

        _expandTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(30, settingsStore.Current.ExpandDelayMs))
        };
        _expandTimer.Tick += (_, _) =>
        {
            _expandTimer.Stop();
            if (IsCollapsed && IsActiveDocking && IsCursorInsideWindow(marginPx: 12))
            {
                Expand(animate: true);
            }
        };

        _hoverPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _hoverPollTimer.Tick += OnHoverPollTick;

        _window.MouseEnter += (_, _) => OnMouseEnter();
        _window.DpiChanged += OnWindowDpiChanged;
        SystemEvents.DisplaySettingsChanged += OnSystemDisplayOrWorkAreaChanged;
        SystemEvents.UserPreferenceChanged += OnSystemUserPreferenceChanged;
    }

    private void OnWindowDpiChanged(object sender, System.Windows.DpiChangedEventArgs e) => ScheduleReclampDockedPosition();

    private void OnSystemDisplayOrWorkAreaChanged(object? sender, EventArgs e) => ScheduleReclampDockedPosition();

    private void OnSystemUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.Desktop)
            ScheduleReclampDockedPosition();
    }

    private void ScheduleReclampDockedPosition()
    {
        if (_isDisposed) return;
        _window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ReclampDockedPositionToWorkArea));
    }

    private void ReclampDockedPositionToWorkArea()
    {
        if (_isDisposed || !_window.IsLoaded || !_window.IsVisible || _isPetTransitionRunning || _isInteractionBusy())
            return;

        var dpi = VisualTreeHelper.GetDpi(_window);
        if (_isPetCapsuleCollapsed && IsCompactPetDocking)
        {
            var probe = new System.Windows.Point(_window.Left + _window.Width / 2, _window.Top + _window.Height / 2);
            var wa = EdgeDockController.GetWorkAreaDipForPoint(probe, dpi.DpiScaleX, dpi.DpiScaleY);
            var capsulePos = EdgeDockController.ComputePetCapsulePosition(
                _compactEdge, wa, new Rect(_window.Left, _window.Top, PetCapsuleSize, PetCapsuleSize), PetCapsuleSize);
            if (Math.Abs(capsulePos.X - _window.Left) > 0.5 ||
                Math.Abs(capsulePos.Y - _window.Top) > 0.5 ||
                Math.Abs(_window.Width - PetCapsuleSize) > 0.5 ||
                Math.Abs(_window.Height - PetCapsuleSize) > 0.5)
            {
                SetWindowBoundsImmediate(capsulePos.X, capsulePos.Y, PetCapsuleSize, PetCapsuleSize);
            }
        }
        else if (IsStandardDocking)
        {
            var probe = new System.Windows.Point(_window.Left + _window.Width / 2, _window.Top + _window.Height / 2);
            var wa = EdgeDockController.GetWorkAreaDipForPoint(probe, dpi.DpiScaleX, dpi.DpiScaleY);
            var target = EdgeDockController.ComputeTargetPosition(
                CurrentEdge, wa, new System.Windows.Size(_window.Width, _window.Height),
                _window.Left, _window.Top,
                Math.Max(14, _settingsStore.Current.EdgeStripThickness),
                IsCollapsed,
                OuterShadowMargin);
            if (Math.Abs(target.X - _window.Left) > 0.5 || Math.Abs(target.Y - _window.Top) > 0.5)
                AnimatePosition(target, animate: false);
        }
    }

    public void InitializeOnStartup(bool collapseImmediately)
    {
        SyncPolling(animateSnap: false, usePersistedPetAnchor: true, suppressStateNotify: collapseImmediately);
        if (collapseImmediately && IsCompactPetDocking)
            Collapse(animate: false);

        if (IsActiveDocking)
        {
            _startupSettleTimer?.Stop();
            _startupSettleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _startupSettleTimer.Tick += (_, _) =>
            {
                _startupSettleTimer?.Stop();
                ReclampDockedPositionToWorkArea();
            };
            _startupSettleTimer.Start();
        }
    }

    private bool IsStandardDocking => _canDockAndAutoHide() && CurrentEdge != DockEdge.None;
    private bool IsCompactPetDocking => _isCompactStripMode() && _settingsStore.Current.CompactStripAutoHideAsPet && _compactEdge != DockEdge.None;
    private bool IsActiveDocking => IsStandardDocking || IsCompactPetDocking;
    private DockEdge ActiveEdge => _isCompactStripMode() ? _compactEdge : CurrentEdge;

    public void SetEdge(DockEdge edge)
    {
        CurrentEdge = edge;
        NotifyStateChanged();
    }

    /// <summary>
    /// Cleanly exits any collapsed pet-capsule state and clears cached compact dimensions
    /// before switching display modes so Horizontal/Vertical dimensions never bleed across modes.
    /// </summary>
    public void ExitCollapsedStateForModeSwitch()
    {
        CancelPendingPetTransition();
        _posAnimGeneration++;
        _opacityAnimGeneration++;
        _window.BeginAnimation(Window.LeftProperty, null);
        _window.BeginAnimation(Window.TopProperty, null);
        _hoverPollTimer.Stop();
        _expandTimer.Stop();
        IsCollapsed = false;
        _isPetCapsuleCollapsed = false;
        _compactEdge = DockEdge.None;
        _compactExpandedWidth = 0;
        _compactExpandedHeight = 0;
        NotifyStateChanged();
    }

    public void EnableAutoCollapseAndDock()
    {
        if (!_canDockAndAutoHide())
            return;

        if (CurrentEdge == DockEdge.None)
        {
            CurrentEdge = DockEdge.Right;
            _settingsStore.Update(s => s.DefaultDockEdge = DockEdge.Right);
        }

        _cursorLeftSinceTick = 0;
        Collapse(animate: true);
        _hoverPollTimer.Start();
    }

    public void CollapseToPetEdgeImmediately()
    {
        if (_isDisposed || !_window.IsVisible || _isPetCapsuleCollapsed)
            return;

        _expandTimer.Stop();
        _hoverPollTimer.Stop();
        CancelPendingPetTransition();
        SyncPolling(animateSnap: false, usePersistedPetAnchor: true, suppressStateNotify: true);
        if (IsCompactPetDocking)
            Collapse(animate: false);
    }

    public void SyncPolling(bool animateSnap = true, bool usePersistedPetAnchor = false, bool suppressStateNotify = false)
    {
        if (_isCompactStripMode())
        {
            if (!_settingsStore.Current.CompactStripAutoHideAsPet)
            {
                bool exitedPetDock = _wasCompactPetDockActive;
                _wasCompactPetDockActive = false;

                if (_isPetCapsuleCollapsed)
                    Expand(animate: false);

                _compactEdge = DockEdge.None;
                _compactExpandedWidth = 0;
                _compactExpandedHeight = 0;
                _hoverPollTimer.Stop();
                IsCollapsed = false;
                _isPetCapsuleCollapsed = false;
                NotifyStateChanged();

                if (exitedPetDock)
                    CompactPetDockExited?.Invoke(this, EventArgs.Empty);
                return;
            }

            bool needsInitialSnap = !_wasCompactPetDockActive || _compactEdge == DockEdge.None;
            _wasCompactPetDockActive = true;

            // One-click instant edge dock: when toggled ON while floating, snap straight to nearest edge!
            if (!_isPetCapsuleCollapsed && _window.IsLoaded && needsInitialSnap)
            {
                var dpi = VisualTreeHelper.GetDpi(_window);
                var bounds = new Rect(_window.Left, _window.Top, _window.Width, _window.Height);
                Rect wa;
                double anchorLeft;
                double anchorTop;
                bool usedSavedAnchor = false;

                if (usePersistedPetAnchor && _settingsStore.Current.CompactPetDockEdge is DockEdge savedEdge and (DockEdge.Left or DockEdge.Right or DockEdge.Top))
                {
                    double? savedL = AppSettingsStore.SanitizeCoord(_settingsStore.Current.CompactPetDockLeft);
                    double? savedT = AppSettingsStore.SanitizeCoord(_settingsStore.Current.CompactPetDockTop);
                    anchorLeft = savedL ?? bounds.Left;
                    anchorTop = savedT ?? bounds.Top;
                    wa = EdgeDockController.GetWorkAreaDipForPoint(
                        new System.Windows.Point(anchorLeft + bounds.Width / 2, anchorTop + bounds.Height / 2),
                        dpi.DpiScaleX, dpi.DpiScaleY);
                    _compactEdge = savedEdge;
                    usedSavedAnchor = true;
                }
                else
                {
                    anchorLeft = bounds.Left;
                    anchorTop = bounds.Top;
                    wa = EdgeDockController.GetWorkAreaDipForPoint(
                        new System.Windows.Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2),
                        dpi.DpiScaleX, dpi.DpiScaleY);

                    var edge = EdgeDockController.DetectSnapEdge(bounds, wa, snapThreshold: 22.0);
                    if (edge == DockEdge.None)
                        edge = EdgeDockController.DetectNearestEdge(bounds, wa);

                    _compactEdge = edge;
                }

                var dockedPos = EdgeDockController.ComputeTargetPosition(
                    _compactEdge, wa, bounds.Size, anchorLeft, anchorTop,
                    stripThickness: 14, collapsed: false, outerShadowMargin: OuterShadowMargin);
                if (Math.Abs(dockedPos.X - _window.Left) > 0.5 || Math.Abs(dockedPos.Y - _window.Top) > 0.5)
                    AnimatePosition(dockedPos, animate: animateSnap, durationMs: 180);

                if (!usedSavedAnchor)
                    PersistCompactPetDockAnchor(_compactEdge, dockedPos.X, dockedPos.Y);
            }

            if (_compactEdge != DockEdge.None)
            {
                if (!_hoverPollTimer.IsEnabled)
                {
                    _cursorLeftSinceTick = 0;
                    _hoverPollTimer.Start();
                }
            }
            else
            {
                _hoverPollTimer.Stop();
            }

            if (!suppressStateNotify)
                NotifyStateChanged();
            return;
        }

        if (_isPetCapsuleCollapsed)
        {
            _isPetCapsuleCollapsed = false;
            IsCollapsed = false;
            _compactExpandedWidth = 0;
            _compactExpandedHeight = 0;
        }

        if (IsStandardDocking && _settingsStore.Current.AutoHideWhenDocked)
        {
            _cursorLeftSinceTick = 0;
            _hoverPollTimer.Start();
        }
        else
        {
            _hoverPollTimer.Stop();
            IsCollapsed = false;
            NotifyStateChanged();
        }
    }

    public void SnapAfterDrag()
    {
        var dpi = VisualTreeHelper.GetDpi(_window);
        var wa = Win32WindowStyles.GetCursorPos(out var cursorPx)
            ? EdgeDockController.GetWorkAreaDipForPhysicalPoint(cursorPx.X, cursorPx.Y, dpi.DpiScaleX, dpi.DpiScaleY)
            : EdgeDockController.GetWorkAreaDipForPoint(
                new System.Windows.Point(_window.Left + _window.Width / 2, _window.Top + _window.Height / 2),
                dpi.DpiScaleX, dpi.DpiScaleY);
        var bounds = new Rect(_window.Left, _window.Top, _window.Width, _window.Height);

        if (_isCompactStripMode())
        {
            bool autoHidePet = _settingsStore.Current.CompactStripAutoHideAsPet;
            System.Windows.Point target;

            if (autoHidePet)
            {
                var detectedEdge = EdgeDockController.DetectSnapEdge(bounds, wa, snapThreshold: 28.0);
                _compactEdge = detectedEdge != DockEdge.None
                    ? detectedEdge
                    : EdgeDockController.DetectNearestEdge(bounds, wa);

                target = EdgeDockController.ComputeTargetPosition(
                    _compactEdge, wa, bounds.Size, bounds.Left, bounds.Top,
                    stripThickness: 14, collapsed: false, outerShadowMargin: OuterShadowMargin);
                PersistCompactPetDockAnchor(_compactEdge, target.X, target.Y);
            }
            else
            {
                // Always rebound compact strips fully inside the visible work area so they never get lost off-edge
                target = EdgeDockController.ClampInsideWorkArea(bounds, wa);
                _compactEdge = DockEdge.None;
            }

            IsCollapsed = false;
            _isPetCapsuleCollapsed = false;
            if (Math.Abs(target.X - _window.Left) > 0.5 || Math.Abs(target.Y - _window.Top) > 0.5)
                AnimatePosition(target, animate: true, durationMs: 170);

            if (autoHidePet && _compactEdge != DockEdge.None)
            {
                _cursorLeftSinceTick = 0;
                _hoverPollTimer.Start();
            }
            else
            {
                _hoverPollTimer.Stop();
            }

            NotifyStateChanged();
            return;
        }

        if (!_canDockAndAutoHide())
        {
            IsCollapsed = false;
            _hoverPollTimer.Stop();
            NotifyStateChanged();
            return;
        }

        CurrentEdge = EdgeDockController.DetectSnapEdge(bounds, wa);
        _settingsStore.Update(s =>
        {
            s.DefaultDockEdge = CurrentEdge;
            if (CurrentEdge == DockEdge.None)
                s.AutoHideWhenDocked = false;
        });

        if (CurrentEdge != DockEdge.None)
        {
            var snapped = EdgeDockController.ComputeTargetPosition(
                CurrentEdge, wa, new System.Windows.Size(_window.Width, _window.Height),
                _window.Left, _window.Top,
                Math.Max(14, _settingsStore.Current.EdgeStripThickness),
                collapsed: false,
                outerShadowMargin: OuterShadowMargin);

            _window.Left = snapped.X;
            _window.Top = snapped.Y;
            IsCollapsed = false;
            SyncPolling();
        }
        else
        {
            IsCollapsed = false;
            _hoverPollTimer.Stop();
        }

        NotifyStateChanged();
    }

    public void Expand(bool animate)
    {
        CancelPendingPetTransition();
        if (!_window.IsVisible) _window.Show();

        if (_isPetCapsuleCollapsed)
        {
            double restoreW = _compactExpandedWidth >= 96 ? _compactExpandedWidth : _window.Width;
            double restoreH = _compactExpandedHeight >= 44 ? _compactExpandedHeight : _window.Height;

            var dpi = VisualTreeHelper.GetDpi(_window);
            var wa = EdgeDockController.GetWorkAreaDipForPoint(
                new System.Windows.Point(_window.Left + _window.Width / 2, _window.Top + _window.Height / 2),
                dpi.DpiScaleX, dpi.DpiScaleY);

            var target = _compactEdge != DockEdge.None
                ? EdgeDockController.ComputeTargetPosition(
                    _compactEdge, wa, new System.Windows.Size(restoreW, restoreH),
                    _compactExpandedLeft, _compactExpandedTop,
                    stripThickness: 14, collapsed: false, outerShadowMargin: OuterShadowMargin)
                : EdgeDockController.ClampInsideWorkArea(
                    new Rect(_compactExpandedLeft, _compactExpandedTop, restoreW, restoreH), wa);

            // Fluid reverse liquid-morph: allocate full window ONCE, morph backdrop 44x44 -> expanded size
            // while brightening backdrop opacity (WindowOpacity -> 1.0) and smoothly revealing strip content.
            _opacityAnimGeneration++;
            double collapsedOpacity = GetConfiguredCollapsedOpacity();
            SetWindowBoundsImmediate(target.X, target.Y, restoreW, restoreH);
            IsCollapsed = false;
            _isPetCapsuleCollapsed = false;
            StateChanged?.Invoke(this, (false, ActiveEdge, false));

            if (animate && _backdropElement is not null && _stripViewsElement is not null)
            {
                int gen = ++_petAnimGeneration;
                _isPetTransitionRunning = true;

                // Keep window opacity 1.0; align backdrop to the pet's exact corner at 44x44 & collapsedOpacity
                SetOpacityImmediate(_window, 1.0);
                AlignBackdropToPetCorner(_compactEdge);
                SetBackdropSizeImmediate(PetCapsuleSize, PetCapsuleSize);
                SetOpacityImmediate(_backdropElement, collapsedOpacity);
                SetOpacityImmediate(_stripViewsElement, 0.0);

                var morphDur = TimeSpan.FromMilliseconds(220);
                var morphEase = new QuinticEase { EasingMode = EasingMode.EaseOut };
                var wAnim = new DoubleAnimation(PetCapsuleSize, restoreW, morphDur) { EasingFunction = morphEase, FillBehavior = FillBehavior.HoldEnd };
                var hAnim = new DoubleAnimation(PetCapsuleSize, restoreH, morphDur) { EasingFunction = morphEase, FillBehavior = FillBehavior.HoldEnd };
                var bgOpAnim = new DoubleAnimation(collapsedOpacity, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.HoldEnd };
                var contentOpAnim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180))
                {
                    BeginTime = TimeSpan.FromMilliseconds(70),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.HoldEnd
                };

                bgOpAnim.Completed += (_, _) =>
                {
                    if (gen != _petAnimGeneration) return;
                    _isPetTransitionRunning = false;
                    ResetBackdropToFullStretch(targetOpacity: 1.0);
                    SetOpacityImmediate(_stripViewsElement, 1.0);
                };

                _backdropElement.BeginAnimation(FrameworkElement.WidthProperty, wAnim);
                _backdropElement.BeginAnimation(FrameworkElement.HeightProperty, hAnim);
                _backdropElement.BeginAnimation(UIElement.OpacityProperty, bgOpAnim);
                _stripViewsElement.BeginAnimation(UIElement.OpacityProperty, contentOpAnim);
            }
            else
            {
                ResetBackdropToFullStretch(targetOpacity: 1.0);
                if (_stripViewsElement is not null) SetOpacityImmediate(_stripViewsElement, 1.0);
                SetOpacityImmediate(_window, 1.0);
            }

            _cursorLeftSinceTick = 0;
            if (IsCompactPetDocking)
                _hoverPollTimer.Start();
            return;
        }

        if (!IsStandardDocking)
        {
            IsCollapsed = false;
            NotifyStateChanged();
            return;
        }

        var stdDpi = VisualTreeHelper.GetDpi(_window);
        var stdWa = EdgeDockController.GetWorkAreaDipForPoint(
            new System.Windows.Point(_window.Left + _window.Width / 2, _window.Top + _window.Height / 2),
            stdDpi.DpiScaleX, stdDpi.DpiScaleY);

        var stdTarget = EdgeDockController.ComputeTargetPosition(
            CurrentEdge, stdWa, new System.Windows.Size(_window.Width, _window.Height),
            _window.Left, _window.Top,
            Math.Max(14, _settingsStore.Current.EdgeStripThickness),
            collapsed: false,
            outerShadowMargin: OuterShadowMargin);

        IsCollapsed = false;
        NotifyStateChanged();
        AnimatePosition(stdTarget, animate);
        _cursorLeftSinceTick = 0;

        if (_settingsStore.Current.AutoHideWhenDocked)
            _hoverPollTimer.Start();
    }

    public void Collapse(bool animate)
    {
        if (IsCompactPetDocking)
        {
            if (_isPetCapsuleCollapsed || _isPetTransitionRunning) return;
            if (_window.Width < 90 && _window.Height < 90) return;

            var dpi = VisualTreeHelper.GetDpi(_window);
            var bounds = new Rect(_window.Left, _window.Top, _window.Width, _window.Height);
            var wa = EdgeDockController.GetWorkAreaDipForPoint(
                new System.Windows.Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2),
                dpi.DpiScaleX, dpi.DpiScaleY);

            _compactExpandedWidth = _window.Width;
            _compactExpandedHeight = _window.Height;
            _compactExpandedLeft = _window.Left;
            _compactExpandedTop = _window.Top;

            var capsulePos = EdgeDockController.ComputePetCapsulePosition(_compactEdge, wa, bounds, PetCapsuleSize);
            double collapsedOpacity = GetConfiguredCollapsedOpacity();

            if (!animate || _backdropElement is null || _stripViewsElement is null)
            {
                CommitPetCollapse(capsulePos, collapsedOpacity, animatePetFadeIn: false);
                return;
            }

            // Stage 1 (300ms): Smoothly glide the ENTIRE window's backdrop opacity from 1.0 -> collapsedOpacity
            // (matching the collapsed pet background state) while gently dissolving the strip items to 0.
            // Stage 2 (220ms): Shrink ONLY the child ShellBackdrop Border (no layered-window resize!) smoothly
            // down to 44x44 right into the pet's corner, then atomically commit the 44x44 window with ZERO flash.
            int gen = ++_petAnimGeneration;
            _isPetTransitionRunning = true;

            var stage1Dur = TimeSpan.FromMilliseconds(300);
            var stage1Ease = new SineEase { EasingMode = EasingMode.EaseInOut };

            var bgFadeToCollapsed = new DoubleAnimation(_backdropElement.Opacity, collapsedOpacity, stage1Dur)
            {
                EasingFunction = stage1Ease,
                FillBehavior = FillBehavior.HoldEnd
            };
            var contentFadeOut = new DoubleAnimation(_stripViewsElement.Opacity, 0.0, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = stage1Ease,
                FillBehavior = FillBehavior.HoldEnd
            };

            bgFadeToCollapsed.Completed += (_, _) =>
            {
                if (gen != _petAnimGeneration || _isPetCapsuleCollapsed || !IsCompactPetDocking || _isInteractionBusy())
                {
                    RestoreExpandedVisualsAfterCancel();
                    return;
                }

                // Lock backdrop at exact collapsedOpacity and smoothly morph its size -> 44x44 toward the pet corner
                SetOpacityImmediate(_backdropElement, collapsedOpacity);
                SetOpacityImmediate(_stripViewsElement, 0.0);
                AlignBackdropToPetCorner(_compactEdge);

                double curW = _window.Width;
                double curH = _window.Height;
                SetBackdropSizeImmediate(curW, curH);

                var stage2Dur = TimeSpan.FromMilliseconds(220);
                var stage2Ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
                var shrinkW = new DoubleAnimation(curW, PetCapsuleSize, stage2Dur) { EasingFunction = stage2Ease, FillBehavior = FillBehavior.HoldEnd };
                var shrinkH = new DoubleAnimation(curH, PetCapsuleSize, stage2Dur) { EasingFunction = stage2Ease, FillBehavior = FillBehavior.HoldEnd };

                shrinkH.Completed += (_, _) =>
                {
                    if (gen != _petAnimGeneration || _isPetCapsuleCollapsed || !IsCompactPetDocking || _isInteractionBusy())
                    {
                        RestoreExpandedVisualsAfterCancel();
                        return;
                    }
                    CommitPetCollapse(capsulePos, collapsedOpacity, animatePetFadeIn: true);
                };

                _backdropElement.BeginAnimation(FrameworkElement.WidthProperty, shrinkW);
                _backdropElement.BeginAnimation(FrameworkElement.HeightProperty, shrinkH);
            };

            _backdropElement.BeginAnimation(UIElement.OpacityProperty, bgFadeToCollapsed);
            _stripViewsElement.BeginAnimation(UIElement.OpacityProperty, contentFadeOut);
            return;
        }

        if (!IsStandardDocking || !_settingsStore.Current.AutoHideWhenDocked)
            return;

        var stdDpi = VisualTreeHelper.GetDpi(_window);
        var stdWa = EdgeDockController.GetWorkAreaDipForPoint(
            new System.Windows.Point(_window.Left + _window.Width / 2, _window.Top + _window.Height / 2),
            stdDpi.DpiScaleX, stdDpi.DpiScaleY);

        var stdTarget = EdgeDockController.ComputeTargetPosition(
            CurrentEdge, stdWa, new System.Windows.Size(_window.Width, _window.Height),
            _window.Left, _window.Top,
            Math.Max(14, _settingsStore.Current.EdgeStripThickness),
            collapsed: true,
            outerShadowMargin: OuterShadowMargin);

        IsCollapsed = true;
        NotifyStateChanged();
        AnimatePosition(stdTarget, animate);
    }

    public void ToggleVisibilityOrCollapse()
    {
        if (!_window.IsVisible)
        {
            _window.Show();
            Expand(animate: true);
            return;
        }

        if (IsActiveDocking)
        {
            if (IsCollapsed)
                Expand(animate: true);
            else if (IsCompactPetDocking || _settingsStore.Current.AutoHideWhenDocked)
                Collapse(animate: true);
            else
                _window.Hide();
        }
        else
        {
            _window.Hide();
        }
    }

    private void OnMouseEnter()
    {
        _cursorLeftSinceTick = 0;
        if (!IsCollapsed && _isPetTransitionRunning)
            RestoreExpandedVisualsAfterCancel();
        if (IsCollapsed && IsActiveDocking)
        {
            _expandTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(30, _settingsStore.Current.ExpandDelayMs));
            _expandTimer.Stop();
            _expandTimer.Start();
        }
    }

    private void OnHoverPollTick(object? sender, EventArgs e)
    {
        bool autoHideEnabled = IsCompactPetDocking || (IsStandardDocking && _settingsStore.Current.AutoHideWhenDocked);
        if (!_window.IsVisible || !autoHideEnabled || IsCollapsed || _isInteractionBusy())
        {
            _cursorLeftSinceTick = 0;
            return;
        }

        if (IsCursorInsideWindow(marginPx: 8))
        {
            _cursorLeftSinceTick = 0;
            return;
        }

        long now = Net48Compat.TickCount64;
        if (_cursorLeftSinceTick == 0)
        {
            _cursorLeftSinceTick = now;
            return;
        }

        int requiredDelayMs = IsCompactPetDocking
            ? Math.Max(1100, _settingsStore.Current.CollapseDelayMs)
            : Math.Max(100, _settingsStore.Current.CollapseDelayMs);
        if (now - _cursorLeftSinceTick >= requiredDelayMs)
        {
            _cursorLeftSinceTick = 0;
            Collapse(animate: true);
        }
    }

    private bool IsCursorInsideWindow(int marginPx)
    {
        if (!_window.IsVisible || !Win32WindowStyles.GetCursorPos(out var pt))
            return false;

        var hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd != IntPtr.Zero && Win32WindowStyles.GetWindowRect(hwnd, out var rc))
        {
            return pt.X >= rc.Left - marginPx &&
                   pt.X <= rc.Right + marginPx &&
                   pt.Y >= rc.Top - marginPx &&
                   pt.Y <= rc.Bottom + marginPx;
        }

        var dpi = VisualTreeHelper.GetDpi(_window);
        double leftPx = _window.Left * dpi.DpiScaleX;
        double topPx = _window.Top * dpi.DpiScaleY;
        double rightPx = (_window.Left + _window.Width) * dpi.DpiScaleX;
        double bottomPx = (_window.Top + _window.Height) * dpi.DpiScaleY;

        return pt.X >= leftPx - marginPx &&
               pt.X <= rightPx + marginPx &&
               pt.Y >= topPx - marginPx &&
               pt.Y <= bottomPx + marginPx;
    }

    private void CommitPetCollapse(System.Windows.Point capsulePos, double collapsedOpacity, bool animatePetFadeIn)
    {
        _isPetTransitionRunning = false;
        _opacityAnimGeneration++;

        // Hide strip views & show pet capsule FIRST, then restore StripViewsLayer opacity & swap window to 44x44
        // while ShellBackdrop stays locked at exact collapsedOpacity (100% pixel-identical across the swap, zero flash!).
        IsCollapsed = true;
        _isPetCapsuleCollapsed = true;
        StateChanged?.Invoke(this, (true, ActiveEdge, true));
        ResetBackdropToFullStretch(targetOpacity: collapsedOpacity);
        SetWindowBoundsImmediate(capsulePos.X, capsulePos.Y, PetCapsuleSize, PetCapsuleSize);
        if (_stripViewsElement is not null) SetOpacityImmediate(_stripViewsElement, 1.0);
        SetOpacityImmediate(_window, 1.0);

        if (_collapsedHandleElement is not null)
        {
            if (animatePetFadeIn)
            {
                int petGen = _petAnimGeneration;
                SetOpacityImmediate(_collapsedHandleElement, 0.0);
                var petIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.HoldEnd
                };
                petIn.Completed += (_, _) => { if (petGen == _petAnimGeneration) SetOpacityImmediate(_collapsedHandleElement, 1.0); };
                _collapsedHandleElement.BeginAnimation(UIElement.OpacityProperty, petIn);
            }
            else
            {
                SetOpacityImmediate(_collapsedHandleElement, 1.0);
            }
        }
    }

    private void CancelPendingPetTransition()
    {
        _petAnimGeneration++;
        _opacityAnimGeneration++;
        _isPetTransitionRunning = false;
        RestoreShellTransformImmediate();
        ResetBackdropToFullStretch(targetOpacity: _isPetCapsuleCollapsed ? GetConfiguredCollapsedOpacity() : 1.0);
        if (_stripViewsElement is not null) SetOpacityImmediate(_stripViewsElement, 1.0);
        if (_collapsedHandleElement is not null) SetOpacityImmediate(_collapsedHandleElement, 1.0);
    }

    private void RestoreExpandedVisualsAfterCancel()
    {
        _petAnimGeneration++;
        _opacityAnimGeneration++;
        _isPetTransitionRunning = false;
        RestoreShellTransformImmediate();
        ResetBackdropToFullStretch(targetOpacity: 1.0);
        if (_stripViewsElement is not null) SetOpacityImmediate(_stripViewsElement, 1.0);
        if (_collapsedHandleElement is not null) SetOpacityImmediate(_collapsedHandleElement, 1.0);
    }

    private void AlignBackdropToPetCorner(DockEdge edge)
    {
        if (_backdropElement is null) return;
        _backdropElement.HorizontalAlignment = edge == DockEdge.Right
            ? System.Windows.HorizontalAlignment.Right
            : System.Windows.HorizontalAlignment.Left;
        _backdropElement.VerticalAlignment = VerticalAlignment.Top;
    }

    private void SetBackdropSizeImmediate(double width, double height)
    {
        if (_backdropElement is null) return;
        _backdropElement.Width = width;
        _backdropElement.Height = height;
        _backdropElement.BeginAnimation(FrameworkElement.WidthProperty, null);
        _backdropElement.BeginAnimation(FrameworkElement.HeightProperty, null);
    }

    private void ResetBackdropToFullStretch(double targetOpacity)
    {
        if (_backdropElement is null) return;
        _backdropElement.Width = double.NaN;
        _backdropElement.Height = double.NaN;
        _backdropElement.BeginAnimation(FrameworkElement.WidthProperty, null);
        _backdropElement.BeginAnimation(FrameworkElement.HeightProperty, null);
        _backdropElement.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
        _backdropElement.VerticalAlignment = VerticalAlignment.Stretch;
        SetOpacityImmediate(_backdropElement, targetOpacity);
    }

    private static void SetOpacityImmediate(UIElement element, double value)
    {
        element.Opacity = value;
        element.BeginAnimation(UIElement.OpacityProperty, null);
    }

    private double GetConfiguredCollapsedOpacity() =>
        Net48Compat.Clamp(_settingsStore.Current.WindowOpacity, 0.05, 1.0);

    private void RestoreShellTransformImmediate()
    {
        if (_shellElement is not null)
        {
            _shellElement.Opacity = 1.0;
            _shellElement.BeginAnimation(UIElement.OpacityProperty, null);
        }
        if (_shellScale is not null)
        {
            _shellScale.ScaleX = 1.0;
            _shellScale.ScaleY = 1.0;
            _shellScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _shellScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        }
    }

    private void PersistCompactPetDockAnchor(DockEdge edge, double left, double top)
    {
        if (edge is not (DockEdge.Left or DockEdge.Right or DockEdge.Top))
            return;

        var s = _settingsStore.Current;
        if (s.CompactPetDockEdge == edge &&
            s.CompactPetDockLeft.HasValue && Math.Abs(s.CompactPetDockLeft.Value - left) < 0.5 &&
            s.CompactPetDockTop.HasValue && Math.Abs(s.CompactPetDockTop.Value - top) < 0.5)
        {
            return;
        }

        _settingsStore.Update(cfg =>
        {
            cfg.CompactPetDockEdge = edge;
            cfg.CompactPetDockLeft = left;
            cfg.CompactPetDockTop = top;
        });
    }

    private void SetWindowBoundsImmediate(double left, double top, double width, double height)
    {
        _posAnimGeneration++;
        _window.BeginAnimation(Window.LeftProperty, null);
        _window.BeginAnimation(Window.TopProperty, null);
        _window.BeginAnimation(Window.WidthProperty, null);
        _window.BeginAnimation(Window.HeightProperty, null);
        _window.Left = left;
        _window.Top = top;
        _window.Width = width;
        _window.Height = height;
    }

    private void AnimatePosition(System.Windows.Point target, bool animate, int durationMs = 240)
    {
        int gen = ++_posAnimGeneration;
        _window.BeginAnimation(Window.LeftProperty, null);
        _window.BeginAnimation(Window.TopProperty, null);

        if (!animate)
        {
            _window.Left = target.X;
            _window.Top = target.Y;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(durationMs);
        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };

        if (Math.Abs(_window.Left - target.X) > 0.5)
        {
            var animX = new DoubleAnimation(_window.Left, target.X, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            };
            animX.Completed += (_, _) => { if (gen == _posAnimGeneration) _window.Left = target.X; };
            _window.BeginAnimation(Window.LeftProperty, animX);
        }
        else
        {
            _window.Left = target.X;
        }

        if (Math.Abs(_window.Top - target.Y) > 0.5)
        {
            var animY = new DoubleAnimation(_window.Top, target.Y, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            };
            animY.Completed += (_, _) => { if (gen == _posAnimGeneration) _window.Top = target.Y; };
            _window.BeginAnimation(Window.TopProperty, animY);
        }
        else
        {
            _window.Top = target.Y;
        }
    }

    private void NotifyStateChanged()
    {
        bool collapsed = IsCollapsed && IsActiveDocking;
        bool petCapsule = collapsed && _isPetCapsuleCollapsed;
        ApplyCollapsedOpacity(collapsed && !petCapsule, petCapsule);
        StateChanged?.Invoke(this, (collapsed, ActiveEdge, petCapsule));
    }

    public void SyncOpacity()
    {
        bool collapsed = IsCollapsed && IsActiveDocking;
        bool petCapsule = collapsed && _isPetCapsuleCollapsed;
        ApplyCollapsedOpacity(collapsed && !petCapsule, petCapsule);
    }

    private void ApplyCollapsedOpacity(bool standardCollapsed, bool petCapsuleCollapsed)
    {
        if (_isPetTransitionRunning) return;
        double configured = GetConfiguredCollapsedOpacity();
        int opGen = ++_opacityAnimGeneration;

        double targetWindowOpacity = standardCollapsed ? configured : 1.0;
        if (Math.Abs(_window.Opacity - targetWindowOpacity) >= 0.01)
        {
            var anim = new DoubleAnimation(targetWindowOpacity, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd
            };
            anim.Completed += (_, _) => { if (opGen == _opacityAnimGeneration) SetOpacityImmediate(_window, targetWindowOpacity); };
            _window.BeginAnimation(UIElement.OpacityProperty, anim);
        }

        if (_backdropElement is not null)
        {
            double targetBackdropOpacity = petCapsuleCollapsed ? configured : 1.0;
            if (Math.Abs(_backdropElement.Opacity - targetBackdropOpacity) >= 0.01)
            {
                var anim = new DoubleAnimation(targetBackdropOpacity, TimeSpan.FromMilliseconds(160))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.HoldEnd
                };
                anim.Completed += (_, _) => { if (opGen == _opacityAnimGeneration) SetOpacityImmediate(_backdropElement, targetBackdropOpacity); };
                _backdropElement.BeginAnimation(UIElement.OpacityProperty, anim);
            }
        }
    }

    public void Dispose()
    {
        _isDisposed = true;
        _startupSettleTimer?.Stop();
        _expandTimer.Stop();
        _hoverPollTimer.Stop();
        _window.DpiChanged -= OnWindowDpiChanged;
        SystemEvents.DisplaySettingsChanged -= OnSystemDisplayOrWorkAreaChanged;
        SystemEvents.UserPreferenceChanged -= OnSystemUserPreferenceChanged;
    }
}
