using System.IO;
using System.Windows.Media.Imaging;

namespace AgyClip.ViewModels;

public static class ImageHelper
{
    public static BitmapImage? FromPngBytes(byte[]? pngBytes)
    {
        if (pngBytes is null || pngBytes.Length == 0)
            return null;

        try
        {
            using var ms = new MemoryStream(pngBytes);
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.StreamSource = ms;
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch
        {
            return null;
        }
    }
}
