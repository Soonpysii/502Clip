using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Native;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using Point = System.Windows.Point;
using UserControl = System.Windows.Controls.UserControl;

namespace AgyClip.Views.Controls;

public enum GripPetGlowKind
{
    FeedStep = 0,
    FeedSatisfied = 1,
    PetStep = 2,
    PetSatisfied = 3,
    CopyFlash = 4,
    FeedFullMilestone = 5,
    PetBlissMilestone = 6
}

/// <summary>
/// Lightweight multi-state activity bus so 502Clip interactions trigger dedicated desktop pet animations:
/// Idle (brief active animation -> calm awake static image at 0% CPU), React (copy/paste/save/screenshot/favorite),
/// Drag (dragging strip), Feed (click pet; 30x -> Full for 1 min), Pet (scroll wheel on pet; 30s -> Satisfied for 1 min
/// with slow fade-out even after mouse leaves), Sleep (10m idle -> static 0% CPU), and Hungry (30m no interaction -> static sad pose).
/// Also tracks cumulative feeding/petting satisfaction thresholds for the Apple Intelligence-style edge glow.
/// </summary>
public static class GripPetActivityBus
{
    public const long IdleSleepThresholdMs = 10L * 60L * 1000L; // 10 minutes
    public const long HungryThresholdMs = 30L * 60L * 1000L;    // 30 minutes
    public const int FeedSatisfiedThreshold = 3;
    public const long FeedWindowMs = 12_000;
    public const int FeedFullThreshold = 30;
    public const long FeedFullWindowMs = 5L * 60L * 1000L;      // 5 minutes cumulative feeding session
    public const int PetSatisfiedThreshold = 6;
    public const long PetWindowMs = 8_000;
    public const long PetStepDebounceMs = 95;
    public const long PetBlissDurationThresholdMs = 30_000;     // 30 seconds cumulative wheel petting -> Satisfied
    public const long PetContinuousStepCapMs = 1_500;
    public const long PetResumeStepCreditMs = 250;
    public const long PetBlissResetGapMs = 15_000;
    public const long MilestoneGlowIdleReleaseMs = 10_000;      // Keep milestone glow alive while interacting; release after >10s idle

    private static readonly object SatisfactionLock = new();
    private static long _lastInteractionUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static int _feedCount;
    private static long _lastFeedUtcMs;
    private static int _feedFullCount;
    private static long _lastFeedFullUtcMs;
    private static int _petCount;
    private static long _lastPetUtcMs;
    private static long _petAccumulatedMs;
    private static long _lastPetBlissUtcMs;
    private static GripPetGlowKind? _activeMilestoneGlow;
    private static long _lastMilestoneKeepAliveUtcMs;

    public static long LastInteractionUtcMs => System.Threading.Interlocked.Read(ref _lastInteractionUtcMs);

    public static event Action<GripPetState>? StateTriggered;
    public static event Action<bool>? DragStateChanged;
    public static event Action<GripPetGlowKind>? GlowTriggered;
    public static event Action<GripPetGlowKind>? MilestoneHoldKeepAlive;
    public static event Action? MilestoneHoldReleased;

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
        if (TryKeepAliveMilestoneHold(now, out var activeMilestone))
        {
            var holdGlow = RecordFeedProgress(now, out _);
            if (holdGlow == GripPetGlowKind.FeedFullMilestone)
                holdGlow = GripPetGlowKind.FeedSatisfied;
            StateTriggered?.Invoke(activeMilestone == GripPetGlowKind.FeedFullMilestone ? GripPetState.Full : GripPetState.Satisfied);
            MilestoneHoldKeepAlive?.Invoke(activeMilestone);
            GlowTriggered?.Invoke(holdGlow); // Award XP without disrupting sustained milestone visuals
            return;
        }

        var glow = RecordFeedProgress(now, out bool reachedFull);
        if (reachedFull)
        {
            ActivateMilestoneHold(GripPetGlowKind.FeedFullMilestone, now);
            StateTriggered?.Invoke(GripPetState.Full);
            GlowTriggered?.Invoke(GripPetGlowKind.FeedFullMilestone);
            return;
        }

        StateTriggered?.Invoke(GripPetState.Feed);
        GlowTriggered?.Invoke(glow);
    }

    public static void PulsePet()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        MarkInteractionAt(now);
        if (TryKeepAliveMilestoneHold(now, out var activeMilestone))
        {
            var holdGlow = RecordPetProgress(now, out _);
            if (holdGlow == GripPetGlowKind.PetBlissMilestone)
                holdGlow = GripPetGlowKind.PetSatisfied;
            StateTriggered?.Invoke(activeMilestone == GripPetGlowKind.FeedFullMilestone ? GripPetState.Full : GripPetState.Satisfied);
            MilestoneHoldKeepAlive?.Invoke(activeMilestone);
            if (holdGlow.HasValue)
                GlowTriggered?.Invoke(holdGlow.Value); // Award XP without disrupting sustained milestone visuals
            return;
        }

        var glow = RecordPetProgress(now, out bool reachedBliss);
        if (reachedBliss)
        {
            ActivateMilestoneHold(GripPetGlowKind.PetBlissMilestone, now);
            StateTriggered?.Invoke(GripPetState.Satisfied);
            GlowTriggered?.Invoke(GripPetGlowKind.PetBlissMilestone);
            return;
        }

        StateTriggered?.Invoke(GripPetState.Pet);
        if (glow.HasValue)
            GlowTriggered?.Invoke(glow.Value);
    }

    public static bool IsMilestoneHoldActiveAt(long nowUtcMs)
    {
        lock (SatisfactionLock)
        {
            return _activeMilestoneGlow.HasValue && (nowUtcMs - _lastMilestoneKeepAliveUtcMs) < MilestoneGlowIdleReleaseMs;
        }
    }

    public static long GetMilestoneRemainingIdleMs(long nowUtcMs)
    {
        lock (SatisfactionLock)
        {
            if (!_activeMilestoneGlow.HasValue) return 0;
            return Math.Max(0, MilestoneGlowIdleReleaseMs - (nowUtcMs - _lastMilestoneKeepAliveUtcMs));
        }
    }

    public static void ActivateMilestoneHold(GripPetGlowKind kind, long nowUtcMs)
    {
        lock (SatisfactionLock)
        {
            _activeMilestoneGlow = kind;
            _lastMilestoneKeepAliveUtcMs = nowUtcMs;
        }
    }

    public static bool TryKeepAliveMilestoneHold(long nowUtcMs, out GripPetGlowKind activeKind)
    {
        lock (SatisfactionLock)
        {
            if (_activeMilestoneGlow.HasValue && (nowUtcMs - _lastMilestoneKeepAliveUtcMs) < MilestoneGlowIdleReleaseMs)
            {
                _lastMilestoneKeepAliveUtcMs = nowUtcMs;
                activeKind = _activeMilestoneGlow.Value;
                return true;
            }
            if (_activeMilestoneGlow.HasValue)
            {
                _activeMilestoneGlow = null;
                _lastMilestoneKeepAliveUtcMs = 0;
            }
            activeKind = default;
            return false;
        }
    }

    public static bool ReleaseMilestoneHoldIfExpired(long nowUtcMs)
    {
        bool released = false;
        lock (SatisfactionLock)
        {
            if (_activeMilestoneGlow.HasValue && (nowUtcMs - _lastMilestoneKeepAliveUtcMs) >= MilestoneGlowIdleReleaseMs)
            {
                _activeMilestoneGlow = null;
                _lastMilestoneKeepAliveUtcMs = 0;
                released = true;
            }
        }
        if (released)
            MilestoneHoldReleased?.Invoke();
        return released;
    }

    public static void ForceReleaseMilestoneHold()
    {
        bool hadActive;
        lock (SatisfactionLock)
        {
            hadActive = _activeMilestoneGlow.HasValue;
            _activeMilestoneGlow = null;
            _lastMilestoneKeepAliveUtcMs = 0;
        }
        if (hadActive)
            MilestoneHoldReleased?.Invoke();
    }

    public static void PulseCopyFlash() => GlowTriggered?.Invoke(GripPetGlowKind.CopyFlash);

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

    public static GripPetGlowKind RecordFeedProgress(long nowUtcMs) =>
        RecordFeedProgress(nowUtcMs, out _);

    public static GripPetGlowKind RecordFeedProgress(long nowUtcMs, out bool reachedFull)
    {
        lock (SatisfactionLock)
        {
            if (nowUtcMs - _lastFeedUtcMs > FeedWindowMs)
                _feedCount = 0;

            _lastFeedUtcMs = nowUtcMs;
            _feedCount++;

            if (_lastFeedFullUtcMs > 0 && nowUtcMs - _lastFeedFullUtcMs > FeedFullWindowMs)
                _feedFullCount = 0;

            _lastFeedFullUtcMs = nowUtcMs;
            _feedFullCount++;

            if (_feedFullCount >= FeedFullThreshold)
            {
                _feedFullCount = 0;
                _feedCount = 0;
                reachedFull = true;
                return GripPetGlowKind.FeedFullMilestone;
            }

            reachedFull = false;
            if (_feedCount >= FeedSatisfiedThreshold)
            {
                _feedCount = 0;
                return GripPetGlowKind.FeedSatisfied;
            }
            return GripPetGlowKind.FeedStep;
        }
    }

    public static GripPetGlowKind? RecordPetProgress(long nowUtcMs) =>
        RecordPetProgress(nowUtcMs, out _);

    public static GripPetGlowKind? RecordPetProgress(long nowUtcMs, out bool reachedBliss)
    {
        lock (SatisfactionLock)
        {
            reachedBliss = false;
            if (_lastPetUtcMs > 0 && (nowUtcMs - _lastPetUtcMs) < PetStepDebounceMs)
                return null;

            if (nowUtcMs - _lastPetUtcMs > PetWindowMs)
                _petCount = 0;

            // Track real cumulative petting duration toward 30s Satisfied mood
            if (_lastPetBlissUtcMs == 0 || (nowUtcMs - _lastPetBlissUtcMs) > PetBlissResetGapMs)
            {
                _petAccumulatedMs = PetResumeStepCreditMs;
            }
            else
            {
                long delta = nowUtcMs - _lastPetBlissUtcMs;
                _petAccumulatedMs += delta <= PetContinuousStepCapMs ? delta : PetResumeStepCreditMs;
            }
            _lastPetBlissUtcMs = nowUtcMs;

            _lastPetUtcMs = nowUtcMs;
            _petCount++;

            if (_petAccumulatedMs >= PetBlissDurationThresholdMs)
            {
                _petAccumulatedMs = 0;
                _petCount = 0;
                reachedBliss = true;
                return GripPetGlowKind.PetBlissMilestone;
            }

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
            _feedFullCount = 0;
            _lastFeedFullUtcMs = 0;
            _petCount = 0;
            _lastPetUtcMs = 0;
            _petAccumulatedMs = 0;
            _lastPetBlissUtcMs = 0;
            _activeMilestoneGlow = null;
            _lastMilestoneKeepAliveUtcMs = 0;
        }
    }
}

/// <summary>
/// High-clarity 9-state animated desktop-pet control supporting 32x32/16x16 pixel art, SVG paths,
/// and single/multi-state GIF/PNG images with click-to-feed (30x -> Full), wheel-to-pet (30s -> Satisfied with 1-min
/// slow fade-out even after mouse leaves), calm awake static idle, 10m sleep, 30m hungry mood,
/// and a subtle translucent dot cursor that never blocks the sprite.
/// </summary>
public partial class GripPetControl : UserControl
{
    public const long IdleActiveMs = 10_000;                                      // 10s lively idle -> calm awake static image
    public const long IdleSleepMs = GripPetActivityBus.IdleSleepThresholdMs;      // 10 minutes -> Sleep state
    public const long MoodHoldDurationMs = 60_000;                                // 1 minute hold for Full / Satisfied (even after mouse leaves)
    public const long MoodFadeWindowMs = 25_000;                                  // Slow 25s gradual fade-out at end of 1-minute hold
    public const long PetAuraDurationMs = 10_000;                                 // 10s Siri-style fluid aura around the pet on Full/Satisfied milestones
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

    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _restTimer;
    private readonly DispatcherTimer _siriReleaseTimer;
    private GripPetRenderedStateSet _stateSet = GripPetRenderedStateSet.Empty;
    private IReadOnlyList<GripPetRenderedFrame> _activeFrames = Array.Empty<GripPetRenderedFrame>();
    private GripPetState _currentState = GripPetState.Idle;
    private int _frameIndex;
    private double _bounceAmp;
    private long _lastActivityUtcMs;
    private long _idleAnimateUntilUtcMs;
    private long _reactUntilUtcMs;
    private long _feedUntilUtcMs;
    private long _petUntilUtcMs;
    private long _fullUntilUtcMs;
    private long _satisfiedUntilUtcMs;
    private bool _isDragging;
    private int _siriAuraGeneration;
    private bool _isSiriAuraActive;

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

    public GripPetControl()
    {
        InitializeComponent();
        _timer = new DispatcherTimer(DispatcherPriority.Render);
        _timer.Tick += OnFrameTick;

        _restTimer = new DispatcherTimer(DispatcherPriority.Background);
        _restTimer.Tick += (_, _) =>
        {
            _restTimer.Stop();
            SyncStateAndPlayback(forceResetFrame: false);
        };

        _siriReleaseTimer = new DispatcherTimer(DispatcherPriority.Background);
        _siriReleaseTimer.Tick += (_, _) =>
        {
            _siriReleaseTimer.Stop();
            long now = NowMs();
            long remaining = GripPetActivityBus.GetMilestoneRemainingIdleMs(now);
            if (remaining > 120)
            {
                _siriReleaseTimer.Interval = TimeSpan.FromMilliseconds(remaining + 80);
                _siriReleaseTimer.Start();
                return;
            }
            GripPetActivityBus.ReleaseMilestoneHoldIfExpired(now);
            FadeOutSiriPetAura();
        };

        _lastActivityUtcMs = NowMs();
        _idleAnimateUntilUtcMs = _lastActivityUtcMs + IdleActiveMs;

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) SyncStateAndPlayback(forceResetFrame: false);
            else PauseToStatic();
        };
        Loaded += (_, _) =>
        {
            ApplyInteractiveCursor();
            SubscribeBus();
            SyncStateAndPlayback(forceResetFrame: false);
        };
        Unloaded += (_, _) =>
        {
            UnsubscribeBus();
            _timer.Stop();
            _restTimer.Stop();
            StopSiriPetAura();
        };
        MouseEnter += (_, _) =>
        {
            // Keep hungry pose visible until the user actually feeds/pets/interacts;
            // and never cut short an active 1-minute Full/Satisfied celebration.
            long now = NowMs();
            if (PreviewState is null && !GripPetActivityBus.IsHungryAt(now) && now >= _fullUntilUtcMs && now >= _satisfiedUntilUtcMs)
                WakeUp(GripPetState.Idle);
        };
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
        GripPetActivityBus.MilestoneHoldKeepAlive -= OnBusMilestoneKeepAlive;
        GripPetActivityBus.MilestoneHoldReleased -= OnBusMilestoneReleased;
        if (PreviewState is null)
        {
            GripPetActivityBus.StateTriggered += OnBusStateTriggered;
            GripPetActivityBus.DragStateChanged += OnBusDragStateChanged;
            GripPetActivityBus.MilestoneHoldKeepAlive += OnBusMilestoneKeepAlive;
            GripPetActivityBus.MilestoneHoldReleased += OnBusMilestoneReleased;
        }
    }

    private void UnsubscribeBus()
    {
        GripPetActivityBus.StateTriggered -= OnBusStateTriggered;
        GripPetActivityBus.DragStateChanged -= OnBusDragStateChanged;
        GripPetActivityBus.MilestoneHoldKeepAlive -= OnBusMilestoneKeepAlive;
        GripPetActivityBus.MilestoneHoldReleased -= OnBusMilestoneReleased;
    }

    private void OnBusMilestoneKeepAlive(GripPetGlowKind kind)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnBusMilestoneKeepAlive(kind));
            return;
        }
        if (PreviewState is not null || !IsVisible) return;
        bool isWarm = kind == GripPetGlowKind.FeedFullMilestone;
        if (!_isSiriAuraActive)
            PlaySiriPetAura(isFullWarm: isWarm, continuousPreview: false);
        else
            RescheduleSiriReleaseTimer();
    }

    private void OnBusMilestoneReleased()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(OnBusMilestoneReleased);
            return;
        }
        if (PreviewState is not null) return;
        FadeOutSiriPetAura();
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
        _lastActivityUtcMs = NowMs();
        SyncStateAndPlayback(forceResetFrame: true);
    }

    public void WakeUp(GripPetState trigger = GripPetState.Idle)
    {
        long now = NowMs();
        _lastActivityUtcMs = now;
        if (trigger == GripPetState.Full)
        {
            bool wasAlreadyFull = now < _fullUntilUtcMs && _isSiriAuraActive;
            _fullUntilUtcMs = now + MoodHoldDurationMs;
            _idleAnimateUntilUtcMs = now;
            if (!wasAlreadyFull)
            {
                PlayFeedFullBounce();
                PlaySiriPetAura(isFullWarm: true, continuousPreview: false);
            }
            else
            {
                RescheduleSiriReleaseTimer();
            }
        }
        else if (trigger == GripPetState.Satisfied)
        {
            bool wasAlreadySatisfied = now < _satisfiedUntilUtcMs && _isSiriAuraActive;
            _satisfiedUntilUtcMs = now + MoodHoldDurationMs;
            _idleAnimateUntilUtcMs = now;
            if (!wasAlreadySatisfied)
            {
                PlayPetSatisfiedSwell();
                PlaySiriPetAura(isFullWarm: false, continuousPreview: false);
            }
            else
            {
                RescheduleSiriReleaseTimer();
            }
        }
        else if (trigger == GripPetState.Feed)
        {
            _feedUntilUtcMs = now + FeedDurationMs;
            _idleAnimateUntilUtcMs = now + IdleActiveMs;
            PlayPopSpring(1.16);
        }
        else if (trigger == GripPetState.Pet)
        {
            _petUntilUtcMs = now + PetDurationMs;
            _idleAnimateUntilUtcMs = now + IdleActiveMs;
            PlayPopSpring(1.10);
        }
        else if (trigger == GripPetState.React)
        {
            _reactUntilUtcMs = now + ReactDurationMs;
            _idleAnimateUntilUtcMs = now + IdleActiveMs;
            PlayPopSpring(1.13);
        }
        else
        {
            _idleAnimateUntilUtcMs = now + IdleActiveMs;
        }

        bool reset = trigger is GripPetState.React or GripPetState.Feed or GripPetState.Pet or GripPetState.Full or GripPetState.Satisfied;
        SyncStateAndPlayback(forceResetFrame: reset);
    }

    public static double ComputeMoodFadeProgress(long nowUtcMs, long moodUntilUtcMs)
    {
        long remaining = moodUntilUtcMs - nowUtcMs;
        if (remaining >= MoodFadeWindowMs) return 0.0;
        if (remaining <= 0) return 1.0;
        double t = 1.0 - (remaining / (double)MoodFadeWindowMs);
        return t * t * (3.0 - 2.0 * t);
    }

    private void PlayPopSpring(double peakScale = 1.13)
    {
        if (!IsVisible || PetImage.Visibility != Visibility.Visible) return;
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.45 };
        var anim = new DoubleAnimation(peakScale, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease };
        PopScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        PopScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void PlayFeedFullBounce()
    {
        // Snappy "hop-hop · rest · big celebratory hop" matching the 30-feed rhythm
        if (!IsVisible || PetImage.Visibility != Visibility.Visible) return;
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.22, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260)), new SineEase { EasingMode = EasingMode.EaseInOut }));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.22, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(400)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.96, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(560)), new SineEase { EasingMode = EasingMode.EaseInOut }));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(0.98, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(820))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.28, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1020)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1360)), new SineEase { EasingMode = EasingMode.EaseInOut }));
        PopScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        PopScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void PlayPetSatisfiedSwell()
    {
        // Warm, progressively slower breathing purr-swell matching the 30s-petting rhythm
        if (!IsVisible || PetImage.Visibility != Visibility.Visible) return;
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.16, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(360)), new SineEase { EasingMode = EasingMode.EaseOut }));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.02, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(760)), new SineEase { EasingMode = EasingMode.EaseInOut }));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.13, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1240)), new SineEase { EasingMode = EasingMode.EaseOut }));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1780)), new SineEase { EasingMode = EasingMode.EaseInOut }));
        PopScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        PopScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void PauseToStatic()
    {
        _timer.Stop();
        _restTimer.Stop();
        _frameIndex = 0;
        ResetTransforms();
        HideMoodCrossfadeUnderlay();
        StopSiriPetAura();
        long now = NowMs();
        IReadOnlyList<GripPetRenderedFrame> staticFrames = GripPetActivityBus.IsHungryAt(now)
            ? _stateSet.Hungry
            : (now - _lastActivityUtcMs >= IdleSleepMs ? _stateSet.Sleep : _stateSet.Idle);
        if (staticFrames.Count > 0)
            PetImage.Source = staticFrames[0].Image;
    }

    private void ApplySiriAuraBrushes(bool isFullWarm)
    {
        if (isFullWarm)
        {
            // Warm Sunset Siri Fluid Orb (30x Feed Full)
            SiriOuterHalo.Fill = BuildRadialBrush(
                (Color.FromArgb(145, 0xFF, 0x7A, 0x1A), 0.00),
                (Color.FromArgb(92, 0xFF, 0x4D, 0x8D), 0.52),
                (Color.FromArgb(0, 0xFA, 0xCC, 0x15), 1.00));
            SiriOrbA.Fill = BuildLinearBrush(
                (Color.FromArgb(225, 0xFF, 0x7A, 0x1A), 0.00),
                (Color.FromArgb(215, 0xFF, 0x4D, 0x8D), 0.36),
                (Color.FromArgb(215, 0xFA, 0xCC, 0x15), 0.72),
                (Color.FromArgb(225, 0x38, 0xBD, 0xF8), 1.00));
            SiriOrbB.Fill = BuildLinearBrush(
                (Color.FromArgb(205, 0xFA, 0xCC, 0x15), 0.00),
                (Color.FromArgb(200, 0xC0, 0x84, 0xFC), 0.45),
                (Color.FromArgb(210, 0xFF, 0x6B, 0x00), 1.00));
            SiriPrismRing.Stroke = BuildLinearBrush(
                (Color.FromRgb(0xFF, 0x7A, 0x1A), 0.00),
                (Color.FromRgb(0xFF, 0x4D, 0x8D), 0.28),
                (Color.FromRgb(0xC0, 0x84, 0xFC), 0.56),
                (Color.FromRgb(0xFA, 0xCC, 0x15), 0.82),
                (Color.FromRgb(0xFF, 0x7A, 0x1A), 1.00));
        }
        else
        {
            // Classic Apple Siri Nebula Fluid Orb (30s Pet Satisfied)
            SiriOuterHalo.Fill = BuildRadialBrush(
                (Color.FromArgb(148, 0xA8, 0x55, 0xF7), 0.00),
                (Color.FromArgb(98, 0x38, 0xBD, 0xF8), 0.52),
                (Color.FromArgb(0, 0xEC, 0x48, 0x99), 1.00));
            SiriOrbA.Fill = BuildLinearBrush(
                (Color.FromArgb(225, 0x38, 0xBD, 0xF8), 0.00),
                (Color.FromArgb(220, 0xA8, 0x55, 0xF7), 0.35),
                (Color.FromArgb(215, 0xEC, 0x48, 0x99), 0.70),
                (Color.FromArgb(215, 0x34, 0xD3, 0x99), 1.00));
            SiriOrbB.Fill = BuildLinearBrush(
                (Color.FromArgb(205, 0xEC, 0x48, 0x99), 0.00),
                (Color.FromArgb(200, 0x38, 0xBD, 0xF8), 0.48),
                (Color.FromArgb(205, 0xFB, 0x92, 0x3C), 1.00));
            SiriPrismRing.Stroke = BuildLinearBrush(
                (Color.FromRgb(0x38, 0xBD, 0xF8), 0.00),
                (Color.FromRgb(0xA8, 0x55, 0xF7), 0.26),
                (Color.FromRgb(0xEC, 0x48, 0x99), 0.54),
                (Color.FromRgb(0x34, 0xD3, 0x99), 0.80),
                (Color.FromRgb(0x38, 0xBD, 0xF8), 1.00));
        }
    }

    private void PlaySiriPetAura(bool isFullWarm, bool continuousPreview)
    {
        if (!IsVisible || PetImage.Visibility != Visibility.Visible) return;

        int gen = ++_siriAuraGeneration;
        _isSiriAuraActive = true;
        ApplySiriAuraBrushes(isFullWarm);
        SyncSiriAuraSizing();
        PetSiriAuraRoot.Visibility = Visibility.Visible;

        // Continuous organic counter-rotating Siri fluid orbs (stays alive seamlessly while user keeps interacting!)
        var rotA = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(isFullWarm ? 2600 : 3600)) { RepeatBehavior = RepeatBehavior.Forever };
        var rotB = new DoubleAnimation(90, -270, TimeSpan.FromMilliseconds(isFullWarm ? 3100 : 4200)) { RepeatBehavior = RepeatBehavior.Forever };
        var rotRing = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(isFullWarm ? 2000 : 2800)) { RepeatBehavior = RepeatBehavior.Forever };
        SiriOrbARotate.BeginAnimation(RotateTransform.AngleProperty, rotA);
        SiriOrbBRotate.BeginAnimation(RotateTransform.AngleProperty, rotB);
        SiriRingRotate.BeginAnimation(RotateTransform.AngleProperty, rotRing);

        // Living Siri breathing pulse
        var scaleAnim = new DoubleAnimation(0.95, 1.09, TimeSpan.FromMilliseconds(isFullWarm ? 700 : 1250))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        SiriAuraScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        SiriAuraScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);

        if (continuousPreview)
        {
            _siriReleaseTimer.Stop();
            PetSiriAuraRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(0.94, TimeSpan.FromMilliseconds(260)));
            return;
        }

        // Opening rhythmic entrance -> then stays continuously glowing until user pauses >10s!
        var opAnim = new DoubleAnimationUsingKeyFrames();
        if (isFullWarm)
        {
            opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.32, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(360)), new SineEase { EasingMode = EasingMode.EaseInOut }));
            opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(540)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.35, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(820)), new SineEase { EasingMode = EasingMode.EaseInOut }));
            opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1250)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        }
        else
        {
            opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.98, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(420)), new SineEase { EasingMode = EasingMode.EaseOut }));
            opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.60, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1400)), new SineEase { EasingMode = EasingMode.EaseInOut }));
            opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2400)), new SineEase { EasingMode = EasingMode.EaseInOut }));
        }
        opAnim.Completed += (_, _) =>
        {
            if (gen != _siriAuraGeneration || !_isSiriAuraActive) return;
            var holdBreath = new DoubleAnimation(0.76, 0.98, TimeSpan.FromMilliseconds(isFullWarm ? 950 : 1650))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            PetSiriAuraRoot.BeginAnimation(OpacityProperty, holdBreath);
        };
        PetSiriAuraRoot.BeginAnimation(OpacityProperty, opAnim);
        RescheduleSiriReleaseTimer();
    }

    private void RescheduleSiriReleaseTimer()
    {
        _siriReleaseTimer.Stop();
        _siriReleaseTimer.Interval = TimeSpan.FromMilliseconds(PetAuraDurationMs + 100);
        _siriReleaseTimer.Start();
    }

    private void FadeOutSiriPetAura()
    {
        _siriReleaseTimer.Stop();
        if (!_isSiriAuraActive) return;
        int gen = ++_siriAuraGeneration;
        _isSiriAuraActive = false;

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(1600))
        {
            EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseInOut }
        };
        fadeOut.Completed += (_, _) =>
        {
            if (gen == _siriAuraGeneration)
                StopSiriPetAura();
        };
        PetSiriAuraRoot.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void StopSiriPetAura()
    {
        _siriReleaseTimer.Stop();
        _siriAuraGeneration++;
        _isSiriAuraActive = false;
        PetSiriAuraRoot.BeginAnimation(OpacityProperty, null);
        SiriOrbARotate.BeginAnimation(RotateTransform.AngleProperty, null);
        SiriOrbBRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        SiriRingRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        SiriAuraScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        SiriAuraScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        PetSiriAuraRoot.Opacity = 0;
        PetSiriAuraRoot.Visibility = Visibility.Collapsed;
    }

    private void SyncSiriAuraSizing()
    {
        double sz = Math.Max(14, PetSize);
        SiriOuterHalo.Width = sz + 24;
        SiriOuterHalo.Height = sz + 24;
        SiriOrbA.Width = sz + 15;
        SiriOrbA.Height = sz + 15;
        SiriOrbB.Width = sz + 12;
        SiriOrbB.Height = sz + 12;
        SiriPrismRing.Width = sz + 14;
        SiriPrismRing.Height = sz + 14;
        SiriPrismRing.StrokeThickness = sz >= 48 ? 2.8 : 2.0;
    }

    private static RadialGradientBrush BuildRadialBrush(params (Color Color, double Offset)[] stops)
    {
        var b = new RadialGradientBrush { Center = new Point(0.5, 0.5), GradientOrigin = new Point(0.5, 0.5), RadiusX = 0.5, RadiusY = 0.5 };
        foreach (var (c, o) in stops) b.GradientStops.Add(new GradientStop(c, o));
        b.Freeze();
        return b;
    }

    private static LinearGradientBrush BuildLinearBrush(params (Color Color, double Offset)[] stops)
    {
        var b = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        foreach (var (c, o) in stops) b.GradientStops.Add(new GradientStop(c, o));
        b.Freeze();
        return b;
    }

    private void HideMoodCrossfadeUnderlay()
    {
        StaticAwakeImage.Visibility = Visibility.Collapsed;
        PetImage.Opacity = 1.0;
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
            if (ctrl.PreviewState is GripPetState.React or GripPetState.Feed or GripPetState.Pet or GripPetState.Full or GripPetState.Satisfied)
                ctrl.PlayPopSpring();
            ctrl.SyncStateAndPlayback(forceResetFrame: true);
            if (ctrl.PreviewState == GripPetState.Full)
                ctrl.PlaySiriPetAura(isFullWarm: true, continuousPreview: true);
            else if (ctrl.PreviewState == GripPetState.Satisfied)
                ctrl.PlaySiriPetAura(isFullWarm: false, continuousPreview: true);
            else
                ctrl.StopSiriPetAura();
        }
    }

    private void RebuildVisual()
    {
        _timer.Stop();
        _restTimer.Stop();
        _frameIndex = 0;
        ResetTransforms();
        HideMoodCrossfadeUnderlay();

        var pet = Pet;
        _bounceAmp = pet?.BouncePx ?? 0.0;
        _stateSet = GripPetRenderer.RenderStateSet(pet);

        if (!_stateSet.HasAnyFrames)
        {
            _activeFrames = Array.Empty<GripPetRenderedFrame>();
            PetImage.Source = null;
            StaticAwakeImage.Source = null;
            PetImage.Visibility = Visibility.Collapsed;
            StaticAwakeImage.Visibility = Visibility.Collapsed;
            SyncSizingAndDots();
            return;
        }

        // Crisp NearestNeighbor for pixel-art sprites; smooth Fant for GIFs/PNGs/SVG vectors
        bool isPixel = string.Equals(pet?.Mode, "pixel", StringComparison.OrdinalIgnoreCase);
        var scaleMode = isPixel ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.Fant;
        RenderOptions.SetBitmapScalingMode(PetImage, scaleMode);
        RenderOptions.SetBitmapScalingMode(StaticAwakeImage, scaleMode);

        DotsVerticalPath.Visibility = Visibility.Collapsed;
        DotsHorizontalText.Visibility = Visibility.Collapsed;
        PetImage.Visibility = Visibility.Visible;
        SyncSizingAndDots();

        _lastActivityUtcMs = NowMs();
        _idleAnimateUntilUtcMs = _lastActivityUtcMs + IdleActiveMs;
        SyncStateAndPlayback(forceResetFrame: true);
    }

    private GripPetState ResolveDesiredState(long now)
    {
        if (PreviewState.HasValue)
            return PreviewState.Value;

        if (_isDragging)
            return GripPetState.Drag;

        // 1-minute Full & Satisfied moods persist even after mouse leaves
        if (now < _fullUntilUtcMs)
            return GripPetState.Full;

        if (now < _satisfiedUntilUtcMs)
            return GripPetState.Satisfied;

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

    private void ScheduleNextRestTransition(long now, GripPetState currentState)
    {
        _restTimer.Stop();
        if (PreviewState.HasValue || AlwaysAnimate || !IsVisible)
            return;

        long remainingMs;
        if (currentState == GripPetState.Idle)
        {
            // Resting on calm awake static image -> single-shot wakeup at 10 minutes for Sleep
            remainingMs = IdleSleepMs - (now - _lastActivityUtcMs);
        }
        else if (currentState == GripPetState.Sleep)
        {
            // Resting on Sleep static image -> single-shot wakeup at 30 minutes for Hungry
            remainingMs = GripPetActivityBus.HungryThresholdMs - (now - GripPetActivityBus.LastInteractionUtcMs);
        }
        else
        {
            return;
        }

        if (remainingMs <= 0)
            return;

        // Single-shot timer set directly to remaining time -> zero periodic CPU wakeups
        _restTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1000, remainingMs + 250));
        _restTimer.Start();
    }

    private void SyncStateAndPlayback(bool forceResetFrame)
    {
        if (!_stateSet.HasAnyFrames || !IsVisible)
        {
            _timer.Stop();
            _restTimer.Stop();
            return;
        }

        long now = NowMs();
        var desired = ResolveDesiredState(now);
        bool stateChanged = desired != _currentState || _activeFrames.Count == 0;
        if (stateChanged || forceResetFrame)
        {
            _currentState = desired;
            _activeFrames = _stateSet.GetFrames(desired);
            _frameIndex = 0;
            if (_activeFrames.Count > 0)
                PetImage.Source = _activeFrames[0].Image;

            if (_currentState is not (GripPetState.Full or GripPetState.Satisfied))
                HideMoodCrossfadeUnderlay();
        }

        if (_activeFrames.Count == 0)
        {
            _timer.Stop();
            return;
        }

        // Calm awake static resting pose (after brief 10s idle animation, before 10m Sleep -> 0% CPU!)
        bool isAwakeStaticRest = !PreviewState.HasValue && !AlwaysAnimate &&
                                 _currentState == GripPetState.Idle &&
                                 now >= _idleAnimateUntilUtcMs;
        if (isAwakeStaticRest)
        {
            _timer.Stop();
            ResetTransforms();
            HideMoodCrossfadeUnderlay();
            if (_stateSet.Idle.Count > 0)
                PetImage.Source = _stateSet.Idle[0].Image;
            ScheduleNextRestTransition(now, GripPetState.Idle);
            return;
        }

        // Static resting states (Sleep after 10m, Hungry after 30m) stop the animation timer completely (0% CPU)
        if (_currentState is GripPetState.Sleep or GripPetState.Hungry && _activeFrames.Count <= 1)
        {
            _timer.Stop();
            ResetTransforms();
            HideMoodCrossfadeUnderlay();
            ScheduleNextRestTransition(now, _currentState);
            return;
        }

        _restTimer.Stop();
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
        StaticAwakeImage.Width = size;
        StaticAwakeImage.Height = size;
        SyncSiriAuraSizing();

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

        long now = NowMs();
        var desired = ResolveDesiredState(now);
        if (desired != _currentState)
        {
            // When Full or Satisfied finishes its 1-minute slow fade, refresh sleep baseline so it sleeps 10m later
            if (_currentState is GripPetState.Full or GripPetState.Satisfied && desired == GripPetState.Idle)
            {
                _lastActivityUtcMs = now;
                _idleAnimateUntilUtcMs = now;
            }
            SyncStateAndPlayback(forceResetFrame: true);
            return;
        }

        // After brief 10s idle animation, transition smoothly into calm awake static image (0% CPU)
        if (!PreviewState.HasValue && !AlwaysAnimate && _currentState == GripPetState.Idle && now >= _idleAnimateUntilUtcMs)
        {
            SyncStateAndPlayback(forceResetFrame: false);
            return;
        }

        if (_activeFrames.Count == 0)
        {
            _timer.Stop();
            return;
        }

        // Compute slow gradual fade-out progress during final 25s of 1-minute Full/Satisfied hold
        double moodFade = 0.0;
        if (!PreviewState.HasValue && _currentState is GripPetState.Full or GripPetState.Satisfied)
        {
            long untilMs = _currentState == GripPetState.Full ? _fullUntilUtcMs : _satisfiedUntilUtcMs;
            moodFade = ComputeMoodFadeProgress(now, untilMs);
            if (moodFade > 0.005 && _stateSet.Idle.Count > 0)
            {
                StaticAwakeImage.Source = _stateSet.Idle[0].Image;
                StaticAwakeImage.Visibility = Visibility.Visible;
                PetImage.Opacity = Math.Max(0.0, 1.0 - moodFade);
            }
            else
            {
                HideMoodCrossfadeUnderlay();
            }
        }
        else
        {
            HideMoodCrossfadeUnderlay();
        }

        if (_activeFrames.Count > 1)
        {
            _frameIndex = (_frameIndex + 1) % _activeFrames.Count;
            var current = _activeFrames[_frameIndex];
            PetImage.Source = current.Image;
            int scaledDelay = (int)Math.Round(current.DelayMs * (1.0 + moodFade * 1.35));
            _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(35, scaledDelay));
        }

        double phase = (_frameIndex / (double)Math.Max(1, _activeFrames.Count)) * Math.PI * 2.0;
        double damp = 1.0 - moodFade;
        if (_currentState == GripPetState.Drag)
        {
            BounceTransform.Y = -Math.Abs(Math.Sin(phase)) * Math.Max(1.0, _bounceAmp);
            TiltTransform.Angle = Math.Sin(phase) * 6.5;
        }
        else if (_currentState == GripPetState.Full)
        {
            BounceTransform.Y = Math.Abs(Math.Sin(phase)) * 1.0 * damp;
            TiltTransform.Angle = Math.Sin(phase) * 3.8 * damp;
        }
        else if (_currentState == GripPetState.Satisfied)
        {
            BounceTransform.Y = Math.Abs(Math.Sin(phase)) * 1.1 * damp;
            TiltTransform.Angle = Math.Sin(phase) * 5.2 * damp;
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
