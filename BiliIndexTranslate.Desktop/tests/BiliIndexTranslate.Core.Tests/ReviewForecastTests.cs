#nullable enable

using BiliIndexTranslate.Core.Vocabulary;
using Xunit;

namespace BiliIndexTranslate.Core.Tests;

public class ReviewForecastTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset TodayStart = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);

    private static VocabularyEntry Entry(string id, DateTimeOffset? nextDueAt = null, double stability = 4, string lastAt = "")
        => new()
        {
            Id = id, Kind = VocabularyKind.Word, Text = "key", AddedAt = Now.AddDays(-10),
            Review = new VocabularyReview
            {
                Fsrs = nextDueAt is null ? null : new VocabularyFsrsState(Stability: stability, Reps: 1, NextDueAt: nextDueAt),
                LastAt = lastAt,
            },
        };

    private static DateOnly LocalDate(DateTimeOffset time) => new(time.Year, time.Month, time.Day);

    private static double Recall(double stability, int day)
        => FsrsScheduler.Retrievability(new VocabularyFsrsState(Stability: stability), Now, Now.AddDays(day));

    private static int[] Counts(ReviewForecastSummary forecast) => forecast.Days.Select(d => d.DueCount).ToArray();

    [Fact]
    public void NullOrEmptyInput_ReturnsEmptyWindowWithFullRetention()
    {
        foreach (var entries in new IReadOnlyList<VocabularyEntry>?[] { null, [] })
        {
            var forecast = ReviewForecast.Build(entries, Now);
            Assert.Equal(ReviewForecast.DefaultDays, forecast.Days.Count);
            Assert.Equal(0, forecast.TotalDueInWindow);
            Assert.Equal(0, forecast.OverdueCount);
            Assert.Equal(0, forecast.PeakDueCount);
            Assert.Equal(-1, forecast.PeakDayOffset);
            Assert.Equal(1.0, forecast.TodayRetention);
            Assert.Equal(Enumerable.Range(0, 7), forecast.Days.Select(d => d.DayOffset));
            Assert.Equal(Enumerable.Range(0, 7).Select(i => LocalDate(Now).AddDays(i)), forecast.Days.Select(d => d.Date));
            Assert.All(forecast.Days, d => Assert.Equal((0, 1.0), (d.DueCount, d.AverageRetention)));
        }
    }

    [Fact]
    public void MultiDayBucketing_CountsEachDueCalendarDateExactlyOnce()
    {
        var entries = new[]
        {
            Entry("today-morning", TodayStart.AddHours(9)), Entry("today-last-tick", TodayStart.AddDays(1).AddTicks(-1)),
            Entry("today-evening", Now.AddHours(5)), Entry("tomorrow-first-tick", TodayStart.AddDays(1)),
            Entry("tomorrow-night", TodayStart.AddDays(1).AddHours(23)), Entry("day2", TodayStart.AddDays(2)),
            Entry("day6", TodayStart.AddDays(6)), Entry("day7-is-outside", TodayStart.AddDays(7)),
        };
        var forecast = ReviewForecast.Build(entries, Now);
        Assert.Equal([3, 2, 1, 0, 0, 0, 1], Counts(forecast));
        Assert.Equal(7, forecast.TotalDueInWindow);
        Assert.Equal(1, forecast.OverdueCount);
        Assert.Equal(3, forecast.PeakDueCount);
        Assert.Equal(0, forecast.PeakDayOffset);
        Assert.Equal(new DateOnly(2026, 12, 16), forecast.Days[6].Date);
    }

    [Fact]
    public void EntriesBeyondTheWindow_AreExcludedFromEveryTotal()
    {
        var entries = new[]
        {
            Entry("overdue", Now.AddDays(-30)), Entry("today", Now.AddHours(2)),
            Entry("tomorrow", TodayStart.AddDays(1)), Entry("later", TodayStart.AddDays(2)),
            Entry("day7", TodayStart.AddDays(7)), Entry("next-month", TodayStart.AddDays(40)),
        };
        var forecast = ReviewForecast.Build(entries, Now, days: 2);
        Assert.Equal(2, forecast.Days.Count);
        Assert.Equal([2, 1], Counts(forecast));
        Assert.Equal(3, forecast.TotalDueInWindow);
        Assert.Equal(1, forecast.OverdueCount);
        Assert.Equal(2, forecast.PeakDueCount);
        Assert.Equal(0, forecast.PeakDayOffset);
        var wide = ReviewForecast.Build(entries, Now, days: 7);
        Assert.Equal([2, 1, 1, 0, 0, 0, 0], Counts(wide));
        Assert.Equal(4, wide.TotalDueInWindow);
    }

    [Fact]
    public void EntriesWithoutFsrsState_AgreeWithFsrsSchedulerIsDueAndSummarize()
    {
        var reviewedLegacy = new VocabularyEntry
        {
            Id = "reviewed", Kind = VocabularyKind.Word, Text = "key", AddedAt = Now.AddDays(-20),
            Review = new VocabularyReview { Right = 3, Wrong = 1, LastAt = "2026-12-01T00:00:00.000Z" },
        };
        var fresh = new VocabularyEntry { Id = "fresh", Text = "new" };
        var passthrough = Entry("due", Now.AddDays(-1));
        var entries = new[] { reviewedLegacy, fresh, passthrough };
        var health = FsrsScheduler.Summarize(entries, Now);
        var forecast = ReviewForecast.Build(entries, Now);
        Assert.Equal(1, health.DueCount);
        Assert.Equal(health.DueCount, forecast.Days[0].DueCount);
        Assert.Equal(health.DueCount, forecast.OverdueCount);
        Assert.False(FsrsScheduler.IsDue(reviewedLegacy, Now));
        Assert.False(FsrsScheduler.IsDue(fresh, Now));
        Assert.Equal(1, forecast.TotalDueInWindow);
        Assert.All(forecast.Days.Skip(1), d => Assert.Equal((0, 1.0), (d.DueCount, d.AverageRetention)));
        var emptySchedule = Entry("no-deadline");
        Assert.Equal(0, ReviewForecast.Build([emptySchedule], Now).TotalDueInWindow);
        Assert.Equal(FsrsScheduler.Summarize([emptySchedule], Now).DueCount, ReviewForecast.Build([emptySchedule], Now).OverdueCount);
    }

    [Fact]
    public void OverdueEntries_FoldIntoToday_AndOnlyThoseDueNowCountAsOverdue()
    {
        var past = Now.AddDays(-2);
        var exactlyNow = Now;
        var laterToday = Now.AddMinutes(1);
        var entries = new[] { Entry("past", past), Entry("now", exactlyNow), Entry("later-today", laterToday) };
        var forecast = ReviewForecast.Build(entries, Now);
        Assert.Equal([3, 0, 0, 0, 0, 0, 0], Counts(forecast));
        Assert.Equal(3, forecast.TotalDueInWindow);
        Assert.Equal(2, forecast.OverdueCount);
        Assert.Equal(3, forecast.PeakDueCount);
        Assert.Equal(0, forecast.PeakDayOffset);
        Assert.Equal(0, forecast.Days[0].DayOffset);
        // A day earlier (2026-12-09 10:00Z): past (Dec 8) is already overdue on day 0; now & laterToday (Dec 10) land on day 1.
        var before = ReviewForecast.Build(entries, Now.AddDays(-1));
        Assert.Equal([1, 2, 0, 0, 0, 0, 0], Counts(before));
        Assert.Equal(1, before.OverdueCount);
    }

    [Fact]
    public void AverageRetention_IsTheEntriesMeanAtThatDaysEnd()
    {
        var entries = new[]
        {
            Entry("weak", TodayStart.AddDays(1), stability: 1), Entry("strong", TodayStart.AddDays(1), stability: 10),
            Entry("alone", TodayStart.AddDays(2), stability: 3),
        };
        var forecast = ReviewForecast.Build(entries, Now);
        Assert.Equal(2, forecast.Days[1].DueCount);
        Assert.Equal((Recall(1, 1) + Recall(10, 1)) / 2, forecast.Days[1].AverageRetention, 12);
        Assert.Equal(Recall(3, 2), forecast.Days[2].AverageRetention, 12);
        Assert.Equal((0, 1.0), (forecast.Days[0].DueCount, forecast.Days[0].AverageRetention));
        Assert.Equal(1.0, forecast.TodayRetention);
        Assert.Equal(2, forecast.PeakDueCount);
        Assert.Equal(1, forecast.PeakDayOffset);
    }

    [Fact]
    public void AverageRetention_StaysWithinZeroAndOne_ForSillyStability()
    {
        var entries = new[] { Entry("brittle", TodayStart.AddDays(1), stability: 0.01), Entry("solid", TodayStart.AddDays(1), stability: 3650) };
        var forecast = ReviewForecast.Build(entries, Now, days: 3);
        Assert.All(forecast.Days, d => Assert.InRange(d.AverageRetention, 0.0, 1.0));
        var brittle = ReviewForecast.Build([Entry("brittle", TodayStart.AddDays(1), stability: 0.01)], Now, days: 3);
        Assert.InRange(brittle.Days[1].AverageRetention, 0.0, 0.8);
        Assert.True(brittle.Days[1].AverageRetention < forecast.Days[1].AverageRetention);
        var solid = ReviewForecast.Build([Entry("solid", TodayStart.AddDays(1), stability: 3650)], Now, days: 3);
        Assert.InRange(solid.Days[1].AverageRetention, 0.99, 1.0);
        Assert.True(forecast.Days[1].AverageRetention < solid.Days[1].AverageRetention);
    }

    [Fact]
    public void Retention_DeclinesAsTheForecastLooksFurtherAhead_WithoutAnyReview()
    {
        var first = TodayStart.AddDays(1);
        var entries = new[] { Entry("soon", first), Entry("next", first.AddDays(1)), Entry("week", first.AddDays(4)) };
        var forecast = ReviewForecast.Build(entries, Now, days: 10);
        var retentions = forecast.Days.Where(d => d.DueCount > 0).Select(d => d.AverageRetention).ToArray();
        Assert.Equal(3, retentions.Length);
        Assert.True(retentions[0] > retentions[1] && retentions[1] > retentions[2]);
        Assert.All(retentions, r => Assert.InRange(r, 0.0, 1.0));
        Assert.Equal(1.0, forecast.TodayRetention);
    }

    [Fact]
    public void PeakDay_IsTheFirstDayReachingTheLargestCount()
    {
        var entries = new[]
        {
            Entry("overdue", Now.AddDays(-1)), Entry("today", Now.AddHours(1)),
            Entry("d2-a", TodayStart.AddDays(2)), Entry("d2-b", TodayStart.AddDays(2)),
            Entry("d3-a", TodayStart.AddDays(3)), Entry("d3-b", TodayStart.AddDays(3)), Entry("d3-c", TodayStart.AddDays(3)),
            Entry("d4-a", TodayStart.AddDays(4)), Entry("d4-b", TodayStart.AddDays(4)), Entry("d4-c", TodayStart.AddDays(4)),
        };
        var forecast = ReviewForecast.Build(entries, Now);
        Assert.Equal([2, 0, 2, 3, 3, 0, 0], Counts(forecast));
        Assert.Equal(3, forecast.PeakDueCount);
        Assert.Equal(3, forecast.PeakDayOffset);
        Assert.Equal(10, forecast.TotalDueInWindow);
        var everyDayOne = new[] { Entry("d5", TodayStart.AddDays(5)), Entry("d2", TodayStart.AddDays(2)), Entry("d0", TodayStart) };
        var tie = ReviewForecast.Build(everyDayOne, Now);
        Assert.Equal([1, 0, 1, 0, 0, 1, 0], Counts(tie));
        Assert.Equal(1, tie.PeakDueCount);
        Assert.Equal(0, tie.PeakDayOffset);
    }

    [Fact]
    public void TimezoneOffset_DecidesTheCalendarDayOfADeadline()
    {
        var plus8 = TimeSpan.FromHours(8);
        var localNow = new DateTimeOffset(2026, 12, 10, 7, 0, 0, plus8);
        Assert.Equal(plus8, localNow.Offset);
        // 07:00 at +08:00 is 2026-12-09T23:00Z — same instant, so it is due now (OverdueCount == 1) and lands on Dec 10 in +08:00.
        var utcDue = new DateTimeOffset(2026, 12, 9, 23, 0, 0, TimeSpan.Zero);
        var entry = Entry("utc-due", utcDue);
        var forecast = ReviewForecast.Build([entry], localNow);
        Assert.Equal(new DateOnly(2026, 12, 10), forecast.Days[0].Date);
        Assert.Equal([1, 0, 0, 0, 0, 0, 0], Counts(forecast));
        Assert.Equal(1, forecast.OverdueCount);
        Assert.Equal(plus8, localNow.Offset);
        // The same instant read in UTC lands on the 9th and is already overdue there.
        var asUtc = ReviewForecast.Build([entry], localNow.ToUniversalTime());
        Assert.Equal(new DateOnly(2026, 12, 9), asUtc.Days[0].Date);
        Assert.Equal([1, 0, 0, 0, 0, 0, 0], Counts(asUtc));
        Assert.Equal(1, asUtc.OverdueCount);
        // 00:00 on the 11th at +08:00 is the 10th in UTC; the reader still sees it as day 1.
        var midnight = Entry("tokyo-midnight", new DateTimeOffset(2026, 12, 11, 0, 0, 0, plus8));
        var tokyo = ReviewForecast.Build([midnight], localNow);
        Assert.Equal(new DateOnly(2026, 12, 11), tokyo.Days[1].Date);
        Assert.Equal([0, 1, 0, 0, 0, 0, 0], Counts(tokyo));
        Assert.Equal(0, tokyo.OverdueCount);
    }

    [Theory]
    [InlineData(0, 7)]
    [InlineData(-3, 7)]
    [InlineData(int.MinValue, 7)]
    [InlineData(1, 1)]
    [InlineData(8, 8)]
    [InlineData(31, 30)]
    [InlineData(int.MaxValue, 30)]
    public void DaysParameter_IsClampedOrFallsBackToTheDefault(int requested, int expected)
    {
        var entries = new[] { Entry("today", TodayStart.AddHours(23)), Entry("day29", TodayStart.AddDays(29)), Entry("day40", TodayStart.AddDays(40)) };
        var forecast = ReviewForecast.Build(entries, Now, requested);
        Assert.Equal(expected, forecast.Days.Count);
        Assert.Equal(expected - 1, forecast.Days[^1].DayOffset);
        Assert.Equal(LocalDate(Now).AddDays(expected - 1), forecast.Days[^1].Date);
        Assert.Equal(expected > 29 ? 2 : 1, forecast.TotalDueInWindow);
        Assert.Equal(1, forecast.PeakDueCount);
        Assert.Equal(0, forecast.PeakDayOffset);
    }

    [Fact]
    public void LastReviewedAt_AnchorsTheRecallCurve_AndUnusableTimesFallBackToNow()
    {
        var due = TodayStart.AddDays(1);
        var reviewedAt = Now.AddDays(-3);
        var withHistory = ReviewForecast.Build([Entry("history", due, stability: 5, lastAt: reviewedAt.ToString("O"))], Now);
        var fallback = ReviewForecast.Build([Entry("passive", due, stability: 5)], Now);
        var badTime = ReviewForecast.Build([Entry("bad-clock", due, stability: 5, lastAt: "not a date")], Now);
        var expected = FsrsScheduler.Retrievability(new VocabularyFsrsState(Stability: 5), reviewedAt, Now.AddDays(1));
        Assert.Equal(expected, withHistory.Days[1].AverageRetention, 12);
        Assert.Equal(Recall(5, 1), fallback.Days[1].AverageRetention, 12);
        Assert.Equal(fallback.Days[1].AverageRetention, badTime.Days[1].AverageRetention, 12);
        Assert.True(withHistory.Days[1].AverageRetention < fallback.Days[1].AverageRetention);
        Assert.Equal(1.0, withHistory.TodayRetention);
    }

    [Fact]
    public void SummaryFields_AlwaysAgreeWithTheDays()
    {
        var crowded = new List<VocabularyEntry>();
        for (var i = 0; i < 12; i++)
            crowded.Add(Entry($"n{i}", Now.Date.AddDays(i % 9 - 3).AddHours(i), stability: 0.5 + i));
        var empty = new List<VocabularyEntry>();
        foreach (var list in new IReadOnlyList<VocabularyEntry>[] { crowded, empty })
        {
            var forecast = ReviewForecast.Build(list, Now);
            var days = forecast.Days;
            Assert.Equal(days.Sum(d => d.DueCount), forecast.TotalDueInWindow);
            Assert.InRange(forecast.OverdueCount, 0, days[0].DueCount);
            Assert.Equal(FsrsScheduler.Summarize(list, Now).DueCount, forecast.OverdueCount);
            Assert.Equal(days[0].AverageRetention, forecast.TodayRetention);
            Assert.Equal(days.Select((d, i) => i), days.Select(d => d.DayOffset));
            Assert.All(days, d => Assert.InRange(d.AverageRetention, 0.0, 1.0));
            if (forecast.TotalDueInWindow == 0)
            {
                Assert.Equal((0, -1), (forecast.PeakDueCount, forecast.PeakDayOffset));
            }
            else
            {
                Assert.Equal(days.Max(d => d.DueCount), forecast.PeakDueCount);
                Assert.InRange(forecast.PeakDayOffset, 0, days.Count - 1);
                Assert.Equal(forecast.PeakDueCount, days[forecast.PeakDayOffset].DueCount);
                Assert.All(days.Where(d => d.DayOffset < forecast.PeakDayOffset), d => Assert.True(d.DueCount < forecast.PeakDueCount));
            }
        }
    }
}
