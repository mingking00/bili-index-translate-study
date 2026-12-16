using BiliIndexTranslate.Core.Translation;
using Xunit;

namespace BiliIndexTranslate.Core.Tests;

public class SentenceAlignmentTests
{
    [Fact]
    public void KeepsClosersAndPunctuationClustersButNotSeparatingSpace()
    {
        var parts = SentenceAlignment.Split("  He said “Go!”  Why?!\r\n\n「真的？」是的。好！\nLast line  ");
        Assert.Equal(["He said “Go!”", "Why?!", "「真的？」", "是的。", "好！", "Last line"], parts.Select(p => p.Text));
    }

    [Fact]
    public void DoesNotSplitTitlesAbbreviationsOrNumbers()
    {
        const string first = "Dr. Lee met Mr. Smith, Mrs. Sun and Ms. West.";
        const string second = "Compare e.g. 3.14 vs. 2.7, i.e. numbers, etc. in context.";
        Assert.Equal([first, second], SentenceAlignment.Split(first + " " + second).Select(s => s.Text));
    }

    [Fact]
    public void OffsetsAddressOriginalUtf16IncludingSurrogatesAndCrLf()
    {
        const string text = "  𠀀😀。\r\n  Next\nEnd  ";
        var parts = SentenceAlignment.Split(text);
        Assert.Equal(new AlignedSentence(0, 2, 7, "𠀀😀。"), parts[0]);
        Assert.Equal(new AlignedSentence(1, 11, 15, "Next"), parts[1]);
        Assert.Equal(new AlignedSentence(2, 16, 19, "End"), parts[2]);
        Assert.All(parts, part => Assert.Equal(part.Text, text[part.Start..part.End]));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("  \n", "甲。乙。")]
    [InlineData("One.", "一。")]
    [InlineData("One. Two.", "一。")]
    [InlineData("One. Two.", "一。二。三。")]
    public void RejectsUnreliablePairings(string? source, string? translation)
        => Assert.Null(SentenceAlignment.TryAlign(source, translation));

    [Fact]
    public void AlignsEqualCountsInSourceOrder()
    {
        var pairs = SentenceAlignment.TryAlign("One. Two?", "一。二？");
        Assert.NotNull(pairs);
        Assert.Equal(2, pairs.Count);
        Assert.Equal("Two?", pairs[1].Source.Text);
        Assert.Equal("二？", pairs[1].Translation.Text);
    }
}
