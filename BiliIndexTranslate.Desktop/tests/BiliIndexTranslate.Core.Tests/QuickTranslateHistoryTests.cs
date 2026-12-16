using System.Text.Json;
using BiliIndexTranslate.Core.Translation;
using Xunit;

namespace BiliIndexTranslate.Core.Tests;

public sealed class QuickTranslateHistoryTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(
        Path.GetTempPath(), "BiliIndexTranslate.HistoryTests." + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDirectory)) Directory.Delete(_tempDirectory, recursive: true);
        }
        catch (IOException) { /* best effort cleanup */ }
        catch (UnauthorizedAccessException) { /* best effort cleanup */ }
    }

    private static DateTimeOffset At(int minutes) => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(minutes);

    [Fact]
    public void AddPlacesNewestEntryFirst()
    {
        var history = new QuickTranslateHistory();
        Assert.True(history.Add("first", "第一", "zh-Hans", QuickTranslateTone.Default, At(1)));
        Assert.True(history.Add("second", "第二", "zh-Hans", QuickTranslateTone.Natural, At(2)));

        Assert.Equal(["second", "first"], history.Items.Select(i => i.SourceText));
        Assert.Equal(At(2), history.Items[0].CreatedAt);
        Assert.Equal(QuickTranslateTone.Default, history.Items[1].Tone);
    }

    [Fact]
    public void AddTrimsFieldsAndRejectsBlankSourceOrTranslation()
    {
        var history = new QuickTranslateHistory();
        Assert.False(history.Add(null, "x", "en", QuickTranslateTone.Default, At(1)));
        Assert.False(history.Add("   ", "x", "en", QuickTranslateTone.Default, At(1)));
        Assert.False(history.Add("source", null, "en", QuickTranslateTone.Default, At(1)));
        Assert.False(history.Add("source", "  \t ", "en", QuickTranslateTone.Default, At(1)));
        Assert.Empty(history.Items);

        Assert.True(history.Add("  hello  ", "  你好  ", "  zh-Hans  ", QuickTranslateTone.Academic, At(2)));
        var item = Assert.Single(history.Items);
        Assert.Equal("hello", item.SourceText);
        Assert.Equal("你好", item.Translation);
        Assert.Equal("zh-Hans", item.TargetLanguageCode);
        Assert.Equal(QuickTranslateTone.Academic, item.Tone);
    }

    [Fact]
    public void AddPromotesDuplicateWithSameSourceTargetAndTone()
    {
        var history = new QuickTranslateHistory();
        history.Add("hello", "你好", "zh-Hans", QuickTranslateTone.Default, At(1));
        history.Add("other", "其他", "zh-Hans", QuickTranslateTone.Default, At(2));
        history.Add("Hello", "您好", "ZH-HANS", QuickTranslateTone.Default, At(3));

        Assert.Equal(2, history.Items.Count);
        Assert.Equal("Hello", history.Items[0].SourceText);
        Assert.Equal("您好", history.Items[0].Translation);
        Assert.Equal(At(3), history.Items[0].CreatedAt);
        Assert.Equal("other", history.Items[1].SourceText);
    }

    [Fact]
    public void AddKeepsEntriesWithDifferentToneOrTargetLanguageDistinct()
    {
        var history = new QuickTranslateHistory();
        history.Add("hello", "你好", "zh-Hans", QuickTranslateTone.Default, At(1));
        history.Add("hello", "你好啊", "zh-Hans", QuickTranslateTone.Natural, At(2));
        history.Add("hello", "こんにちは", "ja", QuickTranslateTone.Default, At(3));

        Assert.Equal(3, history.Items.Count);
        Assert.Equal(["ja", "zh-Hans", "zh-Hans"], history.Items.Select(i => i.TargetLanguageCode));
        Assert.Equal(QuickTranslateTone.Default, history.Items[0].Tone);
        Assert.Equal(QuickTranslateTone.Natural, history.Items[1].Tone);
    }

    [Fact]
    public void CapacityIsCappedAndOldestEntriesAreEvicted()
    {
        var history = new QuickTranslateHistory(maxItems: 3);
        Assert.Equal(3, history.MaxItems);
        for (var i = 1; i <= 5; i++) history.Add($"s{i}", $"t{i}", "en", QuickTranslateTone.Default, At(i));

        Assert.Equal(["s5", "s4", "s3"], history.Items.Select(i => i.SourceText));
        Assert.Equal(3, history.Items.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-7)]
    [InlineData(int.MinValue)]
    public void NonPositiveMaxItemsClampsToDefault(int requested)
    {
        var history = new QuickTranslateHistory(requested);
        Assert.Equal(QuickTranslateHistory.DefaultMaxItems, history.MaxItems);
        Assert.Equal(40, QuickTranslateHistory.DefaultMaxItems);
    }

    [Fact]
    public void SearchMatchesSourceAndTranslationCaseInsensitivelyInOrder()
    {
        var history = new QuickTranslateHistory();
        history.Add("Hello World", "你好世界", "zh-Hans", QuickTranslateTone.Default, At(1));
        history.Add("Good Morning", "早上好", "zh-Hans", QuickTranslateTone.Default, At(2));
        history.Add("SUNSHINE", "阳光", "zh-Hans", QuickTranslateTone.Default, At(3));

        Assert.Equal(["SUNSHINE"], history.Search("sun").Select(i => i.SourceText));
        Assert.Equal(["SUNSHINE", "Good Morning"], history.Search("n").Select(i => i.SourceText));
        Assert.Equal(["Good Morning"], history.Search("早上").Select(i => i.SourceText));
        Assert.Equal(["Hello World"], history.Search("WORLD").Select(i => i.SourceText));
        Assert.Empty(history.Search("missing"));
        Assert.Equal(3, history.Search(null).Count);
        Assert.Equal(3, history.Search("   ").Count);
        Assert.Empty(new QuickTranslateHistory().Search("anything"));
    }

    [Fact]
    public void RemoveAtRejectsOutOfRangeAndRemovesValidIndex()
    {
        var history = new QuickTranslateHistory();
        Assert.False(history.RemoveAt(0));
        Assert.False(history.RemoveAt(-1));
        history.Add("a", "甲", "en", QuickTranslateTone.Default, At(1));
        history.Add("b", "乙", "en", QuickTranslateTone.Default, At(2));
        history.Add("c", "丙", "en", QuickTranslateTone.Default, At(3));

        Assert.False(history.RemoveAt(3));
        Assert.False(history.RemoveAt(-1));
        Assert.True(history.RemoveAt(1));
        Assert.Equal(["c", "a"], history.Items.Select(i => i.SourceText));
        Assert.True(history.RemoveAt(0));
        Assert.Equal(["a"], history.Items.Select(i => i.SourceText));
    }

    [Fact]
    public void ClearEmptiesHistoryAndAllowsReuse()
    {
        var history = new QuickTranslateHistory();
        history.Add("a", "甲", "en", QuickTranslateTone.Default, At(1));
        history.Clear();
        Assert.Empty(history.Items);
        Assert.False(history.RemoveAt(0));
        Assert.True(history.Add("b", "乙", "en", QuickTranslateTone.Default, At(2)));
        Assert.Single(history.Items);
    }

    [Fact]
    public void SerializeAndDeserializeRoundTripPreservesItems()
    {
        var history = new QuickTranslateHistory();
        history.Add("first", "第一", "zh-Hans", QuickTranslateTone.Concise, At(1));
        history.Add("second", "第二", "ja", QuickTranslateTone.Academic, At(2));

        var json = history.SerializeJson();
        var restored = QuickTranslateHistory.DeserializeJson(json);

        Assert.Equal(history.Items, restored.Items);
        Assert.Equal(QuickTranslateHistory.DefaultMaxItems, restored.MaxItems);
    }

    [Fact]
    public void DeserializeSkipsInvalidEntriesAndRespectsMaxItems()
    {
        var json = """
        {
          "items": [
            null,
            { "sourceText": "  ", "translation": "x", "targetLanguageCode": "en", "tone": "Default", "createdAt": "2026-01-01T00:00:00+00:00" },
            { "sourceText": "keep", "translation": " 保留 ", "targetLanguageCode": "zh-Hans", "tone": "Natural", "createdAt": "2026-01-01T00:00:00+00:00" },
            { "sourceText": "second", "translation": "第二", "targetLanguageCode": "en", "tone": 2, "createdAt": "2026-01-02T00:00:00+00:00" },
            { "sourceText": "third", "translation": "第三", "targetLanguageCode": "en", "tone": "Default" }
          ]
        }
        """;

        var limited = QuickTranslateHistory.DeserializeJson(json, maxItems: 2);

        Assert.Equal(2, limited.Items.Count);
        Assert.Equal("keep", limited.Items[0].SourceText);
        Assert.Equal("保留", limited.Items[0].Translation);
        Assert.Equal(QuickTranslateTone.Natural, limited.Items[0].Tone);
        Assert.Equal("second", limited.Items[1].SourceText);
        Assert.Equal(QuickTranslateTone.Academic, limited.Items[1].Tone);
        Assert.Equal(At(1440), limited.Items[1].CreatedAt);

        var all = QuickTranslateHistory.DeserializeJson(json);
        Assert.Equal(3, all.Items.Count);
        Assert.Equal("third", all.Items[2].SourceText);
        Assert.Equal(QuickTranslateTone.Default, all.Items[2].Tone);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json at all")]
    [InlineData("{ \"items\": ")]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("{ \"items\": 5 }")]
    public void DeserializeReturnsEmptyHistoryOnMissingOrCorruptJson(string? json)
    {
        var history = QuickTranslateHistory.DeserializeJson(json);
        Assert.NotNull(history);
        Assert.Empty(history.Items);
        Assert.Equal(QuickTranslateHistory.DefaultMaxItems, history.MaxItems);
    }

    [Fact]
    public void DeserializeRecoversFromAnUnpairedSurrogateInsteadOfThrowing()
    {
        // GetString rejects a lone \uD800 even though the JSON document itself parses.
        const string json = "{\"items\":[{\"sourceText\":\"\\uD800\",\"translation\":\"bad\"}]}";

        var history = QuickTranslateHistory.DeserializeJson(json);

        Assert.NotNull(history);
        Assert.Empty(history.Items);
        Assert.Equal(QuickTranslateHistory.DefaultMaxItems, history.MaxItems);
    }

    [Fact]
    public void ItemsIsAReadOnlyViewNotTheInternalMutableList()
    {
        var history = new QuickTranslateHistory();
        history.Add("hello", "你好", "zh-Hans", QuickTranslateTone.Default, At(1));

        Assert.False(history.Items is List<QuickTranslateHistoryItem>);
        var list = Assert.IsAssignableFrom<IList<QuickTranslateHistoryItem>>(history.Items);
        Assert.True(list.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => list.Clear());
        Assert.Single(history.Items);
    }

    [Fact]
    public void LoadFromFileWithTransientLockReturnsReadOnlyHistoryThatNeverOverwritesTheFile()
    {
        Directory.CreateDirectory(_tempDirectory);
        var path = Path.Combine(_tempDirectory, "locked.json");
        var original = new QuickTranslateHistory();
        original.Add("keep", "保留", "zh-Hans", QuickTranslateTone.Default, At(1));
        original.SaveToFile(path);
        var originalContents = File.ReadAllText(path);

        QuickTranslateHistory loaded;
        using (var lockStream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            loaded = QuickTranslateHistory.LoadFromFile(path);
            Assert.Empty(loaded.Items);
            Assert.True(loaded.IsReadOnly);
        }

        // A transient lock must disable saving for the whole lifetime of the load result.
        Assert.True(loaded.Add("new", "新", "zh-Hans", QuickTranslateTone.Default, At(2)));
        loaded.SaveToFile(path);
        Assert.Equal(originalContents, File.ReadAllText(path));
    }

    [Fact]
    public void LoadFromFileMissingFileIsWritableAndSavesNormally()
    {
        var path = Path.Combine(_tempDirectory, "missing", "history.json");

        var loaded = QuickTranslateHistory.LoadFromFile(path);

        Assert.Empty(loaded.Items);
        Assert.False(loaded.IsReadOnly);

        Assert.True(loaded.Add("hello", "你好", "zh-Hans", QuickTranslateTone.Default, At(1)));
        loaded.SaveToFile(path);
        Assert.True(File.Exists(path));
        var reloaded = QuickTranslateHistory.LoadFromFile(path);
        Assert.Equal(["hello"], reloaded.Items.Select(i => i.SourceText));
    }

    [Fact]
    public void SaveAndLoadRoundTripThroughFile()
    {
        var path = Path.Combine(_tempDirectory, "nested", "history.json");
        var history = new QuickTranslateHistory(maxItems: 5);
        history.Add("hello", "你好", "zh-Hans", QuickTranslateTone.Default, At(1));
        history.Add("bonjour", "法式问候", "fr", QuickTranslateTone.Natural, At(2));

        history.SaveToFile(path);

        Assert.True(File.Exists(path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));

        var loaded = QuickTranslateHistory.LoadFromFile(path, maxItems: 5);
        Assert.Equal(history.Items, loaded.Items);
        Assert.Equal(5, loaded.MaxItems);

        // Saving again replaces the existing file rather than failing or appending.
        history.Add("hola", "西班牙语问候", "es", QuickTranslateTone.Concise, At(3));
        history.SaveToFile(path);
        var reloaded = QuickTranslateHistory.LoadFromFile(path, maxItems: 5);
        Assert.Equal(["hola", "bonjour", "hello"], reloaded.Items.Select(i => i.SourceText));
    }

    [Fact]
    public void LoadFromFileReturnsEmptyHistoryWhenMissingUnreadableOrCorrupt()
    {
        var missing = Path.Combine(_tempDirectory, "does-not-exist", "history.json");
        Assert.Empty(QuickTranslateHistory.LoadFromFile(missing, maxItems: 7).Items);
        Assert.Equal(7, QuickTranslateHistory.LoadFromFile(missing, maxItems: 7).MaxItems);

        Directory.CreateDirectory(_tempDirectory);
        var corrupt = Path.Combine(_tempDirectory, "corrupt.json");
        File.WriteAllText(corrupt, "{ this is not valid json");
        Assert.Empty(QuickTranslateHistory.LoadFromFile(corrupt).Items);

        // A directory path cannot be read as a file: still recovers to an empty history.
        var isDirectory = Path.Combine(_tempDirectory, "a-directory");
        Directory.CreateDirectory(isDirectory);
        Assert.Empty(QuickTranslateHistory.LoadFromFile(isDirectory).Items);
    }

    [Fact]
    public void SaveAndLoadValidateFilePath()
    {
        var history = new QuickTranslateHistory();
        Assert.Throws<ArgumentException>(() => history.SaveToFile("   "));
        Assert.Throws<ArgumentException>(() => QuickTranslateHistory.LoadFromFile(string.Empty));
        Assert.Throws<ArgumentException>(() => history.SaveToFile(null!));
    }

    [Fact]
    public void FileRoundTripSurvivesToneAndTimestampFidelity()
    {
        var path = Path.Combine(_tempDirectory, "tone.json");
        var history = new QuickTranslateHistory();
        var created = new DateTimeOffset(2026, 3, 15, 8, 30, 45, TimeSpan.FromHours(8));
        history.Add("text", "文本", "zh-Hans", QuickTranslateTone.Concise, created);
        history.SaveToFile(path);

        var loaded = QuickTranslateHistory.LoadFromFile(path);
        var item = Assert.Single(loaded.Items);
        Assert.Equal(QuickTranslateTone.Concise, item.Tone);
        Assert.Equal(created, item.CreatedAt);
        Assert.Equal("zh-Hans", item.TargetLanguageCode);

        // The persisted file is plain JSON that contains the enum name (string enum converter).
        var raw = File.ReadAllText(path);
        Assert.Contains("\"concise\"", raw, StringComparison.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
    }
}
