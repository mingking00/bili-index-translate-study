using System.Text.Json;
using System.Text.Json.Serialization;

namespace BiliIndexTranslate.Core.Translation;

/// <summary>A single quick-translate result remembered for the history list.</summary>
public sealed record QuickTranslateHistoryItem(
    string SourceText,
    string Translation,
    string TargetLanguageCode,
    QuickTranslateTone Tone,
    DateTimeOffset CreatedAt);

/// <summary>
/// Bounded, most-recent-first history of quick translations with case-insensitive search,
/// JSON round-tripping, and crash-tolerant file persistence (atomic temp-file write + replace).
/// Pure model: no WPF, no I/O on construction.
/// </summary>
public sealed class QuickTranslateHistory
{
    public const int DefaultMaxItems = 40;

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly List<QuickTranslateHistoryItem> _items = [];

    public QuickTranslateHistory(int maxItems = DefaultMaxItems)
    {
        MaxItems = maxItems <= 0 ? DefaultMaxItems : maxItems;
        Items = _items.AsReadOnly();
    }

    public int MaxItems { get; }

    public IReadOnlyList<QuickTranslateHistoryItem> Items { get; }

    /// <summary>Saving is disabled when the existing history could not be read. In-memory edits are still allowed.</summary>
    public bool IsReadOnly { get; private set; }

    /// <summary>
    /// Adds a trimmed entry at index 0 (most recent first). Blank source or blank translation is ignored.
    /// Any existing entry with the same source text, target language code (both case-insensitive), and tone
    /// is removed first so the newest version is promoted to the top. The list is capped to <see cref="MaxItems"/>.
    /// </summary>
    public bool Add(
        string? sourceText,
        string? translation,
        string? targetLanguageCode,
        QuickTranslateTone tone,
        DateTimeOffset createdAt)
    {
        var source = (sourceText ?? string.Empty).Trim();
        var translated = (translation ?? string.Empty).Trim();
        if (source.Length == 0 || translated.Length == 0) return false;

        var language = (targetLanguageCode ?? string.Empty).Trim();
        _items.RemoveAll(existing =>
            string.Equals(existing.SourceText, source, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.TargetLanguageCode, language, StringComparison.OrdinalIgnoreCase)
            && existing.Tone == tone);

        _items.Insert(0, new QuickTranslateHistoryItem(source, translated, language, tone, createdAt));
        if (_items.Count > MaxItems)
            _items.RemoveRange(MaxItems, _items.Count - MaxItems);
        return true;
    }

    /// <summary>
    /// Case-insensitive substring match over source text and translation, preserving newest-first order.
    /// A blank query returns every item.
    /// </summary>
    public IReadOnlyList<QuickTranslateHistoryItem> Search(string? query)
    {
        var needle = (query ?? string.Empty).Trim();
        if (needle.Length == 0) return _items.ToArray();

        var matches = new List<QuickTranslateHistoryItem>();
        foreach (var item in _items)
        {
            if (item.SourceText.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || item.Translation.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(item);
            }
        }
        return matches;
    }

    public bool RemoveAt(int index)
    {
        if (index < 0 || index >= _items.Count) return false;
        _items.RemoveAt(index);
        return true;
    }

    public void Clear() => _items.Clear();

    public string SerializeJson() =>
        JsonSerializer.Serialize(new HistoryEnvelope(_items), SerializerOptions);

    /// <summary>
    /// Parses a previously serialized history. Null, blank, or corrupt JSON yields an empty history;
    /// individual null or blank entries are skipped, and the list is capped to <paramref name="maxItems"/>.
    /// </summary>
    public static QuickTranslateHistory DeserializeJson(string? json, int maxItems = DefaultMaxItems)
    {
        var history = new QuickTranslateHistory(maxItems);
        if (string.IsNullOrWhiteSpace(json)) return history;

        try
        {
            using var document = JsonDocument.Parse(json, DocumentOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return history;
            if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                return history;

            foreach (var element in items.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object) continue;

                var source = ReadString(element, "sourceText");
                var translation = ReadString(element, "translation");
                if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(translation)) continue;

                var language = ReadString(element, "targetLanguageCode");
                var tone = ReadTone(element);

                var createdAt = element.TryGetProperty("createdAt", out var created) && created.ValueKind == JsonValueKind.String
                    && created.TryGetDateTimeOffset(out var parsed)
                        ? parsed
                        : DateTimeOffset.MinValue;

                // Respect the history cap while preserving the order stored in the file.
                history._items.Add(new QuickTranslateHistoryItem(
                    source!.Trim(),
                    translation!.Trim(),
                    (language ?? string.Empty).Trim(),
                    tone,
                    createdAt));
                if (history._items.Count >= history.MaxItems) break;
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // GetString can reject an unpaired surrogate even after the document parsed successfully.
            return new QuickTranslateHistory(maxItems);
        }

        return history;
    }

    /// <summary>Missing or corrupt files yield an empty history. Read failures also disable saving.</summary>
    public static QuickTranslateHistory LoadFromFile(string filePath, int maxItems = DefaultMaxItems)
    {
        ValidatePath(filePath);
        string raw;
        try
        {
            // File.Exists can mask access errors as a missing file.
            raw = File.ReadAllText(filePath);
        }
        catch (FileNotFoundException) { return new QuickTranslateHistory(maxItems); }
        catch (DirectoryNotFoundException) { return new QuickTranslateHistory(maxItems); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new QuickTranslateHistory(maxItems) { IsReadOnly = true };
        }

        return DeserializeJson(raw, maxItems);
    }

    /// <summary>
    /// Atomic write: serializes into a temp file in the same directory, then replaces the target.
    /// Creates the parent directory when needed.
    /// </summary>
    public void SaveToFile(string filePath)
    {
        if (IsReadOnly) return;
        ValidatePath(filePath);
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var temp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, SerializeJson());
            // overwrite: true maps to File.Replace semantics where supported, and to a plain move otherwise;
            // it never fails just because the destination already exists.
            File.Move(temp, filePath, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static void ValidatePath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("File path must not be null or whitespace.", nameof(filePath));
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static QuickTranslateTone ReadTone(JsonElement element)
    {
        if (!element.TryGetProperty("tone", out var tone)) return default;
        if (tone.ValueKind == JsonValueKind.Number && tone.TryGetInt32(out var numeric)
            && Enum.IsDefined((QuickTranslateTone)numeric))
        {
            return (QuickTranslateTone)numeric;
        }
        if (tone.ValueKind == JsonValueKind.String)
        {
            var text = tone.GetString();
            if (text is not null && Enum.TryParse<QuickTranslateTone>(text, ignoreCase: true, out var parsed)
                && Enum.IsDefined(parsed))
            {
                return parsed;
            }
        }
        return default;
    }

    private sealed record HistoryEnvelope(IReadOnlyList<QuickTranslateHistoryItem> Items);
}
