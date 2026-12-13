using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using BiliIndexTranslate.Core.ContextExplain;
using BiliIndexTranslate.Core.Translation;
using Xunit;

namespace BiliIndexTranslate.Core.Tests;

/// <summary>
/// Regression tests for R1 Context Explain v1 failure responses, HTTP retry &amp; cache-safety contracts,
/// concurrent request deduplication and cancellation semantics, out-of-order rapid target switching,
/// and internal correlation/credential isolation. Uses fake <see cref="ITranslationTransport"/> only.
/// </summary>
public sealed class ContextExplainFailureTests
{
    private const string CanonicalParagraph =
        "The crew put off the launch when thick fog rolled in. They will try again at dawn.";

    private static readonly TimeSpan TestWaitTimeout = TimeSpan.FromSeconds(5);

    private static ContextTargetSpan PutOffSpan()
        => ContextSentenceExtractor.ExtractFromParagraph(CanonicalParagraph, 9, 16).Span!;

    private static ContextTargetSpan TheLaunchSpan()
    {
        var start = CanonicalParagraph.IndexOf("the launch", StringComparison.Ordinal);
        return ContextSentenceExtractor.ExtractFromParagraph(CanonicalParagraph, start, start + "the launch".Length).Span!;
    }

    private static ContextTargetSpan AtDawnSpan()
    {
        var start = CanonicalParagraph.IndexOf("at dawn", StringComparison.Ordinal);
        return ContextSentenceExtractor.ExtractFromParagraph(CanonicalParagraph, start, start + "at dawn".Length).Span!;
    }

    private static ContextExplainRequest MakeRequest(
        ContextTargetSpan span,
        long selectionId = 101,
        long requestId = 202,
        string apiKey = "sk-test-never-live",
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
            apiKey,
            model,
            targetCode,
            targetName,
            sourceLang,
            UseRelay: false,
            RelayPrefix: string.Empty,
            ServiceConfigId: serviceConfigId,
            GlossaryText: glossary);

    private static string ChatCompletion(string contentJson, string finishReason = "stop")
        => JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new { message = new { content = contentJson }, finish_reason = finishReason },
            },
        });

    private static TransportResponse ValidPutOffResponse()
        => new(
            200,
            ChatCompletion("""{"term":"put off","meaning":"推迟，延期","evidence":["the launch","thick fog rolled in"],"sourceLang":"en-US"}"""),
            "application/json");

    private sealed class FakeTransport : ITranslationTransport
    {
        private readonly Func<Uri, string, string, TimeSpan, CancellationToken, Task<TransportResponse>> _handler;
        private int _calls;

        public FakeTransport(Func<Uri, string, string, TimeSpan, CancellationToken, Task<TransportResponse>> handler)
            => _handler = handler;

        public int Calls => Volatile.Read(ref _calls);
        public ConcurrentQueue<string> Bodies { get; } = new();
        public ConcurrentQueue<string> ApiKeys { get; } = new();

        public Task<TransportResponse> PostJsonAsync(Uri url, string apiKey, string jsonBody, TimeSpan timeout, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            Bodies.Enqueue(jsonBody);
            ApiKeys.Enqueue(apiKey);
            return _handler(url, apiKey, jsonBody, timeout, ct);
        }
    }

    // ---- 1. Malformed & degenerate responses ----

    [Theory]
    [InlineData("")]
    [InlineData("   \r\n\t  ")]
    public async Task ExplainAsync_EmptyBody_ThrowsEmptyResultAndDoesNotCache(string emptyBody)
    {
        var transport = new FakeTransport((_, _, _, _, _) =>
            Task.FromResult(new TransportResponse(200, emptyBody, "application/json")));
        var service = new ContextExplainService(transport, retry: new HttpRetry(delay: (_, _) => Task.CompletedTask));

        var ex = await Assert.ThrowsAsync<TranslationException>(() =>
            service.ExplainAsync(MakeRequest(PutOffSpan()), CancellationToken.None));

        Assert.Equal(TranslationErrorKind.EmptyResult, ex.Error.Kind);
        Assert.Equal(200, ex.Error.StatusCode);
        Assert.Equal(1, transport.Calls);
        Assert.Equal(0, service.Cache.Count);
    }

    [Theory]
    [InlineData("<html>502 Bad Gateway</html>")]
    [InlineData("<!DOCTYPE html><html><head><title>Proxy Error</title></head><body>502 Bad Gateway</body></html>")]
    public async Task ExplainAsync_HtmlProxyPageOn200_ThrowsInvalidResponseAndDoesNotCache(string htmlBody)
    {
        var transport = new FakeTransport((_, _, _, _, _) =>
            Task.FromResult(new TransportResponse(200, htmlBody, "text/html")));
        var service = new ContextExplainService(transport, retry: new HttpRetry(delay: (_, _) => Task.CompletedTask));

        var ex = await Assert.ThrowsAsync<TranslationException>(() =>
            service.ExplainAsync(MakeRequest(PutOffSpan()), CancellationToken.None));

        Assert.Equal(TranslationErrorKind.InvalidResponse, ex.Error.Kind);
        Assert.Equal(200, ex.Error.StatusCode);
        Assert.Equal(1, transport.Calls);
        Assert.Equal(0, service.Cache.Count);
    }

    public static TheoryData<string> TruncatedJsonPayloads() =>
    [
        // Truncated outer OpenAI chat completion envelope.
        "{\"choices\":[{\"message\":{\"content\":\"{\\\"term\\\":\\\"put off\\\"",
        // Valid envelope, truncated inner JSON mid-object.
        ChatCompletion("""{"term":"put off","meaning":"推迟"""),
        // Valid envelope, truncated inner JSON mid-array.
        ChatCompletion("""{"term":"put off","meaning":"推迟","evidence":["the lau"""),
        // Valid envelope flagged as truncated by finish_reason="length".
        ChatCompletion("""{"term":"put off","meaning":"推迟","evidence":["the launch"],"sourceLang":"en-US"}""", finishReason: "length"),
    ];

    [Theory]
    [MemberData(nameof(TruncatedJsonPayloads))]
    public async Task ExplainAsync_TruncatedJson_ThrowsInvalidResponseAndDoesNotCache(string rawResponseBody)
    {
        var transport = new FakeTransport((_, _, _, _, _) =>
            Task.FromResult(new TransportResponse(200, rawResponseBody, "application/json")));
        var service = new ContextExplainService(transport, retry: new HttpRetry(delay: (_, _) => Task.CompletedTask));

        var ex = await Assert.ThrowsAsync<TranslationException>(() =>
            service.ExplainAsync(MakeRequest(PutOffSpan()), CancellationToken.None));

        Assert.Equal(TranslationErrorKind.InvalidResponse, ex.Error.Kind);
        Assert.Equal(1, transport.Calls);
        Assert.Equal(0, service.Cache.Count);
    }

    public static TheoryData<string> MissingMeaningPayloads() =>
    [
        """{"term":"put off","evidence":["the launch"],"sourceLang":"en-US"}""",
        """{"term":"put off","meaning":"","evidence":["the launch"],"sourceLang":"en-US"}""",
        """{"term":"put off","meaning":"   \t ","evidence":["the launch"],"sourceLang":"en-US"}""",
        """{"term":"put off","meaning":null,"evidence":["the launch"],"sourceLang":"en-US"}""",
        """{"cards":[{"term":"put off","evidence":["the launch"]}]}""",
    ];

    [Theory]
    [MemberData(nameof(MissingMeaningPayloads))]
    public async Task ExplainAsync_JsonMissingMeaning_ThrowsInvalidResponseAndDoesNotCache(string contentJson)
    {
        var transport = new FakeTransport((_, _, _, _, _) =>
            Task.FromResult(new TransportResponse(200, ChatCompletion(contentJson), "application/json")));
        var service = new ContextExplainService(transport, retry: new HttpRetry(delay: (_, _) => Task.CompletedTask));

        var ex = await Assert.ThrowsAsync<TranslationException>(() =>
            service.ExplainAsync(MakeRequest(PutOffSpan()), CancellationToken.None));

        Assert.Equal(TranslationErrorKind.InvalidResponse, ex.Error.Kind);
        Assert.Equal(1, transport.Calls);
        Assert.Equal(0, service.Cache.Count);
    }

    [Theory]
    [InlineData("<think>Let me analyze 'put off' in this sentence carefully...")]
    [InlineData("""<think>Drafting JSON: {"term":"put off","meaning":"推迟","evidence":["the launch"]}""")]
    public async Task ExplainAsync_UnclosedThinkBlock_ThrowsEmptyResultAndDoesNotCache(string unclosedThinkContent)
    {
        var transport = new FakeTransport((_, _, _, _, _) =>
            Task.FromResult(new TransportResponse(200, ChatCompletion(unclosedThinkContent), "application/json")));
        var service = new ContextExplainService(transport, retry: new HttpRetry(delay: (_, _) => Task.CompletedTask));

        var ex = await Assert.ThrowsAsync<TranslationException>(() =>
            service.ExplainAsync(MakeRequest(PutOffSpan()), CancellationToken.None));

        Assert.Equal(TranslationErrorKind.EmptyResult, ex.Error.Kind);
        Assert.Equal(1, transport.Calls);
        Assert.Equal(0, service.Cache.Count);
    }

    [Fact]
    public async Task ExplainAsync_AllEvidenceFailsVerbatimMatch_ReturnsMeaningWithEmptyValidSpansPerD09()
    {
        const string contentJson = """
            {
              "term": "put off",
              "meaning": "推迟，延期",
              "evidence": ["delayed the flight", "heavy mist", "THE LAUNCH"],
              "sourceLang": "en-US"
            }
            """;

        var transport = new FakeTransport((_, _, _, _, _) =>
            Task.FromResult(new TransportResponse(200, ChatCompletion(contentJson), "application/json")));
        var service = new ContextExplainService(transport);

        var result = await service.ExplainAsync(MakeRequest(PutOffSpan()), CancellationToken.None);

        Assert.Equal("put off", result.Answer.Term);
        Assert.Equal("推迟，延期", result.Answer.Meaning);
        Assert.Empty(result.Answer.Evidence);
        Assert.Empty(result.EvidenceValidation.ValidSpans);
        Assert.Equal(["delayed the flight", "heavy mist", "THE LAUNCH"], result.EvidenceValidation.DroppedNotFound);
        Assert.Empty(result.EvidenceValidation.DroppedAmbiguous);
        Assert.Empty(result.EvidenceValidation.DroppedOverlapping);
        Assert.Empty(result.EvidenceValidation.DroppedInvalidLength);
        Assert.False(result.IsCached);
        Assert.Equal(1, service.Cache.Count);

        // Cached degraded D09 result preserves meaning and empty evidence highlights without re-calling transport.
        var cached = await service.ExplainAsync(MakeRequest(PutOffSpan(), requestId: 203), CancellationToken.None);
        Assert.True(cached.IsCached);
        Assert.Equal("推迟，延期", cached.Answer.Meaning);
        Assert.Empty(cached.EvidenceValidation.ValidSpans);
        Assert.Equal(3, cached.EvidenceValidation.DroppedNotFound.Count);
        Assert.Equal(1, transport.Calls);
    }

    // ---- 2. HTTP retry & cache-safety contract ----

    [Fact]
    public async Task ExplainAsync_Http429WithRetryAfterSeconds_RetriesAfterHonoredDelayAndSucceeds()
    {
        var delays = new List<TimeSpan>();
        var attempt = 0;
        var transport = new FakeTransport((_, _, _, _, _) =>
        {
            var n = Interlocked.Increment(ref attempt);
            return Task.FromResult(n == 1
                ? new TransportResponse(429, """{"error":{"message":"rate limited"}}""", "application/json", RetryAfter: "1.5")
                : ValidPutOffResponse());
        });

        var retry = new HttpRetry(delay: (d, _) =>
        {
            delays.Add(d);
            return Task.CompletedTask;
        });
        var service = new ContextExplainService(transport, retry: retry);

        var result = await service.ExplainAsync(MakeRequest(PutOffSpan()), CancellationToken.None);

        Assert.Equal(2, transport.Calls);
        Assert.Equal(1, result.Retries);
        Assert.Single(delays);
        Assert.Equal(TimeSpan.FromSeconds(1.5), delays[0]);
        Assert.Equal("推迟，延期", result.Answer.Meaning);
        Assert.Equal(1, service.Cache.Count);
    }

    [Fact]
    public async Task ExplainAsync_Http429WithRetryAfterHttpDate_RetriesAfterComputedDelayAndSucceeds()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var retryAtHeader = fixedNow.AddSeconds(3).ToString("R", CultureInfo.InvariantCulture);
        var delays = new List<TimeSpan>();
        var attempt = 0;
        var transport = new FakeTransport((_, _, _, _, _) =>
        {
            var n = Interlocked.Increment(ref attempt);
            return Task.FromResult(n == 1
                ? new TransportResponse(429, "rate limited", "text/plain", RetryAfter: retryAtHeader)
                : ValidPutOffResponse());
        });

        var retry = new HttpRetry(
            delay: (d, _) =>
            {
                delays.Add(d);
                return Task.CompletedTask;
            },
            now: () => fixedNow);
        var service = new ContextExplainService(transport, retry: retry);

        var result = await service.ExplainAsync(MakeRequest(PutOffSpan()), CancellationToken.None);

        Assert.Equal(2, transport.Calls);
        Assert.Equal(1, result.Retries);
        Assert.Single(delays);
        Assert.Equal(TimeSpan.FromSeconds(3), delays[0]);
        Assert.Equal("推迟，延期", result.Answer.Meaning);
        Assert.Equal(1, service.Cache.Count);
    }

    [Fact]
    public async Task ExplainAsync_Http429WithRetryAfterExceedingMaxDelay_DoesNotRetryAndDoesNotCache()
    {
        var delays = new List<TimeSpan>();
        var transport = new FakeTransport((_, _, _, _, _) =>
            Task.FromResult(new TransportResponse(429, "slow down", "text/plain", RetryAfter: "60")));
        var retry = new HttpRetry(delay: (d, _) =>
        {
            delays.Add(d);
            return Task.CompletedTask;
        });
        var service = new ContextExplainService(transport, retry: retry);

        var ex = await Assert.ThrowsAsync<TranslationException>(() =>
            service.ExplainAsync(MakeRequest(PutOffSpan()), CancellationToken.None));

        Assert.Equal(TranslationErrorKind.Http, ex.Error.Kind);
        Assert.Equal(429, ex.Error.StatusCode);
        Assert.Equal(0, ex.Error.Retries);
        Assert.Equal(1, transport.Calls);
        Assert.Empty(delays);
        Assert.Equal(0, service.Cache.Count);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task ExplainAsync_Transient5xx_RetriesAndRecovers(int statusCode)
    {
        var delays = new List<TimeSpan>();
        var attempt = 0;
        var transport = new FakeTransport((_, _, _, _, _) =>
        {
            var n = Interlocked.Increment(ref attempt);
            return Task.FromResult(n <= 2
                ? new TransportResponse(statusCode, $"<html>{statusCode} Gateway Error</html>", "text/html")
                : ValidPutOffResponse());
        });
        var retry = new HttpRetry(
            delay: (d, _) =>
            {
                delays.Add(d);
                return Task.CompletedTask;
            },
            random: () => 0.5);
        var service = new ContextExplainService(transport, retry: retry);

        var result = await service.ExplainAsync(MakeRequest(PutOffSpan()), CancellationToken.None);

        Assert.Equal(3, transport.Calls);
        Assert.Equal(2, result.Retries);
        Assert.Equal(2, delays.Count);
        Assert.Equal("推迟，延期", result.Answer.Meaning);
        Assert.Equal(1, service.Cache.Count);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task ExplainAsync_Persistent5xx_ExhaustsRetriesAndDoesNotCacheFailure(int statusCode)
    {
        var shouldFail = true;
        var delays = new List<TimeSpan>();
        var transport = new FakeTransport((_, _, _, _, _) =>
            Task.FromResult(shouldFail
                ? new TransportResponse(statusCode, $"upstream {statusCode}", "text/plain")
                : ValidPutOffResponse()));
        var retry = new HttpRetry(
            delay: (d, _) =>
            {
                delays.Add(d);
                return Task.CompletedTask;
            },
            random: () => 0.5);
        var service = new ContextExplainService(transport, retry: retry);

        var ex = await Assert.ThrowsAsync<TranslationException>(() =>
            service.ExplainAsync(MakeRequest(PutOffSpan()), CancellationToken.None));

        Assert.Equal(TranslationErrorKind.Http, ex.Error.Kind);
        Assert.Equal(statusCode, ex.Error.StatusCode);
        Assert.Equal(HttpRetry.MaxRetries, ex.Error.Retries);
        Assert.Equal(1 + HttpRetry.MaxRetries, transport.Calls);
        Assert.Equal(HttpRetry.MaxRetries, delays.Count);
        Assert.Equal(0, service.Cache.Count);

        // Once upstream recovers, the same key MUST call transport again (proving failure was never cached).
        shouldFail = false;
        var recovered = await service.ExplainAsync(MakeRequest(PutOffSpan(), requestId: 203), CancellationToken.None);
        Assert.False(recovered.IsCached);
        Assert.Equal("推迟，延期", recovered.Answer.Meaning);
        Assert.Equal(1 + HttpRetry.MaxRetries + 1, transport.Calls);
        Assert.Equal(1, service.Cache.Count);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    public async Task ExplainAsync_ClientErrors400_401_403_ZeroRetriesAndNeverCached(int statusCode)
    {
        var shouldFail = true;
        var delays = new List<TimeSpan>();
        var transport = new FakeTransport((_, _, _, _, _) =>
            Task.FromResult(shouldFail
                ? new TransportResponse(statusCode, JsonSerializer.Serialize(new { error = new { message = $"client error {statusCode}" } }), "application/json")
                : ValidPutOffResponse()));
        var retry = new HttpRetry(delay: (d, _) =>
        {
            delays.Add(d);
            return Task.CompletedTask;
        });
        var service = new ContextExplainService(transport, retry: retry);

        var ex = await Assert.ThrowsAsync<TranslationException>(() =>
            service.ExplainAsync(MakeRequest(PutOffSpan()), CancellationToken.None));

        Assert.Equal(TranslationErrorKind.Http, ex.Error.Kind);
        Assert.Equal(statusCode, ex.Error.StatusCode);
        Assert.Equal(0, ex.Error.Retries);
        Assert.Equal(1, transport.Calls);
        Assert.Empty(delays);
        Assert.Equal(0, service.Cache.Count);

        // Subsequent request after credentials/payload fix must hit transport fresh.
        shouldFail = false;
        var recovered = await service.ExplainAsync(MakeRequest(PutOffSpan(), requestId: 204), CancellationToken.None);
        Assert.False(recovered.IsCached);
        Assert.Equal("推迟，延期", recovered.Answer.Meaning);
        Assert.Equal(2, transport.Calls);
        Assert.Equal(1, service.Cache.Count);
    }

    // ---- 3. Concurrent deduplication & cancellation semantics ----

    [Fact]
    public async Task ExplainAsync_ThreeConcurrentIdenticalClicks_ProduceSingleTransportCall()
    {
        var span = PutOffSpan();
        var transportStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<TransportResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeTransport((_, _, _, _, ct) =>
        {
            transportStarted.TrySetResult();
            return gate.Task.WaitAsync(ct);
        });
        var service = new ContextExplainService(transport);

        var t1 = service.ExplainAsync(MakeRequest(span, selectionId: 50, requestId: 1), CancellationToken.None);
        var t2 = service.ExplainAsync(MakeRequest(span, selectionId: 50, requestId: 2), CancellationToken.None);
        var t3 = service.ExplainAsync(MakeRequest(span, selectionId: 50, requestId: 3), CancellationToken.None);

        await transportStarted.Task.WaitAsync(TestWaitTimeout);
        Assert.Equal(1, transport.Calls);

        gate.SetResult(ValidPutOffResponse());
        var results = await Task.WhenAll(t1, t2, t3).WaitAsync(TestWaitTimeout);

        Assert.Equal(1, transport.Calls);
        Assert.Equal(1, service.Cache.Count);
        Assert.Equal(1, results[0].RequestId);
        Assert.Equal(2, results[1].RequestId);
        Assert.Equal(3, results[2].RequestId);
        Assert.All(results, r => Assert.Equal("推迟，延期", r.Answer.Meaning));
    }

    [Fact]
    public async Task ExplainAsync_CancellingOneOfThreeWaiters_OnlyCancelsThatWaiterWhileOthersSucceed()
    {
        var span = PutOffSpan();
        var transportStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<TransportResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transportTokenCanceled = 0;

        var transport = new FakeTransport((_, _, _, _, ct) =>
        {
            ct.Register(() => Interlocked.Exchange(ref transportTokenCanceled, 1));
            transportStarted.TrySetResult();
            return gate.Task.WaitAsync(ct);
        });
        var service = new ContextExplainService(transport);

        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource();
        using var cts3 = new CancellationTokenSource();

        var t1 = service.ExplainAsync(MakeRequest(span, selectionId: 60, requestId: 1), cts1.Token);
        var t2 = service.ExplainAsync(MakeRequest(span, selectionId: 60, requestId: 2), cts2.Token);
        var t3 = service.ExplainAsync(MakeRequest(span, selectionId: 60, requestId: 3), cts3.Token);

        await transportStarted.Task.WaitAsync(TestWaitTimeout);
        Assert.Equal(1, transport.Calls);

        // Cancel only waiter 1.
        await cts1.CancelAsync();
        var cancelledEx = await Assert.ThrowsAsync<TranslationException>(() => t1).WaitAsync(TestWaitTimeout);
        Assert.Equal(TranslationErrorKind.Cancelled, cancelledEx.Error.Kind);

        // Underlying transport token must still be active for waiters 2 and 3.
        Assert.Equal(0, Volatile.Read(ref transportTokenCanceled));

        gate.SetResult(ValidPutOffResponse());
        var remaining = await Task.WhenAll(t2, t3).WaitAsync(TestWaitTimeout);

        Assert.Equal(1, transport.Calls);
        Assert.Equal(0, Volatile.Read(ref transportTokenCanceled));
        Assert.Equal(2, remaining[0].RequestId);
        Assert.Equal(3, remaining[1].RequestId);
        Assert.All(remaining, r => Assert.Equal("推迟，延期", r.Answer.Meaning));
        Assert.Equal(1, service.Cache.Count);
    }

    [Fact]
    public async Task ExplainAsync_CancellingAllThreeWaiters_CancelsUnderlyingTransportToken()
    {
        var span = PutOffSpan();
        var transportStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transportCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<TransportResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        var transport = new FakeTransport((_, _, _, _, ct) =>
        {
            ct.Register(() => transportCanceled.TrySetResult());
            transportStarted.TrySetResult();
            return gate.Task.WaitAsync(ct);
        });
        var service = new ContextExplainService(transport);

        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource();
        using var cts3 = new CancellationTokenSource();

        var t1 = service.ExplainAsync(MakeRequest(span, selectionId: 70, requestId: 1), cts1.Token);
        var t2 = service.ExplainAsync(MakeRequest(span, selectionId: 70, requestId: 2), cts2.Token);
        var t3 = service.ExplainAsync(MakeRequest(span, selectionId: 70, requestId: 3), cts3.Token);

        await transportStarted.Task.WaitAsync(TestWaitTimeout);
        Assert.Equal(1, transport.Calls);

        await cts1.CancelAsync();
        var ex1 = await Assert.ThrowsAsync<TranslationException>(() => t1).WaitAsync(TestWaitTimeout);
        Assert.Equal(TranslationErrorKind.Cancelled, ex1.Error.Kind);
        Assert.False(transportCanceled.Task.IsCompleted);

        await cts2.CancelAsync();
        var ex2 = await Assert.ThrowsAsync<TranslationException>(() => t2).WaitAsync(TestWaitTimeout);
        Assert.Equal(TranslationErrorKind.Cancelled, ex2.Error.Kind);
        Assert.False(transportCanceled.Task.IsCompleted);

        // Cancelling the final (3rd) waiter must cancel the underlying transport token.
        await cts3.CancelAsync();
        var ex3 = await Assert.ThrowsAsync<TranslationException>(() => t3).WaitAsync(TestWaitTimeout);
        Assert.Equal(TranslationErrorKind.Cancelled, ex3.Error.Kind);

        await transportCanceled.Task.WaitAsync(TestWaitTimeout);
        Assert.Equal(1, transport.Calls);
        Assert.Equal(0, service.Cache.Count);
    }

    // ---- 4. Rapid 3-target switch with out-of-order late responses ----

    [Fact]
    public async Task SessionCoordinator_RapidThreeTargetSwitch_OutOfOrderLateResponses_OnlyLastTargetResolves()
    {
        var putOff = PutOffSpan();
        var theLaunch = TheLaunchSpan();
        var atDawn = AtDawnSpan();

        var putOffStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var theLaunchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePutOff = new TaskCompletionSource<TransportResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTheLaunch = new TaskCompletionSource<TransportResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        var transport = new FakeTransport(async (_, _, body, _, _) =>
        {
            // Simulate upstream responses arriving late and out-of-order (ignoring cancellation after dispatch).
            if (body.Contains("【put off】", StringComparison.Ordinal))
            {
                putOffStarted.TrySetResult();
                return await releasePutOff.Task.ConfigureAwait(false);
            }

            if (body.Contains("【the launch】", StringComparison.Ordinal))
            {
                theLaunchStarted.TrySetResult();
                return await releaseTheLaunch.Task.ConfigureAwait(false);
            }

            Assert.Contains("【at dawn】", body, StringComparison.Ordinal);
            return new TransportResponse(
                200,
                ChatCompletion("""{"term":"at dawn","meaning":"在黎明时分","evidence":["try again"],"sourceLang":"en-US"}"""),
                "application/json");
        });

        using var coordinator = new ContextExplainSessionCoordinator(new ContextExplainService(transport));

        var task1 = coordinator.ExplainActiveAsync(MakeRequest(putOff, selectionId: 90, requestId: 1));
        await putOffStarted.Task.WaitAsync(TestWaitTimeout);

        var task2 = coordinator.ExplainActiveAsync(MakeRequest(theLaunch, selectionId: 90, requestId: 2));
        await theLaunchStarted.Task.WaitAsync(TestWaitTimeout);

        var result3 = await coordinator.ExplainActiveAsync(MakeRequest(atDawn, selectionId: 90, requestId: 3)).WaitAsync(TestWaitTimeout);
        Assert.NotNull(result3);
        Assert.Equal(3, result3!.RequestId);
        Assert.Equal("at dawn", result3.Answer.Term);
        Assert.Equal("在黎明时分", result3.Answer.Meaning);
        Assert.Equal(3, coordinator.ActiveRequestId);
        Assert.Equal(90, coordinator.ActiveSelectionId);

        // Release target 2 ("the launch") first, then target 1 ("put off") — both out-of-order and late.
        releaseTheLaunch.SetResult(new TransportResponse(
            200,
            ChatCompletion("""{"term":"the launch","meaning":"这次发射","evidence":["thick fog rolled in"],"sourceLang":"en-US"}"""),
            "application/json"));

        var lateResult2 = await task2.WaitAsync(TestWaitTimeout);
        Assert.Null(lateResult2);
        Assert.Equal(3, coordinator.ActiveRequestId);
        Assert.Equal(90, coordinator.ActiveSelectionId);

        releasePutOff.SetResult(ValidPutOffResponse());

        var lateResult1 = await task1.WaitAsync(TestWaitTimeout);
        Assert.Null(lateResult1);
        Assert.Equal(3, coordinator.ActiveRequestId);
        Assert.Equal(90, coordinator.ActiveSelectionId);
        Assert.Equal(3, transport.Calls);
    }

    [Fact]
    public async Task SessionCoordinator_RapidThreeTargetSwitch_SupersededTargetsCancelled_OnlyLastTargetResolves()
    {
        var putOff = PutOffSpan();
        var theLaunch = TheLaunchSpan();
        var atDawn = AtDawnSpan();

        var putOffStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var theLaunchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var putOffCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var theLaunchCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var transport = new FakeTransport(async (_, _, body, _, ct) =>
        {
            if (body.Contains("【put off】", StringComparison.Ordinal))
            {
                ct.Register(() => putOffCanceled.TrySetResult());
                putOffStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            }

            if (body.Contains("【the launch】", StringComparison.Ordinal))
            {
                ct.Register(() => theLaunchCanceled.TrySetResult());
                theLaunchStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            }

            return new TransportResponse(
                200,
                ChatCompletion("""{"term":"at dawn","meaning":"在黎明时分","evidence":["try again"],"sourceLang":"en-US"}"""),
                "application/json");
        });

        using var coordinator = new ContextExplainSessionCoordinator(new ContextExplainService(transport));

        var task1 = coordinator.ExplainActiveAsync(MakeRequest(putOff, selectionId: 91, requestId: 10));
        await putOffStarted.Task.WaitAsync(TestWaitTimeout);

        var task2 = coordinator.ExplainActiveAsync(MakeRequest(theLaunch, selectionId: 91, requestId: 11));
        await theLaunchStarted.Task.WaitAsync(TestWaitTimeout);

        var result3 = await coordinator.ExplainActiveAsync(MakeRequest(atDawn, selectionId: 91, requestId: 12)).WaitAsync(TestWaitTimeout);

        await Task.WhenAll(putOffCanceled.Task, theLaunchCanceled.Task).WaitAsync(TestWaitTimeout);
        var res1 = await task1.WaitAsync(TestWaitTimeout);
        var res2 = await task2.WaitAsync(TestWaitTimeout);

        Assert.Null(res1);
        Assert.Null(res2);
        Assert.NotNull(result3);
        Assert.Equal("at dawn", result3!.Answer.Term);
        Assert.Equal(12, result3.RequestId);
        Assert.Equal(12, coordinator.ActiveRequestId);
    }

    // ---- 5. Privacy & correlation ID isolation ----

    [Fact]
    public async Task Privacy_SelectionIdRequestIdAndApiKey_NeverAppearInRequestBodyCacheKeyOrRetryLog()
    {
        const long sentinelSelectionId = 9182736455L;
        const long sentinelRequestId = 5546372819L;
        const string sentinelApiKey = "sk-secret-canary-4f8e2a1c9d";

        var span = PutOffSpan();
        var request = MakeRequest(
            span,
            selectionId: sentinelSelectionId,
            requestId: sentinelRequestId,
            apiKey: sentinelApiKey);

        var retryLogs = new List<string>();
        var attempt = 0;
        var transport = new FakeTransport((_, _, _, _, _) =>
        {
            var n = Interlocked.Increment(ref attempt);
            return Task.FromResult(n == 1
                ? new TransportResponse(503, "temporary overload", "text/plain")
                : ValidPutOffResponse());
        });
        var retry = new HttpRetry(
            delay: (_, _) => Task.CompletedTask,
            random: () => 0.5,
            log: retryLogs.Add);
        var service = new ContextExplainService(transport, retry: retry);

        var result = await service.ExplainAsync(request, CancellationToken.None);

        Assert.Equal(sentinelSelectionId, result.SelectionId);
        Assert.Equal(sentinelRequestId, result.RequestId);

        // Verify the canary API key was genuinely passed out-of-band to the transport.
        Assert.Equal(2, transport.ApiKeys.Count);
        Assert.All(transport.ApiKeys, key => Assert.Equal(sentinelApiKey, key));

        // 1. Upstream JSON request body (both direct builder and captured transport payloads).
        var builtJson = ContextExplainPromptBuilder.BuildRequestJson(request, result.EffectiveModel);
        var allBodies = transport.Bodies.Append(builtJson).ToArray();
        Assert.Equal(3, allBodies.Length);

        foreach (var body in allBodies)
        {
            Assert.DoesNotContain(sentinelSelectionId.ToString(CultureInfo.InvariantCulture), body, StringComparison.Ordinal);
            Assert.DoesNotContain(sentinelRequestId.ToString(CultureInfo.InvariantCulture), body, StringComparison.Ordinal);
            Assert.DoesNotContain(sentinelApiKey, body, StringComparison.Ordinal);
            Assert.DoesNotContain("selectionId", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("requestId", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("apiKey", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Bearer", body, StringComparison.OrdinalIgnoreCase);
        }

        // 2. ContextExplainCacheKey.ToString() must not contain correlation IDs or credentials.
        Assert.True(EndpointResolver.TryResolve(request.BaseUrl, request.UseRelay, request.RelayPrefix, out var endpoint, out _));
        var cacheKeyString = ContextExplainCacheKey.For(request, result.EffectiveModel, endpoint!.NormalizedBase).ToString();

        Assert.DoesNotContain(sentinelSelectionId.ToString(CultureInfo.InvariantCulture), cacheKeyString, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinelRequestId.ToString(CultureInfo.InvariantCulture), cacheKeyString, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinelApiKey, cacheKeyString, StringComparison.Ordinal);
        Assert.DoesNotContain("selectionId", cacheKeyString, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("requestId", cacheKeyString, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("apiKey", cacheKeyString, StringComparison.OrdinalIgnoreCase);

        // 3. HttpRetry log lines must never leak secrets, correlation IDs, URLs, or response bodies.
        Assert.Single(retryLogs);
        var logLine = retryLogs[0];
        Assert.DoesNotContain(sentinelSelectionId.ToString(CultureInfo.InvariantCulture), logLine, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinelRequestId.ToString(CultureInfo.InvariantCulture), logLine, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinelApiKey, logLine, StringComparison.Ordinal);
        Assert.DoesNotContain("mock.example", logLine, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("temporary overload", logLine, StringComparison.OrdinalIgnoreCase);
    }
}
