namespace AntiDbt.Core;

// Dispatcher-owned. Rebuild the affected suffix, including the previous group
// because a correction or deletion can remove a paragraph boundary.
public sealed class SubtitleRenderCache
{
    readonly List<CaptionSegment> rows = [];
    readonly List<SubtitleProjection.Coverage> coverage = [];
    readonly List<int> starts = [];
    readonly List<SubtitleParagraph> paragraphs = [];
    long session;

    public IReadOnlyList<CaptionSegment> Rows => rows;
    public IReadOnlyList<SubtitleParagraph> Paragraphs => paragraphs;
    public SubtitleParagraph Compact { get; private set; } = new("", "");

    public int Refresh(SubtitleStore store)
    {
        int count = rows.Count;
        var (changed, current) = store.SyncRows(rows);
        if (session != current) changed = 0;
        else if (changed == count && count == rows.Count) return paragraphs.Count;
        session = current;
        SubtitleProjection.UpdateCoverage(rows, coverage, changed);
        Compact = SubtitleProjection.Tail(rows, session, coverage);
        int index = starts.BinarySearch(changed);
        if (index < 0) index = ~index - 1;
        index = Math.Max(0, index - 1);
        int start = index == 0 ? 0 : starts[index];
        starts.RemoveRange(index, starts.Count - index);
        paragraphs.RemoveRange(index, paragraphs.Count - index);
        SubtitleProjection.AppendGroups(rows, session, start, (offset, paragraph) =>
        {
            starts.Add(offset);
            paragraphs.Add(paragraph);
        });
        return index;
    }
}
