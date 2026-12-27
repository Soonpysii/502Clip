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
    public const uint D3D11_FILTER_MIN_MAG_MIP_LINEAR = 0x15;
    public const uint D3D11_TEXTURE_ADDRESS_CLAMP = 3;
    public const uint D3D11_COMPARISON_NEVER = 1;

    public const uint DXGI_FORMAT_R16G16B16A16_FLOAT = 10;
    public const uint DXGI_FORMAT_R10G10B10A2_UNORM = 24;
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
    public delegate int CreateVertexShaderDel(IntPtr self, IntPtr pShaderBytecode, UIntPtr bytecodeLength, IntPtr pClassLinkage, out IntPtr ppVertexShader);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int CreatePixelShaderDel(IntPtr self, IntPtr pShaderBytecode, UIntPtr bytecodeLength, IntPtr pClassLinkage, out IntPtr ppPixelShader);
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
/// GPU desktop-text scaler:
/// - Downscale (e.g. 3440x1440 -> 1600x670): stratified 4x4 bilinear area integration (never drops 1px strokes!).
/// - Upscale / near 1:1: 16-tap Catmull-Rom bicubic interpolation for crisp text edges without ringing.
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

float4 CubicWeight(float x) {
    float x2 = x * x;
    float x3 = x2 * x;
    float w0 = (-x3 + 2.0 * x2 - x) * 0.5;
    float w1 = (3.0 * x3 - 5.0 * x2 + 2.0) * 0.5;
    float w2 = (-3.0 * x3 + 4.0 * x2 + x) * 0.5;
    float w3 = (x3 - x2) * 0.5;
    return float4(w0, w1, w2, w3);
}

float4 SampleCatmullRom(float2 uv, float2 texel) {
    float2 coord = uv * srcTexSize - 0.5;
    float2 baseIdx = floor(coord);
    float2 f = coord - baseIdx;
    float4 wx = CubicWeight(f.x);
    float4 wy = CubicWeight(f.y);
    float2 uv0 = (baseIdx + 0.5) * texel;
    float wxArr[4] = { wx.x, wx.y, wx.z, wx.w };
    float wyArr[4] = { wy.x, wy.y, wy.z, wy.w };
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
    if (scale.x > 1.05 || scale.y > 1.05) {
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
    return SampleCatmullRom(uv, texel);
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
