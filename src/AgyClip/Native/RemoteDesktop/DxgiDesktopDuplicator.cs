using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using AgyClip.Models;
using AgyClip.Services;

namespace AgyClip.Native.RemoteDesktop;

public sealed class RemoteCapturedCursor
{
    public bool Visible { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public bool ShapeChanged { get; set; }
    public ulong ShapeHash { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int HotX { get; set; }
    public int HotY { get; set; }
    public RemoteCursorPixelFormat Format { get; set; }
    public byte[]? BgraPixels { get; set; }
}

public enum CaptureFrameStatus
{
    NoChange = 0,
    Updated = 1,
    AccessLost = 2,
    FatalError = 3
}

public interface IRemoteScreenCapturer : IDisposable
{
    int Width { get; }
    int Height { get; }
    int Stride { get; }
    bool IsHardwareAccelerated { get; }
    bool SupportsSeparateCursor { get; }

    CaptureFrameStatus TryCaptureFrame(
        int timeoutMs,
        byte[] destinationBgra,
        List<Rectangle> dirtyRectsOut,
        out RemoteCapturedCursor? cursorUpdate);
}

/// <summary>
/// Tier-1 Windows DXGI Desktop Duplication capturer (IDXGIOutput5::DuplicateOutput1 / IDXGIOutput1::DuplicateOutput).
/// Handles HDR/WCG displays cleanly by requesting R16G16B16A16_FLOAT when HDR is active and tone-mapping scRGB linear
/// light normalized by Windows' live SDRWhiteLevel into crisp SDR sRGB BGRA32 in parallel (~1-2ms at 3440x1440).
/// </summary>
public sealed unsafe class DxgiDesktopDuplicator : IRemoteScreenCapturer
{
    private const int D3D_DRIVER_TYPE_UNKNOWN = 0;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_CREATE_DEVICE_VIDEO_SUPPORT = 0x800;
    private const uint D3D11_SDK_VERSION = 7;
    private const uint D3D11_USAGE_DEFAULT = 0;
    private const uint D3D11_USAGE_STAGING = 3;
    private const uint D3D11_BIND_SHADER_RESOURCE = 0x8;
    private const uint D3D11_BIND_RENDER_TARGET = 0x20;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_MAP_READ = 1;

    private const uint DXGI_FORMAT_R16G16B16A16_FLOAT = 10;
    private const uint DXGI_FORMAT_R10G10B10A2_UNORM = 24;
    private const uint DXGI_FORMAT_R8G8B8A8_UNORM = 28;
    private const uint DXGI_FORMAT_R8G8B8A8_UNORM_SRGB = 29;
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM_SRGB = 91;

    private const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
    private const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
    private const int DXGI_ERROR_INVALID_CALL = unchecked((int)0x887A0001);
    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);

    private const uint DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME = 0x1;
    private const uint DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR = 0x2;
    private const uint DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR = 0x4;

    private const uint QDC_ONLY_ACTIVE_PATHS = 2;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO = 9;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL = 11;

    private const int ParallelHeightThreshold = 360;
    private const int RowsPerBand = 64;

    private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IID_IDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static readonly Guid IID_IDXGIOutput5 = new("80A07424-AB52-42EB-833C-0C42FD282D98");
    private static readonly Guid IID_IDXGIOutput6 = new("068346e8-aaec-4b84-add7-137f513f77a1");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid IID_ID3D10Multithread = new("9B7E4E00-342C-4106-A19F-4F2704F689F0");

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(in Guid riid, out IntPtr ppFactory);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(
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

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SDR_WHITE_LEVEL requestPacket);

    [StructLayout(LayoutKind.Sequential)] private struct LUID { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential)] private struct DISPLAYCONFIG_RATIONAL { public uint Numerator; public uint Denominator; }
    [StructLayout(LayoutKind.Sequential)] private struct DISPLAYCONFIG_PATH_SOURCE_INFO { public LUID adapterId; public uint id; public uint modeInfoIdx; public uint statusFlags; }
    [StructLayout(LayoutKind.Sequential)] private struct DISPLAYCONFIG_PATH_TARGET_INFO { public LUID adapterId; public uint id; public uint modeInfoIdx; public uint outputTechnology; public uint rotation; public uint scaling; public DISPLAYCONFIG_RATIONAL refreshRate; public uint scanLineOrdering; public int targetAvailable; public uint statusFlags; }
    [StructLayout(LayoutKind.Sequential)] private struct DISPLAYCONFIG_PATH_INFO { public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo; public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo; public uint flags; }
    [StructLayout(LayoutKind.Sequential, Size = 64)] private struct DISPLAYCONFIG_MODE_INFO { public uint infoType; public uint id; public LUID adapterId; }
    [StructLayout(LayoutKind.Sequential)] private struct DISPLAYCONFIG_DEVICE_INFO_HEADER { public uint type; public uint size; public LUID adapterId; public uint id; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string viewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint value;
        public uint colorEncoding;
        public uint bitsPerColorChannel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_SDR_WHITE_LEVEL
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint SDRWhiteLevel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_OUTPUT_DESC
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public RECT DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_OUTPUT_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public RECT DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
        public uint BitsPerColor;
        public uint ColorSpace;
        public float RedPrimaryX;
        public float RedPrimaryY;
        public float GreenPrimaryX;
        public float GreenPrimaryY;
        public float BluePrimaryX;
        public float BluePrimaryY;
        public float WhitePointX;
        public float WhitePointY;
        public float MinLuminance;
        public float MaxLuminance;
        public float MaxFullFrameLuminance;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_OUTDUPL_POINTER_POSITION
    {
        public POINT Position;
        public int Visible;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_OUTDUPL_FRAME_INFO
    {
        public long LastPresentTime;
        public long LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced;
        public int ProtectedContentMaskedOut;
        public DXGI_OUTDUPL_POINTER_POSITION PointerPosition;
        public uint TotalMetadataBufferSize;
        public uint PointerShapeBufferSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_OUTDUPL_POINTER_SHAPE_INFO
    {
        public uint Type;
        public uint Width;
        public uint Height;
        public uint Pitch;
        public POINT HotSpot;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_OUTDUPL_MOVE_RECT
    {
        public POINT SourcePoint;
        public RECT DestinationRect;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_SAMPLE_DESC
    {
        public uint Count;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public DXGI_SAMPLE_DESC SampleDesc;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    // Raw COM vtable delegates (zero RCW cross-thread marshalling overhead)
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr self, uint adapter, out IntPtr ppAdapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumOutputsDelegate(IntPtr self, uint output, out IntPtr ppOutput);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int OutputGetDescDelegate(IntPtr self, out DXGI_OUTPUT_DESC desc);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Output6GetDesc1Delegate(IntPtr self, out DXGI_OUTPUT_DESC1 desc);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DuplicateOutputDelegate(IntPtr self, IntPtr pDevice, out IntPtr ppDuplication);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DuplicateOutput1Delegate(IntPtr self, IntPtr pDevice, uint flags, uint supportedFormatsCount, [In, MarshalAs(UnmanagedType.LPArray)] uint[] supportedFormats, out IntPtr ppOutputDuplication);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AcquireNextFrameDelegate(IntPtr self, uint timeoutMs, out DXGI_OUTDUPL_FRAME_INFO info, out IntPtr ppResource);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetFrameDirtyRectsDelegate(IntPtr self, uint bufSize, IntPtr pRects, out uint requiredSize);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetFrameMoveRectsDelegate(IntPtr self, uint bufSize, IntPtr pRects, out uint requiredSize);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetFramePointerShapeDelegate(IntPtr self, uint bufSize, IntPtr pBuf, out uint requiredSize, out DXGI_OUTDUPL_POINTER_SHAPE_INFO shapeInfo);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReleaseFrameDelegate(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void Texture2DGetDescDelegate(IntPtr self, out D3D11_TEXTURE2D_DESC desc);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateTexture2DDelegate(IntPtr self, ref D3D11_TEXTURE2D_DESC desc, IntPtr initialData, out IntPtr ppTex);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CopyResourceDelegate(IntPtr self, IntPtr pDst, IntPtr pSrc);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ContextMapDelegate(IntPtr self, IntPtr pRes, uint subresource, uint mapType, uint mapFlags, out D3D11_MAPPED_SUBRESOURCE mapped);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ContextUnmapDelegate(IntPtr self, IntPtr pRes, uint subresource);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetMultithreadProtectedDelegate(IntPtr self, [MarshalAs(UnmanagedType.Bool)] bool bMTProtect);

    private IntPtr _device;
    private IntPtr _context;
    private IntPtr _duplication;
    private IntPtr _stagingTex;
    private IntPtr _lastGpuBgraTex;
    private int _lastGpuW;
    private int _lastGpuH;
    private bool _hasValidLastGpuFrame;
    private uint _stagingFormat;
    private int _stagingWidth;
    private int _stagingHeight;
    private readonly RemoteDisplayInfo _targetDisplay;
    private readonly bool _hdrEnabled;
    private readonly double _sdrWhiteScale;
    private byte[]? _halfToSrgbLut;
    private byte[]? _pqToSrgbLut;
    private byte[] _metaBuffer = new byte[4096];
    private byte[] _pointerBuffer = new byte[16384];
    private ulong _lastCursorHash;
    private bool _hasCapturedFirstFrame;
    private bool _disposed;

    public int Width { get; }
    public int Height { get; }
    public int Stride => Width * 4;
    public bool IsHardwareAccelerated => true;
    public bool SupportsSeparateCursor => true;
    public bool IsHdrToneMappingActive => _hdrEnabled;
    public double SdrWhiteScale => _sdrWhiteScale;
    public IntPtr D3D11Device => _device;
    public IntPtr D3D11Context => _context;
    public bool HasValidLastGpuFrame => _hasValidLastGpuFrame && _lastGpuBgraTex != IntPtr.Zero;
    public RemoteDisplayInfo DisplayBounds => _targetDisplay;

    private DxgiDesktopDuplicator(
        IntPtr device,
        IntPtr context,
        IntPtr duplication,
        int width,
        int height,
        bool hdrEnabled,
        double sdrWhiteScale,
        RemoteDisplayInfo targetDisplay)
    {
        _device = device;
        _context = context;
        _duplication = duplication;
        Width = width;
        Height = height;
        _hdrEnabled = hdrEnabled;
        _sdrWhiteScale = sdrWhiteScale;
        _targetDisplay = targetDisplay;
    }

    public static (bool HdrEnabled, double SdrWhiteScale) QueryDisplayHdrInfo(string? gdiDeviceName)
    {
        try
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint np, out uint nm) != 0 || np == 0)
                return (false, 1.0);

            var paths = new DISPLAYCONFIG_PATH_INFO[np];
            var modes = new DISPLAYCONFIG_MODE_INFO[nm];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero) != 0)
                return (false, 1.0);

            for (int i = 0; i < np; i++)
            {
                var sn = new DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                sn.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                sn.header.size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>();
                sn.header.adapterId = paths[i].sourceInfo.adapterId;
                sn.header.id = paths[i].sourceInfo.id;
                if (DisplayConfigGetDeviceInfo(ref sn) != 0)
                    continue;

                if (!string.IsNullOrWhiteSpace(gdiDeviceName) &&
                    !string.Equals(sn.viewGdiDeviceName?.Trim(), gdiDeviceName!.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var ac = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO();
                ac.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO;
                ac.header.size = (uint)Marshal.SizeOf<DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO>();
                ac.header.adapterId = paths[i].targetInfo.adapterId;
                ac.header.id = paths[i].targetInfo.id;
                bool hdrEnabled = DisplayConfigGetDeviceInfo(ref ac) == 0 && (ac.value & 2U) != 0;

                double scale = hdrEnabled ? 3.0 : 1.0;
                var wl = new DISPLAYCONFIG_SDR_WHITE_LEVEL();
                wl.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL;
                wl.header.size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SDR_WHITE_LEVEL>();
                wl.header.adapterId = paths[i].targetInfo.adapterId;
                wl.header.id = paths[i].targetInfo.id;
                if (DisplayConfigGetDeviceInfo(ref wl) == 0 && wl.SDRWhiteLevel >= 1000)
                    scale = wl.SDRWhiteLevel / 1000.0;

                scale = Math.Max(1.0, Math.Min(12.5, scale));
                return (hdrEnabled, scale);
            }
        }
        catch { }
        return (false, 1.0);
    }

    public static float HalfToFloat(ushort h)
    {
        uint sign = (uint)(h >> 15) & 1U;
        uint exp = (uint)(h >> 10) & 0x1FU;
        uint mant = (uint)h & 0x3FFU;

        if (exp == 0)
        {
            if (mant == 0) return 0f;
            float sub = (float)(mant * (1.0 / 16777216.0)); // mant * 2^-24
            return sign != 0 ? -sub : sub;
        }
        if (exp == 31)
        {
            if (mant != 0) return float.NaN;
            return sign != 0 ? float.NegativeInfinity : float.PositiveInfinity;
        }

        uint bits = (sign << 31) | ((exp + 112U) << 23) | (mant << 13);
        return *(float*)&bits;
    }

    public static byte[] BuildHalfFloatToSrgbLut(double sdrWhiteScale)
    {
        double scale = Math.Max(1.0, sdrWhiteScale);
        var lut = new byte[65536];
        for (int i = 0; i < 65536; i++)
        {
            float val = HalfToFloat((ushort)i);
            if (float.IsNaN(val) || val <= 0f)
            {
                lut[i] = 0;
                continue;
            }
            if (float.IsPositiveInfinity(val))
            {
                lut[i] = 255;
                continue;
            }

            double c = val / scale;
            lut[i] = LinearToSrgbByte(c);
        }
        return lut;
    }

    public static byte[] BuildPq10BitToSrgbLut(double sdrWhiteScale)
    {
        const double m1 = 2610.0 / 16384.0;
        const double m2 = (2523.0 / 4096.0) * 128.0;
        const double c1 = 3424.0 / 4096.0;
        const double c2 = (2413.0 / 4096.0) * 32.0;
        const double c3 = (2392.0 / 4096.0) * 32.0;

        double whiteNits = 80.0 * Math.Max(1.0, sdrWhiteScale);
        var lut = new byte[1024];
        for (int i = 0; i < 1024; i++)
        {
            double v = i / 1023.0;
            double vp = Math.Pow(v, 1.0 / m2);
            double num = Math.Max(0.0, vp - c1);
            double den = c2 - c3 * vp;
            if (den <= 1e-12)
            {
                lut[i] = 255;
                continue;
            }
            double nits = 10000.0 * Math.Pow(num / den, 1.0 / m1);
            lut[i] = LinearToSrgbByte(nits / whiteNits);
        }
        return lut;
    }

    private static byte LinearToSrgbByte(double c)
    {
        if (c <= 0.0 || double.IsNaN(c)) return 0;
        if (c >= 1.0) return 255;
        double srgb = c <= 0.0031308
            ? 12.92 * c
            : 1.055 * Math.Pow(c, 1.0 / 2.4) - 0.055;
        int b = (int)Math.Round(srgb * 255.0);
        return b <= 0 ? (byte)0 : (b >= 255 ? (byte)255 : (byte)b);
    }

    public static DxgiDesktopDuplicator? TryCreate(RemoteDisplayInfo targetDisplay)
    {
        IntPtr factory = IntPtr.Zero;
        IntPtr matchedAdapter = IntPtr.Zero;
        IntPtr matchedOutput = IntPtr.Zero;
        IntPtr output1 = IntPtr.Zero;
        IntPtr output5 = IntPtr.Zero;
        IntPtr device = IntPtr.Zero;
        IntPtr context = IntPtr.Zero;
        IntPtr duplication = IntPtr.Zero;

        try
        {
            if (CreateDXGIFactory1(IID_IDXGIFactory1, out factory) < 0 || factory == IntPtr.Zero)
                return null;

            var enumAdapters1 = GetVtbl<EnumAdapters1Delegate>(factory, 12);

            for (uint aIdx = 0; ; aIdx++)
            {
                int hrA = enumAdapters1(factory, aIdx, out IntPtr adapter);
                if (hrA == DXGI_ERROR_NOT_FOUND || hrA < 0 || adapter == IntPtr.Zero)
                    break;

                bool keepAdapter = false;
                try
                {
                    var enumOutputs = GetVtbl<EnumOutputsDelegate>(adapter, 7);
                    for (uint oIdx = 0; ; oIdx++)
                    {
                        int hrO = enumOutputs(adapter, oIdx, out IntPtr output);
                        if (hrO == DXGI_ERROR_NOT_FOUND || hrO < 0 || output == IntPtr.Zero)
                            break;

                        var getDesc = GetVtbl<OutputGetDescDelegate>(output, 7);
                        if (getDesc(output, out var desc) >= 0 && desc.AttachedToDesktop != 0)
                        {
                            bool matchByName = !string.IsNullOrWhiteSpace(targetDisplay.DeviceName) &&
                                               string.Equals(desc.DeviceName?.Trim(), targetDisplay.DeviceName.Trim(), StringComparison.OrdinalIgnoreCase);
                            bool matchByRect = desc.DesktopCoordinates.Left == targetDisplay.Left &&
                                               desc.DesktopCoordinates.Top == targetDisplay.Top &&
                                               (desc.DesktopCoordinates.Right - desc.DesktopCoordinates.Left) == targetDisplay.Width &&
                                               (desc.DesktopCoordinates.Bottom - desc.DesktopCoordinates.Top) == targetDisplay.Height;

                            if (matchByName || matchByRect)
                            {
                                matchedAdapter = adapter;
                                matchedOutput = output;
                                keepAdapter = true;
                                break;
                            }
                        }

                        SafeRelease(ref output);
                    }
                }
                finally
                {
                    if (!keepAdapter) SafeRelease(ref adapter);
                }

                if (matchedOutput != IntPtr.Zero)
                    break;
            }

            if (matchedAdapter == IntPtr.Zero || matchedOutput == IntPtr.Zero)
                return null;

            int hrDev = D3D11CreateDevice(
                matchedAdapter,
                D3D_DRIVER_TYPE_UNKNOWN,
                IntPtr.Zero,
                D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                IntPtr.Zero,
                0,
                D3D11_SDK_VERSION,
                out device,
                out _,
                out context);
            if (hrDev < 0 || device == IntPtr.Zero || context == IntPtr.Zero)
                return null;

            Guid mtGuid = IID_ID3D10Multithread;
            if (Marshal.QueryInterface(device, ref mtGuid, out IntPtr mtPtr) >= 0 && mtPtr != IntPtr.Zero)
            {
                try { GetVtbl<SetMultithreadProtectedDelegate>(mtPtr, 5)(mtPtr, true); }
                finally { SafeRelease(ref mtPtr); }
            }

            var getOutDesc = GetVtbl<OutputGetDescDelegate>(matchedOutput, 7);
            getOutDesc(matchedOutput, out var finalDesc);
            int w = Math.Max(1, finalDesc.DesktopCoordinates.Right - finalDesc.DesktopCoordinates.Left);
            int h = Math.Max(1, finalDesc.DesktopCoordinates.Bottom - finalDesc.DesktopCoordinates.Top);

            var (hdrEnabled, sdrWhiteScale) = QueryDisplayHdrInfo(finalDesc.DeviceName);
            bool isWcgOrHdr = hdrEnabled;
            Guid out6Guid = IID_IDXGIOutput6;
            if (Marshal.QueryInterface(matchedOutput, ref out6Guid, out IntPtr output6) >= 0 && output6 != IntPtr.Zero)
            {
                try
                {
                    if (GetVtbl<Output6GetDesc1Delegate>(output6, 27)(output6, out var desc1) >= 0 && desc1.ColorSpace != 0)
                        isWcgOrHdr = true;
                }
                finally
                {
                    SafeRelease(ref output6);
                }
            }

            // Prefer IDXGIOutput5::DuplicateOutput1 (slot 26) so HDR or Win11 ACM/WCG displays yield linear FP16
            // scRGB instead of darkened/clipped 8-bit BGRA8!
            Guid out5Guid = IID_IDXGIOutput5;
            if (Marshal.QueryInterface(matchedOutput, ref out5Guid, out output5) >= 0 && output5 != IntPtr.Zero)
            {
                uint[] formats = isWcgOrHdr
                    ? new[] { DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_B8G8R8A8_UNORM }
                    : new[] { DXGI_FORMAT_B8G8R8A8_UNORM };
                var dup1Fn = GetVtbl<DuplicateOutput1Delegate>(output5, 26);
                if (dup1Fn(output5, device, 0, (uint)formats.Length, formats, out duplication) < 0)
                    duplication = IntPtr.Zero;
            }

            if (duplication == IntPtr.Zero)
            {
                Guid out1Guid = IID_IDXGIOutput1;
                if (Marshal.QueryInterface(matchedOutput, ref out1Guid, out output1) < 0 || output1 == IntPtr.Zero)
                    return null;

                var dupFn = GetVtbl<DuplicateOutputDelegate>(output1, 22);
                if (dupFn(output1, device, out duplication) < 0 || duplication == IntPtr.Zero)
                    return null;
            }

            var actualBounds = new RemoteDisplayInfo
            {
                Index = targetDisplay.Index,
                DeviceName = finalDesc.DeviceName ?? targetDisplay.DeviceName,
                Left = finalDesc.DesktopCoordinates.Left,
                Top = finalDesc.DesktopCoordinates.Top,
                Width = w,
                Height = h,
                IsPrimary = targetDisplay.IsPrimary
            };

            var result = new DxgiDesktopDuplicator(device, context, duplication, w, h, hdrEnabled, sdrWhiteScale, actualBounds);
            device = context = duplication = IntPtr.Zero;
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            SafeRelease(ref duplication);
            SafeRelease(ref context);
            SafeRelease(ref device);
            SafeRelease(ref output5);
            SafeRelease(ref output1);
            SafeRelease(ref matchedOutput);
            SafeRelease(ref matchedAdapter);
            SafeRelease(ref factory);
        }
    }

    public CaptureFrameStatus TryCaptureFrame(
        int timeoutMs,
        byte[] destinationBgra,
        List<Rectangle> dirtyRectsOut,
        out RemoteCapturedCursor? cursorUpdate) =>
        TryCaptureFrame(timeoutMs, destinationBgra, dirtyRectsOut, out cursorUpdate, onGpuBgraTexture: null);

    public CaptureFrameStatus TryCaptureFrame(
        int timeoutMs,
        byte[] destinationBgra,
        List<Rectangle> dirtyRectsOut,
        out RemoteCapturedCursor? cursorUpdate,
        Func<IntPtr, uint, bool>? onGpuBgraTexture)
    {
        dirtyRectsOut.Clear();
        cursorUpdate = null;

        if (_disposed || _duplication == IntPtr.Zero)
            return CaptureFrameStatus.FatalError;
        if (onGpuBgraTexture is null && destinationBgra.Length < Stride * Height)
            return CaptureFrameStatus.FatalError;

        var acquireFn = GetVtbl<AcquireNextFrameDelegate>(_duplication, 8);
        int hr = acquireFn(_duplication, (uint)Math.Max(0, timeoutMs), out var frameInfo, out IntPtr resource);
        if (hr == DXGI_ERROR_WAIT_TIMEOUT)
            return CaptureFrameStatus.NoChange;
        if (hr == DXGI_ERROR_ACCESS_LOST || hr == DXGI_ERROR_INVALID_CALL)
            return CaptureFrameStatus.AccessLost;
        if (hr < 0)
            return CaptureFrameStatus.FatalError;

        IntPtr desktopTex = IntPtr.Zero;
        try
        {
            if (frameInfo.LastMouseUpdateTime != 0 || frameInfo.PointerShapeBufferSize > 0)
            {
                cursorUpdate = new RemoteCapturedCursor
                {
                    Visible = frameInfo.PointerPosition.Visible != 0,
                    X = frameInfo.PointerPosition.Position.X,
                    Y = frameInfo.PointerPosition.Position.Y,
                    ShapeHash = _lastCursorHash
                };

                if (frameInfo.PointerShapeBufferSize > 0)
                    TryExtractCursorShape(frameInfo.PointerShapeBufferSize, cursorUpdate);
            }

            if (frameInfo.AccumulatedFrames == 0 && (_hasCapturedFirstFrame || frameInfo.LastPresentTime == 0))
                return CaptureFrameStatus.NoChange;

            if (resource == IntPtr.Zero)
                return CaptureFrameStatus.NoChange;

            Guid texGuid = IID_ID3D11Texture2D;
            if (Marshal.QueryInterface(resource, ref texGuid, out desktopTex) < 0 || desktopTex == IntPtr.Zero)
                return CaptureFrameStatus.FatalError;

            // Zero-copy GPU fast path: hand BGRA8, HDR FP16 scRGB, or 10-bit surfaces directly to caller
            // (D3D11 tone-mapper shader + VideoProcessor -> 4-slot NV12 ring) without CPU staging map or PCIe readback!
            if (onGpuBgraTexture is not null)
            {
                GetVtbl<Texture2DGetDescDelegate>(desktopTex, 10)(desktopTex, out var gpuDesc);
                bool supportedGpuFmt = gpuDesc.Format is DXGI_FORMAT_B8G8R8A8_UNORM
                    or DXGI_FORMAT_B8G8R8A8_UNORM_SRGB
                    or DXGI_FORMAT_R16G16B16A16_FLOAT
                    or DXGI_FORMAT_R10G10B10A2_UNORM;
                if (supportedGpuFmt && (int)gpuDesc.Width == Width && (int)gpuDesc.Height == Height)
                {
                    if (onGpuBgraTexture(desktopTex, gpuDesc.Format))
                    {
                        _hasCapturedFirstFrame = true;
                        return CaptureFrameStatus.Updated;
                    }
                }
            }

            if (destinationBgra.Length < Stride * Height)
                return CaptureFrameStatus.FatalError;

            EnsureStagingTexture(desktopTex);
            if (_stagingTex == IntPtr.Zero)
                return CaptureFrameStatus.FatalError;

            if (!_hasCapturedFirstFrame || frameInfo.TotalMetadataBufferSize == 0)
            {
                dirtyRectsOut.Add(new Rectangle(0, 0, Width, Height));
            }
            else
            {
                CollectDirtyAndMoveRects(frameInfo.TotalMetadataBufferSize, dirtyRectsOut);
                if (dirtyRectsOut.Count == 0)
                    dirtyRectsOut.Add(new Rectangle(0, 0, Width, Height));
            }

            var copyRes = GetVtbl<CopyResourceDelegate>(_context, 47);
            copyRes(_context, _stagingTex, desktopTex);

            var mapFn = GetVtbl<ContextMapDelegate>(_context, 14);
            var unmapFn = GetVtbl<ContextUnmapDelegate>(_context, 15);
            if (mapFn(_context, _stagingTex, 0, D3D11_MAP_READ, 0, out var mapped) < 0 || mapped.pData == IntPtr.Zero)
                return CaptureFrameStatus.AccessLost;

            try
            {
                CopyMappedSurfaceToBgra((byte*)mapped.pData, (int)mapped.RowPitch, _stagingFormat, _stagingWidth, _stagingHeight, destinationBgra);
            }
            finally
            {
                unmapFn(_context, _stagingTex, 0);
            }

            _hasCapturedFirstFrame = true;
            return CaptureFrameStatus.Updated;
        }
        finally
        {
            SafeRelease(ref desktopTex);
            SafeRelease(ref resource);
            try { GetVtbl<ReleaseFrameDelegate>(_duplication, 14)(_duplication); } catch { }
        }
    }

    public bool TryReprocessLastGpuFrame(Func<IntPtr, uint, bool> onGpuBgraTexture)
    {
        if (_disposed || !_hasValidLastGpuFrame || _lastGpuBgraTex == IntPtr.Zero || onGpuBgraTexture is null)
            return false;
        return onGpuBgraTexture(_lastGpuBgraTex, DXGI_FORMAT_B8G8R8A8_UNORM);
    }

    public bool TryBootstrapInitialFrameGdi(byte[] destinationBgra)
    {
        if (_disposed || destinationBgra.Length < Stride * Height)
            return false;
        try
        {
            using var gdi = new GdiDirtyTileCapturer(_targetDisplay);
            var rects = new List<Rectangle>(4);
            var status = gdi.TryCaptureFrame(0, destinationBgra, rects, out _);
            if (status == CaptureFrameStatus.Updated)
            {
                _hasCapturedFirstFrame = true;
                return true;
            }
        }
        catch { }
        return false;
    }

    private bool EnsureLastGpuBgraTexture(int width, int height)
    {
        if (_lastGpuBgraTex != IntPtr.Zero && _lastGpuW == width && _lastGpuH == height)
            return true;

        SafeRelease(ref _lastGpuBgraTex);
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET
        };
        if (GetVtbl<CreateTexture2DDelegate>(_device, 5)(_device, ref desc, IntPtr.Zero, out _lastGpuBgraTex) < 0 ||
            _lastGpuBgraTex == IntPtr.Zero)
            return false;

        _lastGpuW = width;
        _lastGpuH = height;
        return true;
    }

    private void CopyMappedSurfaceToBgra(
        byte* pSrcBase,
        int srcPitch,
        uint dxgiFormat,
        int texW,
        int texH,
        byte[] destinationBgra)
    {
        int copyW = Math.Min(Width, texW);
        int copyH = Math.Min(Height, texH);
        int rowBytes = Width * 4;

        fixed (byte* pDstBase = destinationBgra)
        {
            if (dxgiFormat is DXGI_FORMAT_B8G8R8A8_UNORM or DXGI_FORMAT_B8G8R8A8_UNORM_SRGB)
            {
                if (srcPitch < copyW * 4) return;
                int copyRowBytes = copyW * 4;
                if (srcPitch == rowBytes && copyW == Width && copyH == Height)
                {
                    Buffer.MemoryCopy(pSrcBase, pDstBase, (long)copyH * rowBytes, (long)copyH * rowBytes);
                }
                else
                {
                    for (int y = 0; y < copyH; y++)
                        Buffer.MemoryCopy(pSrcBase + y * srcPitch, pDstBase + y * rowBytes, copyRowBytes, copyRowBytes);
                }
                return;
            }

            if (dxgiFormat == DXGI_FORMAT_R16G16B16A16_FLOAT)
            {
                if (srcPitch < copyW * 8) return;
                _halfToSrgbLut ??= BuildHalfFloatToSrgbLut(_sdrWhiteScale);
                var lut = _halfToSrgbLut;
                IntPtr srcIntPtr = (IntPtr)pSrcBase;
                IntPtr dstIntPtr = (IntPtr)pDstBase;
                fixed (byte* pLut = lut)
                {
                    IntPtr lutIntPtr = (IntPtr)pLut;
                    RunRowBands(copyH, (yStart, yEnd) =>
                    {
                        byte* sBase = (byte*)srcIntPtr;
                        byte* dBase = (byte*)dstIntPtr;
                        byte* table = (byte*)lutIntPtr;
                        for (int y = yStart; y < yEnd; y++)
                        {
                            ushort* srcRow = (ushort*)(sBase + y * srcPitch);
                            uint* dstRow = (uint*)(dBase + y * rowBytes);
                            for (int x = 0; x < copyW; x++)
                            {
                                int off = x << 2;
                                uint r = table[srcRow[off]];
                                uint g = table[srcRow[off + 1]];
                                uint b = table[srcRow[off + 2]];
                                dstRow[x] = 0xFF000000U | (r << 16) | (g << 8) | b;
                            }
                        }
                    });
                }
                return;
            }

            if (dxgiFormat == DXGI_FORMAT_R10G10B10A2_UNORM)
            {
                if (srcPitch < copyW * 4) return;
                if (_hdrEnabled)
                {
                    _pqToSrgbLut ??= BuildPq10BitToSrgbLut(_sdrWhiteScale);
                    var lut = _pqToSrgbLut;
                    IntPtr srcIntPtr = (IntPtr)pSrcBase;
                    IntPtr dstIntPtr = (IntPtr)pDstBase;
                    fixed (byte* pLut = lut)
                    {
                        IntPtr lutIntPtr = (IntPtr)pLut;
                        RunRowBands(copyH, (yStart, yEnd) =>
                        {
                            byte* sBase = (byte*)srcIntPtr;
                            byte* dBase = (byte*)dstIntPtr;
                            byte* table = (byte*)lutIntPtr;
                            for (int y = yStart; y < yEnd; y++)
                            {
                                uint* srcRow = (uint*)(sBase + y * srcPitch);
                                uint* dstRow = (uint*)(dBase + y * rowBytes);
                                for (int x = 0; x < copyW; x++)
                                {
                                    uint p = srcRow[x];
                                    uint r = table[p & 0x3FFU];
                                    uint g = table[(p >> 10) & 0x3FFU];
                                    uint b = table[(p >> 20) & 0x3FFU];
                                    dstRow[x] = 0xFF000000U | (r << 16) | (g << 8) | b;
                                }
                            }
                        });
                    }
                }
                else
                {
                    IntPtr srcIntPtr = (IntPtr)pSrcBase;
                    IntPtr dstIntPtr = (IntPtr)pDstBase;
                    RunRowBands(copyH, (yStart, yEnd) =>
                    {
                        byte* sBase = (byte*)srcIntPtr;
                        byte* dBase = (byte*)dstIntPtr;
                        for (int y = yStart; y < yEnd; y++)
                        {
                            uint* srcRow = (uint*)(sBase + y * srcPitch);
                            uint* dstRow = (uint*)(dBase + y * rowBytes);
                            for (int x = 0; x < copyW; x++)
                            {
                                uint p = srcRow[x];
                                uint r = (p & 0x3FFU) >> 2;
                                uint g = ((p >> 10) & 0x3FFU) >> 2;
                                uint b = ((p >> 20) & 0x3FFU) >> 2;
                                dstRow[x] = 0xFF000000U | (r << 16) | (g << 8) | b;
                            }
                        }
                    });
                }
                return;
            }

            if (dxgiFormat is DXGI_FORMAT_R8G8B8A8_UNORM or DXGI_FORMAT_R8G8B8A8_UNORM_SRGB)
            {
                if (srcPitch < copyW * 4) return;
                IntPtr srcIntPtr = (IntPtr)pSrcBase;
                IntPtr dstIntPtr = (IntPtr)pDstBase;
                RunRowBands(copyH, (yStart, yEnd) =>
                {
                    byte* sBase = (byte*)srcIntPtr;
                    byte* dBase = (byte*)dstIntPtr;
                    for (int y = yStart; y < yEnd; y++)
                    {
                        byte* srcRow = sBase + y * srcPitch;
                        uint* dstRow = (uint*)(dBase + y * rowBytes);
                        for (int x = 0; x < copyW; x++)
                        {
                            int off = x << 2;
                            uint r = srcRow[off];
                            uint g = srcRow[off + 1];
                            uint b = srcRow[off + 2];
                            dstRow[x] = 0xFF000000U | (r << 16) | (g << 8) | b;
                        }
                    }
                });
                return;
            }

            // Fallback direct copy for unexpected formats
            int fallbackRowBytes = Math.Min(srcPitch, copyW * 4);
            for (int y = 0; y < copyH; y++)
                Buffer.MemoryCopy(pSrcBase + y * srcPitch, pDstBase + y * rowBytes, fallbackRowBytes, fallbackRowBytes);
        }
    }

    private static void RunRowBands(int height, Action<int, int> bandAction)
    {
        if (height >= ParallelHeightThreshold && Environment.ProcessorCount > 1)
        {
            int bandCount = (height + RowsPerBand - 1) / RowsPerBand;
            Parallel.For(0, bandCount, band =>
            {
                int yStart = band * RowsPerBand;
                int yEnd = Math.Min(height, yStart + RowsPerBand);
                bandAction(yStart, yEnd);
            });
        }
        else
        {
            bandAction(0, height);
        }
    }

    private void EnsureStagingTexture(IntPtr desktopTex)
    {
        var getDesc = GetVtbl<Texture2DGetDescDelegate>(desktopTex, 10);
        getDesc(desktopTex, out var desc);

        if (_stagingTex != IntPtr.Zero &&
            _stagingFormat == desc.Format &&
            _stagingWidth == (int)desc.Width &&
            _stagingHeight == (int)desc.Height)
        {
            return;
        }

        SafeRelease(ref _stagingTex);

        desc.Usage = D3D11_USAGE_STAGING;
        desc.BindFlags = 0;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        desc.MiscFlags = 0;

        var createTex = GetVtbl<CreateTexture2DDelegate>(_device, 5);
        if (createTex(_device, ref desc, IntPtr.Zero, out _stagingTex) >= 0 && _stagingTex != IntPtr.Zero)
        {
            _stagingFormat = desc.Format;
            _stagingWidth = (int)desc.Width;
            _stagingHeight = (int)desc.Height;
        }
    }

    private void CollectDirtyAndMoveRects(uint metaSize, List<Rectangle> dirtyOut)
    {
        if (_metaBuffer.Length < metaSize)
            _metaBuffer = new byte[Math.Max(metaSize, (uint)_metaBuffer.Length * 2)];

        fixed (byte* pBuf = _metaBuffer)
        {
            var getMoves = GetVtbl<GetFrameMoveRectsDelegate>(_duplication, 10);
            if (getMoves(_duplication, metaSize, (IntPtr)pBuf, out uint moveBytes) >= 0 && moveBytes > 0)
            {
                int count = (int)(moveBytes / (uint)sizeof(DXGI_OUTDUPL_MOVE_RECT));
                var moves = (DXGI_OUTDUPL_MOVE_RECT*)pBuf;
                for (int i = 0; i < count; i++)
                {
                    var d = moves[i].DestinationRect;
                    int w = d.Right - d.Left;
                    int h = d.Bottom - d.Top;
                    if (w > 0 && h > 0) dirtyOut.Add(new Rectangle(d.Left, d.Top, w, h));
                }
            }

            var getDirty = GetVtbl<GetFrameDirtyRectsDelegate>(_duplication, 9);
            if (getDirty(_duplication, metaSize, (IntPtr)pBuf, out uint dirtyBytes) >= 0 && dirtyBytes > 0)
            {
                int count = (int)(dirtyBytes / (uint)sizeof(RECT));
                var rects = (RECT*)pBuf;
                for (int i = 0; i < count; i++)
                {
                    var r = rects[i];
                    int w = r.Right - r.Left;
                    int h = r.Bottom - r.Top;
                    if (w > 0 && h > 0) dirtyOut.Add(new Rectangle(r.Left, r.Top, w, h));
                }
            }
        }
    }

    private void TryExtractCursorShape(uint requiredSize, RemoteCapturedCursor cursor)
    {
        if (requiredSize == 0 || requiredSize > 256 * 1024) return;
        if (_pointerBuffer.Length < requiredSize)
            _pointerBuffer = new byte[requiredSize];

        fixed (byte* pBuf = _pointerBuffer)
        {
            var getShape = GetVtbl<GetFramePointerShapeDelegate>(_duplication, 11);
            if (getShape(_duplication, (uint)_pointerBuffer.Length, (IntPtr)pBuf, out uint actualSize, out var info) < 0 || actualSize == 0)
                return;

            int w = (int)info.Width;
            int h = info.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME ? (int)(info.Height / 2) : (int)info.Height;
            if (w <= 0 || h <= 0 || w > 128 || h > 128) return;

            var bgra = new byte[w * h * 4];
            if (info.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR)
            {
                for (int y = 0; y < h; y++)
                    Marshal.Copy((IntPtr)(pBuf + y * (int)info.Pitch), bgra, y * w * 4, w * 4);
            }
            else if (info.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR)
            {
                for (int y = 0; y < h; y++)
                {
                    byte* row = pBuf + y * (int)info.Pitch;
                    int dstRow = y * w * 4;
                    for (int x = 0; x < w; x++)
                    {
                        int off = x * 4;
                        byte mask = row[off + 3];
                        if (mask == 0)
                        {
                            bgra[dstRow + off]     = row[off];
                            bgra[dstRow + off + 1] = row[off + 1];
                            bgra[dstRow + off + 2] = row[off + 2];
                            bgra[dstRow + off + 3] = 255;
                        }
                        else if (row[off] != 0 || row[off + 1] != 0 || row[off + 2] != 0)
                        {
                            bgra[dstRow + off]     = 24;
                            bgra[dstRow + off + 1] = 24;
                            bgra[dstRow + off + 2] = 24;
                            bgra[dstRow + off + 3] = 255;
                        }
                    }
                }
            }
            else if (info.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME)
            {
                int pitch = (int)info.Pitch;
                for (int y = 0; y < h; y++)
                {
                    byte* andRow = pBuf + y * pitch;
                    byte* xorRow = pBuf + (y + h) * pitch;
                    int dstRow = y * w * 4;
                    for (int x = 0; x < w; x++)
                    {
                        int bit = 0x80 >> (x & 7);
                        bool andSet = (andRow[x >> 3] & bit) != 0;
                        bool xorSet = (xorRow[x >> 3] & bit) != 0;
                        int off = dstRow + x * 4;
                        if (!andSet && !xorSet) { bgra[off] = 0; bgra[off + 1] = 0; bgra[off + 2] = 0; bgra[off + 3] = 255; }
                        else if (!andSet && xorSet) { bgra[off] = 255; bgra[off + 1] = 255; bgra[off + 2] = 255; bgra[off + 3] = 255; }
                        else if (andSet && xorSet) { bgra[off] = 32; bgra[off + 1] = 32; bgra[off + 2] = 32; bgra[off + 3] = 255; }
                    }
                }
            }
            else
            {
                return;
            }

            ulong hash = XxHash64.Compute(bgra);
            if (hash != _lastCursorHash)
            {
                _lastCursorHash = hash;
                cursor.ShapeChanged = true;
                cursor.ShapeHash = hash;
                cursor.Width = w;
                cursor.Height = h;
                cursor.HotX = info.HotSpot.X;
                cursor.HotY = info.HotSpot.Y;
                cursor.Format = RemoteCursorPixelFormat.Bgra32;
                cursor.BgraPixels = bgra;
            }
        }
    }

    private static T GetVtbl<T>(IntPtr comPtr, int slot) where T : Delegate
    {
        IntPtr vtbl = Marshal.ReadIntPtr(comPtr);
        IntPtr fnPtr = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
    }

    private static void SafeRelease(ref IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
        {
            try { Marshal.Release(ptr); } catch { }
            ptr = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SafeRelease(ref _lastGpuBgraTex);
        SafeRelease(ref _stagingTex);
        SafeRelease(ref _duplication);
        SafeRelease(ref _context);
        SafeRelease(ref _device);
    }
}
