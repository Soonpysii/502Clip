namespace AgyClip.Models;

/// <summary>
/// Single Source of Truth for standard Win32 clipboard format identifiers.
/// </summary>
public static class ClipboardFormatIds
{
    public const uint Text = 1;
    public const uint Bitmap = 2;
    public const uint MetaFilePict = 3;
    public const uint Sylk = 4;
    public const uint Dif = 5;
    public const uint Tiff = 6;
    public const uint OemText = 7;
    public const uint Dib = 8;
    public const uint Palette = 9;
    public const uint PenData = 10;
    public const uint Riff = 11;
    public const uint Wave = 12;
    public const uint UnicodeText = 13;
    public const uint EnhMetaFile = 14;
    public const uint HDrop = 15;
    public const uint Locale = 16;
    public const uint DibV5 = 17;

    public const uint OwnerDisplay = 0x0080;
    public const uint DspText = 0x0081;
    public const uint DspBitmap = 0x0082;
    public const uint DspMetaFilePict = 0x0083;
    public const uint DspEnhMetaFile = 0x008E;

    public const uint RegisteredFormatFloor = 0xC000;

    public static string ResolveStandardName(uint formatId) => formatId switch
    {
        Text => "CF_TEXT",
        Bitmap => "CF_BITMAP",
        MetaFilePict => "CF_METAFILEPICT",
        Sylk => "CF_SYLK",
        Dif => "CF_DIF",
        Tiff => "CF_TIFF",
        OemText => "CF_OEMTEXT",
        Dib => "CF_DIB",
        Palette => "CF_PALETTE",
        PenData => "CF_PENDATA",
        Riff => "CF_RIFF",
        Wave => "CF_WAVE",
        UnicodeText => "CF_UNICODETEXT",
        EnhMetaFile => "CF_ENHMETAFILE",
        HDrop => "CF_HDROP",
        Locale => "CF_LOCALE",
        DibV5 => "CF_DIBV5",
        _ => $"CF_{formatId}"
    };
}
