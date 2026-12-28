using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;

namespace AgyClip.Views.Controllers;

internal readonly struct SharedClipboardSnapshot
{
    public readonly List<string>? FilePaths;
    public readonly string? Text;
    public readonly string? ImageB64;

    public SharedClipboardSnapshot(List<string>? files, string? text, string? imageB64)
    {
        FilePaths = files;
        Text = text;
        ImageB64 = imageB64;
    }
}

/// <summary>
/// Shared clipboard read/write/hash helpers reused cleanly by both Remote Desktop
/// and Software KVM controllers without duplicating WinForms/Win32 retry logic.
/// </summary>
internal static class RemoteClipboardSyncHelper
{
    private const int MaxClipboardImageBytes = 10 * 1024 * 1024;
    private const int JpegReencodeThresholdBytes = 4 * 1024 * 1024;
    public const int ClipboardRetryAttempts = 15;
    public const int ClipboardRetryDelayMs = 25;

    public static (SharedClipboardSnapshot? Snapshot, bool PrivacyExcluded) TryReadSnapshotSync(int maxAttempts, int retryDelayMs)
    {
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            var (snapshot, privacyExcluded, shouldRetry) = TryReadSnapshotOnUiThread();
            if (privacyExcluded) return (null, true);
            if (snapshot is not null) return (snapshot, false);
            if (!shouldRetry || attempt + 1 >= maxAttempts) return (null, false);
            Thread.Sleep(retryDelayMs);
        }
        return (null, false);
    }

    public static async Task<(SharedClipboardSnapshot? Snapshot, bool PrivacyExcluded)> TryReadSnapshotAsync(Dispatcher dispatcher)
    {
        for (int attempt = 0; attempt < ClipboardRetryAttempts; attempt++)
        {
            SharedClipboardSnapshot? result = null;
            bool privacyExcluded = false;
            bool retry = false;

            await dispatcher.InvokeAsync(() =>
            {
                (result, privacyExcluded, retry) = TryReadSnapshotOnUiThread();
            });

            if (privacyExcluded) return (null, true);
            if (result is not null) return (result, false);
            if (!retry && attempt >= 2) return (null, false);
            await Task.Delay(ClipboardRetryDelayMs).ConfigureAwait(false);
        }
        return (null, false);
    }

    public static (SharedClipboardSnapshot? Snapshot, bool PrivacyExcluded, bool Retry) TryReadSnapshotOnUiThread()
    {
        try
        {
            if (System.Windows.Forms.Clipboard.ContainsData("ExcludeClipboardContentFromMonitorProcessing") ||
                System.Windows.Forms.Clipboard.ContainsData("Clipboard Viewer Ignore"))
            {
                return (null, true, false);
            }

            if (System.Windows.Forms.Clipboard.ContainsFileDropList())
            {
                var dropList = System.Windows.Forms.Clipboard.GetFileDropList();
                var paths = new List<string>();
                if (dropList is not null)
                {
                    foreach (string? p in dropList)
                    {
                        if (!string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
                            paths.Add(p!);
                    }
                }
                if (paths.Count > 0)
                    return (new SharedClipboardSnapshot(paths, null, null), false, false);
            }

            if (System.Windows.Forms.Clipboard.ContainsText(System.Windows.Forms.TextDataFormat.UnicodeText))
            {
                string text = System.Windows.Forms.Clipboard.GetText(System.Windows.Forms.TextDataFormat.UnicodeText);
                if (!string.IsNullOrEmpty(text))
                    return (new SharedClipboardSnapshot(null, text, null), false, false);
            }
            else if (System.Windows.Forms.Clipboard.ContainsText())
            {
                string text = System.Windows.Forms.Clipboard.GetText();
                if (!string.IsNullOrEmpty(text))
                    return (new SharedClipboardSnapshot(null, text, null), false, false);
            }

            string? win32Text = Win32Clipboard.TryReadUnicodeText(IntPtr.Zero);
            if (!string.IsNullOrEmpty(win32Text))
                return (new SharedClipboardSnapshot(null, win32Text, null), false, false);

            byte[]? imageBytes = TryReadClipboardImageBytes();
            if (imageBytes is { Length: > 0 } && imageBytes.Length <= MaxClipboardImageBytes)
                return (new SharedClipboardSnapshot(null, null, Convert.ToBase64String(imageBytes)), false, false);

            return (null, false, false);
        }
        catch (COMException)
        {
            return (null, false, true);
        }
        catch (ExternalException)
        {
            return (null, false, true);
        }
        catch
        {
            return (null, false, false);
        }
    }

    public static void WritePayloadOnUiThread(RemoteClipboardPayload payload)
    {
        if (!string.IsNullOrEmpty(payload.PlainText))
        {
            try
            {
                System.Windows.Forms.Clipboard.SetText(payload.PlainText!, System.Windows.Forms.TextDataFormat.UnicodeText);
            }
            catch
            {
                if (!Win32Clipboard.WriteUnicodeText(IntPtr.Zero, payload.PlainText!))
                    throw;
            }
        }
        else if (!string.IsNullOrEmpty(payload.ImagePngBase64))
        {
            byte[] bytes = Convert.FromBase64String(payload.ImagePngBase64!);
            if (IsPngBytes(bytes))
            {
                bool wroteWin32 = Win32Clipboard.WriteFormatsToClipboard(IntPtr.Zero, new[]
                {
                    new ClipFormatData
                    {
                        FormatName = "PNG",
                        IsCustom = true,
                        RawData = bytes
                    }
                });

                if (!wroteWin32)
                {
                    using var imgStream = new MemoryStream(bytes);
                    using var img = Image.FromStream(imgStream);
                    using var bmp = new Bitmap(img);
                    using var pngStream = new MemoryStream(bytes);
                    var dataObj = new System.Windows.Forms.DataObject();
                    dataObj.SetImage(bmp);
                    dataObj.SetData("PNG", false, pngStream);
                    System.Windows.Forms.Clipboard.SetDataObject(dataObj, true);
                }
            }
            else
            {
                using var ms = new MemoryStream(bytes);
                using var img = Image.FromStream(ms);
                using var bmp = new Bitmap(img);
                System.Windows.Forms.Clipboard.SetImage(bmp);
            }
        }
    }

    public static int WriteFilesOnUiThread(IReadOnlyList<string> existingPaths)
    {
        var sc = new StringCollection();
        foreach (var p in existingPaths)
            sc.Add(p);
        System.Windows.Forms.Clipboard.SetFileDropList(sc);
        return sc.Count;
    }

    public static async Task TryWriteWithRetryAsync(
        Dispatcher dispatcher,
        ClipboardCoordinatorService clipboardCoordinator,
        Action writeAction,
        string contextTag,
        Action? onCompleted = null)
    {
        Exception? lastEx = null;
        try
        {
            for (int attempt = 0; attempt < ClipboardRetryAttempts; attempt++)
            {
                bool ok = false;
                bool retry = false;

                await dispatcher.InvokeAsync(() =>
                {
                    using var _ = clipboardCoordinator.SuspendAutoCapture();
                    try
                    {
                        writeAction();
                        ok = true;
                    }
                    catch (COMException ex)
                    {
                        lastEx = ex;
                        retry = true;
                    }
                    catch (ExternalException ex)
                    {
                        lastEx = ex;
                        retry = true;
                    }
                    catch (Exception ex)
                    {
                        lastEx = ex;
                        AppLogger.LogError(contextTag, ex);
                    }
                });

                if (ok) return;
                if (!retry) return;
                await Task.Delay(ClipboardRetryDelayMs).ConfigureAwait(false);
            }
            if (lastEx is not null)
                AppLogger.LogError(contextTag, lastEx);
        }
        finally
        {
            onCompleted?.Invoke();
        }
    }

    public static string ComputeSnapshotHash(SharedClipboardSnapshot snapshot)
    {
        if (snapshot.FilePaths is { Count: > 0 } paths)
            return ComputeFileListHash(paths);
        if (string.IsNullOrEmpty(snapshot.Text) && string.IsNullOrEmpty(snapshot.ImageB64))
            return string.Empty;
        return ComputeClipHash(snapshot.Text, snapshot.ImageB64);
    }

    public static string ComputeClipHash(string? text, string? imageB64)
    {
        string raw = (text ?? string.Empty) + "|" + (imageB64 ?? string.Empty);
        return XxHash64.Compute(Encoding.UTF8.GetBytes(raw)).ToString("x16");
    }

    public static string ComputeFileListHash(IReadOnlyList<string> paths)
    {
        var sb = new StringBuilder();
        foreach (var p in paths.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (File.Exists(p))
                {
                    var fi = new FileInfo(p);
                    sb.Append(fi.Name).Append('|').Append(fi.Length).Append('|').Append(fi.LastWriteTimeUtc.Ticks).Append(';');
                }
                else if (Directory.Exists(p))
                {
                    var di = new DirectoryInfo(p);
                    sb.Append("D:").Append(di.Name).Append('|').Append(di.LastWriteTimeUtc.Ticks).Append(';');
                }
            }
            catch { }
        }
        return "F:" + XxHash64.Compute(Encoding.UTF8.GetBytes(sb.ToString())).ToString("x16");
    }

    private static byte[]? TryReadClipboardImageBytes()
    {
        byte[]? pngBytes = TryGetRawPngBytes();
        if (pngBytes is { Length: > 0 })
        {
            if (pngBytes.Length <= JpegReencodeThresholdBytes)
                return pngBytes;

            using var ms = new MemoryStream(pngBytes);
            using var img = Image.FromStream(ms);
            byte[]? jpeg = TryEncodeJpeg(img, 90L);
            return jpeg is { Length: > 0 } && jpeg.Length < pngBytes.Length ? jpeg : pngBytes;
        }

        if (!System.Windows.Forms.Clipboard.ContainsImage())
            return null;

        using var clipImg = System.Windows.Forms.Clipboard.GetImage();
        if (clipImg is null) return null;

        using var pngStream = new MemoryStream();
        clipImg.Save(pngStream, ImageFormat.Png);
        byte[] encodedPng = pngStream.ToArray();
        if (encodedPng.Length <= JpegReencodeThresholdBytes)
            return encodedPng;

        byte[]? encodedJpeg = TryEncodeJpeg(clipImg, 90L);
        return encodedJpeg is { Length: > 0 } && encodedJpeg.Length < encodedPng.Length ? encodedJpeg : encodedPng;
    }

    private static byte[]? TryGetRawPngBytes()
    {
        try
        {
            var dataObj = System.Windows.Forms.Clipboard.GetDataObject();
            if (dataObj is null || !dataObj.GetDataPresent("PNG", autoConvert: false))
                return null;

            object? raw = dataObj.GetData("PNG", autoConvert: false);
            if (raw is byte[] bytes && bytes.Length > 0)
                return bytes;

            if (raw is MemoryStream ms)
            {
                if (ms.CanSeek) ms.Position = 0;
                return ms.ToArray();
            }

            if (raw is Stream stream)
            {
                if (stream.CanSeek) stream.Position = 0;
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                return copy.ToArray();
            }
        }
        catch { }
        return null;
    }

    private static byte[]? TryEncodeJpeg(Image image, long quality)
    {
        try
        {
            var codec = ImageCodecInfo.GetImageEncoders()
                .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
            if (codec is null) return null;

            using var encParams = new EncoderParameters(1);
            encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            using var ms = new MemoryStream();
            image.Save(ms, codec, encParams);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsPngBytes(byte[] bytes) =>
        bytes.Length >= 8 &&
        bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
}
