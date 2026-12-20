using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace AgyClip.Views.Controls;

/// <summary>
/// Pure-2D vector circular progress ring (zero shaders, timer runs only while indeterminate and loaded).
/// </summary>
public sealed class OrbProgressRing : FrameworkElement
{
    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(OrbProgressRing),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RingBrushProperty = DependencyProperty.Register(
        nameof(RingBrush), typeof(Brush), typeof(OrbProgressRing),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush), typeof(Brush), typeof(OrbProgressRing),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness), typeof(double), typeof(OrbProgressRing),
        new FrameworkPropertyMetadata(2.5, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsIndeterminateProperty = DependencyProperty.Register(
        nameof(IsIndeterminate), typeof(bool), typeof(OrbProgressRing),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnIndeterminateChanged));

    private readonly DispatcherTimer _timer;
    private double _spinAngle;

    public OrbProgressRing()
    {
        IsHitTestVisible = false;
        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(40) };
        _timer.Tick += (_, _) => { _spinAngle = (_spinAngle + 8.0) % 360.0; InvalidateVisual(); };
        Loaded += (_, _) => { if (IsIndeterminate) _timer.Start(); };
        Unloaded += (_, _) => _timer.Stop();
    }

    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    public Brush? RingBrush
    {
        get => (Brush?)GetValue(RingBrushProperty);
        set => SetValue(RingBrushProperty, value);
    }

    public Brush? TrackBrush
    {
        get => (Brush?)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public bool IsIndeterminate
    {
        get => (bool)GetValue(IsIndeterminateProperty);
        set => SetValue(IsIndeterminateProperty, value);
    }

    private static void OnIndeterminateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ring = (OrbProgressRing)d;
        if ((bool)e.NewValue)
        {
            ring._spinAngle = 0;
            if (ring.IsLoaded) ring._timer.Start();
        }
        else
        {
            ring._timer.Stop();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 1 || h <= 1) return;

        double thickness = Math.Max(0.5, StrokeThickness);
        double radius = Math.Min(w, h) / 2.0 - thickness / 2.0 - 0.5;
        if (radius <= 0) return;

        var center = new Point(w / 2.0, h / 2.0);
        var track = TrackBrush ?? TryFindResource("BorderSubtleBrush") as Brush ?? Brushes.Gray;
        var ring = RingBrush ?? TryFindResource("BrandOrangeBrush") as Brush ?? Brushes.Orange;

        var trackPen = new Pen(track, thickness);
        trackPen.Freeze();
        dc.DrawEllipse(null, trackPen, center, radius, radius);

        var ringPen = new Pen(ring, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        ringPen.Freeze();

        if (IsIndeterminate)
        {
            DrawArc(dc, center, radius, _spinAngle, _spinAngle + 76.0, ringPen);
            return;
        }

        double progress = Net48Compat.Clamp(Progress, 0.0, 1.0);
        if (progress <= 0.0005) return;
        if (progress >= 0.9995)
        {
            dc.DrawEllipse(null, ringPen, center, radius, radius);
            return;
        }
        DrawArc(dc, center, radius, -90.0, -90.0 + 360.0 * progress, ringPen);
    }

    private static void DrawArc(DrawingContext dc, Point center, double radius, double startDeg, double endDeg, Pen pen)
    {
        var start = PointOnCircle(center, radius, startDeg);
        var end = PointOnCircle(center, radius, endDeg);
        bool largeArc = Math.Abs(endDeg - startDeg) > 180.0;
        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(start, false, false);
            ctx.ArcTo(end, new Size(radius, radius), 0, largeArc, SweepDirection.Clockwise, true, false);
        }
        geom.Freeze();
        dc.DrawGeometry(null, pen, geom);
    }

    private static Point PointOnCircle(Point center, double radius, double angleDeg)
    {
        double rad = angleDeg * Math.PI / 180.0;
        return new Point(center.X + radius * Math.Cos(rad), center.Y + radius * Math.Sin(rad));
    }
}
