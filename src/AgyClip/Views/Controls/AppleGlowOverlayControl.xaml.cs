using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using AgyClip.Services;
using MediaColor = System.Windows.Media.Color;
using MediaPoint = System.Windows.Point;
using UserControl = System.Windows.Controls.UserControl;

namespace AgyClip.Views.Controls;

/// <summary>
/// Pure 2D GPU-composited Apple Intelligence-style flowing iridescent edge glow overlay
/// with continuous smooth interaction keep-alive, steady high-speed milestone rotation,
/// and unclipped 4-point sparkle particle drift from the desktop pet anchor
/// (zero banding, zero DropShadowEffect/shaders, 0% idle cost) across Standard, Horizontal, and Vertical modes.
/// </summary>
public partial class AppleGlowOverlayControl : UserControl
{
    public const int NormalStepRotationPeriodMs = 3800;
    public const int FeedFullRotationPeriodMs = 1100;
    public const int PetBlissRotationPeriodMs = 1450;
    private const int StepKeepAliveIdleMs = 1150;
    private const int SparkleSpawnIntervalMs = 340;
    private const int MaxActiveSparkles = 14;

    private static readonly Geometry FourPointStarGeometry = CreateFrozenStarGeometry();
    private static readonly SolidColorBrush[] WarmSparkleBrushes =
    [
        CreateFrozenBrush(0xFA, 0xCC, 0x15), // Warm Gold
        CreateFrozenBrush(0xFF, 0x7A, 0x1A), // Sunset Orange
        CreateFrozenBrush(0xFF, 0x4D, 0x8D), // Cherry Rose
        CreateFrozenBrush(0xFD, 0xBA, 0x74), // Soft Apricot
        CreateFrozenBrush(0xFF, 0xF7, 0xED), // Cream Spark
        CreateFrozenBrush(0xC0, 0x84, 0xFC)  // Soft Lilac
    ];
    private static readonly SolidColorBrush[] NebulaSparkleBrushes =
    [
        CreateFrozenBrush(0x38, 0xBD, 0xF8), // Sky Cyan
        CreateFrozenBrush(0xA8, 0x55, 0xF7), // Nebula Violet
        CreateFrozenBrush(0xF4, 0x72, 0xB6), // Blush Pink
        CreateFrozenBrush(0x34, 0xD3, 0x99), // Luminous Mint
        CreateFrozenBrush(0xE0, 0xF2, 0xFE), // Starlight Ice
        CreateFrozenBrush(0xC0, 0x84, 0xFC)  // Prism Lilac
    ];

    private readonly RotateTransform _gradientRotate = new(0, 0.5, 0.5);
    private readonly LinearGradientBrush _warmPrismBrush;
    private readonly LinearGradientBrush _nebulaPrismBrush;
    private readonly DispatcherTimer _stepIdleTimer;
    private readonly DispatcherTimer _milestoneReleaseTimer;
    private readonly DispatcherTimer _sparkleSpawnTimer;
    private readonly Random _rng = new();

    private bool _isPlayingContinuousStep;
    private bool _isStepFadingOut;
    private bool _isPlayingMilestoneGlow;
    private bool _isTransferGlowActive;
    private GripPetGlowKind? _activeSustainedMilestone;
    private bool _activeMilestoneIsWarm;
    private int _animationGeneration;
    private double _currentAngle;

    public AppleGlowOverlayControl()
    {
        InitializeComponent();

        // Warm Sunset Apple Intelligence prism (Feed)
        _warmPrismBrush = BuildPrismBrush(
            _gradientRotate,
            (MediaColor.FromRgb(0xFF, 0x7A, 0x1A), 0.00), // Brand Orange
            (MediaColor.FromRgb(0xFF, 0x4D, 0x8D), 0.22), // Cherry Rose
            (MediaColor.FromRgb(0xC0, 0x84, 0xFC), 0.44), // Soft Lilac
            (MediaColor.FromRgb(0x38, 0xBD, 0xF8), 0.66), // Sky Cyan
            (MediaColor.FromRgb(0xFA, 0xCC, 0x15), 0.85), // Warm Gold
            (MediaColor.FromRgb(0xFF, 0x7A, 0x1A), 1.00));

        // Iridescent Nebula Apple Intelligence prism (Pet)
        _nebulaPrismBrush = BuildPrismBrush(
            _gradientRotate,
            (MediaColor.FromRgb(0x38, 0xBD, 0xF8), 0.00), // Sky Blue
            (MediaColor.FromRgb(0xA8, 0x55, 0xF7), 0.22), // Apple Intelligence Violet
            (MediaColor.FromRgb(0xEC, 0x48, 0x99), 0.44), // Blush Magenta
            (MediaColor.FromRgb(0xFB, 0x92, 0x3C), 0.66), // Warm Peach
            (MediaColor.FromRgb(0x34, 0xD3, 0x99), 0.86), // Luminous Mint
            (MediaColor.FromRgb(0x38, 0xBD, 0xF8), 1.00));

        _stepIdleTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(StepKeepAliveIdleMs)
        };
        _stepIdleTimer.Tick += (_, _) =>
        {
            _stepIdleTimer.Stop();
            FadeOutContinuousStepGlow();
        };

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

        _sparkleSpawnTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(SparkleSpawnIntervalMs)
        };
        _sparkleSpawnTimer.Tick += (_, _) =>
        {
            if (!_isPlayingMilestoneGlow || !IsVisible)
            {
                _sparkleSpawnTimer.Stop();
                return;
            }
            int count = _rng.Next(1, 3);
            SpawnSparkleWave(_activeMilestoneIsWarm, count, isInitialBurst: false);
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
            GripPetActivityBus.TransferGlowChanged -= OnTransferGlowChanged;
            GripPetActivityBus.TransferGlowChanged += OnTransferGlowChanged;
            GripPetActivityBus.EffectsPreferenceChanged -= OnEffectsPreferenceChanged;
            GripPetActivityBus.EffectsPreferenceChanged += OnEffectsPreferenceChanged;
            if (_isTransferGlowActive && !_isPlayingMilestoneGlow && GripPetActivityBus.IsEdgeGlowEnabled)
                StartTransferGlow();
        };
        Unloaded += (_, _) =>
        {
            GripPetActivityBus.GlowTriggered -= OnGlowTriggered;
            GripPetActivityBus.MilestoneHoldKeepAlive -= OnMilestoneKeepAlive;
            GripPetActivityBus.MilestoneHoldReleased -= OnMilestoneReleased;
            GripPetActivityBus.TransferGlowChanged -= OnTransferGlowChanged;
            GripPetActivityBus.EffectsPreferenceChanged -= OnEffectsPreferenceChanged;
            StopAndHide();
        };
    }

    public static int GetRotationPeriodMs(GripPetGlowKind kind) => kind switch
    {
        GripPetGlowKind.FeedFullMilestone => FeedFullRotationPeriodMs,
        GripPetGlowKind.PetBlissMilestone => PetBlissRotationPeriodMs,
        _ => NormalStepRotationPeriodMs
    };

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
        PetFxCanvas.Clip = clip;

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

    private void OnEffectsPreferenceChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(OnEffectsPreferenceChanged);
            return;
        }

        if (!GripPetActivityBus.IsEdgeGlowEnabled)
        {
            StopAndHide();
            return;
        }

        if (!GripPetActivityBus.IsPetSparkleEnabled)
        {
            _sparkleSpawnTimer.Stop();
            PetFxCanvas.Children.Clear();
        }

        if (_isTransferGlowActive && !_isPlayingMilestoneGlow && PresentationSource.FromVisual(this) is not null)
            StartTransferGlow();
    }

    private void OnGlowTriggered(GripPetGlowKind kind)
    {
        if (!GripPetActivityBus.IsEdgeGlowEnabled)
            return;

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnGlowTriggered(kind));
            return;
        }

        if (PresentationSource.FromVisual(this) is null)
            return;

        bool isMilestone = kind is GripPetGlowKind.FeedFullMilestone or GripPetGlowKind.PetBlissMilestone;
        if (!isMilestone && _isPlayingMilestoneGlow)
            return;

        if (kind == GripPetGlowKind.CopyFlash)
        {
            if (_isPlayingContinuousStep) return;
            ApplyBrush(_nebulaPrismBrush);
            SyncClipAndSpread();
            SyncLayerOpacitiesForTheme();
            PlayCopySingleFlash();
            return;
        }

        bool isWarm = kind is GripPetGlowKind.FeedStep or GripPetGlowKind.FeedSatisfied or GripPetGlowKind.FeedFullMilestone;
        ApplyBrush(isWarm ? _warmPrismBrush : _nebulaPrismBrush);
        SyncClipAndSpread();
        SyncLayerOpacitiesForTheme();

        if (isMilestone)
            PlaySustainedMilestoneGlow(kind, isWarm);
        else
            PlayOrExtendContinuousStepGlow();
    }

    private void SyncLayerOpacitiesForTheme()
    {
        bool dark = AppThemeService.IsDark;
        AuraHost.Opacity = dark ? 0.86 : 0.70;
        RimBorder.Opacity = dark ? 0.96 : 0.88;
    }

    private void PlayCopySingleFlash()
    {
        int gen = ++_animationGeneration;
        _stepIdleTimer.Stop();
        _isPlayingContinuousStep = false;
        _isStepFadingOut = false;
        GlowRoot.Visibility = Visibility.Visible;

        double startAngle = ReadLiveAngle();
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

    private void PlayOrExtendContinuousStepGlow()
    {
        // Continuous smooth interaction glow: never shuts off mid-scroll/mid-feed; only fades out after >1.15s of inactivity
        if (_isPlayingContinuousStep && !_isStepFadingOut && GlowRoot.Visibility == Visibility.Visible)
        {
            ResetStepIdleTimer();
            return;
        }

        bool wasFadingOut = _isStepFadingOut;
        _animationGeneration++;
        _isPlayingContinuousStep = true;
        _isStepFadingOut = false;
        GlowRoot.Visibility = Visibility.Visible;

        if (!wasFadingOut)
            StartContinuousRotation(NormalStepRotationPeriodMs);

        var riseAnim = new DoubleAnimation(0.64, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        GlowRoot.BeginAnimation(OpacityProperty, riseAnim);
        ResetStepIdleTimer();
    }

    private void ResetStepIdleTimer()
    {
        _stepIdleTimer.Stop();
        _stepIdleTimer.Start();
    }

    private void OnTransferGlowChanged(bool active)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnTransferGlowChanged(active));
            return;
        }
        if (PresentationSource.FromVisual(this) is null)
        {
            _isTransferGlowActive = active;
            return;
        }

        _isTransferGlowActive = active;
        if (active && GripPetActivityBus.IsEdgeGlowEnabled)
        {
            if (!_isPlayingMilestoneGlow)
                StartTransferGlow();
        }
        else if (!_isPlayingMilestoneGlow && !_isPlayingContinuousStep)
        {
            FadeOutTransferGlow();
        }
    }

    private void StartTransferGlow()
    {
        _stepIdleTimer.Stop();
        _animationGeneration++;
        _isPlayingContinuousStep = false;
        _isStepFadingOut = false;
        ApplyBrush(_nebulaPrismBrush);
        SyncClipAndSpread();
        SyncLayerOpacitiesForTheme();
        GlowRoot.Visibility = Visibility.Visible;
        StartContinuousRotation(1600);
        GlowRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(0.94, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void FadeOutTransferGlow()
    {
        int gen = ++_animationGeneration;
        var fade = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(520))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };
        fade.Completed += (_, _) =>
        {
            if (gen == _animationGeneration && !_isTransferGlowActive && !_isPlayingMilestoneGlow && !_isPlayingContinuousStep)
            {
                _currentAngle = ReadLiveAngle();
                _gradientRotate.BeginAnimation(RotateTransform.AngleProperty, null);
                GlowRoot.Visibility = Visibility.Collapsed;
            }
        };
        GlowRoot.BeginAnimation(OpacityProperty, fade);
    }

    private void FadeOutContinuousStepGlow()
    {
        if (!_isPlayingContinuousStep || _isPlayingMilestoneGlow) return;
        if (_isTransferGlowActive) { StartTransferGlow(); return; }
        int gen = ++_animationGeneration;
        _isStepFadingOut = true;

        var fade = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(560))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };
        fade.Completed += (_, _) =>
        {
            if (gen == _animationGeneration && !_isPlayingMilestoneGlow)
            {
                _isPlayingContinuousStep = false;
                _isStepFadingOut = false;
                _currentAngle = ReadLiveAngle();
                _gradientRotate.BeginAnimation(RotateTransform.AngleProperty, null);
                GlowRoot.Visibility = Visibility.Collapsed;
            }
        };
        GlowRoot.BeginAnimation(OpacityProperty, fade);
    }

    private void PlaySustainedMilestoneGlow(GripPetGlowKind kind, bool isWarm)
    {
        // Steady high-opacity accelerated prism flow (no opacity dipping/breathing) + unclipped sparkle particle drift
        _stepIdleTimer.Stop();
        _animationGeneration++;
        _isPlayingContinuousStep = false;
        _isStepFadingOut = false;
        _isPlayingMilestoneGlow = true;
        _activeSustainedMilestone = kind;
        _activeMilestoneIsWarm = isWarm;
        SyncClipAndSpread();
        GlowRoot.Visibility = Visibility.Visible;

        // Smooth speed jump directly from live angle (3.8s/rev -> 1.10s/rev Full or 1.45s/rev Satisfied)
        StartContinuousRotation(GetRotationPeriodMs(kind));

        // Steady full-presence glow without hiding or dimming while milestone is active
        var steadyAnim = new DoubleAnimation(0.98, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        GlowRoot.BeginAnimation(OpacityProperty, steadyAnim);

        // Option A: Immediate sparkle burst from pet anchor + gentle sustained sparkle drift while held
        SpawnSparkleWave(isWarm, count: 9, isInitialBurst: true);
        _sparkleSpawnTimer.Start();
        RescheduleMilestoneReleaseTimer();
    }

    private void StartContinuousRotation(int periodMs)
    {
        double startAngle = ReadLiveAngle();
        _currentAngle = startAngle;
        var rotAnim = new DoubleAnimation(startAngle, startAngle + 360.0, TimeSpan.FromMilliseconds(periodMs))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        _gradientRotate.BeginAnimation(RotateTransform.AngleProperty, rotAnim);
    }

    private double ReadLiveAngle()
    {
        double angle = _gradientRotate.Angle % 360.0;
        if (angle < 0) angle += 360.0;
        return angle;
    }

    private void SpawnSparkleWave(bool isWarm, int count, bool isInitialBurst)
    {
        if (!GripPetActivityBus.IsPetSparkleEnabled) return;
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 20 || h <= 20) return;

        bool isStandard = w >= 240.0 && h >= 240.0;
        bool isHorizontal = w > h && h < 120.0;

        // Pet visual anchor inside each display mode
        double originX = isStandard ? 26.0 : (isHorizontal ? 20.0 : w * 0.5);
        double originY = isStandard ? 24.0 : (isHorizontal ? h * 0.5 : 20.0);

        var palette = isWarm ? WarmSparkleBrushes : NebulaSparkleBrushes;
        int allowed = Math.Max(0, MaxActiveSparkles - PetFxCanvas.Children.Count);
        int toSpawn = Math.Min(count, allowed);

        for (int i = 0; i < toSpawn; i++)
        {
            bool isStar = (i % 3 != 2); // ~2/3 crisp 4-point stars, ~1/3 luminous micro-dots
            double size = isStar
                ? (5.2 + _rng.NextDouble() * 4.3)
                : (2.6 + _rng.NextDouble() * 2.2);

            var brush = palette[_rng.Next(palette.Length)];
            FrameworkElement particle;
            if (isStar)
            {
                particle = new Path
                {
                    Data = FourPointStarGeometry,
                    Width = size,
                    Height = size,
                    Stretch = Stretch.Uniform,
                    Fill = brush,
                    IsHitTestVisible = false,
                    RenderTransformOrigin = new MediaPoint(0.5, 0.5)
                };
            }
            else
            {
                particle = new Ellipse
                {
                    Width = size,
                    Height = size,
                    Fill = brush,
                    IsHitTestVisible = false,
                    RenderTransformOrigin = new MediaPoint(0.5, 0.5)
                };
            }

            // Compute drift vector strictly toward open interior away from outer top/left walls
            double startX = originX + (_rng.NextDouble() * 10.0 - 3.0);
            double startY = originY + (_rng.NextDouble() * 10.0 - 4.0);
            double dx, dy;

            if (isStandard)
            {
                // Fan rightward and bottom-rightward across open Standard Panel header/interior
                double deg = -10.0 + _rng.NextDouble() * 88.0; // -10° .. +78°
                double rad = deg * Math.PI / 180.0;
                double dist = (isInitialBurst ? 36.0 : 28.0) + _rng.NextDouble() * (isInitialBurst ? 72.0 : 54.0);
                dx = Math.Cos(rad) * dist;
                dy = Math.Sin(rad) * dist;
            }
            else if (isHorizontal)
            {
                // Drift gracefully rightward along the horizontal bar
                dx = (isInitialBurst ? 34.0 : 24.0) + _rng.NextDouble() * (isInitialBurst ? 86.0 : 62.0);
                dy = (_rng.NextDouble() * 2.0 - 1.0) * Math.Min(12.0, h * 0.28);
            }
            else
            {
                // Vertical strip: drift softly downward into the tile list
                dx = (_rng.NextDouble() * 2.0 - 1.0) * Math.Min(30.0, w * 0.34);
                dy = (isInitialBurst ? 28.0 : 22.0) + _rng.NextDouble() * (isInitialBurst ? 68.0 : 48.0);
            }

            // Clamp end position cleanly inside visible rounded window bounds
            double targetX = Math.Max(8.0, Math.Min(w - size - 8.0, startX + dx));
            double targetY = Math.Max(6.0, Math.Min(h - size - 6.0, startY + dy));
            double travelX = targetX - startX;
            double travelY = targetY - startY;

            Canvas.SetLeft(particle, startX - size * 0.5);
            Canvas.SetTop(particle, startY - size * 0.5);
            particle.Opacity = 0.0;

            var scale = new ScaleTransform(0.35, 0.35);
            var rotate = new RotateTransform(_rng.NextDouble() * 45.0);
            var translate = new TranslateTransform(0, 0);
            var group = new TransformGroup();
            group.Children.Add(scale);
            group.Children.Add(rotate);
            group.Children.Add(translate);
            particle.RenderTransform = group;

            PetFxCanvas.Children.Add(particle);

            int delayMs = isInitialBurst ? _rng.Next(0, 260) : _rng.Next(0, 120);
            int durationMs = (isInitialBurst ? 980 : 1080) + _rng.Next(0, 440);
            var beginTime = TimeSpan.FromMilliseconds(delayMs);
            var duration = TimeSpan.FromMilliseconds(durationMs);

            var driftEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            translate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, travelX, duration) { BeginTime = beginTime, EasingFunction = driftEase });
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, travelY, duration) { BeginTime = beginTime, EasingFunction = driftEase });

            double spinDelta = (_rng.Next(2) == 0 ? 1.0 : -1.0) * (55.0 + _rng.NextDouble() * 75.0);
            rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(rotate.Angle, rotate.Angle + spinDelta, duration) { BeginTime = beginTime });

            var scaleAnim = new DoubleAnimationUsingKeyFrames { BeginTime = beginTime };
            scaleAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.08, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(durationMs * 0.24)), new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 }));
            scaleAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.55, KeyTime.FromTimeSpan(duration), new SineEase { EasingMode = EasingMode.EaseIn }));
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);

            double peakOpacity = 0.78 + _rng.NextDouble() * 0.18;
            var opAnim = new DoubleAnimationUsingKeyFrames { BeginTime = beginTime };
            opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(peakOpacity, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(durationMs * 0.18)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(peakOpacity * 0.82, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(durationMs * 0.62)), new SineEase { EasingMode = EasingMode.EaseInOut }));
            opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(duration), new QuadraticEase { EasingMode = EasingMode.EaseIn }));
            opAnim.Completed += (_, _) => PetFxCanvas.Children.Remove(particle);
            particle.BeginAnimation(OpacityProperty, opAnim);
        }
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
        _sparkleSpawnTimer.Stop();
        if (!_isPlayingMilestoneGlow) return;
        int gen = ++_animationGeneration;
        _isPlayingMilestoneGlow = false;
        _activeSustainedMilestone = null;

        if (_isTransferGlowActive)
        {
            PetFxCanvas.Children.Clear();
            StartTransferGlow();
            return;
        }

        var fade = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(1400))
        {
            EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseInOut }
        };
        fade.Completed += (_, _) =>
        {
            if (gen == _animationGeneration)
            {
                _currentAngle = ReadLiveAngle();
                _gradientRotate.BeginAnimation(RotateTransform.AngleProperty, null);
                PetFxCanvas.Children.Clear();
                GlowRoot.Visibility = Visibility.Collapsed;
                SyncClipAndSpread();
            }
        };
        GlowRoot.BeginAnimation(OpacityProperty, fade);
    }

    private void StopAndHide()
    {
        _stepIdleTimer.Stop();
        _milestoneReleaseTimer.Stop();
        _sparkleSpawnTimer.Stop();
        _animationGeneration++;
        _isPlayingContinuousStep = false;
        _isStepFadingOut = false;
        _isPlayingMilestoneGlow = false;
        _activeSustainedMilestone = null;
        GlowRoot.BeginAnimation(OpacityProperty, null);
        _gradientRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        PetFxCanvas.Children.Clear();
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
            StartPoint = new MediaPoint(0, 0),
            EndPoint = new MediaPoint(1, 1),
            RelativeTransform = rotateTransform
        };
        foreach (var (c, o) in stops)
            brush.GradientStops.Add(new GradientStop(c, o));
        return brush;
    }

    private static Geometry CreateFrozenStarGeometry()
    {
        var g = Geometry.Parse("M 5,0 C 5.35,3.55 6.45,4.65 10,5 C 6.45,5.35 5.35,6.45 5,10 C 4.65,6.45 3.55,5.35 0,5 C 3.55,4.65 4.65,3.55 5,0 Z");
        g.Freeze();
        return g;
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(MediaColor.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
