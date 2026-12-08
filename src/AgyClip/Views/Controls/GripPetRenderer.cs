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

public sealed class GripPetRenderedStateSet
{
    public static readonly GripPetRenderedStateSet Empty = new(
        Array.Empty<GripPetRenderedFrame>(),
        Array.Empty<GripPetRenderedFrame>(),
        Array.Empty<GripPetRenderedFrame>(),
        Array.Empty<GripPetRenderedFrame>(),
        Array.Empty<GripPetRenderedFrame>(),
        Array.Empty<GripPetRenderedFrame>(),
        Array.Empty<GripPetRenderedFrame>(),
        Array.Empty<GripPetRenderedFrame>(),
        Array.Empty<GripPetRenderedFrame>());

    public IReadOnlyList<GripPetRenderedFrame> Idle { get; }
    public IReadOnlyList<GripPetRenderedFrame> React { get; }
    public IReadOnlyList<GripPetRenderedFrame> Drag { get; }
    public IReadOnlyList<GripPetRenderedFrame> Sleep { get; }
    public IReadOnlyList<GripPetRenderedFrame> Feed { get; }
    public IReadOnlyList<GripPetRenderedFrame> Pet { get; }
    public IReadOnlyList<GripPetRenderedFrame> Hungry { get; }
    public IReadOnlyList<GripPetRenderedFrame> Full { get; }
    public IReadOnlyList<GripPetRenderedFrame> Satisfied { get; }

    public bool HasAnyFrames => Idle.Count > 0 || React.Count > 0 || Drag.Count > 0 || Sleep.Count > 0 || Feed.Count > 0 || Pet.Count > 0 || Hungry.Count > 0 || Full.Count > 0 || Satisfied.Count > 0;

    public GripPetRenderedStateSet(
        IReadOnlyList<GripPetRenderedFrame> idle,
        IReadOnlyList<GripPetRenderedFrame> react,
        IReadOnlyList<GripPetRenderedFrame> drag,
        IReadOnlyList<GripPetRenderedFrame> sleep,
        IReadOnlyList<GripPetRenderedFrame>? feed = null,
        IReadOnlyList<GripPetRenderedFrame>? pet = null,
        IReadOnlyList<GripPetRenderedFrame>? hungry = null,
        IReadOnlyList<GripPetRenderedFrame>? full = null,
        IReadOnlyList<GripPetRenderedFrame>? satisfied = null)
    {
        Idle = idle;
        React = react.Count > 0 ? react : idle;
        Drag = drag.Count > 0 ? drag : idle;
        Sleep = sleep.Count > 0 ? sleep : (idle.Count > 0 ? new[] { idle[0] } : Array.Empty<GripPetRenderedFrame>());
        Feed = feed is { Count: > 0 } ? feed : React;
        Pet = pet is { Count: > 0 } ? pet : React;
        Hungry = hungry is { Count: > 0 } ? hungry : Sleep;
        Full = full is { Count: > 0 } ? full : Feed;
        Satisfied = satisfied is { Count: > 0 } ? satisfied : Pet;
    }

    public IReadOnlyList<GripPetRenderedFrame> GetFrames(GripPetState state) => state switch
    {
        GripPetState.React => React,
        GripPetState.Drag => Drag,
        GripPetState.Sleep => Sleep,
        GripPetState.Feed => Feed,
        GripPetState.Pet => Pet,
        GripPetState.Hungry => Hungry,
        GripPetState.Full => Full,
        GripPetState.Satisfied => Satisfied,
        _ => Idle
    };
}

/// <summary>
/// Compiles ".502pet" v1/v2 definitions (pixel grids, SVG paths, or PNG/GIF images) into frozen
/// HiDPI BitmapSource state frame sets with zero external runtime dependencies.
/// </summary>
public static class GripPetRenderer
{
    public static IReadOnlyList<GripPetRenderedFrame> RenderFrames(GripPetDefinition? pet) =>
        RenderStateSet(pet).Idle;

    public static GripPetRenderedStateSet RenderStateSet(GripPetDefinition? pet)
    {
        if (pet is null || string.Equals(pet.Mode, "dots", StringComparison.OrdinalIgnoreCase))
            return GripPetRenderedStateSet.Empty;

        int defaultDelayMs = FpsToDelayMs(pet.Fps <= 0 ? 8.0 : pet.Fps);

        try
        {
            return pet.Mode.ToLowerInvariant() switch
            {
                "pixel" => RenderPixelStateSet(pet.Pixel, defaultDelayMs),
                "svg_paths" => RenderSvgStateSet(pet.SvgPaths, defaultDelayMs),
                "image" => RenderImageStateSet(pet.Image, defaultDelayMs),
                _ => GripPetRenderedStateSet.Empty
            };
        }
        catch
        {
            return GripPetRenderedStateSet.Empty;
        }
    }

    private static int FpsToDelayMs(double fps) =>
        Math.Max(35, (int)Math.Round(1000.0 / Net48Compat.Clamp(fps, 0.5, 24.0)));

    private static int ResolveStateDelayMs(Dictionary<string, double>? stateFps, GripPetState state, int fallbackDelayMs)
    {
        if (stateFps is null) return fallbackDelayMs;
        var key = GripPetStateNames.ToKey(state);
        foreach (var kv in stateFps)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) && kv.Value > 0)
                return FpsToDelayMs(kv.Value);
        }
        return fallbackDelayMs;
    }

    private static GripPetRenderedStateSet RenderPixelStateSet(GripPetPixelData? data, int defaultDelayMs)
    {
        if (data is null || data.Width <= 0 || data.Height <= 0)
            return GripPetRenderedStateSet.Empty;

        var palette = new Dictionary<char, (byte B, byte G, byte R, byte A)>();
        foreach (var kv in data.Palette)
        {
            if (string.IsNullOrEmpty(kv.Key)) continue;
            if (TryParseHexColor(kv.Value, out var c))
                palette[kv.Key[0]] = (c.B, c.G, c.R, c.A);
        }

        List<List<string>>? GetStateRows(GripPetState st)
        {
            if (data.States is not null)
            {
                var key = GripPetStateNames.ToKey(st);
                foreach (var kv in data.States)
                {
                    if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) && kv.Value is { Count: > 0 })
                        return kv.Value;
                }
            }
            return st == GripPetState.Idle ? data.Frames : null;
        }

        var idleRows = GetStateRows(GripPetState.Idle) ?? data.Frames;
        var idle = RenderPixelFrameList(data.Width, data.Height, palette, idleRows, ResolveStateDelayMs(data.StateFps, GripPetState.Idle, defaultDelayMs));
        if (idle.Count == 0) return GripPetRenderedStateSet.Empty;

        var reactRows = GetStateRows(GripPetState.React);
        var dragRows = GetStateRows(GripPetState.Drag);
        var sleepRows = GetStateRows(GripPetState.Sleep);
        var feedRows = GetStateRows(GripPetState.Feed);
        var petRows = GetStateRows(GripPetState.Pet);
        var hungryRows = GetStateRows(GripPetState.Hungry);
        var fullRows = GetStateRows(GripPetState.Full);
        var satisfiedRows = GetStateRows(GripPetState.Satisfied);

        var react = reactRows is not null
            ? RenderPixelFrameList(data.Width, data.Height, palette, reactRows, ResolveStateDelayMs(data.StateFps, GripPetState.React, Math.Max(45, (int)(defaultDelayMs * 0.8))))
            : (IReadOnlyList<GripPetRenderedFrame>)idle;
        var drag = dragRows is not null
            ? RenderPixelFrameList(data.Width, data.Height, palette, dragRows, ResolveStateDelayMs(data.StateFps, GripPetState.Drag, Math.Max(45, (int)(defaultDelayMs * 0.8))))
            : (IReadOnlyList<GripPetRenderedFrame>)idle;
        IReadOnlyList<GripPetRenderedFrame> sleep = sleepRows is not null
            ? RenderPixelFrameList(data.Width, data.Height, palette, sleepRows, ResolveStateDelayMs(data.StateFps, GripPetState.Sleep, 1000))
            : new[] { idle[0] };
        var feed = feedRows is not null
            ? RenderPixelFrameList(data.Width, data.Height, palette, feedRows, ResolveStateDelayMs(data.StateFps, GripPetState.Feed, Math.Max(45, (int)(defaultDelayMs * 0.85))))
            : react;
        var petting = petRows is not null
            ? RenderPixelFrameList(data.Width, data.Height, palette, petRows, ResolveStateDelayMs(data.StateFps, GripPetState.Pet, Math.Max(45, (int)(defaultDelayMs * 0.9))))
            : react;
        IReadOnlyList<GripPetRenderedFrame> hungry = hungryRows is not null
            ? RenderPixelFrameList(data.Width, data.Height, palette, hungryRows, ResolveStateDelayMs(data.StateFps, GripPetState.Hungry, 1000))
            : sleep;
        var full = fullRows is not null
            ? RenderPixelFrameList(data.Width, data.Height, palette, fullRows, ResolveStateDelayMs(data.StateFps, GripPetState.Full, Math.Max(60, (int)(defaultDelayMs * 1.1))))
            : feed;
        var satisfied = satisfiedRows is not null
            ? RenderPixelFrameList(data.Width, data.Height, palette, satisfiedRows, ResolveStateDelayMs(data.StateFps, GripPetState.Satisfied, Math.Max(60, (int)(defaultDelayMs * 1.15))))
            : petting;

        return new GripPetRenderedStateSet(idle, react, drag, sleep, feed, petting, hungry, full, satisfied);
    }

    private static List<GripPetRenderedFrame> RenderPixelFrameList(
        int width,
        int height,
        Dictionary<char, (byte B, byte G, byte R, byte A)> palette,
        List<List<string>>? frames,
        int delayMs)
    {
        var result = new List<GripPetRenderedFrame>();
        if (frames is null || frames.Count == 0)
            return result;

        // Crisp integer upscaling to ~128px backing buffer for razor-sharp display on HiDPI screens
        int scale = Math.Max(1, 128 / Math.Max(width, height));
        int outW = width * scale;
        int outH = height * scale;
        int stride = outW * 4;

        foreach (var frameRows in frames)
        {
            var bgra = new byte[stride * outH];
            int maxY = Math.Min(height, frameRows.Count);
            for (int y = 0; y < maxY; y++)
            {
                var row = frameRows[y] ?? string.Empty;
                int maxX = Math.Min(width, row.Length);
                for (int x = 0; x < maxX; x++)
                {
                    char sym = row[x];
                    if (sym == '.' || sym == ' ') continue;
                    if (!palette.TryGetValue(sym, out var px)) continue;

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

    private static GripPetRenderedStateSet RenderSvgStateSet(GripPetSvgData? data, int defaultDelayMs)
    {
        if (data is null || data.ViewBoxWidth <= 0 || data.ViewBoxHeight <= 0)
            return GripPetRenderedStateSet.Empty;

        List<List<GripPetSvgLayer>>? GetStateLayers(GripPetState st)
        {
            if (data.States is not null)
            {
                var key = GripPetStateNames.ToKey(st);
                foreach (var kv in data.States)
                {
                    if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) && kv.Value is { Count: > 0 })
                        return kv.Value;
                }
            }
            return st == GripPetState.Idle ? data.Frames : null;
        }

        var idle = RenderSvgFrameList(data.ViewBoxWidth, data.ViewBoxHeight, GetStateLayers(GripPetState.Idle) ?? data.Frames, ResolveStateDelayMs(data.StateFps, GripPetState.Idle, defaultDelayMs));
        if (idle.Count == 0) return GripPetRenderedStateSet.Empty;

        var react = RenderSvgFrameList(data.ViewBoxWidth, data.ViewBoxHeight, GetStateLayers(GripPetState.React), ResolveStateDelayMs(data.StateFps, GripPetState.React, defaultDelayMs));
        var drag = RenderSvgFrameList(data.ViewBoxWidth, data.ViewBoxHeight, GetStateLayers(GripPetState.Drag), ResolveStateDelayMs(data.StateFps, GripPetState.Drag, defaultDelayMs));
        var sleep = RenderSvgFrameList(data.ViewBoxWidth, data.ViewBoxHeight, GetStateLayers(GripPetState.Sleep), ResolveStateDelayMs(data.StateFps, GripPetState.Sleep, 1000));
        var feed = RenderSvgFrameList(data.ViewBoxWidth, data.ViewBoxHeight, GetStateLayers(GripPetState.Feed), ResolveStateDelayMs(data.StateFps, GripPetState.Feed, defaultDelayMs));
        var petting = RenderSvgFrameList(data.ViewBoxWidth, data.ViewBoxHeight, GetStateLayers(GripPetState.Pet), ResolveStateDelayMs(data.StateFps, GripPetState.Pet, defaultDelayMs));
        var hungry = RenderSvgFrameList(data.ViewBoxWidth, data.ViewBoxHeight, GetStateLayers(GripPetState.Hungry), ResolveStateDelayMs(data.StateFps, GripPetState.Hungry, 1000));
        var full = RenderSvgFrameList(data.ViewBoxWidth, data.ViewBoxHeight, GetStateLayers(GripPetState.Full), ResolveStateDelayMs(data.StateFps, GripPetState.Full, defaultDelayMs));
        var satisfied = RenderSvgFrameList(data.ViewBoxWidth, data.ViewBoxHeight, GetStateLayers(GripPetState.Satisfied), ResolveStateDelayMs(data.StateFps, GripPetState.Satisfied, defaultDelayMs));
        return new GripPetRenderedStateSet(idle, react, drag, sleep, feed, petting, hungry, full, satisfied);
    }

    private static List<GripPetRenderedFrame> RenderSvgFrameList(double viewBoxW, double viewBoxH, List<List<GripPetSvgLayer>>? frames, int delayMs)
    {
        var result = new List<GripPetRenderedFrame>();
        if (frames is null || frames.Count == 0)
            return result;

        const int renderSize = 128;
        double scale = Math.Min(renderSize / viewBoxW, renderSize / viewBoxH);
        double offsetX = (renderSize - viewBoxW * scale) * 0.5;
        double offsetY = (renderSize - viewBoxH * scale) * 0.5;

        foreach (var frameLayers in frames)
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

    private static GripPetRenderedStateSet RenderImageStateSet(GripPetImageData? data, int defaultDelayMs)
    {
        if (data is null) return GripPetRenderedStateSet.Empty;

        GripPetImageData? FindStateImg(GripPetState st)
        {
            if (data.StateImages is null) return null;
            var key = GripPetStateNames.ToKey(st);
            foreach (var kv in data.StateImages)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) && kv.Value is not null && !string.IsNullOrWhiteSpace(kv.Value.Base64))
                    return kv.Value;
            }
            return null;
        }

        var idle = RenderImageFrames(FindStateImg(GripPetState.Idle) ?? data, defaultDelayMs);
        if (idle.Count == 0) return GripPetRenderedStateSet.Empty;

        var reactImg = FindStateImg(GripPetState.React);
        var dragImg = FindStateImg(GripPetState.Drag);
        var sleepImg = FindStateImg(GripPetState.Sleep);
        var feedImg = FindStateImg(GripPetState.Feed);
        var petImg = FindStateImg(GripPetState.Pet);
        var hungryImg = FindStateImg(GripPetState.Hungry);
        var fullImg = FindStateImg(GripPetState.Full);
        var satisfiedImg = FindStateImg(GripPetState.Satisfied);

        var react = reactImg is not null ? RenderImageFrames(reactImg, defaultDelayMs) : (IReadOnlyList<GripPetRenderedFrame>)idle;
        var drag = dragImg is not null ? RenderImageFrames(dragImg, defaultDelayMs) : (IReadOnlyList<GripPetRenderedFrame>)idle;
        IReadOnlyList<GripPetRenderedFrame> sleep = sleepImg is not null
            ? RenderImageFrames(sleepImg, 1000)
            : new[] { idle[0] };
        var feed = feedImg is not null ? RenderImageFrames(feedImg, defaultDelayMs) : react;
        var petting = petImg is not null ? RenderImageFrames(petImg, defaultDelayMs) : react;
        IReadOnlyList<GripPetRenderedFrame> hungry = hungryImg is not null
            ? RenderImageFrames(hungryImg, 1000)
            : sleep;
        var full = fullImg is not null ? RenderImageFrames(fullImg, defaultDelayMs) : feed;
        var satisfied = satisfiedImg is not null ? RenderImageFrames(satisfiedImg, defaultDelayMs) : petting;

        return new GripPetRenderedStateSet(idle, react, drag, sleep, feed, petting, hungry, full, satisfied);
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
            bmp.DecodePixelWidth = 128;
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
