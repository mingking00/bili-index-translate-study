using BiliIndexTranslate.Core.Session;
using Xunit;

namespace BiliIndexTranslate.Core.Tests;

public sealed class LookupHistoryTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(
        Path.GetTempPath(), "BiliIndexTranslate.LookupHistoryTests." + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDirectory)) Directory.Delete(_tempDirectory, recursive: true);
        }
        catch (IOException) { /* best effort cleanup */ }
        catch (UnauthorizedAccessException) { /* best effort cleanup */ }
    }

    private static DateTimeOffset At(int minutes) =>
        new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(minutes);

    private static int CountChanged(LookupHistory history)
    {
        var count = 0;
        history.Changed += () => count++;
        return count;
    }

    [Fact]
    public void AddPlacesNewestEntryFirst()
    {
        var history = new LookupHistory();
        Assert.True(history.Add("first", "第一", "zh-Hans", "bilibili", isVision: false, At(1)));
        Assert.True(history.Add("second", "第二", "zh-Hans", "bilibili", isVision: true, At(2)));

        Assert.Equal(["second", "first"], history.Items.Select(i => i.SourceText));
        Assert.Equal(At(2), history.Items[0].CreatedAt);
        Assert.True(history.Items[0].IsVision);
        Assert.False(history.Items[1].IsVision);
        Assert.Equal("bilibili", history.Items[0].SourceApp);
    }

    [Fact]
    public void AddTrimsFieldsAndRejectsBlankSourceOrTranslation()
    {
        var history = new LookupHistory();
        Assert.False(history.Add(null, "x", "en", "app", isVision: false, At(1)));
        Assert.False(history.Add("   ", "x", "en", "app", isVision: false, At(1)));
        Assert.False(history.Add("source", null, "en", "app", isVision: false, At(1)));
        Assert.False(history.Add("source", "  \t ", "en", "app", isVision: true, At(1)));
        Assert.Empty(history.Items);

        Assert.True(history.Add("  hello  ", "  你好  ", "  zh-Hans  ", "  Chrome  ", isVision: false, At(2)));
        var entry = Assert.Single(history.Items);
        Assert.Equal("hello", entry.SourceText);
        Assert.Equal("你好", entry.Translation);
        Assert.Equal("zh-Hans", entry.TargetLanguageCode);
        Assert.Equal("Chrome", entry.SourceApp);
    }

    [Fact]
    public void AddNormalizesNullSourceAppToEmptyString()
    {
        var history = new LookupHistory();
        Assert.True(history.Add("hello", "你好", "zh-Hans", null, isVision: false, At(1)));
        Assert.True(history.Add("world", "世界", "zh-Hans", "   ", isVision: false, At(2)));

        Assert.Equal(string.Empty, history.Items[0].SourceApp);
        Assert.Equal(string.Empty, history.Items[1].SourceApp);
    }

    [Fact]
    public void RejectedAddDoesNotRaiseChanged()
    {
        var history = new LookupHistory();
        var changes = 0;
        history.Changed += () => changes++;

        Assert.False(history.Add(null, null, "en", "app", isVision: false, At(1)));
        Assert.False(history.Add("   ", "translation", "en", "app", isVision: false, At(1)));
        Assert.False(history.Add("source", "   ", "en", "app", isVision: true, At(1)));

        Assert.Equal(0, changes);
        Assert.Empty(history.Items);
    }

    [Fact]
    public void AddRaisesChangedOnSuccessfulInsert()
    {
        var history = new LookupHistory();
        var changes = 0;
        history.Changed += () => changes++;

        history.Add("hello", "你好", "zh-Hans", "app", isVision: false, At(1));
        Assert.Equal(1, changes);

        history.Add("hello", "您好", "zh-Hans", "app", isVision: false, At(2));
        Assert.Equal(2, changes);
    }

    [Fact]
    public void AddPromotesDuplicateWithSameSourceTargetAndKind()
    {
        var history = new LookupHistory();
        history.Add("hello", "你好", "zh-Hans", "app", isVision: false, At(1));
        history.Add("other", "其他", "zh-Hans", "app", isVision: false, At(2));
        history.Add("Hello", "您好", "ZH-HANS", "app", isVision: false, At(3));

        Assert.Equal(2, history.Items.Count);
        Assert.Equal("Hello", history.Items[0].SourceText);
        Assert.Equal("您好", history.Items[0].Translation);
        Assert.Equal(At(3), history.Items[0].CreatedAt);
        Assert.Equal("other", history.Items[1].SourceText);
    }

    [Fact]
    public void AddKeepsEntriesWithDifferentKindOrTargetLanguageDistinct()
    {
        var history = new LookupHistory();
        history.Add("hello", "你好", "zh-Hans", "app", isVision: false, At(1));
        history.Add("hello", "你好（截图）", "zh-Hans", "app", isVision: true, At(2));
        history.Add("hello", "こんにちは", "ja", "app", isVision: false, At(3));

        Assert.Equal(3, history.Items.Count);
        Assert.Equal(["ja", "zh-Hans", "zh-Hans"], history.Items.Select(i => i.TargetLanguageCode));
        Assert.True(history.Items[1].IsVision);
        Assert.False(history.Items[0].IsVision);
        Assert.False(history.Items[2].IsVision);
    }

    [Fact]
    public void AddDeduplicatesEvenWhenTheDuplicateWasOldest()
    {
        var history = new LookupHistory();
        history.Add("alpha", "甲", "en", "app", isVision: false, At(1));
        history.Add("beta", "乙", "en", "app", isVision: false, At(2));
        history.Add("gamma", "丙", "en", "app", isVision: false, At(3));
        history.Add("ALPHA", "甲（新）", "EN", "app", isVision: false, At(4));

        Assert.Equal(["ALPHA", "gamma", "beta"], history.Items.Select(i => i.SourceText));
        Assert.Equal("甲（新）", history.Items[0].Translation);
    }

    [Fact]
    public void CapacityIsCappedAndOldestEntriesAreEvicted()
    {
        var history = new LookupHistory(maxItems: 3);
        Assert.Equal(3, history.MaxItems);
        for (var i = 1; i <= 5; i++) history.Add($"s{i}", $"t{i}", "en", "app", isVision: false, At(i));

        Assert.Equal(["s5", "s4", "s3"], history.Items.Select(i => i.SourceText));
        Assert.Equal(3, history.Items.Count);
    }

    [Fact]
    public void ReAddingAnExistingEntryKeepsTheCapStable()
    {
        var history = new LookupHistory(maxItems: 2);
        history.Add("a", "甲", "en", "app", isVision: false, At(1));
        history.Add("b", "乙", "en", "app", isVision: false, At(2));
        history.Add("a", "甲二", "en", "app", isVision: false, At(3));

        Assert.Equal(["a", "b"], history.Items.Select(i => i.SourceText));
        Assert.Equal("甲二", history.Items[0].Translation);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-7)]
    [InlineData(int.MinValue)]
    public void NonPositiveMaxItemsClampsToDefault(int requested)
    {
        var history = new LookupHistory(requested);
        Assert.Equal(LookupHistory.DefaultMaxItems, history.MaxItems);
        Assert.Equal(60, LookupHistory.DefaultMaxItems);
    }

    [Fact]
    public void QueryFiltersByKind()
    {
        var history = new LookupHistory();
        history.Add("text lookup", "文本查询", "zh-Hans", "app", isVision: false, At(1));
        history.Add("vision lookup", "视觉查询", "zh-Hans", "app", isVision: true, At(2));
        history.Add("another text", "另一个文本", "zh-Hans", "app", isVision: false, At(3));

        Assert.Equal(3, history.Query(null).Count);
        Assert.Equal(["another text", "text lookup"], history.Query(null, LookupHistoryFilter.Text).Select(i => i.SourceText));
        Assert.Equal(["vision lookup"], history.Query(null, LookupHistoryFilter.Vision).Select(i => i.SourceText));
        Assert.Equal(3, history.Query(null, LookupHistoryFilter.All).Count);

        Assert.Equal(["another text"], history.Query("another", LookupHistoryFilter.Text).Select(i => i.SourceText));
        Assert.Empty(history.Query("another", LookupHistoryFilter.Vision));
        Assert.Equal(["vision lookup"], history.Query("lookup", LookupHistoryFilter.Vision).Select(i => i.SourceText));
    }

    [Fact]
    public void QueryMatchesSourceTranslationAndSourceAppCaseInsensitivelyInOrder()
    {
        var history = new LookupHistory();
        history.Add("Hello World", "你好世界", "zh-Hans", "bilibili", isVision: false, At(1));
        history.Add("Good Morning", "早上好", "zh-Hans", "Chrome", isVision: true, At(2));
        history.Add("SUNSHINE", "阳光", "zh-Hans", "Notepad", isVision: false, At(3));

        Assert.Equal(["SUNSHINE"], history.Query("sun").Select(i => i.SourceText));
        Assert.Equal(["Good Morning"], history.Query("早上").Select(i => i.SourceText));
        Assert.Equal(["SUNSHINE"], history.Query("SUNSHINE").Select(i => i.SourceText));
        Assert.Equal(["Hello World"], history.Query("WORLD").Select(i => i.SourceText));
        Assert.Equal(["Good Morning"], history.Query("chrome").Select(i => i.SourceText));
        Assert.Equal(["SUNSHINE", "Good Morning", "Hello World"], history.Query("i").Select(i => i.SourceText));
        Assert.Equal(["SUNSHINE", "Good Morning", "Hello World"], history.Query("o").Select(i => i.SourceText));
        Assert.Empty(history.Query("missing"));
        Assert.Equal(3, history.Query(null).Count);
        Assert.Equal(3, history.Query("   ").Count);
        Assert.Empty(new LookupHistory().Query("anything"));
    }

    [Fact]
    public void RemoveAtRejectsOutOfRangeAndRemovesValidIndex()
    {
        var history = new LookupHistory();
        Assert.False(history.RemoveAt(0));
        Assert.False(history.RemoveAt(-1));
        history.Add("a", "甲", "en", "app", isVision: false, At(1));
        history.Add("b", "乙", "en", "app", isVision: false, At(2));
        history.Add("c", "丙", "en", "app", isVision: false, At(3));

        Assert.False(history.RemoveAt(3));
        Assert.False(history.RemoveAt(-1));
        Assert.True(history.RemoveAt(1));
        Assert.Equal(["c", "a"], history.Items.Select(i => i.SourceText));
        Assert.True(history.RemoveAt(0));
        Assert.Equal(["a"], history.Items.Select(i => i.SourceText));
    }

    [Fact]
    public void RemoveAtRaisesChangedOnlyForActualRemovals()
    {
        var history = new LookupHistory();
        var changes = 0;
        history.Changed += () => changes++;

        Assert.False(history.RemoveAt(0));
        Assert.Equal(0, changes);

        history.Add("a", "甲", "en", "app", isVision: false, At(1));
        Assert.Equal(1, changes);

        Assert.False(history.RemoveAt(5));
        Assert.Equal(1, changes);

        Assert.True(history.RemoveAt(0));
        Assert.Equal(2, changes);
    }

    [Fact]
    public void RemoveRemovesMatchingEntryAndRejectsUnknownEntry()
    {
        var history = new LookupHistory();
        var changes = 0;
        history.Changed += () => changes++;

        history.Add("a", "甲", "en", "app", isVision: false, At(1));
        history.Add("b", "乙", "en", "app", isVision: true, At(2));
        var additions = changes;

        var target = history.Items[0];
        var unknown = target with { SourceText = "not present" };

        Assert.False(history.Remove(unknown));
        Assert.Equal(additions, changes);

        Assert.True(history.Remove(target));
        Assert.Equal(additions + 1, changes);
        Assert.Equal(["a"], history.Items.Select(i => i.SourceText));

        // Removing the same instance again is a no-op and raises no event.
        Assert.False(history.Remove(target));
        Assert.Equal(additions + 1, changes);
    }

    [Fact]
    public void RemoveRejectsNullEntry()
    {
        var history = new LookupHistory();
        Assert.Throws<ArgumentNullException>(() => history.Remove(null!));
    }

    [Fact]
    public void ClearEmptiesHistoryAndRaisesChangedOncePerMutation()
    {
        var history = new LookupHistory();
        var changes = 0;
        history.Changed += () => changes++;

        history.Clear();
        Assert.Equal(0, changes);

        history.Add("a", "甲", "en", "app", isVision: false, At(1));
        Assert.Equal(1, changes);

        history.Clear();
        Assert.Empty(history.Items);
        Assert.Equal(2, changes);

        history.Clear();
        Assert.Equal(2, changes);

        Assert.False(history.RemoveAt(0));
        Assert.True(history.Add("b", "乙", "en", "app", isVision: false, At(2)));
        Assert.Single(history.Items);
    }

    [Fact]
    public void SerializeAndDeserializeRoundTripPreservesItems()
    {
        var history = new LookupHistory();
        history.Add("first", "第一", "zh-Hans", "bilibili", isVision: false, At(1));
        history.Add("second", "第二", "ja", "Chrome", isVision: true, At(2));

        var json = history.SerializeJson();
        var restored = LookupHistory.DeserializeJson(json);

        Assert.Equal(history.Items, restored.Items);
        Assert.Equal(LookupHistory.DefaultMaxItems, restored.MaxItems);
    }

    [Fact]
    public void SerializeJsonUsesCamelCasePropertyNames()
    {
        var history = new LookupHistory();
        history.Add("hello", "你好", "zh-Hans", "app", isVision: true, At(1));

        var raw = history.SerializeJson();

        Assert.Contains("\"isVision\": true", raw, StringComparison.Ordinal);
        Assert.Contains("\"sourceApp\": \"app\"", raw, StringComparison.Ordinal);
        Assert.Contains("\"targetLanguageCode\": \"zh-Hans\"", raw, StringComparison.Ordinal);
        Assert.Contains("\"createdAt\"", raw, StringComparison.Ordinal);
    }

    [Fact]
    public void DeserializeSkipsInvalidEntriesAndRespectsMaxItems()
    {
        var json = """
        {
          "items": [
            null,
            { "sourceText": "  ", "translation": "x", "targetLanguageCode": "en", "sourceApp": "app", "isVision": false, "createdAt": "2026-01-01T00:00:00+00:00" },
            { "sourceText": "keep", "translation": " 保留 ", "targetLanguageCode": "zh-Hans", "sourceApp": "bilibili", "isVision": true, "createdAt": "2026-01-01T00:00:00+00:00" },
            { "sourceText": "second", "translation": "第二", "targetLanguageCode": "en", "sourceApp": " Chrome ", "isVision": false, "createdAt": "2026-01-02T00:00:00+00:00" },
            { "sourceText": "third", "translation": "第三", "targetLanguageCode": "en" }
          ]
        }
        """;

        var limited = LookupHistory.DeserializeJson(json, maxItems: 2);

        Assert.Equal(2, limited.Items.Count);
        Assert.Equal("keep", limited.Items[0].SourceText);
        Assert.Equal("保留", limited.Items[0].Translation);
        Assert.True(limited.Items[0].IsVision);
        Assert.Equal("bilibili", limited.Items[0].SourceApp);
        Assert.Equal("second", limited.Items[1].SourceText);
        Assert.Equal("Chrome", limited.Items[1].SourceApp);
        Assert.Equal(At(1440), limited.Items[1].CreatedAt);

        var all = LookupHistory.DeserializeJson(json);
        Assert.Equal(3, all.Items.Count);
        Assert.Equal("third", all.Items[2].SourceText);
        Assert.False(all.Items[2].IsVision);
        Assert.Equal(string.Empty, all.Items[2].SourceApp);
        Assert.Equal(DateTimeOffset.MinValue, all.Items[2].CreatedAt);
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
        var history = LookupHistory.DeserializeJson(json);
        Assert.NotNull(history);
        Assert.Empty(history.Items);
        Assert.Equal(LookupHistory.DefaultMaxItems, history.MaxItems);
    }

    [Fact]
    public void DeserializeHonorsRequestedMaxItemsOnCorruptInput()
    {
        var history = LookupHistory.DeserializeJson("{ \"items\": ", maxItems: 7);
        Assert.Equal(7, history.MaxItems);
        Assert.Empty(history.Items);
    }

    [Fact]
    public void DeserializeRecoversFromAnUnpairedSurrogateInsteadOfThrowing()
    {
        // GetString rejects a lone \uD800 even though the JSON document itself parses.
        const string json = "{\"items\":[{\"sourceText\":\"\\uD800\",\"translation\":\"bad\"}]}";

        var history = LookupHistory.DeserializeJson(json);

        Assert.NotNull(history);
        Assert.Empty(history.Items);
        Assert.Equal(LookupHistory.DefaultMaxItems, history.MaxItems);
    }

    [Fact]
    public void ItemsIsAReadOnlyViewNotTheInternalMutableList()
    {
        var history = new LookupHistory();
        history.Add("hello", "你好", "zh-Hans", "app", isVision: false, At(1));

        Assert.False(history.Items is List<LookupHistoryEntry>);
        var list = Assert.IsAssignableFrom<IList<LookupHistoryEntry>>(history.Items);
        Assert.True(list.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => list.Clear());
        Assert.Single(history.Items);
    }

    [Fact]
    public void LoadFromFileWithTransientLockReturnsReadOnlyHistoryThatNeverOverwritesTheFile()
    {
        Directory.CreateDirectory(_tempDirectory);
        var path = Path.Combine(_tempDirectory, "locked.json");
        var original = new LookupHistory();
        original.Add("keep", "保留", "zh-Hans", "bilibili", isVision: false, At(1));
        original.SaveToFile(path);
        var originalContents = File.ReadAllText(path);

        LookupHistory loaded;
        using (var lockStream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            loaded = LookupHistory.LoadFromFile(path);
            Assert.Empty(loaded.Items);
            Assert.True(loaded.IsReadOnly);
        }

        // A transient lock must disable saving for the whole lifetime of the load result.
        Assert.True(loaded.Add("new", "新", "zh-Hans", "app", isVision: false, At(2)));
        loaded.SaveToFile(path);
        Assert.Equal(originalContents, File.ReadAllText(path));
    }

    [Fact]
    public void LoadFromFileMissingFileIsWritableAndSavesNormally()
    {
        var path = Path.Combine(_tempDirectory, "missing", "lookup-history.json");

        var loaded = LookupHistory.LoadFromFile(path);

        Assert.Empty(loaded.Items);
        Assert.False(loaded.IsReadOnly);

        Assert.True(loaded.Add("hello", "你好", "zh-Hans", "bilibili", isVision: false, At(1)));
        loaded.SaveToFile(path);
        Assert.True(File.Exists(path));
        var reloaded = LookupHistory.LoadFromFile(path);
        Assert.Equal(["hello"], reloaded.Items.Select(i => i.SourceText));
    }

    [Fact]
    public void SaveAndLoadRoundTripThroughFile()
    {
        var path = Path.Combine(_tempDirectory, "nested", "lookup-history.json");
        var history = new LookupHistory(maxItems: 5);
        history.Add("hello", "你好", "zh-Hans", "bilibili", isVision: false, At(1));
        history.Add("bonjour", "法式问候", "fr", "Chrome", isVision: true, At(2));

        history.SaveToFile(path);

        Assert.True(File.Exists(path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));

        var loaded = LookupHistory.LoadFromFile(path, maxItems: 5);
        Assert.Equal(history.Items, loaded.Items);
        Assert.Equal(5, loaded.MaxItems);

        // Saving again replaces the existing file rather than failing or appending.
        history.Add("hola", "西班牙语问候", "es", "Notepad", isVision: false, At(3));
        history.SaveToFile(path);
        var reloaded = LookupHistory.LoadFromFile(path, maxItems: 5);
        Assert.Equal(["hola", "bonjour", "hello"], reloaded.Items.Select(i => i.SourceText));
        Assert.Equal(["Notepad", "Chrome", "bilibili"], reloaded.Items.Select(i => i.SourceApp));
        Assert.Equal([false, true, false], reloaded.Items.Select(i => i.IsVision));
    }

    [Fact]
    public void LoadFromFileReturnsEmptyHistoryWhenMissingUnreadableOrCorrupt()
    {
        var missing = Path.Combine(_tempDirectory, "does-not-exist", "lookup-history.json");
        Assert.Empty(LookupHistory.LoadFromFile(missing, maxItems: 7).Items);
        Assert.Equal(7, LookupHistory.LoadFromFile(missing, maxItems: 7).MaxItems);

        Directory.CreateDirectory(_tempDirectory);
        var corrupt = Path.Combine(_tempDirectory, "corrupt.json");
        File.WriteAllText(corrupt, "{ this is not valid json");
        Assert.Empty(LookupHistory.LoadFromFile(corrupt).Items);

        // A directory path cannot be read as a file: still recovers to an empty history.
        var isDirectory = Path.Combine(_tempDirectory, "a-directory");
        Directory.CreateDirectory(isDirectory);
        Assert.Empty(LookupHistory.LoadFromFile(isDirectory).Items);
    }

    [Fact]
    public void SaveAndLoadValidateFilePath()
    {
        var history = new LookupHistory();
        Assert.Throws<ArgumentException>(() => history.SaveToFile("   "));
        Assert.Throws<ArgumentException>(() => LookupHistory.LoadFromFile(string.Empty));
        Assert.Throws<ArgumentException>(() => history.SaveToFile(null!));
    }

    [Fact]
    public void SaveToFileLeavesNoTempFileAfterSuccess()
    {
        Directory.CreateDirectory(_tempDirectory);
        var path = Path.Combine(_tempDirectory, "clean.json");
        var history = new LookupHistory();
        history.Add("a", "甲", "en", "app", isVision: false, At(1));

        history.SaveToFile(path);

        Assert.Empty(Directory.GetFiles(_tempDirectory, "*.tmp"));
        Assert.Equal([path], Directory.GetFiles(_tempDirectory));
    }

    [Fact]
    public void SaveToFileCleansUpTempFileWhenTargetCannotBeReplaced()
    {
        Directory.CreateDirectory(_tempDirectory);
        // A directory occupying the target path makes the replace step fail.
        var blocked = Path.Combine(_tempDirectory, "blocked.json");
        Directory.CreateDirectory(blocked);

        var history = new LookupHistory();
        history.Add("a", "甲", "en", "app", isVision: false, At(1));

        // Windows reports a directory occupying the target as UnauthorizedAccessException.
        Assert.ThrowsAny<Exception>(() => history.SaveToFile(blocked));
        Assert.Empty(Directory.GetFiles(_tempDirectory, "*.tmp"));
    }

    [Fact]
    public void FileRoundTripSurvivesTimestampAndFlagFidelity()
    {
        var path = Path.Combine(_tempDirectory, "fidelity.json");
        var history = new LookupHistory();
        var created = new DateTimeOffset(2026, 3, 15, 8, 30, 45, TimeSpan.FromHours(8));
        history.Add("text", "文本", "zh-Hans", "bilibili", isVision: true, created);
        history.SaveToFile(path);

        var loaded = LookupHistory.LoadFromFile(path);
        var entry = Assert.Single(loaded.Items);
        Assert.True(entry.IsVision);
        Assert.Equal(created, entry.CreatedAt);
        Assert.Equal("zh-Hans", entry.TargetLanguageCode);
        Assert.Equal("bilibili", entry.SourceApp);
    }
}
