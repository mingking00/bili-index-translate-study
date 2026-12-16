using System.Globalization;
using System.Text.Json.Serialization;

namespace BiliIndexTranslate.Core.Vocabulary;

/// <summary>
/// A sentence a word was met in (schema version 2). <see cref="Start"/> and <see cref="End"/> are UTF-16 indexes of the
/// selected word inside <see cref="Text"/> (the same indexes a JavaScript string has). Only the structure is checked when
/// a book is read: an index outside the text is data we keep, it just is not highlighted.
/// </summary>
public sealed record VocabularyContext
{
    public const int MaxTextLength = 600;
    public const int MaxEvidence = 3;
    public const int MaxEvidenceLength = 80;

    /// <summary>Most contexts one entry (one sense) keeps.</summary>
    public const int MaxPerEntry = 5;

    public string Text { get; init; } = string.Empty;
    public int Start { get; init; }
    public int End { get; init; }

    /// <summary>Phrases of the sentence that support the meaning (at most 3, each at most 80 characters).</summary>
    public IReadOnlyList<string> Evidence { get; init; } = [];

    public DateTimeOffset AddedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>True when <paramref name="index"/> falls strictly between a UTF-16 high surrogate and low surrogate.</summary>
    public static bool SplitsSurrogatePair(string? text, int index)
        => text is not null
           && index > 0
           && index < text.Length
           && char.IsHighSurrogate(text[index - 1])
           && char.IsLowSurrogate(text[index]);

    /// <summary>
    /// The context as it may be stored, or null when it cannot be: a blank text or one over 600 characters, indexes
    /// that are not 0 &lt;= start &lt; end &lt;= text length or split a UTF-16 surrogate pair, more than 3 evidence phrases
    /// or a phrase over 80 characters. Evidence is trimmed and blank phrases are left out.
    /// </summary>
    public static VocabularyContext? Check(VocabularyContext? context)
    {
        if (context is null) return null;
        var text = context.Text;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxTextLength) return null;
        if (context.Start < 0 || context.Start >= context.End || context.End > text.Length) return null;
        if (SplitsSurrogatePair(text, context.Start) || SplitsSurrogatePair(text, context.End)) return null;
        var evidence = context.Evidence ?? [];
        if (evidence.Count > MaxEvidence || evidence.Any(e => e is null || e.Length > MaxEvidenceLength)) return null;
        return context with { Evidence = evidence.Select(e => e.Trim()).Where(e => e.Length > 0).ToArray() };
    }

    /// <summary>The same sentence (case and white space do not matter).</summary>
    public bool IsSameSentenceAs(VocabularyContext other)
        => string.Equals(VocabularyEntry.NormalizeText(Text), VocabularyEntry.NormalizeText(other.Text), StringComparison.OrdinalIgnoreCase);
}

/// <summary>How often the reader got this entry right and wrong in the offline review (schema version 2).</summary>
public sealed record VocabularyReview
{
    public int Right { get; init; }
    public int Wrong { get; init; }

    /// <summary>When the last answer was recorded: an ISO 8601 time in UTC, or empty when it was never reviewed.</summary>
    public string LastAt { get; init; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VocabularyFsrsState? Fsrs { get; init; }

    internal DateTimeOffset? LastReviewedAt => DateTimeOffset.TryParse(LastAt, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    // Preserve V2 answer-history equality. A passive scheduling change is not a new answer.
    public bool Equals(VocabularyReview? other) => other is not null && Right == other.Right
        && Wrong == other.Wrong && string.Equals(LastAt, other.LastAt, StringComparison.Ordinal);

    public override int GetHashCode() => HashCode.Combine(Right, Wrong, LastAt);
}
