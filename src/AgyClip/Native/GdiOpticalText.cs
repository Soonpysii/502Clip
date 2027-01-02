using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace AgyClip.Native;

/// <summary>
/// Single-source-of-truth optical vertical centering helper for GDI+ DrawString inside pills, badges,
/// circular step markers, and layered overlays. Eliminates the 2-4px upward shift caused by GDI+
/// GenericDefault padding, AntiAliasGridFit baseline snapping, and Microsoft YaHei UI's asymmetric cell metrics.
/// </summary>
public static class GdiOpticalText
{
    public const string CanonicalOpticalSample = "中H";

    /// <summary>
    /// Computes the exact top Y coordinate for DrawString (with GenericTypographic + LineAlignment.Near)
    /// so that the inked glyphs of <paramref name="sampleText"/> sit optically centered inside <paramref name="box"/>.
    /// </summary>
    public static float ComputeOpticallyCenteredTopY(Font font, RectangleF box, string sampleText)
    {
        if (font is null || string.IsNullOrEmpty(sampleText))
            return box.Y;

        try
        {
            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Near,
                FormatFlags = StringFormatFlags.NoWrap
            };
            using var path = new GraphicsPath();
            path.AddString(sampleText, font.FontFamily, (int)font.Style, font.Size, PointF.Empty, sf);
            var bounds = path.GetBounds();
            if (bounds.Height > 0.5f)
                return box.Y + (box.Height - bounds.Height) / 2f - bounds.Top + 0.5f;
        }
        catch { }

        return box.Y + Math.Max(0f, (box.Height - font.GetHeight()) / 2f);
    }

    /// <summary>
    /// Draws single-line text optically centered vertically inside <paramref name="box"/>.
    /// Uses TextRenderingHint.AntiAlias + GenericTypographic so CJK and Latin pills stay centered within ±1px at all DPIs.
    /// </summary>
    public static void DrawSingleLineCentered(
        Graphics g,
        string text,
        Font font,
        Brush brush,
        RectangleF box,
        StringAlignment horizontalAlignment = StringAlignment.Center,
        StringTrimming trimming = StringTrimming.None,
        string? opticalSample = null)
    {
        if (g is null || string.IsNullOrEmpty(text) || font is null || brush is null || box.Width <= 0f || box.Height <= 0f)
            return;

        var prevHint = g.TextRenderingHint;
        var prevOffset = g.PixelOffsetMode;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        try
        {
            string sample = opticalSample is { Length: > 0 } ? opticalSample : text;
            float drawY = ComputeOpticallyCenteredTopY(font, box, sample);
            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = horizontalAlignment,
                LineAlignment = StringAlignment.Near,
                Trimming = trimming,
                FormatFlags = StringFormatFlags.NoWrap
            };
            var drawRect = new RectangleF(box.X, drawY, box.Width, Math.Max(box.Height * 2f, font.Size * 2.5f));
            g.DrawString(text, font, brush, drawRect, sf);
        }
        finally
        {
            g.TextRenderingHint = prevHint;
            g.PixelOffsetMode = prevOffset;
        }
    }
}
