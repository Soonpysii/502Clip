using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using AgyClip.Native;
using AgyClip.Services;
using Brushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;

namespace AgyClip.Views;

/// <summary>
/// Ultra-lightweight (200x170 DIP) click-through, non-activating transparent overlay window that lets
/// desktop pet 4-point sparkle stars burst freely OUTSIDE the bounds of the 502Clip strip/capsule,
/// faithfully matching the 502clip.com hero interaction.
/// Zero shaders, excluded from screen capture, auto-hides to 0% idle CPU when particles finish.
/// </summary>
public sealed class PetSparkleOverlayWindow : Window
{
    private const double CanvasW = 200.0;
    private const double CanvasH = 170.0;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_LAYERED = 0x00080000;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private static readonly Random Rng = new();
    private static readonly Geometry StarGeo = CreateFrozenStarGeometry();
    private static readonly SolidColorBrush[] NebulaBrushes =
    {
        FreezeColor(0x38, 0xBD, 0xF8),
        FreezeColor(0xA8, 0x55, 0xF7),
        FreezeColor(0xF4, 0x72, 0xB6),
        FreezeColor(0x34, 0xD3, 0x99),
        FreezeColor(0xE0, 0xF2, 0xFE)
    };
    private static readonly SolidColorBrush[] WarmBrushes =
    {
        FreezeColor(0xFA, 0xCC, 0x15),
        FreezeColor(0xFF, 0x7A, 0x1A),
        FreezeColor(0xFF, 0x4D, 0x8D),
        FreezeColor(0xFD, 0xBA, 0x74),
        FreezeColor(0xC0, 0x84, 0xFC)
    };

    private static PetSparkleOverlayWindow? _instance;
    private static bool _isShuttingDown;

    private readonly Canvas _canvas;
    private readonly DispatcherTimer _hideTimer;
    private IntPtr _hwnd;
    private System.Windows.Point _lastOriginDip = new(double.NaN, double.NaN);

    private PetSparkleOverlayWindow()
    {
        Title = "502Clip Sparkle";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        IsHitTestVisible = false;
        Focusable = false;
        Width = CanvasW;
        Height = CanvasH;

        _canvas = new Canvas
        {
            Width = CanvasW,
            Height = CanvasH,
            Background = Brushes.Transparent,
            IsHitTestVisible = false,
            ClipToBounds = true
        };
        Content = _canvas;

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (_canvas.Children.Count == 0 && IsVisible)
                Hide();
        };

        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        if (_hwnd == IntPtr.Zero) return;

        long ex = Win32WindowStyles.GetWindowLongPtr(_hwnd, Win32WindowStyles.GWL_EXSTYLE).ToInt64();
        ex |= Win32WindowStyles.WS_EX_TOOLWINDOW | Win32WindowStyles.WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_LAYERED;
        Win32WindowStyles.SetWindowLongPtr(_hwnd, Win32WindowStyles.GWL_EXSTYLE, new IntPtr(ex));
        Win32ScreenCapture.TrySetExcludeFromCapture(_hwnd, exclude: true);
    }

    public static void EmitAt(
        System.Windows.Point petCenterScreenDip,
        double dpiScaleX,
        double dpiScaleY,
        bool warm,
        int count = 6,
        bool isMilestone = false)
    {
        if (_isShuttingDown) return;

        var app = System.Windows.Application.Current;
        if (app is null) return;

        if (!app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.BeginInvoke(() => EmitAt(petCenterScreenDip, dpiScaleX, dpiScaleY, warm, count, isMilestone));
            return;
        }

        if (_instance is null)
            _instance = new PetSparkleOverlayWindow();

        _instance.SpawnBurst(petCenterScreenDip, dpiScaleX, dpiScaleY, warm, count, isMilestone);
    }

    public static void Shutdown()
    {
        _isShuttingDown = true;
        var inst = _instance;
        _instance = null;
        if (inst is null) return;

        try
        {
            inst._hideTimer.Stop();
            inst.Close();
        }
        catch
        {
        }
    }

    private void SpawnBurst(
        System.Windows.Point petCenterDip,
        double dpiScaleX,
        double dpiScaleY,
        bool warm,
        int count,
        bool isMilestone)
    {
        _hideTimer.Stop();

        var wa = EdgeDockController.GetWorkAreaDipForPoint(petCenterDip, dpiScaleX, dpiScaleY);

        // Determine outward fan direction based on which screen edge the pet is nearest to
        bool nearRight = (wa.Right - petCenterDip.X) < 60.0;
        bool nearLeft = (petCenterDip.X - wa.Left) < 60.0;
        bool nearTop = (petCenterDip.Y - wa.Top) < 64.0;

        // Place the 200x170 canvas so the pet origin has generous room in the primary burst direction
        double originLocalX = nearRight ? CanvasW - 32.0 : (nearLeft ? 32.0 : CanvasW * 0.5);
        double originLocalY = nearTop ? 36.0 : (nearRight || nearLeft ? CanvasH * 0.54 : CanvasH - 44.0);

        double targetWinLeft = petCenterDip.X - originLocalX;
        double targetWinTop = petCenterDip.Y - originLocalY;

        bool movedSignificantly = double.IsNaN(_lastOriginDip.X) ||
                                  Math.Abs(_lastOriginDip.X - petCenterDip.X) > 4.0 ||
                                  Math.Abs(_lastOriginDip.Y - petCenterDip.Y) > 4.0;

        if (movedSignificantly)
        {
            if (_canvas.Children.Count > 0)
                _canvas.Children.Clear();
            Left = targetWinLeft;
            Top = targetWinTop;
            _lastOriginDip = petCenterDip;
        }

        if (!IsVisible)
            Show();

        if (_hwnd != IntPtr.Zero)
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);

        while (_canvas.Children.Count > 22)
            _canvas.Children.RemoveAt(0);

        var primaryPalette = warm ? WarmBrushes : NebulaBrushes;
        var altPalette = warm ? NebulaBrushes : WarmBrushes;

        // Compute fan arc in radians (screen coordinates: 0=right, -PI/2=up, PI=left, +PI/2=down)
        double arcStartRad;
        double arcEndRad;
        if (nearRight && !nearTop)
        {
            // Burst generously out to the upper-left, left, and lower-left of the docked pet capsule / vertical strip
            arcStartRad = 118.0 * Math.PI / 180.0;
            arcEndRad = 252.0 * Math.PI / 180.0;
        }
        else if (nearLeft && !nearTop)
        {
            // Burst out to the upper-right, right, and lower-right
            arcStartRad = -72.0 * Math.PI / 180.0;
            arcEndRad = 62.0 * Math.PI / 180.0;
        }
        else if (nearTop)
        {
            // Docked near top edge -> burst downward in a wide sparkling arc
            arcStartRad = 22.0 * Math.PI / 180.0;
            arcEndRad = 158.0 * Math.PI / 180.0;
        }
        else
        {
            // Classic 502clip.com hero fountain: bursts UP and outward cleanly above the strip border!
            arcStartRad = -158.0 * Math.PI / 180.0;
            arcEndRad = -22.0 * Math.PI / 180.0;
        }

        int starCount = Math.Max(4, count);
        for (int i = 0; i < starCount; i++)
        {
            double t = starCount > 1 ? (double)i / (starCount - 1) : 0.5;
            double jitter = (Rng.NextDouble() - 0.5) * ((arcEndRad - arcStartRad) / Math.Max(2, starCount)) * 0.55;
            double angle = arcStartRad + (arcEndRad - arcStartRad) * t + jitter;

            double dist = isMilestone
                ? (42.0 + Rng.NextDouble() * 30.0)
                : (32.0 + Rng.NextDouble() * 28.0);

            double dx = Math.Cos(angle) * dist;
            double dy = Math.Sin(angle) * dist;

            // Clamp inside canvas so stars never clip against our 200x170 overlay bounds
            double size = isMilestone ? (11.0 + Rng.NextDouble() * 4.5) : (9.5 + Rng.NextDouble() * 4.5);
            double minDx = -originLocalX + size;
            double maxDx = CanvasW - originLocalX - size;
            double minDy = -originLocalY + size;
            double maxDy = CanvasH - originLocalY - size;
            dx = Math.Max(minDx, Math.Min(maxDx, dx));
            dy = Math.Max(minDy, Math.Min(maxDy, dy));

            var brush = (isMilestone && (i & 1) == 1)
                ? altPalette[i % altPalette.Length]
                : primaryPalette[i % primaryPalette.Length];

            var scaleTf = new ScaleTransform(0.25, 0.25);
            var rotTf = new RotateTransform(0);
            var transTf = new TranslateTransform(0, 0);
            var tg = new TransformGroup();
            tg.Children.Add(scaleTf);
            tg.Children.Add(rotTf);
            tg.Children.Add(transTf);

            var star = new Path
            {
                Data = StarGeo,
                Fill = brush,
                Width = size,
                Height = size,
                Stretch = Stretch.Uniform,
                IsHitTestVisible = false,
                RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
                RenderTransform = tg,
                Opacity = 0
            };

            Canvas.SetLeft(star, originLocalX - size * 0.5);
            Canvas.SetTop(star, originLocalY - size * 0.5);
            _canvas.Children.Add(star);

            int durMs = isMilestone ? (840 + i * 30) : (720 + Rng.Next(200));
            var totalDur = TimeSpan.FromMilliseconds(durMs);
            var moveEase = new CubicEase { EasingMode = EasingMode.EaseOut };

            var animX = new DoubleAnimation(0, dx, totalDur) { EasingFunction = moveEase };
            var animY = new DoubleAnimation(0, dy, totalDur) { EasingFunction = moveEase };
            double endRot = (i % 2 == 0 ? 1 : -1) * (65 + Rng.Next(75));
            var animRot = new DoubleAnimation(0, endRot, totalDur) { EasingFunction = moveEase };

            var scaleAnim = new DoubleAnimationUsingKeyFrames();
            scaleAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.18, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160)), new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 }));
            scaleAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.96, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(durMs * 0.56)), new SineEase { EasingMode = EasingMode.EaseInOut }));
            scaleAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.05, KeyTime.FromTimeSpan(totalDur), new CubicEase { EasingMode = EasingMode.EaseIn }));

            var opAnim = new DoubleAnimationUsingKeyFrames();
            opAnim.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90))));
            opAnim.KeyFrames.Add(new LinearDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(durMs * 0.55))));
            opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(totalDur), new CubicEase { EasingMode = EasingMode.EaseIn }));

            var captured = star;
            opAnim.Completed += (_, _) =>
            {
                _canvas.Children.Remove(captured);
                if (_canvas.Children.Count == 0)
                {
                    _hideTimer.Stop();
                    _hideTimer.Start();
                }
            };

            transTf.BeginAnimation(TranslateTransform.XProperty, animX);
            transTf.BeginAnimation(TranslateTransform.YProperty, animY);
            rotTf.BeginAnimation(RotateTransform.AngleProperty, animRot);
            scaleTf.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
            scaleTf.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
            star.BeginAnimation(OpacityProperty, opAnim);
        }
    }

    private static Geometry CreateFrozenStarGeometry()
    {
        var g = Geometry.Parse("M 8,0 L 9.8,6.2 L 16,8 L 9.8,9.8 L 8,16 L 6.2,9.8 L 0,8 L 6.2,6.2 Z");
        g.Freeze();
        return g;
    }

    private static SolidColorBrush FreezeColor(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(MediaColor.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }
}
