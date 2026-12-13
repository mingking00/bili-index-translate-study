using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using BiliIndexTranslate.Core.Localization;
using BiliIndexTranslate.Core.Study;
using BiliIndexTranslate.Core.Translation;

namespace BiliIndexTranslate.Core.ContextExplain;

/// <summary>
/// R1 Context Explain service: validates span constraints, enforces OpenAI-compatible protocol gating,
/// deduplicates concurrent identical logical requests, retries transient transport failures via <see cref="HttpRetry"/>,
/// validates evidence spans strictly against the original sentence, and caches validated results independently from
/// <see cref="TranslationCache"/>.
/// </summary>
public sealed class ContextExplainService
{
    private readonly ITranslationTransport _transport;
    private readonly ContextExplainCache _cache;
    private readonly TimeSpan _timeout;
    private readonly HttpRetry _retry;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _inflightGate = new();
    private readonly Dictionary<ContextExplainCacheKey, InFlightOperation> _inflight = new();

    public ContextExplainService(
        ITranslationTransport transport,
        ContextExplainCache? cache = null,
        TimeSpan? timeout = null,
        HttpRetry? retry = null,
        Func<DateTimeOffset>? clock = null)
    {
        _transport = transport;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _cache = cache ?? new ContextExplainCache(clock: _clock);
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        _retry = retry ?? new HttpRetry();
    }

    public ContextExplainCache Cache => _cache;

    /// <summary>True when the configured API protocol supports R1 context explanation.</summary>
    public static bool IsProtocolSupported(ApiFormat format) => format == ApiFormat.OpenAi;

    public void ClearCache() => _cache.Clear();

    public async Task<ContextExplainResult> ExplainAsync(ContextExplainRequest request, CancellationToken ct)
    {
        if (!IsProtocolSupported(request.Format))
        {
            throw new TranslationException(
                DeeplxProtocol.Unsupported("Context Explain", request.UseRelay ? RequestRoute.Relay : RequestRoute.Direct, request.Format));
        }

        var spanCheck = ContextSentenceExtractor.ValidateSpan(
            request.Span.Sentence,
            request.Span.Target,
            request.Span.Start,
            request.Span.End,
            allowWholeSentence: false);
        if (!spanCheck.IsValid)
        {
            throw new TranslationException(
                ErrorText.FromEnglish(
                    TranslationErrorKind.Configuration,
                    spanCheck.Detail ?? $"Invalid context span ({spanCheck.FailureReason}).",
                    request.UseRelay ? RequestRoute.Relay : RequestRoute.Direct));
        }

        if (!EndpointResolver.TryResolve(request.BaseUrl, request.UseRelay, request.RelayPrefix, out var endpoint, out var cfgError))
        {
            throw new TranslationException(
                ErrorText.FromEnglish(
                    TranslationErrorKind.Configuration,
                    cfgError ?? ErrorText.En("Err_InvalidEndpoint"),
                    request.UseRelay ? RequestRoute.Relay : RequestRoute.Direct));
        }

        var route = endpoint!.Route;
        if (string.IsNullOrWhiteSpace(request.Model))
            throw new TranslationException(ErrorText.Create(TranslationErrorKind.Configuration, "Err_NoModel", route));

        var effectiveModel = StudyPromptBuilder.ResolveStudyModel(request.Model);
        var cacheKey = ContextExplainCacheKey.For(request, effectiveModel, endpoint.NormalizedBase);

        if (_cache.TryGet(cacheKey, out var cached))
        {
            return new ContextExplainResult(
                request.SelectionId,
                request.RequestId,
                request.Span,
                cached.Answer,
                cached.EvidenceValidation,
                cached.Route,
                ElapsedMs: 0,
                EffectiveModel: cached.EffectiveModel,
                IsCached: true,
                Retries: 0);
        }

        InFlightOperation op;
        lock (_inflightGate)
        {
            if (!_inflight.TryGetValue(cacheKey, out op!) || op.IsCompleted)
            {
                op = StartOperation(request, endpoint, effectiveModel, cacheKey);
                _inflight[cacheKey] = op;
            }
            op.AddWaiter();
        }

        try
        {
            var outcome = await op.WaitAsync(ct).ConfigureAwait(false);
            return new ContextExplainResult(
                request.SelectionId,
                request.RequestId,
                request.Span,
                outcome.Answer,
                outcome.EvidenceValidation,
                outcome.Route,
                outcome.ElapsedMs,
                outcome.EffectiveModel,
                IsCached: false,
                Retries: outcome.Retries);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new TranslationException(ErrorText.Cancelled(route));
        }
        finally
        {
            ReleaseOperation(cacheKey, op);
        }
    }

    private void ReleaseOperation(ContextExplainCacheKey cacheKey, InFlightOperation op)
    {
        var shouldCancel = false;
        lock (_inflightGate)
        {
            var noWaiters = op.DecrementWaiters();
            if (noWaiters || op.IsCompleted)
            {
                if (_inflight.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, op))
                    _inflight.Remove(cacheKey);
                shouldCancel = noWaiters && !op.IsCompleted;
            }
        }
        if (shouldCancel) op.Cancel();
    }

    private InFlightOperation StartOperation(
        ContextExplainRequest request,
        ResolvedEndpoint endpoint,
        string effectiveModel,
        ContextExplainCacheKey cacheKey)
    {
        var cts = new CancellationTokenSource();
        var task = ExecuteUpstreamAsync(request, endpoint, effectiveModel, cacheKey, cts.Token);
        var op = new InFlightOperation(cts, task);
        _ = task.ContinueWith(_ =>
        {
            lock (_inflightGate)
            {
                if (_inflight.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, op))
                    _inflight.Remove(cacheKey);
            }
        }, TaskScheduler.Default);
        return op;
    }

    private async Task<SharedOutcome> ExecuteUpstreamAsync(
        ContextExplainRequest request,
        ResolvedEndpoint endpoint,
        string effectiveModel,
        ContextExplainCacheKey cacheKey,
        CancellationToken ct)
    {
        var route = endpoint.Route;
        var body = ContextExplainPromptBuilder.BuildRequestJson(request, effectiveModel);
        var sw = Stopwatch.StartNew();
        TransportResponse response;
        var retries = 0;

        try
        {
            var retryOutcome = await _retry.RunAsync(
                () => _transport.PostJsonAsync(endpoint.ChatCompletionsUrl, request.ApiKey, body, _timeout, ct),
                ct,
                null,
                n => retries = n).ConfigureAwait(false);
            response = retryOutcome.Response;
            retries = retryOutcome.Retries;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new TranslationException(ErrorText.Cancelled(route));
        }
        catch (OperationCanceledException)
        {
            throw new TranslationException(ErrorText.Timeout(_timeout, route) with { Retries = retries });
        }
        catch (TimeoutException)
        {
            throw new TranslationException(ErrorText.Timeout(_timeout, route) with { Retries = retries });
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException)
        {
            throw new TranslationException(NetworkFailure.Describe(ex, endpoint.ChatCompletionsUrl, route, _transport) with { Retries = retries });
        }
        catch (Exception ex) when (ex is not TranslationException)
        {
            throw new TranslationException(ErrorText.RequestFailed(ex, route) with { Retries = retries });
        }
        sw.Stop();

        if (response.StatusCode is < 200 or >= 300)
        {
            throw new TranslationException(
                ErrorText.HttpFailure(response.StatusCode, HttpErrorDetail.FromBody(response.Body), route) with { Retries = retries });
        }

        if (!ContextExplainParser.TryParseCompletion(response.Body, request.Span, request.SourceLanguage, out var parsed, out var parseError)
            || parsed is null)
        {
            var kind = parseError is not null && parseError.Contains("empty", StringComparison.OrdinalIgnoreCase)
                ? TranslationErrorKind.EmptyResult
                : TranslationErrorKind.InvalidResponse;
            throw new TranslationException(
                ErrorText.FromEnglish(kind, parseError ?? ErrorText.En("Err_Unreadable"), route, response.StatusCode) with { Retries = retries });
        }

        var validation = ContextEvidenceValidator.Validate(request.Span, parsed.RawEvidence);
        var answer = new ContextExplainAnswer(parsed.Term, parsed.Meaning, validation.ValidSpans, parsed.SourceLanguage);

        _cache.Set(cacheKey, new ContextExplainCacheEntry(answer, validation, route, effectiveModel, _clock()));

        return new SharedOutcome(answer, validation, route, sw.Elapsed.TotalMilliseconds, effectiveModel, retries);
    }

    private sealed record SharedOutcome(
        ContextExplainAnswer Answer,
        ContextEvidenceValidation EvidenceValidation,
        RequestRoute Route,
        double ElapsedMs,
        string EffectiveModel,
        int Retries);

    private sealed class InFlightOperation
    {
        private readonly CancellationTokenSource _cts;
        private readonly Task<SharedOutcome> _task;
        private int _waiters;

        public InFlightOperation(CancellationTokenSource cts, Task<SharedOutcome> task)
        {
            _cts = cts;
            _task = task;
        }

        public bool IsCompleted => _task.IsCompleted;

        // Caller holds _inflightGate.
        public void AddWaiter() => _waiters++;

        // Caller holds _inflightGate. Returns true when no active waiters remain.
        public bool DecrementWaiters()
        {
            _waiters = Math.Max(0, _waiters - 1);
            return _waiters == 0;
        }

        public void Cancel()
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        public Task<SharedOutcome> WaitAsync(CancellationToken ct)
            => _task.WaitAsync(ct);
    }
}

/// <summary>
/// Tracks the active selection and in-flight context-explanation request for a UI panel.
/// Switching targets or closing deep-read cancels the superseded request and guarantees late responses
/// from earlier requests are dropped instead of overwriting newer results.
/// </summary>
public sealed class ContextExplainSessionCoordinator : IDisposable
{
    private readonly ContextExplainService _service;
    private readonly object _gate = new();
    private CancellationTokenSource? _activeCts;
    private long _activeSelectionId;
    private long _activeRequestId;
    private bool _disposed;

    public ContextExplainSessionCoordinator(ContextExplainService service)
    {
        _service = service;
    }

    public long ActiveSelectionId { get { lock (_gate) return _activeSelectionId; } }
    public long ActiveRequestId { get { lock (_gate) return _activeRequestId; } }

    /// <summary>
    /// Starts an explanation for (<paramref name="selectionId"/>, <paramref name="requestId"/>), cancelling any
    /// previous in-flight request. Returns <c>null</c> if superseded or cancelled before completion.
    /// </summary>
    public async Task<ContextExplainResult?> ExplainActiveAsync(
        ContextExplainRequest request,
        CancellationToken externalCt = default)
    {
        CancellationTokenSource linked;
        CancellationTokenSource? previous;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            previous = _activeCts;
            _activeSelectionId = request.SelectionId;
            _activeRequestId = request.RequestId;
            linked = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            _activeCts = linked;
        }

        CancelAndDispose(previous);

        try
        {
            var result = await _service.ExplainAsync(request, linked.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (_disposed || _activeSelectionId != request.SelectionId || _activeRequestId != request.RequestId)
                    return null;
            }
            return result;
        }
        catch (TranslationException)
        {
            lock (_gate)
            {
                if (_disposed || _activeSelectionId != request.SelectionId || _activeRequestId != request.RequestId)
                    return null;
            }
            throw;
        }
    }

    /// <summary>Cancels any active context-explanation request (e.g. when the user closes deep-read or switches selection).</summary>
    public void CancelActive()
    {
        CancellationTokenSource? prev;
        lock (_gate)
        {
            prev = _activeCts;
            _activeCts = null;
            _activeRequestId = 0;
        }
        CancelAndDispose(prev);
    }

    public void Dispose()
    {
        CancellationTokenSource? prev;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            prev = _activeCts;
            _activeCts = null;
            _activeRequestId = 0;
        }
        CancelAndDispose(prev);
    }

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        try { cts.Dispose(); } catch (ObjectDisposedException) { }
    }
}
