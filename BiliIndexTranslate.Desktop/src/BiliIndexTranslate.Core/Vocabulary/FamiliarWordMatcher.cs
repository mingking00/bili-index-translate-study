using System.Globalization;
using System.Text;
using BiliIndexTranslate.Core.ContextExplain;

namespace BiliIndexTranslate.Core.Vocabulary;

/// <summary>One headword, its senses in priority order and a possible new sentence. The store stamps the save time.</summary>
public sealed record FamiliarWordMatch(IReadOnlyList<VocabularyEntry> Senses, VocabularyContext? Context);

public static class FamiliarWordMatcher
{
    public static IReadOnlyList<FamiliarWordMatch> Match(string? source, IReadOnlyList<VocabularyEntry> entries, int maxMatches = 3)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (string.IsNullOrWhiteSpace(source) || maxMatches <= 0) return [];

        var normalized = VocabularyEntry.NormalizeText(source);
        var hits = new List<(VocabularyEntry Entry, int Start, int End, string Term)>();
        foreach (var entry in entries)
        {
            if (entry.Kind != VocabularyKind.Word) continue;
            var term = VocabularyEntry.NormalizeText(entry.Text);
            if (term.Length == 0 || term.Length > source.Length || term.Equals(normalized, StringComparison.OrdinalIgnoreCase)) continue;
            if (Find(source, term) is { } span) hits.Add((entry, span.Start, span.End, term));
        }

        // Group after ranking so the strongest sense determines the pill's position. Only split the
        // paragraph for surfaced words, never once per entry in a potentially large book.
        return hits.OrderByDescending(h => h.Entry.Review?.Wrong ?? 0)
            .ThenBy(h => h.Entry.Review is { Wrong: > 0 } r ? ContextReviewPlanner.ParseLastReviewedMs(r.LastAt) : 0)
            .ThenBy(h => h.Entry.Review is { Right: > 0, Wrong: 0 })
            .ThenByDescending(h => h.Entry.AddedAt)
            .ThenBy(h => h.Entry.Id, StringComparer.Ordinal)
            .GroupBy(h => h.Term, StringComparer.OrdinalIgnoreCase)
            .Take(maxMatches)
            .Select(group =>
            {
                var first = group.First();
                var span = ContextSentenceExtractor.ExtractFromParagraph(source, first.Start, first.End).Span;
                var context = span is null ? null : VocabularyContext.Check(new VocabularyContext
                {
                    Text = span.Sentence, Start = span.Start, End = span.End, AddedAt = default,
                });
                return new FamiliarWordMatch(group.Select(h => h.Entry).DistinctBy(e => e.Id).ToArray(), context);
            }).ToArray();
    }

    private static (int Start, int End)? Find(string source, string term)
    {
        var space = term.IndexOf(' ');
        var prefix = space < 0 ? term : term[..space];
        var start = source.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        var substring = term.EnumerateRunes().Any(IsUnsegmented);
        var plain = !substring && term.All(char.IsLetter);
        for (; start >= 0; start = source.IndexOf(prefix, start + 1, StringComparison.OrdinalIgnoreCase))
        {
            if (!substring && start > 0 && IsWordPart(source, start - 1)) continue;
            var end = start + prefix.Length;
            if (space >= 0 && !MatchPhrase(source, term, space, ref end)) continue;
            if (substring) return (start, end);
            if (plain)
            {
                var suffix = source.AsSpan(end);
                if (suffix.StartsWith("es", StringComparison.OrdinalIgnoreCase)
                    || suffix.StartsWith("'s", StringComparison.OrdinalIgnoreCase)
                    || suffix.StartsWith("’s", StringComparison.OrdinalIgnoreCase)) end += 2;
                else if (suffix is ['s' or 'S', ..]) end++;
            }
            if (end == source.Length || !IsWordPart(source, end)) return (start, end);
        }
        return null;
    }

    // Consume whitespace in the original text so a line break in a phrase never shifts the UTF-16 span.
    private static bool MatchPhrase(string source, string term, int space, ref int end)
    {
        while (space >= 0)
        {
            if (end == source.Length || !char.IsWhiteSpace(source[end])) return false;
            while (end < source.Length && char.IsWhiteSpace(source[end])) end++;
            var next = term.IndexOf(' ', space + 1);
            var word = term.AsSpan((space + 1)..(next < 0 ? term.Length : next));
            if (!source.AsSpan(end).StartsWith(word, StringComparison.OrdinalIgnoreCase)) return false;
            end += word.Length;
            space = next;
        }
        return true;
    }

    private static bool IsWordPart(string text, int index)
    {
        if (VocabularyContext.SplitsSurrogatePair(text, index)) index--;
        return char.IsLetterOrDigit(text, index) || char.GetUnicodeCategory(text, index) is
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.ConnectorPunctuation;
    }

    // Han, kana, Hangul and Southeast Asian scripts commonly written without spaces between words.
    private static bool IsUnsegmented(Rune rune) => rune.Value is
        >= 0x0E00 and <= 0x0EFF or >= 0x1000 and <= 0x109F or >= 0x1100 and <= 0x11FF or
        >= 0x1780 and <= 0x17FF or >= 0x3040 and <= 0x31FF or >= 0x3400 and <= 0x9FFF or
        >= 0xAC00 and <= 0xD7AF or >= 0xF900 and <= 0xFAFF or >= 0xFF66 and <= 0xFF9F or
        >= 0x20000 and <= 0x323AF;
}
