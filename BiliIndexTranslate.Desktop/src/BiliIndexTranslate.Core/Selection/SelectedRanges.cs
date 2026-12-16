using System.Text;
using BiliIndexTranslate.Core.Geometry;

namespace BiliIndexTranslate.Core.Selection;

/// <summary>Keep the selected spans and their bounds together. Never read a document span across a gap.</summary>
public sealed record SelectedRanges(string Text, List<PxRect> Rects, int Count)
{
    // A null result means the combined selection exceeds the budget. Never submit a prefix.
    public static SelectedRanges? Read<T>(int count, int maxChars, Func<int, T?> getRange,
        Func<T, int, string?> getText, Func<T, double[]?> getRects,
        Comparison<T> compareStarts, Func<T, T, bool> adjacent) where T : class
    {
        if (count == 1)
        {
            var only = getRange(0);
            if (only is null) return new("", [], 0);
            var value = getText(only, maxChars + 1) ?? "";
            if (value.Length > maxChars) return null;
            return string.IsNullOrWhiteSpace(value) ? new("", [], 0)
                : new(value, SelectionAnchor.FromUiaArray(getRects(only)), 1);
        }

        var ranges = new List<T>();
        for (var i = 0; i < count; i++)
            if (getRange(i) is { } range) ranges.Add(range);
        ranges.Sort(compareStarts);

        var text = new StringBuilder();
        var rects = new List<PxRect>();
        T? previous = null;
        var used = 0;
        foreach (var range in ranges)
        {
            var part = getText(range, maxChars - text.Length + 1);
            if (string.IsNullOrEmpty(part)) continue; // caret
            if (previous is not null && !char.IsWhiteSpace(text[^1]) && !char.IsWhiteSpace(part[0])
                && !adjacent(previous, range)) text.Append('\n');
            if (part.Length > maxChars - text.Length) return null;
            text.Append(part);
            rects.AddRange(SelectionAnchor.FromUiaArray(getRects(range)));
            previous = range;
            used++;
        }
        return new(text.ToString(), rects, used);
    }
}
