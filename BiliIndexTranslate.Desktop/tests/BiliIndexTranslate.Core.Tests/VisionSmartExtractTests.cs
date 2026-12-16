using BiliIndexTranslate.Core.Geometry;
using BiliIndexTranslate.Core.Vision;
using Xunit;

namespace BiliIndexTranslate.Core.Tests;

public class VisionSmartExtractTests
{
    [Theory]
    [InlineData("$$\n E = mc^2 \n$$", "E = mc^2")]
    [InlineData("We get $x^2 + y^2$ here.", "x^2 + y^2")]
    [InlineData(@"\[ \sqrt{x} \]", @"\sqrt{x}")]
    [InlineData(@"\(x\)", "x")]
    [InlineData(@"\frac{a}{b}", @"\frac{a}{b}")]
    [InlineData(@"\sum_{i=1}^{n} i", @"\sum_{i=1}^{n} i")]
    [InlineData(@"2\pi r", @"2\pi r")]
    [InlineData(@"\begin{equation}E=mc^2\end{equation}", @"\begin{equation}E=mc^2\end{equation}")]
    [InlineData(@"\begin{align}x&=1\end{align}", @"\begin{align}x&=1\end{align}")]
    [InlineData("```latex\n$$x+y$$\n```", "x+y")]
    public void Formula_StripsOnlyOuterFences(string text, string expected)
        => Assert.Equal(new SmartExtractResult(SmartExtractKind.Formula, expected), VisionSmartExtract.TryExtract(text, null));

    [Theory]
    [InlineData("```c#\r\nvar x = 1;\r\n```", "var x = 1;")]
    [InlineData("Example\n```py\nif ok:\n    print('$a+b$')\n```\nDone.", "if ok:\n    print('$a+b$')")]
    [InlineData("```\nfoo()\n```", "foo()")]
    public void CodeFence_PreservesCodeAndIndentation(string text, string expected)
        => Assert.Equal(new SmartExtractResult(SmartExtractKind.Code, expected), VisionSmartExtract.TryExtract(text, null));

    [Theory]
    [InlineData("public int Add(int x)\n{\n    return x + 1;\n}")]
    [InlineData("public class Example\n{\n}")]
    [InlineData("def greet(name):\n    return f\"Hello, {name}!\"")]
    [InlineData("def identity(arg):\n    return arg")]
    [InlineData("def square(x):\n    return x * x")]
    [InlineData("import math\nprint(math.pi)")]
    [InlineData("const double = x => x * 2;\nconsole.log(double(2));")]
    [InlineData("#include <stdio.h>\nint main() {\n    return 0;\n}")]
    public void Code_RequiresMultipleSyntaxLines(string code)
        => Assert.Equal(new SmartExtractResult(SmartExtractKind.Code, code), VisionSmartExtract.TryExtract(code, "translation"));

    [Theory]
    [InlineData(null)]
    [InlineData("The class is public.\nPlease return your books.")]
    [InlineData("public transport is useful\nclass begins at nine\nreturn home soon")]
    [InlineData("It costs $12.50 or $20, not $30.")]
    [InlineData("Read $HOME and $PATH. The answer is {here}.")]
    [InlineData(@"Open C:\alpha\summary.txt or read about \fractional notation.")]
    [InlineData("普通的中文句子。\n今天的天气很好！")]
    [InlineData("第1章（前編）\n今日はいい天気ですね。")]
    [InlineData("import many goods.\nreturn home.")]
    [InlineData("return home\nreturn tomorrow")]
    [InlineData("Introduction (first)\nConclusion (last)")]
    [InlineData("return x;")]
    [InlineData("$$ $$")]
    public void ProseAndEmptyInput_AreIgnored(string? text) => Assert.Null(VisionSmartExtract.TryExtract(text, null));

    [Fact]
    public void Translation_IsOnlyUsedForMissingSource()
    {
        Assert.Null(VisionSmartExtract.TryExtract("ordinary text", "$x=1$"));
        Assert.Equal("x=1", VisionSmartExtract.TryExtract("   ", "$x=1$")?.Content);
    }

    [Fact]
    public void Batch_RejectsTinyCropsAndSeventhRegion_UndoReopensLastSlot()
    {
        var batch = new SnipPinBatch();
        Assert.False(batch.Undo());
        Assert.False(batch.TryAdd(PxRect.Empty));
        Assert.False(batch.TryAdd(PxRect.FromSize(0, 0, 13, 100)));
        Assert.False(batch.TryAdd(PxRect.FromSize(0, 0, 100, 13)));
        for (var i = 0; i < 6; i++) Assert.True(batch.TryAdd(PxRect.FromSize(i * 20, -50, 14, 14)));
        var last = PxRect.FromSize(-90, 0, 90, 90);
        Assert.False(batch.TryAdd(last));
        Assert.True(batch.Undo());
        Assert.Equal(80, batch.Regions[^1].Left);
        Assert.True(batch.TryAdd(last));
        Assert.Equal(last, batch.Regions[^1]);
    }

    [Fact]
    public void Placement_AvoidsOtherCardsAndKeepsScaledGapOnLeftMonitor()
    {
        var bounds = PxRect.FromSize(-1920, -200, 1920, 1080);
        var monitor = new MonitorArea(bounds, bounds with { Bottom = 820 }, 1.5, false, "left");
        var anchor = PxRect.FromSize(-135, -40, 120, 90);
        var placed = new List<PxRect>();
        for (var i = 0; i < SpatialSnipLayout.MaxRegions; i++)
        {
            var card = SpatialSnipLayout.Place(anchor, 380, 210, monitor, placed);
            Assert.Equal(card, monitor.WorkArea.Intersect(card));
            Assert.True(anchor.Intersect(card).IsEmpty);
            Assert.All(placed, other => Assert.True(other.Intersect(card).IsEmpty));
            placed.Add(card);
        }
        Assert.Equal(anchor.Left - 15, placed[0].Right);
        Assert.Equal(anchor.Top, placed[0].Top);
    }
}
