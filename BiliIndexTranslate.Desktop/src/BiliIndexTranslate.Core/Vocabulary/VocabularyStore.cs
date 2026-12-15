using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using BiliIndexTranslate.Core.Diagnostics;

namespace BiliIndexTranslate.Core.Vocabulary;

public enum VocabularyToggleResult
{
    Added,
    Removed,

    /// <summary>The file was written by a newer version (or could not be read); nothing is changed.</summary>
    ReadOnly,

    /// <summary>The file could not be written; the change was undone.</summary>
    SaveFailed,

    /// <summary>Adding would take the book over <see cref="VocabularyStore.MaxEntries"/> entries; nothing is changed.</summary>
    Full,
}

public enum VocabularyAddResult
{
    Added,

    /// <summary>A compatible entry (or, for a sense, one with the same meaning) is already saved; nothing is changed.</summary>
    Exists,

    /// <summary>The book has <see cref="VocabularyStore.MaxEntries"/> entries; nothing is changed.</summary>
    Full,

    /// <summary>The text is blank or the context cannot be stored; nothing is changed.</summary>
    Invalid,
    ReadOnly,
    SaveFailed,
}

/// <param name="Entry">The entry that was added (<see cref="VocabularyAddResult.Added"/>).</param>
/// <param name="Existing">The entries that were already there, newest first (<see cref="VocabularyAddResult.Exists"/>).</param>
public sealed record VocabularyAddOutcome(VocabularyAddResult Result, VocabularyEntry? Entry = null, IReadOnlyList<VocabularyEntry>? Existing = null);

public enum VocabularyContextResult
{
    Added,

    /// <summary>That sentence is already saved for this entry.</summary>
    Exists,

    /// <summary>The entry already has <see cref="VocabularyContext.MaxPerEntry"/> sentences.</summary>
    Full,

    /// <summary>There is no word with this id.</summary>
    Missing,

    /// <summary>The context cannot be stored (see <see cref="VocabularyContext.Check"/>).</summary>
    Invalid,
    ReadOnly,
    SaveFailed,
}

public enum VocabularyReviewResult
{
    Recorded,
    Missing,
    ReadOnly,
    SaveFailed,
}

public enum VocabularyImportResult
{
    /// <summary>The plan had something to add and it was saved.</summary>
    Imported,

    /// <summary>Nothing in the backup is new: nothing was written.</summary>
    Unchanged,

    /// <summary>The book was written by a newer version (or could not be read); nothing is changed.</summary>
    ReadOnly,

    /// <summary>The file could not be written; the book is as it was.</summary>
    SaveFailed,
}

/// <param name="Plan">What the import did (or, for <see cref="VocabularyImportResult.Unchanged"/> and <see cref="VocabularyImportResult.SaveFailed"/>, would have done); null when the book is read-only.</param>
public sealed record VocabularyImportOutcome(VocabularyImportResult Result, VocabularyImportPlan? Plan);

/// <summary>
/// The vocabulary book: a plain JSON file <c>{ "schemaVersion": 2, "entries": [ ... ] }</c>, saved after every change
/// (temp file in the same folder, flushed, then replaced). Not encrypted and never sent anywhere. A malformed file is
/// moved to <c>*.bad-&lt;time&gt;</c> and the book starts empty. A file with a newer schema version is loaded as far as it
/// can be read but is read-only: writing it back would drop the fields a newer version added. A version 1 file is read as it is
/// and written back as version 2; the first time that happens it is copied to <c>*.v1-&lt;time&gt;</c> first (and when the copy fails
/// nothing is saved). Logs carry counts only.
/// </summary>
/// <summary>Why the store refuses changes: a newer schema, or a file it could not read or set aside.</summary>
public enum VocabularyReadOnlyReason
{
    None,
    NewerVersion,
    Unreadable,
}

public sealed class VocabularyStore
{
    public const int CurrentSchemaVersion = 2;

    /// <summary>Most entries the book holds; adding past it is refused.</summary>
    public const int MaxEntries = 5000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly object _gate = new();
    private readonly DiagnosticsLog? _log;
    private readonly List<VocabularyEntry> _entries = []; // newest first
    private bool _readOnly;
    private VocabularyReadOnlyReason _readOnlyReason;
    private string? _setAsideFileName;
    private bool _pendingV1Copy; // the file on disk is a version 1 book with entries that has not been copied yet
    private bool _v1CopyMade;

    public VocabularyStore(string filePath, DiagnosticsLog? log)
    {
        FilePath = filePath;
        _log = log;
        Load();
    }

    public string FilePath { get; }

    /// <summary>Copies a file without overwriting; a seam so tests can make the copy of a version 1 book fail.</summary>
    internal Action<string, string> CopyFile { get; set; } = static (from, to) => File.Copy(from, to, overwrite: false);

    /// <summary>Raised (on the thread that changed the book, outside the lock) after every change that was saved.</summary>
    public event Action? Changed;

    /// <summary>True when the file came from a newer version (or could not be read or set aside): every change is refused and nothing is written.</summary>
    /// <summary>Why <see cref="IsReadOnly"/> is true; <see cref="VocabularyReadOnlyReason.None"/> when it is not.</summary>
    public VocabularyReadOnlyReason ReadOnlyReason
    {
        get { lock (_gate) return _readOnlyReason; }
    }

    /// <summary>File name a malformed vocabulary file was moved to when this store loaded, or null.</summary>
    public string? SetAsideFileName
    {
        get { lock (_gate) return _setAsideFileName; }
    }

    public bool IsReadOnly
    {
        get { lock (_gate) return _readOnly; }
    }

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    /// <summary>A copy of the entries, newest first.</summary>
    public IReadOnlyList<VocabularyEntry> Entries
    {
        get { lock (_gate) return _entries.ToArray(); }
    }

    public VocabularyEntry? Find(VocabularyKind kind, string? text, string? targetLanguage)
    {
        var key = VocabularyEntry.MakeIdentityKey(kind, text, targetLanguage);
        lock (_gate) return FindByKey(key);
    }

    public bool Contains(VocabularyKind kind, string? text, string? targetLanguage) => Find(kind, text, targetLanguage) is not null;

    /// <summary>
    /// Adds the entry. When an entry with the same identity exists it is returned and nothing changes. Returns null when the
    /// book is read-only or could not be saved (the entry is then not added).
    /// </summary>
    public VocabularyEntry? Add(VocabularyEntry entry)
    {
        VocabularyEntry? stored;
        lock (_gate)
        {
            if (_readOnly) return null;
            if (string.IsNullOrWhiteSpace(entry.Text)) return null;
            if (FindByKey(entry.IdentityKey) is { } existing) return existing;
            if (_entries.Count >= MaxEntries) return null;
            _entries.Insert(0, entry);
            if (!SaveLocked()) { _entries.Remove(entry); return null; }
            stored = entry;
        }
        Changed?.Invoke();
        return stored;
    }

    /// <summary>Removes the entry with this id. False when it does not exist, the book is read-only or the save failed.</summary>
    public bool Remove(string id) => RemoveMany([id]);

    /// <summary>Removes the entries with these ids in one save. False when none existed, the book is read-only or the save failed.</summary>
    public bool RemoveMany(IEnumerable<string> ids)
    {
        var set = new HashSet<string>(ids, StringComparer.Ordinal);
        lock (_gate)
        {
            if (_readOnly || set.Count == 0) return false;
            var before = _entries.ToArray();
            if (_entries.RemoveAll(e => set.Contains(e.Id)) == 0) return false;
            if (!SaveLocked()) { Restore(before); return false; }
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>Removes everything. False when the book is empty, read-only or could not be saved.</summary>
    public bool Clear()
    {
        lock (_gate)
        {
            if (_readOnly || _entries.Count == 0) return false;
            var before = _entries.ToArray();
            _entries.Clear();
            if (!SaveLocked()) { Restore(before); return false; }
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// The star: removes the entry when one with the same identity is saved, adds <paramref name="candidate"/> otherwise. For a word,
    /// "the same" is the same headword (<see cref="FindHeadword"/>) and all its senses go. (Until the star has its menu.)
    /// </summary>
    public VocabularyToggleResult Toggle(VocabularyEntry candidate)
    {
        bool removed;
        lock (_gate)
        {
            if (_readOnly) return VocabularyToggleResult.ReadOnly;
            var before = _entries.ToArray();
            var existing = candidate.Kind == VocabularyKind.Word
                ? VocabularyLanguages.FindHeadword(_entries, candidate.Kind, candidate.Text, candidate.SourceLanguage, candidate.TargetLanguage)
                : FindByKey(candidate.IdentityKey) is { } one ? [one] : [];
            removed = existing.Count > 0;
            if (removed)
            {
                var gone = new HashSet<VocabularyEntry>(existing);
                _entries.RemoveAll(gone.Contains);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(candidate.Text)) return VocabularyToggleResult.SaveFailed;
                if (_entries.Count >= MaxEntries) return VocabularyToggleResult.Full;
                _entries.Insert(0, candidate);
            }
            if (!SaveLocked()) { Restore(before); return VocabularyToggleResult.SaveFailed; }
        }
        Changed?.Invoke();
        return removed ? VocabularyToggleResult.Removed : VocabularyToggleResult.Added;
    }

    /// <summary>The saved entries that are the same headword as this card (see <see cref="VocabularyLanguages.SourcesCompatible"/>), newest first.</summary>
    public IReadOnlyList<VocabularyEntry> FindHeadword(VocabularyKind kind, string? text, string? sourceLanguage, string? targetLanguage)
    {
        lock (_gate) return VocabularyLanguages.FindHeadword(_entries, kind, text, sourceLanguage, targetLanguage);
    }

    /// <summary>
    /// Saves a word the first time: nothing is added when a compatible entry is already there (<see cref="VocabularyAddResult.Exists"/>, with
    /// those entries). <paramref name="context"/> is the sentence the word was met in, if any.
    /// </summary>
    public VocabularyAddOutcome AddWord(VocabularyEntry draft, VocabularyContext? context = null)
        => AddCore(draft, context, sense: false);

    /// <summary>
    /// Saves another sense of a word the reader chose to save separately. A sense whose meaning is the same (after normalizing) as one
    /// already saved for the word is <see cref="VocabularyAddResult.Exists"/>.
    /// </summary>
    public VocabularyAddOutcome AddSense(VocabularyEntry draft, VocabularyContext? context = null)
        => AddCore(draft, context, sense: true);

    private VocabularyAddOutcome AddCore(VocabularyEntry draft, VocabularyContext? context, bool sense)
    {
        VocabularyEntry entry;
        lock (_gate)
        {
            if (_readOnly) return new(VocabularyAddResult.ReadOnly);
            if (string.IsNullOrWhiteSpace(draft.Text)) return new(VocabularyAddResult.Invalid);
            var checkedContext = VocabularyContext.Check(context);
            if (context is not null && checkedContext is null) return new(VocabularyAddResult.Invalid);

            var same = VocabularyLanguages.FindHeadword(_entries, draft.Kind, draft.Text, draft.SourceLanguage, draft.TargetLanguage);
            if (sense) same = same.Where(e => SameMeaning(e.Meaning, draft.Meaning)).ToList();
            if (same.Count > 0) return new(VocabularyAddResult.Exists, Existing: same);
            if (_entries.Count >= MaxEntries) return new(VocabularyAddResult.Full);

            entry = draft with
            {
                Contexts = checkedContext is null ? [] : [checkedContext with { AddedAt = draft.AddedAt }],
                Review = new VocabularyReview(),
            };
            _entries.Insert(0, entry);
            if (!SaveLocked()) { _entries.Remove(entry); return new(VocabularyAddResult.SaveFailed); }
        }
        Changed?.Invoke();
        return new(VocabularyAddResult.Added, Entry: entry);
    }

    private static bool SameMeaning(string? a, string? b)
        => string.Equals(VocabularyEntry.NormalizeText(a), VocabularyEntry.NormalizeText(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Adds the sentence a word was met in to the saved word with this id (<paramref name="at"/> is when, default now).</summary>
    public VocabularyContextResult AddContext(string id, VocabularyContext context, DateTimeOffset? at = null)
        => AddContextCore(id, context, at, fromEcho: false);

    /// <summary>Save the new sentence and its reinforcement in one atomic write.</summary>
    public VocabularyContextResult AddContextFromEcho(string id, VocabularyContext context, DateTimeOffset? at = null)
        => AddContextCore(id, context, at, fromEcho: true);

    private VocabularyContextResult AddContextCore(string id, VocabularyContext context, DateTimeOffset? at, bool fromEcho)
    {
        lock (_gate)
        {
            if (_readOnly) return VocabularyContextResult.ReadOnly;
            var index = _entries.FindIndex(e => e.Id == id && e.Kind == VocabularyKind.Word);
            if (index < 0) return VocabularyContextResult.Missing;
            var checkedContext = VocabularyContext.Check(context);
            if (checkedContext is null) return VocabularyContextResult.Invalid;
            var entry = _entries[index];
            if (entry.Contexts.Any(c => c.IsSameSentenceAs(checkedContext))) return VocabularyContextResult.Exists;
            if (entry.Contexts.Count >= VocabularyContext.MaxPerEntry) return VocabularyContextResult.Full;
            var now = (at ?? DateTimeOffset.UtcNow).ToUniversalTime();
            var review = entry.Review;
            if (fromEcho)
                review = review with { Fsrs = FsrsScheduler.ReinforcePassiveEcho(review.Fsrs, review.LastReviewedAt, now) };
            _entries[index] = entry with
            {
                Contexts = [.. entry.Contexts, checkedContext with { AddedAt = now }],
                Review = review,
            };
            if (!SaveLocked()) { _entries[index] = entry; return VocabularyContextResult.SaveFailed; }
        }
        Changed?.Invoke();
        return VocabularyContextResult.Added;
    }

    /// <summary>Counts one review answer on the entry with this id and remembers when (<paramref name="at"/>, default now).</summary>
    public VocabularyReviewResult RecordReview(string id, bool correct, DateTimeOffset? at = null)
    {
        lock (_gate)
        {
            if (_readOnly) return VocabularyReviewResult.ReadOnly;
            var index = _entries.FindIndex(e => e.Id == id);
            if (index < 0) return VocabularyReviewResult.Missing;
            var entry = _entries[index];
            var now = at ?? DateTimeOffset.UtcNow;
            _entries[index] = entry with
            {
                Review = new VocabularyReview
                {
                    Right = (int)Math.Min(int.MaxValue, (long)entry.Review.Right + (correct ? 1 : 0)),
                    Wrong = (int)Math.Min(int.MaxValue, (long)entry.Review.Wrong + (correct ? 0 : 1)),
                    LastAt = IsoTime(now),
                    Fsrs = FsrsScheduler.Schedule(entry.Review.Fsrs, entry.Review.LastReviewedAt, correct, now),
                },
            };
            if (!SaveLocked()) { _entries[index] = entry; return VocabularyReviewResult.SaveFailed; }
        }
        Changed?.Invoke();
        return VocabularyReviewResult.Recorded;
    }

    /// <summary>The time as the extension writes it (<c>2026-12-03T10:00:00.000Z</c>).</summary>
    private static string IsoTime(DateTimeOffset at)
        => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// What importing this backup would do to the book as it is now, without doing it (the preview). Null when the book is read-only.
    /// </summary>
    public VocabularyImportPlan? PreviewImport(VocabularyBackupContent backup)
    {
        lock (_gate)
        {
            if (_readOnly) return null;
            return VocabularyBackup.PlanImport(_entries, backup.Entries, backup.Invalid);
        }
    }

    /// <summary>
    /// Imports the entries of a backup. The plan is made again here, inside the lock, against the entries as they are at this moment (what
    /// the preview showed may be old). Import only adds: no entry is removed and none changes except for sentences added to a saved word.
    /// Nothing is written when the plan has no change; when the file cannot be written the entries are put back as they were.
    /// </summary>
    public VocabularyImportOutcome Import(VocabularyBackupContent backup)
    {
        ArgumentNullException.ThrowIfNull(backup);
        VocabularyImportPlan plan;
        lock (_gate)
        {
            if (_readOnly) return new(VocabularyImportResult.ReadOnly, null);
            plan = VocabularyBackup.PlanImport(_entries, backup.Entries, backup.Invalid);
            if (!plan.Changed) return new(VocabularyImportResult.Unchanged, plan);
            var before = _entries.ToArray();
            Restore(plan.Entries.ToArray());
            if (!SaveLocked())
            {
                Restore(before);
                return new(VocabularyImportResult.SaveFailed, plan);
            }
            _log?.Info("vocab", $"vocabulary import: {plan.Counts.New} new, {plan.Counts.Same + plan.Counts.Duplicate} already saved, {plan.Counts.Kept} kept, {plan.Counts.OverCapacity} over the limit, {plan.Counts.Invalid} unreadable");
        }
        Changed?.Invoke();
        return new(VocabularyImportResult.Imported, plan);
    }

    // ---- internals ----------------------------------------------------------------------------

    private VocabularyEntry? FindByKey(string key)
        => _entries.FirstOrDefault(e => string.Equals(e.IdentityKey, key, StringComparison.OrdinalIgnoreCase));

    private void Restore(VocabularyEntry[] snapshot)
    {
        _entries.Clear();
        _entries.AddRange(snapshot);
    }

    private void Load()
    {
        lock (_gate)
        {
            _entries.Clear();
            _readOnly = false;
            _readOnlyReason = VocabularyReadOnlyReason.None;
            _setAsideFileName = null;
            _pendingV1Copy = false;
            _v1CopyMade = false;
            if (!File.Exists(FilePath)) return;

            byte[] bytes;
            try { bytes = File.ReadAllBytes(FilePath); }
            catch (Exception ex)
            {
                // Not being able to read it says nothing about its content: never overwrite it.
                _readOnly = true;
                _readOnlyReason = VocabularyReadOnlyReason.Unreadable;
                _log?.Warn("vocab", $"vocabulary file could not be read ({ex.GetType().Name}); it is left alone and the vocabulary is read-only");
                return;
            }

            var parsed = TryParse(bytes, out var entries, out var schemaVersion);
            if (!parsed)
            {
                SetAsideMalformed();
                return;
            }

            if (schemaVersion > CurrentSchemaVersion)
            {
                _readOnly = true;
                _readOnlyReason = VocabularyReadOnlyReason.NewerVersion;
                _log?.Warn("vocab", $"vocabulary file has schema version {schemaVersion}, newer than {CurrentSchemaVersion}; read-only ({entries.Count} entries read)");
            }
            else
            {
                _log?.Info("vocab", $"vocabulary loaded: {entries.Count} entries");
            }

            // A version 1 book is written back as version 2; the file as it is now is copied before that first save.
            var withV2 = schemaVersion >= 2;
            if (!withV2 && entries.Count > 0) _pendingV1Copy = true;

            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dropped = 0;
            foreach (var raw in entries.OrderByDescending(e => e.AddedAt))
            {
                var e = Sanitize(raw);
                if (!withV2) e = e with { Contexts = [], Review = new VocabularyReview() };
                // From version 2 on a word is only a duplicate by id (one word can have several senses); a sentence also by key.
                var byKey = !withV2 || e.Kind == VocabularyKind.Sentence;
                if (string.IsNullOrWhiteSpace(e.Text) || !seenIds.Add(e.Id) || (byKey && !seenKeys.Add(e.IdentityKey))) { dropped++; continue; }
                _entries.Add(e);
            }
            if (dropped > 0) _log?.Warn("vocab", $"{dropped} unusable or duplicate entries left out");
        }
    }

    /// <summary>
    /// Reads the file. False when it is malformed. For the current schema every entry must be readable; for a newer one,
    /// entries that cannot be read are skipped (the file is never written back).
    /// </summary>
    private static bool TryParse(byte[] bytes, out List<VocabularyEntry> entries, out int schemaVersion)
    {
        entries = [];
        schemaVersion = 1;
        JsonObject root;
        try
        {
            ReadOnlySpan<byte> utf8 = bytes;
            ReadOnlySpan<byte> bom = [0xEF, 0xBB, 0xBF];
            if (utf8.StartsWith(bom)) utf8 = utf8[3..];
            root = JsonNode.Parse(utf8, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                   ?? throw new JsonException("root is not an object");
            if (root["schemaVersion"] is { } v) schemaVersion = v.GetValue<int>();
            if (root["entries"] is { } list && list is not JsonArray) throw new JsonException("entries is not an array");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }

        var lenient = schemaVersion > CurrentSchemaVersion;
        if (root["entries"] is not JsonArray array) return true;
        foreach (var node in array)
        {
            try
            {
                if (schemaVersion >= 2) ValidateV2Fields(node);
                var entry = node.Deserialize<VocabularyEntry>(JsonOptions) ?? throw new JsonException("null entry");
                entries.Add(entry);
            }
            catch (JsonException)
            {
                if (!lenient) return false;
            }
        }
        return true;
    }

    /// <summary>The serializer settings of the book file; the backup file uses them too.</summary>
    internal static JsonSerializerOptions SerializerOptions => JsonOptions;

    /// <summary>The time as the extension writes it (<c>2026-12-03T10:00:00.000Z</c>).</summary>
    internal static string FormatTime(DateTimeOffset at) => IsoTime(at);

    /// <summary>
    /// Reads one entry of a backup file the way a stored one is read (the same checks as the extension's readEntry): null when the shape
    /// is wrong (no id, a kind other than "sentence" or "word", no text or time, a field of the wrong type, a bad context or review).
    /// <paramref name="withV2"/> is false for a version 1 file: its contexts and review are not read, the entry gets them empty.
    /// </summary>
    internal static VocabularyEntry? ReadEntryNode(JsonNode? node, bool withV2)
    {
        if (node is not JsonObject obj) return null;
        if (!IsString(obj["id"]) || string.IsNullOrWhiteSpace(obj["id"]!.GetValue<string>())) return null;
        if (!IsString(obj["kind"]) || obj["kind"]!.GetValue<string>() is not ("sentence" or "word")) return null;
        if (!IsString(obj["text"]) || !IsTime(obj["addedAt"])) return null;
        try
        {
            if (withV2) ValidateV2Fields(obj);
            else
            {
                obj.Remove("contexts");
                obj.Remove("review");
            }
            var entry = obj.Deserialize<VocabularyEntry>(JsonOptions);
            if (entry is null) return null;
            entry = Sanitize(entry);
            return withV2 ? entry : entry with { Contexts = [], Review = new VocabularyReview() };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static VocabularyEntry Sanitize(VocabularyEntry e) => e with
    {
        Id = string.IsNullOrWhiteSpace(e.Id) ? Guid.NewGuid().ToString("N") : e.Id,
        Text = e.Text ?? string.Empty,
        Translation = e.Translation ?? string.Empty,
        Reading = e.Reading ?? string.Empty,
        PartOfSpeech = e.PartOfSpeech ?? string.Empty,
        Register = e.Register ?? string.Empty,
        Meaning = e.Meaning ?? string.Empty,
        Nuance = e.Nuance ?? string.Empty,
        MemoryAid = e.MemoryAid ?? string.Empty,
        Collocations = (e.Collocations ?? []).Where(c => c is not null).ToArray(),
        ExampleSource = e.ExampleSource ?? string.Empty,
        ExampleTarget = e.ExampleTarget ?? string.Empty,
        SourceLanguage = e.SourceLanguage ?? string.Empty,
        TargetLanguage = e.TargetLanguage ?? string.Empty,
        Contexts = (e.Contexts ?? []).Where(c => c is not null).Select(c => c with
        {
            Text = c.Text ?? string.Empty,
            Evidence = (c.Evidence ?? []).Where(x => x is not null).ToArray(),
        }).ToArray(),
        Review = e.Review is null
            ? new VocabularyReview()
            : e.Review with { LastAt = DateTimeOffset.TryParse(e.Review.LastAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var last) ? IsoTime(last) : string.Empty },
    };

    // The structure of a version 2 entry's new fields, checked on the JSON itself, as the extension checks them: types only, so that
    // a missing time or a text that is null is as unreadable here as there. (An index outside its text is fine.)
    private static void ValidateV2Fields(JsonNode? node)
    {
        if (node is not JsonObject entry) return;
        if (entry["contexts"] is { } contexts)
        {
            if (contexts is not JsonArray list) throw new JsonException("contexts is not an array");
            foreach (var item in list)
            {
                if (item is not JsonObject c) throw new JsonException("context is not an object");
                if (!IsString(c["text"]) || !IsInt32(c["start"], allowNegative: true) || !IsInt32(c["end"], allowNegative: true) || !IsTime(c["addedAt"]))
                    throw new JsonException("context has the wrong shape");
                if (c["evidence"] is { } evidence && (evidence is not JsonArray phrases || phrases.Any(p => p is not null && !IsString(p))))
                    throw new JsonException("evidence is not a list of text");
            }
        }
        if (entry["review"] is { } review)
        {
            if (review is not JsonObject r || !IsInt32(r["right"], allowNegative: false) || !IsInt32(r["wrong"], allowNegative: false))
                throw new JsonException("review has the wrong shape");
            if (r["lastAt"] is { } last && !(IsString(last) && (last.GetValue<string>().Length == 0 || IsTime(last))))
                throw new JsonException("review time is not a time");
        }
    }

    private static bool IsString(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) && s is not null;

    private static bool IsInt32(JsonNode? node, bool allowNegative)
        => node is JsonValue v && v.TryGetValue<long>(out var n) && n <= int.MaxValue && n >= (allowNegative ? -(long)int.MaxValue : 0);

    private static bool IsTime(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    /// <summary>Moves a file that cannot be parsed to <c>vocabulary.json.bad-yyyyMMddHHmmss</c> (a number is added when that name exists). Must hold the lock.</summary>
    private void SetAsideMalformed()
    {
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            var target = FilePath + ".bad-" + stamp;
            for (var i = 1; File.Exists(target); i++) target = FilePath + ".bad-" + stamp + "-" + i.ToString(CultureInfo.InvariantCulture);
            File.Move(FilePath, target);
            _setAsideFileName = Path.GetFileName(target);
            _log?.Warn("vocab", "vocabulary file is malformed; it was moved aside and the vocabulary starts empty");
        }
        catch (Exception ex)
        {
            _readOnly = true; // the original could not be kept, so it must not be replaced
            _readOnlyReason = VocabularyReadOnlyReason.Unreadable;
            _log?.Warn("vocab", $"vocabulary file is malformed and could not be moved aside ({ex.GetType().Name}); the vocabulary is read-only");
        }
    }

    /// <summary>Writes the file atomically. False (and a log line) when it fails; the previous file is then intact. Must hold the lock.</summary>
    private bool SaveLocked()
    {
        var tmp = FilePath + ".tmp";
        if (_pendingV1Copy && !_v1CopyMade && !CopyV1Locked()) return false; // no copy of the old book, no upgrade
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(new FileModel { SchemaVersion = CurrentSchemaVersion, Entries = _entries }, JsonOptions);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var bytes = new UTF8Encoding(false).GetBytes(json);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
            else File.Move(tmp, FilePath);
            _pendingV1Copy = false;
            _log?.Info("vocab", $"vocabulary saved: {_entries.Count} entries");
            return true;
        }
        catch (Exception ex)
        {
            try { File.Delete(tmp); } catch (Exception) { /* best effort */ }
            _log?.Warn("vocab", $"vocabulary could not be saved ({ex.GetType().Name}); the file is unchanged");
            return false;
        }
    }

    /// <summary>
    /// Copies the version 1 file to <c>vocabulary.json.v1-yyyyMMddHHmmss</c> (a number is added when that name exists) before it is first
    /// replaced by version 2. False (and a log line) when that fails: the caller then saves nothing. Must hold the lock.
    /// </summary>
    private bool CopyV1Locked()
    {
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            var target = FilePath + ".v1-" + stamp;
            for (var i = 1; File.Exists(target); i++) target = FilePath + ".v1-" + stamp + "-" + i.ToString(CultureInfo.InvariantCulture);
            CopyFile(FilePath, target);
            _v1CopyMade = true;
            _log?.Info("vocab", "vocabulary file is version 1; a copy was kept before saving it as version 2");
            return true;
        }
        catch (Exception ex)
        {
            _log?.Warn("vocab", $"a copy of the version 1 vocabulary file could not be made ({ex.GetType().Name}); nothing was saved");
            return false;
        }
    }

    private sealed class FileModel
    {
        public int SchemaVersion { get; init; }
        public IReadOnlyList<VocabularyEntry> Entries { get; init; } = [];
    }
}
