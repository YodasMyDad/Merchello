using System.Text.RegularExpressions;

namespace Merchello.Core.Search.Providers.BuiltIn;

/// <summary>
/// Shared zero-dependency text analyzer for built-in search providers, providing Unicode tokenization,
/// stop-word stripping, lightweight English plural/inflection stemming, and bounded Damerau-Levenshtein
/// fuzzy typo matching.
/// </summary>
internal static partial class SearchTextAnalyzer
{
    internal const int MaxQueryLength = 256;
    internal const int MaxQueryTokens = 16;

    internal readonly record struct AnalyzedQueryToken(string Raw, string Stem, int MaxFuzzyDistance);

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "and", "are", "as", "at", "be", "by", "for", "from",
        "has", "he", "in", "is", "it", "of", "on", "or", "our", "that",
        "the", "these", "this", "those", "to", "was", "were", "will", "with", "your"
    };

    private static readonly string[] FPluralVesSuffixes =
    [
        "arves", "eaves", "elves", "olves", "alves", "oaves"
    ];

    internal static List<string> Tokenize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var normalized = text.Length > 100_000 ? text[..100_000] : text;
        var matches = TokenRegex().Matches(normalized.ToLowerInvariant());
        var tokens = new List<string>(matches.Count);
        foreach (Match m in matches)
        {
            if (m.Length > 0)
            {
                tokens.Add(m.Value);
            }
        }

        return tokens;
    }

    internal static bool IsStopWord(string token) => StopWords.Contains(token);

    /// <summary>
    /// Tokenizes a user search query, strips English stop words when querying in English or default culture
    /// (falling back to original tokens when the query consists solely of stop words), deduplicates,
    /// and computes each token's stem and fuzzy budget.
    /// </summary>
    internal static List<AnalyzedQueryToken> AnalyzeQuery(string? rawQuery, string? culture = null)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return [];
        }

        var trimmed = rawQuery.Trim();
        if (trimmed.Length > MaxQueryLength)
        {
            trimmed = trimmed[..MaxQueryLength];
        }

        var rawTokens = Tokenize(trimmed);
        if (rawTokens.Count == 0)
        {
            return [];
        }

        var stripEnglishStopWords = string.IsNullOrWhiteSpace(culture) ||
            culture.Trim().StartsWith("en", StringComparison.OrdinalIgnoreCase);

        var effectiveTokens = stripEnglishStopWords
            ? rawTokens.Where(t => !StopWords.Contains(t)).ToList()
            : rawTokens;
        if (effectiveTokens.Count == 0)
        {
            effectiveTokens = rawTokens;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<AnalyzedQueryToken>(Math.Min(effectiveTokens.Count, MaxQueryTokens));
        foreach (var token in effectiveTokens)
        {
            if (!seen.Add(token))
            {
                continue;
            }

            result.Add(new AnalyzedQueryToken(
                Raw: token,
                Stem: Stem(token),
                MaxFuzzyDistance: GetMaxFuzzyDistance(token)));

            if (result.Count >= MaxQueryTokens)
            {
                break;
            }
        }

        return result;
    }

    /// <summary>
    /// Deterministic lightweight English plural/inflection stemmer designed for ecommerce catalogs:
    /// maps pairs such as hoodie/hoodies, accessory/accessories, jacket/jackets, dress/dresses,
    /// scarf/scarves, glove/gloves, running/run, and hiking/hike to matching stems while leaving
    /// short words (&lt;= 3 chars) and SKU/numeric tokens untouched.
    /// </summary>
    internal static string Stem(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return string.Empty;
        }

        var word = token.Trim().ToLowerInvariant();
        if (word.Length <= 3 || ContainsDigit(word))
        {
            return word;
        }

        // 1. Irregular/common -ves -> -f / -fe plurals (scarves -> scarf, knives -> knif, shelves -> shelf)
        if (word.Length >= 5)
        {
            if (word.EndsWith("nives", StringComparison.Ordinal))
            {
                return word[..^3] + "f"; // knives -> knif (matches knife after silent-e normalization)
            }

            foreach (var suffix in FPluralVesSuffixes)
            {
                if (word.EndsWith(suffix, StringComparison.Ordinal))
                {
                    return word[..^3] + "f";
                }
            }
        }

        // 2. -ies / -ie / consonant+y normalization (hoodies / hoodie / hoody -> hoodi; accessories / accessory -> accessori)
        if (word.Length >= 5 && word.EndsWith("ies", StringComparison.Ordinal))
        {
            return word[..^2]; // hoodies -> hoodi, accessories -> accessori
        }

        if (word.Length >= 4 && word.EndsWith("ie", StringComparison.Ordinal))
        {
            return word[..^1]; // hoodie -> hoodi, beanie -> beani
        }

        if (word.Length >= 4 && word.EndsWith('y') && !IsVowel(word[^2]))
        {
            return word[..^1] + "i"; // accessory -> accessori, hoody -> hoodi
        }

        // 3. Sibilant -es plurals (watches -> watch, brushes -> brush, boxes -> box, dresses -> dress)
        if (word.Length >= 5 &&
            (word.EndsWith("ches", StringComparison.Ordinal) ||
             word.EndsWith("shes", StringComparison.Ordinal) ||
             word.EndsWith("xes", StringComparison.Ordinal) ||
             word.EndsWith("zes", StringComparison.Ordinal) ||
             word.EndsWith("sses", StringComparison.Ordinal)))
        {
            return word[..^2];
        }

        // 4. General trailing -s plural (excluding -ss, -us, -is such as dress, glass, bonus, tennis)
        if (word.Length >= 4 &&
            word.EndsWith('s') &&
            !word.EndsWith("ss", StringComparison.Ordinal) &&
            !word.EndsWith("us", StringComparison.Ordinal) &&
            !word.EndsWith("is", StringComparison.Ordinal))
        {
            word = word[..^1];
        }

        // 5. -ing / -ed participles (running -> run, hiking -> hik, knitted -> knit, padded -> pad)
        if (word.Length >= 6 && word.EndsWith("ing", StringComparison.Ordinal))
        {
            var basePart = word[..^3];
            if (HasVowel(basePart))
            {
                return CollapseDoubleTrailingConsonant(basePart);
            }
        }
        else if (word.Length >= 5 && word.EndsWith("ed", StringComparison.Ordinal))
        {
            var basePart = word[..^2];
            if (HasVowel(basePart))
            {
                return CollapseDoubleTrailingConsonant(basePart);
            }
        }

        // 6. Silent consonant+e normalization (hike -> hik, glove -> glov, knife -> knif) while preserving -ee/-ie/-oe/-ue/-ye
        if (word.Length >= 4 &&
            word.EndsWith('e') &&
            !IsVowel(word[^2]) &&
            word[^2] != 'y')
        {
            var withoutE = word[..^1];
            if (HasVowel(withoutE))
            {
                return withoutE;
            }
        }

        return word;
    }

    /// <summary>
    /// Expands an analyzed query token into safe SQL LIKE/Contains substring variants so SQL queries
    /// match plural/singular forms (e.g. "hoodies" matches "Hoodie", "accessories" matches "Accessory").
    /// </summary>
    internal static List<string> GetSqlSearchVariants(AnalyzedQueryToken token)
    {
        var variants = new List<string>(5) { token.Raw };

        if (token.Stem.Length >= 3 && !variants.Contains(token.Stem, StringComparer.Ordinal))
        {
            variants.Add(token.Stem);
        }

        if (token.Stem.Length >= 4 && token.Stem.EndsWith('i'))
        {
            var root = token.Stem[..^1];
            var withY = root + "y";
            if (!variants.Contains(withY, StringComparer.Ordinal))
            {
                variants.Add(withY);
            }

            var withIe = root + "ie";
            if (!variants.Contains(withIe, StringComparer.Ordinal))
            {
                variants.Add(withIe);
            }
        }

        // Expand -f / -fe singulars to -ves plurals (e.g. "scarf" -> "scarves", "knife" -> "knives")
        if (token.Raw.Length >= 4 && !ContainsDigit(token.Raw))
        {
            if (token.Raw.EndsWith("fe", StringComparison.Ordinal))
            {
                var withVes = token.Raw[..^2] + "ves";
                if (!variants.Contains(withVes, StringComparer.Ordinal))
                {
                    variants.Add(withVes);
                }
            }
            else if (token.Raw.EndsWith('f') && !token.Raw.EndsWith("ff", StringComparison.Ordinal))
            {
                var withVes = token.Raw[..^1] + "ves";
                if (!variants.Contains(withVes, StringComparer.Ordinal))
                {
                    variants.Add(withVes);
                }
            }
        }

        return variants;
    }

    /// <summary>
    /// Returns the maximum allowed Damerau-Levenshtein edit distance for a token.
    /// Tokens containing digits (SKUs, sizes, numbers) or shorter than 5 chars require exact/prefix/stem matches
    /// to avoid false-positive fuzzy hits on short words (e.g. "camp" vs "comp", "coat" vs "boat").
    /// </summary>
    internal static int GetMaxFuzzyDistance(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length < 5 || ContainsDigit(token))
        {
            return 0;
        }

        return token.Length <= 7 ? 1 : 2;
    }

    /// <summary>
    /// Evaluates whether <paramref name="queryTerm"/> fuzzy-matches <paramref name="candidateTerm"/>
    /// using an edit-distance budget bounded by the shorter of the two terms and rejecting numeric/SKU tokens.
    /// </summary>
    internal static bool TryFuzzyMatch(string queryTerm, string candidateTerm, out int distance)
    {
        distance = int.MaxValue;
        if (string.IsNullOrEmpty(queryTerm) || string.IsNullOrEmpty(candidateTerm))
        {
            return false;
        }

        if (ContainsDigit(queryTerm) || ContainsDigit(candidateTerm))
        {
            return false;
        }

        var minLen = Math.Min(queryTerm.Length, candidateTerm.Length);
        if (minLen < 5)
        {
            return false;
        }

        var maxDist = minLen <= 7 ? 1 : 2;
        if (Math.Abs(queryTerm.Length - candidateTerm.Length) > maxDist)
        {
            return false;
        }

        var dist = ComputeDamerauLevenshteinDistance(queryTerm.AsSpan(), candidateTerm.AsSpan(), maxDist);
        if (dist > 0 && dist <= maxDist)
        {
            distance = dist;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Computes bounded Optimal String Alignment (Damerau-Levenshtein) edit distance supporting
    /// insertions, deletions, substitutions, and adjacent transpositions (e.g. "jakcet" -> "jacket" = 1).
    /// Returns a value greater than <paramref name="maxDistance"/> as soon as the bound is exceeded.
    /// </summary>
    internal static int ComputeDamerauLevenshteinDistance(
        ReadOnlySpan<char> source,
        ReadOnlySpan<char> target,
        int maxDistance)
    {
        if (maxDistance <= 0)
        {
            return source.Equals(target, StringComparison.Ordinal) ? 0 : 1;
        }

        var n = source.Length;
        var m = target.Length;
        if (Math.Abs(n - m) > maxDistance)
        {
            return maxDistance + 1;
        }

        if (n == 0) return m;
        if (m == 0) return n;

        var width = m + 1;
        Span<int> prevPrev = width <= 128 ? stackalloc int[width] : new int[width];
        Span<int> prev = width <= 128 ? stackalloc int[width] : new int[width];
        Span<int> curr = width <= 128 ? stackalloc int[width] : new int[width];

        for (var j = 0; j <= m; j++)
        {
            prev[j] = j;
        }

        for (var i = 1; i <= n; i++)
        {
            curr[0] = i;
            var rowMin = i;
            var sc = source[i - 1];

            for (var j = 1; j <= m; j++)
            {
                var tc = target[j - 1];
                var cost = sc == tc ? 0 : 1;

                var del = prev[j] + 1;
                var ins = curr[j - 1] + 1;
                var sub = prev[j - 1] + cost;
                var best = del < ins ? (del < sub ? del : sub) : (ins < sub ? ins : sub);

                if (i > 1 && j > 1 && sc == target[j - 2] && source[i - 2] == tc)
                {
                    var trans = prevPrev[j - 2] + 1;
                    if (trans < best)
                    {
                        best = trans;
                    }
                }

                curr[j] = best;
                if (best < rowMin)
                {
                    rowMin = best;
                }
            }

            if (rowMin > maxDistance)
            {
                return maxDistance + 1;
            }

            prev.CopyTo(prevPrev);
            curr.CopyTo(prev);
        }

        return prev[m];
    }

    private static bool ContainsDigit(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsDigit(ch))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsVowel(char ch) => ch is 'a' or 'e' or 'i' or 'o' or 'u';

    private static bool HasVowel(string value)
    {
        foreach (var ch in value)
        {
            if (IsVowel(ch) || ch == 'y')
            {
                return true;
            }
        }

        return false;
    }

    private static string CollapseDoubleTrailingConsonant(string value)
    {
        if (value.Length >= 2 &&
            value[^1] == value[^2] &&
            !IsVowel(value[^1]) &&
            value[^1] is not ('l' or 's' or 'z'))
        {
            return value[..^1];
        }

        return value;
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.Compiled)]
    private static partial Regex TokenRegex();
}
