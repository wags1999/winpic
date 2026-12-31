using WinPic.Core.Models;

namespace WinPic.Core.Services;

public enum GalleryRowKind : byte
{
    GroupHeader = 0,
    MediaStrip = 1
}

/// <summary>
/// A single fixed-height visual row in the virtualized gallery (either a collapsible group header
/// or a horizontal strip of up to ColumnCount media tiles).
/// Using one flat ItemsRepeater of fixed-height rows completely eliminates WinUI 3 nested-ItemsRepeater
/// LayoutCycleException (0x88000FA8) crashes during rapid scrollbar dragging across thousands of photos.
/// </summary>
public sealed class GalleryVisualRow
{
    public required GalleryRowKind Kind { get; init; }
    public required double TopY { get; init; }
    public required double RowHeight { get; init; }
    public MediaGroupBucket? Group { get; init; }
    public int GroupIndex { get; init; } = -1;
    public int TotalGroupCount { get; init; }
    public MediaIndexSlot[]? SourceSlots { get; init; }
    public int StartSlotIndex { get; init; }
    public int SlotCount { get; init; }
    public int ColumnCount { get; init; }
}

public static class GalleryRowBuilder
{
    public const double GroupHeaderHeight = 46.0;
    public const double GroupTopGap = 10.0;
    public const double RowSpacing = 4.0;

    public static List<GalleryVisualRow> BuildRows(
        bool isGrouped,
        IReadOnlyList<MediaGroupBucket> groups,
        ReadOnlySpan<MediaIndexSlot> flatSlots,
        int columnCount,
        double tileHeight)
    {
        var cols = Math.Max(1, columnCount);
        var stripHeight = Math.Max(60.0, tileHeight);
        var rows = new List<GalleryVisualRow>();
        double y = 0;

        if (isGrouped && groups.Count > 0)
        {
            var totalGroups = groups.Count;
            for (var gi = 0; gi < totalGroups; gi++)
            {
                var g = groups[gi];
                var headerHeight = gi == 0 ? GroupHeaderHeight : GroupHeaderHeight + GroupTopGap;

                rows.Add(new GalleryVisualRow
                {
                    Kind = GalleryRowKind.GroupHeader,
                    TopY = y,
                    RowHeight = headerHeight,
                    Group = g,
                    GroupIndex = gi,
                    TotalGroupCount = totalGroups,
                    ColumnCount = cols
                });
                y += headerHeight + RowSpacing;

                if (g.IsExpanded && g.Slots.Length > 0)
                {
                    for (var start = 0; start < g.Slots.Length; start += cols)
                    {
                        var count = Math.Min(cols, g.Slots.Length - start);
                        rows.Add(new GalleryVisualRow
                        {
                            Kind = GalleryRowKind.MediaStrip,
                            TopY = y,
                            RowHeight = stripHeight,
                            Group = g,
                            GroupIndex = gi,
                            TotalGroupCount = totalGroups,
                            SourceSlots = g.Slots,
                            StartSlotIndex = start,
                            SlotCount = count,
                            ColumnCount = cols
                        });
                        y += stripHeight + RowSpacing;
                    }
                }
            }
        }
        else if (flatSlots.Length > 0)
        {
            var flatArray = flatSlots.ToArray();
            for (var start = 0; start < flatArray.Length; start += cols)
            {
                var count = Math.Min(cols, flatArray.Length - start);
                rows.Add(new GalleryVisualRow
                {
                    Kind = GalleryRowKind.MediaStrip,
                    TopY = y,
                    RowHeight = stripHeight,
                    SourceSlots = flatArray,
                    StartSlotIndex = start,
                    SlotCount = count,
                    ColumnCount = cols
                });
                y += stripHeight + RowSpacing;
            }
        }

        return rows;
    }

    public static double ComputeTotalHeight(IReadOnlyList<GalleryVisualRow> rows)
    {
        if (rows.Count == 0) return 0;
        var last = rows[^1];
        return last.TopY + last.RowHeight + 16.0;
    }

    /// <summary>
    /// Exact O(log N) binary search finding the visual row at a given ScrollViewer vertical offset.
    /// </summary>
    public static int FindRowIndexAtOffset(IReadOnlyList<GalleryVisualRow> rows, double verticalOffset)
    {
        if (rows.Count == 0) return -1;
        var target = Math.Max(0, verticalOffset + 12);

        int lo = 0, hi = rows.Count - 1, best = 0;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (rows[mid].TopY <= target)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return best;
    }
}
