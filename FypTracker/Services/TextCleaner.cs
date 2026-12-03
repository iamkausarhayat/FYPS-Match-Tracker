using System.Text.RegularExpressions;

namespace FypTracker.Services;

// Turns raw text into clean, comparable keywords.
public static class TextCleaner
{
    // Common English words + words found in almost every FYP description
    private static readonly HashSet<string> StopWords = new((
        "the and for are was were been being its this that these those with from into onto over under about after before between through " +
        "during will would can could should may might must shall does did has have had not but than then there their they them our you " +
        "your his her who whom which what when where why how all any each every both few more most other some such only own same " +
        "too very just also again further once here while per via etc " +
        "project projects system systems application applications app apps software using use used based develop developed development proposed " +
        "propose aim aims provide provides allow allows user users platform solution tool tools help helps new make makes enable enables easy"
    ).Split(' '), StringComparer.OrdinalIgnoreCase);

    // Text -> list of clean keywords
    public static List<string> Tokenize(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? new List<string>()
            : Regex.Split(text.ToLowerInvariant(), "[^a-z0-9]+")
                   .Where(w => w.Length >= 3 && !w.All(char.IsDigit) && !StopWords.Contains(w))   // no pure numbers like 2023
                   .Select(Stem)
                   .Where(w => w.Length >= 3)
                   .ToList();

    // Text -> set of unique keywords
    public static HashSet<string> ToWordSet(string? text) => new(Tokenize(text));

    // Text -> how many times each keyword appears
    public static Dictionary<string, int> CountWords(string? text) =>
        Tokenize(text).GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());

    // The most frequent keywords (used to search research papers)
    public static List<string> TopKeywords(string? text, int count) =>
        CountWords(text).OrderByDescending(p => p.Value).ThenBy(p => p.Key).Take(count).Select(p => p.Key).ToList();

    // Very light word trimmer: students -> student, booking -> book, studies -> study
    private static string Stem(string w) =>
        w.Length > 5 && w.EndsWith("ing") ? w[..^3] :
        w.Length > 4 && w.EndsWith("ies") ? w[..^3] + "y" :
        w.Length > 4 && w.EndsWith("ed") ? w[..^2] :
        w.Length > 3 && w.EndsWith("s") && !w.EndsWith("ss") && !w.EndsWith("us") && !w.EndsWith("is") ? w[..^1] : w;
}