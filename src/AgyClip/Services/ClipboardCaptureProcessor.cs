using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgyClip.Models;
using AgyClip.Native;

namespace AgyClip.Services;

public static class ClipboardCaptureProcessor
{
    public static ClipItem? BuildClipItem(
        IReadOnlyList<ClipFormatData> formats,
        string appKey,
        string profileKey,
        bool truncatedOversized)
    {
        if (formats.Count == 0)
            return null;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var totalBytes = formats.Sum(f => (long)f.RawData.Length);
        var formatNames = formats
            .Select(f => string.IsNullOrWhiteSpace(f.FormatName) ? $"CF_{f.FormatId}" : f.FormatName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var meta = new ClipMetadata
        {
            FormatNames = formatNames,
            TruncatedOversizedFormats = truncatedOversized
        };

        var unicodeFmt = formats.FirstOrDefault(f => f.FormatId == ClipboardFormatIds.UnicodeText && !f.IsCustom);
        var ansiFmt = formats.FirstOrDefault(f => f.FormatId == ClipboardFormatIds.Text && !f.IsCustom);
        var dropFmt = formats.FirstOrDefault(f => f.FormatId == ClipboardFormatIds.HDrop && !f.IsCustom);
        var pngFmt = formats.FirstOrDefault(f => string.Equals(f.FormatName, "PNG", StringComparison.OrdinalIgnoreCase));
        var dibV5Fmt = formats.FirstOrDefault(f => f.FormatId == ClipboardFormatIds.DibV5 && !f.IsCustom);
        var dibFmt = formats.FirstOrDefault(f => f.FormatId == ClipboardFormatIds.Dib && !f.IsCustom);
        var htmlFmt = formats.FirstOrDefault(f => string.Equals(f.FormatName, "HTML Format", StringComparison.OrdinalIgnoreCase));
        var rtfFmt = formats.FirstOrDefault(f => string.Equals(f.FormatName, "Rich Text Format", StringComparison.OrdinalIgnoreCase));

        string? plainText = null;
        if (unicodeFmt is not null)
        {
            plainText = ClipContentHelper.DecodeUnicodeClipboardBytes(unicodeFmt.RawData);
        }
        else if (ansiFmt is not null)
        {
            var raw = Encoding.Default.GetString(ansiFmt.RawData);
            var idx = raw.IndexOf('\0');
            plainText = idx >= 0 ? raw[..idx] : raw;
        }

        ClipContentType contentType;
        string previewText;
        byte[]? thumbnailPng = null;
        string contentHash;

        // 1. Files (CF_HDROP)
        if (dropFmt is not null)
        {
            var files = Win32Clipboard.ParseDropFilesBytes(dropFmt.RawData);
            contentType = ClipContentType.Files;
            meta.FileCount = files.Count;
            meta.FilePaths = files.Take(10).ToList();

            var fileNames = files.Take(4).Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n)).ToList();
            previewText = files.Count == 1
                ? $"{fileNames.FirstOrDefault() ?? files[0]}\n{files[0]}"
                : $"{files.Count} 个文件: {string.Join(", ", fileNames)}{(files.Count > 4 ? " …" : string.Empty)}";

            plainText ??= string.Join(Environment.NewLine, files);
            contentHash = ClipContentHelper.ComputeTextHash("FILES:" + string.Join("|", files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase)));
        }
        // 2. Image (PNG / DIBV5 / DIB) when there is no primary text or it's an image copy
        else if ((pngFmt is not null || dibV5Fmt is not null || dibFmt is not null) && string.IsNullOrEmpty(plainText))
        {
            contentType = ClipContentType.Image;
            if (TryBuildImageThumbnail(pngFmt?.RawData, dibV5Fmt?.RawData ?? dibFmt?.RawData, out var thumb, out int w, out int h))
            {
                thumbnailPng = thumb;
                meta.ImageWidth = w;
                meta.ImageHeight = h;
                previewText = $"图片 {w} × {h} ({ClipContentHelper.FormatBytes(totalBytes)})";
            }
            else
            {
                previewText = $"图片 ({ClipContentHelper.FormatBytes(totalBytes)})";
            }

            contentHash = ClipContentHelper.ComputeFormatsHash(formats);
        }
        // 3. RichText (HTML / RTF with text)
        else if (!string.IsNullOrEmpty(plainText) && (htmlFmt is not null || rtfFmt is not null))
        {
            // Ignore empty/whitespace-only copies
            if (string.IsNullOrWhiteSpace(plainText) && pngFmt is null && dibFmt is null && dibV5Fmt is null)
                return null;

            contentType = ClipContentType.RichText;
            meta.CharCount = plainText.Length;
            meta.LineCount = plainText.Replace("\r\n", "\n").Split('\n').Length;
            previewText = ClipContentHelper.BuildTextPreview(plainText);

            // If clipboard also carried an image alongside HTML (e.g. copying an image from browser), capture thumbnail too
            if (TryBuildImageThumbnail(pngFmt?.RawData, dibV5Fmt?.RawData ?? dibFmt?.RawData, out var thumb, out int w, out int h))
            {
                thumbnailPng = thumb;
                meta.ImageWidth = w;
                meta.ImageHeight = h;
            }

            contentHash = ClipContentHelper.ComputeFormatsHash(formats);
        }
        // 4. Plain Text or Code
        else if (plainText is not null)
        {
            if (string.IsNullOrWhiteSpace(plainText))
                return null;

            contentType = ClipContentHelper.LooksLikeCode(plainText) ? ClipContentType.Code : ClipContentType.Text;
            meta.CharCount = plainText.Length;
            meta.LineCount = plainText.Replace("\r\n", "\n").Split('\n').Length;
            previewText = ClipContentHelper.BuildTextPreview(plainText);
            contentHash = ClipContentHelper.ComputeTextHash(plainText);
        }
        // 5. Arbitrary Custom Application Binary Format
        else
        {
            contentType = ClipContentType.Custom;
            var primaryFmt = formatNames.FirstOrDefault() ?? "Unknown Binary";
            previewText = $"自定义格式: {primaryFmt} ({formatNames.Count} 种格式 · {ClipContentHelper.FormatBytes(totalBytes)})";
            contentHash = ClipContentHelper.ComputeFormatsHash(formats);
        }

        return new ClipItem
        {
            AppKey = appKey.ToLowerInvariant(),
            ProfileKey = profileKey.ToLowerInvariant(),
            ContentType = contentType,
            PreviewText = previewText,
            PlainText = plainText,
            ThumbnailPng = thumbnailPng,
            MetaJson = JsonSerializer.Serialize(meta),
            ContentHash = contentHash,
            PinScope = PinScope.None,
            TotalBytes = totalBytes,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            UseCount = 0
        };
    }

    public static bool TryBuildImageThumbnail(
        byte[]? pngBytes,
        byte[]? dibBytes,
        out byte[]? thumbnailPng,
        out int originalWidth,
        out int originalHeight,
        int maxThumbWidth = 280,
        int maxThumbHeight = 160)
    {
        thumbnailPng = null;
        originalWidth = 0;
        originalHeight = 0;

        BitmapSource? source = null;
        if (pngBytes is not null && pngBytes.Length > 8)
        {
            source = TryDecodeBitmapStream(pngBytes);
        }

        if (source is null && dibBytes is not null && dibBytes.Length >= 40)
        {
            var bmpWrapped = WrapDibAsBmp(dibBytes);
            if (bmpWrapped is not null)
                source = TryDecodeBitmapStream(bmpWrapped);
        }

        if (source is null)
            return false;

        originalWidth = source.PixelWidth;
        originalHeight = source.PixelHeight;
        if (originalWidth <= 0 || originalHeight <= 0)
            return false;

        try
        {
            double scaleX = (double)maxThumbWidth / originalWidth;
            double scaleY = (double)maxThumbHeight / originalHeight;
            double scale = Math.Min(1.0, Math.Min(scaleX, scaleY));

            BitmapSource thumbSource = scale < 0.999
                ? new TransformedBitmap(source, new ScaleTransform(scale, scale))
                : source;

            if (thumbSource.CanFreeze)
                thumbSource.Freeze();

            using var outMs = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(thumbSource));
            encoder.Save(outMs);
            thumbnailPng = outMs.ToArray();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static BitmapSource? TryDecodeBitmapStream(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return null;
            var frame = decoder.Frames[0];
            if (frame.CanFreeze) frame.Freeze();
            return frame;
        }
        catch
        {
            return null;
        }
    }

    public static byte[]? WrapDibAsBmp(byte[] dibBytes)
    {
        if (dibBytes.Length < 40)
            return null;

        int biSize = BitConverter.ToInt32(dibBytes, 0);
        if (biSize < 40 || biSize > dibBytes.Length)
            return null;

        ushort bitCount = BitConverter.ToUInt16(dibBytes, 14);
        uint compression = BitConverter.ToUInt32(dibBytes, 16);
        uint clrUsed = BitConverter.ToUInt32(dibBytes, 32);

        int colorTableBytes;
        if (clrUsed > 0)
        {
            colorTableBytes = (int)(clrUsed * 4);
        }
        else if (bitCount <= 8)
        {
            colorTableBytes = (1 << bitCount) * 4;
        }
        else if (biSize == 40 && compression == 3) // BI_BITFIELDS
        {
            colorTableBytes = 12;
        }
        else
        {
            colorTableBytes = 0;
        }

        int headerSize = 14;
        int totalSize = headerSize + dibBytes.Length;
        int pixelOffset = headerSize + biSize + colorTableBytes;
        if (pixelOffset > totalSize)
            pixelOffset = headerSize + biSize;

        var bmp = new byte[totalSize];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.GetBytes(totalSize).CopyTo(bmp, 2);
        BitConverter.GetBytes(pixelOffset).CopyTo(bmp, 10);
        Buffer.BlockCopy(dibBytes, 0, bmp, headerSize, dibBytes.Length);
        return bmp;
    }
}
