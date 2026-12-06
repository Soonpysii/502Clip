using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using AgyClip.Models;
using UserControl = System.Windows.Controls.UserControl;

namespace AgyClip.Views.Controls;

/// <summary>
/// Lightweight activity pulse bus so any 502Clip feature interaction wakes the desktop pet
/// immediately, while letting it rest into a static frame after 10 seconds of inactivity.
/// </summary>
public static class GripPetActivityBus
{
    public static event Action? ActivityPulsed;
    public static void Pulse() => ActivityPulsed?.Invoke();
}

/// <summary>
/// Lightweight animated desktop-pet control that replaces the drag-grip dots when a ".502pet"
/// cartoon icon is selected. Animates smoothly while the user interacts with 502Clip and
/// settles onto its calm resting static frame (frames[0], 0% CPU) after 10 seconds of idle.
/// </summary>
public partial class GripPetControl : UserControl
{
    private const long IdleSleepMs = 10_000;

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

    private readonly DispatcherTimer _timer;
    private IReadOnlyList<GripPetRenderedFrame> _frames = Array.Empty<GripPetRenderedFrame>();
    private int _frameIndex;
    private double _bounceAmp;
    private long _lastActivityUtcMs;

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

    public GripPetControl()
    {
        InitializeComponent();
        _timer = new DispatcherTimer(DispatcherPriority.Render);
        _timer.Tick += OnFrameTick;
        _lastActivityUtcMs = NowMs();

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) WakeUp();
            else RestStatic();
        };
        Loaded += (_, _) =>
        {
            GripPetActivityBus.ActivityPulsed -= OnExternalActivityPulsed;
            GripPetActivityBus.ActivityPulsed += OnExternalActivityPulsed;
            WakeUp();
        };
        Unloaded += (_, _) =>
        {
            GripPetActivityBus.ActivityPulsed -= OnExternalActivityPulsed;
            _timer.Stop();
        };
        MouseEnter += (_, _) => WakeUp();
    }

    private void OnExternalActivityPulsed()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(WakeUp);
            return;
        }
        WakeUp();
    }

    public void WakeUp()
    {
        _lastActivityUtcMs = NowMs();
        SyncPlaybackState();
    }

    private void RestStatic()
    {
        _timer.Stop();
        _frameIndex = 0;
        BounceTransform.Y = 0;
        if (_frames.Count > 0)
            PetImage.Source = _frames[0].Image;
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
            ctrl.SyncPlaybackState();
        }
    }

    private void RebuildVisual()
    {
        _timer.Stop();
        _frameIndex = 0;
        BounceTransform.Y = 0;

        var pet = Pet;
        _bounceAmp = pet?.BouncePx ?? 0.0;
        _frames = GripPetRenderer.RenderFrames(pet);

        if (_frames.Count == 0)
        {
            PetImage.Source = null;
            PetImage.Visibility = Visibility.Collapsed;
            SyncSizingAndDots();
            return;
        }

        bool isPixel = string.Equals(pet?.Mode, "pixel", StringComparison.OrdinalIgnoreCase);
        RenderOptions.SetBitmapScalingMode(PetImage, isPixel ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);

        DotsVerticalPath.Visibility = Visibility.Collapsed;
        DotsHorizontalText.Visibility = Visibility.Collapsed;
        PetImage.Width = PetSize;
        PetImage.Height = PetSize;
        PetImage.Source = _frames[0].Image;
        PetImage.Visibility = Visibility.Visible;

        _lastActivityUtcMs = NowMs();
        SyncPlaybackState();
    }

    private void SyncSizingAndDots()
    {
        PetImage.Width = PetSize;
        PetImage.Height = PetSize;

        if (_frames.Count > 0)
        {
            DotsVerticalPath.Visibility = Visibility.Collapsed;
            DotsHorizontalText.Visibility = Visibility.Collapsed;
            PetImage.Visibility = Visibility.Visible;
        }
        else
        {
            PetImage.Visibility = Visibility.Collapsed;
            DotsVerticalPath.Visibility = IsHorizontalGrip ? Visibility.Collapsed : Visibility.Visible;
            DotsHorizontalText.Visibility = IsHorizontalGrip ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void SyncPlaybackState()
    {
        bool hasAnimation = _frames.Count > 1 || (_frames.Count == 1 && _bounceAmp > 0.05);
        bool withinActiveWindow = AlwaysAnimate || (NowMs() - _lastActivityUtcMs < IdleSleepMs);
        bool shouldAnimate = IsVisible && IsLoaded && hasAnimation && withinActiveWindow;

        if (!shouldAnimate)
        {
            RestStatic();
            return;
        }

        int delayMs = _frames.Count > 1
            ? _frames[_frameIndex % _frames.Count].DelayMs
            : 260;
        _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(40, delayMs));
        if (!_timer.IsEnabled)
            _timer.Start();
    }

    private void OnFrameTick(object? sender, EventArgs e)
    {
        if (!IsVisible || _frames.Count == 0)
        {
            RestStatic();
            return;
        }

        if (!AlwaysAnimate && (NowMs() - _lastActivityUtcMs >= IdleSleepMs))
        {
            RestStatic();
            return;
        }

        _frameIndex = (_frameIndex + 1) % Math.Max(1, _frames.Count);
        if (_frames.Count > 1)
        {
            var frame = _frames[_frameIndex];
            PetImage.Source = frame.Image;
            _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(40, frame.DelayMs));
        }

        if (_bounceAmp > 0.05)
        {
            double phase = (_frameIndex % 2 == 0) ? -_bounceAmp * 0.5 : _bounceAmp * 0.5;
            BounceTransform.Y = phase;
        }
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
