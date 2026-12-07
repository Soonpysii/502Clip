using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Native;
using Cursors = System.Windows.Input.Cursors;
using UserControl = System.Windows.Controls.UserControl;

namespace AgyClip.Views.Controls;

public enum GripPetGlowKind
{
    FeedStep = 0,
    FeedSatisfied = 1,
    PetStep = 2,
    PetSatisfied = 3
}

/// <summary>
/// Lightweight multi-state activity bus so 502Clip interactions trigger dedicated desktop pet animations:
/// Idle (hover/active), React (copy/paste/save/screenshot/favorite), Drag (dragging strip),
/// Feed (click pet), Pet (scroll wheel on pet), Sleep (10s idle -> static 0% CPU), and Hungry (30m no interaction -> static sad pose).
/// Also tracks cumulative feeding/petting satisfaction thresholds for the Apple Intelligence-style edge glow.
/// </summary>
public static class GripPetActivityBus
{
    public const long HungryThresholdMs = 30L * 60L * 1000L; // 30 minutes
    public const int FeedSatisfiedThreshold = 3;
    public const long FeedWindowMs = 12_000;
    public const int PetSatisfiedThreshold = 6;
    public const long PetWindowMs = 8_000;
    public const long PetStepDebounceMs = 95;

    private static readonly object SatisfactionLock = new();
    private static long _lastInteractionUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static int _feedCount;
    private static long _lastFeedUtcMs;
    private static int _petCount;
    private static long _lastPetUtcMs;

    public static long LastInteractionUtcMs => System.Threading.Interlocked.Read(ref _lastInteractionUtcMs);

    public static event Action<GripPetState>? StateTriggered;
    public static event Action<bool>? DragStateChanged;
    public static event Action<GripPetGlowKind>? GlowTriggered;

    public static void Pulse() => WakeIdle();
    public static void WakeIdle() => StateTriggered?.Invoke(GripPetState.Idle);

    public static void PulseReact()
    {
        MarkInteractionNow();
        StateTriggered?.Invoke(GripPetState.React);
    }

    public static void PulseFeed()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        MarkInteractionAt(now);
        var glow = RecordFeedProgress(now);
        StateTriggered?.Invoke(GripPetState.Feed);
        GlowTriggered?.Invoke(glow);
    }

    public static void PulsePet()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        MarkInteractionAt(now);
        var glow = RecordPetProgress(now);
        StateTriggered?.Invoke(GripPetState.Pet);
        if (glow.HasValue)
            GlowTriggered?.Invoke(glow.Value);
    }

    public static void SetDragging(bool isDragging)
    {
        if (isDragging) MarkInteractionNow();
        DragStateChanged?.Invoke(isDragging);
    }

    public static void MarkInteractionNow() =>
        MarkInteractionAt(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private static void MarkInteractionAt(long nowUtcMs) =>
        System.Threading.Interlocked.Exchange(ref _lastInteractionUtcMs, nowUtcMs);

    public static bool IsHungryAt(long nowUtcMs) =>
        (nowUtcMs - LastInteractionUtcMs) >= HungryThresholdMs;

    public static GripPetGlowKind RecordFeedProgress(long nowUtcMs)
    {
        lock (SatisfactionLock)
        {
            if (nowUtcMs - _lastFeedUtcMs > FeedWindowMs)
                _feedCount = 0;

            _lastFeedUtcMs = nowUtcMs;
            _feedCount++;
            if (_feedCount >= FeedSatisfiedThreshold)
            {
                _feedCount = 0;
                return GripPetGlowKind.FeedSatisfied;
            }
            return GripPetGlowKind.FeedStep;
        }
    }

    public static GripPetGlowKind? RecordPetProgress(long nowUtcMs)
    {
        lock (SatisfactionLock)
        {
            if (_lastPetUtcMs > 0 && (nowUtcMs - _lastPetUtcMs) < PetStepDebounceMs)
                return null;

            if (nowUtcMs - _lastPetUtcMs > PetWindowMs)
                _petCount = 0;

            _lastPetUtcMs = nowUtcMs;
            _petCount++;
            if (_petCount >= PetSatisfiedThreshold)
            {
                _petCount = 0;
                return GripPetGlowKind.PetSatisfied;
            }
            return GripPetGlowKind.PetStep;
        }
    }

    public static void ResetSatisfactionProgress()
    {
        lock (SatisfactionLock)
        {
            _feedCount = 0;
            _lastFeedUtcMs = 0;
            _petCount = 0;
            _lastPetUtcMs = 0;
        }
    }
}

/// <summary>
/// High-clarity 7-state animated desktop-pet control supporting 32x32/16x16 pixel art, SVG paths,
/// and single/multi-state GIF/PNG images with click-to-feed, wheel-to-pet, 10s sleep, 30m hungry mood,
/// and a subtle translucent dot cursor that never blocks the sprite.
/// </summary>
public partial class GripPetControl : UserControl
{
    private const long IdleSleepMs = 10_000;
    private const long ReactDurationMs = 2_200;
    private const long FeedDurationMs = 2_600;
    private const long PetDurationMs = 2_400;

    public static readonly DependencyProperty PetProperty = DependencyProperty.Register(
        nameof(Pet),
        typeof(GripPetDefinition),
        typeof(GripPetControl),
        new PropertyMetadata(null, OnPetChanged));

    public static readonly DependencyProperty IsHorizontalGripProperty = DependencyProperty.Register(
        nameof(IsHorizontalGrip),
        typeof(bool),
        typeof(GripPetControl),
        new PropertyMetadata(false, OnAppearanceChanged));

    public static readonly DependencyProperty PetSizeProperty = DependencyProperty.Register(
        nameof(PetSize),
        typeof(double),
        typeof(GripPetControl),
        new PropertyMetadata(24.0, OnAppearanceChanged));

    public static readonly DependencyProperty AlwaysAnimateProperty = DependencyProperty.Register(
        nameof(AlwaysAnimate),
        typeof(bool),
        typeof(GripPetControl),
        new PropertyMetadata(false, OnAppearanceChanged));

    public static readonly DependencyProperty PreviewStateProperty = DependencyProperty.Register(
        nameof(PreviewState),
        typeof(GripPetState?),
        typeof(GripPetControl),
        new PropertyMetadata(null, OnPreviewStateChanged));

    public static readonly DependencyProperty PetLevelProperty = DependencyProperty.Register(
        nameof(PetLevel),
        typeof(int),
        typeof(GripPetControl),
        new PropertyMetadata(0, OnPetLevelChanged));

    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _hungerTimer;
    private readonly DispatcherTimer _levelHideTimer;
    private GripPetRenderedStateSet _stateSet = GripPetRenderedStateSet.Empty;
    private IReadOnlyList<GripPetRenderedFrame> _activeFrames = Array.Empty<GripPetRenderedFrame>();
    private GripPetState _currentState = GripPetState.Idle;
    private int _frameIndex;
    private double _bounceAmp;
    private long _lastActivityUtcMs;
    private long _reactUntilUtcMs;
    private long _feedUntilUtcMs;
    private long _petUntilUtcMs;
    private bool _isDragging;

    public GripPetDefinition? Pet
    {
        get => (GripPetDefinition?)GetValue(PetProperty);
        set => SetValue(PetProperty, value);
    }

    public bool IsHorizontalGrip
    {
        get => (bool)GetValue(IsHorizontalGripProperty);
        set => SetValue(IsHorizontalGripProperty, value);
    }

    public double PetSize
    {
        get => (double)GetValue(PetSizeProperty);
        set => SetValue(PetSizeProperty, value);
    }

    public bool AlwaysAnimate
    {
        get => (bool)GetValue(AlwaysAnimateProperty);
        set => SetValue(AlwaysAnimateProperty, value);
    }

    public GripPetState? PreviewState
    {
        get => (GripPetState?)GetValue(PreviewStateProperty);
        set => SetValue(PreviewStateProperty, value);
    }

    public int PetLevel
    {
        get => (int)GetValue(PetLevelProperty);
        set => SetValue(PetLevelProperty, value);
    }

    public GripPetControl()
    {
        InitializeComponent();
        _timer = new DispatcherTimer(DispatcherPriority.Render);
        _timer.Tick += OnFrameTick;

        _hungerTimer = new DispatcherTimer(DispatcherPriority.Background);
        _hungerTimer.Tick += (_, _) =>
        {
            _hungerTimer.Stop();
            SyncStateAndPlayback(forceResetFrame: false);
        };

        _levelHideTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(1200)
        };
        _levelHideTimer.Tick += (_, _) =>
        {
            _levelHideTimer.Stop();
            if (!IsMouseOver)
                FadeOutAndHideLevelHoverBadge();
        };

        _lastActivityUtcMs = NowMs();

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) SyncStateAndPlayback(forceResetFrame: false);
            else { HideLevelHoverBadgeImmediate(); PauseToStatic(); }
        };
        Loaded += (_, _) =>
        {
            ApplyInteractiveCursor();
            SubscribeBus();
            SyncStateAndPlayback(forceResetFrame: false);
        };
        Unloaded += (_, _) =>
        {
            HideLevelHoverBadgeImmediate();
            UnsubscribeBus();
            _timer.Stop();
            _hungerTimer.Stop();
        };
        MouseEnter += (_, _) =>
        {
            ShowLevelHoverBadgeIfEligible();
            // Keep hungry pose visible until the user actually feeds/pets/interacts
            if (PreviewState is null && !GripPetActivityBus.IsHungryAt(NowMs()))
                WakeUp(GripPetState.Idle);
        };
        MouseLeave += (_, _) => ScheduleLevelHoverBadgeHide();
        PreviewMouseWheel += (_, e) =>
        {
            if (PreviewState is not null || !_stateSet.HasAnyFrames) return;
            GripPetActivityBus.PulsePet();
            e.Handled = true;
        };
    }

    private void ApplyInteractiveCursor()
    {
        if (PreviewState is not null)
        {
            Cursor = Cursors.Arrow;
            return;
        }
        Cursor = Win32CursorHelper.GetSharedTranslucentDotCursor() ?? Cursors.Hand;
    }

    private void SubscribeBus()
    {
        GripPetActivityBus.StateTriggered -= OnBusStateTriggered;
        GripPetActivityBus.DragStateChanged -= OnBusDragStateChanged;
        if (PreviewState is null)
        {
            GripPetActivityBus.StateTriggered += OnBusStateTriggered;
            GripPetActivityBus.DragStateChanged += OnBusDragStateChanged;
        }
    }

    private void UnsubscribeBus()
    {
        GripPetActivityBus.StateTriggered -= OnBusStateTriggered;
        GripPetActivityBus.DragStateChanged -= OnBusDragStateChanged;
    }

    private void OnBusStateTriggered(GripPetState triggeredState)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnBusStateTriggered(triggeredState));
            return;
        }
        if (PreviewState is not null) return;
        WakeUp(triggeredState);
    }

    private void OnBusDragStateChanged(bool dragging)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnBusDragStateChanged(dragging));
            return;
        }
        if (PreviewState is not null) return;
        _isDragging = dragging;
        if (dragging) HideLevelHoverBadgeImmediate();
        _lastActivityUtcMs = NowMs();
        SyncStateAndPlayback(forceResetFrame: true);
    }

    public void WakeUp(GripPetState trigger = GripPetState.Idle)
    {
        long now = NowMs();
        _lastActivityUtcMs = now;
        if (trigger == GripPetState.Feed)
        {
            _feedUntilUtcMs = now + FeedDurationMs;
            PlayPopSpring(1.16);
            KeepLevelHoverBadgeAliveOnInteract();
        }
        else if (trigger == GripPetState.Pet)
        {
            _petUntilUtcMs = now + PetDurationMs;
            PlayPopSpring(1.10);
            KeepLevelHoverBadgeAliveOnInteract();
        }
        else if (trigger == GripPetState.React)
        {
            _reactUntilUtcMs = now + ReactDurationMs;
            PlayPopSpring(1.13);
        }

        bool reset = trigger is GripPetState.React or GripPetState.Feed or GripPetState.Pet;
        SyncStateAndPlayback(forceResetFrame: reset);
    }

    private void PlayPopSpring(double peakScale = 1.13)
    {
        if (!IsVisible || PetImage.Visibility != Visibility.Visible) return;
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.45 };
        var anim = new DoubleAnimation(peakScale, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease };
        PopScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        PopScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void PauseToStatic()
    {
        _timer.Stop();
        _hungerTimer.Stop();
        _frameIndex = 0;
        ResetTransforms();
        var staticFrames = GripPetActivityBus.IsHungryAt(NowMs()) ? _stateSet.Hungry : _stateSet.Sleep;
        if (staticFrames.Count > 0)
            PetImage.Source = staticFrames[0].Image;
    }

    private void ResetTransforms()
    {
        BounceTransform.Y = 0;
        TiltTransform.Angle = 0;
        PopScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PopScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        PopScaleTransform.ScaleX = 1.0;
        PopScaleTransform.ScaleY = 1.0;
    }

    private static void OnPetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is GripPetControl ctrl)
            ctrl.RebuildVisual();
    }

    private static void OnAppearanceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is GripPetControl ctrl)
        {
            ctrl.SyncSizingAndDots();
            ctrl.SyncStateAndPlayback(forceResetFrame: false);
        }
    }

    private static void OnPreviewStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is GripPetControl ctrl)
        {
            ctrl.ApplyInteractiveCursor();
            ctrl.SubscribeBus();
            if (ctrl.PreviewState is not null) ctrl.HideLevelHoverBadgeImmediate();
            if (ctrl.PreviewState is GripPetState.React or GripPetState.Feed or GripPetState.Pet)
                ctrl.PlayPopSpring();
            ctrl.SyncStateAndPlayback(forceResetFrame: true);
        }
    }

    private static void OnPetLevelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is GripPetControl ctrl)
            ctrl.SyncLevelHoverText();
    }

    private void SyncLevelHoverText()
    {
        if (PetLevel > 0)
            LevelHoverText.Text = $"Lv.{PetLevel}";
        else
            HideLevelHoverBadgeImmediate();
    }

    private void ShowLevelHoverBadgeIfEligible()
    {
        if (PreviewState is not null || _isDragging || PetLevel <= 0 || !_stateSet.HasAnyFrames || !IsVisible)
            return;

        _levelHideTimer.Stop();
        LevelHoverText.Text = $"Lv.{PetLevel}";

        bool alreadyOpen = LevelHoverPopup.IsOpen;
        LevelHoverPopup.IsOpen = true;
        if (!alreadyOpen || LevelHoverPill.Opacity < 0.9)
        {
            LevelHoverPill.BeginAnimation(OpacityProperty, new DoubleAnimation(LevelHoverPill.Opacity, 0.96, TimeSpan.FromMilliseconds(120))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
        }
    }

    private void KeepLevelHoverBadgeAliveOnInteract()
    {
        if (LevelHoverPopup.IsOpen || IsMouseOver)
        {
            ShowLevelHoverBadgeIfEligible();
            if (!IsMouseOver)
                ScheduleLevelHoverBadgeHide();
        }
    }

    private void ScheduleLevelHoverBadgeHide()
    {
        if (!LevelHoverPopup.IsOpen) return;
        _levelHideTimer.Stop();
        _levelHideTimer.Start();
    }

    private void FadeOutAndHideLevelHoverBadge()
    {
        if (!LevelHoverPopup.IsOpen) return;
        var fade = new DoubleAnimation(LevelHoverPill.Opacity, 0.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        fade.Completed += (_, _) =>
        {
            if (!IsMouseOver && !_levelHideTimer.IsEnabled && LevelHoverPill.Opacity <= 0.01)
                LevelHoverPopup.IsOpen = false;
        };
        LevelHoverPill.BeginAnimation(OpacityProperty, fade);
    }

    private void HideLevelHoverBadgeImmediate()
    {
        _levelHideTimer.Stop();
        if (!LevelHoverPopup.IsOpen) return;
        LevelHoverPill.BeginAnimation(OpacityProperty, null);
        LevelHoverPill.Opacity = 0;
        LevelHoverPopup.IsOpen = false;
    }

    private void RebuildVisual()
    {
        _timer.Stop();
        _hungerTimer.Stop();
        _frameIndex = 0;
        ResetTransforms();

        var pet = Pet;
        _bounceAmp = pet?.BouncePx ?? 0.0;
        _stateSet = GripPetRenderer.RenderStateSet(pet);

        if (!_stateSet.HasAnyFrames)
        {
            _activeFrames = Array.Empty<GripPetRenderedFrame>();
            PetImage.Source = null;
            PetImage.Visibility = Visibility.Collapsed;
            SyncSizingAndDots();
            return;
        }

        // Crisp NearestNeighbor for pixel-art sprites; smooth Fant for GIFs/PNGs/SVG vectors
        bool isPixel = string.Equals(pet?.Mode, "pixel", StringComparison.OrdinalIgnoreCase);
        RenderOptions.SetBitmapScalingMode(PetImage, isPixel ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.Fant);

        DotsVerticalPath.Visibility = Visibility.Collapsed;
        DotsHorizontalText.Visibility = Visibility.Collapsed;
        PetImage.Visibility = Visibility.Visible;
        SyncSizingAndDots();

        _lastActivityUtcMs = NowMs();
        SyncStateAndPlayback(forceResetFrame: true);
    }

    private GripPetState ResolveDesiredState()
    {
        if (PreviewState.HasValue)
            return PreviewState.Value;

        if (_isDragging)
            return GripPetState.Drag;

        long now = NowMs();
        if (now < _feedUntilUtcMs)
            return GripPetState.Feed;

        if (now < _petUntilUtcMs)
            return GripPetState.Pet;

        if (now < _reactUntilUtcMs)
            return GripPetState.React;

        if (!AlwaysAnimate)
        {
            if (GripPetActivityBus.IsHungryAt(now))
                return GripPetState.Hungry;

            if (now - _lastActivityUtcMs >= IdleSleepMs)
                return GripPetState.Sleep;
        }

        return GripPetState.Idle;
    }

    private void ScheduleHungerCheckIfNeeded()
    {
        _hungerTimer.Stop();
        if (PreviewState.HasValue || AlwaysAnimate || !IsVisible)
            return;

        long now = NowMs();
        long remainingMs = GripPetActivityBus.HungryThresholdMs - (now - GripPetActivityBus.LastInteractionUtcMs);
        if (remainingMs <= 0)
            return;

        // Single-shot timer set directly to remaining time until 30 minutes -> zero periodic CPU wakeups
        _hungerTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1000, remainingMs + 250));
        _hungerTimer.Start();
    }

    private void SyncStateAndPlayback(bool forceResetFrame)
    {
        if (!_stateSet.HasAnyFrames || !IsVisible)
        {
            _timer.Stop();
            _hungerTimer.Stop();
            return;
        }

        var desired = ResolveDesiredState();
        bool stateChanged = desired != _currentState || _activeFrames.Count == 0;
        if (stateChanged || forceResetFrame)
        {
            _currentState = desired;
            _activeFrames = _stateSet.GetFrames(desired);
            _frameIndex = 0;
            if (_activeFrames.Count > 0)
                PetImage.Source = _activeFrames[0].Image;
        }

        if (_activeFrames.Count == 0)
        {
            _timer.Stop();
            return;
        }

        // Static resting states (Sleep after 10s, Hungry after 30m) stop the animation timer completely (0% CPU)
        if (_currentState is GripPetState.Sleep or GripPetState.Hungry && _activeFrames.Count <= 1)
        {
            _timer.Stop();
            ResetTransforms();
            if (_currentState == GripPetState.Sleep)
                ScheduleHungerCheckIfNeeded();
            else
                _hungerTimer.Stop();
            return;
        }

        _hungerTimer.Stop();
        bool needsTimer = _activeFrames.Count > 1 || _bounceAmp > 0.01 || _currentState == GripPetState.Drag || !AlwaysAnimate;
        if (!needsTimer)
        {
            _timer.Stop();
            ResetTransforms();
            return;
        }

        int delayMs = _activeFrames.Count > 1 ? _activeFrames[_frameIndex].DelayMs : 110;
        _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(35, delayMs));
        if (!_timer.IsEnabled)
            _timer.Start();
    }

    private void SyncSizingAndDots()
    {
        double size = Math.Max(14, PetSize);
        PetImage.Width = size;
        PetImage.Height = size;

        if (!_stateSet.HasAnyFrames)
        {
            DotsVerticalPath.Visibility = IsHorizontalGrip ? Visibility.Collapsed : Visibility.Visible;
            DotsHorizontalText.Visibility = IsHorizontalGrip ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnFrameTick(object? sender, EventArgs e)
    {
        if (!_stateSet.HasAnyFrames || !IsVisible)
        {
            _timer.Stop();
            return;
        }

        var desired = ResolveDesiredState();
        if (desired != _currentState)
        {
            SyncStateAndPlayback(forceResetFrame: true);
            return;
        }

        if (_activeFrames.Count == 0)
        {
            _timer.Stop();
            return;
        }

        if (_activeFrames.Count > 1)
        {
            _frameIndex = (_frameIndex + 1) % _activeFrames.Count;
            var current = _activeFrames[_frameIndex];
            PetImage.Source = current.Image;
            _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(35, current.DelayMs));
        }

        double phase = (_frameIndex / (double)Math.Max(1, _activeFrames.Count)) * Math.PI * 2.0;
        if (_currentState == GripPetState.Drag)
        {
            BounceTransform.Y = -Math.Abs(Math.Sin(phase)) * Math.Max(1.0, _bounceAmp);
            TiltTransform.Angle = Math.Sin(phase) * 6.5;
        }
        else if (_currentState == GripPetState.Feed)
        {
            BounceTransform.Y = -Math.Abs(Math.Sin(phase)) * Math.Max(1.3, _bounceAmp * 1.35);
            TiltTransform.Angle = Math.Sin(phase) * 3.5;
        }
        else if (_currentState == GripPetState.Pet)
        {
            BounceTransform.Y = Math.Abs(Math.Sin(phase)) * 0.9; // cozy downward nuzzle
            TiltTransform.Angle = Math.Sin(phase) * 5.0;
        }
        else if (_currentState == GripPetState.React)
        {
            BounceTransform.Y = -Math.Abs(Math.Sin(phase)) * Math.Max(1.4, _bounceAmp * 1.45);
            TiltTransform.Angle = Math.Sin(phase) * 3.0;
        }
        else if (_currentState == GripPetState.Idle && _bounceAmp > 0.01)
        {
            BounceTransform.Y = -Math.Sin(phase) * _bounceAmp * 0.75;
            TiltTransform.Angle = 0;
        }
        else
        {
            BounceTransform.Y = 0;
            TiltTransform.Angle = 0;
        }
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
