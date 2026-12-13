using System.Diagnostics;

namespace AntiDbt.Core;

public static class TranslationSchedulingPolicy
{
    public static bool AcceptsContext(string provider) =>
        provider is "DeepL" or "GroqLlm" or "OpenAiCompatible";

    internal static TranslationConfiguration Resolve(TranslationConfiguration c, bool supportsContext)
    {
        bool stable = c.Mode == TranslationMode.Stable;
        return c with
        {
            DebounceMilliseconds = stable ? Math.Clamp(c.DebounceMilliseconds, 0, 2000) : 0,
            SemanticWaitMilliseconds = stable && supportsContext ? Math.Clamp(c.SemanticWaitMilliseconds, 0, 1000) : 0,
            EnableContextAwareTranslation = stable && c.EnableContextAwareTranslation && c.ContextSentences > 0 && c.ContextCharacterBudget > 0,
            EnableContextualRevision = stable && c.EnableContextualRevision,
            EnableSessionMemory = stable && supportsContext && c.EnableContextAwareTranslation &&
                c.EnableSessionMemory && c.SessionMemoryTtlSeconds > 0 && c.SessionMemoryCharacterBudget > 0 &&
                c.ContextSentences > 0 && c.ContextCharacterBudget > 0 && c.SessionMemoryMaxPairs > 0,
            ContextSentences = Math.Clamp(c.ContextSentences, 0, TranslationContextSelector.MaxSentences),
            TimeoutSeconds = Math.Clamp(c.TimeoutSeconds, 1, 120)
        };
    }
}

public sealed partial class TranslationScheduler
{
    readonly bool supportsContext;
    readonly Dictionary<string, Flight> flights = new();

    sealed class Flight(Func<CancellationToken, Task<string>> send)
    {
        public readonly CancellationTokenSource Stop = new();
        public int Subscribers;
        Task<string>? result;
        public Task<string> Start()
        {
            lock (this) return result ??= send(Stop.Token);
        }
    }

    // Cancellation belongs to each subscriber. Only the last one may abort the wire request.
    async Task<string> ShareAsync(string key, Job job, TranslationRequest request, CancellationToken token)
    {
        string flightKey = request.SessionId + ":" + key;
        Flight flight;
        lock (sync)
        {
            if (cache.TryGetValue(key, out var cached)) return cached;
            if (!flights.TryGetValue(flightKey, out flight!))
                flights[flightKey] = flight = new(ct => ExecuteTranslateWithAccountingAsync(job, request, ct));
            flight.Subscribers++;
        }
        try
        {
            var text = await flight.Start().WaitAsync(token);
            lock (sync)
            {
                if (!token.IsCancellationRequested && flights.GetValueOrDefault(flightKey) == flight)
                {
                    if (cache.Count >= 128 && !cache.ContainsKey(key)) cache.Remove(cache.Keys.First());
                    cache[key] = text;
                }
            }
            return text;
        }
        finally
        {
            bool last;
            lock (sync)
            {
                last = --flight.Subscribers == 0;
                if (last && flights.GetValueOrDefault(flightKey) == flight) flights.Remove(flightKey);
            }
            if (last)
            {
                flight.Stop.Cancel();
                flight.Stop.Dispose();
            }
        }
    }

    // One physical attempt per route. Never replay a possibly billed request on timeout.
    async Task<string> ExecuteTranslateWithAccountingAsync(Job job, TranslationRequest request, CancellationToken token)
    {
        try
        {
            return await ExecutePhysicalAsync(job, request, token);
        }
        catch (ProviderException ex) when (!token.IsCancellationRequested)
        {
            lock (sync)
            {
                if (ex.Kind == ProviderErrorKind.RateLimited)
                {
                    var seconds = Math.Clamp(ex.RetryAfter?.TotalSeconds ?? 5, 0, TimeSpan.FromDays(365).TotalSeconds);
                    long until = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency);
                    Interlocked.Exchange(ref _rateLimitCooldownUntilTimestamp, Math.Max(_rateLimitCooldownUntilTimestamp, until));
                }
                else if (ex.Kind is ProviderErrorKind.Authentication or ProviderErrorKind.Quota
                    or ProviderErrorKind.Configuration or ProviderErrorKind.UnsupportedLanguage or ProviderErrorKind.ModelUnavailable)
                    _terminalErrorKind = ex.Kind;
            }
            throw;
        }
    }

    TranslationContextSelection AddMemory(CaptionSegment segment, TranslationContextSelection context)
    {
        if (!settings.EnableSessionMemory || settings.ContextSentences == 0) return context;
        int budget = Math.Min(settings.SessionMemoryCharacterBudget, settings.ContextCharacterBudget);
        if (budget <= 0) return context;
        var pairs = memory.GetRecentPairs(segment.SessionId, segment.Language + "->" + target, settings.SessionMemoryMaxPairs);
        if (pairs.Count == 0) return context;
        var entities = memory.GetRelevantEntities(segment.SessionId, segment.SourceText, settings.SessionMemoryMaxEntities);
        var selected = new List<ContextItem>();
        foreach (var pair in pairs.Reverse().OrderByDescending(p => entities.Any(e => e.SourceSegmentId == p.SegmentId)))
        {
            if (pair.RouteVersion != $"{settings.Provider}:{settings.Model}" ||
                store.Find(segment.SessionId, pair.SegmentId) is not { } live ||
                live.SourceVersion != pair.SourceVersion || TranscriptOrder.Compare(live, segment) >= 0) continue;
            var hint = pair.SourceText + " → " + pair.TranslationText;
            if (hint.Length > budget) continue;
            selected.Add(new(pair.SegmentId, pair.Revision, pair.SourceVersion, hint, false));
            budget -= hint.Length;
            if (selected.Count == settings.ContextSentences) break;
        }
        if (selected.Count == 0) return context;
        int remaining = settings.ContextCharacterBudget - selected.Sum(x => x.Text.Length);
        foreach (var item in context.ToSnapshot().Items.Reverse())
        {
            if (selected.Count == settings.ContextSentences) break;
            if (item.Text.Length > remaining || selected.Any(x => x.SegmentId == item.SegmentId)) continue;
            selected.Add(item);
            remaining -= item.Text.Length;
        }
        selected.Reverse();
        var texts = selected.Select(i => i.Text).ToArray();
        return new(texts, ContextFingerprint.Compute(texts, null), texts.Sum(t => t.Length), selected, context.IsTruncated);
    }
}
