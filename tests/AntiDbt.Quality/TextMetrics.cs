using System.Text;
using System.Text.RegularExpressions;

namespace AntiDbt.Quality;

public static class TextMetrics
{
    public const string Normalization = "en-v1: Unicode NFC; invariant lowercase; curly apostrophe to ASCII; " +
        "word tokens retain contractions; numeric tokens retain signs/leading-decimal/group/time/date separators/percent; " +
        "Unicode minus maps to ASCII minus; standalone signs/math/currency/percent symbols retained; other punctuation ignored; " +
        "CER counts Unicode scalars of space-joined tokens; no stemming/number conversion/stopword removal";
    private static readonly Regex Tokens = new(@"[+-]?(?:\p{Nd}+(?:[.,:/-]\p{Nd}+)*|[.,]\p{Nd}+)[%‰]?|[\p{L}\p{M}\p{Nd}]+(?:'[\p{L}\p{M}\p{Nd}]+)*|[\p{Sc}\p{Sm}\-％%‰°]",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static string[] Words(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 100_000) throw new InvalidDataException("Text exceeds the evaluation limit; split into clips.");
        return Tokens.Matches(text.Normalize(NormalizationForm.FormC).Replace('’', '\'').Replace('−', '-').ToLowerInvariant())
            .Select(x => x.Value).ToArray();
    }

    public static TextScore Score(string reference, string hypothesis)
    {
        var r = Words(reference); var h = Words(hypothesis);
        string rn = string.Join(' ', r), hn = string.Join(' ', h);
        return new(Normalization, reference, hypothesis, rn, hn, Edit(r, h),
            Edit(rn.EnumerateRunes().Select(x => x.Value).ToArray(), hn.EnumerateRunes().Select(x => x.Value).ToArray()));
    }

    private readonly record struct Cell(int S, int D, int I)
    {
        public int Distance => S + D + I;
    }

    private static EditScore Edit<T>(T[] reference, T[] hypothesis)
    {
        if ((long)reference.Length * hypothesis.Length > 25_000_000)
            throw new InvalidDataException("Edit-distance work budget exceeded; split the recording into clips.");
        var previous = new Cell[hypothesis.Length + 1];
        var current = new Cell[hypothesis.Length + 1];
        for (int j = 0; j <= hypothesis.Length; j++) previous[j] = new(0, 0, j);
        for (int i = 1; i <= reference.Length; i++)
        {
            current[0] = new(0, i, 0);
            for (int j = 1; j <= hypothesis.Length; j++)
            {
                var diagonal = previous[j - 1];
                if (!EqualityComparer<T>.Default.Equals(reference[i - 1], hypothesis[j - 1])) diagonal = diagonal with { S = diagonal.S + 1 };
                var deletion = previous[j] with { D = previous[j].D + 1 };
                var insertion = current[j - 1] with { I = current[j - 1].I + 1 };
                // Stable ties: diagonal, then deletion, then insertion. Report one minimal edit path.
                var best = diagonal;
                if (deletion.Distance < best.Distance) best = deletion;
                if (insertion.Distance < best.Distance) best = insertion;
                current[j] = best;
            }
            (previous, current) = (current, previous);
        }
        var answer = previous[^1];
        return new(reference.Length, hypothesis.Length, answer.S, answer.D, answer.I,
            reference.Length == 0 ? null : (double)answer.Distance / reference.Length);
    }
}
