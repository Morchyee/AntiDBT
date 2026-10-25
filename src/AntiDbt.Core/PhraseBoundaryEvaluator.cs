using System.Text.RegularExpressions;

namespace AntiDbt.Core;

// Text-side view of whether a live hypothesis is safe to commit. The evaluator is
// deliberately pure and bounded: it never reads ASR state, never allocates per audio
// sample and never changes the transcript. StreamingSentenceManager remains the owner
// of IDs, revisions, carry and reset behavior.
public sealed record PhraseBoundaryAssessment(
    bool IsSentenceFinal,
    bool HasUnfinishedTail,
    bool HasUnbalancedDelimiter,
    bool HasProtectedTail,
    string? Reason)
{
    public bool ShouldDeferSilence => HasUnfinishedTail || HasUnbalancedDelimiter || HasProtectedTail;

    public static PhraseBoundaryAssessment Empty { get; } = new(false, false, false, false, null);
}

public readonly record struct PhraseCut(int Index, int Score, string Reason);

public static class PhraseBoundaryEvaluator
{
    private readonly record struct ProtectedSpan(int Start, int End);

    private static readonly Regex ProtectedNumber = new(
        @"(?:\$|€|£|¥|₹|₩|₽)?\s?(?:\d{4}-\d{2}-\d{2}|\d{1,2}:\d{2}(?::\d{2})?|\d{1,2}/\d{1,2}(?:/\d{2,4})?|\d{1,3}(?:,\d{3})+(?:\.\d+)?|\d+(?:\.\d+)?(?:[%‰])?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> Conjunctions = new(StringComparer.Ordinal)
    {
        "and", "or", "nor", "but", "yet", "so", "because", "although", "though", "while", "whereas",
        "unless", "until", "since", "if", "when", "whenever", "where", "wherever", "whether", "that", "plus"
    };

    private static readonly HashSet<string> Prepositions = new(StringComparer.Ordinal)
    {
        "with", "without", "for", "from", "to", "of", "in", "on", "at", "by", "about", "into", "onto",
        "over", "under", "between", "among", "through", "during", "before", "after", "against", "across",
        "along", "around", "behind", "below", "beneath", "beside", "beyond", "despite", "except", "inside",
        "outside", "toward", "towards", "upon", "within", "as", "than", "like", "via", "per", "off", "out",
        "up", "down", "near"
    };

    private static readonly HashSet<string> Auxiliaries = new(StringComparer.Ordinal)
    {
        "am", "is", "are", "was", "were", "be", "been", "being", "do", "does", "did", "have", "has", "had",
        "can", "could", "will", "would", "shall", "should", "may", "might", "must", "need", "ought",
        "i'm", "you're", "we're", "they're", "he's", "she's", "it's", "that's", "there's", "there're",
        "i've", "we've", "they've", "i'll", "we'll", "they'll", "i'd", "we'd", "they'd"
    };

    private static readonly HashSet<string> Determiners = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "this", "that", "these", "those", "my", "your", "his", "her", "its", "our",
        "their", "some", "any", "each", "every", "either", "neither", "another", "such"
    };

    private static readonly HashSet<string> Negations = new(StringComparer.Ordinal)
    {
        "not", "no", "never", "none", "nothing", "nobody", "nowhere", "neither", "nor", "cannot",
        "can't", "don't", "doesn't", "didn't", "isn't", "aren't", "wasn't", "weren't", "won't",
        "wouldn't", "shouldn't", "couldn't", "mustn't", "haven't", "hasn't", "hadn't", "ain't", "without"
    };

    private static readonly HashSet<string> ClauseStarters = new(StringComparer.Ordinal)
    {
        "and", "but", "or", "nor", "yet", "so", "because", "although", "though", "while", "whereas", "if",
        "when", "whenever", "where", "wherever", "whether", "unless", "until", "since", "after", "before",
        "however", "therefore", "then", "which", "who", "whom", "whose", "that"
    };

    private static readonly HashSet<string> Abbreviations = new(StringComparer.Ordinal)
    {
        "mr", "mrs", "ms", "dr", "prof", "sr", "jr", "st", "vs", "e.g", "i.e", "fig", "inc", "ltd",
        "dept", "approx", "jan", "feb", "mar", "apr", "jun", "jul", "aug", "sep", "sept", "oct", "nov",
        "dec", "mon", "tue", "tues", "wed", "thu", "thur", "thurs", "fri", "sat", "sun", "u.s", "u.k"
    };

    private static readonly char[] CurrencySymbols = ['$', '€', '£', '¥', '₹', '₩', '₽'];

    // English lexical rules are opt-in by language because the same words are not
    // function words in other languages. Numeric and punctuation protection is
    // language-neutral and remains active everywhere.
    public static bool UsesEnglishClauseRules(string? language) =>
        !string.IsNullOrWhiteSpace(language) &&
        (language.Equals("en", StringComparison.OrdinalIgnoreCase) ||
         language.StartsWith("en-", StringComparison.OrdinalIgnoreCase) ||
         language.StartsWith("en_", StringComparison.OrdinalIgnoreCase));

    public static PhraseBoundaryAssessment Assess(string? text, string? language)
    {
        string trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0) return PhraseBoundaryAssessment.Empty;

        bool english = UsesEnglishClauseRules(language);
        bool unbalanced = HasUnbalancedDelimiters(trimmed);
        char last = trimmed[^1];
        bool abbreviation = last == '.' && IsAbbreviationTail(trimmed);
        bool sentenceFinal = !unbalanced && !abbreviation &&
                             last is '.' or '!' or '?' or '。' or '！' or '？';
        bool protectedTail = HasProtectedTail(trimmed);
        bool unfinished = false;
        string? reason = null;

        if (!sentenceFinal)
        {
            if (unbalanced)
            {
                unfinished = true;
                reason = "unbalanced-delimiter";
            }
            else if (IsPausePunctuation(last))
            {
                unfinished = true;
                reason = "trailing-pause-punctuation";
            }
            else if (abbreviation)
            {
                unfinished = true;
                reason = "abbreviation";
            }
            else if (protectedTail)
            {
                unfinished = true;
                reason = "protected-tail";
            }
            else if (english)
            {
                reason = TailReason(NormalizeToken(LastToken(trimmed)));
                unfinished = reason is not null;
            }
        }

        return new(sentenceFinal, unfinished, unbalanced, protectedTail, reason);
    }

    public static PhraseCut? SelectCut(string text, int maxIndex, string? language)
    {
        if (string.IsNullOrEmpty(text) || maxIndex <= 1) return null;
        int limit = Math.Clamp(maxIndex, 0, text.Length);
        bool english = UsesEnglishClauseRules(language);
        var spans = FindProtectedSpans(text);
        PhraseCut? best = null;

        for (int index = 1; index < limit; index++)
        {
            if (!char.IsWhiteSpace(text[index])) continue;
            if (!IsSafeCut(text, index, english, spans)) continue;
            int score = ScoreCut(text, index, limit, english);
            if (best is null || score > best.Value.Score ||
                score == best.Value.Score && index > best.Value.Index)
                best = new PhraseCut(index, score, CutReason(text, index, english));
        }
        return best;
    }

    public static bool IsSafeCut(string? text, int index, string? language)
    {
        if (string.IsNullOrEmpty(text) || index <= 0 || index >= text.Length || !char.IsWhiteSpace(text[index]))
            return false;
        return IsSafeCut(text, index, UsesEnglishClauseRules(language), FindProtectedSpans(text));
    }

    private static bool IsSafeCut(string text, int index, bool english, List<ProtectedSpan> spans)
    {
        string left = text[..index].TrimEnd();
        string right = text[index..].TrimStart();
        if (left.Length == 0 || right.Length == 0) return false;

        foreach (var span in spans)
            if (index > span.Start && index < span.End)
                return false;

        char l = left[^1];
        char r = right[0];
        if (CurrencySymbols.Contains(l) && char.IsDigit(r)) return false;
        if (l is '-' or '+' && char.IsDigit(r)) return false;
        if (char.IsDigit(l) && right.Length > 1 && r is '.' or ':' or ',' or '/' or '-' && char.IsDigit(right[1]))
            return false;
        if (r is '%' or '‰') return false;
        if (IsClosingPunctuation(r)) return false;
        if (l is '(' or '[' or '{' or '（' or '【') return false;
        if (l is '\'' or '’' && char.IsLetter(r)) return false;
        return true;
    }

    private static int ScoreCut(string text, int index, int limit, bool english)
    {
        string left = text[..index].TrimEnd();
        string right = text[index..].TrimStart();
        char last = left[^1];
        int score = limit <= 0 ? 0 : (int)(20L * index / limit);

        if (IsSentenceEnding(last) && !IsAbbreviationTail(left)) score += 50;
        else if (last is ',' or ';' or ':' or '，' or '；' or '：' or '、') score += 15;

        string leftToken = NormalizeToken(LastToken(left));
        string rightToken = NormalizeToken(FirstToken(right));
        string? tailReason = english ? TailReason(leftToken) : null;
        if (tailReason == "negation") score -= 120;
        else if (tailReason is not null) score -= 80;
        if (english && ClauseStarters.Contains(rightToken)) score += 35;

        int tokens = CountTokens(left);
        if (tokens >= 3) score += 5;
        if (tokens == 1 && !IsSentenceEnding(last)) score -= 20;
        return score;
    }

    private static string CutReason(string text, int index, bool english)
    {
        string left = text[..index].TrimEnd();
        string right = text[index..].TrimStart();
        char last = left[^1];
        if (IsSentenceEnding(last) && !IsAbbreviationTail(left)) return "sentence-punctuation";
        if (english && TailReason(NormalizeToken(LastToken(left))) is { } reason) return "after-" + reason;
        if (english && ClauseStarters.Contains(NormalizeToken(FirstToken(right)))) return "clause-start";
        return "stable-whitespace";
    }

    private static bool HasProtectedTail(string text)
    {
        string trimmed = text.TrimEnd();
        char last = trimmed[^1];
        if (CurrencySymbols.Contains(last)) return true;
        if (last is ':' or '-' or '–' or '—' or '/' or '&' or '+' or '=' or '(' or '[' or '{' or '（' or '【')
            return true;
        string token = LastToken(trimmed);
        return token.EndsWith(':') || token.EndsWith('-') || token.EndsWith('–') || token.EndsWith('—') ||
               token.EndsWith('/');
    }

    private static bool HasUnbalancedDelimiters(string text)
    {
        int round = 0, square = 0, curly = 0, cjkRound = 0, cjkSquare = 0;
        foreach (char c in text)
        {
            switch (c)
            {
                case '(': round++; break;
                case ')': if (--round < 0) return true; break;
                case '[': square++; break;
                case ']': if (--square < 0) return true; break;
                case '{': curly++; break;
                case '}': if (--curly < 0) return true; break;
                case '（': cjkRound++; break;
                case '）': if (--cjkRound < 0) return true; break;
                case '【': cjkSquare++; break;
                case '】': if (--cjkSquare < 0) return true; break;
            }
        }
        return round != 0 || square != 0 || curly != 0 || cjkRound != 0 || cjkSquare != 0;
    }

    private static bool IsAbbreviationTail(string text)
    {
        string token = NormalizeToken(LastToken(text.TrimEnd()));
        if (token.Length == 0) return false;
        if (token.Length == 1 && token[0] is >= 'a' and <= 'z') return true;
        return Abbreviations.Contains(token);
    }

    private static string? TailReason(string token)
    {
        if (Negations.Contains(token)) return "negation";
        if (Conjunctions.Contains(token)) return "conjunction";
        if (Prepositions.Contains(token)) return "preposition";
        if (Auxiliaries.Contains(token)) return "auxiliary";
        if (Determiners.Contains(token)) return "determiner";
        return null;
    }

    private static bool IsSentenceEnding(char c) => c is '.' or '!' or '?' or '。' or '！' or '？';

    private static bool IsPausePunctuation(char c) =>
        c is ',' or ';' or ':' or '，' or '；' or '：' or '、' or '…';

    private static bool IsClosingPunctuation(char c) =>
        c is ',' or '.' or ';' or ':' or '!' or '?' or ')' or ']' or '}' or
             '，' or '。' or '；' or '：' or '！' or '？' or '、' or '）' or '】';

    private static string LastToken(string text)
    {
        int end = text.Length;
        while (end > 0 && char.IsWhiteSpace(text[end - 1])) end--;
        int start = end;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1])) start--;
        return text[start..end];
    }

    private static string FirstToken(string text)
    {
        string trimmed = text.TrimStart();
        int end = 0;
        while (end < trimmed.Length && !char.IsWhiteSpace(trimmed[end])) end++;
        return trimmed[..end];
    }

    private static string NormalizeToken(string token)
    {
        int start = 0, end = token.Length;
        while (start < end && IsTokenEdge(token[start])) start++;
        while (end > start && IsTokenEdge(token[end - 1])) end--;
        return token[start..end].Replace('’', '\'').ToLowerInvariant();
    }

    private static bool IsTokenEdge(char c) =>
        char.IsWhiteSpace(c) || c is '"' or '\'' or '“' or '”' or '‘' or '’' or
            '(' or ')' or '[' or ']' or '{' or '}' or '.' or ',' or ';' or ':' or '!' or '?' or
            '…' or '-' or '–' or '—' or '。' or '，' or '；' or '：' or '！' or '？' or '、';

    private static int CountTokens(string text)
    {
        int count = 0;
        bool inToken = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c)) inToken = false;
            else if (!inToken)
            {
                count++;
                inToken = true;
            }
        }
        return count;
    }

    private static List<ProtectedSpan> FindProtectedSpans(string text)
    {
        var spans = new List<ProtectedSpan>();
        foreach (Match match in ProtectedNumber.Matches(text))
            spans.Add(new ProtectedSpan(match.Index, match.Index + match.Length));
        return spans;
    }
}
