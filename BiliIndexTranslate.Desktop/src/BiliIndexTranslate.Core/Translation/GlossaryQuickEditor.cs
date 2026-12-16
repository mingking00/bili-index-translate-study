using System.Text;
using System.Text.RegularExpressions;

namespace BiliIndexTranslate.Core.Translation;

/// <summary>What <see cref="GlossaryQuickEditor.UpsertRule"/> did to the glossary text.</summary>
public enum GlossaryUpsertOutcome
{
    /// <summary>The source was empty after normalization; the glossary was returned unchanged.</summary>
    Invalid,

    /// <summary>No rule for the source existed; a new rule was appended.</summary>
    Added,

    /// <summary>The existing rule was given a new target (duplicates are dropped).</summary>
    Updated,

    /// <summary>The existing rule already had that target; the glossary was returned unchanged.</summary>
    Unchanged,
}

/// <summary>A rule upsert: the whole glossary text, what changed, and the normalized pair.</summary>
public sealed record GlossaryUpsertResult(
    string UpdatedGlossary,
    GlossaryUpsertOutcome Outcome,
    string NormalizedSource,
    string NormalizedTarget);

/// <summary>
/// Pure, line-preserving edits for the quick-lock glossary editor. The parsing rules (separators, comments,
/// <c>*wildcards*</c>, bare no-translate lines, case-insensitive de-duplication) follow
/// <see cref="GlossaryEngine"/> exactly, and untouched lines are written back byte for byte.
/// </summary>
public static partial class GlossaryQuickEditor
{
    public const int MaxQuickLockLength = 48;

    // Same separators as GlossaryEngine's ArrowSeparatorRegex: the first separator on the line splits source and target.
    [GeneratedRegex(@"^(.*?)\s*(?:=>|->|→|\t|=)\s*(.+)$")]
    private static partial Regex ArrowSeparatorRegex();

    /// <summary>
    /// True if source is non-blank, single-line (no CR/LF), &lt;= <see cref="MaxQuickLockLength"/> chars after trim,
    /// contains at least one letter or digit, and translation is non-blank after trim.
    /// </summary>
    public static bool CanQuickLock(string? source, string? translation)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(translation)) return false;
        if (source.IndexOfAny(['\r', '\n']) >= 0) return false;
        var trimmed = source.Trim();
        if (trimmed.Length > MaxQuickLockLength) return false;
        foreach (var c in trimmed)
            if (char.IsLetterOrDigit(c)) return true;
        return false;
    }

    /// <summary>
    /// Finds the first active (non-comment) rule whose source equals <paramref name="source"/> after trim
    /// (OrdinalIgnoreCase). Each line's source is parsed exactly as GlossaryEngine parses it: the text before the
    /// first separator is the source, and a bare no-translate lock line's whole text is its source. Returns null
    /// when there is no such rule, or the source is blank.
    /// </summary>
    public static GlossaryEntry? FindExactRule(string? rawGlossary, string? source)
    {
        var wanted = NormalizeSingleLine(source);
        if (wanted.Length == 0 || string.IsNullOrEmpty(rawGlossary)) return null;

        foreach (var rawLine in rawGlossary.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
                continue;

            if (!TryParseRule(line, out var src, out var tgt)) continue;
            if (string.Equals(src, wanted, StringComparison.OrdinalIgnoreCase))
                return new GlossaryEntry(src, tgt);
        }
        return null;
    }

    /// <summary>
    /// Adds or updates a single-line rule <paramref name="source"/> -&gt; <paramref name="target"/> (both trimmed,
    /// newlines collapsed to one space).
    /// - Blank source: returns <see cref="GlossaryUpsertOutcome.Invalid"/> and the original glossary.
    /// - Blank target: the rule locks the source onto itself (<c>source =&gt; source</c>), like a bare lock line.
    /// - Comments, blank lines and unrelated rules are preserved in order (and byte for byte).
    /// - A matching rule (OrdinalIgnoreCase) is replaced in place with <c>source =&gt; target</c>; later duplicates
    ///   for the same source are dropped. If the target already matches (Ordinal), the glossary is returned as is
    ///   with <see cref="GlossaryUpsertOutcome.Unchanged"/>.
    /// - When no rule matches, <c>source =&gt; target</c> is appended; the result uses <c>\n</c> line endings.
    /// </summary>
    public static GlossaryUpsertResult UpsertRule(string? rawGlossary, string? source, string? target)
    {
        var original = rawGlossary ?? string.Empty;
        var normalizedSource = NormalizeSingleLine(source);
        var normalizedTarget = NormalizeSingleLine(target);
        if (normalizedSource.Length == 0)
            return new GlossaryUpsertResult(original, GlossaryUpsertOutcome.Invalid, string.Empty, normalizedTarget);

        if (normalizedTarget.Length == 0) normalizedTarget = normalizedSource;
        var lineText = $"{normalizedSource} => {normalizedTarget}";
        if (original.Length == 0)
            return new GlossaryUpsertResult(lineText, GlossaryUpsertOutcome.Added, normalizedSource, normalizedTarget);

        var split = SplitLines(original);
        var firstIndex = -1;
        var duplicates = new List<int>();
        for (var i = 0; i < split.Count; i++)
        {
            if (split[i].Kind != LineKind.Text || !TryParseRule(split[i].Line, out var src, out _)) continue;
            if (!string.Equals(src, normalizedSource, StringComparison.OrdinalIgnoreCase)) continue;
            if (firstIndex < 0) firstIndex = i;
            else duplicates.Add(i);
        }

        if (firstIndex < 0)
        {
            var appended = AppendLine(original, lineText);
            return new GlossaryUpsertResult(appended, GlossaryUpsertOutcome.Added, normalizedSource, normalizedTarget);
        }

        // The target check uses the existing rule's target exactly as GlossaryEngine parses it.
        _ = TryParseRule(split[firstIndex].Line, out _, out var existingTarget);
        if (string.Equals(existingTarget, normalizedTarget, StringComparison.Ordinal))
            return new GlossaryUpsertResult(original, GlossaryUpsertOutcome.Unchanged, normalizedSource, normalizedTarget);

        // Rebuild with '\n' between the kept parts only: a dropped line must not leave an extra separator behind.
        var result = new StringBuilder(original.Length + lineText.Length);
        var wroteAny = false;
        for (var i = 0; i < split.Count; i++)
        {
            string piece;
            if (i == firstIndex) piece = lineText;
            else if (duplicates.Contains(i)) continue;
            else piece = split[i].Line;
            if (wroteAny) result.Append('\n');
            result.Append(piece);
            wroteAny = true;
        }
        return new GlossaryUpsertResult(result.ToString(), GlossaryUpsertOutcome.Updated, normalizedSource, normalizedTarget);
    }

    /// <summary>
    /// Removes every active (non-comment) rule whose source matches <paramref name="source"/> after trim
    /// (OrdinalIgnoreCase). Comments and unrelated lines keep their position and text.
    /// </summary>
    public static (string UpdatedGlossary, bool Removed) RemoveRule(string? rawGlossary, string? source)
    {
        var original = rawGlossary ?? string.Empty;
        var wanted = NormalizeSingleLine(source);
        if (wanted.Length == 0 || original.Length == 0) return (original, false);

        var split = SplitLines(original);
        var kept = new List<string>(split.Count);
        var removed = false;
        foreach (var part in split)
        {
            if (part.Kind == LineKind.Text && TryParseRule(part.Line, out var src, out _)
                && string.Equals(src, wanted, StringComparison.OrdinalIgnoreCase))
            {
                removed = true;
                continue;
            }
            kept.Add(part.Line);
        }
        if (!removed) return (original, false);

        // Keep the exact separators: join the kept parts with '\n', dropping a trailing empty part only when the
        // original ended with '\n' and nothing after it was kept.
        var result = new StringBuilder(original.Length);
        var wroteAny = false;
        for (var i = 0; i < kept.Count; i++)
        {
            if (wroteAny) result.Append('\n');
            result.Append(kept[i]);
            wroteAny = true;
        }
        return (result.ToString(), true);
    }

    private enum LineKind
    {
        Text,
        Comment,
        Empty,
    }

    private readonly record struct LinePart(string Line, LineKind Kind);

    // Splits on '\n' alone (the line ending GlossaryEngine splits on) and keeps every '\r' in the text, so untouched
    // lines are written back unchanged. The join in UpsertRule/RemoveRule rebuilds the exact '\n' separators.
    private static List<LinePart> SplitLines(string text)
    {
        var parts = new List<LinePart>();
        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i != text.Length && text[i] != '\n') continue;
            var line = text[start..i];
            parts.Add(new LinePart(line, KindOf(line)));
            start = i + 1;
        }
        return parts;
    }

    private static LineKind KindOf(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0) return LineKind.Empty;
        if (trimmed.StartsWith('#') || trimmed.StartsWith("//", StringComparison.Ordinal)) return LineKind.Comment;
        return LineKind.Text;
    }

    // Mirrors GlossaryEngine.Load: an arrow pair (the first separator splits) or a bare no-translate lock line;
    // "*" on either end only changes matching, so it is trimmed from the source here too.
    private static bool TryParseRule(string line, out string source, out string target)
    {
        var m = ArrowSeparatorRegex().Match(line);
        if (m.Success)
        {
            source = m.Groups[1].Value.Trim();
            target = m.Groups[2].Value.Trim();
        }
        else
        {
            source = line;
            target = line;
        }

        source = source.TrimStart('*').TrimEnd('*').Trim();
        if (!m.Success) target = source;
        return source.Length > 0 && target.Length > 0;
    }

    private static string AppendLine(string original, string line)
    {
        if (original.Length == 0) return line;
        return original.EndsWith('\n') ? original + line : original + "\n" + line;
    }

    // Trims and collapses every CR/LF to a single space, so the rule stays on one line.
    private static string NormalizeSingleLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var c in text.Trim())
        {
            if (c is '\r' or '\n')
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

}
