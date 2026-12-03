using System.Text.RegularExpressions;

namespace FypTracker.Services;

// Builds 3-4 SHORT search queries (1 to 3 words each) from the student's idea.
// The full idea never goes to another website, only these few words.
public static class KeywordQueryBuilder
{
    public static List<string> Build(string? title, string? description, int maxQueries)
    {
        // stem -> (original word, weight). Title words count 3x, description words 1x.
        var words = new Dictionary<string, (string Raw, int Weight)>();

        void Add(string? text, int weight)
        {
            foreach (var raw in Regex.Split((text ?? string.Empty).ToLowerInvariant(), "[^a-z0-9]+"))
            {
                if (raw.Length < 4 || raw.All(char.IsDigit)) continue;

                // TextCleaner gives an empty list when the word is a stop-word ("project", "system" ...)
                var stem = TextCleaner.Tokenize(raw).FirstOrDefault();
                if (stem == null || TextCleaner.Tokenize(stem).Count == 0) continue;

                words[stem] = words.TryGetValue(stem, out var old) ? (old.Raw, old.Weight + weight) : (raw, weight);
            }
        }

        Add(title, 3);
        Add(description, 1);

        // The 6 most important words (on equal weight, the longer word first)
        var keys = words
            .OrderByDescending(p => p.Value.Weight)
            .ThenByDescending(p => p.Value.Raw.Length)
            .ThenBy(p => p.Value.Raw)
            .Take(6)
            .Select(p => p.Value.Raw)
            .ToList();

        // Query shapes by word position: top 2, top 3, top 1 (widest), words 2+3, words 3+4
        int[][] shapes = [[0, 1], [0, 1, 2], [0], [1, 2], [2, 3]];

        return shapes
            .Where(s => s.All(i => i < keys.Count))
            .Select(s => string.Join(" ", s.Select(i => keys[i])))
            .Distinct()
            .Take(Math.Max(1, maxQueries))
            .ToList();
    }
}