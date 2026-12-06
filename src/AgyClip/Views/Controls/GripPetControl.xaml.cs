using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AgyClip.Models;
using UserControl = System.Windows.Controls.UserControl;

namespace AgyClip.Views.Controls;

/// <summary>
/// Lightweight multi-state activity bus so 502Clip interactions trigger dedicated desktop pet animations:
/// Idle (hover/active), React (copy/paste/save/screenshot/favorite), Drag (dragging strip), and Sleep (10s idle -> static 0% CPU).
/// </summary>
public static class GripPetActivityBus
{
    public static event Action<GripPetState>? StateTriggered;
    public static event Action<bool>? DragStateChanged;

    public static void Pulse() => WakeIdle();
    public static void WakeIdle() => StateTriggered?.Invoke(GripPetState.Idle);
    public static void PulseReact() => StateTriggered?.Invoke(GripPetState.React);
    public static void SetDragging(bool isDragging) => DragStateChanged?.Invoke(isDragging);
}

/// <summary>
/// High-clarity multi-state animated desktop-pet control supporting 32x32/16x16 pixel art, SVG paths,
/// and single/multi-state GIF/PNG images with smooth spring feedback and 0% CPU idle sleep.
/// </summary>
public partial class GripPetControl : UserControl
{
    private const long IdleSleepMs = 10_000;
    private const long ReactDurationMs = 2_200;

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
    private GripPetRenderedStateSet _stateSet = GripPetRenderedStateSet.Empty;
    private IReadOnlyList<GripPetRenderedFrame> _activeFrames = Array.Empty<GripPetRenderedFrame>();
    private GripPetState _currentState = GripPetState.Idle;
    private int _frameIndex;
    private double _bounceAmp;
    private long _lastActivityUtcMs;
    private long _reactUntilUtcMs;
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

    public GripPetControl()
    {
        InitializeComponent();
        _timer = new DispatcherTimer(DispatcherPriority.Render);
        _timer.Tick += OnFrameTick;
        _lastActivityUtcMs = NowMs();

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) SyncStateAndPlayback(forceResetFrame: false);
            else PauseToStatic();
        };
        Loaded += (_, _) =>
        {
            SubscribeBus();
            SyncStateAndPlayback(forceResetFrame: false);
        };
        Unloaded += (_, _) =>
        {
            UnsubscribeBus();
            _timer.Stop();
        };
        MouseEnter += (_, _) =>
        {
            if (PreviewState is null)
                WakeUp(GripPetState.Idle);
        };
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
        _lastActivityUtcMs = NowMs();
        SyncStateAndPlayback(forceResetFrame: true);
    }

    public void WakeUp(GripPetState trigger = GripPetState.Idle)
    {
        long now = NowMs();
        _lastActivityUtcMs = now;
        if (trigger == GripPetState.React)
        {
            _reactUntilUtcMs = now + ReactDurationMs;
            PlayPopSpring();
        }
        SyncStateAndPlayback(forceResetFrame: trigger == GripPetState.React);
    }

    private void PlayPopSpring()
    {
        if (!IsVisible || PetImage.Visibility != Visibility.Visible) return;
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.45 };
        var anim = new DoubleAnimation(1.13, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease };
        PopScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        PopScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void PauseToStatic()
    {
        _timer.Stop();
        _frameIndex = 0;
        ResetTransforms();
        var sleepFrames = _stateSet.Sleep;
        if (sleepFrames.Count > 0)
            PetImage.Source = sleepFrames[0].Image;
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
            ctrl.SubscribeBus();
            if (ctrl.PreviewState == GripPetState.React)
                ctrl.PlayPopSpring();
            ctrl.SyncStateAndPlayback(forceResetFrame: true);
        }
    }

    private void RebuildVisual()
    {
        _timer.Stop();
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
        if (now < _reactUntilUtcMs)
            return GripPetState.React;

        if (!AlwaysAnimate && (now - _lastActivityUtcMs >= IdleSleepMs))
            return GripPetState.Sleep;

        return GripPetState.Idle;
    }

    private void SyncStateAndPlayback(bool forceResetFrame)
    {
        if (!_stateSet.HasAnyFrames || !IsVisible)
        {
            _timer.Stop();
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

        // Sleep state settles calmly to its static resting frame (0% CPU)
        if (_currentState == GripPetState.Sleep && _activeFrames.Count <= 1)
        {
            _timer.Stop();
            ResetTransforms();
            return;
        }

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

        // Re-evaluate state transitions (e.g. React -> Idle after 2.2s, Idle -> Sleep after 10s)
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

        // Smooth expressive micro-motion per state
        double phase = (_frameIndex / (double)Math.Max(1, _activeFrames.Count)) * Math.PI * 2.0;
        if (_currentState == GripPetState.Drag)
        {
            BounceTransform.Y = -Math.Abs(Math.Sin(phase)) * Math.Max(1.0, _bounceAmp);
            TiltTransform.Angle = Math.Sin(phase) * 6.5;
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
