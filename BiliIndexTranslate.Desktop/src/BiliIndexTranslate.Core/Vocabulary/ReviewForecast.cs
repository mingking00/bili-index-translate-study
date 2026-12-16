#nullable enable

using System.Globalization;

namespace BiliIndexTranslate.Core.Vocabulary;

/// <summary>One calendar bucket of the review forecast.</summary>
/// <param name="DayOffset">0 is the local date of <c>now</c>; later days count up to <see cref="ReviewForecast.DefaultDays"/> - 1.</param>
/// <param name="Date">The local calendar date the bucket stands for.</param>
/// <param name="DueCount">Entries due in the bucket; day 0 also holds everything overdue.</param>
/// <param name="AverageRetention">
/// Mean FSRS retrievability [0.0, 1.0] of the entries due in the bucket at the end of its day, or 1.0 when there are none.
/// </param>
public sealed record ForecastDay(int DayOffset, DateOnly Date, int DueCount, double AverageRetention);

/// <summary>The forecast across the whole window, plus the one number charts and captions need.</summary>
/// <param name="Days">One entry per day, ordered by <see cref="ForecastDay.DayOffset"/> from 0.</param>
/// <param name="TotalDueInWindow">Sum of <see cref="ForecastDay.DueCount"/> across <see cref="Days"/>.</param>
/// <param name="OverdueCount">Entries due at or before <c>now</c>, a subset of day 0's <see cref="ForecastDay.DueCount"/>.</param>
/// <param name="PeakDueCount">The largest <see cref="ForecastDay.DueCount"/>, or 0 when nothing is due.</param>
/// <param name="PeakDayOffset">The first day that reaches <see cref="PeakDueCount"/>, or -1 when nothing is due.</param>
/// <param name="TodayRetention"><see cref="ForecastDay.AverageRetention"/> of day 0, or 1.0 when there is no day 0.</param>
public sealed record ReviewForecastSummary(
    IReadOnlyList<ForecastDay> Days,
    int TotalDueInWindow,
    int OverdueCount,
    int PeakDueCount,
    int PeakDayOffset,
    double TodayRetention);

/// <summary>
/// Projects the FSRS review load for the coming days from the same due rule as <see cref="FsrsScheduler.IsDue"/>.
/// Calendars are the reader's: every deadline is read in <c>now</c>'s offset, and an entry's retention is taken at the end of its bucket.
/// </summary>
public static class ReviewForecast
{
    public const int DefaultDays = 7;

    private const int MinDays = 1;
    private const int MaxDays = 30;

    /// <summary>
    /// Builds one bucket per day. <paramref name="days"/> outside 1..30 is clamped, and a value of zero or less means
    /// <see cref="DefaultDays"/>. A null or empty list gives an empty forecast of the requested length.
    /// </summary>
    public static ReviewForecastSummary Build(IReadOnlyList<VocabularyEntry>? entries, DateTimeOffset now, int days = DefaultDays)
    {
        int count = days <= 0 ? DefaultDays : Math.Clamp(days, MinDays, MaxDays);
        DateOnly today = LocalDate(now);
        int[] dueCounts = new int[count];
        double[] retentionSums = new double[count];
        int[] retentionCounts = new int[count];
        int overdue = 0;

        if (entries is not null)
        {
            foreach (var entry in entries)
            {
                // Only a scheduled entry can ever come due; new and legacy entries without FSRS state stay out, as in FsrsScheduler.IsDue.
                if (entry?.Review?.Fsrs?.NextDueAt is not { } due) continue;
                int offset = DaysBetween(today, LocalDate(due.ToOffset(now.Offset)));
                if (offset < 0) offset = 0;
                if (offset >= count) continue;
                dueCounts[offset]++;
                if (offset == 0 && FsrsScheduler.IsDue(entry, now)) overdue++;
                // An answered review dates the curve from its last answer; a passive or never-reviewed schedule starts at now.
                double retention = FsrsScheduler.Retrievability(entry.Review!.Fsrs!, LastReviewedAt(entry.Review) ?? now, now.AddDays(offset));
                retentionSums[offset] += double.IsNaN(retention) ? 0 : Math.Clamp(retention, 0, 1);
                retentionCounts[offset]++;
            }
        }

        ForecastDay[] forecast = new ForecastDay[count];
        int total = 0, peakCount = 0, peakOffset = -1;
        for (var offset = 0; offset < count; offset++)
        {
            int dueCount = dueCounts[offset];
            total += dueCount;
            if (dueCount > 0 && dueCount > peakCount)
            {
                peakCount = dueCount;
                peakOffset = offset;
            }
            double averageRetention = retentionCounts[offset] == 0 ? 1.0 : Math.Clamp(retentionSums[offset] / retentionCounts[offset], 0.0, 1.0);
            forecast[offset] = new ForecastDay(offset, today.AddDays(offset), dueCount, averageRetention);
        }

        if (total == 0)
        {
            peakCount = 0;
            peakOffset = -1;
        }

        return new ReviewForecastSummary(forecast, total, overdue, peakCount, peakOffset, forecast[0].AverageRetention);
    }

    private static int DaysBetween(DateOnly from, DateOnly to) => to.DayNumber - from.DayNumber;

    /// <summary>The calendar date of <paramref name="time"/> in its own offset — the reader's calendar when it is <c>now</c>.</summary>
    private static DateOnly LocalDate(DateTimeOffset time)
    {
        var local = time.ToOffset(time.Offset);
        return new DateOnly(local.Year, local.Month, local.Day);
    }

    /// <summary>When the last answer was recorded; empty or unreadable timestamps (for example legacy history) give null.</summary>
    private static DateTimeOffset? LastReviewedAt(VocabularyReview review)
        => DateTimeOffset.TryParse(review.LastAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time
            : null;
}
