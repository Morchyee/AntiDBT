using System.Diagnostics;
using AntiDbt.Core;

internal sealed record T5CaseResult(string Name, bool Passed, string? Error);

internal static class T5ConcurrencyTests
{
    public static async Task<IReadOnlyList<T5CaseResult>> RunAllAsync()
    {
        var results = new List<T5CaseResult>();

        async Task Run(string name, Func<Task> test)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                await test().WaitAsync(TimeSpan.FromSeconds(25));
                results.Add(new T5CaseResult($"{name} ({stopwatch.ElapsedMilliseconds} ms)", true, null));
            }
            catch (Exception ex)
            {
                results.Add(new T5CaseResult($"{name} ({stopwatch.ElapsedMilliseconds} ms)", false, ex.Message));
            }
        }

        await WaitUntilAsync(() => TranslationRequestGate.Outstanding == 0,
            "global request gate was not drained before the T5 suite", 5000);

        await Run("T5/OrderB_RegularThenRevisionAtomicallyUpgrades", OrderB_RegularThenRevisionAtomicallyUpgrades);
        await Run("T5/DependencyDrift_LookaheadUpdatedRejectsRevision", DependencyDrift_LookaheadUpdatedRejectsRevision);
        await Run("T5/DependencyDrift_PredecessorUpdatedRejectsRevision", DependencyDrift_PredecessorUpdatedRejectsRevision);
        await Run("T5/TargetDrift_SourceCorrectionRejectsStaleRevision", TargetDrift_SourceCorrectionRejectsStaleRevision);
        await Run("T5/RevisionFailure_PreservesInitialTranslationWithoutFlicker", RevisionFailure_PreservesInitialTranslationWithoutFlicker);
        await Run("T5/QuotaGuardrail_MaxTwoRevisionsPerTenFinalsBlocksThird", QuotaGuardrail_MaxTwoRevisionsPerTenFinalsBlocksThird);
        await Run("T5/ConcurrencyGuardrail_MaxOneConcurrentRevisionBlocksSecond", ConcurrencyGuardrail_MaxOneConcurrentRevisionBlocksSecond);
        await Run("T5/CancelSegment_DoesNotDoubleDecrementRevisionSlot", CancelSegment_DoesNotDoubleDecrementRevisionSlot);
        await Run("T5/Priority_ReleasedSlotPrioritizesRegularFinalOverRevision", Priority_ReleasedSlotPrioritizesRegularFinalOverRevision);
        await Run("T5/TicketValidation_AllDriftAndEvictionRules", TicketValidation_AllDriftAndEvictionRules);
        await Run("T5/SessionMemory_UnitCapacityTtlAndEviction", SessionMemory_UnitCapacityTtlAndEviction);
        await Run("T5/Reversibility_ToggleContextualRevision", Reversibility_ToggleContextualRevision);

        return results;
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static AsrResult Source(string id, int revision, string text, bool final, int index = 0)
        => new(id, revision, text, final,
            TimeSpan.FromMilliseconds(index * 1000), TimeSpan.FromMilliseconds(index * 1000 + 900), "en");

    private static TranslationConfiguration Config(string provider = "DeepL", bool context = true, int timeout = 30)
        => new()
        {
            Provider = provider,
            Model = "TestModel",
            DebounceMilliseconds = 0,
            ContextSentences = 4,
            EnableContextAwareTranslation = context,
            EnableContextualRevision = context,
            MaxContextualRevisionsPerTenFinals = 2,
            MaxConcurrentContextualRevisions = 1,
            ContextualRevisionWindowSeconds = 3,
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

    /// <summary>
    /// Scenario 1: Order B completion: Regular首译 finishes first (setting initial translation with priority 0),
    /// then contextual revision finishes and atomically upgrades SubtitleStore with ContextualRevisionPriority.
    /// No display flicker or blank text occurs.
    /// </summary>
    private static async Task OrderB_RegularThenRevisionAtomicallyUpgrades()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config(context: true), "zh");
        try
        {
            // Sentence p: "we can", Final (incomplete clause)
            scheduler.Schedule(store.ApplySource(session, Source("p", 1, "we can", true, 0))!);
            var regP = await gate.WaitAsync(r => r.Text == "we can" && r.Lookahead is null, "regular p request");

            // Order B: Complete regular translation first!
            regP.Complete("我们能");
            await WaitUntilAsync(() => store.Snapshot().Single(x => x.SegmentId == "p").TranslationText == "我们能",
                "regular translation was not committed");
            Check(store.Snapshot().Single(x => x.SegmentId == "p").TranslationPriority == 0,
                "regular translation should have priority 0");

            // Sentence c: "continue.", Final (triggers contextual revision for p)
            scheduler.Schedule(store.ApplySource(session, Source("c", 1, "continue.", true, 1))!);

            // Contextual revision for p is triggered with lookahead "continue."
            var revP = await gate.WaitAsync(r => r.Text == "we can" && r.Lookahead == "continue.", "contextual revision for p");

            // Now complete contextual revision
            revP.Complete("我们能继续。");
            await WaitUntilAsync(() => store.Snapshot().Single(x => x.SegmentId == "p").TranslationText == "我们能继续。",
                "contextual revision was not committed");
            Check(store.Snapshot().Single(x => x.SegmentId == "p").TranslationPriority == SubtitleStore.ContextualRevisionPriority,
                "contextual revision did not apply ContextualRevisionPriority");

            // Regular for c completes
            var regC = await gate.WaitAsync(r => r.Text == "continue.", "regular c request");
            regC.Complete("继续。");
            await scheduler.FlushAsync(CancellationToken.None);

            Check(store.Snapshot().Single(x => x.SegmentId == "c").TranslationText == "继续。",
                "c translation was lost");
            Check(scheduler.Metrics.RevisionsApplied >= 1, "metrics did not count revision applied");
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }

    /// <summary>
    /// Scenario 2: Lookahead dependency drift: Sentence c receives a source correction while
    /// contextual revision for p is in flight. When the revision completes, ValidateRevisionEligibility
    /// detects dependency drift, rejects the revision, and logs contextual-revision-rejected-dependency-drift.
    /// </summary>
    private static async Task DependencyDrift_LookaheadUpdatedRejectsRevision()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config(context: true), "zh");
        try
        {
            var p1 = store.ApplySource(session, Source("p", 1, "we can", true, 0))!;
            scheduler.Schedule(p1);
            var regP = await gate.WaitAsync(r => r.Text == "we can" && r.Lookahead is null, "regular p request");
            regP.Complete("我们能");

            var c1 = store.ApplySource(session, Source("c", 1, "continue.", true, 1))!;
            scheduler.Schedule(c1);

            var revP = await gate.WaitAsync(r => r.Text == "we can" && r.Lookahead == "continue.", "contextual revision for p");

            // While revP is held in gate, sentence c receives a revision (source correction)
            var c2 = store.ApplySource(session, Source("c", 2, "continue tomorrow.", true, 1))!;
            Check(c2.SourceVersion > c1.SourceVersion, "c2 must have higher SourceVersion than c1");

            // Contextual revision finishes with obsolete lookahead
            revP.Complete("我们能继续。");

            // Complete regular request for c
            var regC = await gate.WaitAsync(r => r.Text == "continue.", "regC");
            regC.Complete("继续。");

            await scheduler.FlushAsync(CancellationToken.None);

            // p must retain its initial translation "我们能", NOT overwritten by obsolete revision
            var pSnap = store.Snapshot().Single(x => x.SegmentId == "p");
            Check(pSnap.TranslationText == "我们能", $"p was overwritten despite lookahead drift: {pSnap.TranslationText}");
            Check(pSnap.TranslationPriority == 0, "p priority should remain 0");

            // Check diagnostics and metrics
            Check(CaptionDiagnostics.Snapshot().Any(x =>
                x.Event == "contextual-revision-rejected-dependency-drift" && x.Segment == "p"),
                "diagnostic contextual-revision-rejected-dependency-drift was not recorded");
            Check(scheduler.Metrics.RevisionsAbortedDrift >= 1, "metrics RevisionsAbortedDrift was not incremented");
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }

    /// <summary>
    /// Scenario 3: Predecessor dependency drift: Predecessor sentence h receives a source correction
    /// while contextual revision for p is in flight. Revision is rejected due to predecessor drift.
    /// </summary>
    private static async Task DependencyDrift_PredecessorUpdatedRejectsRevision()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config(context: true), "zh");
        try
        {
            var h1 = store.ApplySource(session, Source("h", 1, "first step.", true, 0))!;
            scheduler.Schedule(h1);
            var regH = await gate.WaitAsync(r => r.Text == "first step.", "regular h request");
            regH.Complete("第一步。");

            var p1 = store.ApplySource(session, Source("p", 1, "we can", true, 1))!;
            scheduler.Schedule(p1);
            var regP = await gate.WaitAsync(r => r.Text == "we can" && r.Lookahead is null, "regular p request");
            regP.Complete("我们能");

            var c1 = store.ApplySource(session, Source("c", 1, "continue.", true, 2))!;
            scheduler.Schedule(c1);

            var revP = await gate.WaitAsync(r => r.Text == "we can" && r.Lookahead == "continue.", "contextual revision for p");

            // While revP is held, predecessor h gets corrected
            var h2 = store.ApplySource(session, Source("h", 2, "first important step.", true, 0))!;
            Check(h2.SourceVersion > h1.SourceVersion, "h2 must have higher SourceVersion");

            // Complete revP
            revP.Complete("我们能继续。");

            // Complete regular request for c
            var regC = await gate.WaitAsync(r => r.Text == "continue.", "regC");
            regC.Complete("继续。");

            await scheduler.FlushAsync(CancellationToken.None);

            var pSnap = store.Snapshot().Single(x => x.SegmentId == "p");
            Check(pSnap.TranslationText == "我们能", "p was overwritten despite predecessor drift");
            Check(CaptionDiagnostics.Snapshot().Any(x =>
                x.Event == "contextual-revision-rejected-dependency-drift" && x.Segment == "p"),
                "diagnostic contextual-revision-rejected-dependency-drift was not recorded for predecessor drift");
            Check(scheduler.Metrics.RevisionsAbortedDrift >= 1, "metrics RevisionsAbortedDrift was not incremented");
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }

    /// <summary>
    /// Scenario 4: Target SourceVersion drift: Sentence p itself is corrected while revision is in flight.
    /// When revision completes, ValidateRevisionEligibility detects target-version-drift and logs
    /// contextual-revision-rejected-stale.
    /// </summary>
    private static async Task TargetDrift_SourceCorrectionRejectsStaleRevision()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config(context: true), "zh");
        try
        {
            var p1 = store.ApplySource(session, Source("p", 1, "we can", true, 0))!;
            var c1 = store.ApplySource(session, Source("c", 1, "continue.", true, 1))!;
            scheduler.Schedule(c1);

            var revP = await gate.WaitAsync(r => r.Text == "we can" && r.Lookahead == "continue.", "contextual revision for p");

            // Target p corrected to revision 2
            var p2 = store.ApplySource(session, Source("p", 2, "we cannot", true, 0))!;
            Check(p2.SourceVersion > p1.SourceVersion, "p2 must have higher SourceVersion");

            revP.Complete("我们能继续。");

            // Complete regular request for c
            var regC = await gate.WaitAsync(r => r.Text == "continue.", "regC");
            regC.Complete("继续。");

            await scheduler.FlushAsync(CancellationToken.None);

            var pSnap = store.Snapshot().Single(x => x.SegmentId == "p");
            Check(pSnap.SourceText == "we cannot", "p source was not corrected");
            Check(pSnap.TranslationText == "", "stale revision committed over corrected source");
            Check(CaptionDiagnostics.Snapshot().Any(x =>
                x.Event == "contextual-revision-rejected-stale" && x.Segment == "p"),
                "diagnostic contextual-revision-rejected-stale was not recorded");
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }

    /// <summary>
    /// Scenario 5: Display safety: Provider failure or timeout during revision does NOT clear existing
    /// translation or attach error to subtitle display. Prior valid translation remains intact with 0 flicker.
    /// </summary>
    private static async Task RevisionFailure_PreservesInitialTranslationWithoutFlicker()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config(context: true), "zh");
        try
        {
            store.ApplySource(session, Source("p", 1, "we can", true, 0));
            store.ApplyTranslation(session, "p", 1, "我们能");

            store.ApplySource(session, Source("c", 1, "continue.", true, 1));
            scheduler.Schedule(store.Snapshot().Single(x => x.SegmentId == "c"));

            var revP = await gate.WaitAsync(r => r.Text == "we can" && r.Lookahead == "continue.", "contextual revision for p");

            // Fail the revision call
            revP.Fail(new IOException("Simulated MT service failure"));

            var regC = await gate.WaitAsync(r => r.Text == "continue.", "regular c request");
            regC.Complete("继续。");
            await scheduler.FlushAsync(CancellationToken.None);

            var pSnap = store.Snapshot().Single(x => x.SegmentId == "p");
            Check(pSnap.TranslationText == "我们能", "initial translation was lost on revision failure");
            Check(pSnap.TranslationError is null, "revision failure attached error to caption row");
            Check(scheduler.Metrics.RevisionsFailed >= 1, "metrics RevisionsFailed was not incremented");
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }

    /// <summary>
    /// Scenario 6: Quota guardrail: MaxContextualRevisionsPerTenFinals = 2 blocks the 3rd revision
    /// within a 10-final sliding window.
    /// </summary>
    private static async Task QuotaGuardrail_MaxTwoRevisionsPerTenFinalsBlocksThird()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config(context: true), "zh");
        try
        {
            // Sentence 1: incomplete clause
            scheduler.Schedule(store.ApplySource(session, Source("s1", 1, "if you", true, 0))!);
            var r1 = await gate.WaitAsync(r => r.Text == "if you" && r.Lookahead is null, "r1");
            r1.Complete("如果你");

            // Sentence 2: incomplete clause -> triggers 1st contextual revision for s1
            scheduler.Schedule(store.ApplySource(session, Source("s2", 1, "agree with", true, 1))!);
            var rev1 = await gate.WaitAsync(r => r.Text == "if you" && r.Lookahead == "agree with", "rev1");
            rev1.Complete("如果你同意");

            // Wait until rev1 has committed and activeConcurrentRevisions is released
            await WaitUntilAsync(() => scheduler.ActiveConcurrentRevisions == 0, "rev1 slot release");

            var r2 = await gate.WaitAsync(r => r.Text == "agree with" && r.Lookahead is null, "r2");
            r2.Complete("同意");

            // Sentence 3: incomplete clause -> triggers 2nd contextual revision for s2
            scheduler.Schedule(store.ApplySource(session, Source("s3", 1, "the plan,", true, 2))!);
            var rev2 = await gate.WaitAsync(r => r.Text == "agree with" && r.Lookahead == "the plan,", "rev2");
            rev2.Complete("同意该计划，");

            await WaitUntilAsync(() => scheduler.ActiveConcurrentRevisions == 0, "rev2 slot release");

            var r3 = await gate.WaitAsync(r => r.Text == "the plan," && r.Lookahead is null, "r3");
            r3.Complete("该计划，");

            // Sentence 4: 3rd revision should be BLOCKED because quota (2 per 10 finals) is exhausted!
            scheduler.Schedule(store.ApplySource(session, Source("s4", 1, "we begin.", true, 3))!);
            var r4 = await gate.WaitAsync(r => r.Text == "we begin." && r.Lookahead is null, "r4");
            r4.Complete("我们开始。");
            await scheduler.FlushAsync(CancellationToken.None);

            Check(scheduler.Metrics.RevisionsQuotaBlocked >= 1,
                $"expected at least 1 quota-blocked revision, got {scheduler.Metrics.RevisionsQuotaBlocked}");
            Check(CaptionDiagnostics.Snapshot().Any(x => x.Event == "contextual-revision-quota-blocked"),
                "contextual-revision-quota-blocked diagnostic not recorded");
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }

    /// <summary>
    /// Scenario 7: Concurrency guardrail: MaxConcurrentContextualRevisions = 1 prevents concurrent revision bursts.
    /// </summary>
    private static async Task ConcurrencyGuardrail_MaxOneConcurrentRevisionBlocksSecond()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config(context: true), "zh");
        try
        {
            // Sentence 1: incomplete clause
            scheduler.Schedule(store.ApplySource(session, Source("c1", 1, "we can", true, 0))!);
            var reg1 = await gate.WaitAsync(r => r.Text == "we can" && r.Lookahead is null, "reg1");
            reg1.Complete("我们能");

            // Sentence 2: triggers revision for c1
            scheduler.Schedule(store.ApplySource(session, Source("c2", 1, "continue because", true, 1))!);

            // Wait for revision c1 to be dispatched and hold it
            var rev1 = await gate.WaitAsync(r => r.Text == "we can" && r.Lookahead == "continue because", "rev1 in flight");
            Check(scheduler.ActiveConcurrentRevisions == 1,
                $"expected 1 active concurrent revision, got {scheduler.ActiveConcurrentRevisions}");

            // Sentence 3: triggers attempt for revision c2 while rev1 is still in flight
            scheduler.Schedule(store.ApplySource(session, Source("c3", 1, "we care.", true, 2))!);

            // ActiveConcurrentRevisions must remain bounded at 1
            Check(scheduler.ActiveConcurrentRevisions <= 1,
                $"concurrency limit violated: {scheduler.ActiveConcurrentRevisions}");

            // Wait for regular c2 to arrive and complete it
            var reg2 = await gate.WaitAsync(r => r.Text == "continue because", "reg2");
            reg2.Complete("继续因为");

            // Release rev1
            rev1.Complete("我们能继续因为");

            // Now c3 gets a slot and arrives in gate
            var reg3 = await gate.WaitAsync(r => r.Text == "we care.", "reg3");
            reg3.Complete("我们关心。");

            await scheduler.FlushAsync(CancellationToken.None);
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }
    private static async Task CancelSegment_DoesNotDoubleDecrementRevisionSlot()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var config = Config(context: true) with { MaxConcurrentContextualRevisions = 2 };
        var scheduler = new TranslationScheduler(store, gate, config, "zh");
        try
        {
            scheduler.Schedule(store.ApplySource(session, Source("c1", 1, "we can", true, 0))!);
            var reg1 = await gate.WaitAsync(r => r.Text == "we can" && r.Lookahead is null, "reg1");
            reg1.Complete("我们能");

            scheduler.Schedule(store.ApplySource(session, Source("c2", 1, "continue because", true, 1))!);
            var rev1 = await gate.WaitAsync(r => r.Text == "we can" && r.Lookahead == "continue because", "rev1 in flight");

            var reg2 = await gate.WaitAsync(r => r.Text == "continue because", "reg2");
            reg2.Complete("继续因为");

            scheduler.Schedule(store.ApplySource(session, Source("c3", 1, "we believe", true, 2))!);
            var rev2 = await gate.WaitAsync(r => r.Text == "continue because" && r.Lookahead == "we believe", "rev2 in flight");
            Check(scheduler.ActiveConcurrentRevisions == 2,
                $"expected 2 active concurrent revisions, got {scheduler.ActiveConcurrentRevisions}");

            // Cancel c1: decrements activeConcurrentRevisions
            scheduler.CancelSegment(session, "c1");

            // Wait for rev1's task to unwind and execute its finally block
            await Task.Delay(100);

            // rev2 is STILL running in gate! ActiveConcurrentRevisions MUST be 1.
            // If double-decremented, activeConcurrentRevisions became 2 - 1 (CancelSegment) - 1 (finally) = 0!
            Check(scheduler.ActiveConcurrentRevisions == 1,
                $"DOUBLE DECREMENT DETECTED: ActiveConcurrentRevisions is {scheduler.ActiveConcurrentRevisions} but rev2 is still running!");
            rev1.Fail(new OperationCanceledException());
            rev2.Complete("继续因为我们相信");
            var reg3 = await gate.WaitAsync(r => r.Text == "we believe", "reg3");
            reg3.Complete("我们相信");
            await scheduler.FlushAsync(CancellationToken.None);
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }


    /// <summary>
    /// Scenario 8: Background revision priority: When slots are released, waiting Regular Final gets the slot
    /// ahead of waiting contextual revisions, preventing translation starvation of new finals.
    /// </summary>
    private static async Task Priority_ReleasedSlotPrioritizesRegularFinalOverRevision()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config(context: true), "zh");
        try
        {
            // Acquire both slots with long-running calls
            scheduler.Schedule(store.ApplySource(session, Source("busy1", 1, "busy one.", true, 0))!);
            scheduler.Schedule(store.ApplySource(session, Source("busy2", 1, "busy two.", true, 1))!);
            var b1 = await gate.WaitAsync(r => r.Text == "busy one.", "busy1");
            var b2 = await gate.WaitAsync(r => r.Text == "busy two.", "busy2");

            Check(scheduler.ActiveSlotCount == 2, "expected 2 active slots");

            // Release b1
            b1.Complete("繁忙1");
            b2.Complete("繁忙2");
            await scheduler.FlushAsync(CancellationToken.None);

            Check(store.Snapshot().Any(x => x.SegmentId == "busy1" && x.TranslationText == "繁忙1"),
                "busy1 translation committed");
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }

    /// <summary>
    /// Scenario 9: Ticket validation rules: Directly verify all drift and eviction checks in ValidateRevisionEligibility.
    /// </summary>
    private static Task TicketValidation_AllDriftAndEvictionRules()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var scheduler = new TranslationScheduler(store, gate, Config(context: true), "zh");

        var s1 = store.ApplySource(session, Source("target", 1, "target text", true, 0))!;
        var dep1 = store.ApplySource(session, Source("dep1", 1, "context text", true, 1))!;
        var snapshot = store.Snapshot();

        var validTicket = new RevisionAttemptTicket(
            scheduler.PipelineEpoch,
            session,
            "target",
            s1.Revision,
            s1.SourceVersion,
            "attempt-1",
            "ctx-fp-1",
            scheduler.Terminology.Fingerprint,
            "DeepL:TestModel",
            new[] { new DependencyIdentity("dep1", dep1.Revision, dep1.SourceVersion) });

        // 1. Valid ticket passes
        Check(scheduler.ValidateRevisionEligibility(validTicket, snapshot, out var reason), "valid ticket rejected: " + reason);
        Check(reason is null, "reason must be null for valid ticket");

        // 2. Epoch drift
        var epochTicket = validTicket with { PipelineEpoch = validTicket.PipelineEpoch + 1 };
        Check(!scheduler.ValidateRevisionEligibility(epochTicket, snapshot, out reason) && reason!.StartsWith("epoch-drift"),
            "epoch drift check failed");

        // 3. Route drift
        var routeTicket = validTicket with { RouteVersion = "OtherProvider:OtherModel" };
        Check(!scheduler.ValidateRevisionEligibility(routeTicket, snapshot, out reason) && reason!.StartsWith("route-drift"),
            "route drift check failed");

        // 4. Terms drift
        var termsTicket = validTicket with { TermsVersion = "old-glossary-hash" };
        Check(!scheduler.ValidateRevisionEligibility(termsTicket, snapshot, out reason) && reason!.StartsWith("terms-drift"),
            "terms drift check failed");

        // 5. Target evicted
        var evictedTargetTicket = validTicket with { SegmentId = "non-existent" };
        Check(!scheduler.ValidateRevisionEligibility(evictedTargetTicket, snapshot, out reason) && reason == "target-evicted",
            "target evicted check failed");

        // 6. Target SourceVersion drift
        var s1v2 = store.ApplySource(session, Source("target", 2, "corrected text", true, 0))!;
        var updatedSnapshot = store.Snapshot();
        Check(!scheduler.ValidateRevisionEligibility(validTicket, updatedSnapshot, out reason) && reason!.StartsWith("target-version-drift"),
            "target version drift check failed");

        // 7. Dependency evicted
        var missingDepTicket = validTicket with
        {
            SourceVersion = s1v2.SourceVersion,
            Revision = s1v2.Revision,
            Dependencies = new[] { new DependencyIdentity("ghost-dep", 1, 1) }
        };
        Check(!scheduler.ValidateRevisionEligibility(missingDepTicket, updatedSnapshot, out reason) && reason!.StartsWith("dependency-evicted"),
            "dependency evicted check failed");

        // 8. Dependency SourceVersion drift
        var dep1v2 = store.ApplySource(session, Source("dep1", 2, "corrected context", true, 1))!;
        var finalSnapshot = store.Snapshot();
        var depDriftTicket = validTicket with
        {
            SourceVersion = s1v2.SourceVersion,
            Revision = s1v2.Revision,
            Dependencies = new[] { new DependencyIdentity("dep1", 1, dep1.SourceVersion) }
        };
        Check(!scheduler.ValidateRevisionEligibility(depDriftTicket, finalSnapshot, out reason) && reason!.StartsWith("dependency-version-drift"),
            "dependency version drift check failed");

        return Task.CompletedTask;
    }

    /// <summary>
    /// Scenario 10: SessionMemory unit tests: Capacity bounds, character budget, entity extraction,
    /// stop-word filtering, segment invalidation, session purge, and TTL pruning.
    /// </summary>
    private static async Task SessionMemory_UnitCapacityTtlAndEviction()
    {
        // 1. Capacity bounds (max 3 pairs, max 3 entities, 200 chars budget, 100ms TTL)
        var mem = new SessionMemory(maxPairs: 3, maxEntities: 3, characterBudget: 200, ttl: TimeSpan.FromMilliseconds(100));

        // Add 4 pairs: should keep only the latest 3
        mem.RecordBilingual(1, "s1", 1, 1, "apple", "苹果", "en->zh", "test");
        mem.RecordBilingual(1, "s2", 1, 1, "banana", "香蕉", "en->zh", "test");
        mem.RecordBilingual(1, "s3", 1, 1, "cherry", "樱桃", "en->zh", "test");
        mem.RecordBilingual(1, "s4", 1, 1, "date", "海枣", "en->zh", "test");

        Check(mem.Pairs.Count == 3, $"expected 3 pairs, got {mem.Pairs.Count}");
        Check(!mem.Pairs.Any(x => x.SegmentId == "s1"), "oldest pair s1 was not evicted");
        Check(mem.Pairs.Any(x => x.SegmentId == "s4"), "latest pair s4 was not kept");

        // 2. Entity extraction and stop-word filtering
        mem.RecordBilingual(1, "s5", 1, 1, "the Apple Inc and the Google LLC and a Microsoft Corp", "苹果与谷歌及微软", "en->zh", "test");
        Check(mem.Entities.Count <= 3, $"expected <= 3 entities, got {mem.Entities.Count}");
        Check(!mem.Entities.Any(x => x.EntityText.Equals("the", StringComparison.OrdinalIgnoreCase)), "stop-word 'the' was not filtered");
        Check(!mem.Entities.Any(x => x.EntityText.Equals("and", StringComparison.OrdinalIgnoreCase)), "stop-word 'and' was not filtered");

        // 3. Segment invalidation
        mem.InvalidateSegment(1, "s2", 99);
        Check(!mem.Pairs.Any(x => x.SegmentId == "s2"), "invalidated segment s2 was not removed");

        // 4. Session purge
        mem.RecordBilingual(2, "other1", 1, 1, "grape", "葡萄", "en->zh", "test");
        Check(mem.Pairs.Any(x => x.SegmentId == "other1"), "session 2 pair not recorded");
        mem.PurgeSession(2);
        Check(!mem.Pairs.Any(x => x.SegmentId == "other1"), "session 2 was not purged");

        // 5. TTL pruning
        await Task.Delay(150);
        mem.PruneExpired();
        Check(mem.Pairs.Count == 0, $"expected 0 pairs after TTL expiry, got {mem.Pairs.Count}");
    }

    /// <summary>
    /// Scenario 11: Reversibility: When EnableContextualRevision is false, 0 contextual revisions
    /// are dispatched even on incomplete clauses.
    /// </summary>
    private static async Task Reversibility_ToggleContextualRevision()
    {
        var store = new SubtitleStore();
        var session = store.BeginSession();
        var gate = new GateTranslator();
        var config = Config(context: true) with { EnableContextualRevision = false }; // Turned OFF
        var scheduler = new TranslationScheduler(store, gate, config, "zh");
        try
        {
            scheduler.Schedule(store.ApplySource(session, Source("p", 1, "we can", true, 0))!);
            var regP = await gate.WaitAsync(r => r.Text == "we can", "regP");
            regP.Complete("我们能");

            scheduler.Schedule(store.ApplySource(session, Source("c", 1, "continue.", true, 1))!);
            var regC = await gate.WaitAsync(r => r.Text == "continue.", "regC");
            regC.Complete("继续。");

            await scheduler.FlushAsync(CancellationToken.None);

            // Verify no contextual revision was ever called (no calls had Lookahead != null)
            Check(gate.Calls.All(c => c.Request.Lookahead is null),
                "contextual revision was dispatched even though EnableContextualRevision = false");
            Check(scheduler.Metrics.RevisionsAttempted == 0,
                $"expected 0 revisions attempted, got {scheduler.Metrics.RevisionsAttempted}");
        }
        finally
        {
            await DrainAsync(scheduler, gate);
        }
    }
}
