using AntiDbt.Core;
namespace AntiDbt.Quality;

public static class TimingMetrics
{
    public static TimingScore Evaluate(QualitySample sample)
    {
        var clock = sample.Clock;
        var rows = clock is not null && clock.Frequency > 0 && !string.IsNullOrWhiteSpace(clock.Id)
            ? sample.Timings.Where(x => x.ClockId == clock.Id).ToArray() : [];
        double? Delta(long? begin, long? end) => clock is not null && clock.Frequency > 0 && begin is >= 0 && end >= begin
            ? ((double)end.Value - begin.Value) * 1000 / clock.Frequency : null;
        Metric First(Func<TimingObservation, long?> end)
        {
            var times = rows.Select(end).Where(x => x is not null).Select(x => x!.Value).ToArray();
            var value = times.Length > 0 ? Delta(clock?.AudioStartCapturedTicks, times.Min()) : null;
            return value is { } v ? new(v, "ms", "Recorded", "Imported monotonic observation; not independently verified")
                : Metric.Missing("No valid same-domain captured/observed timestamps; audio positions are not wall-clock anchors");
        }
        Distribution Summation(Func<TimingObservation, double?> delta) => Summarize(rows.Select(delta).Where(x => x.HasValue).Select(x => x!.Value));
        var (source, translation) = CountFrames(sample.VisibleFrames);
        return new(First(x => x.SourceVisibleTicks), First(x => x.TranslationVisibleTicks),
            Summation(x => x.IsFinal ? Delta(x.AudioEndCapturedTicks, x.SourceFinalTicks) : null),
            Summation(x => x.IsFinal ? Delta(x.AudioEndCapturedTicks, x.TranslationFinalTicks) : null),
            Summation(x => Delta(x.TranslationQueuedTicks, x.ProviderStartedTicks)),
            Summation(x => Delta(x.ProviderStartedTicks, x.ProviderCompletedTicks)), source, translation,
            $"{sample.Provenance.Kind}: imported timestamps/frames, not measured by accelerated replay; " +
            $"clock-matched records {rows.Length}/{sample.Timings.Count}. Missing/reversed pairs excluded, never zero-filled.");
    }

    private static (int?, int?) CountFrames(IReadOnlyList<VisibleFrame> frames)
    {
        if (frames.Count == 0) return (null, null);
        var previous = new Dictionary<(long, string), (string Source, string Translation, bool SourceSeen, bool TranslationSeen)>();
        int source = 0, target = 0;
        foreach (var frame in frames)
        {
            var key = (frame.SessionId, frame.ViewId); previous.TryGetValue(key, out var old);
            if (old.SourceSeen && old.Source != frame.Source) source++;
            if (old.TranslationSeen && old.Translation != frame.Translation) target++;
            previous[key] = (frame.Source, frame.Translation, old.SourceSeen || frame.Source.Length > 0, old.TranslationSeen || frame.Translation.Length > 0);
        }
        return (source, target);
    }

    public static TelemetryScore Import(IReadOnlyList<SegmentTelemetryRecord> records)
    {
        IEnumerable<double> Values(Func<SegmentTelemetryRecord, double?> selector) => records.Select(selector).Where(x => x is >= 0 && double.IsFinite(x.Value)).Select(x => x!.Value);
        return new(records.Count, records.Count(x => x.Outcome == TelemetryOutcome.Failed),
            records.Count(x => x.Outcome == TelemetryOutcome.Cancelled), records.Count(x => x.Outcome == TelemetryOutcome.CacheHit),
            Summarize(Values(x => x.QueueWaitMs)), Summarize(Values(x => x.AsrServiceMs)),
            Summarize(records.Where(x => x.Outcome == TelemetryOutcome.Success).Select(x => x.MtServiceMs).Where(x => x is >= 0).Select(x => x!.Value)));
    }

    public static Distribution Summarize(IEnumerable<double> values)
    {
        var a = values.Where(x => x >= 0 && double.IsFinite(x)).Order().ToArray();
        if (a.Length == 0) return new(0, null, null, "N/A");
        int middle = a.Length / 2;
        return new(a.Length, a.Length % 2 == 0 ? (a[middle - 1] + a[middle]) / 2 : a[middle],
            a[(int)Math.Ceiling(a.Length * .95) - 1], "Computed from provided observations; see evidence");
    }
}
