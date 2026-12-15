using System.Globalization;

namespace BiliIndexTranslate.Core.Vocabulary;

public enum ContextReviewMode
{
    /// <summary>Questions 1 and 3: target word stays visible; recall its meaning in this sentence.</summary>
    Meaning,

    /// <summary>Question 2: target span [Start, End) is blanked out as "____".</summary>
    Cloze,

    /// <summary>Fallback for legacy cards without any valid context sentence (explicitly not a context question).</summary>
    LegacyFlip,
}

public sealed record ContextReviewQuestion(
    string EntryId,
    string Term,
    string Surface,
    string Meaning,
    ContextReviewMode Mode,
    bool IsContextQuestion,
    string Sentence,
    int Start,
    int End,
    IReadOnlyList<string> Evidence,
    string PromptText);

public sealed record ContextReviewRound(
    IReadOnlyList<ContextReviewQuestion> Questions,
    bool IsContextRound,
    int AvailableContextCount);

public enum ContextReviewRateStatus
{
    Recorded,
    ReadOnlyPracticed,
    NotRevealed,
    AlreadyRated,
    NoActiveQuestion,
    SaveFailed,
    Missing,
}

/// <summary>
/// Deterministic cross-platform R3 3-sentence offline review selector (exact parity with vocab.js planReviewRound).
/// Rules:
/// 1. Select up to <c>maxQuestions</c> (default 3) distinct word senses having at least one valid context sentence.
/// 2. Pick at most 1 entry with Wrong &gt; 0, then at most 1 unpracticed entry (Right == 0 &amp;&amp; Wrong == 0),
///    then fill remaining slots by oldest LastAt.
/// 3. Within every bucket, sort by oldest LastAt first (empty/never reviewed earliest), tie-breaking by ordinal Id.
/// 4. Q1 &amp; Q3 (indices 0, 2) use <see cref="ContextReviewMode.Meaning"/>; Q2 (index 1) uses <see cref="ContextReviewMode.Cloze"/>.
/// </summary>
public static class ContextReviewPlanner
{
    public const int DefaultRoundSize = 3;
    public const string ClozeBlank = "____";

    public static bool IsValidContext(VocabularyContext? ctx)
        => ctx is not null
           && !string.IsNullOrWhiteSpace(ctx.Text)
           && ctx.Start >= 0
           && ctx.Start < ctx.End
           && ctx.End <= ctx.Text.Length
           && !VocabularyContext.SplitsSurrogatePair(ctx.Text, ctx.Start)
           && !VocabularyContext.SplitsSurrogatePair(ctx.Text, ctx.End);

    /// <summary>
    /// Picks the valid context with the newest <see cref="VocabularyContext.AddedAt"/>; equal timestamps keep
    /// existing storage order. Invalid newer contexts are skipped without altering stored data.
    /// </summary>
    public static VocabularyContext? LatestValidContext(VocabularyEntry entry)
    {
        if (entry.Kind != VocabularyKind.Word || entry.Contexts is null) return null;
        VocabularyContext? best = null;
        var bestMs = long.MinValue;
        foreach (var ctx in entry.Contexts)
        {
            if (!IsValidContext(ctx)) continue;
            var ms = ctx.AddedAt.ToUnixTimeMilliseconds();
            if (best is null || ms > bestMs)
            {
                best = ctx;
                bestMs = ms;
            }
        }
        return best;
    }

    public static string FormatCloze(string sentence, int start, int end)
        => $"{sentence[..start]}{ClozeBlank}{sentence[end..]}";

    public static ContextReviewRound PlanRound(IReadOnlyList<VocabularyEntry> entries, int maxQuestions = DefaultRoundSize)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var limit = Math.Max(1, maxQuestions);

        var eligible = new List<(VocabularyEntry Entry, VocabularyContext Context, long LastMs)>();
        foreach (var e in entries)
        {
            if (e is null || string.IsNullOrWhiteSpace(e.Id)) continue;
            var ctx = LatestValidContext(e);
            if (ctx is null) continue;
            eligible.Add((e, ctx, ParseLastReviewedMs(e.Review?.LastAt)));
        }

        if (eligible.Count == 0)
            return new ContextReviewRound([], IsContextRound: true, AvailableContextCount: 0);

        eligible.Sort((a, b) =>
        {
            var cmp = a.LastMs.CompareTo(b.LastMs);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Entry.Id, b.Entry.Id);
        });

        var chosen = new List<(VocabularyEntry Entry, VocabularyContext Context, long LastMs)>(Math.Min(limit, eligible.Count));
        var chosenIds = new HashSet<string>(StringComparer.Ordinal);

        void TryPick(Func<(VocabularyEntry Entry, VocabularyContext Context, long LastMs), bool> predicate)
        {
            if (chosen.Count >= limit) return;
            foreach (var item in eligible)
            {
                if (chosenIds.Contains(item.Entry.Id)) continue;
                if (!predicate(item)) continue;
                chosen.Add(item);
                chosenIds.Add(item.Entry.Id);
                return;
            }
        }

        // Priority 1: one sense with wrong history; Priority 2: one unpracticed sense; Priority 3: oldest remaining.
        TryPick(x => (x.Entry.Review?.Wrong ?? 0) > 0);
        TryPick(x => (x.Entry.Review?.Right ?? 0) == 0 && (x.Entry.Review?.Wrong ?? 0) == 0);
        foreach (var item in eligible)
        {
            if (chosen.Count >= limit) break;
            if (chosenIds.Add(item.Entry.Id)) chosen.Add(item);
        }

        var questions = new List<ContextReviewQuestion>(chosen.Count);
        for (var i = 0; i < chosen.Count; i++)
        {
            var (entry, ctx, _) = chosen[i];
            var mode = i == 1 ? ContextReviewMode.Cloze : ContextReviewMode.Meaning;
            var surface = ctx.Text[ctx.Start..ctx.End];
            var prompt = mode == ContextReviewMode.Cloze ? FormatCloze(ctx.Text, ctx.Start, ctx.End) : ctx.Text;
            questions.Add(new ContextReviewQuestion(
                entry.Id,
                entry.Text,
                surface,
                entry.Meaning,
                mode,
                IsContextQuestion: true,
                ctx.Text,
                ctx.Start,
                ctx.End,
                ctx.Evidence ?? [],
                prompt));
        }

        return new ContextReviewRound(questions, IsContextRound: true, AvailableContextCount: eligible.Count);
    }

    /// <summary>Offline desktop round. Keep the extension's PlanRound ordering independent of scheduling.</summary>
    public static ContextReviewRound PlanFsrsRound(IReadOnlyList<VocabularyEntry> entries, DateTimeOffset now,
        int maxQuestions = DefaultRoundSize)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var eligible = entries.Where(e => e is not null && !string.IsNullOrWhiteSpace(e.Id))
            .Select(e => (Entry: e, Context: LatestValidContext(e)))
            .Where(item => item.Context is not null)
            .OrderBy(item => Priority(item.Entry, item.Context!, now))
            .ThenBy(item => item.Entry.Id, StringComparer.Ordinal)
            .DistinctBy(item => item.Entry.Id, StringComparer.Ordinal)
            .ToArray();
        var questions = eligible.Take(Math.Max(1, maxQuestions)).Select((item, index) =>
        {
            var entry = item.Entry;
            var ctx = item.Context!;
            var mode = index == 1 ? ContextReviewMode.Cloze : ContextReviewMode.Meaning;
            var prompt = mode == ContextReviewMode.Cloze ? FormatCloze(ctx.Text, ctx.Start, ctx.End) : ctx.Text;
            return new ContextReviewQuestion(entry.Id, entry.Text, ctx.Text[ctx.Start..ctx.End], entry.Meaning,
                mode, true, ctx.Text, ctx.Start, ctx.End, ctx.Evidence ?? [], prompt);
        }).ToArray();
        return new ContextReviewRound(questions, IsContextRound: true, AvailableContextCount: eligible.Length);
    }

    private static (int Bucket, double Recall, DateTimeOffset Due) Priority(VocabularyEntry entry, VocabularyContext context, DateTimeOffset now)
    {
        var review = entry.Review;
        if (FsrsScheduler.IsDue(entry, now) && review.Fsrs is { } state)
        {
            // A passive-only card has an encounter timestamp but no explicit answer time.
            var last = review.LastReviewedAt ?? context.AddedAt;
            return (0, FsrsScheduler.Retrievability(state, last, now), default);
        }
        if (review?.Fsrs?.NextDueAt is { } due) return (3, 0, due);
        // Give older V2 histories without schedules a first opportunity after new cards.
        return (review is null or { Right: 0, Wrong: 0 } ? 1 : 2, 0, default);
    }

    /// <summary>Fallback plain flip-card round for legacy entries that have no valid context sentences.</summary>
    public static ContextReviewRound PlanLegacyFlipRound(IReadOnlyList<VocabularyEntry> entries, int maxQuestions = DefaultRoundSize)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var limit = Math.Max(1, maxQuestions);
        var legacy = entries
            .Where(e => e is not null && !string.IsNullOrWhiteSpace(e.Id) && LatestValidContext(e) is null)
            .OrderBy(e => ParseLastReviewedMs(e.Review?.LastAt))
            .ThenBy(e => e.Id, StringComparer.Ordinal)
            .Take(limit)
            .Select(e => new ContextReviewQuestion(
                e.Id,
                e.Text,
                e.Text,
                string.IsNullOrWhiteSpace(e.Meaning) ? e.Translation : e.Meaning,
                ContextReviewMode.LegacyFlip,
                IsContextQuestion: false,
                string.Empty,
                0,
                0,
                [],
                e.Text))
            .ToArray();

        return new ContextReviewRound(legacy, IsContextRound: false, AvailableContextCount: 0);
    }

    internal static long ParseLastReviewedMs(string? lastAt)
    {
        if (string.IsNullOrWhiteSpace(lastAt)) return long.MinValue;
        return DateTimeOffset.TryParse(lastAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto.ToUnixTimeMilliseconds()
            : long.MinValue;
    }
}

/// <summary>
/// Stateful offline review runner guaranteeing:
/// - Meaning and evidence clues stay hidden until explicit <see cref="Reveal"/>.
/// - Reveal, Skip, Close, and duplicate clicks never write or double-count.
/// - Read-only stores allow full offline practice with <see cref="CountsTowardHistory"/> == false and zero writes.
/// - Save failures keep the current question intact and allow reload-before-retry.
/// </summary>
public sealed class ContextReviewSession
{
    private readonly List<ContextReviewQuestion> _questions;
    private readonly Func<string, bool, VocabularyReviewResult> _recordReview;
    private readonly Action? _reloadBeforeRetry;
    private readonly HashSet<string> _ratedIds = new(StringComparer.Ordinal);
    private int _index;

    public ContextReviewSession(
        ContextReviewRound round,
        bool isReadOnly,
        Func<string, bool, VocabularyReviewResult> recordReview,
        Action? reloadBeforeRetry = null)
    {
        _questions = round.Questions.ToList();
        IsReadOnly = isReadOnly;
        _recordReview = recordReview;
        _reloadBeforeRetry = reloadBeforeRetry;
    }

    public bool IsReadOnly { get; }
    public bool CountsTowardHistory => !IsReadOnly;
    public int TotalCount => _questions.Count;
    public int CurrentIndex => _index;
    public bool IsFinished => _index >= _questions.Count;
    public bool IsRevealed { get; private set; }
    public bool LastSaveFailed { get; private set; }
    public int RememberedCount { get; private set; }
    public int PracticeAgainCount { get; private set; }
    public int SkippedCount { get; private set; }

    public ContextReviewQuestion? CurrentQuestion => IsFinished ? null : _questions[_index];

    /// <summary>Reveals meaning and evidence clues for the current question without recording any score.</summary>
    public bool Reveal()
    {
        if (IsFinished) return false;
        IsRevealed = true;
        return true;
    }

    /// <summary>Records one explicit self-rating ("remember" or "practice again") after reveal.</summary>
    public ContextReviewRateStatus Rate(bool remembered)
    {
        if (CurrentQuestion is not { } q) return ContextReviewRateStatus.NoActiveQuestion;
        if (!IsRevealed) return ContextReviewRateStatus.NotRevealed;
        if (_ratedIds.Contains(q.EntryId)) return ContextReviewRateStatus.AlreadyRated;

        if (IsReadOnly)
        {
            _ratedIds.Add(q.EntryId);
            if (remembered) RememberedCount++; else PracticeAgainCount++;
            LastSaveFailed = false;
            Advance();
            return ContextReviewRateStatus.ReadOnlyPracticed;
        }

        if (LastSaveFailed) _reloadBeforeRetry?.Invoke();

        var write = _recordReview(q.EntryId, remembered);
        switch (write)
        {
            case VocabularyReviewResult.Recorded:
                _ratedIds.Add(q.EntryId);
                if (remembered) RememberedCount++; else PracticeAgainCount++;
                LastSaveFailed = false;
                Advance();
                return ContextReviewRateStatus.Recorded;
            case VocabularyReviewResult.ReadOnly:
                LastSaveFailed = false;
                return ContextReviewRateStatus.ReadOnlyPracticed;
            case VocabularyReviewResult.Missing:
                _questions.RemoveAt(_index);
                IsRevealed = false;
                LastSaveFailed = false;
                return ContextReviewRateStatus.Missing;
            default:
                // Keep the current question on screen so the reader can retry without losing state.
                LastSaveFailed = true;
                return ContextReviewRateStatus.SaveFailed;
        }
    }

    /// <summary>Skips the current question without writing any review count.</summary>
    public bool Skip()
    {
        if (IsFinished) return false;
        SkippedCount++;
        LastSaveFailed = false;
        Advance();
        return true;
    }

    /// <summary>Ends the session early without writing any additional counts.</summary>
    public void Close()
    {
        _index = _questions.Count;
        IsRevealed = false;
        LastSaveFailed = false;
    }

    private void Advance()
    {
        _index++;
        IsRevealed = false;
    }
}
