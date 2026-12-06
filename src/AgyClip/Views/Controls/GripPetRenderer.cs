using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgyClip.Models;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;

namespace AgyClip.Views.Controls;

public readonly record struct GripPetRenderedFrame(BitmapSource Image, int DelayMs);

/// <summary>
/// Compiles ".502pet" definitions (pixel grids, SVG paths, or PNG/GIF images) into frozen
/// GPU-friendly BitmapSource frames with zero external runtime dependencies.
/// </summary>
public static class GripPetRenderer
{
    public static IReadOnlyList<GripPetRenderedFrame> RenderFrames(GripPetDefinition? pet)
    {
        if (pet is null || string.Equals(pet.Mode, "dots", StringComparison.OrdinalIgnoreCase))
            return Array.Empty<GripPetRenderedFrame>();

        int defaultDelayMs = Math.Max(40, (int)Math.Round(1000.0 / Net48Compat.Clamp(pet.Fps <= 0 ? 5.0 : pet.Fps, 0.5, 24.0)));

        try
        {
            return pet.Mode.ToLowerInvariant() switch
            {
                "pixel" => RenderPixelFrames(pet.Pixel, defaultDelayMs),
                "svg_paths" => RenderSvgFrames(pet.SvgPaths, defaultDelayMs),
                "image" => RenderImageFrames(pet.Image, defaultDelayMs),
                _ => Array.Empty<GripPetRenderedFrame>()
            };
        }
        catch
        {
            return Array.Empty<GripPetRenderedFrame>();
        }
    }

    private static List<GripPetRenderedFrame> RenderPixelFrames(GripPetPixelData? data, int delayMs)
    {
        var result = new List<GripPetRenderedFrame>();
        if (data is null || data.Width <= 0 || data.Height <= 0 || data.Frames.Count == 0)
            return result;

        var palette = new Dictionary<char, (byte B, byte G, byte R, byte A)>();
        foreach (var kv in data.Palette)
        {
            if (string.IsNullOrEmpty(kv.Key)) continue;
            if (TryParseHexColor(kv.Value, out var c))
                palette[kv.Key[0]] = (c.B, c.G, c.R, c.A);
        }

        // Scale up to crisp integer pixel blocks (~64px) for ultra-clean display on HiDPI screens
        int scale = Math.Max(1, 64 / Math.Max(data.Width, data.Height));
        int outW = data.Width * scale;
        int outH = data.Height * scale;
        int stride = outW * 4;

        foreach (var frameRows in data.Frames)
        {
            var bgra = new byte[stride * outH];
            int maxY = Math.Min(data.Height, frameRows.Count);
            for (int y = 0; y < maxY; y++)
            {
                var row = frameRows[y] ?? string.Empty;
                int maxX = Math.Min(data.Width, row.Length);
                for (int x = 0; x < maxX; x++)
                {
                    char sym = row[x];
                    if (sym == '.' || sym == ' ') continue;
                    if (!palette.TryGetValue(sym, out var px)) continue;

                    // Premultiply alpha for WPF Pbgra32 / Bgra32 compositing
                    for (int sy = 0; sy < scale; sy++)
                    {
                        int rowBase = (y * scale + sy) * stride;
                        for (int sx = 0; sx < scale; sx++)
                        {
                            int off = rowBase + ((x * scale + sx) << 2);
                            bgra[off] = px.B;
                            bgra[off + 1] = px.G;
                            bgra[off + 2] = px.R;
                            bgra[off + 3] = px.A;
                        }
                    }
                }
            }

            var bmp = BitmapSource.Create(outW, outH, 96, 96, PixelFormats.Bgra32, null, bgra, stride);
            bmp.Freeze();
            result.Add(new GripPetRenderedFrame(bmp, delayMs));
        }

        return result;
    }

    private static List<GripPetRenderedFrame> RenderSvgFrames(GripPetSvgData? data, int delayMs)
    {
        var result = new List<GripPetRenderedFrame>();
        if (data is null || data.ViewBoxWidth <= 0 || data.ViewBoxHeight <= 0 || data.Frames.Count == 0)
            return result;

        const int renderSize = 96;
        double scale = Math.Min(renderSize / data.ViewBoxWidth, renderSize / data.ViewBoxHeight);
        double offsetX = (renderSize - data.ViewBoxWidth * scale) * 0.5;
        double offsetY = (renderSize - data.ViewBoxHeight * scale) * 0.5;

        foreach (var frameLayers in data.Frames)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.PushTransform(new TranslateTransform(offsetX, offsetY));
                dc.PushTransform(new ScaleTransform(scale, scale));

                foreach (var layer in frameLayers)
                {
                    if (string.IsNullOrWhiteSpace(layer.Data)) continue;
                    try
                    {
                        var geo = Geometry.Parse(layer.Data);
                        Brush? fill = TryParseHexColor(layer.Fill, out var fc)
                            ? Freeze(new SolidColorBrush(fc))
                            : null;
                        Pen? pen = layer.StrokeWidth > 0 && TryParseHexColor(layer.Stroke, out var sc)
                            ? new Pen(Freeze(new SolidColorBrush(sc)), layer.StrokeWidth)
                            {
                                StartLineCap = PenLineCap.Round,
                                EndLineCap = PenLineCap.Round,
                                LineJoin = PenLineJoin.Round
                            }
                            : null;

                        dc.DrawGeometry(fill, pen, geo);
                    }
                    catch
                    {
                        // Ignore malformed single layer
                    }
                }

                dc.Pop();
                dc.Pop();
            }

            var rtb = new RenderTargetBitmap(renderSize, renderSize, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();
            result.Add(new GripPetRenderedFrame(rtb, delayMs));
        }

        return result;
    }

    private static List<GripPetRenderedFrame> RenderImageFrames(GripPetImageData? data, int defaultDelayMs)
    {
        var result = new List<GripPetRenderedFrame>();
        if (data is null || string.IsNullOrWhiteSpace(data.Base64))
            return result;

        var rawBytes = Convert.FromBase64String(data.Base64);
        bool isGif = string.Equals(data.MimeType, "image/gif", StringComparison.OrdinalIgnoreCase) ||
                     (rawBytes.Length >= 6 && rawBytes[0] == (byte)'G' && rawBytes[1] == (byte)'I' && rawBytes[2] == (byte)'F');

        if (isGif)
        {
            using var ms = new MemoryStream(rawBytes);
            var decoder = new GifBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
                return result;

            int canvasW = decoder.Frames[0].PixelWidth;
            int canvasH = decoder.Frames[0].PixelHeight;
            if (decoder.Metadata is BitmapMetadata globalMeta)
            {
                if (TryGetMetaUShort(globalMeta, "/logscrdesc/Width", out int gw) && gw > 0) canvasW = gw;
                if (TryGetMetaUShort(globalMeta, "/logscrdesc/Height", out int gh) && gh > 0) canvasH = gh;
            }

            canvasW = Math.Max(1, canvasW);
            canvasH = Math.Max(1, canvasH);

            // Composite sequential GIF frames cleanly onto a shared canvas so delta-encoded GIFs render without artifacts
            BitmapSource? accumulated = null;
            foreach (var frame in decoder.Frames)
            {
                int left = 0, top = 0;
                int delayMs = defaultDelayMs;
                int disposal = 0;

                if (frame.Metadata is BitmapMetadata fm)
                {
                    if (TryGetMetaUShort(fm, "/imgdesc/Left", out int fl)) left = fl;
                    if (TryGetMetaUShort(fm, "/imgdesc/Top", out int ft)) top = ft;
                    if (TryGetMetaUShort(fm, "/grctlext/Delay", out int cs) && cs > 0)
                        delayMs = Math.Max(30, cs * 10);
                    if (TryGetMetaByte(fm, "/grctlext/Disposal", out int disp))
                        disposal = disp;
                }

                var dv = new DrawingVisual();
                using (var dc = dv.RenderOpen())
                {
                    if (accumulated is not null)
                        dc.DrawImage(accumulated, new Rect(0, 0, canvasW, canvasH));
                    dc.DrawImage(frame, new Rect(left, top, frame.PixelWidth, frame.PixelHeight));
                }

                var composed = new RenderTargetBitmap(canvasW, canvasH, 96, 96, PixelFormats.Pbgra32);
                composed.Render(dv);
                composed.Freeze();
                result.Add(new GripPetRenderedFrame(composed, delayMs));

                accumulated = disposal == 2 ? null : composed;
            }

            return result;
        }

        // Static PNG / JPG / BMP
        using (var ms = new MemoryStream(rawBytes))
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 96;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            result.Add(new GripPetRenderedFrame(bmp, defaultDelayMs));
        }

        return result;
    }

    private static bool TryGetMetaUShort(BitmapMetadata meta, string query, out int value)
    {
        value = 0;
        try
        {
            if (meta.ContainsQuery(query) && meta.GetQuery(query) is ushort u)
            {
                value = u;
                return true;
            }
        }
        catch { }
        return false;
    }

    private static bool TryGetMetaByte(BitmapMetadata meta, string query, out int value)
    {
        value = 0;
        try
        {
            if (meta.ContainsQuery(query) && meta.GetQuery(query) is byte b)
            {
                value = b;
                return true;
            }
        }
        catch { }
        return false;
    }

    private static bool TryParseHexColor(string? hex, out Color color)
    {
        color = Colors.Transparent;
        if (string.IsNullOrWhiteSpace(hex)) return false;

        var s = hex!.Trim();
        if (!s.StartsWith("#", StringComparison.Ordinal)) s = "#" + s;

        try
        {
            if (s.Length == 7)
            {
                byte r = Convert.ToByte(s.Substring(1, 2), 16);
                byte g = Convert.ToByte(s.Substring(3, 2), 16);
                byte b = Convert.ToByte(s.Substring(5, 2), 16);
                color = Color.FromArgb(255, r, g, b);
                return true;
            }
            if (s.Length == 9)
            {
                byte a = Convert.ToByte(s.Substring(1, 2), 16);
                byte r = Convert.ToByte(s.Substring(3, 2), 16);
                byte g = Convert.ToByte(s.Substring(5, 2), 16);
                byte b = Convert.ToByte(s.Substring(7, 2), 16);
                color = Color.FromArgb(a, r, g, b);
                return true;
            }
        }
        catch { }
        return false;
    }

    private static SolidColorBrush Freeze(SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }
}
