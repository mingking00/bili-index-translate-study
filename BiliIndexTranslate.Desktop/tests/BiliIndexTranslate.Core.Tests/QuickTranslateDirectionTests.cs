using BiliIndexTranslate.Core.Settings;
using BiliIndexTranslate.Core.Translation;
using Xunit;

namespace BiliIndexTranslate.Core.Tests;

public class QuickTranslateDirectionTests
{
    [Theory]
    [InlineData("你好，世界！", "zh-Hans", "en")]
    [InlineData("翻譯 AI", "zh-Hant", "en")]
    [InlineData("𠀀A", "zh-Hans", "en")]
    [InlineData("Hello, world! 123", "en", "zh-Hans")]
    [InlineData("Été", "EN", "zh-Hans")]
    [InlineData("ＡＢＣ", "en", "zh-Hans")]
    public void AutoFlipsOnlyWithinTheChineseEnglishPair(string text, string preference, string expected)
    {
        var result = QuickTranslateDirection.Resolve(text, preference, null);
        Assert.Equal(TargetLanguage.Resolve(expected), result.Target);
        Assert.True(result.IsAutoFlipped);
        Assert.False(result.IsManual);
    }

    [Theory]
    [InlineData(null, "zh-Hans")]
    [InlineData("", "en")]
    [InlineData("2026 × 3 🚀", "en")]
    [InlineData("Привет", "en")]
    [InlineData("English 中文", "zh-Hans")]
    [InlineData("English 中", "en")]
    [InlineData("日本語です", "zh-Hant")]
    [InlineData("漢字カナ", "zh-Hans")]
    [InlineData("abc ｶﾅ", "en")]
    [InlineData("漢字 한국어", "zh-Hans")]
    [InlineData("A ᄀ", "en")]
    [InlineData("你好", "ja")]
    [InlineData("hello", "ko")]
    public void KeepsDefaultWhenNoFlipApplies(string? text, string preference)
    {
        var result = QuickTranslateDirection.Resolve(text, preference, "");
        Assert.Equal(preference, result.Target.Code);
        Assert.False(result.IsAutoFlipped);
        Assert.False(result.IsManual);
    }

    [Fact]
    public void ManualChoiceWinsUntilReset()
    {
        var result = QuickTranslateDirection.Resolve("中文", "zh-Hans", "JA");
        Assert.Equal("ja", result.Target.Code);
        Assert.True(result.IsManual);
        Assert.False(result.IsAutoFlipped);
        Assert.Equal("en", QuickTranslateDirection.Resolve("中文", "zh-Hans", null).Target.Code);
    }

    [Fact]
    public void CycleVisitsEachTargetInOrderAndWraps()
    {
        var current = TargetLanguage.All[^1];
        foreach (var expected in TargetLanguage.All)
        {
            current = QuickTranslateDirection.NextTarget(current.Code);
            Assert.Equal(expected, current);
        }
        Assert.Equal(TargetLanguage.All[0], QuickTranslateDirection.NextTarget("unknown"));
    }

    [Fact]
    public void ShortcutDefaultsAndNormalizesWithoutReEnabling()
    {
        var settings = new AppSettings();
        Assert.True(settings.QuickTranslateHotkeyEnabled);
        Assert.Equal("Alt+Shift+Q", settings.QuickTranslateHotkey);
        settings.QuickTranslateHotkeyEnabled = false;
        settings.QuickTranslateHotkey = "  Ctrl+F7  ";
        Assert.Equal("Ctrl+F7", settings.Normalize().QuickTranslateHotkey);
        settings.QuickTranslateHotkey = "  ";
        Assert.Equal("Alt+Shift+Q", settings.Normalize().QuickTranslateHotkey);
        Assert.False(settings.QuickTranslateHotkeyEnabled);
        Assert.Equal(2, settings.SchemaVersion);
    }
}
