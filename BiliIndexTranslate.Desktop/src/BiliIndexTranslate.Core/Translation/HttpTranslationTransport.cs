using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace BiliIndexTranslate.Core.Translation;

/// <summary>
/// Single long-lived <see cref="HttpClient"/> with pooled connections. Timeouts are enforced per request
/// through a linked token so a stalled provider never ties up the client. Response bodies are capped.
/// For a streamed reply the timeout is an idle limit: it starts again with every line that arrives,
/// so a long reply that keeps flowing is not cut off, while one that stalls still is.
/// </summary>
public sealed class HttpTranslationTransport : ISseTranslationTransport, IRawTranslationTransport, IDisposable
{
    private const int MaxBodyBytes = 2 * 1024 * 1024;
    private readonly HttpClient _client;

    public HttpTranslationTransport(string userAgent = "Index-Translate-Client/1.0")
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(8),
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            AllowAutoRedirect = false, // a redirect to an HTML login page must surface as an error, not as "content"
        };
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        _client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <summary>The system proxy (<see cref="HttpClient.DefaultProxy"/>, which the handler uses as no proxy is set) that serves <paramref name="target"/>, or null for a direct connection.</summary>
    public Uri? ProxyFor(Uri target)
    {
        try
        {
            var proxy = HttpClient.DefaultProxy;
            if (proxy.IsBypassed(target)) return null;
            var uri = proxy.GetProxy(target);
            return uri is null || uri == target ? null : uri;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<TransportResponse> PostJsonAsync(Uri url, string apiKey, string jsonBody, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        if (!string.IsNullOrEmpty(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            var contentType = response.Content.Headers.ContentType?.MediaType;
            string body;
            await using (var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
            {
                body = await ReadCappedAsync(stream, cts.Token).ConfigureAwait(false);
            }
            return new TransportResponse((int)response.StatusCode, body, contentType, RetryAfterOf(response));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    public async Task<TransportResponse> SendAsync(
        string method,
        Uri url,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        string? body,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (body is not null)
        {
            var contentType = headers.LastOrDefault(h => h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value;
            var content = new StringContent(body, Encoding.UTF8);
            content.Headers.Remove("Content-Type");
            content.Headers.TryAddWithoutValidation("Content-Type", string.IsNullOrWhiteSpace(contentType) ? "application/json" : contentType);
            request.Content = content;
        }
        foreach (var header in headers)
        {
            if (header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
            // Entity headers such as Content-Language belong to the content; everything else to the request.
            if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value))
                request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            var responseType = response.Content.Headers.ContentType?.MediaType;
            string responseBody;
            await using (var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
            {
                responseBody = await ReadCappedAsync(stream, cts.Token).ConfigureAwait(false);
            }
            return new TransportResponse((int)response.StatusCode, responseBody, responseType, RetryAfterOf(response));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    public async Task<TransportResponse> PostSseAsync(
        Uri url,
        string apiKey,
        string jsonBody,
        TimeSpan timeout,
        Action<string> onDataLine,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrEmpty(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            var contentType = response.Content.Headers.ContentType?.MediaType;

            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            if (status is >= 200 and < 300 && string.Equals(contentType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var totalChars = 0;
                var ending = StreamEnding.EndOfStream;
                while (await reader.ReadLineAsync(cts.Token).ConfigureAwait(false) is { } line)
                {
                    cts.CancelAfter(timeout); // the stream is alive: allow the full time for the next line
                    totalChars += line.Length;
                    if (totalChars > MaxBodyBytes) { ending = StreamEnding.SizeLimit; break; }
                    var kind = ReadSseLine(line, out var data);
                    if (kind == SseLineKind.Done) { ending = StreamEnding.Done; break; } // anything after the terminator is not part of this completion
                    if (kind == SseLineKind.Data)
                        onDataLine(data!);
                }
                return new TransportResponse(status, string.Empty, contentType, RetryAfterOf(response)) { Ending = ending };
            }

            var body = await ReadCappedAsync(stream, cts.Token).ConfigureAwait(false);
            return new TransportResponse(status, body, contentType, RetryAfterOf(response));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    /// <summary>The raw Retry-After value (read as text so a decimal such as "1.5" survives), or null.</summary>
    private static string? RetryAfterOf(HttpResponseMessage response)
        => response.Headers.TryGetValues("Retry-After", out var values) && values.FirstOrDefault()?.Trim() is { Length: > 0 } v ? v : null;

    private enum SseLineKind { Ignore, Data, Done }

    /// <summary>
    /// Classifies one SSE line without intermediate strings (spans cannot be used inside the async reader):
    /// only the payload of a non-empty <c>data:</c> line is allocated.
    /// </summary>
    private static SseLineKind ReadSseLine(string line, out string? data)
    {
        data = null;
        var trimmed = line.AsSpan().Trim();
        if (!trimmed.StartsWith("data:", StringComparison.Ordinal)) return SseLineKind.Ignore;
        var payload = trimmed[5..].Trim();
        if (payload.SequenceEqual("[DONE]")) return SseLineKind.Done;
        if (payload.Length == 0) return SseLineKind.Ignore;
        data = payload.ToString();
        return SseLineKind.Data;
    }

    private static async Task<string> ReadCappedAsync(Stream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            ms.Write(buffer, 0, read);
            if (ms.Length > MaxBodyBytes) break;
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    public void Dispose() => _client.Dispose();
}
