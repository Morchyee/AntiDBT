using AntiDbt.Core;
using System.Collections.Concurrent;

static class PolicyTests
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);
    static void Check(bool ok, string error)
    {
        if (!ok) throw new Exception(error);
    }

    static CaptionSegment Add(SubtitleStore store, int index, string text, bool final = true, int revision = 1) =>
        store.ApplySource(store.CurrentSession, new(index.ToString(), revision, text, final,
            TimeSpan.FromSeconds(index), TimeSpan.FromSeconds(index + 1), "en"))!;

    public static async Task TimeoutAsync()
    {
        var store = new SubtitleStore();
        store.BeginSession();
        var telemetry = new PipelineTelemetryCollector();
        var provider = new BarrierTranslator(async (_, token) => { await Task.Delay(System.Threading.Timeout.Infinite, token); return ""; });
        await using var q = new TranslationScheduler(store, provider, new() { TimeoutSeconds = 1 }, "zh", telemetry);
        q.Schedule(Add(store, 0, "test."));
        await q.FlushAsync(default).WaitAsync(Limit);
        Check(telemetry.Snapshot().Single() is { Outcome: TelemetryOutcome.Failed, ErrorKind: "Timeout" } &&
            store.Snapshot().Single().TranslationError?.Contains("超时") == true, "wrong timeout outcome");
    }

    public static async Task SharedAsync()
    {
        var store = new SubtitleStore();
        store.BeginSession();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new BarrierTranslator(async (_, token) =>
        {
            entered.TrySetResult();
            await released.Task.WaitAsync(token);
            return "可以";
        });
        await using var q = new TranslationScheduler(store, provider, new() { Provider = "BaiduTranslate" }, "zh");
        var first = Add(store, 0, "we can");
        q.Schedule(first);
        q.Schedule(first);
        q.Schedule(Add(store, 1, "we can"));
        await entered.Task.WaitAsync(TimeSpan.FromMilliseconds(300));
        released.TrySetResult();
        await q.FlushAsync(default).WaitAsync(Limit);
        Check(q.Metrics.TotalRequests == 1 && store.Snapshot().All(x => x.TranslationText == "可以"), "duplicate dispatch or lost subscriber");
    }

    public static async Task ModesAsync()
    {
        foreach (var mode in Enum.GetValues<TranslationMode>())
        {
            var store = new SubtitleStore();
            store.BeginSession();
            var requests = new ConcurrentQueue<TranslationRequest>();
            var provider = new BarrierTranslator((r, _) => { requests.Enqueue(r); return Task.FromResult("译:" + r.Text); });
            await using var q = new TranslationScheduler(store, provider, new()
            {
                Provider = "DeepL", Mode = mode, DebounceMilliseconds = 0, EnableContextualRevision = false,
                Glossary = [new("Paris", "巴黎")], GlossaryCharacterBudget = 2,
                ContextCharacterBudget = 48, ContextSentences = 1
            }, "zh");
            q.Schedule(Add(store, 0, "partial", false));
            await q.FlushAsync(default);
            Check(requests.Count == (mode == TranslationMode.Economy ? 0 : 1), "partial policy");
            q.Schedule(Add(store, 1, "Paris."));
            await q.FlushAsync(default);
            q.Schedule(Add(store, 2, "Unrelated."));
            await q.FlushAsync(default);
            q.Schedule(Add(store, 3, "Paris again."));
            await q.FlushAsync(default);
            var last = requests.Last();
            Check(last.Glossary.Count == 0 && last.Context.Sum(c => c.Length) <= 48, "budget exceeded");
            if (mode == TranslationMode.Stable)
                Check(last.Context.Single().Contains("译:Paris.") && last.ContextSnapshot?.Items.Single().Text == last.Context.Single(),
                    "relevant bilingual pair did not reach provider");
            else Check(last.Context.Count == 0 && q.Memory.PairCount == 0, "memory enabled in low-cost mode");
        }
    }

    public static async Task DiagnosticsAsync()
    {
        string path = Path.GetFullPath($"artifacts/private-{Guid.NewGuid():N}.jsonl");
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CaptionDiagnostics.BeforeWriteAsync = () => { blocked.TrySetResult(); return release.Task; };
        CaptionDiagnostics.EnableFile(path);
        const string secret = "PRIVATE_SUBTITLE";
        try
        {
            CaptionDiagnostics.Record("test", "blocked", sourceText: secret);
            await blocked.Task.WaitAsync(Limit);
            long drops = CaptionDiagnostics.Dropped;
            await Task.Run(() =>
            {
                for (int i = 0; i < 1100; i++)
                    CaptionDiagnostics.Record("test", "private", sourceText: secret, translationText: secret,
                        context: secret, detail: secret, lookahead: secret);
            }).WaitAsync(Limit);
            Check(CaptionDiagnostics.Dropped > drops, "backpressure was invisible");
        }
        finally
        {
            CaptionDiagnostics.DisableFile();
            CaptionDiagnostics.BeforeWriteAsync = null;
            release.TrySetResult();
            await CaptionDiagnostics.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        var file = await File.ReadAllTextAsync(path);
        Check(file.Contains("blocked") && !file.Contains(secret) &&
            !System.Text.Json.JsonSerializer.Serialize(CaptionDiagnostics.Snapshot()).Contains(secret), "trace leaked content");
    }

    public static void Projection()
    {
        var store = new SubtitleStore(150);
        store.BeginSession();
        var cache = new SubtitleRenderCache();
        void Compare()
        {
            cache.Refresh(store);
            var rows = store.Snapshot();
            Check(cache.Paragraphs.SequenceEqual(SubtitleProjection.Expanded(rows, store.CurrentSession)) &&
                cache.Compact.Equals(SubtitleProjection.Compact(rows, store.CurrentSession)), "incremental projection diverged");
        }
        for (int i = 0; i < 180; i++) { Add(store, i, "An example sentence.", false); Compare(); }
        Add(store, 103, "corrected.", true, 2);
        Compare();
        store.ApplySource(store.CurrentSession, new("90", 2, "", false, default, default, IsDeleted: true));
        Compare();
        store.BeginSession(false);
        Compare();
        store.Clear();
        Compare();
    }
}
