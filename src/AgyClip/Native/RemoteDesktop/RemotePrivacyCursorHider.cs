using System.Runtime.InteropServices;
using AgyClip.Infrastructure;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// Crash-safe interface for temporarily hiding the local physical OS mouse cursor
/// (e.g., during Host Privacy Blackout or Software KVM remote control).
/// </summary>
public interface IRemotePrivacyCursorHider : IDisposable
{
    bool IsHidden { get; }
    bool Hide();
    void EnsureHidden();
    void Restore();
}

/// <summary>
/// Hides the local physical OS cursor primarily via Magnification.dll (MagShowSystemCursor),
/// which is OS process-scoped and auto-restores even if the process terminates abruptly.
/// Falls back to SetSystemCursor(1x1 transparent) + SPI_SETCURSORS restoration only if Magnification fails.
/// </summary>
public sealed class RemotePrivacyCursorHider : IRemotePrivacyCursorHider
{
    private const uint SPI_SETCURSORS = 0x0057;

    private static readonly uint[] StandardCursorIds =
    {
        32512, // OCR_NORMAL
        32513, // OCR_IBEAM
        32514, // OCR_WAIT
        32515, // OCR_CROSS
        32516, // OCR_UP
        32642, // OCR_SIZENWSE
        32643, // OCR_SIZENESW
        32644, // OCR_SIZEWE
        32645, // OCR_SIZENS
        32646, // OCR_SIZEALL
        32648, // OCR_NO
        32649, // OCR_HAND
        32650  // OCR_APPSTARTING
    };

    [DllImport("Magnification.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MagInitialize();

    [DllImport("Magnification.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MagUninitialize();

    [DllImport("Magnification.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MagShowSystemCursor([MarshalAs(UnmanagedType.Bool)] bool fShowCursor);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateCursor(IntPtr hInst, int xHotSpot, int yHotSpot, int nWidth, int nHeight, byte[] pvANDPlane, byte[] pvXORPlane);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CopyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetSystemCursor(IntPtr hcur, uint id);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyCursor(IntPtr hCursor);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);

    private readonly object _lock = new();
    private bool _magInitialized;
    private bool _usedSystemCursorFallback;
    private bool _processExitHooked;
    private bool _isHidden;
    private bool _disposed;

    public bool IsHidden
    {
        get
        {
            lock (_lock) return _isHidden;
        }
    }

    public bool Hide()
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (_isHidden)
            {
                EnsureHiddenLocked();
                return true;
            }

            try
            {
                if (!_magInitialized && !MagInitialize())
                {
                    AppLogger.LogError("RemotePrivacyCursorHider.MagInitialize",
                        new InvalidOperationException($"MagInitialize returned false (LastErr={Marshal.GetLastWin32Error()})."));
                }
                else
                {
                    _magInitialized = true;
                    if (MagShowSystemCursor(false))
                    {
                        _isHidden = true;
                        return true;
                    }

                    AppLogger.LogError("RemotePrivacyCursorHider.MagShowSystemCursor",
                        new InvalidOperationException($"MagShowSystemCursor(false) returned false (LastErr={Marshal.GetLastWin32Error()})."));
                    try { MagUninitialize(); } catch { }
                    _magInitialized = false;
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogError("RemotePrivacyCursorHider.MagApi", ex);
                if (_magInitialized)
                {
                    try { MagUninitialize(); } catch { }
                    _magInitialized = false;
                }
            }

            return TryHideWithSystemCursorFallbackLocked();
        }
    }

    public void EnsureHidden()
    {
        lock (_lock)
        {
            if (_disposed || !_isHidden) return;
            EnsureHiddenLocked();
        }
    }

    private void EnsureHiddenLocked()
    {
        if (!_magInitialized) return;
        try { MagShowSystemCursor(false); } catch { }
    }

    private bool TryHideWithSystemCursorFallbackLocked()
    {
        IntPtr blankCursor = IntPtr.Zero;
        try
        {
            // 1x1 transparent monochrome cursor: AND=1, XOR=0
            blankCursor = CreateCursor(IntPtr.Zero, 0, 0, 1, 1, new byte[] { 0xFF }, new byte[] { 0x00 });
            if (blankCursor == IntPtr.Zero) return false;

            bool anyReplaced = false;
            foreach (uint id in StandardCursorIds)
            {
                IntPtr copy = CopyIcon(blankCursor);
                if (copy == IntPtr.Zero) continue;
                if (SetSystemCursor(copy, id))
                    anyReplaced = true;
                else
                    DestroyCursor(copy);
            }

            if (!anyReplaced) return false;

            _usedSystemCursorFallback = true;
            _isHidden = true;
            if (!_processExitHooked)
            {
                AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
                _processExitHooked = true;
            }
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.LogError("RemotePrivacyCursorHider.Fallback", ex);
            try { SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0); } catch { }
            return false;
        }
        finally
        {
            if (blankCursor != IntPtr.Zero)
            {
                try { DestroyCursor(blankCursor); } catch { }
            }
        }
    }

    public void Restore()
    {
        lock (_lock)
        {
            RestoreLocked();
        }
    }

    private void RestoreLocked()
    {
        if (_magInitialized)
        {
            try { MagShowSystemCursor(true); } catch { }
            try { MagUninitialize(); } catch { }
            _magInitialized = false;
        }

        if (_usedSystemCursorFallback)
        {
            try { SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0); } catch { }
            _usedSystemCursorFallback = false;
            if (_processExitHooked)
            {
                AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
                _processExitHooked = false;
            }
        }

        _isHidden = false;
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        try { SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0); } catch { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            RestoreLocked();
        }
    }
}
