using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AntiDbt.Core;

var observations = new SortedDictionary<string, object>();
var failures = new List<string>();
async Task Scenario(string name, Func<Task<object>> body)
{
    try { observations[name] = await body(); }
    catch (Exception e) { failures.Add(name + ": " + e); }
}
void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
TaskCompletionSource<string> Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
async Task Until(Func<bool> predicate)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    while (!predicate()) { timeout.Token.ThrowIfCancellationRequested(); await Task.Yield(); }
}
TranslationConfiguration Config(int debounce = 0, int timeout = 10)
{
    var config = new TranslationConfiguration { Provider = "DeepL", DebounceMilliseconds = debounce,
        TimeoutSeconds = timeout, ContextSentences = 4, EnableContextAwareTranslation = false };
    foreach (string flag in new[] { "EnableContextualRevision", "EnableSessionMemory" })
        typeof(TranslationConfiguration).GetProperty(flag)?.SetValue(config, false);
    return config;
}
AsrResult Source(string id, string text, int second = 0, int revision = 1, bool final = true)
    => new(id, revision, text, final, TimeSpan.FromSeconds(second), TimeSpan.FromSeconds(second + 1), "en");
Task Flush(TranslationScheduler scheduler) => scheduler.FlushAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
object Rows(SubtitleStore store) => store.Snapshot().Select(x => new {
    x.SessionId, x.SegmentId, x.Revision, x.SourceText, x.TranslationText, x.TranslationError,
    x.ProvisionalTranslationText, x.LastVisibleTranslation, x.TranslationRevision, x.IsFinal,
    start = x.TranscriptStart.TotalSeconds, x.DisplayTranslation, grouped = x.TranslationDisplayGroup != null }).ToArray();
object Request(TranslationRequest request) => new { request.SessionId, request.SegmentId, request.Revision,
    request.Text, context = request.Context.ToArray(), request.Lookahead };

await Scenario("context-order-long-and-disabled-revision", async () => {
    var store = new SubtitleStore(); long session = store.BeginSession();
    store.ApplySource(session, Source("later", "future.", 20));
    store.ApplySource(session, Source("b", "same time B.", 2));
    store.ApplySource(session, Source("a", "same time A.", 2));
    store.ApplySource(session, Source("long", new string('x', 1300) + " tail.", 0));
    store.ApplySource(session, Source("partial", "not final", 3, final: false));
    var calls = new List<TranslationRequest>();
    await using var scheduler = new TranslationScheduler(store, new Provider((r, t) => { calls.Add(r); return Task.FromResult("T:" + r.Text); }), Config(debounce: 350), "zh");
    scheduler.Schedule(store.ApplySource(session, Source("target", "we are", 4))!); await Flush(scheduler);
    scheduler.Schedule(store.ApplySource(session, Source("next", "ready.", 5))!); await Flush(scheduler);
    Check(calls.Count == 2 && calls.All(r => r.Lookahead == null), "disabled features issued additional/lookahead request");
    Check(calls[0].Context[0].Length == 1306, "legacy long context was truncated");
    Check(calls[0].Context.SequenceEqual(new[] { new string('x', 1300) + " tail.", "same time A.", "same time B." }), "context ordering changed");
    var memory = scheduler.GetType().GetProperty("Memory")?.GetValue(scheduler);
    if (memory != null) Check(((IEnumerable)memory.GetType().GetProperty("Pairs")!.GetValue(memory)!).Cast<object>().Count() == 0, "memory enabled unexpectedly");
    int waitEvents = CaptionDiagnostics.Snapshot().Count(x => x.Event == "wait-for-lookahead");
    Check(waitEvents == 0, "disabled context mode entered semantic wait");
    return new { calls = calls.Select(Request).ToArray(), rows = Rows(store), memoryEmptyOrAbsent = true, waitEvents };
});

await Scenario("two-slots-final-priority", async () => {
    var store = new SubtitleStore(); long session = store.BeginSession();
    var gates = Enumerable.Range(0, 4).ToDictionary(i => "s" + i, _ => Gate());
    var calls = new ConcurrentQueue<string>(); int active = 0, maximum = 0;
    await using var scheduler = new TranslationScheduler(store, new Provider(async (r, t) => {
        int now = Interlocked.Increment(ref active); maximum = Math.Max(maximum, now); calls.Enqueue(r.SegmentId);
        try { return await gates[r.SegmentId].Task.WaitAsync(t); } finally { Interlocked.Decrement(ref active); }
    }), Config(), "zh");
    scheduler.Schedule(store.ApplySource(session, Source("s0", "first.", 0))!); await Until(() => calls.Count == 1);
    scheduler.Schedule(store.ApplySource(session, Source("s1", "second.", 1))!); await Until(() => calls.Count == 2);
    scheduler.Schedule(store.ApplySource(session, Source("s2", "interim", 2, final: false))!);
    var waiting = (ICollection)typeof(TranslationScheduler).GetField("waiting", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(scheduler)!;
    var sync = typeof(TranslationScheduler).GetField("sync", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(scheduler)!;
    int Waiting() { lock (sync) return waiting.Count; }
    await Until(() => Waiting() == 1);
    scheduler.Schedule(store.ApplySource(session, Source("s3", "final.", 3))!); await Until(() => Waiting() == 2);
    gates["s0"].SetResult("T0"); await Until(() => calls.Count == 3);
    Check(calls.ToArray()[2] == "s3", "queued Final did not precede Interim");
    gates["s3"].SetResult("T3"); await Until(() => calls.Count == 4);
    gates["s1"].SetResult("T1"); gates["s2"].SetResult("T2"); await Flush(scheduler);
    Check(maximum == 2, "physical concurrency mismatch");
    return new { calls = calls.ToArray(), maximum, rows = Rows(store) };
});

await Scenario("final-preempts-interim", async () => {
    var store = new SubtitleStore(); long session = store.BeginSession(); var entered = Signal(); var cancelled = Signal(); var late = Gate();
    var calls = new ConcurrentQueue<object>();
    await using var scheduler = new TranslationScheduler(store, new Provider((r, t) => {
        calls.Enqueue(Request(r));
        if (r.Revision == 1) { t.Register(() => cancelled.TrySetResult()); entered.SetResult(); return late.Task; }
        return Task.FromResult("FINAL");
    }), Config(), "zh");
    scheduler.Schedule(store.ApplySource(session, Source("same", "partial", revision: 1, final: false))!);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
    scheduler.Schedule(store.ApplySource(session, Source("same", "complete.", revision: 2))!);
    await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10)); late.SetResult("STALE"); await Flush(scheduler);
    Check(store.Snapshot().Single().TranslationText == "FINAL", "late interim won");
    return new { calls = calls.ToArray(), cancellationObserved = true, rows = Rows(store) };
});

await Scenario("cancel-segment-and-session-switch", async () => {
    var store = new SubtitleStore(); long session = store.BeginSession(); var entered = Signal(); var cancelled = Signal(); var late = Gate();
    var calls = new ConcurrentQueue<object>();
    await using var scheduler = new TranslationScheduler(store, new Provider((r, t) => {
        calls.Enqueue(Request(r));
        if (r.SessionId == session) { t.Register(() => cancelled.TrySetResult()); entered.TrySetResult(); return late.Task; }
        return Task.FromResult("NEW");
    }), Config(), "zh");
    scheduler.Schedule(store.ApplySource(session, Source("reuse", "old."))!); await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
    scheduler.CancelSegment(session, "reuse"); await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
    scheduler.CancelPending(); long next = store.BeginSession(clear: false);
    scheduler.Schedule(store.ApplySource(next, Source("reuse", "new."))!); late.SetResult("OLD"); await Flush(scheduler);
    Check(store.Snapshot().Single(x => x.SessionId == next).TranslationText == "NEW", "new session not translated");
    Check(store.Snapshot().Single(x => x.SessionId == session).TranslationText == "", "cancelled old request committed");
    return new { calls = calls.ToArray(), rows = Rows(store) };
});

await Scenario("clear-recreate-same-identity", async () => {
    var store = new SubtitleStore(); long session = store.BeginSession(); var entered = Signal(); var late = Gate(); int calls = 0;
    await using var scheduler = new TranslationScheduler(store, new Provider((r, t) => {
        if (Interlocked.Increment(ref calls) == 1) { entered.SetResult(); return late.Task; }
        return Task.FromResult("NEW");
    }), Config(), "zh");
    scheduler.Schedule(store.ApplySource(session, Source("reuse", "old."))!); await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
    store.Clear(); scheduler.Schedule(store.ApplySource(session, Source("reuse", "new."))!);
    late.SetResult("OLD"); await Flush(scheduler);
    return new { calls, rows = Rows(store) };
});

foreach (string kind in new[] { "generic", "empty", "authentication", "rate-limit", "timeout" })
await Scenario("error-" + kind, async () => {
    var store = new SubtitleStore(); long session = store.BeginSession(); var errors = new List<string>(); int calls = 0;
    await using var scheduler = new TranslationScheduler(store, new Provider(async (r, t) => {
        calls++;
        switch (kind) {
            case "generic": throw new IOException("private provider detail");
            case "empty": return " ";
            case "authentication": throw new ProviderException(ProviderErrorKind.Authentication, "controlled authentication");
            case "rate-limit": throw new ProviderException(ProviderErrorKind.RateLimited, "controlled rate limit", TimeSpan.FromMinutes(5));
            default: await Task.Delay(Timeout.Infinite, t); return "unreachable";
        }
    }), Config(timeout: 1), "zh");
    scheduler.Error += errors.Add;
    scheduler.Schedule(store.ApplySource(session, Source("one", "one."))!); await Flush(scheduler);
    scheduler.Schedule(store.ApplySource(session, Source("two", "two.", 2))!); await Flush(scheduler);
    string? terminal = scheduler.HasTerminalError(out var terminalKind) ? terminalKind.ToString() : null;
    bool cooldown = scheduler.IsRateLimited(out _);
    Check(errors.Count == 2, "expected two user-facing errors");
    if (kind is "authentication" or "rate-limit") Check(calls == 1, "error gate called provider again");
    return new { calls, errors, terminal, cooldown, rows = Rows(store) };
});

await Scenario("cache-and-session-context", async () => {
    var store = new SubtitleStore(); long session = store.BeginSession(); var calls = new List<object>();
    await using var scheduler = new TranslationScheduler(store, new Provider((r, t) => { calls.Add(Request(r)); return Task.FromResult("cached"); }), Config(), "zh");
    scheduler.Schedule(store.ApplySource(session, Source("one", "repeat."))!); await Flush(scheduler);
    long next = store.BeginSession(clear: false);
    scheduler.Schedule(store.ApplySource(next, Source("two", "repeat."))!); await Flush(scheduler);
    Check(calls.Count == 1, "cross-session cache behavior changed");
    return new { calls, rows = Rows(store) };
});

await Scenario("cancel-pending-active-and-queued", async () => {
    var store = new SubtitleStore(); long session = store.BeginSession();
    var calls = new ConcurrentQueue<string>(); var late = Gate(); int cancellations = 0;
    await using var scheduler = new TranslationScheduler(store, new Provider((r, t) => {
        calls.Enqueue(r.SegmentId); t.Register(() => Interlocked.Increment(ref cancellations)); return late.Task;
    }), Config(), "zh");
    scheduler.Schedule(store.ApplySource(session, Source("a", "one."))!); await Until(() => calls.Count == 1);
    scheduler.Schedule(store.ApplySource(session, Source("b", "two.", 1))!); await Until(() => calls.Count == 2);
    scheduler.Schedule(store.ApplySource(session, Source("c", "queued.", 2))!);
    var waiting = (ICollection)typeof(TranslationScheduler).GetField("waiting", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(scheduler)!;
    var sync = typeof(TranslationScheduler).GetField("sync", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(scheduler)!;
    await Until(() => { lock (sync) return waiting.Count == 1; });
    scheduler.CancelPending(); await Until(() => Volatile.Read(ref cancellations) == 2);
    late.SetResult("LATE"); await Flush(scheduler);
    Check(calls.Count == 2 && store.Snapshot().All(x => x.TranslationText == "" && x.TranslationError == null), "cancelled request reached provider/store");
    return new { calls = calls.ToArray(), cancellations, rows = Rows(store) };
});

await Scenario("cancel-pending-cache-lifetime", async () => {
    var store = new SubtitleStore(); long session = store.BeginSession(); int calls = 0;
    await using var scheduler = new TranslationScheduler(store, new Provider((r, t) => {
        Interlocked.Increment(ref calls); return Task.FromResult("translated");
    }), Config(), "zh");
    scheduler.Schedule(store.ApplySource(session, Source("one", "repeat."))!); await Flush(scheduler);
    scheduler.CancelPending(); long next = store.BeginSession(clear: false);
    scheduler.Schedule(store.ApplySource(next, Source("two", "repeat."))!); await Flush(scheduler);
    return new { calls, rows = Rows(store) };
});

await Scenario("legacy-segmentation-stream", () => {
    var settings = new SentenceConfiguration();
    typeof(SentenceConfiguration).GetProperty("EnableSemanticBoundaries")?.SetValue(settings, false);
    typeof(SentenceConfiguration).GetProperty("EnableAdaptiveEnergy")?.SetValue(settings, false);
    var manager = new StreamingSentenceManager(settings, "en");
    var ids = new Dictionary<string, int>(); var updates = new List<object>();
    void Observe(string text, double end, double silence = 0, bool endpoint = false, bool finish = false) {
        var update = manager.Observe(text, TimeSpan.FromSeconds(end), TimeSpan.FromSeconds(silence), endpoint, finish);
        updates.Add(new { update.Boundary, update.ResetRecognizer, results = update.Results.Select(r => {
            if (!ids.TryGetValue(r.SegmentId, out int id)) { id = ids.Count; ids[r.SegmentId] = id; }
            return new { id, r.Revision, r.Text, r.IsFinal, start = r.AudioStart.TotalSeconds, end = r.AudioEnd.TotalSeconds, r.BatchSize };
        }).ToArray() });
    }
    Observe("we are", .2); Observe("we are", .6); Observe("we are", 1.1, .5);
    Observe("hello world.", 1.3); Observe("hello world.", 1.7); Observe("hello world.", 2.2);
    Observe("alpha beta gamma delta", 4); Observe("alpha beta gamma delta", 7.5);
    Observe("epsilon zeta", 12); Observe("終わり。", 13, endpoint: true); Observe("last", 13.5, finish: true);
    return Task.FromResult<object>(updates);
});

string json = JsonSerializer.Serialize(new { scenarios = observations, failures }, new JsonSerializerOptions { WriteIndented = true });
string output = args.Length > 0 ? args[0] : "compatibility-result.json";
await File.WriteAllTextAsync(output, json + Environment.NewLine);
Console.WriteLine($"scenarios={observations.Count}; failures={failures.Count}; sha256={Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)))}; output={output}");
foreach (string failure in failures) Console.Error.WriteLine(failure);
return failures.Count == 0 ? 0 : 1;

sealed class Provider(Func<TranslationRequest, CancellationToken, Task<string>> action) : ITranslationProvider
{
    public Task<string> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken) => action(request, cancellationToken);
}
