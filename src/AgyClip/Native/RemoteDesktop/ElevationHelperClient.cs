using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using AgyClip.Models;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// Thread-safe client connecting to the per-session SYSTEM elevation helper Named Pipe.
/// Uses short retry backoff when the service is not installed so normal UI and mouse paths stay zero-latency.
/// </summary>
public sealed class ElevationHelperClient : IDisposable
{
    private const int ConnectTimeoutMs = 120;
    private const long RetryBackoffMs = 1500;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    /// <summary>Dedicated ultra-low-latency pipe for input &amp; cursor calls (never blocked by frame capture).</summary>
    public static ElevationHelperClient Shared { get; } = new();

    /// <summary>Dedicated pipe for Winlogon/Secure Desktop frame capture so 20 MB frames never starve KVM/input.</summary>
    public static ElevationHelperClient CaptureShared { get; } = new();

    public static void ReconnectAll()
    {
        Shared.ReconnectNow();
        CaptureShared.ReconnectNow();
    }

    private readonly object _ioLock = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly string _pipeName;
    private NamedPipeClientStream? _pipe;
    private long _nextConnectAttemptMs;
    private bool _disposed;

    public ElevationHelperClient(string? pipeNameOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(pipeNameOverride))
        {
            _pipeName = pipeNameOverride!;
        }
        else
        {
            uint sid = 0;
            try { ProcessIdToSessionId(unchecked((uint)Process.GetCurrentProcess().Id), out sid); } catch { }
            _pipeName = ElevationHelperProtocol.GetPipeNameForSession(sid);
        }
    }

    public bool IsAvailable
    {
        get
        {
            if (_disposed) return false;
            lock (_ioLock)
            {
                return EnsureConnectedLocked();
            }
        }
    }

    public void ReconnectNow()
    {
        lock (_ioLock)
        {
            _nextConnectAttemptMs = 0;
            DisconnectLocked();
        }
    }

    public bool TryInjectMouse(int dx, int dy, uint mouseData, uint flags)
    {
        byte[]? resp = SendCommand(ElevationHelperProtocol.EncodeInjectMouseRequest(dx, dy, mouseData, flags));
        return resp is { Length: >= 1 } && resp[0] != 0;
    }

    public bool TryInjectMouseRelative(int dx, int dy, out bool cursorOk, out int curX, out int curY, out bool isSecureDesktop)
    {
        cursorOk = false;
        curX = 0;
        curY = 0;
        isSecureDesktop = false;

        byte[]? resp = SendCommand(ElevationHelperProtocol.EncodeInjectMouseRelativeRequest(dx, dy));
        if (resp is null || resp.Length < 11)
            return false;

        using var r = ElevationHelperProtocol.CreateReader(resp, resp.Length);
        bool ok = r.ReadBoolean();
        cursorOk = r.ReadBoolean();
        curX = r.ReadInt32();
        curY = r.ReadInt32();
        isSecureDesktop = r.ReadBoolean();
        return ok;
    }

    public bool TryInjectKey(ushort vk, ushort scan, uint flags)
    {
        byte[]? resp = SendCommand(ElevationHelperProtocol.EncodeInjectKeyRequest(vk, scan, flags));
        return resp is { Length: >= 1 } && resp[0] != 0;
    }

    public bool TryInjectInputBatch(IReadOnlyList<ElevationInputEntry> entries)
    {
        if (entries is null || entries.Count == 0)
            return true;
        byte[]? resp = SendCommand(ElevationHelperProtocol.EncodeInjectBatchRequest(entries));
        return resp is { Length: >= 1 } && resp[0] != 0;
    }

    public bool TryQueryCursorAndDesktop(out ElevationCursorState state)
    {
        state = default;
        byte[]? resp = SendCommand(ElevationHelperProtocol.EncodeQueryCursorRequest());
        if (resp is null || resp.Length < 12)
            return false;

        using var r = ElevationHelperProtocol.CreateReader(resp, resp.Length);
        if (!r.ReadBoolean())
            return false;

        bool curOk = r.ReadBoolean();
        int x = r.ReadInt32();
        int y = r.ReadInt32();
        bool isSecure = r.ReadBoolean();
        bool isElev = r.ReadBoolean();
        state = new ElevationCursorState(curOk, x, y, isSecure, isElev);
        return true;
    }

    public bool TryCaptureDesktopFrame(RemoteDisplayInfo display, byte[] destBgra)
    {
        if (display is null || destBgra is null || display.Width <= 0 || display.Height <= 0)
            return false;

        int expectedBytes = display.Width * 4 * display.Height;
        if (destBgra.Length < expectedBytes)
            return false;

        byte[]? resp = SendCommand(ElevationHelperProtocol.EncodeCaptureFrameRequest(
            display.Left, display.Top, display.Width, display.Height, drawCursor: true));
        if (resp is null || resp.Length < 5)
            return false;

        using var r = ElevationHelperProtocol.CreateReader(resp, resp.Length);
        if (!r.ReadBoolean())
            return false;

        int byteLen = r.ReadInt32();
        if (byteLen != expectedBytes || resp.Length < 5 + byteLen)
            return false;

        Buffer.BlockCopy(resp, 5, destBgra, 0, byteLen);
        return true;
    }

    private byte[]? SendCommand(byte[] request)
    {
        if (_disposed) return null;
        lock (_ioLock)
        {
            if (_disposed || !EnsureConnectedLocked())
                return null;

            try
            {
                ElevationHelperProtocol.WriteMessage(_pipe!, request);
                byte[]? resp = ElevationHelperProtocol.TryReadMessage(_pipe!);
                if (resp is null)
                    DisconnectLocked();
                return resp;
            }
            catch
            {
                DisconnectLocked();
                return null;
            }
        }
    }

    private bool EnsureConnectedLocked()
    {
        if (_pipe is { IsConnected: true })
            return true;

        long now = _clock.ElapsedMilliseconds;
        if (now < _nextConnectAttemptMs)
            return false;

        DisconnectLocked();
        _nextConnectAttemptMs = now + RetryBackoffMs;

        NamedPipeClientStream? client = null;
        try
        {
            client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            client.Connect(ConnectTimeoutMs);
            if (!client.IsConnected)
            {
                client.Dispose();
                return false;
            }
            _pipe = client;
            _nextConnectAttemptMs = 0;
            return true;
        }
        catch
        {
            try { client?.Dispose(); } catch { }
            return false;
        }
    }

    private void DisconnectLocked()
    {
        if (_pipe is not null)
        {
            try { _pipe.Dispose(); } catch { }
            _pipe = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_ioLock)
        {
            DisconnectLocked();
        }
    }
}
