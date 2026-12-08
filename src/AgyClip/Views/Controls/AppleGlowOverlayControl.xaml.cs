using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AgyClip.Services;
using MediaColor = System.Windows.Media.Color;
using UserControl = System.Windows.Controls.UserControl;

namespace AgyClip.Views.Controls;

/// <summary>
/// Pure 2D GPU-composited Apple Intelligence-style flowing iridescent edge glow overlay
/// using smooth continuous 6-stop edge opacity masks (zero banding, zero DropShadowEffect/shaders,
/// 0% idle cost) across Standard, Horizontal, and Vertical modes.
/// </summary>
public partial class AppleGlowOverlayControl : UserControl
{
    private readonly RotateTransform _gradientRotate = new(0, 0.5, 0.5);
    private readonly LinearGradientBrush _warmPrismBrush;
    private readonly LinearGradientBrush _nebulaPrismBrush;
    private readonly DispatcherTimer _milestoneReleaseTimer;

    private bool _isPlayingFullGlow;
    private bool _isPlayingMilestoneGlow;
    private GripPetGlowKind? _activeSustainedMilestone;
    private int _animationGeneration;
    private double _currentAngle;

    public AppleGlowOverlayControl()
    {
        InitializeComponent();

        // Warm Sunset Apple Intelligence prism (Feed Satisfied)
        _warmPrismBrush = BuildPrismBrush(
            _gradientRotate,
            (MediaColor.FromRgb(0xFF, 0x7A, 0x1A), 0.00), // Brand Orange
            (MediaColor.FromRgb(0xFF, 0x4D, 0x8D), 0.22), // Cherry Rose
            (MediaColor.FromRgb(0xC0, 0x84, 0xFC), 0.44), // Soft Lilac
            (MediaColor.FromRgb(0x38, 0xBD, 0xF8), 0.66), // Sky Cyan
            (MediaColor.FromRgb(0xFA, 0xCC, 0x15), 0.85), // Warm Gold
            (MediaColor.FromRgb(0xFF, 0x7A, 0x1A), 1.00));

        // Iridescent Nebula Apple Intelligence prism (Pet Satisfied)
        _nebulaPrismBrush = BuildPrismBrush(
            _gradientRotate,
            (MediaColor.FromRgb(0x38, 0xBD, 0xF8), 0.00), // Sky Blue
            (MediaColor.FromRgb(0xA8, 0x55, 0xF7), 0.22), // Apple Intelligence Violet
            (MediaColor.FromRgb(0xEC, 0x48, 0x99), 0.44), // Blush Magenta
            (MediaColor.FromRgb(0xFB, 0x92, 0x3C), 0.66), // Warm Peach
            (MediaColor.FromRgb(0x34, 0xD3, 0x99), 0.86), // Luminous Mint
            (MediaColor.FromRgb(0x38, 0xBD, 0xF8), 1.00));

        _milestoneReleaseTimer = new DispatcherTimer(DispatcherPriority.Background);
        _milestoneReleaseTimer.Tick += (_, _) =>
        {
            _milestoneReleaseTimer.Stop();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long remaining = GripPetActivityBus.GetMilestoneRemainingIdleMs(now);
            if (remaining > 120)
            {
                _milestoneReleaseTimer.Interval = TimeSpan.FromMilliseconds(remaining + 80);
                _milestoneReleaseTimer.Start();
                return;
            }
            GripPetActivityBus.ReleaseMilestoneHoldIfExpired(now);
            FadeOutSustainedMilestoneGlow();
        };

        ApplyBrush(_warmPrismBrush);
        SizeChanged += (_, _) => SyncClipAndSpread();

        Loaded += (_, _) =>
        {
            SyncClipAndSpread();
            GripPetActivityBus.GlowTriggered -= OnGlowTriggered;
            GripPetActivityBus.GlowTriggered += OnGlowTriggered;
            GripPetActivityBus.MilestoneHoldKeepAlive -= OnMilestoneKeepAlive;
            GripPetActivityBus.MilestoneHoldKeepAlive += OnMilestoneKeepAlive;
            GripPetActivityBus.MilestoneHoldReleased -= OnMilestoneReleased;
            GripPetActivityBus.MilestoneHoldReleased += OnMilestoneReleased;
        };
        Unloaded += (_, _) =>
        {
            GripPetActivityBus.GlowTriggered -= OnGlowTriggered;
            GripPetActivityBus.MilestoneHoldKeepAlive -= OnMilestoneKeepAlive;
            GripPetActivityBus.MilestoneHoldReleased -= OnMilestoneReleased;
            StopAndHide();
        };
    }

    public static (double VSpread, double HSpread, double RimThickness) ComputeSpreadMetrics(double width, double height, bool isMilestone)
    {
        // Standard Panel gets a much wider, richer lush inner edge glow; compact strips stay sleek and balanced
        bool isStandardPanel = width >= 240.0 && height >= 240.0;
        if (isStandardPanel)
        {
            double v = Math.Min(48.0, Math.Max(34.0, height * 0.11));
            double h = Math.Min(48.0, Math.Max(34.0, width * 0.14));
            double rim = isMilestone ? 3.2 : 2.8;
            return (v, h, rim);
        }

        double sv = Math.Min(22.0, Math.Max(12.0, height * 0.34));
        double sh = Math.Min(22.0, Math.Max(12.0, width * 0.24));
        double srim = isMilestone ? 2.2 : 1.8;
        return (sv, sh, srim);
    }

    private void SyncClipAndSpread()
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 2 || h <= 2) return;

        var clip = new RectangleGeometry(new Rect(0, 0, w, h), 14, 14);
        clip.Freeze();
        AuraHost.Clip = clip;

        var (vSpread, hSpread, rim) = ComputeSpreadMetrics(w, h, _isPlayingMilestoneGlow);
        TopGlow.Height = vSpread;
        BottomGlow.Height = vSpread;
        LeftGlow.Width = hSpread;
        RightGlow.Width = hSpread;
        RimBorder.BorderThickness = new Thickness(rim);
    }

    private void OnMilestoneKeepAlive(GripPetGlowKind kind)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnMilestoneKeepAlive(kind));
            return;
        }
        if (PresentationSource.FromVisual(this) is null) return;

        // Keep sustained milestone glow alive continuously while user keeps clicking/petting!
        if (_activeSustainedMilestone != kind || !_isPlayingMilestoneGlow)
        {
            OnGlowTriggered(kind);
            return;
        }
        RescheduleMilestoneReleaseTimer();
    }

    private void OnMilestoneReleased()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(OnMilestoneReleased);
            return;
        }
        FadeOutSustainedMilestoneGlow();
    }

    private void OnGlowTriggered(GripPetGlowKind kind)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnGlowTriggered(kind));
            return;
        }

        if (PresentationSource.FromVisual(this) is null)
            return;

        bool isMilestone = kind is GripPetGlowKind.FeedFullMilestone or GripPetGlowKind.PetBlissMilestone;
        bool isFull = isMilestone || kind is GripPetGlowKind.FeedSatisfied or GripPetGlowKind.PetSatisfied;
        if (!isMilestone && _isPlayingMilestoneGlow)
            return;
        if (!isFull && _isPlayingFullGlow)
            return;

        var brush = kind is GripPetGlowKind.FeedStep or GripPetGlowKind.FeedSatisfied or GripPetGlowKind.FeedFullMilestone
            ? _warmPrismBrush
            : _nebulaPrismBrush;
        ApplyBrush(brush);
        SyncClipAndSpread();
        SyncLayerOpacitiesForTheme();

        if (kind == GripPetGlowKind.FeedFullMilestone)
            PlayFeedFullRhythmGlow();
        else if (kind == GripPetGlowKind.PetBlissMilestone)
            PlayPetBlissRhythmGlow();
        else if (isFull)
            PlayFullSatisfactionGlow();
        else if (kind == GripPetGlowKind.CopyFlash)
            PlayCopySingleFlash();
        else
            PlayStepMicroPulse();
    }

    private void SyncLayerOpacitiesForTheme()
    {
        bool dark = AppThemeService.IsDark;
        AuraHost.Opacity = dark ? 0.84 : 0.68;
        RimBorder.Opacity = dark ? 0.96 : 0.88;
    }

    private void PlayCopySingleFlash()
    {
        int gen = ++_animationGeneration;
        _isPlayingFullGlow = false;
        GlowRoot.Visibility = Visibility.Visible;

        double startAngle = _currentAngle % 360.0;
        double endAngle = startAngle + 180.0;
        _currentAngle = endAngle % 360.0;

        var rotAnim = new DoubleAnimation(startAngle, endAngle, TimeSpan.FromMilliseconds(580))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        _gradientRotate.BeginAnimation(RotateTransform.AngleProperty, rotAnim);

        var opAnim = new DoubleAnimationUsingKeyFrames();
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.92, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(110)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(580)), new QuinticEase { EasingMode = EasingMode.EaseInOut }));
        opAnim.Completed += (_, _) =>
        {
            if (gen == _animationGeneration)
                GlowRoot.Visibility = Visibility.Collapsed;
        };
        GlowRoot.BeginAnimation(OpacityProperty, opAnim);
    }

    private void PlayStepMicroPulse()
    {
        int gen = ++_animationGeneration;
        _isPlayingFullGlow = false;
        GlowRoot.Visibility = Visibility.Visible;

        double startAngle = _currentAngle % 360.0;
        double endAngle = startAngle + 55.0;
        _currentAngle = endAngle;

        var rotAnim = new DoubleAnimation(startAngle, endAngle, TimeSpan.FromMilliseconds(440))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        _gradientRotate.BeginAnimation(RotateTransform.AngleProperty, rotAnim);

        var opAnim = new DoubleAnimationUsingKeyFrames();
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.45, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(440)), new QuadraticEase { EasingMode = EasingMode.EaseInOut }));
        opAnim.Completed += (_, _) =>
        {
            if (gen == _animationGeneration)
                GlowRoot.Visibility = Visibility.Collapsed;
        };
        GlowRoot.BeginAnimation(OpacityProperty, opAnim);
    }

    private void PlayFullSatisfactionGlow()
    {
        // Calm single-breath swell (1.7s) for regular 3-feed / 6-scroll steps, leaving unmistakable rhythmic headroom for milestones
        int gen = ++_animationGeneration;
        _isPlayingFullGlow = true;
        _isPlayingMilestoneGlow = false;
        GlowRoot.Visibility = Visibility.Visible;

        double startAngle = _currentAngle % 360.0;
        double endAngle = startAngle + 300.0;
        _currentAngle = endAngle % 360.0;

        var rotAnim = new DoubleAnimation(startAngle, endAngle, TimeSpan.FromMilliseconds(1700))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        _gradientRotate.BeginAnimation(RotateTransform.AngleProperty, rotAnim);

        var opAnim = new DoubleAnimationUsingKeyFrames();
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.90, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(320)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1700)), new QuinticEase { EasingMode = EasingMode.EaseInOut }));
        opAnim.Completed += (_, _) =>
        {
            if (gen == _animationGeneration)
            {
                _isPlayingFullGlow = false;
                GlowRoot.Visibility = Visibility.Collapsed;
            }
        };
        GlowRoot.BeginAnimation(OpacityProperty, opAnim);
    }

    private void PlayFeedFullRhythmGlow()
    {
        // 30-feed "Full" rhythmic opening beat ("short-short · rest · bold long"), then sustains seamlessly while user keeps interacting (>10s idle to release)!
        int gen = ++_animationGeneration;
        _isPlayingFullGlow = true;
        _isPlayingMilestoneGlow = true;
        _activeSustainedMilestone = GripPetGlowKind.FeedFullMilestone;
        SyncClipAndSpread();
        GlowRoot.Visibility = Visibility.Visible;

        double startAngle = _currentAngle % 360.0;
        var rotAnim = new DoubleAnimation(startAngle, startAngle + 360.0, TimeSpan.FromMilliseconds(1600))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        _gradientRotate.BeginAnimation(RotateTransform.AngleProperty, rotAnim);

        var opAnim = new DoubleAnimationUsingKeyFrames();
        // Beat 1: crisp quick flash
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(140)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.06, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(340)), new QuadraticEase { EasingMode = EasingMode.EaseIn }));
        // Beat 2: immediate double-tap flash
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(480)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.06, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(680)), new QuadraticEase { EasingMode = EasingMode.EaseIn }));
        // Intentional rhythmic pause (280ms dark beat)
        opAnim.KeyFrames.Add(new LinearDoubleKeyFrame(0.06, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(960))));
        // Beat 3: bold full glow that transitions smoothly into sustained rhythmic breathing
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1220)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.86, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2200)), new SineEase { EasingMode = EasingMode.EaseInOut }));
        opAnim.Completed += (_, _) =>
        {
            if (gen == _animationGeneration && _isPlayingMilestoneGlow)
                StartSustainedMilestoneBreathing(isFullWarm: true);
        };
        GlowRoot.BeginAnimation(OpacityProperty, opAnim);
        RescheduleMilestoneReleaseTimer();
    }

    private void PlayPetBlissRhythmGlow()
    {
        // 30s-petting "Satisfied" rhythmic opening (progressively deeper soothing waves), then sustains seamlessly while user keeps interacting (>10s idle to release)!
        int gen = ++_animationGeneration;
        _isPlayingFullGlow = true;
        _isPlayingMilestoneGlow = true;
        _activeSustainedMilestone = GripPetGlowKind.PetBlissMilestone;
        SyncClipAndSpread();
        GlowRoot.Visibility = Visibility.Visible;

        double startAngle = _currentAngle % 360.0;
        var rotAnim = new DoubleAnimation(startAngle, startAngle + 360.0, TimeSpan.FromMilliseconds(2800))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        _gradientRotate.BeginAnimation(RotateTransform.AngleProperty, rotAnim);

        var opAnim = new DoubleAnimationUsingKeyFrames();
        // Wave 1 (1.08s): warm gentle inhale/exhale
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(380)), new SineEase { EasingMode = EasingMode.EaseOut }));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.16, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1080)), new SineEase { EasingMode = EasingMode.EaseInOut }));
        // Wave 2 (1.60s): deeper, slower purr breath
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1720)), new SineEase { EasingMode = EasingMode.EaseOut }));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.22, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2680)), new SineEase { EasingMode = EasingMode.EaseInOut }));
        // Wave 3 rises smoothly into sustained soothing nebula breathing
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.92, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(3500)), new SineEase { EasingMode = EasingMode.EaseInOut }));
        opAnim.Completed += (_, _) =>
        {
            if (gen == _animationGeneration && _isPlayingMilestoneGlow)
                StartSustainedMilestoneBreathing(isFullWarm: false);
        };
        GlowRoot.BeginAnimation(OpacityProperty, opAnim);
        RescheduleMilestoneReleaseTimer();
    }

    private void StartSustainedMilestoneBreathing(bool isFullWarm)
    {
        var breathe = new DoubleAnimation(
            isFullWarm ? 0.52 : 0.42,
            0.98,
            TimeSpan.FromMilliseconds(isFullWarm ? 880 : 1750))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        GlowRoot.BeginAnimation(OpacityProperty, breathe);
    }

    private void RescheduleMilestoneReleaseTimer()
    {
        _milestoneReleaseTimer.Stop();
        _milestoneReleaseTimer.Interval = TimeSpan.FromMilliseconds(GripPetActivityBus.MilestoneGlowIdleReleaseMs + 100);
        _milestoneReleaseTimer.Start();
    }

    private void FadeOutSustainedMilestoneGlow()
    {
        _milestoneReleaseTimer.Stop();
        if (!_isPlayingMilestoneGlow) return;
        int gen = ++_animationGeneration;
        _isPlayingMilestoneGlow = false;
        _activeSustainedMilestone = null;

        var fade = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(1400))
        {
            EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseInOut }
        };
        fade.Completed += (_, _) =>
        {
            if (gen == _animationGeneration)
            {
                _isPlayingFullGlow = false;
                _gradientRotate.BeginAnimation(RotateTransform.AngleProperty, null);
                GlowRoot.Visibility = Visibility.Collapsed;
                SyncClipAndSpread();
            }
        };
        GlowRoot.BeginAnimation(OpacityProperty, fade);
    }

    private void StopAndHide()
    {
        _milestoneReleaseTimer.Stop();
        _animationGeneration++;
        _isPlayingFullGlow = false;
        _isPlayingMilestoneGlow = false;
        _activeSustainedMilestone = null;
        GlowRoot.BeginAnimation(OpacityProperty, null);
        _gradientRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        GlowRoot.Opacity = 0;
        GlowRoot.Visibility = Visibility.Collapsed;
    }

    private void ApplyBrush(LinearGradientBrush brush)
    {
        TopGlow.Fill = brush;
        BottomGlow.Fill = brush;
        LeftGlow.Fill = brush;
        RightGlow.Fill = brush;
        RimBorder.BorderBrush = brush;
    }

    private static LinearGradientBrush BuildPrismBrush(RotateTransform rotateTransform, params (MediaColor Color, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(1, 1),
            RelativeTransform = rotateTransform
        };
        foreach (var (c, o) in stops)
            brush.GradientStops.Add(new GradientStop(c, o));
        return brush;
    }
}
