using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgyClip.Models;

namespace AgyClip.Services;

/// <summary>
/// Lightweight multi-provider Chinese/English translation engine with 64-entry LRU cache.
/// Provider chain: Optional Custom OpenAI/DeepSeek API -> Bing CN -> Google clients5 -> MyMemory.
/// Sends only the actively requested text; zero background polling or clipboard scanning.
/// </summary>
public sealed class TranslationService : IDisposable
{
    private const int MaxCacheEntries = 64;
    private const int BingChunkLimit = 900;
    private const int GoogleChunkLimit = 1200;
    private const int MyMemoryChunkLimit = 360;
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly Regex BingIgRegex = new(@"IG:""([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex BingParamsRegex = new(
        @"params_AbusePreventionHelper\s*=\s*\[(\d+),""([^""]+)"",(\d+)\]",
        RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly HttpClient _bingHttp;
    private readonly bool _ownsHttp;
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _cacheMap = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> _cacheOrder = new();
    private readonly object _bingLock = new();
    private BingTokenState? _bingToken;
    private int _bingSeq;

    private sealed record CacheEntry(string Key, TranslationResult Value);
    private sealed record BingTokenState(string Ig, string Key, string Token, DateTime ExpiresUtc);

    public TranslationService() : this(null)
    {
    }

    public TranslationService(HttpMessageHandler? handler)
    {
        try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }

        if (handler is not null)
        {
            _http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(15) };
            _bingHttp = _http;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var bingHandler = new HttpClientHandler
            {
                CookieContainer = new CookieContainer(),
                UseCookies = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            _bingHttp = new HttpClient(bingHandler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(10) };
            _ownsHttp = true;
        }

        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        if (!ReferenceEquals(_bingHttp, _http))
            _bingHttp.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
    }

    public async Task<TranslationResult> TranslateAsync(
        string text,
        TranslationDirection direction,
        TranslationProviderConfig? customConfig = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            return TranslationResult.Fail(string.Empty, direction, AppLocalization.T("Str_Translate_EmptyInput"));

        string trimmed = text.Trim();
        bool useCustom = IsCustomApiConfigured(customConfig);
        string cacheKey = BuildCacheKey(direction, trimmed, useCustom, customConfig);

        if (TryGetCached(cacheKey, out var cached))
            return cached;

        var errors = new List<string>(4);

        // 1. Optional Custom OpenAI / DeepSeek compatible API
        if (useCustom && customConfig is not null)
        {
            try
            {
                string translated = await TranslateWithCustomApiAsync(trimmed, direction, customConfig, ct)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(translated))
                {
                    var ok = TranslationResult.Ok(trimmed, translated, direction, "Custom AI");
                    PutCached(cacheKey, ok);
                    return ok;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                errors.Add($"Custom AI: {ShortError(ex)}");
            }
        }

        // 2. Bing CN free translate (cached token, China direct, high LLM quality)
        try
        {
            string translated = await TranslateChunkedAsync(
                trimmed,
                BingChunkLimit,
                (chunk, token) => TranslateChunkWithBingAsync(chunk, direction, token),
                ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(translated))
            {
                var ok = TranslationResult.Ok(trimmed, translated, direction, "Bing");
                PutCached(cacheKey, ok);
                return ok;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            errors.Add($"Bing: {ShortError(ex)}");
        }

        // 3. Google clients5 fallback
        try
        {
            string translated = await TranslateChunkedAsync(
                trimmed,
                GoogleChunkLimit,
                (chunk, token) => TranslateChunkWithGoogleAsync(chunk, direction, token),
                ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(translated))
            {
                var ok = TranslationResult.Ok(trimmed, translated, direction, "Google");
                PutCached(cacheKey, ok);
                return ok;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            errors.Add($"Google: {ShortError(ex)}");
        }

        // 4. MyMemory public REST API fallback
        try
        {
            string translated = await TranslateChunkedAsync(
                trimmed,
                MyMemoryChunkLimit,
                (chunk, token) => TranslateChunkWithMyMemoryAsync(chunk, direction, token),
                ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(translated))
            {
                var ok = TranslationResult.Ok(trimmed, translated, direction, "MyMemory");
                PutCached(cacheKey, ok);
                return ok;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            errors.Add($"MyMemory: {ShortError(ex)}");
        }

        string errSummary = errors.Count > 0 ? string.Join(" | ", errors) : AppLocalization.T("Str_Translate_AllFailed");
        return TranslationResult.Fail(trimmed, direction, errSummary);
    }

    public async Task<(bool Ok, string Message, long ElapsedMs)> TestCustomApiAsync(
        TranslationProviderConfig config,
        CancellationToken ct = default)
    {
        if (!IsCustomApiConfigured(config))
            return (false, AppLocalization.T("Str_Translate_TestIncomplete"), 0);

        var sw = Stopwatch.StartNew();
        try
        {
            string res = await TranslateWithCustomApiAsync("你好", TranslationDirection.ZhToEn, config, ct)
                .ConfigureAwait(false);
            sw.Stop();
            if (string.IsNullOrWhiteSpace(res))
                return (false, AppLocalization.T("Str_Translate_AllFailed"), sw.ElapsedMilliseconds);

            return (true, res, sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, ShortError(ex), sw.ElapsedMilliseconds);
        }
    }

    public static bool IsCustomApiConfigured(TranslationProviderConfig? config)
    {
        if (config is null || !config.UseCustomApi)
            return false;
        if (string.IsNullOrWhiteSpace(config.ApiBaseUrl) || string.IsNullOrWhiteSpace(config.ApiModel))
            return false;

        string url = config.ApiBaseUrl!.Trim();
        bool isLocal = url.IndexOf("localhost", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       url.IndexOf("127.0.0.1", StringComparison.OrdinalIgnoreCase) >= 0;
        return isLocal || !string.IsNullOrWhiteSpace(config.ApiKey);
    }

    public static string NormalizeChatCompletionsUrl(string baseUrl)
    {
        string trimmed = baseUrl.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        return trimmed + "/chat/completions";
    }

    public static List<string> SplitTextIntoChunks(string text, int maxChars)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(text))
            return result;

        if (maxChars <= 0 || text.Length <= maxChars)
        {
            result.Add(text);
            return result;
        }

        string normalized = text.Replace("\r\n", "\n");
        var lines = normalized.Split('\n');
        var current = new StringBuilder();

        foreach (var line in lines)
        {
            if (current.Length > 0)
            {
                if (current.Length + 1 + line.Length <= maxChars)
                {
                    current.Append('\n').Append(line);
                    continue;
                }

                result.Add(current.ToString());
                current.Clear();
            }

            if (line.Length <= maxChars)
            {
                current.Append(line);
                continue;
            }

            int pos = 0;
            while (pos < line.Length)
            {
                int remaining = line.Length - pos;
                if (remaining <= maxChars)
                {
                    result.Add(line.Substring(pos));
                    break;
                }

                int splitLen = FindSoftBreakIndex(line, pos, maxChars);
                result.Add(line.Substring(pos, splitLen));
                pos += splitLen;
            }
        }

        if (current.Length > 0)
            result.Add(current.ToString());

        return result;
    }

    private static int FindSoftBreakIndex(string text, int start, int maxLen)
    {
        int end = start + maxLen;
        int minSearch = start + maxLen / 2;
        for (int i = end - 1; i >= minSearch; i--)
        {
            char c = text[i];
            if (c is '。' or '！' or '？' or '.' or '!' or '?' or ';' or '；' or ',' or '，' or ' ')
                return (i - start) + 1;
        }
        return maxLen;
    }

    private static async Task<string> TranslateChunkedAsync(
        string text,
        int maxChunkChars,
        Func<string, CancellationToken, Task<string>> translateChunk,
        CancellationToken ct)
    {
        var chunks = SplitTextIntoChunks(text, maxChunkChars);
        if (chunks.Count == 1)
            return (await translateChunk(chunks[0], ct).ConfigureAwait(false)).Trim();

        var sb = new StringBuilder();
        for (int i = 0; i < chunks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string piece = chunks[i];
            if (string.IsNullOrWhiteSpace(piece))
            {
                if (i > 0) sb.Append('\n');
                continue;
            }

            string translated = await translateChunk(piece, ct).ConfigureAwait(false);
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(translated.Trim());
        }

        return sb.ToString().Trim();
    }

    private async Task<string> TranslateWithCustomApiAsync(
        string text,
        TranslationDirection direction,
        TranslationProviderConfig config,
        CancellationToken ct)
    {
        string url = NormalizeChatCompletionsUrl(config.ApiBaseUrl!);
        string targetInstruction = direction == TranslationDirection.ZhToEn
            ? "Translate the user text into natural, accurate English. Output ONLY the translation with no explanation, notes, or wrapping quotes. Preserve code identifiers, URLs, and line breaks."
            : "Translate the user text into natural, accurate Simplified Chinese. Output ONLY the translation with no explanation, notes, or wrapping quotes. Preserve code identifiers, URLs, and line breaks.";

        var payload = new
        {
            model = config.ApiModel!.Trim(),
            temperature = 0.1,
            messages = new[]
            {
                new { role = "system", content = targetInstruction },
                new { role = "user", content = text }
            }
        };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(14));

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(config.ApiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey!.Trim());

        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");

        return ParseOpenAiChatResponse(body);
    }

    private async Task<string> TranslateChunkWithBingAsync(
        string chunk,
        TranslationDirection direction,
        CancellationToken ct)
    {
        string fromLang = direction == TranslationDirection.ZhToEn ? "zh-Hans" : "en";
        string toLang = direction == TranslationDirection.ZhToEn ? "en" : "zh-Hans";

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var tokenState = await GetOrRefreshBingTokenAsync(forceRefresh: attempt > 0, ct).ConfigureAwait(false);
            int seq = Interlocked.Increment(ref _bingSeq);
            string url = $"https://cn.bing.com/ttranslatev3?isVertical=1&IG={Uri.EscapeDataString(tokenState.Ig)}&IID=translator.5028.{seq}";

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(6));

            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["fromLang"] = fromLang,
                    ["text"] = chunk,
                    ["to"] = toLang,
                    ["token"] = tokenState.Token,
                    ["key"] = tokenState.Key
                })
            };
            req.Headers.Referrer = new Uri("https://cn.bing.com/translator");

            using var resp = await _bingHttp.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (attempt == 0 && (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden))
                    continue;
                throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
            }

            string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            string parsed = ParseBingResponse(json);
            if (!string.IsNullOrWhiteSpace(parsed))
                return parsed;

            if (attempt == 0)
            {
                lock (_bingLock) _bingToken = null;
                continue;
            }
        }

        throw new InvalidOperationException("Empty Bing response");
    }

    private async Task<BingTokenState> GetOrRefreshBingTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh)
        {
            lock (_bingLock)
            {
                if (_bingToken is not null && DateTime.UtcNow < _bingToken.ExpiresUtc)
                    return _bingToken;
            }
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(6));

        using var req = new HttpRequestMessage(HttpMethod.Get, "https://cn.bing.com/translator");
        using var resp = await _bingHttp.SendAsync(req, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        string html = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);

        var igMatch = BingIgRegex.Match(html);
        var paramsMatch = BingParamsRegex.Match(html);
        if (!igMatch.Success || !paramsMatch.Success)
            throw new InvalidOperationException("Missing Bing translator token");

        string ig = igMatch.Groups[1].Value;
        string key = paramsMatch.Groups[1].Value;
        string token = paramsMatch.Groups[2].Value;
        long ttlMs = long.TryParse(paramsMatch.Groups[3].Value, out var parsedTtl) && parsedTtl > 60_000
            ? parsedTtl
            : 3_600_000;
        var state = new BingTokenState(ig, key, token, DateTime.UtcNow.AddMilliseconds(ttlMs * 0.8));

        lock (_bingLock)
            _bingToken = state;

        return state;
    }

    private async Task<string> TranslateChunkWithGoogleAsync(
        string chunk,
        TranslationDirection direction,
        CancellationToken ct)
    {
        string sl = direction == TranslationDirection.ZhToEn ? "zh-CN" : "en";
        string tl = direction == TranslationDirection.ZhToEn ? "en" : "zh-CN";
        string url = $"https://clients5.google.com/translate_a/t?client=dict-chrome-ex&sl={sl}&tl={tl}&q={Uri.EscapeDataString(chunk)}";

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(6));

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");

        string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        return ParseGoogleClients5Response(json);
    }

    private async Task<string> TranslateChunkWithMyMemoryAsync(
        string chunk,
        TranslationDirection direction,
        CancellationToken ct)
    {
        string pair = direction == TranslationDirection.ZhToEn ? "zh-CN|en" : "en|zh-CN";
        string url = $"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(chunk)}&langpair={pair}";

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(6));

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");

        string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        return ParseMyMemoryResponse(json);
    }

    public static string ParseBingResponse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return string.Empty;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        JsonElement item = root;
        if (root.ValueKind == JsonValueKind.Array)
        {
            if (root.GetArrayLength() == 0)
                return string.Empty;
            item = root[0];
        }

        if (item.ValueKind == JsonValueKind.Object &&
            item.TryGetProperty("translations", out var translations) &&
            translations.ValueKind == JsonValueKind.Array &&
            translations.GetArrayLength() > 0 &&
            translations[0].TryGetProperty("text", out var textProp) &&
            textProp.ValueKind == JsonValueKind.String)
        {
            return textProp.GetString() ?? string.Empty;
        }

        return string.Empty;
    }

    public static string ParseGoogleClients5Response(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return string.Empty;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.ValueKind == JsonValueKind.String)
            return root.GetString() ?? string.Empty;

        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
        {
            var sb = new StringBuilder();
            foreach (var elem in root.EnumerateArray())
            {
                if (elem.ValueKind == JsonValueKind.String)
                {
                    sb.Append(elem.GetString());
                }
                else if (elem.ValueKind == JsonValueKind.Array && elem.GetArrayLength() > 0 && elem[0].ValueKind == JsonValueKind.String)
                {
                    sb.Append(elem[0].GetString());
                }
            }
            return sb.ToString();
        }

        return string.Empty;
    }

    public static string ParseMyMemoryResponse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return string.Empty;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("responseData", out var data) ||
            data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("translatedText", out var textProp) ||
            textProp.ValueKind != JsonValueKind.String)
        {
            return string.Empty;
        }

        string text = textProp.GetString() ?? string.Empty;
        if (text.StartsWith("MYMEMORY WARNING:", StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        return text;
    }

    public static string ParseOpenAiChatResponse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return string.Empty;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            return string.Empty;
        }

        var first = choices[0];
        if (first.TryGetProperty("message", out var msg) &&
            msg.ValueKind == JsonValueKind.Object &&
            msg.TryGetProperty("content", out var content) &&
            content.ValueKind == JsonValueKind.String)
        {
            return StripMarkdownCodeFence(content.GetString() ?? string.Empty).Trim();
        }

        return string.Empty;
    }

    private static string StripMarkdownCodeFence(string text)
    {
        string trimmed = text.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal) || !trimmed.EndsWith("```", StringComparison.Ordinal))
            return trimmed;

        int firstNewLine = trimmed.IndexOf('\n');
        if (firstNewLine < 0 || trimmed.Length <= firstNewLine + 4)
            return trimmed;

        return trimmed.Substring(firstNewLine + 1, trimmed.Length - firstNewLine - 4).Trim();
    }

    private static string BuildCacheKey(
        TranslationDirection direction,
        string trimmedText,
        bool useCustom,
        TranslationProviderConfig? cfg)
    {
        string providerTag = useCustom && cfg is not null
            ? $"custom:{cfg.ApiBaseUrl?.Trim()}|{cfg.ApiModel?.Trim()}"
            : "free";
        return $"{direction}|{providerTag}|{trimmedText}";
    }

    private bool TryGetCached(string key, out TranslationResult result)
    {
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(key, out var node))
            {
                _cacheOrder.Remove(node);
                _cacheOrder.AddFirst(node);
                var val = node.Value.Value;
                result = TranslationResult.Ok(val.SourceText, val.TranslatedText, val.Direction, val.ProviderName, fromCache: true);
                return true;
            }
        }

        result = default!;
        return false;
    }

    private void PutCached(string key, TranslationResult value)
    {
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(key, out var existing))
            {
                _cacheOrder.Remove(existing);
                existing.Value = new CacheEntry(key, value);
                _cacheOrder.AddFirst(existing);
                return;
            }

            var node = _cacheOrder.AddFirst(new CacheEntry(key, value));
            _cacheMap[key] = node;

            while (_cacheOrder.Count > MaxCacheEntries && _cacheOrder.Last is not null)
            {
                var last = _cacheOrder.Last;
                _cacheOrder.RemoveLast();
                _cacheMap.Remove(last.Value.Key);
            }
        }
    }

    private static string ShortError(Exception ex)
    {
        string msg = ex.Message;
        if (msg.Length > 60) msg = msg.Substring(0, 60) + "…";
        return msg;
    }

    public void Dispose()
    {
        if (!_ownsHttp) return;
        _http.Dispose();
        if (!ReferenceEquals(_bingHttp, _http))
            _bingHttp.Dispose();
    }
}
