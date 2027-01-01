using System.Runtime.InteropServices;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// Zero-dependency native Windows WASAPI microphone capturer outputting 16 kHz mono float32 PCM in [-1, 1]
/// for local streaming speech recognition (TinyASR). Instantiated ONLY while the user enables the subtitle mic.
/// </summary>
public sealed class WasapiMic16kCapturer : IDisposable
{
    public const int TargetSampleRate = 16000;

    private const uint AUDCLNT_SHAREMODE_SHARED = 0;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
    private const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
    private const uint CLSCTX_ALL = 23;
    private const int eCapture = 1;
    private const int eConsole = 0;
    private const ushort WAVE_FORMAT_PCM = 1;
    private const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
    private const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00aa00389b71");

    private IMMDevice? _device;
    private IAudioClient? _client;
    private IAudioCaptureClient? _captureClient;
    private int _sampleRate;
    private int _channels;
    private int _bitsPerSample;
    private bool _isFloat;
    private double _resamplePhase;
    private float _prevSample;
    private bool _hasPrevSample;
    private bool _disposed;

    public int SourceSampleRate => _sampleRate;
    public int SourceChannels => _channels;
    public bool IsDeviceInvalidated { get; private set; }

    private WasapiMic16kCapturer() { }

    public static WasapiMic16kCapturer? TryCreate()
    {
        IMMDeviceEnumerator? enumerator = null;
        WasapiMic16kCapturer? result = null;
        IntPtr mixFmtPtr = IntPtr.Zero;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            int hr = enumerator.GetDefaultAudioEndpoint(eCapture, eConsole, out var device);
            if (hr < 0 || device is null) return null;

            result = new WasapiMic16kCapturer { _device = device };
            var iidClient = IID_IAudioClient;
            hr = device.Activate(ref iidClient, CLSCTX_ALL, IntPtr.Zero, out var clientObj);
            if (hr < 0 || clientObj is not IAudioClient client)
            {
                result.Dispose();
                return null;
            }
            result._client = client;

            hr = client.GetMixFormat(out mixFmtPtr);
            if (hr < 0 || mixFmtPtr == IntPtr.Zero)
            {
                result.Dispose();
                return null;
            }

            var wf = Marshal.PtrToStructure<WAVEFORMATEX>(mixFmtPtr);
            result._sampleRate = Math.Max(8000, (int)wf.nSamplesPerSec);
            result._channels = Math.Max(1, (int)wf.nChannels);
            result._bitsPerSample = wf.wBitsPerSample;
            result._isFloat = wf.wFormatTag == WAVE_FORMAT_IEEE_FLOAT;
            if (wf.wFormatTag == WAVE_FORMAT_EXTENSIBLE && wf.cbSize >= 22)
            {
                var subFormat = Marshal.PtrToStructure<Guid>(IntPtr.Add(mixFmtPtr, Marshal.SizeOf<WAVEFORMATEX>() + 6));
                result._isFloat = subFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
            }
            else if (wf.wFormatTag != WAVE_FORMAT_PCM && wf.wFormatTag != WAVE_FORMAT_IEEE_FLOAT)
            {
                result.Dispose();
                return null;
            }

            hr = client.Initialize(AUDCLNT_SHAREMODE_SHARED, 0, hnsBufferDuration: 1_500_000, hnsPeriodicity: 0, mixFmtPtr, IntPtr.Zero);
            if (hr < 0)
            {
                result.Dispose();
                return null;
            }

            var iidCap = IID_IAudioCaptureClient;
            hr = client.GetService(ref iidCap, out var capObj);
            if (hr < 0 || capObj is not IAudioCaptureClient capClient)
            {
                result.Dispose();
                return null;
            }
            result._captureClient = capClient;

            hr = client.Start();
            if (hr < 0)
            {
                result.Dispose();
                return null;
            }

            return result;
        }
        catch
        {
            result?.Dispose();
            return null;
        }
        finally
        {
            if (mixFmtPtr != IntPtr.Zero)
                Marshal.FreeCoTaskMem(mixFmtPtr);
            ReleaseCom(enumerator);
        }
    }

    /// <summary>
    /// Drains all ready microphone packets, downmixes to mono, linearly resamples to 16 kHz,
    /// and appends samples in [-1, 1] to <paramref name="dest"/>. Returns number of appended samples.
    /// </summary>
    public int DrainMono16k(List<float> dest)
    {
        if (_disposed || _captureClient is null || dest is null)
            return 0;

        int added = 0;
        double step = (double)_sampleRate / TargetSampleRate;

        while (true)
        {
            int nextHr = _captureClient.GetNextPacketSize(out uint packetFrames);
            if (nextHr < 0)
            {
                if (nextHr == AUDCLNT_E_DEVICE_INVALIDATED)
                    IsDeviceInvalidated = true;
                break;
            }
            if (packetFrames == 0)
                break;

            int hr = _captureClient.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint flags, out _, out _);
            if (hr < 0)
            {
                if (hr == AUDCLNT_E_DEVICE_INVALIDATED)
                    IsDeviceInvalidated = true;
                break;
            }
            if (numFrames == 0)
                break;

            try
            {
                int srcFrames = (int)numFrames;
                bool silent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero;

                if (silent)
                {
                    int outCount = _sampleRate == TargetSampleRate
                        ? srcFrames
                        : Math.Max(0, (int)Math.Ceiling((srcFrames - _resamplePhase) / step));
                    for (int i = 0; i < outCount; i++)
                    {
                        dest.Add(0f);
                        added++;
                    }
                    if (_sampleRate != TargetSampleRate)
                    {
                        _resamplePhase += outCount * step - srcFrames;
                        if (_resamplePhase < 0) _resamplePhase = 0;
                    }
                    _prevSample = 0f;
                    _hasPrevSample = true;
                }
                else
                {
                    int bytesPerSample = Math.Max(2, _bitsPerSample / 8);
                    int totalBytes = srcFrames * _channels * bytesPerSample;
                    var raw = new byte[totalBytes];
                    Marshal.Copy(dataPtr, raw, 0, totalBytes);

                    var mono = new float[srcFrames];
                    float invCh = 1f / _channels;
                    for (int f = 0; f < srcFrames; f++)
                    {
                        int baseOff = f * _channels * bytesPerSample;
                        float sum = 0f;
                        for (int ch = 0; ch < _channels; ch++)
                            sum += ReadSampleFloat(raw, baseOff + ch * bytesPerSample, _bitsPerSample, _isFloat);
                        float v = sum * invCh;
                        if (v > 1f) v = 1f;
                        else if (v < -1f) v = -1f;
                        mono[f] = v;
                    }

                    if (_sampleRate == TargetSampleRate)
                    {
                        for (int i = 0; i < srcFrames; i++)
                        {
                            dest.Add(mono[i]);
                            added++;
                        }
                    }
                    else
                    {
                        double pos = _resamplePhase;
                        while (pos < srcFrames)
                        {
                            int idx0 = (int)Math.Floor(pos);
                            float frac = (float)(pos - idx0);
                            float s0 = idx0 >= 0 ? mono[idx0] : (_hasPrevSample ? _prevSample : mono[0]);
                            int idx1 = Math.Min(srcFrames - 1, idx0 + 1);
                            float s1 = mono[Math.Max(0, idx1)];
                            float sample = s0 + (s1 - s0) * frac;
                            dest.Add(sample);
                            added++;
                            pos += step;
                        }
                        _resamplePhase = pos - srcFrames;
                    }

                    _prevSample = mono[srcFrames - 1];
                    _hasPrevSample = true;
                }
            }
            finally
            {
                _captureClient.ReleaseBuffer(numFrames);
            }
        }

        return added;
    }

    public void DiscardBuffered()
    {
        if (_disposed || _captureClient is null) return;
        while (_captureClient.GetNextPacketSize(out uint packetFrames) >= 0 && packetFrames > 0)
        {
            int hr = _captureClient.GetBuffer(out _, out uint numFrames, out _, out _, out _);
            if (hr < 0 || numFrames == 0) break;
            _captureClient.ReleaseBuffer(numFrames);
        }
        _resamplePhase = 0;
        _prevSample = 0f;
        _hasPrevSample = false;
    }

    public static float ComputeRms(float[] samples, int count)
    {
        if (samples is null || count <= 0) return 0f;
        int n = Math.Min(samples.Length, count);
        double sumSq = 0;
        for (int i = 0; i < n; i++)
        {
            double s = samples[i];
            sumSq += s * s;
        }
        return (float)Math.Sqrt(sumSq / n);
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _client?.Stop(); } catch { }
        ReleaseCom(_captureClient);
        ReleaseCom(_client);
        ReleaseCom(_device);
        _captureClient = null;
        _client = null;
        _device = null;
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
