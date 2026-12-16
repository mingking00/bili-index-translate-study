using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using BiliIndexTranslate.Core.Localization;

namespace BiliIndexTranslate.Core.Translation;

/// <summary>
/// One request → one result or one <see cref="TranslationError"/>. No route switching: if the direct endpoint
/// answers 412 the error says so and points at the relay toggle. Only rate limits and temporary server errors
/// are retried, on the same route (see <see cref="HttpRetry"/>).
/// Speaks the OpenAI chat-completions format, the DeepLX translate format, or a custom template,
/// as the request's <see cref="TranslationRequest.Format"/> asks; transport and error handling are shared.
/// </summary>
public sealed class OpenAiCompatibleTranslator
{
    private readonly ITranslationTransport _transport;
    private readonly TimeSpan _timeout;
    private readonly HttpRetry _retry;

    public OpenAiCompatibleTranslator(ITranslationTransport transport, TimeSpan? timeout = null, HttpRetry? retry = null)
    {
        _transport = transport;
        _timeout = timeout ?? TimeSpan.FromSeconds(20);
        _retry = retry ?? new HttpRetry();
    }

    /// <param name="onPartial">
    /// Receives the text that may be shown so far while a reply streams in (chat format over a transport
    /// that can stream only; otherwise never called). Runs on the thread reading the stream.
    /// </param>
    public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct, Action<string>? onPartial = null)
    {
        var format = request.Format;
        if (!EndpointResolver.TryResolve(format, request.BaseUrl, request.UseRelay, request.RelayPrefix, request.ApiKey, out var endpoint, out var cfgError))
            throw new TranslationException(ErrorText.FromEnglish(TranslationErrorKind.Configuration, cfgError ?? ErrorText.En("Err_InvalidEndpoint"), request.UseRelay ? RequestRoute.Relay : RequestRoute.Direct));

        var route = endpoint!.Route;
        if (format == ApiFormat.OpenAi && string.IsNullOrWhiteSpace(request.Model))
            throw new TranslationException(ErrorText.Create(TranslationErrorKind.Configuration, "Err_NoModel", route));

        // A custom template is checked completely before anything is sent.
        ParsedCustomTemplate? custom = null;
        CustomApiRequest? customRequest = null;
        if (format == ApiFormat.Custom)
        {
            string? templateError;
            if (_transport is not IRawTranslationTransport)
                templateError = ErrorText.En("Err_CustomTransport");
            else if (CustomApiProtocol.TryParseTemplate(request.Custom ?? new CustomApiTemplate(), endpoint.NormalizedBase, out custom, out templateError))
                CustomApiProtocol.TryBuildRequest(custom!, endpoint.NormalizedBase, request.ApiKey, [request.Text], request.TargetLanguageCode, out customRequest, out templateError);
            if (customRequest is null)
                throw new TranslationException(ErrorText.FromEnglish(TranslationErrorKind.Configuration, templateError ?? ErrorText.En("Err_InvalidTemplate"), route));
        }

        // Only the chat format has a prompt that can carry glossary constraints.
        var hitCount = format == ApiFormat.OpenAi ? GlossaryEngine.MatchHits(request.GlossaryText, request.Text).Count : 0;
        var canStream = format == ApiFormat.OpenAi && onPartial is not null && _transport is ISseTranslationTransport;
        var streamedContent = new StringBuilder();
        var lastShown = string.Empty;
        var stopped = false;
        var truncated = false;
        var body = format switch
        {
            ApiFormat.Deeplx => DeeplxProtocol.BuildRequestJson(request.Text, request.SourceLanguage, request.TargetLanguageCode),
            ApiFormat.OpenAi => PromptBuilder.BuildRequestJson(
                request.Model,
                request.Text,
                request.TargetLanguagePromptName,
                request.SourceLanguage,
                stream: canStream,
                baseUrl: request.BaseUrl,
                glossaryText: request.GlossaryText,
                toneInstruction: request.ToneInstruction),
            _ => string.Empty,
        };
        // A key that was substituted into the URL is not repeated as a Bearer header.
        var apiKey = endpoint.KeyInUrl ? string.Empty : request.ApiKey;
        var requestUri = customRequest?.Url ?? endpoint.ChatCompletionsUrl;
        var sw = Stopwatch.StartNew();
        TransportResponse response;
        var retries = 0;
        var lineHandedOver = false; // once a streamed line has reached the caller the request is never sent again
        try
        {
            var outcome = await _retry.RunAsync(async () =>
            {
                if (customRequest is not null)
                {
                    return await ((IRawTranslationTransport)_transport).SendAsync(customRequest.Method, customRequest.Url, customRequest.Headers, customRequest.Body, _timeout, ct).ConfigureAwait(false);
                }
                if (canStream && _transport is ISseTranslationTransport sse)
                {
                    return await sse.PostSseAsync(
                        endpoint.ChatCompletionsUrl,
                        apiKey,
                        body,
                        _timeout,
                        dataJson =>
                        {
                            lineHandedOver = true;
                            var delta = ChatCompletionParser.ReadStreamDelta(dataJson, out var streamError, out var reason);
                            stopped |= reason == "stop";
                            truncated |= reason == "length";
                            if (streamError is not null) throw ChatCompletionParser.StreamFailure(streamError, route);
                            if (delta.Length == 0) return;
                            streamedContent.Append(delta);
                            var visible = ChatCompletionParser.VisibleStreamingText(streamedContent.ToString());
                            if (visible.Length == 0 || string.Equals(visible, lastShown, StringComparison.Ordinal)) return;
                            lastShown = visible;
                            onPartial!(visible);
                        },
                        ct).ConfigureAwait(false);
                }
                return await _transport.PostJsonAsync(endpoint.ChatCompletionsUrl, apiKey, body, _timeout, ct).ConfigureAwait(false);
            }, ct, () => !lineHandedOver, n => retries = n, format == ApiFormat.Deeplx ? DeeplxProtocol.EffectiveStatus : null).ConfigureAwait(false);
            response = outcome.Response;
            retries = outcome.Retries;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new TranslationException(ErrorText.Cancelled(route));
        }
        catch (TranslationException ex) when (retries > 0 && ex.Error.Retries == 0 && ex.Error.Kind != TranslationErrorKind.Cancelled)
        {
            throw new TranslationException(ex.Error with { Retries = retries }); // an error inside a retried stream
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
            throw new TranslationException(NetworkFailure.Describe(ex, requestUri, route, _transport) with { Retries = retries });
        }
        catch (Exception ex) when (ex is not TranslationException)
        {
            throw new TranslationException(ErrorText.RequestFailed(ex, route) with { Retries = retries });
        }
        sw.Stop();

        if (response.StatusCode is < 200 or >= 300)
        {
            var detail = format switch
            {
                ApiFormat.Deeplx => DeeplxErrorDetail(response),
                ApiFormat.Custom => CustomApiProtocol.ReadErrorText(custom!, response.Body),
                _ => HttpErrorDetail.FromBody(response.Body),
            };
            throw new TranslationException(ErrorText.HttpFailure(response.StatusCode, detail, route) with { Retries = retries });
        }

        bool parsed;
        string translation;
        string? parseError;
        if (format == ApiFormat.Deeplx)
        {
            parsed = DeeplxProtocol.TryParse(response.Body, out translation, out parseError, out var serviceCode);
            if (!parsed && serviceCode is { } code)
            {
                // HTTP 200 carrying a non-200 "code": report it as the HTTP error it stands for.
                throw new TranslationException(ErrorText.HttpFailure(code, parseError, route) with { Retries = retries });
            }
        }
        else if (format == ApiFormat.Custom)
        {
            parsed = CustomApiProtocol.TryParseResult(custom!, response.Body, 1, out var translations, out parseError);
            translation = parsed ? translations[0] : string.Empty;
        }
        else if (canStream && string.Equals(response.ContentType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            if (truncated || response.Ending == StreamEnding.SizeLimit)
                throw new TranslationException(ErrorText.Create(TranslationErrorKind.InvalidResponse,
                    "Err_IncompleteTranslation", route, response.StatusCode) with { Retries = retries });
            parsed = ChatCompletionParser.TryFinalize(streamedContent.ToString(), out translation, out parseError);
        }
        else
        {
            parsed = ChatCompletionParser.TryParse(response.Body, out translation, out parseError);
        }

        if (!parsed)
        {
            var kind = parseError is not null && parseError.Contains("empty translation", StringComparison.OrdinalIgnoreCase)
                ? TranslationErrorKind.EmptyResult
                : TranslationErrorKind.InvalidResponse;
            throw new TranslationException(ErrorText.FromEnglish(kind, parseError ?? ErrorText.En("Err_Unreadable"), route, response.StatusCode) with { Retries = retries });
        }

        var label = format switch
        {
            ApiFormat.Deeplx => DeeplxProtocol.ModelLabel,
            ApiFormat.Custom => (request.Custom ?? new CustomApiTemplate()).Label,
            _ => request.Model,
        };
        // Some compatible servers close without [DONE]. Keep their text visible, but do not cache
        // an ambiguous EOF as a successful answer unless the model explicitly sent "stop".
        return new TranslationResult(translation, route, sw.Elapsed.TotalMilliseconds, label, hitCount)
        {
            UnconfirmedEnd = response.Ending == StreamEnding.EndOfStream && !stopped,
        };
    }

    /// <summary>The service's own message from a DeepLX error body ({"code":401,"message":"..."}), else nothing.</summary>
    private static string? DeeplxErrorDetail(TransportResponse response)
        => !DeeplxProtocol.TryParse(response.Body, out _, out var err, out var serviceCode) && serviceCode is not null ? err : null;
}
