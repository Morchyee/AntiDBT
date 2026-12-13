using System.Security.Cryptography;
using System.Text;

namespace AntiDbt.Core;

public sealed record GlossaryEntry(string Source, string Target, bool CaseSensitive = false)
{
    public string? SourceLanguage { get; init; }
    public string? TargetLanguage { get; init; }
    public string Origin { get; init; } = "user"; // "user" (explicit) or "candidate" (discovered)
    public bool IsConfirmed { get; init; } = true;
    public int Version { get; init; } = 1;
}

// A small, deterministic user glossary. Matching is whole-token based for Latin
// scripts (so "AI" never matches inside "OpenAI") while still allowing a Latin
// term adjacent to CJK text ("OpenAI的").
public sealed class UserGlossary
{
    private readonly GlossaryEntry[] _entries;

    public static UserGlossary Empty { get; } = new(Array.Empty<GlossaryEntry>());

    public UserGlossary(IEnumerable<GlossaryEntry>? entries)
    {
        // Later duplicate definitions win, which gives users a predictable way to
        // override an existing entry without producing conflicting prompt mappings.
        var unique = new Dictionary<string, GlossaryEntry>(StringComparer.Ordinal);
        foreach (var entry in entries ?? Array.Empty<GlossaryEntry>())
        {
            if (entry is null) continue;
            // Auto-discovered candidates must be explicitly confirmed before being used in live requests
            if (!entry.IsConfirmed) continue;
            string source = NormalizeField(entry.Source);
            string target = NormalizeField(entry.Target);
            if (source.Length == 0 || target.Length == 0) continue;
            string key = (entry.CaseSensitive ? "case:" : "fold:") +
                         (entry.CaseSensitive ? source : source.ToUpperInvariant());
            unique[key] = entry with { Source = source, Target = target };
        }

        _entries = unique.Values
            .OrderBy(x => x.Source, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Source, StringComparer.Ordinal)
            .ThenBy(x => x.Target, StringComparer.Ordinal)
            .ThenBy(x => x.CaseSensitive)
            .ToArray();
        Fingerprint = ComputeFingerprint(_entries);
    }

    public IReadOnlyList<GlossaryEntry> Entries => _entries;
    public bool IsEmpty => _entries.Length == 0;
    public string Fingerprint { get; }

    public IReadOnlyList<GlossaryEntry> Match(string? text)
    {
        if (string.IsNullOrEmpty(text) || _entries.Length == 0)
            return Array.Empty<GlossaryEntry>();

        var matches = new List<GlossaryEntry>();
        foreach (var entry in _entries)
        {
            if (ContainsTerm(text, entry))
                matches.Add(entry);
        }
        return matches;
    }

    public IReadOnlyList<GlossaryEntry> MatchAll(params string?[] texts)
    {
        if (texts is null || texts.Length == 0 || _entries.Length == 0)
            return Array.Empty<GlossaryEntry>();

        var matchedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in texts)
        {
            foreach (var entry in Match(text))
                matchedKeys.Add(Key(entry));
        }
        // Emit in glossary order rather than caller argument order so source text,
        // context and lookahead combinations produce a deterministic request.
        return _entries.Where(entry => matchedKeys.Contains(Key(entry))).ToArray();
    }

    public IReadOnlyList<GlossaryEntry> MatchBounded(int maxEntries, int maxCharacters, params string?[] texts)
    {
        if (maxEntries <= 0 || maxCharacters <= 0) return [];
        var all = MatchAll(texts);
        if (all.Count == 0) return all;
        int maxCount = Math.Clamp(maxEntries, 1, 64);
        int budget = Math.Clamp(maxCharacters, 1, 4000);

        var bounded = new List<GlossaryEntry>(Math.Min(all.Count, maxCount));
        int usedChars = 0;
        foreach (var entry in all)
        {
            int entryChars = entry.Source.Length + entry.Target.Length;
            if (bounded.Count >= maxCount) break;
            if (usedChars + entryChars > budget) continue;
            bounded.Add(entry);
            usedChars += entryChars;
        }
        return bounded;
    }

    public static string NormalizeField(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var builder = new StringBuilder(value.Length);
        bool pendingSpace = false;
        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }
            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }
            builder.Append(c);
        }
        return builder.ToString().Trim();
    }

    private static string Key(GlossaryEntry entry) =>
        entry.Source + "\0" + entry.Target + "\0" + (entry.CaseSensitive ? "1" : "0");

    private static bool ContainsTerm(string text, GlossaryEntry entry)
    {
        var comparison = entry.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        int start = 0;
        while (start <= text.Length - entry.Source.Length)
        {
            int index = text.IndexOf(entry.Source, start, comparison);
            if (index < 0) return false;
            if (HasBoundary(text, index, entry.Source.Length)) return true;
            start = index + 1;
        }
        return false;
    }

    private static bool HasBoundary(string text, int index, int length)
    {
        // Treat only ASCII word characters as glued tokens. CJK characters are
        // intentionally allowed beside Latin terms because Chinese text has no
        // spaces between a name and its grammatical particle.
        if (index > 0 && IsAsciiWordChar(text[index - 1]) && IsAsciiWordChar(text[index]))
            return false;
        int end = index + length;
        if (end < text.Length && IsAsciiWordChar(text[end]) && IsAsciiWordChar(text[end - 1]))
            return false;
        return true;
    }

    private static bool IsAsciiWordChar(char c) =>
        c <= 0x7f && (char.IsLetterOrDigit(c) || c == '_');

    private static string ComputeFingerprint(IReadOnlyList<GlossaryEntry> entries)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, "glossary-v1");
        Append(hash, entries.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var entry in entries)
        {
            Append(hash, entry.Source);
            Append(hash, entry.Target);
            Append(hash, entry.CaseSensitive ? "case" : "fold");
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static void Append(IncrementalHash hash, string value)
    {
        var length = Encoding.UTF8.GetByteCount(value).ToString(System.Globalization.CultureInfo.InvariantCulture);
        hash.AppendData(Encoding.UTF8.GetBytes(length));
        hash.AppendData(new byte[] { 0x1f });
        hash.AppendData(Encoding.UTF8.GetBytes(value));
        hash.AppendData(new byte[] { 0x1e });
    }
}

public sealed class TerminologyService
{
    public TerminologyService(IEnumerable<GlossaryEntry>? entries)
    {
        Glossary = entries is null ? UserGlossary.Empty : new UserGlossary(entries);
    }

    public UserGlossary Glossary { get; }
    public string Fingerprint => Glossary.Fingerprint;
    public IReadOnlyList<GlossaryEntry> Match(string? text) => Glossary.Match(text);
    public IReadOnlyList<GlossaryEntry> MatchAll(params string?[] texts) => Glossary.MatchAll(texts);
    public IReadOnlyList<GlossaryEntry> MatchBounded(int maxEntries, int maxCharacters, params string?[] texts) =>
        Glossary.MatchBounded(maxEntries, maxCharacters, texts);
}
