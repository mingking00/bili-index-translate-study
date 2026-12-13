using BiliIndexTranslate.Core.ContextExplain;
using BiliIndexTranslate.Core.Translation;
using BiliIndexTranslate.Core.Vocabulary;
using Xunit;

namespace BiliIndexTranslate.Core.Tests;

/// <summary>
/// R2 (Batch 04) verification suite: exercises the canonical "charge" multi-sense &amp; context-append flow
/// plus all 14 Desktop vocabulary compatibility scenarios (C01-C12 and 4999+2 / 5000+1 capacity boundaries)
/// strictly inside isolated temporary directories.
/// </summary>
public class VocabularyR2AndCompatTests
{
    private sealed class TempVocabDir : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "bit-r2-" + Guid.NewGuid().ToString("N"));
        public string FilePath => Path.Combine(Dir, "vocabulary.json");
        public TempVocabDir() => Directory.CreateDirectory(Dir);
        public void Dispose()
        {
            try { Directory.Delete(Dir, recursive: true); } catch { }
        }
    }

    private static ContextExplainResult Explain(string sentence, string target, string term, string meaning, params string[] evidence)
    {
        var start = sentence.IndexOf(target, StringComparison.Ordinal);
        var span = ContextSentenceExtractor.ValidateSpan(sentence, target, start, start + target.Length, allowWholeSentence: false).Span!;
        var val = ContextEvidenceValidator.Validate(span, evidence);
        return new ContextExplainResult(1, 1, span, new ContextExplainAnswer(term, meaning, val.ValidSpans, "en-US"), val, RequestRoute.Direct, 5, "Index-Translate-9B");
    }

    private static VocabularyEntry MakeWord(string id, string text, string meaning, string sourceLang = "en", string targetLang = "zh-Hans", VocabularyContext[]? contexts = null, VocabularyReview? review = null)
        => new()
        {
            Id = id,
            Kind = VocabularyKind.Word,
            Text = text,
            Meaning = meaning,
            SourceLanguage = sourceLang,
            TargetLanguage = targetLang,
            AddedAt = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero),
            Contexts = contexts ?? [],
            Review = review ?? new VocabularyReview(),
        };

    // ---- R2 canonical "charge" three-action workflow ----

    [Fact]
    public void ChargeWorkflow_SavesTwoSenses_AppendsContext_SavesPhrase_AndRoundTripsIdempotently()
    {
        using var tmp = new TempVocabDir();
        var store = new VocabularyStore(tmp.FilePath, log: null);

        // 1. Save "charge" = 收费 with "They charge a fee."
        var feeExplain = Explain("They charge a fee.", "charge", "charge", "收取费用", "a fee");
        var addFee = store.AddWord(VocabularyEntry.ForContextExplain(feeExplain, "zh-Hans"), VocabularyEntry.ContextFromExplain(feeExplain));
        Assert.Equal(VocabularyAddResult.Added, addFee.Result);
        var feeId = addFee.Entry!.Id;
        Assert.Single(addFee.Entry.Contexts);

        // Repeat click -> Exists, no duplicate entry, stable ID.
        var dupFee = store.AddWord(VocabularyEntry.ForContextExplain(feeExplain, "zh-Hans"), VocabularyEntry.ContextFromExplain(feeExplain));
        Assert.Equal(VocabularyAddResult.Exists, dupFee.Result);
        Assert.Single(store.Entries);

        // 2. Save "charge" = 充电 as a second distinct sense.
        var batExplain = Explain("Charge the battery.", "Charge", "charge", "给电池充电", "the battery");
        var addBat = store.AddSense(VocabularyEntry.ForContextExplain(batExplain, "zh-Hans"), VocabularyEntry.ContextFromExplain(batExplain));
        Assert.Equal(VocabularyAddResult.Added, addBat.Result);
        var batId = addBat.Entry!.Id;
        Assert.NotEqual(feeId, batId);
        Assert.Equal(2, store.FindHeadword(VocabularyKind.Word, "charge", "en-US", "zh-Hans").Count);

        // 3. Append a new fee sentence to the first sense without altering its ID.
        var fee2Explain = Explain("Hotels charge an extra resort fee.", "charge", "charge", "收取费用", "resort fee");
        Assert.Equal(VocabularyContextResult.Added, store.AddContext(feeId, VocabularyEntry.ContextFromExplain(fee2Explain)));
        Assert.Equal(VocabularyContextResult.Exists, store.AddContext(feeId, VocabularyEntry.ContextFromExplain(fee2Explain)));

        // 4. Save continuous phrase "in charge of" separately.
        var phraseExplain = Explain("Who is in charge of the team?", "in charge of", "in charge of", "负责，掌管", "the team");
        var addPhrase = store.AddWord(VocabularyEntry.ForContextExplain(phraseExplain, "zh-Hans"), VocabularyEntry.ContextFromExplain(phraseExplain));
        Assert.Equal(VocabularyAddResult.Added, addPhrase.Result);
        Assert.Equal(3, store.Entries.Count);

        // 5. Export -> import into clean store -> second import is completely idempotent.
        var backupJson = VocabularyBackup.Make(store.Entries, "BiliIndexTranslate.Desktop/test", new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero));
        var parsed = VocabularyBackup.Read(backupJson);
        Assert.True(parsed.Ok);
        Assert.Equal(3, parsed.Content!.Entries.Count);

        using var tmp2 = new TempVocabDir();
        var store2 = new VocabularyStore(tmp2.FilePath, log: null);
        var round1 = store2.Import(parsed.Content);
        Assert.Equal(VocabularyImportResult.Imported, round1.Result);
        Assert.Equal(3, round1.Plan!.Counts.New);
        var round2 = store2.Import(parsed.Content);
        Assert.Equal(VocabularyImportResult.Unchanged, round2.Result);
        Assert.Equal(3, round2.Plan!.Counts.Same);
        Assert.Equal(0, round2.Plan.Counts.New);
        Assert.Equal(2, store2.Entries.Single(e => e.Id == feeId).Contexts.Count);
    }

    // ---- C01-C12 + Capacity Boundaries (Desktop live verification) ----

    [Fact]
    public void C01_To_C08_DesktopCompatibilityCoreCases()
    {
        // C01: Empty store import + export round-trip.
        using (var tmp = new TempVocabDir())
        {
            var store = new VocabularyStore(tmp.FilePath, log: null);
            Assert.Empty(store.Entries);
            var incoming = new VocabularyBackupContent(1, 2, "2026-12-13T00:00:00Z", "test",
                [MakeWord("c01-1", "harbor", "港口")], 0);
            var r1 = store.Import(incoming);
            Assert.Equal(VocabularyImportResult.Imported, r1.Result);
            Assert.Equal(1, r1.Plan!.Counts.New);
            var exported = VocabularyBackup.Read(VocabularyBackup.Make(store.Entries, "test", DateTimeOffset.UtcNow));
            Assert.True(exported.Ok);
            Assert.Single(exported.Content!.Entries);
        }

        // C02: Legacy schema v1 upgrades to v2 and leaves a *.v1-* backup copy on first write.
        using (var tmp = new TempVocabDir())
        {
            File.WriteAllText(tmp.FilePath, """{"schemaVersion":1,"entries":[{"id":"v1-1","kind":"word","text":"legacy","meaning":"旧词","sourceLanguage":"en","targetLanguage":"zh-Hans","addedAt":"2026-11-01T00:00:00Z"}]}""");
            var store = new VocabularyStore(tmp.FilePath, log: null);
            Assert.False(store.IsReadOnly);
            Assert.Single(store.Entries);
            Assert.Equal(VocabularyAddResult.Added, store.AddWord(MakeWord("v2-1", "modern", "新词")).Result);
            Assert.Single(Directory.GetFiles(tmp.Dir, "vocabulary.json.v1-*"));
            Assert.Contains("\"schemaVersion\": 2", File.ReadAllText(tmp.FilePath));
        }

        // C03: Polysemous word preserves distinct sense IDs and merges new contexts cleanly.
        using (var tmp = new TempVocabDir())
        {
            var store = new VocabularyStore(tmp.FilePath, log: null);
            store.AddWord(MakeWord("k-1", "key", "钥匙"), new VocabularyContext { Text = "Bring the key.", Start = 10, End = 13 });
            var incoming = new VocabularyBackupContent(1, 2, "2026-12-13T00:00:00Z", "test",
            [
                MakeWord("k-dup", "key", "钥匙", contexts: [new VocabularyContext { Text = "Find the key.", Start = 9, End = 12 }]),
                MakeWord("k-2", "key", "关键的", contexts: [new VocabularyContext { Text = "A key step.", Start = 2, End = 5 }]),
            ], 0);
            var r = store.Import(incoming);
            Assert.Equal(VocabularyImportResult.Imported, r.Result);
            Assert.Equal(1, r.Plan!.Counts.Duplicate);
            Assert.Equal(1, r.Plan.Counts.New);
            Assert.Equal(2, store.Entries.Single(e => e.Id == "k-1").Contexts.Count);
        }

        // C04: English "Gift" vs German "Gift" stay isolated by source language.
        using (var tmp = new TempVocabDir())
        {
            var store = new VocabularyStore(tmp.FilePath, log: null);
            Assert.Equal(VocabularyAddResult.Added, store.AddWord(MakeWord("g-en", "Gift", "礼物", "en")).Result);
            Assert.Equal(VocabularyAddResult.Added, store.AddWord(MakeWord("g-de", "Gift", "毒药", "de")).Result);
            Assert.Single(store.FindHeadword(VocabularyKind.Word, "Gift", "en", "zh-Hans"));
            Assert.Single(store.FindHeadword(VocabularyKind.Word, "Gift", "de", "zh-Hans"));
        }

        // C05: Chinese target language aliases match on import; zh-TW remains separate.
        using (var tmp = new TempVocabDir())
        {
            var store = new VocabularyStore(tmp.FilePath, log: null);
            store.AddWord(MakeWord("zh-1", "bridge", "桥梁", "en", "中文"));
            var incoming = new VocabularyBackupContent(1, 2, "2026-12-13T00:00:00Z", "test",
            [
                MakeWord("zh-alias", "bridge", "桥梁", "en", "zh-Hans"),
                MakeWord("zh-tw", "bridge", "橋樑", "en", "zh-TW"),
            ], 0);
            var res = store.Import(incoming);
            Assert.Equal(VocabularyImportResult.Imported, res.Result);
            Assert.Equal(1, res.Plan!.Counts.Duplicate);
            Assert.Equal(1, res.Plan.Counts.New);
            Assert.Equal(2, store.Entries.Count);
        }

        // C06 & C07: Existing review counts are preserved across import and repeated import is unchanged.
        using (var tmp = new TempVocabDir())
        {
            var store = new VocabularyStore(tmp.FilePath, log: null);
            var orig = MakeWord("rev-1", "clear", "清晰的", review: new VocabularyReview { Right = 7, Wrong = 2, LastAt = "2026-12-10T08:00:00Z" });
            store.Import(new VocabularyBackupContent(1, 2, "2026-12-13T00:00:00Z", "test", [orig], 0));
            var backup = new VocabularyBackupContent(1, 2, "2026-12-13T00:00:00Z", "test",
            [
                MakeWord("rev-1", "clear", "清晰的", review: new VocabularyReview { Right = 0, Wrong = 0, LastAt = "" }),
            ], 0);
            var imp = store.Import(backup);
            Assert.Equal(VocabularyImportResult.Unchanged, imp.Result);
            var saved = store.Entries.Single(e => e.Id == "rev-1");
            Assert.Equal(7, saved.Review.Right);
            Assert.Equal(2, saved.Review.Wrong);
        }

        // C08: 5 existing contexts + 6th rejected as Full without losing existing 5.
        using (var tmp = new TempVocabDir())
        {
            var store = new VocabularyStore(tmp.FilePath, log: null);
            var five = Enumerable.Range(1, 5)
                .Select(i => new VocabularyContext { Text = $"Sample key sentence number {i}.", Start = 7, End = 10 })
                .ToArray();
            store.Import(new VocabularyBackupContent(1, 2, "2026-12-13T00:00:00Z", "test", [MakeWord("ctx5", "key", "钥匙", contexts: five)], 0));
            var sixth = new VocabularyContext { Text = "Sample key sentence number 6.", Start = 7, End = 10 };
            Assert.Equal(VocabularyContextResult.Full, store.AddContext("ctx5", sixth));
            Assert.Equal(5, store.Entries.Single(e => e.Id == "ctx5").Contexts.Count);
        }
    }

    [Fact]
    public void C09_To_C12_InvalidOffsetsNewerVersionsTruncatedAndWriteFailure()
    {
        // C09: Legacy invalid offset preserved with zero bold segments; new invalid offset write rejected.
        using (var tmp = new TempVocabDir())
        {
            File.WriteAllText(tmp.FilePath, """{"schemaVersion":2,"entries":[{"id":"bad-off","kind":"word","text":"key","meaning":"钥匙","sourceLanguage":"en","targetLanguage":"zh-Hans","addedAt":"2026-12-01T00:00:00Z","contexts":[{"text":"Short text.","start":50,"end":99,"evidence":[],"addedAt":"2026-12-01T00:00:00Z"}]}]}""");
            var store = new VocabularyStore(tmp.FilePath, log: null);
            var ctx = store.Entries.Single().Contexts.Single();
            var line = VocabularyContextLine.For(ctx);
            Assert.Equal("Short text.", line.Text);
            Assert.DoesNotContain(line.Segments, s => s.Bold);
            Assert.Equal(VocabularyContextResult.Invalid, store.AddContext("bad-off", new VocabularyContext { Text = "Another.", Start = -1, End = 3 }));
        }

        // C10: Newer backup rejected (TooNew); newer local store opens ReadOnly (NewerVersion) and refuses writes.
        Assert.Equal(VocabularyBackupFailure.TooNew, VocabularyBackup.Read("""{"format":"bili-index-translate/vocabulary-backup","formatVersion":2,"schemaVersion":2,"entries":[]}""").Failure);
        Assert.Equal(VocabularyBackupFailure.TooNew, VocabularyBackup.Read("""{"format":"bili-index-translate/vocabulary-backup","formatVersion":1,"schemaVersion":3,"entries":[]}""").Failure);
        using (var tmp = new TempVocabDir())
        {
            File.WriteAllText(tmp.FilePath, """{"schemaVersion":3,"entries":[{"id":"v3-1","kind":"word","text":"future","meaning":"未来","sourceLanguage":"en","targetLanguage":"zh-Hans","addedAt":"2026-12-01T00:00:00Z"}]}""");
            var store = new VocabularyStore(tmp.FilePath, log: null);
            Assert.True(store.IsReadOnly);
            Assert.Equal(VocabularyReadOnlyReason.NewerVersion, store.ReadOnlyReason);
            Assert.Equal(VocabularyAddResult.ReadOnly, store.AddWord(MakeWord("x", "new", "新")).Result);
            Assert.Equal(VocabularyReviewResult.ReadOnly, store.RecordReview("v3-1", true));
        }

        // C11: Truncated backup JSON rejected; truncated local file set aside cleanly.
        Assert.Equal(VocabularyBackupFailure.NotJson, VocabularyBackup.Read("""{"format":"bili-index-translate/vocabulary-backup","entries":[""").Failure);
        using (var tmp = new TempVocabDir())
        {
            File.WriteAllText(tmp.FilePath, """{"schemaVersion":2,"entries":[{"id":"cut""");
            var store = new VocabularyStore(tmp.FilePath, log: null);
            Assert.NotNull(store.SetAsideFileName);
            Assert.Empty(store.Entries);
        }

        // C12: Write failure during v1 upgrade preserves original file and in-memory state.
        using (var tmp = new TempVocabDir())
        {
            const string v1Json = """{"schemaVersion":1,"entries":[{"id":"v1-keep","kind":"word","text":"safe","meaning":"安全","sourceLanguage":"en","targetLanguage":"zh-Hans","addedAt":"2026-11-01T00:00:00Z"}]}""";
            File.WriteAllText(tmp.FilePath, v1Json);
            var store = new VocabularyStore(tmp.FilePath, log: null)
            {
                CopyFile = (_, _) => throw new IOException("simulated disk full"),
            };
            Assert.Equal(VocabularyAddResult.SaveFailed, store.AddWord(MakeWord("new-1", "extra", "额外")).Result);
            Assert.Single(store.Entries);
            Assert.Equal(v1Json, File.ReadAllText(tmp.FilePath));
        }
    }

    [Fact]
    public void CapacityBoundaries_4999Plus2_And_5000Plus1()
    {
        using var tmp = new TempVocabDir();
        var entries4999 = Enumerable.Range(1, 4999)
            .Select(i => MakeWord($"cap-{i:D4}", $"word{i:D4}", $"释义{i}"))
            .ToArray();
        var seedBackup = VocabularyBackup.Make(entries4999, "test", new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        var seedFile = VocabularyBackup.Read(seedBackup).Content!;

        var store = new VocabularyStore(tmp.FilePath, log: null);
        Assert.Equal(VocabularyImportResult.Imported, store.Import(seedFile).Result);
        Assert.Equal(4999, store.Entries.Count);

        // 4999 + 2 -> 1 added, 1 overCapacity, total = 5000.
        var delta2 = new VocabularyBackupContent(1, 2, "2026-12-13T00:00:00Z", "test",
        [
            MakeWord("delta-1", "deltaone", "增量一"),
            MakeWord("delta-2", "deltatwo", "增量二"),
        ], 0);
        var res4999 = store.Import(delta2);
        Assert.Equal(VocabularyImportResult.Imported, res4999.Result);
        Assert.Equal(1, res4999.Plan!.Counts.New);
        Assert.Equal(1, res4999.Plan.Counts.OverCapacity);
        Assert.Equal(5000, store.Entries.Count);

        // 5000 + 1 -> Unchanged, 0 added, 1 overCapacity; AddContext and RecordReview still work at 5000!
        var delta1 = new VocabularyBackupContent(1, 2, "2026-12-13T00:00:00Z", "test",
        [
            MakeWord("delta-3", "deltathree", "增量三"),
        ], 0);
        var res5000 = store.Import(delta1);
        Assert.Equal(VocabularyImportResult.Unchanged, res5000.Result);
        Assert.Equal(0, res5000.Plan!.Counts.New);
        Assert.Equal(1, res5000.Plan.Counts.OverCapacity);
        Assert.Equal(VocabularyAddResult.Full, store.AddWord(MakeWord("direct-full", "overflow", "溢出")).Result);
        Assert.Equal(VocabularyContextResult.Added, store.AddContext("delta-1", new VocabularyContext { Text = "The deltaone works.", Start = 4, End = 12 }));
        Assert.Equal(VocabularyReviewResult.Recorded, store.RecordReview("delta-1", true));
    }
}
