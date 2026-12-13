using System.Text;
using System.Text.Json;
using BiliIndexTranslate.Core.Localization;

namespace BiliIndexTranslate.Core.Translation;

/// <summary>
/// Extracts the translation from an OpenAI-compatible chat completion body. Defensive by design:
/// HTML or empty bodies are reported as invalid responses, never rendered as a translation.
/// </summary>
public static class ChatCompletionParser
{
    public static bool TryParse(string? body, out string translation, out string? error)
    {
        translation = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(body)) { error = ErrorText.En("Err_EmptyBody"); return false; }

        var trimmed = body.AsSpan().TrimStart();
        if (LooksLikeHtml(trimmed)) { error = ErrorText.En("Err_HtmlInstead"); return false; }

        JsonDocument doc;
        try { doc = JsonDocument.Parse(body); }
        catch (JsonException) { error = ErrorText.En("Err_NotJson"); return false; }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { error = ErrorText.En("Err_NotObject"); return false; }

            if (root.TryGetProperty("error", out var errEl))
            {
                error = DescribeError(errEl);
                return false;
            }

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                error = ErrorText.En("Err_NoChoices");
                return false;
            }

            var first = choices[0];
            if (first.ValueKind != JsonValueKind.Object) { error = ErrorText.En("Err_NoContent"); return false; }
            if (FinishReason(first) == "length") { error = ErrorText.En("Err_IncompleteTranslation"); return false; }
            string? content = null;
            if (first.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
                content = ReadContent(message);
            if (content is null && first.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                content = ReadContent(delta);
            if (content is null && first.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String)
                content = textEl.GetString();

            if (content is null) { error = ErrorText.En("Err_NoContent"); return false; }
            return TryFinalize(content, out translation, out error);
        }
    }

    /// <summary>
    /// The cleaning and validation every finished translation goes through, whether it arrived as one
    /// JSON body or was accumulated from a stream: strip reasoning blocks and whitespace, reject empty.
    /// </summary>
    public static bool TryFinalize(string? content, out string translation, out string? error)
    {
        translation = string.Empty;
        error = null;
        var cleaned = StripThink(content);
        if (cleaned.Length == 0) { error = ErrorText.En("Err_EmptyTranslation"); return false; }
        translation = cleaned;
        return true;
    }

    /// <summary>
    /// What may be shown while a reply is still arriving: nothing while a reasoning block is open (or
    /// the text could still turn into one), otherwise the text after the last closing tag, trimmed.
    /// </summary>
    public static string VisibleStreamingText(string? accumulated)
    {
        if (string.IsNullOrEmpty(accumulated)) return string.Empty;
        const string open = "<think>";
        const string close = "</think>";
        var closeIdx = accumulated.LastIndexOf(close, StringComparison.OrdinalIgnoreCase);
        if (closeIdx >= 0) return accumulated[(closeIdx + close.Length)..].Trim();

        var s = accumulated.TrimStart();
        if (s.StartsWith(open, StringComparison.OrdinalIgnoreCase)) return string.Empty;
        if (s.Length > 0 && s.Length < open.Length && open.StartsWith(s, StringComparison.OrdinalIgnoreCase)) return string.Empty;
        return s.TrimEnd();
    }

    /// <summary>
    /// Reads one <c>data:</c> payload of a streamed completion and returns the text it adds ("" when the
    /// chunk carries none or cannot be read). Some services report a failure inside the stream instead of
    /// through the HTTP status; <paramref name="error"/> then holds their message and the stream is over.
    /// </summary>
    public static string ReadStreamDelta(string dataJson, out string? error)
        => ReadStreamDelta(dataJson, out error, out _);

    internal static string ReadStreamDelta(string dataJson, out string? error, out string? finishReason)
    {
        error = null;
        finishReason = null;
        try
        {
            using var doc = JsonDocument.Parse(dataJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return string.Empty;

            if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                error = DescribeError(errEl);
                return string.Empty;
            }

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return string.Empty;
            var first = choices[0];
            if (first.ValueKind != JsonValueKind.Object) return string.Empty;
            finishReason = FinishReason(first);
            if (first.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                return ReadContent(delta) ?? string.Empty;
        }
        catch (JsonException) { }
        return string.Empty;
    }

    /// <summary>The error raised when a service reports a failure inside a stream that started with HTTP 200.</summary>
    public static TranslationException StreamFailure(string serviceMessage, RequestRoute route)
        => new(Localization.ErrorText.Create(TranslationErrorKind.Http, "Err_ServiceReported", route, null, serviceMessage));

    /// <summary>Strips CoT <c>&lt;think&gt;...&lt;/think&gt;</c> reasoning blocks emitted by Qwen3.5 / R1 models.</summary>
    public static string StripThink(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var s = raw;
        var closeIdx = s.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (closeIdx >= 0)
        {
            s = s[(closeIdx + "</think>".Length)..];
        }
        else if (s.TrimStart().StartsWith("<think>", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        s = s.Trim();
        if (s.StartsWith("<think>", StringComparison.OrdinalIgnoreCase))
            s = s["<think>".Length..].Trim();
        return s;
    }

    private static string? FinishReason(JsonElement choice)
        => choice.TryGetProperty("finish_reason", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static string? ReadContent(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var c)) return null;
        switch (c.ValueKind)
        {
            case JsonValueKind.String:
                return c.GetString();
            case JsonValueKind.Array:
            {
                var sb = new StringBuilder();
                foreach (var part in c.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.String) sb.Append(part.GetString());
                    else if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String) sb.Append(t.GetString());
                }
                return sb.ToString();
            }
            default:
                return null;
        }
    }

    private static string DescribeError(JsonElement errEl)
    {
        if (errEl.ValueKind == JsonValueKind.String) return Shorten(errEl.GetString() ?? "Service error.");
        if (errEl.ValueKind == JsonValueKind.Object && errEl.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
            return Shorten(m.GetString() ?? "Service error.");
        return ErrorText.En("Err_ServiceError");
    }

    private static bool LooksLikeHtml(ReadOnlySpan<char> s)
        => s.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase)
           || s.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
           || s.StartsWith("<head", StringComparison.OrdinalIgnoreCase)
           || s.StartsWith("<body", StringComparison.OrdinalIgnoreCase)
           || (s.Length > 0 && s[0] == '<' && !s.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase));

    internal static string Shorten(string s)
    {
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length > 160 ? s[..160] + "…" : s;
    }
}
