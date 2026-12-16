using System.Globalization;

namespace BiliIndexTranslate.Core.Vocabulary;

public static class RelativeEncounterDate
{
    /// <summary>Compare calendar days in the reader's offset, even when the saved time is UTC.</summary>
    public static string Format(DateTimeOffset addedAt, DateTimeOffset now, string uiLanguage)
    {
        var date = addedAt.ToOffset(now.Offset).Date;
        var chinese = uiLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        return (now.Date - date).Days switch
        {
            <= 0 => chinese ? "今天" : "Today",
            1 => chinese ? "昨天" : "Yesterday",
            < 7 and var days => chinese ? FormattableString.Invariant($"{days} 天前") : FormattableString.Invariant($"{days} days ago"),
            _ => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
    }
}
