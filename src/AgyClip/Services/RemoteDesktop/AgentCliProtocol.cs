using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AgyClip.Services.RemoteDesktop;

/// <summary>
/// Shared binary framing and JSON request/response contract for the local same-user Agent CLI Named Pipe.
/// </summary>
public static class AgentCliProtocol
{
    public const int MaxMessageBytes = 32 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    public static string GetPipeNameForSession(uint sessionId) =>
        $"502Clip_AgentCli_v1_S{sessionId}";

    public static string GetCurrentSessionPipeName()
    {
        uint sid = 0;
        try { ProcessIdToSessionId(unchecked((uint)Process.GetCurrentProcess().Id), out sid); } catch { }
        return GetPipeNameForSession(sid);
    }

    public static void WriteFrame(Stream stream, byte[] utf8Json)
    {
        if (utf8Json.Length > MaxMessageBytes)
            throw new InvalidOperationException($"IPC message exceeds {MaxMessageBytes} bytes.");

        var lenBuf = new byte[4];
        int len = utf8Json.Length;
        lenBuf[0] = (byte)(len & 0xFF);
        lenBuf[1] = (byte)((len >> 8) & 0xFF);
        lenBuf[2] = (byte)((len >> 16) & 0xFF);
        lenBuf[3] = (byte)((len >> 24) & 0xFF);
        stream.Write(lenBuf, 0, 4);
        if (len > 0)
            stream.Write(utf8Json, 0, len);
        stream.Flush();
    }

    public static async Task WriteFrameAsync(Stream stream, string json, CancellationToken ct)
    {
        byte[] bytes = Utf8NoBom.GetBytes(json);
        if (bytes.Length > MaxMessageBytes)
            throw new InvalidOperationException($"IPC message exceeds {MaxMessageBytes} bytes.");

        var lenBuf = new byte[4];
        int len = bytes.Length;
        lenBuf[0] = (byte)(len & 0xFF);
        lenBuf[1] = (byte)((len >> 8) & 0xFF);
        lenBuf[2] = (byte)((len >> 16) & 0xFF);
        lenBuf[3] = (byte)((len >> 24) & 0xFF);
        await stream.WriteAsync(lenBuf, 0, 4, ct).ConfigureAwait(false);
        if (len > 0)
            await stream.WriteAsync(bytes, 0, len, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static byte[]? TryReadFrame(Stream stream)
    {
        var lenBuf = new byte[4];
        if (!ReadExact(stream, lenBuf, 4))
            return null;

        int len = lenBuf[0] | (lenBuf[1] << 8) | (lenBuf[2] << 16) | (lenBuf[3] << 24);
        if (len < 0 || len > MaxMessageBytes)
            return null;

        var payload = new byte[len];
        if (len > 0 && !ReadExact(stream, payload, len))
            return null;
        return payload;
    }

    public static async Task<string?> TryReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var lenBuf = new byte[4];
        if (!await ReadExactAsync(stream, lenBuf, 4, ct).ConfigureAwait(false))
            return null;

        int len = lenBuf[0] | (lenBuf[1] << 8) | (lenBuf[2] << 16) | (lenBuf[3] << 24);
        if (len < 0 || len > MaxMessageBytes)
            return null;

        var payload = new byte[len];
        if (len > 0 && !await ReadExactAsync(stream, payload, len, ct).ConfigureAwait(false))
            return null;
        return Utf8NoBom.GetString(payload);
    }

    private static bool ReadExact(Stream stream, byte[] buffer, int count)
    {
        int offset = 0;
        while (offset < count)
        {
            int n = stream.Read(buffer, offset, count - offset);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int offset = 0;
        while (offset < count)
        {
            int n = await stream.ReadAsync(buffer, offset, count - offset, ct).ConfigureAwait(false);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }
}

public sealed class AgentCliRequest
{
    public string Command { get; set; } = string.Empty;
    public Dictionary<string, JsonElement>? Args { get; set; }
}
