namespace FypTracker.Services;

public static class VectorMath
{
    // Cosine similarity of two meaning-vectors: about 1 = same meaning, about 0 = unrelated, below 0 = opposite
    public static double Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length) throw new ArgumentException("Both vectors must have the same length.");

        double dot = 0, normA = 0, normB = 0;   // normA / normB = squared length of each arrow

        for (int i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }

        return normA == 0 || normB == 0 ? 0 : dot / (Math.Sqrt(normA) * Math.Sqrt(normB));
    }
}