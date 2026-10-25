using AntiDbt.Core;

namespace AntiDbt.Quality;

public enum EvidenceKind { Synthetic, RecordedAudio, RecordedApi }
public enum ObservationOutcome { NotRun, Success, Failed, Cancelled }
public enum PairwiseChoice { ABetter, BBetter, Equivalent, CannotJudge }

public sealed record Corpus
{
    public int SchemaVersion { get; init; } = 1;
    public string Id { get; init; } = "";
    public List<QualitySample> Samples { get; init; } = [];
}

public sealed record Provenance
{
    public EvidenceKind Kind { get; init; } = EvidenceKind.Synthetic;
    public string? Source { get; init; }
    public string? LicenseOrConsent { get; init; }
    public string? CapturedUtc { get; init; }
}

public sealed record AudioMetadata
{
    public string? RelativePath { get; init; }
    public string? Sha256 { get; init; }
    public int? SampleRate { get; init; }
    public int? Channels { get; init; }
    public double? DurationMs { get; init; }
}

// Whitelist only: never serialize AppSettings / AsrConfiguration / TranslationConfiguration.
public sealed record ProviderIdentity
{
    public string Id { get; init; } = "";
    public string? Model { get; init; }
    public string? ModelVersion { get; init; }
    public string? ModelSha256 { get; init; }
}

public sealed record AsrPolicy(int SampleRate, int NumThreads, string DecodingMethod, string ExecutionProvider,
    double NativeRule1Seconds, double NativeRule2Seconds, double NativeRule3Seconds);

public sealed record TranslationPolicy
{
    public int TimeoutSeconds { get; init; } = 30;
    public int DebounceMilliseconds { get; init; } = 350;
    public int ContextSentences { get; init; } = 4;
    public int SemanticWaitMilliseconds { get; init; } = 400;
    public bool EnableContextAwareTranslation { get; init; } = true;
    public static TranslationPolicy From(TranslationConfiguration value) => new()
    {
        TimeoutSeconds = value.TimeoutSeconds, DebounceMilliseconds = value.DebounceMilliseconds,
        ContextSentences = value.ContextSentences, SemanticWaitMilliseconds = value.SemanticWaitMilliseconds,
        EnableContextAwareTranslation = value.EnableContextAwareTranslation
    };
}

public sealed record QualitySample
{
    public string Id { get; init; } = "";
    public string[] Tags { get; init; } = [];
    public string SourceLanguage { get; init; } = "en";
    public string TargetLanguage { get; init; } = "zh";
    public Provenance Provenance { get; init; } = new();
    public AudioMetadata? Audio { get; init; }
    public ProviderIdentity? AsrProvider { get; init; }
    public AsrPolicy? AsrConfiguration { get; init; }
    public string? ReferenceTranscript { get; init; }
    public string? ObservedTranscript { get; init; }
    public string? ReferenceTranslation { get; init; }
    public SentenceConfiguration SentenceConfiguration { get; init; } = new();
    public bool SupportsContextReset { get; init; } = true;
    public List<SentenceEvent> SentenceEvents { get; init; } = [];
    public List<AsrBatch> AsrBatches { get; init; } = [];
    public BoundaryAnnotations? Boundaries { get; init; }
    public List<TermRule> Terms { get; init; } = [];
    public List<TranslationObservation> Translations { get; init; } = [];
    public List<PairwiseReview> Reviews { get; init; } = [];
    public MonotonicClock? Clock { get; init; }
    public List<TimingObservation> Timings { get; init; } = [];
    public List<VisibleFrame> VisibleFrames { get; init; } = [];
    public List<SegmentTelemetryRecord> Telemetry { get; init; } = [];
    public RecordedEnvironment? RecordedEnvironment { get; init; }
}

public sealed record SentenceEvent
{
    public string Text { get; init; } = "";
    public double AudioEndMs { get; init; }
    public double TrailingSilenceMs { get; init; }
    public bool NativeEndpoint { get; init; }
    public bool InputFinished { get; init; }
    public Dictionary<int, double>? WordStartsMs { get; init; }
}

public sealed record AsrBatch
{
    public double ObservedAudioMs { get; init; }
    public List<RecordedAsrResult> Results { get; init; } = [];
}

public sealed record RecordedAsrResult(string SegmentId, int Revision, string Text, bool IsFinal,
    double AudioStartMs, double AudioEndMs, bool IsDeleted = false);

public sealed record BoundaryAnnotations
{
    public string Reviewer { get; init; } = "";
    public bool Complete { get; init; }
    public List<BoundaryRange> Acceptable { get; init; } = [];
    public List<BoundaryRange>? Premature { get; init; }
}
public sealed record BoundaryRange(int MinAfterWord, int MaxAfterWord, double? AudioEndMs = null);
public sealed record TermRule(string Source, string[] AllowedTargets);
public sealed record ErrorAnnotation(string Kind, bool Flagged, string Reviewer, string? Note = null);
public sealed record Usage(long? InputTokens = null, long? OutputTokens = null, long? BilledCharacters = null,
    decimal? Amount = null, string? Currency = null);

public sealed record TranslationObservation
{
    public string Id { get; init; } = "";
    public string StrategyId { get; init; } = "";
    public string SourceLanguage { get; init; } = "en";
    public string TargetLanguage { get; init; } = "zh";
    public EvidenceKind Evidence { get; init; } = EvidenceKind.Synthetic;
    public ProviderIdentity Provider { get; init; } = new();
    public TranslationPolicy? Configuration { get; init; }
    public string Source { get; init; } = "";
    public string? Reference { get; init; }
    public string? Actual { get; init; }
    public string[] Context { get; init; } = [];
    public string? Lookahead { get; init; }
    public ObservationOutcome Outcome { get; init; } = ObservationOutcome.NotRun;
    public double? RequestElapsedMs { get; init; }
    public Usage? Usage { get; init; }
    public List<ErrorAnnotation> HumanErrors { get; init; } = [];
}

public sealed record PairwiseReview(string PairId, string AObservationId, string BObservationId,
    PairwiseChoice? Choice = null, string? Reviewer = null, string? Note = null);
public sealed record MonotonicClock(string Id, long Frequency, long? AudioStartCapturedTicks);
public sealed record TimingObservation
{
    public string ClockId { get; init; } = "";
    public string SegmentId { get; init; } = "";
    public int Revision { get; init; }
    public bool IsFinal { get; init; }
    public long? AudioEndCapturedTicks { get; init; }
    public long? SourceVisibleTicks { get; init; }
    public long? TranslationVisibleTicks { get; init; }
    public long? SourceFinalTicks { get; init; }
    public long? TranslationFinalTicks { get; init; }
    public long? TranslationQueuedTicks { get; init; }
    public long? ProviderStartedTicks { get; init; }
    public long? ProviderCompletedTicks { get; init; }
}
public sealed record VisibleFrame(long SessionId, string ViewId, string Source, string Translation);
public sealed record RecordedEnvironment(string? Os, string? Runtime, string? CpuModel,
    int? LogicalProcessors, long? MemoryBytes, string? CodeRevision);

public sealed record Metric(double? Value, string Unit, string Status, string? Reason = null)
{
    public static Metric Missing(string reason) => new(null, "ms", "N/A", reason);
}
public sealed record Distribution(int Count, double? Median, double? P95, string Status);
public sealed record EditScore(int ReferenceUnits, int HypothesisUnits, int Substitutions, int Deletions,
    int Insertions, double? Rate);
public sealed record TextScore(string Normalization, string Reference, string Hypothesis,
    string NormalizedReference, string NormalizedHypothesis, EditScore Wer, EditScore Cer);
public sealed record Submission(int EventIndex, string Boundary, double ObservedAudioMs, RecordedAsrResult Result);
public sealed record BoundaryFinding(string SegmentId, int AfterWord, double AudioEndMs,
    double? AudioDeviationMs, bool? Unreasonable, bool? Premature);
public sealed record SegmentationScore(int SegmentCount, int FinalSubmissionCount, int? UnreasonableCount,
    int? PrematureCount, string AnnotationStatus, BoundaryFinding[] Boundaries,
    int? InsertedWords, int? DeletedWords, string TextComparisonBasis);
public sealed record ReplayResult(string SampleId, EvidenceKind Evidence, string ExecutionMode,
    RecordedAsrResult[] FinalSegments, Submission[] Submissions, TextScore? Asr,
    SegmentationScore Segmentation, int SourceProjectionRevisions)
{
    public string AsrStatus => Asr is null ? "Not measured: reference or observed transcript missing" :
        Evidence == EvidenceKind.Synthetic ? "Synthetic text comparison; not real ASR accuracy" :
        "Computed from imported reference/hypothesis; recording provenance not independently verified";
}
public sealed record TermFinding(string ObservationId, string SourceTerm, string[] MatchedTargets,
    bool? Missing, string Status);
public sealed record TermDrift(string StrategyId, string SourceTerm, string[] Variants);
public sealed record TranslationScore(TranslationObservation[] Observations, TermFinding[] Terms,
    TermDrift[] Drift, PairwiseReview[] Reviews, string QualityStatus);
public sealed record TimingScore(Metric FirstSource, Metric FirstTranslation, Distribution FinalSource,
    Distribution FinalTranslation, Distribution TranslationQueue, Distribution ProviderService,
    int? VisibleSourceRevisions, int? VisibleTranslationRevisions, string Evidence);
public sealed record TelemetryScore(int Count, int Failed, int Cancelled, int CacheHits,
    Distribution AudioQueue, Distribution AsrService, Distribution MtService);

public sealed record SampleResult(QualitySample Input, ReplayResult Replay, TranslationScore Translation,
    TimingScore Timing, TelemetryScore Telemetry);
public sealed record ResourceMetrics(double ElapsedMs, double CpuMs, double CpuPercentMachineCapacity,
    long InitialWorkingSetBytes, long FinalWorkingSetBytes, long MaxObservedWorkingSetBytes,
    string Scope = "Evaluation harness only; not antiDBT UI/ASR/API resource usage");
public sealed record RunEnvironment(string Os, string Runtime, string Architecture, int LogicalProcessors,
    string? CpuModel, string CodeRevision);
public sealed record BenchmarkRun(int SchemaVersion, string CorpusId, string ExecutionMode, string EvaluatedUtc,
    RunEnvironment Environment, string InputSha256, string DeterministicResultsSha256,
    ResourceMetrics? Resources, SampleResult[] Results)
{
    public string ResourceStatus => Resources is null ? "N/A: process counters unavailable" : "Measured: evaluation harness only";
    public string DeterministicDigestScope => "Canonical ReplayResult[] only; raw input, translation, clocks, telemetry and runtime/resources excluded; InputSha256 covers complete original input";
}
public sealed record BlindItem(string PairId, string Source, string? Reference, string A, string B,
    PairwiseChoice? Choice = null, string? Reviewer = null, string? Note = null);
public sealed record BlindKey(string PairId, string AObservationId, string BObservationId);
