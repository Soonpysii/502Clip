namespace AgyClip.Services;

public enum SelectionDragMode
{
    None,
    NewSelection,
    MoveSelection,
    ResizeN,
    ResizeS,
    ResizeW,
    ResizeE,
    ResizeNW,
    ResizeNE,
    ResizeSW,
    ResizeSE
}

public readonly record struct SelectionBounds(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public bool IsValid => Width >= 4 && Height >= 4;
}

/// <summary>
/// Pure, unit-testable geometry engine for interactive screenshot selection hit-testing,
/// 8-handle resizing (with axis flip support), and screen-clamped movement.
/// </summary>
public static class ScreenshotSelectionGeometry
{
    public static SelectionDragMode HitTest(
        SelectionBounds rect,
        double px,
        double py,
        double cornerTolerance = 10.0,
        double edgeTolerance = 6.0)
    {
        if (!rect.IsValid)
            return SelectionDragMode.NewSelection;

        bool nearLeft = Math.Abs(px - rect.X) <= cornerTolerance;
        bool nearRight = Math.Abs(px - rect.Right) <= cornerTolerance;
        bool nearTop = Math.Abs(py - rect.Y) <= cornerTolerance;
        bool nearBottom = Math.Abs(py - rect.Bottom) <= cornerTolerance;

        if (nearLeft && nearTop) return SelectionDragMode.ResizeNW;
        if (nearRight && nearTop) return SelectionDragMode.ResizeNE;
        if (nearLeft && nearBottom) return SelectionDragMode.ResizeSW;
        if (nearRight && nearBottom) return SelectionDragMode.ResizeSE;

        bool withinX = px >= rect.X - edgeTolerance && px <= rect.Right + edgeTolerance;
        bool withinY = py >= rect.Y - edgeTolerance && py <= rect.Bottom + edgeTolerance;

        if (withinX && Math.Abs(py - rect.Y) <= edgeTolerance) return SelectionDragMode.ResizeN;
        if (withinX && Math.Abs(py - rect.Bottom) <= edgeTolerance) return SelectionDragMode.ResizeS;
        if (withinY && Math.Abs(px - rect.X) <= edgeTolerance) return SelectionDragMode.ResizeW;
        if (withinY && Math.Abs(px - rect.Right) <= edgeTolerance) return SelectionDragMode.ResizeE;

        if (px > rect.X && px < rect.Right && py > rect.Y && py < rect.Bottom)
            return SelectionDragMode.MoveSelection;

        return SelectionDragMode.NewSelection;
    }

    public static SelectionBounds ApplyDrag(
        SelectionDragMode mode,
        SelectionBounds origin,
        double startX,
        double startY,
        double curX,
        double curY,
        double maxWidth,
        double maxHeight)
    {
        double clampedX = Net48Compat.Clamp(curX, 0, Math.Max(0, maxWidth));
        double clampedY = Net48Compat.Clamp(curY, 0, Math.Max(0, maxHeight));

        if (mode == SelectionDragMode.NewSelection)
        {
            double x1 = Net48Compat.Clamp(Math.Min(startX, clampedX), 0, maxWidth);
            double y1 = Net48Compat.Clamp(Math.Min(startY, clampedY), 0, maxHeight);
            double x2 = Net48Compat.Clamp(Math.Max(startX, clampedX), 0, maxWidth);
            double y2 = Net48Compat.Clamp(Math.Max(startY, clampedY), 0, maxHeight);
            return new SelectionBounds(x1, y1, x2 - x1, y2 - y1);
        }

        if (mode == SelectionDragMode.MoveSelection)
        {
            double dx = curX - startX;
            double dy = curY - startY;
            double newX = Net48Compat.Clamp(origin.X + dx, 0, Math.Max(0, maxWidth - origin.Width));
            double newY = Net48Compat.Clamp(origin.Y + dy, 0, Math.Max(0, maxHeight - origin.Height));
            return new SelectionBounds(newX, newY, origin.Width, origin.Height);
        }

        double left = origin.X;
        double top = origin.Y;
        double right = origin.Right;
        double bottom = origin.Bottom;

        switch (mode)
        {
            case SelectionDragMode.ResizeN:
                top = clampedY;
                break;
            case SelectionDragMode.ResizeS:
                bottom = clampedY;
                break;
            case SelectionDragMode.ResizeW:
                left = clampedX;
                break;
            case SelectionDragMode.ResizeE:
                right = clampedX;
                break;
            case SelectionDragMode.ResizeNW:
                left = clampedX;
                top = clampedY;
                break;
            case SelectionDragMode.ResizeNE:
                right = clampedX;
                top = clampedY;
                break;
            case SelectionDragMode.ResizeSW:
                left = clampedX;
                bottom = clampedY;
                break;
            case SelectionDragMode.ResizeSE:
                right = clampedX;
                bottom = clampedY;
                break;
        }

        double normLeft = Math.Min(left, right);
        double normTop = Math.Min(top, bottom);
        double normRight = Math.Max(left, right);
        double normBottom = Math.Max(top, bottom);

        return new SelectionBounds(normLeft, normTop, normRight - normLeft, normBottom - normTop);
    }
}
