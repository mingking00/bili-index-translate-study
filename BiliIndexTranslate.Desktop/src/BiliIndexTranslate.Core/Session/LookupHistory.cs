using System.Text.Json;
using System.Text.Json.Serialization;

namespace BiliIndexTranslate.Core.Session;

/// <summary>Which kinds of lookup history entry a query should return.</summary>
public enum LookupHistoryFilter
{
    All,
    Text,
    Vision,
}

/// <summary>A single lookup result remembered for the session history list.</summary>
public sealed record LookupHistoryEntry(
    string SourceText,
    string Translation,
    string TargetLanguageCode,
    string SourceApp,
    bool IsVision,
    DateTimeOffset CreatedAt);

/// <summary>
/// Bounded, most-recent-first history of text and vision lookups with case-insensitive filtering,
/// JSON round-tripping, and crash-tolerant file persistence (atomic temp-file write + replace).
/// Pure model: no WPF, no I/O on construction.
/// </summary>
public sealed class LookupHistory
{
    public const int DefaultMaxItems = 60;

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
    };

    private readonly List<LookupHistoryEntry> _items = [];

    public LookupHistory(int maxItems = DefaultMaxItems)
    {
        MaxItems = maxItems <= 0 ? DefaultMaxItems : maxItems;
        Items = _items.AsReadOnly();
    }

    public int MaxItems { get; }

    public IReadOnlyList<LookupHistoryEntry> Items { get; }

    /// <summary>Saving is disabled when the existing history could not be read. In-memory edits are still allowed.</summary>
    public bool IsReadOnly { get; private set; }

    /// <summary>Raised after the contents actually change.</summary>
    public event Action? Changed;

    /// <summary>
    /// Adds a trimmed entry at index 0 (most recent first). Blank source or blank translation is ignored.
    /// Any existing entry with the same source text, target language code (both case-insensitive), and
    /// <paramref name="isVision"/> is removed first so the newest version is promoted to the top.
    /// The list is capped to <see cref="MaxItems"/>.
    /// </summary>
    public bool Add(
        string? sourceText,
        string? translation,
        string? targetLanguageCode,
        string? sourceApp,
        bool isVision,
        DateTimeOffset createdAt)
    {
        var source = (sourceText ?? string.Empty).Trim();
        var translated = (translation ?? string.Empty).Trim();
        if (source.Length == 0 || translated.Length == 0) return false;

        var language = (targetLanguageCode ?? string.Empty).Trim();
        var app = (sourceApp ?? string.Empty).Trim();

        _items.RemoveAll(existing =>
            string.Equals(existing.SourceText, source, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.TargetLanguageCode, language, StringComparison.OrdinalIgnoreCase)
            && existing.IsVision == isVision);

        _items.Insert(0, new LookupHistoryEntry(source, translated, language, app, isVision, createdAt));
        if (_items.Count > MaxItems)
            _items.RemoveRange(MaxItems, _items.Count - MaxItems);

        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Filters by kind and performs a case-insensitive substring match across source text, translation,
    /// and source app, preserving newest-first order. A blank query returns every entry of the selected kind.
    /// </summary>
    public IReadOnlyList<LookupHistoryEntry> Query(string? query, LookupHistoryFilter filter = LookupHistoryFilter.All)
    {
        var needle = (query ?? string.Empty).Trim();

        var matches = new List<LookupHistoryEntry>();
        foreach (var item in _items)
        {
            if (!MatchesFilter(item, filter)) continue;
            if (needle.Length > 0
                && !item.SourceText.Contains(needle, StringComparison.OrdinalIgnoreCase)
                && !item.Translation.Contains(needle, StringComparison.OrdinalIgnoreCase)
                && !item.SourceApp.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            matches.Add(item);
        }
        return matches;
    }

    public bool RemoveAt(int index)
    {
        if (index < 0 || index >= _items.Count) return false;
        _items.RemoveAt(index);
        Changed?.Invoke();
        return true;
    }

    /// <summary>Removes the first entry equal to <paramref name="entry"/>.</summary>
    public bool Remove(LookupHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!_items.Remove(entry)) return false;
        Changed?.Invoke();
        return true;
    }

    /// <summary>Empties the history; raises <see cref="Changed"/> only when something was removed.</summary>
    public void Clear()
    {
        if (_items.Count == 0) return;
        _items.Clear();
        Changed?.Invoke();
    }

    public string SerializeJson() =>
        JsonSerializer.Serialize(new HistoryEnvelope(_items), SerializerOptions);

    /// <summary>
    /// Parses a previously serialized history. Null, blank, or corrupt JSON yields an empty history;
    /// individual null or blank entries are skipped, and the list is capped to <paramref name="maxItems"/>.
    /// </summary>
    public static LookupHistory DeserializeJson(string? json, int maxItems = DefaultMaxItems)
    {
        var history = new LookupHistory(maxItems);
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
                var app = ReadString(element, "sourceApp");
                var isVision = element.TryGetProperty("isVision", out var vision) && vision.ValueKind == JsonValueKind.True;

                var createdAt = element.TryGetProperty("createdAt", out var created) && created.ValueKind == JsonValueKind.String
                    && created.TryGetDateTimeOffset(out var parsed)
                        ? parsed
                        : DateTimeOffset.MinValue;

                // Respect the history cap while preserving the order stored in the file.
                history._items.Add(new LookupHistoryEntry(
                    source!.Trim(),
                    translation!.Trim(),
                    (language ?? string.Empty).Trim(),
                    (app ?? string.Empty).Trim(),
                    isVision,
                    createdAt));
                if (history._items.Count >= history.MaxItems) break;
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // GetString can reject an unpaired surrogate even after the document parsed successfully.
            return new LookupHistory(maxItems);
        }

        return history;
    }

    /// <summary>Missing or corrupt files yield an empty history. Read failures also disable saving.</summary>
    public static LookupHistory LoadFromFile(string filePath, int maxItems = DefaultMaxItems)
    {
        ValidatePath(filePath);
        string raw;
        try
        {
            // File.Exists can mask access errors as a missing file.
            raw = File.ReadAllText(filePath);
        }
        catch (FileNotFoundException) { return new LookupHistory(maxItems); }
        catch (DirectoryNotFoundException) { return new LookupHistory(maxItems); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new LookupHistory(maxItems) { IsReadOnly = true };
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

    private static bool MatchesFilter(LookupHistoryEntry item, LookupHistoryFilter filter) => filter switch
    {
        LookupHistoryFilter.Text => !item.IsVision,
        LookupHistoryFilter.Vision => item.IsVision,
        _ => true,
    };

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

    private sealed record HistoryEnvelope(IReadOnlyList<LookupHistoryEntry> Items);
}
