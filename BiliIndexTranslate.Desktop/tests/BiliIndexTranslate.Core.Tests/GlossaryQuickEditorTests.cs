using BiliIndexTranslate.Core.Translation;
using Xunit;

namespace BiliIndexTranslate.Core.Tests;

/// <summary>
/// The quick-lock glossary editor: line-preserving upserts/removals that follow GlossaryEngine's parsing
/// rules exactly, so an edited glossary is immediately active for matching.
/// </summary>
public class GlossaryQuickEditorTests
{
    [Theory]
    [InlineData("Enter key", "回车键")]
    [InlineData("  config  ", "  配置  ")]
    [InlineData("日本語", "Japanese")]
    [InlineData("C#", "C#")]
    public void CanQuickLock_AcceptsSingleLineSourceWithLetterOrDigitAndNonBlankTranslation(string source, string translation)
        => Assert.True(GlossaryQuickEditor.CanQuickLock(source, translation));

    [Theory]
    [InlineData(null, "x")]
    [InlineData("", "x")]
    [InlineData("   ", "x")]
    [InlineData("key", null)]
    [InlineData("key", "")]
    [InlineData("key", "   ")]
    [InlineData(null, null)]
    public void CanQuickLock_RejectsBlankSourceOrTranslation(string? source, string? translation)
        => Assert.False(GlossaryQuickEditor.CanQuickLock(source, translation));

    [Theory]
    [InlineData("line one\nline two", "x")]
    [InlineData("line one\rline two", "x")]
    [InlineData("a\r\nb", "x")]
    public void CanQuickLock_RejectsMultiLineSource(string source, string translation)
        => Assert.False(GlossaryQuickEditor.CanQuickLock(source, translation));

    [Fact]
    public void CanQuickLock_RejectsSourceLongerThanMaxAfterTrim()
    {
        Assert.Equal(48, GlossaryQuickEditor.MaxQuickLockLength);
        var atLimit = new string('a', GlossaryQuickEditor.MaxQuickLockLength);
        var overLimit = new string('a', GlossaryQuickEditor.MaxQuickLockLength + 1);
        Assert.True(GlossaryQuickEditor.CanQuickLock(atLimit, "x"));
        Assert.True(GlossaryQuickEditor.CanQuickLock("  " + atLimit + "  ", "x"));
        Assert.False(GlossaryQuickEditor.CanQuickLock(overLimit, "x"));
    }

    [Theory]
    [InlineData("---", "x")]
    [InlineData("!!!", "x")]
    [InlineData("...", "x")]
    [InlineData("  ,  ", "x")]
    public void CanQuickLock_RejectsSourceWithoutAnyLetterOrDigit(string source, string translation)
        => Assert.False(GlossaryQuickEditor.CanQuickLock(source, translation));

    [Fact]
    public void UpsertRule_NullOrEmptyGlossaryAddsTheRule()
    {
        var added = GlossaryQuickEditor.UpsertRule(null, "key", "钥匙");
        Assert.Equal(GlossaryUpsertOutcome.Added, added.Outcome);
        Assert.Equal("key => 钥匙", added.UpdatedGlossary);
        Assert.Equal("key", added.NormalizedSource);
        Assert.Equal("钥匙", added.NormalizedTarget);

        var empty = GlossaryQuickEditor.UpsertRule(string.Empty, "key", "钥匙");
        Assert.Equal(GlossaryUpsertOutcome.Added, empty.Outcome);
        Assert.Equal("key => 钥匙", empty.UpdatedGlossary);
    }

    [Fact]
    public void UpsertRule_PreservesCommentsBlankLinesAndWildcardsWhileAppending()
    {
        var glossary = "# header comment\n// note\n\nfoo* => 富\nbar => 栏\n*ware => 件\n";
        var result = GlossaryQuickEditor.UpsertRule(glossary, "enter key", "回车键");

        Assert.Equal(GlossaryUpsertOutcome.Added, result.Outcome);
        Assert.Equal(glossary + "enter key => 回车键", result.UpdatedGlossary);
        Assert.Contains("# header comment", result.UpdatedGlossary, StringComparison.Ordinal);
        Assert.Contains("// note", result.UpdatedGlossary, StringComparison.Ordinal);
        Assert.Contains("*ware => 件", result.UpdatedGlossary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("key => 键")]
    [InlineData("key -> 键")]
    [InlineData("key → 键")]
    [InlineData("key = 键")]
    [InlineData("key\t键")]
    public void UpsertRule_ReplacesExistingRuleInPlaceForEverySeparator(string existingRule)
    {
        var glossary = "alpha => 阿尔法\n" + existingRule + "\nbeta => 贝塔\n";
        var result = GlossaryQuickEditor.UpsertRule(glossary, "key", "钥匙");

        Assert.Equal(GlossaryUpsertOutcome.Updated, result.Outcome);
        Assert.Equal("alpha => 阿尔法\nkey => 钥匙\nbeta => 贝塔\n", result.UpdatedGlossary);
    }

    [Fact]
    public void UpsertRule_ReplacesBareNoTranslateLockInPlace()
    {
        var glossary = "# locks\nconfig\nalpha => 阿尔法\n";
        var result = GlossaryQuickEditor.UpsertRule(glossary, "config", "配置");

        Assert.Equal(GlossaryUpsertOutcome.Updated, result.Outcome);
        Assert.Equal("# locks\nconfig => 配置\nalpha => 阿尔法\n", result.UpdatedGlossary);
        var found = GlossaryQuickEditor.FindExactRule(result.UpdatedGlossary, "CONFIG");
        Assert.Equal(new GlossaryEntry("config", "配置"), found);
    }

    [Fact]
    public void UpsertRule_ReturnsUnchangedWhenTargetAlreadyMatches()
    {
        var glossary = "key => 钥匙\nalpha => 阿尔法\n";
        var result = GlossaryQuickEditor.UpsertRule(glossary, "KEY", "钥匙");

        Assert.Equal(GlossaryUpsertOutcome.Unchanged, result.Outcome);
        Assert.Equal(glossary, result.UpdatedGlossary);
        Assert.Equal("KEY", result.NormalizedSource);
        Assert.Equal("钥匙", result.NormalizedTarget);
    }

    [Fact]
    public void UpsertRule_TreatsBlankTargetAsLockAsSourceAndSanitizesNewlines()
    {
        var locked = GlossaryQuickEditor.UpsertRule(null, "  config  ", "  ");
        Assert.Equal(GlossaryUpsertOutcome.Added, locked.Outcome);
        Assert.Equal("config => config", locked.UpdatedGlossary);
        Assert.Equal("config", locked.NormalizedTarget);

        var sanitized = GlossaryQuickEditor.UpsertRule(null, "enter\nkey", "回车\n键");
        Assert.Equal("enter key => 回车 键", sanitized.UpdatedGlossary);
        Assert.Equal("enter key", sanitized.NormalizedSource);
        Assert.Equal("回车 键", sanitized.NormalizedTarget);
    }

    [Fact]
    public void UpsertRule_ReturnsInvalidWithOriginalGlossaryWhenSourceIsBlank()
    {
        var glossary = "key => 钥匙\n";
        var result = GlossaryQuickEditor.UpsertRule(glossary, "   ", "x");
        Assert.Equal(GlossaryUpsertOutcome.Invalid, result.Outcome);
        Assert.Equal(glossary, result.UpdatedGlossary);
        Assert.Equal(string.Empty, result.NormalizedSource);

        var noGlossary = GlossaryQuickEditor.UpsertRule(null, null, "x");
        Assert.Equal(GlossaryUpsertOutcome.Invalid, noGlossary.Outcome);
        Assert.Equal(string.Empty, noGlossary.UpdatedGlossary);
    }

    [Fact]
    public void UpsertRule_RemovesDuplicateLaterRulesForTheSameSource()
    {
        var glossary = "key => 键\nother => 其他\nkey => 匙\n";
        var result = GlossaryQuickEditor.UpsertRule(glossary, "key", "钥匙");

        Assert.Equal(GlossaryUpsertOutcome.Updated, result.Outcome);
        Assert.Equal("key => 钥匙\nother => 其他\n", result.UpdatedGlossary);
    }

    [Fact]
    public void FindExactRule_IsCaseInsensitiveAndReturnsNullWhenMissing()
    {
        Assert.Equal(new GlossaryEntry("Enter Key", "回车键"), GlossaryQuickEditor.FindExactRule("Enter Key => 回车键", "enter key"));
        Assert.Equal(new GlossaryEntry("config", "config"), GlossaryQuickEditor.FindExactRule("config\n", "CONFIG"));
        Assert.Null(GlossaryQuickEditor.FindExactRule("Enter Key => 回车键", "missing"));
        Assert.Null(GlossaryQuickEditor.FindExactRule(null, "key"));
        Assert.Null(GlossaryQuickEditor.FindExactRule("key => 钥匙", "   "));
    }

    [Fact]
    public void FindExactRule_IgnoresCommentsAndUsesFirstActiveRule()
    {
        var glossary = "# key => 注释\n// key => 也是注释\nkey => 钥匙\nkey => 匙\n";
        Assert.Equal(new GlossaryEntry("key", "钥匙"), GlossaryQuickEditor.FindExactRule(glossary, "key"));
        // A commented-out rule must not count as an existing rule when upserting.
        var result = GlossaryQuickEditor.UpsertRule(glossary, "key", "钥匙");
        Assert.Equal(GlossaryUpsertOutcome.Unchanged, result.Outcome);
        var added = GlossaryQuickEditor.UpsertRule("# key => 注释\n", "key", "钥匙");
        Assert.Equal(GlossaryUpsertOutcome.Added, added.Outcome);
        Assert.Equal("# key => 注释\nkey => 钥匙", added.UpdatedGlossary);
    }

    [Fact]
    public void RemoveRule_RemovesMatchingRuleAndPreservesCommentsAndOthers()
    {
        var glossary = "# header\nkey => 钥匙\nalpha => 阿尔法\n// note\nkey -> 键\n";
        var (updated, removed) = GlossaryQuickEditor.RemoveRule(glossary, "KEY");

        Assert.True(removed);
        Assert.Equal("# header\nalpha => 阿尔法\n// note\n", updated);
    }

    [Fact]
    public void RemoveRule_ReturnsUnchangedAndFalseWhenAbsent()
    {
        var glossary = "# header\nkey => 钥匙\n";
        var (updated, removed) = GlossaryQuickEditor.RemoveRule(glossary, "missing");
        Assert.False(removed);
        Assert.Equal(glossary, updated);

        Assert.False(GlossaryQuickEditor.RemoveRule(null, "key").Removed);
        Assert.False(GlossaryQuickEditor.RemoveRule("key => 钥匙", "   ").Removed);
    }

    [Fact]
    public void UpsertRule_PreservesWildcardMarkersWhenUpdatingAnExistingWildcardRule()
    {
        var both = GlossaryQuickEditor.UpsertRule("alpha => 阿尔法\n*foo* => old\nbeta => 贝塔\n", "foo", "new");
        Assert.Equal(GlossaryUpsertOutcome.Updated, both.Outcome);
        Assert.Equal("alpha => 阿尔法\n*foo* => new\nbeta => 贝塔\n", both.UpdatedGlossary);

        var left = GlossaryQuickEditor.UpsertRule("*foo => old\n", "foo", "new");
        Assert.Equal(GlossaryUpsertOutcome.Updated, left.Outcome);
        Assert.Equal("*foo => new\n", left.UpdatedGlossary);

        var right = GlossaryQuickEditor.UpsertRule("foo* => old\n", "foo", "new");
        Assert.Equal(GlossaryUpsertOutcome.Updated, right.Outcome);
        Assert.Equal("foo* => new\n", right.UpdatedGlossary);
    }

    [Fact]
    public void UpsertRule_TurnsBareWildcardLockIntoAnExplicitRuleKeepingItsMarkers()
    {
        var result = GlossaryQuickEditor.UpsertRule("# locks\n*foo*\nalpha => 阿尔法\n", "foo", "new");

        Assert.Equal(GlossaryUpsertOutcome.Updated, result.Outcome);
        Assert.Equal("# locks\n*foo* => new\nalpha => 阿尔法\n", result.UpdatedGlossary);
        Assert.Equal(new GlossaryEntry("foo", "new"), GlossaryQuickEditor.FindExactRule(result.UpdatedGlossary, "FOO"));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("**")]
    [InlineData("***")]
    [InlineData("  ***  ")]
    public void CanQuickLock_RejectsSourceThatIsOnlyWildcardMarkers(string source)
        => Assert.False(GlossaryQuickEditor.CanQuickLock(source, "x"));

    [Theory]
    // Any of the separator characters in a source would re-split the line when the glossary is parsed.
    [InlineData("a=b")]
    [InlineData("a=>b")]
    [InlineData("a->b")]
    [InlineData("a\tb")]
    // A source that starts like a comment would be ignored (or commented out) by GlossaryEngine.
    [InlineData("#comment")]
    [InlineData("//comment")]
    [InlineData("  #comment  ")]
    [InlineData("  //comment  ")]
    public void CanQuickLock_RejectsUnrepresentableSources(string source)
        => Assert.False(GlossaryQuickEditor.CanQuickLock(source, "x"));

    [Theory]
    [InlineData("a=b")]
    [InlineData("a=>b")]
    [InlineData("a->b")]
    [InlineData("a→b")]
    [InlineData("a\tb")]
    [InlineData("#comment")]
    [InlineData("//comment")]
    [InlineData("***")]
    public void UpsertRule_RejectsUnrepresentableSourcesAndLeavesGlossaryUntouched(string source)
    {
        var glossary = "# header\nalpha => 阿尔法\n*keep* => 保留\n";

        var result = GlossaryQuickEditor.UpsertRule(glossary, source, "new");

        Assert.Equal(GlossaryUpsertOutcome.Invalid, result.Outcome);
        Assert.Equal(glossary, result.UpdatedGlossary);
        Assert.Equal(string.Empty, result.NormalizedSource);
        Assert.Equal("new", result.NormalizedTarget);
    }

    [Fact]
    public void UpsertRule_UpdatesAndRemovesCrlfBareWildcardLinesWithoutLeavingAStrayAsterisk()
    {
        var glossary = "*foo*\r\nbar => baz\r\n";

        var updated = GlossaryQuickEditor.UpsertRule(glossary, "foo", "new");
        Assert.Equal(GlossaryUpsertOutcome.Updated, updated.Outcome);
        Assert.Equal("*foo* => new\r\nbar => baz\r\n", updated.UpdatedGlossary);

        var (removedGlossary, removed) = GlossaryQuickEditor.RemoveRule(glossary, "foo");
        Assert.True(removed);
        Assert.Equal("bar => baz\r\n", removedGlossary);
        Assert.DoesNotContain("*", removedGlossary, StringComparison.Ordinal);
    }

    [Fact]
    public void UpsertRule_PreservesCrlfOnUntouchedLinesWhenAppending()
    {
        var glossary = "*foo*\r\nbar => baz\r\n";
        var result = GlossaryQuickEditor.UpsertRule(glossary, "new term", "新词");

        Assert.Equal(GlossaryUpsertOutcome.Added, result.Outcome);
        Assert.Equal("*foo*\r\nbar => baz\r\nnew term => 新词", result.UpdatedGlossary);
        Assert.Contains("bar => baz\r\n", result.UpdatedGlossary, StringComparison.Ordinal);
    }

    [Fact]
    public void CanQuickLockAndUpsertRule_AcceptASupplementaryPlaneCjkCharacter()
    {
        // U+20000 is a surrogate pair in UTF-16: Rune.IsLetterOrDigit must see the scalar value, not a lone surrogate.
        const string ideograph = "\U00020000";

        Assert.True(GlossaryQuickEditor.CanQuickLock(ideograph, "x"));

        var result = GlossaryQuickEditor.UpsertRule("alpha => 阿尔法\n", ideograph, "x");
        Assert.Equal(GlossaryUpsertOutcome.Added, result.Outcome);
        Assert.Equal("alpha => 阿尔法\n" + ideograph + " => x", result.UpdatedGlossary);
        Assert.Equal(ideograph, result.NormalizedSource);
        Assert.Equal(new GlossaryEntry(ideograph, "x"), GlossaryQuickEditor.FindExactRule(result.UpdatedGlossary, ideograph));
    }

    [Fact]
    public void UpsertedRule_IsImmediatelyActiveInGlossaryEngineMatching()
    {
        var result = GlossaryQuickEditor.UpsertRule("# comment\nconfig => 配置\n", "Enter key", "回车键");
        Assert.Equal(GlossaryUpsertOutcome.Added, result.Outcome);

        var hits = GlossaryEngine.MatchHits(result.UpdatedGlossary, "Press the Enter key to continue.");
        Assert.Contains(hits, h => h.Source == "Enter key" && h.Target == "回车键");
        Assert.Contains(GlossaryEngine.MatchHits(result.UpdatedGlossary, "The config file."), h => h.Source == "config" && h.Target == "配置");

        // A lock-as-source rule is active as an immutable no-translate lock.
        var locked = GlossaryQuickEditor.UpsertRule("config => 配置\n", "Enter key", "");
        Assert.Equal("Enter key", Assert.Single(GlossaryEngine.MatchHits(locked.UpdatedGlossary, "Press Enter key now")).Target);
    }
}
