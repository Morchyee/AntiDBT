using AntiDbt.Core;

namespace AntiDbt.Quality;

public static class ReplayEvaluator
{
    public static ReplayResult Evaluate(QualitySample sample)
    {
        if (sample.AsrBatches.SelectMany(x => x.Results).Select(x => x.SegmentId).Distinct(StringComparer.Ordinal).Take(10001).Count() > 10000)
            throw new InvalidDataException("Replay exceeds the 10000 distinct-segment budget; split into clips.");
        if (sample.SentenceEvents.Count > 0 && sample.AsrBatches.Count > 0 ||
            sample.ObservedTranscript is not null && (sample.SentenceEvents.Count > 0 || sample.AsrBatches.Count > 0))
            throw new InvalidDataException("Use exactly one transcript input: sentence events, ASR batches or observed transcript.");
        var store = new SubtitleStore(10000); long session = store.BeginSession();
        var manager = new StreamingSentenceManager(sample.SentenceConfiguration, sample.SourceLanguage, sample.SupportsContextReset);
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var submissions = new List<Submission>(); int revisions = 0;
        RecordedAsrResult Canonical(AsrResult r)
        {
            if (!ids.TryGetValue(r.SegmentId, out var id))
            {
                if (ids.Count >= 10000) throw new InvalidDataException("Replay exceeds the distinct-segment budget; split into clips.");
                ids.Add(r.SegmentId, id = $"s{ids.Count + 1}");
            }
            return new(id, r.Revision, r.Text, r.IsFinal, r.AudioStart.TotalMilliseconds, r.AudioEnd.TotalMilliseconds, r.IsDeleted);
        }
        void Apply(IReadOnlyList<AsrResult> batch, int index, double at, string boundary)
        {
            foreach (var r in batch) Canonical(r); // Check capacity before Store could evict any history.
            var before = store.Snapshot().ToDictionary(x => x.SegmentId);
            var accepted = store.ApplySources(session, batch);
            foreach (var r in batch)
            {
                Canonical(r);
                if (r.IsFinal && !r.IsDeleted && accepted.Any(x => x.SegmentId == r.SegmentId && x.Revision == r.Revision && x.SourceText == r.Text &&
                    (!before.TryGetValue(r.SegmentId, out var prior) || prior.SourceVersion != x.SourceVersion)))
                    submissions.Add(new(index, boundary, at, Canonical(r)));
            }
            foreach (var row in store.Snapshot())
                if (before.TryGetValue(row.SegmentId, out var old) && old.SourceText != row.SourceText) revisions++;
        }
        double previousTime = 0;
        for (int i = 0; i < sample.SentenceEvents.Count; i++)
        {
            var e = sample.SentenceEvents[i]; ValidateTime(e.AudioEndMs, previousTime);
            if (!double.IsFinite(e.TrailingSilenceMs) || e.TrailingSilenceMs < 0 || e.TrailingSilenceMs > e.AudioEndMs)
                throw new InvalidDataException("Invalid trailing silence.");
            var words = e.WordStartsMs?.ToDictionary(x => x.Key, x =>
            {
                if (x.Key < 0 || !double.IsFinite(x.Value) || x.Value < 0 || x.Value > e.AudioEndMs)
                    throw new InvalidDataException("Invalid word timestamp.");
                return TimeSpan.FromMilliseconds(x.Value);
            });
            var update = manager.Observe(e.Text, TimeSpan.FromMilliseconds(e.AudioEndMs),
                TimeSpan.FromMilliseconds(e.TrailingSilenceMs), e.NativeEndpoint, e.InputFinished, words);
            Apply(update.Results, i, e.AudioEndMs, update.Boundary ?? "partial"); previousTime = e.AudioEndMs;
        }
        previousTime = 0;
        for (int i = 0; i < sample.AsrBatches.Count; i++)
        {
            var e = sample.AsrBatches[i]; ValidateTime(e.ObservedAudioMs, previousTime);
            if (e.Results.Count is < 1 or > 1024 || e.Results.Select(x => x.SegmentId).Distinct(StringComparer.Ordinal).Count() != e.Results.Count)
                throw new InvalidDataException("ASR batches require 1..1024 distinct segment IDs; put same-ID revisions in separate batches.");
            var batch = e.Results.Select(r =>
            {
                if (string.IsNullOrWhiteSpace(r.SegmentId) || r.Revision < 1 || !double.IsFinite(r.AudioStartMs) ||
                    !double.IsFinite(r.AudioEndMs) || r.AudioStartMs < 0 || r.AudioEndMs < r.AudioStartMs || r.AudioEndMs > e.ObservedAudioMs)
                    throw new InvalidDataException("Invalid ASR result.");
                return new AsrResult(r.SegmentId, r.Revision, r.Text, r.IsFinal, TimeSpan.FromMilliseconds(r.AudioStartMs),
                    TimeSpan.FromMilliseconds(r.AudioEndMs), sample.SourceLanguage, r.IsDeleted);
            }).ToArray();
            Apply(batch, i, e.ObservedAudioMs, "recorded-asr"); previousTime = e.ObservedAudioMs;
        }
        var finals = store.Snapshot().Where(x => x.IsFinal).Select(x =>
            new RecordedAsrResult(ids[x.SegmentId], x.Revision, x.SourceText, true, x.AudioStart.TotalMilliseconds, x.AudioEnd.TotalMilliseconds)).ToArray();
        bool hasReplay = sample.SentenceEvents.Count + sample.AsrBatches.Count > 0;
        string? observed = sample.ObservedTranscript ?? (hasReplay ? string.Join(' ', finals.Select(x => x.Text)) : null);
        var asr = sample.ReferenceTranscript is not null && observed is not null ? TextMetrics.Score(sample.ReferenceTranscript, observed) : null;
        var score = Boundaries(sample, finals, submissions.Count, asr, hasReplay);
        return new(sample.Id, sample.Provenance.Kind, "OfflineReplay; no audio decoding or API execution",
            finals, submissions.ToArray(), asr, score, revisions);
    }

    private static void ValidateTime(double value, double previous)
    {
        if (!double.IsFinite(value) || value < previous || value > TimeSpan.FromDays(1).TotalMilliseconds)
            throw new InvalidDataException("Replay audio times must be finite, monotonic and at most one day.");
    }

    private static SegmentationScore Boundaries(QualitySample sample, RecordedAsrResult[] finals, int submissions, TextScore? asr, bool hasReplay)
    {
        var annotations = sample.Boundaries;
        bool aligned = hasReplay && asr is not null && asr.NormalizedReference == asr.NormalizedHypothesis;
        bool reviewed = annotations is not null && !string.IsNullOrWhiteSpace(annotations.Reviewer);
        if (annotations is not null)
        {
            foreach (var range in annotations.Acceptable.Concat(annotations.Premature ?? []))
                if (range.MinAfterWord < 1 || range.MaxAfterWord < range.MinAfterWord ||
                    range.AudioEndMs is { } t && (!double.IsFinite(t) || t < 0))
                    throw new InvalidDataException("Invalid annotated boundary range.");
        }
        int offset = 0; var findings = new List<BoundaryFinding>();
        // Exclude the recording's terminal boundary. Positions refer to normalized reference words.
        foreach (var final in finals.SkipLast(1))
        {
            offset += TextMetrics.Words(final.Text).Length;
            bool Contains(BoundaryRange x) => offset >= x.MinAfterWord && offset <= x.MaxAfterWord;
            var acceptable = reviewed && aligned ? annotations!.Acceptable.FirstOrDefault(Contains) : null;
            bool? unreasonable = !reviewed || !aligned ? null : acceptable is not null ? false : annotations!.Complete ? true : null;
            bool? premature = reviewed && aligned && annotations!.Premature is not null ? annotations.Premature.Any(Contains) : null;
            findings.Add(new(final.SegmentId, offset, final.AudioEndMs,
                acceptable?.AudioEndMs is { } gold ? final.AudioEndMs - gold : null, unreasonable, premature));
        }
        string status = !hasReplay ? "Not measured: no replay events" : !reviewed ? "N/A: no reviewed boundary annotation" :
            !aligned ? "N/A: transcript mismatch or missing reference; manual alignment required" :
            annotations!.Complete ? "Reviewed reference alignment (synthetic labels remain synthetic)" : "Partial annotation; unmatched cuts are N/A";
        return new(finals.Length, submissions,
            reviewed && aligned && annotations!.Complete ? findings.Count(x => x.Unreasonable == true) : null,
            reviewed && aligned && annotations!.Premature is not null ? findings.Count(x => x.Premature == true) : null,
            status, findings.ToArray(), asr?.Wer.Insertions, asr?.Wer.Deletions,
            "Final transcript/reference edit counts; cannot attribute insertions/deletions to segmentation alone");
    }
}
