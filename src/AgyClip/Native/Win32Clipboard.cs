using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using AgyClip.Models;

namespace AgyClip.Native;

public static class Win32Clipboard
{
    public const int WM_CLIPBOARDUPDATE = 0x031D;

    public const uint CF_TEXT = 1;
    public const uint CF_BITMAP = 2;
    public const uint CF_METAFILEPICT = 3;
    public const uint CF_SYLK = 4;
    public const uint CF_DIF = 5;
    public const uint CF_TIFF = 6;
    public const uint CF_OEMTEXT = 7;
    public const uint CF_DIB = 8;
    public const uint CF_PALETTE = 9;
    public const uint CF_PENDATA = 10;
    public const uint CF_RIFF = 11;
    public const uint CF_WAVE = 12;
    public const uint CF_UNICODETEXT = 13;
    public const uint CF_ENHMETAFILE = 14;
    public const uint CF_HDROP = 15;
    public const uint CF_LOCALE = 16;
    public const uint CF_DIBV5 = 17;

    private const uint CF_OWNERDISPLAY = 0x0080;
    private const uint CF_DSPTEXT = 0x0081;
    private const uint CF_DSPBITMAP = 0x0082;
    private const uint CF_DSPMETAFILEPICT = 0x0083;
    private const uint CF_DSPENHMETAFILE = 0x008E;

    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint GMEM_INVALID_HANDLE = 0x8000;

    private static readonly HashSet<uint> NonHGlobalOrVolatileFormats = new()
    {
        CF_BITMAP,
        CF_METAFILEPICT,
        CF_PALETTE,
        CF_ENHMETAFILE,
        CF_LOCALE,
        CF_OWNERDISPLAY,
        CF_DSPTEXT,
        CF_DSPBITMAP,
        CF_DSPMETAFILEPICT,
        CF_DSPENHMETAFILE
    };

    private static readonly HashSet<string> PrivacyMarkerFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "ExcludeClipboardContentFromMonitorProcessing",
        "Clipboard Viewer Ignore"
    };

    private static readonly HashSet<string> IgnoredMetaFormatNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ExcludeClipboardContentFromMonitorProcessing",
        "CanIncludeInClipboardHistory",
        "CanUploadToCloudClipboard",
        "DataObject",
        "Ole Private Data"
    };

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    public static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClipboardFormatName(uint format, StringBuilder lpszFormatName, int cchMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern uint RegisterClipboardFormat(string lpszFormat);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GlobalFlags(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFile(IntPtr hDrop, uint iFile, StringBuilder? lpszFile, uint cch);

    public sealed record ClipboardCaptureResult(
        List<ClipFormatData> Formats,
        bool ExcludedByPrivacyMarker,
        bool TruncatedOversized);

    public static bool TryOpenClipboardWithRetry(IntPtr ownerHwnd, int maxAttempts = 6)
    {
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (OpenClipboard(ownerHwnd))
                return true;

            Thread.Sleep(20 * (attempt + 1));
        }
        return false;
    }

    public static ClipboardCaptureResult? CaptureCurrentClipboard(IntPtr ownerHwnd, long maxTotalBytes)
    {
        if (!TryOpenClipboardWithRetry(ownerHwnd))
            return null;

        try
        {
            var formatIds = new List<uint>();
            uint current = 0;
            while ((current = EnumClipboardFormats(current)) != 0)
            {
                formatIds.Add(current);
            }

            if (formatIds.Count == 0)
                return new ClipboardCaptureResult(new List<ClipFormatData>(), false, false);

            var formatNames = new Dictionary<uint, string>();
            foreach (var fid in formatIds)
            {
                var name = ResolveFormatName(fid);
                formatNames[fid] = name;
                if (PrivacyMarkerFormats.Contains(name))
                {
                    return new ClipboardCaptureResult(new List<ClipFormatData>(), true, false);
                }
            }

            bool hasUnicode = formatIds.Contains(CF_UNICODETEXT);
            bool hasDib = formatIds.Contains(CF_DIB) || formatIds.Contains(CF_DIBV5);
            bool hasPng = formatNames.Values.Any(n => string.Equals(n, "PNG", StringComparison.OrdinalIgnoreCase));

            var captured = new List<ClipFormatData>();
            long accumulatedBytes = 0;
            bool truncatedOversized = false;

            // Prioritize lightweight/essential formats first so size cap never drops text/file list
            var orderedIds = formatIds
                .OrderBy(id => id switch
                {
                    CF_UNICODETEXT => 0,
                    CF_HDROP => 1,
                    _ when string.Equals(formatNames[id], "PNG", StringComparison.OrdinalIgnoreCase) => 2,
                    _ when string.Equals(formatNames[id], "HTML Format", StringComparison.OrdinalIgnoreCase) => 3,
                    _ when string.Equals(formatNames[id], "Rich Text Format", StringComparison.OrdinalIgnoreCase) => 4,
                    CF_DIBV5 => 5,
                    CF_DIB => 6,
                    _ => 10
                })
                .ToList();

            foreach (var fid in orderedIds)
            {
                if (NonHGlobalOrVolatileFormats.Contains(fid))
                    continue;

                // Windows auto-synthesizes CF_TEXT & CF_OEMTEXT from CF_UNICODETEXT
                if (hasUnicode && (fid == CF_TEXT || fid == CF_OEMTEXT))
                    continue;

                var fname = formatNames[fid];
                if (IgnoredMetaFormatNames.Contains(fname))
                    continue;

                IntPtr hData = GetClipboardData(fid);
                if (hData == IntPtr.Zero)
                    continue;

                // Ensure handle is a valid HGLOBAL (not a GDI handle masquerading in a custom format)
                uint flags = GlobalFlags(hData);
                if (flags == GMEM_INVALID_HANDLE)
                    continue;

                ulong size = GlobalSize(hData).ToUInt64();
                if (size == 0)
                    continue;

                if (maxTotalBytes > 0 && (size > (ulong)maxTotalBytes || accumulatedBytes + (long)size > maxTotalBytes))
                {
                    truncatedOversized = true;
                    continue;
                }

                IntPtr ptr = GlobalLock(hData);
                if (ptr == IntPtr.Zero)
                    continue;

                try
                {
                    var buffer = new byte[(int)size];
                    Marshal.Copy(ptr, buffer, 0, buffer.Length);

                    captured.Add(new ClipFormatData
                    {
                        FormatId = fid,
                        FormatName = fname,
                        IsCustom = fid >= 0xC000,
                        RawData = buffer
                    });
                    accumulatedBytes += buffer.Length;
                }
                finally
                {
                    GlobalUnlock(hData);
                }
            }

            // Fallback: if clipboard only has GDI HBITMAP (CF_BITMAP) and no PNG/DIB, convert it to PNG
            if (!hasPng && !hasDib && IsClipboardFormatAvailable(CF_BITMAP))
            {
                IntPtr hBmp = GetClipboardData(CF_BITMAP);
                if (hBmp != IntPtr.Zero)
                {
                    var pngBytes = TryConvertHBitmapToPng(hBmp);
                    if (pngBytes is not null && (maxTotalBytes <= 0 || accumulatedBytes + pngBytes.Length <= maxTotalBytes))
                    {
                        uint pngFmt = RegisterClipboardFormat("PNG");
                        captured.Add(new ClipFormatData
                        {
                            FormatId = pngFmt,
                            FormatName = "PNG",
                            IsCustom = true,
                            RawData = pngBytes
                        });
                    }
                }
            }

            return new ClipboardCaptureResult(captured, false, truncatedOversized);
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static bool WriteFormatsToClipboard(IntPtr ownerHwnd, IReadOnlyList<ClipFormatData> formats)
    {
        if (formats.Count == 0)
            return false;

        if (!TryOpenClipboardWithRetry(ownerHwnd))
            return false;

        try
        {
            if (!EmptyClipboard())
                return false;

            int writtenCount = 0;
            bool wroteDib = false;
            byte[]? pngBytesForFallback = null;

            foreach (var fmt in formats)
            {
                if (fmt.RawData.Length == 0)
                    continue;

                uint targetFormatId = fmt.IsCustom || fmt.FormatId >= 0xC000
                    ? RegisterClipboardFormat(fmt.FormatName)
                    : fmt.FormatId;

                if (targetFormatId == 0)
                    continue;

                if (WriteHGlobalFormat(targetFormatId, fmt.RawData))
                {
                    writtenCount++;
                    if (targetFormatId == CF_DIB || targetFormatId == CF_DIBV5)
                        wroteDib = true;
                    if (string.Equals(fmt.FormatName, "PNG", StringComparison.OrdinalIgnoreCase))
                        pngBytesForFallback = fmt.RawData;
                }
            }

            // If we restored PNG without CF_DIB, synthesize CF_DIB so legacy Windows apps accept the paste
            if (!wroteDib && pngBytesForFallback is not null)
            {
                var dibBytes = TryConvertPngToDib(pngBytesForFallback);
                if (dibBytes is not null)
                {
                    WriteHGlobalFormat(CF_DIB, dibBytes);
                }
            }

            return writtenCount > 0;
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static bool WriteHGlobalFormat(uint formatId, byte[] data)
    {
        IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)data.Length);
        if (hGlobal == IntPtr.Zero)
            return false;

        IntPtr ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(hGlobal);
            return false;
        }

        try
        {
            Marshal.Copy(data, 0, ptr, data.Length);
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        if (SetClipboardData(formatId, hGlobal) == IntPtr.Zero)
        {
            // Ownership did NOT transfer on failure
            GlobalFree(hGlobal);
            return false;
        }

        return true;
    }

    public static List<string> ParseDropFilesBytes(byte[] rawDropData)
    {
        var result = new List<string>();
        if (rawDropData.Length < 20)
            return result;

        // DROPFILES header: pFiles (DWORD at 0), pt (8 bytes), fNC (4 bytes), fWide (DWORD at 16)
        int offset = BitConverter.ToInt32(rawDropData, 0);
        bool isWide = BitConverter.ToInt32(rawDropData, 16) != 0;
        if (offset < 20 || offset >= rawDropData.Length)
            return result;

        if (isWide)
        {
            var chars = Encoding.Unicode.GetString(rawDropData, offset, rawDropData.Length - offset);
            foreach (var part in chars.Split('\0'))
            {
                if (string.IsNullOrEmpty(part))
                    break;
                result.Add(part);
            }
        }
        else
        {
            var chars = Encoding.Default.GetString(rawDropData, offset, rawDropData.Length - offset);
            foreach (var part in chars.Split('\0'))
            {
                if (string.IsNullOrEmpty(part))
                    break;
                result.Add(part);
            }
        }

        return result;
    }

    public static string ResolveFormatName(uint formatId)
    {
        if (formatId < 0xC000)
        {
            return formatId switch
            {
                CF_TEXT => "CF_TEXT",
                CF_BITMAP => "CF_BITMAP",
                CF_METAFILEPICT => "CF_METAFILEPICT",
                CF_SYLK => "CF_SYLK",
                CF_DIF => "CF_DIF",
                CF_TIFF => "CF_TIFF",
                CF_OEMTEXT => "CF_OEMTEXT",
                CF_DIB => "CF_DIB",
                CF_PALETTE => "CF_PALETTE",
                CF_PENDATA => "CF_PENDATA",
                CF_RIFF => "CF_RIFF",
                CF_WAVE => "CF_WAVE",
                CF_UNICODETEXT => "CF_UNICODETEXT",
                CF_ENHMETAFILE => "CF_ENHMETAFILE",
                CF_HDROP => "CF_HDROP",
                CF_LOCALE => "CF_LOCALE",
                CF_DIBV5 => "CF_DIBV5",
                _ => $"CF_{formatId}"
            };
        }

        var sb = new StringBuilder(256);
        int len = GetClipboardFormatName(formatId, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : $"Custom_{formatId}";
    }

    private static byte[]? TryConvertHBitmapToPng(IntPtr hBitmap)
    {
        try
        {
            var bmpSource = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            bmpSource.Freeze();

            using var ms = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmpSource));
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? TryConvertPngToDib(byte[] pngBytes)
    {
        try
        {
            using var ms = new MemoryStream(pngBytes);
            var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];

            using var bmpStream = new MemoryStream();
            var bmpEncoder = new BmpBitmapEncoder();
            bmpEncoder.Frames.Add(BitmapFrame.Create(frame));
            bmpEncoder.Save(bmpStream);
            var bmpBytes = bmpStream.ToArray();
            if (bmpBytes.Length <= 14) return null;

            // Strip 14-byte BITMAPFILEHEADER to get pure CF_DIB
            var dib = new byte[bmpBytes.Length - 14];
            Buffer.BlockCopy(bmpBytes, 14, dib, 0, dib.Length);
            return dib;
        }
        catch
        {
            return null;
        }
    }
}
