using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using AntiDbt.Core;
using AntiDbt.Desktop;
using AntiDbt.Windows;
using NAudio.Wave;

if (args.Contains("--bench")) { Bench(); return 0; }
var results = new List<object>(); int failed = 0;
async Task Test(string name, Func<Task> action)
{
    try { await action(); results.Add(new { name, passed = true, error = (string?)null }); }
    catch (Exception e) { failed++; results.Add(new { name, passed = false, error = e.GetBaseException().Message }); }
}
void Check(bool value, string detail) { if (!value) throw new Exception(detail); }
AsrResult Source(string id, int revision, string text, int seconds = 0, bool final = true)
    => new(id, revision, text, final, TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(seconds + 1), "en");
TranslationConfiguration Config() => new() { Provider = "DeepL", DebounceMilliseconds = 0, EnableContextAwareTranslation = false, EnableContextualRevision = false, EnableSessionMemory = false };

await Test("ring-reference-100000-operations", () => {
    var random = new Random(5606);
    foreach (int capacity in new[] { 2, 4, 8, 30, 128 }) {
        var ring = new PcmRing(capacity); var reference = new List<byte>();
        for (int i = 0; i < 20000; i++) {
            if (random.Next(3) != 0) {
                var input = new byte[random.Next(0, capacity * 2 + 1) * 2]; random.NextBytes(input);
                int dropped = Math.Max(0, reference.Count + input.Length - capacity);
                reference.AddRange(input); if (dropped > 0) reference.RemoveRange(0, dropped);
                Check(ring.Write(input) == dropped / 2, "dropped sample count mismatch");
            } else {
                int length = random.Next(0, capacity * 2 + 1) * 2;
                int n = Math.Min(length, reference.Count);
                Check(ring.Read(length).SequenceEqual(reference.Take(n)), "wrap/read/overwrite mismatch");
                reference.RemoveRange(0, n);
            }
            Check(ring.Count == reference.Count, "count mismatch");
        }
    }
    return Task.CompletedTask;
});
await Test("ring-invalid-operations-preserve-state", () => {
    foreach (int cap in new[] { -2, 0, 1, 3 }) { try { new PcmRing(cap); throw new Exception("invalid capacity accepted"); } catch (ArgumentException) { } }
    var ring = new PcmRing(4); ring.Write(new byte[] { 1, 2 });
    try { ring.Write(new byte[3]); throw new Exception("odd write accepted"); } catch (ArgumentException) { }
    foreach (int length in new[] { -2, 1 }) { try { ring.Read(length); throw new Exception("invalid read accepted"); } catch (ArgumentException) { } }
    Check(ring.Read(8).SequenceEqual(new byte[] { 1, 2 }) && ring.Read(0).Length == 0 && ring.Read(4).Length == 0, "state changed on invalid/empty operation");
    return Task.CompletedTask;
});
await Test("pcm-rates-widths-fragment-alignment", () => {
    var random = new Random(5606);
    foreach (int rate in new[] { 8000, 16000, 22050, 44100, 48000, 96000 })
    foreach (int bits in new[] { 16, 24, 32 })
    foreach (int channels in new[] { 1, 2, 6 }) {
        var format = new WaveFormat(rate, bits, channels); var data = new byte[1001 * format.BlockAlign]; random.NextBytes(data);
        var whole = new StreamingPcmConverter(format).Convert(data);
        var split = new StreamingPcmConverter(format); var output = new List<byte>();
        for (int offset = 0; offset < data.Length;) { int n = Math.Min(random.Next(1, 138), data.Length - offset); output.AddRange(split.Convert(data.AsSpan(offset, n))); output.AddRange(split.Convert([])); offset += n; }
        Check(whole.Length == 2 * (1001L * 16000 / rate), "length formula mismatch");
        Check(whole.SequenceEqual(output), "callback splitting changes PCM");
    }
    return Task.CompletedTask;
});
await Test("pcm-large-output-rejected-before-writing", () => {
    // 268436 frames at 1 Hz -> 4294976000 samples; unchecked narrowing wraps to 8704.
    try { new StreamingPcmConverter(new WaveFormat(1, 16, 1)).Convert(new byte[536872]); }
    catch (ArgumentOutOfRangeException e) when (e.ParamName == "input") { return Task.CompletedTask; }
    catch (OverflowException) { return Task.CompletedTask; }
    catch (Exception e) { throw new Exception("Output size wrapped and write failed late: " + e.GetType().Name); }
    throw new Exception("Oversized output accepted");
});
await Test("store-order-old-edits-ties-session-retain", () => {
    var store = new SubtitleStore(80); long session = store.BeginSession(); var random = new Random(56);
    for (int i = 0; i < 4000; i++) {
        if (i % 500 == 0) session = store.BeginSession(i % 1000 == 0);
        string id = "s" + random.Next(120).ToString("D3");
        var old = store.Snapshot().FirstOrDefault(x => x.SessionId == session && x.SegmentId == id);
        var row = store.ApplySource(session, Source(id, (old?.Revision ?? 0) + 1, "text " + i, random.Next(20)));
        if (old != null) Check(row!.TranscriptStart == old.TranscriptStart, "old timestamp anchor moved");
        var snapshot = store.Snapshot();
        Check(snapshot.Count <= 80 && snapshot.Zip(snapshot.Skip(1)).All(p => TranscriptOrder.Compare(p.First, p.Second) <= 0), "ordering/capacity invariant failed");
    }
    return Task.CompletedTask;
});
await Test("scheduler-clear-recreate-same-revision-source-version", async () => {
    var store = new SubtitleStore(); long session = store.BeginSession();
    var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); int calls = 0;
    var provider = new Translator((r, t) => { if (Interlocked.Increment(ref calls) == 1) { entered.SetResult(); return gate.Task; } return Task.FromResult("NEW"); });
    await using var scheduler = new TranslationScheduler(store, provider, Config(), "zh");
    scheduler.Schedule(store.ApplySource(session, Source("reuse", 1, "old."))!);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    store.Clear(); scheduler.Schedule(store.ApplySource(session, Source("reuse", 1, "new."))!);
    gate.SetResult("OLD"); await scheduler.FlushAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
    Check(store.Snapshot().Single().TranslationText == "NEW", $"replacement never translated: calls={calls}, translation='{store.Snapshot().Single().TranslationText}'");
});
await Test("memory-hard-character-budget-single-oversized-pair", () => {
    var memory = new SessionMemory(characterBudget: 100);
    memory.RecordBilingual(1, "a", 1, 1, new string('A', 1000), new string('B', 1000), "en->zh", "route");
    Check(memory.Pairs.Sum(x => x.SourceText.Length + x.TranslationText.Length) <= 100, "2000 characters retained under a 100-character hard budget");
    return Task.CompletedTask;
});
await Test("memory-source-update-during-translation-notification", async () => {
    var store = new SubtitleStore(); long session = store.BeginSession();
    await using var scheduler = new TranslationScheduler(store, new Translator((r, t) => Task.FromResult("old translation")), Config() with { EnableSessionMemory = true, EnableContextAwareTranslation = true }, "zh");
    bool changed = false;
    store.Changed += () => {
        var row = store.Snapshot().SingleOrDefault();
        if (!changed && row?.TranslationText == "old translation") {
            changed = true; var updated = store.ApplySource(session, Source("a", 2, "corrected."))!;
            scheduler.Memory.InvalidateSegment(session, "a", updated.SourceVersion);
        }
    };
    scheduler.Schedule(store.ApplySource(session, Source("a", 1, "original."))!);
    await scheduler.FlushAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
    Check(scheduler.Memory.Pairs.All(x => x.SourceVersion == store.Snapshot().Single().SourceVersion), "old source resurrected in memory after invalidation");
});
await Test("context-snapshot-is-actually-immutable", () => {
    var store = new SubtitleStore(); long session = store.BeginSession();
    store.ApplySource(session, Source("a", 1, "original."));
    var row = store.ApplySource(session, Source("b", 1, "current.", 2))!;
    var snapshot = TranslationContextSelector.Select(store.Snapshot(), row, 4, 1200).ToSnapshot();
    if (snapshot.Items is ContextItem[] mutable) mutable[0] = mutable[0] with { Text = "tampered" };
    Check(snapshot.Items[0].Text == "original.", "IReadOnlyList exposes mutable array while fingerprint stays unchanged");
    return Task.CompletedTask;
});
await Test("context-off-omits-history-and-lookahead", async () => {
    var store = new SubtitleStore(); long session = store.BeginSession(); string previous = new string('x', 1300) + " tail.";
    store.ApplySource(session, Source("a", 1, previous)); TranslationRequest? seen = null;
    await using var scheduler = new TranslationScheduler(store, new Translator((r, t) => { seen = r; return Task.FromResult("ok"); }), Config(), "zh");
    scheduler.Schedule(store.ApplySource(session, Source("b", 1, "current.", 2))!);
    await scheduler.FlushAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
    Check(seen is { Context.Count: 0, Lookahead: null } && seen.ContextSnapshot?.Items.Count == 0,
        "disabled context still sent previous input");
});
await Test("revision-quota-counts-all-finals", async () => {
    var store = new SubtitleStore(); long session = store.BeginSession(); int revisions = 0;
    await using var scheduler = new TranslationScheduler(store, new Translator((r, t) => {
        if (r.Lookahead != null) Interlocked.Increment(ref revisions);
        return Task.FromResult("translated");
    }), Config() with { EnableContextAwareTranslation = true, EnableContextualRevision = true, ContextualRevisionWindowSeconds = 30 }, "zh");
    async Task Pair(int n, int position) {
        var previous = store.ApplySource(session, Source("previous" + n, 1, "we are", position))!;
        store.ApplyTranslation(session, previous.SegmentId, 1, previous.SourceVersion, "initial");
        scheduler.Schedule(store.ApplySource(session, Source("next" + n, 1, "ready.", position + 1))!);
        await scheduler.FlushAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
    }
    await Pair(0, 0); await Pair(1, 2);
    for (int i = 4; i < 16; i++) {
        scheduler.Schedule(store.ApplySource(session, Source("normal" + i, 1, "complete sentence.", i))!);
        await scheduler.FlushAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
    }
    await Pair(2, 16);
    Check(revisions == 3, $"quota did not renew after twelve intervening Finals: revisions={revisions}");
});
await Test("wpf-control-template-rebuild-invalidates-cache", async () => {
    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() => { try {
        var window = new MainWindow(testMode: true); var type = typeof(MainWindow);
        var history = (ListBox)type.GetField("history", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        ControlTemplate Template() => (ControlTemplate)XamlReader.Parse("<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='{x:Type ListBox}' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'><ScrollViewer><ItemsPresenter/></ScrollViewer></ControlTemplate>");
        history.Visibility = Visibility.Visible; history.Template = Template(); history.ApplyTemplate();
        var find = type.GetMethod("FindScroller", BindingFlags.Static | BindingFlags.NonPublic)!;
        var scroll = type.GetMethod("ScrollBottom", BindingFlags.Instance | BindingFlags.NonPublic)!;
        scroll.Invoke(window, null); var old = find.Invoke(null, new object[] { history });
        Check(old != null, "first template did not instantiate");
        history.Template = Template(); history.ApplyTemplate(); scroll.Invoke(window, null);
        var live = find.Invoke(null, new object[] { history });
        var cached = type.GetProperty("TestScroller", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window);
        Check(live != null && !ReferenceEquals(old, live), "replacement template did not instantiate");
        Check(ReferenceEquals(cached, live), "cached ScrollViewer points to detached old template");
        done.SetResult();
    } catch (Exception e) { done.SetException(e); } });
    thread.SetApartmentState(ApartmentState.STA); thread.Start();
    await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
});
Console.WriteLine(JsonSerializer.Serialize(new { total = results.Count, failed, results }, new JsonSerializerOptions { WriteIndented = true }));
return failed == 0 ? 0 : 1;

static void Bench()
{
    var results = new List<object>();
    void Measure(string name, Action action, int operations) {
        for (int i = 0; i < 3; i++) action();
        for (int i = 0; i < 9; i++) {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            long bytes = GC.GetAllocatedBytesForCurrentThread(); long start = Stopwatch.GetTimestamp();
            action(); double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            results.Add(new { name, round = i, operations, milliseconds = ms, allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - bytes });
        }
    }
    byte[] pcm = new byte[3840]; new Random(56).NextBytes(pcm);
    Measure("PcmRing", () => { var ring = new PcmRing(640000); for (int i = 0; i < 10000; i++) { ring.Write(pcm); ring.Read(pcm.Length); } }, 10000);
    Measure("Converter48kStereo16", () => { var converter = new StreamingPcmConverter(new WaveFormat(48000, 16, 2)); for (int i = 0; i < 2000; i++) converter.Convert(pcm); }, 2000);
    Measure("SubtitleStore2000", () => {
        var store = new SubtitleStore(2000); long session = store.BeginSession();
        for (int i = 0; i < 2000; i++) store.ApplySource(session, new("s" + i, 1, "text", true, TimeSpan.FromSeconds(i), TimeSpan.FromSeconds(i + 1), "en"));
        for (int i = 2; i < 1002; i++) store.ApplySource(session, new("s1999", i, "text" + i, true, TimeSpan.FromSeconds(1999), TimeSpan.FromSeconds(2000), "en"));
    }, 3000);
    // Identical deterministic inputs, compare full converter bytes across the two builds.
    var hashes = new List<object>();
    foreach (int rate in new[] { 8000, 16000, 22050, 44100, 48000, 96000 }) foreach (int bits in new[] { 16, 24, 32 }) {
        byte[] input = new byte[1001 * 2 * bits / 8]; new Random(56).NextBytes(input);
        var converted = new StreamingPcmConverter(new WaveFormat(rate, bits, 2)).Convert(input);
        hashes.Add(new { rate, bits, hash = Convert.ToHexString(SHA256.HashData(converted)), length = converted.Length });
    }
    Console.WriteLine(JsonSerializer.Serialize(new { runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription, processorCount = Environment.ProcessorCount, inputSha256 = Convert.ToHexString(SHA256.HashData(pcm)), warmup = 3, measuredRounds = 9, results, hashes }, new JsonSerializerOptions { WriteIndented = true }));
}
sealed class Translator(Func<TranslationRequest, CancellationToken, Task<string>> translate) : ITranslationProvider
{
    public Task<string> TranslateAsync(TranslationRequest request, CancellationToken token) => translate(request, token);
}
