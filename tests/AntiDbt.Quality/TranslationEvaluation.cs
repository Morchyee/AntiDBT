using System.Security.Cryptography;
using System.Text;

namespace AntiDbt.Quality;

public static class TranslationEvaluation
{
    public static TranslationScore Evaluate(QualitySample sample)
    {
        if (sample.Translations.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != sample.Translations.Count ||
            sample.Translations.Any(x => string.IsNullOrWhiteSpace(x.Id))) throw new InvalidDataException("Translation IDs must be unique and nonempty.");
        foreach (var t in sample.Translations)
        {
            if (t.RequestElapsedMs is { } ms && (!double.IsFinite(ms) || ms < 0) || t.Usage is { } u &&
                (u.InputTokens < 0 || u.OutputTokens < 0 || u.BilledCharacters < 0 || u.Amount < 0))
                throw new InvalidDataException("Negative/invalid translation elapsed time or cost.");
            if (t.Outcome == ObservationOutcome.NotRun && t.Actual is not null || t.Outcome == ObservationOutcome.Success && t.Actual is null)
                throw new InvalidDataException("Translation outcome conflicts with observed output.");
        }
        var successes = sample.Translations.Where(x => x.Outcome == ObservationOutcome.Success && x.Actual is not null).ToArray();
        var terms = new List<TermFinding>();
        foreach (var t in sample.Translations)
        foreach (var rule in sample.Terms.Where(x => Matches(t.Source, x.Source)))
        {
            if (string.IsNullOrWhiteSpace(rule.Source) || rule.AllowedTargets.Length == 0 || rule.AllowedTargets.Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException("Term rules need source and allowed targets.");
            bool observed = t.Outcome == ObservationOutcome.Success && t.Actual is not null;
            var matched = observed ? rule.AllowedTargets.Where(x => Matches(t.Actual!, x)).ToArray() : [];
            terms.Add(new(t.Id, rule.Source, matched, observed ? matched.Length == 0 : null,
                observed ? "Heuristic; human review required" : "Not measured"));
        }
        var drift = terms.Where(x => x.Missing == false).GroupBy(x =>
            (sample.Translations.Single(t => t.Id == x.ObservationId).StrategyId, x.SourceTerm))
            .Select(g => new TermDrift(g.Key.StrategyId, g.Key.SourceTerm, g.SelectMany(x => x.MatchedTargets).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray()))
            .Where(x => x.Variants.Length > 1).ToArray();
        foreach (var r in sample.Reviews)
        {
            var a = successes.FirstOrDefault(x => x.Id == r.AObservationId);
            var b = successes.FirstOrDefault(x => x.Id == r.BObservationId);
            if (a is null || b is null || a.Id == b.Id || a.Source != b.Source ||
                r.Choice is not null && string.IsNullOrWhiteSpace(r.Reviewer)) throw new InvalidDataException("Invalid or unreviewed pairwise judgment.");
        }
        return new(sample.Translations.ToArray(), terms.ToArray(), drift, sample.Reviews.ToArray(),
            successes.Length == 0 ? "Not measured" : "No automatic semantic score; human pairwise review required (see evidence labels)");
    }

    private static bool Matches(string text, string term)
    {
        if (string.IsNullOrWhiteSpace(term)) return false;
        if (term.Any(c => c is >= '\u3400' and <= '\u9fff' or >= '\u3040' and <= '\u30ff' or >= '\uac00' and <= '\ud7af'))
            return text.Contains(term, StringComparison.OrdinalIgnoreCase);
        var words = TextMetrics.Words(text); var needle = TextMetrics.Words(term);
        return needle.Length > 0 && Enumerable.Range(0, Math.Max(0, words.Length - needle.Length + 1))
            .Any(i => words.AsSpan(i, needle.Length).SequenceEqual(needle));
    }

    public static (BlindItem[] Items, BlindKey[] Keys) Blind(QualitySample sample)
    {
        Evaluate(sample);
        var records = sample.Translations.Where(x => x.Outcome == ObservationOutcome.Success && x.Actual is not null).ToArray();
        var items = new List<BlindItem>(); var keys = new List<BlindKey>();
        for (int i = 0; i < records.Length; i++)
        for (int j = i + 1; j < records.Length; j++)
        {
            var a = records[i]; var b = records[j]; if (a.Source != b.Source) continue;
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sample.Id + "\0" + a.Id + "\0" + b.Id));
            if ((hash[0] & 1) != 0) (a, b) = (b, a);
            string pair = $"{sample.Id}:pair-{items.Count + 1}";
            var reference = a.Reference == b.Reference ? a.Reference ?? sample.ReferenceTranslation : null;
            items.Add(new(pair, a.Source, reference, a.Actual!, b.Actual!));
            keys.Add(new(pair, a.Id, b.Id));
        }
        return (items.ToArray(), keys.ToArray());
    }
}
