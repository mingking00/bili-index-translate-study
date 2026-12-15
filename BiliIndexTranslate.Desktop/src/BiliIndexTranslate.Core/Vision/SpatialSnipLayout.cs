using BiliIndexTranslate.Core.Geometry;
using BiliIndexTranslate.Core.Selection;

namespace BiliIndexTranslate.Core.Vision;

/// <summary>Ordered crops on one frozen desktop. No bitmap work is needed to undo a selection.</summary>
public sealed class SnipPinBatch
{
    private readonly List<PxRect> _regions = new(SpatialSnipLayout.MaxRegions);

    public SnipPinBatch() => Regions = _regions.AsReadOnly();

    public IReadOnlyList<PxRect> Regions { get; }

    public bool TryAdd(PxRect crop)
    {
        if (_regions.Count >= SpatialSnipLayout.MaxRegions || !SpatialSnipLayout.IsValidCrop(crop)) return false;
        _regions.Add(crop);
        return true;
    }

    public bool Undo()
    {
        if (_regions.Count == 0) return false;
        _regions.RemoveAt(_regions.Count - 1);
        return true;
    }
}

public static class SpatialSnipLayout
{
    public const int MaxRegions = 6;
    public const int MinSelectionPx = 14;

    public static bool IsValidCrop(PxRect crop) => crop.Width >= MinSelectionPx && crop.Height >= MinSelectionPx;

    /// <summary>Place the visible card (excluding shadow) in physical pixels, including negative desktop coordinates.</summary>
    public static PxRect Place(PxRect anchor, int width, int height, MonitorArea monitor, IReadOnlyList<PxRect> occupied)
    {
        var work = monitor.WorkArea;
        var gap = monitor.Px(PopupPlacer.GapLogical);
        var margin = monitor.Px(PopupPlacer.EdgeMarginLogical);
        var insetX = Math.Clamp((work.Width - width) / 2, 0, margin);
        var insetY = Math.Clamp((work.Height - height) / 2, 0, margin);
        var left = work.Left + insetX;
        var top = work.Top + insetY;
        var right = Math.Max(left, work.Right - insetX - width);
        var bottom = Math.Max(top, work.Bottom - insetY - height);

        // The boundaries of every available slot lie on work-area or obstacle edges. Try the
        // nearest aligned positions too, so a card normally sits just beside its own region.
        List<int> xs = [anchor.Right + gap, anchor.Left - gap - width, anchor.Left, left, right];
        List<int> ys = [anchor.Top, anchor.Bottom + gap, anchor.Top - gap - height, top, bottom];
        foreach (var other in occupied)
        {
            if (other.Intersect(work).IsEmpty) continue;
            xs.Add(other.Left - gap - width);
            xs.Add(other.Right + gap);
            ys.Add(other.Top - gap - height);
            ys.Add(other.Bottom + gap);
        }

        var best = PxRect.Empty;
        var bestScore = (long.MaxValue, long.MaxValue, long.MaxValue, int.MaxValue);
        foreach (var x in xs)
        foreach (var y in ys)
        {
            var card = PxRect.FromSize(Math.Clamp(x, left, right), Math.Clamp(y, top, bottom), width, height);
            long overlap = 0;
            foreach (var other in occupied) overlap += Area(card.Intersect(other));
            var dx = Math.Max(0, Math.Max(card.Left - anchor.Right, anchor.Left - card.Right));
            var dy = Math.Max(0, Math.Max(card.Top - anchor.Bottom, anchor.Top - card.Bottom));
            var distance = (long)dx * dx + (long)dy * dy;
            // Prefer top-aligned side placements over equally close positions above or below.
            var score = (overlap, Area(card.Intersect(anchor.Inflate(gap, gap))), distance, Math.Abs(card.Top - anchor.Top));
            if (score.CompareTo(bestScore) >= 0) continue;
            bestScore = score;
            best = card;
        }
        return best;
    }

    private static long Area(PxRect rect) => (long)rect.Width * rect.Height;
}
