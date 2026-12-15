using System.Text.Json.Nodes;
using BiliIndexTranslate.Core.Vocabulary;
using Xunit;

namespace BiliIndexTranslate.Core.Tests;

public class FsrsSchedulerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);

    private static VocabularyContext Sentence(string text = "key to the door")
        => new() { Text = text, Start = 0, End = 3, Evidence = ["door"], AddedAt = Now.AddDays(-10) };

    private static VocabularyEntry Word(string id, double stability = 0, int dueDays = 0, int elapsed = 5)
        => new()
        {
            Id = id, Text = "key", Kind = VocabularyKind.Word, AddedAt = Now.AddDays(-10), Contexts = [Sentence()],
            Review = stability == 0 ? new() : new VocabularyReview
            {
                Right = 1, LastAt = VocabularyStore.FormatTime(Now.AddDays(-elapsed)),
                Fsrs = new VocabularyFsrsState(stability, 5, 1, 0, Now.AddDays(dueDays)),
            },
        };

    [Theory]
    [InlineData(true, 3.2, 0)]
    [InlineData(false, 0.4, 1)]
    public void FirstRating_SetsTargetIntervalAndCounts(bool remembered, double days, int lapses)
    {
        var state = FsrsScheduler.Schedule(null, null, remembered, Now);
        Assert.Equal(days, state.Stability, 6);
        Assert.InRange(state.Difficulty, 1, 10);
        Assert.Equal((1, lapses), (state.Reps, state.Lapses));
        Assert.Equal(Now.AddDays(days), state.NextDueAt);
        Assert.Equal(0.9, FsrsScheduler.Retrievability(state, Now, state.NextDueAt!.Value), 9);
    }

    [Fact]
    public void Retrievability_DecaysWithElapsedTimeAndRespectsClockSkew()
    {
        var state = new VocabularyFsrsState(Stability: 4);
        double Recall(int days) => FsrsScheduler.Retrievability(state, Now, Now.AddDays(days));
        Assert.Equal(1, Recall(-1));
        Assert.Equal(1, Recall(0));
        Assert.Equal(0.9, Recall(4), 10);
        Assert.True(Recall(1) > Recall(4));
        Assert.True(Recall(4) > Recall(40));
        Assert.InRange(Recall(3650), 0, Recall(40));
    }

    [Fact]
    public void SpacedSuccessesGrowStability_LapseReducesItAndRaisesDifficulty()
    {
        var last = Now;
        var state = FsrsScheduler.Schedule(null, null, true, last);
        for (var rep = 2; rep <= 5; rep++)
        {
            var due = state.NextDueAt!.Value;
            var next = FsrsScheduler.Schedule(state, last, true, due);
            Assert.True(next.Stability > state.Stability);
            Assert.Equal((rep, 0), (next.Reps, next.Lapses));
            Assert.InRange(next.NextDueAt!.Value, due.AddDays(1), due.AddDays(3650));
            state = next;
            last = due;
        }
        var at = state.NextDueAt!.Value;
        var lapse = FsrsScheduler.Schedule(state, last, false, at);
        Assert.True(lapse.Stability < state.Stability);
        Assert.True(lapse.Difficulty > state.Difficulty);
        Assert.Equal((6, 1), (lapse.Reps, lapse.Lapses));
        Assert.InRange(lapse.NextDueAt!.Value, at.AddHours(4), at.AddDays(3650));
        var relearned = FsrsScheduler.Schedule(lapse, at, true, lapse.NextDueAt.Value);
        Assert.InRange(relearned.Difficulty, state.Difficulty, lapse.Difficulty);
        Assert.Equal(1, relearned.Lapses);
    }

    [Fact]
    public void RepeatedLapsesAndExtremeIntervalsStayBounded()
    {
        var state = new VocabularyFsrsState(0.1, 10, int.MaxValue, int.MaxValue);
        var again = FsrsScheduler.Schedule(state, Now.AddDays(-1), false, Now);
        Assert.Equal(Now.AddHours(4), again.NextDueAt);
        Assert.Equal(10, again.Difficulty);
        Assert.Equal(int.MaxValue, again.Lapses);
        Assert.Equal(int.MaxValue, again.Reps);
        var capped = FsrsScheduler.Schedule(state with { Stability = 3650 }, Now.AddDays(-100), true, Now);
        Assert.Equal(Now.AddDays(3650), capped.NextDueAt);
        Assert.Equal(DateTimeOffset.MaxValue, FsrsScheduler.Schedule(capped, Now, true, DateTimeOffset.MaxValue).NextDueAt);
    }

    [Fact]
    public void PassiveOnlyEncounterDoesNotCountAsAnAnswer()
    {
        var passive = FsrsScheduler.ReinforcePassiveEcho(null, null, Now);
        Assert.Equal((0, 0), (passive.Reps, passive.Lapses));
        Assert.Equal(Now.AddDays(1), passive.NextDueAt);
        Assert.Equal(FsrsScheduler.Schedule(null, null, true, Now), FsrsScheduler.Schedule(passive, null, true, Now));
    }

    [Fact]
    public void EchoAndSentenceAreSavedOnceTogether_OrdinaryContextsAndDuplicatesDoNotReinforce()
    {
        using var dir = new TempFolder();
        var store = new VocabularyStore(dir.File("vocabulary.json"), null);
        var word = Word("a", 4, 2);
        Assert.NotNull(store.Add(word));
        Assert.Equal(VocabularyContextResult.Added, store.AddContext("a", Sentence("key to the house"), Now));
        Assert.Equal(word.Review.Fsrs, Assert.Single(store.Entries).Review.Fsrs);
        var changes = 0;
        store.Changed += () => changes++;
        var context = Sentence("key to the car");
        Assert.Equal(VocabularyContextResult.Added, store.AddContextFromEcho("a", context, Now));
        Assert.Equal(VocabularyContextResult.Exists, store.AddContextFromEcho("a", context, Now.AddDays(1)));
        Assert.Equal(1, changes);
        var saved = Assert.Single(new VocabularyStore(store.FilePath, null).Entries);
        Assert.Equal(word.Review, saved.Review);
        var state = Assert.IsType<VocabularyFsrsState>(saved.Review.Fsrs);
        Assert.Equal(4.6, state.Stability, 8);
        Assert.Equal((1, 0), (state.Reps, state.Lapses));
        Assert.True(state.NextDueAt > word.Review.Fsrs!.NextDueAt);
        Assert.True(state.NextDueAt <= Now.AddDays(3));
        Assert.Equal(Now, VocabularyDetails.For(saved).Contexts[^1].AddedAt);
    }

    [Fact]
    public void FailedEchoWriteRollsBackSentenceAndSchedule()
    {
        using var dir = new TempFolder();
        var store = new VocabularyStore(dir.File("vocabulary.json"), null);
        var word = Word("a");
        Assert.NotNull(store.Add(word));
        Directory.CreateDirectory(store.FilePath + ".tmp");
        Assert.Equal(VocabularyContextResult.SaveFailed, store.AddContextFromEcho("a", Sentence("key to success"), Now));
        Assert.Same(word, Assert.Single(store.Entries));
        Assert.Null(Assert.Single(new VocabularyStore(store.FilePath, null).Entries).Review.Fsrs);
    }

    [Fact]
    public void Health_DueOverlapsProgressAndIncludesExactDeadline()
    {
        var stable = Word("a", 7);
        var learning = Word("b", 2, 1);
        var fresh = Word("c");
        Assert.True(FsrsScheduler.IsDue(stable, Now));
        Assert.False(FsrsScheduler.IsDue(stable, Now.AddTicks(-1)));
        Assert.False(FsrsScheduler.IsDue(fresh, Now));
        Assert.Equal(new MemoryHealthSummary(1, 1, 1, 1), FsrsScheduler.Summarize([stable, learning, fresh], Now));
        Assert.Equal(new MemoryHealthSummary(0, 0, 0, 0), FsrsScheduler.Summarize([], Now));
    }

    [Fact]
    public void Round_PrioritizesLowRecallThenNewThenUpcomingWithOrdinalTies()
    {
        var entries = new[]
        {
            Word("a", 4, -3), Word("b", 1), Word("B", 1), Word("b", 1), Word("new"),
            Word("later", 12, 4), Word("soon", 5, 1), Word("invalid") with { Contexts = [] },
        };
        var round = ContextReviewPlanner.PlanFsrsRound(entries, Now, 10);
        Assert.Equal(6, round.AvailableContextCount);
        Assert.Equal(["B", "b", "a", "new", "soon", "later"], round.Questions.Select(q => q.EntryId));
        Assert.Equal(["B", "b", "a"], ContextReviewPlanner.PlanFsrsRound(entries.Reverse().ToArray(), Now).Questions.Select(q => q.EntryId));
        Assert.Equal(ContextReviewMode.Meaning, round.Questions[0].Mode);
        var cloze = round.Questions[1];
        Assert.Equal("____ to the door", cloze.PromptText);
        var hidden = VocabularyContextLine.ForReview(cloze, revealed: false, restoreCloze: true);
        Assert.Equal(cloze.PromptText, hidden.Text);
        Assert.DoesNotContain(hidden.Segments, s => s.Highlight);
        var shown = VocabularyContextLine.ForReview(cloze, revealed: true, restoreCloze: true);
        Assert.Equal(cloze.Sentence, shown.Text);
        Assert.Equal("key", Assert.Single(shown.Segments, s => s.Bold).Text);
        Assert.Equal("door", Assert.Single(shown.Segments, s => s.Highlight).Text);
    }

    [Fact]
    public void V2HistoryWithoutFsrsIsPreservedAndNewSchedulesRoundTripThroughStoreAndBackup()
    {
        using var dir = new TempFolder();
        Directory.CreateDirectory(dir.Path);
        var path = dir.File("vocabulary.json");
        File.WriteAllText(path, """
            {"schemaVersion":2,"entries":[{"id":"a","kind":"word","text":"key","addedAt":"2026-12-01T00:00:00Z",
              "review":{"right":4,"wrong":2,"lastAt":"2026-12-02T00:00:00Z"}}]}
            """);
        var store = new VocabularyStore(path, null);
        Assert.Null(Assert.Single(store.Entries).Review.Fsrs);
        Assert.DoesNotContain("\"fsrs\"", VocabularyBackup.Make(store.Entries, "desktop", Now), StringComparison.Ordinal);
        Assert.Equal(VocabularyReviewResult.Recorded, store.RecordReview("a", true, Now));
        var first = FsrsScheduler.Schedule(null, null, true, Now);
        Assert.Equal(first, Assert.Single(store.Entries).Review.Fsrs);
        var reloaded = new VocabularyStore(path, null);
        Assert.Equal(VocabularyReviewResult.Recorded, reloaded.RecordReview("a", false, Now.AddDays(3)));
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal(2, (int)json["schemaVersion"]!);
        Assert.NotNull(json["entries"]![0]!["review"]!["fsrs"]!["nextDueAt"]);
        var review = Assert.Single(new VocabularyStore(path, null).Entries).Review;
        Assert.Equal((5, 3), (review.Right, review.Wrong));
        Assert.Equal(FsrsScheduler.Schedule(first, Now, false, Now.AddDays(3)), review.Fsrs);
        var backup = VocabularyBackup.Read(VocabularyBackup.Make(reloaded.Entries, "desktop", Now));
        Assert.Equal(review.Fsrs, Assert.Single(backup.Content!.Entries).Review.Fsrs);
    }

    [Theory]
    [InlineData(0, "Today", "今天")]
    [InlineData(1, "Yesterday", "昨天")]
    [InlineData(3, "3 days ago", "3 天前")]
    [InlineData(7, "2026-12-03", "2026-12-03")]
    public void EncounterDatesUseTheReadersCalendar(int days, string english, string chinese)
    {
        var now = Now.ToOffset(TimeSpan.FromHours(8));
        var encounter = now.AddHours(-17).AddDays(-days).ToUniversalTime();
        Assert.Equal(english, RelativeEncounterDate.Format(encounter, now, "en"));
        Assert.Equal(chinese, RelativeEncounterDate.Format(encounter, now, "zh-Hans"));
        Assert.Equal(chinese, RelativeEncounterDate.Format(encounter, now, "zh-CN"));
    }
}
