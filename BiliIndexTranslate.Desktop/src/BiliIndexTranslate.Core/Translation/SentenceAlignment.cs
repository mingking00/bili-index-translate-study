namespace BiliIndexTranslate.Core.Translation;

/// <summary>Half-open UTF-16 offsets into the original, unnormalized text.</summary>
public sealed record AlignedSentence(int Index, int Start, int End, string Text);

public static class SentenceAlignment
{
    private static readonly string[] Abbreviations = ["Dr.", "Mr.", "Mrs.", "Ms.", "e.g.", "i.e.", "vs.", "etc."];

    public static IReadOnlyList<AlignedSentence> Split(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var sentences = new List<AlignedSentence>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is '\r' or '\n' or '\u2028' or '\u2029')
            {
                Add(i);
                start = i + 1;
                continue;
            }
            if (!IsTerminal(ch)) continue;

            // Chinese sentences normally have no separating space. For Latin punctuation,
            // require a boundary so internal periods (including decimals) stay intact.
            var first = i;
            while (i + 1 < text.Length && IsTerminal(text[i + 1])) i++;
            var end = i + 1;
            if (text[i] is '.' or '?' or '!' && end < text.Length && !char.IsWhiteSpace(text[end]) && !IsClosing(text[end]))
                continue;
            if (first == i && ch == '.' && IsAbbreviation(text.AsSpan(start, end - start))) continue;
            while (end < text.Length && IsClosing(text[end])) end++;
            Add(end);
            start = end;
            i = end - 1;
        }
        Add(text.Length);
        return sentences;

        void Add(int end)
        {
            while (start < end && char.IsWhiteSpace(text[start])) start++;
            while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
            if (end > start) sentences.Add(new(sentences.Count, start, end, text[start..end]));
        }
    }

    public static IReadOnlyList<(AlignedSentence Source, AlignedSentence Translation)>? TryAlign(string? source, string? translation)
    {
        var originals = Split(source);
        if (originals.Count < 2) return null;
        var translations = Split(translation);
        return originals.Count == translations.Count ? originals.Zip(translations).ToArray() : null;
    }

    private static bool IsTerminal(char ch) => ch is '.' or '?' or '!' or '。' or '？' or '！';
    private static bool IsClosing(char ch) => ch is '"' or '\'' or '”' or '’' or '」' or '』' or ')' or '）' or ']' or '》';

    private static bool IsAbbreviation(ReadOnlySpan<char> prefix)
    {
        foreach (var abbreviation in Abbreviations)
        {
            var offset = prefix.Length - abbreviation.Length;
            if (prefix.EndsWith(abbreviation, StringComparison.OrdinalIgnoreCase) && (offset == 0 || !char.IsLetter(prefix[offset - 1])))
                return true;
        }
        return false;
    }
}
