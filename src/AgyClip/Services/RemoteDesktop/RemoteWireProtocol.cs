using System.IO;
using System.Text.Json;
using AgyClip.Models;

namespace AgyClip.Services.RemoteDesktop;

public readonly record struct RemoteMouseMoveMessage(ushort NormX, ushort NormY, byte MonitorIndex, uint Seq);
public readonly record struct RemoteMouseButtonMessage(ushort NormX, ushort NormY, RemoteMouseButtonKind Button, bool IsDown, byte MonitorIndex);
public readonly record struct RemoteMouseWheelMessage(ushort NormX, ushort NormY, short DeltaY, short DeltaX, byte MonitorIndex);
public readonly record struct RemoteKeyMessage(ushort VirtualKey, ushort ScanCode, RemoteKeyFlags Flags);
public readonly record struct RemoteQualityConfigMessage(RemoteQualityPreset Preset, byte TargetFps, ushort TargetBitrateMbps = 0);
public readonly record struct RemoteVideoAckMessage(uint DecodedFrameSeq, ushort DecodeMs);
public readonly record struct RemoteCursorMoveMessage(short X, short Y, bool Visible, ulong ShapeHash);
public readonly record struct RemoteClipboardFileChunkMessage(string BatchId, int FileIndex, long Offset, byte[] Data, int DataLength);

public sealed class RemoteCursorShapeMessage
{
    public ulong ShapeHash { get; set; }
    public ushort Width { get; set; }
    public ushort Height { get; set; }
    public short HotX { get; set; }
    public short HotY { get; set; }
    public RemoteCursorPixelFormat Format { get; set; }
    public byte[] BgraPixels { get; set; } = Array.Empty<byte>();
}

public sealed class RemoteH264FrameMessage
{
    public uint FrameSeq { get; set; }
    public ushort Width { get; set; }
    public ushort Height { get; set; }
    public byte MonitorIndex { get; set; }
    public RemoteVideoFrameFlags Flags { get; set; }
    public long CaptureTimestampMs { get; set; }
    public byte[] AnnexBData { get; set; } = Array.Empty<byte>();
}

public sealed class RemoteEncodedTile
{
    public ushort X { get; set; }
    public ushort Y { get; set; }
    public ushort Width { get; set; }
    public ushort Height { get; set; }
    public RemoteTileEncoding Encoding { get; set; }
    public byte[] Data { get; set; } = Array.Empty<byte>();
}

public sealed class RemoteTileBatchMessage
{
    public uint FrameSeq { get; set; }
    public ushort FrameWidth { get; set; }
    public ushort FrameHeight { get; set; }
    public byte MonitorIndex { get; set; }
    public List<RemoteEncodedTile> Tiles { get; set; } = new();
}

/// <summary>
/// Compact little-endian binary serialization for high-frequency LAN remote desktop frames
/// (mouse, keyboard, cursor, video headers, tile batches, and closed-loop acks).
/// </summary>
public static class RemoteWireProtocol
{
    public static byte[] SerializeJson<T>(T value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, AirDropConstants.JsonOptions);

    public static T? DeserializeJson<T>(byte[] data, int length)
    {
        if (data is null || length <= 0) return default;
        return JsonSerializer.Deserialize<T>(new ReadOnlySpan<byte>(data, 0, length), AirDropConstants.JsonOptions);
    }

    public static byte[] EncodeMouseMove(RemoteMouseMoveMessage m)
    {
        var b = new byte[9];
        WriteU16(b, 0, m.NormX);
        WriteU16(b, 2, m.NormY);
        b[4] = m.MonitorIndex;
        WriteU32(b, 5, m.Seq);
        return b;
    }

    public static RemoteMouseMoveMessage DecodeMouseMove(byte[] b, int len)
    {
        if (len < 9) throw new InvalidDataException("Invalid MouseMove payload.");
        return new RemoteMouseMoveMessage(ReadU16(b, 0), ReadU16(b, 2), b[4], ReadU32(b, 5));
    }

    public static byte[] EncodeMouseButton(RemoteMouseButtonMessage m)
    {
        var b = new byte[7];
        WriteU16(b, 0, m.NormX);
        WriteU16(b, 2, m.NormY);
        b[4] = (byte)m.Button;
        b[5] = m.IsDown ? (byte)1 : (byte)0;
        b[6] = m.MonitorIndex;
        return b;
    }

    public static RemoteMouseButtonMessage DecodeMouseButton(byte[] b, int len)
    {
        if (len < 7) throw new InvalidDataException("Invalid MouseButton payload.");
        return new RemoteMouseButtonMessage(ReadU16(b, 0), ReadU16(b, 2), (RemoteMouseButtonKind)b[4], b[5] != 0, b[6]);
    }

    public static byte[] EncodeMouseWheel(RemoteMouseWheelMessage m)
    {
        var b = new byte[9];
        WriteU16(b, 0, m.NormX);
        WriteU16(b, 2, m.NormY);
        WriteI16(b, 4, m.DeltaY);
        WriteI16(b, 6, m.DeltaX);
        b[8] = m.MonitorIndex;
        return b;
    }

    public static RemoteMouseWheelMessage DecodeMouseWheel(byte[] b, int len)
    {
        if (len < 9) throw new InvalidDataException("Invalid MouseWheel payload.");
        return new RemoteMouseWheelMessage(ReadU16(b, 0), ReadU16(b, 2), ReadI16(b, 4), ReadI16(b, 6), b[8]);
    }

    public static byte[] EncodeKeyEvent(RemoteKeyMessage m)
    {
        var b = new byte[5];
        WriteU16(b, 0, m.VirtualKey);
        WriteU16(b, 2, m.ScanCode);
        b[4] = (byte)m.Flags;
        return b;
    }

    public static RemoteKeyMessage DecodeKeyEvent(byte[] b, int len)
    {
        if (len < 5) throw new InvalidDataException("Invalid KeyEvent payload.");
        return new RemoteKeyMessage(ReadU16(b, 0), ReadU16(b, 2), (RemoteKeyFlags)b[4]);
    }

    public static byte[] EncodeQualityConfig(RemoteQualityConfigMessage m)
    {
        var b = new byte[4];
        b[0] = (byte)m.Preset;
        b[1] = m.TargetFps;
        WriteU16(b, 2, m.TargetBitrateMbps);
        return b;
    }

    public static RemoteQualityConfigMessage DecodeQualityConfig(byte[] b, int len)
    {
        if (len < 2) throw new InvalidDataException("Invalid QualityConfig payload.");
        var preset = Enum.IsDefined(typeof(RemoteQualityPreset), (int)b[0])
            ? (RemoteQualityPreset)b[0]
            : RemoteQualityPreset.SmartHybrid;
        ushort bitrateMbps = len >= 4 ? ReadU16(b, 2) : (ushort)0;
        return new RemoteQualityConfigMessage(preset, b[1], bitrateMbps);
    }

    public static byte[] EncodeVideoAck(RemoteVideoAckMessage m)
    {
        var b = new byte[6];
        WriteU32(b, 0, m.DecodedFrameSeq);
        WriteU16(b, 4, m.DecodeMs);
        return b;
    }

    public static RemoteVideoAckMessage DecodeVideoAck(byte[] b, int len)
    {
        if (len < 6) throw new InvalidDataException("Invalid VideoAck payload.");
        return new RemoteVideoAckMessage(ReadU32(b, 0), ReadU16(b, 4));
    }

    public static byte[] EncodePingPong(long ticksUtc)
    {
        var b = new byte[8];
        AirDropFraming.WriteInt64(b, 0, ticksUtc);
        return b;
    }

    public static long DecodePingPong(byte[] b, int len)
    {
        if (len < 8) throw new InvalidDataException("Invalid Ping/Pong payload.");
        return AirDropFraming.ReadInt64(b, 0);
    }

    public static byte[] EncodePrivacyScreenControl(bool enable) => new[] { enable ? (byte)1 : (byte)0 };

    public static bool DecodePrivacyScreenControl(byte[] b, int len) => len >= 1 && b[0] != 0;

    public static byte[] EncodeClipboardFileChunk(string batchId, int fileIndex, long offset, byte[] data, int count)
    {
        byte[] idBytes = System.Text.Encoding.UTF8.GetBytes(batchId ?? string.Empty);
        if (idBytes.Length > 255) throw new ArgumentException("BatchId too long.", nameof(batchId));
        var b = new byte[1 + idBytes.Length + 4 + 8 + count];
        b[0] = (byte)idBytes.Length;
        if (idBytes.Length > 0)
            Buffer.BlockCopy(idBytes, 0, b, 1, idBytes.Length);
        int pos = 1 + idBytes.Length;
        WriteU32(b, pos, unchecked((uint)fileIndex));
        AirDropFraming.WriteInt64(b, pos + 4, offset);
        if (count > 0)
            Buffer.BlockCopy(data, 0, b, pos + 12, count);
        return b;
    }

    public static RemoteClipboardFileChunkMessage DecodeClipboardFileChunk(byte[] b, int len)
    {
        if (len < 13) throw new InvalidDataException("Invalid ClipboardFileChunk payload.");
        int idLen = b[0];
        if (1 + idLen + 12 > len) throw new InvalidDataException("Truncated ClipboardFileChunk header.");
        string batchId = idLen > 0 ? System.Text.Encoding.UTF8.GetString(b, 1, idLen) : string.Empty;
        int pos = 1 + idLen;
        int fileIndex = unchecked((int)ReadU32(b, pos));
        long offset = AirDropFraming.ReadInt64(b, pos + 4);
        int dataStart = pos + 12;
        int dataLen = len - dataStart;
        var data = dataLen > 0 ? new byte[dataLen] : Array.Empty<byte>();
        if (dataLen > 0)
            Buffer.BlockCopy(b, dataStart, data, 0, dataLen);
        return new RemoteClipboardFileChunkMessage(batchId, fileIndex, offset, data, dataLen);
    }

    public static byte[] EncodeCursorMove(RemoteCursorMoveMessage m)
    {
        var b = new byte[13];
        WriteI16(b, 0, m.X);
        WriteI16(b, 2, m.Y);
        b[4] = m.Visible ? (byte)1 : (byte)0;
        AirDropFraming.WriteUInt64(b, 5, m.ShapeHash);
        return b;
    }

    public static RemoteCursorMoveMessage DecodeCursorMove(byte[] b, int len)
    {
        if (len < 13) throw new InvalidDataException("Invalid CursorMove payload.");
        return new RemoteCursorMoveMessage(ReadI16(b, 0), ReadI16(b, 2), b[4] != 0, AirDropFraming.ReadUInt64(b, 5));
    }

    public static byte[] EncodeCursorShape(RemoteCursorShapeMessage m)
    {
        int rawLen = m.BgraPixels?.Length ?? 0;
        var b = new byte[17 + rawLen];
        AirDropFraming.WriteUInt64(b, 0, m.ShapeHash);
        WriteU16(b, 8, m.Width);
        WriteU16(b, 10, m.Height);
        WriteI16(b, 12, m.HotX);
        WriteI16(b, 14, m.HotY);
        b[16] = (byte)m.Format;
        if (rawLen > 0)
            Buffer.BlockCopy(m.BgraPixels!, 0, b, 17, rawLen);
        return b;
    }

    public static RemoteCursorShapeMessage DecodeCursorShape(byte[] b, int len)
    {
        if (len < 17) throw new InvalidDataException("Invalid CursorShape payload.");
        int pixLen = len - 17;
        var pixels = pixLen > 0 ? new byte[pixLen] : Array.Empty<byte>();
        if (pixLen > 0) Buffer.BlockCopy(b, 17, pixels, 0, pixLen);
        return new RemoteCursorShapeMessage
        {
            ShapeHash = AirDropFraming.ReadUInt64(b, 0),
            Width = ReadU16(b, 8),
            Height = ReadU16(b, 10),
            HotX = ReadI16(b, 12),
            HotY = ReadI16(b, 14),
            Format = (RemoteCursorPixelFormat)b[16],
            BgraPixels = pixels
        };
    }

    public static byte[] EncodeH264Frame(RemoteH264FrameMessage m)
    {
        int dataLen = m.AnnexBData?.Length ?? 0;
        var b = new byte[18 + dataLen];
        WriteU32(b, 0, m.FrameSeq);
        WriteU16(b, 4, m.Width);
        WriteU16(b, 6, m.Height);
        b[8] = m.MonitorIndex;
        b[9] = (byte)m.Flags;
        AirDropFraming.WriteInt64(b, 10, m.CaptureTimestampMs);
        if (dataLen > 0)
            Buffer.BlockCopy(m.AnnexBData!, 0, b, 18, dataLen);
        return b;
    }

    public static RemoteH264FrameMessage DecodeH264Frame(byte[] b, int len)
    {
        if (len < 18) throw new InvalidDataException("Invalid VideoH264Frame payload.");
        int dataLen = len - 18;
        var annexB = dataLen > 0 ? new byte[dataLen] : Array.Empty<byte>();
        if (dataLen > 0) Buffer.BlockCopy(b, 18, annexB, 0, dataLen);
        return new RemoteH264FrameMessage
        {
            FrameSeq = ReadU32(b, 0),
            Width = ReadU16(b, 4),
            Height = ReadU16(b, 6),
            MonitorIndex = b[8],
            Flags = (RemoteVideoFrameFlags)b[9],
            CaptureTimestampMs = AirDropFraming.ReadInt64(b, 10),
            AnnexBData = annexB
        };
    }

    public static byte[] EncodeTileBatch(RemoteTileBatchMessage batch)
    {
        int totalSize = 11;
        for (int i = 0; i < batch.Tiles.Count; i++)
            totalSize += 13 + (batch.Tiles[i].Data?.Length ?? 0);

        var b = new byte[totalSize];
        WriteU32(b, 0, batch.FrameSeq);
        WriteU16(b, 4, batch.FrameWidth);
        WriteU16(b, 6, batch.FrameHeight);
        b[8] = batch.MonitorIndex;
        WriteU16(b, 9, (ushort)Math.Min(ushort.MaxValue, batch.Tiles.Count));

        int pos = 11;
        for (int i = 0; i < batch.Tiles.Count; i++)
        {
            var t = batch.Tiles[i];
            int dlen = t.Data?.Length ?? 0;
            WriteU16(b, pos, t.X);
            WriteU16(b, pos + 2, t.Y);
            WriteU16(b, pos + 4, t.Width);
            WriteU16(b, pos + 6, t.Height);
            b[pos + 8] = (byte)t.Encoding;
            WriteU32(b, pos + 9, (uint)dlen);
            pos += 13;
            if (dlen > 0)
            {
                Buffer.BlockCopy(t.Data!, 0, b, pos, dlen);
                pos += dlen;
            }
        }
        return b;
    }

    public static RemoteTileBatchMessage DecodeTileBatch(byte[] b, int len)
    {
        if (len < 11) throw new InvalidDataException("Invalid TileBatch payload.");
        var batch = new RemoteTileBatchMessage
        {
            FrameSeq = ReadU32(b, 0),
            FrameWidth = ReadU16(b, 4),
            FrameHeight = ReadU16(b, 6),
            MonitorIndex = b[8]
        };
        int count = ReadU16(b, 9);
        int pos = 11;
        for (int i = 0; i < count; i++)
        {
            if (pos + 13 > len) throw new InvalidDataException("Truncated tile header.");
            ushort x = ReadU16(b, pos);
            ushort y = ReadU16(b, pos + 2);
            ushort w = ReadU16(b, pos + 4);
            ushort h = ReadU16(b, pos + 6);
            var enc = (RemoteTileEncoding)b[pos + 8];
            int dlen = checked((int)ReadU32(b, pos + 9));
            pos += 13;
            if (dlen < 0 || pos + dlen > len) throw new InvalidDataException("Truncated tile data.");
            var data = dlen > 0 ? new byte[dlen] : Array.Empty<byte>();
            if (dlen > 0)
            {
                Buffer.BlockCopy(b, pos, data, 0, dlen);
                pos += dlen;
            }
            batch.Tiles.Add(new RemoteEncodedTile
            {
                X = x,
                Y = y,
                Width = w,
                Height = h,
                Encoding = enc,
                Data = data
            });
        }
        return batch;
    }

    private static void WriteU16(byte[] b, int o, ushort v) { b[o] = (byte)(v & 0xFF); b[o + 1] = (byte)(v >> 8); }
    private static void WriteI16(byte[] b, int o, short v) => WriteU16(b, o, unchecked((ushort)v));
    private static void WriteU32(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v & 0xFF);
        b[o + 1] = (byte)((v >> 8) & 0xFF);
        b[o + 2] = (byte)((v >> 16) & 0xFF);
        b[o + 3] = (byte)((v >> 24) & 0xFF);
    }

    private static ushort ReadU16(byte[] b, int o) => (ushort)(b[o] | (b[o + 1] << 8));
    private static short ReadI16(byte[] b, int o) => unchecked((short)ReadU16(b, o));
    private static uint ReadU32(byte[] b, int o) =>
        (uint)b[o] | ((uint)b[o + 1] << 8) | ((uint)b[o + 2] << 16) | ((uint)b[o + 3] << 24);
}
