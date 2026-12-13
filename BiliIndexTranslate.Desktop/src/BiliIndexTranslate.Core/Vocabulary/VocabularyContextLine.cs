namespace BiliIndexTranslate.Core.Vocabulary;

/// <summary>One piece of a saved sentence: text that is shown in bold (the chosen word), highlighted (a clue phrase), both or neither.</summary>
public sealed record VocabularyContextSegment(string Text, bool Bold, bool Highlight);

/// <summary>
/// A saved sentence cut into <see cref="VocabularyContextSegment"/>s for the details area. The chosen word (Start..End) is bold and
/// the clue phrases (Evidence, first place each is found) are highlighted. An index outside the text, or a clue that is not in the
/// text, marks nothing: the sentence is always shown in full, and the segments always add up to the original text.
/// </summary>
public sealed record VocabularyContextLine(string Text, IReadOnlyList<VocabularyContextSegment> Segments)
{
    public static VocabularyContextLine For(VocabularyContext context)
    {
        var text = context.Text ?? string.Empty;
        var marks = new List<(int Start, int End)>();
        foreach (var phrase in context.Evidence ?? [])
        {
            if (string.IsNullOrEmpty(phrase)) continue;
            var at = text.IndexOf(phrase, StringComparison.Ordinal);
            if (at >= 0) marks.Add((at, at + phrase.Length));
        }
        var hasBold = context.Start >= 0
                      && context.Start < context.End
                      && context.End <= text.Length
                      && !VocabularyContext.SplitsSurrogatePair(text, context.Start)
                      && !VocabularyContext.SplitsSurrogatePair(text, context.End);

        var cuts = new SortedSet<int> { 0, text.Length };
        foreach (var (a, b) in marks) { cuts.Add(a); cuts.Add(b); }
        if (hasBold) { cuts.Add(context.Start); cuts.Add(context.End); }

        var points = cuts.ToArray();
        var segments = new List<VocabularyContextSegment>();
        for (var i = 0; i + 1 < points.Length; i++)
        {
            int a = points[i], b = points[i + 1];
            var bold = hasBold && a >= context.Start && b <= context.End;
            var highlight = marks.Any(m => a >= m.Start && b <= m.End);
            segments.Add(new VocabularyContextSegment(text[a..b], bold, highlight));
        }
        return new VocabularyContextLine(text, segments);
    }
}
