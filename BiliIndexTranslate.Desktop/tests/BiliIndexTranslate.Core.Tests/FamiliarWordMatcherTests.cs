using BiliIndexTranslate.Core.Vocabulary;
using Xunit;

namespace BiliIndexTranslate.Core.Tests;

public class FamiliarWordMatcherTests
{
    private static VocabularyEntry Word(string term, string id = "word", int wrong = 0, int right = 0, string last = "", int age = 0)
        => new()
        {
            Id = id, Text = term, Kind = VocabularyKind.Word, AddedAt = DateTimeOffset.UnixEpoch.AddDays(-age),
            Review = new VocabularyReview { Wrong = wrong, Right = right, LastAt = last },
        };

    [Theory]
    [InlineData("key", "KEY")]
    [InlineData("key", "Keys")]
    [InlineData("box", "BOXES")]
    [InlineData("key", "key's")]
    [InlineData("key", "Key’s")]
    [InlineData("look up", "look  \nUP")]
    public void KeepsExactSurfaceAndSentenceRelativeUtf16Span(string term, string surface)
    {
        var sentence = $"🗝 See {surface} here!";
        var hit = Assert.Single(FamiliarWordMatcher.Match($"Keyboard.  {sentence} End.", [Word(term)]));
        var context = Assert.IsType<VocabularyContext>(hit.Context);
        Assert.Equal(sentence, context.Text);
        Assert.Equal("🗝 See ".Length, context.Start);
        Assert.Equal(surface, context.Text[context.Start..context.End]);
        Assert.NotNull(VocabularyContext.Check(context));
    }

    [Theory]
    [InlineData("猫", "我家猫咪很可爱。")]
    [InlineData("𠮷", "名前は𠮷田です。")]
    [InlineData("日本", "今日は日本語です。")]
    [InlineData("ไทย", "ภาษาไทยดี")]
    public void UnsegmentedWordsMatchInsideText(string term, string sentence)
    {
        var hit = Assert.Single(FamiliarWordMatcher.Match("前。" + sentence, [Word(term)]));
        var context = Assert.IsType<VocabularyContext>(hit.Context);
        Assert.Equal(sentence, context.Text);
        Assert.Equal(term, sentence[context.Start..context.End]);
    }

    [Theory]
    [InlineData("keyboard monkey keysight _key key2 key’sake", "key")]
    [InlineData("two keys are here", "two key")]
    [InlineData("  KEY  ", "key")]
    [InlineData(" 猫 ", "猫")]
    [InlineData("text", "  ")]
    public void ExcludesSelfAndNonWords(string source, string term)
        => Assert.Empty(FamiliarWordMatcher.Match(source, [Word(term), VocabularyEntry.ForSentence(source, "", "en", "fr")]));

    [Fact]
    public void RanksBeforeGroupingAndCappingAndRetainsEachSenseOnce()
    {
        VocabularyEntry[] entries = [Word("new", "n"), Word("old", "o", age: 2), Word("easy", "e", right: 3),
            Word("key", "b", 2, 9, "2025-02-01"), Word(" KEY ", "a", 2, 1, "2025-01-01"),
            Word("door", "d", 2, 0, "2025-01-15"), Word("hard", "h", 3), Word("new", "n")];
        const string source = "New old easy key door hard key.";
        var top = FamiliarWordMatcher.Match(source, entries);
        Assert.Equal(["h", "a", "d"], top.Select(m => m.Senses[0].Id));
        Assert.Equal(["a", "b"], top[1].Senses.Select(s => s.Id));
        var all = FamiliarWordMatcher.Match(source, entries, 20);
        Assert.Equal(["h", "a", "b", "d", "n", "o", "e"], all.SelectMany(m => m.Senses).Select(s => s.Id));
        Assert.Empty(FamiliarWordMatcher.Match(source, entries, 0));
    }

    [Fact]
    public void OrdinalIdBreaksTiesAndOversizedSentenceCannotBeSaved()
    {
        var hit = Assert.Single(FamiliarWordMatcher.Match("key lock " + new string('x', VocabularyContext.MaxTextLength),
            [Word("key", "b"), Word("lock", "a")], 1));
        Assert.Equal("a", Assert.Single(hit.Senses).Id);
        Assert.Null(hit.Context);
    }
}
