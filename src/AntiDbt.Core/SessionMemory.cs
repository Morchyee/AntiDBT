namespace AntiDbt.Core;

public sealed record BilingualRecord(
    string SegmentId,
    int Revision,
    long SourceVersion,
    string SourceText,
    string TranslationText,
    string LanguagePair,
    string RouteVersion,
    DateTimeOffset CreatedAt);

public sealed record NamedEntityRecord(
    string EntityText,
    string? PreferredTranslation,
    string SourceSegmentId,
    long SourceVersion,
    DateTimeOffset CreatedAt);

// Short-term bounded session memory.
// Bound strictly to a single SessionId, language pair and route version.
// Subject to hard TTL, entry count and character budget constraints.
public sealed class SessionMemory
{
    private readonly object _sync = new();
    private long _currentSessionId = -1;
    private readonly int _maxPairs;
    private readonly int _maxEntities;
    private readonly int _characterBudget;
    private readonly TimeSpan _ttl;

    private readonly List<BilingualRecord> _pairs = new();
    private readonly List<NamedEntityRecord> _entities = new();

    public int MaxPairs => _maxPairs;
    public int MaxEntities => _maxEntities;
    public int CharacterBudget => _characterBudget;
    public TimeSpan Ttl => _ttl;

    public SessionMemory(
        int maxPairs = 32,
        int maxEntities = 64,
        int characterBudget = 4000,
        TimeSpan? ttl = null)
    {
        _maxPairs = Math.Max(0, maxPairs);
        _maxEntities = Math.Max(0, maxEntities);
        _characterBudget = Math.Max(0, characterBudget);
        _ttl = ttl ?? TimeSpan.FromMinutes(5);
    }

    public long CurrentSessionId
    {
        get { lock (_sync) return _currentSessionId; }
    }

    public int PairCount
    {
        get { lock (_sync) return _pairs.Count; }
    }

    public int EntityCount
    {
        get { lock (_sync) return _entities.Count; }
    }

    public IReadOnlyList<BilingualRecord> Pairs
    {
        get { lock (_sync) return _pairs.ToArray(); }
    }

    public IReadOnlyList<NamedEntityRecord> Entities
    {
        get { lock (_sync) return _entities.ToArray(); }
    }

    public void PurgeSession(long sessionId) => Clear(sessionId);

    public void PruneExpired(DateTimeOffset? now = null)
    {
        var timestamp = now ?? DateTimeOffset.UtcNow;
        lock (_sync) PruneExpiredLocked(timestamp);
    }

    public void SetSession(long sessionId)
    {
        lock (_sync)
        {
            if (_currentSessionId != sessionId)
            {
                _pairs.Clear();
                _entities.Clear();
                _currentSessionId = sessionId;
            }
        }
    }

    public void RecordBilingual(
        long sessionId,
        string segmentId,
        int revision,
        long sourceVersion,
        string sourceText,
        string translationText,
        string languagePair,
        string routeVersion,
        DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(sourceText) || string.IsNullOrWhiteSpace(translationText))
            return;

        var timestamp = now ?? DateTimeOffset.UtcNow;
        lock (_sync)
        {
            if (_currentSessionId != sessionId)
            {
                _pairs.Clear();
                _entities.Clear();
                _currentSessionId = sessionId;
            }

            PruneExpiredLocked(timestamp);

            // Replace existing record for this segment if present
            _pairs.RemoveAll(x => x.SegmentId == segmentId);
            _entities.RemoveAll(x => x.SourceSegmentId == segmentId);

            var record = new BilingualRecord(
                segmentId, revision, sourceVersion, sourceText, translationText,
                languagePair, routeVersion, timestamp);
            _pairs.Add(record);

            // Extract candidate entities / capitalized terms
            ExtractEntitiesLocked(segmentId, sourceVersion, sourceText, translationText, timestamp);

            // Enforce pair capacity
            while (_pairs.Count > _maxPairs)
                _pairs.RemoveAt(0);

            // Enforce character budget
            int totalChars = TotalCharsLocked();
            while (_pairs.Count > 0 && totalChars > _characterBudget)
            {
                var removed = _pairs[0];
                _pairs.RemoveAt(0);
                if (!_pairs.Any(p => p.SegmentId == removed.SegmentId))
                    _entities.RemoveAll(x => x.SourceSegmentId == removed.SegmentId);
                totalChars = TotalCharsLocked();
            }

            // Enforce entity capacity
            while (_entities.Count > _maxEntities)
                _entities.RemoveAt(0);
        }
    }

    public void InvalidateSegment(long sessionId, string segmentId, long newSourceVersion)
    {
        lock (_sync)
        {
            if (_currentSessionId != sessionId) return;
            _pairs.RemoveAll(x => x.SegmentId == segmentId && x.SourceVersion != newSourceVersion);
            _entities.RemoveAll(x => x.SourceSegmentId == segmentId && x.SourceVersion != newSourceVersion);
        }
    }

    public IReadOnlyList<BilingualRecord> GetRecentPairs(
        long sessionId,
        string languagePair,
        int maxCount,
        DateTimeOffset? now = null)
    {
        var timestamp = now ?? DateTimeOffset.UtcNow;
        lock (_sync)
        {
            if (_currentSessionId != sessionId) return Array.Empty<BilingualRecord>();
            PruneExpiredLocked(timestamp);
            return _pairs
                .Where(x => string.Equals(x.LanguagePair, languagePair, StringComparison.OrdinalIgnoreCase))
                .TakeLast(Math.Max(0, maxCount))
                .ToList();
        }
    }

    public IReadOnlyList<NamedEntityRecord> GetRelevantEntities(
        long sessionId,
        string queryText,
        int maxCount,
        DateTimeOffset? now = null)
    {
        if (maxCount <= 0 || string.IsNullOrWhiteSpace(queryText)) return Array.Empty<NamedEntityRecord>();
        var timestamp = now ?? DateTimeOffset.UtcNow;
        lock (_sync)
        {
            if (_currentSessionId != sessionId) return Array.Empty<NamedEntityRecord>();
            PruneExpiredLocked(timestamp);

            var result = new List<NamedEntityRecord>();
            foreach (var entity in _entities)
            {
                if (queryText.Contains(entity.EntityText, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(entity);
                    if (result.Count >= maxCount) break;
                }
            }
            return result;
        }
    }

    public void Clear(long? sessionId = null)
    {
        lock (_sync)
        {
            if (sessionId == null || sessionId == _currentSessionId)
            {
                _pairs.Clear();
                _entities.Clear();
                if (sessionId != null) _currentSessionId = sessionId.Value;
            }
        }
    }

    private void PruneExpiredLocked(DateTimeOffset now)
    {
        var cutoff = now - _ttl;
        _pairs.RemoveAll(x => x.CreatedAt < cutoff);
        _entities.RemoveAll(x => x.CreatedAt < cutoff);
    }

    private int TotalCharsLocked()
    {
        int sum = 0;
        foreach (var p in _pairs)
            sum += p.SourceText.Length + p.TranslationText.Length;
        return sum;
    }

    private void ExtractEntitiesLocked(string segmentId, long sourceVersion, string sourceText, string translationText, DateTimeOffset timestamp)
    {
        var words = sourceText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
        {
            string raw = words[i].Trim(',', '.', ';', ':', '!', '?', '"', '\'');
            if (raw.Length >= 2 && char.IsUpper(raw[0]) && !IsCommonEnglishStopWord(raw))
            {
                string candidate = raw;
                if (i + 1 < words.Length)
                {
                    string nextRaw = words[i + 1].Trim(',', '.', ';', ':', '!', '?', '"', '\'');
                    if (nextRaw.Length >= 2 && char.IsUpper(nextRaw[0]) && !IsCommonEnglishStopWord(nextRaw))
                    {
                        candidate = raw + " " + nextRaw;
                        i++;
                    }
                }

                if (!_entities.Any(x => string.Equals(x.EntityText, candidate, StringComparison.OrdinalIgnoreCase)))
                {
                    _entities.Add(new NamedEntityRecord(candidate, null, segmentId, sourceVersion, timestamp));
                }
            }
        }
    }

    private static bool IsCommonEnglishStopWord(string word)
    {
        return word switch
        {
            "The" or "This" or "That" or "These" or "Those" or
            "And" or "But" or "Or" or "If" or "Because" or "Although" or
            "We" or "You" or "They" or "He" or "She" or "It" or "I" or
            "Is" or "Are" or "Was" or "Were" or "Have" or "Has" or "Had" or
            "In" or "On" or "At" or "To" or "For" or "With" or "By" => true,
            _ => false
        };
    }
}
