namespace BiliIndexTranslate.Core.Translation;

public enum TranslationErrorKind
{
    Configuration,
    Network,
    Timeout,
    Http,
    InvalidResponse,
    EmptyResult,
    Cancelled,
}

/// <summary>What a failed connection was aimed at.</summary>
public enum NetworkTarget
{
    Endpoint,
    Relay,
    Proxy,
}

/// <summary>A concise, user-facing error plus the route it happened on (for honest diagnostics).</summary>
public sealed record TranslationError(TranslationErrorKind Kind, string Message, RequestRoute Route, int? StatusCode = null)
{
    public bool IsRetryable => Kind is TranslationErrorKind.Network or TranslationErrorKind.Timeout
        || (Kind == TranslationErrorKind.Http && StatusCode is null or >= 500 or 429);

    /// <summary>
    /// Key in <see cref="Localization.UiText"/> of the sentence this error stands for, when it is one of ours;
    /// <see cref="Message"/> is then its English text. Null for text that came from elsewhere (a service's own words).
    /// </summary>
    public string? TextKey { get; init; }

    /// <summary>Values for the placeholders of <see cref="TextKey"/>. A <see cref="NetworkTarget"/> is shown by its localized name.</summary>
    public IReadOnlyList<object?> TextArgs { get; init; } = [];

    /// <summary>What a network failure was aimed at (the address itself is only in <see cref="TextArgs"/>, never in <see cref="Message"/>).</summary>
    public NetworkTarget? Target { get; init; }

    /// <summary>How many times the request was sent again automatically before this error was final (see <see cref="HttpRetry"/>).</summary>
    public int Retries { get; init; }

    /// <summary>Short suggestion rendered under the message, in English; null when there is nothing actionable. See <see cref="Localization.ErrorText.Hint"/>.</summary>
    public string? Hint => Localization.ErrorText.Hint(this, Localization.InterfaceLanguage.English);

    public override string ToString()
    {
        var text = StatusCode is { } c ? $"{Kind} {c} via {Route}: {Message}" : $"{Kind} via {Route}: {Message}";
        return Retries > 0 ? $"{text} (retried {Retries}x)" : text;
    }
}

public sealed record TranslationRequest(
    string Text,
    string TargetLanguageCode,
    string TargetLanguagePromptName,
    string SourceLanguage,
    string Model,
    string BaseUrl,
    bool UseRelay,
    string RelayPrefix,
    string ApiKey,
    string GlossaryText = "",
    ApiFormat Format = ApiFormat.OpenAi,
    CustomApiTemplate? Custom = null,
    string? ToneInstruction = null);

public sealed record TranslationResult(string Translation, RequestRoute Route, double ElapsedMs, string Model, int GlossaryHitCount = 0)
{
    public bool UnconfirmedEnd { get; init; }
}

public sealed record ImageTranslationRequest(
    string ImageDataUrl,
    string TargetLanguageCode,
    string TargetLanguagePromptName,
    string Model,
    string BaseUrl,
    bool UseRelay,
    string RelayPrefix,
    string ApiKey,
    string GlossaryText = "",
    ApiFormat Format = ApiFormat.OpenAi,
    string SourceLanguage = "auto");

public sealed record ImageTranslationDelta(
    string Translation,
    string ExtractedSourceText,
    string Model,
    RequestRoute Route);

public sealed record ImageTranslationResult(
    string Translation,
    string ExtractedSourceText,
    RequestRoute Route,
    double ElapsedMs,
    string Model,
    int GlossaryHitCount = 0,
    bool IsCached = false);

/// <summary>Raw transport reply (<c>RetryAfter</c> is the raw value of the Retry-After header, when there was one); separated so the translator can be tested with a fake transport.</summary>
public sealed record TransportResponse(int StatusCode, string Body, string? ContentType, string? RetryAfter = null)
{
    public StreamEnding Ending { get; init; }
}

public enum StreamEnding { Unspecified, Done, EndOfStream, SizeLimit }

public interface ITranslationTransport
{
    Task<TransportResponse> PostJsonAsync(Uri url, string apiKey, string jsonBody, TimeSpan timeout, CancellationToken ct);

    /// <summary>The proxy a request to <paramref name="target"/> would go through, or null when it goes direct (or this is not known). Only asked after a failure.</summary>
    Uri? ProxyFor(Uri target) => null;
}

public interface ISseTranslationTransport : ITranslationTransport
{
    Task<TransportResponse> PostSseAsync(
        Uri url,
        string apiKey,
        string jsonBody,
        TimeSpan timeout,
        Action<string> onDataLine,
        CancellationToken ct);
}

/// <summary>Sends a request exactly as described; used by the custom API format, which sets its own method and headers.</summary>
public interface IRawTranslationTransport : ITranslationTransport
{
    Task<TransportResponse> SendAsync(
        string method,
        Uri url,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        string? body,
        TimeSpan timeout,
        CancellationToken ct);
}

public sealed class TranslationException : Exception
{
    public TranslationException(TranslationError error) : base(error.Message) { Error = error; }
    public TranslationError Error { get; }
}
