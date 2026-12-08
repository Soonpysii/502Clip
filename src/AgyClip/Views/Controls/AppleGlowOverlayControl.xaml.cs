using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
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

    private bool _isPlayingFullGlow;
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

        ApplyBrush(_warmPrismBrush);
        SizeChanged += (_, _) => SyncClipAndSpread();

        Loaded += (_, _) =>
        {
            SyncClipAndSpread();
            GripPetActivityBus.GlowTriggered -= OnGlowTriggered;
            GripPetActivityBus.GlowTriggered += OnGlowTriggered;
        };
        Unloaded += (_, _) =>
        {
            GripPetActivityBus.GlowTriggered -= OnGlowTriggered;
            StopAndHide();
        };
    }

    private void SyncClipAndSpread()
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 2 || h <= 2) return;

        var clip = new RectangleGeometry(new Rect(0, 0, w, h), 14, 14);
        clip.Freeze();
        AuraHost.Clip = clip;

        // Keep glow spread harmonious on both slim compact strips and full standard panel
        double vSpread = Math.Min(24.0, Math.Max(12.0, h * 0.34));
        double hSpread = Math.Min(24.0, Math.Max(12.0, w * 0.24));
        TopGlow.Height = vSpread;
        BottomGlow.Height = vSpread;
        LeftGlow.Width = hSpread;
        RightGlow.Width = hSpread;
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
        if (!isFull && _isPlayingFullGlow)
            return;

        var brush = kind is GripPetGlowKind.FeedStep or GripPetGlowKind.FeedSatisfied or GripPetGlowKind.FeedFullMilestone
            ? _warmPrismBrush
            : _nebulaPrismBrush;
        ApplyBrush(brush);
        SyncClipAndSpread();
        SyncLayerOpacitiesForTheme();

        if (isMilestone)
            PlayMilestoneCelebrationGlow();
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
        AuraHost.Opacity = dark ? 0.78 : 0.62;
        RimBorder.Opacity = dark ? 0.94 : 0.84;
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
        int gen = ++_animationGeneration;
        _isPlayingFullGlow = true;
        GlowRoot.Visibility = Visibility.Visible;

        double startAngle = _currentAngle % 360.0;
        double endAngle = startAngle + 450.0;
        _currentAngle = endAngle % 360.0;

        var rotAnim = new DoubleAnimation(startAngle, endAngle, TimeSpan.FromMilliseconds(2400))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        _gradientRotate.BeginAnimation(RotateTransform.AngleProperty, rotAnim);

        var opAnim = new DoubleAnimationUsingKeyFrames();
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.84, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(960)), new SineEase { EasingMode = EasingMode.EaseInOut }));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1680)), new SineEase { EasingMode = EasingMode.EaseInOut }));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2400)), new QuinticEase { EasingMode = EasingMode.EaseInOut }));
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

    private void PlayMilestoneCelebrationGlow()
    {
        int gen = ++_animationGeneration;
        _isPlayingFullGlow = true;
        GlowRoot.Visibility = Visibility.Visible;

        double startAngle = _currentAngle % 360.0;
        double endAngle = startAngle + 720.0; // Two full iridescent prism sweeps over 4.2s
        _currentAngle = endAngle % 360.0;

        var rotAnim = new DoubleAnimation(startAngle, endAngle, TimeSpan.FromMilliseconds(4200))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        _gradientRotate.BeginAnimation(RotateTransform.AngleProperty, rotAnim);

        // Distinct triple-pulse celebration rhythm so 30x Full / 30s Satisfied milestones feel unmistakable
        var opAnim = new DoubleAnimationUsingKeyFrames();
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.28, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(920)), new SineEase { EasingMode = EasingMode.EaseInOut }));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1480)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.28, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2180)), new SineEase { EasingMode = EasingMode.EaseInOut }));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2760)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(4200)), new QuinticEase { EasingMode = EasingMode.EaseInOut }));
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

    private void StopAndHide()
    {
        _animationGeneration++;
        _isPlayingFullGlow = false;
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
