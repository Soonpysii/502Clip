using System.Runtime.InteropServices;

namespace AgyClip.Native;

public enum ScreenRecordAudioMode
{
    None = 0,
    SystemAudio = 1,
    Microphone = 2,
    SystemAndMic = 3
}

/// <summary>
/// Zero-dependency native Windows WASAPI audio capturer (Loopback system audio and/or Microphone).
/// Instantiated ONLY when the user explicitly selects an audio mode; immediately released on stop.
/// Outputs normalized 48 kHz 16-bit stereo PCM for direct AAC encoding in MediaFoundationMp4Writer.
/// </summary>
public sealed class WasapiAudioCapturer : IDisposable
{
    public const int TargetSampleRate = 48000;
    public const int TargetChannels = 2;

    private const uint AUDCLNT_SHAREMODE_SHARED = 0;
    private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
    private const uint CLSCTX_ALL = 23;
    private const int eRender = 0;
    private const int eCapture = 1;
    private const int eConsole = 0;
    private const ushort WAVE_FORMAT_PCM = 1;
    private const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
    private const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00aa00389b71");

    private sealed class WasapiStream : IDisposable
    {
        public IMMDevice? Device;
        public IAudioClient? Client;
        public IAudioCaptureClient? CaptureClient;
        public int SampleRate;
        public int Channels;
        public int BitsPerSample;
        public bool IsFloat;

        public void Dispose()
        {
            try { Client?.Stop(); } catch { }
            ReleaseCom(CaptureClient);
            ReleaseCom(Client);
            ReleaseCom(Device);
            CaptureClient = null;
            Client = null;
            Device = null;
        }
    }

    private readonly WasapiStream? _systemStream;
    private readonly WasapiStream? _micStream;
    private readonly List<float> _sysPending = new();
    private readonly List<float> _micPending = new();
    private bool _disposed;

    public bool IsActive => _systemStream is not null || _micStream is not null;

    private WasapiAudioCapturer(WasapiStream? systemStream, WasapiStream? micStream)
    {
        _systemStream = systemStream;
        _micStream = micStream;
    }

    public static WasapiAudioCapturer? TryCreate(ScreenRecordAudioMode mode)
    {
        if (mode == ScreenRecordAudioMode.None)
            return null;

        WasapiStream? sys = null;
        WasapiStream? mic = null;

        if (mode is ScreenRecordAudioMode.SystemAudio or ScreenRecordAudioMode.SystemAndMic)
            sys = TryOpenStream(loopback: true);

        if (mode is ScreenRecordAudioMode.Microphone or ScreenRecordAudioMode.SystemAndMic)
            mic = TryOpenStream(loopback: false);

        if (sys is null && mic is null)
            return null;

        return new WasapiAudioCapturer(sys, mic);
    }

    /// <summary>
    /// Drains currently available audio packets from active WASAPI stream(s), resamples &amp; mixes
    /// into 48 kHz 16-bit stereo PCM bytes. Returns number of PCM bytes written into destination.
    /// </summary>
    public int DrainToPcm16(out byte[] pcmBytes)
    {
        pcmBytes = Array.Empty<byte>();
        if (_disposed) return 0;

        if (_systemStream is not null)
            DrainStreamToStereo48kFloat(_systemStream, _sysPending);
        if (_micStream is not null)
            DrainStreamToStereo48kFloat(_micStream, _micPending);

        int stereoFloatCount;
        if (_systemStream is not null && _micStream is not null)
            stereoFloatCount = Math.Max(_sysPending.Count, _micPending.Count);
        else if (_systemStream is not null)
            stereoFloatCount = _sysPending.Count;
        else
            stereoFloatCount = _micPending.Count;

        // Round down to whole stereo frame pairs
        stereoFloatCount &= ~1;
        if (stereoFloatCount <= 0)
            return 0;

        pcmBytes = new byte[stereoFloatCount * 2];
        for (int i = 0; i < stereoFloatCount; i++)
        {
            float sample = 0f;
            if (i < _sysPending.Count) sample += _sysPending[i];
            if (i < _micPending.Count) sample += _micPending[i];
            if (sample > 1f) sample = 1f;
            else if (sample < -1f) sample = -1f;

            short s16 = (short)(sample * 32767f);
            pcmBytes[i * 2] = (byte)(s16 & 0xFF);
            pcmBytes[i * 2 + 1] = (byte)((s16 >> 8) & 0xFF);
        }

        if (_sysPending.Count > 0)
            _sysPending.RemoveRange(0, Math.Min(stereoFloatCount, _sysPending.Count));
        if (_micPending.Count > 0)
            _micPending.RemoveRange(0, Math.Min(stereoFloatCount, _micPending.Count));

        return pcmBytes.Length;
    }

    public void DiscardBuffered()
    {
        if (_disposed) return;
        if (_systemStream is not null) DrainStreamToStereo48kFloat(_systemStream, _sysPending);
        if (_micStream is not null) DrainStreamToStereo48kFloat(_micStream, _micPending);
        _sysPending.Clear();
        _micPending.Clear();
    }

    private static void DrainStreamToStereo48kFloat(WasapiStream stream, List<float> targetStereo48k)
    {
        if (stream.CaptureClient is null) return;

        while (stream.CaptureClient.GetNextPacketSize(out uint packetFrames) >= 0 && packetFrames > 0)
        {
            int hr = stream.CaptureClient.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint flags, out _, out _);
            if (hr < 0 || numFrames == 0)
                break;

            try
            {
                bool silent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero;
                int srcFrames = (int)numFrames;
                double ratio = (double)TargetSampleRate / Math.Max(8000, stream.SampleRate);
                int dstFrames = Math.Max(1, (int)Math.Round(srcFrames * ratio));

                if (silent)
                {
                    for (int i = 0; i < dstFrames * 2; i++)
                        targetStereo48k.Add(0f);
                }
                else
                {
                    var srcStereo = ExtractStereoFloats(dataPtr, srcFrames, stream.Channels, stream.BitsPerSample, stream.IsFloat);
                    if (stream.SampleRate == TargetSampleRate)
                    {
                        for (int i = 0; i < srcStereo.Length; i++)
                            targetStereo48k.Add(srcStereo[i]);
                    }
                    else
                    {
                        double invRatio = (double)stream.SampleRate / TargetSampleRate;
                        for (int d = 0; d < dstFrames; d++)
                        {
                            double srcPos = d * invRatio;
                            int idx0 = Math.Min(srcFrames - 1, (int)srcPos);
                            int idx1 = Math.Min(srcFrames - 1, idx0 + 1);
                            float frac = (float)(srcPos - idx0);
                            float l = srcStereo[idx0 * 2] * (1f - frac) + srcStereo[idx1 * 2] * frac;
                            float r = srcStereo[idx0 * 2 + 1] * (1f - frac) + srcStereo[idx1 * 2 + 1] * frac;
                            targetStereo48k.Add(l);
                            targetStereo48k.Add(r);
                        }
                    }
                }
            }
            finally
            {
                stream.CaptureClient.ReleaseBuffer(numFrames);
            }
        }
    }

    private static float[] ExtractStereoFloats(IntPtr dataPtr, int frames, int channels, int bitsPerSample, bool isFloat)
    {
        var stereo = new float[frames * 2];
        int bytesPerSample = Math.Max(2, bitsPerSample / 8);
        int totalBytes = frames * channels * bytesPerSample;
        var raw = new byte[totalBytes];
        Marshal.Copy(dataPtr, raw, 0, totalBytes);

        for (int f = 0; f < frames; f++)
        {
            int frameOff = f * channels * bytesPerSample;
            float left = ReadSampleFloat(raw, frameOff, bitsPerSample, isFloat);
            float right = channels >= 2
                ? ReadSampleFloat(raw, frameOff + bytesPerSample, bitsPerSample, isFloat)
                : left;
            stereo[f * 2] = left;
            stereo[f * 2 + 1] = right;
        }
        return stereo;
    }

    private static float ReadSampleFloat(byte[] buf, int offset, int bitsPerSample, bool isFloat)
    {
        if (isFloat && bitsPerSample == 32 && offset + 4 <= buf.Length)
            return BitConverter.ToSingle(buf, offset);
        if (bitsPerSample == 16 && offset + 2 <= buf.Length)
            return BitConverter.ToInt16(buf, offset) / 32768f;
        if (bitsPerSample == 32 && offset + 4 <= buf.Length)
            return BitConverter.ToInt32(buf, offset) / 2147483648f;
        return 0f;
    }

    private static WasapiStream? TryOpenStream(bool loopback)
    {
        IMMDeviceEnumerator? enumerator = null;
        WasapiStream? stream = null;
        IntPtr mixFmtPtr = IntPtr.Zero;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            int hr = enumerator.GetDefaultAudioEndpoint(loopback ? eRender : eCapture, eConsole, out var device);
            if (hr < 0 || device is null) return null;

            stream = new WasapiStream { Device = device };
            var iidClient = IID_IAudioClient;
            hr = device.Activate(ref iidClient, CLSCTX_ALL, IntPtr.Zero, out var clientObj);
            if (hr < 0 || clientObj is not IAudioClient client)
            {
                stream.Dispose();
                return null;
            }
            stream.Client = client;

            hr = client.GetMixFormat(out mixFmtPtr);
            if (hr < 0 || mixFmtPtr == IntPtr.Zero)
            {
                stream.Dispose();
                return null;
            }

            var wf = Marshal.PtrToStructure<WAVEFORMATEX>(mixFmtPtr);
            stream.SampleRate = (int)wf.nSamplesPerSec;
            stream.Channels = wf.nChannels;
            stream.BitsPerSample = wf.wBitsPerSample;
            stream.IsFloat = wf.wFormatTag == WAVE_FORMAT_IEEE_FLOAT;
            if (wf.wFormatTag == WAVE_FORMAT_EXTENSIBLE && wf.cbSize >= 22)
            {
                var subFormat = Marshal.PtrToStructure<Guid>(IntPtr.Add(mixFmtPtr, Marshal.SizeOf<WAVEFORMATEX>() + 6));
                stream.IsFloat = subFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
            }
            else if (wf.wFormatTag != WAVE_FORMAT_PCM && wf.wFormatTag != WAVE_FORMAT_IEEE_FLOAT)
            {
                stream.Dispose();
                return null;
            }

            uint flags = loopback ? AUDCLNT_STREAMFLAGS_LOOPBACK : 0;
            hr = client.Initialize(AUDCLNT_SHAREMODE_SHARED, flags, hnsBufferDuration: 2_000_000, hnsPeriodicity: 0, mixFmtPtr, IntPtr.Zero);
            if (hr < 0)
            {
                stream.Dispose();
                return null;
            }

            var iidCap = IID_IAudioCaptureClient;
            hr = client.GetService(ref iidCap, out var capObj);
            if (hr < 0 || capObj is not IAudioCaptureClient capClient)
            {
                stream.Dispose();
                return null;
            }
            stream.CaptureClient = capClient;

            hr = client.Start();
            if (hr < 0)
            {
                stream.Dispose();
                return null;
            }

            return stream;
        }
        catch
        {
            stream?.Dispose();
            return null;
        }
        finally
        {
            if (mixFmtPtr != IntPtr.Zero)
                Marshal.FreeCoTaskMem(mixFmtPtr);
            ReleaseCom(enumerator);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _systemStream?.Dispose();
        _micStream?.Dispose();
        _sysPending.Clear();
        _micPending.Clear();
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.ReleaseComObject(obj); } catch { }
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IntPtr ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(uint shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(uint shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }
}
