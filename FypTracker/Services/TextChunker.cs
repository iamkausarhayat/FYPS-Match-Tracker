using System.Text.RegularExpressions;

namespace FypTracker.Services;

// Cuts a long text into small chunks made of whole sentences.
public static class TextChunker
{
    public static List<string> Split(string? text, int maxWordsPerChunk = 80, int maxChunks = 10)
    {
        var chunks = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return chunks;

        // 1. cut into sentences (after . ! or ?)   2. a sentence that is too long is cut by words
        var pieces = Regex.Split(Regex.Replace(text, @"\s+", " ").Trim(), @"(?<=[.!?])\s+")
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .SelectMany(s => s.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                              .Chunk(maxWordsPerChunk)
                              .Select(words => string.Join(' ', words)));

        // 3. pack the pieces into chunks of about maxWordsPerChunk words
        var current = new List<string>();
        int currentWords = 0;

        foreach (var piece in pieces)
        {
            int pieceWords = piece.Count(c => c == ' ') + 1;

            if (currentWords + pieceWords > maxWordsPerChunk && current.Count > 0)
            {
                chunks.Add(string.Join(' ', current));
                current.Clear();
                currentWords = 0;
            }

            current.Add(piece);
            currentWords += pieceWords;
        }

        if (current.Count > 0) chunks.Add(string.Join(' ', current));

        return chunks.Take(maxChunks).ToList();   // limit keeps the check fast
    }
}