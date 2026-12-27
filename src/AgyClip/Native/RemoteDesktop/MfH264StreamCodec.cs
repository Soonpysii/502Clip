using System.IO;
using System.Runtime.InteropServices;
using AgyClip.Models;

namespace AgyClip.Native.RemoteDesktop;

internal static class MfCodecGuids
{
    public const uint MF_VERSION = 0x00020070;
    public const uint MFSTARTUP_NOSOCKET = 0x1;

    public const uint MFT_ENUM_FLAG_SYNCMFT = 0x00000001;
    public const uint MFT_ENUM_FLAG_ASYNCMFT = 0x00000002;
    public const uint MFT_ENUM_FLAG_HARDWARE = 0x00000004;
    public const uint MFT_ENUM_FLAG_SORTANDFILTER = 0x00000040;

    public const int MFT_MESSAGE_COMMAND_FLUSH = 0x00000000;
    public const int MFT_MESSAGE_COMMAND_DRAIN = 0x00000001;
    public const int MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
    public const int MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;

    public const uint MF_EVENT_FLAG_NO_WAIT = 0x00000001;
    public const uint METransformNeedInput = 600;
    public const uint METransformHaveOutput = 601;

    public const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    public const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
    public const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B5);
    public const int MF_E_NO_EVENTS_AVAILABLE = unchecked((int)0xC00D3E80);

    public const uint MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x00000100;
    public const uint MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES = 0x00000200;

    public static readonly Guid MFT_CATEGORY_VIDEO_ENCODER = new("f79eac7d-e545-4387-bdee-d647d7bde42a");
    public static readonly Guid CLSID_CMSH264EncoderMFT = new("6ca50344-051a-4ded-9779-a43305165e35");
    public static readonly Guid CLSID_CMSH264DecoderMFT = new("62ce7e72-4c71-4d20-b15d-452831a87d9d");
    public static readonly Guid IID_IMFTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");

    public static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    public static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    public static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    public static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    public static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    public static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    public static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    public static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    public static readonly Guid MF_MT_MPEG2_PROFILE = new("ad76a80b-2d5c-4e0b-b375-64e520137036");

    public static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    public static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
    public static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");

    public static readonly Guid MF_TRANSFORM_ASYNC = new("f81a699a-649a-497d-8c73-29f8fed6ad7a");
    public static readonly Guid MF_TRANSFORM_ASYNC_UNLOCK = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");
    public static readonly Guid MF_LOW_LATENCY = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");

    public static readonly Guid CODECAPI_AVLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid CODECAPI_AVEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid CODECAPI_AVEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    public static readonly Guid CODECAPI_AVEncMPVGOPSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    public static readonly Guid CODECAPI_AVEncCommonQualityVsSpeed = new("98332df8-03cd-476b-89fa-3f9e442dec9f");
    public static readonly Guid CODECAPI_AVEncVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
    public static readonly Guid MFSampleExtension_CleanPoint = new("9cdf01d8-a0f0-43ba-b077-eaa06cbd728a");

    [StructLayout(LayoutKind.Sequential)]
    public struct MFT_REGISTER_TYPE_INFO
    {
        public Guid guidMajorType;
        public Guid guidSubtype;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MFT_OUTPUT_STREAM_INFO
    {
        public uint dwFlags;
        public uint cbSize;
        public uint cbAlignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MFT_OUTPUT_DATA_BUFFER
    {
        public uint dwStreamID;
        public IntPtr pSample;
        public uint dwStatus;
        public IntPtr pEvents;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    public struct VARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public short boolVal;
        [FieldOffset(8)] public uint ulVal;

        public static VARIANT FromBool(bool v) => new() { vt = 11, boolVal = v ? (short)-1 : (short)0 };
        public static VARIANT FromUInt32(uint v) => new() { vt = 19, ulVal = v };
    }

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateSample(out IMFSample ppIMFSample);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer ppBuffer);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFTEnumEx(
        Guid guidCategory,
        uint flags,
        ref MFT_REGISTER_TYPE_INFO pInputType,
        ref MFT_REGISTER_TYPE_INFO pOutputType,
        out IntPtr pppMFTActivate,
        out uint pnumMFTActivate);

    [DllImport("ole32.dll", ExactSpelling = true)]
    public static extern int CoCreateInstance(
        in Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out IntPtr ppv);

    public static ulong PackU64(uint hi, uint lo) => ((ulong)hi << 32) | lo;

    public static void UnpackU64(ulong v, out uint hi, out uint lo)
    {
        hi = (uint)(v >> 32);
        lo = (uint)(v & 0xFFFFFFFFUL);
    }

    public static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.ReleaseComObject(obj); } catch { }
        }
    }

    public static void ReleasePtr(ref IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
        {
            try { Marshal.Release(ptr); } catch { }
            ptr = IntPtr.Zero;
        }
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
    public interface IMFAttributes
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
    public interface IMFMediaType : IMFAttributes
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

        [PreserveSig] int GetMajorType(out Guid pguidMajorType);
        [PreserveSig] int IsCompressedFormat([MarshalAs(UnmanagedType.Bool)] out bool pfCompressed);
        [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
        [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
        [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("045fa593-8799-42b8-bc8d-8968c6453507")]
    public interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
    public interface IMFSample : IMFAttributes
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

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("7FEE9E9A-4A89-47a6-899C-B6A53A70FB67")]
    public interface IMFActivate : IMFAttributes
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

        [PreserveSig] int ActivateObject(in Guid riid, out IntPtr ppv);
        [PreserveSig] int ShutdownObject();
        [PreserveSig] int DetachObject();
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("bf94c121-5b05-4e6f-8000-ba598961414d")]
    public interface IMFTransform
    {
        [PreserveSig] int GetStreamLimits(out uint pdwInputMinimum, out uint pdwInputMaximum, out uint pdwOutputMinimum, out uint pdwOutputMaximum);
        [PreserveSig] int GetStreamCount(out uint pcInputStreams, out uint pcOutputStreams);
        [PreserveSig] int GetStreamIDs(uint dwInputIDArraySize, [Out, MarshalAs(UnmanagedType.LPArray)] uint[] pdwInputIDs, uint dwOutputIDArraySize, [Out, MarshalAs(UnmanagedType.LPArray)] uint[] pdwOutputIDs);
        [PreserveSig] int GetInputStreamInfo(uint dwInputStreamID, out IntPtr pStreamInfo);
        [PreserveSig] int GetOutputStreamInfo(uint dwOutputStreamID, out MFT_OUTPUT_STREAM_INFO pStreamInfo);
        [PreserveSig] int GetAttributes(out IMFAttributes pAttributes);
        [PreserveSig] int GetInputStreamAttributes(uint dwInputStreamID, out IMFAttributes pAttributes);
        [PreserveSig] int GetOutputStreamAttributes(uint dwOutputStreamID, out IMFAttributes pAttributes);
        [PreserveSig] int DeleteInputStream(uint dwStreamID);
        [PreserveSig] int AddInputStreams(uint cStreams, [In, MarshalAs(UnmanagedType.LPArray)] uint[] adwStreamIDs);
        [PreserveSig] int GetInputAvailableType(uint dwInputStreamID, uint dwTypeIndex, out IMFMediaType ppType);
        [PreserveSig] int GetOutputAvailableType(uint dwOutputStreamID, uint dwTypeIndex, out IMFMediaType ppType);
        [PreserveSig] int SetInputType(uint dwInputStreamID, IMFMediaType? pType, uint dwFlags);
        [PreserveSig] int SetOutputType(uint dwOutputStreamID, IMFMediaType? pType, uint dwFlags);
        [PreserveSig] int GetInputCurrentType(uint dwInputStreamID, out IMFMediaType ppType);
        [PreserveSig] int GetOutputCurrentType(uint dwOutputStreamID, out IMFMediaType ppType);
        [PreserveSig] int GetInputStatus(uint dwInputStreamID, out uint pdwFlags);
        [PreserveSig] int GetOutputStatus(out uint pdwFlags);
        [PreserveSig] int SetOutputBounds(long hnsLowerBound, long hnsUpperBound);
        [PreserveSig] int ProcessEvent(uint dwInputStreamID, IntPtr pEvent);
        [PreserveSig] int ProcessMessage(int eMessage, IntPtr ulParam);
        [PreserveSig] int ProcessInput(uint dwInputStreamID, IMFSample pSample, uint dwFlags);
        [PreserveSig] int ProcessOutput(uint dwFlags, uint cOutputBufferCount, ref MFT_OUTPUT_DATA_BUFFER pOutputSamples, out uint pdwStatus);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2CD0BD52-BCD5-4B89-B62C-EADC0C031E7D")]
    public interface IMFMediaEventGenerator
    {
        [PreserveSig] int GetEvent(uint dwFlags, out IMFMediaEvent ppEvent);
        [PreserveSig] int BeginGetEvent(IntPtr pCallback, IntPtr punkState);
        [PreserveSig] int EndGetEvent(IntPtr pResult, out IMFMediaEvent ppEvent);
        [PreserveSig] int QueueEvent(uint met, in Guid guidExtendedType, int hrStatus, IntPtr pvValue);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("DF598932-F10C-4E39-BBA2-C308F101DAA3")]
    public interface IMFMediaEvent : IMFAttributes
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

        [PreserveSig] int GetType(out uint pmet);
        [PreserveSig] int GetExtendedType(out Guid pguidExtendedType);
        [PreserveSig] int GetStatus(out int phrStatus);
        [PreserveSig] int GetValue(IntPtr pvValue);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da")]
    public interface ICodecAPI
    {
        [PreserveSig] int IsSupported(in Guid api);
        [PreserveSig] int IsModifiable(in Guid api);
        [PreserveSig] int GetParameterRange(in Guid api, IntPtr valueMin, IntPtr valueMax, IntPtr steppingDelta);
        [PreserveSig] int GetParameterValues(in Guid api, out IntPtr values, out uint valuesCount);
        [PreserveSig] int GetDefaultValue(in Guid api, IntPtr value);
        [PreserveSig] int GetValue(in Guid api, IntPtr value);
        [PreserveSig] int SetValue(in Guid api, ref VARIANT value);
        [PreserveSig] int RegisterForEvent(in Guid api, IntPtr userData);
        [PreserveSig] int UnregisterForEvent(in Guid api);
        [PreserveSig] int SetAllDefaults();
        [PreserveSig] int SetValueWithNotify(in Guid api, ref VARIANT value, out IntPtr changedParam, out uint changedParamCount);
        [PreserveSig] int SetAllDefaultsWithNotify(out IntPtr changedParam, out uint changedParamCount);
        [PreserveSig] int GetAllSettings(IntPtr pStream);
        [PreserveSig] int SetAllSettings(IntPtr pStream);
        [PreserveSig] int SetAllSettingsWithNotify(IntPtr pStream, out IntPtr changedParam, out uint changedParamCount);
    }
}

/// <summary>
/// Zero-dependency Windows native Media Foundation low-latency H.264 stream encoder.
/// Startup ladder with self-test:
///   Tier 1: Hardware H.264 MFT (NVENC / Intel QSV / AMD AMF)
///   Tier 2: Microsoft built-in Software H.264 MFT (CMSH264EncoderMFT)
///   (Tier 3 DirtyTileCodec fallback is handled cleanly by RemoteDesktopHostSession if TryCreate returns null.)
/// </summary>
public sealed class MfH264StreamEncoder : IDisposable
{
    private readonly MfCodecGuids.IMFTransform _mft;
    private readonly MfCodecGuids.IMFActivate? _activate;
    private readonly MfCodecGuids.IMFMediaEventGenerator? _eventGen;
    private readonly MfCodecGuids.ICodecAPI? _codecApi;
    private readonly bool _isAsync;
    private readonly bool _mftProvidesOutput;
    private readonly uint _outputBufSize;
    private readonly byte[] _nv12Buffer;
    private bool _mfStarted;
    private bool _disposed;
    private long _sampleTime100Ns;
    private readonly long _frameDuration100Ns;
    private int _pendingNeedInputCount;

    public int Width { get; }
    public int Height { get; }
    public int Fps { get; }
    public uint CurrentBitrate { get; private set; }
    public bool IsHardware { get; }
    public RemoteVideoCodecKind CodecKind => IsHardware ? RemoteVideoCodecKind.H264Hardware : RemoteVideoCodecKind.H264Software;
    public static string? LastCreateError { get; private set; }

    private MfH264StreamEncoder(
        MfCodecGuids.IMFTransform mft,
        MfCodecGuids.IMFActivate? activate,
        bool isAsync,
        bool isHardware,
        bool mftProvidesOutput,
        uint outputBufSize,
        int width,
        int height,
        int fps,
        uint bitrate)
    {
        _mft = mft;
        _activate = activate;
        _isAsync = isAsync;
        IsHardware = isHardware;
        _mftProvidesOutput = mftProvidesOutput;
        _outputBufSize = Math.Max(outputBufSize, (uint)(width * height));
        _eventGen = isAsync ? mft as MfCodecGuids.IMFMediaEventGenerator : null;
        _codecApi = mft as MfCodecGuids.ICodecAPI;
        Width = width;
        Height = height;
        Fps = fps;
        CurrentBitrate = bitrate;
        _frameDuration100Ns = 10_000_000L / Math.Max(1, fps);
        _nv12Buffer = new byte[PixelColorConverter.GetNv12BufferSize(width, height)];
        _mfStarted = true;
    }

    public static MfH264StreamEncoder? TryCreate(int width, int height, int fps, uint bitrateBps, bool preferHardware = true)
    {
        int evenW = Math.Max(64, width & ~1);
        int evenH = Math.Max(64, height & ~1);
        int clampedFps = Math.Max(15, Math.Min(60, fps));
        uint clampedBitrate = Math.Max(1_500_000U, Math.Min(25_000_000U, bitrateBps));

        var errs = new List<string>();
        if (preferHardware)
        {
            var hw = TryCreateFromEnum(evenW, evenH, clampedFps, clampedBitrate, hardwareOnly: true, errs);
            if (hw is not null)
            {
                if (hw.RunSelfTest(errs)) return hw;
                hw.Dispose();
            }
        }

        var sw = TryCreateSoftwareMft(evenW, evenH, clampedFps, clampedBitrate, errs);
        if (sw is not null)
        {
            if (sw.RunSelfTest(errs)) return sw;
            sw.Dispose();
        }

        LastCreateError = string.Join(" | ", errs);
        return null;
    }

    private static MfH264StreamEncoder? TryCreateFromEnum(int width, int height, int fps, uint bitrate, bool hardwareOnly, List<string> errs)
    {
        int hrStart = MfCodecGuids.MFStartup(MfCodecGuids.MF_VERSION, MfCodecGuids.MFSTARTUP_NOSOCKET);
        if (hrStart < 0) { errs.Add($"HW.MFStartup=0x{hrStart:X8}"); return null; }

        IntPtr ppActivates = IntPtr.Zero;
        uint count = 0;
        bool transferredMf = false;
        try
        {
            var inType = new MfCodecGuids.MFT_REGISTER_TYPE_INFO
            {
                guidMajorType = MfCodecGuids.MFMediaType_Video,
                guidSubtype = MfCodecGuids.MFVideoFormat_NV12
            };
            var outType = new MfCodecGuids.MFT_REGISTER_TYPE_INFO
            {
                guidMajorType = MfCodecGuids.MFMediaType_Video,
                guidSubtype = MfCodecGuids.MFVideoFormat_H264
            };
            uint flags = hardwareOnly
                ? (MfCodecGuids.MFT_ENUM_FLAG_HARDWARE | MfCodecGuids.MFT_ENUM_FLAG_ASYNCMFT | MfCodecGuids.MFT_ENUM_FLAG_SORTANDFILTER)
                : (MfCodecGuids.MFT_ENUM_FLAG_SYNCMFT | MfCodecGuids.MFT_ENUM_FLAG_SORTANDFILTER);

            int hrEnum = MfCodecGuids.MFTEnumEx(MfCodecGuids.MFT_CATEGORY_VIDEO_ENCODER, flags, ref inType, ref outType, out ppActivates, out count);
            if (hrEnum < 0 || count == 0) { errs.Add($"HW.Enum=0x{hrEnum:X8},n={count}"); return null; }

            for (uint i = 0; i < count; i++)
            {
                IntPtr actPtr = Marshal.ReadIntPtr(ppActivates, (int)i * IntPtr.Size);
                if (actPtr == IntPtr.Zero) continue;

                var activate = (MfCodecGuids.IMFActivate)Marshal.GetObjectForIUnknown(actPtr);
                MfCodecGuids.ReleasePtr(ref actPtr);
                var enc = TryConfigureActivate(activate, width, height, fps, bitrate, isHardware: hardwareOnly, errs);
                if (enc is not null)
                {
                    for (uint j = i + 1; j < count; j++)
                    {
                        IntPtr rem = Marshal.ReadIntPtr(ppActivates, (int)j * IntPtr.Size);
                        MfCodecGuids.ReleasePtr(ref rem);
                    }
                    transferredMf = true;
                    return enc;
                }
                try { activate.ShutdownObject(); } catch { }
                MfCodecGuids.ReleaseCom(activate);
            }
            return null;
        }
        catch (Exception ex)
        {
            errs.Add("HW.Ex=" + ex.Message);
            return null;
        }
        finally
        {
            if (ppActivates != IntPtr.Zero) Marshal.FreeCoTaskMem(ppActivates);
            if (!transferredMf) { try { MfCodecGuids.MFShutdown(); } catch { } }
        }
    }

    private static MfH264StreamEncoder? TryCreateSoftwareMft(int width, int height, int fps, uint bitrate, List<string> errs)
    {
        int hrStart = MfCodecGuids.MFStartup(MfCodecGuids.MF_VERSION, MfCodecGuids.MFSTARTUP_NOSOCKET);
        if (hrStart < 0) { errs.Add($"SW.MFStartup=0x{hrStart:X8}"); return null; }

        IntPtr mftPtr = IntPtr.Zero;
        bool transferredMf = false;
        try
        {
            const uint CLSCTX_INPROC_SERVER = 1;
            int hrCo = MfCodecGuids.CoCreateInstance(MfCodecGuids.CLSID_CMSH264EncoderMFT, IntPtr.Zero, CLSCTX_INPROC_SERVER, MfCodecGuids.IID_IMFTransform, out mftPtr);
            if (hrCo < 0 || mftPtr == IntPtr.Zero) { errs.Add($"SW.CoCreate=0x{hrCo:X8}"); return null; }

            var mft = (MfCodecGuids.IMFTransform)Marshal.GetObjectForIUnknown(mftPtr);
            MfCodecGuids.ReleasePtr(ref mftPtr);

            var enc = ConfigureMft(mft, activate: null, width, height, fps, bitrate, isHardware: false, errs);
            if (enc is not null)
            {
                transferredMf = true;
                return enc;
            }
            MfCodecGuids.ReleaseCom(mft);
            return null;
        }
        catch (Exception ex)
        {
            errs.Add("SW.Ex=" + ex.Message);
            MfCodecGuids.ReleasePtr(ref mftPtr);
            return null;
        }
        finally
        {
            if (!transferredMf) { try { MfCodecGuids.MFShutdown(); } catch { } }
        }
    }

    private static MfH264StreamEncoder? TryConfigureActivate(MfCodecGuids.IMFActivate activate, int width, int height, int fps, uint bitrate, bool isHardware, List<string> errs)
    {
        IntPtr mftPtr = IntPtr.Zero;
        try
        {
            int hrAct = activate.ActivateObject(MfCodecGuids.IID_IMFTransform, out mftPtr);
            if (hrAct < 0 || mftPtr == IntPtr.Zero) { errs.Add($"Act=0x{hrAct:X8}"); return null; }

            var mft = (MfCodecGuids.IMFTransform)Marshal.GetObjectForIUnknown(mftPtr);
            MfCodecGuids.ReleasePtr(ref mftPtr);

            var enc = ConfigureMft(mft, activate, width, height, fps, bitrate, isHardware, errs);
            if (enc is not null) return enc;
            MfCodecGuids.ReleaseCom(mft);
            return null;
        }
        catch (Exception ex)
        {
            errs.Add("Act.Ex=" + ex.Message);
            MfCodecGuids.ReleasePtr(ref mftPtr);
            return null;
        }
    }

    private static MfH264StreamEncoder? ConfigureMft(
        MfCodecGuids.IMFTransform mft,
        MfCodecGuids.IMFActivate? activate,
        int width, int height, int fps, uint bitrate, bool isHardware, List<string> errs)
    {
        string tag = isHardware ? "HW" : "SW";
        MfCodecGuids.IMFAttributes? attrs = null;
        MfCodecGuids.IMFMediaType? outType = null;
        MfCodecGuids.IMFMediaType? inType = null;
        try
        {
            bool isAsync = false;
            if (mft.GetAttributes(out attrs) >= 0 && attrs is not null)
            {
                if (attrs.GetUINT32(MfCodecGuids.MF_TRANSFORM_ASYNC, out uint asyncFlag) >= 0 && asyncFlag != 0)
                {
                    int hrUnlock = attrs.SetUINT32(MfCodecGuids.MF_TRANSFORM_ASYNC_UNLOCK, 1);
                    if (hrUnlock < 0) { errs.Add($"{tag}.Unlock=0x{hrUnlock:X8}"); return null; }
                    isAsync = true;
                }
                attrs.SetUINT32(MfCodecGuids.MF_LOW_LATENCY, 1);
            }

            if (mft is MfCodecGuids.ICodecAPI codecApi)
            {
                var vTrue = MfCodecGuids.VARIANT.FromBool(true);
                codecApi.SetValue(MfCodecGuids.CODECAPI_AVLowLatencyMode, ref vTrue);
                var vRc = MfCodecGuids.VARIANT.FromUInt32(0); // CBR for tight LAN latency bounds
                codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncCommonRateControlMode, ref vRc);
                var vBr = MfCodecGuids.VARIANT.FromUInt32(bitrate);
                codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncCommonMeanBitRate, ref vBr);
                var vGop = MfCodecGuids.VARIANT.FromUInt32((uint)Math.Max(30, fps * 2));
                codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncMPVGOPSize, ref vGop);
                var vSpeed = MfCodecGuids.VARIANT.FromUInt32(33);
                codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncCommonQualityVsSpeed, ref vSpeed);
            }

            if (MfCodecGuids.MFCreateMediaType(out outType) < 0 || outType is null) return null;
            outType.SetGUID(MfCodecGuids.MF_MT_MAJOR_TYPE, MfCodecGuids.MFMediaType_Video);
            outType.SetGUID(MfCodecGuids.MF_MT_SUBTYPE, MfCodecGuids.MFVideoFormat_H264);
            outType.SetUINT32(MfCodecGuids.MF_MT_AVG_BITRATE, bitrate);
            outType.SetUINT32(MfCodecGuids.MF_MT_INTERLACE_MODE, 2); // Progressive
            outType.SetUINT64(MfCodecGuids.MF_MT_FRAME_SIZE, MfCodecGuids.PackU64((uint)width, (uint)height));
            outType.SetUINT64(MfCodecGuids.MF_MT_FRAME_RATE, MfCodecGuids.PackU64((uint)fps, 1));
            outType.SetUINT64(MfCodecGuids.MF_MT_PIXEL_ASPECT_RATIO, MfCodecGuids.PackU64(1, 1));
            outType.SetUINT32(MfCodecGuids.MF_MT_MPEG2_PROFILE, 77); // H.264 Main Profile

            int hrOut = mft.SetOutputType(0, outType, 0);
            if (hrOut < 0)
            {
                outType.SetUINT32(MfCodecGuids.MF_MT_MPEG2_PROFILE, 66);
                hrOut = mft.SetOutputType(0, outType, 0);
                if (hrOut < 0) { errs.Add($"{tag}.SetOut=0x{hrOut:X8}"); return null; }
            }

            if (MfCodecGuids.MFCreateMediaType(out inType) < 0 || inType is null) return null;
            inType.SetGUID(MfCodecGuids.MF_MT_MAJOR_TYPE, MfCodecGuids.MFMediaType_Video);
            inType.SetGUID(MfCodecGuids.MF_MT_SUBTYPE, MfCodecGuids.MFVideoFormat_NV12);
            inType.SetUINT32(MfCodecGuids.MF_MT_INTERLACE_MODE, 2);
            inType.SetUINT64(MfCodecGuids.MF_MT_FRAME_SIZE, MfCodecGuids.PackU64((uint)width, (uint)height));
            inType.SetUINT64(MfCodecGuids.MF_MT_FRAME_RATE, MfCodecGuids.PackU64((uint)fps, 1));
            inType.SetUINT64(MfCodecGuids.MF_MT_PIXEL_ASPECT_RATIO, MfCodecGuids.PackU64(1, 1));
            inType.SetUINT32(MfCodecGuids.MF_MT_DEFAULT_STRIDE, (uint)width);

            int hrIn = mft.SetInputType(0, inType, 0);
            if (hrIn < 0) { errs.Add($"{tag}.SetIn=0x{hrIn:X8}"); return null; }

            int hrInfo = mft.GetOutputStreamInfo(0, out var outInfo);
            if (hrInfo < 0) { errs.Add($"{tag}.OutInfo=0x{hrInfo:X8}"); return null; }

            bool provides = (outInfo.dwFlags & (MfCodecGuids.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MfCodecGuids.MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;

            mft.ProcessMessage(MfCodecGuids.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero);
            mft.ProcessMessage(MfCodecGuids.MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);

            return new MfH264StreamEncoder(mft, activate, isAsync, isHardware, provides, outInfo.cbSize, width, height, fps, bitrate);
        }
        finally
        {
            MfCodecGuids.ReleaseCom(inType);
            MfCodecGuids.ReleaseCom(outType);
            MfCodecGuids.ReleaseCom(attrs);
        }
    }

    private bool RunSelfTest(List<string> errs)
    {
        try
        {
            var probeBgra = new byte[Width * Height * 4];
            for (int i = 0; i < Math.Min(probeBgra.Length, 4096); i += 4)
            {
                probeBgra[i] = 48; probeBgra[i + 1] = 128; probeBgra[i + 2] = 220; probeBgra[i + 3] = 255;
            }
            for (int attempt = 0; attempt < 8; attempt++)
            {
                byte[]? nal = EncodeBgraFrame(probeBgra, Width * 4, forceKeyFrame: attempt == 0, out _);
                if (nal is { Length: > 8 })
                    return true;
            }
            errs.Add($"{(IsHardware ? "HW" : "SW")}.SelfTestNoOutput(async={_isAsync},prov={_mftProvidesOutput})");
            return false;
        }
        catch (Exception ex)
        {
            errs.Add($"{(IsHardware ? "HW" : "SW")}.SelfTestEx={ex}");
            return false;
        }
    }

    public void UpdateBitrate(uint bitrateBps)
    {
        if (_disposed || _codecApi is null) return;
        uint clamped = Math.Max(1_500_000U, Math.Min(25_000_000U, bitrateBps));
        if (Math.Abs((long)clamped - CurrentBitrate) < 250_000) return;
        var v = MfCodecGuids.VARIANT.FromUInt32(clamped);
        if (_codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncCommonMeanBitRate, ref v) >= 0)
            CurrentBitrate = clamped;
    }

    public byte[]? EncodeBgraFrame(byte[] bgra, int bgraStride, bool forceKeyFrame, out bool isKeyFrame)
    {
        isKeyFrame = false;
        if (_disposed) return null;

        PixelColorConverter.BgraToNv12(bgra, Width, Height, bgraStride, _nv12Buffer);

        if (forceKeyFrame && _codecApi is not null)
        {
            var vOne = MfCodecGuids.VARIANT.FromUInt32(1);
            _codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncVideoForceKeyFrame, ref vOne);
        }

        if (_isAsync && _eventGen is not null)
            return EncodeAsyncSample(out isKeyFrame);

        return EncodeSyncSample(out isKeyFrame);
    }

    private byte[]? EncodeSyncSample(out bool isKeyFrame)
    {
        isKeyFrame = false;
        if (!FeedInputSample()) return null;
        return PullOutputSample(out isKeyFrame);
    }

    private byte[]? EncodeAsyncSample(out bool isKeyFrame)
    {
        isKeyFrame = false;
        if (_eventGen is null) return null;

        bool inputSent = false;
        if (_pendingNeedInputCount > 0)
        {
            _pendingNeedInputCount--;
            if (!FeedInputSample()) return null;
            inputSent = true;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 120)
        {
            int hrEv = _eventGen.GetEvent(MfCodecGuids.MF_EVENT_FLAG_NO_WAIT, out var ev);
            if (hrEv == MfCodecGuids.MF_E_NO_EVENTS_AVAILABLE)
            {
                Thread.Sleep(1);
                continue;
            }
            if (hrEv < 0 || ev is null)
                break;

            try
            {
                if (ev.GetType(out uint evType) < 0) continue;
                if (evType == MfCodecGuids.METransformNeedInput)
                {
                    if (!inputSent)
                    {
                        if (!FeedInputSample()) return null;
                        inputSent = true;
                    }
                    else
                    {
                        // Hardware MFT wants another frame before emitting output; save the token so next call feeds immediately!
                        _pendingNeedInputCount++;
                        return null;
                    }
                }
                else if (evType == MfCodecGuids.METransformHaveOutput)
                {
                    byte[]? data = PullOutputSample(out isKeyFrame);
                    if (data is { Length: > 0 }) return data;
                }
            }
            finally
            {
                MfCodecGuids.ReleaseCom(ev);
            }
        }
        return null;
    }

    private bool FeedInputSample()
    {
        MfCodecGuids.IMFMediaBuffer? buf = null;
        MfCodecGuids.IMFSample? sample = null;
        try
        {
            if (MfCodecGuids.MFCreateMemoryBuffer((uint)_nv12Buffer.Length, out buf) < 0 || buf is null) return false;
            if (buf.Lock(out IntPtr ptr, out _, out _) < 0) return false;
            try { Marshal.Copy(_nv12Buffer, 0, ptr, _nv12Buffer.Length); }
            finally { buf.Unlock(); }
            buf.SetCurrentLength((uint)_nv12Buffer.Length);

            if (MfCodecGuids.MFCreateSample(out sample) < 0 || sample is null) return false;
            sample.AddBuffer(buf);
            sample.SetSampleTime(_sampleTime100Ns);
            sample.SetSampleDuration(_frameDuration100Ns);
            _sampleTime100Ns += _frameDuration100Ns;

            int hr = _mft.ProcessInput(0, sample, 0);
            return hr >= 0;
        }
        finally
        {
            MfCodecGuids.ReleaseCom(sample);
            MfCodecGuids.ReleaseCom(buf);
        }
    }

    private byte[]? PullOutputSample(out bool isKeyFrame)
    {
        isKeyFrame = false;
        MfCodecGuids.IMFSample? allocSample = null;
        MfCodecGuids.IMFMediaBuffer? allocBuf = null;
        IntPtr allocSamplePtr = IntPtr.Zero;

        try
        {
            var outBuf = new MfCodecGuids.MFT_OUTPUT_DATA_BUFFER { dwStreamID = 0 };

            if (!_mftProvidesOutput)
            {
                if (MfCodecGuids.MFCreateSample(out allocSample) < 0 || allocSample is null) return null;
                if (MfCodecGuids.MFCreateMemoryBuffer(_outputBufSize, out allocBuf) < 0 || allocBuf is null) return null;
                allocSample.AddBuffer(allocBuf);
                allocSamplePtr = Marshal.GetIUnknownForObject(allocSample);
                outBuf.pSample = allocSamplePtr;
            }

            int hr = _mft.ProcessOutput(0, 1, ref outBuf, out _);
            if (outBuf.pEvents != IntPtr.Zero)
                MfCodecGuids.ReleasePtr(ref outBuf.pEvents);

            if (hr == MfCodecGuids.MF_E_TRANSFORM_NEED_MORE_INPUT || hr < 0)
                return null;

            IntPtr resultSamplePtr = outBuf.pSample;
            if (resultSamplePtr == IntPtr.Zero) return null;

            var outSample = (MfCodecGuids.IMFSample)Marshal.GetObjectForIUnknown(resultSamplePtr);
            MfCodecGuids.IMFMediaBuffer? contiguous = null;
            try
            {
                if (outSample.GetUINT32(MfCodecGuids.MFSampleExtension_CleanPoint, out uint clean) >= 0 && clean != 0)
                    isKeyFrame = true;

                if (outSample.ConvertToContiguousBuffer(out contiguous) < 0 || contiguous is null)
                    return null;

                if (contiguous.Lock(out IntPtr dataPtr, out _, out uint curLen) < 0 || curLen == 0)
                    return null;
                try
                {
                    var bytes = new byte[curLen];
                    Marshal.Copy(dataPtr, bytes, 0, (int)curLen);
                    if (!isKeyFrame) isKeyFrame = ContainsIdrNal(bytes);
                    return bytes;
                }
                finally
                {
                    contiguous.Unlock();
                }
            }
            finally
            {
                MfCodecGuids.ReleaseCom(contiguous);
                MfCodecGuids.ReleaseCom(outSample);
                if (_mftProvidesOutput && resultSamplePtr != IntPtr.Zero)
                    MfCodecGuids.ReleasePtr(ref resultSamplePtr);
            }
        }
        finally
        {
            if (allocSamplePtr != IntPtr.Zero) MfCodecGuids.ReleasePtr(ref allocSamplePtr);
            MfCodecGuids.ReleaseCom(allocBuf);
            MfCodecGuids.ReleaseCom(allocSample);
        }
    }

    internal static bool ContainsIdrNal(byte[] annexB)
    {
        for (int i = 0; i + 4 < annexB.Length; i++)
        {
            if (annexB[i] == 0 && annexB[i + 1] == 0)
            {
                int nalIdx = -1;
                if (annexB[i + 2] == 1) nalIdx = i + 3;
                else if (annexB[i + 2] == 0 && annexB[i + 3] == 1) nalIdx = i + 4;
                if (nalIdx > 0 && nalIdx < annexB.Length)
                {
                    int nalType = annexB[nalIdx] & 0x1F;
                    if (nalType == 5 || nalType == 7) return true; // IDR or SPS
                }
            }
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _mft.ProcessMessage(MfCodecGuids.MFT_MESSAGE_COMMAND_FLUSH, IntPtr.Zero); } catch { }
        MfCodecGuids.ReleaseCom(_mft);
        if (_activate is not null)
        {
            try { _activate.ShutdownObject(); } catch { }
            MfCodecGuids.ReleaseCom(_activate);
        }
        if (_mfStarted)
        {
            _mfStarted = false;
            try { MfCodecGuids.MFShutdown(); } catch { }
        }
    }
}

/// <summary>
/// Zero-dependency Windows native Media Foundation low-latency H.264 stream decoder (CMSH264DecoderMFT).
/// Supports dynamic resolution changes (MF_E_TRANSFORM_STREAM_CHANGE) and macroblock-padded NV12 surfaces (e.g. 1080 -> 1088).
/// </summary>
public sealed unsafe class MfH264StreamDecoder : IDisposable
{
    private readonly MfCodecGuids.IMFTransform _mft;
    private bool _mftProvidesOutput;
    private uint _outputBufSize;
    private int _codedWidth;
    private int _codedHeight;
    private int _outputStride;
    private bool _mfStarted;
    private bool _disposed;
    private long _sampleTime100Ns;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public static string? LastCreateError { get; private set; }

    private MfH264StreamDecoder(MfCodecGuids.IMFTransform mft, int width, int height)
    {
        _mft = mft;
        Width = width;
        Height = height;
        _codedWidth = width;
        _codedHeight = height;
        _outputStride = width;
        _mfStarted = true;
    }

    public static MfH264StreamDecoder? TryCreate(int width, int height)
    {
        if (MfCodecGuids.MFStartup(MfCodecGuids.MF_VERSION, MfCodecGuids.MFSTARTUP_NOSOCKET) < 0)
            return null;

        IntPtr mftPtr = IntPtr.Zero;
        bool transferred = false;
        try
        {
            const uint CLSCTX_INPROC_SERVER = 1;
            if (MfCodecGuids.CoCreateInstance(MfCodecGuids.CLSID_CMSH264DecoderMFT, IntPtr.Zero, CLSCTX_INPROC_SERVER, MfCodecGuids.IID_IMFTransform, out mftPtr) < 0 || mftPtr == IntPtr.Zero)
                return null;

            var mft = (MfCodecGuids.IMFTransform)Marshal.GetObjectForIUnknown(mftPtr);
            MfCodecGuids.ReleasePtr(ref mftPtr);

            var dec = new MfH264StreamDecoder(mft, Math.Max(64, width), Math.Max(64, height));
            transferred = true; // dec now owns MFStartup refcount
            if (dec.Configure(width, height))
                return dec;
            dec.Dispose();
            return null;
        }
        catch (Exception ex)
        {
            LastCreateError = "Exception: " + ex.Message;
            MfCodecGuids.ReleasePtr(ref mftPtr);
            return null;
        }
        finally
        {
            if (!transferred) { try { MfCodecGuids.MFShutdown(); } catch { } }
        }
    }

    private bool Configure(int width, int height)
    {
        MfCodecGuids.IMFAttributes? attrs = null;
        MfCodecGuids.IMFMediaType? inType = null;
        try
        {
            if (_mft.GetAttributes(out attrs) >= 0 && attrs is not null)
                attrs.SetUINT32(MfCodecGuids.MF_LOW_LATENCY, 1);

            if (_mft is MfCodecGuids.ICodecAPI codecApi)
            {
                var vTrue = MfCodecGuids.VARIANT.FromBool(true);
                codecApi.SetValue(MfCodecGuids.CODECAPI_AVLowLatencyMode, ref vTrue);
            }

            if (MfCodecGuids.MFCreateMediaType(out inType) < 0 || inType is null) { LastCreateError = "MFCreateMediaType"; return false; }
            inType.SetGUID(MfCodecGuids.MF_MT_MAJOR_TYPE, MfCodecGuids.MFMediaType_Video);
            inType.SetGUID(MfCodecGuids.MF_MT_SUBTYPE, MfCodecGuids.MFVideoFormat_H264);
            inType.SetUINT32(MfCodecGuids.MF_MT_INTERLACE_MODE, 2);
            inType.SetUINT64(MfCodecGuids.MF_MT_FRAME_SIZE, MfCodecGuids.PackU64((uint)width, (uint)height));
            inType.SetUINT64(MfCodecGuids.MF_MT_FRAME_RATE, MfCodecGuids.PackU64(30, 1));
            inType.SetUINT64(MfCodecGuids.MF_MT_PIXEL_ASPECT_RATIO, MfCodecGuids.PackU64(1, 1));

            int hrIn = _mft.SetInputType(0, inType, 0);
            if (hrIn < 0)
            {
                LastCreateError = $"SetInputType hr=0x{hrIn:X8}";
                return false;
            }

            if (!NegotiateNv12OutputType())
                return false;

            _mft.ProcessMessage(MfCodecGuids.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero);
            _mft.ProcessMessage(MfCodecGuids.MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);
            return true;
        }
        finally
        {
            MfCodecGuids.ReleaseCom(inType);
            MfCodecGuids.ReleaseCom(attrs);
        }
    }

    private bool NegotiateNv12OutputType()
    {
        int lastHr = 0;
        for (uint idx = 0; idx < 32; idx++)
        {
            int hrGet = _mft.GetOutputAvailableType(0, idx, out var cand);
            if (hrGet < 0 || cand is null)
            {
                lastHr = hrGet;
                break;
            }
            try
            {
                if (cand.GetGUID(MfCodecGuids.MF_MT_SUBTYPE, out var sub) >= 0 && sub == MfCodecGuids.MFVideoFormat_NV12)
                {
                    int hrSet = _mft.SetOutputType(0, cand, 0);
                    if (hrSet >= 0)
                    {
                        RefreshOutputMetrics(cand);
                        return true;
                    }
                    lastHr = hrSet;
                }
            }
            finally
            {
                MfCodecGuids.ReleaseCom(cand);
            }
        }
        LastCreateError = $"NegotiateNv12OutputType failed lastHr=0x{lastHr:X8}";
        return false;
    }

    private void RefreshOutputMetrics(MfCodecGuids.IMFMediaType type)
    {
        if (type.GetUINT64(MfCodecGuids.MF_MT_FRAME_SIZE, out ulong packed) >= 0)
        {
            MfCodecGuids.UnpackU64(packed, out uint cw, out uint ch);
            if (cw > 0 && ch > 0)
            {
                _codedWidth = (int)cw;
                _codedHeight = (int)ch;
            }
        }
        if (type.GetUINT32(MfCodecGuids.MF_MT_DEFAULT_STRIDE, out uint stride) >= 0 && stride > 0)
            _outputStride = (int)stride;
        else
            _outputStride = _codedWidth;

        if (_mft.GetOutputStreamInfo(0, out var info) >= 0)
        {
            _mftProvidesOutput = (info.dwFlags & (MfCodecGuids.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MfCodecGuids.MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
            _outputBufSize = Math.Max(info.cbSize, (uint)(_outputStride * _codedHeight * 3 / 2));
        }
    }

    public bool DecodeFrame(byte[] annexB, int visibleWidth, int visibleHeight, byte[] dstBgra, int dstBgraStride)
    {
        if (_disposed || annexB is null || annexB.Length == 0) return false;
        Width = visibleWidth;
        Height = visibleHeight;

        MfCodecGuids.IMFMediaBuffer? inBuf = null;
        MfCodecGuids.IMFSample? inSample = null;
        try
        {
            if (MfCodecGuids.MFCreateMemoryBuffer((uint)annexB.Length, out inBuf) < 0 || inBuf is null) return false;
            if (inBuf.Lock(out IntPtr ptr, out _, out _) < 0) return false;
            try { Marshal.Copy(annexB, 0, ptr, annexB.Length); }
            finally { inBuf.Unlock(); }
            inBuf.SetCurrentLength((uint)annexB.Length);

            if (MfCodecGuids.MFCreateSample(out inSample) < 0 || inSample is null) return false;
            inSample.AddBuffer(inBuf);
            inSample.SetSampleTime(_sampleTime100Ns);
            _sampleTime100Ns += 166_667;

            int hrIn = _mft.ProcessInput(0, inSample, 0);
            if (hrIn == MfCodecGuids.MF_E_NOTACCEPTING)
            {
                // Drain pending output then retry input once
                TryPullDecodedFrame(visibleWidth, visibleHeight, dstBgra, dstBgraStride);
                hrIn = _mft.ProcessInput(0, inSample, 0);
            }
            if (hrIn < 0) return false;
        }
        finally
        {
            MfCodecGuids.ReleaseCom(inSample);
            MfCodecGuids.ReleaseCom(inBuf);
        }

        // Pull output (handling stream format change seamlessly)
        for (int attempt = 0; attempt < 4; attempt++)
        {
            int state = TryPullDecodedFrame(visibleWidth, visibleHeight, dstBgra, dstBgraStride);
            if (state == 1) return true;
            if (state == 0) return false;
            // state == 2 means stream change was negotiated -> retry ProcessOutput immediately
        }
        return false;
    }

    private int TryPullDecodedFrame(int visibleWidth, int visibleHeight, byte[] dstBgra, int dstBgraStride)
    {
        MfCodecGuids.IMFSample? allocSample = null;
        MfCodecGuids.IMFMediaBuffer? allocBuf = null;
        IntPtr allocPtr = IntPtr.Zero;

        try
        {
            var outBuf = new MfCodecGuids.MFT_OUTPUT_DATA_BUFFER { dwStreamID = 0 };

            if (!_mftProvidesOutput)
            {
                if (MfCodecGuids.MFCreateSample(out allocSample) < 0 || allocSample is null) return 0;
                uint sz = Math.Max(_outputBufSize, (uint)(Math.Max(_outputStride, visibleWidth) * Math.Max(_codedHeight, visibleHeight) * 3 / 2));
                if (MfCodecGuids.MFCreateMemoryBuffer(sz, out allocBuf) < 0 || allocBuf is null) return 0;
                allocSample.AddBuffer(allocBuf);
                allocPtr = Marshal.GetIUnknownForObject(allocSample);
                outBuf.pSample = allocPtr;
            }

            int hr = _mft.ProcessOutput(0, 1, ref outBuf, out _);
            if (outBuf.pEvents != IntPtr.Zero)
                MfCodecGuids.ReleasePtr(ref outBuf.pEvents);

            if (hr == MfCodecGuids.MF_E_TRANSFORM_STREAM_CHANGE)
            {
                NegotiateNv12OutputType();
                return 2;
            }
            if (hr == MfCodecGuids.MF_E_TRANSFORM_NEED_MORE_INPUT || hr < 0)
                return 0;

            IntPtr samplePtr = outBuf.pSample;
            if (samplePtr == IntPtr.Zero) return 0;

            var sample = (MfCodecGuids.IMFSample)Marshal.GetObjectForIUnknown(samplePtr);
            MfCodecGuids.IMFMediaBuffer? contiguous = null;
            try
            {
                if (sample.ConvertToContiguousBuffer(out contiguous) < 0 || contiguous is null)
                    return 0;
                if (contiguous.Lock(out IntPtr pData, out _, out uint curLen) < 0 || curLen == 0)
                    return 0;
                try
                {
                    int stride = Math.Max(_outputStride, visibleWidth);
                    int planeH = _codedHeight;
                    if (stride > 0 && curLen > 0)
                    {
                        int inferredH = (int)((curLen * 2) / (uint)(stride * 3));
                        if (inferredH >= visibleHeight) planeH = inferredH;
                    }
                    int uvOffset = stride * Math.Max(planeH, visibleHeight);
                    if (uvOffset + stride * (visibleHeight / 2) > curLen)
                        uvOffset = stride * visibleHeight;

                    fixed (byte* pDst = dstBgra)
                        PixelColorConverter.Nv12PtrToBgraPtr((byte*)pData, visibleWidth, visibleHeight, stride, uvOffset, pDst, dstBgraStride);

                    return 1;
                }
                finally
                {
                    contiguous.Unlock();
                }
            }
            finally
            {
                MfCodecGuids.ReleaseCom(contiguous);
                MfCodecGuids.ReleaseCom(sample);
                if (_mftProvidesOutput && samplePtr != IntPtr.Zero)
                    MfCodecGuids.ReleasePtr(ref samplePtr);
            }
        }
        finally
        {
            if (allocPtr != IntPtr.Zero) MfCodecGuids.ReleasePtr(ref allocPtr);
            MfCodecGuids.ReleaseCom(allocBuf);
            MfCodecGuids.ReleaseCom(allocSample);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _mft.ProcessMessage(MfCodecGuids.MFT_MESSAGE_COMMAND_FLUSH, IntPtr.Zero); } catch { }
        MfCodecGuids.ReleaseCom(_mft);
        if (_mfStarted)
        {
            _mfStarted = false;
            try { MfCodecGuids.MFShutdown(); } catch { }
        }
    }
}
