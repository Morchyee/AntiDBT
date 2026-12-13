using System.Diagnostics;

namespace AntiDbt.Core;

// Each provider connection reports time from zero. Keep a piecewise mapping to
// capture time so skipped silence, dropped audio and synthetic keepalives do
// not shift subsequent captions. Only latency samples need a rolling window.
internal sealed class ConnectionTimeline(long epoch, TimeSpan origin)
{
    readonly record struct Span(TimeSpan LocalStart, TimeSpan CaptureStart, bool Synthetic);
    readonly record struct Anchor(TimeSpan End, long Captured, long Dequeued, long Discontinuities);
    readonly List<Span> spans = [];
    readonly Queue<Anchor> anchors = new();
    readonly object sync = new();
    TimeSpan localEnd;
    public TimeSpan CaptureEnd { get; private set; } = origin;

    public void Record(AudioChunk chunk, bool synthetic, long discontinuities)
    {
        lock (sync)
        {
            var start = synthetic || chunk.AudioStart < CaptureEnd ? CaptureEnd : chunk.AudioStart;
            if (spans.Count == 0 || start != CaptureEnd || spans[^1].Synthetic != synthetic)
                spans.Add(new(localEnd, start, synthetic));
            localEnd += chunk.AudioDuration;
            CaptureEnd = synthetic ? start : start + chunk.AudioDuration;
            anchors.Enqueue(new(localEnd, synthetic ? 0 : chunk.CapturedTimestamp, Stopwatch.GetTimestamp(), discontinuities));
            if (anchors.Count > 1000) anchors.Dequeue();
        }
    }

    TimeSpan Map(TimeSpan offset, bool end)
    {
        if (offset < TimeSpan.Zero) offset = TimeSpan.Zero;
        if (spans.Count == 0) return CaptureEnd + offset;
        // At a gap, the end of the previous cue belongs to the left span,
        // whereas the start of the next cue belongs to the right span.
        int lo = 0, hi = spans.Count;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) / 2;
            if (spans[mid].LocalStart < offset || (!end && spans[mid].LocalStart == offset))
                lo = mid;
            else hi = mid;
        }
        var span = spans[lo];
        return span.Synthetic ? span.CaptureStart : span.CaptureStart + (offset - span.LocalStart);
    }

    public AsrResult Normalize(AsrResult result)
    {
        lock (sync)
        {
            var start = Map(result.AudioStart, false);
            var end = Map(result.AudioEnd, true);
            // Preserve first-stream IDs for existing callers, escaping the reserved prefix.
            var id = epoch == 1 && !result.SegmentId.StartsWith('@')
                ? result.SegmentId : $"@{epoch}:{result.SegmentId}";
            return result with { SegmentId = id, AudioStart = start, AudioEnd = end < start ? start : end };
        }
    }

    public CaptionSegment WithLatency(CaptionSegment segment, TimeSpan localOffset, LatencyMonitor latency)
    {
        lock (sync)
        {
            var match = anchors.FirstOrDefault(x => x.End >= localOffset);
            if (match.Captured == 0) return segment;
            long captured = match.Captured - (long)((match.End - localOffset).TotalSeconds * Stopwatch.Frequency);
            var elapsed = Stopwatch.GetElapsedTime(captured);
            double? asrMs = null;
            if (elapsed >= TimeSpan.Zero && match.Discontinuities == anchors.Peek().Discontinuities)
            {
                latency.Record(elapsed);
                asrMs = elapsed.TotalMilliseconds;
            }
            return segment with
            {
                AsrLatencyMs = asrMs, AudioCapturedTimestamp = captured,
                QueueWaitMs = match.Dequeued > match.Captured ? Stopwatch.GetElapsedTime(match.Captured, match.Dequeued).TotalMilliseconds : null
            };
        }
    }
}
