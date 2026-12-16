using System.Text;
using System.Text.RegularExpressions;

namespace BiliIndexTranslate.Core.Translation;

/// <summary>What <see cref="GlossaryQuickEditor.UpsertRule"/> did to the glossary text.</summary>
public enum GlossaryUpsertOutcome
{
    /// <summary>The source was empty or invalid in the glossary grammar; the glossary was returned unchanged.</summary>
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
    /// True if source is a valid glossary term, single-line (no CR/LF), &lt;= <see cref="MaxQuickLockLength"/> chars after trim,
    /// contains at least one letter or digit, and translation is non-blank after trim.
    /// </summary>
    public static bool CanQuickLock(string? source, string? translation)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(translation)) return false;
        if (source.IndexOfAny(['\r', '\n']) >= 0) return false;
        var trimmed = source.Trim();
        if (trimmed.Length > MaxQuickLockLength || !IsValidSource(source)) return false;
        foreach (var rune in trimmed.EnumerateRunes())
            if (Rune.IsLetterOrDigit(rune)) return true;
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
        var wanted = StripWildcards(NormalizeSingleLine(source));
        if (wanted.Length == 0 || string.IsNullOrEmpty(rawGlossary)) return null;

        foreach (var rawLine in rawGlossary.Split('\n'))
        {
            if (!TryParseRule(rawLine, out _, out var src, out var tgt)) continue;
            if (string.Equals(src, wanted, StringComparison.OrdinalIgnoreCase))
                return new GlossaryEntry(src, tgt);
        }
        return null;
    }

    /// <summary>
    /// Adds or updates a single-line rule <paramref name="source"/> -&gt; <paramref name="target"/> (both trimmed,
    /// newlines collapsed to one space).
    /// - Blank or invalid source: returns <see cref="GlossaryUpsertOutcome.Invalid"/> and the original glossary.
    /// - Blank target: the rule locks the source onto itself (<c>source =&gt; source</c>), like a bare lock line.
    /// - Comments, blank lines and unrelated rules are preserved in order (and byte for byte).
    /// - A matching rule (OrdinalIgnoreCase) keeps its wildcard markers on update; later duplicates
    ///   for the same source are dropped. If the target already matches (Ordinal), the glossary is returned as is
    ///   with <see cref="GlossaryUpsertOutcome.Unchanged"/>.
    /// - When no rule matches, <c>source =&gt; target</c> is appended; the result uses <c>\n</c> line endings.
    /// </summary>
    public static GlossaryUpsertResult UpsertRule(string? rawGlossary, string? source, string? target)
    {
        var original = rawGlossary ?? string.Empty;
        var normalizedSource = NormalizeSingleLine(source);
        var normalizedTarget = NormalizeSingleLine(target);
        if (!IsValidSource(source))
            return new GlossaryUpsertResult(original, GlossaryUpsertOutcome.Invalid, string.Empty, normalizedTarget);

        var wanted = StripWildcards(normalizedSource);
        if (normalizedTarget.Length == 0) normalizedTarget = wanted;
        var lineText = $"{normalizedSource} => {normalizedTarget}";
        var lines = original.Split('\n');
        var firstIndex = -1;
        var duplicates = new HashSet<int>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (!TryParseRule(lines[i], out var rawSource, out var src, out var existingTarget)
                || !string.Equals(src, wanted, StringComparison.OrdinalIgnoreCase)) continue;
            if (firstIndex >= 0)
            {
                duplicates.Add(i);
                continue;
            }

            if (string.Equals(existingTarget, normalizedTarget, StringComparison.Ordinal))
                return new GlossaryUpsertResult(original, GlossaryUpsertOutcome.Unchanged, normalizedSource, normalizedTarget);

            firstIndex = i;
            if (rawSource.StartsWith('*') || rawSource.EndsWith('*'))
                lineText = $"{rawSource} => {normalizedTarget}";
        }

        if (firstIndex < 0)
        {
            var appended = AppendLine(original, lineText);
            return new GlossaryUpsertResult(appended, GlossaryUpsertOutcome.Added, normalizedSource, normalizedTarget);
        }

        var updated = Rebuild(lines, duplicates, firstIndex, lineText);
        return new GlossaryUpsertResult(updated, GlossaryUpsertOutcome.Updated, normalizedSource, normalizedTarget);
    }

    /// <summary>
    /// Removes every active (non-comment) rule whose source matches <paramref name="source"/> after trim
    /// (OrdinalIgnoreCase). Comments and unrelated lines keep their position and text.
    /// </summary>
    public static (string UpdatedGlossary, bool Removed) RemoveRule(string? rawGlossary, string? source)
    {
        var original = rawGlossary ?? string.Empty;
        var wanted = StripWildcards(NormalizeSingleLine(source));
        if (wanted.Length == 0 || original.Length == 0) return (original, false);

        var lines = original.Split('\n');
        var removed = new HashSet<int>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (TryParseRule(lines[i], out _, out var src, out _)
                && string.Equals(src, wanted, StringComparison.OrdinalIgnoreCase))
                removed.Add(i);
        }
        return removed.Count == 0 ? (original, false) : (Rebuild(lines, removed), true);
    }

    // Emit each kept line's original separator only when another kept line follows.
    private static string Rebuild(string[] lines, HashSet<int> removed, int replaceIndex = -1, string? replacement = null)
    {
        var result = new StringBuilder();
        var separator = string.Empty;
        for (var i = 0; i < lines.Length; i++)
        {
            if (removed.Contains(i)) continue;
            var line = lines[i];
            var crlf = i < lines.Length - 1 && line.EndsWith('\r');
            result.Append(separator);
            if (i == replaceIndex) result.Append(replacement);
            else result.Append(line, 0, crlf ? line.Length - 1 : line.Length);
            separator = crlf ? "\r\n" : "\n";
        }
        return result.ToString();
    }

    private static bool IsComment(string line) =>
        line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal);

    private static bool IsValidSource(string? source)
    {
        // Check tabs before trimming. '=' also covers the '=>' separator.
        if (source is null || source.IndexOfAny(['=', '→', '\t']) >= 0
            || source.Contains("->", StringComparison.Ordinal)) return false;
        var trimmed = source.Trim();
        return !IsComment(trimmed) && StripWildcards(trimmed).Length > 0;
    }

    private static string StripWildcards(string source) => source.Trim('*').Trim();

    // GlossaryEngine trims the whole line (including CR) before parsing pairs or bare locks.
    private static bool TryParseRule(string line, out string rawSource, out string source, out string target)
    {
        line = line.Trim();
        if (line.Length == 0 || IsComment(line))
        {
            rawSource = source = target = string.Empty;
            return false;
        }

        var match = ArrowSeparatorRegex().Match(line);
        rawSource = match.Success ? match.Groups[1].Value.Trim() : line;
        source = StripWildcards(rawSource);
        target = match.Success ? match.Groups[2].Value.Trim() : source;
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
