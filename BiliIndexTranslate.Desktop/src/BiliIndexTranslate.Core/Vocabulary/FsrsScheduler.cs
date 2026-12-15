namespace BiliIndexTranslate.Core.Vocabulary;

/// <summary>Stability is the number of days until recall probability falls to 90%.</summary>
public sealed record VocabularyFsrsState(double Stability = 0, double Difficulty = 4.93, int Reps = 0,
    int Lapses = 0, DateTimeOffset? NextDueAt = null);

public sealed record MemoryHealthSummary(int DueCount, int LearningCount, int StableCount, int UnpracticedCount);

/// <summary>Local FSRS-4.5 with two ratings (Again and Good), fractional days and no random interval fuzz.</summary>
public static class FsrsScheduler
{
    private const double Factor = 19.0 / 81;
    private const double MeanDifficulty = 4.93;
    private const double MinStability = 0.1;
    private const double MaxDays = 3650;

    public static double Retrievability(VocabularyFsrsState state, DateTimeOffset lastReviewedAt, DateTimeOffset now)
    {
        var elapsed = Math.Max(0, (now - lastReviewedAt).TotalDays);
        return Math.Pow(1 + Factor * elapsed / ValidStability(state.Stability), -0.5);
    }

    public static VocabularyFsrsState Schedule(VocabularyFsrsState? current, DateTimeOffset? previousReviewedAt,
        bool remembered, DateTimeOffset now)
    {
        var stability = remembered ? 3.2 : 0.4;
        var difficulty = MeanDifficulty + (remembered ? 0 : 2 * 0.94);
        if (current is { Reps: > 0 })
        {
            var s = ValidStability(current.Stability);
            var d = double.IsFinite(current.Difficulty) ? Math.Clamp(current.Difficulty, 1, 10) : MeanDifficulty;
            var r = Retrievability(current, previousReviewedAt ?? now, now);
            // FSRS-4.5 recall and forgetting updates. A lapse cannot increase stability.
            stability = remembered
                ? s * (1 + Math.Exp(1.49) * (11 - d) * Math.Pow(s, -0.14) * (Math.Exp(0.94 * (1 - r)) - 1))
                : Math.Min(s * 0.9, 2.18 * Math.Pow(d, -0.05) * (Math.Pow(s + 1, 0.34) - 1) * Math.Exp(1.26 * (1 - r)));
            difficulty = 0.01 * MeanDifficulty + 0.99 * (d + (remembered ? 0 : 2 * 0.86));
        }

        // At 90% retention the inverse of the power curve gives exactly S days.
        stability = ValidStability(stability);
        var interval = Math.Max(remembered ? 1 : 4.0 / 24, stability);
        return new VocabularyFsrsState(stability, Math.Clamp(difficulty, 1, 10), Increment(current?.Reps ?? 0),
            remembered ? current?.Lapses ?? 0 : Increment(current?.Lapses ?? 0), AddDays(now, interval));
    }

    /// <summary>An encounter is weaker than a test. Extend an existing deadline by at most one day.</summary>
    public static VocabularyFsrsState ReinforcePassiveEcho(VocabularyFsrsState? current, DateTimeOffset? lastReviewedAt,
        DateTimeOffset now)
    {
        if (current is null) return new VocabularyFsrsState(Stability: 1, NextDueAt: AddDays(now, 1));
        var s = ValidStability(current.Stability);
        var due = current.NextDueAt ?? AddDays(lastReviewedAt ?? now, s);
        var extended = AddDays(due > now ? due : now, Math.Min(1, s * 0.15));
        var limit = AddDays(now, MaxDays);
        return current with { Stability = ValidStability(s * 1.15), NextDueAt = extended < limit ? extended : limit };
    }

    public static bool IsDue(VocabularyEntry entry, DateTimeOffset now) => entry.Review?.Fsrs?.NextDueAt <= now;

    /// <summary>Due is independent of progress. Stable means a week or more at target retention.</summary>
    public static MemoryHealthSummary Summarize(IReadOnlyList<VocabularyEntry> entries, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(entries);
        int due = 0, learning = 0, stable = 0, unpracticed = 0;
        foreach (var entry in entries)
        {
            if (IsDue(entry, now)) due++;
            if (entry.Review?.Fsrs is { Stability: >= 7 }) stable++;
            else if (entry.Review is { Right: > 0 } or { Wrong: > 0 } or { Fsrs.Reps: > 0 }) learning++;
            else unpracticed++;
        }
        return new(due, learning, stable, unpracticed);
    }

    private static double ValidStability(double value) => double.IsFinite(value) ? Math.Clamp(value, MinStability, MaxDays) : MinStability;
    private static int Increment(int count) => count == int.MaxValue ? count : Math.Max(0, count) + 1;

    private static DateTimeOffset AddDays(DateTimeOffset start, double days)
    {
        var utc = start.ToUniversalTime();
        return (DateTimeOffset.MaxValue - utc).TotalDays <= days ? DateTimeOffset.MaxValue : utc.AddDays(days);
    }
}
