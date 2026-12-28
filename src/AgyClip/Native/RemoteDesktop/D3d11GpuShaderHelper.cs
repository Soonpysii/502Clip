using System.Drawing;
using System.Runtime.InteropServices;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// Shared raw D3D11/HLSL helper built on Windows inbox d3dcompiler_47.dll (zero external dependencies).
/// Provides GPU-only HDR/WCG -> sRGB tone mapping and crisp area-box/Catmull-Rom desktop scaling.
/// </summary>
internal static unsafe class D3d11ShaderRuntime
{
    public const uint D3D11_USAGE_DEFAULT = 0;
    public const uint D3D11_BIND_CONSTANT_BUFFER = 0x4;
    public const uint D3D11_BIND_SHADER_RESOURCE = 0x8;
    public const uint D3D11_BIND_RENDER_TARGET = 0x20;
    public const uint D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST = 4;
    public const uint D3D11_SRV_DIMENSION_TEXTURE2D = 4;
    public const uint D3D11_RTV_DIMENSION_TEXTURE2D = 4;
    public const uint D3D11_FILTER_MIN_MAG_MIP_LINEAR = 0x15;
    public const uint D3D11_TEXTURE_ADDRESS_CLAMP = 3;
    public const uint D3D11_COMPARISON_NEVER = 1;

    public const uint D3D11_BLEND_ONE = 2;
    public const uint D3D11_BLEND_SRC_ALPHA = 5;
    public const uint D3D11_BLEND_INV_SRC_ALPHA = 6;
    public const uint D3D11_BLEND_OP_ADD = 1;
    public const byte D3D11_COLOR_WRITE_ENABLE_ALL = 0x0F;

    public const uint DXGI_FORMAT_R16G16B16A16_FLOAT = 10;
    public const uint DXGI_FORMAT_R10G10B10A2_UNORM = 24;
    public const uint DXGI_FORMAT_R8G8_UNORM = 49;
    public const uint DXGI_FORMAT_R8_UNORM = 61;
    public const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;

    private const uint D3DCOMPILE_OPTIMIZATION_LEVEL3 = 1 << 15;

    internal const string FullscreenVsHlsl = @"
struct VSOut { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
VSOut main(uint id : SV_VertexID) {
    VSOut o;
    o.uv = float2((id << 1) & 2, id & 2);
    o.pos = float4(o.uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    return o;
}";

    [StructLayout(LayoutKind.Sequential)]
    public struct DXGI_SAMPLE_DESC
    {
        public uint Count;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_TEXTURE2D_DESC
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
    public struct D3D11_BUFFER_DESC
    {
        public uint ByteWidth;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
        public uint StructureByteStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_SHADER_RESOURCE_VIEW_DESC
    {
        public uint Format;
        public uint ViewDimension;
        public uint MostDetailedMip;
        public uint MipLevels;
        public uint Pad0;
        public uint Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_RENDER_TARGET_VIEW_DESC
    {
        public uint Format;
        public uint ViewDimension;
        public uint MipSlice;
        public uint Pad0;
        public uint Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_SAMPLER_DESC
    {
        public uint Filter;
        public uint AddressU;
        public uint AddressV;
        public uint AddressW;
        public float MipLODBias;
        public uint MaxAnisotropy;
        public uint ComparisonFunc;
        public float BorderColor0;
        public float BorderColor1;
        public float BorderColor2;
        public float BorderColor3;
        public float MinLOD;
        public float MaxLOD;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_VIEWPORT
    {
        public float TopLeftX;
        public float TopLeftY;
        public float Width;
        public float Height;
        public float MinDepth;
        public float MaxDepth;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_RENDER_TARGET_BLEND_DESC
    {
        public int BlendEnable;
        public uint SrcBlend;
        public uint DestBlend;
        public uint BlendOp;
        public uint SrcBlendAlpha;
        public uint DestBlendAlpha;
        public uint BlendOpAlpha;
        public byte RenderTargetWriteMask;
        private byte _pad0;
        private byte _pad1;
        private byte _pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_BLEND_DESC
    {
        public int AlphaToCoverageEnable;
        public int IndependentBlendEnable;
        public D3D11_RENDER_TARGET_BLEND_DESC RenderTarget0;
        public D3D11_RENDER_TARGET_BLEND_DESC RenderTarget1;
        public D3D11_RENDER_TARGET_BLEND_DESC RenderTarget2;
        public D3D11_RENDER_TARGET_BLEND_DESC RenderTarget3;
        public D3D11_RENDER_TARGET_BLEND_DESC RenderTarget4;
        public D3D11_RENDER_TARGET_BLEND_DESC RenderTarget5;
        public D3D11_RENDER_TARGET_BLEND_DESC RenderTarget6;
        public D3D11_RENDER_TARGET_BLEND_DESC RenderTarget7;
    }

    [DllImport("d3dcompiler_47.dll", ExactSpelling = true)]
    private static extern int D3DCompile(
        IntPtr pSrcData,
        UIntPtr srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? pSourceName,
        IntPtr pDefines,
        IntPtr pInclude,
        [MarshalAs(UnmanagedType.LPStr)] string pEntrypoint,
        [MarshalAs(UnmanagedType.LPStr)] string pTarget,
        uint flags1,
        uint flags2,
        out IntPtr ppCode,
        out IntPtr ppErrorMsgs);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr BlobGetBufferPointerDel(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate UIntPtr BlobGetBufferSizeDel(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int CreateBufferDel(IntPtr self, ref D3D11_BUFFER_DESC pDesc, IntPtr pInitialData, out IntPtr ppBuffer);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int CreateTexture2DDel(IntPtr self, ref D3D11_TEXTURE2D_DESC pDesc, IntPtr pInitialData, out IntPtr ppTex);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int CreateSrvDel(IntPtr self, IntPtr pResource, ref D3D11_SHADER_RESOURCE_VIEW_DESC pDesc, out IntPtr ppSRView);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int CreateRtvDel(IntPtr self, IntPtr pResource, IntPtr pDesc, out IntPtr ppRTView);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int CreateRtvDescDel(IntPtr self, IntPtr pResource, ref D3D11_RENDER_TARGET_VIEW_DESC pDesc, out IntPtr ppRTView);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int CreateVertexShaderDel(IntPtr self, IntPtr pShaderBytecode, UIntPtr bytecodeLength, IntPtr pClassLinkage, out IntPtr ppVertexShader);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int CreatePixelShaderDel(IntPtr self, IntPtr pShaderBytecode, UIntPtr bytecodeLength, IntPtr pClassLinkage, out IntPtr ppPixelShader);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int CreateBlendStateDel(IntPtr self, ref D3D11_BLEND_DESC pBlendStateDesc, out IntPtr ppBlendState);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int CreateSamplerStateDel(IntPtr self, ref D3D11_SAMPLER_DESC pSamplerDesc, out IntPtr ppSamplerState);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void PSSetShaderResourcesDel(IntPtr self, uint startSlot, uint numViews, IntPtr* ppShaderResourceViews);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void PSSetShaderDel(IntPtr self, IntPtr pPixelShader, IntPtr ppClassInstances, uint numClassInstances);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void PSSetSamplersDel(IntPtr self, uint startSlot, uint numSamplers, IntPtr* ppSamplers);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void VSSetShaderDel(IntPtr self, IntPtr pVertexShader, IntPtr ppClassInstances, uint numClassInstances);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void DrawDel(IntPtr self, uint vertexCount, uint startVertexLocation);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void PSSetConstantBuffersDel(IntPtr self, uint startSlot, uint numBuffers, IntPtr* ppConstantBuffers);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void IASetInputLayoutDel(IntPtr self, IntPtr pInputLayout);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void IASetPrimitiveTopologyDel(IntPtr self, uint topology);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void OMSetRenderTargetsDel(IntPtr self, uint numViews, IntPtr* ppRenderTargetViews, IntPtr pDepthStencilView);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void OMSetBlendStateDel(IntPtr self, IntPtr pBlendState, IntPtr blendFactor, uint sampleMask);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void RSSetStateDel(IntPtr self, IntPtr pRasterizerState);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void RSSetViewportsDel(IntPtr self, uint numViewports, ref D3D11_VIEWPORT pViewports);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void UpdateSubresourceDel(IntPtr self, IntPtr pDstResource, uint dstSubresource, IntPtr pDstBox, IntPtr pSrcData, uint srcRowPitch, uint srcDepthPitch);

    public static bool TryCompileShader(string hlsl, string entryPoint, string profile, out IntPtr bytecodeBlob)
    {
        bytecodeBlob = IntPtr.Zero;
        IntPtr srcPtr = IntPtr.Zero;
        IntPtr errBlob = IntPtr.Zero;
        try
        {
            byte[] utf8 = System.Text.Encoding.ASCII.GetBytes(hlsl);
            srcPtr = Marshal.AllocHGlobal(utf8.Length);
            Marshal.Copy(utf8, 0, srcPtr, utf8.Length);
            int hr = D3DCompile(
                srcPtr,
                (UIntPtr)utf8.Length,
                null,
                IntPtr.Zero,
                IntPtr.Zero,
                entryPoint,
                profile,
                D3DCOMPILE_OPTIMIZATION_LEVEL3,
                0,
                out bytecodeBlob,
                out errBlob);
            if (hr < 0 || bytecodeBlob == IntPtr.Zero)
            {
                SafeRelease(ref bytecodeBlob);
                return false;
            }
            return true;
        }
        catch
        {
            SafeRelease(ref bytecodeBlob);
            return false;
        }
        finally
        {
            SafeRelease(ref errBlob);
            if (srcPtr != IntPtr.Zero) Marshal.FreeHGlobal(srcPtr);
        }
    }

    public static IntPtr CreateVertexShaderFromBlob(IntPtr device, IntPtr blob)
    {
        IntPtr ptr = GetVtbl<BlobGetBufferPointerDel>(blob, 3)(blob);
        UIntPtr size = GetVtbl<BlobGetBufferSizeDel>(blob, 4)(blob);
        if (GetVtbl<CreateVertexShaderDel>(device, 12)(device, ptr, size, IntPtr.Zero, out IntPtr vs) < 0)
            return IntPtr.Zero;
        return vs;
    }

    public static IntPtr CreatePixelShaderFromBlob(IntPtr device, IntPtr blob)
    {
        IntPtr ptr = GetVtbl<BlobGetBufferPointerDel>(blob, 3)(blob);
        UIntPtr size = GetVtbl<BlobGetBufferSizeDel>(blob, 4)(blob);
        if (GetVtbl<CreatePixelShaderDel>(device, 15)(device, ptr, size, IntPtr.Zero, out IntPtr ps) < 0)
            return IntPtr.Zero;
        return ps;
    }

    public static T GetVtbl<T>(IntPtr comPtr, int slot) where T : Delegate
    {
        IntPtr vtbl = Marshal.ReadIntPtr(comPtr);
        IntPtr fnPtr = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
    }

    public static void SafeRelease(ref IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
        {
            try { Marshal.Release(ptr); } catch { }
            ptr = IntPtr.Zero;
        }
    }
}

/// <summary>
/// GPU-only HDR/WCG (FP16 scRGB / 10-bit PQ ST.2084 / 10-bit SDR) -> SDR sRGB BGRA8 tone-mapper.
/// Keeps SDR desktop whites at exact 255 with zero CPU readback or staging copy.
/// </summary>
internal sealed unsafe class D3d11HdrToneMapper : IDisposable
{
    private const string HdrPsHlsl = @"
Texture2D<float4> srcTex : register(t0);
cbuffer Params : register(b0) {
    float sdrWhiteScale;
    float mode;
    float pad0;
    float pad1;
};

float3 LinearToSrgb(float3 c) {
    c = saturate(c);
    float3 lo = 12.92 * c;
    float3 hi = 1.055 * pow(max(c, 1e-6), 1.0 / 2.4) - 0.055;
    return (c <= 0.0031308) ? lo : hi;
}

float3 PqToLinearNits(float3 v) {
    v = saturate(v);
    const float m1 = 2610.0 / 16384.0;
    const float m2 = (2523.0 / 4096.0) * 128.0;
    const float c1 = 3424.0 / 4096.0;
    const float c2 = (2413.0 / 4096.0) * 32.0;
    const float c3 = (2392.0 / 4096.0) * 32.0;
    float3 vp = pow(max(v, 0.0), 1.0 / m2);
    float3 num = max(0.0, vp - c1);
    float3 den = max(1e-6, c2 - c3 * vp);
    return 10000.0 * pow(num / den, 1.0 / m1);
}

float4 main(float4 pos : SV_POSITION, float2 uv : TEXCOORD0) : SV_TARGET {
    float3 rgb = srcTex.Load(int3(int2(pos.xy), 0)).rgb;
    float scale = max(1.0, sdrWhiteScale);
    if (mode < 0.5) {
        float3 lin = max(0.0, rgb) / scale;
        return float4(LinearToSrgb(lin), 1.0);
    } else if (mode < 1.5) {
        float3 nits = PqToLinearNits(rgb);
        float3 lin = nits / (80.0 * scale);
        return float4(LinearToSrgb(lin), 1.0);
    } else {
        return float4(saturate(rgb), 1.0);
    }
}";

    [StructLayout(LayoutKind.Sequential)]
    private struct ToneMapParams
    {
        public float SdrWhiteScale;
        public float Mode;
        public float Pad0;
        public float Pad1;
    }

    private IntPtr _device;
    private IntPtr _context;
    private IntPtr _vs;
    private IntPtr _ps;
    private IntPtr _cb;
    private IntPtr _outputTex;
    private IntPtr _outputRtv;
    private readonly int _width;
    private readonly int _height;
    private bool _disposed;

    public int Width => _width;
    public int Height => _height;

    private D3d11HdrToneMapper(
        IntPtr device, IntPtr context, IntPtr vs, IntPtr ps, IntPtr cb, IntPtr outputTex, IntPtr outputRtv, int width, int height)
    {
        _device = device;
        _context = context;
        _vs = vs;
        _ps = ps;
        _cb = cb;
        _outputTex = outputTex;
        _outputRtv = outputRtv;
        _width = width;
        _height = height;
    }

    public static D3d11HdrToneMapper? TryCreate(IntPtr d3dDevice, IntPtr d3dContext, int width, int height)
    {
        if (d3dDevice == IntPtr.Zero || d3dContext == IntPtr.Zero || width < 16 || height < 16)
            return null;

        IntPtr dev = IntPtr.Zero, ctx = IntPtr.Zero, vsBlob = IntPtr.Zero, psBlob = IntPtr.Zero;
        IntPtr vs = IntPtr.Zero, ps = IntPtr.Zero, cb = IntPtr.Zero, outTex = IntPtr.Zero, outRtv = IntPtr.Zero;
        try
        {
            if (!D3d11ShaderRuntime.TryCompileShader(D3d11ShaderRuntime.FullscreenVsHlsl, "main", "vs_5_0", out vsBlob))
                return null;
            if (!D3d11ShaderRuntime.TryCompileShader(HdrPsHlsl, "main", "ps_5_0", out psBlob))
                return null;

            Marshal.AddRef(d3dDevice); dev = d3dDevice;
            Marshal.AddRef(d3dContext); ctx = d3dContext;

            vs = D3d11ShaderRuntime.CreateVertexShaderFromBlob(dev, vsBlob);
            ps = D3d11ShaderRuntime.CreatePixelShaderFromBlob(dev, psBlob);
            if (vs == IntPtr.Zero || ps == IntPtr.Zero) return null;

            var cbDesc = new D3d11ShaderRuntime.D3D11_BUFFER_DESC
            {
                ByteWidth = 16,
                Usage = D3d11ShaderRuntime.D3D11_USAGE_DEFAULT,
                BindFlags = D3d11ShaderRuntime.D3D11_BIND_CONSTANT_BUFFER
            };
            if (D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.CreateBufferDel>(dev, 3)(dev, ref cbDesc, IntPtr.Zero, out cb) < 0 ||
                cb == IntPtr.Zero)
                return null;

            var texDesc = new D3d11ShaderRuntime.D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = D3d11ShaderRuntime.DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc = new D3d11ShaderRuntime.DXGI_SAMPLE_DESC { Count = 1 },
                Usage = D3d11ShaderRuntime.D3D11_USAGE_DEFAULT,
                BindFlags = D3d11ShaderRuntime.D3D11_BIND_RENDER_TARGET | D3d11ShaderRuntime.D3D11_BIND_SHADER_RESOURCE
            };
            if (D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.CreateTexture2DDel>(dev, 5)(dev, ref texDesc, IntPtr.Zero, out outTex) < 0 ||
                outTex == IntPtr.Zero)
                return null;

            if (D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.CreateRtvDel>(dev, 9)(dev, outTex, IntPtr.Zero, out outRtv) < 0 ||
                outRtv == IntPtr.Zero)
                return null;

            var result = new D3d11HdrToneMapper(dev, ctx, vs, ps, cb, outTex, outRtv, width, height);
            dev = ctx = vs = ps = cb = outTex = outRtv = IntPtr.Zero;
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            D3d11ShaderRuntime.SafeRelease(ref vsBlob);
            D3d11ShaderRuntime.SafeRelease(ref psBlob);
            D3d11ShaderRuntime.SafeRelease(ref outRtv);
            D3d11ShaderRuntime.SafeRelease(ref outTex);
            D3d11ShaderRuntime.SafeRelease(ref cb);
            D3d11ShaderRuntime.SafeRelease(ref ps);
            D3d11ShaderRuntime.SafeRelease(ref vs);
            D3d11ShaderRuntime.SafeRelease(ref ctx);
            D3d11ShaderRuntime.SafeRelease(ref dev);
        }
    }

    public IntPtr ConvertToGpuBgra(IntPtr srcTex, uint dxgiFormat, double sdrWhiteScale, bool hdrEnabled)
    {
        if (_disposed || srcTex == IntPtr.Zero) return IntPtr.Zero;
        float mode;
        if (dxgiFormat == D3d11ShaderRuntime.DXGI_FORMAT_R16G16B16A16_FLOAT)
            mode = 0f;
        else if (dxgiFormat == D3d11ShaderRuntime.DXGI_FORMAT_R10G10B10A2_UNORM)
            mode = hdrEnabled ? 1f : 2f;
        else
            return IntPtr.Zero;

        IntPtr srv = IntPtr.Zero;
        try
        {
            var srvDesc = new D3d11ShaderRuntime.D3D11_SHADER_RESOURCE_VIEW_DESC
            {
                Format = dxgiFormat,
                ViewDimension = D3d11ShaderRuntime.D3D11_SRV_DIMENSION_TEXTURE2D,
                MostDetailedMip = 0,
                MipLevels = 1
            };
            if (D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.CreateSrvDel>(_device, 7)(_device, srcTex, ref srvDesc, out srv) < 0 ||
                srv == IntPtr.Zero)
                return IntPtr.Zero;

            var p = new ToneMapParams { SdrWhiteScale = (float)Math.Max(1.0, sdrWhiteScale), Mode = mode };
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.UpdateSubresourceDel>(_context, 48)(
                _context, _cb, 0, IntPtr.Zero, (IntPtr)(&p), 0, 0);

            var vp = new D3d11ShaderRuntime.D3D11_VIEWPORT
            {
                TopLeftX = 0, TopLeftY = 0, Width = _width, Height = _height, MinDepth = 0, MaxDepth = 1
            };
            IntPtr rtvLocal = _outputRtv;
            IntPtr srvLocal = srv;
            IntPtr cbLocal = _cb;

            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.OMSetRenderTargetsDel>(_context, 33)(_context, 1, &rtvLocal, IntPtr.Zero);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.RSSetViewportsDel>(_context, 44)(_context, 1, ref vp);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.IASetInputLayoutDel>(_context, 17)(_context, IntPtr.Zero);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.IASetPrimitiveTopologyDel>(_context, 24)(_context, D3d11ShaderRuntime.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.VSSetShaderDel>(_context, 11)(_context, _vs, IntPtr.Zero, 0);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.PSSetShaderDel>(_context, 9)(_context, _ps, IntPtr.Zero, 0);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.PSSetShaderResourcesDel>(_context, 8)(_context, 0, 1, &srvLocal);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.PSSetConstantBuffersDel>(_context, 16)(_context, 0, 1, &cbLocal);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.OMSetBlendStateDel>(_context, 35)(_context, IntPtr.Zero, IntPtr.Zero, 0xFFFFFFFF);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.RSSetStateDel>(_context, 43)(_context, IntPtr.Zero);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.DrawDel>(_context, 13)(_context, 3, 0);

            IntPtr nullPtr = IntPtr.Zero;
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.PSSetShaderResourcesDel>(_context, 8)(_context, 0, 1, &nullPtr);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.OMSetRenderTargetsDel>(_context, 33)(_context, 0, null, IntPtr.Zero);
            return _outputTex;
        }
        catch
        {
            return IntPtr.Zero;
        }
        finally
        {
            D3d11ShaderRuntime.SafeRelease(ref srv);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        D3d11ShaderRuntime.SafeRelease(ref _outputRtv);
        D3d11ShaderRuntime.SafeRelease(ref _outputTex);
        D3d11ShaderRuntime.SafeRelease(ref _cb);
        D3d11ShaderRuntime.SafeRelease(ref _ps);
        D3d11ShaderRuntime.SafeRelease(ref _vs);
        D3d11ShaderRuntime.SafeRelease(ref _context);
        D3d11ShaderRuntime.SafeRelease(ref _device);
    }
}
/// <summary>
/// GPU-only ClearType-safe BT.709 Studio BGRA8 -> NV12 shader rendering directly into R8_UNORM (Y)
/// and R8G8_UNORM (UV) render-target views on each NV12 ring texture.
/// Cancels opposing ClearType cool/warm subpixel dipoles across [bx-2..bx+3] so white desktop text
/// never exhibits yellow/blue 4:2:0 halos while solid icons, photos, and CAD lines remain untouched.
/// </summary>
internal sealed unsafe class D3d11ClearTypeNv12Shader : IDisposable
{
    private const string YPsHlsl = @"
Texture2D<float4> srcTex : register(t0);
float4 main(float4 pos : SV_POSITION, float2 uv : TEXCOORD0) : SV_TARGET {
    float3 rgb = srcTex.Load(int3(int2(pos.xy), 0)).rgb;
    float y = dot(rgb, float3(0.18258588, 0.61423059, 0.06200706)) + (16.0 / 255.0);
    return float4(saturate(y), 0.0, 0.0, 1.0);
}";

    private const string UvPsHlsl = @"
Texture2D<float4> srcTex : register(t0);
cbuffer Params : register(b0) {
    int width;
    int height;
    int pad0;
    int pad1;
};

float2 SampleRowUv(int bx, int y) {
    int maxX = max(0, width - 1);
    float2 uvs[6];
    float maxCool = 0.0;
    float maxWarm = 0.0;
    float2 wideSum = float2(0.0, 0.0);

    [unroll]
    for (int k = -2; k <= 3; k++) {
        int sx = clamp(bx + k, 0, maxX);
        float3 rgb = srcTex.Load(int3(sx, y, 0)).rgb;
        float dU = dot(rgb, float3(-0.10064373, -0.33857195, 0.43921569));
        float dV = dot(rgb, float3(0.43921569, -0.39894216, -0.04027352));
        float2 uvVal = float2(dU, dV);
        uvs[k + 2] = uvVal;
        wideSum += uvVal;

        float cool = (dU > 0.01 && dV < 0.02) ? max(0.0, (dU - dV) * 0.5) : 0.0;
        float warm = (dU < -0.01 && dV > -0.02) ? max(0.0, (dV - dU) * 0.5) : 0.0;
        maxCool = max(maxCool, cool);
        maxWarm = max(maxWarm, warm);
    }

    float2 baseUv = 0.5 * (uvs[2] + uvs[3]);
    float2 wideUv = wideSum * (1.0 / 6.0);
    float dipole = min(maxCool, maxWarm);
    float t = smoothstep(0.02, 0.07, dipole);
    return lerp(baseUv, wideUv, t);
}

float4 main(float4 pos : SV_POSITION, float2 uv : TEXCOORD0) : SV_TARGET {
    int bx = int(pos.x) * 2;
    int by = int(pos.y) * 2;
    int y0 = clamp(by, 0, max(0, height - 1));
    int y1 = clamp(by + 1, 0, max(0, height - 1));
    float2 uv0 = SampleRowUv(bx, y0);
    float2 uv1 = SampleRowUv(bx, y1);
    float2 outUv = 0.5 * (uv0 + uv1) + (128.0 / 255.0);
    return float4(saturate(outUv), 0.0, 1.0);
}";

    [StructLayout(LayoutKind.Sequential)]
    private struct SizeParams
    {
        public int Width;
        public int Height;
        public int Pad0;
        public int Pad1;
    }

    private IntPtr _device;
    private IntPtr _context;
    private IntPtr _vs;
    private IntPtr _yPs;
    private IntPtr _uvPs;
    private IntPtr _cb;
    private readonly IntPtr[] _yRtvs;
    private readonly IntPtr[] _uvRtvs;
    private readonly int _width;
    private readonly int _height;
    private bool _disposed;

    private D3d11ClearTypeNv12Shader(
        IntPtr device, IntPtr context, IntPtr vs, IntPtr yPs, IntPtr uvPs, IntPtr cb,
        IntPtr[] yRtvs, IntPtr[] uvRtvs, int width, int height)
    {
        _device = device;
        _context = context;
        _vs = vs;
        _yPs = yPs;
        _uvPs = uvPs;
        _cb = cb;
        _yRtvs = yRtvs;
        _uvRtvs = uvRtvs;
        _width = width;
        _height = height;
    }

    public static D3d11ClearTypeNv12Shader? TryCreate(IntPtr d3dDevice, IntPtr d3dContext, IntPtr[] nv12Ring, int width, int height)
    {
        if (d3dDevice == IntPtr.Zero || d3dContext == IntPtr.Zero || nv12Ring is null || nv12Ring.Length == 0 ||
            width < 16 || height < 16)
            return null;

        IntPtr dev = IntPtr.Zero, ctx = IntPtr.Zero, vsBlob = IntPtr.Zero, yPsBlob = IntPtr.Zero, uvPsBlob = IntPtr.Zero;
        IntPtr vs = IntPtr.Zero, yPs = IntPtr.Zero, uvPs = IntPtr.Zero, cb = IntPtr.Zero;
        var yRtvs = new IntPtr[nv12Ring.Length];
        var uvRtvs = new IntPtr[nv12Ring.Length];

        try
        {
            if (!D3d11ShaderRuntime.TryCompileShader(D3d11ShaderRuntime.FullscreenVsHlsl, "main", "vs_5_0", out vsBlob))
                return null;
            if (!D3d11ShaderRuntime.TryCompileShader(YPsHlsl, "main", "ps_5_0", out yPsBlob))
                return null;
            if (!D3d11ShaderRuntime.TryCompileShader(UvPsHlsl, "main", "ps_5_0", out uvPsBlob))
                return null;

            Marshal.AddRef(d3dDevice); dev = d3dDevice;
            Marshal.AddRef(d3dContext); ctx = d3dContext;

            vs = D3d11ShaderRuntime.CreateVertexShaderFromBlob(dev, vsBlob);
            yPs = D3d11ShaderRuntime.CreatePixelShaderFromBlob(dev, yPsBlob);
            uvPs = D3d11ShaderRuntime.CreatePixelShaderFromBlob(dev, uvPsBlob);
            if (vs == IntPtr.Zero || yPs == IntPtr.Zero || uvPs == IntPtr.Zero) return null;

            var cbDesc = new D3d11ShaderRuntime.D3D11_BUFFER_DESC
            {
                ByteWidth = 16,
                Usage = D3d11ShaderRuntime.D3D11_USAGE_DEFAULT,
                BindFlags = D3d11ShaderRuntime.D3D11_BIND_CONSTANT_BUFFER
            };
            if (D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.CreateBufferDel>(dev, 3)(dev, ref cbDesc, IntPtr.Zero, out cb) < 0 ||
                cb == IntPtr.Zero)
                return null;

            var sz = new SizeParams { Width = width, Height = height };
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.UpdateSubresourceDel>(ctx, 48)(ctx, cb, 0, IntPtr.Zero, (IntPtr)(&sz), 0, 0);

            var createRtv = D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.CreateRtvDescDel>(dev, 9);
            var yRtvDesc = new D3d11ShaderRuntime.D3D11_RENDER_TARGET_VIEW_DESC
            {
                Format = D3d11ShaderRuntime.DXGI_FORMAT_R8_UNORM,
                ViewDimension = D3d11ShaderRuntime.D3D11_RTV_DIMENSION_TEXTURE2D,
                MipSlice = 0
            };
            var uvRtvDesc = new D3d11ShaderRuntime.D3D11_RENDER_TARGET_VIEW_DESC
            {
                Format = D3d11ShaderRuntime.DXGI_FORMAT_R8G8_UNORM,
                ViewDimension = D3d11ShaderRuntime.D3D11_RTV_DIMENSION_TEXTURE2D,
                MipSlice = 0
            };

            for (int i = 0; i < nv12Ring.Length; i++)
            {
                if (nv12Ring[i] == IntPtr.Zero) return null;
                if (createRtv(dev, nv12Ring[i], ref yRtvDesc, out yRtvs[i]) < 0 || yRtvs[i] == IntPtr.Zero)
                    return null;
                if (createRtv(dev, nv12Ring[i], ref uvRtvDesc, out uvRtvs[i]) < 0 || uvRtvs[i] == IntPtr.Zero)
                    return null;
            }

            var result = new D3d11ClearTypeNv12Shader(dev, ctx, vs, yPs, uvPs, cb, yRtvs, uvRtvs, width, height);
            dev = ctx = vs = yPs = uvPs = cb = IntPtr.Zero;
            yRtvs = Array.Empty<IntPtr>();
            uvRtvs = Array.Empty<IntPtr>();
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            for (int i = 0; i < yRtvs.Length; i++) D3d11ShaderRuntime.SafeRelease(ref yRtvs[i]);
            for (int i = 0; i < uvRtvs.Length; i++) D3d11ShaderRuntime.SafeRelease(ref uvRtvs[i]);
            D3d11ShaderRuntime.SafeRelease(ref vsBlob);
            D3d11ShaderRuntime.SafeRelease(ref yPsBlob);
            D3d11ShaderRuntime.SafeRelease(ref uvPsBlob);
            D3d11ShaderRuntime.SafeRelease(ref cb);
            D3d11ShaderRuntime.SafeRelease(ref uvPs);
            D3d11ShaderRuntime.SafeRelease(ref yPs);
            D3d11ShaderRuntime.SafeRelease(ref vs);
            D3d11ShaderRuntime.SafeRelease(ref ctx);
            D3d11ShaderRuntime.SafeRelease(ref dev);
        }
    }

    public bool TryConvert(IntPtr srcBgraTex, int slot)
    {
        if (_disposed || srcBgraTex == IntPtr.Zero || (uint)slot >= (uint)_yRtvs.Length)
            return false;

        IntPtr srv = IntPtr.Zero;
        try
        {
            var srvDesc = new D3d11ShaderRuntime.D3D11_SHADER_RESOURCE_VIEW_DESC
            {
                Format = D3d11ShaderRuntime.DXGI_FORMAT_B8G8R8A8_UNORM,
                ViewDimension = D3d11ShaderRuntime.D3D11_SRV_DIMENSION_TEXTURE2D,
                MostDetailedMip = 0,
                MipLevels = 1
            };
            if (D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.CreateSrvDel>(_device, 7)(_device, srcBgraTex, ref srvDesc, out srv) < 0 ||
                srv == IntPtr.Zero)
                return false;

            IntPtr srvLocal = srv;
            IntPtr cbLocal = _cb;
            IntPtr yRtv = _yRtvs[slot];
            IntPtr uvRtv = _uvRtvs[slot];

            var setRtvs = D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.OMSetRenderTargetsDel>(_context, 33);
            var setVp = D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.RSSetViewportsDel>(_context, 44);
            var setPs = D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.PSSetShaderDel>(_context, 9);
            var setSrvs = D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.PSSetShaderResourcesDel>(_context, 8);
            var draw = D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.DrawDel>(_context, 13);

            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.IASetInputLayoutDel>(_context, 17)(_context, IntPtr.Zero);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.IASetPrimitiveTopologyDel>(_context, 24)(_context, D3d11ShaderRuntime.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.VSSetShaderDel>(_context, 11)(_context, _vs, IntPtr.Zero, 0);
            setSrvs(_context, 0, 1, &srvLocal);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.PSSetConstantBuffersDel>(_context, 16)(_context, 0, 1, &cbLocal);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.OMSetBlendStateDel>(_context, 35)(_context, IntPtr.Zero, IntPtr.Zero, 0xFFFFFFFF);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.RSSetStateDel>(_context, 43)(_context, IntPtr.Zero);

            // Pass 1: Y plane (full W x H)
            var vpY = new D3d11ShaderRuntime.D3D11_VIEWPORT { TopLeftX = 0, TopLeftY = 0, Width = _width, Height = _height, MinDepth = 0, MaxDepth = 1 };
            setRtvs(_context, 1, &yRtv, IntPtr.Zero);
            setVp(_context, 1, ref vpY);
            setPs(_context, _yPs, IntPtr.Zero, 0);
            draw(_context, 3, 0);

            // Pass 2: UV plane (half W/2 x H/2 with ClearType opposing dipole cancellation)
            var vpUv = new D3d11ShaderRuntime.D3D11_VIEWPORT { TopLeftX = 0, TopLeftY = 0, Width = Math.Max(1, _width / 2), Height = Math.Max(1, _height / 2), MinDepth = 0, MaxDepth = 1 };
            setRtvs(_context, 1, &uvRtv, IntPtr.Zero);
            setVp(_context, 1, ref vpUv);
            setPs(_context, _uvPs, IntPtr.Zero, 0);
            draw(_context, 3, 0);

            IntPtr nullPtr = IntPtr.Zero;
            setSrvs(_context, 0, 1, &nullPtr);
            setRtvs(_context, 0, null, IntPtr.Zero);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            D3d11ShaderRuntime.SafeRelease(ref srv);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (int i = 0; i < _yRtvs.Length; i++) D3d11ShaderRuntime.SafeRelease(ref _yRtvs[i]);
        for (int i = 0; i < _uvRtvs.Length; i++) D3d11ShaderRuntime.SafeRelease(ref _uvRtvs[i]);
        D3d11ShaderRuntime.SafeRelease(ref _cb);
        D3d11ShaderRuntime.SafeRelease(ref _uvPs);
        D3d11ShaderRuntime.SafeRelease(ref _yPs);
        D3d11ShaderRuntime.SafeRelease(ref _vs);
        D3d11ShaderRuntime.SafeRelease(ref _context);
        D3d11ShaderRuntime.SafeRelease(ref _device);
    }
}
/// <summary>
/// GPU desktop-text scaler:
/// - Downscale (scale &gt; 1.005): stratified 4x4 bilinear area integration (never drops 1px strokes!).
/// - Near 1:1: exact center tap (zero blur, zero ringing).
/// - Upscale: 16-tap Mitchell-Netravali (B=1/3, C=1/3) cubic filter eliminating text-edge color ringing.
/// </summary>
internal sealed unsafe class D3d11CrispScaler : IDisposable
{
    private const string CrispScalerPsHlsl = @"
Texture2D<float4> srcTex : register(t0);
SamplerState linClamp : register(s0);
cbuffer Params : register(b0) {
    float4 srcUvRect;
    float2 srcTexSize;
    float2 dstRectSize;
};

float MitchellWeight(float d) {
    d = abs(d);
    if (d < 1.0)
        return ((7.0 * d - 12.0) * d * d + (16.0 / 3.0)) * (1.0 / 6.0);
    if (d < 2.0)
        return ((((-7.0 / 3.0) * d + 12.0) * d - 20.0) * d + (32.0 / 3.0)) * (1.0 / 6.0);
    return 0.0;
}

float4 SampleMitchell(float2 uv, float2 texel) {
    float2 coord = uv * srcTexSize - 0.5;
    float2 baseIdx = floor(coord);
    float2 f = coord - baseIdx;
    float wxArr[4] = { MitchellWeight(f.x + 1.0), MitchellWeight(f.x), MitchellWeight(1.0 - f.x), MitchellWeight(2.0 - f.x) };
    float wyArr[4] = { MitchellWeight(f.y + 1.0), MitchellWeight(f.y), MitchellWeight(1.0 - f.y), MitchellWeight(2.0 - f.y) };
    float2 uv0 = (baseIdx + 0.5) * texel;
    float3 acc = float3(0.0, 0.0, 0.0);
    float wSum = 0.0;
    [unroll]
    for (int j = -1; j <= 2; j++) {
        float rowW = wyArr[j + 1];
        [unroll]
        for (int i = -1; i <= 2; i++) {
            float w = wxArr[i + 1] * rowW;
            acc += srcTex.SampleLevel(linClamp, uv0 + float2(i, j) * texel, 0.0).rgb * w;
            wSum += w;
        }
    }
    return float4(saturate(acc / max(wSum, 1e-5)), 1.0);
}

float4 main(float4 pos : SV_POSITION, float2 inputUv : TEXCOORD0) : SV_TARGET {
    float2 uv = srcUvRect.xy + inputUv * srcUvRect.zw;
    float2 texel = 1.0 / max(srcTexSize, float2(1.0, 1.0));
    float2 srcCropPx = srcUvRect.zw * srcTexSize;
    float2 scale = srcCropPx / max(dstRectSize, float2(1.0, 1.0));
    if (scale.x > 1.005 || scale.y > 1.005) {
        float2 foot = scale * texel;
        float2 minUv = srcUvRect.xy + 0.5 * texel;
        float2 maxUv = srcUvRect.xy + srcUvRect.zw - 0.5 * texel;
        float3 acc = float3(0.0, 0.0, 0.0);
        [unroll]
        for (int j = 0; j < 4; j++) {
            float oy = ((j + 0.5) * 0.25 - 0.5) * foot.y;
            [unroll]
            for (int i = 0; i < 4; i++) {
                float ox = ((i + 0.5) * 0.25 - 0.5) * foot.x;
                float2 suv = clamp(uv + float2(ox, oy), minUv, maxUv);
                acc += srcTex.SampleLevel(linClamp, suv, 0.0).rgb;
            }
        }
        return float4(saturate(acc * (1.0 / 16.0)), 1.0);
    }
    if (abs(scale.x - 1.0) <= 0.005 && abs(scale.y - 1.0) <= 0.005)
        return float4(saturate(srcTex.SampleLevel(linClamp, uv, 0.0).rgb), 1.0);
    return SampleMitchell(uv, texel);
}";

    [StructLayout(LayoutKind.Sequential)]
    private struct ScalerParams
    {
        public float U0;
        public float V0;
        public float USpan;
        public float VSpan;
        public float SrcTexW;
        public float SrcTexH;
        public float DstRectW;
        public float DstRectH;
    }

    private IntPtr _device;
    private IntPtr _context;
    private IntPtr _vs;
    private IntPtr _ps;
    private IntPtr _sampler;
    private IntPtr _cb;
    private bool _disposed;

    private D3d11CrispScaler(IntPtr device, IntPtr context, IntPtr vs, IntPtr ps, IntPtr sampler, IntPtr cb)
    {
        _device = device;
        _context = context;
        _vs = vs;
        _ps = ps;
        _sampler = sampler;
        _cb = cb;
    }

    public static D3d11CrispScaler? TryCreate(IntPtr d3dDevice, IntPtr d3dContext)
    {
        if (d3dDevice == IntPtr.Zero || d3dContext == IntPtr.Zero) return null;

        IntPtr dev = IntPtr.Zero, ctx = IntPtr.Zero, vsBlob = IntPtr.Zero, psBlob = IntPtr.Zero;
        IntPtr vs = IntPtr.Zero, ps = IntPtr.Zero, sampler = IntPtr.Zero, cb = IntPtr.Zero;
        try
        {
            if (!D3d11ShaderRuntime.TryCompileShader(D3d11ShaderRuntime.FullscreenVsHlsl, "main", "vs_5_0", out vsBlob))
                return null;
            if (!D3d11ShaderRuntime.TryCompileShader(CrispScalerPsHlsl, "main", "ps_5_0", out psBlob))
                return null;

            Marshal.AddRef(d3dDevice); dev = d3dDevice;
            Marshal.AddRef(d3dContext); ctx = d3dContext;

            vs = D3d11ShaderRuntime.CreateVertexShaderFromBlob(dev, vsBlob);
            ps = D3d11ShaderRuntime.CreatePixelShaderFromBlob(dev, psBlob);
            if (vs == IntPtr.Zero || ps == IntPtr.Zero) return null;

            var sDesc = new D3d11ShaderRuntime.D3D11_SAMPLER_DESC
            {
                Filter = D3d11ShaderRuntime.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
                AddressU = D3d11ShaderRuntime.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressV = D3d11ShaderRuntime.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressW = D3d11ShaderRuntime.D3D11_TEXTURE_ADDRESS_CLAMP,
                ComparisonFunc = D3d11ShaderRuntime.D3D11_COMPARISON_NEVER,
                MinLOD = 0,
                MaxLOD = 3.402823466e+38f
            };
            if (D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.CreateSamplerStateDel>(dev, 23)(dev, ref sDesc, out sampler) < 0 ||
                sampler == IntPtr.Zero)
                return null;

            var cbDesc = new D3d11ShaderRuntime.D3D11_BUFFER_DESC
            {
                ByteWidth = 32,
                Usage = D3d11ShaderRuntime.D3D11_USAGE_DEFAULT,
                BindFlags = D3d11ShaderRuntime.D3D11_BIND_CONSTANT_BUFFER
            };
            if (D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.CreateBufferDel>(dev, 3)(dev, ref cbDesc, IntPtr.Zero, out cb) < 0 ||
                cb == IntPtr.Zero)
                return null;

            var result = new D3d11CrispScaler(dev, ctx, vs, ps, sampler, cb);
            dev = ctx = vs = ps = sampler = cb = IntPtr.Zero;
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            D3d11ShaderRuntime.SafeRelease(ref vsBlob);
            D3d11ShaderRuntime.SafeRelease(ref psBlob);
            D3d11ShaderRuntime.SafeRelease(ref cb);
            D3d11ShaderRuntime.SafeRelease(ref sampler);
            D3d11ShaderRuntime.SafeRelease(ref ps);
            D3d11ShaderRuntime.SafeRelease(ref vs);
            D3d11ShaderRuntime.SafeRelease(ref ctx);
            D3d11ShaderRuntime.SafeRelease(ref dev);
        }
    }

    public bool DrawToRtv(IntPtr srcSrv, int srcTexW, int srcTexH, Rectangle srcCropRect, IntPtr dstRtv, Rectangle dstViewportRect)
    {
        if (_disposed || srcSrv == IntPtr.Zero || dstRtv == IntPtr.Zero ||
            srcTexW <= 0 || srcTexH <= 0 || dstViewportRect.Width <= 0 || dstViewportRect.Height <= 0)
            return false;

        try
        {
            float cx = Math.Max(0, Math.Min(srcTexW - 1, srcCropRect.Left));
            float cy = Math.Max(0, Math.Min(srcTexH - 1, srcCropRect.Top));
            float cw = Math.Max(1, Math.Min(srcTexW - cx, srcCropRect.Width));
            float ch = Math.Max(1, Math.Min(srcTexH - cy, srcCropRect.Height));

            var p = new ScalerParams
            {
                U0 = cx / srcTexW,
                V0 = cy / srcTexH,
                USpan = cw / srcTexW,
                VSpan = ch / srcTexH,
                SrcTexW = srcTexW,
                SrcTexH = srcTexH,
                DstRectW = dstViewportRect.Width,
                DstRectH = dstViewportRect.Height
            };
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.UpdateSubresourceDel>(_context, 48)(
                _context, _cb, 0, IntPtr.Zero, (IntPtr)(&p), 0, 0);

            var vp = new D3d11ShaderRuntime.D3D11_VIEWPORT
            {
                TopLeftX = dstViewportRect.Left,
                TopLeftY = dstViewportRect.Top,
                Width = dstViewportRect.Width,
                Height = dstViewportRect.Height,
                MinDepth = 0,
                MaxDepth = 1
            };
            IntPtr rtvLocal = dstRtv;
            IntPtr srvLocal = srcSrv;
            IntPtr sampLocal = _sampler;
            IntPtr cbLocal = _cb;

            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.OMSetRenderTargetsDel>(_context, 33)(_context, 1, &rtvLocal, IntPtr.Zero);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.RSSetViewportsDel>(_context, 44)(_context, 1, ref vp);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.IASetInputLayoutDel>(_context, 17)(_context, IntPtr.Zero);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.IASetPrimitiveTopologyDel>(_context, 24)(_context, D3d11ShaderRuntime.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.VSSetShaderDel>(_context, 11)(_context, _vs, IntPtr.Zero, 0);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.PSSetShaderDel>(_context, 9)(_context, _ps, IntPtr.Zero, 0);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.PSSetShaderResourcesDel>(_context, 8)(_context, 0, 1, &srvLocal);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.PSSetSamplersDel>(_context, 10)(_context, 0, 1, &sampLocal);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.PSSetConstantBuffersDel>(_context, 16)(_context, 0, 1, &cbLocal);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.OMSetBlendStateDel>(_context, 35)(_context, IntPtr.Zero, IntPtr.Zero, 0xFFFFFFFF);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.RSSetStateDel>(_context, 43)(_context, IntPtr.Zero);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.DrawDel>(_context, 13)(_context, 3, 0);

            IntPtr nullPtr = IntPtr.Zero;
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.PSSetShaderResourcesDel>(_context, 8)(_context, 0, 1, &nullPtr);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.OMSetRenderTargetsDel>(_context, 33)(_context, 0, null, IntPtr.Zero);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        D3d11ShaderRuntime.SafeRelease(ref _cb);
        D3d11ShaderRuntime.SafeRelease(ref _sampler);
        D3d11ShaderRuntime.SafeRelease(ref _ps);
        D3d11ShaderRuntime.SafeRelease(ref _vs);
        D3d11ShaderRuntime.SafeRelease(ref _context);
        D3d11ShaderRuntime.SafeRelease(ref _device);
    }
}

/// <summary>
/// Alpha-blended, clip-safe D3D11 cursor overlay rendered directly onto the SwapChain backbuffer
/// so the remote Host's live cursor shows smoothly when Host moves the mouse, local mouse leaves,
/// or ViewOnly mode is active — without mutating cached cursor-free video frames.
/// </summary>
internal sealed unsafe class D3d11CursorOverlay : IDisposable
{
    private const string CursorPsHlsl = @"
Texture2D<float4> curTex : register(t0);
SamplerState linClamp : register(s0);
cbuffer Params : register(b0) {
    float4 clipRect;
    float4 rainbowParams;
};

float3 HsvToRgb(float h, float s, float v) {
    float3 k = frac(h + float3(0.0, 2.0 / 3.0, 1.0 / 3.0)) * 6.0;
    float3 p = abs(k - 3.0);
    return v * lerp(float3(1.0, 1.0, 1.0), saturate(p - 1.0), s);
}

float4 main(float4 pos : SV_POSITION, float2 uv : TEXCOORD0) : SV_TARGET {
    if (pos.x < clipRect.x || pos.x >= clipRect.z || pos.y < clipRect.y || pos.y >= clipRect.w)
        discard;
    if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0)
        discard;
    float4 c = curTex.SampleLevel(linClamp, uv, 0.0);
    if (rainbowParams.x > 0.5 && c.a > 0.01) {
        float lum = dot(c.rgb, float3(0.299, 0.587, 0.114));
        float2 maxUv = max(rainbowParams.yz, float2(0.15, 0.15));
        float2 nUv = saturate(uv / maxUv);
        float hue = frac(nUv.x * 0.45 + nUv.y * 0.85);
        float3 rainbow = HsvToRgb(hue, 0.92, 1.0);
        float fillMask = smoothstep(0.18, 0.52, lum);
        c.rgb = lerp(c.rgb, rainbow * saturate(lum * 1.05 + 0.05), fillMask);
    }
    return c;
}";

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorOverlayParams
    {
        public float ClipLeft;
        public float ClipTop;
        public float ClipRight;
        public float ClipBottom;
        public float RainbowEnabled;
        public float ContentMaxU;
        public float ContentMaxV;
        public float Pad;
    }

    private static readonly string[] DefaultArrowRows =
    {
        "B...............",
        "BB..............",
        "BWB.............",
        "BWWB............",
        "BWWWB...........",
        "BWWWWB..........",
        "BWWWWWB.........",
        "BWWWWWWB........",
        "BWWWWWWWB.......",
        "BWWWWWWWWB......",
        "BWWWWWWWWWB.....",
        "BWWWWWWWWWWB....",
        "BWWWWWWBBBBBB...",
        "BWWBWWB.........",
        "BWB.BWWB........",
        "BB..BWWB........",
        "B....BWWB.......",
        ".....BWWB.......",
        "......BWWB......",
        "......BWWB......",
        ".......BB.......",
        "................"
    };

    private IntPtr _device;
    private IntPtr _context;
    private IntPtr _vs;
    private IntPtr _ps;
    private IntPtr _sampler;
    private IntPtr _cb;
    private IntPtr _blendState;
    private IntPtr _tex;
    private IntPtr _srv;
    private int _texW;
    private int _texH;
    private float _contentMaxU = 1.0f;
    private float _contentMaxV = 1.0f;
    private ulong _uploadedHash;
    private bool _hasUploaded;
    private bool _disposed;

    private D3d11CursorOverlay(IntPtr device, IntPtr context, IntPtr vs, IntPtr ps, IntPtr sampler, IntPtr cb, IntPtr blendState)
    {
        _device = device;
        _context = context;
        _vs = vs;
        _ps = ps;
        _sampler = sampler;
        _cb = cb;
        _blendState = blendState;
    }

    public static D3d11CursorOverlay? TryCreate(IntPtr d3dDevice, IntPtr d3dContext)
    {
        if (d3dDevice == IntPtr.Zero || d3dContext == IntPtr.Zero) return null;

        IntPtr dev = IntPtr.Zero, ctx = IntPtr.Zero, vsBlob = IntPtr.Zero, psBlob = IntPtr.Zero;
        IntPtr vs = IntPtr.Zero, ps = IntPtr.Zero, sampler = IntPtr.Zero, cb = IntPtr.Zero, blend = IntPtr.Zero;
        try
        {
            if (!D3d11ShaderRuntime.TryCompileShader(D3d11ShaderRuntime.FullscreenVsHlsl, "main", "vs_5_0", out vsBlob))
                return null;
            if (!D3d11ShaderRuntime.TryCompileShader(CursorPsHlsl, "main", "ps_5_0", out psBlob))
                return null;

            Marshal.AddRef(d3dDevice); dev = d3dDevice;
            Marshal.AddRef(d3dContext); ctx = d3dContext;

            vs = D3d11ShaderRuntime.CreateVertexShaderFromBlob(dev, vsBlob);
            ps = D3d11ShaderRuntime.CreatePixelShaderFromBlob(dev, psBlob);
            if (vs == IntPtr.Zero || ps == IntPtr.Zero) return null;

            var sDesc = new D3d11ShaderRuntime.D3D11_SAMPLER_DESC
            {
                Filter = D3d11ShaderRuntime.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
                AddressU = D3d11ShaderRuntime.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressV = D3d11ShaderRuntime.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressW = D3d11ShaderRuntime.D3D11_TEXTURE_ADDRESS_CLAMP,
                ComparisonFunc = D3d11ShaderRuntime.D3D11_COMPARISON_NEVER,
                MinLOD = 0,
                MaxLOD = 3.402823466e+38f
            };
            if (D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.CreateSamplerStateDel>(dev, 23)(dev, ref sDesc, out sampler) < 0 ||
                sampler == IntPtr.Zero)
                return null;

            var cbDesc = new D3d11ShaderRuntime.D3D11_BUFFER_DESC
            {
                ByteWidth = 32,
                Usage = D3d11ShaderRuntime.D3D11_USAGE_DEFAULT,
                BindFlags = D3d11ShaderRuntime.D3D11_BIND_CONSTANT_BUFFER
            };
            if (D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.CreateBufferDel>(dev, 3)(dev, ref cbDesc, IntPtr.Zero, out cb) < 0 ||
                cb == IntPtr.Zero)
                return null;

            var blendDesc = new D3d11ShaderRuntime.D3D11_BLEND_DESC
            {
                AlphaToCoverageEnable = 0,
                IndependentBlendEnable = 0,
                RenderTarget0 = new D3d11ShaderRuntime.D3D11_RENDER_TARGET_BLEND_DESC
                {
                    BlendEnable = 1,
                    SrcBlend = D3d11ShaderRuntime.D3D11_BLEND_SRC_ALPHA,
                    DestBlend = D3d11ShaderRuntime.D3D11_BLEND_INV_SRC_ALPHA,
                    BlendOp = D3d11ShaderRuntime.D3D11_BLEND_OP_ADD,
                    SrcBlendAlpha = D3d11ShaderRuntime.D3D11_BLEND_ONE,
                    DestBlendAlpha = D3d11ShaderRuntime.D3D11_BLEND_INV_SRC_ALPHA,
                    BlendOpAlpha = D3d11ShaderRuntime.D3D11_BLEND_OP_ADD,
                    RenderTargetWriteMask = D3d11ShaderRuntime.D3D11_COLOR_WRITE_ENABLE_ALL
                }
            };
            if (D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.CreateBlendStateDel>(dev, 20)(dev, ref blendDesc, out blend) < 0 ||
                blend == IntPtr.Zero)
                return null;

            var result = new D3d11CursorOverlay(dev, ctx, vs, ps, sampler, cb, blend);
            dev = ctx = vs = ps = sampler = cb = blend = IntPtr.Zero;
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            D3d11ShaderRuntime.SafeRelease(ref vsBlob);
            D3d11ShaderRuntime.SafeRelease(ref psBlob);
            D3d11ShaderRuntime.SafeRelease(ref blend);
            D3d11ShaderRuntime.SafeRelease(ref cb);
            D3d11ShaderRuntime.SafeRelease(ref sampler);
            D3d11ShaderRuntime.SafeRelease(ref ps);
            D3d11ShaderRuntime.SafeRelease(ref vs);
            D3d11ShaderRuntime.SafeRelease(ref ctx);
            D3d11ShaderRuntime.SafeRelease(ref dev);
        }
    }

    public static (byte[] Bgra, int Width, int Height, int HotX, int HotY) BuildDefaultArrowCursorBgra()
    {
        const int w = 16;
        const int h = 22;
        var bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            string row = DefaultArrowRows[y];
            for (int x = 0; x < w; x++)
            {
                char c = row[x];
                int off = (y * w + x) * 4;
                if (c == 'B')
                {
                    bgra[off] = 0; bgra[off + 1] = 0; bgra[off + 2] = 0; bgra[off + 3] = 255;
                }
                else if (c == 'W')
                {
                    bgra[off] = 255; bgra[off + 1] = 255; bgra[off + 2] = 255; bgra[off + 3] = 255;
                }
            }
        }
        return (bgra, w, h, 0, 0);
    }

    public bool UploadShape(ulong shapeHash, byte[] bgra, int width, int height)
    {
        if (_disposed || bgra is null || width <= 0 || height <= 0 || width > 256 || height > 256)
            return false;
        if (bgra.Length < width * height * 4)
            return false;

        if (_hasUploaded && _srv != IntPtr.Zero && _uploadedHash == shapeHash && _texW == width && _texH == height)
            return true;

        try
        {
            if (_tex == IntPtr.Zero || _srv == IntPtr.Zero || _texW != width || _texH != height)
            {
                D3d11ShaderRuntime.SafeRelease(ref _srv);
                D3d11ShaderRuntime.SafeRelease(ref _tex);
                _texW = _texH = 0;

                var tDesc = new D3d11ShaderRuntime.D3D11_TEXTURE2D_DESC
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = D3d11ShaderRuntime.DXGI_FORMAT_B8G8R8A8_UNORM,
                    SampleDesc = new D3d11ShaderRuntime.DXGI_SAMPLE_DESC { Count = 1 },
                    Usage = D3d11ShaderRuntime.D3D11_USAGE_DEFAULT,
                    BindFlags = D3d11ShaderRuntime.D3D11_BIND_SHADER_RESOURCE
                };
                if (D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.CreateTexture2DDel>(_device, 5)(_device, ref tDesc, IntPtr.Zero, out _tex) < 0 ||
                    _tex == IntPtr.Zero)
                    return false;

                var srvDesc = new D3d11ShaderRuntime.D3D11_SHADER_RESOURCE_VIEW_DESC
                {
                    Format = D3d11ShaderRuntime.DXGI_FORMAT_B8G8R8A8_UNORM,
                    ViewDimension = D3d11ShaderRuntime.D3D11_SRV_DIMENSION_TEXTURE2D,
                    MostDetailedMip = 0,
                    MipLevels = 1
                };
                if (D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.CreateSrvDel>(_device, 7)(_device, _tex, ref srvDesc, out _srv) < 0 ||
                    _srv == IntPtr.Zero)
                {
                    D3d11ShaderRuntime.SafeRelease(ref _tex);
                    return false;
                }

                _texW = width;
                _texH = height;
            }

            int maxX = 0;
            int maxY = 0;
            for (int y = 0; y < height; y++)
            {
                int rowOff = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    if (bgra[rowOff + (x << 2) + 3] >= 128)
                    {
                        if (x > maxX) maxX = x;
                        if (y > maxY) maxY = y;
                    }
                }
            }
            _contentMaxU = Math.Max(0.15f, (maxX + 1f) / width);
            _contentMaxV = Math.Max(0.15f, (maxY + 1f) / height);

            fixed (byte* pData = bgra)
            {
                D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.UpdateSubresourceDel>(_context, 48)(
                    _context, _tex, 0, IntPtr.Zero, (IntPtr)pData, (uint)(width * 4), 0);
            }

            _uploadedHash = shapeHash;
            _hasUploaded = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool DrawToRtv(
        IntPtr dstRtv,
        Rectangle videoDestRect,
        int srcVideoW,
        int srcVideoH,
        int cursorX,
        int cursorY,
        int hotX,
        int hotY,
        bool rainbowTint = true)
    {
        if (_disposed || dstRtv == IntPtr.Zero ||
            videoDestRect.Width <= 0 || videoDestRect.Height <= 0 ||
            srcVideoW <= 0 || srcVideoH <= 0)
            return false;

        if (_srv == IntPtr.Zero)
        {
            var arrow = BuildDefaultArrowCursorBgra();
            if (!UploadShape(0xDEFA017A00000001UL, arrow.Bgra, arrow.Width, arrow.Height))
                return false;
            hotX = arrow.HotX;
            hotY = arrow.HotY;
        }

        float scaleX = videoDestRect.Width / (float)srcVideoW;
        float scaleY = videoDestRect.Height / (float)srcVideoH;
        float dstX = videoDestRect.Left + (cursorX - hotX) * scaleX;
        float dstY = videoDestRect.Top + (cursorY - hotY) * scaleY;
        float dstW = Math.Max(1f, _texW * scaleX);
        float dstH = Math.Max(1f, _texH * scaleY);

        if (dstX + dstW <= videoDestRect.Left || dstX >= videoDestRect.Right ||
            dstY + dstH <= videoDestRect.Top || dstY >= videoDestRect.Bottom)
            return false;

        try
        {
            var overlayParams = new CursorOverlayParams
            {
                ClipLeft = videoDestRect.Left,
                ClipTop = videoDestRect.Top,
                ClipRight = videoDestRect.Right,
                ClipBottom = videoDestRect.Bottom,
                RainbowEnabled = rainbowTint ? 1.0f : 0.0f,
                ContentMaxU = _contentMaxU,
                ContentMaxV = _contentMaxV
            };
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.UpdateSubresourceDel>(_context, 48)(
                _context, _cb, 0, IntPtr.Zero, (IntPtr)(&overlayParams), 0, 0);

            var vp = new D3d11ShaderRuntime.D3D11_VIEWPORT
            {
                TopLeftX = dstX,
                TopLeftY = dstY,
                Width = dstW,
                Height = dstH,
                MinDepth = 0,
                MaxDepth = 1
            };
            IntPtr rtvLocal = dstRtv;
            IntPtr srvLocal = _srv;
            IntPtr sampLocal = _sampler;
            IntPtr cbLocal = _cb;

            var setRtvs = D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.OMSetRenderTargetsDel>(_context, 33);
            var setSrvs = D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.PSSetShaderResourcesDel>(_context, 8);
            var setBlend = D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.OMSetBlendStateDel>(_context, 35);

            setRtvs(_context, 1, &rtvLocal, IntPtr.Zero);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.RSSetViewportsDel>(_context, 44)(_context, 1, ref vp);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.IASetInputLayoutDel>(_context, 17)(_context, IntPtr.Zero);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.IASetPrimitiveTopologyDel>(_context, 24)(_context, D3d11ShaderRuntime.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.VSSetShaderDel>(_context, 11)(_context, _vs, IntPtr.Zero, 0);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.PSSetShaderDel>(_context, 9)(_context, _ps, IntPtr.Zero, 0);
            setSrvs(_context, 0, 1, &srvLocal);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.PSSetSamplersDel>(_context, 10)(_context, 0, 1, &sampLocal);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.PSSetConstantBuffersDel>(_context, 16)(_context, 0, 1, &cbLocal);
            setBlend(_context, _blendState, IntPtr.Zero, 0xFFFFFFFF);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.RSSetStateDel>(_context, 43)(_context, IntPtr.Zero);
            D3d11ShaderRuntime.GetVtbl<D3d11ShaderRuntime.DrawDel>(_context, 13)(_context, 3, 0);

            IntPtr nullPtr = IntPtr.Zero;
            setBlend(_context, IntPtr.Zero, IntPtr.Zero, 0xFFFFFFFF);
            setSrvs(_context, 0, 1, &nullPtr);
            setRtvs(_context, 0, null, IntPtr.Zero);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        D3d11ShaderRuntime.SafeRelease(ref _srv);
        D3d11ShaderRuntime.SafeRelease(ref _tex);
        D3d11ShaderRuntime.SafeRelease(ref _blendState);
        D3d11ShaderRuntime.SafeRelease(ref _cb);
        D3d11ShaderRuntime.SafeRelease(ref _sampler);
        D3d11ShaderRuntime.SafeRelease(ref _ps);
        D3d11ShaderRuntime.SafeRelease(ref _vs);
        D3d11ShaderRuntime.SafeRelease(ref _context);
        D3d11ShaderRuntime.SafeRelease(ref _device);
    }
}
