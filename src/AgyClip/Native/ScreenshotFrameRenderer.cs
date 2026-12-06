using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using AgyClip.Models;

namespace AgyClip.Native;

/// <summary>
/// High-DPI offline GDI+ compositor that wraps a cropped screenshot in clean decorative frames
/// (Minimal crisp border, Rounded macOS Card, or Elevated shadow card) without any WPF DropShadowEffect.
/// </summary>
public static class ScreenshotFrameRenderer
{
    public readonly record struct FramedBuffer(byte[] Pixels, int Width, int Height, int Stride);

    public static FramedBuffer ApplyFrame(
        byte[] srcBgra,
        int width,
        int height,
        int stride,
        ScreenshotFrameOptions? frame,
        double avgScale = 1.0)
    {
        if (frame is null || frame.Style == ScreenshotFrameStyle.None || srcBgra.Length == 0 || width <= 0 || height <= 0)
            return new FramedBuffer(srcBgra, width, height, stride);

        double scale = avgScale > 0 ? avgScale : 1.0;
        var borderColor = Color.FromArgb((int)frame.BorderArgb);

        switch (frame.Style)
        {
            case ScreenshotFrameStyle.Minimal:
                return ApplyMinimalBorder(srcBgra, width, height, stride, borderColor, Math.Max(1, (int)Math.Round(frame.BorderThicknessPx * scale)));

            case ScreenshotFrameStyle.Card:
                return ApplyCardFrame(srcBgra, width, height, stride, borderColor, scale, elevatedShadow: false);

            case ScreenshotFrameStyle.Elevated:
                return ApplyCardFrame(srcBgra, width, height, stride, borderColor, scale, elevatedShadow: true);

            default:
                return new FramedBuffer(srcBgra, width, height, stride);
        }
    }

    private static FramedBuffer ApplyMinimalBorder(
        byte[] srcBgra,
        int width,
        int height,
        int stride,
        Color borderColor,
        int borderPx)
    {
        int outW = width + borderPx * 2;
        int outH = height + borderPx * 2;
        int outStride = outW * 4;
        var outPixels = new byte[outStride * outH];

        byte b = borderColor.B;
        byte g = borderColor.G;
        byte r = borderColor.R;

        // Fill entire canvas with border color
        for (int i = 0; i < outPixels.Length; i += 4)
        {
            outPixels[i] = b;
            outPixels[i + 1] = g;
            outPixels[i + 2] = r;
            outPixels[i + 3] = 255;
        }

        // Blit original image cleanly in the center (zero crop loss)
        for (int row = 0; row < height; row++)
        {
            int srcOff = row * stride;
            int dstOff = (row + borderPx) * outStride + (borderPx << 2);
            Buffer.BlockCopy(srcBgra, srcOff, outPixels, dstOff, stride);
        }

        return new FramedBuffer(outPixels, outW, outH, outStride);
    }

    private static FramedBuffer ApplyCardFrame(
        byte[] srcBgra,
        int width,
        int height,
        int stride,
        Color borderColor,
        double scale,
        bool elevatedShadow)
    {
        int pad = Math.Max(10, (int)Math.Round((elevatedShadow ? 20.0 : 12.0) * scale));
        int extraBottom = elevatedShadow ? Math.Max(4, (int)Math.Round(6.0 * scale)) : 0;
        float radius = (float)Math.Min(Math.Min(width, height) * 0.25, 11.0 * scale);
        float borderWidth = (float)Math.Max(1.2, 1.5 * scale);

        int outW = width + pad * 2;
        int outH = height + pad * 2 + extraBottom;
        int outStride = outW * 4;
        var outPixels = new byte[outStride * outH];

        var srcHandle = GCHandle.Alloc(srcBgra, GCHandleType.Pinned);
        var dstHandle = GCHandle.Alloc(outPixels, GCHandleType.Pinned);
        try
        {
            using var srcBmp = new Bitmap(width, height, stride, PixelFormat.Format32bppRgb, srcHandle.AddrOfPinnedObject());
            using var dstBmp = new Bitmap(outW, outH, outStride, PixelFormat.Format32bppRgb, dstHandle.AddrOfPinnedObject());
            using var g = Graphics.FromImage(dstBmp);

            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;

            // Clean neutral Apple backdrop canvas
            g.Clear(elevatedShadow ? Color.FromArgb(242, 243, 247) : Color.FromArgb(247, 247, 249));

            var imgRect = new RectangleF(pad, pad, width, height);

            if (elevatedShadow)
            {
                // Multi-layer soft offline ambient shadow (no GPU shader)
                for (int layer = 6; layer >= 1; layer--)
                {
                    float spread = (float)(layer * 1.9 * scale);
                    float yOff = (float)(layer * 1.35 * scale);
                    int alpha = Math.Max(5, 22 - layer * 2);
                    var shadowRect = new RectangleF(
                        imgRect.X - spread * 0.55f,
                        imgRect.Y + yOff - spread * 0.25f,
                        imgRect.Width + spread * 1.1f,
                        imgRect.Height + spread * 0.85f);
                    using var shadowPath = CreateRoundedRectPath(shadowRect, radius + spread * 0.35f);
                    using var shadowBrush = new SolidBrush(Color.FromArgb(alpha, 15, 23, 42));
                    g.FillPath(shadowBrush, shadowPath);
                }
            }

            // Draw rounded-clipped screenshot cleanly onto card canvas
            using (var clipPath = CreateRoundedRectPath(imgRect, radius))
            {
                var state = g.Save();
                g.SetClip(clipPath);
                g.DrawImage(srcBmp, imgRect);
                g.Restore(state);

                // Crisp rim border around image
                using var borderPen = new Pen(borderColor, borderWidth);
                g.DrawPath(borderPen, clipPath);
            }
        }
        finally
        {
            srcHandle.Free();
            dstHandle.Free();
        }

        return new FramedBuffer(outPixels, outW, outH, outStride);
    }

    private static GraphicsPath CreateRoundedRectPath(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Max(1f, radius * 2f);
        if (d > rect.Width) d = rect.Width;
        if (d > rect.Height) d = rect.Height;

        path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
