using System.Text.Json;
using System.Text.RegularExpressions;
using BiliIndexTranslate.Core.Localization;
using BiliIndexTranslate.Core.Study;
using BiliIndexTranslate.Core.Translation;

namespace BiliIndexTranslate.Core.ContextExplain;

public sealed record ParsedContextExplain(
    string Term,
    string Meaning,
    IReadOnlyList<string> RawEvidence,
    string SourceLanguage);

/// <summary>
/// Parses compact context-explanation JSON replies from OpenAI-compatible models,
/// tolerating &lt;think&gt; blocks, markdown fences, and minor formatting quirks while rejecting empty meanings.
/// </summary>
public static partial class ContextExplainParser
{
    [GeneratedRegex(@"^[a-zA-Z]{2,3}(-[A-Za-z0-9]{2,8})*$")]
    private static partial Regex Bcp47Regex();

    public static bool TryParseCompletion(
        string? completionBody,
        ContextTargetSpan span,
        string? sourceLanguageSetting,
        out ParsedContextExplain? parsed,
        out string? error)
    {
        parsed = null;
        if (!ChatCompletionParser.TryParse(completionBody, out var content, out error))
            return false;

        return TryParseContent(content, span, sourceLanguageSetting, out parsed, out error);
    }

    public static bool TryParseContent(
        string? rawContent,
        ContextTargetSpan span,
        string? sourceLanguageSetting,
        out ParsedContextExplain? parsed,
        out string? error)
    {
        parsed = null;
        error = null;

        var stripped = ChatCompletionParser.StripThink(rawContent).Trim();
        if (stripped.Length == 0)
        {
            error = "Model returned an empty context explanation.";
            return false;
        }

        var direct = StripCodeFence(stripped);
        if (TryReadJson(direct, span, sourceLanguageSetting, out parsed))
            return true;

        var repaired = StudyCardParser.RepairJson(stripped);
        if (TryReadJson(repaired, span, sourceLanguageSetting, out parsed))
            return true;

        error = ErrorText.En("Err_Unreadable");
        return false;
    }

    private static bool TryReadJson(
        string json,
        ContextTargetSpan span,
        string? sourceLanguageSetting,
        out ParsedContextExplain? parsed)
    {
        parsed = null;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return false; }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            // Accept either top-level {term, meaning, evidence} or browser-style {cards:[{term, meaning, evidence}]}.
            var card = root;
            if (root.TryGetProperty("cards", out var cardsEl)
                && cardsEl.ValueKind == JsonValueKind.Array
                && cardsEl.GetArrayLength() > 0
                && cardsEl[0].ValueKind == JsonValueKind.Object)
            {
                card = cardsEl[0];
            }

            var meaning = ReadStr(card, "meaning", "definition", "explanation");
            if (meaning.Length == 0) return false;

            var term = ReadStr(card, "term", "lemma", "headword", "word");
            if (term.Length == 0) term = span.Target;

            var rawLang = ReadStr(root, "sourceLang", "lang", "language");
            if (rawLang.Length == 0) rawLang = ReadStr(card, "sourceLang", "lang", "language");
            var sourceLang = Bcp47Regex().IsMatch(rawLang)
                ? rawLang
                : StudyCardParser.InferSourceLanguage(span.Sentence, sourceLanguageSetting);

            var evidence = new List<string>();
            if (card.TryGetProperty("evidence", out var evEl))
            {
                if (evEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in evEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            var s = item.GetString();
                            if (s is not null) evidence.Add(s);
                        }
                    }
                }
                else if (evEl.ValueKind == JsonValueKind.String)
                {
                    var s = evEl.GetString();
                    if (s is not null) evidence.Add(s);
                }
            }

            parsed = new ParsedContextExplain(term, meaning, evidence, sourceLang);
            return true;
        }
    }

    private static string StripCodeFence(string text)
    {
        var s = text.Trim();
        if (s.StartsWith("```", StringComparison.Ordinal))
        {
            var nl = s.IndexOf('\n');
            if (nl >= 0) s = s[(nl + 1)..];
            if (s.EndsWith("```", StringComparison.Ordinal)) s = s[..^3];
        }
        return s.Trim();
    }

    private static string ReadStr(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var v = (prop.GetString() ?? string.Empty).Trim();
                if (v.Length > 0) return v;
            }
        }
        return string.Empty;
    }
}
