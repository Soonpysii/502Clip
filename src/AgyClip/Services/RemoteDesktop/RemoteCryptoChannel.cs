using System.IO;
using System.Security.Cryptography;
using System.Text;
using AgyClip.Models;

namespace AgyClip.Services.RemoteDesktop;

/// <summary>
/// Ephemeral ECDH P-256 key-exchange helper for zero-password, end-to-end encrypted LAN remote sessions.
/// </summary>
public sealed class RemoteEcdhKeyPair : IDisposable
{
    private readonly ECDiffieHellmanCng _ecdh;
    private bool _disposed;

    public byte[] PublicKeyBlob { get; }
    public string PublicKeyBase64 { get; }

    public RemoteEcdhKeyPair()
    {
        _ecdh = new ECDiffieHellmanCng(256)
        {
            KeyDerivationFunction = ECDiffieHellmanKeyDerivationFunction.Hash,
            HashAlgorithm = CngAlgorithm.Sha256
        };
        PublicKeyBlob = _ecdh.PublicKey.ToByteArray();
        PublicKeyBase64 = Convert.ToBase64String(PublicKeyBlob);
    }

    public byte[] DeriveSharedSecret(string peerPublicKeyBase64)
    {
        if (string.IsNullOrWhiteSpace(peerPublicKeyBase64))
            throw new CryptographicException("Missing peer ECDH public key.");

        byte[] peerBytes = Convert.FromBase64String(peerPublicKeyBase64);
        using var peerKey = CngKey.Import(peerBytes, CngKeyBlobFormat.EccPublicBlob);
        return _ecdh.DeriveKeyMaterial(peerKey);
    }

    public static byte[] CreateRandomNonce(int size = 16)
    {
        var bytes = new byte[size];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(bytes);
        return bytes;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ecdh.Dispose();
    }
}

/// <summary>
/// Session-derived directional AES-256-CBC + HMAC-SHA256 (Encrypt-then-MAC) key schedule via HKDF-SHA256.
/// </summary>
public sealed class RemoteSessionKeys
{
    public byte[] HostToViewerEncKey { get; }
    public byte[] HostToViewerMacKey { get; }
    public byte[] ViewerToHostEncKey { get; }
    public byte[] ViewerToHostMacKey { get; }

    private RemoteSessionKeys(byte[] h2vEnc, byte[] h2vMac, byte[] v2hEnc, byte[] v2hMac)
    {
        HostToViewerEncKey = h2vEnc;
        HostToViewerMacKey = h2vMac;
        ViewerToHostEncKey = v2hEnc;
        ViewerToHostMacKey = v2hMac;
    }

    public static RemoteSessionKeys Derive(byte[] sharedSecret, byte[] clientNonce, byte[] serverNonce, string channelPurpose)
    {
        var salt = new byte[clientNonce.Length + serverNonce.Length];
        Buffer.BlockCopy(clientNonce, 0, salt, 0, clientNonce.Length);
        Buffer.BlockCopy(serverNonce, 0, salt, clientNonce.Length, serverNonce.Length);

        byte[] info = Encoding.UTF8.GetBytes("502Clip-Remote-v1|" + channelPurpose);
        byte[] okm = HkdfSha256(sharedSecret, salt, info, 128);

        var h2vEnc = new byte[32];
        var h2vMac = new byte[32];
        var v2hEnc = new byte[32];
        var v2hMac = new byte[32];
        Buffer.BlockCopy(okm, 0, h2vEnc, 0, 32);
        Buffer.BlockCopy(okm, 32, h2vMac, 0, 32);
        Buffer.BlockCopy(okm, 64, v2hEnc, 0, 32);
        Buffer.BlockCopy(okm, 96, v2hMac, 0, 32);
        return new RemoteSessionKeys(h2vEnc, h2vMac, v2hEnc, v2hMac);
    }

    private static byte[] HkdfSha256(byte[] ikm, byte[] salt, byte[] info, int length)
    {
        byte[] prk;
        using (var extract = new HMACSHA256(salt.Length > 0 ? salt : new byte[32]))
            prk = extract.ComputeHash(ikm);

        var output = new byte[length];
        byte[] prev = Array.Empty<byte>();
        int offset = 0;
        byte counter = 1;

        using var expand = new HMACSHA256(prk);
        while (offset < length)
        {
            var input = new byte[prev.Length + info.Length + 1];
            if (prev.Length > 0) Buffer.BlockCopy(prev, 0, input, 0, prev.Length);
            Buffer.BlockCopy(info, 0, input, prev.Length, info.Length);
            input[input.Length - 1] = counter++;

            prev = expand.ComputeHash(input);
            int take = Math.Min(prev.Length, length - offset);
            Buffer.BlockCopy(prev, 0, output, offset, take);
            offset += take;
        }
        return output;
    }
}

public readonly struct RemoteDecryptedFrame
{
    public RemoteFrameType Type { get; }
    public byte[] Payload { get; }
    public int Length { get; }

    public RemoteDecryptedFrame(RemoteFrameType type, byte[] payload, int length)
    {
        Type = type;
        Payload = payload;
        Length = length;
    }
}

/// <summary>
/// High-throughput, low-allocation authenticated encrypted framing over an AirDrop TCP stream.
/// Reuses persistent AES-256-CBC and HMAC-SHA256 instances + scratch buffers to avoid per-frame GC stalls
/// at 60-120 Mbps LAN video bitrates.
/// Wire format inside AirDropCommand.RemoteEncryptedFrame:
///   [Seq:8B LE][IV:16B][AES-256-CBC(InnerType:1B || PlainPayload)][HMAC-SHA256(Seq||IV||Ciphertext):32B]
/// </summary>
public sealed class RemoteCryptoChannel : IDisposable
{
    private const int SeqSize = 8;
    private const int IvSize = 16;
    private const int MacSize = 32;
    private const int MinEnvelopeSize = SeqSize + IvSize + 16 + MacSize;

    private readonly Stream _stream;
    private readonly byte[] _txEncKey;
    private readonly byte[] _rxEncKey;
    private readonly Aes _txAes;
    private readonly Aes _rxAes;
    private readonly HMACSHA256 _txHmac;
    private readonly HMACSHA256 _rxHmac;
    private readonly object _txCryptoLock = new();
    private readonly object _rxCryptoLock = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly RandomNumberGenerator _rng = RandomNumberGenerator.Create();
    private readonly byte[] _rxHeaderBuf = new byte[AirDropConstants.HeaderSize];
    private readonly byte[] _txIvBuf = new byte[IvSize];
    private readonly byte[] _rxIvBuf = new byte[IvSize];
    private byte[] _txPlainBuf = new byte[4096];
    private byte[] _rxPlainBuf = new byte[4096];
    private byte[] _txWireBuf = new byte[4096];
    private byte[] _rxEnvelopeBuf = new byte[4096];
    private ulong _txSeq;
    private ulong _rxExpectedSeq;
    private bool _disposed;

    public RemoteCryptoChannel(Stream stream, RemoteSessionKeys keys, bool isHost)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        byte[] txMacKey;
        byte[] rxMacKey;
        if (isHost)
        {
            _txEncKey = keys.HostToViewerEncKey;
            txMacKey = keys.HostToViewerMacKey;
            _rxEncKey = keys.ViewerToHostEncKey;
            rxMacKey = keys.ViewerToHostMacKey;
        }
        else
        {
            _txEncKey = keys.ViewerToHostEncKey;
            txMacKey = keys.ViewerToHostMacKey;
            _rxEncKey = keys.HostToViewerEncKey;
            rxMacKey = keys.HostToViewerMacKey;
        }

        _txAes = CreateAes(_txEncKey);
        _rxAes = CreateAes(_rxEncKey);
        _txHmac = new HMACSHA256(txMacKey);
        _rxHmac = new HMACSHA256(rxMacKey);
    }

    private static Aes CreateAes(byte[] key)
    {
        var aes = Aes.Create();
        aes.KeySize = 256;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = key;
        return aes;
    }

    public Task SendAsync(RemoteFrameType frameType, byte[]? payload, CancellationToken ct) =>
        SendAsync(frameType, payload, 0, payload?.Length ?? 0, ct);

    public async Task<int> SendAsync(RemoteFrameType frameType, byte[]? payload, int offset, int count, CancellationToken ct)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(RemoteCryptoChannel));
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RemoteCryptoChannel));
            ulong seq = _txSeq++;
            int totalLen = EncryptIntoWireBuffer(seq, frameType, payload, offset, count);
            // Coalesced single-syscall write: [9B AirDrop Header][Seq][IV][Ciphertext][HMAC]
            await _stream.WriteAsync(_txWireBuf, 0, totalLen, ct).ConfigureAwait(false);
            return totalLen;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task<RemoteDecryptedFrame?> ReceiveAsync(CancellationToken ct)
    {
        if (_disposed) return null;

        bool hasFrame = await AirDropFraming.ReadFrameHeaderAsync(_stream, _rxHeaderBuf, ct).ConfigureAwait(false);
        if (!hasFrame) return null;

        var cmd = AirDropFraming.GetCommand(_rxHeaderBuf);
        int len = AirDropFraming.GetPayloadLength(_rxHeaderBuf);
        if (cmd != AirDropCommand.RemoteEncryptedFrame)
            throw new InvalidDataException($"Unexpected command on encrypted remote channel: {cmd}");
        if (len < MinEnvelopeSize)
            throw new CryptographicException("Encrypted remote frame too short.");

        if (_rxEnvelopeBuf.Length < len)
            _rxEnvelopeBuf = new byte[Math.Max(len, _rxEnvelopeBuf.Length * 2)];
        await AirDropFraming.ReadExactAsync(_stream, _rxEnvelopeBuf, 0, len, ct).ConfigureAwait(false);
        return DecryptEnvelope(_rxEnvelopeBuf, len);
    }

    private int EncryptIntoWireBuffer(ulong seq, RemoteFrameType frameType, byte[]? payload, int offset, int count)
    {
        lock (_txCryptoLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RemoteCryptoChannel));
            _rng.GetBytes(_txIvBuf);

            int plainLen = 1 + count;
            if (_txPlainBuf.Length < plainLen)
                _txPlainBuf = new byte[Math.Max(plainLen, _txPlainBuf.Length * 2)];

            _txPlainBuf[0] = (byte)frameType;
            if (payload is not null && count > 0)
                Buffer.BlockCopy(payload, offset, _txPlainBuf, 1, count);

            int cipherLen = ((plainLen / 16) + 1) * 16;
            int envLen = SeqSize + IvSize + cipherLen + MacSize;
            int totalLen = AirDropConstants.HeaderSize + envLen;
            if (_txWireBuf.Length < totalLen)
                _txWireBuf = new byte[Math.Max(totalLen, _txWireBuf.Length * 2)];

            AirDropFraming.WriteHeader(_txWireBuf, 0, AirDropCommand.RemoteEncryptedFrame, envLen);
            int envOffset = AirDropConstants.HeaderSize;
            AirDropFraming.WriteUInt64(_txWireBuf, envOffset, seq);
            Buffer.BlockCopy(_txIvBuf, 0, _txWireBuf, envOffset + SeqSize, IvSize);

            int ctOffset = envOffset + SeqSize + IvSize;
            using (var enc = _txAes.CreateEncryptor(_txEncKey, _txIvBuf))
            {
                int fullBlocks = (plainLen / 16) * 16;
                int written = 0;
                if (fullBlocks > 0)
                    written = enc.TransformBlock(_txPlainBuf, 0, fullBlocks, _txWireBuf, ctOffset);
                byte[] tail = enc.TransformFinalBlock(_txPlainBuf, fullBlocks, plainLen - fullBlocks);
                Buffer.BlockCopy(tail, 0, _txWireBuf, ctOffset + written, tail.Length);
            }

            int macLen = SeqSize + IvSize + cipherLen;
            byte[] tag = _txHmac.ComputeHash(_txWireBuf, envOffset, macLen);
            Buffer.BlockCopy(tag, 0, _txWireBuf, envOffset + macLen, MacSize);
            return totalLen;
        }
    }

    public byte[] EncryptEnvelope(ulong seq, RemoteFrameType frameType, byte[]? payload, int offset, int count)
    {
        lock (_txCryptoLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RemoteCryptoChannel));
            _rng.GetBytes(_txIvBuf);

            int plainLen = 1 + count;
            if (_txPlainBuf.Length < plainLen)
                _txPlainBuf = new byte[Math.Max(plainLen, _txPlainBuf.Length * 2)];

            _txPlainBuf[0] = (byte)frameType;
            if (payload is not null && count > 0)
                Buffer.BlockCopy(payload, offset, _txPlainBuf, 1, count);

            int cipherLen = ((plainLen / 16) + 1) * 16;
            int macOffset = SeqSize + IvSize + cipherLen;
            var envelope = new byte[macOffset + MacSize];

            AirDropFraming.WriteUInt64(envelope, 0, seq);
            Buffer.BlockCopy(_txIvBuf, 0, envelope, SeqSize, IvSize);

            using (var enc = _txAes.CreateEncryptor(_txEncKey, _txIvBuf))
            {
                int fullBlocks = (plainLen / 16) * 16;
                int written = 0;
                if (fullBlocks > 0)
                    written = enc.TransformBlock(_txPlainBuf, 0, fullBlocks, envelope, SeqSize + IvSize);
                byte[] tail = enc.TransformFinalBlock(_txPlainBuf, fullBlocks, plainLen - fullBlocks);
                Buffer.BlockCopy(tail, 0, envelope, SeqSize + IvSize + written, tail.Length);
            }

            byte[] tag = _txHmac.ComputeHash(envelope, 0, macOffset);
            Buffer.BlockCopy(tag, 0, envelope, macOffset, MacSize);
            return envelope;
        }
    }

    public RemoteDecryptedFrame DecryptEnvelope(byte[] envelope) =>
        DecryptEnvelope(envelope, envelope?.Length ?? 0);

    internal RemoteDecryptedFrame DecryptEnvelope(byte[] envelope, int envelopeLength)
    {
        if (envelope is null || envelopeLength < MinEnvelopeSize)
            throw new CryptographicException("Truncated remote crypto envelope.");

        lock (_rxCryptoLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RemoteCryptoChannel));
            int macOffset = envelopeLength - MacSize;
            byte[] computedTag = _rxHmac.ComputeHash(envelope, 0, macOffset);

            if (!ConstantTimeEquals(computedTag, 0, envelope, macOffset, MacSize))
                throw new CryptographicException("Remote crypto MAC verification failed.");

            ulong seq = AirDropFraming.ReadUInt64(envelope, 0);
            if (seq != _rxExpectedSeq)
                throw new CryptographicException($"Remote frame sequence mismatch: expected {_rxExpectedSeq}, got {seq}.");
            _rxExpectedSeq++;

            Buffer.BlockCopy(envelope, SeqSize, _rxIvBuf, 0, IvSize);
            int cipherLen = macOffset - SeqSize - IvSize;
            if (cipherLen <= 0 || (cipherLen % 16) != 0)
                throw new CryptographicException("Invalid AES-CBC ciphertext block length.");

            int bulk = cipherLen - 16;
            if (bulk > 0 && _rxPlainBuf.Length < bulk)
                _rxPlainBuf = new byte[Math.Max(bulk, _rxPlainBuf.Length * 2)];

            int written = 0;
            byte[] tail;
            using (var dec = _rxAes.CreateDecryptor(_rxEncKey, _rxIvBuf))
            {
                if (bulk > 0)
                    written = dec.TransformBlock(envelope, SeqSize + IvSize, bulk, _rxPlainBuf, 0);
                tail = dec.TransformFinalBlock(envelope, SeqSize + IvSize + bulk, 16);
            }

            int plainLen = written + tail.Length;
            if (plainLen < 1)
                throw new CryptographicException("Empty decrypted remote frame.");

            var type = (RemoteFrameType)(written > 0 ? _rxPlainBuf[0] : tail[0]);
            int payloadLen = plainLen - 1;
            if (payloadLen == 0)
                return new RemoteDecryptedFrame(type, Array.Empty<byte>(), 0);

            var payload = new byte[payloadLen];
            if (written > 0)
            {
                int fromBulk = written - 1;
                if (fromBulk > 0)
                    Buffer.BlockCopy(_rxPlainBuf, 1, payload, 0, fromBulk);
                if (tail.Length > 0)
                    Buffer.BlockCopy(tail, 0, payload, fromBulk, tail.Length);
            }
            else
            {
                Buffer.BlockCopy(tail, 1, payload, 0, payloadLen);
            }

            return new RemoteDecryptedFrame(type, payload, payloadLen);
        }
    }

    private static bool ConstantTimeEquals(byte[] a, int aOffset, byte[] b, int bOffset, int length)
    {
        int diff = 0;
        for (int i = 0; i < length; i++)
            diff |= a[aOffset + i] ^ b[bOffset + i];
        return diff == 0;
    }

    public void Dispose()
    {
        if (_disposed) return;

        bool gotSend = false;
        try { gotSend = _sendLock.Wait(500); } catch { }
        try
        {
            lock (_txCryptoLock)
            lock (_rxCryptoLock)
            {
                if (_disposed) return;
                _disposed = true;
                try { _txAes.Dispose(); } catch { }
                try { _rxAes.Dispose(); } catch { }
                try { _txHmac.Dispose(); } catch { }
                try { _rxHmac.Dispose(); } catch { }
                try { _rng.Dispose(); } catch { }
            }
        }
        finally
        {
            if (gotSend)
            {
                try { _sendLock.Release(); } catch { }
            }
        }
        try { _sendLock.Dispose(); } catch { }
    }
}
