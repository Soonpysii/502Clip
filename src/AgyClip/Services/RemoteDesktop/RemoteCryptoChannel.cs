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
/// Thread-safe authenticated encrypted framing over an AirDrop TCP stream.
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
    private readonly byte[] _txMacKey;
    private readonly byte[] _rxEncKey;
    private readonly byte[] _rxMacKey;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly RandomNumberGenerator _rng = RandomNumberGenerator.Create();
    private readonly byte[] _rxHeaderBuf = new byte[AirDropConstants.HeaderSize];
    private ulong _txSeq;
    private ulong _rxExpectedSeq;
    private bool _disposed;

    public RemoteCryptoChannel(Stream stream, RemoteSessionKeys keys, bool isHost)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        if (isHost)
        {
            _txEncKey = keys.HostToViewerEncKey;
            _txMacKey = keys.HostToViewerMacKey;
            _rxEncKey = keys.ViewerToHostEncKey;
            _rxMacKey = keys.ViewerToHostMacKey;
        }
        else
        {
            _txEncKey = keys.ViewerToHostEncKey;
            _txMacKey = keys.ViewerToHostMacKey;
            _rxEncKey = keys.HostToViewerEncKey;
            _rxMacKey = keys.HostToViewerMacKey;
        }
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
            byte[] envelope = EncryptEnvelope(seq, frameType, payload, offset, count);
            await AirDropFraming.WriteFrameAsync(_stream, AirDropCommand.RemoteEncryptedFrame, envelope, 0, envelope.Length, ct)
                .ConfigureAwait(false);
            return AirDropConstants.HeaderSize + envelope.Length;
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

        byte[] envelope = await AirDropFraming.ReadPayloadAsync(_stream, len, ct).ConfigureAwait(false);
        return DecryptEnvelope(envelope);
    }

    public byte[] EncryptEnvelope(ulong seq, RemoteFrameType frameType, byte[]? payload, int offset, int count)
    {
        var iv = new byte[IvSize];
        _rng.GetBytes(iv);

        byte[] ciphertext;
        using (var aes = Aes.Create())
        {
            aes.KeySize = 256;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = _txEncKey;
            aes.IV = iv;

            using var ms = new MemoryStream(count + 32);
            using (var cs = new CryptoStream(ms, aes.CreateEncryptor(), CryptoStreamMode.Write))
            {
                cs.WriteByte((byte)frameType);
                if (payload is not null && count > 0)
                    cs.Write(payload, offset, count);
                cs.FlushFinalBlock();
            }
            ciphertext = ms.ToArray();
        }

        int macOffset = SeqSize + IvSize + ciphertext.Length;
        var envelope = new byte[macOffset + MacSize];
        AirDropFraming.WriteUInt64(envelope, 0, seq);
        Buffer.BlockCopy(iv, 0, envelope, SeqSize, IvSize);
        Buffer.BlockCopy(ciphertext, 0, envelope, SeqSize + IvSize, ciphertext.Length);

        using (var hmac = new HMACSHA256(_txMacKey))
        {
            byte[] tag = hmac.ComputeHash(envelope, 0, macOffset);
            Buffer.BlockCopy(tag, 0, envelope, macOffset, MacSize);
        }
        return envelope;
    }

    public RemoteDecryptedFrame DecryptEnvelope(byte[] envelope)
    {
        if (envelope.Length < MinEnvelopeSize)
            throw new CryptographicException("Truncated remote crypto envelope.");

        int macOffset = envelope.Length - MacSize;
        byte[] computedTag;
        using (var hmac = new HMACSHA256(_rxMacKey))
            computedTag = hmac.ComputeHash(envelope, 0, macOffset);

        if (!ConstantTimeEquals(computedTag, 0, envelope, macOffset, MacSize))
            throw new CryptographicException("Remote crypto MAC verification failed.");

        ulong seq = AirDropFraming.ReadUInt64(envelope, 0);
        if (seq != _rxExpectedSeq)
            throw new CryptographicException($"Remote frame sequence mismatch: expected {_rxExpectedSeq}, got {seq}.");
        _rxExpectedSeq++;

        var iv = new byte[IvSize];
        Buffer.BlockCopy(envelope, SeqSize, iv, 0, IvSize);
        int cipherLen = macOffset - SeqSize - IvSize;
        if (cipherLen <= 0 || (cipherLen % 16) != 0)
            throw new CryptographicException("Invalid AES-CBC ciphertext block length.");

        byte[] plaintext;
        using (var aes = Aes.Create())
        {
            aes.KeySize = 256;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = _rxEncKey;
            aes.IV = iv;

            using var ms = new MemoryStream(cipherLen);
            using (var cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Write))
            {
                cs.Write(envelope, SeqSize + IvSize, cipherLen);
                cs.FlushFinalBlock();
            }
            plaintext = ms.ToArray();
        }

        if (plaintext.Length < 1)
            throw new CryptographicException("Empty decrypted remote frame.");

        var type = (RemoteFrameType)plaintext[0];
        int payloadLen = plaintext.Length - 1;
        if (payloadLen == 0)
            return new RemoteDecryptedFrame(type, Array.Empty<byte>(), 0);

        var payload = new byte[payloadLen];
        Buffer.BlockCopy(plaintext, 1, payload, 0, payloadLen);
        return new RemoteDecryptedFrame(type, payload, payloadLen);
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
        _disposed = true;
        _rng.Dispose();
        _sendLock.Dispose();
    }
}
