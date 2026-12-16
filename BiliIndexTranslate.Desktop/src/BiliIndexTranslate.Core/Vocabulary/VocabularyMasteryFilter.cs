namespace BiliIndexTranslate.Core.Vocabulary;

public enum VocabularyMastery
{
    All,
    NeedsPractice,
    Unpracticed,
    Mastered,
}

public static class VocabularyMasteryFilter
{
    public static IReadOnlyList<VocabularyEntry> Filter(IReadOnlyList<VocabularyEntry> entries, VocabularyMastery mastery)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return mastery == VocabularyMastery.All ? entries : entries.Where(e => Matches(e.Review, mastery)).ToList();
    }

    public static int Count(IReadOnlyList<VocabularyEntry> entries, VocabularyMastery mastery)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return mastery == VocabularyMastery.All ? entries.Count : entries.Count(e => Matches(e.Review, mastery));
    }

    private static bool Matches(VocabularyReview? review, VocabularyMastery mastery) => mastery switch
    {
        VocabularyMastery.NeedsPractice => review is { Wrong: > 0 },
        VocabularyMastery.Unpracticed => review is null or { Right: 0, Wrong: 0 },
        VocabularyMastery.Mastered => review is { Right: > 0, Wrong: 0 },
        _ => throw new ArgumentOutOfRangeException(nameof(mastery)),
    };
}
