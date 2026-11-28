using System.Text;

internal static class QuoteMatching
{
    internal static string[] ParseCsvLine(string line)
    {
        var values = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];

            if (c == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }

                continue;
            }

            if (c == ',' && !inQuotes)
            {
                values.Add(current.ToString());
                current.Clear();
                continue;
            }

            current.Append(c);
        }

        values.Add(current.ToString());
        return values.ToArray();
    }

    private static bool QuoteMatchesByThreshold(
        string quoteA,
        string authorA,
        string categoryA,
        string quoteB,
        string authorB,
        string categoryB,
        double threshold)
    {
        // Duplicate detection is based on the quote text only.
        // Author and category do not affect whether two quotes are considered
        // duplicates. This prevents the same quote being stored multiple times
        // simply because it has a different author or category.
        return StringSimilarity(quoteA, quoteB) >= threshold;
    }

    internal static double StringSimilarity(string a, string b)
    {
        var normalizedA = NormalizeQuote(a);
        var normalizedB = NormalizeQuote(b);

        if (normalizedA == normalizedB)
        {
            return 1.0;
        }

        if (string.IsNullOrWhiteSpace(normalizedA) || string.IsNullOrWhiteSpace(normalizedB))
        {
            return 0.0;
        }

        // Character similarity catches typos and small edits.
        var distance = LevenshteinDistance(normalizedA, normalizedB);
        var maxLen = Math.Max(normalizedA.Length, normalizedB.Length);
        var characterSimilarity = 1.0 - distance / (double)maxLen;

        // Word containment catches one quote being another quote plus
        // additional words.
        var wordsA = GetQuoteWords(normalizedA);
        var wordsB = GetQuoteWords(normalizedB);

        var shorterWords = wordsA.Length <= wordsB.Length ? wordsA : wordsB;
        var longerWords = wordsA.Length <= wordsB.Length ? wordsB : wordsA;

        var containmentSimilarity = shorterWords.Length == 0
            ? 0.0
            : shorterWords.Count(word =>
                  longerWords.Contains(word, StringComparer.OrdinalIgnoreCase))
              / (double)shorterWords.Length;

        return Math.Max(characterSimilarity, containmentSimilarity);
    }

    private static string NormalizeQuote(string value)
    {
        var chars = value
            .Trim()
            .ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) || char.IsWhiteSpace(c) ? c : ' ')
            .ToArray();

        return string.Join(
            ' ',
            new string(chars)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string[] GetQuoteWords(string normalizedQuote)
    {
        return normalizedQuote
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static int LevenshteinDistance(string a, string b)
    {
        var n = a.Length;
        var m = b.Length;
        var dp = new int[n + 1, m + 1];

        for (var i = 0; i <= n; i++)
        {
            dp[i, 0] = i;
        }

        for (var j = 0; j <= m; j++)
        {
            dp[0, j] = j;
        }

        for (var i = 1; i <= n; i++)
        {
            for (var j = 1; j <= m; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                dp[i, j] = Math.Min(
                    Math.Min(dp[i - 1, j] + 1, dp[i, j - 1] + 1),
                    dp[i - 1, j - 1] + cost);
            }
        }

        return dp[n, m];
    }
}
