using System.Diagnostics;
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
    public const int MFT_MESSAGE_SET_D3D_MANAGER = 0x00000002;
    public const int MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
    public const int MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;

    public const uint MF_EVENT_FLAG_NO_WAIT = 0x00000001;
    public const uint MFASYNC_CALLBACK_QUEUE_MULTITHREADED = 0x00000005;
    // Correct Media Foundation MediaEventType enum values (mfobjects.h):
    // METransformUnknown = 600, METransformNeedInput = 601, METransformHaveOutput = 602, METransformDrainComplete = 603
    public const uint METransformNeedInput = 601;
    public const uint METransformHaveOutput = 602;
    public const uint METransformDrainComplete = 603;

    public const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    public const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
    public const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B5);
    public const int MF_E_NO_EVENTS_AVAILABLE = unchecked((int)0xC00D3E80);

    public const uint MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x00000100;
    public const uint MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES = 0x00000200;

    public const int D3D_DRIVER_TYPE_HARDWARE = 1;
    public const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    public const uint D3D11_CREATE_DEVICE_VIDEO_SUPPORT = 0x800;
    public const uint D3D11_SDK_VERSION = 7;

    public static readonly Guid MFT_CATEGORY_VIDEO_ENCODER = new("f79eac7d-e545-4387-bdee-d647d7bde42a");
    public static readonly Guid CLSID_CMSH264EncoderMFT = new("6ca50344-051a-4ded-9779-a43305165e35");
    public static readonly Guid CLSID_CMSH264DecoderMFT = new("62ce7e72-4c71-4d20-b15d-452831a87d9d");
    public static readonly Guid IID_IMFTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    public static readonly Guid IID_ID3D10Multithread = new("9B7E4E00-342C-4106-A19F-4F2704F689F0");
    public static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    public static readonly Guid IID_ID3D11VideoDevice = new("10EC4D5B-975A-4689-B9E4-D0AAC30FE333");
    public static readonly Guid IID_ID3D11VideoContext1 = new("A7F026DA-A5F8-4487-A564-15E34357651E");
    public static readonly Guid IID_IMFDXGIBuffer = new("e7174cfa-1c9e-48b1-8866-626226bfc258");
    public static readonly Guid MF_SA_D3D11_AWARE = new("206b4fc8-fcf9-4c51-afe3-9764369e33a0");
    public static readonly Guid MFT_FRIENDLY_NAME_Attribute = new("314ffbae-5b41-4c95-9c19-4e7d586face3");

    public static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    public static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    public static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    public static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    public static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    public static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    public static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    public static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    public static readonly Guid MF_MT_MPEG2_PROFILE = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    public static readonly Guid MF_MT_YUV_MATRIX = new("3e23d450-2c75-4d25-a00e-b91670d12327");
    public static readonly Guid MF_MT_VIDEO_NOMINAL_RANGE = new("c21b8ee5-b956-4071-8daf-325edf5cab11");
    public static readonly Guid MF_MT_VIDEO_PRIMARIES = new("dbfbe4d7-0740-4ee0-8192-850ab0e21935");
    public static readonly Guid MF_MT_TRANSFER_FUNCTION = new("5fb0fce9-be5c-4935-a811-ec838f8eed93");
    public static readonly Guid MF_MT_MINIMUM_DISPLAY_APERTURE = new("d7388766-18fe-48c6-a177-ee894867c8c4");
    public static readonly Guid MF_MT_GEOMETRIC_APERTURE = new("66758743-7e5f-400d-980a-aa8596c85696");
    public static readonly Guid MF_MT_MPEG_SEQUENCE_HEADER = new("aa0e8d20-169a-4983-b06a-c9c43b77149e");

    public static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    public static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
    public static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");

    public static readonly Guid MF_TRANSFORM_ASYNC = new("f81a699a-649a-497d-8c73-29f8fed6ad7a");
    public static readonly Guid MF_TRANSFORM_ASYNC_UNLOCK = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");
    public static readonly Guid MF_LOW_LATENCY = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");

    public static readonly Guid CODECAPI_AVLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid CODECAPI_AVEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid CODECAPI_AVEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    public static readonly Guid CODECAPI_AVEncCommonMaxBitRate = new("9651eae4-39b9-4ebf-85ef-d7f444ec7465");
    public static readonly Guid CODECAPI_AVEncCommonQuality = new("fcbf57a3-7ea5-4b0c-9644-69b40c39c391");
    public static readonly Guid CODECAPI_AVEncCommonBufferSize = new("0db96574-b6a4-4c8b-8106-3773de0310cd");
    public static readonly Guid CODECAPI_AVEncMPVGOPSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    public static readonly Guid CODECAPI_AVEncMPVDefaultBPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    public static readonly Guid CODECAPI_AVEncH264CABACEnable = new("ee6cad62-d305-4248-a50e-e1b255f7caf8");
    public static readonly Guid CODECAPI_AVEncCommonQualityVsSpeed = new("98332df8-03cd-476b-89fa-3f9e442dec9f");
    public static readonly Guid CODECAPI_AVEncVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
    public static readonly Guid CODECAPI_AVDecNumWorkerThreads = new("9561c3e8-ea9e-4435-9b1e-a93e691894d8");
    public static readonly Guid CODECAPI_AVDecDisableVideoPostProcessing = new("f8749193-667a-4f2c-a9e8-5d4af924f08f");
    public static readonly Guid CODECAPI_AVDecVideoAcceleration_H264 = new("f7db8a2f-4f48-4ee8-ae31-8b6ebe558ae2");
    public static readonly Guid D3D11_DECODER_PROFILE_H264_VLD_NOFGT = new("1b81be68-a0c7-11d3-b984-00c04f2e73c5");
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
    public static extern int MFCreateDXGISurfaceBuffer(
        in Guid riid,
        IntPtr punkSurface,
        uint uSubresourceIndex,
        [MarshalAs(UnmanagedType.Bool)] bool fBottomUpWhenLinear,
        out IMFMediaBuffer ppBuffer);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateDXGIDeviceManager(out uint resetToken, out IntPtr ppDeviceManager);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    public static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        int driverType,
        IntPtr software,
        uint flags,
        IntPtr pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out IntPtr ppDevice,
        out uint pFeatureLevel,
        out IntPtr ppImmediateContext);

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

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("eb533d5d-2db6-40f8-97a9-494692014f07")]
    public interface IMFDXGIDeviceManager
    {
        [PreserveSig] int CloseDeviceHandle(IntPtr hDevice);
        [PreserveSig] int GetVideoService(IntPtr hDevice, in Guid riid, out IntPtr ppService);
        [PreserveSig] int LockDevice(IntPtr hDevice, in Guid riid, out IntPtr ppUnkDevice, [MarshalAs(UnmanagedType.Bool)] bool fBlock);
        [PreserveSig] int OpenDeviceHandle(out IntPtr phDevice);
        [PreserveSig] int ResetDevice(IntPtr pUnkDevice, uint resetToken);
        [PreserveSig] int TestDevice(IntPtr hDevice);
        [PreserveSig] int UnlockDevice(IntPtr hDevice, [MarshalAs(UnmanagedType.Bool)] bool fSaveState);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("9B7E4E00-342C-4106-A19F-4F2704F689F0")]
    public interface ID3D10Multithread
    {
        void Enter();
        void Leave();
        [PreserveSig] [return: MarshalAs(UnmanagedType.Bool)] bool SetMultithreadProtected([MarshalAs(UnmanagedType.Bool)] bool bMTProtect);
        [PreserveSig] [return: MarshalAs(UnmanagedType.Bool)] bool GetMultithreadProtected();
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

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("a27003cf-2354-4f2a-8d6a-ab7cff15437e")]
    public interface IMFAsyncCallback
    {
        [PreserveSig] int GetParameters(out uint pdwFlags, out uint pdwQueue);
        [PreserveSig] int Invoke(IntPtr pAsyncResult);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2CD0BD52-BCD5-4B89-B62C-EADC0C031E7D")]
    public interface IMFMediaEventGenerator
    {
        [PreserveSig] int GetEvent(uint dwFlags, out IMFMediaEvent ppEvent);
        [PreserveSig] int BeginGetEvent([MarshalAs(UnmanagedType.Interface)] IMFAsyncCallback pCallback, IntPtr punkState);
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
/// Owns a hardware D3D11 device + IMFDXGIDeviceManager passed to hardware H.264 MFTs
/// (Intel QSV, NVIDIA NVENC, AMD AMF) via MFT_MESSAGE_SET_D3D_MANAGER.
/// </summary>
internal sealed class MfD3d11DeviceManagerHandle : IDisposable
{
    private IntPtr _d3dDevice;
    private IntPtr _d3dContext;
    private IntPtr _dxgiManagerPtr;
    private MfCodecGuids.IMFDXGIDeviceManager? _dxgiManager;
    private bool _disposed;

    public IntPtr DeviceManagerPointer => _dxgiManagerPtr;
    public IntPtr D3D11Device => _d3dDevice;
    public IntPtr D3D11Context => _d3dContext;

    private MfD3d11DeviceManagerHandle(
        IntPtr d3dDevice,
        IntPtr d3dContext,
        IntPtr dxgiManagerPtr,
        MfCodecGuids.IMFDXGIDeviceManager dxgiManager)
    {
        _d3dDevice = d3dDevice;
        _d3dContext = d3dContext;
        _dxgiManagerPtr = dxgiManagerPtr;
        _dxgiManager = dxgiManager;
    }

    public static MfD3d11DeviceManagerHandle? TryCreateFromExistingDevice(IntPtr existingD3dDevice, IntPtr existingD3dContext)
    {
        if (existingD3dDevice == IntPtr.Zero || existingD3dContext == IntPtr.Zero)
            return null;

        IntPtr dev = IntPtr.Zero;
        IntPtr ctx = IntPtr.Zero;
        IntPtr dmPtr = IntPtr.Zero;
        MfCodecGuids.IMFDXGIDeviceManager? dm = null;
        try
        {
            Marshal.AddRef(existingD3dDevice);
            dev = existingD3dDevice;
            Marshal.AddRef(existingD3dContext);
            ctx = existingD3dContext;

            Guid mtGuid = MfCodecGuids.IID_ID3D10Multithread;
            if (Marshal.QueryInterface(dev, ref mtGuid, out IntPtr mtPtr) >= 0 && mtPtr != IntPtr.Zero)
            {
                var mt = (MfCodecGuids.ID3D10Multithread)Marshal.GetObjectForIUnknown(mtPtr);
                try { mt.SetMultithreadProtected(true); }
                finally
                {
                    MfCodecGuids.ReleaseCom(mt);
                    MfCodecGuids.ReleasePtr(ref mtPtr);
                }
            }

            if (MfCodecGuids.MFCreateDXGIDeviceManager(out uint resetToken, out dmPtr) < 0 || dmPtr == IntPtr.Zero)
                return null;

            dm = (MfCodecGuids.IMFDXGIDeviceManager)Marshal.GetObjectForIUnknown(dmPtr);
            if (dm.ResetDevice(dev, resetToken) < 0)
                return null;

            var handle = new MfD3d11DeviceManagerHandle(dev, ctx, dmPtr, dm);
            dev = ctx = dmPtr = IntPtr.Zero;
            dm = null;
            return handle;
        }
        catch
        {
            return null;
        }
        finally
        {
            MfCodecGuids.ReleaseCom(dm);
            MfCodecGuids.ReleasePtr(ref dmPtr);
            MfCodecGuids.ReleasePtr(ref ctx);
            MfCodecGuids.ReleasePtr(ref dev);
        }
    }

    public static MfD3d11DeviceManagerHandle? TryCreate()
    {
        IntPtr dev = IntPtr.Zero;
        IntPtr ctx = IntPtr.Zero;
        IntPtr dmPtr = IntPtr.Zero;
        MfCodecGuids.IMFDXGIDeviceManager? dm = null;
        try
        {
            uint flags = MfCodecGuids.D3D11_CREATE_DEVICE_VIDEO_SUPPORT | MfCodecGuids.D3D11_CREATE_DEVICE_BGRA_SUPPORT;
            int hrDev = MfCodecGuids.D3D11CreateDevice(
                IntPtr.Zero,
                MfCodecGuids.D3D_DRIVER_TYPE_HARDWARE,
                IntPtr.Zero,
                flags,
                IntPtr.Zero,
                0,
                MfCodecGuids.D3D11_SDK_VERSION,
                out dev,
                out _,
                out ctx);
            if (hrDev < 0 || dev == IntPtr.Zero) return null;

            // Hardware MFTs access the D3D11 device across background threads — enable multithread protection!
            Guid mtGuid = MfCodecGuids.IID_ID3D10Multithread;
            if (Marshal.QueryInterface(dev, ref mtGuid, out IntPtr mtPtr) >= 0 && mtPtr != IntPtr.Zero)
            {
                var mt = (MfCodecGuids.ID3D10Multithread)Marshal.GetObjectForIUnknown(mtPtr);
                try { mt.SetMultithreadProtected(true); }
                finally
                {
                    MfCodecGuids.ReleaseCom(mt);
                    MfCodecGuids.ReleasePtr(ref mtPtr);
                }
            }

            if (MfCodecGuids.MFCreateDXGIDeviceManager(out uint resetToken, out dmPtr) < 0 || dmPtr == IntPtr.Zero)
                return null;

            dm = (MfCodecGuids.IMFDXGIDeviceManager)Marshal.GetObjectForIUnknown(dmPtr);
            if (dm.ResetDevice(dev, resetToken) < 0)
                return null;

            var handle = new MfD3d11DeviceManagerHandle(dev, ctx, dmPtr, dm);
            dev = ctx = dmPtr = IntPtr.Zero;
            dm = null;
            return handle;
        }
        catch
        {
            return null;
        }
        finally
        {
            MfCodecGuids.ReleaseCom(dm);
            MfCodecGuids.ReleasePtr(ref dmPtr);
            MfCodecGuids.ReleasePtr(ref ctx);
            MfCodecGuids.ReleasePtr(ref dev);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        MfCodecGuids.ReleaseCom(_dxgiManager);
        _dxgiManager = null;
        MfCodecGuids.ReleasePtr(ref _dxgiManagerPtr);
        MfCodecGuids.ReleasePtr(ref _d3dContext);
        MfCodecGuids.ReleasePtr(ref _d3dDevice);
    }
}

/// <summary>
/// Thread-safe 4-slot GPU-only BGRA8 -> NV12 ring converter using D3D11 VideoProcessorBlt (~0.23 ms at 3440x1440).
/// Flushes GPU commands immediately so DXGI ReleaseFrame() and concurrent HW H.264 reads never race.
/// </summary>
internal sealed unsafe class D3d11BgraToNv12Converter : IDisposable
{
    public const int RingSize = 4;
    private const uint D3D11_USAGE_DEFAULT = 0;
    private const uint D3D11_BIND_RENDER_TARGET = 0x20;
    private const uint DXGI_FORMAT_R16G16B16A16_FLOAT = 10;
    private const uint DXGI_FORMAT_R10G10B10A2_UNORM = 24;
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM_SRGB = 91;
    private const uint DXGI_FORMAT_NV12 = 103;

    [StructLayout(LayoutKind.Sequential)] private struct DXGI_SAMPLE_DESC { public uint Count, Quality; }
    [StructLayout(LayoutKind.Sequential)] private struct DXGI_RATIONAL { public uint Num, Den; }
    [StructLayout(LayoutKind.Sequential)] private struct D3D11_TEXTURE2D_DESC { public uint Width, Height, MipLevels, ArraySize, Format; public DXGI_SAMPLE_DESC SampleDesc; public uint Usage, BindFlags, CPUAccessFlags, MiscFlags; }
    [StructLayout(LayoutKind.Sequential)] private struct D3D11_VIDEO_PROCESSOR_CONTENT_DESC { public uint InputFrameFormat; public DXGI_RATIONAL InputFrameRate; public uint InputWidth, InputHeight; public DXGI_RATIONAL OutputFrameRate; public uint OutputWidth, OutputHeight; public uint Usage; }
    [StructLayout(LayoutKind.Sequential)] private struct D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC { public uint FourCC, ViewDimension, MipSlice, ArraySlice; }
    [StructLayout(LayoutKind.Sequential)] private struct D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC { public uint ViewDimension, MipSlice, FirstArraySlice, ArraySize; }
    [StructLayout(LayoutKind.Sequential)] private struct D3D11_VIDEO_PROCESSOR_STREAM { public int Enable; public uint OutputIndex, InputFrameOrField, PastFrames, FutureFrames; public IntPtr ppPastSurfaces, pInputSurface, ppFutureSurfaces, ppPastSurfacesRight, pInputSurfaceRight, ppFutureSurfacesRight; }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateTexture2DDel(IntPtr self, ref D3D11_TEXTURE2D_DESC desc, IntPtr init, out IntPtr ppTex);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UpdateSubresourceDel(IntPtr self, IntPtr pDst, uint dstSub, IntPtr pBox, IntPtr pSrc, uint rowPitch, uint depthPitch);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ContextFlushDel(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateVPEnumDel(IntPtr self, ref D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc, out IntPtr ppEnum);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateVPDel(IntPtr self, IntPtr pEnum, uint rateIdx, out IntPtr ppVP);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateVPInViewDel(IntPtr self, IntPtr pRes, IntPtr pEnum, ref D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC desc, out IntPtr ppView);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateVPOutViewDel(IntPtr self, IntPtr pRes, IntPtr pEnum, ref D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC desc, out IntPtr ppView);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void VPSetOutputColorSpaceDel(IntPtr self, IntPtr pVP, ref uint pColorSpace);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void VPSetStreamColorSpaceDel(IntPtr self, IntPtr pVP, uint streamIdx, ref uint pColorSpace);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void VPSetStreamAutoProcessingModeDel(IntPtr self, IntPtr pVP, uint streamIdx, int enable);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int VPBltDel(IntPtr self, IntPtr pVP, IntPtr pOutView, uint outFrame, uint streamCount, ref D3D11_VIDEO_PROCESSOR_STREAM streams);

    private readonly object _convLock = new();
    private IntPtr _device;
    private IntPtr _context;
    private IntPtr _videoDevice;
    private IntPtr _videoContext;
    private IntPtr _vpEnum;
    private IntPtr _vp;
    private readonly IntPtr[] _nv12Ring = new IntPtr[RingSize];
    private readonly IntPtr[] _outViewRing = new IntPtr[RingSize];
    private IntPtr _uploadBgraTex;
    private D3d11HdrToneMapper? _hdrToneMapper;
    private D3d11ClearTypeNv12Shader? _clearTypeShader;
    private bool _hdrToneMapperFailed;
    private readonly int _width;
    private readonly int _height;
    private int _nextSlot;
    private int _lastValidSlot = -1;
    private bool _disposed;

    public int LastValidSlot { get { lock (_convLock) return _lastValidSlot; } }
    public bool UsesClearTypeShader { get { lock (_convLock) return _clearTypeShader is not null; } }

    private D3d11BgraToNv12Converter(
        IntPtr device, IntPtr context, IntPtr videoDevice, IntPtr videoContext,
        IntPtr vpEnum, IntPtr vp, IntPtr[] nv12Ring, IntPtr[] outViewRing,
        D3d11ClearTypeNv12Shader? clearTypeShader, int width, int height)
    {
        _device = device;
        _context = context;
        _videoDevice = videoDevice;
        _videoContext = videoContext;
        _vpEnum = vpEnum;
        _vp = vp;
        Array.Copy(nv12Ring, _nv12Ring, RingSize);
        Array.Copy(outViewRing, _outViewRing, RingSize);
        _clearTypeShader = clearTypeShader;
        _width = width;
        _height = height;
    }

    public static D3d11BgraToNv12Converter? TryCreate(IntPtr d3dDevice, IntPtr d3dContext, int width, int height)
    {
        if (d3dDevice == IntPtr.Zero || d3dContext == IntPtr.Zero || width < 64 || height < 64)
            return null;

        IntPtr dev = IntPtr.Zero, ctx = IntPtr.Zero, vd = IntPtr.Zero, vc = IntPtr.Zero;
        IntPtr vpEnum = IntPtr.Zero, vp = IntPtr.Zero;
        var nv12Ring = new IntPtr[RingSize];
        var outViewRing = new IntPtr[RingSize];
        try
        {
            Marshal.AddRef(d3dDevice); dev = d3dDevice;
            Marshal.AddRef(d3dContext); ctx = d3dContext;

            Guid gVd = MfCodecGuids.IID_ID3D11VideoDevice;
            if (Marshal.QueryInterface(dev, ref gVd, out vd) < 0 || vd == IntPtr.Zero)
                return null;

            Guid gVc1 = MfCodecGuids.IID_ID3D11VideoContext1;
            if (Marshal.QueryInterface(ctx, ref gVc1, out vc) < 0 || vc == IntPtr.Zero)
                return null;

            var cDesc = new D3D11_VIDEO_PROCESSOR_CONTENT_DESC
            {
                InputFrameFormat = 0,
                InputFrameRate = new DXGI_RATIONAL { Num = 60, Den = 1 },
                InputWidth = (uint)width,
                InputHeight = (uint)height,
                OutputFrameRate = new DXGI_RATIONAL { Num = 60, Den = 1 },
                OutputWidth = (uint)width,
                OutputHeight = (uint)height,
                Usage = 0
            };

            if (GetVtbl<CreateVPEnumDel>(vd, 10)(vd, ref cDesc, out vpEnum) < 0 || vpEnum == IntPtr.Zero)
                return null;
            if (GetVtbl<CreateVPDel>(vd, 4)(vd, vpEnum, 0, out vp) < 0 || vp == IntPtr.Zero)
                return null;

            // Disable driver automatic video enhancement filters and match BT.709 Studio NV12 VUI headers
            GetVtbl<VPSetStreamAutoProcessingModeDel>(vc, 37)(vc, vp, 0, 0);
            uint rgbFullBt709 = 0x24u;   // RGB Full 0-255, BT.709
            uint yuvStudioBt709 = 0x14u; // YCbCr Studio 16-235, BT.709
            GetVtbl<VPSetStreamColorSpaceDel>(vc, 28)(vc, vp, 0, ref rgbFullBt709);
            GetVtbl<VPSetOutputColorSpaceDel>(vc, 15)(vc, vp, ref yuvStudioBt709);

            var nv12Desc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGI_FORMAT_NV12,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Usage = D3D11_USAGE_DEFAULT,
                BindFlags = D3D11_BIND_RENDER_TARGET
            };
            var ovDesc = new D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC { ViewDimension = 1, MipSlice = 0 };

            for (int i = 0; i < RingSize; i++)
            {
                if (GetVtbl<CreateTexture2DDel>(dev, 5)(dev, ref nv12Desc, IntPtr.Zero, out nv12Ring[i]) < 0 || nv12Ring[i] == IntPtr.Zero)
                    return null;
                if (GetVtbl<CreateVPOutViewDel>(vd, 9)(vd, nv12Ring[i], vpEnum, ref ovDesc, out outViewRing[i]) < 0 || outViewRing[i] == IntPtr.Zero)
                    return null;
            }

            var clearTypeShader = D3d11ClearTypeNv12Shader.TryCreate(dev, ctx, nv12Ring, width, height);
            var conv = new D3d11BgraToNv12Converter(dev, ctx, vd, vc, vpEnum, vp, nv12Ring, outViewRing, clearTypeShader, width, height);
            dev = ctx = vd = vc = vpEnum = vp = IntPtr.Zero;
            Array.Clear(nv12Ring, 0, RingSize);
            Array.Clear(outViewRing, 0, RingSize);
            return conv;
        }
        catch
        {
            return null;
        }
        finally
        {
            for (int i = 0; i < RingSize; i++)
            {
                MfCodecGuids.ReleasePtr(ref outViewRing[i]);
                MfCodecGuids.ReleasePtr(ref nv12Ring[i]);
            }
            MfCodecGuids.ReleasePtr(ref vp);
            MfCodecGuids.ReleasePtr(ref vpEnum);
            MfCodecGuids.ReleasePtr(ref vc);
            MfCodecGuids.ReleasePtr(ref vd);
            MfCodecGuids.ReleasePtr(ref ctx);
            MfCodecGuids.ReleasePtr(ref dev);
        }
    }

    public void ResetLastValidSlot()
    {
        lock (_convLock) _lastValidSlot = -1;
    }

    public IntPtr GetSlotTexture(int slot)
    {
        lock (_convLock)
        {
            if (_disposed || slot < 0 || slot >= RingSize) return IntPtr.Zero;
            return _nv12Ring[slot];
        }
    }

    public int ConvertGpuTextureToNv12Slot(IntPtr srcTex, uint dxgiFormat, double sdrWhiteScale, bool hdrEnabled)
    {
        if (srcTex == IntPtr.Zero) return -1;
        if (dxgiFormat is DXGI_FORMAT_B8G8R8A8_UNORM or DXGI_FORMAT_B8G8R8A8_UNORM_SRGB)
            return ConvertGpuBgraToNv12Slot(srcTex);

        if (dxgiFormat is not (DXGI_FORMAT_R16G16B16A16_FLOAT or DXGI_FORMAT_R10G10B10A2_UNORM))
            return -1;

        IntPtr sdrTex;
        lock (_convLock)
        {
            if (_disposed || _hdrToneMapperFailed) return -1;
            if (_hdrToneMapper is null)
            {
                _hdrToneMapper = D3d11HdrToneMapper.TryCreate(_device, _context, _width, _height);
                if (_hdrToneMapper is null)
                {
                    _hdrToneMapperFailed = true;
                    return -1;
                }
            }
            sdrTex = _hdrToneMapper.ConvertToGpuBgra(srcTex, dxgiFormat, sdrWhiteScale, hdrEnabled);
        }
        return sdrTex != IntPtr.Zero ? ConvertGpuBgraToNv12Slot(sdrTex) : -1;
    }

    public int ConvertGpuBgraToNv12Slot(IntPtr srcBgraTex)
    {
        if (srcBgraTex == IntPtr.Zero) return -1;
        lock (_convLock)
        {
            if (_disposed) return -1;
            int slot = _nextSlot;

            if (_clearTypeShader is not null && _clearTypeShader.TryConvert(srcBgraTex, slot))
            {
                GetVtbl<ContextFlushDel>(_context, 111)(_context);
                _nextSlot = (slot + 1) & (RingSize - 1);
                _lastValidSlot = slot;
                return slot;
            }

            IntPtr inView = IntPtr.Zero;
            try
            {
                var ivDesc = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC { FourCC = 0, ViewDimension = 1, MipSlice = 0, ArraySlice = 0 };
                if (GetVtbl<CreateVPInViewDel>(_videoDevice, 8)(_videoDevice, srcBgraTex, _vpEnum, ref ivDesc, out inView) < 0 ||
                    inView == IntPtr.Zero)
                    return -1;

                var stream = new D3D11_VIDEO_PROCESSOR_STREAM { Enable = 1, pInputSurface = inView };
                int hr = GetVtbl<VPBltDel>(_videoContext, 53)(_videoContext, _vp, _outViewRing[slot], 0, 1, ref stream);
                if (hr < 0) return -1;

                // Flush GPU command queue before DXGI ReleaseFrame() or cross-thread MFT encode read
                GetVtbl<ContextFlushDel>(_context, 111)(_context);

                _nextSlot = (slot + 1) & (RingSize - 1);
                _lastValidSlot = slot;
                return slot;
            }
            finally
            {
                MfCodecGuids.ReleasePtr(ref inView);
            }
        }
    }

    public int ConvertCpuBgraToNv12Slot(byte[] bgra, int bgraStride)
    {
        if (bgra is null || bgra.Length < bgraStride * _height)
            return -1;

        lock (_convLock)
        {
            if (_disposed) return -1;
            if (_uploadBgraTex == IntPtr.Zero)
            {
                var desc = new D3D11_TEXTURE2D_DESC
                {
                    Width = (uint)_width,
                    Height = (uint)_height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                    Usage = D3D11_USAGE_DEFAULT,
                    BindFlags = D3D11_BIND_RENDER_TARGET | D3d11ShaderRuntime.D3D11_BIND_SHADER_RESOURCE
                };
                if (GetVtbl<CreateTexture2DDel>(_device, 5)(_device, ref desc, IntPtr.Zero, out _uploadBgraTex) < 0 ||
                    _uploadBgraTex == IntPtr.Zero)
                    return -1;
            }

            fixed (byte* pSrc = bgra)
                GetVtbl<UpdateSubresourceDel>(_context, 48)(_context, _uploadBgraTex, 0, IntPtr.Zero, (IntPtr)pSrc, (uint)bgraStride, 0);

            int slot = _nextSlot;
            if (_clearTypeShader is not null && _clearTypeShader.TryConvert(_uploadBgraTex, slot))
            {
                GetVtbl<ContextFlushDel>(_context, 111)(_context);
                _nextSlot = (slot + 1) & (RingSize - 1);
                _lastValidSlot = slot;
                return slot;
            }

            IntPtr inView = IntPtr.Zero;
            try
            {
                var ivDesc = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC { FourCC = 0, ViewDimension = 1, MipSlice = 0, ArraySlice = 0 };
                if (GetVtbl<CreateVPInViewDel>(_videoDevice, 8)(_videoDevice, _uploadBgraTex, _vpEnum, ref ivDesc, out inView) < 0 ||
                    inView == IntPtr.Zero)
                    return -1;

                var stream = new D3D11_VIDEO_PROCESSOR_STREAM { Enable = 1, pInputSurface = inView };
                int hr = GetVtbl<VPBltDel>(_videoContext, 53)(_videoContext, _vp, _outViewRing[slot], 0, 1, ref stream);
                if (hr < 0) return -1;

                GetVtbl<ContextFlushDel>(_context, 111)(_context);
                _nextSlot = (slot + 1) & (RingSize - 1);
                _lastValidSlot = slot;
                return slot;
            }
            finally
            {
                MfCodecGuids.ReleasePtr(ref inView);
            }
        }
    }

    public IntPtr ConvertGpuBgraToNv12(IntPtr srcBgraTex)
    {
        int slot = ConvertGpuBgraToNv12Slot(srcBgraTex);
        return slot >= 0 ? GetSlotTexture(slot) : IntPtr.Zero;
    }

    public IntPtr ConvertCpuBgraToNv12(byte[] bgra, int bgraStride)
    {
        int slot = ConvertCpuBgraToNv12Slot(bgra, bgraStride);
        return slot >= 0 ? GetSlotTexture(slot) : IntPtr.Zero;
    }

    private static T GetVtbl<T>(IntPtr comPtr, int slot) where T : Delegate
    {
        IntPtr vtbl = Marshal.ReadIntPtr(comPtr);
        IntPtr fnPtr = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
    }

    public void Dispose()
    {
        lock (_convLock)
        {
            if (_disposed) return;
            _disposed = true;
            _clearTypeShader?.Dispose();
            _clearTypeShader = null;
            _hdrToneMapper?.Dispose();
            _hdrToneMapper = null;
            MfCodecGuids.ReleasePtr(ref _uploadBgraTex);
            for (int i = 0; i < RingSize; i++)
            {
                MfCodecGuids.ReleasePtr(ref _outViewRing[i]);
                MfCodecGuids.ReleasePtr(ref _nv12Ring[i]);
            }
            MfCodecGuids.ReleasePtr(ref _vp);
            MfCodecGuids.ReleasePtr(ref _vpEnum);
            MfCodecGuids.ReleasePtr(ref _videoContext);
            MfCodecGuids.ReleasePtr(ref _videoDevice);
            MfCodecGuids.ReleasePtr(ref _context);
            MfCodecGuids.ReleasePtr(ref _device);
        }
    }
}

/// <summary>
/// Zero-dependency Windows native Media Foundation Moonlight-grade low-latency H.264 stream encoder.
/// Startup ladder with self-test:
///   Tier 1: Hardware H.264 MFT (Intel QSV / NVIDIA NVENC / AMD AMF) with D3D11 DXGIDeviceManager,
///           High Profile + CABAC + Peak-Constrained VBR (1.6x motion burst headroom) + Zero B-frames + Long GOP
///   Tier 2: Microsoft built-in Software H.264 MFT (CMSH264EncoderMFT) with the same High Profile + Peak-VBR tuning
///   (Tier 3 DirtyTileCodec fallback is handled cleanly by RemoteDesktopHostSession if TryCreate returns null.)
/// </summary>
public sealed class MfH264StreamEncoder : IDisposable
{
    public const uint MinBitrateBps = 4_000_000U;
    public const uint MaxBitrateBps = 120_000_000U;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int MegGetEventDel(IntPtr self, uint dwFlags, out IntPtr ppEvent);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int MegQueueEventDel(IntPtr self, uint met, in Guid guidExtendedType, int hrStatus, IntPtr pvValue);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int MediaEventGetTypeDel(IntPtr self, out uint pmet);

    private readonly MfCodecGuids.IMFTransform _mft;
    private readonly MfCodecGuids.IMFActivate? _activate;
    private readonly MfD3d11DeviceManagerHandle? _d3dManager;
    private readonly D3d11BgraToNv12Converter? _gpuConverter;
    private readonly MfCodecGuids.IMFMediaEventGenerator? _eventGen;
    private readonly MfCodecGuids.ICodecAPI? _codecApi;
    private IntPtr _eventGenPtr;
    private Thread? _eventPumpThread;
    private readonly AutoResetEvent _eventSignal = new(false);
    private int _needInputEvents;
    private int _haveOutputEvents;
    private int _drainCompleteFlag;
    private int _disposedInt;
    private readonly bool _isAsync;
    private bool _mftProvidesOutput;
    private uint _outputBufSize;
    private readonly byte[] _nv12Buffer;
    private byte[]? _cachedSpsPps;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool _mfStarted;
    private bool _disposed;
    private long _lastSampleTime100Ns = -1;
    private long _lastWallTicks;
    private readonly long _nominalFrameDuration100Ns;
    private int _encodedFrameCount;

    public int Width { get; }
    public int Height { get; }
    public int Fps { get; }
    public uint CurrentBitrate { get; private set; }
    public bool IsHardware { get; }
    public bool SupportsGpuBgraInput => IsHardware && _gpuConverter is not null;
    public bool HasStagedNv12Frame => _gpuConverter is { LastValidSlot: >= 0 };
    public string EncoderName { get; }
    public RemoteVideoCodecKind CodecKind => IsHardware ? RemoteVideoCodecKind.H264Hardware : RemoteVideoCodecKind.H264Software;
    public static string? LastCreateError { get; private set; }

    private MfH264StreamEncoder(
        MfCodecGuids.IMFTransform mft,
        MfCodecGuids.IMFActivate? activate,
        MfD3d11DeviceManagerHandle? d3dManager,
        D3d11BgraToNv12Converter? gpuConverter,
        bool isAsync,
        bool isHardware,
        string encoderName,
        bool mftProvidesOutput,
        uint outputBufSize,
        int width,
        int height,
        int fps,
        uint bitrate)
    {
        _mft = mft;
        _activate = activate;
        _d3dManager = d3dManager;
        _gpuConverter = gpuConverter;
        _isAsync = isAsync;
        IsHardware = isHardware;
        EncoderName = encoderName;
        _mftProvidesOutput = mftProvidesOutput;
        _outputBufSize = Math.Max(outputBufSize, (uint)(width * height));
        _eventGen = isAsync ? mft as MfCodecGuids.IMFMediaEventGenerator : null;
        _codecApi = mft as MfCodecGuids.ICodecAPI;
        Width = width;
        Height = height;
        Fps = fps;
        CurrentBitrate = bitrate;
        _nominalFrameDuration100Ns = 10_000_000L / Math.Max(1, fps);
        _nv12Buffer = new byte[PixelColorConverter.GetNv12BufferSize(width, height)];
        _mfStarted = true;

        if (_isAsync && _eventGen is not null)
            StartEventPumpThread();
    }

    private void StartEventPumpThread()
    {
        IntPtr unk = IntPtr.Zero;
        try
        {
            unk = Marshal.GetIUnknownForObject(_mft);
            Guid gEv = typeof(MfCodecGuids.IMFMediaEventGenerator).GUID;
            if (Marshal.QueryInterface(unk, ref gEv, out _eventGenPtr) < 0 || _eventGenPtr == IntPtr.Zero)
                return;

            IntPtr evPtrCopy = _eventGenPtr;
            IntPtr vtbl = Marshal.ReadIntPtr(evPtrCopy);
            var getEventFn = Marshal.GetDelegateForFunctionPointer<MegGetEventDel>(Marshal.ReadIntPtr(vtbl, 3 * IntPtr.Size));

            _eventPumpThread = new Thread(() =>
            {
                try
                {
                    while (Volatile.Read(ref _disposedInt) == 0)
                    {
                        int hr = getEventFn(evPtrCopy, 0, out IntPtr ev);
                        if (hr < 0 || ev == IntPtr.Zero)
                        {
                            if (Volatile.Read(ref _disposedInt) != 0) break;
                            Thread.Sleep(1);
                            continue;
                        }

                        try
                        {
                            IntPtr evVtbl = Marshal.ReadIntPtr(ev);
                            var getTypeFn = Marshal.GetDelegateForFunctionPointer<MediaEventGetTypeDel>(Marshal.ReadIntPtr(evVtbl, 33 * IntPtr.Size));
                            if (getTypeFn(ev, out uint evType) >= 0)
                            {
                                if (evType == MfCodecGuids.METransformNeedInput)
                                {
                                    Interlocked.Increment(ref _needInputEvents);
                                    _eventSignal.Set();
                                }
                                else if (evType == MfCodecGuids.METransformHaveOutput)
                                {
                                    Interlocked.Increment(ref _haveOutputEvents);
                                    _eventSignal.Set();
                                }
                                else if (evType == MfCodecGuids.METransformDrainComplete)
                                {
                                    Volatile.Write(ref _drainCompleteFlag, 1);
                                    _eventSignal.Set();
                                }
                            }
                        }
                        finally
                        {
                            MfCodecGuids.ReleasePtr(ref ev);
                        }
                    }
                }
                catch { }
            })
            {
                IsBackground = true,
                Name = "502Clip-QsvEventPump",
                Priority = ThreadPriority.AboveNormal
            };
            _eventPumpThread.SetApartmentState(ApartmentState.MTA);
            _eventPumpThread.Start();
        }
        catch { }
        finally
        {
            MfCodecGuids.ReleasePtr(ref unk);
        }
    }

    /// <summary>
    /// Recommends a Moonlight-class LAN bitrate based on display pixel count so high-DPI 2K/4K screens
    /// remain razor-sharp even during fast scrolling, window dragging, and video playback.
    /// </summary>
    public static uint RecommendBitrateForResolution(int width, int height, int fps)
    {
        long pixels = (long)Math.Max(64, width) * Math.Max(64, height);
        double fpsScale = Math.Max(0.7, Math.Min(1.15, fps / 60.0));
        uint baseBps = pixels switch
        {
            <= 1_000_000 => 14_000_000U,   // <= 720p
            <= 2_300_000 => 22_000_000U,   // <= 1080p
            <= 4_300_000 => 30_000_000U,   // <= 1440p / 2560x1600
            _ => 36_000_000U               // 4K+ / 3440x1440 (Wi-Fi friendly + post-motion refinement)
        };
        uint scaled = (uint)(baseBps * fpsScale);
        return Math.Max(MinBitrateBps, Math.Min(MaxBitrateBps, scaled));
    }

    public static MfH264StreamEncoder? TryCreate(int width, int height, int fps, uint bitrateBps, bool preferHardware = true) =>
        TryCreate(width, height, fps, bitrateBps, preferHardware, IntPtr.Zero, IntPtr.Zero);

    public static MfH264StreamEncoder? TryCreate(
        int width, int height, int fps, uint bitrateBps, bool preferHardware,
        IntPtr sharedD3dDevice, IntPtr sharedD3dContext)
    {
        int evenW = Math.Max(64, width & ~1);
        int evenH = Math.Max(64, height & ~1);
        int clampedFps = Math.Max(15, Math.Min(60, fps));
        uint clampedBitrate = Math.Max(MinBitrateBps, Math.Min(MaxBitrateBps, bitrateBps));

        var errs = new List<string>();
        if (preferHardware)
        {
            var hw = TryCreateFromEnum(evenW, evenH, clampedFps, clampedBitrate, hardwareOnly: true, sharedD3dDevice, sharedD3dContext, errs);
            if (hw is not null)
                return hw;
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

    private static MfH264StreamEncoder? TryCreateFromEnum(
        int width, int height, int fps, uint bitrate, bool hardwareOnly,
        IntPtr sharedD3dDevice, IntPtr sharedD3dContext, List<string> errs)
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
            // Enumerate strictly Hardware MFTs when hardwareOnly is true (avoid mixing async software MFTs)
            uint flags = hardwareOnly
                ? (MfCodecGuids.MFT_ENUM_FLAG_HARDWARE | MfCodecGuids.MFT_ENUM_FLAG_SORTANDFILTER)
                : (MfCodecGuids.MFT_ENUM_FLAG_SYNCMFT | MfCodecGuids.MFT_ENUM_FLAG_SORTANDFILTER);

            int hrEnum = MfCodecGuids.MFTEnumEx(MfCodecGuids.MFT_CATEGORY_VIDEO_ENCODER, flags, ref inType, ref outType, out ppActivates, out count);
            if (hrEnum < 0 || count == 0) { errs.Add($"HW.Enum=0x{hrEnum:X8},n={count}"); return null; }

            for (uint i = 0; i < count; i++)
            {
                IntPtr actPtr = Marshal.ReadIntPtr(ppActivates, (int)i * IntPtr.Size);
                if (actPtr == IntPtr.Zero) continue;

                var activate = (MfCodecGuids.IMFActivate)Marshal.GetObjectForIUnknown(actPtr);
                MfCodecGuids.ReleasePtr(ref actPtr);
                string friendlyName = ReadFriendlyName(activate) ?? "Hardware H.264 MFT";

                // Try with D3D11 DXGIDeviceManager first (fastest & required by many QSV/NVENC/AMF drivers),
                // then without D3D manager as fallback on hybrid GPUs.
                var enc = TryActivateAndTest(activate, friendlyName, width, height, fps, bitrate, hardwareOnly, useD3dManager: true, sharedD3dDevice, sharedD3dContext, errs)
                       ?? TryActivateAndTest(activate, friendlyName, width, height, fps, bitrate, hardwareOnly, useD3dManager: false, IntPtr.Zero, IntPtr.Zero, errs);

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

    private static MfH264StreamEncoder? TryActivateAndTest(
        MfCodecGuids.IMFActivate activate,
        string friendlyName,
        int width,
        int height,
        int fps,
        uint bitrate,
        bool isHardware,
        bool useD3dManager,
        IntPtr sharedD3dDevice,
        IntPtr sharedD3dContext,
        List<string> errs)
    {
        IntPtr mftPtr = IntPtr.Zero;
        MfD3d11DeviceManagerHandle? d3d = null;
        try
        {
            int hrAct = activate.ActivateObject(MfCodecGuids.IID_IMFTransform, out mftPtr);
            if (hrAct < 0 || mftPtr == IntPtr.Zero) { errs.Add($"Act=0x{hrAct:X8}"); return null; }

            var mft = (MfCodecGuids.IMFTransform)Marshal.GetObjectForIUnknown(mftPtr);
            MfCodecGuids.ReleasePtr(ref mftPtr);

            if (useD3dManager)
            {
                d3d = (sharedD3dDevice != IntPtr.Zero && sharedD3dContext != IntPtr.Zero)
                    ? MfD3d11DeviceManagerHandle.TryCreateFromExistingDevice(sharedD3dDevice, sharedD3dContext)
                    : MfD3d11DeviceManagerHandle.TryCreate();
            }

            var enc = ConfigureMft(mft, activate, d3d, friendlyName, width, height, fps, bitrate, isHardware, errs);
            if (enc is null)
            {
                d3d?.Dispose();
                MfCodecGuids.ReleaseCom(mft);
                try { activate.ShutdownObject(); } catch { }
                return null;
            }

            d3d = null; // owned by enc
            if (enc.RunSelfTest(errs))
                return enc;

            // Do not call MFShutdown via enc.Dispose() because TryCreateFromEnum owns the MFStartup refcount
            enc.DisposeWithoutMfShutdown();
            return null;
        }
        catch (Exception ex)
        {
            errs.Add("Act.Ex=" + ex.Message);
            d3d?.Dispose();
            MfCodecGuids.ReleasePtr(ref mftPtr);
            return null;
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

            var enc = ConfigureMft(mft, activate: null, d3dManager: null, "Microsoft H.264 MFT", width, height, fps, bitrate, isHardware: false, errs);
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

    private static string? ReadFriendlyName(MfCodecGuids.IMFAttributes attrs)
    {
        IntPtr strPtr = IntPtr.Zero;
        try
        {
            if (attrs.GetAllocatedString(MfCodecGuids.MFT_FRIENDLY_NAME_Attribute, out strPtr, out _) >= 0 && strPtr != IntPtr.Zero)
                return Marshal.PtrToStringUni(strPtr);
        }
        catch { }
        finally
        {
            if (strPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(strPtr);
        }
        return null;
    }

    private static MfH264StreamEncoder? ConfigureMft(
        MfCodecGuids.IMFTransform mft,
        MfCodecGuids.IMFActivate? activate,
        MfD3d11DeviceManagerHandle? d3dManager,
        string encoderName,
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

            if (d3dManager is not null && d3dManager.DeviceManagerPointer != IntPtr.Zero)
            {
                // Best-effort attach D3D11 manager before media-type negotiation (required/preferred by QSV/NVENC/AMF)
                mft.ProcessMessage(MfCodecGuids.MFT_MESSAGE_SET_D3D_MANAGER, d3dManager.DeviceManagerPointer);
            }

            if (MfCodecGuids.MFCreateMediaType(out outType) < 0 || outType is null) return null;
            outType.SetGUID(MfCodecGuids.MF_MT_MAJOR_TYPE, MfCodecGuids.MFMediaType_Video);
            outType.SetGUID(MfCodecGuids.MF_MT_SUBTYPE, MfCodecGuids.MFVideoFormat_H264);
            outType.SetUINT32(MfCodecGuids.MF_MT_AVG_BITRATE, bitrate);
            outType.SetUINT32(MfCodecGuids.MF_MT_INTERLACE_MODE, 2); // Progressive
            outType.SetUINT64(MfCodecGuids.MF_MT_FRAME_SIZE, MfCodecGuids.PackU64((uint)width, (uint)height));
            outType.SetUINT64(MfCodecGuids.MF_MT_FRAME_RATE, MfCodecGuids.PackU64((uint)fps, 1));
            outType.SetUINT64(MfCodecGuids.MF_MT_PIXEL_ASPECT_RATIO, MfCodecGuids.PackU64(1, 1));
            outType.SetUINT32(MfCodecGuids.MF_MT_YUV_MATRIX, 1);         // BT.709
            outType.SetUINT32(MfCodecGuids.MF_MT_VIDEO_NOMINAL_RANGE, 2); // Studio 16-235 matching PixelColorConverter
            outType.SetUINT32(MfCodecGuids.MF_MT_VIDEO_PRIMARIES, 2);     // BT.709
            outType.SetUINT32(MfCodecGuids.MF_MT_TRANSFER_FUNCTION, 5);   // BT.709
            outType.SetUINT32(MfCodecGuids.MF_MT_MPEG2_PROFILE, 100);     // H.264 High Profile (Moonlight-grade)

            int hrOut = mft.SetOutputType(0, outType, 0);
            if (hrOut < 0)
            {
                outType.SetUINT32(MfCodecGuids.MF_MT_MPEG2_PROFILE, 77); // Main fallback
                hrOut = mft.SetOutputType(0, outType, 0);
            }
            if (hrOut < 0)
            {
                outType.DeleteItem(MfCodecGuids.MF_MT_YUV_MATRIX);
                outType.DeleteItem(MfCodecGuids.MF_MT_VIDEO_NOMINAL_RANGE);
                outType.DeleteItem(MfCodecGuids.MF_MT_VIDEO_PRIMARIES);
                outType.DeleteItem(MfCodecGuids.MF_MT_TRANSFER_FUNCTION);
                outType.SetUINT32(MfCodecGuids.MF_MT_MPEG2_PROFILE, 100);
                hrOut = mft.SetOutputType(0, outType, 0);
            }
            if (hrOut < 0)
            {
                outType.SetUINT32(MfCodecGuids.MF_MT_MPEG2_PROFILE, 66); // Baseline fallback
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
            inType.SetUINT32(MfCodecGuids.MF_MT_YUV_MATRIX, 1);
            inType.SetUINT32(MfCodecGuids.MF_MT_VIDEO_NOMINAL_RANGE, 2);
            inType.SetUINT32(MfCodecGuids.MF_MT_VIDEO_PRIMARIES, 2);
            inType.SetUINT32(MfCodecGuids.MF_MT_TRANSFER_FUNCTION, 5);

            int hrIn = mft.SetInputType(0, inType, 0);
            if (hrIn < 0)
            {
                inType.DeleteItem(MfCodecGuids.MF_MT_YUV_MATRIX);
                inType.DeleteItem(MfCodecGuids.MF_MT_VIDEO_NOMINAL_RANGE);
                inType.DeleteItem(MfCodecGuids.MF_MT_VIDEO_PRIMARIES);
                inType.DeleteItem(MfCodecGuids.MF_MT_TRANSFER_FUNCTION);
                hrIn = mft.SetInputType(0, inType, 0);
                if (hrIn < 0) { errs.Add($"{tag}.SetIn=0x{hrIn:X8}"); return null; }
            }

            // CRITICAL: Apply ICodecAPI AFTER SetOutputType/SetInputType so hardware/software MFTs
            // never reset rate control, bitrate, CABAC, or GOP back to low-bitrate defaults!
            if (mft is MfCodecGuids.ICodecAPI codecApi)
                ApplyMoonlightCodecSettings(codecApi, bitrate, fps, isHardware);

            int hrInfo = mft.GetOutputStreamInfo(0, out var outInfo);
            if (hrInfo < 0) { errs.Add($"{tag}.OutInfo=0x{hrInfo:X8}"); return null; }

            bool provides = (outInfo.dwFlags & (MfCodecGuids.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MfCodecGuids.MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;

            D3d11BgraToNv12Converter? gpuConv = null;
            if (isHardware && d3dManager is not null && d3dManager.D3D11Device != IntPtr.Zero && d3dManager.D3D11Context != IntPtr.Zero)
                gpuConv = D3d11BgraToNv12Converter.TryCreate(d3dManager.D3D11Device, d3dManager.D3D11Context, width, height);

            mft.ProcessMessage(MfCodecGuids.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero);
            mft.ProcessMessage(MfCodecGuids.MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);

            return new MfH264StreamEncoder(mft, activate, d3dManager, gpuConv, isAsync, isHardware, encoderName, provides, outInfo.cbSize, width, height, fps, bitrate);
        }
        finally
        {
            MfCodecGuids.ReleaseCom(inType);
            MfCodecGuids.ReleaseCom(outType);
            MfCodecGuids.ReleaseCom(attrs);
        }
    }

    private static void ApplyMoonlightCodecSettings(MfCodecGuids.ICodecAPI codecApi, uint bitrate, int fps, bool isHardware)
    {
        var vTrue = MfCodecGuids.VARIANT.FromBool(true);
        codecApi.SetValue(MfCodecGuids.CODECAPI_AVLowLatencyMode, ref vTrue);

        // Zero B-frames for 1:1 lockstep lowest-latency delivery (identical to Moonlight/Sunshine)
        var vZeroB = MfCodecGuids.VARIANT.FromUInt32(0);
        codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncMPVDefaultBPictureCount, ref vZeroB);

        // Enable CABAC entropy coding for ~12-15% sharper fine text & edges at the same bitrate
        codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncH264CABACEnable, ref vTrue);

        // Prefer CBR (0) on hardware encoders: Intel QSV allocates ~4.2x more detail bits on scrolling desktop
        // text at faster encode latency than LowDelayVBR (3), which starves frames down to ~1.5 Mbps.
        uint[] rcOrder = isHardware ? new uint[] { 0, 2, 3, 1 } : new uint[] { 3, 0, 2, 1 };
        foreach (uint rc in rcOrder)
        {
            var vRc = MfCodecGuids.VARIANT.FromUInt32(rc);
            if (codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncCommonRateControlMode, ref vRc) >= 0)
                break;
        }

        var vMeanBr = MfCodecGuids.VARIANT.FromUInt32(bitrate);
        codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncCommonMeanBitRate, ref vMeanBr);

        uint maxBr = (uint)Math.Min(120_000_000UL, (ulong)bitrate * 125UL / 100UL);
        var vMaxBr = MfCodecGuids.VARIANT.FromUInt32(maxBr);
        codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncCommonMaxBitRate, ref vMaxBr);

        // Tight VBV window keeps Wi-Fi bursts smooth without hurting crisp static refinement passes
        uint vbvBytes = (uint)Math.Max(1_500_000UL, Math.Min(8_000_000UL, (ulong)bitrate / 12UL));
        var vBuf = MfCodecGuids.VARIANT.FromUInt32(vbvBytes);
        codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncCommonBufferSize, ref vBuf);

        // Balanced Qvs=50 (HW) / 65 (SW) matches OpenUU's sharp text coding while keeping QSV ~13 ms
        var vQvs = MfCodecGuids.VARIANT.FromUInt32(isHardware ? 50U : 65U);
        codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncCommonQualityVsSpeed, ref vQvs);

        // Ultra-long GOP (30 seconds) eliminates periodic IDR quality breathing on desktop text
        var vGop = MfCodecGuids.VARIANT.FromUInt32((uint)Math.Max(600, fps * 30));
        codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncMPVGOPSize, ref vGop);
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
                {
                    _gpuConverter?.ResetLastValidSlot();
                    return true;
                }
            }
            errs.Add($"{(IsHardware ? "HW" : "SW")}({EncoderName}).SelfTestNoOutput(async={_isAsync},prov={_mftProvidesOutput})");
            return false;
        }
        catch (Exception ex)
        {
            errs.Add($"{(IsHardware ? "HW" : "SW")}({EncoderName}).SelfTestEx={ex.Message}");
            return false;
        }
    }

    public void UpdateBitrate(uint bitrateBps)
    {
        if (_disposed || _codecApi is null) return;
        uint clamped = Math.Max(MinBitrateBps, Math.Min(MaxBitrateBps, bitrateBps));
        if (Math.Abs((long)clamped - CurrentBitrate) < 500_000) return;

        var vMean = MfCodecGuids.VARIANT.FromUInt32(clamped);
        if (_codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncCommonMeanBitRate, ref vMean) >= 0)
        {
            CurrentBitrate = clamped;
            uint maxBr = (uint)Math.Min(160_000_000UL, (ulong)clamped * 16UL / 10UL);
            var vMax = MfCodecGuids.VARIANT.FromUInt32(maxBr);
            _codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncCommonMaxBitRate, ref vMax);
        }
    }

    public int StageGpuTextureFrame(IntPtr gpuTex, uint dxgiFormat, double sdrWhiteScale, bool hdrEnabled) =>
        _disposed || _gpuConverter is null ? -1 : _gpuConverter.ConvertGpuTextureToNv12Slot(gpuTex, dxgiFormat, sdrWhiteScale, hdrEnabled);

    public int StageGpuBgraFrame(IntPtr gpuBgraTex) =>
        _disposed || _gpuConverter is null ? -1 : _gpuConverter.ConvertGpuBgraToNv12Slot(gpuBgraTex);

    public int StageCpuBgraFrame(byte[] bgra, int bgraStride) =>
        _disposed || _gpuConverter is null ? -1 : _gpuConverter.ConvertCpuBgraToNv12Slot(bgra, bgraStride);

    public byte[]? EncodeStagedNv12Slot(int slot, bool forceKeyFrame, out bool isKeyFrame)
    {
        isKeyFrame = false;
        if (_disposed || _gpuConverter is null) return null;
        IntPtr nv12Tex = _gpuConverter.GetSlotTexture(slot);
        if (nv12Tex == IntPtr.Zero) return null;

        if (forceKeyFrame && _codecApi is not null)
        {
            var vOne = MfCodecGuids.VARIANT.FromUInt32(1);
            _codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncVideoForceKeyFrame, ref vOne);
        }

        if (_isAsync && _eventGen is not null)
            return EncodeAsyncSample(() => FeedGpuSurfaceInput(nv12Tex), out isKeyFrame);

        return FeedGpuSurfaceInput(nv12Tex) ? PullOutputSample(out isKeyFrame, out _) : null;
    }

    public byte[]? EncodeLastStagedNv12(bool forceKeyFrame, out bool isKeyFrame)
    {
        isKeyFrame = false;
        if (_disposed || _gpuConverter is null) return null;
        int slot = _gpuConverter.LastValidSlot;
        return slot >= 0 ? EncodeStagedNv12Slot(slot, forceKeyFrame, out isKeyFrame) : null;
    }

    public void FlushAndRestartForKeyFrame()
    {
        if (_disposed) return;
        try
        {
            _mft.ProcessMessage(MfCodecGuids.MFT_MESSAGE_COMMAND_FLUSH, IntPtr.Zero);
            Interlocked.Exchange(ref _needInputEvents, 0);
            Interlocked.Exchange(ref _haveOutputEvents, 0);
            Volatile.Write(ref _drainCompleteFlag, 0);
            _mft.ProcessMessage(MfCodecGuids.MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);
        }
        catch { }
    }

    public byte[]? EncodeGpuBgraTexture(IntPtr gpuBgraTex, bool forceKeyFrame, out bool isKeyFrame)
    {
        isKeyFrame = false;
        if (_disposed || _gpuConverter is null || gpuBgraTex == IntPtr.Zero) return null;

        int slot = _gpuConverter.ConvertGpuBgraToNv12Slot(gpuBgraTex);
        if (slot < 0) return null;
        return EncodeStagedNv12Slot(slot, forceKeyFrame, out isKeyFrame);
    }

    public byte[]? EncodeBgraFrame(byte[] bgra, int bgraStride, bool forceKeyFrame, out bool isKeyFrame)
    {
        isKeyFrame = false;
        if (_disposed) return null;

        int slot = _gpuConverter is not null ? _gpuConverter.ConvertCpuBgraToNv12Slot(bgra, bgraStride) : -1;
        if (slot >= 0)
            return EncodeStagedNv12Slot(slot, forceKeyFrame, out isKeyFrame);

        PixelColorConverter.BgraToNv12(bgra, Width, Height, bgraStride, _nv12Buffer);

        if (forceKeyFrame && _codecApi is not null)
        {
            var vOne = MfCodecGuids.VARIANT.FromUInt32(1);
            _codecApi.SetValue(MfCodecGuids.CODECAPI_AVEncVideoForceKeyFrame, ref vOne);
        }

        if (_isAsync && _eventGen is not null)
            return EncodeAsyncSample(FeedInputSample, out isKeyFrame);

        return FeedInputSample() ? PullOutputSample(out isKeyFrame, out _) : null;
    }

    private byte[]? EncodeAsyncSample(Func<bool> feedFn, out bool isKeyFrame)
    {
        isKeyFrame = false;
        if (_eventGen is null || Volatile.Read(ref _disposedInt) != 0) return null;

        bool inputSent = false;
        if (TryConsumeCounter(ref _needInputEvents))
        {
            if (!feedFn()) return null;
            inputSent = true;
        }

        int timeoutMs = _encodedFrameCount < 2 ? 250 : 90;
        var sw = Stopwatch.StartNew();

        while (Volatile.Read(ref _disposedInt) == 0 && sw.ElapsedMilliseconds < timeoutMs)
        {
            if (!inputSent && TryConsumeCounter(ref _needInputEvents))
            {
                if (!feedFn()) return null;
                inputSent = true;
                continue;
            }

            if (TryConsumeCounter(ref _haveOutputEvents))
            {
                byte[]? data = PullOutputSample(out isKeyFrame, out bool streamChanged);
                if (data is { Length: > 0 })
                {
                    _encodedFrameCount++;
                    return data;
                }
                if (streamChanged)
                    continue;
            }

            if (Interlocked.Exchange(ref _drainCompleteFlag, 0) != 0)
                break;

            // If MFT already wants another input before emitting output after 70ms wait, let caller feed next frame
            if (inputSent && Volatile.Read(ref _needInputEvents) > 0 && Volatile.Read(ref _haveOutputEvents) == 0 && sw.ElapsedMilliseconds >= 70)
                return null;

            int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
            if (remaining <= 0) break;
            _eventSignal.WaitOne(Math.Min(15, remaining));
        }
        return null;
    }

    private static bool TryConsumeCounter(ref int counter)
    {
        while (true)
        {
            int cur = Volatile.Read(ref counter);
            if (cur <= 0) return false;
            if (Interlocked.CompareExchange(ref counter, cur - 1, cur) == cur)
                return true;
        }
    }

    private bool FeedGpuSurfaceInput(IntPtr d3d11Nv12Texture)
    {
        MfCodecGuids.IMFMediaBuffer? buf = null;
        MfCodecGuids.IMFSample? sample = null;
        try
        {
            if (MfCodecGuids.MFCreateDXGISurfaceBuffer(MfCodecGuids.IID_ID3D11Texture2D, d3d11Nv12Texture, 0, false, out buf) < 0 || buf is null)
                return false;
            if (MfCodecGuids.MFCreateSample(out sample) < 0 || sample is null)
                return false;

            sample.AddBuffer(buf);
            var (ts, dur) = NextMonotonicTimestamp();
            sample.SetSampleTime(ts);
            sample.SetSampleDuration(dur);
            return _mft.ProcessInput(0, sample, 0) >= 0;
        }
        finally
        {
            MfCodecGuids.ReleaseCom(sample);
            MfCodecGuids.ReleaseCom(buf);
        }
    }

    private (long SampleTime100Ns, long Duration100Ns) NextMonotonicTimestamp()
    {
        long nowTicks = _clock.ElapsedTicks;
        if (_lastSampleTime100Ns < 0)
        {
            _lastWallTicks = nowTicks;
            _lastSampleTime100Ns = 0;
            return (0, _nominalFrameDuration100Ns);
        }

        long delta100Ns = (long)((nowTicks - _lastWallTicks) * (10_000_000.0 / Stopwatch.Frequency));
        _lastWallTicks = nowTicks;

        // Clamp delta to [4ms .. 100ms] so idle pauses never skew VBV bitrate control
        long clamped = Math.Max(40_000L, Math.Min(1_000_000L, delta100Ns));
        _lastSampleTime100Ns += clamped;
        return (_lastSampleTime100Ns, Math.Max(_nominalFrameDuration100Ns, clamped));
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
            var (ts, dur) = NextMonotonicTimestamp();
            sample.SetSampleTime(ts);
            sample.SetSampleDuration(dur);

            int hr = _mft.ProcessInput(0, sample, 0);
            return hr >= 0;
        }
        finally
        {
            MfCodecGuids.ReleaseCom(sample);
            MfCodecGuids.ReleaseCom(buf);
        }
    }

    private void RenegotiateEncoderOutputType()
    {
        if (_mft.GetOutputAvailableType(0, 0, out var newType) >= 0 && newType is not null)
        {
            try { _mft.SetOutputType(0, newType, 0); }
            finally { MfCodecGuids.ReleaseCom(newType); }
        }
        if (_mft.GetOutputStreamInfo(0, out var info) >= 0)
        {
            _mftProvidesOutput = (info.dwFlags & (MfCodecGuids.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MfCodecGuids.MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
            _outputBufSize = Math.Max(info.cbSize, (uint)(Width * Height));
        }
    }

    private byte[]? PullOutputSample(out bool isKeyFrame, out bool streamChanged)
    {
        isKeyFrame = false;
        streamChanged = false;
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

            if (hr == MfCodecGuids.MF_E_TRANSFORM_STREAM_CHANGE)
            {
                RenegotiateEncoderOutputType();
                streamChanged = true;
                return null;
            }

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

                    if (ContainsSpsAndPps(bytes))
                    {
                        var headers = ExtractSpsPps(bytes);
                        if (headers is { Length: > 0 })
                            _cachedSpsPps = headers;
                    }

                    // Strict IDR slice check: never treat non-IDR P-frame or bare SPS as a decodable keyframe
                    isKeyFrame = ContainsIdrSlice(bytes);
                    if (isKeyFrame && !ContainsSpsAndPps(bytes) && _cachedSpsPps is { Length: > 0 } cached)
                    {
                        var combined = new byte[cached.Length + bytes.Length];
                        Buffer.BlockCopy(cached, 0, combined, 0, cached.Length);
                        Buffer.BlockCopy(bytes, 0, combined, cached.Length, bytes.Length);
                        bytes = combined;
                    }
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

    public static bool ContainsIdrNal(byte[] annexB) => ContainsIdrSlice(annexB);

    public static bool ContainsIdrSlice(byte[] annexB)
    {
        if (annexB is null || annexB.Length < 4) return false;
        foreach (var (nalStart, nalEnd) in EnumerateNals(annexB))
        {
            if (nalStart < nalEnd && (annexB[nalStart] & 0x1F) == 5)
                return true;
        }
        return false;
    }

    public static bool ContainsSpsAndPps(byte[] annexB)
    {
        if (annexB is null || annexB.Length < 4) return false;
        bool hasSps = false, hasPps = false;
        foreach (var (nalStart, nalEnd) in EnumerateNals(annexB))
        {
            if (nalStart >= nalEnd) continue;
            int nalType = annexB[nalStart] & 0x1F;
            if (nalType == 7) hasSps = true;
            else if (nalType == 8) hasPps = true;
            if (hasSps && hasPps) return true;
        }
        return false;
    }

    public static byte[]? ExtractSpsPps(byte[] annexB)
    {
        if (annexB is null || annexB.Length < 4) return null;
        using var ms = new MemoryStream(128);
        foreach (var (nalStart, nalEnd) in EnumerateNals(annexB))
        {
            if (nalStart >= nalEnd) continue;
            int nalType = annexB[nalStart] & 0x1F;
            if (nalType == 7 || nalType == 8)
            {
                ms.WriteByte(0); ms.WriteByte(0); ms.WriteByte(0); ms.WriteByte(1);
                ms.Write(annexB, nalStart, nalEnd - nalStart);
            }
        }
        return ms.Length > 0 ? ms.ToArray() : null;
    }

    private static List<(int Start, int End)> EnumerateNals(byte[] annexB)
    {
        var result = new List<(int Start, int End)>(8);
        int i = 0;
        int curStart = -1;
        while (i + 2 < annexB.Length)
        {
            int scLen = 0;
            if (annexB[i] == 0 && annexB[i + 1] == 0)
            {
                if (annexB[i + 2] == 1) scLen = 3;
                else if (i + 3 < annexB.Length && annexB[i + 2] == 0 && annexB[i + 3] == 1) scLen = 4;
            }
            if (scLen > 0)
            {
                if (curStart >= 0) result.Add((curStart, i));
                curStart = i + scLen;
                i += scLen;
            }
            else
            {
                i++;
            }
        }
        if (curStart >= 0 && curStart < annexB.Length)
            result.Add((curStart, annexB.Length));
        return result;
    }

    private void DisposeWithoutMfShutdown()
    {
        _mfStarted = false;
        Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Volatile.Write(ref _disposedInt, 1);
        try { _eventSignal.Set(); } catch { }

        bool pumpExited = true;
        if (_eventPumpThread is not null)
        {
            try
            {
                if (_eventGenPtr != IntPtr.Zero)
                {
                    IntPtr vtbl = Marshal.ReadIntPtr(_eventGenPtr);
                    var queueFn = Marshal.GetDelegateForFunctionPointer<MegQueueEventDel>(Marshal.ReadIntPtr(vtbl, 6 * IntPtr.Size));
                    Guid empty = Guid.Empty;
                    queueFn(_eventGenPtr, MfCodecGuids.METransformDrainComplete, in empty, 0, IntPtr.Zero);
                }
            }
            catch { }
            try { _mft.ProcessMessage(MfCodecGuids.MFT_MESSAGE_COMMAND_FLUSH, IntPtr.Zero); } catch { }
            try { pumpExited = _eventPumpThread.Join(600); } catch { pumpExited = false; }
            _eventPumpThread = null;
        }
        else
        {
            try { _mft.ProcessMessage(MfCodecGuids.MFT_MESSAGE_COMMAND_FLUSH, IntPtr.Zero); } catch { }
        }

        if (pumpExited)
        {
            MfCodecGuids.ReleasePtr(ref _eventGenPtr);
            MfCodecGuids.ReleaseCom(_mft);
            if (_activate is not null)
            {
                try { _activate.ShutdownObject(); } catch { }
                MfCodecGuids.ReleaseCom(_activate);
            }
            try { _eventSignal.Dispose(); } catch { }
        }
        _gpuConverter?.Dispose();
        _d3dManager?.Dispose();
        if (_mfStarted && pumpExited)
        {
            _mfStarted = false;
            try { MfCodecGuids.MFShutdown(); } catch { }
        }
    }
}

/// <summary>
/// Zero-dependency Windows native Media Foundation low-latency H.264 stream decoder (CMSH264DecoderMFT).
/// Multi-threaded SIMD decode + parallel NV12->BGRA conversion + dynamic resolution changes (MF_E_TRANSFORM_STREAM_CHANGE).
/// </summary>
public sealed unsafe class MfH264StreamDecoder : IDisposable
{
    // Appended to every Annex-B packet so CMSH264DecoderMFT flushes the access unit immediately
    // on static/idle screens instead of stalling the last frame waiting for the next start code (OpenUU pattern).
    private static readonly byte[] H264TrailingAud = { 0x00, 0x00, 0x00, 0x01, 0x09, 0xF0 };

    private readonly MfCodecGuids.IMFTransform _mft;
    private bool _mftProvidesOutput;
    private uint _outputBufSize;
    private int _codedWidth;
    private int _codedHeight;
    private int _cropX;
    private int _cropY;
    private int _apertureWidth;
    private int _apertureHeight;
    private int _outputStride;
    private bool _mfStarted;
    private bool _disposed;
    private long _sampleTime100Ns;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DxgiBufGetResourceDel(IntPtr self, in Guid riid, out IntPtr ppvObject);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DxgiBufGetSubresourceIndexDel(IntPtr self, out uint puSubresourceIndex);

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int CropX => _cropX;
    public int CropY => _cropY;
    public int ApertureWidth => _apertureWidth;
    public int ApertureHeight => _apertureHeight;
    public bool IsHardwareAccelerated { get; private set; }
    public bool LastOutputWasGpuSurface { get; private set; }
    public bool LastFailureWasNeedMoreInput { get; private set; }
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

    public static MfH264StreamDecoder? TryCreate(int width, int height) =>
        TryCreate(width, height, IntPtr.Zero);

    public static MfH264StreamDecoder? TryCreate(int width, int height, IntPtr sharedDxgiDeviceManager)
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
            if (dec.Configure(width, height, sharedDxgiDeviceManager))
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

    private bool Configure(int width, int height, IntPtr sharedDxgiDeviceManager)
    {
        MfCodecGuids.IMFAttributes? attrs = null;
        MfCodecGuids.IMFMediaType? inType = null;
        try
        {
            var codecApiEarly = _mft as MfCodecGuids.ICodecAPI;
            if (_mft.GetAttributes(out attrs) >= 0 && attrs is not null)
            {
                attrs.SetUINT32(MfCodecGuids.MF_LOW_LATENCY, 1);
                attrs.SetUINT32(MfCodecGuids.CODECAPI_AVDecDisableVideoPostProcessing, 1);

                // Attach DXVA11 hardware acceleration BEFORE SetInputType (~2 ms decode at 3440x1440 vs 73 ms CPU!)
                if (sharedDxgiDeviceManager != IntPtr.Zero &&
                    attrs.GetUINT32(MfCodecGuids.MF_SA_D3D11_AWARE, out uint d3dAware) >= 0 &&
                    d3dAware != 0)
                {
                    attrs.SetUINT32(MfCodecGuids.CODECAPI_AVDecVideoAcceleration_H264, 1);
                    if (codecApiEarly is not null)
                    {
                        var vAccel = MfCodecGuids.VARIANT.FromUInt32(1);
                        codecApiEarly.SetValue(MfCodecGuids.CODECAPI_AVDecVideoAcceleration_H264, ref vAccel);
                    }
                    if (_mft.ProcessMessage(MfCodecGuids.MFT_MESSAGE_SET_D3D_MANAGER, sharedDxgiDeviceManager) >= 0)
                        IsHardwareAccelerated = true;
                }
            }

            if (MfCodecGuids.MFCreateMediaType(out inType) < 0 || inType is null) { LastCreateError = "MFCreateMediaType"; return false; }
            inType.SetGUID(MfCodecGuids.MF_MT_MAJOR_TYPE, MfCodecGuids.MFMediaType_Video);
            inType.SetGUID(MfCodecGuids.MF_MT_SUBTYPE, MfCodecGuids.MFVideoFormat_H264);
            inType.SetUINT32(MfCodecGuids.MF_MT_INTERLACE_MODE, 2);
            inType.SetUINT64(MfCodecGuids.MF_MT_FRAME_SIZE, MfCodecGuids.PackU64((uint)width, (uint)height));
            inType.SetUINT64(MfCodecGuids.MF_MT_FRAME_RATE, MfCodecGuids.PackU64(60, 1));
            inType.SetUINT64(MfCodecGuids.MF_MT_PIXEL_ASPECT_RATIO, MfCodecGuids.PackU64(1, 1));

            int hrIn = _mft.SetInputType(0, inType, 0);
            if (hrIn < 0)
            {
                LastCreateError = $"SetInputType hr=0x{hrIn:X8}";
                return false;
            }

            if (!NegotiateNv12OutputType())
                return false;

            if (_mft is MfCodecGuids.ICodecAPI codecApi)
            {
                var vTrue = MfCodecGuids.VARIANT.FromBool(true);
                if (codecApi.SetValue(MfCodecGuids.CODECAPI_AVLowLatencyMode, ref vTrue) < 0)
                {
                    var vOne = MfCodecGuids.VARIANT.FromUInt32(1);
                    codecApi.SetValue(MfCodecGuids.CODECAPI_AVLowLatencyMode, ref vOne);
                }

                var vNoPp = MfCodecGuids.VARIANT.FromUInt32(1);
                if (codecApi.SetValue(MfCodecGuids.CODECAPI_AVDecDisableVideoPostProcessing, ref vNoPp) < 0)
                    codecApi.SetValue(MfCodecGuids.CODECAPI_AVDecDisableVideoPostProcessing, ref vTrue);

                // Force single worker thread in software mode (eliminates 2-4 frame pipelined DPB lag!)
                if (!IsHardwareAccelerated)
                {
                    var vOneThread = MfCodecGuids.VARIANT.FromUInt32(1);
                    codecApi.SetValue(MfCodecGuids.CODECAPI_AVDecNumWorkerThreads, ref vOneThread);
                    attrs?.SetUINT32(MfCodecGuids.CODECAPI_AVDecNumWorkerThreads, 1);
                }
            }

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

        _cropX = 0;
        _cropY = 0;
        _apertureWidth = _codedWidth;
        _apertureHeight = _codedHeight;

        byte[] areaBytes = new byte[16];
        fixed (byte* pArea = areaBytes)
        {
            if (type.GetBlob(MfCodecGuids.MF_MT_MINIMUM_DISPLAY_APERTURE, (IntPtr)pArea, 16, out uint cbArea) >= 0 && cbArea >= 16 ||
                type.GetBlob(MfCodecGuids.MF_MT_GEOMETRIC_APERTURE, (IntPtr)pArea, 16, out cbArea) >= 0 && cbArea >= 16)
            {
                int offX = Math.Max(0, (int)*(short*)(pArea + 2)) & ~1;
                int offY = Math.Max(0, (int)*(short*)(pArea + 6)) & ~1;
                int areaCx = *(int*)(pArea + 8);
                int areaCy = *(int*)(pArea + 12);
                if (areaCx > 0 && areaCy > 0 && offX + areaCx <= _codedWidth && offY + areaCy <= _codedHeight)
                {
                    _cropX = offX;
                    _cropY = offY;
                    _apertureWidth = areaCx;
                    _apertureHeight = areaCy;
                }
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

    public bool DecodeToGpuSurface(byte[] annexB, int visibleWidth, int visibleHeight, Action<IntPtr, uint, int, int> onGpuNv12Surface, bool isKeyFrame = false)
    {
        LastOutputWasGpuSurface = false;
        LastFailureWasNeedMoreInput = false;
        if (_disposed || !IsHardwareAccelerated || !_mftProvidesOutput || annexB is null || annexB.Length == 0 || onGpuNv12Surface is null)
            return false;

        Width = visibleWidth;
        Height = visibleHeight;

        bool drainedBefore = false;
        if (!FeedDecoderInput(annexB, isKeyFrame, () =>
        {
            drainedBefore = DrainDecodedGpuSurfaces(visibleWidth, visibleHeight, onGpuNv12Surface);
            return drainedBefore ? 1 : 0;
        }))
        {
            return drainedBefore;
        }

        bool drainedAfter = DrainDecodedGpuSurfaces(visibleWidth, visibleHeight, onGpuNv12Surface);
        if (drainedAfter)
            LastFailureWasNeedMoreInput = false;
        return drainedBefore || drainedAfter;
    }

    public bool DecodeFrame(byte[] annexB, int visibleWidth, int visibleHeight, byte[] dstBgra, int dstBgraStride, bool isKeyFrame = false)
    {
        LastOutputWasGpuSurface = false;
        LastFailureWasNeedMoreInput = false;
        if (_disposed || annexB is null || annexB.Length == 0) return false;
        Width = visibleWidth;
        Height = visibleHeight;

        bool drainedBefore = false;
        if (!FeedDecoderInput(annexB, isKeyFrame, () =>
        {
            drainedBefore = DrainDecodedCpuFrames(visibleWidth, visibleHeight, dstBgra, dstBgraStride);
            return drainedBefore ? 1 : 0;
        }))
        {
            return drainedBefore;
        }

        bool drainedAfter = DrainDecodedCpuFrames(visibleWidth, visibleHeight, dstBgra, dstBgraStride);
        if (drainedAfter)
            LastFailureWasNeedMoreInput = false;
        return drainedBefore || drainedAfter;
    }

    private bool FeedDecoderInput(byte[] annexB, bool isKeyFrame, Func<int> allowDrainBeforeRetry)
    {
        MfCodecGuids.IMFMediaBuffer? inBuf = null;
        MfCodecGuids.IMFSample? inSample = null;
        try
        {
            uint totalLen = (uint)(annexB.Length + H264TrailingAud.Length);
            if (MfCodecGuids.MFCreateMemoryBuffer(totalLen, out inBuf) < 0 || inBuf is null) return false;
            if (inBuf.Lock(out IntPtr ptr, out _, out _) < 0) return false;
            try
            {
                Marshal.Copy(annexB, 0, ptr, annexB.Length);
                Marshal.Copy(H264TrailingAud, 0, IntPtr.Add(ptr, annexB.Length), H264TrailingAud.Length);
            }
            finally { inBuf.Unlock(); }
            inBuf.SetCurrentLength(totalLen);

            if (MfCodecGuids.MFCreateSample(out inSample) < 0 || inSample is null) return false;
            inSample.AddBuffer(inBuf);
            inSample.SetSampleTime(_sampleTime100Ns);
            _sampleTime100Ns += 166_667;
            if (isKeyFrame)
                inSample.SetUINT32(MfCodecGuids.MFSampleExtension_CleanPoint, 1);

            int hrIn = _mft.ProcessInput(0, inSample, 0);
            if (hrIn == MfCodecGuids.MF_E_NOTACCEPTING)
            {
                allowDrainBeforeRetry();
                hrIn = _mft.ProcessInput(0, inSample, 0);
            }
            return hrIn >= 0;
        }
        finally
        {
            MfCodecGuids.ReleaseCom(inSample);
            MfCodecGuids.ReleaseCom(inBuf);
        }
    }

    private bool DrainDecodedGpuSurfaces(int visibleWidth, int visibleHeight, Action<IntPtr, uint, int, int> onGpuNv12Surface)
    {
        IntPtr latestSamplePtr = IntPtr.Zero;
        try
        {
            for (int iter = 0; iter < 16; iter++)
            {
                var outBuf = new MfCodecGuids.MFT_OUTPUT_DATA_BUFFER { dwStreamID = 0 };
                int hr = _mft.ProcessOutput(0, 1, ref outBuf, out _);
                if (outBuf.pEvents != IntPtr.Zero)
                    MfCodecGuids.ReleasePtr(ref outBuf.pEvents);

                if (hr == MfCodecGuids.MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    NegotiateNv12OutputType();
                    continue;
                }
                if (hr == MfCodecGuids.MF_E_TRANSFORM_NEED_MORE_INPUT)
                {
                    if (outBuf.pSample != IntPtr.Zero)
                        MfCodecGuids.ReleasePtr(ref outBuf.pSample);
                    if (latestSamplePtr == IntPtr.Zero)
                        LastFailureWasNeedMoreInput = true;
                    break;
                }
                if (hr < 0)
                {
                    if (outBuf.pSample != IntPtr.Zero)
                        MfCodecGuids.ReleasePtr(ref outBuf.pSample);
                    break;
                }

                if (outBuf.pSample != IntPtr.Zero)
                {
                    // Discard older queued frame and keep only the newest decoded surface (zero-lag drain)
                    MfCodecGuids.ReleasePtr(ref latestSamplePtr);
                    latestSamplePtr = outBuf.pSample;
                }
            }

            if (latestSamplePtr == IntPtr.Zero)
                return false;

            var sample = (MfCodecGuids.IMFSample)Marshal.GetObjectForIUnknown(latestSamplePtr);
            MfCodecGuids.IMFMediaBuffer? buf = null;
            IntPtr bufUnknown = IntPtr.Zero;
            IntPtr dxgiBufPtr = IntPtr.Zero;
            IntPtr texPtr = IntPtr.Zero;
            try
            {
                if (sample.GetBufferByIndex(0, out buf) < 0 || buf is null)
                    return false;

                bufUnknown = Marshal.GetIUnknownForObject(buf);
                Guid gDxgi = MfCodecGuids.IID_IMFDXGIBuffer;
                if (Marshal.QueryInterface(bufUnknown, ref gDxgi, out dxgiBufPtr) < 0 || dxgiBufPtr == IntPtr.Zero)
                    return false;

                IntPtr vtbl = Marshal.ReadIntPtr(dxgiBufPtr);
                var getRes = Marshal.GetDelegateForFunctionPointer<DxgiBufGetResourceDel>(Marshal.ReadIntPtr(vtbl, 3 * IntPtr.Size));
                var getSub = Marshal.GetDelegateForFunctionPointer<DxgiBufGetSubresourceIndexDel>(Marshal.ReadIntPtr(vtbl, 4 * IntPtr.Size));

                if (getRes(dxgiBufPtr, MfCodecGuids.IID_ID3D11Texture2D, out texPtr) < 0 || texPtr == IntPtr.Zero)
                    return false;
                uint subIdx = 0;
                getSub(dxgiBufPtr, out subIdx);

                int effW = _apertureWidth > 0 ? Math.Min(visibleWidth, _apertureWidth) : visibleWidth;
                int effH = _apertureHeight > 0 ? Math.Min(visibleHeight, _apertureHeight) : visibleHeight;
                LastOutputWasGpuSurface = true;
                onGpuNv12Surface(texPtr, subIdx, effW, effH);
                return true;
            }
            finally
            {
                MfCodecGuids.ReleasePtr(ref texPtr);
                MfCodecGuids.ReleasePtr(ref dxgiBufPtr);
                MfCodecGuids.ReleasePtr(ref bufUnknown);
                MfCodecGuids.ReleaseCom(buf);
                MfCodecGuids.ReleaseCom(sample);
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            MfCodecGuids.ReleasePtr(ref latestSamplePtr);
        }
    }

    private bool DrainDecodedCpuFrames(int visibleWidth, int visibleHeight, byte[] dstBgra, int dstBgraStride)
    {
        IntPtr latestSamplePtr = IntPtr.Zero;
        MfCodecGuids.IMFSample? latestAllocSample = null;
        MfCodecGuids.IMFMediaBuffer? latestAllocBuf = null;
        IntPtr latestAllocPtr = IntPtr.Zero;

        try
        {
            for (int iter = 0; iter < 16; iter++)
            {
                MfCodecGuids.IMFSample? allocSample = null;
                MfCodecGuids.IMFMediaBuffer? allocBuf = null;
                IntPtr allocPtr = IntPtr.Zero;
                var outBuf = new MfCodecGuids.MFT_OUTPUT_DATA_BUFFER { dwStreamID = 0 };

                if (!_mftProvidesOutput)
                {
                    if (MfCodecGuids.MFCreateSample(out allocSample) < 0 || allocSample is null) break;
                    uint sz = Math.Max(_outputBufSize, (uint)(Math.Max(_outputStride, visibleWidth) * Math.Max(_codedHeight, visibleHeight) * 3 / 2));
                    if (MfCodecGuids.MFCreateMemoryBuffer(sz, out allocBuf) < 0 || allocBuf is null)
                    {
                        MfCodecGuids.ReleaseCom(allocSample);
                        break;
                    }
                    allocSample.AddBuffer(allocBuf);
                    allocPtr = Marshal.GetIUnknownForObject(allocSample);
                    outBuf.pSample = allocPtr;
                }

                int hr = _mft.ProcessOutput(0, 1, ref outBuf, out _);
                if (outBuf.pEvents != IntPtr.Zero)
                    MfCodecGuids.ReleasePtr(ref outBuf.pEvents);

                if (hr == MfCodecGuids.MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    if (allocPtr != IntPtr.Zero) MfCodecGuids.ReleasePtr(ref allocPtr);
                    MfCodecGuids.ReleaseCom(allocBuf);
                    MfCodecGuids.ReleaseCom(allocSample);
                    NegotiateNv12OutputType();
                    continue;
                }
                if (hr == MfCodecGuids.MF_E_TRANSFORM_NEED_MORE_INPUT || hr < 0)
                {
                    if (_mftProvidesOutput && outBuf.pSample != IntPtr.Zero)
                        MfCodecGuids.ReleasePtr(ref outBuf.pSample);
                    if (allocPtr != IntPtr.Zero) MfCodecGuids.ReleasePtr(ref allocPtr);
                    MfCodecGuids.ReleaseCom(allocBuf);
                    MfCodecGuids.ReleaseCom(allocSample);
                    if (hr == MfCodecGuids.MF_E_TRANSFORM_NEED_MORE_INPUT && latestSamplePtr == IntPtr.Zero)
                        LastFailureWasNeedMoreInput = true;
                    break;
                }

                if (outBuf.pSample == IntPtr.Zero)
                {
                    if (allocPtr != IntPtr.Zero) MfCodecGuids.ReleasePtr(ref allocPtr);
                    MfCodecGuids.ReleaseCom(allocBuf);
                    MfCodecGuids.ReleaseCom(allocSample);
                    continue;
                }

                if (_mftProvidesOutput)
                {
                    MfCodecGuids.ReleasePtr(ref latestSamplePtr);
                    latestSamplePtr = outBuf.pSample;
                }
                else
                {
                    if (latestAllocPtr != IntPtr.Zero) MfCodecGuids.ReleasePtr(ref latestAllocPtr);
                    MfCodecGuids.ReleaseCom(latestAllocBuf);
                    MfCodecGuids.ReleaseCom(latestAllocSample);
                    latestAllocSample = allocSample;
                    latestAllocBuf = allocBuf;
                    latestAllocPtr = allocPtr;
                    latestSamplePtr = allocPtr;
                }
            }

            if (latestSamplePtr == IntPtr.Zero)
                return false;

            var sample = (MfCodecGuids.IMFSample)Marshal.GetObjectForIUnknown(latestSamplePtr);
            MfCodecGuids.IMFMediaBuffer? contiguous = null;
            try
            {
                if (sample.ConvertToContiguousBuffer(out contiguous) < 0 || contiguous is null)
                    return false;
                if (contiguous.Lock(out IntPtr pData, out _, out uint curLen) < 0 || curLen == 0)
                    return false;
                try
                {
                    int effW = _apertureWidth > 0 ? Math.Min(visibleWidth, _apertureWidth) : visibleWidth;
                    int effH = _apertureHeight > 0 ? Math.Min(visibleHeight, _apertureHeight) : visibleHeight;
                    int stride = Math.Max(_outputStride, effW);
                    int planeH = _codedHeight;
                    if (stride > 0 && curLen > 0)
                    {
                        int inferredH = (int)((curLen * 2) / (uint)(stride * 3));
                        if (inferredH >= effH) planeH = inferredH;
                    }
                    int planeUvStart = stride * Math.Max(planeH, effH);
                    if (planeUvStart + stride * (effH / 2) > curLen)
                        planeUvStart = stride * effH;

                    int cx = _cropX & ~1;
                    int cy = _cropY & ~1;
                    if (cx + effW > stride || cy + effH > Math.Max(planeH, effH))
                    {
                        cx = 0;
                        cy = 0;
                    }
                    int yStart = cy * stride + cx;
                    int uvRelOffset = planeUvStart + (cy >> 1) * stride + cx - yStart;

                    fixed (byte* pDst = dstBgra)
                        PixelColorConverter.Nv12PtrToBgraPtr((byte*)pData + yStart, effW, effH, stride, uvRelOffset, pDst, dstBgraStride);

                    return true;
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
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            if (_mftProvidesOutput)
                MfCodecGuids.ReleasePtr(ref latestSamplePtr);
            if (latestAllocPtr != IntPtr.Zero) MfCodecGuids.ReleasePtr(ref latestAllocPtr);
            MfCodecGuids.ReleaseCom(latestAllocBuf);
            MfCodecGuids.ReleaseCom(latestAllocSample);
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
