using System.Drawing;
using AgyClip.Models;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// Tier-2 bulletproof GDI BitBlt capturer with 64x64 unsafe tile-hash diffing.
/// Used automatically when DXGI Desktop Duplication is unavailable (e.g., RDP/VM/hybrid-GPU mismatch).
/// </summary>
public sealed class GdiDirtyTileCapturer : IRemoteScreenCapturer
{
    private readonly Win32ScreenCapture.RegionCapturer _capturer;
    private readonly int _cols;
    private readonly int _rows;
    private readonly ulong[] _prevTileHashes;
    private bool _hasFirstFrame;
    private bool _disposed;

    public int Width => _capturer.Width;
    public int Height => _capturer.Height;
    public int Stride => _capturer.Stride;
    public bool IsHardwareAccelerated => false;
    public bool SupportsSeparateCursor => false;

    public GdiDirtyTileCapturer(RemoteDisplayInfo display)
    {
        var rect = new Rectangle(display.Left, display.Top, Math.Max(16, display.Width), Math.Max(16, display.Height));
        _capturer = new Win32ScreenCapture.RegionCapturer(rect, bottomUp: false);
        _cols = (Width + DirtyTileCodec.TileSize - 1) / DirtyTileCodec.TileSize;
        _rows = (Height + DirtyTileCodec.TileSize - 1) / DirtyTileCodec.TileSize;
        _prevTileHashes = new ulong[_cols * _rows];
    }

    public CaptureFrameStatus TryCaptureFrame(
        int timeoutMs,
        byte[] destinationBgra,
        List<Rectangle> dirtyRectsOut,
        out RemoteCapturedCursor? cursorUpdate)
    {
        dirtyRectsOut.Clear();
        cursorUpdate = null;

        if (_disposed)
            return CaptureFrameStatus.FatalError;

        if (!_capturer.CaptureFrame(destinationBgra, drawCursor: true))
            return CaptureFrameStatus.FatalError;

        bool changed = false;
        for (int ry = 0; ry < _rows; ry++)
        {
            int py = ry * DirtyTileCodec.TileSize;
            int ph = Math.Min(DirtyTileCodec.TileSize, Height - py);
            int rowBase = ry * _cols;

            for (int cx = 0; cx < _cols; cx++)
            {
                int px = cx * DirtyTileCodec.TileSize;
                int pw = Math.Min(DirtyTileCodec.TileSize, Width - px);
                ulong hash = PixelColorConverter.HashTileBgra(destinationBgra, Stride, px, py, pw, ph);
                int idx = rowBase + cx;

                if (!_hasFirstFrame || _prevTileHashes[idx] != hash)
                {
                    _prevTileHashes[idx] = hash;
                    dirtyRectsOut.Add(new Rectangle(px, py, pw, ph));
                    changed = true;
                }
            }
        }

        _hasFirstFrame = true;
        return changed ? CaptureFrameStatus.Updated : CaptureFrameStatus.NoChange;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _capturer.Dispose();
    }
}
