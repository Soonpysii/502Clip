using System.IO;
using System.Text;

namespace AgyClip.Native.RemoteDesktop;

public enum ElevationOpCode : byte
{
    Ping = 1,
    InjectMouse = 2,
    InjectMouseRelative = 3,
    InjectKey = 4,
    InjectInputBatch = 5,
    QueryCursorAndDesktop = 6,
    CaptureDesktopFrame = 7,
    Shutdown = 8
}

public readonly record struct ElevationInputEntry(
    uint Type,
    int Dx,
    int Dy,
    uint MouseData,
    ushort Vk,
    ushort Scan,
    uint Flags);

public readonly record struct ElevationCursorState(
    bool CursorOk,
    int X,
    int Y,
    bool IsSecureDesktop,
    bool IsForegroundElevated);

/// <summary>
/// Binary IPC protocol shared between the user-mode 502Clip UI and the per-session SYSTEM elevation helper.
/// Uses explicit little-endian framing with strict payload bounds so partial pipe reads never corrupt frames.
/// </summary>
public static class ElevationHelperProtocol
{
    public const int MaxFrameBytes = 64 * 1024 * 1024;
    public const int MaxBatchInputs = 256;

    public static string GetPipeNameForSession(uint sessionId) =>
        $"502Clip_ElevHelper_S{sessionId}_v1";

    public static void WriteExact(Stream stream, byte[] buffer, int offset, int count)
    {
        stream.Write(buffer, offset, count);
        stream.Flush();
    }

    public static bool TryReadExact(Stream stream, byte[] buffer, int offset, int count)
    {
        int readTotal = 0;
        while (readTotal < count)
        {
            int n = stream.Read(buffer, offset + readTotal, count - readTotal);
            if (n <= 0)
                return false;
            readTotal += n;
        }
        return true;
    }

    public static BinaryWriter CreateWriter(MemoryStream ms) =>
        new(ms, Encoding.UTF8, leaveOpen: true);

    public static BinaryReader CreateReader(byte[] data, int length) =>
        new(new MemoryStream(data, 0, length, writable: false), Encoding.UTF8, leaveOpen: false);

    public static void WriteMessage(Stream stream, byte[] payload)
    {
        if (payload.Length > MaxFrameBytes)
            throw new InvalidOperationException($"IPC frame too large: {payload.Length}");

        var lenBuf = new byte[4];
        lenBuf[0] = (byte)(payload.Length & 0xFF);
        lenBuf[1] = (byte)((payload.Length >> 8) & 0xFF);
        lenBuf[2] = (byte)((payload.Length >> 16) & 0xFF);
        lenBuf[3] = (byte)((payload.Length >> 24) & 0xFF);
        stream.Write(lenBuf, 0, 4);
        if (payload.Length > 0)
            stream.Write(payload, 0, payload.Length);
        stream.Flush();
    }

    public static byte[]? TryReadMessage(Stream stream)
    {
        var lenBuf = new byte[4];
        if (!TryReadExact(stream, lenBuf, 0, 4))
            return null;

        int len = lenBuf[0] | (lenBuf[1] << 8) | (lenBuf[2] << 16) | (lenBuf[3] << 24);
        if (len < 0 || len > MaxFrameBytes)
            return null;

        var data = new byte[len];
        if (len > 0 && !TryReadExact(stream, data, 0, len))
            return null;
        return data;
    }

    public static void WriteInputEntry(BinaryWriter w, in ElevationInputEntry entry)
    {
        w.Write(entry.Type);
        w.Write(entry.Dx);
        w.Write(entry.Dy);
        w.Write(entry.MouseData);
        w.Write(entry.Vk);
        w.Write(entry.Scan);
        w.Write(entry.Flags);
    }

    public static ElevationInputEntry ReadInputEntry(BinaryReader r) =>
        new(
            r.ReadUInt32(),
            r.ReadInt32(),
            r.ReadInt32(),
            r.ReadUInt32(),
            r.ReadUInt16(),
            r.ReadUInt16(),
            r.ReadUInt32());

    public static byte[] EncodePingRequest() => new[] { (byte)ElevationOpCode.Ping };

    public static byte[] EncodeInjectMouseRequest(int dx, int dy, uint mouseData, uint flags)
    {
        using var ms = new MemoryStream(17);
        using var w = CreateWriter(ms);
        w.Write((byte)ElevationOpCode.InjectMouse);
        w.Write(dx);
        w.Write(dy);
        w.Write(mouseData);
        w.Write(flags);
        w.Flush();
        return ms.ToArray();
    }

    public static byte[] EncodeInjectMouseRelativeRequest(int dx, int dy)
    {
        using var ms = new MemoryStream(9);
        using var w = CreateWriter(ms);
        w.Write((byte)ElevationOpCode.InjectMouseRelative);
        w.Write(dx);
        w.Write(dy);
        w.Flush();
        return ms.ToArray();
    }

    public static byte[] EncodeInjectKeyRequest(ushort vk, ushort scan, uint flags)
    {
        using var ms = new MemoryStream(9);
        using var w = CreateWriter(ms);
        w.Write((byte)ElevationOpCode.InjectKey);
        w.Write(vk);
        w.Write(scan);
        w.Write(flags);
        w.Flush();
        return ms.ToArray();
    }

    public static byte[] EncodeInjectBatchRequest(IReadOnlyList<ElevationInputEntry> entries)
    {
        int count = Math.Min(MaxBatchInputs, entries.Count);
        using var ms = new MemoryStream(5 + count * 24);
        using var w = CreateWriter(ms);
        w.Write((byte)ElevationOpCode.InjectInputBatch);
        w.Write(count);
        for (int i = 0; i < count; i++)
            WriteInputEntry(w, entries[i]);
        w.Flush();
        return ms.ToArray();
    }

    public static byte[] EncodeQueryCursorRequest() => new[] { (byte)ElevationOpCode.QueryCursorAndDesktop };

    public static byte[] EncodeCaptureFrameRequest(int left, int top, int width, int height, bool drawCursor)
    {
        using var ms = new MemoryStream(18);
        using var w = CreateWriter(ms);
        w.Write((byte)ElevationOpCode.CaptureDesktopFrame);
        w.Write(left);
        w.Write(top);
        w.Write(width);
        w.Write(height);
        w.Write(drawCursor);
        w.Flush();
        return ms.ToArray();
    }

    public static byte[] EncodeShutdownRequest() => new[] { (byte)ElevationOpCode.Shutdown };
}
