using BiliIndexTranslate.Core.Translation;

namespace BiliIndexTranslate.Core.ContextExplain;

/// <summary>Frozen protocol constants for R1 Context Explain v1.</summary>
public static class ContextExplainProtocol
{
    public const string Version = "context-explain-v1";
    public const string PromptVersion = "ce-v1";

    /// <summary>Conservative first-round limit matching browser sentence.js (UTF-16 code units).</summary>
    public const int MaxTargetChars = 40;

    /// <summary>Conservative first-round sentence limit matching browser sentence.js (UTF-16 code units).</summary>
    public const int MaxSentenceChars = 400;

    /// <summary>Maximum number of evidence phrases highlighted per explanation.</summary>
    public const int MaxEvidenceCount = 3;

    /// <summary>Maximum UTF-16 length of each evidence phrase.</summary>
    public const int MaxEvidenceChars = 80;
}

public enum ContextSelectionFailureReason
{
    None,
    EmptySelection,
    EmptySentence,
    TargetTooLong,
    SentenceTooLong,
    OutOfBounds,
    TargetMismatch,
    SpansMultipleSentences,
    WholeSentenceSelected,
    AmbiguousTargetInSelection,
}

/// <summary>
/// Validated single-sentence target location. <see cref="Sentence"/> is preserved verbatim and
/// [<see cref="Start"/>, <see cref="End"/>) are UTF-16 half-open code-unit indices whose slice equals <see cref="Target"/>.
/// </summary>
public sealed record ContextTargetSpan(
    string Sentence,
    string Target,
    int Start,
    int End);

public sealed record ContextExtractionResult(
    bool IsValid,
    ContextTargetSpan? Span,
    ContextSelectionFailureReason FailureReason,
    string? Detail = null)
{
    public static ContextExtractionResult Success(ContextTargetSpan span)
        => new(true, span, ContextSelectionFailureReason.None);

    public static ContextExtractionResult Fail(ContextSelectionFailureReason reason, string? detail = null)
        => new(false, null, reason, detail);
}

/// <summary>An evidence phrase uniquely located in the sentence without overlapping the target span.</summary>
public sealed record ContextEvidenceSpan(string Phrase, int Start, int End);

/// <summary>Result of validating model-returned evidence phrases against the original sentence.</summary>
public sealed record ContextEvidenceValidation(
    IReadOnlyList<ContextEvidenceSpan> ValidSpans,
    IReadOnlyList<string> DroppedNotFound,
    IReadOnlyList<string> DroppedAmbiguous,
    IReadOnlyList<string> DroppedOverlapping,
    IReadOnlyList<string> DroppedInvalidLength);

/// <summary>
/// Context explanation request. <see cref="SelectionId"/> and <see cref="RequestId"/> are strictly internal
/// correlation IDs and must never be serialized to the upstream service payload.
/// </summary>
public sealed record ContextExplainRequest(
    long SelectionId,
    long RequestId,
    ContextTargetSpan Span,
    ApiFormat Format,
    string BaseUrl,
    string ApiKey,
    string Model,
    string TargetLanguageCode,
    string TargetLanguagePromptName,
    string SourceLanguage = "auto",
    bool UseRelay = false,
    string RelayPrefix = "",
    string? ServiceConfigId = null,
    string? GlossaryText = null,
    bool IncludeGlossary = false);

public sealed record ContextExplainAnswer(
    string Term,
    string Meaning,
    IReadOnlyList<ContextEvidenceSpan> Evidence,
    string SourceLanguage);

public sealed record ContextExplainResult(
    long SelectionId,
    long RequestId,
    ContextTargetSpan Span,
    ContextExplainAnswer Answer,
    ContextEvidenceValidation EvidenceValidation,
    RequestRoute Route,
    double ElapsedMs,
    string EffectiveModel,
    bool IsCached = false,
    int Retries = 0);
