using AntiDbt.Core;
using System.Diagnostics;
namespace AntiDbt.Quality;

public sealed record ObservedCall(TranslationObservation Observation, string ClockId, long Frequency, long StartedTicks, long CompletedTicks)
{
    public long SessionId { get; init; }
    public string SegmentId { get; init; } = "";
    public int Revision { get; init; }
}
public sealed class ProviderObserver(ITranslationProvider inner, ProviderIdentity identity, TranslationPolicy policy,
    string strategy, EvidenceKind evidence, bool allowExecution = false) : ITranslationProvider
{
    private readonly object gate = new();
    private readonly List<ObservedCall> calls = [];
    private readonly string clockId = "observer-" + Guid.NewGuid().ToString("N");
    private int nextId;
    public IReadOnlyList<ObservedCall> Snapshot()
    {
        lock (gate) return calls.Select(x => x with { Observation = x.Observation with { Context = x.Observation.Context.ToArray() } }).ToArray();
    }
    public async Task<string> TranslateAsync(TranslationRequest request, CancellationToken token)
    {
        if (!allowExecution) throw new InvalidOperationException("Provider execution is disabled; explicit opt-in is required.");
        token.ThrowIfCancellationRequested();
        string id = $"request-{Interlocked.Increment(ref nextId)}";
        var context = request.Context.ToArray();
        long began = Stopwatch.GetTimestamp(); string? actual = null;
        var outcome = ObservationOutcome.Success;
        try { actual = await inner.TranslateAsync(request, token).ConfigureAwait(false); return actual; }
        catch (OperationCanceledException) { outcome = token.IsCancellationRequested ? ObservationOutcome.Cancelled : ObservationOutcome.Failed; throw; }
        catch { outcome = ObservationOutcome.Failed; throw; }
        finally
        {
            long end = Stopwatch.GetTimestamp();
            var observation = new TranslationObservation
            {
                Id = id, StrategyId = strategy, SourceLanguage = request.SourceLanguage, TargetLanguage = request.TargetLanguage,
                Evidence = evidence, Provider = identity, Configuration = policy,
                Source = request.Text, Context = context, Lookahead = request.Lookahead, Actual = actual, Outcome = outcome,
                RequestElapsedMs = Stopwatch.GetElapsedTime(began, end).TotalMilliseconds
                // ITranslationProvider returns string only: usage is genuinely unknown, never inferred.
            };
            lock (gate) calls.Add(new(observation, clockId, Stopwatch.Frequency, began, end)
                { SessionId = request.SessionId, SegmentId = request.SegmentId, Revision = request.Revision });
        }
    }
}
