using System.Diagnostics;
namespace AntiDbt.Core;

public sealed record DependencyIdentity(string SegmentId, int Revision, long SourceVersion);

public sealed record RevisionAttemptTicket(
    long PipelineEpoch,
    long SessionId,
    string SegmentId,
    int Revision,
    long SourceVersion,
    string AttemptId,
    string ContextFingerprint,
    string TermsVersion,
    string RouteVersion,
    IReadOnlyList<DependencyIdentity> Dependencies);

public sealed class TranslationMetrics
{
    private long _totalRequests;
    private long _cacheHits;
    private long _revisionsAttempted;
    private long _revisionsApplied;
    private long _revisionsRejected;
    private long _revisionsAbortedDrift;
    private long _revisionsQuotaBlocked;
    private long _revisionsCancelled;
    private long _revisionsFailed;

    public long TotalRequests => Interlocked.Read(ref _totalRequests);
    public long CacheHits => Interlocked.Read(ref _cacheHits);
    public long RevisionsAttempted => Interlocked.Read(ref _revisionsAttempted);
    public long RevisionsApplied => Interlocked.Read(ref _revisionsApplied);
    public long RevisionsRejected => Interlocked.Read(ref _revisionsRejected);
    public long RevisionsAbortedDrift => Interlocked.Read(ref _revisionsAbortedDrift);
    public long RevisionsQuotaBlocked => Interlocked.Read(ref _revisionsQuotaBlocked);
    public long RevisionsCancelled => Interlocked.Read(ref _revisionsCancelled);
    public long RevisionsFailed => Interlocked.Read(ref _revisionsFailed);

    internal void IncrementRequests() => Interlocked.Increment(ref _totalRequests);
    internal void IncrementCacheHits() => Interlocked.Increment(ref _cacheHits);
    internal void IncrementRevisionsAttempted() => Interlocked.Increment(ref _revisionsAttempted);
    internal void IncrementRevisionsApplied() => Interlocked.Increment(ref _revisionsApplied);
    internal void IncrementRevisionsRejected() => Interlocked.Increment(ref _revisionsRejected);
    internal void IncrementRevisionsAbortedDrift() => Interlocked.Increment(ref _revisionsAbortedDrift);
    internal void IncrementRevisionsQuotaBlocked() => Interlocked.Increment(ref _revisionsQuotaBlocked);
    internal void IncrementRevisionsCancelled() => Interlocked.Increment(ref _revisionsCancelled);
    internal void IncrementRevisionsFailed() => Interlocked.Increment(ref _revisionsFailed);
}

public sealed partial class TranslationScheduler : IAsyncDisposable
{
    long droppedJobs;
    public long DroppedJobs => Interlocked.Read(ref droppedJobs);

    private enum JobKind
    {
        Regular,
        ContextualRevision,
        DisplayGroupRevision
    }

    private sealed class Job
    {
        public readonly JobKind Kind;
        public readonly long SessionId;
        public readonly string SegmentId;
        public CaptionSegment Latest;
        public readonly long TargetSourceVersion;
        public readonly string? LookaheadSegmentId;
        public readonly long? LookaheadSourceVersion;
        public readonly CancellationTokenSource Cancellation = new();
        public bool Backfill;
        public CancellationTokenSource? Attempt;
        public readonly TranslationDisplayGroupSnapshot? DisplayGroupTicket;
        public readonly string[] Context;
        public readonly string? LookaheadText;
        public readonly RevisionAttemptTicket? RevisionTicket;
        private int _revisionSlotReleased;
        public bool TryReleaseRevisionSlot() => Interlocked.Exchange(ref _revisionSlotReleased, 1) == 0;

        public Job(CaptionSegment latest, JobKind kind = JobKind.Regular,
            long targetSourceVersion = 0, string? lookaheadSegmentId = null,
            long? lookaheadSourceVersion = null, TranslationDisplayGroupSnapshot? ticket = null,
            string[]? context = null, string? lookaheadText = null,
            RevisionAttemptTicket? revisionTicket = null)
        {
            Latest = latest;
            Kind = kind;
            SessionId = latest.SessionId;
            SegmentId = latest.SegmentId;
            TargetSourceVersion = targetSourceVersion > 0 ? targetSourceVersion : latest.SourceVersion;
            LookaheadSegmentId = lookaheadSegmentId;
            LookaheadSourceVersion = lookaheadSourceVersion;
            DisplayGroupTicket = ticket;
            Context = context ?? Array.Empty<string>();
            LookaheadText = lookaheadText;
            RevisionTicket = revisionTicket;
        }
    }
    readonly SubtitleStore store; readonly ITranslationProvider provider; readonly TranslationConfiguration configured;
    volatile TranslationConfiguration settings; readonly string target;
    readonly TerminologyService terminology;
    readonly SessionMemory memory;
    readonly TranslationMetrics metrics = new();
    long pipelineEpoch = 1;
    int activeConcurrentRevisions;
    int recentFinalsCount;
    int recentRevisionsInWindow;
    readonly object sync = new();
    readonly List<(Job Job, TaskCompletionSource Ready)> waiting = new();
    int activeSlots;
    readonly Dictionary<(long SessionId, string SegmentId, JobKind Kind), Job> jobs = new();
    readonly HashSet<Task> tasks = new();
    // Logical cancellation ends a job, not an uncooperative provider request.
    // These leases survive cancellation/session changes until the raw task ends.
    readonly SemaphoreSlim physicalRequests = new(2, 2);
    readonly SemaphoreSlim physicalRevisions;
    readonly Dictionary<string, string> cache = new();
    readonly PipelineTelemetryCollector? telemetry;
    bool disposed;
    Task? disposeTask;
    long _rateLimitCooldownUntilTimestamp;
    ProviderErrorKind? _terminalErrorKind;

    public bool IsRateLimited(out TimeSpan remaining)
    {
        long now = Stopwatch.GetTimestamp();
        long until = Interlocked.Read(ref _rateLimitCooldownUntilTimestamp);
        if (now < until)
        {
            remaining = TimeSpan.FromSeconds((double)(until - now) / Stopwatch.Frequency);
            return true;
        }
        remaining = TimeSpan.Zero;
        return false;
    }

    public bool HasTerminalError(out ProviderErrorKind? errorKind)
    {
        lock (sync) errorKind = _terminalErrorKind;
        return errorKind is not null;
    }

    public void ResetTerminalError()
    {
        lock (sync) _terminalErrorKind = null;
    }

    private static double? ComputeTotalPipelineMs(CaptionSegment segment)
    {
        if (segment.AudioCapturedTimestamp.HasValue)
        {
            var elapsed = Stopwatch.GetElapsedTime(segment.AudioCapturedTimestamp.Value).TotalMilliseconds;
            return elapsed >= 0 ? elapsed : null;
        }
        if (segment.ReceivedTimestamp > 0)
        {
            return (segment.QueueWaitMs ?? 0) + (segment.AsrLatencyMs ?? 0) + Stopwatch.GetElapsedTime(segment.ReceivedTimestamp).TotalMilliseconds;
        }
        return null;
    }

    private static readonly HashSet<string> s_trailingConjunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "and", "or", "but", "so", "for", "nor", "yet", "because", "although", "though",
        "while", "whereas", "if", "unless", "since", "as", "after", "before", "once",
        "supposing", "provided", "providing"
    };

    private static readonly HashSet<string> s_trailingPrepositions = new(StringComparer.OrdinalIgnoreCase)
    {
        "with", "for", "to", "in", "on", "at", "by", "from", "about", "into",
        "through", "during", "between", "under", "over", "without", "per", "of",
        "against", "among", "toward", "towards", "upon", "within", "like"
    };

    private static readonly HashSet<string> s_trailingAuxiliaries = new(StringComparer.OrdinalIgnoreCase)
    {
        "is", "are", "was", "were", "am", "be", "been", "being",
        "have", "has", "had", "do", "does", "did",
        "will", "would", "shall", "should", "can", "could", "may", "might", "must"
    };

    private static readonly HashSet<string> s_trailingDeterminers = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "this", "that", "these", "those",
        "my", "your", "his", "her", "its", "our", "their", "each", "every", "some", "any"
    };

    private static readonly HashSet<string> s_trailingSubordinators = new(StringComparer.OrdinalIgnoreCase)
    {
        "which", "who", "whom", "whose", "whether", "where", "when", "whenever", "wherever", "how", "why"
    };

    private static readonly HashSet<string> s_trailingPronouns = new(StringComparer.OrdinalIgnoreCase)
    {
        "we", "i", "you", "he", "she", "it", "they"
    };

    public static bool IsIncompleteClause(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return false;
        char lastChar = trimmed[^1];
        if (lastChar is '.' or '?' or '!' or '。' or '？' or '！') return false;
        if (lastChar is ',' or ';' or ':' or '-' or '…') return true;

        var words = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return false;

        var lastWord = words[^1].Trim(',', ';', ':', '-', '\"', '\'').ToLowerInvariant();
        if (s_trailingConjunctions.Contains(lastWord)) return true;
        if (s_trailingPrepositions.Contains(lastWord)) return true;
        if (s_trailingAuxiliaries.Contains(lastWord)) return true;
        if (s_trailingDeterminers.Contains(lastWord)) return true;
        if (s_trailingSubordinators.Contains(lastWord)) return true;
        if (words.Length >= 2 && s_trailingPronouns.Contains(lastWord)) return true;

        return false;
    }

    private readonly HashSet<(long SessionId, string SegmentId)> _retranslated = new();
    private readonly HashSet<(long SessionId, string SegmentId)> _translatedWithLookahead = new();

    private void TryTriggerContextualRevision(CaptionSegment current)
    {
        if (!settings.EnableContextAwareTranslation || !settings.EnableContextualRevision || settings.ContextSentences == 0 ||
            settings.LookaheadCharacterBudget <= 0 || settings.MaxConcurrentContextualRevisions <= 0 ||
            settings.MaxContextualRevisionsPerTenFinals <= 0 || IsRateLimited(out _)) return;
        var snapshot = store.Snapshot();
        var currentLive = FindCurrent(snapshot, current);
        if (currentLive is null) return;
        var previous = FindPreviousFinal(snapshot, currentLive);
        if (previous is null || previous.SourceText == currentLive.SourceText || !IsIncompleteClause(previous.SourceText)) return;
        var lookaheadOfPrev = FindLookahead(snapshot, previous);
        if (lookaheadOfPrev is null ||
            lookaheadOfPrev.SessionId != currentLive.SessionId ||
            lookaheadOfPrev.SegmentId != currentLive.SegmentId ||
            lookaheadOfPrev.SourceVersion != currentLive.SourceVersion)
            return;

        if (previous.ReceivedTimestamp > 0)
        {
            var elapsedSec = Stopwatch.GetElapsedTime(previous.ReceivedTimestamp).TotalSeconds;
            if (elapsedSec > settings.ContextualRevisionWindowSeconds)
            {
                CaptionDiagnostics.Record("semantic", "contextual-revision-window-expired", previous.SessionId, previous.SegmentId, previous.Revision, detail: $"elapsedSec={elapsedSec:F1}");
                return;
            }
        }

        lock (sync)
        {
            if (disposed || _terminalErrorKind is not null) return;
            if (activeConcurrentRevisions >= settings.MaxConcurrentContextualRevisions)
            {
                metrics.IncrementRevisionsQuotaBlocked();
                CaptionDiagnostics.Record("semantic", "contextual-revision-concurrency-blocked", current.SessionId, current.SegmentId, current.Revision);
                return;
            }

            if (recentRevisionsInWindow >= settings.MaxContextualRevisionsPerTenFinals)
            {
                metrics.IncrementRevisionsQuotaBlocked();
                CaptionDiagnostics.Record("semantic", "contextual-revision-quota-blocked", current.SessionId, current.SegmentId, current.Revision, detail: $"recentRevisions={recentRevisionsInWindow}");
                return;
            }

            if (_retranslated.Count >= 500) _retranslated.Clear();
            if (_translatedWithLookahead.Count >= 500) _translatedWithLookahead.Clear();
            if (_translatedWithLookahead.Contains((previous.SessionId, previous.SegmentId)) || !_retranslated.Add((previous.SessionId, previous.SegmentId)))
                return;

            activeConcurrentRevisions++;
            recentRevisionsInWindow++;
            metrics.IncrementRevisionsAttempted();

            // Reservation and registration must be atomic with cancellation.
            // Otherwise CancelPending can reset the count before this job exists.
            Job revisionJob;
            if (!supportsContext)
            {
                var ticket = store.TryPrepareTranslationDisplayGroup(new[] { previous, currentLive });
                if (ticket is null)
                {
                    activeConcurrentRevisions--;
                    return;
                }
                revisionJob = new Job(previous, JobKind.DisplayGroupRevision, previous.SourceVersion,
                    currentLive.SegmentId, currentLive.SourceVersion, ticket);
            }
            else
            {
                var contextSelection = TranslationContextSelector.Select(snapshot, previous, settings.ContextSentences,
                    settings.ContextCharacterBudget, terminology.Glossary);
                contextSelection = AddMemory(previous, contextSelection);
                var prevContext = contextSelection.Sentences.ToArray();
                string safeLookahead = TranslationContextSelector.SafeHead(currentLive.SourceText, settings.LookaheadCharacterBudget);

                var dependencies = new List<DependencyIdentity>();
                foreach (var item in contextSelection.ToSnapshot().Items)
                {
                    if (!string.IsNullOrEmpty(item.SegmentId))
                        dependencies.Add(new DependencyIdentity(item.SegmentId, item.Revision, item.SourceVersion));
                }
                dependencies.Add(new DependencyIdentity(currentLive.SegmentId, currentLive.Revision, currentLive.SourceVersion));

                var revisionTicket = new RevisionAttemptTicket(
                    Interlocked.Read(ref pipelineEpoch),
                    previous.SessionId,
                    previous.SegmentId,
                    previous.Revision,
                    previous.SourceVersion,
                    Guid.NewGuid().ToString("N"),
                    contextSelection.Fingerprint,
                    terminology.Fingerprint,
                    $"{settings.Provider}:{settings.Model}",
                    dependencies);

                revisionJob = new Job(previous, JobKind.ContextualRevision, previous.SourceVersion,
                    currentLive.SegmentId, currentLive.SourceVersion, context: prevContext, lookaheadText: safeLookahead,
                    revisionTicket: revisionTicket);
            }

            var key = (previous.SessionId, previous.SegmentId, revisionJob.Kind);
            if (jobs.Remove(key, out var oldJob))
            {
                oldJob.Cancellation.Cancel();
                if (oldJob.TryReleaseRevisionSlot())
                    activeConcurrentRevisions = Math.Max(0, activeConcurrentRevisions - 1);
            }
            jobs.Add(key, revisionJob);
            var revisionTask = revisionJob.Kind == JobKind.DisplayGroupRevision
                ? ProcessDisplayGroupRevisionAsync(revisionJob)
                : ProcessContextualRevisionAsync(revisionJob);
            tasks.Add(revisionTask);
            _ = revisionTask.ContinueWith(done => { lock (sync) tasks.Remove(done); }, TaskScheduler.Default);
        }
    }

    private async Task<string> ExecutePhysicalAsync(Job job, TranslationRequest request, CancellationToken token)
    {
        bool revision = job.Kind != JobKind.Regular;
        if (revision) await physicalRevisions.WaitAsync(token);
        try
        {
            await physicalRequests.WaitAsync(token);
        }
        catch
        {
            if (revision) physicalRevisions.Release();
            throw;
        }

        Task<string> requestTask;
        bool enteredGlobalGate = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (HasTerminalError(out var stopped) && stopped.HasValue)
                throw new ProviderException(stopped.Value, "翻译服务已暂停，请检查配置");
            if (IsRateLimited(out var cooldown))
                throw new ProviderException(ProviderErrorKind.RateLimited, "翻译服务限流中", cooldown);
            if (!TranslationRequestGate.TryEnter())
                throw new IOException("Translation plugin did not release requests.");
            enteredGlobalGate = true;
            metrics.IncrementRequests();
            requestTask = provider.TranslateAsync(request with { SchedulerManaged = true }, token)
                ?? throw new IOException("Translation provider returned no task.");
        }
        catch
        {
            if (enteredGlobalGate) TranslationRequestGate.Exit();
            physicalRequests.Release();
            if (revision) physicalRevisions.Release();
            throw;
        }
        // A stuck provider should retain only its leases, not this scheduler/store.
        var requestGate = physicalRequests;
        var revisionGate = revision ? physicalRevisions : null;
        _ = requestTask.ContinueWith(t =>
        {
            TranslationRequestGate.Exit();
            requestGate.Release();
            revisionGate?.Release();
            if (t.IsFaulted) _ = t.Exception;
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        var text = await requestTask.WaitAsync(token);
        if (string.IsNullOrWhiteSpace(text))
            throw new IOException("Translation service returned empty text.");
        return text;
    }

    private async Task ProcessDisplayGroupRevisionAsync(Job job)
    {
        await Task.Yield();
        var token = job.Cancellation.Token;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        lock (sync) job.Attempt = attempt;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
            await AcquireSlotAsync(job, deadline.Token);
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                var ticket = job.DisplayGroupTicket!;
                var m0 = ticket.Members[0];
                var m1 = ticket.Members[1];
                string combinedSource = m0.SourceText + " " + m1.SourceText;
                var req = new TranslationRequest(m0.SessionId, m0.SegmentId, m0.Revision, combinedSource, m0.Language, target, Array.Empty<string>())
                {
                    Glossary = terminology.MatchBounded(settings.MaxGlossaryMatches, settings.GlossaryCharacterBudget, combinedSource)
                };
                string combinedTranslation = await ExecuteTranslateWithAccountingAsync(job, req, deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(combinedTranslation))
                {
                    bool applied = store.AssignTranslationDisplayGroup(ticket, combinedTranslation);
                    if (applied)
                    {
                        metrics.IncrementRevisionsApplied();
                        CaptionDiagnostics.Record("semantic", "display-group-applied", m0.SessionId, m0.SegmentId, m0.Revision,
                            sourceLength: combinedSource.Length, translationLength: combinedTranslation.Length, detail: m1.SegmentId,
                            sourceText: combinedSource, translationText: combinedTranslation);
                    }
                    else
                    {
                        metrics.IncrementRevisionsRejected();
                        CaptionDiagnostics.Record("semantic", "display-group-rejected", m0.SessionId, m0.SegmentId, m0.Revision,
                            sourceLength: combinedSource.Length, translationLength: combinedTranslation.Length, detail: m1.SegmentId,
                            sourceText: combinedSource, translationText: combinedTranslation);
                    }
                }
            }
            finally
            {
                ReleaseSlot();
            }
        }
        catch (OperationCanceledException)
        {
            metrics.IncrementRevisionsCancelled();
        }
        catch (Exception ex)
        {
            metrics.IncrementRevisionsFailed();
            CaptionDiagnostics.Record("semantic", "revision-failed", job.SessionId, job.SegmentId, job.Latest.Revision, detail: ex.Message);
        }
        finally
        {
            lock (sync)
            {
                if (job.TryReleaseRevisionSlot())
                    activeConcurrentRevisions = Math.Max(0, activeConcurrentRevisions - 1);
                job.Attempt = null;
                var key = (job.SessionId, job.SegmentId, JobKind.DisplayGroupRevision);
                if (jobs.TryGetValue(key, out var active) && ReferenceEquals(active, job))
                    jobs.Remove(key);
                job.Cancellation.Dispose();
            }
        }
    }

    private async Task ProcessContextualRevisionAsync(Job job)
    {
        await Task.Yield();
        var token = job.Cancellation.Token;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        lock (sync) job.Attempt = attempt;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
            await AcquireSlotAsync(job, deadline.Token);
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                var dispatchSnapshot = store.Snapshot();
                if (!ValidateRevisionEligibility(job.RevisionTicket, dispatchSnapshot, out var preRejectReason))
                {
                    metrics.IncrementRevisionsAbortedDrift();
                    string eventName = preRejectReason?.StartsWith("target-version-drift") == true || preRejectReason == "target-evicted"
                        ? "contextual-revision-rejected-stale"
                        : "contextual-revision-rejected-dependency-drift";
                    CaptionDiagnostics.Record("semantic", eventName, job.SessionId, job.SegmentId, job.Latest.Revision, detail: preRejectReason);
                    return;
                }

                var req = new TranslationRequest(job.SessionId, job.SegmentId, job.Latest.Revision, job.Latest.SourceText,
                    job.Latest.Language, target, job.Context, job.LookaheadText)
                {
                    Glossary = terminology.MatchBounded(settings.MaxGlossaryMatches, settings.GlossaryCharacterBudget, [job.Latest.SourceText, .. job.Context, job.LookaheadText])
                };
                string revised = await ExecuteTranslateWithAccountingAsync(job, req, deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(revised))
                {
                    string? postRejectReason = null;
                    bool applied = store.ApplyContextualRevision(
                        job.SessionId,
                        job.SegmentId,
                        job.Latest.Revision,
                        job.TargetSourceVersion,
                        revised,
                        SubtitleStore.ContextualRevisionPriority,
                        liveRows => ValidateRevisionEligibility(job.RevisionTicket, liveRows, out postRejectReason));
                    if (applied)
                    {
                        metrics.IncrementRevisionsApplied();
                        if (settings.EnableSessionMemory)
                        {
                            var liveSeg = store.Snapshot().FirstOrDefault(x => x.SessionId == job.SessionId && x.SegmentId == job.SegmentId);
                            if (liveSeg is not null && liveSeg.SourceVersion == job.TargetSourceVersion)
                            {
                                memory.RecordBilingual(job.SessionId, job.SegmentId, job.Latest.Revision, job.TargetSourceVersion,
                                    job.Latest.SourceText, revised, job.Latest.Language + "->" + target,
                                    $"{settings.Provider}:{settings.Model}");
                            }
                        }
                        CaptionDiagnostics.Record("semantic", "contextual-revision-applied", job.SessionId, job.SegmentId, job.Latest.Revision,
                            sourceLength: job.Latest.SourceText.Length, translationLength: revised.Length, detail: $"triggeredBy={job.LookaheadSegmentId}",
                            sourceText: job.Latest.SourceText, translationText: revised, lookahead: job.LookaheadText);
                    }
                    else
                    {
                        if (postRejectReason is not null)
                        {
                            metrics.IncrementRevisionsAbortedDrift();
                            string eventName = postRejectReason.StartsWith("target-version-drift") || postRejectReason == "target-evicted"
                                ? "contextual-revision-rejected-stale"
                                : "contextual-revision-rejected-dependency-drift";
                            CaptionDiagnostics.Record("semantic", eventName, job.SessionId, job.SegmentId, job.Latest.Revision, detail: postRejectReason);
                        }
                        else
                        {
                            metrics.IncrementRevisionsRejected();
                            CaptionDiagnostics.Record("semantic", "contextual-revision-rejected-stale", job.SessionId, job.SegmentId, job.Latest.Revision,
                                detail: $"targetVersion={job.TargetSourceVersion}");
                        }
                    }
                }
            }
            finally
            {
                ReleaseSlot();
            }
        }
        catch (OperationCanceledException)
        {
            metrics.IncrementRevisionsCancelled();
        }
        catch (Exception ex)
        {
            metrics.IncrementRevisionsFailed();
            CaptionDiagnostics.Record("semantic", "revision-failed", job.SessionId, job.SegmentId, job.Latest.Revision, detail: ex.Message);
        }
        finally
        {
            lock (sync)
            {
                if (job.TryReleaseRevisionSlot())
                    activeConcurrentRevisions = Math.Max(0, activeConcurrentRevisions - 1);
                job.Attempt = null;
                var key = (job.SessionId, job.SegmentId, JobKind.ContextualRevision);
                if (jobs.TryGetValue(key, out var active) && ReferenceEquals(active, job))
                    jobs.Remove(key);
                job.Cancellation.Dispose();
            }
        }
    }

    internal bool ValidateRevisionEligibility(
        RevisionAttemptTicket? ticket,
        IReadOnlyList<CaptionSegment> snapshot,
        out string? reason)
    {
        if (ticket is null)
        {
            reason = "missing-ticket";
            return false;
        }

        if (Interlocked.Read(ref pipelineEpoch) != ticket.PipelineEpoch)
        {
            reason = $"epoch-drift:expected={ticket.PipelineEpoch},actual={Interlocked.Read(ref pipelineEpoch)}";
            return false;
        }

        string currentRoute = $"{settings.Provider}:{settings.Model}";
        if (!string.Equals(ticket.RouteVersion, currentRoute, StringComparison.Ordinal))
        {
            reason = $"route-drift:expected={ticket.RouteVersion},actual={currentRoute}";
            return false;
        }

        if (!string.Equals(ticket.TermsVersion, terminology.Fingerprint, StringComparison.Ordinal))
        {
            reason = $"terms-drift:expected={ticket.TermsVersion},actual={terminology.Fingerprint}";
            return false;
        }

        var target = snapshot.FirstOrDefault(x => x.SessionId == ticket.SessionId && x.SegmentId == ticket.SegmentId);
        if (target is null)
        {
            reason = "target-evicted";
            return false;
        }
        if (target.SourceVersion != ticket.SourceVersion || target.Revision != ticket.Revision)
        {
            reason = $"target-version-drift:expectedSV={ticket.SourceVersion},actualSV={target.SourceVersion}";
            return false;
        }

        foreach (var dep in ticket.Dependencies)
        {
            var liveDep = snapshot.FirstOrDefault(x => x.SessionId == ticket.SessionId && x.SegmentId == dep.SegmentId);
            if (liveDep is null)
            {
                reason = $"dependency-evicted:{dep.SegmentId}";
                return false;
            }
            if (liveDep.SourceVersion != dep.SourceVersion)
            {
                reason = $"dependency-version-drift:{dep.SegmentId}:expectedSV={dep.SourceVersion},actualSV={liveDep.SourceVersion}";
                return false;
            }
        }

        reason = null;
        return true;
    }

    public LatencyMonitor RequestLatency { get; } = new();
    public SessionMemory Memory => memory;
    public TranslationMetrics Metrics => metrics;
    public TerminologyService Terminology => terminology;
    internal int ActiveConcurrentRevisions { get { lock (sync) return activeConcurrentRevisions; } }
    internal long PipelineEpoch => Interlocked.Read(ref pipelineEpoch);
    public event Action<string>? Error;
    public TranslationScheduler(SubtitleStore store, ITranslationProvider provider, TranslationConfiguration settings, string target, PipelineTelemetryCollector? telemetry = null)
    {
        this.store = store;
        this.provider = provider;
        configured = settings;
        supportsContext = provider.SupportsContext ?? TranslationSchedulingPolicy.AcceptsContext(settings.Provider);
        this.settings = settings = TranslationSchedulingPolicy.Resolve(settings, supportsContext);
        this.target = target;
        physicalRevisions = new SemaphoreSlim(Math.Max(1, settings.MaxConcurrentContextualRevisions));
        this.telemetry = telemetry;
        terminology = new TerminologyService(settings.Glossary);
        memory = new SessionMemory(
            settings.SessionMemoryMaxPairs,
            settings.SessionMemoryMaxEntities,
            settings.SessionMemoryCharacterBudget,
            TimeSpan.FromSeconds(settings.SessionMemoryTtlSeconds));
    }
    public void Schedule(CaptionSegment segment)
    {
        var actual = store.Find(segment.SessionId, segment.SegmentId);
        if (actual is null || actual.Revision != segment.Revision ||
            actual.SourceVersion != segment.SourceVersion || actual.IsFinal != segment.IsFinal ||
            (actual.TranslationText.Length > 0 && actual.TranslationRevision == actual.Revision))
            return;
        if (settings.Mode == TranslationMode.Economy && !segment.IsFinal)
        {
            CancelSegment(segment.SessionId, segment.SegmentId);
            return;
        }
        lock (sync)
        {
            if (jobs.TryGetValue((segment.SessionId, segment.SegmentId, JobKind.Regular), out var active) &&
                active.Latest.SourceVersion >= segment.SourceVersion) return;
        }
        if (settings.EnableSessionMemory)
        {
            memory.InvalidateSegment(segment.SessionId, segment.SegmentId, segment.SourceVersion);
        }
        if (segment.IsFinal)
        {
            lock (sync)
            {
                recentFinalsCount++;
                if (recentFinalsCount > 10)
                {
                    recentFinalsCount = 1;
                    recentRevisionsInWindow = 0;
                }
            }
            TryTriggerContextualRevision(segment);
        }
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var key = (segment.SessionId, segment.SegmentId, JobKind.Regular);
            if (string.IsNullOrWhiteSpace(segment.SourceText))
            {
                CancelSegment(segment.SessionId, segment.SegmentId);
                return;
            }
            if (jobs.TryGetValue(key, out var current))
            {
                if (current.Latest.SourceVersion >= segment.SourceVersion) return;
                bool preempt = segment.IsFinal && (!current.Latest.IsFinal || !IsSourceIdentityEqual(segment, current.Latest));
                current.Backfill = false;
                current.Latest = segment;
                if (preempt) current.Attempt?.Cancel();
                return;
            }
            // Preemptively cancel any pending revisions for this segment if regular source arrived
            if (jobs.Remove((segment.SessionId, segment.SegmentId, JobKind.ContextualRevision), out var activeRev))
            {
                activeRev.Cancellation.Cancel();
                if (activeRev.TryReleaseRevisionSlot())
                    activeConcurrentRevisions = Math.Max(0, activeConcurrentRevisions - 1);
            }
            if (jobs.Remove((segment.SessionId, segment.SegmentId, JobKind.DisplayGroupRevision), out var activeGrp))
            {
                activeGrp.Cancellation.Cancel();
                if (activeGrp.TryReleaseRevisionSlot())
                    activeConcurrentRevisions = Math.Max(0, activeConcurrentRevisions - 1);
            }

            if (jobs.Count >= 128)
            {
                Interlocked.Increment(ref droppedJobs);
                var oldest = jobs.First();
                oldest.Value.Cancellation.Cancel();
                jobs.Remove(oldest.Key);
            }
            var job = new Job(segment, JobKind.Regular);
            jobs.Add(key, job);
            var task = ProcessAsync(job);
            tasks.Add(task);
            _ = task.ContinueWith(done => { lock (sync) tasks.Remove(done); }, TaskScheduler.Default);
        }
    }
    public void SetMode(TranslationMode mode) =>
        settings = TranslationSchedulingPolicy.Resolve(configured with { Mode = mode }, supportsContext);

    // Keep at most one manual job queued. Never evict live work to repair history.
    public async Task<int> BackfillAsync(IReadOnlyList<CaptionSegment> rows, CancellationToken token)
    {
        int completed = 0;
        var epoch = PipelineEpoch;
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (IsRateLimited(out _) || HasTerminalError(out _) || epoch != PipelineEpoch) break;
            if (string.IsNullOrWhiteSpace(row.SourceText) || row.TranslationText.Length != 0) continue;
            Task task;
            Job job;
            lock (sync)
            {
                if (disposed || jobs.Count >= 128 || epoch != PipelineEpoch) break;
                var key = (row.SessionId, row.SegmentId, JobKind.Regular);
                if (jobs.ContainsKey(key) || store.Find(row.SessionId, row.SegmentId) is not { } live ||
                    live.SourceVersion != row.SourceVersion || live.TranslationText.Length != 0) continue;
                job = new Job(live) { Backfill = true };
                jobs.Add(key, job);
                task = ProcessAsync(job);
                tasks.Add(task);
            }
            using var registration = token.Register(() =>
            {
                lock (sync)
                    if (job.Backfill && jobs.GetValueOrDefault((row.SessionId, row.SegmentId, JobKind.Regular)) == job)
                        job.Cancellation.Cancel();
            });
            try { await task.ConfigureAwait(false); }
            finally { lock (sync) tasks.Remove(task); }
            if (store.Find(row.SessionId, row.SegmentId) is { } updated &&
                updated.SourceVersion == row.SourceVersion && updated.TranslationText.Length > 0) completed++;
        }
        return completed;
    }

    async Task ProcessAsync(Job job)
    {
        await Task.Yield();
        var token = job.Cancellation.Token;
        CaptionSegment segment = job.Latest;
        try
        {
            while (true)
            {
                var settings = this.settings;
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                lock (sync)
                {
                    segment = job.Latest;
                    job.Attempt = attempt;
                }
                try
                {
                    // A fixed coalescing window never restarts on each incoming interim event.
                    if (!segment.IsFinal)
                    {
                        await Task.Delay(settings.DebounceMilliseconds, attempt.Token);
                    }
                    else if (supportsContext && settings.EnableContextAwareTranslation && settings.LookaheadCharacterBudget > 0 && IsIncompleteClause(segment.SourceText))
                    {
                        var waitSnapshot = store.Snapshot();
                        if (FindCurrent(waitSnapshot, segment) is null)
                        {
                            if (HandleStaleJob(job, segment))
                                continue;
                            return;
                        }

                        int waitMs = settings.SemanticWaitMilliseconds;
                        var nextSeg = FindLookahead(waitSnapshot, segment);
                        if (nextSeg is null && waitMs > 0)
                        {
                            CaptionDiagnostics.Record("semantic", "wait-for-lookahead", segment.SessionId, segment.SegmentId, segment.Revision,
                                detail: $"waitMs={waitMs}", sourceText: segment.SourceText);
                            try
                            {
                                await Task.Delay(waitMs, attempt.Token);
                            }
                            catch (OperationCanceledException) when (attempt.IsCancellationRequested && !token.IsCancellationRequested)
                            {
                                throw;
                            }
                        }
                    }
                    await AcquireSlotAsync(job, attempt.Token);
                    try
                    {
                        lock (sync)
                        {
                            attempt.Token.ThrowIfCancellationRequested();
                            segment = job.Latest;
                        }

                        var dispatchSnapshot = supportsContext && settings.EnableContextAwareTranslation ? store.Snapshot() : null;
                        if (store.Find(segment.SessionId, segment.SegmentId)?.SourceVersion != segment.SourceVersion)
                        {
                            if (HandleStaleJob(job, segment))
                                continue;
                            return;
                        }

                        if (HasTerminalError(out var terminalKind))
                        {
                            telemetry?.Record(new SegmentTelemetryRecord
                            {
                                SessionId = segment.SessionId,
                                SegmentId = segment.SegmentId,
                                Revision = segment.Revision,
                                IsFinal = segment.IsFinal,
                                Language = segment.Language,
                                QueueWaitMs = segment.QueueWaitMs,
                                AsrServiceMs = segment.AsrLatencyMs,
                                Outcome = TelemetryOutcome.Failed,
                                ErrorKind = terminalKind.ToString()
                            });
                            string msg = $"翻译服务配置异常 ({terminalKind})，请检查配置";
                            if (store.ApplyTranslationError(segment.SessionId, segment.SegmentId, segment.Revision, segment.SourceVersion, msg))
                                Error?.Invoke(msg);
                            return;
                        }
                        if (IsRateLimited(out var remaining) && remaining > TimeSpan.Zero)
                        {
                            if (!segment.IsFinal)
                                return;
                            telemetry?.Record(new SegmentTelemetryRecord
                            {
                                SessionId = segment.SessionId,
                                SegmentId = segment.SegmentId,
                                Revision = segment.Revision,
                                IsFinal = segment.IsFinal,
                                Language = segment.Language,
                                QueueWaitMs = segment.QueueWaitMs,
                                AsrServiceMs = segment.AsrLatencyMs,
                                Outcome = TelemetryOutcome.Failed,
                                ErrorKind = ProviderErrorKind.RateLimited.ToString()
                            });
                            string msg = $"翻译服务限流冷却中（剩余 {Math.Ceiling(remaining.TotalSeconds)} 秒）";
                            if (store.ApplyTranslationError(segment.SessionId, segment.SegmentId, segment.Revision, segment.SourceVersion, msg))
                                Error?.Invoke(msg);
                            return;
                        }
                        string[] context;
                        TranslationContextSelection? contextSelection = null;
                        if (supportsContext && settings.EnableContextAwareTranslation)
                        {
                            contextSelection = TranslationContextSelector.Select(dispatchSnapshot!, segment,
                                settings.ContextSentences, settings.ContextCharacterBudget, terminology.Glossary);
                            contextSelection = AddMemory(segment, contextSelection);
                            context = contextSelection.Sentences.ToArray();
                        }
                        else
                        {
                            context = [];
                        }

                        string? lookahead = null;
                        if (supportsContext && settings.EnableContextAwareTranslation)
                        {
                            var nextSeg = FindLookahead(dispatchSnapshot!, segment);
                            if (nextSeg is not null && settings.LookaheadCharacterBudget > 0)
                            {
                                lookahead = TranslationContextSelector.SafeHead(nextSeg.SourceText, settings.LookaheadCharacterBudget);
                                lock (sync) _translatedWithLookahead.Add((segment.SessionId, segment.SegmentId));
                                CaptionDiagnostics.Record("semantic", "lookahead-acquired", segment.SessionId, segment.SegmentId, segment.Revision,
                                    detail: nextSeg.SegmentId, sourceText: segment.SourceText, lookahead: lookahead);
                            }
                        }

                        var glossary = terminology.MatchBounded(settings.MaxGlossaryMatches, settings.GlossaryCharacterBudget, [segment.SourceText, .. context, lookahead]);
                        var key = TranslationCacheKey.Compute(segment.Language, target, segment.SourceText, context,
                            lookahead, terminology.Fingerprint);
                        string? text;
                        lock (sync)
                            cache.TryGetValue(key, out text);
                        if (text is not null)
                        {
                            metrics.IncrementCacheHits();
                            telemetry?.Record(new SegmentTelemetryRecord
                            {
                                SessionId = segment.SessionId,
                                SegmentId = segment.SegmentId,
                                Revision = segment.Revision,
                                IsFinal = segment.IsFinal,
                                Language = segment.Language,
                                QueueWaitMs = segment.QueueWaitMs,
                                AsrServiceMs = segment.AsrLatencyMs,
                                MtDebounceWaitMs = 0,
                                MtServiceMs = 0,
                                TotalPipelineMs = ComputeTotalPipelineMs(segment),
                                Outcome = TelemetryOutcome.CacheHit
                            });
                        }
                        else
                        {
                            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token);
                            deadline.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
                            var began = Stopwatch.GetTimestamp();
                            CaptionDiagnostics.Record("translation", "request-dispatched", segment.SessionId, segment.SegmentId, segment.Revision,
                                sourceLength: segment.SourceText.Length, detail: $"contextCount={context.Length};contextChars={context.Sum(x => x.Length)};glossaryCount={glossary.Count};hasLookahead={lookahead != null};isTruncated={contextSelection?.IsTruncated ?? false}",
                                sourceText: segment.SourceText, lookahead: lookahead);
                            text = await ShareAsync(key, job,
                                new(segment.SessionId, segment.SegmentId, segment.Revision, segment.SourceText, segment.Language, target, context, lookahead)
                                {
                                    Glossary = glossary,
                                    ContextSnapshot = contextSelection?.ToSnapshot() ?? new ContextSnapshot(
                                        context.Select(c => new ContextItem("", 0, 0, c, false)).ToArray(),
                                        ContextFingerprint.Compute(context, null),
                                        context.Sum(c => c.Length),
                                        false)
                                },
                                deadline.Token);
                            var serviceMs = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                            RequestLatency.Record(TimeSpan.FromMilliseconds(serviceMs));
                            CaptionDiagnostics.Record("translation", "response-received", segment.SessionId, segment.SegmentId, segment.Revision,
                                sourceLength: segment.SourceText.Length, translationLength: text.Length,
                                sourceText: segment.SourceText, translationText: text);
                            telemetry?.Record(new SegmentTelemetryRecord
                            {
                                SessionId = segment.SessionId,
                                SegmentId = segment.SegmentId,
                                Revision = segment.Revision,
                                IsFinal = segment.IsFinal,
                                Language = segment.Language,
                                QueueWaitMs = segment.QueueWaitMs,
                                AsrServiceMs = segment.AsrLatencyMs,
                                MtDebounceWaitMs = segment.IsFinal ? 0 : settings.DebounceMilliseconds,
                                MtServiceMs = serviceMs,
                                TotalPipelineMs = ComputeTotalPipelineMs(segment),
                                Outcome = TelemetryOutcome.Success
                            });
                            attempt.Token.ThrowIfCancellationRequested();
                        }
                        attempt.Token.ThrowIfCancellationRequested();
                        if (job.Backfill)
                            store.ApplyBackfill(segment, text);
                        else if (!store.ApplyTranslation(segment.SessionId, segment.SegmentId, segment.Revision, segment.SourceVersion, text))
                            store.ApplyProvisionalTranslation(segment.SessionId, segment.SegmentId, segment.Revision, segment.SourceText, text);
                        else if (settings.EnableSessionMemory && segment.IsFinal)
                        {
                            var liveSeg = store.Find(segment.SessionId, segment.SegmentId);
                            if (liveSeg is not null && liveSeg.SourceVersion == segment.SourceVersion)
                            {
                                memory.RecordBilingual(segment.SessionId, segment.SegmentId, segment.Revision, segment.SourceVersion,
                                    segment.SourceText, text, segment.Language + "->" + target,
                                    $"{settings.Provider}:{settings.Model}");
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        if (!attempt.IsCancellationRequested && !token.IsCancellationRequested &&
                            store.ApplyTranslationError(segment.SessionId, segment.SegmentId, segment.Revision, segment.SourceVersion, "翻译请求超时"))
                            Error?.Invoke("翻译请求超时，请检查服务或重试");
                        telemetry?.Record(new SegmentTelemetryRecord
                        {
                            SessionId = segment.SessionId,
                            SegmentId = segment.SegmentId,
                            Revision = segment.Revision,
                            IsFinal = segment.IsFinal,
                            Language = segment.Language,
                            QueueWaitMs = segment.QueueWaitMs,
                            AsrServiceMs = segment.AsrLatencyMs,
                            Outcome = attempt.IsCancellationRequested ? TelemetryOutcome.Cancelled : TelemetryOutcome.Failed,
                            ErrorKind = attempt.IsCancellationRequested ? null : "Timeout"
                        });
                    }
                    catch (ProviderException error) when (!token.IsCancellationRequested)
                    {
                        telemetry?.Record(new SegmentTelemetryRecord
                        {
                            SessionId = segment.SessionId,
                            SegmentId = segment.SegmentId,
                            Revision = segment.Revision,
                            IsFinal = segment.IsFinal,
                            Language = segment.Language,
                            QueueWaitMs = segment.QueueWaitMs,
                            AsrServiceMs = segment.AsrLatencyMs,
                            Outcome = TelemetryOutcome.Failed,
                            ErrorKind = error.Kind.ToString()
                        });
                        if (store.ApplyTranslationError(segment.SessionId, segment.SegmentId, segment.Revision, segment.SourceVersion, error.Message))
                            Error?.Invoke(error.Message);
                    }
                    catch (Exception) when (!token.IsCancellationRequested)
                    {
                        telemetry?.Record(new SegmentTelemetryRecord
                        {
                            SessionId = segment.SessionId,
                            SegmentId = segment.SegmentId,
                            Revision = segment.Revision,
                            IsFinal = segment.IsFinal,
                            Language = segment.Language,
                            QueueWaitMs = segment.QueueWaitMs,
                            AsrServiceMs = segment.AsrLatencyMs,
                            Outcome = TelemetryOutcome.Failed,
                            ErrorKind = "GenericFailure"
                        });
                        if (store.ApplyTranslationError(segment.SessionId, segment.SegmentId, segment.Revision, segment.SourceVersion, "翻译服务调用失败"))
                            Error?.Invoke("翻译服务调用失败，请检查密钥、权限、配额和网络");
                    }
                    finally { ReleaseSlot(); }
                }
                catch (OperationCanceledException) when (attempt.IsCancellationRequested && !token.IsCancellationRequested) { }
                finally { lock (sync) job.Attempt = null; }
                token.ThrowIfCancellationRequested();
                lock (sync)
                {
                    if (!attempt.IsCancellationRequested && IsSourceIdentityEqual(job.Latest, segment))
                    {
                        var key = (segment.SessionId, segment.SegmentId, JobKind.Regular);
                        if (jobs.TryGetValue(key, out var active) && ReferenceEquals(active, job))
                            jobs.Remove(key);
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            telemetry?.Record(new SegmentTelemetryRecord
            {
                SessionId = segment.SessionId,
                SegmentId = segment.SegmentId,
                Revision = segment.Revision,
                IsFinal = segment.IsFinal,
                Language = segment.Language,
                QueueWaitMs = segment.QueueWaitMs,
                AsrServiceMs = segment.AsrLatencyMs,
                Outcome = TelemetryOutcome.Cancelled
            });
            if (!token.IsCancellationRequested && store.ApplyTranslationError(segment.SessionId, segment.SegmentId, segment.Revision, segment.SourceVersion, "翻译请求超时"))
                Error?.Invoke("翻译请求超时，请检查服务或重试");
        }
        catch (Exception)
        {
            if (!token.IsCancellationRequested && store.ApplyTranslationError(segment.SessionId, segment.SegmentId, segment.Revision, segment.SourceVersion, "翻译服务调用失败"))
                Error?.Invoke("翻译服务调用失败，请检查密钥、权限、配额和网络");
        }
        finally
        {
            lock (sync)
            {
                var key = (segment.SessionId, segment.SegmentId, JobKind.Regular);
                if (jobs.TryGetValue(key, out var active) && ReferenceEquals(active, job))
                    jobs.Remove(key);
                job.Cancellation.Dispose();
            }
        }
    }
    async Task AcquireSlotAsync(Job job, CancellationToken token)
    {
        TaskCompletionSource ready;
        lock (sync)
        {
            token.ThrowIfCancellationRequested();
            if (activeSlots < 2 && waiting.Count == 0) { activeSlots++; return; }
            ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((job, ready));
        }
        try { await ready.Task.WaitAsync(token); }
        catch
        {
            bool granted;
            lock (sync) granted = waiting.RemoveAll(x => ReferenceEquals(x.Ready, ready)) == 0;
            if (granted) ReleaseSlot();
            throw;
        }
    }
    void ReleaseSlot()
    {
        lock (sync)
        {
            if (waiting.Count == 0) { activeSlots--; return; }
            int index = waiting.FindIndex(x => x.Job.Kind == JobKind.Regular && x.Job.Latest.IsFinal);
            if (index < 0) index = waiting.FindIndex(x => x.Job.Kind == JobKind.Regular);
            if (index < 0) index = 0;
            var next = waiting[index]; waiting.RemoveAt(index);
            next.Ready.TrySetResult();
        }
    }
    public void CancelSegment(long session, string id)
    {
        lock (sync)
        {
            foreach (var kind in (JobKind[])[JobKind.Regular, JobKind.ContextualRevision, JobKind.DisplayGroupRevision])
            {
                if (jobs.Remove((session, id, kind), out var job))
                {
                    job.Cancellation.Cancel();
                    if (kind == JobKind.ContextualRevision || kind == JobKind.DisplayGroupRevision)
                    {
                        if (job.TryReleaseRevisionSlot())
                            activeConcurrentRevisions = Math.Max(0, activeConcurrentRevisions - 1);
                    }
                }
            }
        }
    }
    public void CancelPending()
    {
        lock (sync)
            CancelPendingLocked();
    }

    private void CancelPendingLocked()
    {
        Interlocked.Increment(ref pipelineEpoch);
        foreach (var job in jobs.Values)
        {
            job.TryReleaseRevisionSlot();
            job.Cancellation.Cancel();
        }
        jobs.Clear();
        _retranslated.Clear();
        _translatedWithLookahead.Clear();
        cache.Clear();
        flights.Clear();
        activeConcurrentRevisions = 0;
        recentRevisionsInWindow = 0;
        recentFinalsCount = 0;
        memory.Clear();
    }

    public async Task FlushAsync(CancellationToken token)
    {
        Task[] pending;
        lock (sync)
            pending = tasks.ToArray();
        try
        {
            await Task.WhenAll(pending).WaitAsync(token);
        }
        finally
        {
            lock (sync)
                tasks.RemoveWhere(t => t.IsCompleted);
        }
    }

    public ValueTask DisposeAsync()
    {
        Task completion;
        lock (sync)
        {
            if (disposeTask is null)
            {
                disposed = true;
                CancelPendingLocked();
                disposeTask = DisposeCoreAsync();
            }
            completion = disposeTask;
        }
        return new ValueTask(completion);
    }

    private async Task DisposeCoreAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await FlushAsync(timeout.Token);
        }
        catch (OperationCanceledException) { }
    }

    internal int OutstandingRequestCount => TranslationRequestGate.Outstanding;
    internal int ActiveSlotCount { get { lock (sync) return activeSlots; } }
    internal int TrackedJobCount { get { lock (sync) return jobs.Count; } }
    internal int WaitingJobCount { get { lock (sync) return waiting.Count; } }
    internal int WaitingContextualRevisionCount
    {
        get { lock (sync) return waiting.Count(x => x.Job.Kind == JobKind.ContextualRevision); }
    }
    internal int TrackedTaskCount { get { lock (sync) return tasks.Count; } }

    private bool HandleStaleJob(Job job, CaptionSegment segment)
    {
        lock (sync)
        {
            if (!IsSourceIdentityEqual(job.Latest, segment))
            {
                return true;
            }
            var key = (segment.SessionId, segment.SegmentId, JobKind.Regular);
            if (jobs.TryGetValue(key, out var active) && ReferenceEquals(active, job))
                jobs.Remove(key);
            return false;
        }
    }

    private static CaptionSegment? FindCurrent(IReadOnlyList<CaptionSegment> snapshot, CaptionSegment expected)
    {
        return snapshot.FirstOrDefault(x =>
            x.SessionId == expected.SessionId &&
            x.SegmentId == expected.SegmentId &&
            x.Revision == expected.Revision &&
            x.SourceVersion == expected.SourceVersion &&
            x.IsFinal == expected.IsFinal &&
            x.TranscriptStart == expected.TranscriptStart &&
            string.Equals(x.SourceText, expected.SourceText, StringComparison.Ordinal) &&
            string.Equals(x.Language, expected.Language, StringComparison.Ordinal));
    }

    private static CaptionSegment? FindPreviousFinal(IReadOnlyList<CaptionSegment> snapshot, CaptionSegment current)
    {
        return snapshot.LastOrDefault(x =>
            x.SessionId == current.SessionId &&
            x.SegmentId != current.SegmentId &&
            x.IsFinal &&
            !string.IsNullOrWhiteSpace(x.SourceText) &&
            TranscriptOrder.Compare(x, current) < 0);
    }

    private static CaptionSegment? FindLookahead(IReadOnlyList<CaptionSegment> snapshot, CaptionSegment current)
    {
        return snapshot.FirstOrDefault(x =>
            x.SessionId == current.SessionId &&
            x.SegmentId != current.SegmentId &&
            !string.IsNullOrWhiteSpace(x.SourceText) &&
            TranscriptOrder.Compare(x, current) > 0);
    }

    private static bool IsSourceIdentityEqual(CaptionSegment a, CaptionSegment b) =>
        a.SessionId == b.SessionId &&
        a.SegmentId == b.SegmentId &&
        a.Revision == b.Revision &&
        a.SourceVersion == b.SourceVersion &&
        a.IsFinal == b.IsFinal &&
        a.TranscriptStart == b.TranscriptStart &&
        string.Equals(a.SourceText, b.SourceText, StringComparison.Ordinal) &&
        string.Equals(a.Language, b.Language, StringComparison.Ordinal);
}
