using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AgyClip.Cli;

public static class CliPipeClient
{
    private const int MaxMessageBytes = 32 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static async Task<string?> SendRequestAsync(string pipeName, string requestJson, int timeoutMs)
    {
        int connectTimeout = Math.Min(3000, Math.Max(500, timeoutMs));
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var cts = new CancellationTokenSource(Math.Max(500, timeoutMs));

        await pipe.ConnectAsync(connectTimeout, cts.Token).ConfigureAwait(false);
        using var abortReg = cts.Token.Register(() =>
        {
            try { pipe.Dispose(); } catch { }
        });

        await WriteFrameAsync(pipe, Utf8NoBom.GetBytes(requestJson), cts.Token).ConfigureAwait(false);
        byte[]? respBytes = await TryReadFrameAsync(pipe, cts.Token).ConfigureAwait(false);
        return respBytes is null ? null : Utf8NoBom.GetString(respBytes);
    }

    private static async Task WriteFrameAsync(Stream stream, byte[] utf8Json, CancellationToken ct)
    {
        if (utf8Json.Length > MaxMessageBytes)
            throw new InvalidOperationException($"IPC message exceeds {MaxMessageBytes} bytes.");
        var lenBuf = new byte[4];
        int len = utf8Json.Length;
        lenBuf[0] = (byte)(len & 0xFF);
        lenBuf[1] = (byte)((len >> 8) & 0xFF);
        lenBuf[2] = (byte)((len >> 16) & 0xFF);
        lenBuf[3] = (byte)((len >> 24) & 0xFF);
        await stream.WriteAsync(lenBuf, 0, 4, ct).ConfigureAwait(false);
        if (len > 0)
            await stream.WriteAsync(utf8Json, 0, len, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<byte[]?> TryReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var lenBuf = new byte[4];
        if (!await ReadExactAsync(stream, lenBuf, 4, ct).ConfigureAwait(false)) return null;
        int len = lenBuf[0] | (lenBuf[1] << 8) | (lenBuf[2] << 16) | (lenBuf[3] << 24);
        if (len < 0 || len > MaxMessageBytes) return null;
        var payload = new byte[len];
        if (len > 0 && !await ReadExactAsync(stream, payload, len, ct).ConfigureAwait(false)) return null;
        return payload;
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buf, int count, CancellationToken ct)
    {
        int offset = 0;
        while (offset < count)
        {
            int n = await stream.ReadAsync(buf, offset, count - offset, ct).ConfigureAwait(false);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }
}

internal static class Program
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    public static int Main(string[] args)
    {
        Console.OutputEncoding = Utf8NoBom;
        try { Console.InputEncoding = Utf8NoBom; } catch { }

        var parsed = CliCommandParser.Parse(args);
        if (!string.IsNullOrEmpty(parsed.Error))
        {
            WriteError("BadRequest", parsed.Error!, parsed.Pretty);
            return 1;
        }

        if (parsed.IsLocalOnly)
        {
            return HandleLocalCommand(parsed);
        }

        string pipeName = !string.IsNullOrWhiteSpace(parsed.PipeName)
            ? parsed.PipeName!
            : GetDefaultPipeName();

        string requestJson = JsonSerializer.Serialize(new
        {
            command = parsed.Command,
            args = parsed.Args
        });

        string responseJson;
        try
        {
            string? resp = CliPipeClient.SendRequestAsync(pipeName, requestJson, parsed.TimeoutMs).GetAwaiter().GetResult();
            if (resp is null)
            {
                WriteError("ProtocolError", "Empty response received from 502Clip.", parsed.Pretty);
                return 1;
            }
            responseJson = resp;
        }
        catch (TimeoutException)
        {
            WriteError("DaemonNotRunning", "502Clip is not running in this user session (or named pipe timed out).", parsed.Pretty);
            return 2;
        }
        catch (OperationCanceledException)
        {
            WriteError("Timeout", $"Request timed out after {parsed.TimeoutMs} ms.", parsed.Pretty);
            return 1;
        }
        catch (IOException ex)
        {
            WriteError("DaemonNotRunning", $"Failed to communicate with 502Clip: {ex.Message}", parsed.Pretty);
            return 2;
        }
        catch (Exception ex)
        {
            WriteError("ClientError", ex.Message, parsed.Pretty);
            return 1;
        }

        bool ok = false;
        string? code = null;
        string? rawText = null;
        try
        {
            using var doc = JsonDocument.Parse(responseJson);
            var root = doc.RootElement;
            ok = root.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("code", out var codeProp) && codeProp.ValueKind == JsonValueKind.String)
                code = codeProp.GetString();

            if (parsed.Raw && ok)
            {
                if (root.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String)
                    rawText = p.GetString();
                else if (root.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                    rawText = t.GetString();
                else if (root.TryGetProperty("fullText", out var ft) && ft.ValueKind == JsonValueKind.String)
                    rawText = ft.GetString();
            }

            if (parsed.Raw && rawText is not null)
            {
                Console.WriteLine(rawText);
            }
            else if (parsed.Pretty)
            {
                Console.WriteLine(JsonSerializer.Serialize(root, IndentedJsonOptions));
            }
            else
            {
                Console.WriteLine(responseJson);
            }
        }
        catch
        {
            Console.WriteLine(responseJson);
        }

        if (ok) return 0;
        if (string.Equals(code, "CliDisabled", StringComparison.OrdinalIgnoreCase)) return 3;
        return 1;
    }

    private static int HandleLocalCommand(ParsedCliCommand parsed)
    {
        switch (parsed.LocalAction)
        {
            case "version":
            {
                var ver = Assembly.GetExecutingAssembly().GetName().Version;
                string verStr = ver is not null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "2.9.0";
                if (parsed.Raw) Console.WriteLine(verStr);
                else Console.WriteLine(JsonSerializer.Serialize(new { ok = true, version = verStr }));
                return 0;
            }

            case "skill-path":
            {
                string skillPath = Path.Combine(AppContext.BaseDirectory, "skills", "502clip-remote", "SKILL.md");
                bool exists = File.Exists(skillPath);
                if (parsed.Raw) Console.WriteLine(skillPath);
                else Console.WriteLine(JsonSerializer.Serialize(new { ok = exists, skillPath }));
                return exists ? 0 : 1;
            }

            default:
                PrintHelp();
                return 0;
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
502clip-cli — Headless Agent & Terminal CLI for 502Clip LAN Remote Desktop

Global flags:
  --json                 Compact JSON output (default)
  --pretty               Indented JSON output
  --raw                  Print plain path/text value when available
  --timeout-ms <ms>      Pipe request timeout (default: 60000)
  --pipe <name>          Override IPC pipe name

General:
  502clip-cli ping
  502clip-cli peers [--refresh] [--wait-ms <ms>]
  502clip-cli skill-path
  502clip-cli version

Remote Desktop (headless, local clipboard & desktop isolated):
  502clip-cli remote connect <name|deviceId|ip[:port]> [--watch] [--privacy] [--view-only]
  502clip-cli remote sessions
  502clip-cli remote status [--peer <name|ip>]
  502clip-cli remote watch [--peer <name|ip>]
  502clip-cli remote display <index> [--peer <name|ip>]
  502clip-cli remote privacy <on|off> [--peer <name|ip>]
  502clip-cli remote disconnect [--all] [--peer <name|ip>]

Vision:
  502clip-cli remote screenshot [-o <file>] [--scale <s>] [--max-width <w>] [--region x,y,w,h]
                                [--grid] [--grid-step <px>] [--format png|jpg|jpeg] [--quality <10-100>] [--wait-fresh-ms <ms>]
  502clip-cli remote ocr [--region x,y,w,h] [--find <text>]

Input:
  502clip-cli remote move <x> <y> [--norm]
  502clip-cli remote click <x> <y> [--button left|right|middle|x1|x2] [--double] [--count N] [--norm]
  502clip-cli remote mouse-down <x> <y> [--button <btn>] [--norm]
  502clip-cli remote mouse-up <x> <y> [--button <btn>] [--norm]
  502clip-cli remote drag <x1> <y1> <x2> <y2> [--button <btn>] [--steps N] [--duration-ms MS] [--norm]
  502clip-cli remote scroll <x> <y> <deltaY> [--delta-x N] [--norm]
  502clip-cli remote key <chord>                 e.g. Enter, Ctrl+S, Alt+F4, Win+R, Ctrl+Shift+Esc
  502clip-cli remote key-down <key>
  502clip-cli remote key-up <key>
  502clip-cli remote type <text> | --stdin | --text-file <path> [--paste] [--enter] [--delay-ms N]
  502clip-cli remote release-all

Remote Clipboard (isolated from local PC) & File Transfer:
  502clip-cli remote clip-get [--copy] [--wait-ms <ms>]
  502clip-cli remote clip-set <text> | --stdin | --text-file <path>
  502clip-cli remote send-file <path...> [--peer <name|ip>]

Exit codes: 0=ok, 1=error, 2=502Clip not running, 3=CLI disabled in Settings
""");
    }

    private static void WriteError(string code, string error, bool pretty)
    {
        Console.WriteLine(pretty
            ? JsonSerializer.Serialize(new { ok = false, code, error }, IndentedJsonOptions)
            : JsonSerializer.Serialize(new { ok = false, code, error }));
    }

    private static string GetDefaultPipeName()
    {
        uint sid = 0;
        try { ProcessIdToSessionId(unchecked((uint)Process.GetCurrentProcess().Id), out sid); } catch { }
        return $"502Clip_AgentCli_v1_S{sid}";
    }
}
