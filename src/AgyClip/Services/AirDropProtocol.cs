using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AgyClip.Models;

namespace AgyClip.Services;

public static class AirDropConstants
{
    public const int DiscoveryPort = 46888;
    public const int DefaultTransferPort = 46889;
    public const int MaxTransferPort = 46920;
    public const string MulticastGroup = "239.255.46.88";
    public const int HeaderSize = 9;
    public const int StripeHeaderSize = 28;
    public const int SmallHeaderSize = 24;
    public const int ChunkSize = 4 * 1024 * 1024;
    public const int ProgressSliceSize = 128 * 1024;
    public const long StripeThreshold = 4L * 1024 * 1024;
    public const int WebDropDefaultPort = 46921;
    public const int WebDropMaxPort = 46940;
    public const int MaxFramePayload = 16 * 1024 * 1024;
    public const int MaxDatagramSize = 1024;
    public const int MaxAvatarPayloadBytes = 32 * 1024;
    public const string PartFileExtension = ".502clippart";
    public static readonly byte[] FrameMagic = { 0x35, 0x30, 0x32, 0x57 };     // "502W"
    public static readonly byte[] DiscoveryMagic = { 0x35, 0x30, 0x32, 0x44 }; // "502D"
    public static readonly UTF8Encoding Utf8NoBom = new(false);

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };
}

public sealed class XxHash64State
{
    private const ulong P1 = 11400714785074694791UL;
    private const ulong P2 = 14029467366897019727UL;
    private const ulong P3 = 1609587929392839161UL;
    private const ulong P4 = 9650029242287828579UL;
    private const ulong P5 = 2870177450012600261UL;

    private readonly ulong _seed;
    private readonly byte[] _buffer = new byte[32];
    private int _bufferLength;
    private ulong _totalLength;
    private ulong _v1;
    private ulong _v2;
    private ulong _v3;
    private ulong _v4;

    public XxHash64State(ulong seed = 0)
    {
        _seed = seed;
        Reset();
    }

    public void Reset()
    {
        _v1 = _seed + P1 + P2;
        _v2 = _seed + P2;
        _v3 = _seed;
        _v4 = _seed - P1;
        _bufferLength = 0;
        _totalLength = 0;
    }

    private static ulong RotateLeft(ulong value, int bits) => (value << bits) | (value >> (64 - bits));

    private static ulong Round(ulong acc, ulong input)
    {
        acc += input * P2;
        acc = RotateLeft(acc, 31);
        return acc * P1;
    }

    private static ulong MergeRound(ulong acc, ulong val)
    {
        val = Round(0, val);
        acc ^= val;
        return acc * P1 + P4;
    }

    private static ulong ReadU64(byte[] data, int offset) =>
        (ulong)data[offset]
        | ((ulong)data[offset + 1] << 8)
        | ((ulong)data[offset + 2] << 16)
        | ((ulong)data[offset + 3] << 24)
        | ((ulong)data[offset + 4] << 32)
        | ((ulong)data[offset + 5] << 40)
        | ((ulong)data[offset + 6] << 48)
        | ((ulong)data[offset + 7] << 56);

    private static uint ReadU32(byte[] data, int offset) =>
        (uint)data[offset]
        | ((uint)data[offset + 1] << 8)
        | ((uint)data[offset + 2] << 16)
        | ((uint)data[offset + 3] << 24);

    private void ProcessStripe(byte[] data, int offset)
    {
        _v1 = Round(_v1, ReadU64(data, offset));
        _v2 = Round(_v2, ReadU64(data, offset + 8));
        _v3 = Round(_v3, ReadU64(data, offset + 16));
        _v4 = Round(_v4, ReadU64(data, offset + 24));
    }

    public void Update(byte[] data, int offset, int length)
    {
        if (data is null || length <= 0) return;
        _totalLength += (ulong)length;
        int index = offset;
        int remaining = length;

        if (_bufferLength + remaining < 32)
        {
            Buffer.BlockCopy(data, index, _buffer, _bufferLength, remaining);
            _bufferLength += remaining;
            return;
        }

        if (_bufferLength > 0)
        {
            int fill = 32 - _bufferLength;
            Buffer.BlockCopy(data, index, _buffer, _bufferLength, fill);
            ProcessStripe(_buffer, 0);
            index += fill;
            remaining -= fill;
            _bufferLength = 0;
        }

        while (remaining >= 32)
        {
            ProcessStripe(data, index);
            index += 32;
            remaining -= 32;
        }

        if (remaining > 0)
        {
            Buffer.BlockCopy(data, index, _buffer, 0, remaining);
            _bufferLength = remaining;
        }
    }

    public ulong FinalizeHash()
    {
        ulong h;
        if (_totalLength >= 32)
        {
            h = RotateLeft(_v1, 1) + RotateLeft(_v2, 7) + RotateLeft(_v3, 12) + RotateLeft(_v4, 18);
            h = MergeRound(h, _v1);
            h = MergeRound(h, _v2);
            h = MergeRound(h, _v3);
            h = MergeRound(h, _v4);
        }
        else
        {
            h = _seed + P5;
        }

        h += _totalLength;
        int index = 0;
        int remaining = _bufferLength;

        while (remaining >= 8)
        {
            ulong k1 = Round(0, ReadU64(_buffer, index));
            h ^= k1;
            h = RotateLeft(h, 27) * P1 + P4;
            index += 8;
            remaining -= 8;
        }

        if (remaining >= 4)
        {
            h ^= (ulong)ReadU32(_buffer, index) * P1;
            h = RotateLeft(h, 23) * P2 + P3;
            index += 4;
            remaining -= 4;
        }

        while (remaining > 0)
        {
            h ^= (ulong)_buffer[index] * P5;
            h = RotateLeft(h, 11) * P1;
            index++;
            remaining--;
        }

        h ^= h >> 33;
        h *= P2;
        h ^= h >> 29;
        h *= P3;
        h ^= h >> 32;
        return h;
    }
}

public static class XxHash64
{
    public static ulong Compute(byte[]? data, int offset, int length)
    {
        var state = new XxHash64State();
        if (data is not null && length > 0)
            state.Update(data, offset, length);
        return state.FinalizeHash();
    }

    public static ulong Compute(byte[]? data) =>
        data is null ? new XxHash64State().FinalizeHash() : Compute(data, 0, data.Length);
}

public sealed class FixedBufferPool
{
    private readonly ConcurrentBag<byte[]> _bag = new();
    private readonly int _maxBlocks;
    private int _count;

    public FixedBufferPool(int maxBlocks = 16)
    {
        _maxBlocks = maxBlocks;
    }

    public static int BlockSize => AirDropConstants.ChunkSize;

    public byte[] Rent()
    {
        if (_bag.TryTake(out var buffer))
        {
            Interlocked.Decrement(ref _count);
            return buffer;
        }
        return new byte[BlockSize];
    }

    public void Return(byte[]? buffer)
    {
        if (buffer is null || buffer.Length != BlockSize) return;
        if (Interlocked.Increment(ref _count) <= _maxBlocks)
            _bag.Add(buffer);
        else
            Interlocked.Decrement(ref _count);
    }
}

public static class AirDropFraming
{
    private const int IpUnicastIfOption = 31;

    public static bool TryPinSocketToInterface(Socket? socket, int interfaceIndex)
    {
        if (socket is null || interfaceIndex <= 0) return false;
        try
        {
            byte[] value = BitConverter.GetBytes(IPAddress.HostToNetworkOrder(interfaceIndex));
            socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)IpUnicastIfOption, value);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryBindPhysicalLanInterface(
        Socket? socket,
        IPAddress? targetAddr,
        IReadOnlyList<AirDropEndpointInfo>? localEndpoints,
        bool bindLocalEndpoint = true)
    {
        if (socket is null || targetAddr is null || IPAddress.IsLoopback(targetAddr))
            return false;

        var ep = AirDropDiscoveryService.ResolvePhysicalOutboundEndpoint(targetAddr, localEndpoints);
        if (ep is null)
            return false;

        bool pinned = TryPinSocketToInterface(socket, ep.InterfaceIndex);
        bool bound = false;
        if (bindLocalEndpoint && IPAddress.TryParse(ep.Ip, out var localIp))
        {
            try
            {
                socket.Bind(new IPEndPoint(localIp, 0));
                bound = true;
            }
            catch { }
        }
        return pinned || bound;
    }

    public static void GracefulShutdown(Socket? socket)
    {
        if (socket is null) return;
        try { socket.Shutdown(SocketShutdown.Both); } catch { }
    }

    public static void ConfigureHighThroughputSocket(Socket? socket)
    {
        if (socket is null) return;
        try { socket.NoDelay = true; } catch { }
        try { socket.SendBufferSize = 512 * 1024; } catch { }
        try { socket.ReceiveBufferSize = 512 * 1024; } catch { }
        try { socket.SendTimeout = 30000; } catch { }
        try { socket.ReceiveTimeout = 30000; } catch { }
    }

    public static Task ReadExactAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadExactAsync(stream, buffer, offset, count, null, ct);

    public static async Task ReadExactAsync(
        Stream stream,
        byte[] buffer,
        int offset,
        int count,
        Action<int>? onBytesRead,
        CancellationToken ct)
    {
        int read = 0;
        while (read < count)
        {
            ct.ThrowIfCancellationRequested();
            int want = Math.Min(count - read, AirDropConstants.ProgressSliceSize);
            int n;
            try
            {
                n = await stream.ReadAsync(buffer, offset + read, want, ct).ConfigureAwait(false);
            }
            catch (IOException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            catch (ObjectDisposedException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }

            if (n <= 0)
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                throw new EndOfStreamException("Connection closed.");
            }
            read += n;
            onBytesRead?.Invoke(n);
        }
    }

    public static async Task WriteChunkedAsync(
        Stream stream,
        byte[] buffer,
        int offset,
        int count,
        Action<int>? onBytesWritten,
        CancellationToken ct)
    {
        int written = 0;
        while (written < count)
        {
            ct.ThrowIfCancellationRequested();
            int chunk = Math.Min(count - written, AirDropConstants.ProgressSliceSize);
            await stream.WriteAsync(buffer, offset + written, chunk, ct).ConfigureAwait(false);
            written += chunk;
            onBytesWritten?.Invoke(chunk);
        }
    }

    public static async Task<bool> ReadFrameHeaderAsync(Stream stream, byte[] header, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int read = 0;
        while (read < AirDropConstants.HeaderSize)
        {
            ct.ThrowIfCancellationRequested();
            int n;
            try
            {
                n = await stream.ReadAsync(header, read, AirDropConstants.HeaderSize - read, ct).ConfigureAwait(false);
            }
            catch (IOException)
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                if (read == 0) return false;
                throw;
            }
            catch (ObjectDisposedException)
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                if (read == 0) return false;
                throw;
            }

            if (n <= 0)
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                if (read == 0) return false;
                throw new EndOfStreamException("Connection closed.");
            }
            read += n;
        }

        if (header[0] != AirDropConstants.FrameMagic[0] ||
            header[1] != AirDropConstants.FrameMagic[1] ||
            header[2] != AirDropConstants.FrameMagic[2] ||
            header[3] != AirDropConstants.FrameMagic[3])
        {
            throw new InvalidDataException("Invalid 502Clip AirDrop frame magic.");
        }
        return true;
    }

    public static CancellationTokenRegistration BindSocketCancellation(Socket? socket, CancellationToken ct)
    {
        if (socket is null || !ct.CanBeCanceled) return default;
        return ct.Register(() => { try { socket.Close(); } catch { } });
    }

    public static AirDropCommand GetCommand(byte[] header) => (AirDropCommand)header[4];

    public static int GetPayloadLength(byte[] header)
    {
        int len = header[5] | (header[6] << 8) | (header[7] << 16) | (header[8] << 24);
        if (len < 0 || len > AirDropConstants.MaxFramePayload)
            throw new InvalidDataException("Invalid frame payload length: " + len);
        return len;
    }

    public static void WriteHeader(byte[] buffer, int offset, AirDropCommand command, int payloadLength)
    {
        buffer[offset] = AirDropConstants.FrameMagic[0];
        buffer[offset + 1] = AirDropConstants.FrameMagic[1];
        buffer[offset + 2] = AirDropConstants.FrameMagic[2];
        buffer[offset + 3] = AirDropConstants.FrameMagic[3];
        buffer[offset + 4] = (byte)command;
        buffer[offset + 5] = (byte)(payloadLength & 0xFF);
        buffer[offset + 6] = (byte)((payloadLength >> 8) & 0xFF);
        buffer[offset + 7] = (byte)((payloadLength >> 16) & 0xFF);
        buffer[offset + 8] = (byte)((payloadLength >> 24) & 0xFF);
    }

    public static byte[] BuildHeader(AirDropCommand command, int payloadLength)
    {
        var header = new byte[AirDropConstants.HeaderSize];
        WriteHeader(header, 0, command, payloadLength);
        return header;
    }

    public static async Task WriteFrameAsync(Stream stream, AirDropCommand command, byte[]? payload, int offset, int length, CancellationToken ct)
    {
        var header = BuildHeader(command, length);
        await stream.WriteAsync(header, 0, AirDropConstants.HeaderSize, ct).ConfigureAwait(false);
        if (payload is not null && length > 0)
            await stream.WriteAsync(payload, offset, length, ct).ConfigureAwait(false);
    }

    public static Task WriteFrameAsync(Stream stream, AirDropCommand command, byte[]? payload, CancellationToken ct) =>
        WriteFrameAsync(stream, command, payload, 0, payload?.Length ?? 0, ct);

    public static Task WriteJsonFrameAsync<T>(Stream stream, AirDropCommand command, T value, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, AirDropConstants.JsonOptions);
        return WriteFrameAsync(stream, command, bytes, 0, bytes.Length, ct);
    }

    public static async Task<byte[]> ReadPayloadAsync(Stream stream, int length, CancellationToken ct)
    {
        if (length <= 0) return Array.Empty<byte>();
        var payload = new byte[length];
        await ReadExactAsync(stream, payload, 0, length, ct).ConfigureAwait(false);
        return payload;
    }

    public static T? ParseJson<T>(byte[]? payload)
    {
        if (payload is null || payload.Length == 0) return default;
        return JsonSerializer.Deserialize<T>(payload, AirDropConstants.JsonOptions);
    }

    public static async Task<T?> ReadJsonPayloadAsync<T>(Stream stream, int length, CancellationToken ct)
    {
        byte[] payload = await ReadPayloadAsync(stream, length, ct).ConfigureAwait(false);
        return ParseJson<T>(payload);
    }

    public static void WriteInt32(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value & 0xFF);
        buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
        buffer[offset + 2] = (byte)((value >> 16) & 0xFF);
        buffer[offset + 3] = (byte)((value >> 24) & 0xFF);
    }

    public static void WriteInt64(byte[] buffer, int offset, long value) =>
        WriteUInt64(buffer, offset, unchecked((ulong)value));

    public static void WriteUInt64(byte[] buffer, int offset, ulong value)
    {
        buffer[offset] = (byte)(value & 0xFF);
        buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
        buffer[offset + 2] = (byte)((value >> 16) & 0xFF);
        buffer[offset + 3] = (byte)((value >> 24) & 0xFF);
        buffer[offset + 4] = (byte)((value >> 32) & 0xFF);
        buffer[offset + 5] = (byte)((value >> 40) & 0xFF);
        buffer[offset + 6] = (byte)((value >> 48) & 0xFF);
        buffer[offset + 7] = (byte)((value >> 56) & 0xFF);
    }

    public static int ReadInt32(byte[] buffer, int offset) =>
        buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16) | (buffer[offset + 3] << 24);

    public static long ReadInt64(byte[] buffer, int offset) =>
        unchecked((long)ReadUInt64(buffer, offset));

    public static ulong ReadUInt64(byte[] buffer, int offset) =>
        (ulong)buffer[offset]
        | ((ulong)buffer[offset + 1] << 8)
        | ((ulong)buffer[offset + 2] << 16)
        | ((ulong)buffer[offset + 3] << 24)
        | ((ulong)buffer[offset + 4] << 32)
        | ((ulong)buffer[offset + 5] << 40)
        | ((ulong)buffer[offset + 6] << 48)
        | ((ulong)buffer[offset + 7] << 56);
}

public static class SafePathSanitizer
{
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static bool IsReservedDeviceName(string segment)
    {
        if (string.IsNullOrEmpty(segment)) return false;
        int dot = segment.IndexOf('.');
        string stem = dot >= 0 ? segment.Substring(0, dot) : segment;
        return ReservedDeviceNames.Contains(stem.TrimEnd());
    }

    public static string ResolveSafePath(string saveRoot, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(saveRoot))
            throw new ArgumentException("Invalid save directory.");

        string root = Path.GetFullPath(saveRoot);
        if (!root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
            root += Path.DirectorySeparatorChar;

        string cleaned = SanitizeRelative(relativePath);
        string combined = Path.GetFullPath(Path.Combine(root, cleaned));
        if (!combined.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Path traversal blocked.");
        if (string.Equals(combined, root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid target path.");
        return combined;
    }

    public static string SanitizeRelative(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return "unnamed";
        string normalized = relativePath!.Replace('\\', '/').Replace(':', '_').TrimStart('/');
        string[] parts = normalized.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        var cleaned = new List<string>(parts.Length);

        foreach (var raw in parts)
        {
            string segment = raw.Trim();
            if (segment.Length == 0 || segment == "." || segment == "..") continue;
            char[] chars = segment.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (Array.IndexOf(InvalidChars, chars[i]) >= 0) chars[i] = '_';
            }
            string seg = new string(chars).Trim().TrimEnd('.');
            if (string.IsNullOrEmpty(seg) || seg == "." || seg == "..") seg = "_";
            if (IsReservedDeviceName(seg)) seg = "_" + seg;
            cleaned.Add(seg);
        }

        return cleaned.Count == 0
            ? "unnamed"
            : string.Join(Path.DirectorySeparatorChar.ToString(), cleaned);
    }

    public static string EnsureUniquePath(string fullPath)
    {
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath)) return fullPath;
        string dir = Path.GetDirectoryName(fullPath) ?? AppContext.BaseDirectory;
        string name = Path.GetFileNameWithoutExtension(fullPath);
        string ext = Path.GetExtension(fullPath);
        for (int i = 1; i < 10000; i++)
        {
            string candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{name}_{Guid.NewGuid():N}{ext}");
    }
}

public sealed class AirDropSpeedEstimator
{
    private readonly object _lock = new();
    private readonly double _windowSeconds;
    private readonly double _emaAlpha;
    private readonly double _peakWarmupSeconds;
    private readonly Queue<(double ElapsedSec, long Bytes)> _samples = new();
    private double _ema;
    private bool _hasEma;
    private double _peak;

    public AirDropSpeedEstimator(
        double windowSeconds = 2.0,
        double emaAlpha = 0.30,
        double peakWarmupSeconds = 0.8)
    {
        _windowSeconds = Math.Max(0.25, windowSeconds);
        _emaAlpha = Math.Max(0.05, Math.Min(1.0, emaAlpha));
        _peakWarmupSeconds = Math.Max(0.0, peakWarmupSeconds);
    }

    public double PeakBytesPerSec
    {
        get { lock (_lock) return _peak; }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _samples.Clear();
            _ema = 0;
            _hasEma = false;
            _peak = 0;
        }
    }

    public double Update(double elapsedSec, long totalBytes)
    {
        elapsedSec = Math.Max(0.0, elapsedSec);
        totalBytes = Math.Max(0L, totalBytes);

        lock (_lock)
        {
            if (_samples.Count == 0 || elapsedSec >= _samples.Last().ElapsedSec)
                _samples.Enqueue((elapsedSec, totalBytes));

            while (_samples.Count > 2 && elapsedSec - _samples.Peek().ElapsedSec > _windowSeconds)
                _samples.Dequeue();

            var oldest = _samples.Peek();
            double windowDt = elapsedSec - oldest.ElapsedSec;
            double windowRate;
            if (_samples.Count >= 2 && windowDt > 0.05)
                windowRate = Math.Max(0.0, (totalBytes - oldest.Bytes) / windowDt);
            else if (elapsedSec > 0.001)
                windowRate = totalBytes / elapsedSec;
            else
                windowRate = 0.0;

            if (!_hasEma)
            {
                _ema = windowRate;
                _hasEma = true;
            }
            else
            {
                _ema = _emaAlpha * windowRate + (1.0 - _emaAlpha) * _ema;
            }

            if (elapsedSec >= _peakWarmupSeconds && _ema > _peak)
                _peak = _ema;

            return _ema;
        }
    }
}
