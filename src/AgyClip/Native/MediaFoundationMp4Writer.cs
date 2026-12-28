using System.Runtime.InteropServices;

namespace AgyClip.Native;

/// <summary>
/// Zero-dependency native Windows Media Foundation H.264 (+ optional AAC) MP4 writer.
/// Uses built-in mfplat.dll / mfreadwrite.dll on Windows 10/11 with hardware acceleration when available
/// and automatic software H.264 fallback. Zero FFmpeg binaries, zero idle footprint.
/// </summary>
public sealed class MediaFoundationMp4Writer : IDisposable
{
    private const uint MF_VERSION = 0x00020070;
    private const uint MFSTARTUP_NOSOCKET = 0x1;

    private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    private static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    private static readonly Guid MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS = new("a634a91c-822b-41b9-a494-4de4643612b0");

    private static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static readonly Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    private static readonly Guid MF_MT_AUDIO_BLOCK_ALIGNMENT = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    private static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");

    private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFMediaType_Audio = new("73647561-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFAudioFormat_AAC = new("00001610-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFAudioFormat_PCM = new("00000001-0000-0010-8000-00AA00389B71");

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateSample(out IMFSample ppIMFSample);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer ppBuffer);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MFCreateSinkWriterFromURL(
        [MarshalAs(UnmanagedType.LPWStr)] string pwszOutputURL,
        IntPtr pByteStream,
        IMFAttributes? pAttributes,
        out IMFSinkWriter ppSinkWriter);

    private readonly object _writeLock = new();
    private IMFSinkWriter? _writer;
    private uint _videoStreamIndex;
    private uint _audioStreamIndex;
    private bool _hasAudioStream;
    private bool _mfStarted;
    private bool _finalized;
    private bool _disposed;

    public int Width { get; }
    public int Height { get; }
    public int Fps { get; }
    public bool HasAudio => _hasAudioStream;

    private readonly uint? _customBitrate;

    public MediaFoundationMp4Writer(string outputMp4Path, int width, int height, int fps, bool enableAudio, uint? customBitrate = null)
    {
        // H.264 requires even dimensions >= 16
        Width = Math.Max(16, width & ~1);
        Height = Math.Max(16, height & ~1);
        Fps = Math.Max(10, Math.Min(60, fps));
        _customBitrate = customBitrate;

        ThrowIfFailed(MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET), nameof(MFStartup));
        _mfStarted = true;

        try
        {
            IMFAttributes? writerAttrs = null;
            if (MFCreateAttributes(out var attrs, 1) >= 0)
            {
                attrs.SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1);
                writerAttrs = attrs;
            }

            try
            {
                ThrowIfFailed(
                    MFCreateSinkWriterFromURL(outputMp4Path, IntPtr.Zero, writerAttrs, out _writer),
                    nameof(MFCreateSinkWriterFromURL));
            }
            finally
            {
                ReleaseCom(writerAttrs);
            }

            ConfigureVideoStream();

            if (enableAudio)
            {
                try
                {
                    ConfigureAudioStream();
                    _hasAudioStream = true;
                }
                catch
                {
                    // Gracefully fall back to video-only if AAC encoder is unavailable on this OS edition
                    _hasAudioStream = false;
                }
            }

            ThrowIfFailed(_writer!.BeginWriting(), nameof(IMFSinkWriter.BeginWriting));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void ConfigureVideoStream()
    {
        IMFMediaType? outType = null;
        IMFMediaType? inType = null;
        try
        {
            ThrowIfFailed(MFCreateMediaType(out outType), nameof(MFCreateMediaType));
            ThrowIfFailed(outType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video), "VideoOut.MajorType");
            ThrowIfFailed(outType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264), "VideoOut.SubType");
            uint bitrate = _customBitrate ?? (uint)Math.Max(2_500_000L, Math.Min(10_000_000L, (long)Width * Height * 5));
            ThrowIfFailed(outType.SetUINT32(MF_MT_AVG_BITRATE, bitrate), "VideoOut.Bitrate");
            ThrowIfFailed(outType.SetUINT32(MF_MT_INTERLACE_MODE, 2), "VideoOut.Interlace");
            ThrowIfFailed(outType.SetUINT64(MF_MT_FRAME_SIZE, PackUInt64((uint)Width, (uint)Height)), "VideoOut.FrameSize");
            ThrowIfFailed(outType.SetUINT64(MF_MT_FRAME_RATE, PackUInt64((uint)Fps, 1)), "VideoOut.FrameRate");
            ThrowIfFailed(outType.SetUINT64(MF_MT_PIXEL_ASPECT_RATIO, PackUInt64(1, 1)), "VideoOut.Aspect");

            ThrowIfFailed(_writer!.AddStream(outType, out _videoStreamIndex), "AddVideoStream");

            ThrowIfFailed(MFCreateMediaType(out inType), nameof(MFCreateMediaType));
            ThrowIfFailed(inType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video), "VideoIn.MajorType");
            ThrowIfFailed(inType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat_RGB32), "VideoIn.SubType");
            ThrowIfFailed(inType.SetUINT32(MF_MT_INTERLACE_MODE, 2), "VideoIn.Interlace");
            ThrowIfFailed(inType.SetUINT64(MF_MT_FRAME_SIZE, PackUInt64((uint)Width, (uint)Height)), "VideoIn.FrameSize");
            ThrowIfFailed(inType.SetUINT64(MF_MT_FRAME_RATE, PackUInt64((uint)Fps, 1)), "VideoIn.FrameRate");
            ThrowIfFailed(inType.SetUINT64(MF_MT_PIXEL_ASPECT_RATIO, PackUInt64(1, 1)), "VideoIn.Aspect");

            ThrowIfFailed(_writer.SetInputMediaType(_videoStreamIndex, inType, null), "SetVideoInputType");
        }
        finally
        {
            ReleaseCom(inType);
            ReleaseCom(outType);
        }
    }

    private void ConfigureAudioStream()
    {
        const uint sampleRate = 48000;
        const uint channels = 2;
        const uint bitsPerSample = 16;
        const uint blockAlign = channels * (bitsPerSample / 8);

        IMFMediaType? outType = null;
        IMFMediaType? inType = null;
        try
        {
            ThrowIfFailed(MFCreateMediaType(out outType), nameof(MFCreateMediaType));
            ThrowIfFailed(outType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio), "AudioOut.MajorType");
            ThrowIfFailed(outType.SetGUID(MF_MT_SUBTYPE, MFAudioFormat_AAC), "AudioOut.SubType");
            ThrowIfFailed(outType.SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, bitsPerSample), "AudioOut.Bits");
            ThrowIfFailed(outType.SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, sampleRate), "AudioOut.Rate");
            ThrowIfFailed(outType.SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, channels), "AudioOut.Channels");
            ThrowIfFailed(outType.SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 16000), "AudioOut.Bitrate"); // 128 kbps

            ThrowIfFailed(_writer!.AddStream(outType, out _audioStreamIndex), "AddAudioStream");

            ThrowIfFailed(MFCreateMediaType(out inType), nameof(MFCreateMediaType));
            ThrowIfFailed(inType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio), "AudioIn.MajorType");
            ThrowIfFailed(inType.SetGUID(MF_MT_SUBTYPE, MFAudioFormat_PCM), "AudioIn.SubType");
            ThrowIfFailed(inType.SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, bitsPerSample), "AudioIn.Bits");
            ThrowIfFailed(inType.SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, sampleRate), "AudioIn.Rate");
            ThrowIfFailed(inType.SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, channels), "AudioIn.Channels");
            ThrowIfFailed(inType.SetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, blockAlign), "AudioIn.BlockAlign");
            ThrowIfFailed(inType.SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, sampleRate * blockAlign), "AudioIn.AvgBytes");

            ThrowIfFailed(_writer.SetInputMediaType(_audioStreamIndex, inType, null), "SetAudioInputType");
        }
        finally
        {
            ReleaseCom(inType);
            ReleaseCom(outType);
        }
    }

    /// <summary>
    /// Writes one bottom-up BGRA/RGB32 video frame at the specified 100-nanosecond timestamp.
    /// </summary>
    public void WriteVideoFrame(byte[] bottomUpBgra, long timestamp100Ns, long duration100Ns)
    {
        int expectedBytes = Width * Height * 4;
        if (bottomUpBgra.Length < expectedBytes) return;

        lock (_writeLock)
        {
            if (_disposed || _finalized || _writer is null) return;
            WriteSampleLocked(_videoStreamIndex, bottomUpBgra, expectedBytes, timestamp100Ns, duration100Ns);
        }
    }

    /// <summary>
    /// Writes a 48 kHz 16-bit stereo PCM audio chunk at the specified 100-nanosecond timestamp.
    /// </summary>
    public void WriteAudioPcm(byte[] pcmBytes, int count, long timestamp100Ns, long duration100Ns)
    {
        if (!_hasAudioStream || count <= 0 || pcmBytes.Length < count) return;

        lock (_writeLock)
        {
            if (_disposed || _finalized || _writer is null) return;
            WriteSampleLocked(_audioStreamIndex, pcmBytes, count, timestamp100Ns, duration100Ns);
        }
    }

    private void WriteSampleLocked(uint streamIndex, byte[] data, int byteCount, long timestamp100Ns, long duration100Ns)
    {
        IMFMediaBuffer? buffer = null;
        IMFSample? sample = null;
        try
        {
            ThrowIfFailed(MFCreateMemoryBuffer((uint)byteCount, out buffer), nameof(MFCreateMemoryBuffer));
            ThrowIfFailed(buffer.Lock(out IntPtr ptr, out _, out _), "Buffer.Lock");
            try
            {
                Marshal.Copy(data, 0, ptr, byteCount);
            }
            finally
            {
                buffer.Unlock();
            }

            ThrowIfFailed(buffer.SetCurrentLength((uint)byteCount), "Buffer.SetCurrentLength");
            ThrowIfFailed(MFCreateSample(out sample), nameof(MFCreateSample));
            ThrowIfFailed(sample.AddBuffer(buffer), "Sample.AddBuffer");
            ThrowIfFailed(sample.SetSampleTime(timestamp100Ns), "Sample.SetSampleTime");
            ThrowIfFailed(sample.SetSampleDuration(duration100Ns), "Sample.SetSampleDuration");
            ThrowIfFailed(_writer!.WriteSample(streamIndex, sample), "SinkWriter.WriteSample");
        }
        finally
        {
            ReleaseCom(sample);
            ReleaseCom(buffer);
        }
    }

    public void FinalizeFile()
    {
        lock (_writeLock)
        {
            if (_disposed || _finalized || _writer is null) return;
            _finalized = true;
            try { _writer.Finalize(); } catch { }
        }
    }

    public void Dispose()
    {
        lock (_writeLock)
        {
            if (_disposed) return;
            if (!_finalized && _writer is not null)
            {
                _finalized = true;
                try { _writer.Finalize(); } catch { }
            }
            _disposed = true;
            ReleaseCom(_writer);
            _writer = null;
            if (_mfStarted)
            {
                _mfStarted = false;
                try { MFShutdown(); } catch { }
            }
        }
    }

    private static ulong PackUInt64(uint high, uint low) => ((ulong)high << 32) | low;

    private static void ThrowIfFailed(int hr, string context)
    {
        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr, new IntPtr(-1));
    }

    private static void ReleaseCom(object? comObj)
    {
        if (comObj is not null && Marshal.IsComObject(comObj))
        {
            try { Marshal.ReleaseComObject(comObj); } catch { }
        }
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(in Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(in Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(in Guid guidKey, in Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] int DeleteItem(in Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555")]
    private interface IMFMediaType : IMFAttributes
    {
        // IMFAttributes methods redeclared in exact COM vtable order
        [PreserveSig] new int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem(in Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] new int Compare(IMFAttributes pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] new int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString(in Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown(in Guid guidKey, in Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] new int DeleteItem(in Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] new int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);

        // IMFMediaType methods
        [PreserveSig] int GetMajorType(out Guid pguidMajorType);
        [PreserveSig] int IsCompressedFormat([MarshalAs(UnmanagedType.Bool)] out bool pfCompressed);
        [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
        [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
        [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("045fa593-8799-42b8-bc8d-8968c6453507")]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
    private interface IMFSample : IMFAttributes
    {
        [PreserveSig] new int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem(in Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] new int Compare(IMFAttributes pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] new int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString(in Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown(in Guid guidKey, in Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] new int DeleteItem(in Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] new int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);

        // IMFSample methods
        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
        [PreserveSig] int RemoveBufferByIndex(uint dwIndex);
        [PreserveSig] int RemoveAllBuffers();
        [PreserveSig] int GetTotalLength(out uint pcbTotalLength);
        [PreserveSig] int CopyToBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d")]
    private interface IMFSinkWriter
    {
        [PreserveSig] int AddStream(IMFMediaType pTargetMediaType, out uint pdwStreamIndex);
        [PreserveSig] int SetInputMediaType(uint dwStreamIndex, IMFMediaType pInputMediaType, IMFAttributes? pEncodingParameters);
        [PreserveSig] int BeginWriting();
        [PreserveSig] int WriteSample(uint dwStreamIndex, IMFSample pSample);
        [PreserveSig] int SendStreamTick(uint dwStreamIndex, long llTimestamp);
        [PreserveSig] int PlaceMarker(int dwMarkerType, uint dwStreamIndex, IntPtr pvContext);
        [PreserveSig] int NotifyEndOfSegment(uint dwStreamIndex);
        [PreserveSig] int Flush(uint dwStreamIndex);
        [PreserveSig] int Finalize();
        [PreserveSig] int GetServiceForStream(uint dwStreamIndex, in Guid guidService, in Guid riid, out IntPtr ppvObject);
        [PreserveSig] int GetStatistics(uint dwStreamIndex, IntPtr pStats);
    }
}
