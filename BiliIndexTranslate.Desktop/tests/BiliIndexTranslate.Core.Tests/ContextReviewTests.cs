using System.Text.Json;
using BiliIndexTranslate.Core.Vocabulary;
using Xunit;

namespace BiliIndexTranslate.Core.Tests;

public class ContextReviewTests
{
    private static string SharedSamplePath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "tests", "shared", "review-round-sample.json");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Could not locate tests/shared/review-round-sample.json");
    }

    private static (IReadOnlyList<VocabularyEntry> Entries, string[] ExpectedIds, string[] ExpectedModes, string ExpectedQ2Prompt) LoadSharedSample()
    {
        var raw = File.ReadAllText(SharedSamplePath());
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;

        var backupJson = JsonSerializer.Serialize(new
        {
            format = VocabularyBackup.Format,
            formatVersion = 1,
            schemaVersion = 2,
            exportedAt = "2026-12-13T00:00:00Z",
            exportedBy = "shared-fixture",
            entries = root.GetProperty("entries"),
        });
        var parsed = VocabularyBackup.Read(backupJson);
        Assert.True(parsed.Ok);

        var exp = root.GetProperty("expected");
        var ids = exp.GetProperty("selectedIds").EnumerateArray().Select(e => e.GetString()!).ToArray();
        var modes = exp.GetProperty("modes").EnumerateArray().Select(e => e.GetString()!).ToArray();
        var q2Prompt = exp.GetProperty("q2PromptText").GetString()!;
        return (parsed.Content!.Entries, ids, modes, q2Prompt);
    }

    [Fact]
    public void SharedFixture_ProducesExactDeterministicCrossPlatformOrderAndClozePrompt()
    {
        var (entries, expectedIds, expectedModes, expectedQ2) = LoadSharedSample();
        var round = ContextReviewPlanner.PlanRound(entries);

        Assert.True(round.IsContextRound);
        Assert.Equal(5, round.AvailableContextCount);
        Assert.Equal(expectedIds, round.Questions.Select(q => q.EntryId).ToArray());
        Assert.Equal(expectedModes, round.Questions.Select(q => q.Mode == ContextReviewMode.Cloze ? "cloze" : "meaning").ToArray());
        Assert.All(round.Questions, q => Assert.True(q.IsContextQuestion));
        Assert.Equal(expectedQ2, round.Questions[1].PromptText);
        // Distinct senses only: never repeat an entry ID in one round.
        Assert.Equal(round.Questions.Count, round.Questions.Select(q => q.EntryId).Distinct().Count());
    }

    [Theory]
    [InlineData(ContextReviewMode.Meaning, "charged")]
    [InlineData(ContextReviewMode.Cloze, ContextReviewPlanner.ClozeBlank)]
    public void Prompt_KeepsTargetAndCluesAlignedAcrossEmojiAndOverlappingEvidence(ContextReviewMode mode, string target)
    {
        const string sentence = "🔋 They charged a fee 💰.";
        var start = sentence.IndexOf("charged", StringComparison.Ordinal);
        var prompt = $"🔋 They {target} a fee 💰.";
        var question = new ContextReviewQuestion("id", "charge", "charged", "收费", mode, true, sentence,
            start, start + 7, ["🔋", "ged a fee", "fee 💰", "absent", "\uD83D", "\uDCB0"], prompt);

        var hidden = VocabularyContextLine.ForReview(question, revealed: false);
        Assert.Equal(prompt, string.Concat(hidden.Segments.Select(s => s.Text)));
        Assert.Equal(target, Assert.Single(hidden.Segments, s => s.Bold).Text);
        Assert.DoesNotContain(hidden.Segments, s => s.Highlight);

        var shown = VocabularyContextLine.ForReview(question, revealed: true);
        Assert.Equal(prompt, shown.Text);
        Assert.Equal(prompt, string.Concat(shown.Segments.Select(s => s.Text)));
        Assert.Equal(target, string.Concat(shown.Segments.Where(s => s.Bold).Select(s => s.Text)));
        Assert.Equal(mode == ContextReviewMode.Cloze ? "🔋 a fee 💰" : "🔋ged a fee 💰",
            string.Concat(shown.Segments.Where(s => s.Highlight).Select(s => s.Text)));
        Assert.All(shown.Segments, s =>
        {
            Assert.False(char.IsLowSurrogate(s.Text[0]));
            Assert.False(char.IsHighSurrogate(s.Text[^1]));
        });
    }

    [Fact]
    public void Prompt_LegacyFlipPreservesPlainTextEvenWhenItContainsUnderscores()
    {
        var question = new ContextReviewQuestion("id", "a____b", "a____b", "", ContextReviewMode.LegacyFlip,
            false, "", 0, 0, [], "a____b");
        var shown = VocabularyContextLine.ForReview(question, revealed: true);
        Assert.Equal(new VocabularyContextSegment(question.PromptText, false, false), Assert.Single(shown.Segments));
    }

    [Fact]
    public void FewerThanThreeContexts_EmptyStore_AndLegacyFlipFallback()
    {
        var (entries, _, _, _) = LoadSharedSample();

        // Fewer than 3 valid contexts starts with the actual count (2).
        var twoValid = entries.Where(e => e.Id is "e-wrong-earlier" or "e-new-a").ToArray();
        var smallRound = ContextReviewPlanner.PlanRound(twoValid);
        Assert.Equal(2, smallRound.Questions.Count);
        Assert.Equal(ContextReviewMode.Meaning, smallRound.Questions[0].Mode);
        Assert.Equal(ContextReviewMode.Cloze, smallRound.Questions[1].Mode);

        // Empty store returns 0 questions cleanly.
        Assert.Empty(ContextReviewPlanner.PlanRound([]).Questions);

        // Entries with invalid offset or no contexts fall back to LegacyFlip marked IsContextQuestion = false.
        var legacyOnly = entries.Where(e => e.Id is "e-invalid-ctx" or "e-legacy-no-ctx").ToArray();
        Assert.Empty(ContextReviewPlanner.PlanRound(legacyOnly).Questions);
        var legacyRound = ContextReviewPlanner.PlanLegacyFlipRound(legacyOnly);
        Assert.False(legacyRound.IsContextRound);
        Assert.Equal(2, legacyRound.Questions.Count);
        Assert.All(legacyRound.Questions, q =>
        {
            Assert.False(q.IsContextQuestion);
            Assert.Equal(ContextReviewMode.LegacyFlip, q.Mode);
        });
    }

    [Fact]
    public void Session_RequiresReveal_NeverDoubleCounts_SupportsReadOnly_AndRetriesAfterSaveFailure()
    {
        var (entries, _, _, _) = LoadSharedSample();
        var round = ContextReviewPlanner.PlanRound(entries);

        // 1. Writable session with save failure on first write -> keeps question, reloads before retry, then records once.
        var writes = new List<(string Id, bool Remembered)>();
        var reloads = 0;
        var failNext = true;
        var session = new ContextReviewSession(
            round,
            isReadOnly: false,
            recordReview: (id, ok) =>
            {
                if (failNext) { failNext = false; return VocabularyReviewResult.SaveFailed; }
                writes.Add((id, ok));
                return VocabularyReviewResult.Recorded;
            },
            reloadBeforeRetry: () => reloads++);

        Assert.True(session.CountsTowardHistory);
        // Rating before reveal is rejected with 0 writes.
        Assert.Equal(ContextReviewRateStatus.NotRevealed, session.Rate(true));
        Assert.Empty(writes);

        // Reveal does not write.
        Assert.True(session.Reveal());
        Assert.Empty(writes);

        // First write fails -> stays on Q1, LastSaveFailed = true.
        Assert.Equal(ContextReviewRateStatus.SaveFailed, session.Rate(false));
        Assert.True(session.LastSaveFailed);
        Assert.Equal(0, session.CurrentIndex);
        Assert.Empty(writes);

        // Retry triggers reloadBeforeRetry once, then records and advances to Q2.
        Assert.Equal(ContextReviewRateStatus.Recorded, session.Rate(false));
        Assert.Equal(1, reloads);
        Assert.Single(writes);
        Assert.Equal(("e-wrong-earlier", false), writes[0]);
        Assert.Equal(1, session.CurrentIndex);
        Assert.False(session.IsRevealed);

        // Skip Q2 -> 0 writes.
        Assert.True(session.Skip());
        Assert.Single(writes);
        Assert.Equal(2, session.CurrentIndex);

        // Close before rating Q3 -> 0 additional writes.
        session.Close();
        Assert.True(session.IsFinished);
        Assert.Single(writes);

        // 2. Read-only store allows complete offline practice with 0 writes and CountsTowardHistory = false.
        var roWrites = 0;
        var ro = new ContextReviewSession(round, isReadOnly: true, recordReview: (_, _) => { roWrites++; return VocabularyReviewResult.Recorded; });
        Assert.False(ro.CountsTowardHistory);
        while (!ro.IsFinished)
        {
            ro.Reveal();
            Assert.Equal(ContextReviewRateStatus.ReadOnlyPracticed, ro.Rate(true));
        }
        Assert.Equal(0, roWrites);
        Assert.Equal(3, ro.RememberedCount);
    }

    private static IReadOnlyList<VocabularyEntry> LoadEdgeCaseGroup(string groupName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? edgePath = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "tests", "shared", "review-edge-cases.json");
            if (File.Exists(candidate)) { edgePath = candidate; break; }
            dir = dir.Parent;
        }
        Assert.NotNull(edgePath);
        using var doc = JsonDocument.Parse(File.ReadAllText(edgePath!));
        var backupJson = JsonSerializer.Serialize(new
        {
            format = VocabularyBackup.Format,
            formatVersion = 1,
            schemaVersion = 2,
            exportedAt = "2026-12-13T00:00:00Z",
            exportedBy = "shared-edge-fixture",
            entries = doc.RootElement.GetProperty(groupName),
        });
        var parsed = VocabularyBackup.Read(backupJson);
        Assert.True(parsed.Ok);
        return parsed.Content!.Entries;
    }

    [Fact]
    public void SharedEdgeCases_R4Surface_R5NewestContext_R6SurrogateSplit_And_R3Missing()
    {
        // R4: Cloze preserves exact surface slice ("charged" vs lemma "charge", "In charge of").
        var r4 = ContextReviewPlanner.PlanRound(LoadEdgeCaseGroup("r4_inflected_and_phrase"));
        Assert.Equal("r4-q2-charged", r4.Questions[1].EntryId);
        Assert.Equal(ContextReviewMode.Cloze, r4.Questions[1].Mode);
        Assert.Equal("charge", r4.Questions[1].Term);
        Assert.Equal("charged", r4.Questions[1].Surface);
        Assert.Equal("They ____ a fee for late returns.", r4.Questions[1].PromptText);
        Assert.Equal("In charge of", r4.Questions[2].Surface);

        // R5: Newest addedAt wins; equal addedAt keeps storage order; invalid newest falls back cleanly.
        var r5 = ContextReviewPlanner.PlanRound(LoadEdgeCaseGroup("r5_newest_context"));
        var byId5 = r5.Questions.ToDictionary(q => q.EntryId);
        Assert.Equal("Hotels charge a resort fee on Dec 11.", byId5["r5-newer-wins"].Sentence);
        Assert.Equal("They run a bakery.", byId5["r5-same-time-keeps-order"].Sentence);
        Assert.Equal("We walked along the river bank.", byId5["r5-invalid-newest-falls-back"].Sentence);

        // R6: Surrogate-pair split [0, 1) on leading "🔋" is rejected for review, legacy bolding, and new writes.
        var r6Entries = LoadEdgeCaseGroup("r6_surrogate_split");
        var r6 = ContextReviewPlanner.PlanRound(r6Entries);
        Assert.Single(r6.Questions);
        Assert.Equal("r6-broken-newer-falls-back-to-valid", r6.Questions[0].EntryId);
        Assert.Equal("battery", r6.Questions[0].Surface);
        var r6Legacy = ContextReviewPlanner.PlanLegacyFlipRound(r6Entries);
        Assert.Equal(["r6-only-broken-surrogate"], r6Legacy.Questions.Select(q => q.EntryId).ToArray());
        Assert.Null(VocabularyContext.Check(new VocabularyContext { Text = "🔋 Charge the battery now.", Start = 0, End = 1 }));
        Assert.Null(VocabularyContext.Check(new VocabularyContext { Text = "🔋 Charge the battery now.", Start = 1, End = 5 }));
        var brokenLine = VocabularyContextLine.For(new VocabularyContext { Text = "🔋 Charge the battery now.", Start = 0, End = 1 });
        Assert.DoesNotContain(brokenLine.Segments, s => s.Bold);

        // R3: Missing entry on rate removes it from round without scoring and advances to next question.
        var (entries, _, _, _) = LoadSharedSample();
        var round = ContextReviewPlanner.PlanRound(entries);
        var session = new ContextReviewSession(round, isReadOnly: false, recordReview: (_, _) => VocabularyReviewResult.Missing);
        session.Reveal();
        Assert.Equal(ContextReviewRateStatus.Missing, session.Rate(true));
        Assert.Equal(0, session.RememberedCount);
        Assert.Equal(2, session.TotalCount);
        Assert.Equal("e-new-a", session.CurrentQuestion!.EntryId);
        Assert.False(session.IsRevealed);
    }
}
