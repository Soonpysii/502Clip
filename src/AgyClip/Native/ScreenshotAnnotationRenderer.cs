using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using AgyClip.Models;

namespace AgyClip.Native;

/// <summary>
/// High-DPI bitmap compositor that burns vector annotations (rectangle, ellipse, tapered arrow,
/// freehand ink, text) and true pixel-block mosaic directly into a cropped BGRA pixel buffer.
/// </summary>
public static class ScreenshotAnnotationRenderer
{
    public static void RenderOntoBgra(
        byte[] bgraPixels,
        int width,
        int height,
        int stride,
        IReadOnlyList<ScreenshotAnnotation> annotations,
        double scaleX,
        double scaleY)
    {
        if (annotations.Count == 0 || bgraPixels.Length == 0 || width <= 0 || height <= 0)
            return;

        double sx = scaleX > 0 ? scaleX : 1.0;
        double sy = scaleY > 0 ? scaleY : 1.0;
        double avgScale = (sx + sy) * 0.5;

        // Render in exact creation order so mosaic beneath arrows/text and vice versa match live preview
        var handle = GCHandle.Alloc(bgraPixels, GCHandleType.Pinned);
        try
        {
            using var bitmap = new Bitmap(width, height, stride, PixelFormat.Format32bppRgb, handle.AddrOfPinnedObject());
            using var g = Graphics.FromImage(bitmap);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            foreach (var ann in annotations)
            {
                if (ann.Tool == AnnotationTool.Mosaic)
                {
                    g.Flush(FlushIntention.Sync);
                    ApplyMosaicBlock(bgraPixels, width, height, stride, ann, sx, sy, avgScale);
                    continue;
                }

                DrawVectorAnnotation(g, ann, width, height, sx, sy, avgScale);
            }
        }
        finally
        {
            handle.Free();
        }
    }

    private static void DrawVectorAnnotation(
        Graphics g,
        ScreenshotAnnotation ann,
        int width,
        int height,
        double sx,
        double sy,
        double avgScale)
    {
        var color = Color.FromArgb((int)ann.ArgbColor);
        float strokePx = (float)Math.Max(1.5, ann.StrokeWidth * avgScale);

        float x1 = (float)(ann.Start.X * sx);
        float y1 = (float)(ann.Start.Y * sy);
        float x2 = (float)(ann.End.X * sx);
        float y2 = (float)(ann.End.Y * sy);

        switch (ann.Tool)
        {
            case AnnotationTool.Rectangle:
            {
                var rect = NormalizeRect(x1, y1, x2, y2);
                if (rect.Width < 1 || rect.Height < 1) return;
                using var pen = new Pen(color, strokePx) { LineJoin = LineJoin.Round };
                g.DrawRectangle(pen, rect.X, rect.Y, rect.Width, rect.Height);
                break;
            }

            case AnnotationTool.Ellipse:
            {
                var rect = NormalizeRect(x1, y1, x2, y2);
                if (rect.Width < 1 || rect.Height < 1) return;
                using var pen = new Pen(color, strokePx);
                g.DrawEllipse(pen, rect);
                break;
            }

            case AnnotationTool.Arrow:
            {
                DrawTaperedArrow(g, color, strokePx, x1, y1, x2, y2);
                break;
            }

            case AnnotationTool.Freehand:
            {
                if (ann.Points is null || ann.Points.Count == 0) return;
                if (ann.Points.Count == 1)
                {
                    using var brush = new SolidBrush(color);
                    float px = (float)(ann.Points[0].X * sx);
                    float py = (float)(ann.Points[0].Y * sy);
                    g.FillEllipse(brush, px - strokePx / 2f, py - strokePx / 2f, strokePx, strokePx);
                    return;
                }

                var pts = new PointF[ann.Points.Count];
                for (int i = 0; i < ann.Points.Count; i++)
                {
                    pts[i] = new PointF((float)(ann.Points[i].X * sx), (float)(ann.Points[i].Y * sy));
                }

                using var pen = new Pen(color, strokePx)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                };
                g.DrawLines(pen, pts);
                break;
            }

            case AnnotationTool.Text:
            {
                if (string.IsNullOrWhiteSpace(ann.Text)) return;
                float fontPx = (float)Math.Max(14.0, (12.0 + ann.StrokeWidth * 2.5) * avgScale);
                float maxAvailW = Math.Max(16f, width - x1 - 4f);
                float wrapWidthPx = ann.End.X > ann.Start.X + 4.0
                    ? Math.Min((float)((ann.End.X - ann.Start.X) * sx), maxAvailW)
                    : maxAvailW;
                using var font = new Font("Microsoft YaHei UI", fontPx, FontStyle.Bold, GraphicsUnit.Pixel);
                using var shadowBrush = new SolidBrush(Color.FromArgb(135, 0, 0, 0));
                using var textBrush = new SolidBrush(color);
                using var sf = new StringFormat { Trimming = StringTrimming.None };
                var measured = g.MeasureString(ann.Text, font, new SizeF(wrapWidthPx, Math.Max(fontPx, height)), sf);
                if (measured.Height < height - 4f && y1 + measured.Height > height - 2f)
                    y1 = Math.Max(2f, height - measured.Height - 2f);
                float boxH = Math.Max(fontPx * 2f, height - y1);
                g.DrawString(ann.Text, font, shadowBrush, new RectangleF(x1 + 1.2f, y1 + 1.2f, wrapWidthPx, boxH), sf);
                g.DrawString(ann.Text, font, textBrush, new RectangleF(x1, y1, wrapWidthPx, boxH), sf);
                break;
            }

            case AnnotationTool.StepNumber:
            {
                int number = Math.Max(1, ann.StepNumber);
                double diameterDip = GetStepBadgeDiameterDip(ann.StrokeWidth);
                float d = (float)(diameterDip * avgScale);
                float r = d * 0.5f;
                float rimPx = (float)Math.Max(1.6, 1.8 * avgScale);
                var circleRect = new RectangleF(x1 - r, y1 - r, d, d);

                using var fillBrush = new SolidBrush(color);
                using var rimPen = new Pen(Color.White, rimPx);
                g.FillEllipse(fillBrush, circleRect);
                g.DrawEllipse(rimPen, circleRect);

                string label = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
                float fontFactor = label.Length >= 2 ? 0.50f : 0.60f;
                float fontPx = Math.Max(10f, d * fontFactor);
                using var font = new Font("Segoe UI", fontPx, FontStyle.Bold, GraphicsUnit.Pixel);
                using var textBrush = new SolidBrush(Color.White);
                using var sf = new StringFormat
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Center,
                    FormatFlags = StringFormatFlags.NoWrap
                };
                g.DrawString(label, font, textBrush, new RectangleF(x1 - r, y1 - r + (float)(0.5 * avgScale), d, d), sf);
                break;
            }
        }
    }

    public static double GetStepBadgeDiameterDip(double strokeWidth) => strokeWidth switch
    {
        <= 2.6 => 22.0,
        <= 4.5 => 28.0,
        _ => 36.0
    };

    private static void DrawTaperedArrow(Graphics g, Color color, float strokePx, float x1, float y1, float x2, float y2)
    {
        float dx = x2 - x1;
        float dy = y2 - y1;
        float len = (float)Math.Sqrt(dx * dx + dy * dy);
        if (len < 2f) return;

        float ux = dx / len;
        float uy = dy / len;
        float px = -uy;
        float py = ux;

        float headLen = Net48Compat.Clamp(strokePx * 4.4f, 12f, Math.Max(12f, len * 0.55f));
        float headHalfW = headLen * 0.48f;
        float shaftEndX = x2 - ux * (headLen * 0.72f);
        float shaftEndY = y2 - uy * (headLen * 0.72f);

        using var pen = new Pen(color, strokePx)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Flat
        };
        g.DrawLine(pen, x1, y1, shaftEndX, shaftEndY);

        var head = new[]
        {
            new PointF(x2, y2),
            new PointF(x2 - ux * headLen + px * headHalfW, y2 - uy * headLen + py * headHalfW),
            new PointF(x2 - ux * headLen - px * headHalfW, y2 - uy * headLen - py * headHalfW)
        };
        using var brush = new SolidBrush(color);
        g.FillPolygon(brush, head);
    }

    private static void ApplyMosaicBlock(
        byte[] bgraPixels,
        int width,
        int height,
        int stride,
        ScreenshotAnnotation ann,
        double sx,
        double sy,
        double avgScale)
    {
        int x0 = Net48Compat.Clamp((int)Math.Round(Math.Min(ann.Start.X, ann.End.X) * sx), 0, width);
        int y0 = Net48Compat.Clamp((int)Math.Round(Math.Min(ann.Start.Y, ann.End.Y) * sy), 0, height);
        int x1 = Net48Compat.Clamp((int)Math.Round(Math.Max(ann.Start.X, ann.End.X) * sx), 0, width);
        int y1 = Net48Compat.Clamp((int)Math.Round(Math.Max(ann.Start.Y, ann.End.Y) * sy), 0, height);
        if (x1 <= x0 || y1 <= y0) return;

        int block = Math.Max(8, (int)Math.Round(ann.StrokeWidth * 3.0 * avgScale));

        for (int by = y0; by < y1; by += block)
        {
            int cellYEnd = Math.Min(by + block, y1);
            for (int bx = x0; bx < x1; bx += block)
            {
                int cellXEnd = Math.Min(bx + block, x1);
                long sumB = 0, sumG = 0, sumR = 0;
                int count = 0;

                for (int cy = by; cy < cellYEnd; cy++)
                {
                    int rowOffset = cy * stride;
                    for (int cx = bx; cx < cellXEnd; cx++)
                    {
                        int idx = rowOffset + (cx << 2);
                        sumB += bgraPixels[idx];
                        sumG += bgraPixels[idx + 1];
                        sumR += bgraPixels[idx + 2];
                        count++;
                    }
                }

                if (count == 0) continue;
                byte avgB = (byte)(sumB / count);
                byte avgG = (byte)(sumG / count);
                byte avgR = (byte)(sumR / count);

                for (int cy = by; cy < cellYEnd; cy++)
                {
                    int rowOffset = cy * stride;
                    for (int cx = bx; cx < cellXEnd; cx++)
                    {
                        int idx = rowOffset + (cx << 2);
                        bgraPixels[idx] = avgB;
                        bgraPixels[idx + 1] = avgG;
                        bgraPixels[idx + 2] = avgR;
                    }
                }
            }
        }
    }

    private static RectangleF NormalizeRect(float x1, float y1, float x2, float y2) =>
        new(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));
}
