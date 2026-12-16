using System.Text.RegularExpressions;

namespace BiliIndexTranslate.Core.ContextExplain;

/// <summary>
/// Extracts and validates a single sentence and UTF-16 [start, end) target span strictly within the user's
/// already-selected paragraph. Never reads outside the provided text and never rewrites the sentence.
/// </summary>
public static partial class ContextSentenceExtractor
{
    // Common abbreviations whose trailing period does not terminate a sentence (includes month abbreviations such as Jan./Dec.).
    [GeneratedRegex(
        @"(?:^|[\s(""'“‘])(?:mr|mrs|ms|dr|prof|sr|jr|st|mt|vs|cf|e\.g|i\.e|u\.s|u\.k|jan|feb|mar|apr|aug|sept|sep|oct|nov|dec)\.$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AbbreviationEndingRegex();

    /// <summary>
    /// Validates an explicit (sentence, target, start, end) tuple using exact UTF-16 code-unit slicing.
    /// </summary>
    public static ContextExtractionResult ValidateSpan(
        string? sentence,
        string? target,
        int start,
        int end,
        bool allowWholeSentence = true)
    {
        if (string.IsNullOrWhiteSpace(sentence))
            return ContextExtractionResult.Fail(ContextSelectionFailureReason.EmptySentence, "Sentence is empty.");

        if (sentence.Length > ContextExplainProtocol.MaxSentenceChars)
            return ContextExtractionResult.Fail(
                ContextSelectionFailureReason.SentenceTooLong,
                $"Sentence length {sentence.Length} exceeds {ContextExplainProtocol.MaxSentenceChars} UTF-16 units.");

        if (string.IsNullOrWhiteSpace(target))
            return ContextExtractionResult.Fail(ContextSelectionFailureReason.EmptySelection, "Target is empty.");

        if (target.Length > ContextExplainProtocol.MaxTargetChars)
            return ContextExtractionResult.Fail(
                ContextSelectionFailureReason.TargetTooLong,
                $"Target length {target.Length} exceeds {ContextExplainProtocol.MaxTargetChars} UTF-16 units.");

        if (start < 0 || end <= start || end > sentence.Length
            || Vocabulary.VocabularyContext.SplitsSurrogatePair(sentence, start)
            || Vocabulary.VocabularyContext.SplitsSurrogatePair(sentence, end))
            return ContextExtractionResult.Fail(
                ContextSelectionFailureReason.OutOfBounds,
                $"Span [{start}, {end}) is outside [0, {sentence.Length}) or splits a UTF-16 surrogate pair.");

        var slice = sentence.Substring(start, end - start);
        if (!string.Equals(slice, target, StringComparison.Ordinal))
            return ContextExtractionResult.Fail(
                ContextSelectionFailureReason.TargetMismatch,
                $"Slice '{slice}' at [{start}, {end}) does not match target '{target}'.");

        if (!allowWholeSentence)
        {
            var lead = LeadingWhitespaceCount(sentence);
            var trimmedLen = sentence.Trim().Length;
            if (start <= lead && end >= lead + trimmedLen)
                return ContextExtractionResult.Fail(
                    ContextSelectionFailureReason.WholeSentenceSelected,
                    "Selection covers the entire sentence; select a word or shorter phrase inside it.");
        }

        return ContextExtractionResult.Success(new ContextTargetSpan(sentence, target, start, end));
    }

    /// <summary>
    /// Extracts the single sentence containing [<paramref name="targetStart"/>, <paramref name="targetEnd"/>)
    /// from an already-selected paragraph. Rejects cross-sentence selections and selections outside limits.
    /// </summary>
    public static ContextExtractionResult ExtractFromParagraph(string? paragraph, int targetStart, int targetEnd)
    {
        if (string.IsNullOrWhiteSpace(paragraph))
            return ContextExtractionResult.Fail(ContextSelectionFailureReason.EmptySentence, "Paragraph is empty.");

        if (targetStart < 0 || targetEnd <= targetStart || targetEnd > paragraph.Length)
            return ContextExtractionResult.Fail(
                ContextSelectionFailureReason.OutOfBounds,
                $"Target span [{targetStart}, {targetEnd}) is outside [0, {paragraph.Length}).");

        // Trim leading/trailing whitespace on the target span itself while keeping exact UTF-16 offsets.
        var s = targetStart;
        var e = targetEnd;
        while (s < e && char.IsWhiteSpace(paragraph[s])) s++;
        while (e > s && char.IsWhiteSpace(paragraph[e - 1])) e--;
        if (s >= e)
            return ContextExtractionResult.Fail(ContextSelectionFailureReason.EmptySelection, "Target selection is blank.");

        if (e - s > ContextExplainProtocol.MaxTargetChars)
            return ContextExtractionResult.Fail(
                ContextSelectionFailureReason.TargetTooLong,
                $"Target length {e - s} exceeds {ContextExplainProtocol.MaxTargetChars} UTF-16 units.");

        var segments = SplitSentences(paragraph);
        foreach (var (segStart, segEnd) in segments)
        {
            if (s < segStart || s >= segEnd) continue;
            if (e > segEnd)
                return ContextExtractionResult.Fail(
                    ContextSelectionFailureReason.SpansMultipleSentences,
                    "Selected target crosses a sentence boundary; select a single sentence manually.");

            // Trim outer whitespace from the sentence while keeping internal text verbatim.
            var sentStart = segStart;
            var sentEnd = segEnd;
            while (sentStart < sentEnd && char.IsWhiteSpace(paragraph[sentStart])) sentStart++;
            while (sentEnd > sentStart && char.IsWhiteSpace(paragraph[sentEnd - 1])) sentEnd--;

            var sentence = paragraph.Substring(sentStart, sentEnd - sentStart);
            var relStart = s - sentStart;
            var relEnd = e - sentStart;
            var target = sentence.Substring(relStart, relEnd - relStart);
            return ValidateSpan(sentence, target, relStart, relEnd, allowWholeSentence: false);
        }

        return ContextExtractionResult.Fail(ContextSelectionFailureReason.OutOfBounds, "Target does not fall inside any sentence.");
    }

    /// <summary>
    /// Locates a target phrase inside an already-selected paragraph when the caller only has the phrase string.
    /// Rejects ambiguous phrases that appear more than once so the reader can disambiguate manually.
    /// </summary>
    public static ContextExtractionResult ExtractByPhraseInParagraph(string? paragraph, string? phrase)
    {
        if (string.IsNullOrWhiteSpace(paragraph))
            return ContextExtractionResult.Fail(ContextSelectionFailureReason.EmptySentence, "Paragraph is empty.");

        if (string.IsNullOrWhiteSpace(phrase))
            return ContextExtractionResult.Fail(ContextSelectionFailureReason.EmptySelection, "Target phrase is empty.");

        var trimmed = phrase.Trim();
        var first = paragraph.IndexOf(trimmed, StringComparison.Ordinal);
        if (first < 0)
            return ContextExtractionResult.Fail(ContextSelectionFailureReason.TargetMismatch, "Target phrase was not found in the selected text.");

        var second = paragraph.IndexOf(trimmed, first + 1, StringComparison.Ordinal);
        if (second >= 0)
            return ContextExtractionResult.Fail(
                ContextSelectionFailureReason.AmbiguousTargetInSelection,
                "Target phrase appears more than once in the selection; please pick the exact occurrence.");

        return ExtractFromParagraph(paragraph, first, first + trimmed.Length);
    }

    /// <summary>Splits text into half-open [Start, End) sentence spans in UTF-16 code units.</summary>
    public static IReadOnlyList<(int Start, int End)> SplitSentences(string text)
    {
        var result = new List<(int Start, int End)>();
        if (string.IsNullOrEmpty(text)) return result;

        var start = 0;
        var i = 0;
        while (i < text.Length)
        {
            var ch = text[i];

            // Blank line separates paragraphs/sentences unambiguously.
            if (ch == '\r' || ch == '\n')
            {
                var next = i + (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n' ? 2 : 1);
                if (next < text.Length && (text[next] == '\r' || text[next] == '\n'))
                {
                    if (i > start) result.Add((start, i));
                    while (next < text.Length && (text[next] == '\r' || text[next] == '\n')) next++;
                    start = next;
                    i = next;
                    continue;
                }
                i = next;
                continue;
            }

            if (IsSentenceTerminator(ch))
            {
                // Skip repeated terminators (e.g., "..." or "?!").
                var punctEnd = i + 1;
                while (punctEnd < text.Length && IsSentenceTerminator(text[punctEnd])) punctEnd++;

                // Decimal number (e.g., 3.14) or abbreviation followed by dot/word (e.g., U.S. / Dr. / Jan.).
                if (ch == '.' && punctEnd == i + 1)
                {
                    if (i > 0 && char.IsDigit(text[i - 1]) && punctEnd < text.Length && char.IsDigit(text[punctEnd]))
                    {
                        i = punctEnd;
                        continue;
                    }

                    var candidate = text.Substring(start, punctEnd - start);
                    if (AbbreviationEndingRegex().IsMatch(candidate))
                    {
                        i = punctEnd;
                        continue;
                    }

                    // Initialism segment such as "U.S." where next char is a letter without space.
                    if (punctEnd < text.Length && char.IsLetter(text[punctEnd]))
                    {
                        i = punctEnd;
                        continue;
                    }
                }

                // Include closing quotes/brackets immediately attached to the terminator.
                var end = punctEnd;
                while (end < text.Length && IsClosingDelimiter(text[end])) end++;

                // Full-width CJK terminators can end without following whitespace; ASCII terminators need whitespace or EOF.
                var isCjkTerminator = ch is '。' or '！' or '？';
                if (isCjkTerminator || end == text.Length || char.IsWhiteSpace(text[end]))
                {
                    result.Add((start, end));
                    var nextStart = end;
                    while (nextStart < text.Length && char.IsWhiteSpace(text[nextStart])) nextStart++;
                    start = nextStart;
                    i = nextStart;
                    continue;
                }

                i = end;
                continue;
            }

            i++;
        }

        if (start < text.Length)
            result.Add((start, text.Length));

        return result;
    }

    private static bool IsSentenceTerminator(char c) => c is '.' or '!' or '?' or '。' or '！' or '？';

    private static bool IsClosingDelimiter(char c) => c is '"' or '\'' or '”' or '’' or ')' or ']' or '」' or '』' or '】';

    private static int LeadingWhitespaceCount(string s)
    {
        var n = 0;
        while (n < s.Length && char.IsWhiteSpace(s[n])) n++;
        return n;
    }
}
