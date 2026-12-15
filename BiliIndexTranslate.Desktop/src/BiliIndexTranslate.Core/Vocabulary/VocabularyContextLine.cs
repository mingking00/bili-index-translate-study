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
    public DateTimeOffset AddedAt { get; init; }

    public static VocabularyContextLine For(VocabularyContext context)
        => Split(context.Text ?? string.Empty, context.Start, context.End, context.Evidence ?? [], cloze: false)
            with { AddedAt = context.AddedAt };

    /// <summary>Mark clues in the original sentence before replacing the target with a single bold blank.</summary>
    public static VocabularyContextLine ForReview(ContextReviewQuestion question, bool revealed, bool restoreCloze = false)
    {
        if (question.Mode == ContextReviewMode.LegacyFlip)
            return new(question.PromptText, [new(question.PromptText, Bold: false, Highlight: false)]);

        return Split(question.Sentence, question.Start, question.End, revealed ? question.Evidence : [],
            question.Mode == ContextReviewMode.Cloze && !(revealed && restoreCloze));
    }

    private static VocabularyContextLine Split(string text, int start, int end, IReadOnlyList<string> evidence, bool cloze)
    {
        bool ValidRange(int a, int b) => a >= 0 && a < b && b <= text.Length
            && !VocabularyContext.SplitsSurrogatePair(text, a) && !VocabularyContext.SplitsSurrogatePair(text, b);

        var marks = new List<(int Start, int End)>();
        foreach (var phrase in evidence)
        {
            if (string.IsNullOrEmpty(phrase)) continue;
            var at = text.IndexOf(phrase, StringComparison.Ordinal);
            if (ValidRange(at, at + phrase.Length)) marks.Add((at, at + phrase.Length));
        }
        var hasTarget = ValidRange(start, end);
        var cuts = new SortedSet<int> { 0, text.Length };
        foreach (var (a, b) in marks) { cuts.Add(a); cuts.Add(b); }
        if (hasTarget) { cuts.Add(start); cuts.Add(end); }

        var points = cuts.ToArray();
        var segments = new List<VocabularyContextSegment>();
        for (var i = 0; i + 1 < points.Length; i++)
        {
            int a = points[i], b = points[i + 1];
            var target = hasTarget && a >= start && b <= end;
            if (cloze && target)
            {
                if (a == start) segments.Add(new(ContextReviewPlanner.ClozeBlank, Bold: true, Highlight: false));
                continue;
            }
            var highlight = marks.Any(m => a >= m.Start && b <= m.End);
            segments.Add(new VocabularyContextSegment(text[a..b], target, highlight));
        }
        var display = cloze && hasTarget ? ContextReviewPlanner.FormatCloze(text, start, end) : text;
        return new VocabularyContextLine(display, segments);
    }
}
