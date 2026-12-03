using FypTracker.Models;

namespace FypTracker.Services;

public class WordSimilarityResult
{
    public double Score { get; set; }                         // 0 to 100
    public List<string> CommonKeywords { get; set; } = new();
}

// Compares two texts by the exact words they share (the 20% part of the final score).
// textA = the student's idea, textB = one project.
// Question asked: "how many of the STUDENT's words and word-pairs are found in the project?"
public static class WordSimilarity
{
    public static WordSimilarityResult Compare(string? textA, string? textB)
    {
        var tokensA = TextCleaner.Tokenize(textA);
        var tokensB = TextCleaner.Tokenize(textB);

        if (tokensA.Count == 0 || tokensB.Count == 0) return new WordSimilarityResult();

        // single words of A that also appear in B
        var wordsA = new HashSet<string>(tokensA);
        var common = new HashSet<string>(wordsA);
        common.IntersectWith(tokensB);
        double wordCoverage = (double)common.Count / wordsA.Count;

        // two-word phrases of A that also appear in B (like "accident location")
        var pairsA = MakePairs(tokensA);
        var pairsB = MakePairs(tokensB);
        double pairCoverage = pairsA.Count == 0 ? 0 : (double)pairsA.Count(p => pairsB.Contains(p)) / pairsA.Count;

        double score = SimilarityRules.SingleWordWeight * wordCoverage + SimilarityRules.PhraseWeight * pairCoverage;

        // most frequent common words first
        var countsA = TextCleaner.CountWords(textA);

        return new WordSimilarityResult
        {
            Score = Math.Round(score * 100, 1),
            CommonKeywords = common.OrderByDescending(w => countsA[w]).ThenBy(w => w).Take(8).ToList()
        };
    }

    private static HashSet<string> MakePairs(List<string> tokens) =>
        tokens.Zip(tokens.Skip(1), (a, b) => a + " " + b).ToHashSet();
}