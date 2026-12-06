namespace AgyClip.Models;

public enum AnnotationTool
{
    None = 0,
    Rectangle = 1,
    Ellipse = 2,
    Arrow = 3,
    Freehand = 4,
    Mosaic = 5,
    Text = 6,
    StepNumber = 7
}

public readonly record struct AnnotationPoint(double X, double Y);

/// <summary>
/// Pure domain representation of a single screenshot annotation in selection-relative DIP coordinates.
/// </summary>
public sealed record ScreenshotAnnotation(
    AnnotationTool Tool,
    uint ArgbColor,
    double StrokeWidth,
    AnnotationPoint Start,
    AnnotationPoint End,
    IReadOnlyList<AnnotationPoint>? Points = null,
    string? Text = null,
    int StepNumber = 0);
