using BiliIndexTranslate.Core.Vocabulary;
using Xunit;

namespace BiliIndexTranslate.Core.Tests;

public class VocabularyMasteryFilterTests
{
    [Theory]
    [InlineData(VocabularyMastery.All, "abcde")]
    [InlineData(VocabularyMastery.NeedsPractice, "ae")]
    [InlineData(VocabularyMastery.Unpracticed, "bd")]
    [InlineData(VocabularyMastery.Mastered, "c")]
    public void CountAndFilterAgreeWithinSearchAndKeepBookOrder(VocabularyMastery mastery, string expected)
    {
        VocabularyEntry[] entries = [
            new() { Id = "a", Text = "cat", Review = new() { Right = 5, Wrong = 1 } },
            new() { Id = "b", Text = "cat", Review = null! },
            new() { Id = "c", Meaning = "Cat", Review = new() { Right = 1 } },
            new() { Id = "other", Text = "dog" },
            new() { Id = "d", Translation = "cat" },
            new() { Id = "e", Text = "cat", Review = new() { Wrong = 2 } },
        ];
        var search = VocabularyEntry.Filter(entries, "cat");
        var filtered = VocabularyMasteryFilter.Filter(search, mastery);
        Assert.Equal(expected, string.Concat(filtered.Select(e => e.Id)));
        Assert.Equal(filtered.Count, VocabularyMasteryFilter.Count(search, mastery));
        Assert.Empty(VocabularyMasteryFilter.Filter([], mastery));
    }
}
