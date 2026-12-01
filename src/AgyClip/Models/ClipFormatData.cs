namespace AgyClip.Models;

public sealed class ClipFormatData
{
    public long Id { get; set; }
    public long ItemId { get; set; }
    public uint FormatId { get; set; }
    public string FormatName { get; set; } = string.Empty;
    public bool IsCustom { get; set; }
    public byte[] RawData { get; set; } = Array.Empty<byte>();
}
