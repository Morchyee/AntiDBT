using AntiDbt.Core;
using AntiDbt.Quality;
using System.Text.Json;

int failures = 0, count = 0;
void Check(bool condition, string reason) { if (!condition) throw new Exception(reason); }
void Test(string name, Action body)
{
    count++;
    try { body(); Console.WriteLine($"PASS {name}"); }
    catch (Exception e) { failures++; Console.WriteLine($"FAIL {name}: {e.GetType().Name}: {e.Message}"); }
}
void Throws(Action body)
{
    try { body(); } catch (InvalidDataException) { return; }
    throw new Exception("expected InvalidDataException");
}
QualitySample Sentence(string id, params SentenceEvent[] events) => new() { Id = id, SentenceEvents = [.. events] };
SentenceEvent Event(string text, double end, double silence = 0, bool eof = false, bool endpoint = false) =>
    new() { Text = text, AudioEndMs = end, TrailingSilenceMs = silence, InputFinished = eof, NativeEndpoint = endpoint };

Test("WER substitution, deletion and insertion are explicit", () =>
{
    var s = TextMetrics.Score("we do not pay 15 dollars", "we do now pay 50 dollars today");
    Check(s.Wer.Substitutions == 2 && s.Wer.Insertions == 1 && s.Wer.Deletions == 0 && s.Wer.Rate == 3d / 6, "wrong edit counts");
    Check(TextMetrics.Score("alpha beta", "beta").Wer.Deletions == 1, "deletion missing");
});
Test("normalization preserves negation, signed decimal, time, percent and currency", () =>
{
    var w = TextMetrics.Words("DON’T pay $15.50 at 12:30, -5%!");
    Check(w.SequenceEqual(new[] { "don't", "pay", "$", "15.50", "at", "12:30", "-5%" }), "normalization changed critical values");
    Check(TextMetrics.Score("not 3.5", "35").Wer.Rate > 0, "critical text discarded");
});
Test("empty reference has null rate and still counts insertions", () =>
{
    var s = TextMetrics.Score("", "hello");
    Check(s.Wer.Rate is null && s.Wer.Insertions == 1 && s.Cer.Rate is null, "empty denominator fabricated score");
});
Test("CER uses Unicode scalars and canonical normalization", () =>
{
    Check(TextMetrics.Score("café", "cafe\u0301").Cer.Rate == 0, "Unicode normalization failed");
    Check(TextMetrics.Score("你好", "你们好").Cer.Insertions == 1, "CER insertions wrong");
});
Test("empty hypothesis is deletion rather than unmeasured", () => Check(TextMetrics.Score("not 15", "").Wer.Deletions == 2, "empty output not scored"));
Test("replay IDs are canonical and output deterministic", () =>
{
    var s = Sentence("deterministic", Event("alpha beta", 1000), Event("alpha beta", 1500, 500), Event("gamma", 2000, eof: true));
    var a = ReplayEvaluator.Evaluate(s); var b = ReplayEvaluator.Evaluate(s);
    Check(JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b), "random IDs/time leaked into replay");
    Check(a.FinalSegments.Length == 2 && a.FinalSegments[0].SegmentId == "s1", "canonical segments missing");
});
Test("missing annotation never claims semantic correctness", () =>
{
    var r = ReplayEvaluator.Evaluate(Sentence("unknown", Event("because", 1000), Event("because", 1500, 500)));
    Check(r.Segmentation.PrematureCount is null && r.Segmentation.UnreasonableCount is null && r.Asr is null, "unknown became zero-error");
});
Test("manual boundary labels flag short-pause premature cut", () =>
{
    var s = Sentence("premature", Event("because", 1000), Event("because", 1500, 500), Event("we agree", 2000, eof: true)) with
    {
        ReferenceTranscript = "because we agree",
        Boundaries = new() { Reviewer = "fixture-author (synthetic)", Complete = true, Acceptable = [], Premature = [new(1, 1)] }
    };
    var r = ReplayEvaluator.Evaluate(s);
    Check(r.Segmentation.PrematureCount == 1 && r.Segmentation.UnreasonableCount == 1, "annotated cut not counted");
});
Test("transcript mismatch does not misalign reference boundaries", () =>
{
    var s = Sentence("mismatch", Event("wrong words", 1000, eof: true)) with
    { ReferenceTranscript = "right words", Boundaries = new() { Reviewer = "fixture", Complete = true } };
    var r = ReplayEvaluator.Evaluate(s);
    Check(r.Asr!.Wer.Substitutions == 1 && r.Segmentation.UnreasonableCount is null, "ASR error conflated with boundary error");
});
Test("word timestamp deviation and final audio commit position are separate", () =>
{
    var s = Sentence("time", Event("alpha", 1000, eof: true), Event("beta", 2000, eof: true)) with
    { ReferenceTranscript = "alpha beta", Boundaries = new() { Reviewer = "fixture", Complete = true, Acceptable = [new(1, 1, 900)] } };
    var r = ReplayEvaluator.Evaluate(s);
    Check(r.Segmentation.Boundaries.Single().AudioDeviationMs == 100 && r.Submissions[0].ObservedAudioMs == 1000, "time bases conflated");
});
Test("stable-prefix edits replace rather than append words", () =>
{
    var s = Sentence("edits", Event("we pay", 1000), Event("we do not pay", 1100), Event("we do not pay", 1600, 500)) with { ReferenceTranscript = "we do not pay" };
    var r = ReplayEvaluator.Evaluate(s);
    Check(r.Asr!.Wer.Rate == 0 && r.SourceProjectionRevisions == 1, "partial revision reconstruction failed");
});
Test("EOF and native endpoint preserve production precedence", () =>
{
    Check(ReplayEvaluator.Evaluate(Sentence("native", Event("alpha", 1000, endpoint: true))).Submissions.Single().Boundary == "native-endpoint", "native endpoint missing");
    Check(ReplayEvaluator.Evaluate(Sentence("eof", Event("alpha", 9000, eof: true, endpoint: true))).Submissions.Single().Boundary == "input-finished", "EOF precedence changed");
});
Test("maximum duration and continuous text keep every token", () =>
{
    var events = new List<SentenceEvent>(); string native = "";
    // No context reset: the manager subtracts its committed prefix from cumulative text.
    for (int i = 1; i <= 300; i++) { native += $" word{i}"; events.Add(Event(native, i * 100)); }
    events.Add(Event(native, 30100, eof: true));
    var r = ReplayEvaluator.Evaluate(new() { Id = "continuous", SupportsContextReset = false, SentenceEvents = events, ReferenceTranscript = native });
    Check(r.Asr!.Wer.Rate == 0 && r.FinalSegments.Length >= 4, "continuous tokens dropped/duplicated");
    Check(ReplayEvaluator.Evaluate(Sentence("maximum", Event("singleword", 9000))).Submissions.Single().Boundary == "maximum-duration", "max duration not tested");
});
Test("higher cloud Final revision replaces local Final", () =>
{
    var s = new QualitySample { Id = "cloud", ReferenceTranscript = "correct final", AsrBatches =
    [new() { ObservedAudioMs = 1000, Results = [new("a", 1, "wrong final", true, 0, 1000)] },
     new() { ObservedAudioMs = 1200, Results = [new("a", 2, "correct final", true, 0, 1000)] }] };
    var r = ReplayEvaluator.Evaluate(s);
    Check(r.FinalSegments.Length == 1 && r.Asr!.Wer.Rate == 0 && r.Submissions.Length == 2, "cloud final appended");
});
Test("invalid or ambiguous replay inputs fail closed", () =>
{
    Throws(() => ReplayEvaluator.Evaluate(Sentence("backward", Event("a", 2000), Event("b", 1000))));
    Throws(() => ReplayEvaluator.Evaluate(Sentence("mixed", Event("a", 1000)) with { AsrBatches = [new() { Results = [new("a", 1, "a", true, 0, 1)] }] }));
});
Test("missing translation is not a quality score", () =>
{
    var r = TranslationEvaluation.Evaluate(new() { Id = "missing" });
    Check(r.QualityStatus == "Not measured", "missing quality fabricated");
});
TranslationObservation Translation(string id, string actual) => new() { Id = id, StrategyId = "strategy", Source = "OpenAI is ready", Actual = actual, Outcome = ObservationOutcome.Success };
Test("term checks flag missing terms and variant drift, not semantic accuracy", () =>
{
    var s = new QualitySample { Id = "terms", Terms = [new("OpenAI", ["欧艾", "开放人工智能"])],
        Translations = [Translation("one", "欧艾已就绪"), Translation("two", "开放人工智能已就绪"), Translation("three", "公司已就绪")] };
    var r = TranslationEvaluation.Evaluate(s);
    Check(r.Terms.Count(x => x.Missing == true) == 1 && r.Drift.Length == 1 && r.QualityStatus.Contains("human", StringComparison.OrdinalIgnoreCase), "term heuristic treated as accuracy");
});
Test("blind export separates provider identity from reviewer content", () =>
{
    var s = new QualitySample { Id = "blind", Translations = [Translation("provider-secret-A", "甲"), Translation("provider-secret-B", "乙")] };
    var (items, keys) = TranslationEvaluation.Blind(s);
    Check(items.Length == 1 && keys.Length == 1 && !JsonSerializer.Serialize(items).Contains("provider-secret"), "blind export leaks identity");
    Check(JsonSerializer.Serialize(TranslationEvaluation.Blind(s).Items) == JsonSerializer.Serialize(items), "blind assignment nondeterministic");
});
Test("missing clock never estimates wall latency from audio positions", () =>
{
    var r = TimingMetrics.Evaluate(Sentence("audio-only", Event("hello", 1000, eof: true)));
    Check(r.FirstSource.Value is null && r.FinalSource.Count == 0 && r.VisibleSourceRevisions is null, "audio time became runtime metric");
});
Test("same-domain monotonic timestamps measure separate timing stages", () =>
{
    var s = new QualitySample { Id = "ticks", Clock = new("clock-1", 1000, 100), Timings = [new()
    { ClockId = "clock-1", SegmentId = "a", Revision = 1, IsFinal = true, AudioEndCapturedTicks = 500,
      SourceVisibleTicks = 150, TranslationVisibleTicks = 350, SourceFinalTicks = 650, TranslationFinalTicks = 900,
      TranslationQueuedTicks = 600, ProviderStartedTicks = 700, ProviderCompletedTicks = 850 }] };
    var r = TimingMetrics.Evaluate(s);
    Check(r.FirstSource.Value == 50 && r.FirstTranslation.Value == 250 && r.FinalSource.Median == 150 && r.FinalTranslation.Median == 400 && r.TranslationQueue.Median == 100 && r.ProviderService.Median == 150, "timing stage endpoints wrong");
});
Test("foreign and reversed monotonic clocks are N/A", () =>
{
    var s = new QualitySample { Id = "foreign", Clock = new("one", 1000, 100), Timings = [new() { ClockId = "two", SourceVisibleTicks = 500 }] };
    Check(TimingMetrics.Evaluate(s).FirstSource.Value is null, "cross-clock subtraction allowed");
    s = s with { Timings = [new() { ClockId = "one", SourceVisibleTicks = 50 }] };
    Check(TimingMetrics.Evaluate(s).FirstSource.Value is null, "negative latency hidden as zero");
});
Test("visible revisions exclude initial appearance and session switches", () =>
{
    var r = TimingMetrics.Evaluate(new() { Id = "frames", VisibleFrames = [new(1,"main","a",""), new(1,"main","ab","甲"), new(1,"main","ab","乙"), new(2,"main","new","")] });
    Check(r.VisibleSourceRevisions == 1 && r.VisibleTranslationRevisions == 1, "revision counts wrong");
});
Test("Core telemetry audio queue is never called MT queue", () =>
{
    var r = TimingMetrics.Import([new() { QueueWaitMs = 17, MtServiceMs = 20, Outcome = TelemetryOutcome.Success }, new() { MtServiceMs = 0, Outcome = TelemetryOutcome.CacheHit }]);
    Check(r.AudioQueue.Median == 17 && r.MtService.Count == 1 && r.CacheHits == 1, "telemetry imported misleading cache/queue values");
    Check(TimingMetrics.Summarize([]).Median is null, "empty distribution became zero");
});
Test("duplicate recorded Final does not become another accepted submission", () =>
{
    var result = new RecordedAsrResult("a", 1, "hello", true, 0, 1000);
    var r = ReplayEvaluator.Evaluate(new() { Id = "duplicate", AsrBatches =
        [new() { ObservedAudioMs = 1000, Results = [result] }, new() { ObservedAudioMs = 1001, Results = [result] }] });
    Check(r.Submissions.Length == 1, "rejected duplicate counted as accepted Final");
});
Test("strict JSON rejects unknown credential fields at any depth", () =>
{
    bool rejected = false;
    try { BenchmarkJson.Parse("""{"schemaVersion":1,"id":"unsafe","samples":[{"id":"a","translations":[{"id":"x","configuration":{"apiKey":"do-not-save"}}]}]}"""); }
    catch (JsonException) { rejected = true; }
    Check(rejected, "credential property accepted");
});
Test("corpus roundtrip and result digest exclude run metadata/resources", () =>
{
    var corpus = new Corpus { Id = "roundtrip", Samples = [Sentence("sample", Event("hello", 1000, eof: true))] };
    var restored = BenchmarkJson.Parse(BenchmarkJson.Serialize(corpus));
    var a = BenchmarkRunner.Run(restored, "test-hash", "test-rev"); var b = BenchmarkRunner.Run(restored, "test-hash", "test-rev");
    Check(a.DeterministicResultsSha256 == b.DeterministicResultsSha256 && a.Results.Length == 1 && a.Resources is { } res && res.Scope.Contains("harness"), "replay digest or resource scope wrong");
    Check(a.Results[0].Replay.Asr is null && a.Results[0].Translation.QualityStatus == "Not measured", "roundtrip invented scores");
});
Test("recorded audio needs provenance/consent and template stays unmeasured", () =>
{
    Throws(() => BenchmarkJson.Parse("""{"schemaVersion":1,"id":"bad","samples":[{"id":"a","provenance":{"kind":"recordedAudio"}}]}"""));
    var c = BenchmarkJson.Parse("""{"schemaVersion":1,"id":"template","samples":[{"id":"todo"}]}""");
    Check(BenchmarkRunner.Run(c,"hash").Results[0].Replay.Asr is null, "empty template measured");
});
Test("save creates a new file and refuses overwrite", () =>
{
    string directory = Path.Combine(Path.GetTempPath(), "antidbt-quality-" + Guid.NewGuid().ToString("N"));
    string path = Path.Combine(directory, "run.json");
    try
    {
        BenchmarkJson.WriteNew(path, new { marker = "first" }); bool rejected = false;
        try { BenchmarkJson.WriteNew(path, new { marker = "second" }); } catch (IOException) { rejected = true; }
        Check(rejected && File.ReadAllText(path).Contains("first"), "existing report overwritten");
    }
    finally { if (File.Exists(path)) File.Delete(path); if (Directory.Exists(directory)) Directory.Delete(directory); }
});
Test("Provider observer denies execution by default before calling inner", () =>
{
    int calls = 0; var provider = new DelegateProvider((_, _) => { calls++; return Task.FromResult("模拟"); });
    var observer = new ProviderObserver(provider, new() { Id = "fake" }, new(), "test", EvidenceKind.Synthetic);
    bool denied = false;
    try { observer.TranslateAsync(new(1,"a",1,"hello","en","zh",[]),default).GetAwaiter().GetResult(); }
    catch (InvalidOperationException) { denied = true; }
    Check(denied && calls == 0, "default execution was not denied");
});
Test("Provider observer captures immutable input without secret configuration", () =>
{
    var config = new TranslationConfiguration { ApiKey = "fake-key-never-export", Endpoint = "https://example.invalid/?secret=never-export" };
    var observer = new ProviderObserver(new DelegateProvider((_, _) => Task.FromResult("模拟译文")), new() { Id = "mock" },
        TranslationPolicy.From(config), "baseline", EvidenceKind.Synthetic, allowExecution: true);
    var context = new[] { "before" };
    observer.TranslateAsync(new(1,"a",1,"hello","en","zh",context),default).GetAwaiter().GetResult(); context[0] = "after";
    var snapshot = observer.Snapshot(); string json = BenchmarkJson.Serialize(snapshot);
    Check(snapshot.Single().Observation.Context.Single() == "before" && !json.Contains("never-export") && snapshot[0].Observation.Usage is null, "observer leaked credentials/guessed cost");
});
Test("Provider failure stores no exception message or fabricated actual translation", () =>
{
    var observer = new ProviderObserver(new DelegateProvider((_, _) => throw new IOException("secret-in-exception")), new() { Id = "mock" }, new(), "baseline", EvidenceKind.Synthetic, true);
    try { observer.TranslateAsync(new(1,"a",1,"hello","en","zh",[]),default).GetAwaiter().GetResult(); } catch (IOException) { }
    var call = observer.Snapshot().Single().Observation;
    Check(call.Outcome == ObservationOutcome.Failed && call.Actual is null && !BenchmarkJson.Serialize(observer.Snapshot()).Contains("secret-in-exception"), "exception leaked or failure hidden");
});
Test("existing scheduler integrates with observer and Core telemetry using synthetic provider only", () =>
{
    async Task Run()
    {
        var store = new SubtitleStore(); var session = store.BeginSession(); var telemetry = new PipelineTelemetryCollector();
        var observer = new ProviderObserver(new DelegateProvider((_, _) => Task.FromResult("模拟译文")), new() { Id = "mock" }, new(), "contract", EvidenceKind.Synthetic, true);
        await using var scheduler = new TranslationScheduler(store, observer, new() { DebounceMilliseconds = 0 }, "zh", telemetry);
        scheduler.Schedule(store.ApplySource(session, new("a",1,"Hello.",true,TimeSpan.Zero,TimeSpan.FromSeconds(1),"en"))!);
        await scheduler.FlushAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
        Check(observer.Snapshot().Count == 1 && telemetry.Snapshot().Count == 1 && store.Snapshot().Single().TranslationText == "模拟译文", "integration failed");
    }
    Run().GetAwaiter().GetResult();
});
Test("invalid costs, unsigned reviews and unsupported schema cannot pass", () =>
{
    Throws(() => TranslationEvaluation.Evaluate(new() { Id = "cost", Translations = [Translation("a","甲") with { Usage = new(InputTokens: -1) }] }));
    Throws(() => TranslationEvaluation.Evaluate(new() { Id = "review", Translations = [Translation("a","甲"),Translation("b","乙")], Reviews = [new("pair","a","b",PairwiseChoice.ABetter)] }));
    Throws(() => BenchmarkJson.Parse("""{"schemaVersion":2,"id":"future","samples":[]}"""));
});
Test("leading decimals, currency signs, Unicode minus and spaced percent cannot disappear", () =>
{
    foreach (var (reference, wrong) in new[] { ("-$15", "$15"), (".5", "5"), ("−5", "5"), ("5 %", "5"), ("≥5", "5") })
    {
        var score = TextMetrics.Score(reference, wrong);
        Check(score.Wer.Rate > 0 && score.Cer.Rate > 0, "critical numeric notation disappeared");
    }
});
Test("duplicate IDs inside an atomic ASR batch are rejected explicitly", () =>
{
    var row = new RecordedAsrResult("same",1,"hello",true,0,1);
    foreach (var second in new[] { row, row with { Revision = 2, Text = "corrected" } })
        Throws(() => ReplayEvaluator.Evaluate(new() { Id = "duplicate-batch", AsrBatches = [new() { ObservedAudioMs = 1, Results = [row, second] }] }));
});
Test("Store history capacity cannot silently truncate a corpus clip", () =>
{
    var batches = Enumerable.Range(0,10001).Select(i => new AsrBatch { ObservedAudioMs = 1, Results = [new(i.ToString(),1,"word",true,0,1)] }).ToList();
    Throws(() => ReplayEvaluator.Evaluate(new() { Id = "too-large", AsrBatches = batches }));
});
Test("semantic replay digest ignores raw source IDs and absolute clock origins", () =>
{
    QualitySample Make(string id, string clock, long origin) => new()
    {
        Id = "equivalent", AsrBatches = [new() { ObservedAudioMs = 1000, Results = [new(id,1,"hello",true,0,1000)] }],
        Clock = new(clock,1000,origin), Timings = [new() { ClockId = clock, SegmentId = id, SourceVisibleTicks = origin + 100 }]
    };
    var a = BenchmarkRunner.Run(new() { Id="a", Samples=[Make("random-A","clock-A",1000)] },"a");
    var b = BenchmarkRunner.Run(new() { Id="b", Samples=[Make("random-B","clock-B",2000)] },"b");
    Check(a.DeterministicResultsSha256 == b.DeterministicResultsSha256, "raw IDs/clocks entered result digest");
});
Test("observer keeps language pair and segment identity for joining timestamps", () =>
{
    var observer = new ProviderObserver(new DelegateProvider((_, _) => Task.FromResult("Hallo")), new() { Id="mock" }, new(),"test",EvidenceKind.Synthetic,true);
    observer.TranslateAsync(new(7,"original",3,"hello","en","de",[]),default).GetAwaiter().GetResult();
    var call = observer.Snapshot().Single();
    Check(call.SessionId == 7 && call.SegmentId == "original" && call.Revision == 3 && call.Observation.TargetLanguage == "de", "request identity/language lost");
});
Console.WriteLine($"{count - failures}/{count} passed; {failures} failed");
return failures == 0 ? 0 : 1;

sealed class DelegateProvider(Func<TranslationRequest,CancellationToken,Task<string>> run) : ITranslationProvider
{
    public Task<string> TranslateAsync(TranslationRequest request, CancellationToken token) => run(request, token);
}
