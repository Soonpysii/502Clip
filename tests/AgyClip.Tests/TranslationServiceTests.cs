using System.Net;
using System.Net.Http;
using System.Text;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.Storage;
using System.IO;
using Xunit;

namespace AgyClip.Tests;

public sealed class TranslationServiceTests
{
    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<string> RequestedUrls { get; } = new();

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUrls.Add(request.RequestUri?.ToString() ?? string.Empty);
            return Task.FromResult(_responder(request));
        }
    }

    [Theory]
    [InlineData("你好世界", TranslationDirection.ZhToEn)]
    [InlineData("修复 API 超时", TranslationDirection.ZhToEn)]
    [InlineData("Hello 中 World", TranslationDirection.ZhToEn)]
    [InlineData("㐀", TranslationDirection.ZhToEn)] // CJK Extension A
    [InlineData("𠀀", TranslationDirection.ZhToEn)] // CJK Extension B (surrogate pair)
    [InlineData("Hello world, clipboard manager.", TranslationDirection.EnToZh)]
    [InlineData("AsyncWindowPositioning123", TranslationDirection.EnToZh)]
    [InlineData("12345 !@#", TranslationDirection.EnToZh)]
    [InlineData("", TranslationDirection.EnToZh)]
    [InlineData("   ", TranslationDirection.EnToZh)]
    public void ResolveAutoDirection_FollowsStrictChineseRule(string input, TranslationDirection expected)
    {
        Assert.Equal(expected, TranslationDirectionResolver.ResolveAutoDirection(input));
    }

    [Fact]
    public void Flip_TogglesDirection()
    {
        Assert.Equal(TranslationDirection.EnToZh, TranslationDirectionResolver.Flip(TranslationDirection.ZhToEn));
        Assert.Equal(TranslationDirection.ZhToEn, TranslationDirectionResolver.Flip(TranslationDirection.EnToZh));
    }

    [Fact]
    public void ParseBingResponse_SupportsArrayAndSingleObjectShapes()
    {
        const string arrJson = "[{\"translations\":[{\"text\":\"异步定位防死锁\",\"to\":\"zh-Hans\"}]}]";
        const string objJson = "{\"translations\":[{\"text\":\"Hello\",\"to\":\"en\"}]}";

        Assert.Equal("异步定位防死锁", TranslationService.ParseBingResponse(arrJson));
        Assert.Equal("Hello", TranslationService.ParseBingResponse(objJson));
        Assert.Equal(string.Empty, TranslationService.ParseBingResponse("{}"));
    }

    [Fact]
    public void ParseGoogleClients5Response_SupportsFlatNestedAndStringShapes()
    {
        Assert.Equal("你好世界", TranslationService.ParseGoogleClients5Response("[\"你好世界\"]"));
        Assert.Equal("你好，世界", TranslationService.ParseGoogleClients5Response("[[\"你好，\",\"Hello, \"],[\"世界\",\"world\"]]"));
        Assert.Equal("测试文本", TranslationService.ParseGoogleClients5Response("\"测试文本\""));
    }

    [Fact]
    public void ParseMyMemoryResponse_SkipsQuotaWarnings()
    {
        const string okJson = "{\"responseData\":{\"translatedText\":\"Lightweight clipboard\"}}";
        const string warnJson = "{\"responseData\":{\"translatedText\":\"MYMEMORY WARNING: YOU USED ALL AVAILABLE FREE TRANSLATIONS\"}}";

        Assert.Equal("Lightweight clipboard", TranslationService.ParseMyMemoryResponse(okJson));
        Assert.Equal(string.Empty, TranslationService.ParseMyMemoryResponse(warnJson));
    }

    [Fact]
    public void ParseOpenAiChatResponse_StripsMarkdownCodeFences()
    {
        const string plain = "{\"choices\":[{\"message\":{\"content\":\"Clean translation\"}}]}";
        const string fenced = "{\"choices\":[{\"message\":{\"content\":\"```text\\nFenced translation\\n```\"}}]}";

        Assert.Equal("Clean translation", TranslationService.ParseOpenAiChatResponse(plain));
        Assert.Equal("Fenced translation", TranslationService.ParseOpenAiChatResponse(fenced));
    }

    [Fact]
    public void SplitTextIntoChunks_PreservesParagraphsAndBoundsChunkSize()
    {
        var longPara = string.Join(" ", Enumerable.Repeat("clipboard", 30));
        var input = $"First line\n{longPara}\nLast line";
        var chunks = TranslationService.SplitTextIntoChunks(input, 80);

        Assert.True(chunks.Count >= 4);
        Assert.All(chunks, c => Assert.True(c.Length <= 80));
        Assert.StartsWith("First line", chunks[0]);
        Assert.EndsWith("Last line", chunks[chunks.Count - 1]);
    }

    [Fact]
    public void NormalizeChatCompletionsUrl_AppendsPathOnce()
    {
        Assert.Equal("https://api.deepseek.com/v1/chat/completions", TranslationService.NormalizeChatCompletionsUrl("https://api.deepseek.com/v1/"));
        Assert.Equal("https://api.openai.com/v1/chat/completions", TranslationService.NormalizeChatCompletionsUrl("https://api.openai.com/v1/chat/completions"));
    }

    [Fact]
    public async Task TranslateAsync_PrefersCustomApiAndCachesResult()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("/chat/completions"))
                return JsonResponse("{\"choices\":[{\"message\":{\"content\":\"Custom OK\"}}]}");
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        using var svc = new TranslationService(handler);
        var cfg = new TranslationProviderConfig
        {
            UseCustomApi = true,
            ApiBaseUrl = "https://api.example.com/v1",
            ApiModel = "demo-model",
            ApiKey = "sk-test"
        };

        var r1 = await svc.TranslateAsync("你好", TranslationDirection.ZhToEn, cfg);
        Assert.True(r1.Success);
        Assert.Equal("Custom AI", r1.ProviderName);
        Assert.Equal("Custom OK", r1.TranslatedText);
        Assert.False(r1.FromCache);
        Assert.Single(handler.RequestedUrls);

        var r2 = await svc.TranslateAsync("你好", TranslationDirection.ZhToEn, cfg);
        Assert.True(r2.Success);
        Assert.True(r2.FromCache);
        Assert.Equal("Custom OK", r2.TranslatedText);
        Assert.Single(handler.RequestedUrls); // Zero extra HTTP calls on cache hit
    }

    [Fact]
    public async Task TranslateAsync_FallsBackThroughCustom_Bing_Google_MyMemory()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("/chat/completions"))
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (url.Contains("cn.bing.com"))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (url.Contains("clients5.google.com"))
                return new HttpResponseMessage((HttpStatusCode)429);
            if (url.Contains("api.mymemory.translated.net"))
                return JsonResponse("{\"responseData\":{\"translatedText\":\"兜底译文成功\"}}");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var svc = new TranslationService(handler);
        var cfg = new TranslationProviderConfig
        {
            UseCustomApi = true,
            ApiBaseUrl = "https://api.example.com/v1",
            ApiModel = "demo-model",
            ApiKey = "sk-test"
        };

        var res = await svc.TranslateAsync("Fallback test", TranslationDirection.EnToZh, cfg);
        Assert.True(res.Success);
        Assert.Equal("MyMemory", res.ProviderName);
        Assert.Equal("兜底译文成功", res.TranslatedText);
        Assert.Contains(handler.RequestedUrls, u => u.Contains("/chat/completions"));
        Assert.Contains(handler.RequestedUrls, u => u.Contains("cn.bing.com"));
        Assert.Contains(handler.RequestedUrls, u => u.Contains("clients5.google.com"));
        Assert.Contains(handler.RequestedUrls, u => u.Contains("api.mymemory.translated.net"));
    }

    [Fact]
    public async Task TranslateAsync_UsesBingTokenCacheAcrossCalls()
    {
        int tokenFetches = 0;
        var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.StartsWith("https://cn.bing.com/translator", StringComparison.OrdinalIgnoreCase))
            {
                tokenFetches++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("var x; IG:\"IG123\"; var params_AbusePreventionHelper = [123456,\"TOK_ABC\",3600000];", Encoding.UTF8, "text/html")
                };
            }
            if (url.Contains("cn.bing.com/ttranslatev3"))
            {
                return JsonResponse("[{\"translations\":[{\"text\":\"Bing译文\"}]}]");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var svc = new TranslationService(handler);
        var r1 = await svc.TranslateAsync("First sentence", TranslationDirection.EnToZh);
        var r2 = await svc.TranslateAsync("Second sentence", TranslationDirection.EnToZh);

        Assert.True(r1.Success);
        Assert.True(r2.Success);
        Assert.Equal("Bing", r1.ProviderName);
        Assert.Equal("Bing译文", r2.TranslatedText);
        Assert.Equal(1, tokenFetches); // Cached token reused
    }

    [Fact]
    public void AppSettingsStore_PersistsTranslationSettings()
    {
        var tempDb = Path.Combine(Path.GetTempPath(), $"502clip_trans_{Guid.NewGuid():N}.db");
        try
        {
            using var repo = new SqliteClipRepository(tempDb);
            repo.Initialize();
            var store = new AppSettingsStore(repo);

            Assert.Equal(0x0001u, store.Current.TranslateHotkeyModifiers);
            Assert.Equal(0x44u, store.Current.TranslateHotkeyVirtualKey);
            Assert.True(store.Current.TranslateUseDoubleAlt);

            store.Update(s =>
            {
                s.TranslateUseDoubleAlt = false;
                s.TranslateHotkeyModifiers = 0x0002u;
                s.TranslateHotkeyVirtualKey = 0x51u;
                s.TranslationUseCustomApi = true;
                s.TranslationApiBaseUrl = "https://api.openai.com/v1";
                s.TranslationApiModel = "gpt-4o-mini";
                s.TranslationApiKey = "sk-persist";
            });

            var reloaded = new AppSettingsStore(repo);
            Assert.False(reloaded.Current.TranslateUseDoubleAlt);
            Assert.Equal(0x0002u, reloaded.Current.TranslateHotkeyModifiers);
            Assert.Equal(0x51u, reloaded.Current.TranslateHotkeyVirtualKey);
            Assert.True(reloaded.Current.TranslationUseCustomApi);
            Assert.Equal("https://api.openai.com/v1", reloaded.Current.TranslationApiBaseUrl);
            Assert.Equal("gpt-4o-mini", reloaded.Current.TranslationApiModel);
            Assert.Equal("sk-persist", reloaded.Current.TranslationApiKey);
            Assert.True(reloaded.Current.EnablePetSparkleEffect);
            Assert.True(reloaded.Current.EnableEdgeGlowEffect);

            store.Update(s =>
            {
                s.EnablePetSparkleEffect = false;
                s.EnableEdgeGlowEffect = false;
            });
            var reloadedEffects = new AppSettingsStore(repo);
            Assert.False(reloadedEffects.Current.EnablePetSparkleEffect);
            Assert.False(reloadedEffects.Current.EnableEdgeGlowEffect);

            store.Update(s => s.EnablePetSparkleEffect = true);
            var reloadedSplit = new AppSettingsStore(repo);
            Assert.True(reloadedSplit.Current.EnablePetSparkleEffect);
            Assert.False(reloadedSplit.Current.EnableEdgeGlowEffect);
        }
        finally
        {
            try { if (File.Exists(tempDb)) File.Delete(tempDb); } catch { }
            try { if (File.Exists(tempDb + "-wal")) File.Delete(tempDb + "-wal"); } catch { }
            try { if (File.Exists(tempDb + "-shm")) File.Delete(tempDb + "-shm"); } catch { }
        }
    }

    [Fact]
    public void TranslationHistoryService_PersistsCapsAt50DeduplicatesAndDeletes()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"502clip_trans_hist_{Guid.NewGuid():N}.json");
        try
        {
            var svc = new TranslationHistoryService(tempFile);
            for (int i = 1; i <= 55; i++)
                svc.Record($"source-{i}", $"target-{i}", TranslationDirection.EnToZh);

            var all = svc.GetAll();
            Assert.Equal(50, all.Count);
            Assert.Equal("source-55", all[0].SourceText);
            Assert.Equal("source-6", all[49].SourceText);

            // Deduplicate and promote to top with updated translation
            var promoted = svc.Record("source-20", "target-20-updated", TranslationDirection.EnToZh);
            Assert.NotNull(promoted);
            all = svc.GetAll();
            Assert.Equal(50, all.Count);
            Assert.Equal("source-20", all[0].SourceText);
            Assert.Equal("target-20-updated", all[0].TranslatedText);

            // Reload from disk and verify persistence
            var reloaded = new TranslationHistoryService(tempFile);
            Assert.Equal(50, reloaded.GetAll().Count);
            Assert.Equal("target-20-updated", reloaded.GetAll()[0].TranslatedText);

            // Remove single entry
            Assert.True(reloaded.Remove(reloaded.GetAll()[0].Id));
            Assert.Equal(49, reloaded.GetAll().Count);
            Assert.DoesNotContain(reloaded.GetAll(), e => e.SourceText == "source-20");

            // Clear persists empty list
            reloaded.Clear();
            Assert.Empty(new TranslationHistoryService(tempFile).GetAll());
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
            try { if (File.Exists(tempFile + ".tmp")) File.Delete(tempFile + ".tmp"); } catch { }
        }
    }

    [Fact]
    public void GripPetActivityBus_ApplyEffectPreferences_UpdatesIndependentFlagsAndRaisesEvent()
    {
        bool prevSparkle = AgyClip.Views.Controls.GripPetActivityBus.IsPetSparkleEnabled;
        bool prevGlow = AgyClip.Views.Controls.GripPetActivityBus.IsEdgeGlowEnabled;
        int notifyCount = 0;
        Action handler = () => notifyCount++;
        AgyClip.Views.Controls.GripPetActivityBus.EffectsPreferenceChanged += handler;
        try
        {
            AgyClip.Views.Controls.GripPetActivityBus.ApplyEffectPreferences(sparkleEnabled: false, edgeGlowEnabled: true);
            Assert.False(AgyClip.Views.Controls.GripPetActivityBus.IsPetSparkleEnabled);
            Assert.True(AgyClip.Views.Controls.GripPetActivityBus.IsEdgeGlowEnabled);

            AgyClip.Views.Controls.GripPetActivityBus.ApplyEffectPreferences(sparkleEnabled: true, edgeGlowEnabled: false);
            Assert.True(AgyClip.Views.Controls.GripPetActivityBus.IsPetSparkleEnabled);
            Assert.False(AgyClip.Views.Controls.GripPetActivityBus.IsEdgeGlowEnabled);
            Assert.Equal(2, notifyCount);
        }
        finally
        {
            AgyClip.Views.Controls.GripPetActivityBus.EffectsPreferenceChanged -= handler;
            AgyClip.Views.Controls.GripPetActivityBus.ApplyEffectPreferences(prevSparkle, prevGlow);
        }
    }

    [Fact]
    public void DoubleTapAltDetector_TriggersOnlyOnCleanRapidDoubleTap()
    {
        const uint LAlt = 0xA4;
        const uint RAlt = 0xA5;
        const uint Tab = 0x09;
        var det = new DoubleTapAltDetector();

        // Clean rapid double-tap Left Alt -> triggers on 2nd key-up
        Assert.False(det.ProcessKeyEvent(LAlt, true, 1000));
        Assert.False(det.ProcessKeyEvent(LAlt, false, 1080));
        Assert.False(det.ProcessKeyEvent(LAlt, true, 1220));
        Assert.True(det.ProcessKeyEvent(LAlt, false, 1300));

        // Cooldown prevents triple-tap from re-triggering immediately
        Assert.False(det.ProcessKeyEvent(LAlt, true, 1400));
        Assert.False(det.ProcessKeyEvent(LAlt, false, 1460));

        // Clean double-tap Right Alt after cooldown -> triggers
        Assert.False(det.ProcessKeyEvent(RAlt, true, 2000));
        Assert.False(det.ProcessKeyEvent(RAlt, false, 2070));
        Assert.False(det.ProcessKeyEvent(RAlt, true, 2200));
        Assert.True(det.ProcessKeyEvent(RAlt, false, 2270));

        // Alt+Tab chord must never trigger
        Assert.False(det.ProcessKeyEvent(LAlt, true, 3000));
        Assert.False(det.ProcessKeyEvent(Tab, true, 3050));
        Assert.False(det.ProcessKeyEvent(LAlt, false, 3100));
        Assert.False(det.ProcessKeyEvent(LAlt, true, 3200));
        Assert.False(det.ProcessKeyEvent(LAlt, false, 3250));

        // Long hold (> 350ms) does not count as tap
        Assert.False(det.ProcessKeyEvent(LAlt, true, 4000));
        Assert.False(det.ProcessKeyEvent(LAlt, false, 4500));
        Assert.False(det.ProcessKeyEvent(LAlt, true, 4600));
        Assert.False(det.ProcessKeyEvent(LAlt, false, 4660));

        // Slow gap (> 420ms) does not trigger
        Assert.False(det.ProcessKeyEvent(LAlt, true, 6000));
        Assert.False(det.ProcessKeyEvent(LAlt, false, 6080));
        Assert.False(det.ProcessKeyEvent(LAlt, true, 6700));
        Assert.False(det.ProcessKeyEvent(LAlt, false, 6760));
    }

    [Theory]
    [InlineData("  整整\u00A0722\u00A0篇  ", "整整 722 篇")]
    [InlineData("First line\r\nSecond\u00A0line", "First line\r\nSecond line")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   \t\r\n  ", null)]
    [InlineData("\u00A0\u00A0", null)]
    public void NormalizeCapturedSelection_ReplacesNbspAndTrimsEmpty(string? raw, string? expected)
    {
        Assert.Equal(expected, Win32SelectionReader.NormalizeCapturedSelection(raw));
    }

    [Theory]
    [InlineData("Chrome_WidgetWin_1", true)]
    [InlineData("MozillaWindowClass", true)]
    [InlineData("OpusApp", true)]
    [InlineData("WindowsForms10.Window.8.app.0.13965fa_r6_ad1", false)]
    [InlineData("WeChatMainWndForPC", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SupportsDocumentUia_FiltersToDocumentCapableWindowClasses(string? className, bool expected)
    {
        Assert.Equal(expected, Win32SelectionReader.SupportsDocumentUia(className));
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };
}
