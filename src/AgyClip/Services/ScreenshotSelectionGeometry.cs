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

    public static SelectionBounds ResolveTargetMonitor(
        SelectionBounds selection,
        IReadOnlyList<SelectionBounds>? monitors,
        double canvasWidth,
        double canvasHeight)
    {
        var fallback = new SelectionBounds(0, 0, Math.Max(1, canvasWidth), Math.Max(1, canvasHeight));
        if (monitors is null || monitors.Count == 0)
            return fallback;

        double ax = Net48Compat.Clamp(selection.Right - 1, selection.X, selection.Right);
        double ay = Net48Compat.Clamp(selection.Bottom - 1, selection.Y, selection.Bottom);
        return ResolveMonitorForPointOrRect(ax, ay, selection, monitors, fallback);
    }

    public static (double Left, double Top) ComputeToolbarPosition(
        SelectionBounds selection,
        double tbWidth,
        double tbHeight,
        IReadOnlyList<SelectionBounds>? monitors,
        double canvasWidth,
        double canvasHeight,
        double margin = 8.0,
        double gap = 10.0)
    {
        var mon = ResolveTargetMonitor(selection, monitors, canvasWidth, canvasHeight);
        double preferredLeft = tbWidth <= selection.Width
            ? selection.Right - tbWidth
            : selection.X + (selection.Width - tbWidth) * 0.5;
        double minLeft = mon.X + margin;
        double maxLeft = Math.Max(minLeft, mon.Right - tbWidth - margin);
        double left = Net48Compat.Clamp(preferredLeft, minLeft, maxLeft);

        double minTop = mon.Y + margin;
        double maxTop = Math.Max(minTop, mon.Bottom - tbHeight - margin);

        double top;
        if (selection.Bottom + gap + tbHeight <= mon.Bottom - margin)
            top = selection.Bottom + gap;
        else if (selection.Y - gap - tbHeight >= mon.Y + margin)
            top = selection.Y - gap - tbHeight;
        else
            top = Net48Compat.Clamp(Math.Min(selection.Bottom, mon.Bottom) - tbHeight - gap, minTop, maxTop);

        return (left, Net48Compat.Clamp(top, minTop, maxTop));
    }

    public static (double Left, double Top) ComputeBadgePosition(
        SelectionBounds selection,
        double badgeWidth,
        double badgeHeight,
        IReadOnlyList<SelectionBounds>? monitors,
        double canvasWidth,
        double canvasHeight,
        double margin = 4.0)
    {
        var fallback = new SelectionBounds(0, 0, Math.Max(1, canvasWidth), Math.Max(1, canvasHeight));
        SelectionBounds mon;
        if (monitors is null || monitors.Count == 0)
        {
            mon = fallback;
        }
        else
        {
            double ax = Net48Compat.Clamp(selection.X + 1, selection.X, selection.Right);
            double ay = Net48Compat.Clamp(selection.Y + 1, selection.Y, selection.Bottom);
            mon = ResolveMonitorForPointOrRect(ax, ay, selection, monitors, fallback);
        }

        double minLeft = mon.X + margin;
        double maxLeft = Math.Max(minLeft, mon.Right - badgeWidth - margin);
        double left = Net48Compat.Clamp(selection.X, minLeft, maxLeft);

        double minTop = mon.Y + margin;
        double maxTop = Math.Max(minTop, mon.Bottom - badgeHeight - margin);
        double top = selection.Y - badgeHeight - 6.0 >= minTop
            ? selection.Y - badgeHeight - 6.0
            : Math.Max(selection.Y, mon.Y) + 6.0;

        return (left, Net48Compat.Clamp(top, minTop, maxTop));
    }

    public static (double Left, double Top) ComputeHudPosition(
        double cursorX,
        double cursorY,
        double hudWidth,
        double hudHeight,
        IReadOnlyList<SelectionBounds>? monitors,
        double canvasWidth,
        double canvasHeight,
        double margin = 6.0,
        double offset = 18.0)
    {
        var fallback = new SelectionBounds(0, 0, Math.Max(1, canvasWidth), Math.Max(1, canvasHeight));
        var mon = monitors is null || monitors.Count == 0
            ? fallback
            : ResolveMonitorForPointOrRect(cursorX, cursorY, new SelectionBounds(cursorX, cursorY, 1, 1), monitors, fallback);

        double minLeft = mon.X + margin;
        double maxLeft = Math.Max(minLeft, mon.Right - hudWidth - margin);
        double left = cursorX + offset + hudWidth <= mon.Right - margin
            ? cursorX + offset
            : cursorX - hudWidth - 14.0;
        left = Net48Compat.Clamp(left, minLeft, maxLeft);

        double minTop = mon.Y + margin;
        double maxTop = Math.Max(minTop, mon.Bottom - hudHeight - margin);
        double top = cursorY + offset + hudHeight <= mon.Bottom - margin
            ? cursorY + offset
            : cursorY - hudHeight - 14.0;
        top = Net48Compat.Clamp(top, minTop, maxTop);

        return (left, top);
    }

    private static SelectionBounds ResolveMonitorForPointOrRect(
        double ax,
        double ay,
        SelectionBounds selection,
        IReadOnlyList<SelectionBounds> monitors,
        SelectionBounds fallback)
    {
        for (int i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            if (ax >= m.X && ax < m.Right && ay >= m.Y && ay < m.Bottom)
                return m;
        }

        SelectionBounds best = fallback;
        double bestArea = 0;
        bool foundOverlap = false;
        for (int i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            double ix1 = Math.Max(selection.X, m.X);
            double iy1 = Math.Max(selection.Y, m.Y);
            double ix2 = Math.Min(selection.Right, m.Right);
            double iy2 = Math.Min(selection.Bottom, m.Bottom);
            if (ix2 > ix1 && iy2 > iy1)
            {
                double area = (ix2 - ix1) * (iy2 - iy1);
                if (area > bestArea)
                {
                    bestArea = area;
                    best = m;
                    foundOverlap = true;
                }
            }
        }
        if (foundOverlap) return best;

        best = monitors[0];
        double bestDistSq = double.MaxValue;
        for (int i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            double cx = Net48Compat.Clamp(ax, m.X, m.Right);
            double cy = Net48Compat.Clamp(ay, m.Y, m.Bottom);
            double dx = ax - cx;
            double dy = ay - cy;
            double dSq = dx * dx + dy * dy;
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                best = m;
            }
        }
        return best;
    }
}
