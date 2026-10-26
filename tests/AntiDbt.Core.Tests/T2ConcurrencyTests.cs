using System.Diagnostics;
using AntiDbt.Core;

internal sealed record T2CaseResult(string Name, bool Passed, string? Error);

internal static class T2ConcurrencyTests
{
    public static async Task<IReadOnlyList<T2CaseResult>> RunAllAsync()
    {
        var results = new List<T2CaseResult>();

        async Task Run(string name, Func<Task> test)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                await test().WaitAsync(TimeSpan.FromSeconds(25));
                results.Add(new T2CaseResult($"{name} ({stopwatch.ElapsedMilliseconds} ms)", true, null));
            }
            catch (Exception ex)
            {
                results.Add(new T2CaseResult($"{name} ({stopwatch.ElapsedMilliseconds} ms)", false, ex.Message));
            }
        }

        await WaitUntilAsync(() => TranslationRequestGate.Outstanding == 0,
            "global request gate was not drained before the T2 suite", 5000);

        await Run("T2/SourceVersionRejectsLateTranslation", SourceVersionRejectsLateTranslation);
        await Run("T2/SourceVersionRejectsLateErrorAndLowerPriority", SourceVersionRejectsLateErrorAndLowerPriority);
        await Run("T2/LateResponseAfterSourceRevisionRejected", LateFinalUpgradeResponseRejected);
        await Run("T2/SessionSwitchRejectsLateResponse", SessionSwitchRejectsLateResponse);
        await Run("T2/StaleScheduleSnapshotDoesNotDispatch", StaleScheduleSnapshotDoesNotDispatch);
        await Run("T2/ContextualRevisionSurvivesOlderRegularResponse", ContextualRevisionSurvivesOlderRegularResponse);
        await Run("T2/ContextualRevisionStaleAfterSourceCorrection", ContextualRevisionStaleAfterSourceCorrection);
        await Run("T2/DisplayGroupHandsOffToExactOneFrame", DisplayGroupHandsOffToExactOneFrame);
        await Run("T2/CancelSegmentStopsQueuedContextualRevision", CancelSegmentStopsQueuedContextualRevision);
        await Run("T2/TimeoutReleasesSlotAndLateResultRejected", TimeoutReleasesSlotAndLateResultRejected);
        await Run("T2/UncooperativeProviderDisposeConcurrent", UncooperativeProviderDisposeConcurrent);
        await Run("T2/GlobalPhysicalRequestCap", GlobalPhysicalRequestCap);
        await Run("T2/AtomicCommitFramesConsistent", AtomicCommitFramesConsistent);
        await Run("T2/PipelineDisposeDuringTranslation", PipelineDisposeDuringTranslation);

        return results;
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static AsrResult Source(string id, int revision, string text, bool final, int index = 0)
        => new(id, revision, text, final,
            TimeSpan.FromMilliseconds(index * 1000), TimeSpan.FromMilliseconds(index * 1000 + 900), "en");

    private static TranslationConfiguration Config(string provider = "", bool context = false, int timeout = 30)
        => new()
        {
            Provider = provider,
            DebounceMilliseconds = 0,
            ContextSentences = 4,
            EnableContextAwareTranslation = context,
            SemanticWaitMilliseconds = 0,
            TimeoutSeconds = timeout
        };

    private static async Task WaitUntilAsync(Func<bool> condition, string message, int timeoutMs = 5000)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException(message);
            await Task.Delay(5);
        }
    }

    private static async Task DrainAsync(TranslationScheduler scheduler, GateTranslator gate)
    {
        scheduler.CancelPending();
        gate.CompleteAll("cleanup");
        try { await scheduler.FlushAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(4)); }
        catch (TimeoutException) { }
        await scheduler.DisposeAsync();
    }

    private static async Task SourceVersionRejectsLateTranslation()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var interim = store.ApplySource(session, Source("sv", 1, "hello", false))!;
        var final = store.ApplySource(session, Source("sv", 1, "hello", true))!;
        Check(final.SourceVersion > interim.SourceVersion, "final upgrade must advance SourceVersion");

        Check(!store.ApplyTranslation(session, "sv", 1, interim.SourceVersion, "旧译文"),
            "late translation with the old source version was accepted");
        Check(store.Snapshot()[0].TranslationText == "", "late translation mutated the row");
        Check(CaptionDiagnostics.Snapshot().Any(x =>
                x.Event == "reject-source-version-mismatch" && x.Segment == "sv" &&
                x.Detail == $"expectedVersion={interim.SourceVersion};actualVersion={final.SourceVersion}"),
            "source-version rejection diagnostic was not recorded");

        Check(store.ApplyTranslation(session, "sv", 1, final.SourceVersion, "新译文"),
            "matching source version was rejected");
        Check(store.Snapshot()[0].TranslationText == "新译文", "matching translation was not committed");

        var revision2 = store.ApplySource(session, Source("sv", 2, "hello there", true))!;
        Check(!store.ApplyTranslation(session, "sv", 1, final.SourceVersion, "旧修订"),
            "translation for a retired revision was accepted");
        Check(store.Snapshot()[0].SourceText == "hello there" &&
              store.Snapshot()[0].SourceVersion == revision2.SourceVersion &&
              store.Snapshot()[0].TranslationText == "",
            "retired revision changed the current row");
    }

    private static Task SourceVersionRejectsLateErrorAndLowerPriority()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var interim = store.ApplySource(session, Source("err", 1, "error sample", false))!;
        var final = store.ApplySource(session, Source("err", 1, "error sample", true))!;

        Check(!store.ApplyTranslationError(session, "err", 1, interim.SourceVersion, "旧错误"),
            "stale error was attached to the upgraded source");
        Check(store.Snapshot()[0].TranslationError is null, "stale error mutated the row");
        Check(store.ApplyTranslationError(session, "err", 1, final.SourceVersion, "新错误"),
            "matching error was rejected");
        Check(store.Snapshot()[0].TranslationError == "新错误", "matching error was not committed");
        store.ClearTranslationError(session, "err", 1);

        Check(store.ApplyTranslation(session, "err", 1, final.SourceVersion, "高质量", SubtitleStore.ContextualRevisionPriority),
            "contextual translation was rejected");
        Check(!store.ApplyTranslation(session, "err", 1, final.SourceVersion, "低质量"),
            "lower-priority translation overwrote a contextual revision");
        Check(store.Snapshot()[0].TranslationText == "高质量" &&
              store.Snapshot()[0].TranslationPriority == SubtitleStore.ContextualRevisionPriority,
            "priority translation changed after the stale response");
        Check(CaptionDiagnostics.Snapshot().Any(x =>
                x.Event == "reject-lower-priority-translation" && x.Segment == "err"),
            "lower-priority rejection diagnostic was not recorded");
        return Task.CompletedTask;
    }

    private static async Task LateFinalUpgradeResponseRejected()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config(), "zh");
        try
        {
            var interim = store.ApplySource(session, Source("late", 1, "hello", false))!;
            scheduler.Schedule(interim);
            var first = await gate.WaitAsync(r => r.Text == "hello", "initial late response request");

            var current = store.ApplySource(session, Source("late", 2, "hello world", true))!;
            first.Complete("旧译文");
            await scheduler.FlushAsync(CancellationToken.None);

            Check(store.Snapshot()[0].SourceText == "hello world" &&
                  store.Snapshot()[0].Revision == 2 &&
                  store.Snapshot()[0].TranslationText == "",
                "a response for the retired revision committed after the source correction");
            Check(CaptionDiagnostics.Snapshot().Any(x =>
                    x.Event == "reject-stale" && x.Segment == "late"),
                "retired-revision rejection diagnostic was not recorded");

            Check(scheduler.TrackedJobCount == 0,
                $"completed late job was not retired (jobs={scheduler.TrackedJobCount}, slots={scheduler.ActiveSlotCount}, waiting={scheduler.WaitingJobCount})");
            scheduler.Schedule(current);
            Check(scheduler.TrackedJobCount > 0,
                $"post-correction retry did not create a job (jobs={scheduler.TrackedJobCount}, slots={scheduler.ActiveSlotCount}, waiting={scheduler.WaitingJobCount})");
            var second = await gate.WaitAsync(r => r.Text == "hello world", "post-correction retry request");
            second.Complete("新世界");
            await scheduler.FlushAsync(CancellationToken.None);
            Check(store.Snapshot()[0].TranslationText == "新世界", "post-correction retry did not commit");
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }

    private static async Task SessionSwitchRejectsLateResponse()
    {
        var store = new SubtitleStore();
        var firstSession = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config(), "zh");
        try
        {
            scheduler.Schedule(store.ApplySource(firstSession, Source("old", 1, "old session", true))!);
            var oldCall = await gate.WaitAsync(r => r.Text == "old session", "old-session request");

            var newSession = store.BeginSession();
            oldCall.Complete("旧译文");
            await scheduler.FlushAsync(CancellationToken.None);
            Check(store.Snapshot().Count == 0, "late old-session translation recreated rows");

            var fresh = store.ApplySource(newSession, Source("new", 1, "new session", true))!;
            scheduler.Schedule(fresh);
            var newCall = await gate.WaitAsync(r => r.Text == "new session", "new-session request");
            newCall.Complete("新译文");
            await scheduler.FlushAsync(CancellationToken.None);
            Check(store.Snapshot().Single().TranslationText == "新译文",
                "new-session translation did not commit");
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }

    private static async Task StaleScheduleSnapshotDoesNotDispatch()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config(), "zh");
        try
        {
            var stale = store.ApplySource(session, Source("rev", 1, "old source", true))!;
            var current = store.ApplySource(session, Source("rev", 2, "new source", true))!;
            scheduler.Schedule(stale);
            Check(gate.TotalCalls == 0 && scheduler.TrackedJobCount == 0,
                "a stale segment snapshot created a translation job");

            scheduler.Schedule(current);
            var call = await gate.WaitAsync(r => r.Text == "new source", "current revision request");
            call.Complete("新原文");
            await scheduler.FlushAsync(CancellationToken.None);
            Check(store.Snapshot().Single().TranslationText == "新原文", "current revision did not translate");
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }

    private static async Task ContextualRevisionSurvivesOlderRegularResponse()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config("DeepL", context: true), "zh");
        try
        {
            scheduler.Schedule(store.ApplySource(session, Source("p", 1, "we can", true, 0))!);
            var regular = await gate.WaitAsync(r => r.Text == "we can" && r.Lookahead is null,
                "regular previous-sentence request");

            scheduler.Schedule(store.ApplySource(session, Source("c", 1, "continue.", true, 1))!);
            var firstRevisionOrCurrent = await gate.WaitAsync(
                r => r.Text == "continue." || r.Lookahead == "continue.",
                "current or contextual revision request");
            if (firstRevisionOrCurrent.Request.Lookahead == "continue.")
            {
                firstRevisionOrCurrent.Complete("我们能继续。");
                var current = await gate.WaitAsync(r => r.Text == "continue.", "current request after revision");
                current.Complete("继续。");
            }
            else
            {
                firstRevisionOrCurrent.Complete("继续。");
                var revision = await gate.WaitAsync(r => r.Lookahead == "continue.", "queued contextual revision request");
                revision.Complete("我们能继续。");
            }
            await WaitUntilAsync(() => store.Snapshot().Single(x => x.SegmentId == "p").TranslationText == "我们能继续。",
                "contextual revision was not committed");
            Check(store.Snapshot().Single(x => x.SegmentId == "p").TranslationPriority ==
                  SubtitleStore.ContextualRevisionPriority,
                "contextual revision did not record its priority");

            regular.Complete("我们能");
            await scheduler.FlushAsync(CancellationToken.None);

            var p = store.Snapshot().Single(x => x.SegmentId == "p");
            Check(p.TranslationText == "我们能继续。",
                "an older regular response overwrote the contextual revision");
            Check(p.TranslationPriority == SubtitleStore.ContextualRevisionPriority,
                "contextual priority was downgraded by the regular response");
            Check(store.Snapshot().Single(x => x.SegmentId == "c").TranslationText == "继续。",
                "current sentence translation was lost");

            store.ApplySource(session, Source("p", 2, "we can go", true, 0));
            Check(store.Snapshot().Single(x => x.SegmentId == "p").TranslationPriority == 0,
                "a new source version inherited stale contextual priority");
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }

    private static async Task ContextualRevisionStaleAfterSourceCorrection()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config("DeepL", context: true), "zh");
        try
        {
            store.ApplySource(session, Source("p", 1, "we can", true, 0));
            store.ApplySource(session, Source("c", 1, "continue.", true, 1));
            scheduler.Schedule(store.Snapshot().Single(x => x.SegmentId == "c"));

            var revision = await gate.WaitAsync(r => r.Text == "we can" && r.Lookahead == "continue.",
                "contextual revision before source correction");
            store.ApplySource(session, Source("p", 2, "we can go", true, 0));
            revision.Complete("旧修订");

            var current = await gate.WaitAsync(r => r.Text == "continue.", "current request after correction");
            current.Complete("继续。");
            await scheduler.FlushAsync(CancellationToken.None);

            var p = store.Snapshot().Single(x => x.SegmentId == "p");
            Check(p.SourceText == "we can go" && p.Revision == 2, "source correction was lost");
            Check(p.TranslationText == "", "stale contextual revision committed to the corrected source");
            Check(CaptionDiagnostics.Snapshot().Any(x =>
                    x.Event == "contextual-revision-rejected-stale" && x.Segment == "p"),
                "stale revision rejection diagnostic was not recorded");
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }

    private static async Task DisplayGroupHandsOffToExactOneFrame()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config(context: true), "zh");
        try
        {
            var previous = store.ApplySource(session, Source("p", 1, "we can", true, 0))!;
            store.ApplySource(session, Source("c", 1, "continue.", true, 1));
            Check(TranslationScheduler.IsIncompleteClause(previous.SourceText), "test fixture must be an incomplete clause");

            scheduler.Schedule(store.Snapshot().Single(x => x.SegmentId == "c"));
            var group = await gate.WaitAsync(r => r.Text == "we can continue.", "display-group request");
            group.Complete("我们能继续。");
            await WaitUntilAsync(() =>
                store.Snapshot().All(x => x.TranslationDisplayGroup is not null) &&
                SubtitleProjection.Compact(store.Snapshot()).Translation.Contains("我们能继续。"),
                "display group was not committed atomically");
            Check(store.Snapshot().All(x => x.TranslationText == ""),
                "combined group translation leaked into exact member text");

            var current = await gate.WaitAsync(r => r.Text == "continue.", "current exact request");
            current.Complete("继续。");
            await WaitUntilAsync(() => store.Snapshot().Single(x => x.SegmentId == "c").TranslationText == "继续。",
                "current exact translation was not committed");
            Check(store.Snapshot().All(x => x.TranslationDisplayGroup is not null),
                "group was cleared before every member had an exact translation");
            Check(Phase555TestSupport.CountSubstrings(SubtitleProjection.Compact(store.Snapshot()).Translation, "我们能继续。") == 1,
                "display fallback was duplicated or lost after the first exact handoff");

            scheduler.Schedule(previous);
            var previousCall = await gate.WaitAsync(r => r.Text == "we can", "previous exact request");
            previousCall.Complete("我们能");
            await scheduler.FlushAsync(CancellationToken.None);

            var snapshot = store.Snapshot();
            Check(snapshot.All(x => x.TranslationDisplayGroup is null),
                "display group survived after every member became exact");
            Check(snapshot.Single(x => x.SegmentId == "p").TranslationText == "我们能" &&
                  snapshot.Single(x => x.SegmentId == "c").TranslationText == "继续。",
                "exact translations were not retained");
            Check(Phase555TestSupport.CountSubstrings(SubtitleProjection.Compact(snapshot).Translation, "我们能继续。") == 1,
                "exact handoff duplicated or truncated the sentence");
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }

    private static async Task CancelSegmentStopsQueuedContextualRevision()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config("DeepL", context: true), "zh");
        try
        {
            scheduler.Schedule(store.ApplySource(session, Source("x", 1, "alpha.", true, 0))!);
            scheduler.Schedule(store.ApplySource(session, Source("y", 1, "beta.", true, 1))!);
            await gate.WaitForCountAsync(2);

            store.ApplySource(session, Source("p", 1, "we can", true, 2));
            scheduler.Schedule(store.ApplySource(session, Source("c", 1, "continue.", true, 3))!);
            await WaitUntilAsync(() => scheduler.WaitingContextualRevisionCount == 1,
                "contextual revision did not queue behind the occupied slots");

            scheduler.CancelSegment(session, "p");
            await WaitUntilAsync(() => scheduler.WaitingContextualRevisionCount == 0,
                "cancelled contextual revision remained in the wait queue");
            Check(gate.Calls.All(x => x.Request.Lookahead != "continue."),
                "cancelled contextual revision was dispatched");

            gate.Calls.Single(x => x.Request.Text == "alpha.").Complete("阿尔法。");
            gate.Calls.Single(x => x.Request.Text == "beta.").Complete("贝塔。");
            var current = await gate.WaitAsync(r => r.Text == "continue.", "queued current request");
            current.Complete("继续。");
            await scheduler.FlushAsync(CancellationToken.None);

            Check(store.Snapshot().Single(x => x.SegmentId == "p").TranslationText == "",
                "cancelled previous sentence was translated");
            Check(store.Snapshot().Single(x => x.SegmentId == "c").TranslationText == "继续。",
                "queued current translation was starved by cancellation");
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }

    private static async Task TimeoutReleasesSlotAndLateResultRejected()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config(timeout: 1), "zh");
        try
        {
            scheduler.Schedule(store.ApplySource(session, Source("slow", 1, "slow one.", true, 0))!);
            var slow = await gate.WaitAsync(r => r.Text == "slow one.", "slow request");
            await WaitUntilAsync(() => store.Snapshot().Single(x => x.SegmentId == "slow").TranslationError is not null,
                "timeout did not surface a translation error", 5000);
            Check(store.Snapshot().Single(x => x.SegmentId == "slow").TranslationError!.Contains("超时"),
                "timeout error message was not recorded");
            await WaitUntilAsync(() => scheduler.ActiveSlotCount == 0 && scheduler.TrackedJobCount == 0,
                "timeout did not release its slot or job");

            scheduler.Schedule(store.ApplySource(session, Source("next", 1, "next one.", true, 1))!);
            var next = await gate.WaitAsync(r => r.Text == "next one.", "post-timeout request");
            next.Complete("下一个。");
            await scheduler.FlushAsync(CancellationToken.None);
            Check(store.Snapshot().Single(x => x.SegmentId == "next").TranslationText == "下一个。",
                "timeout permanently poisoned the scheduler");

            slow.Complete("迟到结果");
            await WaitUntilAsync(() => TranslationRequestGate.Outstanding == 0,
                "abandoned timeout request was not released from accounting");
            await scheduler.FlushAsync(CancellationToken.None);
            Check(store.Snapshot().Single(x => x.SegmentId == "slow").TranslationText == "",
                "late timeout result committed");
            Check(store.Snapshot().Single(x => x.SegmentId == "next").TranslationText == "下一个。",
                "late timeout result corrupted a later translation");
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }

    private static async Task UncooperativeProviderDisposeConcurrent()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config(), "zh");
        try
        {
            scheduler.Schedule(store.ApplySource(session, Source("u1", 1, "stuck one.", true, 0))!);
            scheduler.Schedule(store.ApplySource(session, Source("u2", 1, "stuck two.", true, 1))!);
            await gate.WaitForCountAsync(2);

            var dispose1 = scheduler.DisposeAsync().AsTask();
            var dispose2 = scheduler.DisposeAsync().AsTask();
            await Task.WhenAll(dispose1, dispose2).WaitAsync(TimeSpan.FromSeconds(4));

            Check(scheduler.TrackedJobCount == 0 && scheduler.ActiveSlotCount == 0 &&
                  scheduler.WaitingJobCount == 0, "dispose left jobs, slots, or waiters behind");
            await WaitUntilAsync(() => scheduler.TrackedTaskCount == 0,
                "dispose left completed tasks in the tracking set");
            Check(store.Snapshot().All(x => x.TranslationText == ""), "dispose committed a translation");
            Check(store.Snapshot().All(x => x.TranslationError is null), "dispose attached an error");

            bool rejected = false;
            try { scheduler.Schedule(store.ApplySource(session, Source("after", 1, "after dispose.", true, 2))!); }
            catch (ObjectDisposedException) { rejected = true; }
            Check(rejected, "schedule after dispose was accepted");

            gate.CompleteAll("迟到");
            await WaitUntilAsync(() => TranslationRequestGate.Outstanding == 0,
                "uncooperative calls were not released after disposal");
            Check(store.Snapshot().All(x => x.TranslationText == ""), "late uncooperative results committed");
        }
        finally
        {
            gate.CompleteAll("cleanup");
            await scheduler.DisposeAsync();
        }
    }

    private static async Task GlobalPhysicalRequestCap()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var schedulers = new List<TranslationScheduler>();
        var scheduler = new TranslationScheduler(store, gate, Config(timeout: 30), "zh");
        schedulers.Add(scheduler);
        try
        {
            int index = 0;
            // Per-scheduler physical capacity is two. The process-wide cap must
            // also survive disposing/reconfiguring eight distinct schedulers.
            for (int pair = 0; pair < 8; pair++)
            {
                string firstId = $"cap{index}";
                string secondId = $"cap{index + 1}";
                scheduler.Schedule(store.ApplySource(session, Source(firstId, 1, $"cap message {firstId}.", true, index))!);
                scheduler.Schedule(store.ApplySource(session, Source(secondId, 1, $"cap message {secondId}.", true, index + 1))!);
                index += 2;
                await gate.WaitForCountAsync(index);
                await scheduler.DisposeAsync();
                scheduler = new TranslationScheduler(store, gate, Config(timeout: 30), "zh");
                schedulers.Add(scheduler);
            }

            Check(gate.TotalCalls == 16, $"expected 16 abandoned physical requests, got {gate.TotalCalls}");
            scheduler.Schedule(store.ApplySource(session, Source("cap-overflow", 1, "cap overflow.", true, index++))!);
            await scheduler.FlushAsync(CancellationToken.None);
            Check(gate.TotalCalls == 16, "the 17th physical request escaped the global cap");
            Check(store.Snapshot().Single(x => x.SegmentId == "cap-overflow").TranslationError is not null,
                "capped request did not fail closed");

            gate.CompleteAll("late");
            await WaitUntilAsync(() => TranslationRequestGate.Outstanding == 0,
                "abandoned request accounting did not return to zero");

            scheduler.Schedule(store.ApplySource(session, Source("cap-recovery", 1, "cap recovery.", true, index))!);
            var recovery = await gate.WaitAsync(r => r.Text == "cap recovery.", "post-cap recovery request");
            recovery.Complete("恢复");
            await scheduler.FlushAsync(CancellationToken.None);
            Check(store.Snapshot().Single(x => x.SegmentId == "cap-recovery").TranslationText == "恢复",
                "scheduler did not recover after the global cap drained");
        }
        finally
        {
            gate.CompleteAll("cleanup");
            foreach (var instance in schedulers) await instance.DisposeAsync();
            await WaitUntilAsync(() => TranslationRequestGate.Outstanding == 0,
                "global request accounting leaked after cleanup", 5000);
        }
    }

    private static async Task AtomicCommitFramesConsistent()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config(context: false), "zh");
        int commits = 0;
        var violations = new List<string>();
        try
        {
            var sources = new List<CaptionSegment>();
            for (int i = 0; i < 10; i++)
                sources.Add(store.ApplySource(session, Source($"atomic{i}", 1, $"atomic sentence {i}.", true, i))!);
            foreach (var source in sources)
                scheduler.Schedule(source);

            store.Changed += () =>
            {
                lock (violations)
                {
                    commits++;
                    foreach (var row in store.Snapshot().Where(x => x.TranslationText.Length > 0))
                    {
                        if (row.TranslationRevision != row.Revision)
                            violations.Add($"{row.SegmentId}: text revision {row.TranslationRevision} != {row.Revision}");
                        if (row.TranslationText != "译:" + row.SegmentId)
                            violations.Add($"{row.SegmentId}: unexpected text '{row.TranslationText}'");
                    }
                }
            };

            for (int i = 0; i < 10; i++)
            {
                await WaitUntilAsync(() => gate.Calls.Any(x => !x.IsCompleted), $"request {i} was not dispatched");
                var pending = gate.Calls.Where(x => !x.IsCompleted).ToList();
                var call = pending[^1];
                string id = call.Request.SegmentId;
                call.Complete("译:" + id);
                await WaitUntilAsync(() => store.Snapshot().Single(x => x.SegmentId == id).TranslationText == "译:" + id,
                    $"atomic commit for {id} was not visible");
            }
            await scheduler.FlushAsync(CancellationToken.None);

            Check(violations.Count == 0, string.Join("; ", violations));
            Check(commits == 10, $"expected exactly 10 atomic commits, got {commits}");
            var snapshot = store.Snapshot();
            Check(snapshot.Count == 10 && snapshot.All(x =>
                    x.TranslationText == "译:" + x.SegmentId && x.TranslationRevision == x.Revision),
                "final snapshot was not fully committed");
            Check(scheduler.TrackedJobCount == 0 && scheduler.ActiveSlotCount == 0 && scheduler.WaitingJobCount == 0,
                "normal completion leaked scheduler state");
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }

    private static async Task PipelineDisposeDuringTranslation()
    {
        var audio = new TestAudioSource();
        var gate = new GateTranslator();
        var pipeline = new CaptionPipeline(audio, new TestAsrProvider(), gate,
            new() { Translation = new() { DebounceMilliseconds = 0 } });
        try
        {
            await pipeline.StartAsync();
            audio.Push();
            var call = await gate.WaitAsync(_ => true, "pipeline translation request");
            await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));

            call.Complete("晚期译文");
            await WaitUntilAsync(() => TranslationRequestGate.Outstanding == 0,
                "pipeline dispose did not release request accounting");
            Check(pipeline.Store.Snapshot().All(x => x.TranslationText == ""),
                "pipeline dispose allowed a late translation commit");
            Check(pipeline.Telemetry.Snapshot().Any(x => x.Outcome == TelemetryOutcome.Cancelled),
                "pipeline dispose did not record cancellation telemetry");
        }
        finally
        {
            try { await pipeline.DisposeAsync(); } catch { }
            gate.CompleteAll("cleanup");
        }
    }
}

internal sealed class GateCall
{
    private readonly GateTranslator _owner;
    private readonly TaskCompletionSource<string> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal GateCall(GateTranslator owner, TranslationRequest request)
    {
        _owner = owner;
        Request = request;
    }

    internal TranslationRequest Request { get; }
    internal Task<string> Task => _completion.Task;
    internal bool IsCompleted => _completion.Task.IsCompleted;

    internal bool Complete(string text)
    {
        if (!_completion.TrySetResult(text)) return false;
        _owner.ReleaseActive();
        return true;
    }

    internal bool Fail(Exception error)
    {
        if (!_completion.TrySetException(error)) return false;
        _owner.ReleaseActive();
        return true;
    }
}

internal sealed class GateTranslator : ITranslationProvider
{
    private readonly object _lock = new();
    private readonly List<GateCall> _calls = [];
    private int _active;
    private int _maxActive;

    internal int TotalCalls { get { lock (_lock) return _calls.Count; } }
    internal int MaxActive { get { lock (_lock) return _maxActive; } }
    internal IReadOnlyList<GateCall> Calls { get { lock (_lock) return _calls.ToArray(); } }

    public Task<string> TranslateAsync(TranslationRequest request, CancellationToken token)
    {
        lock (_lock)
        {
            _active++;
            if (_active > _maxActive) _maxActive = _active;
            var call = new GateCall(this, request);
            _calls.Add(call);
            return call.Task;
        }
    }

    internal void ReleaseActive() => Interlocked.Decrement(ref _active);

    internal async Task<GateCall> WaitAsync(Func<TranslationRequest, bool> predicate, string description,
        int timeoutMs = 5000)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds <= timeoutMs)
        {
            GateCall? match;
            lock (_lock)
                match = _calls.FirstOrDefault(x => !x.IsCompleted && predicate(x.Request));
            if (match is not null) return match;
            await Task.Delay(5);
        }
        string seen;
        lock (_lock)
            seen = string.Join(" | ", _calls.Select(x =>
                $"'{x.Request.Text}' lookahead='{x.Request.Lookahead ?? ""}' completed={x.IsCompleted}"));
        throw new TimeoutException($"Timed out waiting for {description}. Seen: {seen}");
    }

    internal async Task WaitForCountAsync(int count, int timeoutMs = 5000)
    {
        var stopwatch = Stopwatch.StartNew();
        while (TotalCalls < count)
        {
            if (stopwatch.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"Expected {count} translation calls, got {TotalCalls}");
            await Task.Delay(5);
        }
    }

    internal void CompleteAll(string text)
    {
        foreach (var call in Calls)
            call.Complete(text);
    }
}
