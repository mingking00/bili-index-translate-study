namespace BiliIndexTranslate.Core.ContextExplain;

/// <summary>
/// Validates model-returned evidence phrases against the original sentence using exact UTF-16 offsets.
/// Drops phrases that are empty/too long, missing verbatim, ambiguous (appear multiple times), or overlap the target
/// or an earlier accepted evidence span.
/// </summary>
public static class ContextEvidenceValidator
{
    public static ContextEvidenceValidation Validate(ContextTargetSpan span, IEnumerable<string>? rawEvidence)
    {
        var valid = new List<ContextEvidenceSpan>();
        var notFound = new List<string>();
        var ambiguous = new List<string>();
        var overlapping = new List<string>();
        var invalidLength = new List<string>();

        if (rawEvidence is null)
            return new ContextEvidenceValidation(valid, notFound, ambiguous, overlapping, invalidLength);

        var sentence = span.Sentence;
        foreach (var raw in rawEvidence)
        {
            if (valid.Count >= ContextExplainProtocol.MaxEvidenceCount) break;
            if (raw is null) continue;

            var phrase = raw.Trim();
            if (phrase.Length == 0 || phrase.Length > ContextExplainProtocol.MaxEvidenceChars)
            {
                invalidLength.Add(raw);
                continue;
            }

            var first = sentence.IndexOf(phrase, StringComparison.Ordinal);
            if (first < 0)
            {
                notFound.Add(phrase);
                continue;
            }

            var second = sentence.IndexOf(phrase, first + 1, StringComparison.Ordinal);
            if (second >= 0)
            {
                ambiguous.Add(phrase);
                continue;
            }

            var end = first + phrase.Length;
            if (Overlaps(first, end, span.Start, span.End))
            {
                overlapping.Add(phrase);
                continue;
            }

            if (valid.Any(v => Overlaps(first, end, v.Start, v.End)))
            {
                overlapping.Add(phrase);
                continue;
            }

            valid.Add(new ContextEvidenceSpan(phrase, first, end));
        }

        valid.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));
        return new ContextEvidenceValidation(valid, notFound, ambiguous, overlapping, invalidLength);
    }

    private static bool Overlaps(int aStart, int aEnd, int bStart, int bEnd)
        => aStart < bEnd && bStart < aEnd;
}
