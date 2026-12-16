using BiliIndexTranslate.Core.Geometry;
using BiliIndexTranslate.Core.Selection;
using Xunit;

namespace BiliIndexTranslate.Core.Tests;

public class SelectedRangesTests
{
    private sealed record SpanAt(int Offset, string Text, int Top = 10);

    private static SelectedRanges? Read(int max, params SpanAt?[] ranges)
        => SelectedRanges.Read<SpanAt>(ranges.Length, max, i => ranges[i],
            (r, n) => r.Text[..Math.Min(r.Text.Length, n)], r => [r.Offset, r.Top, 30, 14],
            (a, b) => a.Offset.CompareTo(b.Offset), (a, b) => a.Offset + a.Text.Length == b.Offset);

    [Fact]
    public void ReverseOrderEmptyCaretAndSplitWord_KeepAllSelectedTextAndGeometry()
    {
        var result = Read(100, new SpanAt(23, "At dawn.", 38), null, new SpanAt(0, ""),
            new SpanAt(7, "r now."), new SpanAt(0, "Togethe"));
        Assert.NotNull(result);
        Assert.Equal("Together now.\nAt dawn.", result.Text);
        Assert.Equal(3, result.Count);
        var anchor = SelectionAnchor.Compute(result.Rects);
        Assert.NotNull(anchor);
        Assert.Equal(2, anchor.LineCount);
        Assert.Equal(37, anchor.FirstLine.Width);
    }

    [Fact]
    public void RangeBudgetIsShared_AndIncludesTheSeparator()
    {
        var a = new SpanAt(0, "Hello");
        var b = new SpanAt(13, "there");
        Assert.Null(Read(10, a, b));
        Assert.Equal("Hello\nthere", Read(11, a, b)?.Text);
        Assert.Null(Read(4, a));
        Assert.Equal("Hello", Read(5, a)?.Text);
        Assert.Equal("Hello there", Read(11, a, new SpanAt(5, " "), new SpanAt(6, "there"))?.Text);
        Assert.Empty(Read(50, null, new SpanAt(20, ""))!.Text);
    }

    [Theory]
    [InlineData("The crew put off the launch when thick fog rolled in. They will try again at dawn.", 17)]
    [InlineData("We're testing\r\nstate-of-the-art tools.", 4)]
    [InlineData("done", 1)]
    [InlineData("中文和 English", 0)]
    public void WordCount(string text, int expected) => Assert.Equal(expected, SelectionSummary.EnglishWords(text));

    [Theory]
    [InlineData(300, 10, "Quick", true)]
    [InlineData(-200, 10, "Quick", true)]
    [InlineData(20, 85, "Quick", true)]
    [InlineData(300, 10, "Quick brown fox", false)]
    [InlineData(0, 0, "Quick", false)]
    [InlineData(44, 0, "Quick", false)]
    public void OnlySuspiciousDragsNeedVerification(int x, int y, string text, bool expected)
    {
        var bounds = PxRect.FromSize(0, 0, 40, 16);
        var snap = new SelectionSnapshot(text, new AnchorRect(bounds, bounds, 1, 16), 1, 2,
            "test", EditableKind.NotEditable, SelectionOrigin.UiAutomation, 0);
        Assert.Equal(expected, SelectionSummary.IsShortRead(new(0, 0), new(x, y), snap));
        Assert.False(SelectionSummary.IsShortRead(new(0, 0), new(x, y), snap with { Origin = SelectionOrigin.Clipboard }));
    }

    [Fact]
    public void IsEquivalentText_NormalizesLineEndingsAndOuterSpaces_WithoutCollapsingInternalText()
    {
        const string twoLineLf = "The crew put off the launch when thick fog rolled in.\nThey will try again at dawn.";
        const string twoLineCrlf = "  The crew put off the launch when thick fog rolled in.\r\nThey will try again at dawn.  ";
        const string twoLineExtraSpace = "The crew put  off the launch when thick fog rolled in.\nThey will try again at dawn.";

        Assert.True(SelectionSummary.IsEquivalentText(twoLineLf, twoLineCrlf));
        Assert.False(SelectionSummary.IsEquivalentText(twoLineLf, twoLineExtraSpace));
        Assert.False(SelectionSummary.IsEquivalentText("The", twoLineLf));
    }

    [Fact]
    public void CanonicalSamples_MatchExpectedUtf16AndWordMetrics()
    {
        const string sample = "The crew put off the launch when thick fog rolled in. They will try again at dawn.";
        Assert.Equal(82, sample.Length);
        Assert.Equal(17, SelectionSummary.EnglishWords(sample));
        Assert.Equal("The crew put off the launch when thick fog rolled in.", sample[..53]);
        Assert.Equal("put off", sample[9..16]);

        const string rereadCrlf = "Launch.\r\nThe crew will try again at dawn.";
        Assert.Equal(41, rereadCrlf.Length);
        Assert.Equal(40, SelectionSummary.NormalizeLineEndings(rereadCrlf).Length);
        Assert.Equal(1, SelectionSummary.EnglishWords("Launch."));
        Assert.Equal(8, SelectionSummary.EnglishWords(rereadCrlf));
        Assert.False(SelectionSummary.IsEquivalentText("Launch.", rereadCrlf));
    }
}
