using System.Security.Cryptography;
using System.Text;

namespace FypTracker.Services;

// Makes a 64-character "mark" from title + description. Same mark = same project
// (e.g. COMSATS "Smart Attendance Management System" in 2021 and 2024).
// Capital/small letters, extra spaces and punctuation do not change the mark.
public static class ContentHasher
{
    public static string Create(string? title, string? description) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(title) + "|" + Normalize(description))));

    private static string Normalize(string? value)
    {
        var sb = new StringBuilder();

        foreach (var c in value ?? string.Empty)
        {
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            else if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
        }

        return sb.ToString().Trim();
    }
}