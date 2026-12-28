using System.Drawing;
using System.Runtime.InteropServices;
using AgyClip.Services.RemoteDesktop;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// Pure Win32 / Direct3D 11 / DXGI Flip-Discard zero-copy video renderer attached to a child HWND.
/// Shares its IMFDXGIDeviceManager with MfH264StreamDecoder (DXVA11) so decoded GPU NV12 textures
/// blit straight to the SwapChain backbuffer via ID3D11VideoProcessorBlt with 0% CPU copy and 0% WPF load.
/// </summary>
public sealed unsafe class RemoteD3d11VideoRenderer : IDisposable
{
    private const int D3D_DRIVER_TYPE_HARDWARE = 1;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_CREATE_DEVICE_VIDEO_SUPPORT = 0x800;
    private const uint D3D11_SDK_VERSION = 7;
    private const uint D3D11_USAGE_DEFAULT = 0;
    private const uint D3D11_USAGE_STAGING = 3;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_MAP_READ = 1;
    private const uint D3D11_BIND_RENDER_TARGET = 0x20;
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const uint DXGI_FORMAT_NV12 = 103;
    private const uint DXGI_USAGE_RENDER_TARGET_OUTPUT = 0x20;
    private const int DXGI_SCALING_STRETCH = 0;
    private const int DXGI_SWAP_EFFECT_FLIP_DISCARD = 4;
    private const int DXGI_ALPHA_MODE_UNSPECIFIED = 0;
    private const uint DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING = 0x800u;
    private const uint DXGI_PRESENT_ALLOW_TEARING_FLAG = 0x200u;
    private const int MF_E_DXGI_NEW_VIDEO_DEVICE = unchecked((int)0xC00D4E86);

    private static readonly Guid IID_ID3D10Multithread = new("9B7E4E00-342C-4106-A19F-4F2704F689F0");
    private static readonly Guid IID_ID3D11Device = new("db6f6ddb-ac77-4e88-8253-819df9bbf140");
    private static readonly Guid IID_ID3D11VideoDevice = new("10EC4D5B-975A-4689-B9E4-D0AAC30FE333");
    private static readonly Guid IID_ID3D11VideoContext1 = new("A7F026DA-A5F8-4487-A564-15E34357651E");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid IID_IDXGIFactory2 = new("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
    private static readonly Guid IID_IDXGIFactory5 = new("7632e1f5-ee65-4dca-87fd-84cd75f8838d");

    private const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
    private const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);
    private const uint D3D11_VIDEO_USAGE_PLAYBACK_NORMAL = 0;
    private const uint D3D11_VIDEO_USAGE_OPTIMAL_QUALITY = 2;
    private const uint ColorSpaceRgbFullBt709 = 0x24u;
    private const uint ColorSpaceYuvStudioBt709 = 0x14u;

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct DXGI_SAMPLE_DESC { public uint Count, Quality; }
    [StructLayout(LayoutKind.Sequential)] private struct DXGI_RATIONAL { public uint Num, Den; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_SWAP_CHAIN_DESC1
    {
        public uint Width, Height, Format;
        public int Stereo;
        public DXGI_SAMPLE_DESC SampleDesc;
        public uint BufferUsage, BufferCount;
        public int Scaling, SwapEffect, AlphaMode;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize, Format;
        public DXGI_SAMPLE_DESC SampleDesc;
        public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_VIDEO_PROCESSOR_CONTENT_DESC
    {
        public uint InputFrameFormat;
        public DXGI_RATIONAL InputFrameRate;
        public uint InputWidth, InputHeight;
        public DXGI_RATIONAL OutputFrameRate;
        public uint OutputWidth, OutputHeight;
        public uint Usage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC
    {
        public uint FourCC, ViewDimension, MipSlice, ArraySlice;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC
    {
        public uint ViewDimension, MipSlice, FirstArraySlice, ArraySize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_VIDEO_PROCESSOR_STREAM
    {
        public int Enable;
        public uint OutputIndex, InputFrameOrField, PastFrames, FutureFrames;
        public IntPtr ppPastSurfaces, pInputSurface, ppFutureSurfaces, ppPastSurfacesRight, pInputSurfaceRight, ppFutureSurfacesRight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_VIDEO_COLOR_RGBA
    {
        public float R, G, B, A;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_BOX
    {
        public uint Left, Top, Front, Right, Bottom, Back;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr pData;
        public uint RowPitch, DepthPitch;
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter, int driverType, IntPtr software, uint flags,
        IntPtr pFeatureLevels, uint featureLevels, uint sdkVersion,
        out IntPtr ppDevice, out uint pFeatureLevel, out IntPtr ppImmediateContext);

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(in Guid riid, out IntPtr ppFactory);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateDXGIDeviceManager(out uint resetToken, out IntPtr ppDeviceManager);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetMultithreadProtectedDel(IntPtr self, [MarshalAs(UnmanagedType.Bool)] bool bMTProtect);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CloseDeviceHandleDel(IntPtr self, IntPtr hDevice);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int LockDeviceDel(IntPtr self, IntPtr hDevice, in Guid riid, out IntPtr ppUnkDevice, [MarshalAs(UnmanagedType.Bool)] bool fBlock);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int OpenDeviceHandleDel(IntPtr self, out IntPtr phDevice);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ResetDeviceDel(IntPtr self, IntPtr pUnkDevice, uint resetToken);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int UnlockDeviceDel(IntPtr self, IntPtr hDevice, [MarshalAs(UnmanagedType.Bool)] bool fSaveState);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CheckFeatureSupportDel(IntPtr self, uint feature, ref uint featureSupportData, uint dataSize);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void Tex2DGetDescDel(IntPtr self, out D3D11_TEXTURE2D_DESC pDesc);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateSwapChainForHwndDel(IntPtr self, IntPtr pDevice, IntPtr hWnd, ref DXGI_SWAP_CHAIN_DESC1 pDesc, IntPtr pFullscreenDesc, IntPtr pRestrictToOutput, out IntPtr ppSwapChain);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SwapChainPresentDel(IntPtr self, uint syncInterval, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SwapChainGetBufferDel(IntPtr self, uint buffer, in Guid riid, out IntPtr ppSurface);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SwapChainResizeBuffersDel(IntPtr self, uint bufferCount, uint width, uint height, uint newFormat, uint swapChainFlags);
    private static readonly float[] DarkClearColor = { 14f / 255f, 16f / 255f, 18f / 255f, 1f };

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateTexture2DDel(IntPtr self, ref D3D11_TEXTURE2D_DESC desc, IntPtr init, out IntPtr ppTex);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateRtvDel(IntPtr self, IntPtr pResource, IntPtr pDesc, out IntPtr ppRTView);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CopyResourceDel(IntPtr self, IntPtr pDst, IntPtr pSrc);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CopySubresourceRegionDel(IntPtr self, IntPtr pDstResource, uint dstSubresource, uint dstX, uint dstY, uint dstZ, IntPtr pSrcResource, uint srcSubresource, ref D3D11_BOX pSrcBox);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ContextMapDel(IntPtr self, IntPtr pResource, uint subresource, uint mapType, uint mapFlags, out D3D11_MAPPED_SUBRESOURCE pMappedResource);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ContextUnmapDel(IntPtr self, IntPtr pResource, uint subresource);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void UpdateSubresourceDel(IntPtr self, IntPtr pDstResource, uint dstSubresource, IntPtr pDstBox, IntPtr pSrcData, uint srcRowPitch, uint srcDepthPitch);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ClearRtvDel(IntPtr self, IntPtr pRTView, [In, MarshalAs(UnmanagedType.LPArray, SizeConst = 4)] float[] colorRgba);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateVPEnumDel(IntPtr self, ref D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc, out IntPtr ppEnum);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateVPDel(IntPtr self, IntPtr pEnum, uint rateConvIdx, out IntPtr ppVP);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateVPInViewDel(IntPtr self, IntPtr pRes, IntPtr pEnum, ref D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC desc, out IntPtr ppView);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateVPOutViewDel(IntPtr self, IntPtr pRes, IntPtr pEnum, ref D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC desc, out IntPtr ppView);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void VPSetOutputTargetRectDel(IntPtr self, IntPtr pVP, int enable, ref RECT pRect);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void VPSetOutputBackgroundColorDel(IntPtr self, IntPtr pVP, int yCbCr, ref D3D11_VIDEO_COLOR_RGBA pColor);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void VPSetOutputColorSpaceDel(IntPtr self, IntPtr pVP, ref uint pColorSpace);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void VPSetStreamColorSpaceDel(IntPtr self, IntPtr pVP, uint streamIdx, ref uint pColorSpace);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void VPSetStreamRectDel(IntPtr self, IntPtr pVP, uint streamIdx, int enable, ref RECT pRect);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void VPSetStreamAutoProcessingModeDel(IntPtr self, IntPtr pVP, uint streamIdx, int enable);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VPBltDel(IntPtr self, IntPtr pVP, IntPtr pOutView, uint outFrame, uint streamCount, ref D3D11_VIDEO_PROCESSOR_STREAM streams);

    private readonly object _renderLock = new();
    private IntPtr _device;
    private IntPtr _context;
    private IntPtr _videoDevice;
    private IntPtr _videoContext;
    private IntPtr _dxgiManager;
    private IntPtr _dxgiDeviceHandle;
    private IntPtr _swapChain;
    private IntPtr _vpEnum;
    private IntPtr _vp;
    private IntPtr _nativeVpEnum;
    private IntPtr _nativeVp;
    private IntPtr _nativeBgraTex;
    private IntPtr _nativeBgraSrv;
    private IntPtr _nativeBgraVpOutView;
    private int _nativeBgraW;
    private int _nativeBgraH;
    private Rectangle _nativeCropRect;
    private bool _lastFrameIsNative;
    private bool _lastFrameUsesCpuSrv;
    private D3d11CrispScaler? _crispScaler;
    private D3d11CursorOverlay? _cursorOverlay;
    private readonly object _cursorStateLock = new();
    private bool _cursorOverlayVisible;
    private int _cursorX;
    private int _cursorY;
    private int _cursorHotX;
    private int _cursorHotY;
    private ulong _cursorShapeHash;
    private byte[]? _cursorShapeBgra;
    private int _cursorShapeW;
    private int _cursorShapeH;
    private int _cursorVersion;
    private int _lastDrawnCursorVersion;
    private IntPtr _lastFrameTex;
    private IntPtr _cpuUploadBgraTex;
    private IntPtr _cpuUploadBgraSrv;
    private IntPtr _recStagingTex;
    private int _recStagingW;
    private int _recStagingH;
    private bool _allowTearing;

    private int _viewportWidth;
    private int _viewportHeight;
    private int _vpSrcW;
    private int _vpSrcH;
    private int _vpDstW;
    private int _vpDstH;
    private int _lastFrameTexW;
    private int _lastFrameTexH;
    private int _lastSourceW;
    private int _lastSourceH;
    private Rectangle _lastFrameSubRect;
    private int _uploadW;
    private int _uploadH;
    private bool _hasLastFrame;
    private volatile bool _deviceLost;
    private Rectangle _videoRect;
    private bool _disposed;

    public IntPtr DxgiDeviceManagerPointer => _dxgiManager;
    public bool IsReady => !_disposed && !_deviceLost && _swapChain != IntPtr.Zero && _device != IntPtr.Zero;
    public bool AllowTearing => _allowTearing;
    public bool HasCrispScaler => _crispScaler is not null;
    public bool HasCursorOverlay => _cursorOverlay is not null;
    public (int Width, int Height) SourceVideoSize { get { lock (_renderLock) return (_lastSourceW, _lastSourceH); } }
    public bool HasPresentedVideoFrame { get { lock (_renderLock) return _hasLastFrame; } }
    public Rectangle VideoViewportRect { get { lock (_renderLock) return _videoRect; } }

    public void SetRemoteCursorShape(ulong shapeHash, byte[] bgraPixels, int width, int height, int hotX, int hotY)
    {
        if (bgraPixels is null || width <= 0 || height <= 0 || bgraPixels.Length < width * height * 4)
            return;

        bool shouldRedraw;
        lock (_cursorStateLock)
        {
            _cursorShapeHash = shapeHash;
            _cursorShapeBgra = bgraPixels;
            _cursorShapeW = width;
            _cursorShapeH = height;
            _cursorHotX = hotX;
            _cursorHotY = hotY;
            _cursorVersion++;
            shouldRedraw = _cursorOverlayVisible;
        }
        if (shouldRedraw)
            RequestCursorRedraw();
    }

    public void UpdateRemoteCursorOverlay(bool visible, int x, int y)
    {
        bool changed;
        lock (_cursorStateLock)
        {
            changed = _cursorOverlayVisible != visible || (visible && (_cursorX != x || _cursorY != y));
            _cursorOverlayVisible = visible;
            _cursorX = x;
            _cursorY = y;
            if (changed)
                _cursorVersion++;
        }
        if (changed)
            RequestCursorRedraw();
    }

    private void RequestCursorRedraw()
    {
        if (!Monitor.TryEnter(_renderLock, 4))
            return;
        try
        {
            if (!IsReady || !_hasLastFrame) return;
            ExecuteWithDxgiLock(() =>
            {
                RedrawCurrentCachedFrameLocked();
                return true;
            });
        }
        finally
        {
            Monitor.Exit(_renderLock);
        }
    }

    private bool IsCursorOverlayVisibleLocked()
    {
        lock (_cursorStateLock)
            return _cursorOverlayVisible;
    }

    private void DrawRemoteCursorOverlayLocked(IntPtr dstRtv, Rectangle videoDestRect, int srcVideoW, int srcVideoH)
    {
        bool visible;
        int x, y, hotX, hotY, shapeW, shapeH, version;
        ulong shapeHash;
        byte[]? shapeBgra;
        lock (_cursorStateLock)
        {
            visible = _cursorOverlayVisible;
            x = _cursorX;
            y = _cursorY;
            hotX = _cursorHotX;
            hotY = _cursorHotY;
            shapeHash = _cursorShapeHash;
            shapeBgra = _cursorShapeBgra;
            shapeW = _cursorShapeW;
            shapeH = _cursorShapeH;
            version = _cursorVersion;
        }

        _lastDrawnCursorVersion = version;
        if (!visible || _cursorOverlay is null || dstRtv == IntPtr.Zero)
            return;

        if (shapeHash != 0 && shapeBgra is not null && shapeW > 0 && shapeH > 0)
            _cursorOverlay.UploadShape(shapeHash, shapeBgra, shapeW, shapeH);

        _cursorOverlay.DrawToRtv(dstRtv, videoDestRect, srcVideoW, srcVideoH, x, y, hotX, hotY);
    }

    private RemoteD3d11VideoRenderer(
        IntPtr device,
        IntPtr context,
        IntPtr videoDevice,
        IntPtr videoContext,
        IntPtr dxgiManager,
        IntPtr dxgiDeviceHandle,
        IntPtr swapChain,
        int width,
        int height,
        bool allowTearing,
        D3d11CrispScaler? crispScaler,
        D3d11CursorOverlay? cursorOverlay)
    {
        _device = device;
        _context = context;
        _videoDevice = videoDevice;
        _videoContext = videoContext;
        _dxgiManager = dxgiManager;
        _dxgiDeviceHandle = dxgiDeviceHandle;
        _swapChain = swapChain;
        _viewportWidth = Math.Max(16, width);
        _viewportHeight = Math.Max(16, height);
        _videoRect = new Rectangle(0, 0, _viewportWidth, _viewportHeight);
        _allowTearing = allowTearing;
        _crispScaler = crispScaler;
        _cursorOverlay = cursorOverlay;
    }

    public static RemoteD3d11VideoRenderer? TryCreate(IntPtr hwnd, int initialWidth, int initialHeight)
    {
        if (hwnd == IntPtr.Zero) return null;

        IntPtr dev = IntPtr.Zero, ctx = IntPtr.Zero, vd = IntPtr.Zero, vc = IntPtr.Zero;
        IntPtr dm = IntPtr.Zero, devHandle = IntPtr.Zero, factory2 = IntPtr.Zero, swapChain = IntPtr.Zero;
        try
        {
            int w = Math.Max(16, initialWidth);
            int h = Math.Max(16, initialHeight);

            uint flags = D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT;
            if (D3D11CreateDevice(IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero, flags, IntPtr.Zero, 0, D3D11_SDK_VERSION, out dev, out _, out ctx) < 0 ||
                dev == IntPtr.Zero || ctx == IntPtr.Zero)
                return null;

            Guid gMt = IID_ID3D10Multithread;
            if (Marshal.QueryInterface(dev, ref gMt, out IntPtr mt) >= 0 && mt != IntPtr.Zero)
            {
                try { GetVtbl<SetMultithreadProtectedDel>(mt, 5)(mt, true); }
                finally { SafeRelease(ref mt); }
            }

            Guid gVd = IID_ID3D11VideoDevice;
            if (Marshal.QueryInterface(dev, ref gVd, out vd) < 0 || vd == IntPtr.Zero)
                return null;

            Guid gVc1 = IID_ID3D11VideoContext1;
            if (Marshal.QueryInterface(ctx, ref gVc1, out vc) < 0 || vc == IntPtr.Zero)
                return null;

            if (MFCreateDXGIDeviceManager(out uint resetToken, out dm) < 0 || dm == IntPtr.Zero)
                return null;
            if (GetVtbl<ResetDeviceDel>(dm, 7)(dm, dev, resetToken) < 0)
                return null;
            if (GetVtbl<OpenDeviceHandleDel>(dm, 6)(dm, out devHandle) < 0 || devHandle == IntPtr.Zero)
                return null;

            if (CreateDXGIFactory1(IID_IDXGIFactory2, out factory2) < 0 || factory2 == IntPtr.Zero)
                return null;

            bool allowTearing = false;
            Guid gF5 = IID_IDXGIFactory5;
            if (Marshal.QueryInterface(factory2, ref gF5, out IntPtr factory5) >= 0 && factory5 != IntPtr.Zero)
            {
                try
                {
                    uint tearingFlag = 0;
                    if (GetVtbl<CheckFeatureSupportDel>(factory5, 28)(factory5, 0, ref tearingFlag, 4) >= 0 && tearingFlag != 0)
                        allowTearing = true;
                }
                finally { SafeRelease(ref factory5); }
            }

            var scDesc = new DXGI_SWAP_CHAIN_DESC1
            {
                Width = (uint)w,
                Height = (uint)h,
                Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                Stereo = 0,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT,
                BufferCount = 3,
                Scaling = DXGI_SCALING_STRETCH,
                SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD,
                AlphaMode = DXGI_ALPHA_MODE_UNSPECIFIED,
                Flags = allowTearing ? DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING : 0u
            };

            if (GetVtbl<CreateSwapChainForHwndDel>(factory2, 15)(factory2, dev, hwnd, ref scDesc, IntPtr.Zero, IntPtr.Zero, out swapChain) < 0 ||
                swapChain == IntPtr.Zero)
            {
                if (allowTearing)
                {
                    allowTearing = false;
                    scDesc.Flags = 0;
                    if (GetVtbl<CreateSwapChainForHwndDel>(factory2, 15)(factory2, dev, hwnd, ref scDesc, IntPtr.Zero, IntPtr.Zero, out swapChain) < 0 ||
                        swapChain == IntPtr.Zero)
                        return null;
                }
                else
                {
                    return null;
                }
            }

            var crispScaler = D3d11CrispScaler.TryCreate(dev, ctx);
            var cursorOverlay = D3d11CursorOverlay.TryCreate(dev, ctx);
            var renderer = new RemoteD3d11VideoRenderer(dev, ctx, vd, vc, dm, devHandle, swapChain, w, h, allowTearing, crispScaler, cursorOverlay);
            dev = ctx = vd = vc = dm = devHandle = swapChain = IntPtr.Zero;
            lock (renderer._renderLock)
                renderer.ExecuteWithDxgiLock(() => { renderer.ClearAndPresentDarkLocked(); return true; });
            return renderer;
        }
        catch
        {
            return null;
        }
        finally
        {
            SafeRelease(ref swapChain);
            SafeRelease(ref factory2);
            if (devHandle != IntPtr.Zero && dm != IntPtr.Zero)
            {
                try { GetVtbl<CloseDeviceHandleDel>(dm, 3)(dm, devHandle); } catch { }
                devHandle = IntPtr.Zero;
            }
            SafeRelease(ref dm);
            SafeRelease(ref vc);
            SafeRelease(ref vd);
            SafeRelease(ref ctx);
            SafeRelease(ref dev);
        }
    }

    private bool ExecuteWithDxgiLock(Func<bool> action)
    {
        if (!IsReady) return false;
        if (_dxgiManager == IntPtr.Zero || _dxgiDeviceHandle == IntPtr.Zero)
            return action();

        IntPtr lockedDev = IntPtr.Zero;
        int hrLock = GetVtbl<LockDeviceDel>(_dxgiManager, 5)(_dxgiManager, _dxgiDeviceHandle, IID_ID3D11Device, out lockedDev, true);
        if (hrLock == MF_E_DXGI_NEW_VIDEO_DEVICE)
        {
            try { GetVtbl<CloseDeviceHandleDel>(_dxgiManager, 3)(_dxgiManager, _dxgiDeviceHandle); } catch { }
            _dxgiDeviceHandle = IntPtr.Zero;
            if (GetVtbl<OpenDeviceHandleDel>(_dxgiManager, 6)(_dxgiManager, out _dxgiDeviceHandle) >= 0 && _dxgiDeviceHandle != IntPtr.Zero)
                hrLock = GetVtbl<LockDeviceDel>(_dxgiManager, 5)(_dxgiManager, _dxgiDeviceHandle, IID_ID3D11Device, out lockedDev, true);
        }
        if (hrLock < 0)
            return false;

        try
        {
            return action();
        }
        finally
        {
            SafeRelease(ref lockedDev);
            try { GetVtbl<UnlockDeviceDel>(_dxgiManager, 9)(_dxgiManager, _dxgiDeviceHandle, false); } catch { }
        }
    }

    public bool PresentGpuNv12(IntPtr nv12Tex, uint subresourceIndex, int srcWidth, int srcHeight, int cropX = 0, int cropY = 0)
    {
        if (nv12Tex == IntPtr.Zero || srcWidth < 16 || srcHeight < 16)
            return false;

        lock (_renderLock)
        {
            return ExecuteWithDxgiLock(() =>
            {
                GetVtbl<Tex2DGetDescDel>(nv12Tex, 10)(nv12Tex, out var texDesc);
                if (texDesc.Width < 16 || texDesc.Height < 16 || subresourceIndex >= texDesc.ArraySize)
                    return false;

                int texW = (int)texDesc.Width;
                int texH = (int)texDesc.Height;
                int cx = Math.Max(0, Math.Min(texW - 1, cropX));
                int cy = Math.Max(0, Math.Min(texH - 1, cropY));
                int fitW = Math.Max(1, Math.Min(srcWidth, texW - cx));
                int fitH = Math.Max(1, Math.Min(srcHeight, texH - cy));
                var destRect = ComputeUniformFitRect(fitW, fitH, _viewportWidth, _viewportHeight);
                bool needScale = destRect.Width != fitW || destRect.Height != fitH;

                if (needScale && _crispScaler is not null && EnsureNativeBgraCacheLocked(texW, texH))
                {
                    if (BlitNv12ToNativeAndScaleLocked(nv12Tex, subresourceIndex, texW, texH, new Rectangle(cx, cy, fitW, fitH), destRect))
                    {
                        if (Volatile.Read(ref _cursorVersion) != _lastDrawnCursorVersion)
                            RedrawCurrentCachedFrameLocked();
                        return true;
                    }
                }

                _lastFrameIsNative = false;
                _lastFrameUsesCpuSrv = false;
                bool blitted = BlitTextureToSwapChainLocked(nv12Tex, subresourceIndex, fitW, fitH, saveLastFrame: true, srcIsYuvNv12: true,
                    customSrcRect: new Rectangle(cx, cy, fitW, fitH), logicalSrcW: fitW, logicalSrcH: fitH);
                if (blitted && Volatile.Read(ref _cursorVersion) != _lastDrawnCursorVersion)
                    RedrawCurrentCachedFrameLocked();
                return blitted;
            });
        }
    }

    public bool PresentCpuBgra(byte[] bgra, int srcWidth, int srcHeight, int srcStride)
    {
        if (bgra is null || srcWidth < 16 || srcHeight < 16 || bgra.Length < srcStride * srcHeight)
            return false;

        lock (_renderLock)
        {
            return ExecuteWithDxgiLock(() =>
            {
                if (!EnsureCpuUploadTextureLocked(srcWidth, srcHeight))
                    return false;

                fixed (byte* pData = bgra)
                {
                    GetVtbl<UpdateSubresourceDel>(_context, 48)(
                        _context, _cpuUploadBgraTex, 0, IntPtr.Zero, (IntPtr)pData, (uint)srcStride, 0);
                }

                var destRect = ComputeUniformFitRect(srcWidth, srcHeight, _viewportWidth, _viewportHeight);
                bool needScale = destRect.Width != srcWidth || destRect.Height != srcHeight;
                if (needScale && _crispScaler is not null && _cpuUploadBgraSrv != IntPtr.Zero)
                {
                    var crop = new Rectangle(0, 0, srcWidth, srcHeight);
                    if (DrawSrvWithCrispScalerLocked(_cpuUploadBgraSrv, srcWidth, srcHeight, crop, destRect, saveNativeFlags: true, fromCpuSrv: true))
                    {
                        if (Volatile.Read(ref _cursorVersion) != _lastDrawnCursorVersion)
                            RedrawCurrentCachedFrameLocked();
                        return true;
                    }
                }

                _lastFrameIsNative = false;
                _lastFrameUsesCpuSrv = false;
                bool blitted = BlitTextureToSwapChainLocked(_cpuUploadBgraTex, 0, srcWidth, srcHeight, saveLastFrame: true, srcIsYuvNv12: false);
                if (blitted && Volatile.Read(ref _cursorVersion) != _lastDrawnCursorVersion)
                    RedrawCurrentCachedFrameLocked();
                return blitted;
            });
        }
    }

    public void Resize(int width, int height)
    {
        if (width < 16 || height < 16) return;
        lock (_renderLock)
        {
            if (!IsReady) return;
            if (_viewportWidth == width && _viewportHeight == height) return;

            ExecuteWithDxgiLock(() =>
            {
                _viewportWidth = width;
                _viewportHeight = height;
                SafeRelease(ref _vp);
                SafeRelease(ref _vpEnum);
                _vpSrcW = _vpSrcH = _vpDstW = _vpDstH = 0;

                uint scFlags = _allowTearing ? DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING : 0u;
                int hr = GetVtbl<SwapChainResizeBuffersDel>(_swapChain, 13)(_swapChain, 0, (uint)width, (uint)height, 0, scFlags);
                if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET)
                {
                    _deviceLost = true;
                    return false;
                }
                if (hr >= 0)
                    RedrawCurrentCachedFrameLocked();
                return true;
            });
        }
    }

    public void RedrawLastFrame()
    {
        // Non-blocking paint: never stall the UI thread while 60 FPS decode is actively presenting
        if (!Monitor.TryEnter(_renderLock, 0))
            return;
        try
        {
            if (!IsReady) return;
            ExecuteWithDxgiLock(() =>
            {
                RedrawCurrentCachedFrameLocked();
                return true;
            });
        }
        finally
        {
            Monitor.Exit(_renderLock);
        }
    }

    private void RedrawCurrentCachedFrameLocked()
    {
        if (_hasLastFrame && _lastFrameIsNative && _crispScaler is not null)
        {
            IntPtr srv = _lastFrameUsesCpuSrv ? _cpuUploadBgraSrv : _nativeBgraSrv;
            int srcTexW = _lastFrameUsesCpuSrv ? _uploadW : _nativeBgraW;
            int srcTexH = _lastFrameUsesCpuSrv ? _uploadH : _nativeBgraH;
            if (srv != IntPtr.Zero && srcTexW >= 16 && srcTexH >= 16)
            {
                var destRect = ComputeUniformFitRect(_lastSourceW, _lastSourceH, _viewportWidth, _viewportHeight);
                if (DrawSrvWithCrispScalerLocked(srv, srcTexW, srcTexH, _nativeCropRect, destRect, saveNativeFlags: false, fromCpuSrv: _lastFrameUsesCpuSrv))
                    return;
            }
        }

        if (_hasLastFrame && _lastFrameTex != IntPtr.Zero && _lastFrameTexW >= 16 && _lastFrameTexH >= 16)
            BlitTextureToSwapChainLocked(_lastFrameTex, 0, _lastFrameTexW, _lastFrameTexH, saveLastFrame: false, srcIsYuvNv12: false, customSrcRect: _lastFrameSubRect, logicalSrcW: _lastSourceW, logicalSrcH: _lastSourceH);
        else
            ClearAndPresentDarkLocked();
    }

    private bool BlitNv12ToNativeAndScaleLocked(IntPtr nv12Tex, uint subresourceIndex, int texW, int texH, Rectangle cropRect, Rectangle destRect)
    {
        IntPtr inView = IntPtr.Zero;
        try
        {
            var ivDesc = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC
            {
                FourCC = 0,
                ViewDimension = 1,
                MipSlice = 0,
                ArraySlice = subresourceIndex
            };
            if (GetVtbl<CreateVPInViewDel>(_videoDevice, 8)(_videoDevice, nv12Tex, _nativeVpEnum, ref ivDesc, out inView) < 0 ||
                inView == IntPtr.Zero)
                return false;

            var fullRect = new RECT { Left = 0, Top = 0, Right = texW, Bottom = texH };
            uint inCs = ColorSpaceYuvStudioBt709;
            uint outCs = ColorSpaceRgbFullBt709;
            GetVtbl<VPSetStreamColorSpaceDel>(_videoContext, 28)(_videoContext, _nativeVp, 0, ref inCs);
            GetVtbl<VPSetOutputColorSpaceDel>(_videoContext, 15)(_videoContext, _nativeVp, ref outCs);
            GetVtbl<VPSetOutputTargetRectDel>(_videoContext, 13)(_videoContext, _nativeVp, 1, ref fullRect);
            GetVtbl<VPSetStreamRectDel>(_videoContext, 30)(_videoContext, _nativeVp, 0, 1, ref fullRect);
            GetVtbl<VPSetStreamRectDel>(_videoContext, 31)(_videoContext, _nativeVp, 0, 1, ref fullRect);

            var stream = new D3D11_VIDEO_PROCESSOR_STREAM { Enable = 1, pInputSurface = inView };
            int hrBlt = GetVtbl<VPBltDel>(_videoContext, 53)(_videoContext, _nativeVp, _nativeBgraVpOutView, 0, 1, ref stream);
            if (hrBlt == DXGI_ERROR_DEVICE_REMOVED || hrBlt == DXGI_ERROR_DEVICE_RESET)
            {
                _deviceLost = true;
                return false;
            }
            if (hrBlt < 0)
                return false;

            return DrawSrvWithCrispScalerLocked(_nativeBgraSrv, texW, texH, cropRect, destRect, saveNativeFlags: true, fromCpuSrv: false);
        }
        finally
        {
            SafeRelease(ref inView);
        }
    }

    private bool DrawSrvWithCrispScalerLocked(IntPtr srcSrv, int srcTexW, int srcTexH, Rectangle cropRect, Rectangle destRect, bool saveNativeFlags, bool fromCpuSrv)
    {
        IntPtr backBuffer = IntPtr.Zero;
        IntPtr rtv = IntPtr.Zero;
        try
        {
            if (GetVtbl<SwapChainGetBufferDel>(_swapChain, 9)(_swapChain, 0, IID_ID3D11Texture2D, out backBuffer) < 0 ||
                backBuffer == IntPtr.Zero)
                return false;
            if (GetVtbl<CreateRtvDel>(_device, 9)(_device, backBuffer, IntPtr.Zero, out rtv) < 0 ||
                rtv == IntPtr.Zero)
                return false;

            GetVtbl<ClearRtvDel>(_context, 50)(_context, rtv, DarkClearColor);
            if (!_crispScaler!.DrawToRtv(srcSrv, srcTexW, srcTexH, cropRect, rtv, destRect))
                return false;

            DrawRemoteCursorOverlayLocked(rtv, destRect, cropRect.Width, cropRect.Height);

            _videoRect = destRect;
            if (saveNativeFlags)
            {
                _nativeCropRect = cropRect;
                _lastSourceW = cropRect.Width;
                _lastSourceH = cropRect.Height;
                _lastFrameIsNative = true;
                _lastFrameUsesCpuSrv = fromCpuSrv;
                _hasLastFrame = true;
            }

            uint presentFlags = _allowTearing ? DXGI_PRESENT_ALLOW_TEARING_FLAG : 0u;
            int hrPresent = GetVtbl<SwapChainPresentDel>(_swapChain, 8)(_swapChain, 0, presentFlags);
            if (hrPresent == DXGI_ERROR_DEVICE_REMOVED || hrPresent == DXGI_ERROR_DEVICE_RESET)
            {
                _deviceLost = true;
                return false;
            }
            return hrPresent >= 0;
        }
        finally
        {
            SafeRelease(ref rtv);
            SafeRelease(ref backBuffer);
        }
    }

    private bool EnsureNativeBgraCacheLocked(int texW, int texH)
    {
        if (_nativeBgraTex != IntPtr.Zero && _nativeBgraSrv != IntPtr.Zero &&
            _nativeBgraVpOutView != IntPtr.Zero && _nativeVp != IntPtr.Zero &&
            _nativeBgraW == texW && _nativeBgraH == texH)
            return true;

        SafeRelease(ref _nativeBgraVpOutView);
        SafeRelease(ref _nativeBgraSrv);
        SafeRelease(ref _nativeBgraTex);
        SafeRelease(ref _nativeVp);
        SafeRelease(ref _nativeVpEnum);
        _nativeBgraW = _nativeBgraH = 0;

        var cDesc = new D3D11_VIDEO_PROCESSOR_CONTENT_DESC
        {
            InputFrameFormat = 0,
            InputFrameRate = new DXGI_RATIONAL { Num = 60, Den = 1 },
            InputWidth = (uint)texW,
            InputHeight = (uint)texH,
            OutputFrameRate = new DXGI_RATIONAL { Num = 60, Den = 1 },
            OutputWidth = (uint)texW,
            OutputHeight = (uint)texH,
            Usage = D3D11_VIDEO_USAGE_OPTIMAL_QUALITY
        };
        if (GetVtbl<CreateVPEnumDel>(_videoDevice, 10)(_videoDevice, ref cDesc, out _nativeVpEnum) < 0 || _nativeVpEnum == IntPtr.Zero)
        {
            SafeRelease(ref _nativeVpEnum);
            cDesc.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
            if (GetVtbl<CreateVPEnumDel>(_videoDevice, 10)(_videoDevice, ref cDesc, out _nativeVpEnum) < 0 || _nativeVpEnum == IntPtr.Zero)
                return false;
        }
        if (GetVtbl<CreateVPDel>(_videoDevice, 4)(_videoDevice, _nativeVpEnum, 0, out _nativeVp) < 0 || _nativeVp == IntPtr.Zero)
        {
            SafeRelease(ref _nativeVpEnum);
            return false;
        }
        GetVtbl<VPSetStreamAutoProcessingModeDel>(_videoContext, 37)(_videoContext, _nativeVp, 0, 0);

        var tDesc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)texW,
            Height = (uint)texH,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = D3D11_BIND_RENDER_TARGET | D3d11ShaderRuntime.D3D11_BIND_SHADER_RESOURCE
        };
        if (GetVtbl<CreateTexture2DDel>(_device, 5)(_device, ref tDesc, IntPtr.Zero, out _nativeBgraTex) < 0 || _nativeBgraTex == IntPtr.Zero)
            return false;

        var srvDesc = new D3d11ShaderRuntime.D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            ViewDimension = D3d11ShaderRuntime.D3D11_SRV_DIMENSION_TEXTURE2D,
            MostDetailedMip = 0,
            MipLevels = 1
        };
        if (D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.CreateSrvDel>(_device, 7)(_device, _nativeBgraTex, ref srvDesc, out _nativeBgraSrv) < 0 || _nativeBgraSrv == IntPtr.Zero)
            return false;

        var ovDesc = new D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC { ViewDimension = 1, MipSlice = 0 };
        if (GetVtbl<CreateVPOutViewDel>(_videoDevice, 9)(_videoDevice, _nativeBgraTex, _nativeVpEnum, ref ovDesc, out _nativeBgraVpOutView) < 0 || _nativeBgraVpOutView == IntPtr.Zero)
            return false;

        _nativeBgraW = texW;
        _nativeBgraH = texH;
        return true;
    }

    private void ClearAndPresentDarkLocked()
    {
        IntPtr backBuffer = IntPtr.Zero;
        IntPtr rtv = IntPtr.Zero;
        try
        {
            if (GetVtbl<SwapChainGetBufferDel>(_swapChain, 9)(_swapChain, 0, IID_ID3D11Texture2D, out backBuffer) < 0 ||
                backBuffer == IntPtr.Zero)
                return;

            if (GetVtbl<CreateRtvDel>(_device, 9)(_device, backBuffer, IntPtr.Zero, out rtv) < 0 ||
                rtv == IntPtr.Zero)
                return;

            GetVtbl<ClearRtvDel>(_context, 50)(_context, rtv, DarkClearColor);
            uint presentFlags = _allowTearing ? DXGI_PRESENT_ALLOW_TEARING_FLAG : 0u;
            int hrPresent = GetVtbl<SwapChainPresentDel>(_swapChain, 8)(_swapChain, 0, presentFlags);
            if (hrPresent == DXGI_ERROR_DEVICE_REMOVED || hrPresent == DXGI_ERROR_DEVICE_RESET)
                _deviceLost = true;
        }
        catch { }
        finally
        {
            SafeRelease(ref rtv);
            SafeRelease(ref backBuffer);
        }
    }

    public bool TryMapClientPointToNormalized(int clientX, int clientY, out ushort normX, out ushort normY)
    {
        normX = 0;
        normY = 0;
        Rectangle vr;
        lock (_renderLock) vr = _videoRect;
        if (vr.Width <= 1 || vr.Height <= 1) return false;

        double rx = Math.Max(0.0, Math.Min(1.0, (clientX - vr.Left) / (double)(vr.Width - 1)));
        double ry = Math.Max(0.0, Math.Min(1.0, (clientY - vr.Top) / (double)(vr.Height - 1)));
        normX = (ushort)Math.Round(rx * 65535.0);
        normY = (ushort)Math.Round(ry * 65535.0);
        return true;
    }

    private bool BlitTextureToSwapChainLocked(
        IntPtr srcTex,
        uint subresourceIndex,
        int srcWidth,
        int srcHeight,
        bool saveLastFrame,
        bool srcIsYuvNv12,
        Rectangle? customSrcRect = null,
        int logicalSrcW = 0,
        int logicalSrcH = 0)
    {
        GetVtbl<Tex2DGetDescDel>(srcTex, 10)(srcTex, out var texDesc);
        if (texDesc.Width < 16 || texDesc.Height < 16 || subresourceIndex >= texDesc.ArraySize)
            return false;

        int texW = (int)texDesc.Width;
        int texH = (int)texDesc.Height;
        if (!EnsureVideoProcessorLocked(texW, texH, _viewportWidth, _viewportHeight))
            return false;

        IntPtr backBuffer = IntPtr.Zero;
        IntPtr inView = IntPtr.Zero;
        IntPtr outView = IntPtr.Zero;
        try
        {
            if (GetVtbl<SwapChainGetBufferDel>(_swapChain, 9)(_swapChain, 0, IID_ID3D11Texture2D, out backBuffer) < 0 ||
                backBuffer == IntPtr.Zero)
                return false;

            var ivDesc = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC
            {
                FourCC = 0,
                ViewDimension = 1, // TEXTURE2D
                MipSlice = 0,
                ArraySlice = subresourceIndex
            };
            if (GetVtbl<CreateVPInViewDel>(_videoDevice, 8)(_videoDevice, srcTex, _vpEnum, ref ivDesc, out inView) < 0 ||
                inView == IntPtr.Zero)
                return false;

            var ovDesc = new D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC
            {
                ViewDimension = 1, // TEXTURE2D
                MipSlice = 0
            };
            if (GetVtbl<CreateVPOutViewDel>(_videoDevice, 9)(_videoDevice, backBuffer, _vpEnum, ref ovDesc, out outView) < 0 ||
                outView == IntPtr.Zero)
                return false;

            int fitW = logicalSrcW > 0 ? logicalSrcW : Math.Min(srcWidth, texW);
            int fitH = logicalSrcH > 0 ? logicalSrcH : Math.Min(srcHeight, texH);
            var destRect = ComputeUniformFitRect(fitW, fitH, _viewportWidth, _viewportHeight);
            _videoRect = destRect;

            var rSrc = customSrcRect is { Width: > 0, Height: > 0 } sr
                ? new RECT
                {
                    Left = Math.Max(0, Math.Min(texW - 1, sr.Left)),
                    Top = Math.Max(0, Math.Min(texH - 1, sr.Top)),
                    Right = Math.Max(1, Math.Min(texW, sr.Right)),
                    Bottom = Math.Max(1, Math.Min(texH, sr.Bottom))
                }
                : new RECT { Left = 0, Top = 0, Right = Math.Min(srcWidth, texW), Bottom = Math.Min(srcHeight, texH) };
            var rDst = new RECT { Left = destRect.Left, Top = destRect.Top, Right = destRect.Right, Bottom = destRect.Bottom };
            var rTarget = new RECT { Left = 0, Top = 0, Right = _viewportWidth, Bottom = _viewportHeight };
            var bg = new D3D11_VIDEO_COLOR_RGBA { R = 14f / 255f, G = 16f / 255f, B = 18f / 255f, A = 1f };
            uint inCs = srcIsYuvNv12 ? ColorSpaceYuvStudioBt709 : ColorSpaceRgbFullBt709;
            uint outCs = ColorSpaceRgbFullBt709;

            GetVtbl<VPSetStreamColorSpaceDel>(_videoContext, 28)(_videoContext, _vp, 0, ref inCs);
            GetVtbl<VPSetOutputColorSpaceDel>(_videoContext, 15)(_videoContext, _vp, ref outCs);
            GetVtbl<VPSetOutputTargetRectDel>(_videoContext, 13)(_videoContext, _vp, 1, ref rTarget);
            GetVtbl<VPSetOutputBackgroundColorDel>(_videoContext, 14)(_videoContext, _vp, 0, ref bg);
            GetVtbl<VPSetStreamRectDel>(_videoContext, 30)(_videoContext, _vp, 0, 1, ref rSrc);
            GetVtbl<VPSetStreamRectDel>(_videoContext, 31)(_videoContext, _vp, 0, 1, ref rDst);

            var stream = new D3D11_VIDEO_PROCESSOR_STREAM { Enable = 1, pInputSurface = inView };
            int hrBlt = GetVtbl<VPBltDel>(_videoContext, 53)(_videoContext, _vp, outView, 0, 1, ref stream);
            if (hrBlt == DXGI_ERROR_DEVICE_REMOVED || hrBlt == DXGI_ERROR_DEVICE_RESET)
            {
                _deviceLost = true;
                return false;
            }
            if (hrBlt < 0)
                return false;

            if (saveLastFrame && EnsureLastFrameTextureLocked(_viewportWidth, _viewportHeight))
            {
                GetVtbl<CopyResourceDel>(_context, 47)(_context, _lastFrameTex, backBuffer);
                _lastFrameSubRect = destRect;
                _lastSourceW = fitW;
                _lastSourceH = fitH;
                _hasLastFrame = true;
            }

            if (IsCursorOverlayVisibleLocked() && _cursorOverlay is not null)
            {
                IntPtr overlayRtv = IntPtr.Zero;
                try
                {
                    if (GetVtbl<CreateRtvDel>(_device, 9)(_device, backBuffer, IntPtr.Zero, out overlayRtv) >= 0 &&
                        overlayRtv != IntPtr.Zero)
                    {
                        DrawRemoteCursorOverlayLocked(overlayRtv, destRect, fitW, fitH);
                    }
                }
                finally
                {
                    SafeRelease(ref overlayRtv);
                }
            }
            else
            {
                lock (_cursorStateLock)
                    _lastDrawnCursorVersion = _cursorVersion;
            }

            uint presentFlags = _allowTearing ? DXGI_PRESENT_ALLOW_TEARING_FLAG : 0u;
            int hrPresent = GetVtbl<SwapChainPresentDel>(_swapChain, 8)(_swapChain, 0, presentFlags);
            if (hrPresent == DXGI_ERROR_DEVICE_REMOVED || hrPresent == DXGI_ERROR_DEVICE_RESET)
            {
                _deviceLost = true;
                return false;
            }
            return hrPresent >= 0;
        }
        finally
        {
            SafeRelease(ref outView);
            SafeRelease(ref inView);
            SafeRelease(ref backBuffer);
        }
    }

    private bool EnsureVideoProcessorLocked(int srcW, int srcH, int dstW, int dstH)
    {
        if (_vp != IntPtr.Zero && _vpEnum != IntPtr.Zero &&
            _vpSrcW == srcW && _vpSrcH == srcH && _vpDstW == dstW && _vpDstH == dstH)
            return true;

        SafeRelease(ref _vp);
        SafeRelease(ref _vpEnum);

        var cDesc = new D3D11_VIDEO_PROCESSOR_CONTENT_DESC
        {
            InputFrameFormat = 0, // Progressive
            InputFrameRate = new DXGI_RATIONAL { Num = 60, Den = 1 },
            InputWidth = (uint)srcW,
            InputHeight = (uint)srcH,
            OutputFrameRate = new DXGI_RATIONAL { Num = 60, Den = 1 },
            OutputWidth = (uint)dstW,
            OutputHeight = (uint)dstH,
            Usage = D3D11_VIDEO_USAGE_OPTIMAL_QUALITY
        };

        int hrEnum = GetVtbl<CreateVPEnumDel>(_videoDevice, 10)(_videoDevice, ref cDesc, out _vpEnum);
        if (hrEnum < 0 || _vpEnum == IntPtr.Zero)
        {
            SafeRelease(ref _vpEnum);
            cDesc.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
            if (GetVtbl<CreateVPEnumDel>(_videoDevice, 10)(_videoDevice, ref cDesc, out _vpEnum) < 0 || _vpEnum == IntPtr.Zero)
                return false;
        }

        if (GetVtbl<CreateVPDel>(_videoDevice, 4)(_videoDevice, _vpEnum, 0, out _vp) < 0 || _vp == IntPtr.Zero)
        {
            SafeRelease(ref _vpEnum);
            return false;
        }

        // Disable driver automatic denoise/edge-enhancement filters that blur desktop text
        GetVtbl<VPSetStreamAutoProcessingModeDel>(_videoContext, 37)(_videoContext, _vp, 0, 0);

        _vpSrcW = srcW;
        _vpSrcH = srcH;
        _vpDstW = dstW;
        _vpDstH = dstH;
        return true;
    }

    private bool EnsureLastFrameTextureLocked(int width, int height)
    {
        if (_lastFrameTex != IntPtr.Zero && _lastFrameTexW == width && _lastFrameTexH == height)
            return true;

        SafeRelease(ref _lastFrameTex);
        _lastFrameTexW = 0;
        _lastFrameTexH = 0;
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = D3D11_BIND_RENDER_TARGET
        };
        if (GetVtbl<CreateTexture2DDel>(_device, 5)(_device, ref desc, IntPtr.Zero, out _lastFrameTex) < 0 ||
            _lastFrameTex == IntPtr.Zero)
            return false;

        _lastFrameTexW = width;
        _lastFrameTexH = height;
        return true;
    }

    private bool EnsureCpuUploadTextureLocked(int width, int height)
    {
        if (_cpuUploadBgraTex != IntPtr.Zero && _cpuUploadBgraSrv != IntPtr.Zero && _uploadW == width && _uploadH == height)
            return true;

        SafeRelease(ref _cpuUploadBgraSrv);
        SafeRelease(ref _cpuUploadBgraTex);
        _uploadW = _uploadH = 0;
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = D3D11_BIND_RENDER_TARGET | D3d11ShaderRuntime.D3D11_BIND_SHADER_RESOURCE
        };
        if (GetVtbl<CreateTexture2DDel>(_device, 5)(_device, ref desc, IntPtr.Zero, out _cpuUploadBgraTex) < 0 ||
            _cpuUploadBgraTex == IntPtr.Zero)
            return false;

        var srvDesc = new D3d11ShaderRuntime.D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            ViewDimension = D3d11ShaderRuntime.D3D11_SRV_DIMENSION_TEXTURE2D,
            MostDetailedMip = 0,
            MipLevels = 1
        };
        if (D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.CreateSrvDel>(_device, 7)(_device, _cpuUploadBgraTex, ref srvDesc, out _cpuUploadBgraSrv) < 0)
            _cpuUploadBgraSrv = IntPtr.Zero;

        _uploadW = width;
        _uploadH = height;
        return true;
    }

    public static Rectangle ComputeUniformFitRect(int srcW, int srcH, int dstW, int dstH)
    {
        if (srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0)
            return new Rectangle(0, 0, Math.Max(0, dstW), Math.Max(0, dstH));

        double scale = Math.Min((double)dstW / srcW, (double)dstH / srcH);
        int rw = Math.Max(1, (int)Math.Round(srcW * scale));
        int rh = Math.Max(1, (int)Math.Round(srcH * scale));
        int x = (dstW - rw) / 2;
        int y = (dstH - rh) / 2;
        return new Rectangle(x, y, rw, rh);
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

    public bool TryReadLatestFrameBottomUpBgra(
        byte[] dstBottomUpBgra,
        int targetWidth,
        int targetHeight,
        out Rectangle destRect,
        out int srcWidth,
        out int srcHeight)
    {
        destRect = Rectangle.Empty;
        srcWidth = 0;
        srcHeight = 0;
        if (dstBottomUpBgra is null || targetWidth < 16 || targetHeight < 16)
            return false;

        if (!Monitor.TryEnter(_renderLock, 12))
            return false;

        try
        {
            if (!IsReady || !_hasLastFrame)
                return false;

            Rectangle readDest = Rectangle.Empty;
            int outSrcW = 0;
            int outSrcH = 0;

            bool ok = ExecuteWithDxgiLock(() =>
            {
                IntPtr srcTex;
                Rectangle crop;
                if (_lastFrameIsNative)
                {
                    srcTex = _lastFrameUsesCpuSrv ? _cpuUploadBgraTex : _nativeBgraTex;
                    crop = _nativeCropRect;
                }
                else
                {
                    srcTex = _lastFrameTex;
                    crop = _lastFrameSubRect;
                }

                if (srcTex == IntPtr.Zero)
                    return false;

                GetVtbl<Tex2DGetDescDel>(srcTex, 10)(srcTex, out var texDesc);
                int texW = (int)texDesc.Width;
                int texH = (int)texDesc.Height;
                if (texW < 16 || texH < 16)
                    return false;

                if (crop.Width <= 0 || crop.Height <= 0)
                    crop = new Rectangle(0, 0, texW, texH);

                int x = Math.Max(0, Math.Min(texW - 1, crop.Left));
                int y = Math.Max(0, Math.Min(texH - 1, crop.Top));
                int w = Math.Min(crop.Width, texW - x);
                int h = Math.Min(crop.Height, texH - y);
                if (w < 16 || h < 16)
                    return false;

                if (!EnsureRecordingStagingLocked(w, h))
                    return false;

                var box = new D3D11_BOX
                {
                    Left = (uint)x,
                    Top = (uint)y,
                    Front = 0,
                    Right = (uint)(x + w),
                    Bottom = (uint)(y + h),
                    Back = 1
                };
                GetVtbl<CopySubresourceRegionDel>(_context, 46)(_context, _recStagingTex, 0, 0, 0, 0, srcTex, 0, ref box);

                int hrMap = GetVtbl<ContextMapDel>(_context, 14)(_context, _recStagingTex, 0, D3D11_MAP_READ, 0, out var mapped);
                if (hrMap < 0 || mapped.pData == IntPtr.Zero || mapped.RowPitch < (uint)(w * 4))
                    return false;

                try
                {
                    RemoteDesktopSessionRecorder.BlitTopDownBgraToBottomUp(
                        mapped.pData,
                        (int)mapped.RowPitch,
                        w,
                        h,
                        dstBottomUpBgra,
                        targetWidth,
                        targetHeight,
                        out readDest);
                }
                finally
                {
                    GetVtbl<ContextUnmapDel>(_context, 15)(_context, _recStagingTex, 0);
                }

                outSrcW = _lastSourceW > 0 ? _lastSourceW : w;
                outSrcH = _lastSourceH > 0 ? _lastSourceH : h;
                return !readDest.IsEmpty;
            });

            if (ok)
            {
                destRect = readDest;
                srcWidth = outSrcW;
                srcHeight = outSrcH;
            }
            return ok;
        }
        finally
        {
            Monitor.Exit(_renderLock);
        }
    }

    public void ReleaseRecordingStaging()
    {
        lock (_renderLock)
        {
            SafeRelease(ref _recStagingTex);
            _recStagingW = 0;
            _recStagingH = 0;
        }
    }

    private bool EnsureRecordingStagingLocked(int width, int height)
    {
        if (_recStagingTex != IntPtr.Zero && _recStagingW == width && _recStagingH == height)
            return true;

        SafeRelease(ref _recStagingTex);
        _recStagingW = 0;
        _recStagingH = 0;

        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE_STAGING,
            BindFlags = 0,
            CPUAccessFlags = D3D11_CPU_ACCESS_READ,
            MiscFlags = 0
        };

        if (GetVtbl<CreateTexture2DDel>(_device, 5)(_device, ref desc, IntPtr.Zero, out _recStagingTex) < 0 ||
            _recStagingTex == IntPtr.Zero)
            return false;

        _recStagingW = width;
        _recStagingH = height;
        return true;
    }

    public void Dispose()
    {
        lock (_renderLock)
        {
            if (_disposed) return;
            _disposed = true;
            _crispScaler?.Dispose();
            _crispScaler = null;
            _cursorOverlay?.Dispose();
            _cursorOverlay = null;
            SafeRelease(ref _recStagingTex);
            _recStagingW = 0;
            _recStagingH = 0;
            SafeRelease(ref _cpuUploadBgraSrv);
            SafeRelease(ref _cpuUploadBgraTex);
            SafeRelease(ref _nativeBgraVpOutView);
            SafeRelease(ref _nativeBgraSrv);
            SafeRelease(ref _nativeBgraTex);
            SafeRelease(ref _nativeVp);
            SafeRelease(ref _nativeVpEnum);
            SafeRelease(ref _lastFrameTex);
            SafeRelease(ref _vp);
            SafeRelease(ref _vpEnum);
            SafeRelease(ref _swapChain);
            if (_dxgiDeviceHandle != IntPtr.Zero && _dxgiManager != IntPtr.Zero)
            {
                try { GetVtbl<CloseDeviceHandleDel>(_dxgiManager, 3)(_dxgiManager, _dxgiDeviceHandle); } catch { }
                _dxgiDeviceHandle = IntPtr.Zero;
            }
            SafeRelease(ref _dxgiManager);
            SafeRelease(ref _videoContext);
            SafeRelease(ref _videoDevice);
            SafeRelease(ref _context);
            SafeRelease(ref _device);
        }
    }
}
