using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// Safe P/Invoke wrapper for the standalone Win64 tinyasr.dll (dkaraush/tinyasr C API v10).
/// All strings are explicitly marshaled as UTF-8.
/// </summary>
public static class TinyAsrNative
{
    public const string DllFileName = "tinyasr.dll";
    public const uint ExpectedApiVersion = 10;

    private static readonly object LoadLock = new();
    private static IntPtr _loadedModule;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string lpFileName);

    [DllImport(DllFileName, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint tinyasr_version();

    [DllImport(DllFileName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr tinyasr_load_file(byte[] asrPath, byte[] vadPath, byte[] err, UIntPtr errLen);

    [DllImport(DllFileName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void tinyasr_free(IntPtr models);

    [DllImport(DllFileName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void tinyasr_set_threads(IntPtr models, uint threads);

    [DllImport(DllFileName, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint tinyasr_chunk_ms(IntPtr models);

    [DllImport(DllFileName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr tinyasr_session_new(IntPtr models, byte[] lang, IntPtr clockFn, uint beam, int lowCpu, byte[] err, UIntPtr errLen);

    [DllImport(DllFileName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr tinyasr_session_push(IntPtr session, float[] pcm, UIntPtr count);

    [DllImport(DllFileName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr tinyasr_session_finish(IntPtr session);

    [DllImport(DllFileName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tinyasr_session_set_context(IntPtr session, byte[]? title, byte[]? description, byte[]? caption, float score);

    [DllImport(DllFileName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void tinyasr_session_free(IntPtr session);

    public static string ResolveDllPath()
    {
        var baseDir = AppDomain.CurrentDomain.BaseDirectory;
        var besideExe = Path.Combine(baseDir, DllFileName);
        if (File.Exists(besideExe))
            return besideExe;

        try
        {
            var asmDir = Path.GetDirectoryName(typeof(TinyAsrNative).Assembly.Location);
            if (!string.IsNullOrWhiteSpace(asmDir))
            {
                var besideAsm = Path.Combine(asmDir!, DllFileName);
                if (File.Exists(besideAsm))
                    return besideAsm;

                var asmNativeSub = Path.Combine(asmDir!, "NativeLibs", "win-x64", DllFileName);
                if (File.Exists(asmNativeSub))
                    return asmNativeSub;
            }
        }
        catch { }

        var nativeSub = Path.Combine(baseDir, "NativeLibs", "win-x64", DllFileName);
        if (File.Exists(nativeSub))
            return nativeSub;

        return besideExe;
    }

    public static bool EnsureLoaded(out string? error)
    {
        lock (LoadLock)
        {
            if (_loadedModule != IntPtr.Zero)
            {
                error = null;
                return true;
            }

            try
            {
                string path = ResolveDllPath();
                if (!File.Exists(path))
                {
                    error = $"Missing {DllFileName} at {path}";
                    return false;
                }

                IntPtr hMod = LoadLibraryW(path);
                if (hMod == IntPtr.Zero)
                {
                    error = $"LoadLibraryW failed (err={Marshal.GetLastWin32Error()})";
                    return false;
                }

                _loadedModule = hMod;
                uint ver = tinyasr_version();
                if (ver != ExpectedApiVersion)
                {
                    error = $"Unexpected tinyasr API version {ver} (expected {ExpectedApiVersion})";
                    return false;
                }

                error = null;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }

    public static IntPtr LoadModelsFile(string asrPath, string vadPath, out string? error)
    {
        if (!EnsureLoaded(out error))
            return IntPtr.Zero;

        var errBuf = new byte[512];
        IntPtr m = tinyasr_load_file(ToUtf8Z(asrPath)!, ToUtf8Z(vadPath)!, errBuf, (UIntPtr)errBuf.Length);
        if (m == IntPtr.Zero)
        {
            error = ReadUtf8NullTerminated(errBuf);
            if (string.IsNullOrWhiteSpace(error))
                error = "tinyasr_load_file returned NULL";
            return IntPtr.Zero;
        }

        error = null;
        return m;
    }

    public static IntPtr CreateSession(IntPtr models, string lang, uint beam, bool lowCpu, out string? error)
    {
        if (models == IntPtr.Zero)
        {
            error = "TinyASR models not loaded";
            return IntPtr.Zero;
        }

        var errBuf = new byte[512];
        IntPtr s = tinyasr_session_new(models, ToUtf8Z(lang)!, IntPtr.Zero, beam, lowCpu ? 1 : 0, errBuf, (UIntPtr)errBuf.Length);
        if (s == IntPtr.Zero)
        {
            error = ReadUtf8NullTerminated(errBuf);
            if (string.IsNullOrWhiteSpace(error))
                error = "tinyasr_session_new returned NULL";
            return IntPtr.Zero;
        }

        error = null;
        return s;
    }

    public static string PushAudioJson(IntPtr session, float[] pcm, int count)
    {
        if (session == IntPtr.Zero || pcm is null || count <= 0)
            return string.Empty;
        return ReadUtf8Ptr(tinyasr_session_push(session, pcm, (UIntPtr)count));
    }

    public static string FinishSessionJson(IntPtr session)
    {
        if (session == IntPtr.Zero)
            return string.Empty;
        return ReadUtf8Ptr(tinyasr_session_finish(session));
    }

    public static void SetSessionContext(IntPtr session, string? title, string? description = null, string? caption = null, float score = 0f)
    {
        if (session == IntPtr.Zero)
            return;
        tinyasr_session_set_context(
            session,
            string.IsNullOrWhiteSpace(title) ? null : ToUtf8Z(title!.Trim()),
            string.IsNullOrWhiteSpace(description) ? null : ToUtf8Z(description!.Trim()),
            string.IsNullOrWhiteSpace(caption) ? null : ToUtf8Z(caption!.Trim()),
            score);
    }

    private static byte[]? ToUtf8Z(string? s)
    {
        if (s is null) return null;
        int len = Encoding.UTF8.GetByteCount(s);
        var buf = new byte[len + 1];
        Encoding.UTF8.GetBytes(s, 0, s.Length, buf, 0);
        return buf;
    }

    private static string ReadUtf8NullTerminated(byte[] buf)
    {
        int len = Array.IndexOf(buf, (byte)0);
        if (len < 0) len = buf.Length;
        return len == 0 ? string.Empty : Encoding.UTF8.GetString(buf, 0, len);
    }

    private static string ReadUtf8Ptr(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return string.Empty;
        int len = 0;
        while (Marshal.ReadByte(ptr, len) != 0)
            len++;
        if (len == 0) return string.Empty;
        var buf = new byte[len];
        Marshal.Copy(ptr, buf, 0, len);
        return Encoding.UTF8.GetString(buf);
    }
}

public readonly record struct TinyAsrUtteranceEvent(long UtteranceId, string Text, bool IsFinal);

/// <summary>
/// Pure stateful parser converting TinyASR JSON event arrays into clean live subtitle utterances.
/// Joins words with join=true directly (Chinese characters &amp; punctuation) while keeping spaces around Latin words.
/// </summary>
public sealed class TinyAsrTranscriptAssembler
{
    private const int MaxUtteranceChars = 46;

    private long _utteranceId = 1;
    private readonly StringBuilder _committed = new();

    public long CurrentUtteranceId => _utteranceId;

    public List<TinyAsrUtteranceEvent> ProcessEventsJson(string? json)
    {
        var results = new List<TinyAsrUtteranceEvent>();
        if (string.IsNullOrWhiteSpace(json))
            return results;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json!);
        }
        catch
        {
            return results;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return results;

            foreach (var ev in doc.RootElement.EnumerateArray())
            {
                if (!ev.TryGetProperty("type", out var typeProp) || typeProp.ValueKind != JsonValueKind.String)
                    continue;

                string type = typeProp.GetString() ?? string.Empty;
                switch (type)
                {
                    case "commit":
                        if (ev.TryGetProperty("words", out var wordsEl) && wordsEl.ValueKind == JsonValueKind.Array)
                        {
                            AppendWords(_committed, wordsEl);
                            string raw = _committed.ToString().Trim();
                            if (raw.Length > 0)
                            {
                                bool shouldFinalize = EndsWithSentencePunctuation(raw) || EstimateDisplayUnits(raw) >= MaxUtteranceChars;
                                string text = TrimStreamingCaption(raw, MaxUtteranceChars);
                                if (text.Length > 0)
                                    results.Add(new TinyAsrUtteranceEvent(_utteranceId, text, shouldFinalize));
                                if (shouldFinalize)
                                {
                                    _committed.Clear();
                                    _utteranceId++;
                                }
                            }
                        }
                        break;

                    case "replace":
                        if (ev.TryGetProperty("words", out var repWordsEl) && repWordsEl.ValueKind == JsonValueKind.Array)
                        {
                            _committed.Clear();
                            AppendWords(_committed, repWordsEl);
                            string text = TrimStreamingCaption(_committed.ToString().Trim(), MaxUtteranceChars);
                            if (text.Length > 0)
                            {
                                results.Add(new TinyAsrUtteranceEvent(_utteranceId, text, IsFinal: true));
                                _committed.Clear();
                                _utteranceId++;
                            }
                        }
                        break;

                    case "partial":
                        {
                            var sb = new StringBuilder(_committed.Length + 32);
                            sb.Append(_committed);
                            if (ev.TryGetProperty("open", out var openEl) && openEl.ValueKind == JsonValueKind.Array)
                                AppendWords(sb, openEl);
                            if (ev.TryGetProperty("tail", out var tailEl) && tailEl.ValueKind == JsonValueKind.Array)
                                AppendWords(sb, tailEl);

                            string text = TrimStreamingCaption(sb.ToString().Trim(), MaxUtteranceChars);
                            if (text.Length > 0)
                                results.Add(new TinyAsrUtteranceEvent(_utteranceId, text, IsFinal: false));
                        }
                        break;

                    case "eou":
                        if (ev.TryGetProperty("p", out var pEl) && pEl.TryGetDouble(out double prob) && prob > 0.5)
                        {
                            string text = TrimStreamingCaption(_committed.ToString().Trim(), MaxUtteranceChars);
                            if (text.Length > 0)
                            {
                                results.Add(new TinyAsrUtteranceEvent(_utteranceId, text, IsFinal: true));
                                _committed.Clear();
                                _utteranceId++;
                            }
                        }
                        break;
                }
            }
        }

        return results;
    }

    public List<TinyAsrUtteranceEvent> FinishAndFlush(string? finishJson)
    {
        var results = ProcessEventsJson(finishJson);
        string leftover = TrimStreamingCaption(_committed.ToString().Trim(), MaxUtteranceChars);
        if (leftover.Length > 0)
        {
            results.Add(new TinyAsrUtteranceEvent(_utteranceId, leftover, IsFinal: true));
            _committed.Clear();
            _utteranceId++;
        }
        return results;
    }

    public void Reset()
    {
        _committed.Clear();
        _utteranceId++;
    }

    private static void AppendWords(StringBuilder sb, JsonElement wordsArray)
    {
        foreach (var w in wordsArray.EnumerateArray())
        {
            if (!w.TryGetProperty("text", out var textProp) || textProp.ValueKind != JsonValueKind.String)
                continue;

            string token = textProp.GetString() ?? string.Empty;
            if (token.Length == 0)
                continue;

            bool join = w.TryGetProperty("join", out var joinProp) && joinProp.ValueKind == JsonValueKind.True;
            if (!join && sb.Length > 0)
            {
                char prev = sb[sb.Length - 1];
                char next = token[0];
                if (!char.IsWhiteSpace(prev) && !IsCjkPunctuation(prev) && !(IsCjkIdeograph(prev) && IsCjkIdeograph(next)))
                    sb.Append(' ');
            }

            sb.Append(token);
        }
    }

    private static bool IsCjkIdeograph(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') || (c >= '\u3400' && c <= '\u4DBF');

    private static bool IsCjkPunctuation(char c) =>
        c is '，' or '。' or '？' or '！' or '、' or '：' or '；' or '（' or '「' or '『' or '《' or '“';

    private static bool EndsWithSentencePunctuation(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        char last = text[text.Length - 1];
        return last is '。' or '？' or '！' or '.' or '?' or '!' or '；' or ';';
    }

    /// <summary>
    /// Rolls off older completed sentences when continuous speech exceeds the live 2-line caption window,
    /// ensuring streaming partial/commit subtitles always display the most recent spoken words cleanly.
    /// </summary>
    public static string TrimStreamingCaption(string text, int maxUnits = MaxUtteranceChars)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        string clean = text.Replace("\r", " ").Replace("\n", " ").Trim();
        if (EstimateDisplayUnits(clean) <= maxUnits)
            return clean;

        for (int i = 0; i < clean.Length - 1; i++)
        {
            char c = clean[i];
            if (c is '。' or '！' or '？' or '!' or '?' or '；' or ';')
            {
                string candidate = clean.Substring(i + 1).TrimStart();
                if (candidate.Length > 0 && EstimateDisplayUnits(candidate) <= maxUnits)
                    return candidate;
            }
        }

        for (int i = 0; i < clean.Length - 1; i++)
        {
            char c = clean[i];
            if (c is '，' or ',' or '、' or '：' or ':')
            {
                string candidate = clean.Substring(i + 1).TrimStart();
                if (candidate.Length > 0 && EstimateDisplayUnits(candidate) <= maxUnits)
                    return "…" + candidate;
            }
        }

        double acc = 1.0;
        int start = clean.Length;
        while (start > 0)
        {
            double w = IsWideChar(clean[start - 1]) ? 1.0 : 0.55;
            if (acc + w > maxUnits)
                break;
            acc += w;
            start--;
        }

        while (start < clean.Length && start > 0 && IsAsciiWordChar(clean[start]) && IsAsciiWordChar(clean[start - 1]))
            start++;

        string tail = clean.Substring(Math.Min(start, clean.Length)).TrimStart();
        return tail.Length > 0 ? "…" + tail : clean;
    }

    public static double EstimateDisplayUnits(string text)
    {
        double units = 0;
        for (int i = 0; i < text.Length; i++)
            units += IsWideChar(text[i]) ? 1.0 : 0.55;
        return units;
    }

    private static bool IsWideChar(char c) =>
        (c >= 0x2E80 && c <= 0x9FFF) ||
        (c >= 0xF900 && c <= 0xFAFF) ||
        (c >= 0xFF00 && c <= 0xFFEF) ||
        (c >= 0x3000 && c <= 0x303F);

    private static bool IsAsciiWordChar(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-';
}
