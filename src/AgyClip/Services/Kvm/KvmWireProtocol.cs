using System.IO;
using AgyClip.Models;

namespace AgyClip.Services.Kvm;

public readonly record struct KvmEnterMessage(KvmScreenEdge EntryEdge, float EntryRatio, uint Epoch);
public readonly record struct KvmLeaveMessage(float ExitRatio, uint Epoch);
public readonly record struct KvmMouseDeltaMessage(short Dx, short Dy, uint Epoch);
public readonly record struct KvmMouseButtonMessage(RemoteMouseButtonKind Button, bool IsDown, uint Epoch);
public readonly record struct KvmMouseWheelMessage(short DeltaY, short DeltaX, uint Epoch);
public readonly record struct KvmEdgeConfigMessage(KvmScreenEdge SenderEdgeOfPeer);

/// <summary>
/// Compact little-endian binary codec for low-latency Software KVM frames over RemoteCryptoChannel.
/// </summary>
public static class KvmWireProtocol
{
    public static byte[] EncodeEnter(KvmEnterMessage m)
    {
        var b = new byte[9];
        b[0] = (byte)m.EntryEdge;
        WriteFloat(b, 1, m.EntryRatio);
        WriteU32(b, 5, m.Epoch);
        return b;
    }

    public static KvmEnterMessage DecodeEnter(byte[] b, int len)
    {
        if (len < 9) throw new InvalidDataException("Invalid KvmEnter payload.");
        var edge = Enum.IsDefined(typeof(KvmScreenEdge), b[0]) ? (KvmScreenEdge)b[0] : KvmScreenEdge.Left;
        return new KvmEnterMessage(edge, ReadFloat(b, 1), ReadU32(b, 5));
    }

    public static byte[] EncodeLeave(KvmLeaveMessage m)
    {
        var b = new byte[8];
        WriteFloat(b, 0, m.ExitRatio);
        WriteU32(b, 4, m.Epoch);
        return b;
    }

    public static KvmLeaveMessage DecodeLeave(byte[] b, int len)
    {
        if (len < 8) throw new InvalidDataException("Invalid KvmLeave payload.");
        return new KvmLeaveMessage(ReadFloat(b, 0), ReadU32(b, 4));
    }

    public static byte[] EncodeMouseDelta(KvmMouseDeltaMessage m)
    {
        var b = new byte[8];
        WriteI16(b, 0, m.Dx);
        WriteI16(b, 2, m.Dy);
        WriteU32(b, 4, m.Epoch);
        return b;
    }

    public static KvmMouseDeltaMessage DecodeMouseDelta(byte[] b, int len)
    {
        if (len < 8) throw new InvalidDataException("Invalid KvmMouseDelta payload.");
        return new KvmMouseDeltaMessage(ReadI16(b, 0), ReadI16(b, 2), ReadU32(b, 4));
    }

    public static byte[] EncodeMouseButton(KvmMouseButtonMessage m)
    {
        var b = new byte[6];
        b[0] = (byte)m.Button;
        b[1] = m.IsDown ? (byte)1 : (byte)0;
        WriteU32(b, 2, m.Epoch);
        return b;
    }

    public static KvmMouseButtonMessage DecodeMouseButton(byte[] b, int len)
    {
        if (len < 6) throw new InvalidDataException("Invalid KvmMouseButton payload.");
        return new KvmMouseButtonMessage((RemoteMouseButtonKind)b[0], b[1] != 0, ReadU32(b, 2));
    }

    public static byte[] EncodeMouseWheel(KvmMouseWheelMessage m)
    {
        var b = new byte[8];
        WriteI16(b, 0, m.DeltaY);
        WriteI16(b, 2, m.DeltaX);
        WriteU32(b, 4, m.Epoch);
        return b;
    }

    public static KvmMouseWheelMessage DecodeMouseWheel(byte[] b, int len)
    {
        if (len < 8) throw new InvalidDataException("Invalid KvmMouseWheel payload.");
        return new KvmMouseWheelMessage(ReadI16(b, 0), ReadI16(b, 2), ReadU32(b, 4));
    }

    public static byte[] EncodeEdgeConfig(KvmEdgeConfigMessage m) => new[] { (byte)m.SenderEdgeOfPeer };

    public static KvmEdgeConfigMessage DecodeEdgeConfig(byte[] b, int len)
    {
        if (len < 1) throw new InvalidDataException("Invalid KvmEdgeConfig payload.");
        var edge = Enum.IsDefined(typeof(KvmScreenEdge), b[0]) ? (KvmScreenEdge)b[0] : KvmScreenEdge.Right;
        return new KvmEdgeConfigMessage(edge);
    }

    private static void WriteU32(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v & 0xFF);
        b[o + 1] = (byte)((v >> 8) & 0xFF);
        b[o + 2] = (byte)((v >> 16) & 0xFF);
        b[o + 3] = (byte)((v >> 24) & 0xFF);
    }

    private static uint ReadU32(byte[] b, int o) =>
        (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));

    private static void WriteI16(byte[] b, int o, short v)
    {
        ushort u = unchecked((ushort)v);
        b[o] = (byte)(u & 0xFF);
        b[o + 1] = (byte)((u >> 8) & 0xFF);
    }

    private static short ReadI16(byte[] b, int o) =>
        unchecked((short)(b[o] | (b[o + 1] << 8)));

    private static void WriteFloat(byte[] b, int o, float v)
    {
        byte[] fb = BitConverter.GetBytes(v);
        if (!BitConverter.IsLittleEndian) Array.Reverse(fb);
        Buffer.BlockCopy(fb, 0, b, o, 4);
    }

    private static float ReadFloat(byte[] b, int o)
    {
        if (BitConverter.IsLittleEndian)
            return BitConverter.ToSingle(b, o);
        byte[] fb = { b[o + 3], b[o + 2], b[o + 1], b[o] };
        return BitConverter.ToSingle(fb, 0);
    }
}
