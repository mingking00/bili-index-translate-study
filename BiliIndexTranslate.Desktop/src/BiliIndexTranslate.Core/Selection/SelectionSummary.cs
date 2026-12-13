using System.Text.RegularExpressions;
using BiliIndexTranslate.Core.Geometry;

namespace BiliIndexTranslate.Core.Selection;

public static partial class SelectionSummary
{
    // Count English contractions, possessives and hyphenated compounds as one word.
    [GeneratedRegex(@"[A-Za-z0-9]+(?:['’\-][A-Za-z0-9]+)*")]
    private static partial Regex Word();

    public static int EnglishWords(string text)
    {
        foreach (var c in text)
            if (!char.IsAscii(c) && char.IsLetter(c)) return 0; // use a character count for mixed scripts
        return Word().Count(text);
    }

    /// <summary>Normalize line endings to LF and trim outer whitespace while preserving all internal spacing and punctuation.</summary>
    public static string NormalizeLineEndings(string? text)
        => (text ?? string.Empty).ReplaceLineEndings("\n").Trim();

    /// <summary>True when two selections carry the same text after normalizing CRLF/LF and outer whitespace.</summary>
    public static bool IsEquivalentText(string? a, string? b)
        => string.Equals(NormalizeLineEndings(a), NormalizeLineEndings(b), StringComparison.Ordinal);

    // Only a mismatch between the gesture and the reported selection warrants a second probe.
    public static bool IsShortRead(PxPoint start, PxPoint end, SelectionSnapshot selection)
    {
        if (selection.Origin != SelectionOrigin.UiAutomation || selection.Anchor is { IsMultiLine: true }) return false;
        var width = selection.AnchoredAtPointer ? 0 : selection.Anchor?.Union.Width ?? 0;
        var height = selection.Anchor?.LineHeight ?? 0;
        var longDrag = Math.Abs(end.X - start.X) > width + Math.Max(40, height * 2)
            || Math.Abs(end.Y - start.Y) > Math.Max(28, height * 2);
        return longDrag && EnglishWords(selection.Text) == 1;
    }
}
