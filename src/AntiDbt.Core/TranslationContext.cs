using System.Security.Cryptography;
using System.Text;

namespace AntiDbt.Core;

// Concrete, immutable item in a context snapshot with exact segment identity and source version.
public sealed record ContextItem(
    string SegmentId,
    int Revision,
    long SourceVersion,
    string Text,
    bool IsTruncated = false);

// Immutable context snapshot captured before dispatch. Freezes segment references,
// fingerprint and character budget during asynchronous translation.
public sealed record ContextSnapshot
{
    public IReadOnlyList<ContextItem> Items { get; }
    public string Fingerprint { get; }
    public int CharacterCount { get; }
    public bool IsTruncated { get; }

    public ContextSnapshot(IReadOnlyList<ContextItem> items, string fingerprint, int characterCount, bool isTruncated = false)
    {
        Items = Array.AsReadOnly((items ?? Array.Empty<ContextItem>()).ToArray());
        Fingerprint = fingerprint;
        CharacterCount = characterCount;
        IsTruncated = isTruncated;
    }

    public IReadOnlyList<string> Sentences => Array.AsReadOnly(Items.Select(x => x.Text).ToArray());
    public static ContextSnapshot Empty { get; } = new(Array.Empty<ContextItem>(), ContextFingerprint.Compute(Array.Empty<string>(), null), 0, false);
}

public sealed record TranslationContextSelection
{
    public IReadOnlyList<string> Sentences { get; }
    public string Fingerprint { get; }
    public int CharacterCount { get; }
    public IReadOnlyList<ContextItem>? Items { get; }
    public bool IsTruncated { get; }

    public TranslationContextSelection(
        IReadOnlyList<string> sentences,
        string fingerprint,
        int characterCount,
        IReadOnlyList<ContextItem>? items = null,
        bool isTruncated = false)
    {
        Sentences = Array.AsReadOnly((sentences ?? Array.Empty<string>()).ToArray());
        Fingerprint = fingerprint;
        CharacterCount = characterCount;
        Items = items is not null ? Array.AsReadOnly(items.ToArray()) : null;
        IsTruncated = isTruncated;
    }

    public ContextSnapshot ToSnapshot() => new(
        Items ?? Sentences.Select(s => new ContextItem("", 0, 0, s, false)).ToArray(),
        Fingerprint,
        CharacterCount,
        IsTruncated);
}

// Deterministic SHA-256 fingerprint over the exact context payload. The cache key
// includes this value, so reordering or replacing context invalidates translations.
public static class ContextFingerprint
{
    public const string Version = "ctx-v1";

    public static string Compute(IReadOnlyList<string>? context, string? lookahead)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        UserGlossary.Append(hash, Version);
        UserGlossary.Append(hash, (context?.Count ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (context is not null)
        {
            foreach (var sentence in context)
                UserGlossary.Append(hash, sentence ?? "");
        }
        UserGlossary.Append(hash, lookahead is null ? "no-lookahead" : "lookahead");
        UserGlossary.Append(hash, lookahead ?? "");
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

// Versioned translation cache key. It intentionally excludes SessionId, SegmentId
// and Revision so identical text can be reused, but it includes context and the
// complete glossary fingerprint so stale terminology can never be served.
public static class TranslationCacheKey
{
    public const string Version = "mt-cache-v3";

    public static string Compute(string sourceLanguage, string targetLanguage, string sourceText,
        IReadOnlyList<string>? context, string? lookahead, string? glossaryFingerprint)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        UserGlossary.Append(hash, Version);
        UserGlossary.Append(hash, sourceLanguage ?? "");
        UserGlossary.Append(hash, targetLanguage ?? "");
        UserGlossary.Append(hash, sourceText ?? "");
        UserGlossary.Append(hash, ContextFingerprint.Compute(context, lookahead));
        UserGlossary.Append(hash, glossaryFingerprint ?? "no-glossary");
        return Version + ":" + Convert.ToHexString(hash.GetHashAndReset());
    }

    // Kept for callers that already computed the context fingerprint.
    public static string ComputeFromFingerprint(string sourceLanguage, string targetLanguage, string sourceText,
        string contextFingerprint, string? glossaryFingerprint)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        UserGlossary.Append(hash, Version);
        UserGlossary.Append(hash, sourceLanguage ?? "");
        UserGlossary.Append(hash, targetLanguage ?? "");
        UserGlossary.Append(hash, sourceText ?? "");
        UserGlossary.Append(hash, contextFingerprint ?? "");
        UserGlossary.Append(hash, glossaryFingerprint ?? "no-glossary");
        return Version + ":" + Convert.ToHexString(hash.GetHashAndReset());
    }
}

public static class TranslationContextSelector
{
    public const int DefaultCharacterBudget = 1200;
    public const int DefaultLookaheadBudget = 400;
    public const int MaxSentences = 12;

    // Selects only previous final sentences from the same session. The nearest
    // sentence is mandatory, then term-bearing sentences are preferred before less
    // relevant recent sentences. Output remains in transcript order and never
    // exceeds the character budget.
    public static TranslationContextSelection Select(IReadOnlyList<CaptionSegment> snapshot, CaptionSegment current,
        int maxSentences, int characterBudget, UserGlossary? glossary = null)
    {
        int count = Math.Clamp(maxSentences, 0, MaxSentences);
        if (count == 0 || snapshot is null || current is null || characterBudget <= 0)
            return new TranslationContextSelection(Array.Empty<string>(), ContextFingerprint.Compute(Array.Empty<string>(), null), 0, Array.Empty<ContextItem>(), false);

        var candidates = snapshot
            .Where(x => x.SessionId == current.SessionId &&
                        x.SegmentId != current.SegmentId &&
                        x.IsFinal &&
                        !string.IsNullOrWhiteSpace(x.SourceText) &&
                        TranscriptOrder.Compare(x, current) < 0)
            .OrderBy(x => x, TranscriptOrderComparer.Instance)
            .TakeLast(count)
            .ToList();
        if (candidates.Count == 0)
            return new TranslationContextSelection(Array.Empty<string>(), ContextFingerprint.Compute(Array.Empty<string>(), null), 0, Array.Empty<ContextItem>(), false);

        int budget = Math.Clamp(characterBudget, 1, 8000);
        var selected = new List<(int Index, string Text, ContextItem Item)>();
        int used = 0;
        var nearest = candidates.Count - 1;
        Add(nearest, mandatory: true);

        foreach (var candidate in Enumerable.Range(0, nearest)
                     .Select(index => (Index: index, Terms: glossary?.Match(candidates[index].SourceText).Count ?? 0))
                     .OrderByDescending(x => x.Terms)
                     .ThenByDescending(x => x.Index))
        {
            Add(candidate.Index, mandatory: false);
        }

        var ordered = selected.OrderBy(x => x.Index).ToArray();
        var orderedTexts = ordered.Select(x => x.Text).ToArray();
        var orderedItems = ordered.Select(x => x.Item).ToArray();
        bool isTruncated = ordered.Any(x => x.Item.IsTruncated);
        string fingerprint = ContextFingerprint.Compute(orderedTexts, null);
        return new TranslationContextSelection(orderedTexts, fingerprint, used, orderedItems, isTruncated);

        void Add(int index, bool mandatory)
        {
            var seg = candidates[index];
            string source = seg.SourceText;
            int separator = selected.Count > 0 ? 1 : 0;
            int remaining = budget - used - separator;
            if (remaining <= 0) return;
            bool wasTruncated = false;
            if (source.Length > remaining)
            {
                if (!mandatory && selected.Count > 0) return;
                var cut = SafeTail(source, remaining);
                source = cut.Text.TrimStart();
                wasTruncated = cut.Truncated;
                if (source.Length == 0) return;
            }
            var item = new ContextItem(seg.SegmentId, seg.Revision, seg.SourceVersion, source, wasTruncated);
            selected.Add((index, source, item));
            used += source.Length + separator;
        }
    }

    public static (string Text, bool Truncated) SafeTail(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
            return (text, false);
        int start = text.Length - maxChars;
        // Do not split a UTF-16 surrogate pair when the budget lands inside an emoji.
        if (start > 0 && start < text.Length && char.IsLowSurrogate(text[start]))
            start++;

        // Snap to next word boundary if start lands in the middle of an ASCII word
        if (start > 0 && start < text.Length && char.IsLetterOrDigit(text[start - 1]) && char.IsLetterOrDigit(text[start]))
        {
            int nextSpace = text.IndexOfAny([' ', '\t', '\r', '\n', ',', '.', ';', '!', '?'], start);
            if (nextSpace > 0 && nextSpace < text.Length)
            {
                int candidate = nextSpace + 1;
                while (candidate < text.Length && char.IsWhiteSpace(text[candidate]))
                    candidate++;
                if (candidate < text.Length)
                    start = candidate;
            }
        }
        return (text[start..], true);
    }

    public static string SafeHead(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
            return text ?? "";
        int end = Math.Max(0, maxChars);
        // Do not split surrogate pair
        if (end > 0 && end < text.Length && char.IsHighSurrogate(text[end - 1]))
            end--;

        // Snap back to word boundary if end lands in the middle of an ASCII word
        if (end > 0 && end < text.Length && char.IsLetterOrDigit(text[end - 1]) && char.IsLetterOrDigit(text[end]))
        {
            int prevSpace = text.LastIndexOfAny([' ', '\t', '\r', '\n', ',', '.', ';', '!', '?'], end - 1);
            if (prevSpace > 0)
                end = prevSpace;
        }
        return text[..end].TrimEnd();
    }

    private sealed class TranscriptOrderComparer : IComparer<CaptionSegment>
    {
        public static TranscriptOrderComparer Instance { get; } = new();
        public int Compare(CaptionSegment? x, CaptionSegment? y) => TranscriptOrder.Compare(x, y);
    }
}
