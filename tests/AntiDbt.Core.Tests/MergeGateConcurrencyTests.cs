using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Channels;
using AntiDbt.Core;

internal static class MergeGateConcurrencyTests
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    internal static Task Run(Func<Task> scenario) => Task.Run(() =>
    {
        using var context = new GateContext();
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var task = scenario();
            task.GetAwaiter().OnCompleted(() => context.Stop());
            context.Pump();
            task.GetAwaiter().GetResult();
        }
        finally { SynchronizationContext.SetSynchronizationContext(null); }
    });
    sealed class GateContext : SynchronizationContext, IDisposable
    {
        readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> queue = new();
        public override void Post(SendOrPostCallback callback, object? state) => queue.Add((callback, state));
        internal void Stop() => queue.CompleteAdding();
        internal void Pump() { foreach (var item in queue.GetConsumingEnumerable()) item.Callback(item.State); }
        public void Dispose() => queue.Dispose();
    }
    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    static AsrResult Source(string id, string text, int index) => new(id, 1, text, true,
        TimeSpan.FromSeconds(index), TimeSpan.FromSeconds(index + .9), "en");
    static TranslationConfiguration Config(int revisions = 2) => new()
    {
        Provider = "DeepL", DebounceMilliseconds = 0, ContextSentences = 4,
        EnableContextAwareTranslation = true, EnableContextualRevision = true,
        MaxConcurrentContextualRevisions = revisions, MaxContextualRevisionsPerTenFinals = 10,
        ContextualRevisionWindowSeconds = 300, TimeoutSeconds = 30
    };
    // Snapshot under the scheduler's own monitor. Awaiting this exact task set proves
    // that the cancelled old finally ran; no sleep or scheduler-speed assumption.
    static Task[] Tasks(TranslationScheduler scheduler)
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var sync = typeof(TranslationScheduler).GetField("sync", flags)!.GetValue(scheduler)!;
        lock (sync) return ((IEnumerable)typeof(TranslationScheduler).GetField("tasks", flags)!
            .GetValue(scheduler)!).Cast<Task>().ToArray();
    }
    static Task DrainSnapshot(TranslationScheduler scheduler) => Task.WhenAll(Tasks(scheduler)).WaitAsync(Limit);

    internal static async Task CounterLateFinally()
    {
        var store = new SubtitleStore(); var session = store.BeginSession();
        var provider = new IgnoringCancellationProvider();
        await using var scheduler = new TranslationScheduler(store, provider, Config(), "zh");
        try
        {
            scheduler.Schedule(store.ApplySource(session, Source("a", "we can", 0))!);
            (await provider.Next()).Complete(); await scheduler.FlushAsync(CancellationToken.None);
            scheduler.Schedule(store.ApplySource(session, Source("b", "continue because", 1))!);
            var first = await provider.Next(); var second = await provider.Next();
            var rev1 = first.Request.Lookahead is not null ? first : second;
            var regular = ReferenceEquals(rev1, first) ? second : first;
            var oldTasks = Tasks(scheduler);
            regular.Complete();
            // rev1 is still gated, so only regular b can complete this barrier.
            await Task.WhenAny(oldTasks).WaitAsync(Limit);
            scheduler.Schedule(store.ApplySource(session, Source("c", "we believe", 2))!);
            var rev2 = await provider.Next();
            Check(rev2.Request.Lookahead is not null, "second revision did not acquire remaining slot");
            Check(scheduler.ActiveConcurrentRevisions == 2, "two revisions were not reserved");
            scheduler.CancelSegment(session, "a");
            await Task.WhenAll(oldTasks).WaitAsync(Limit);
            Check(scheduler.ActiveConcurrentRevisions == 1,
                $"DOUBLE RELEASE: logical revisions={scheduler.ActiveConcurrentRevisions}; rev2 raw task incomplete={!rev2.Task.IsCompleted}");
            Check(!rev1.Task.IsCompleted && !rev2.Task.IsCompleted, "provider gates unexpectedly opened");
        }
        finally { scheduler.CancelPending(); provider.CompleteAll(); await scheduler.FlushAsync(CancellationToken.None); }
    }

    internal static async Task PhysicalLimitAcrossCancellation()
    {
        var store = new SubtitleStore(); var session = store.BeginSession();
        var provider = new IgnoringCancellationProvider();
        await using var scheduler = new TranslationScheduler(store, provider, Config() with
            { EnableContextAwareTranslation = false, EnableContextualRevision = false }, "zh");
        try
        {
            scheduler.Schedule(store.ApplySource(session, Source("a", "old a.", 0))!);
            scheduler.Schedule(store.ApplySource(session, Source("b", "old b.", 1))!);
            await provider.Next(); await provider.Next();
            scheduler.CancelPending(); await DrainSnapshot(scheduler);
            Check(scheduler.ActiveSlotCount == 0 && provider.Outstanding == 2,
                "logical cancellation did not leave exactly two physical requests");
            session = store.BeginSession();
            scheduler.Schedule(store.ApplySource(session, Source("c", "new c.", 2))!);
            scheduler.Schedule(store.ApplySource(session, Source("d", "new d.", 3))!);
            // Cancel only after both jobs reached their scheduling boundary. The
            // production global accounting cap is fail-closed; physical admission
            // must not occur while both raw provider tasks are still gated.
            await WaitForBoundary(scheduler, provider);
            Check(provider.Peak <= 2,
                $"PHYSICAL LIMIT EXCEEDED: logicalSlots={scheduler.ActiveSlotCount}; schedulerTasks={Tasks(scheduler).Count(t => !t.IsCompleted)}; rawTasks={provider.Outstanding}; providerPeak={provider.Peak}; limit=2");
            provider.CompleteAll();
            var c = await provider.Next(); var d = await provider.Next();
            c.Complete(); d.Complete(); await scheduler.FlushAsync(CancellationToken.None);
            Check(store.Snapshot().All(x => x.TranslationText == "translated:" + x.SourceText), "new session failed to recover or stale result committed");
        }
        finally { scheduler.CancelPending(); provider.CompleteAll(); await scheduler.FlushAsync(CancellationToken.None); }
    }

    internal static async Task RevisionPhysicalLimit()
    {
        var store = new SubtitleStore(); var session = store.BeginSession();
        var provider = new IgnoringCancellationProvider();
        await using var scheduler = new TranslationScheduler(store, provider, Config(1), "zh");
        try
        {
            scheduler.Schedule(store.ApplySource(session, Source("a", "we can", 0))!);
            (await provider.Next()).Complete(); await scheduler.FlushAsync(CancellationToken.None);
            scheduler.Schedule(store.ApplySource(session, Source("b", "continue because", 1))!);
            var first = await provider.Next(); var second = await provider.Next();
            var rev1 = first.Request.Lookahead is not null ? first : second;
            var regular = ReferenceEquals(rev1, first) ? second : first;
            var oldTasks = Tasks(scheduler);
            regular.Complete(); await Task.WhenAny(oldTasks).WaitAsync(Limit);
            scheduler.CancelSegment(session, "a");
            await Task.WhenAll(oldTasks).WaitAsync(Limit);
            Check(scheduler.ActiveConcurrentRevisions == 0 && !rev1.Task.IsCompleted,
                "logical cancellation must not complete the provider task");
            scheduler.Schedule(store.ApplySource(session, Source("c", "we believe.", 2))!);
            await WaitForBoundary(scheduler, provider);
            Check(provider.OutstandingRevisions <= 1,
                $"REVISION PHYSICAL LIMIT EXCEEDED: logicalRevisions={scheduler.ActiveConcurrentRevisions}; rawRevisions={provider.OutstandingRevisions}; limit=1");
            provider.CompleteAll();
            (await provider.Next()).Complete();
            (await provider.Next()).Complete();
            await scheduler.FlushAsync(CancellationToken.None);
            Check(store.Snapshot().Single(x => x.SegmentId == "b").TranslationPriority == SubtitleStore.ContextualRevisionPriority,
                "waiting revision did not recover after the old provider returned");
        }
        finally { scheduler.CancelPending(); provider.CompleteAll(); await scheduler.FlushAsync(CancellationToken.None); }
    }

    internal static async Task ReservationSurvivesCancelPending()
    {
        var store = new SubtitleStore(); var session = store.BeginSession();
        var provider = new IgnoringCancellationProvider();
        await using var scheduler = new TranslationScheduler(store, provider,
            Config() with { Provider = "Google" }, "zh");
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var schedulerSync = typeof(TranslationScheduler).GetField("sync", flags)!.GetValue(scheduler)!;
        var storeSync = typeof(SubtitleStore).GetField("_sync", flags)!.GetValue(store)!;
        store.ApplySource(session, Source("a", "we can", 0));
        var trigger = store.ApplySource(session, Source("b", "continue.", 1))!;
        Exception? workerError = null;
        using var cancellationDone = new ManualResetEventSlim();
        // Enter the actual trigger directly to place the gate after its snapshots,
        // bypassing Schedule's unrelated final-window accounting monitor.
        var schedule = new Thread(() =>
        {
            try { typeof(TranslationScheduler).GetMethod("TryTriggerContextualRevision", flags)!.Invoke(scheduler, [trigger]); }
            catch(Exception ex) { workerError = ex; }
        });
        var cancel = new Thread(() => { scheduler.CancelPending(); cancellationDone.Set(); });
        try
        {
            // Force the trigger past its initial snapshot and up to reservation.
            Monitor.Enter(schedulerSync);
            try
            {
                schedule.Start();
                Check(SpinWait.SpinUntil(() => schedule.ThreadState.HasFlag(ThreadState.WaitSleepJoin), Limit),
                    "Schedule did not reach the scheduler monitor");
                Monitor.Enter(storeSync);
            }
            finally { Monitor.Exit(schedulerSync); }
            try
            {
                // It must now block in display-group preparation on storeSync.
                Check(SpinWait.SpinUntil(() =>
                    (int)typeof(TranslationScheduler).GetField("activeConcurrentRevisions", flags)!.GetValue(scheduler)! == 1 &&
                    schedule.ThreadState.HasFlag(ThreadState.WaitSleepJoin), Limit),
                    "Schedule did not reach display-group preparation");
                cancel.Start();
                Check(SpinWait.SpinUntil(() => cancellationDone.IsSet ||
                    cancel.ThreadState.HasFlag(ThreadState.WaitSleepJoin), Limit), "cancel did not reach its boundary");
            }
            finally { Monitor.Exit(storeSync); }
            Check(schedule.Join(Limit) && cancel.Join(Limit), "monitor interleaving deadlocked");
            if (workerError is not null) throw workerError;
            lock (schedulerSync)
            {
                var jobs = (IDictionary)typeof(TranslationScheduler).GetField("jobs", flags)!.GetValue(scheduler)!;
                int revisions = jobs.Values.Cast<object>().Count(job =>
                    job.GetType().GetField("Kind")!.GetValue(job)!.ToString() != "Regular");
                Check(revisions <= scheduler.ActiveConcurrentRevisions,
                    $"UNOWNED RESERVATION: registeredRevisions={revisions}; logicalRevisions={scheduler.ActiveConcurrentRevisions}");
            }
        }
        finally
        {
            if (schedule.ThreadState != ThreadState.Unstarted) schedule.Join(Limit);
            if (cancel.ThreadState != ThreadState.Unstarted) cancel.Join(Limit);
            scheduler.CancelPending(); provider.CompleteAll();
            await scheduler.FlushAsync(CancellationToken.None);
        }
    }

    static async Task WaitForBoundary(TranslationScheduler scheduler, IgnoringCancellationProvider provider)
    {
        // FIFO context barrier: both ProcessAsync entry continuations were posted
        // by Schedule before this marker. Each has now reached physical admission.
        Check(SynchronizationContext.Current is GateContext, "requires deterministic FIFO context");
        await Task.Yield();
        Check(Tasks(scheduler).Length >= 2 || provider.Peak > 2, "new jobs did not register");
    }

    internal sealed class Call(TranslationRequest request)
    {
        readonly TaskCompletionSource<string> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TranslationRequest Request => request;
        internal Task<string> Task => completion.Task;
        internal void Complete() => completion.TrySetResult("translated:" + request.Text);
    }
    internal sealed class IgnoringCancellationProvider : ITranslationProvider
    {
        readonly object sync = new(); readonly List<Call> calls = [];
        readonly Channel<Call> channel = Channel.CreateUnbounded<Call>();
        internal int Peak { get; private set; }
        internal int Outstanding { get { lock(sync) return calls.Count(c => !c.Task.IsCompleted); } }
        internal int OutstandingRevisions { get { lock(sync) return calls.Count(c => !c.Task.IsCompleted && c.Request.Lookahead is not null); } }
        public Task<string> TranslateAsync(TranslationRequest request, CancellationToken ignored)
        {
            lock(sync) { var call = new Call(request); calls.Add(call); Peak = Math.Max(Peak, calls.Count(c => !c.Task.IsCompleted)); channel.Writer.TryWrite(call); return call.Task; }
        }
        internal Task<Call> Next() => channel.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        internal void CompleteAll() { lock(sync) foreach(var call in calls) call.Complete(); }
    }
}
