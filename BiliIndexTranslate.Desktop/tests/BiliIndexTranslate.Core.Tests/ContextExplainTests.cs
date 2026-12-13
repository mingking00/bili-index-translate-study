using System.Text.Json;
using BiliIndexTranslate.Core.ContextExplain;
using BiliIndexTranslate.Core.Translation;
using Xunit;

namespace BiliIndexTranslate.Core.Tests;

public class ContextExplainTests
{
    private const string CanonicalParagraph =
        "The crew put off the launch when thick fog rolled in. They will try again at dawn.";

    private static ContextExplainRequest MakeRequest(
        ContextTargetSpan span,
        long selectionId = 101,
        long requestId = 202,
        ApiFormat format = ApiFormat.OpenAi,
        string model = "Index-Translate-9B",
        string baseUrl = "https://mock.example/v1",
        string targetCode = "zh-Hans",
        string targetName = "Simplified Chinese",
        string sourceLang = "auto",
        string? serviceConfigId = "cfg-primary",
        string? glossary = null)
        => new(
            selectionId,
            requestId,
            span,
            format,
            baseUrl,
            "sk-test-never-live",
            model,
            targetCode,
            targetName,
            sourceLang,
            UseRelay: false,
            RelayPrefix: "",
            ServiceConfigId: serviceConfigId,
            GlossaryText: glossary);

    private static string ChatCompletion(string contentJson)
        => JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new { message = new { content = contentJson }, finish_reason = "stop" },
            },
        });

    private sealed class ScriptedTransport : ITranslationTransport
    {
        private readonly Func<Uri, string, string, TimeSpan, CancellationToken, Task<TransportResponse>> _handler;
        public int Calls { get; private set; }
        public List<string> Bodies { get; } = [];

        public ScriptedTransport(Func<Uri, string, string, TimeSpan, CancellationToken, Task<TransportResponse>> handler)
            => _handler = handler;

        public Task<TransportResponse> PostJsonAsync(Uri url, string apiKey, string jsonBody, TimeSpan timeout, CancellationToken ct)
        {
            Calls++;
            Bodies.Add(jsonBody);
            return _handler(url, apiKey, jsonBody, timeout, ct);
        }
    }

    // ---- Extraction & UTF-16 validation ----

    [Fact]
    public void ExtractFromParagraph_CanonicalTwoSentenceSample_ExtractsExactFirstAndSecondSentences()
    {
        var first = ContextSentenceExtractor.ExtractFromParagraph(CanonicalParagraph, 9, 16);
        Assert.True(first.IsValid);
        Assert.NotNull(first.Span);
        Assert.Equal("The crew put off the launch when thick fog rolled in.", first.Span!.Sentence);
        Assert.Equal(53, first.Span.Sentence.Length);
        Assert.Equal("put off", first.Span.Target);
        Assert.Equal(9, first.Span.Start);
        Assert.Equal(16, first.Span.End);

        var secondStart = CanonicalParagraph.IndexOf("at dawn", StringComparison.Ordinal);
        var second = ContextSentenceExtractor.ExtractFromParagraph(CanonicalParagraph, secondStart, secondStart + "at dawn".Length);
        Assert.True(second.IsValid);
        Assert.NotNull(second.Span);
        Assert.Equal("They will try again at dawn.", second.Span!.Sentence);
        Assert.Equal("at dawn", second.Span.Target);
        Assert.Equal(20, second.Span.Start);
        Assert.Equal(27, second.Span.End);
    }

    [Fact]
    public void ExtractFromParagraph_HandlesAbbreviationsQuotesNewlinesAndEmojiUtf16Offsets()
    {
        const string abbrSentence = "On Jan. 12, Dr. Lin met Mr. Sato in the U.S. office before dawn.";
        var targetStart = abbrSentence.IndexOf("office", StringComparison.Ordinal);
        var abbr = ContextSentenceExtractor.ExtractFromParagraph(abbrSentence, targetStart, targetStart + 6);
        Assert.True(abbr.IsValid);
        Assert.Equal(abbrSentence, abbr.Span!.Sentence);
        Assert.Equal("office", abbr.Span.Target);

        // Surrogate-pair emoji (UTF-16 length 2) before target must preserve exact UTF-16 code-unit indices.
        const string emojiSentence = "🚇 Commuters stood on the cold platform waiting for a late express train.";
        var expressStart = emojiSentence.IndexOf("express", StringComparison.Ordinal);
        var emojiRes = ContextSentenceExtractor.ExtractFromParagraph(emojiSentence, expressStart, expressStart + "express".Length);
        Assert.True(emojiRes.IsValid);
        Assert.Equal(expressStart, emojiRes.Span!.Start);
        Assert.Equal("express", emojiRes.Span.Sentence[emojiRes.Span.Start..emojiRes.Span.End]);

        // Curly quotes and embedded single line break stay intact.
        const string multiline = "“Hold the line,” she said,\nchecking the meter carefully.";
        var meterStart = multiline.IndexOf("meter", StringComparison.Ordinal);
        var mlRes = ContextSentenceExtractor.ExtractFromParagraph(multiline, meterStart, meterStart + 5);
        Assert.True(mlRes.IsValid);
        Assert.Equal(multiline, mlRes.Span!.Sentence);
    }

    [Fact]
    public void ExtractFromParagraph_RejectsCrossSentenceAmbiguousAndOverLimitSelections()
    {
        // Crossing sentence boundary ("in. They").
        var crossStart = CanonicalParagraph.IndexOf("in. They", StringComparison.Ordinal);
        var cross = ContextSentenceExtractor.ExtractFromParagraph(CanonicalParagraph, crossStart, crossStart + "in. They".Length);
        Assert.False(cross.IsValid);
        Assert.Equal(ContextSelectionFailureReason.SpansMultipleSentences, cross.FailureReason);

        // Ambiguous phrase appearing twice -> forces manual selection.
        var dup = ContextSentenceExtractor.ExtractByPhraseInParagraph("We run tests before we run the server.", "run");
        Assert.False(dup.IsValid);
        Assert.Equal(ContextSelectionFailureReason.AmbiguousTargetInSelection, dup.FailureReason);

        // Over 40 UTF-16 target limit.
        var longTarget = new string('a', 41);
        var overTarget = ContextSentenceExtractor.ValidateSpan(longTarget + " in a sentence.", longTarget, 0, 41);
        Assert.False(overTarget.IsValid);
        Assert.Equal(ContextSelectionFailureReason.TargetTooLong, overTarget.FailureReason);

        // Over 400 UTF-16 sentence limit.
        var longSent = "Target " + new string('x', 400) + ".";
        var overSent = ContextSentenceExtractor.ValidateSpan(longSent, "Target", 0, 6);
        Assert.False(overSent.IsValid);
        Assert.Equal(ContextSelectionFailureReason.SentenceTooLong, overSent.FailureReason);

        // Whole sentence selected.
        var whole = ContextSentenceExtractor.ExtractFromParagraph("Short sentence.", 0, "Short sentence.".Length);
        Assert.False(whole.IsValid);
        Assert.Equal(ContextSelectionFailureReason.WholeSentenceSelected, whole.FailureReason);
    }

    // ---- Evidence validation ----

    [Fact]
    public void EvidenceValidator_KeepsUniqueNonOverlappingSpans_AndDropsMissingAmbiguousOrOverlapping()
    {
        var span = ContextSentenceExtractor.ExtractFromParagraph(CanonicalParagraph, 9, 16).Span!;
        var validation = ContextEvidenceValidator.Validate(
            span,
            [
                "the launch",          // valid
                "thick fog rolled in", // valid
                "not in sentence",     // missing -> DroppedNotFound
                "put off the",         // overlaps target [9,16) -> DroppedOverlapping
                new string('z', 81),   // > 80 chars -> DroppedInvalidLength
            ]);

        Assert.Equal(2, validation.ValidSpans.Count);
        Assert.Equal("the launch", validation.ValidSpans[0].Phrase);
        Assert.Equal("thick fog rolled in", validation.ValidSpans[1].Phrase);
        Assert.Single(validation.DroppedNotFound);
        Assert.Single(validation.DroppedOverlapping);
        Assert.Single(validation.DroppedInvalidLength);

        // Explicit duplicate exact-case evidence check.
        var dupSpan = new ContextTargetSpan("The blue lamp sat beside the blue door near the stairs.", "lamp", 9, 13);
        var dupVal = ContextEvidenceValidator.Validate(dupSpan, ["blue", "near the stairs"]);
        Assert.Single(dupVal.ValidSpans);
        Assert.Equal("near the stairs", dupVal.ValidSpans[0].Phrase);
        Assert.Equal(["blue"], dupVal.DroppedAmbiguous);
    }

    // ---- Protocol payload & model upgrade ----

    [Fact]
    public async Task ExplainAsync_NeverSendsInternalIdsUpstream_AndUpgrades2BModel()
    {
        var span = ContextSentenceExtractor.ExtractFromParagraph(CanonicalParagraph, 9, 16).Span!;
        var transport = new ScriptedTransport((_, _, _, _, _) =>
            Task.FromResult(new TransportResponse(
                200,
                ChatCompletion("""{"term":"put off","meaning":"推迟，延期","evidence":["the launch","thick fog rolled in"],"sourceLang":"en-US"}"""),
                "application/json")));
        var service = new ContextExplainService(transport);

        var req = MakeRequest(span, selectionId: 99887766, requestId: 55443322, model: "Index-Translate-2B");
        var res = await service.ExplainAsync(req, CancellationToken.None);

        Assert.Equal(99887766, res.SelectionId);
        Assert.Equal(55443322, res.RequestId);
        Assert.Equal("Index-Translate-9B", res.EffectiveModel);
        Assert.Equal("put off", res.Answer.Term);
        Assert.Equal("推迟，延期", res.Answer.Meaning);
        Assert.Equal(2, res.Answer.Evidence.Count);
        Assert.False(res.IsCached);

        Assert.Single(transport.Bodies);
        var body = transport.Bodies[0];
        Assert.DoesNotContain("99887766", body, StringComparison.Ordinal);
        Assert.DoesNotContain("55443322", body, StringComparison.Ordinal);
        Assert.DoesNotContain("selectionId", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("requestId", body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("【put off】", body, StringComparison.Ordinal);
        Assert.DoesNotContain("They will try again at dawn.", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeepRead_ZeroRequestsBeforeConfirm_AndDefaultPromptExcludesGlossarySentinel()
    {
        const string sentinel = "SYNTHETIC_GLOSSARY_SENTINEL_9911";
        var glossary = $"fog => {sentinel}\nlaunch => LAUNCH_SENTINEL_2233";
        var transport = new ScriptedTransport((_, _, _, _, _) =>
            Task.FromResult(new TransportResponse(
                200,
                ChatCompletion("""{"term":"put off","meaning":"推迟，延期","evidence":["the launch","thick fog rolled in"],"sourceLang":"en-US"}"""),
                "application/json")));
        var service = new ContextExplainService(transport);

        var controller = new DeepReadController();
        controller.Open(selectionId: 77, CanonicalParagraph);
        var putIdx = controller.Tokens.First(t => t.Text == "put").Index;
        var offIdx = controller.Tokens.First(t => t.Text == "off").Index;
        controller.SelectToken(putIdx, extendRange: false);
        controller.SelectToken(offIdx, extendRange: true);

        // Zero network requests before the user explicitly confirms send.
        Assert.Equal(DeepReadStage.PreviewReady, controller.Stage);
        Assert.Equal(0, transport.Calls);

        await controller.ConfirmExplainAsync(
            (selId, reqId, span) => MakeRequest(span, selId, reqId, glossary: glossary),
            (req, ct) => service.ExplainAsync(req, ct)!);

        Assert.Equal(1, transport.Calls);
        var defaultBody = transport.Bodies[0];
        Assert.Contains("【put off】", defaultBody, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, defaultBody, StringComparison.Ordinal);
        Assert.DoesNotContain("LAUNCH_SENTINEL_2233", defaultBody, StringComparison.Ordinal);
        Assert.DoesNotContain("术语参考", defaultBody, StringComparison.Ordinal);
        Assert.DoesNotContain("They will try again at dawn.", defaultBody, StringComparison.Ordinal);

        // Explicit opt-in includes matched glossary terms and uses a separate cache key.
        var optInReq = MakeRequest(controller.PendingSpan!, selectionId: 78, requestId: 2, glossary: glossary) with { IncludeGlossary = true };
        var optInRes = await service.ExplainAsync(optInReq, CancellationToken.None);
        Assert.False(optInRes.IsCached);
        Assert.Equal(2, transport.Calls);
        Assert.Contains(sentinel, transport.Bodies[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ApiFormat.Deeplx)]
    [InlineData(ApiFormat.Custom)]
    public async Task ExplainAsync_UnsupportedProtocol_FailsWithoutCallingTransport(ApiFormat unsupported)
    {
        var span = ContextSentenceExtractor.ExtractFromParagraph(CanonicalParagraph, 9, 16).Span!;
        var transport = new ScriptedTransport((_, _, _, _, _) => throw new InvalidOperationException("must not be called"));
        var service = new ContextExplainService(transport);

        Assert.False(ContextExplainService.IsProtocolSupported(unsupported));
        var ex = await Assert.ThrowsAsync<TranslationException>(() =>
            service.ExplainAsync(MakeRequest(span, format: unsupported), CancellationToken.None));
        Assert.Equal(TranslationErrorKind.Configuration, ex.Error.Kind);
        Assert.Equal(0, transport.Calls);
    }

    // ---- Cache isolation & no error caching ----

    [Fact]
    public async Task CacheKey_IsolatesBySentenceSpanLanguageModelConfigAndDoesNotCacheErrors()
    {
        var span1 = ContextSentenceExtractor.ExtractFromParagraph(CanonicalParagraph, 9, 16).Span!;
        var call = 0;
        var transport = new ScriptedTransport((_, _, _, _, _) =>
        {
            call++;
            if (call == 1)
                return Task.FromResult(new TransportResponse(400, """{"error":{"message":"bad"}}""", "application/json"));
            return Task.FromResult(new TransportResponse(
                200,
                ChatCompletion($$"""{"term":"put off","meaning":"推迟#{{call}}","evidence":["the launch"],"sourceLang":"en-US"}"""),
                "application/json"));
        });
        var service = new ContextExplainService(transport, retry: new HttpRetry(delay: (_, _) => Task.CompletedTask));

        // 1st call fails -> must NOT be cached.
        await Assert.ThrowsAsync<TranslationException>(() => service.ExplainAsync(MakeRequest(span1), CancellationToken.None));
        Assert.Equal(0, service.Cache.Count);

        // 2nd call succeeds -> cached.
        var ok1 = await service.ExplainAsync(MakeRequest(span1, selectionId: 1, requestId: 1), CancellationToken.None);
        Assert.False(ok1.IsCached);
        Assert.Equal(1, service.Cache.Count);

        // Same key with new selection/request IDs -> cache hit, 0 new upstream calls.
        var hit = await service.ExplainAsync(MakeRequest(span1, selectionId: 2, requestId: 9), CancellationToken.None);
        Assert.True(hit.IsCached);
        Assert.Equal(2, hit.SelectionId);
        Assert.Equal(9, hit.RequestId);
        Assert.Equal(ok1.Answer.Meaning, hit.Answer.Meaning);
        Assert.Equal(2, transport.Calls);

        // Different model -> cache miss.
        var diffModel = await service.ExplainAsync(MakeRequest(span1, model: "gpt-4o-mini"), CancellationToken.None);
        Assert.False(diffModel.IsCached);
        Assert.Equal(3, transport.Calls);

        // Different service config ID -> cache miss.
        var diffCfg = await service.ExplainAsync(MakeRequest(span1, serviceConfigId: "cfg-secondary"), CancellationToken.None);
        Assert.False(diffCfg.IsCached);
        Assert.Equal(4, transport.Calls);

        // Different target language -> cache miss.
        var diffLang = await service.ExplainAsync(MakeRequest(span1, targetCode: "ja", targetName: "Japanese"), CancellationToken.None);
        Assert.False(diffLang.IsCached);
        Assert.Equal(5, transport.Calls);
    }

    // ---- Deduplication, retry, cancellation, out-of-order stale drop ----

    [Fact]
    public async Task ExplainAsync_CoalescesConcurrentIdenticalClicks_IntoSingleLogicalRequest()
    {
        var span = ContextSentenceExtractor.ExtractFromParagraph(CanonicalParagraph, 9, 16).Span!;
        var gate = new TaskCompletionSource<TransportResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new ScriptedTransport((_, _, _, _, ct) => gate.Task.WaitAsync(ct));
        var service = new ContextExplainService(transport);

        var t1 = service.ExplainAsync(MakeRequest(span, selectionId: 10, requestId: 1), CancellationToken.None);
        var t2 = service.ExplainAsync(MakeRequest(span, selectionId: 10, requestId: 2), CancellationToken.None);

        gate.SetResult(new TransportResponse(
            200,
            ChatCompletion("""{"term":"put off","meaning":"推迟","evidence":["the launch"],"sourceLang":"en-US"}"""),
            "application/json"));

        var results = await Task.WhenAll(t1, t2);
        Assert.Equal(1, transport.Calls);
        Assert.Equal(1, results[0].RequestId);
        Assert.Equal(2, results[1].RequestId);
        Assert.Equal("推迟", results[0].Answer.Meaning);
        Assert.Equal("推迟", results[1].Answer.Meaning);
    }

    [Fact]
    public async Task ExplainAsync_RetriesTransient503_AndReportsRetryCount()
    {
        var span = ContextSentenceExtractor.ExtractFromParagraph(CanonicalParagraph, 9, 16).Span!;
        var attempt = 0;
        var transport = new ScriptedTransport((_, _, _, _, _) =>
        {
            attempt++;
            if (attempt == 1)
                return Task.FromResult(new TransportResponse(503, "busy", "text/plain"));
            return Task.FromResult(new TransportResponse(
                200,
                ChatCompletion("""{"term":"put off","meaning":"推迟","evidence":["the launch"],"sourceLang":"en-US"}"""),
                "application/json"));
        });
        var service = new ContextExplainService(transport, retry: new HttpRetry(delay: (_, _) => Task.CompletedTask));

        var res = await service.ExplainAsync(MakeRequest(span), CancellationToken.None);
        Assert.Equal(2, transport.Calls);
        Assert.Equal(1, res.Retries);
        Assert.Equal("推迟", res.Answer.Meaning);
    }

    [Fact]
    public async Task SessionCoordinator_DropsLateResponseWhenUserSwitchesTarget()
    {
        var firstSpan = ContextSentenceExtractor.ExtractFromParagraph(CanonicalParagraph, 9, 16).Span!;
        var secondIdx = CanonicalParagraph.IndexOf("at dawn", StringComparison.Ordinal);
        var secondSpan = ContextSentenceExtractor.ExtractFromParagraph(CanonicalParagraph, secondIdx, secondIdx + "at dawn".Length).Span!;

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<TransportResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        var transport = new ScriptedTransport(async (_, _, body, _, ct) =>
        {
            if (body.Contains("【put off】", StringComparison.Ordinal))
            {
                firstStarted.TrySetResult();
                // Simulate a late transport that ignores cancellation and resolves after the 2nd request already completed.
                return await releaseFirst.Task;
            }
            return new TransportResponse(
                200,
                ChatCompletion("""{"term":"at dawn","meaning":"在黎明时分","evidence":["try again"],"sourceLang":"en-US"}"""),
                "application/json");
        });

        using var coordinator = new ContextExplainSessionCoordinator(new ContextExplainService(transport));

        var firstTask = coordinator.ExplainActiveAsync(MakeRequest(firstSpan, selectionId: 1, requestId: 1));
        await firstStarted.Task;

        // User switches to "at dawn" in sentence 2 before first returns.
        var secondResult = await coordinator.ExplainActiveAsync(MakeRequest(secondSpan, selectionId: 1, requestId: 2));
        Assert.NotNull(secondResult);
        Assert.Equal("at dawn", secondResult!.Answer.Term);
        Assert.Equal("在黎明时分", secondResult.Answer.Meaning);

        // Now release the late first response -> coordinator MUST drop it (return null) rather than letting it win.
        releaseFirst.SetResult(new TransportResponse(
            200,
            ChatCompletion("""{"term":"put off","meaning":"推迟","evidence":["the launch"],"sourceLang":"en-US"}"""),
            "application/json"));

        var lateFirstResult = await firstTask;
        Assert.Null(lateFirstResult);
        Assert.Equal(2, coordinator.ActiveRequestId);
    }

    [Fact]
    public async Task SessionCoordinator_CancelActive_CancelsInFlightRequest()
    {
        var span = ContextSentenceExtractor.ExtractFromParagraph(CanonicalParagraph, 9, 16).Span!;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new ScriptedTransport(async (_, _, _, _, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new TransportResponse(200, "{}", "application/json");
        });

        using var coordinator = new ContextExplainSessionCoordinator(new ContextExplainService(transport));
        var task = coordinator.ExplainActiveAsync(MakeRequest(span, selectionId: 5, requestId: 1));
        await started.Task;

        coordinator.CancelActive();
        var result = await task;
        Assert.Null(result);
    }

    [Fact]
    public void OptionalBatch1BCorpus_ValidatesPositiveSpansAndNegativeOutcomes_WhenConfigured()
    {
        var path = Environment.GetEnvironmentVariable("BIT_B_CORPUS_PATH");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var arr = doc.RootElement;
        Assert.Equal(48, arr.GetArrayLength());

        var positive = 0;
        var reselect = 0;
        var hideEvidence = 0;

        foreach (var item in arr.EnumerateArray())
        {
            var id = item.GetProperty("id").GetString()!;
            var sentence = item.GetProperty("sentence").GetString()!;
            var target = item.GetProperty("target").GetString()!;
            var start = item.GetProperty("start").GetInt32();
            var end = item.GetProperty("end").GetInt32();
            var outcome = item.GetProperty("outcome").GetString()!;
            var evidence = item.GetProperty("evidence").EnumerateArray().Select(e => e.GetString()!).ToArray();

            var spanRes = ContextSentenceExtractor.ValidateSpan(sentence, target, start, end, allowWholeSentence: false);
            if (outcome == "explain")
            {
                Assert.True(spanRes.IsValid, $"{id} expected valid span, got {spanRes.FailureReason}: {spanRes.Detail}");
                var ev = ContextEvidenceValidator.Validate(spanRes.Span!, evidence);
                Assert.Equal(evidence.Length, ev.ValidSpans.Count);
                Assert.Empty(ev.DroppedNotFound);
                Assert.Empty(ev.DroppedAmbiguous);
                Assert.Empty(ev.DroppedOverlapping);
                positive++;
            }
            else if (outcome == "reselect")
            {
                Assert.False(spanRes.IsValid, $"{id} expected reselect failure");
                Assert.True(
                    spanRes.FailureReason is ContextSelectionFailureReason.OutOfBounds or ContextSelectionFailureReason.TargetMismatch,
                    $"{id} unexpected reason {spanRes.FailureReason}");
                reselect++;
            }
            else if (outcome == "hideEvidence")
            {
                Assert.True(spanRes.IsValid, $"{id} expected valid span for hideEvidence case");
                var ev = ContextEvidenceValidator.Validate(spanRes.Span!, evidence);
                Assert.True(
                    ev.DroppedNotFound.Count > 0 || ev.DroppedAmbiguous.Count > 0,
                    $"{id} expected dropped missing or ambiguous evidence");
                hideEvidence++;
            }
        }

        Assert.Equal(40, positive);
        Assert.Equal(4, reselect);
        Assert.Equal(4, hideEvidence);
    }
}
