using System.Drawing;
using System.Runtime.InteropServices;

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
    private const uint D3D11_BIND_RENDER_TARGET = 0x20;
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const uint DXGI_FORMAT_NV12 = 103;
    private const uint DXGI_USAGE_RENDER_TARGET_OUTPUT = 0x20;
    private const int DXGI_SCALING_STRETCH = 0;
    private const int DXGI_SWAP_EFFECT_FLIP_DISCARD = 4;
    private const int DXGI_ALPHA_MODE_UNSPECIFIED = 0;
    private const int DXGI_PRESENT_ALLOW_TEARING = 0;

    private static readonly Guid IID_ID3D10Multithread = new("9B7E4E00-342C-4106-A19F-4F2704F689F0");
    private static readonly Guid IID_ID3D11VideoDevice = new("10EC4D5B-975A-4689-B9E4-D0AAC30FE333");
    private static readonly Guid IID_ID3D11VideoContext1 = new("A7F026DA-A5F8-4487-A564-15E34357651E");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid IID_IDXGIFactory2 = new("50c83a1c-e072-4c48-87b0-3630fa36a6d0");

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
    private delegate int ResetDeviceDel(IntPtr self, IntPtr pUnkDevice, uint resetToken);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateSwapChainForHwndDel(IntPtr self, IntPtr pDevice, IntPtr hWnd, ref DXGI_SWAP_CHAIN_DESC1 pDesc, IntPtr pFullscreenDesc, IntPtr pRestrictToOutput, out IntPtr ppSwapChain);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SwapChainPresentDel(IntPtr self, uint syncInterval, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SwapChainGetBufferDel(IntPtr self, uint buffer, in Guid riid, out IntPtr ppSurface);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SwapChainResizeBuffersDel(IntPtr self, uint bufferCount, uint width, uint height, uint newFormat, uint swapChainFlags);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateTexture2DDel(IntPtr self, ref D3D11_TEXTURE2D_DESC desc, IntPtr init, out IntPtr ppTex);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CopyResourceDel(IntPtr self, IntPtr pDst, IntPtr pSrc);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void UpdateSubresourceDel(IntPtr self, IntPtr pDstResource, uint dstSubresource, IntPtr pDstBox, IntPtr pSrcData, uint srcRowPitch, uint srcDepthPitch);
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
    private delegate void VPSetStreamRectDel(IntPtr self, IntPtr pVP, uint streamIdx, int enable, ref RECT pRect);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VPBltDel(IntPtr self, IntPtr pVP, IntPtr pOutView, uint outFrame, uint streamCount, ref D3D11_VIDEO_PROCESSOR_STREAM streams);

    private readonly object _renderLock = new();
    private IntPtr _device;
    private IntPtr _context;
    private IntPtr _videoDevice;
    private IntPtr _videoContext;
    private IntPtr _dxgiManager;
    private IntPtr _swapChain;
    private IntPtr _vpEnum;
    private IntPtr _vp;
    private IntPtr _lastFrameTex;
    private IntPtr _cpuUploadBgraTex;

    private int _viewportWidth;
    private int _viewportHeight;
    private int _vpSrcW;
    private int _vpSrcH;
    private int _vpDstW;
    private int _vpDstH;
    private int _uploadW;
    private int _uploadH;
    private bool _hasLastFrame;
    private Rectangle _videoRect;
    private bool _disposed;

    public IntPtr DxgiDeviceManagerPointer => _dxgiManager;
    public bool IsReady => !_disposed && _swapChain != IntPtr.Zero && _device != IntPtr.Zero;
    public Rectangle VideoViewportRect { get { lock (_renderLock) return _videoRect; } }

    private RemoteD3d11VideoRenderer(
        IntPtr device,
        IntPtr context,
        IntPtr videoDevice,
        IntPtr videoContext,
        IntPtr dxgiManager,
        IntPtr swapChain,
        int width,
        int height)
    {
        _device = device;
        _context = context;
        _videoDevice = videoDevice;
        _videoContext = videoContext;
        _dxgiManager = dxgiManager;
        _swapChain = swapChain;
        _viewportWidth = Math.Max(16, width);
        _viewportHeight = Math.Max(16, height);
        _videoRect = new Rectangle(0, 0, _viewportWidth, _viewportHeight);
    }

    public static RemoteD3d11VideoRenderer? TryCreate(IntPtr hwnd, int initialWidth, int initialHeight)
    {
        if (hwnd == IntPtr.Zero) return null;

        IntPtr dev = IntPtr.Zero, ctx = IntPtr.Zero, vd = IntPtr.Zero, vc = IntPtr.Zero;
        IntPtr dm = IntPtr.Zero, factory2 = IntPtr.Zero, swapChain = IntPtr.Zero;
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

            if (CreateDXGIFactory1(IID_IDXGIFactory2, out factory2) < 0 || factory2 == IntPtr.Zero)
                return null;

            var scDesc = new DXGI_SWAP_CHAIN_DESC1
            {
                Width = (uint)w,
                Height = (uint)h,
                Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                Stereo = 0,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT,
                BufferCount = 2,
                Scaling = DXGI_SCALING_STRETCH,
                SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD,
                AlphaMode = DXGI_ALPHA_MODE_UNSPECIFIED,
                Flags = 0
            };

            if (GetVtbl<CreateSwapChainForHwndDel>(factory2, 15)(factory2, dev, hwnd, ref scDesc, IntPtr.Zero, IntPtr.Zero, out swapChain) < 0 ||
                swapChain == IntPtr.Zero)
                return null;

            var renderer = new RemoteD3d11VideoRenderer(dev, ctx, vd, vc, dm, swapChain, w, h);
            dev = ctx = vd = vc = dm = swapChain = IntPtr.Zero;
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
            SafeRelease(ref dm);
            SafeRelease(ref vc);
            SafeRelease(ref vd);
            SafeRelease(ref ctx);
            SafeRelease(ref dev);
        }
    }

    public bool PresentGpuNv12(IntPtr nv12Tex, uint subresourceIndex, int srcWidth, int srcHeight)
    {
        if (nv12Tex == IntPtr.Zero || srcWidth < 16 || srcHeight < 16)
            return false;

        lock (_renderLock)
        {
            if (!IsReady) return false;
            return BlitTextureToSwapChainLocked(nv12Tex, subresourceIndex, srcWidth, srcHeight, saveLastFrame: true);
        }
    }

    public bool PresentCpuBgra(byte[] bgra, int srcWidth, int srcHeight, int srcStride)
    {
        if (bgra is null || srcWidth < 16 || srcHeight < 16 || bgra.Length < srcStride * srcHeight)
            return false;

        lock (_renderLock)
        {
            if (!IsReady) return false;
            if (!EnsureCpuUploadTextureLocked(srcWidth, srcHeight))
                return false;

            fixed (byte* pData = bgra)
            {
                GetVtbl<UpdateSubresourceDel>(_context, 48)(
                    _context, _cpuUploadBgraTex, 0, IntPtr.Zero, (IntPtr)pData, (uint)srcStride, 0);
            }
            return BlitTextureToSwapChainLocked(_cpuUploadBgraTex, 0, srcWidth, srcHeight, saveLastFrame: true);
        }
    }

    public void Resize(int width, int height)
    {
        if (width < 16 || height < 16) return;
        lock (_renderLock)
        {
            if (!IsReady) return;
            if (_viewportWidth == width && _viewportHeight == height) return;

            _viewportWidth = width;
            _viewportHeight = height;
            SafeRelease(ref _vp);
            SafeRelease(ref _vpEnum);
            _vpSrcW = _vpSrcH = _vpDstW = _vpDstH = 0;

            int hr = GetVtbl<SwapChainResizeBuffersDel>(_swapChain, 13)(_swapChain, 0, (uint)width, (uint)height, 0, 0);
            if (hr >= 0 && _hasLastFrame && _lastFrameTex != IntPtr.Zero)
                BlitTextureToSwapChainLocked(_lastFrameTex, 0, _uploadW > 0 ? _uploadW : width, _uploadH > 0 ? _uploadH : height, saveLastFrame: false);
        }
    }

    public void RedrawLastFrame()
    {
        lock (_renderLock)
        {
            if (!IsReady || !_hasLastFrame || _lastFrameTex == IntPtr.Zero) return;
            BlitTextureToSwapChainLocked(_lastFrameTex, 0, _viewportWidth, _viewportHeight, saveLastFrame: false);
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

    private bool BlitTextureToSwapChainLocked(IntPtr srcTex, uint subresourceIndex, int srcWidth, int srcHeight, bool saveLastFrame)
    {
        if (!EnsureVideoProcessorLocked(srcWidth, srcHeight, _viewportWidth, _viewportHeight))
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

            var destRect = ComputeUniformFitRect(srcWidth, srcHeight, _viewportWidth, _viewportHeight);
            _videoRect = destRect;

            var rSrc = new RECT { Left = 0, Top = 0, Right = srcWidth, Bottom = srcHeight };
            var rDst = new RECT { Left = destRect.Left, Top = destRect.Top, Right = destRect.Right, Bottom = destRect.Bottom };
            var rTarget = new RECT { Left = 0, Top = 0, Right = _viewportWidth, Bottom = _viewportHeight };
            var bg = new D3D11_VIDEO_COLOR_RGBA { R = 14f / 255f, G = 16f / 255f, B = 18f / 255f, A = 1f };

            GetVtbl<VPSetOutputTargetRectDel>(_videoContext, 13)(_videoContext, _vp, 1, ref rTarget);
            GetVtbl<VPSetOutputBackgroundColorDel>(_videoContext, 14)(_videoContext, _vp, 0, ref bg);
            GetVtbl<VPSetStreamRectDel>(_videoContext, 30)(_videoContext, _vp, 0, 1, ref rSrc);
            GetVtbl<VPSetStreamRectDel>(_videoContext, 31)(_videoContext, _vp, 0, 1, ref rDst);

            var stream = new D3D11_VIDEO_PROCESSOR_STREAM { Enable = 1, pInputSurface = inView };
            int hrBlt = GetVtbl<VPBltDel>(_videoContext, 53)(_videoContext, _vp, outView, 0, 1, ref stream);
            if (hrBlt < 0)
                return false;

            if (saveLastFrame && EnsureLastFrameTextureLocked(_viewportWidth, _viewportHeight))
            {
                GetVtbl<CopyResourceDel>(_context, 47)(_context, _lastFrameTex, backBuffer);
                _hasLastFrame = true;
            }

            GetVtbl<SwapChainPresentDel>(_swapChain, 8)(_swapChain, 0, DXGI_PRESENT_ALLOW_TEARING);
            return true;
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
            Usage = 0 // Playback normal
        };

        if (GetVtbl<CreateVPEnumDel>(_videoDevice, 10)(_videoDevice, ref cDesc, out _vpEnum) < 0 || _vpEnum == IntPtr.Zero)
            return false;
        if (GetVtbl<CreateVPDel>(_videoDevice, 4)(_videoDevice, _vpEnum, 0, out _vp) < 0 || _vp == IntPtr.Zero)
        {
            SafeRelease(ref _vpEnum);
            return false;
        }

        _vpSrcW = srcW;
        _vpSrcH = srcH;
        _vpDstW = dstW;
        _vpDstH = dstH;
        return true;
    }

    private bool EnsureLastFrameTextureLocked(int width, int height)
    {
        if (_lastFrameTex != IntPtr.Zero && _vpDstW == width && _vpDstH == height)
            return true;

        SafeRelease(ref _lastFrameTex);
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
        if (GetVtbl<CreateTexture2DDel>(_device, 5)(_device, ref desc, IntPtr.Zero, out _lastFrameTex) < 0)
            return false;
        return _lastFrameTex != IntPtr.Zero;
    }

    private bool EnsureCpuUploadTextureLocked(int width, int height)
    {
        if (_cpuUploadBgraTex != IntPtr.Zero && _uploadW == width && _uploadH == height)
            return true;

        SafeRelease(ref _cpuUploadBgraTex);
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
        if (GetVtbl<CreateTexture2DDel>(_device, 5)(_device, ref desc, IntPtr.Zero, out _cpuUploadBgraTex) < 0 ||
            _cpuUploadBgraTex == IntPtr.Zero)
            return false;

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

    public void Dispose()
    {
        lock (_renderLock)
        {
            if (_disposed) return;
            _disposed = true;
            SafeRelease(ref _cpuUploadBgraTex);
            SafeRelease(ref _lastFrameTex);
            SafeRelease(ref _vp);
            SafeRelease(ref _vpEnum);
            SafeRelease(ref _swapChain);
            SafeRelease(ref _dxgiManager);
            SafeRelease(ref _videoContext);
            SafeRelease(ref _videoDevice);
            SafeRelease(ref _context);
            SafeRelease(ref _device);
        }
    }
}
