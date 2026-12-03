using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media.Imaging;

namespace AgyClip.ViewModels;

public static class ImageHelper
{
    private static readonly ConcurrentDictionary<int, WeakReference<BitmapImage>> IconDecodeCache = new();

    public static BitmapImage? FromPngBytes(byte[]? pngBytes, int decodePixelWidth = 0)
    {
        if (pngBytes is null || pngBytes.Length == 0)
            return null;

        int cacheKey = 0;
        if (decodePixelWidth > 0 && pngBytes.Length <= 32768)
        {
            unchecked
            {
                cacheKey = decodePixelWidth;
                cacheKey = (cacheKey * 397) ^ pngBytes.Length;
                cacheKey = (cacheKey * 397) ^ pngBytes[0];
                cacheKey = (cacheKey * 397) ^ pngBytes[pngBytes.Length / 2];
                cacheKey = (cacheKey * 397) ^ pngBytes[pngBytes.Length - 1];
            }
            if (IconDecodeCache.TryGetValue(cacheKey, out var weak) && weak.TryGetTarget(out var cached))
                return cached;
        }

        try
        {
            using var ms = new MemoryStream(pngBytes);
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            if (decodePixelWidth > 0)
                img.DecodePixelWidth = decodePixelWidth;
            img.StreamSource = ms;
            img.EndInit();
            img.Freeze();

            if (cacheKey != 0)
            {
                if (IconDecodeCache.Count > 128) IconDecodeCache.Clear();
                IconDecodeCache[cacheKey] = new WeakReference<BitmapImage>(img);
            }
            return img;
        }
        catch
        {
            return null;
        }
    }
}
