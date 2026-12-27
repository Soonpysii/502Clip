using System.Drawing;
using System.Runtime.InteropServices;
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
/// Tier-1 Windows DXGI Desktop Duplication capturer (IDXGIOutputDuplication over D3D11).
/// Event-driven zero-idle capture with native hardware dirty rectangles and separate pointer shape/position.
/// Automatically reports AccessLost on resolution change/UAC/sleep so the session can recreate or fall back to GDI.
/// </summary>
public sealed unsafe class DxgiDesktopDuplicator : IRemoteScreenCapturer
{
    private const int D3D_DRIVER_TYPE_UNKNOWN = 0;
    private const uint D3D11_SDK_VERSION = 7;
    private const uint D3D11_USAGE_STAGING = 3;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_MAP_READ = 1;

    private const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
    private const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
    private const int DXGI_ERROR_INVALID_CALL = unchecked((int)0x887A0001);
    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);

    private const uint DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME = 0x1;
    private const uint DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR = 0x2;
    private const uint DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR = 0x4;

    private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IID_IDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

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
    private delegate int DuplicateOutputDelegate(IntPtr self, IntPtr pDevice, out IntPtr ppDuplication);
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

    private IntPtr _device;
    private IntPtr _context;
    private IntPtr _duplication;
    private IntPtr _stagingTex;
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

    private DxgiDesktopDuplicator(IntPtr device, IntPtr context, IntPtr duplication, int width, int height)
    {
        _device = device;
        _context = context;
        _duplication = duplication;
        Width = width;
        Height = height;
    }

    public static DxgiDesktopDuplicator? TryCreate(RemoteDisplayInfo targetDisplay)
    {
        IntPtr factory = IntPtr.Zero;
        IntPtr matchedAdapter = IntPtr.Zero;
        IntPtr matchedOutput = IntPtr.Zero;
        IntPtr output1 = IntPtr.Zero;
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
                0,
                IntPtr.Zero,
                0,
                D3D11_SDK_VERSION,
                out device,
                out _,
                out context);
            if (hrDev < 0 || device == IntPtr.Zero || context == IntPtr.Zero)
                return null;

            Guid out1Guid = IID_IDXGIOutput1;
            if (Marshal.QueryInterface(matchedOutput, ref out1Guid, out output1) < 0 || output1 == IntPtr.Zero)
                return null;

            var dupFn = GetVtbl<DuplicateOutputDelegate>(output1, 22);
            if (dupFn(output1, device, out duplication) < 0 || duplication == IntPtr.Zero)
                return null;

            var getOutDesc = GetVtbl<OutputGetDescDelegate>(matchedOutput, 7);
            getOutDesc(matchedOutput, out var finalDesc);
            int w = Math.Max(1, finalDesc.DesktopCoordinates.Right - finalDesc.DesktopCoordinates.Left);
            int h = Math.Max(1, finalDesc.DesktopCoordinates.Bottom - finalDesc.DesktopCoordinates.Top);

            var result = new DxgiDesktopDuplicator(device, context, duplication, w, h);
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
        out RemoteCapturedCursor? cursorUpdate)
    {
        dirtyRectsOut.Clear();
        cursorUpdate = null;

        if (_disposed || _duplication == IntPtr.Zero)
            return CaptureFrameStatus.FatalError;
        if (destinationBgra.Length < Stride * Height)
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
            // 1. Extract pointer updates (independent of frame pixel updates!)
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

            // 2. If only cursor moved (no desktop pixels changed) and we already captured an initial frame, skip GPU copy!
            if (frameInfo.AccumulatedFrames == 0 && _hasCapturedFirstFrame)
                return CaptureFrameStatus.NoChange;

            if (resource == IntPtr.Zero)
                return CaptureFrameStatus.NoChange;

            Guid texGuid = IID_ID3D11Texture2D;
            if (Marshal.QueryInterface(resource, ref texGuid, out desktopTex) < 0 || desktopTex == IntPtr.Zero)
                return CaptureFrameStatus.FatalError;

            EnsureStagingTexture(desktopTex);
            if (_stagingTex == IntPtr.Zero)
                return CaptureFrameStatus.FatalError;

            // Collect dirty + move rectangles before copying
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

            // Copy desktop texture -> CPU-readable staging texture
            var copyRes = GetVtbl<CopyResourceDelegate>(_context, 47);
            copyRes(_context, _stagingTex, desktopTex);

            var mapFn = GetVtbl<ContextMapDelegate>(_context, 14);
            var unmapFn = GetVtbl<ContextUnmapDelegate>(_context, 15);
            if (mapFn(_context, _stagingTex, 0, D3D11_MAP_READ, 0, out var mapped) < 0 || mapped.pData == IntPtr.Zero)
                return CaptureFrameStatus.AccessLost;

            try
            {
                int rowBytes = Width * 4;
                fixed (byte* pDstBase = destinationBgra)
                {
                    byte* pSrcBase = (byte*)mapped.pData;
                    if ((int)mapped.RowPitch == rowBytes)
                    {
                        Buffer.MemoryCopy(pSrcBase, pDstBase, (long)Height * rowBytes, (long)Height * rowBytes);
                    }
                    else
                    {
                        for (int y = 0; y < Height; y++)
                            Buffer.MemoryCopy(pSrcBase + y * (int)mapped.RowPitch, pDstBase + y * rowBytes, rowBytes, rowBytes);
                    }
                }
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

    private void EnsureStagingTexture(IntPtr desktopTex)
    {
        if (_stagingTex != IntPtr.Zero) return;

        var getDesc = GetVtbl<Texture2DGetDescDelegate>(desktopTex, 10);
        getDesc(desktopTex, out var desc);

        desc.Usage = D3D11_USAGE_STAGING;
        desc.BindFlags = 0;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        desc.MiscFlags = 0;

        var createTex = GetVtbl<CreateTexture2DDelegate>(_device, 5);
        createTex(_device, ref desc, IntPtr.Zero, out _stagingTex);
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
                            // XOR highlight pixel (e.g., I-beam over white background) -> visible dark outline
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
        SafeRelease(ref _stagingTex);
        SafeRelease(ref _duplication);
        SafeRelease(ref _context);
        SafeRelease(ref _device);
    }
}
