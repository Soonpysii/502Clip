using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using AgyClip.Services.RemoteDesktop;

namespace AgyClip.Services.Kvm;

public enum KvmUdpPacketType : byte
{
    Probe = 1,
    ProbeAck = 2,
    MouseDelta = 3,
    KeepAwake = 4
}

public readonly record struct KvmUdpPacket(
    KvmUdpPacketType Type,
    uint Epoch,
    uint Seq,
    short Dx,
    short Dy,
    int AccX,
    int AccY,
    uint TimestampMs);

/// <summary>
/// Encrypted, fixed 57-byte UDP fast path for high-frequency Software KVM mouse deltas.
/// Eliminates TCP head-of-line blocking under Wi-Fi jitter while keeping Encrypt-then-MAC
/// (AES-256-CTR single-block + HMAC-SHA256-128) and WMM EF QoS priority.
/// </summary>
public sealed class KvmUdpMouseChannel : IDisposable
{
    public const int PacketSize = 57;
    private const int HeaderSize = 9;      // [Type:1][Epoch:4][Seq:4]
    private const int IvOffset = 9;        // [Salt:8][Epoch:4][Seq:4]
    private const int IvSize = 16;
    private const int CipherOffset = 25;   // 16 bytes AES-CTR ciphertext
    private const int CipherSize = 16;
    private const int MacOffset = 41;      // 16 bytes truncated HMAC-SHA256
    private const int MacSize = 16;
    private const int SioUdpConnReset = -1744830452;
    private const int DscpEfTos = 0xB8;    // WMM Voice / highest low-latency queue
    private const int QosTrafficTypeVoice = 4;
    private const uint QosNonAdaptiveFlow = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct QOS_VERSION
    {
        public ushort MajorVersion;
        public ushort MinorVersion;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SOCKADDR_IN
    {
        public short sin_family;
        public ushort sin_port;
        public uint sin_addr;
        public ulong sin_zero;
    }

    [DllImport("qwave.dll", SetLastError = true)]
    private static extern bool QOSCreateHandle(ref QOS_VERSION version, out IntPtr qosHandle);

    [DllImport("qwave.dll", SetLastError = true)]
    private static extern bool QOSAddSocketToFlow(
        IntPtr qosHandle,
        IntPtr socket,
        ref SOCKADDR_IN destAddr,
        int trafficType,
        uint flags,
        ref uint flowId);

    [DllImport("qwave.dll", SetLastError = true)]
    private static extern bool QOSRemoveSocketFromFlow(
        IntPtr qosHandle,
        IntPtr socket,
        uint flowId,
        uint reserved);

    [DllImport("qwave.dll", SetLastError = true)]
    private static extern bool QOSCloseHandle(IntPtr qosHandle);

    private readonly Socket _socket;
    private readonly object _qosLock = new();
    private IntPtr _qosHandle;
    private uint _qosFlowId;
    private IPEndPoint? _qosEndPoint;
    private volatile IPEndPoint? _defaultRemoteEndPoint;
    private readonly byte[] _txSalt;
    private readonly Aes _txAes;
    private readonly Aes _rxAes;
    private readonly ICryptoTransform _txCtr;
    private readonly ICryptoTransform _rxCtr;
    private readonly HMACSHA256 _txHmac;
    private readonly HMACSHA256 _rxHmac;

    private readonly object _txLock = new();
    private readonly object _rxLock = new();
    private readonly byte[] _txPacketBuf = new byte[PacketSize];
    private readonly byte[] _txPlainBuf = new byte[CipherSize];
    private readonly byte[] _txKeystreamBuf = new byte[CipherSize];
    private readonly byte[] _rxKeystreamBuf = new byte[CipherSize];
    private readonly byte[] _rxPlainBuf = new byte[CipherSize];
    private readonly byte[] _rxIvBuf = new byte[IvSize];

    private Thread? _rxThread;
    private volatile bool _disposed;

    public int LocalPort { get; }

    public int AvailableBytes
    {
        get
        {
            if (_disposed) return 0;
            try { return _socket.Available; }
            catch { return 0; }
        }
    }

    public static Socket CreateBoundUdpSocket(IPAddress bindAddress)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try { socket.IOControl((IOControlCode)SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null); } catch { }
        try { socket.SendBufferSize = 64 * 1024; } catch { }
        try { socket.ReceiveBufferSize = 64 * 1024; } catch { }
        try { socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, DscpEfTos); } catch { }
        socket.Bind(new IPEndPoint(bindAddress ?? IPAddress.Any, 0));
        return socket;
    }

    public KvmUdpMouseChannel(IPAddress bindAddress, IPEndPoint? remoteEndPoint, RemoteSessionKeys keys, bool isSecondary)
        : this(CreateBoundUdpSocket(bindAddress), remoteEndPoint, keys, isSecondary)
    {
    }

    public KvmUdpMouseChannel(Socket boundSocket, IPEndPoint? remoteEndPoint, RemoteSessionKeys keys, bool isSecondary)
    {
        if (boundSocket is null) throw new ArgumentNullException(nameof(boundSocket));
        if (keys is null) throw new ArgumentNullException(nameof(keys));

        byte[] txEncKey, txMacKey, rxEncKey, rxMacKey;
        if (isSecondary)
        {
            txEncKey = keys.HostToViewerEncKey;
            txMacKey = keys.HostToViewerMacKey;
            rxEncKey = keys.ViewerToHostEncKey;
            rxMacKey = keys.ViewerToHostMacKey;
        }
        else
        {
            txEncKey = keys.ViewerToHostEncKey;
            txMacKey = keys.ViewerToHostMacKey;
            rxEncKey = keys.HostToViewerEncKey;
            rxMacKey = keys.HostToViewerMacKey;
        }

        _txSalt = RemoteEcdhKeyPair.CreateRandomNonce(8);
        _txAes = CreateCtrAes(txEncKey);
        _rxAes = CreateCtrAes(rxEncKey);
        _txCtr = _txAes.CreateEncryptor();
        _rxCtr = _rxAes.CreateEncryptor();
        _txHmac = new HMACSHA256(txMacKey);
        _rxHmac = new HMACSHA256(rxMacKey);

        _socket = boundSocket;
        LocalPort = ((IPEndPoint)_socket.LocalEndPoint!).Port;
        if (remoteEndPoint is { Port: > 0, AddressFamily: AddressFamily.InterNetwork })
        {
            var ep = new IPEndPoint(remoteEndPoint.Address, remoteEndPoint.Port);
            _defaultRemoteEndPoint = ep;
            AttachQosFlow(ep);
        }
    }

    public void UpdateRemoteEndPoint(IPEndPoint remoteEndPoint)
    {
        if (_disposed || remoteEndPoint is null || remoteEndPoint.Port <= 0) return;
        var addr = remoteEndPoint.Address;
        if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
        if (addr.AddressFamily != AddressFamily.InterNetwork) return;

        var current = _defaultRemoteEndPoint;
        if (current is not null && current.Address.Equals(addr) && current.Port == remoteEndPoint.Port)
            return;

        var ep = new IPEndPoint(addr, remoteEndPoint.Port);
        _defaultRemoteEndPoint = ep;
        AttachQosFlow(ep);
    }

    private void AttachQosFlow(IPEndPoint ep)
    {
        if (_disposed || ep.Port <= 0 || ep.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ep.Address))
            return;

        lock (_qosLock)
        {
            if (_disposed) return;
            if (_qosEndPoint is not null && _qosEndPoint.Address.Equals(ep.Address) && _qosEndPoint.Port == ep.Port)
                return;

            try
            {
                if (_qosHandle != IntPtr.Zero && _qosFlowId != 0)
                {
                    try { QOSRemoveSocketFromFlow(_qosHandle, _socket.Handle, _qosFlowId, 0); } catch { }
                    _qosFlowId = 0;
                    _qosEndPoint = null;
                }

                if (_qosHandle == IntPtr.Zero)
                {
                    var ver = new QOS_VERSION { MajorVersion = 1, MinorVersion = 0 };
                    if (!QOSCreateHandle(ref ver, out _qosHandle))
                    {
                        _qosHandle = IntPtr.Zero;
                        return;
                    }
                }

                var addr = new SOCKADDR_IN
                {
                    sin_family = 2,
                    sin_port = unchecked((ushort)IPAddress.HostToNetworkOrder((short)ep.Port)),
                    sin_addr = BitConverter.ToUInt32(ep.Address.GetAddressBytes(), 0),
                    sin_zero = 0
                };
                uint flowId = 0;
                if (QOSAddSocketToFlow(_qosHandle, _socket.Handle, ref addr, QosTrafficTypeVoice, QosNonAdaptiveFlow, ref flowId))
                {
                    _qosFlowId = flowId;
                    _qosEndPoint = ep;
                }
            }
            catch
            {
                // Non-admin / restricted policy / unsupported environment falls back cleanly to IP_TOS / best-effort.
            }
        }
    }

    private void CleanupQos()
    {
        lock (_qosLock)
        {
            if (_qosHandle != IntPtr.Zero)
            {
                try
                {
                    if (_qosFlowId != 0)
                        QOSRemoveSocketFromFlow(_qosHandle, _socket.Handle, _qosFlowId, 0);
                }
                catch { }
                try { QOSCloseHandle(_qosHandle); } catch { }
                _qosFlowId = 0;
                _qosEndPoint = null;
                _qosHandle = IntPtr.Zero;
            }
        }
    }

    private static Aes CreateCtrAes(byte[] key)
    {
        var aes = Aes.Create();
        aes.KeySize = 256;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.Key = key;
        return aes;
    }

    public void StartReceiving(Action<KvmUdpPacket, IPEndPoint> onPacket)
    {
        if (_disposed || _rxThread is not null) return;
        _rxThread = new Thread(() => ReceiveLoop(onPacket))
        {
            IsBackground = true,
            Name = "502Clip-KvmUdpRx",
            Priority = ThreadPriority.AboveNormal
        };
        _rxThread.Start();
    }

    public bool SendProbe(uint seq)
    {
        var target = _defaultRemoteEndPoint;
        if (target is null) return false;
        return SendPacket(target, new KvmUdpPacket(KvmUdpPacketType.Probe, 0, seq, 0, 0, 0, 0, 0));
    }

    public bool SendProbeAck(EndPoint target, uint seq) =>
        SendPacket(target, new KvmUdpPacket(KvmUdpPacketType.ProbeAck, 0, seq, 0, 0, 0, 0, 0));

    public bool SendKeepAwake(uint epoch, uint seq)
    {
        var target = _defaultRemoteEndPoint;
        if (target is null) return false;
        return SendPacket(target, new KvmUdpPacket(KvmUdpPacketType.KeepAwake, epoch, seq, 0, 0, 0, 0, 0));
    }

    public bool SendMouseDelta(uint epoch, uint seq, short dx, short dy, int accX, int accY, uint timestampMs)
    {
        var target = _defaultRemoteEndPoint;
        if (target is null) return false;
        return SendPacket(target, new KvmUdpPacket(KvmUdpPacketType.MouseDelta, epoch, seq, dx, dy, accX, accY, timestampMs));
    }

    private bool SendPacket(EndPoint target, in KvmUdpPacket packet)
    {
        if (_disposed) return false;
        lock (_txLock)
        {
            if (_disposed) return false;
            if (!TryEncodePacket(packet, _txPacketBuf)) return false;
            try
            {
                _socket.SendTo(_txPacketBuf, 0, PacketSize, SocketFlags.None, target);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public bool TryEncodePacket(in KvmUdpPacket packet, byte[] dest)
    {
        if (dest is null || dest.Length < PacketSize) return false;
        lock (_txLock)
        {
            if (_disposed) return false;

            dest[0] = (byte)packet.Type;
            WriteU32(dest, 1, packet.Epoch);
            WriteU32(dest, 5, packet.Seq);

            // Deterministic per-packet unique IV = [8B session salt][4B epoch][4B seq]
            Buffer.BlockCopy(_txSalt, 0, dest, IvOffset, 8);
            WriteU32(dest, IvOffset + 8, packet.Epoch);
            WriteU32(dest, IvOffset + 12, packet.Seq);

            WriteI16(_txPlainBuf, 0, packet.Dx);
            WriteI16(_txPlainBuf, 2, packet.Dy);
            WriteI32(_txPlainBuf, 4, packet.AccX);
            WriteI32(_txPlainBuf, 8, packet.AccY);
            WriteU32(_txPlainBuf, 12, packet.TimestampMs);

            _txCtr.TransformBlock(dest, IvOffset, IvSize, _txKeystreamBuf, 0);
            for (int i = 0; i < CipherSize; i++)
                dest[CipherOffset + i] = (byte)(_txPlainBuf[i] ^ _txKeystreamBuf[i]);

            byte[] tag = _txHmac.ComputeHash(dest, 0, MacOffset);
            Buffer.BlockCopy(tag, 0, dest, MacOffset, MacSize);
            return true;
        }
    }

    public bool TryDecodePacket(byte[] buf, int length, out KvmUdpPacket packet)
    {
        packet = default;
        if (buf is null || length != PacketSize) return false;

        lock (_rxLock)
        {
            if (_disposed) return false;

            byte[] computed = _rxHmac.ComputeHash(buf, 0, MacOffset);
            if (!ConstantTimeEquals(computed, 0, buf, MacOffset, MacSize))
                return false;

            byte rawType = buf[0];
            if (rawType is not ((byte)KvmUdpPacketType.Probe or (byte)KvmUdpPacketType.ProbeAck or (byte)KvmUdpPacketType.MouseDelta or (byte)KvmUdpPacketType.KeepAwake))
                return false;

            uint epoch = ReadU32(buf, 1);
            uint seq = ReadU32(buf, 5);
            Buffer.BlockCopy(buf, IvOffset, _rxIvBuf, 0, IvSize);
            _rxCtr.TransformBlock(_rxIvBuf, 0, IvSize, _rxKeystreamBuf, 0);
            for (int i = 0; i < CipherSize; i++)
                _rxPlainBuf[i] = (byte)(buf[CipherOffset + i] ^ _rxKeystreamBuf[i]);

            packet = new KvmUdpPacket(
                (KvmUdpPacketType)rawType,
                epoch,
                seq,
                ReadI16(_rxPlainBuf, 0),
                ReadI16(_rxPlainBuf, 2),
                ReadI32(_rxPlainBuf, 4),
                ReadI32(_rxPlainBuf, 8),
                ReadU32(_rxPlainBuf, 12));
            return true;
        }
    }

    private void ReceiveLoop(Action<KvmUdpPacket, IPEndPoint> onPacket)
    {
        var recvBuf = new byte[128];
        EndPoint remoteEp = new IPEndPoint(IPAddress.Any, 0);
        while (!_disposed)
        {
            try
            {
                int n = _socket.ReceiveFrom(recvBuf, 0, recvBuf.Length, SocketFlags.None, ref remoteEp);
                if (n != PacketSize) continue;
                if (TryDecodePacket(recvBuf, n, out var pkt) && remoteEp is IPEndPoint ipEp)
                    onPacket(pkt, ipEp);
            }
            catch (SocketException)
            {
                if (_disposed) break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (_disposed) break;
            }
        }
    }

    private static bool ConstantTimeEquals(byte[] a, int aOffset, byte[] b, int bOffset, int length)
    {
        int diff = 0;
        for (int i = 0; i < length; i++)
            diff |= a[aOffset + i] ^ b[bOffset + i];
        return diff == 0;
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

    private static void WriteI32(byte[] b, int o, int v) => WriteU32(b, o, unchecked((uint)v));
    private static int ReadI32(byte[] b, int o) => unchecked((int)ReadU32(b, o));

    private static void WriteI16(byte[] b, int o, short v)
    {
        ushort u = unchecked((ushort)v);
        b[o] = (byte)(u & 0xFF);
        b[o + 1] = (byte)((u >> 8) & 0xFF);
    }

    private static short ReadI16(byte[] b, int o) =>
        unchecked((short)(b[o] | (b[o + 1] << 8)));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CleanupQos();
        try { _socket.Close(); } catch { }
        try { _rxThread?.Join(300); } catch { }
        lock (_txLock)
        {
            try { _txCtr.Dispose(); } catch { }
            try { _txAes.Dispose(); } catch { }
            try { _txHmac.Dispose(); } catch { }
        }
        lock (_rxLock)
        {
            try { _rxCtr.Dispose(); } catch { }
            try { _rxAes.Dispose(); } catch { }
            try { _rxHmac.Dispose(); } catch { }
        }
    }
}
